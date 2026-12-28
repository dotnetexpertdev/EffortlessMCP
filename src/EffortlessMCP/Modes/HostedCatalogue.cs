using System.Collections.Concurrent;
using EffortlessMCP.Features.Credentials.Contracts;
using EffortlessMCP.Features.Guard.Contracts;
using EffortlessMCP.Features.McpRuntime.Contracts;
using EffortlessMCP.Features.Observability.Contracts;
using EffortlessMCP.Features.Organizations.Contracts;
using EffortlessMCP.Features.RuntimeFleet.Contracts;
using EffortlessMCP.Features.ToolRegistry.Contracts;
using EffortlessMCP.Shared.Data;
using Microsoft.EntityFrameworkCore;

namespace EffortlessMCP.Modes;

/// <summary>Keeps every hosted environment's release and access limits in memory. Calls never read the database for them.</summary>
public sealed class HostedCatalogue : BackgroundService
{
    private sealed record Loaded(string Key, string? ReleaseId, string AccessHash, DateTimeOffset Seen, EnvironmentAccess Access);
    private static readonly TimeSpan Poll = TimeSpan.FromSeconds(3), MaxAge = TimeSpan.FromMinutes(15);
    private readonly Tenancy _tenancy; private readonly CatalogueService _catalogue; private readonly FleetService _fleet; private readonly CatalogueHost _host; private readonly TimeProvider _time; private readonly CaptureService _capture; private readonly GuardService _guard; private readonly ILogger<HostedCatalogue> _log;
    private readonly ConcurrentDictionary<(string Org, string Env), Loaded> _loaded = new(); private readonly ConcurrentDictionary<string, (string Org, string Env)> _ids = new(StringComparer.Ordinal); private readonly SemaphoreSlim _wake = new(0);
    public bool Ready { get; private set; }
    /// <summary>Complete passes in which an environment could not be loaded. After ten, about half a minute, the others no longer wait for it.</summary>
    private int _passes;

    public HostedCatalogue(Tenancy tenancy, CatalogueService catalogue, FleetService fleet, CatalogueHost host, Vault vault, CaptureService capture, GuardService guard, TimeProvider time, ILogger<HostedCatalogue> log)
    {
        _tenancy = tenancy; _catalogue = catalogue; _fleet = fleet; _host = host; _capture = capture; _guard = guard; _time = time; _log = log; host.Starting = true;
        catalogue.Changed += (_, _) => _wake.Release(); fleet.Changed += (_, _) => _wake.Release();
        catalogue.SecretOrigins = async (org, env, ct) => (await vault.StatusAsync(org, env, ct)).ToDictionary(x => x.Key, x => x.Value.Origin);
        vault.OrganizationIdOf = slug => _ids.FirstOrDefault(x => x.Key.StartsWith(slug + "/", StringComparison.Ordinal)).Value.Org;
        vault.EnvironmentIdOf = (o, p, e) => _ids.TryGetValue(Snapshot.KeyOf(o, p, e), out var x) ? x.Env : null;
    }
    /// <summary>Lets a test call find the environment before its first release.</summary>
    /// <param name="rules">The caller has just saved the rules, so they are the newest.</param>
    public void Know(EnvironmentInfo e, bool rules = false) { var key = Snapshot.KeyOf(e.OrganizationSlug, e.ProjectSlug, e.Slug); _ids[key] = (e.OrganizationId, e.Id); if (rules) _guard.Keep(key, e); else _guard.Meet(key, e); }
    public void Wake() => _wake.Release();

    private sealed record Row(string OrganizationId, string EnvironmentId);
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                var all = true;
                foreach (var r in await _tenancy.PlatformAsync(db => db.Database.SqlQuery<Row>($"select organization_id as \"OrganizationId\", environment_id as \"EnvironmentId\" from scan.environments()").ToListAsync(stoppingToken), stoppingToken))
                    try { await LoadAsync(r.OrganizationId, r.EnvironmentId, stoppingToken); } catch (EffortlessMCP.Shared.CodedException e) { _log.ReleaseRefused(0, r.EnvironmentId, e.Code); }
                    catch (Exception e) when (e is not OperationCanceledException || !stoppingToken.IsCancellationRequested) { _log.ReleaseRefused(0, r.EnvironmentId, e.GetType().Name); all &= !Lost(e); } // one bad environment does not stop the others
                if (all || ++_passes >= 10) { Ready = true; _host.Starting = false; } // without the database nobody knows yet what exists
            }
            catch (Exception e) when (e is not OperationCanceledException || !stoppingToken.IsCancellationRequested) { _log.NotReady("BACKEND_UNAVAILABLE", e.GetType().Name); }
            foreach (var l in _loaded.Values) if (_time.GetUtcNow() - l.Seen > MaxAge) _host.SetAccess(l.Key, new AccessView(l.Access, trustworthy: false)); // too old to know what was revoked
            try { await _wake.WaitAsync(Poll, stoppingToken); while (_wake.Wait(0, CancellationToken.None)) { } } catch (OperationCanceledException) { return; }
        }
    }

    /// <summary>True when the database could not be reached. A database that refuses one environment's data answers, and must not keep all the others waiting.</summary>
    public static bool Lost(Exception? e) { for (; e is not null; e = e.InnerException) { if (e is Npgsql.PostgresException p) return p.IsTransient; if (e is Npgsql.NpgsqlException or System.Net.Sockets.SocketException or TimeoutException or IOException) return true; } return false; }
    private Task LoadAsync(string org, string env, CancellationToken ct) => _tenancy.RunAsync(org, async db =>
    {
        var info = await OrganizationService.FindAsync(db, org, env, ct); var key = Snapshot.KeyOf(info.OrganizationSlug, info.ProjectSlug, info.Slug); _ids[key] = (org, env); _loaded.TryGetValue((org, env), out var had); await _capture.TendAsync(db, info, key, ct); _guard.Keep(key, info, await FleetService.PeopleAsync(db, org, env, ct));
        if (info.Delivery != "hosted") { _host.Remove(key); _loaded.TryRemove((org, env), out _); return; }
        var id = await CatalogueService.ActiveIdAsync(db, org, env, ct); var access = await _fleet.AccessAsync(db, org, env, 0, ct); var hash = EffortlessMCP.Shared.JsonText.CanonicalHash(access);
        if (had?.ReleaseId != id && await _catalogue.ActiveAsync(db, org, env, ct) is { } a) { _host.SetAccess(key, new AccessView(access)); /* first, so that a stop or a revoked key counts even if the release cannot be used */ _host.Activate(a.Content, new AccessView(access), key); _log.ReleaseActive(a.Info.Number, env, a.Info.Tools); }
        else if (had is null || had.AccessHash != hash || _time.GetUtcNow() - had.Seen > MaxAge) _host.SetAccess(key, new AccessView(access));
        _loaded[(org, env)] = new(key, id, hash, _time.GetUtcNow(), access);
    }, ct);
    public override void Dispose() { _wake.Dispose(); base.Dispose(); }
}
