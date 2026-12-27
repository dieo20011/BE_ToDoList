using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using MongoDB.Driver;
using MongoDB.Bson;
using System.Security.Claims;

namespace ToDoList_FS.Controllers;

[Authorize, ApiController, Route("api/leave")]
public class LeaveController(IMongoClient client) : ControllerBase
{
    public record Request(DateOnly Start, DateOnly End, string Kind);
    public record Leave(string Id, string Owner, string Start, string End, string Kind);
    private readonly IMongoCollection<Leave> collection =
        client.GetDatabase("Todolist_Paging").GetCollection<Leave>("Leave");
    private string? Owner => User.FindFirstValue(ClaimTypes.NameIdentifier);

    // Older clients saved lossy ASCII labels.
    private static string NormalizeKind(string kind) => kind switch
    {
        "Ph?p n?m" => "Phép năm",
        "Ngh? ?m" => "Nghỉ ốm",
        "Kh?ng l??ng" => "Không lương",
        _ => kind
    };

    [HttpGet]
    public async Task<IActionResult> List(CancellationToken ct)
    {
        if (string.IsNullOrEmpty(Owner)) return Unauthorized();
        var rows = await collection.Find(x => x.Owner == Owner).SortByDescending(x => x.Start).ToListAsync(ct);
        return Ok(rows.Select(row => row with { Kind = NormalizeKind(row.Kind) }));
    }

    [HttpPost]
    public async Task<IActionResult> Add(Request input, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(Owner)) return Unauthorized();
        input = input with { Kind = NormalizeKind(input.Kind) };
        if (input.Start == default || input.End < input.Start ||
            input.Kind is not ("Phép năm" or "Nghỉ ốm" or "Không lương")) return BadRequest();
        var entry = new Leave(ObjectId.GenerateNewId().ToString(), Owner,
            input.Start.ToString("O"), input.End.ToString("O"), input.Kind);
        var f = Builders<Leave>.Filter;
        if (await collection.Find(f.Eq(x => x.Owner, Owner) & f.Lte(x => x.Start, entry.End) &
            f.Gte(x => x.End, entry.Start)).AnyAsync(ct)) return Conflict();
        await collection.InsertOneAsync(entry, cancellationToken: ct);
        return Ok(entry);
    }

    [HttpDelete("{id}")]
    public async Task<IActionResult> Cancel(string id, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(Owner)) return Unauthorized();
        var result = await collection.DeleteOneAsync(x => x.Owner == Owner && x.Id == id, ct);
        return result.DeletedCount == 1 ? NoContent() : NotFound();
    }
}
