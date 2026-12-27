using MongoDB.Driver;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Caching.Memory;

namespace ToDoList_FS.Services;

public sealed class TfsReportService(HttpClient client, IMemoryCache cache, IMongoClient mongo)
{
    public record Project(Guid Id, string Name);
    public record Connection(string Name, string Identity, Project[] Projects)
    {
        public bool HasPat => true;
    }
    public record Change(DateOnly Date, string State, bool Closed);
    public record Item(int Id, string Title, string Type, string State, int Revision, bool AssignedToOwner,
        string Iteration, Change[] Changes)
    {
        public string[] Tags { get; init; } = [];
        public string? StartedOn { get; init; }
        public string? ClosedOn { get; init; }
    }
    public record Daily(DateOnly Date, int Tasks, int Bugs, int Issues, int Count);
    public record Report(DateOnly Start, DateOnly End, DateTimeOffset Updated, Item[] Items)
    {
        public object Page(int page, int pageSize, string? iteration, string type, DateOnly? day,
            bool assignedOnly = true, int[]? columnPages = null)
        {
            var iterations = Items.Select(i => i.Iteration).Distinct().Order().ToArray();
            if (!iterations.Contains(iteration)) iteration = null;
            var scope = Items.Where(i => iteration == null || i.Iteration == iteration).ToArray();
            var edited = scope.Where(i => i.Changes.Length > 0).ToArray();
            var byDate = edited.SelectMany(i => i.Changes.Select(c => (c.Date, i.Type)))
                .ToLookup(c => c.Date, c => c.Type);
            var days = new List<Daily>();
            var dates = End.DayNumber - Start.DayNumber < 366
                ? Enumerable.Range(0, End.DayNumber - Start.DayNumber + 1).Select(Start.AddDays)
                : byDate.Select(group => group.Key).Order();
            foreach (var date in dates)
            {
                var count = byDate[date].Count();
                var tasks = byDate[date].Count(t => t == "Task");
                days.Add(new Daily(date, tasks, byDate[date].Count(t => t == "Bug"), byDate[date].Count(t => t == "Issue"), count));
            }
            // Keep past contributions in the chart even when the list shows current assignments only.
            var rows = scope.Where(i => (!assignedOnly || i.AssignedToOwner) &&
                (type == "All" || i.Type == type) &&
                (day == null || i.Changes.Any(c => c.Date == day))).ToArray();
            page = Math.Clamp(page, 1, Math.Max(1, (int)Math.Ceiling(rows.Length / (double)pageSize)));
            string[] states = ["New", "Active", "Resolved", "Closed"];
            var columns = columnPages == null ? null : states.Append("Other").Select((state, index) =>
            {
                var cards = rows.Where(i => state == "Other" ? !states.Contains(i.State) : i.State == state).ToArray();
                var pages = Math.Max(1, (int)Math.Ceiling(cards.Length / (double)pageSize));
                var current = Math.Clamp(columnPages.ElementAtOrDefault(index), 1, pages);
                return new {
                    state, total = cards.Length, page = current, pages,
                    items = cards.Skip((current - 1) * pageSize).Take(pageSize).ToArray()
                };
            }).Where(c => c.state != "Other" || c.total > 0).ToArray();
            return new {
                Start, End, Updated, iterations, days, page, pageSize, total = rows.Length,
                issues = edited.Count(i => i.Type == "Issue"), edited = edited.Length, tasks = edited.Count(i => i.Type == "Task"),
                closed = edited.Count(i => i.State is "Closed" or "Done"),
                columns,
                items = columns == null ? rows.Skip((page - 1) * pageSize).Take(pageSize).ToArray() : Array.Empty<Item>()
            };
        }
    }

    // Store full daily history once so overlapping ranges reuse the same revision.
    private record Snapshot(string Id, string User, int Revision, string Payload);
    private record HistoryData(Item Item, int[] AssignedDays, int Schema = 0);
    private readonly IMongoCollection<Snapshot> snapshots =
        mongo.GetDatabase("Todolist_Paging").GetCollection<Snapshot>("TfsHistory");
    private string userId = "";
    private Guid owner;
    private Project project = null!;
    private string scope = "";

