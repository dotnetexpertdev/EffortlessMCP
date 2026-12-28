using System.Collections.Concurrent;
using System.Threading.Channels;
using EffortlessMCP.Features.Observability.Contracts;
using EffortlessMCP.Features.Organizations.Data;
using EffortlessMCP.Shared;
using EffortlessMCP.Shared.Data;
using Microsoft.EntityFrameworkCore;

namespace EffortlessMCP.Features.Organizations.Contracts;

public sealed record CapturedCall(string CorrelationId, string Tool, string Arguments, DateTimeOffset At, DateTimeOffset ExpiresAt);

/// <summary>
/// Keeps the inputs of calls for a limited time, for fault finding outside production. It ends by the clock: nobody has to switch it off.
/// The calling side removes sensitive fields before anything arrives here.
/// </summary>
public sealed class CaptureService(Tenancy tenancy, TimeProvider time, ILogger<CaptureService> log) : BackgroundService, IArgumentCapture
{
    public const int MaxHours = 24, MaxRows = 5000;
    /// <summary>How long a record stays after the capture has ended.</summary>
    public static readonly TimeSpan Kept = TimeSpan.FromHours(24), Notice = TimeSpan.FromDays(7);
    private sealed record Window(string Org, string Env, DateTimeOffset Until, IReadOnlyCollection<string> Hide);
    private sealed record Item(Window Window, string CorrelationId, string Tool, string Arguments, DateTimeOffset At);
    private readonly ConcurrentDictionary<string, Window> _open = new(StringComparer.Ordinal);
    private readonly Channel<Item> _queue = Channel.CreateBounded<Item>(new BoundedChannelOptions(500) { FullMode = BoundedChannelFullMode.DropWrite, SingleReader = true });

    public Task StartAsync(Actor a, string environmentId, int hours, IReadOnlyList<string>? hide, CancellationToken ct) => tenancy.RunAsync(a.OrganizationId, async db =>
    {
        var e = await RowAsync(db, a.OrganizationId, environmentId, ct); Permissions.Demand(a, Act.CaptureInputs, e.Type);
        if (e.Type == "Production") throw new CodedException("POLICY_DENIED", "The inputs of calls are never kept in Production.", "Repeat the problem in Development or Staging.");
        if (e.Delivery != "hosted") throw new CodedException("CONFLICT", "This environment runs on your own computer. Its call data stays there.");
        if (hours is < 1 or > MaxHours) throw new CodedException("INPUT_INVALID", "Choose 1 to 24 hours."); if (hide?.Count > 50 || hide?.Any(h => h.Length > 100) == true) throw new CodedException("INPUT_INVALID", "Name up to 50 more fields.");
        e.CaptureUntil = time.GetUtcNow().AddHours(hours); e.CaptureBy = a.Id; e.CaptureHide = [.. hide ?? []]; e.CaptureEnded = false; log.Audited("capture.start", environmentId, a.Id, a.OrganizationId);
    }, ct);

    public Task StopAsync(Actor a, string environmentId, CancellationToken ct) => tenancy.RunAsync(a.OrganizationId, async db =>
    {
        var e = await RowAsync(db, a.OrganizationId, environmentId, ct); Permissions.Demand(a, Act.CaptureInputs, e.Type); var now = time.GetUtcNow(); if (e.CaptureUntil > now) { e.CaptureUntil = now; e.CaptureEnded = true; }
        await db.Set<CapturedCallRow>().Where(c => c.OrganizationId == a.OrganizationId && c.EnvironmentId == environmentId).ExecuteDeleteAsync(ct); log.Audited("capture.stop", environmentId, a.Id, a.OrganizationId);
    }, ct);

