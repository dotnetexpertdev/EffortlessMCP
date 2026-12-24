using MCPOnce.Features.ApiSources.Contracts;
using MCPOnce.Features.Observability.Contracts;
using MCPOnce.Features.Organizations.Contracts;
using MCPOnce.Features.Sync.Contracts;

using MCPOnce.Modes;
using Microsoft.AspNetCore.Mvc;

namespace MCPOnce.Pages.Env;

public sealed class ActivityModel(OrganizationService o, SourceService sources, SyncService sync, RecentInvocations calls, CaptureService capture, HostedCatalogue hosted) : EnvPage(o)
{
    public IReadOnlyList<(string Source, RunInfo Run)> Runs { get; private set; } = [];
    public IReadOnlyList<InvocationRecord> Calls { get; private set; } = [];
    public IReadOnlyList<CapturedCall> Captured { get; private set; } = [];
    public bool Capturing => Env.CaptureUntil > DateTimeOffset.UtcNow;
    protected override async Task LoadAsync()
    {
        var all = new List<(string, RunInfo)>(); foreach (var s in await sources.ListAsync(Actor.OrganizationId, Env.ProjectId, Ct)) all.AddRange((await sync.RunsAsync(Actor.OrganizationId, s.Id, Ct)).Select(r => (s.Name, r)));
        Runs = [.. all.OrderByDescending(r => r.Item2.StartedAt).Take(50)]; if (May(Act.ViewInvocations)) Calls = calls.For(OrgSlug, ProjectSlug, EnvSlug, 100);
        if (May(Act.CaptureInputs)) Captured = await capture.RowsAsync(Actor, Env.Id, 100, Ct);
    }
    public Task<IActionResult> OnPostCaptureAsync(int hours, string? hide) { Need(hours is >= 1 and <= CaptureService.MaxHours, "hours", "Choose 1 to 24 hours."); return Do(async () => { await capture.StartAsync(Actor, Env.Id, hours, (hide ?? "").Split([',', '\n'], StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries), Ct); hosted.Wake(); return $"The inputs of calls are kept for {hours} hour{(hours == 1 ? "" : "s")}. This ends by itself."; }, "hours"); }
    public Task<IActionResult> OnPostStopCaptureAsync() => Do(async () => { await capture.StopAsync(Actor, Env.Id, Ct); hosted.Wake(); return "Nothing more is kept, and what was kept is deleted."; });
}