    public async Task<Connection> Connect(string name, string pat, CancellationToken ct,
        string? user = null, string? version = null, bool refresh = false)
    {
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(
            "Basic", Convert.ToBase64String(Encoding.ASCII.GetBytes(":" + pat)));
        var key = ("tfs-identity", user, version);
        if (user != null && !refresh && cache.TryGetValue<(Guid Id, Connection Info)>(key, out var cached))
        {
            owner = cached.Id;
            return cached.Info;
        }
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
        var info = new Connection(name.Length == 0 ? label : name, label, projects.OrderBy(p => p.Name).ToArray());
        if (user != null) cache.Set(key, (owner, info), TimeSpan.FromMinutes(2));
        return info;
    }

    public void SelectProject(Connection connection, Guid id, string user, string version)
    {
        project = connection.Projects.FirstOrDefault(p => p.Id == id) ?? throw new UnauthorizedAccessException();
        userId = user;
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
        var ids = new HashSet<int>();
        // Include older items too. Their last change can be later than the requested end.
        var today = DateOnly.FromDateTime(DateTime.UtcNow.AddHours(7));
        var last = end < today ? end : today;
        for (var from = start; from <= last; )
        {
            var until = from.AddDays(Math.Min(90, last.DayNumber - from.DayNumber + 1));
            var lower = from == start ? "" : $"AND [System.CreatedDate] >= '{Utc(from)}' ";
            var query = "SELECT [System.Id] FROM WorkItems WHERE [System.TeamProject] = @project " +
                lower + $"AND [System.CreatedDate] < '{Utc(until)}' AND [System.ChangedDate] >= '{Utc(start)}' " +
                "AND [System.WorkItemType] IN ('Task','Bug','Issue') AND (EVER [System.ChangedBy] = @Me OR EVER [System.AssignedTo] = @Me)";
            using var result = await client.PostAsJsonAsync($"{project.Id}/_apis/wit/wiql?timePrecision=true&api-version=5.0", new { query }, ct);
            result.EnsureSuccessStatusCode();
            var json = await result.Content.ReadFromJsonAsync<JsonElement>(ct);
            foreach (var entry in json.GetProperty("workItems").EnumerateArray())
                ids.Add(entry.GetProperty("id").GetInt32());
            from = until;
        }

        var items = new List<Item>();
        foreach (var batch in ids.Chunk(100))
        {
            var url = $"{project.Id}/_apis/wit/workitems?ids={string.Join(",", batch)}&fields=System.Id,System.Rev,System.Tags&api-version=5.0";
            var metadata = await client.GetFromJsonAsync<JsonElement>(url, ct);
            var revisions = metadata.GetProperty("value").EnumerateArray().ToDictionary(
                x => x.GetProperty("id").GetInt32(), x => (Revision: x.GetProperty("rev").GetInt32(), Tags: ReadTags(x.GetProperty("fields"))));
            var keys = batch.Select(id => $"{scope}:{id}").ToArray();
            var saved = (await snapshots.Find(x => keys.Contains(x.Id)).ToListAsync(ct)).ToDictionary(x => x.Id);
            await Parallel.ForEachAsync(batch, new ParallelOptions { MaxDegreeOfParallelism = 4, CancellationToken = ct },
                async (id, token) =>
                {
                    var snapshotKey = $"{scope}:{id}";
                    HistoryData history;
                    if (saved.TryGetValue(snapshotKey, out var snapshot) && snapshot.Revision == revisions[id].Revision &&
                        JsonSerializer.Deserialize<HistoryData>(snapshot.Payload) is { Schema: 1 } savedHistory)
                        history = savedHistory;
                    else
                    {
                        history = await History(id, token);
                        var updated = new Snapshot(snapshotKey, userId, history.Item.Revision, JsonSerializer.Serialize(history));
                        await snapshots.ReplaceOneAsync(x => x.Id == snapshotKey, updated, new ReplaceOptions { IsUpsert = true }, token);
                    }
                    var changes = history.Item.Changes.Where(c => c.Date >= start && c.Date <= end).ToArray();
                    if (changes.Length > 0 || history.AssignedDays.Any(d => d >= start.DayNumber && d <= end.DayNumber))
                        lock (items) items.Add(history.Item with { Changes = changes, Tags = revisions[id].Tags });
                });
        }
        var report = new Report(start, end, DateTimeOffset.UtcNow, items.OrderByDescending(x => x.Id).ToArray());
        return cache.Set(key, report, TimeSpan.FromMinutes(2));
    }

    public record OpenItem(int Id, string Title, string Type, string State, string Iteration,
        string Priority, string? Start, string? End, string Updated, int? ParentId, string ParentType);