    public Task<IReadOnlyList<CapturedCall>> RowsAsync(Actor a, string environmentId, int max, CancellationToken ct) => tenancy.RunAsync(a.OrganizationId, async db =>
    {
        Permissions.Demand(a, Act.CaptureInputs); var now = time.GetUtcNow();
        return (IReadOnlyList<CapturedCall>)await db.Set<CapturedCallRow>().AsNoTracking().Where(c => c.OrganizationId == a.OrganizationId && c.EnvironmentId == environmentId && c.ExpiresAt > now).OrderByDescending(c => c.At).Take(max).Select(c => new CapturedCall(c.CorrelationId, c.Tool, c.Arguments, c.At, c.ExpiresAt)).ToListAsync(ct);
    }, ct);

    /// <summary>Called for every environment every few seconds: opens and closes the window in this process, notes its end once and deletes what has expired.</summary>
    public async Task TendAsync(PlatformDb db, EnvironmentInfo e, string key, CancellationToken ct)
    {
        if (e.CaptureUntil is not { } until) { _open.TryRemove(key, out _); return; }
        var now = time.GetUtcNow(); var row = await RowAsync(db, e.OrganizationId, e.Id, ct);
        await db.Set<CapturedCallRow>().Where(c => c.OrganizationId == e.OrganizationId && c.EnvironmentId == e.Id && c.ExpiresAt <= now).ExecuteDeleteAsync(ct);
        if (until > now && e.Delivery == "hosted") { _open[key] = new(e.OrganizationId, e.Id, until, row.CaptureHide); return; }
        _open.TryRemove(key, out _);
        if (await db.Set<EnvironmentRow>().Where(x => x.OrganizationId == e.OrganizationId && x.Id == e.Id && !x.CaptureEnded && x.CaptureUntil <= now).ExecuteUpdateAsync(s => s.SetProperty(x => x.CaptureEnded, true), ct) > 0) log.Audited("capture.ended", e.Id, "system", e.OrganizationId);
        if (now - until > Notice) await db.Set<EnvironmentRow>().Where(x => x.OrganizationId == e.OrganizationId && x.Id == e.Id && x.CaptureUntil == until).ExecuteUpdateAsync(s => s.SetProperty(x => x.CaptureUntil, (DateTimeOffset?)null), ct);
    }

    public IReadOnlyCollection<string>? Wanted(string environment) => _open.TryGetValue(environment, out var w) && w.Until > time.GetUtcNow() ? w.Hide : null;
    public void Keep(string environment, string correlationId, string tool, string arguments) { if (_open.TryGetValue(environment, out var w) && w.Until > time.GetUtcNow()) _queue.Writer.TryWrite(new(w, correlationId, tool, arguments, time.GetUtcNow())); }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await foreach (var i in _queue.Reader.ReadAllAsync(stoppingToken))
                try
                {
                    var expires = i.Window.Until + Kept;
                    // The conditions are asked again here, so a window that was closed in the meantime takes nothing.
                    await tenancy.RunAsync(i.Window.Org, db => db.Database.ExecuteSqlAsync($"""
                        insert into organizations.captured_call (organization_id, environment_id, correlation_id, tool, arguments, at, expires_at)
                        select e.organization_id, e.id, {i.CorrelationId}, {i.Tool}, {i.Arguments}, {i.At}, {expires} from organizations.environment e
                        where e.organization_id = {i.Window.Org} and e.id = {i.Window.Env} and e.type <> 'Production' and e.capture_until >= {i.At} and not e.capture_ended
                          and (select count(*) from organizations.captured_call c where c.organization_id = e.organization_id and c.environment_id = e.id) < {MaxRows}
                        on conflict do nothing
                        """, stoppingToken), stoppingToken);
                }
                catch (Exception e) when (e is not OperationCanceledException) { log.EventLost(i.CorrelationId); }
        }
        catch (OperationCanceledException) { }
    }

    private static async Task<EnvironmentRow> RowAsync(PlatformDb db, string org, string id, CancellationToken ct) => await db.Set<EnvironmentRow>().SingleOrDefaultAsync(x => x.OrganizationId == org && x.Id == id, ct) ?? throw Tenancy.NotFound();
}
