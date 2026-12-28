using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using EffortlessMCP.Features.Credentials.Contracts;
using EffortlessMCP.Features.Guard.Data;
using EffortlessMCP.Features.HttpExecution.Contracts;
using EffortlessMCP.Features.McpRuntime.Contracts;
using EffortlessMCP.Features.Observability.Contracts;
using EffortlessMCP.Features.Organizations.Contracts;
using EffortlessMCP.Features.Security.Contracts;
using EffortlessMCP.Features.ToolRegistry.Contracts;
using EffortlessMCP.Shared;
using EffortlessMCP.Shared.Data;
using Microsoft.EntityFrameworkCore;

namespace EffortlessMCP.Features.Guard.Contracts;

public sealed record ShownRequest(string Method, string Address, IReadOnlyList<KeyValuePair<string, string>> Headers, string? Body);
public sealed record WaitingCall(string Id, string Tool, string Risk, string Caller, DateTimeOffset At, DateTimeOffset ExpiresAt, ShownRequest? Request);
public sealed record DecidedCall(string Tool, string Caller, string State, string? By, DateTimeOffset? At);
public sealed record AuditedCall(DateTimeOffset At, string Tool, string Risk, string Caller, string Kind, string Origin, string Outcome, string? Code, int? Status, int Attempts, long Milliseconds, int Release, string? ApprovedBy, string Reference);

/// <summary>Calls that wait for a person, the rules of each environment, and the lasting record of calls.</summary>
public sealed class GuardService(Tenancy tenancy, IKeyService keys, RecentInvocations recent, EndpointOptions endpoint, TimeProvider time, ILogger<GuardService> log) : BackgroundService, ICallGuard, IInvocationSink
{
    /// <summary>Many AI applications give up after a minute, so the answer comes well before that.</summary>
    public static readonly TimeSpan Wait = TimeSpan.FromSeconds(40), Open = TimeSpan.FromMinutes(15), Usable = TimeSpan.FromMinutes(10), Refused = TimeSpan.FromMinutes(10), Kept = TimeSpan.FromDays(90);
    public const int MaxPending = 100, MaxWaiting = 20;
    private sealed record Known(string Org, string Env, GuardSettings Rules, IReadOnlyDictionary<string, string> People);
    private readonly ConcurrentDictionary<string, Known> _known = new(StringComparer.Ordinal); private readonly ConcurrentDictionary<string, int> _waiting = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, TaskCompletionSource> _signals = new(StringComparer.Ordinal);
    private readonly Channel<InvocationRecord> _queue = Channel.CreateBounded<InvocationRecord>(new BoundedChannelOptions(5000) { FullMode = BoundedChannelFullMode.Wait, SingleReader = true });

    /// <param name="people">Key ID to person. Null keeps what is known.</param>
    public void Keep(string key, EnvironmentInfo e, IReadOnlyDictionary<string, string>? people = null) => _known.AddOrUpdate(key, _ => new(e.OrganizationId, e.Id, e.Rules, people ?? new Dictionary<string, string>()), (_, k) => new(e.OrganizationId, e.Id, e.Rules, people ?? k.People));
    /// <summary>For a caller whose copy of the environment may be older than the rules in use.</summary>
    public void Meet(string key, EnvironmentInfo e) { if (!_known.ContainsKey(key)) _known.TryAdd(key, new(e.OrganizationId, e.Id, e.Rules, new Dictionary<string, string>())); }
    public GuardSettings Settings(string environment) => _known.TryGetValue(environment, out var k) ? k.Rules : GuardSettings.None;
    public string? PersonOf(string environment, string principalId) => principalId.StartsWith("portal:", StringComparison.Ordinal) ? principalId[7..] : principalId.StartsWith("key:", StringComparison.Ordinal) && _known.TryGetValue(environment, out var k) ? k.People.GetValueOrDefault(principalId[4..]) : null;
    public string Link(string environment, string page) => $"{endpoint.BaseUrl?.TrimEnd('/')}/o/{environment}/{page}";

    // ---- waiting for a person ----
    private static ShownRequest Shown(BuiltRequest r) => new(r.Method, r.Address, [.. r.Headers.Where(h => h.Key != RequestBuilder.CorrelationHeader)], r.Body is null ? null : Encoding.UTF8.GetString(r.Body));
    private static byte[] Context(string org, string id) => Encoding.UTF8.GetBytes($"effortlessmcp-approval|{org}|{id}");

    public async Task<GuardAnswer> AskAsync(string environment, ToolDefinition tool, Principal principal, BuiltRequest request, CancellationToken ct)
    {
        var k = _known[environment]; var shown = Shown(request); var hash = JsonText.CanonicalHash(new { principal = principal.Id, tool = tool.ToolId, shown }); var person = PersonOf(environment, principal.Id);
        var until = time.GetUtcNow() + Wait; var mine = _waiting.AddOrUpdate(environment, 1, (_, n) => n + 1);
        try
        {
            while (true)
            {
                var (a, id) = await StepAsync(k, hash, tool, principal, person, shown, ct); if (a.State != "pending" || mine > MaxWaiting || time.GetUtcNow() >= until) return a;
                // The decision may be made in another process, so the database is asked again as well.
                var signal = _signals.GetOrAdd(id!, _ => new(TaskCreationOptions.RunContinuationsAsynchronously)); await Task.WhenAny(signal.Task, Task.Delay(TimeSpan.FromSeconds(2), time, ct)); ct.ThrowIfCancellationRequested();
            }
        }
        finally { _waiting.AddOrUpdate(environment, 0, (_, n) => n - 1); }
    }