    private static string? FieldDate(JsonElement fields, string key) =>
        fields.TryGetProperty(key, out var date) && date.TryGetDateTimeOffset(out var value)
            ? value.ToOffset(TimeSpan.FromHours(7)).ToString("yyyy-MM-dd") : null;

    private async Task<List<JsonElement>> Details(IEnumerable<int> ids, string fields, CancellationToken ct)
    {
        var result = new List<JsonElement>();
        foreach (var batch in ids.Distinct().Chunk(100))
        {
            var url = $"{project.Id}/_apis/wit/workitems?api-version=5.0&errorPolicy=Omit&ids={string.Join(",",batch)}&fields={fields}";
            var response = await client.GetFromJsonAsync<JsonElement>(url, ct);
            result.AddRange(response.GetProperty("value").EnumerateArray());
        }
        return result;
    }

    public async Task<OpenItem[]> OpenWork(CancellationToken ct)
    {
        const string query = "SELECT [System.Id] FROM WorkItems WHERE [System.TeamProject] = @project " +
            "AND [System.AssignedTo] = @Me AND [System.WorkItemType] IN ('Task','Bug','Issue') " +
            "AND [System.State] NOT IN ('Closed','Done','Removed','Completed') ORDER BY [System.ChangedDate] DESC";
        using var result = await client.PostAsJsonAsync($"{project.Id}/_apis/wit/wiql?api-version=5.0", new { query }, ct);
        result.EnsureSuccessStatusCode();
        var json = await result.Content.ReadFromJsonAsync<JsonElement>(ct);
        var ids = json.GetProperty("workItems").EnumerateArray().Select(x => x.GetProperty("id").GetInt32());
        var items = await Details(ids, "System.Title,System.WorkItemType,System.State,System.IterationPath,System.TeamProject," +
            "System.AssignedTo,System.Parent,System.ChangedDate,Microsoft.VSTS.Common.Priority," +
            "Microsoft.VSTS.Scheduling.StartDate,Microsoft.VSTS.Scheduling.FinishDate", ct);
        var rows = new List<OpenItem>();
        foreach (var item in items)
        {
            var f = item.GetProperty("fields");
            var state = f.GetProperty("System.State").GetString()!;
            if (!AssignedToOwner(f) || state is ("Closed" or "Done" or "Removed" or "Completed") ||
                f.GetProperty("System.TeamProject").GetString() != project.Name) continue;
            var priority = f.TryGetProperty("Microsoft.VSTS.Common.Priority", out var p) ? p.GetInt32() : 2;
            rows.Add(new OpenItem(item.GetProperty("id").GetInt32(), f.GetProperty("System.Title").GetString()!,
                f.GetProperty("System.WorkItemType").GetString()!, state, f.GetProperty("System.IterationPath").GetString()!,
                priority switch { 1 => "Critical", 3 => "Medium", 4 => "Low", _ => "High" },
                FieldDate(f,"Microsoft.VSTS.Scheduling.StartDate"), FieldDate(f,"Microsoft.VSTS.Scheduling.FinishDate"),
                FieldDate(f,"System.ChangedDate")!, f.TryGetProperty("System.Parent", out var parent) ? parent.GetInt32() : null, ""));
        }
        var parents = await Details(rows.Where(r => r.ParentId.HasValue).Select(r => r.ParentId!.Value), "System.WorkItemType", ct);
        var types = parents.ToDictionary(x => x.GetProperty("id").GetInt32(),
            x => x.GetProperty("fields").GetProperty("System.WorkItemType").GetString()!);
        return rows.Select(r => r with { ParentType = types.GetValueOrDefault(r.ParentId ?? 0, "") }).ToArray();
    }

    private bool AssignedToOwner(JsonElement fields) =>
        fields.TryGetProperty("System.AssignedTo", out var assignee) &&
        assignee.ValueKind == JsonValueKind.Object &&
        assignee.TryGetProperty("id", out var id) && id.GetGuid() == owner;

