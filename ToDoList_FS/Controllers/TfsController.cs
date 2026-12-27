using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using System.Security.Claims;
using ToDoList_FS.Services;

namespace ToDoList_FS.Controllers;

[Authorize, ApiController, Route("api/tfs"), ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public class TfsController(TfsConnections connections, TfsReportService reports) : ControllerBase
{
    public record Credentials(string Name, string Pat);
    public record StateUpdate(Guid Project, int Revision, string State, bool AddTestAlpha = false);

    private async Task<IActionResult> Run(Func<string, Task<IActionResult>> action, CancellationToken ct)
    {
        var user = User.FindFirstValue(ClaimTypes.NameIdentifier);
        if (string.IsNullOrWhiteSpace(user)) return Unauthorized();
        try { return await action(user); }
        catch (System.Security.Cryptography.CryptographicException)
        {
            return Conflict(new { errorMessage = "Không đọc được kết nối đã lưu. Vui lòng nhập lại PAT." });
        }
        catch (UnauthorizedAccessException) { return Forbid(); }
        catch (HttpRequestException e) when (e.StatusCode is System.Net.HttpStatusCode.Forbidden or System.Net.HttpStatusCode.Unauthorized or System.Net.HttpStatusCode.Redirect)
        {
            return StatusCode(502, new { errorMessage = "TFS từ chối yêu cầu. Kiểm tra hạn PAT và quyền truy cập dự án, công việc." });
        }
        catch (HttpRequestException e) when (e.StatusCode is System.Net.HttpStatusCode.BadRequest or
            System.Net.HttpStatusCode.Conflict or System.Net.HttpStatusCode.PreconditionFailed or System.Net.HttpStatusCode.NotFound)
        {
            return Conflict(new { errorMessage = "Dự án hoặc công việc đã thay đổi, hoặc TFS từ chối thao tác. Hãy đồng bộ lại." });
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            return StatusCode(502, new { errorMessage = "Không nhận được phản hồi hợp lệ. Kiểm tra kết nối TFS và PAT rồi đồng bộ lại." });
        }
    }

    [HttpGet("connection")]
    public Task<IActionResult> Connection(CancellationToken ct) => Run(async user =>
    {
        var account = await connections.Get(user, ct);
        if (account == null) return NoContent();
        return Ok(await reports.Connect(account.Value.Name, account.Value.Pat, ct, user, account.Value.Version));
    }, ct);

    [HttpPut("connection")]
    public Task<IActionResult> Connect(Credentials input, CancellationToken ct) => Run(async user =>
    {
        var name = input.Name.Trim();
        var pat = input.Pat.Trim();
        if (name.Length is 0 or > 100 || pat.Length is < 1 or > 512 || pat.Any(c => c < 33 || c > 126))
            return BadRequest(new { errorMessage = "Tên hoặc PAT không hợp lệ." });
        var info = await reports.Connect(name, pat, ct);
        await connections.Save(user, name, pat, ct);
        return Ok(info);
    }, ct);

    [HttpDelete("connection")]
    public Task<IActionResult> Disconnect(CancellationToken ct) => Run(async user =>
    {
        await connections.Save(user, "", null, ct);
        return NoContent();
    }, ct);

    private async Task Select(string user, Guid project, CancellationToken ct, bool refresh = false)
    {
        var account = await connections.Get(user, ct) ?? throw new UnauthorizedAccessException();
        var info = await reports.Connect(account.Name, account.Pat, ct, user, account.Version, refresh);
        reports.SelectProject(info, project, user, account.Version);
    }

    [HttpGet("work")]
    public Task<IActionResult> Work(Guid project, CancellationToken ct) => Run(async user =>
    {
        await Select(user, project, ct);
        return Ok(await reports.OpenWork(ct));
    }, ct);

    [HttpGet("sprint/{id:int:min(1)}")]
    public Task<IActionResult> WorkDetails(int id, Guid project, CancellationToken ct) => Run(async user =>
    {
        await Select(user, project, ct);
        return Ok(await reports.WorkDetails(id, ct));
    }, ct);

    [HttpGet("sprint")]
    public Task<IActionResult> Sprint(Guid project, DateOnly start, DateOnly end, CancellationToken ct,
        bool refresh = false, int page = 1, int pageSize = 10, string? iteration = null,
        string type = "All", DateOnly? day = null, bool assignedOnly = true,
        bool board = false, [FromQuery] int[]? columnPages = null) => Run(async user =>
    {
        if (page < 1 || pageSize is < 1 or > 100 || type is not ("All" or "Task" or "Bug" or "Issue") ||
            day < start || day > end)
            return BadRequest(new { errorMessage = "Trang, số mục hoặc bộ lọc không hợp lệ." });
        if (start.Year < 1900 || end.Year >= 9999 || end < start)
            return BadRequest(new { errorMessage = "Chọn khoảng thời gian hợp lệ." });
        await Select(user, project, ct, refresh);
        var report = await reports.Read(start, end, ct, refresh);
        return Ok(report.Page(page, pageSize, iteration, type, day, assignedOnly,
            board ? columnPages ?? [] : null));
    }, ct);

    [HttpPatch("sprint/{id:int:min(1)}/state")]
    public Task<IActionResult> Update(int id, StateUpdate update, CancellationToken ct) => Run(async user =>
    {
        if (update.Revision < 1 || update.State is not ("New" or "Active" or "Resolved" or "Closed"))
            return BadRequest(new { errorMessage = "Trạng thái hoặc phiên bản không hợp lệ." });
        await Select(user, update.Project, ct);
        await reports.UpdateState(id, update.Revision, update.State, update.AddTestAlpha, ct);
        return NoContent();
    }, ct);
}