    private Task<(GuardAnswer Answer, string? Id)> StepAsync(Known k, string hash, ToolDefinition tool, Principal principal, string? person, ShownRequest shown, CancellationToken ct) => tenancy.RunAsync<(GuardAnswer Answer, string? Id)>(k.Org, async db =>
    {
        // Two identical calls at the same moment must not both use one decision, or make two questions.
        await db.Database.ExecuteSqlAsync($"select pg_advisory_xact_lock(hashtextextended({k.Env + hash}, 17))", ct); var now = time.GetUtcNow();
        var row = await db.Set<ApprovalRow>().Where(a => a.OrganizationId == k.Org && a.EnvironmentId == k.Env && a.Hash == hash && a.State != "Used" && a.ExpiresAt > now).OrderByDescending(a => a.CreatedAt).FirstOrDefaultAsync(ct);
        if (row is { State: "Approved" }) { row.State = "Used"; return (new GuardAnswer("approved", row.DecidedBy), row.Id); }
        if (row is { State: "Denied" }) return (new GuardAnswer("denied", row.DecidedBy), row.Id);
        if (row is not null) return (new GuardAnswer("pending"), row.Id);
        if (await db.Set<ApprovalRow>().CountAsync(a => a.OrganizationId == k.Org && a.EnvironmentId == k.Env && a.State == "Pending" && a.ExpiresAt > now, ct) >= MaxPending) return (new GuardAnswer("full"), null);
        var id = Ids.New("apr"); db.Add(new ApprovalRow { OrganizationId = k.Org, Id = id, EnvironmentId = k.Env, Hash = hash, ToolId = tool.ToolId, ToolName = tool.Name, Risk = tool.Risk, PrincipalId = principal.Id, Person = person, CreatedAt = now, ExpiresAt = now + Open, Sealed = await keys.WrapAsync(JsonSerializer.SerializeToUtf8Bytes(shown, JsonText.Web), Context(k.Org, id), ct) });
        return (new GuardAnswer("pending"), id);
    }, ct);

    public Task<(IReadOnlyList<WaitingCall> Waiting, IReadOnlyList<DecidedCall> Decided)> ApprovalsAsync(Actor a, EnvironmentInfo env, CancellationToken ct) => tenancy.RunAsync(a.OrganizationId, async db =>
    {
        Permissions.Demand(a, Act.DecideCalls, env.Type); var now = time.GetUtcNow(); var all = db.Set<ApprovalRow>().AsNoTracking().Where(x => x.OrganizationId == a.OrganizationId && x.EnvironmentId == env.Id); var list = new List<WaitingCall>();
        foreach (var r in await all.Where(x => x.State == "Pending" && x.ExpiresAt > now).OrderBy(x => x.CreatedAt).ToListAsync(ct)) list.Add(new(r.Id, r.ToolName, r.Risk, r.Person ?? r.PrincipalId, r.CreatedAt, r.ExpiresAt, r.Sealed is null ? null : JsonSerializer.Deserialize<ShownRequest>(await keys.UnwrapAsync(r.Sealed, Context(a.OrganizationId, r.Id), ct), JsonText.Web)));
        var done = await all.Where(x => x.DecidedAt != null).OrderByDescending(x => x.DecidedAt).Take(20).Select(x => new DecidedCall(x.ToolName, x.Person ?? x.PrincipalId, x.State, x.DecidedBy, x.DecidedAt)).ToListAsync(ct);
        return ((IReadOnlyList<WaitingCall>)list, (IReadOnlyList<DecidedCall>)done);
    }, ct);

    public Task<int> WaitingCountAsync(Actor a, EnvironmentInfo env, CancellationToken ct) { var now = time.GetUtcNow(); return Permissions.Allows(a.Role, Act.DecideCalls, env.Type) ? tenancy.RunAsync(a.OrganizationId, db => db.Set<ApprovalRow>().CountAsync(x => x.OrganizationId == a.OrganizationId && x.EnvironmentId == env.Id && x.State == "Pending" && x.ExpiresAt > now, ct), ct) : Task.FromResult(0); }

    public async Task DecideAsync(Actor a, EnvironmentInfo env, string id, bool allow, CancellationToken ct)
    {
        Permissions.Demand(a, Act.DecideCalls, env.Type); var now = time.GetUtcNow(); var state = allow ? "Approved" : "Denied"; var ends = now + (allow ? Usable : Refused);
        var n = await tenancy.RunAsync(a.OrganizationId, db => db.Set<ApprovalRow>().Where(x => x.OrganizationId == a.OrganizationId && x.EnvironmentId == env.Id && x.Id == id && x.State == "Pending" && x.ExpiresAt > now).ExecuteUpdateAsync(s => s.SetProperty(x => x.State, state).SetProperty(x => x.DecidedBy, a.Id).SetProperty(x => x.DecidedAt, now).SetProperty(x => x.ExpiresAt, ends).SetProperty(x => x.Sealed, (byte[]?)null), ct), ct);
        if (n == 0) throw new CodedException("CONFLICT", "This call was decided already, or it has expired."); log.Audited(allow ? "call.approve" : "call.deny", id, a.Id, a.OrganizationId); if (_signals.TryRemove(id, out var s)) s.TrySetResult();
    }