    public async Task<object> WorkDetails(int id, CancellationToken ct)
    {
        var item = await client.GetFromJsonAsync<JsonElement>(
            $"{project.Id}/_apis/wit/workitems/{id}?api-version=5.0", ct);
        var fields = item.GetProperty("fields");
        if (fields.GetProperty("System.TeamProject").GetString() != project.Name)
            throw new UnauthorizedAccessException();

        string? Text(string key) => fields.TryGetProperty(key, out var field) ? field.ToString() : null;
        string? Person(string key) => fields.TryGetProperty(key, out var field) &&
            field.ValueKind == JsonValueKind.Object && field.TryGetProperty("displayName", out var name)
                ? name.GetString() : Text(key);
        return new {
            assignedTo = Person("System.AssignedTo"), createdBy = Person("System.CreatedBy"),
            created = Text("System.CreatedDate"), updated = Text("System.ChangedDate"),
            area = Text("System.AreaPath"), priority = Text("Microsoft.VSTS.Common.Priority"),
            severity = Text("Microsoft.VSTS.Common.Severity"), parent = Text("System.Parent"),
            description = Text("System.Description"), repro = Text("Microsoft.VSTS.TCM.ReproSteps"),
            acceptance = Text("Microsoft.VSTS.Common.AcceptanceCriteria")
        };
    }

    private static string[] ReadTags(JsonElement fields) =>
        fields.TryGetProperty("System.Tags", out var value) && value.GetString() is string tags
            ? tags.Split(';', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            : [];

    public async Task UpdateState(int id, int revision, string state, bool addTestAlpha, CancellationToken ct)
    {
        var url = $"{project.Id}/_apis/wit/workitems/{id}?api-version=5.0";
        var current = await client.GetFromJsonAsync<JsonElement>(url, ct);
        var fields = current.GetProperty("fields");

        if (current.GetProperty("rev").GetInt32() != revision ||
            fields.GetProperty("System.WorkItemType").GetString() is not ("Task" or "Bug" or "Issue") ||
            fields.GetProperty("System.TeamProject").GetString() != project.Name ||
            !AssignedToOwner(fields))
            throw new HttpRequestException("Work item changed", null, System.Net.HttpStatusCode.Conflict);

        var patch = new List<object> {
            new { op = "test", path = "/rev", value = revision },
            new { op = "add", path = "/fields/System.State", value = state }
        };
        var tags = ReadTags(fields);
        var type = fields.GetProperty("System.WorkItemType").GetString();
        var hasAlpha = tags.Contains("alpha", StringComparer.OrdinalIgnoreCase);
        var resolveAlphaIssue = type == "Issue" && state == "Resolved" && hasAlpha;
        if (resolveAlphaIssue || addTestAlpha)
        {
            if (!resolveAlphaIssue && (!hasAlpha || (type, state) is not (("Bug", "Resolved") or ("Task", "Closed"))))
                throw new HttpRequestException("Invalid alpha transition", null, System.Net.HttpStatusCode.Conflict);

            if (!tags.Contains("test-alpha", StringComparer.OrdinalIgnoreCase))
                patch.Add(new { op = "add", path = "/fields/System.Tags", value = string.Join("; ", tags.Append("test-alpha")) });
        }
        using var body = new StringContent(JsonSerializer.Serialize(patch), Encoding.UTF8, "application/json-patch+json");
        using var response = await client.PatchAsync(url, body, ct);
        response.EnsureSuccessStatusCode();
        cache.Remove(scope);
    }

    private async Task<HistoryData> History(int id, CancellationToken ct)
    {
        int revision = 0;
        string? startDate = null, firstActive = null, closedOn = null;
        var assignedDays = new HashSet<int>();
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
                startDate = FieldDate(f, "Microsoft.VSTS.Scheduling.StartDate");
                if (state == "Active") firstActive ??= date.ToString("O");
                if (state != "Closed") closedOn = null;
                else if (previous != "Closed") closedOn = date.ToString("O");
                iteration = f.GetProperty("System.IterationPath").GetString()!;
                if (f.GetProperty("System.TeamProject").GetString() != project.Name) continue;
                if (assigned) assignedDays.Add(date.DayNumber);
                if (!f.TryGetProperty("System.ChangedBy", out var by) || by.ValueKind != JsonValueKind.Object ||
                    !by.TryGetProperty("id", out var author) || author.GetGuid() != owner) continue;
                changes.Add(new Change(date, state, state != previous && state is "Closed" or "Done"));
            }
            if (revisions.GetArrayLength() < 100) break;
        }
        var daily = changes.GroupBy(c => c.Date)
            .Select(g => new Change(g.Key, g.Last().State, g.Any(x => x.Closed))).ToArray();
        return new HistoryData(new Item(id, title, type, state, revision, assigned, iteration, daily)
        {
            StartedOn = startDate ?? firstActive,
            ClosedOn = closedOn
        }, assignedDays.ToArray(), 1);
    }
}
