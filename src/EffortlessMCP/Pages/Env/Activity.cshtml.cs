using EffortlessMCP.Features.ApiSources.Contracts;
using EffortlessMCP.Features.Guard.Contracts;
using EffortlessMCP.Features.Observability.Contracts;
using EffortlessMCP.Features.Organizations.Contracts;
using EffortlessMCP.Features.Sync.Contracts;

using EffortlessMCP.Modes;
using Microsoft.AspNetCore.Mvc;

namespace EffortlessMCP.Pages.Env;

public sealed class ActivityModel(OrganizationService o, SourceService sources, SyncService sync, GuardService calls, CaptureService capture, HostedCatalogue hosted) : EnvPage(o)
{
    public IReadOnlyList<(string Source, RunInfo Run)> Runs { get; private set; } = [];
    public IReadOnlyList<AuditedCall> Calls { get; private set; } = [];
    public IReadOnlyList<CapturedCall> Captured { get; private set; } = [];
    public bool Capturing => Env.CaptureUntil > DateTimeOffset.UtcNow;
    protected override async Task LoadAsync()
    {
        var all = new List<(string, RunInfo)>(); foreach (var s in await sources.ListAsync(Actor.OrganizationId, Env.ProjectId, Ct)) all.AddRange((await sync.RunsAsync(Actor.OrganizationId, s.Id, Ct)).Select(r => (s.Name, r)));
        Runs = [.. all.OrderByDescending(r => r.Item2.StartedAt).Take(50)]; if (May(Act.ViewInvocations)) Calls = await calls.CallsAsync(Actor, Env, DateTimeOffset.UtcNow - GuardService.Kept, DateTimeOffset.UtcNow.AddMinutes(1), 100, Ct);
        if (May(Act.CaptureInputs)) Captured = await capture.RowsAsync(Actor, Env.Id, 100, Ct);
    }
    /// <summary>The audit report: who called what, when, and who allowed it.</summary>
    public async Task<IActionResult> OnGetExportAsync(DateOnly? from, DateOnly? to)
    {
        var end = (to ?? DateOnly.FromDateTime(DateTime.UtcNow)).AddDays(1).ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc); var start = (from ?? DateOnly.FromDateTime(DateTime.UtcNow).AddDays(-30)).ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc); const int max = 100_000;
        var rows = await calls.CallsAsync(Actor, Env, start, end, max, Ct); var inv = System.Globalization.CultureInfo.InvariantCulture; var b = new System.Text.StringBuilder("time_utc,tool,risk,caller,caller_kind,origin,result,code,api_status,attempts,milliseconds,release,approved_by,reference\r\n");
        // A cell that starts like a formula would be run by a spreadsheet.
        static string Cell(string? s) { s ??= ""; if (s.Length > 0 && s[0] is '=' or '+' or '-' or '@' or '\t' or '\r') s = "'" + s; return s.IndexOfAny([',', '"', '\n', '\r']) >= 0 ? $"\"{s.Replace("\"", "\"\"", StringComparison.Ordinal)}\"" : s; }
        foreach (var c in rows) b.AppendJoin(',', new[] { c.At.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", inv), c.Tool, c.Risk, c.Caller, c.Kind, c.Origin, c.Outcome, c.Code, c.Status?.ToString(inv), c.Attempts.ToString(inv), c.Milliseconds.ToString(inv), c.Release.ToString(inv), c.ApprovedBy, c.Reference }.Select(Cell)).Append("\r\n");
        if (rows.Count == max) b.Append($"'only the newest {max} calls are in this file; choose a shorter time\r\n"); return File(System.Text.Encoding.UTF8.GetBytes(b.ToString()), "text/csv", $"effortlessmcp-calls-{ProjectSlug}-{EnvSlug}-{start:yyyyMMdd}-{end.AddDays(-1):yyyyMMdd}.csv");
    }
    public Task<IActionResult> OnPostCaptureAsync(int hours, string? hide) { Need(hours is >= 1 and <= CaptureService.MaxHours, "hours", "Choose 1 to 24 hours."); return Do(async () => { await capture.StartAsync(Actor, Env.Id, hours, (hide ?? "").Split([',', '\n'], StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries), Ct); hosted.Wake(); return $"The inputs of calls are kept for {hours} hour{(hours == 1 ? "" : "s")}. This ends by itself."; }, "hours"); }
    public Task<IActionResult> OnPostStopCaptureAsync() => Do(async () => { await capture.StopAsync(Actor, Env.Id, Ct); hosted.Wake(); return "Nothing more is kept, and what was kept is deleted."; });
}
