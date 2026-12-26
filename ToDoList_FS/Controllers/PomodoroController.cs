using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using MongoDB.Driver;

namespace ToDoList_FS.Controllers;

[Authorize, ApiController, Route("api/pomodoro")]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class PomodoroController(IMongoClient mongo) : ControllerBase
{
    public record Target(string Key, string Title);
    public record Settings(int WorkTime, int ShortBreak, int LongBreak, int LongBreakInterval)
    {
        public int Duration(string mode) => mode switch {
            "work" => WorkTime, "shortBreak" => ShortBreak, _ => LongBreak
        };
    }
    public record Command(long Version, string Action, string? Mode, Target? Target, Settings? Settings);
    private record Entry(string Id, int Number, Target? Target, int Minutes, long Finished);
    private record TimerState(string Id, long Version, string Mode, Settings Settings, Target? Target,
        long? EndsAt, long? PausedMs, int SessionCount, int Minutes, Entry? Pending);

    private readonly IMongoCollection<TimerState> timers =
        mongo.GetDatabase("Todolist_Paging").GetCollection<TimerState>("PomodoroTimers");
    private readonly IMongoCollection<Entry> history =
        mongo.GetDatabase("Todolist_Paging").GetCollection<Entry>("PomodoroHistory");
    private static long Now => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

    private async Task<bool> Save(TimerState state, CancellationToken ct)
    {
        try
        {
            var result = await timers.ReplaceOneAsync(t => t.Id == state.Id && t.Version == state.Version,
                state with { Version = state.Version + 1 }, new ReplaceOptions { IsUpsert = state.Version == 0 }, ct);
            return result.MatchedCount == 1 || result.UpsertedId != null;
        }
        catch (MongoWriteException e) when (e.WriteError.Category == ServerErrorCategory.DuplicateKey)
        {
            return false;
        }
    }

    private async Task<TimerState> Current(string user, CancellationToken ct)
    {
        while (true)
        {
            var state = await timers.Find(t => t.Id == user).FirstOrDefaultAsync(ct)
                ?? new TimerState(user, 0, "work", new Settings(25, 5, 15, 4), null, null, null, 0, 0, null);

            // Keep the completion in the atomic timer update until its history write succeeds.
            // A retry after a disconnect replaces the same entry, including on standalone MongoDB.
            if (state.Pending is { } entry)
            {
                await history.ReplaceOneAsync(h => h.Id == entry.Id, entry, new ReplaceOptions { IsUpsert = true }, ct);
                await timers.UpdateOneAsync(t => t.Id == user && t.Version == state.Version,
                    Builders<TimerState>.Update.Set(t => t.Pending, null), cancellationToken: ct);
                state = state with { Pending = null };
            }
            if (state.EndsAt is not long end || end > Now) return state;

            if (state.Mode == "work")
            {
                int number = state.SessionCount + 1;
                var completed = new Entry($"{user}:{number}", number, state.Target, state.Settings.WorkTime, end);
                state = state with {
                    Mode = number % state.Settings.LongBreakInterval == 0 ? "longBreak" : "shortBreak",
                    SessionCount = number, Minutes = state.Minutes + completed.Minutes, Pending = completed
                };
            }
            else state = state with { Mode = "work" };
            // Only one tab can advance this version. Re-read on both success and conflict.
            await Save(state with { EndsAt = null }, ct);
        }
    }

    private async Task<object> Snapshot(TimerState state, int before, CancellationToken ct)
    {
        var last = before == 0 ? state.SessionCount : Math.Min(state.SessionCount, before - 1);
        var keys = Enumerable.Range(0, Math.Min(10, last)).Select(n => $"{state.Id}:{last - n}").ToArray();
        var sessions = await history.Find(e => keys.Contains(e.Id)).SortByDescending(e => e.Number).ToListAsync(ct);
        return new {
            state.Version, state.Mode, state.Settings, state.Target, state.EndsAt, state.PausedMs,
            state.SessionCount, state.Minutes, serverTime = Now,
            sessions = sessions.Select(s => new { s.Number, s.Minutes, s.Finished, s.Target })
        };
    }

    [HttpGet]
    public async Task<IActionResult> Read(CancellationToken ct, int before = 0)
    {
        var user = User.FindFirstValue(ClaimTypes.NameIdentifier);
        if (string.IsNullOrWhiteSpace(user)) return Unauthorized();
        if (before < 0) return BadRequest();
        return Ok(await Snapshot(await Current(user, ct), before, ct));
    }

    [HttpPost]
    public async Task<IActionResult> Change(Command input, CancellationToken ct)
    {
        var user = User.FindFirstValue(ClaimTypes.NameIdentifier);
        if (string.IsNullOrWhiteSpace(user)) return Unauthorized();
        var state = await Current(user, ct);
        if (state.Version != input.Version) return Conflict();
        var idle = state.EndsAt == null && state.PausedMs == null;
        if (input.Target is { } target && (string.IsNullOrWhiteSpace(target.Key) || target.Key.Length > 256 ||
            string.IsNullOrWhiteSpace(target.Title) || target.Title.Length > 2048)) return BadRequest();

        switch (input.Action)
        {
            case "start" when idle:
                state = state with { EndsAt = Now + state.Settings.Duration(state.Mode) * 60000L };
                break;
            case "focus" when idle:
                state = state with { Mode = "work", Target = input.Target, EndsAt = Now + state.Settings.WorkTime * 60000L };
                break;
            case "resume" when state.PausedMs is long remaining:
                state = state with { EndsAt = Now + remaining, PausedMs = null };
                break;
            case "pause" when state.EndsAt is long end:
                var left = end - Now;
                if (left <= 0) return Conflict();
                state = state with { EndsAt = null, PausedMs = left };
                break;
            case "reset":
                state = state with { EndsAt = null, PausedMs = null };
                break;
            case "select" when input.Mode is "work" or "shortBreak" or "longBreak":
                state = state with { Mode = input.Mode, EndsAt = null, PausedMs = null };
                break;
            case "target" when idle:
                state = state with { Target = input.Target };
                break;
            case "settings" when idle && input.Settings is {
                WorkTime: >= 1 and <= 120, ShortBreak: >= 1 and <= 120,
                LongBreak: >= 1 and <= 120, LongBreakInterval: >= 1 and <= 12 } settings:
                state = state with { Settings = settings };
                break;
            default: return BadRequest();
        }
        if (!await Save(state, ct)) return Conflict();
        return Ok(await Snapshot(state with { Version = state.Version + 1 }, 0, ct));
    }
}
