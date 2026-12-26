using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Caching.Memory;

namespace ToDoList_FS.Services;

public sealed class TfsReportService(HttpClient client, IMemoryCache cache)
{
    public record Project(Guid Id, string Name);
    public record Connection(string Name, string Identity, Project[] Projects);
    public record Change(DateOnly Date, string State, bool Closed);
    public record Item(int Id, string Title, string Type, string State, int Revision, bool AssignedToOwner,
        string Iteration, Change[] Changes);
    public record Report(DateOnly Start, DateOnly End, DateTimeOffset Updated, Item[] Items);

    private Guid owner;
    private Project project = null!;
    private string scope = "";

    public async Task<Connection> Connect(string name, string pat, CancellationToken ct)
    {
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(
            "Basic", Convert.ToBase64String(Encoding.ASCII.GetBytes(":" + pat)));
        var data = await client.GetFromJsonAsync<JsonElement>("_apis/connectionData", ct);
        var identity = data.GetProperty("authenticatedUser");
        owner = identity.GetProperty("id").GetGuid();
        if (owner == Guid.Empty) throw new UnauthorizedAccessException();
        var display = identity.TryGetProperty("providerDisplayName", out var displayName)
            ? displayName.GetString() : null;
        var projects = new List<Project>();
        string? cursor = null;
        do
        {
            var url = "_apis/projects?api-version=5.0&$top=100";
            if (cursor != null) url += "&continuationToken=" + Uri.EscapeDataString(cursor);
            using var response = await client.GetAsync(url, ct);
            response.EnsureSuccessStatusCode();
            var page = await response.Content.ReadFromJsonAsync<JsonElement>(ct);
            foreach (var p in page.GetProperty("value").EnumerateArray())
                projects.Add(new Project(p.GetProperty("id").GetGuid(), p.GetProperty("name").GetString()!));
            cursor = response.Headers.TryGetValues("x-ms-continuationtoken", out var tokens) ? tokens.FirstOrDefault() : null;
        } while (!string.IsNullOrEmpty(cursor));
        var label = display ?? "TFS";
        return new Connection(name.Length == 0 ? label : name, label, projects.OrderBy(p => p.Name).ToArray());
    }

    public void SelectProject(Connection connection, Guid id, string user, string version)
    {
        project = connection.Projects.FirstOrDefault(p => p.Id == id) ?? throw new UnauthorizedAccessException();
        scope = $"tfs:{user}:{version}:{owner}:{id}";
    }

    private static string Utc(DateOnly date) =>
        date.ToDateTime(TimeOnly.MinValue).AddHours(-7).ToString("yyyy-MM-ddTHH:mm:ssZ");

    public async Task<Report> Read(DateOnly start, DateOnly end, CancellationToken ct, bool refresh)
    {
        var generation = cache.GetOrCreate(scope, entry => {
            entry.AbsoluteExpirationRelativeToNow = TimeSpan.FromMinutes(5);
            return Guid.NewGuid();
        });
        var key = (scope, generation, start, end);
        if (!refresh && cache.TryGetValue<Report>(key, out var cached) && cached != null) return cached;
        // An item edited in April may also have been edited later. Filter exact dates on revisions.
        var query = "SELECT [System.Id] FROM WorkItems WHERE [System.TeamProject] = @project " +
            $"AND [System.CreatedDate] < '{Utc(end.AddDays(1))}' AND [System.ChangedDate] >= '{Utc(start)}' " +
            "AND [System.WorkItemType] IN ('Task','Bug') AND (EVER [System.ChangedBy] = @Me OR EVER [System.AssignedTo] = @Me)";
        using var result = await client.PostAsJsonAsync($"{project.Id}/_apis/wit/wiql?timePrecision=true&api-version=5.0", new { query }, ct);
        result.EnsureSuccessStatusCode();
        var json = await result.Content.ReadFromJsonAsync<JsonElement>(ct);
        var ids = json.GetProperty("workItems").EnumerateArray().Select(x => x.GetProperty("id").GetInt32());
        using var limit = new SemaphoreSlim(4);
        var items = await Task.WhenAll(ids.Select(async id => {
            await limit.WaitAsync(ct);
            try { return await History(id, start, end, ct); }
            finally { limit.Release(); }
        }));
        var report = new Report(start, end, DateTimeOffset.UtcNow, items.OfType<Item>().OrderByDescending(x => x.Id).ToArray());
        return cache.Set(key, report, TimeSpan.FromMinutes(2));
    }

