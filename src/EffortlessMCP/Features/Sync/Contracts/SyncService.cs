using EffortlessMCP.Features.ApiSources.Contracts;
using EffortlessMCP.Features.Observability.Contracts;
using EffortlessMCP.Features.Sync.Data;
using EffortlessMCP.Features.ToolRegistry.Contracts;
using EffortlessMCP.Shared;
using EffortlessMCP.Shared.Data;
using Microsoft.EntityFrameworkCore;

namespace EffortlessMCP.Features.Sync.Contracts;

public sealed record RunInfo(string Id, string SourceId, string Trigger, string State, string? Code, string? Summary, DateTimeOffset StartedAt, DateTimeOffset? FinishedAt);

/// <summary>Checks each API description on its own schedule. First version: one worker, five checks at a time.</summary>
public sealed class SyncService(Tenancy tenancy, SourceService sources, CatalogueService catalogue, TimeProvider time, ILogger<SyncService> log) : BackgroundService
{
    /// <summary>How long a change that removes most tools waits for a second check that agrees.</summary>
    public static readonly TimeSpan Hold = TimeSpan.FromMinutes(15);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var slots = new SemaphoreSlim(5); var wake = new SemaphoreSlim(0); /* not disposed: a check may still end after the loop */ var running = new System.Collections.Concurrent.ConcurrentDictionary<string, int>(StringComparer.Ordinal);
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                foreach (var (org, source) in await sources.DueAsync(20, stoppingToken))
                {
                    // One customer's checks follow each other, so a second one would only hold a place that others need. The next one starts as soon as this one ends.
                    if (!running.TryAdd(org, 1)) continue; var started = false;
                    try { await slots.WaitAsync(stoppingToken); if (!await sources.ClaimAsync(org, source, stoppingToken)) { slots.Release(); continue; } started = true; }
                    finally { if (!started) running.TryRemove(org, out _); }
                    _ = Task.Run(async () => { try { await CheckAsync(org, source, "schedule", stoppingToken); } catch (Exception e) when (e is not OperationCanceledException) { log.InternalError(source, e.GetType().Name); } finally { slots.Release(); running.TryRemove(org, out _); wake.Release(); } }, CancellationToken.None);
                }
            }
            catch (Exception e) when (e is not OperationCanceledException) { log.InternalError("sync", e.GetType().Name); }
            try { await wake.WaitAsync(TimeSpan.FromSeconds(2), stoppingToken); while (wake.Wait(0, CancellationToken.None)) { } } catch (OperationCanceledException) { return; }
        }
    }

    public async Task<RunInfo> CheckAsync(string org, string sourceId, string trigger, CancellationToken ct)
    {
        var run = new RunRow { OrganizationId = org, Id = Ids.New("run"), SourceId = sourceId, Trigger = trigger, State = "Fetching", StartedAt = time.GetUtcNow() }; string? code = null, summary = null; var state = "Unchanged"; var ok = true; TimeSpan? retry = null; string? snapshot = null;
        try
        {
            var got = await sources.CheckAsync(org, sourceId, ct); snapshot = got.SnapshotId; var results = new List<SyncResult>();
            if (snapshot is not null && (got.Changed || !await SettledAsync(org, sourceId, snapshot, ct)))
            {
                var snap = await sources.VerifiedAsync(org, snapshot, ct); var held = await HeldSinceAsync(org, sourceId, snapshot, ct);
                foreach (var env in await catalogue.EnvironmentsOfAsync(org, sourceId, ct)) results.Add(await catalogue.SynchroniseAsync(org, env, sourceId, snap, held is { } h && time.GetUtcNow() - h >= Hold, ct));
                var s = results.Aggregate(new SyncResult(0, 0, 0, 0, false, null), (a, b) => new(a.Compatible + b.Compatible, a.Waiting + b.Waiting, a.Withdrawn + b.Withdrawn, a.Added + b.Added, a.Held || b.Held, b.Release ?? a.Release));
                state = s.Held || s.Waiting + s.Added > 0 ? "PendingApproval" : s.Release is not null ? "Published" : "Unchanged"; if (s.Release is not null) state = s.Waiting + s.Added > 0 || s.Held ? "PendingApproval" : "Published";
                summary = s.Held ? "Held: this change removes most published tools. It is applied if a check in 15 minutes still shows it." : s.Compatible + s.Waiting + s.Withdrawn + s.Added == 0 ? "No change that affects tools" : $"{s.Compatible} compatible, {s.Waiting} waiting, {s.Withdrawn} withdrawn, {s.Added} new{(s.Release is { } r ? $"; release {r} published" : "")}";
            }
        }
        catch (CodedException e) { ok = false; state = "Failed"; code = e.Code; summary = e.Message; retry = e.Data["retry"] as TimeSpan?; }
        run.State = state; run.Code = code; run.Summary = summary; run.SnapshotId = snapshot; run.FinishedAt = time.GetUtcNow();
        await tenancy.RunAsync(org, async db =>
        {
            // Unchanged checks would fill the table, so only the newest one is kept.
            if (state == "Unchanged") await db.Set<RunRow>().Where(r => r.OrganizationId == org && r.SourceId == sourceId && r.State == "Unchanged").ExecuteDeleteAsync(ct); db.Add(run);
        }, ct);
        await sources.FinishAsync(org, sourceId, state, code, ok, retry, ct); log.Checked(sourceId, state, code); return Info(run);
    }

    /// <summary>True when a finished run already dealt with this snapshot, so an unchanged document needs no work.</summary>
    private async Task<bool> SettledAsync(string org, string source, string snapshot, CancellationToken ct)
    {
        var last = await tenancy.RunAsync(org, db => db.Set<RunRow>().Where(r => r.OrganizationId == org && r.SourceId == source && r.SnapshotId != null && r.State != "Failed").OrderByDescending(r => r.StartedAt).Select(r => new { r.SnapshotId, r.Summary }).FirstOrDefaultAsync(ct), ct);
        return last is null ? (await sources.SnapshotAsync(org, snapshot, ct)).Number == 1 : last.SnapshotId == snapshot && last.Summary?.StartsWith("Held", StringComparison.Ordinal) != true;
    }
    private Task<DateTimeOffset?> HeldSinceAsync(string org, string source, string snapshot, CancellationToken ct) => tenancy.RunAsync(org, db => db.Set<RunRow>().Where(r => r.OrganizationId == org && r.SourceId == source && r.SnapshotId == snapshot && r.Summary!.StartsWith("Held")).MinAsync(r => (DateTimeOffset?)r.StartedAt, ct), ct);
    private static RunInfo Info(RunRow r) => new(r.Id, r.SourceId, r.Trigger, r.State, r.Code, r.Summary, r.StartedAt, r.FinishedAt);
    public Task<IReadOnlyList<RunInfo>> RunsAsync(string org, string sourceId, CancellationToken ct) => tenancy.RunAsync(org, async db => (IReadOnlyList<RunInfo>)[.. (await db.Set<RunRow>().AsNoTracking().Where(r => r.OrganizationId == org && r.SourceId == sourceId).OrderByDescending(r => r.StartedAt).Take(30).ToListAsync(ct)).Select(Info)], ct);
}