    // ---- the lasting record ----
    public void Record(InvocationRecord record) { recent.Record(record); if (!_queue.Writer.TryWrite(record)) log.EventLost(record.CorrelationId); }

    public Task<IReadOnlyList<AuditedCall>> CallsAsync(Actor a, EnvironmentInfo env, DateTimeOffset from, DateTimeOffset to, int max, CancellationToken ct) => tenancy.RunAsync(a.OrganizationId, async db =>
    {
        Permissions.Demand(a, Act.ViewInvocations, env.Type);
        return (IReadOnlyList<AuditedCall>)await db.Set<CallRow>().AsNoTracking().Where(c => c.OrganizationId == a.OrganizationId && c.EnvironmentId == env.Id && c.At >= from && c.At < to).OrderByDescending(c => c.At).Take(max)
            .Select(c => new AuditedCall(c.At, c.ToolName, c.Risk, c.Person ?? c.PrincipalId, c.PrincipalKind, c.Origin, c.Outcome, c.Code, c.BackendStatus, c.Attempts, c.Milliseconds, c.Release, c.ApprovedBy, c.Id)).ToListAsync(ct);
    }, ct);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // Writing goes on for a few seconds after a stop, so that the last calls are kept as well.
        var swept = DateTimeOffset.MinValue; using var last = new CancellationTokenSource(); using var _ = stoppingToken.Register(() => { _queue.Writer.TryComplete(); last.CancelAfter(TimeSpan.FromSeconds(8)); });
        try
        {
            while (await _queue.Reader.WaitToReadAsync(last.Token))
            {
                var batch = new List<InvocationRecord>(); while (batch.Count < 200 && _queue.Reader.TryRead(out var r)) batch.Add(r);
                foreach (var g in batch.GroupBy(r => Snapshot.KeyOf(r.Organization, r.Project, r.Environment)))
                {
                    if (!_known.TryGetValue(g.Key, out var k)) { foreach (var r in g) log.EventLost(r.CorrelationId); continue; }
                    for (var attempt = 1; ; attempt++)
                        try
                        {
                            await tenancy.RunAsync(k.Org, db => { db.AddRange(g.Select(r => new CallRow { OrganizationId = k.Org, Id = r.CorrelationId, EnvironmentId = k.Env, At = r.At, ToolId = r.ToolId, ToolName = r.ToolName, Risk = r.Risk, PrincipalId = r.PrincipalId, PrincipalKind = r.PrincipalKind, Person = PersonOf(g.Key, r.PrincipalId), Origin = r.Origin, Outcome = r.Outcome, Code = r.Code, BackendStatus = r.BackendStatus, Attempts = r.Attempts, Milliseconds = r.Milliseconds, Release = r.Release, ApprovedBy = r.ApprovedBy })); return Task.CompletedTask; }, last.Token); break;
                        }
                        catch (Exception) { if (attempt == 5 || last.IsCancellationRequested) { foreach (var r in g) log.EventLost(r.CorrelationId); break; } await Task.Delay(TimeSpan.FromSeconds(attempt), CancellationToken.None); }
                }
                if (!stoppingToken.IsCancellationRequested && time.GetUtcNow() - swept > TimeSpan.FromHours(1)) { swept = time.GetUtcNow(); await SweepAsync(stoppingToken); }
            }
        }
        catch (OperationCanceledException) { }
        while (_queue.Reader.TryRead(out var r)) log.EventLost(r.CorrelationId);
    }

    private async Task SweepAsync(CancellationToken ct)
    {
        foreach (var o in _known.Values.Select(k => k.Org).Distinct())
            try
            {
                var old = time.GetUtcNow() - Kept; var now = time.GetUtcNow();
                await tenancy.RunAsync(o, async db =>
                {
                    await db.Set<CallRow>().Where(c => c.OrganizationId == o && c.At < old).ExecuteDeleteAsync(ct); await db.Set<ApprovalRow>().Where(c => c.OrganizationId == o && c.CreatedAt < old).ExecuteDeleteAsync(ct);
                    await db.Set<ApprovalRow>().Where(c => c.OrganizationId == o && c.ExpiresAt < now && c.Sealed != null).ExecuteUpdateAsync(s => s.SetProperty(x => x.Sealed, (byte[]?)null), ct);
                }, ct);
            }
            catch (Exception e) when (e is not OperationCanceledException) { log.NotReady("BACKEND_UNAVAILABLE", e.GetType().Name); }
        foreach (var s in _signals.Where(s => s.Value.Task.IsCompleted || _signals.Count > 1000)) _signals.TryRemove(s);
    }
}