    private bool AssignedToOwner(JsonElement fields) =>
        fields.TryGetProperty("System.AssignedTo", out var assignee) &&
        assignee.ValueKind == JsonValueKind.Object &&
        assignee.TryGetProperty("id", out var id) && id.GetGuid() == owner;

    public async Task UpdateState(int id, int revision, string state, CancellationToken ct)
    {
        var url = $"{project.Id}/_apis/wit/workitems/{id}?api-version=5.0";
        var current = await client.GetFromJsonAsync<JsonElement>(url, ct);
        var fields = current.GetProperty("fields");

        if (current.GetProperty("rev").GetInt32() != revision ||
            fields.GetProperty("System.WorkItemType").GetString() is not ("Task" or "Bug") ||
            fields.GetProperty("System.TeamProject").GetString() != project.Name ||
            !AssignedToOwner(fields))
            throw new HttpRequestException("Work item changed", null, System.Net.HttpStatusCode.Conflict);

        var patch = new object[] {
            new { op = "test", path = "/rev", value = revision },
            new { op = "add", path = "/fields/System.State", value = state }
        };
        using var body = new StringContent(JsonSerializer.Serialize(patch), Encoding.UTF8, "application/json-patch+json");
        using var response = await client.PatchAsync(url, body, ct);
        response.EnsureSuccessStatusCode();
        cache.Remove(scope);
    }

    private async Task<Item?> History(int id, DateOnly start, DateOnly end, CancellationToken ct)
    {
        int revision = 0;
        bool related = false;
        string iteration = "";
        bool assigned = false;
        var changes = new List<Change>();
        string title = "", type = "", state = "";
        for (int skip = 0; ; skip += 100)
        {
            var page = await client.GetFromJsonAsync<JsonElement>(
                $"{project.Id}/_apis/wit/workitems/{id}/revisions?$top=100&$skip={skip}&api-version=5.0", ct);
            var revisions = page.GetProperty("value");
            foreach (var rev in revisions.EnumerateArray())
            {
                var f = rev.GetProperty("fields");
                revision = rev.GetProperty("rev").GetInt32();
                assigned = AssignedToOwner(f);
                var previous = state;
                state = f.GetProperty("System.State").GetString()!;
                type = f.GetProperty("System.WorkItemType").GetString()!;
                title = f.GetProperty("System.Title").GetString()!;
                var date = DateOnly.FromDateTime(f.GetProperty("System.ChangedDate")
                    .GetDateTimeOffset().ToOffset(TimeSpan.FromHours(7)).DateTime);
                iteration = f.GetProperty("System.IterationPath").GetString()!;
                if (date < start || date > end || f.GetProperty("System.TeamProject").GetString() != project.Name) continue;
                related |= assigned;
                if (!f.TryGetProperty("System.ChangedBy", out var by) || by.ValueKind != JsonValueKind.Object ||
                    !by.TryGetProperty("id", out var author) || author.GetGuid() != owner) continue;
                changes.Add(new Change(date, state, state != previous && state is "Closed" or "Done"));
            }
            if (revisions.GetArrayLength() < 100) break;
        }
        if (!related && changes.Count == 0) return null;
        var daily = changes.GroupBy(c => c.Date)
            .Select(g => new Change(g.Key, g.Last().State, g.Any(x => x.Closed))).ToArray();
        return new Item(id, title, type, state, revision, assigned, iteration, daily);
    }
}
