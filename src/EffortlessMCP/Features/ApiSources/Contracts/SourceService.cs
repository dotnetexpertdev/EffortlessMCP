using System.IO.Compression;
using System.Text.Json;
using EffortlessMCP.Features.ApiSources.Data;
using EffortlessMCP.Features.Observability.Contracts;
using EffortlessMCP.Features.Organizations.Contracts;
using EffortlessMCP.Shared;
using EffortlessMCP.Shared.Data;
using Microsoft.EntityFrameworkCore;

namespace EffortlessMCP.Features.ApiSources.Contracts;

public sealed record SourceInfo(string Id, string ProjectId, string Name, string Kind, string? Address, int IntervalSeconds, string? LatestSnapshotId, int Snapshots, DateTimeOffset? LastCheckAt, DateTimeOffset? LastSuccessAt, string? LastState, string? LastCode, int Failures);
/// <param name="Address">Query values are masked.</param>
public sealed record SnapshotOrigin(string? Address, DateTimeOffset FetchedAt, string? ETag, string? LastModified, string By, string ImporterVersion, string? ContentType);
public sealed record SnapshotInfo(string Id, string SourceId, int Number, string RawHash, string CanonicalHash, SnapshotOrigin Origin, ImportReport Report, string? NewerSnapshotId);
public sealed record ImportOutcome(string SourceId, string? SnapshotId, bool Changed);

/// <summary>Sources and their snapshots. A snapshot keeps the exact bytes and never changes.</summary>
public sealed class SourceService(Tenancy tenancy, SpecFetcher fetcher, TimeProvider time, ILogger<SourceService> log)
{
    private static readonly SemaphoreSlim One = new(1); // a large import needs hundreds of MiB of memory
    private static readonly TimeSpan ImportLimit = TimeSpan.FromSeconds(60), BuildLimit = TimeSpan.FromSeconds(30);
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, SemaphoreSlim> Turn = new(StringComparer.Ordinal); // one import at a time for each organisation
    private sealed record StoredFile(string Uri, string Hash, byte[] Bytes);

    /// <summary>The description behind a link that may be a page about the API, and the name that the API gives itself.</summary>
    public async Task<(string Address, string? Title)> FindAsync(Actor a, string address, CancellationToken ct) { Demand(a, true); var uri = SpecFetcher.Address(address); Permissions.DemandPort(a, uri); var (found, title) = await fetcher.FindAsync(uri, ct); return (found.AbsoluteUri, title is null ? null : UntrustedText.Clean(title, 100).Text); }

    public async Task<ImportOutcome> ImportAddressAsync(Actor a, string projectId, string address, bool permission, CancellationToken ct)
    {
        Demand(a, permission); var uri = SpecFetcher.Address(address); Permissions.DemandPort(a, uri); await ProjectAsync(a.OrganizationId, projectId, ct);
        var f = await fetcher.GetAsync(uri, null, null, ct);
        return await StoreAsync(a.OrganizationId, a.Id, projectId, null, uri.Host, "url", uri.AbsoluteUri, f, ct);
    }

    public async Task<ImportOutcome> ImportFileAsync(Actor a, string projectId, string? sourceId, string? fileName, byte[] bytes, bool permission, CancellationToken ct)
    {
        Demand(a, permission); if (bytes.Length > SpecLimits.MaxBytes) throw new CodedException("SPEC_TOO_LARGE", "The document is larger than 10 MiB."); await ProjectAsync(a.OrganizationId, projectId, ct);
        return await StoreAsync(a.OrganizationId, a.Id, projectId, sourceId, UntrustedText.Clean(fileName ?? "", 255).Text is { Length: > 0 } n ? n : "Uploaded document", "file", null, new(bytes, new Uri("upload:file"), null, null, null), ct);
    }

    private static void Demand(Actor a, bool permission) { Permissions.Demand(a, Act.EditDraft); if (!permission) throw new CodedException("INPUT_INVALID", "Confirm that you are allowed to use this API."); }
    private Task ProjectAsync(string org, string projectId, CancellationToken ct) => tenancy.RunAsync(org, async db => { if (!await db.Database.SqlQuery<int>($"select count(*)::int as \"Value\" from organizations.project where organization_id = {org} and id = {projectId}").AnyAsync(n => n == 1, ct)) throw Tenancy.NotFound(); }, ct);

    /// <summary>One scheduled check. Validators are stored only after the whole document was received and processed.</summary>
    public async Task<ImportOutcome> CheckAsync(string org, string sourceId, CancellationToken ct)
    {
        var s = await tenancy.RunAsync(org, db => db.Set<SourceRow>().AsNoTracking().SingleOrDefaultAsync(x => x.OrganizationId == org && x.Id == sourceId, ct), ct) ?? throw Tenancy.NotFound();
        if (s.Address is null) throw new CodedException("CONFLICT", "An uploaded document cannot be fetched again.", "Upload the new version.");
        // After an upgrade with new import rules, the document is fetched whole even if it did not change.
        var current = await tenancy.RunAsync(org, db => db.Set<SnapshotRow>().Where(x => x.OrganizationId == org && x.SourceId == sourceId).OrderByDescending(x => x.Number).Select(x => x.RulesVersion).FirstOrDefaultAsync(ct), ct) == Importer.RulesVersion;
        var f = await fetcher.GetAsync(new Uri(s.Address), current ? s.Etag : null, current ? s.LastModified : null, ct);
        if (f.Bytes is not null) return await StoreAsync(org, "sync", s.ProjectId, sourceId, s.Name, "url", s.Address, f, ct);
        // "Not modified" is a check as well, so it is recorded with the snapshot that is still current.
        var latest = await LatestAsync(org, sourceId, ct); if (latest is not null) await tenancy.RunAsync(org, db => { db.Add(new CheckRow { OrganizationId = org, SnapshotId = latest, CheckedAt = time.GetUtcNow() }); return Task.CompletedTask; }, ct);
        return new(sourceId, latest, false);
    }

    private async Task<ImportOutcome> StoreAsync(string org, string by, string projectId, string? sourceId, string name, string kind, string? address, Fetched f, CancellationToken ct)
    {
        var hash = JsonText.Hash(f.Bytes); var now = time.GetUtcNow(); var baseUri = kind == "url" ? f.Address : null;
        var approved = sourceId is null ? [] : await tenancy.RunAsync(org, db => db.Set<SourceRow>().Where(s => s.OrganizationId == org && s.Id == sourceId).Select(s => s.ApprovedOrigins).SingleOrDefaultAsync(ct), ct) ?? throw Tenancy.NotFound();
        var turn = Turn.GetOrAdd(org, _ => new(1)); await turn.WaitAsync(ct); var held = false;
        try
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct); limit.CancelAfter(ImportLimit);
            using var set = await LoadAsync(f.Bytes!, baseUri, approved.ToHashSet(StringComparer.Ordinal), baseUri is null ? null : async (u, c) => (await fetcher.GetAsync(u, null, null, c)).Bytes!, limit.Token, ct);
            await One.WaitAsync(ct); held = true;
            // With referenced files, one hash stands for all of them.
            hash = Whole([.. set.Files.Select(x => x.Hash)]);
            if (sourceId is not null && await tenancy.RunAsync(org, async db =>
                {
                    var had = await db.Set<SnapshotRow>().Where(x => x.OrganizationId == org && x.SourceId == sourceId && x.RawHash == hash && x.RulesVersion == Importer.RulesVersion).Select(x => new { x.Id, x.Number }).SingleOrDefaultAsync(ct); if (had is null) return null;
                    var latest = await db.Set<SnapshotRow>().Where(x => x.OrganizationId == org && x.SourceId == sourceId).MaxAsync(x => x.Number, ct);
                    db.Add(new CheckRow { OrganizationId = org, SnapshotId = had.Id, CheckedAt = now }); var s = await db.Set<SourceRow>().SingleAsync(x => x.OrganizationId == org && x.Id == sourceId, ct); s.Etag = f.ETag; s.LastModified = f.LastModified;
                    if (had.Number != latest) s.ValidatedSnapshot = had.Id; // the API went back to an earlier version
                    return new ImportOutcome(sourceId, had.Id, false);
                }, ct) is { } same) return same;
            // Only one document is worked on at a time, so none may keep the turn from the others.
            using var work = CancellationTokenSource.CreateLinkedTokenSource(ct); work.CancelAfter(BuildLimit); ImportReport report;
            try { report = Importer.Build(set, (id, e) => log.InternalError(id, e.GetType().Name), null, work.Token); }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { throw new CodedException("SPEC_TOO_LARGE", $"The document takes longer than {BuildLimit.TotalSeconds:0} seconds to process.", "Split the API into several sources, or simplify its shared schemas."); } var snapshotId = Ids.New("snp");
            var files = Pack([.. set.Files.Select(x => new StoredFile(x.Uri, x.Hash, x.Bytes))]);
            var id = await tenancy.RunAsync(org, async db =>
            {
                SourceRow s;
                if (sourceId is null) db.Add(s = new() { OrganizationId = org, Id = Ids.New("src"), ProjectId = projectId, Name = report.Title is { Length: > 0 } t ? t[..Math.Min(t.Length, 100)] : name, Kind = kind, Address = address, PermissionBy = by, PermissionAt = now, NextCheckAt = kind == "url" ? now.AddSeconds(60 * (0.2 + Random.Shared.NextDouble())) : null });
                else s = await db.Set<SourceRow>().SingleOrDefaultAsync(x => x.OrganizationId == org && x.Id == sourceId, ct) ?? throw Tenancy.NotFound();
                s.Etag = f.ETag; s.LastModified = f.LastModified; s.LastSuccessAt = s.LastCheckAt = now; s.ValidatedSnapshot = snapshotId; await db.SaveChangesAsync(ct);
                var number = (await db.Set<SnapshotRow>().Where(x => x.OrganizationId == org && x.SourceId == s.Id).MaxAsync(x => (int?)x.Number, ct) ?? 0) + 1;
                db.Add(new SnapshotRow { OrganizationId = org, Id = snapshotId, SourceId = s.Id, Number = number, RawHash = hash, RulesVersion = Importer.RulesVersion, CanonicalHash = report.CanonicalHash, Files = files, CreatedAt = now, Report = JsonSerializer.Serialize(report with { Operations = [] }, JsonText.Web), Origin = JsonSerializer.Serialize(new SnapshotOrigin(address is null ? null : SpecFetcher.Mask(f.Address.AbsoluteUri), now, f.ETag, f.LastModified, by, $"{Importer.ModelVersion}.{Importer.RulesVersion}", f.ContentType), JsonText.Web) });
                await db.SaveChangesAsync(ct); db.Add(new CheckRow { OrganizationId = org, SnapshotId = snapshotId, CheckedAt = now });
                db.AddRange(report.Operations.Select((o, i) => new OperationRow { OrganizationId = org, SnapshotId = snapshotId, Key = o.Key, Position = i, Method = o.Method, Path = o.Path, Title = o.Operation?.Summary, Outcome = o.Outcome, Data = o.Operation is null ? null : JsonSerializer.Serialize(o.Operation, JsonText.Web), Findings = JsonSerializer.Serialize(o.Findings, JsonText.Web) }));
                return s.Id;
            }, ct);
            log.Imported(id, report.Supported, report.Warned, report.Excluded); log.Audited("source.import", id, by, org); return new(id, snapshotId, true);
        }
        finally { if (held) One.Release(); turn.Release(); }
    }

    private static async Task<SpecSet> LoadAsync(byte[] main, Uri? at, HashSet<string> approved, ReferenceFetcher? fetch, CancellationToken limit, CancellationToken caller)
    {
        try { return await SpecSet.LoadAsync(main, at, approved, fetch, limit, One); }
        catch (OperationCanceledException) when (!caller.IsCancellationRequested) { throw new CodedException("SPEC_UNREACHABLE", "The files that the document refers to did not arrive within 60 seconds.", "Upload one bundled document instead."); }
    }

    /// <summary>Deletes a snapshot that no release, tool or source uses. The database decides, in one transaction.</summary>
    public async Task RemoveAsync(Actor a, string snapshotId, CancellationToken ct)
    {
        Permissions.Demand(a, Act.ManageProjects, ""); var used = await tenancy.RunAsync(a.OrganizationId, async db => (await db.Database.SqlQuery<string>($"select api_sources.remove_snapshot({a.OrganizationId}, {snapshotId}) as \"Value\"").ToListAsync(ct))[0], ct);
        if (used == "missing") throw Tenancy.NotFound(); if (used.Length > 0) throw new CodedException("CONFLICT", $"This snapshot is used by {used}.", "It can be deleted when nothing uses it any more."); log.Audited("snapshot.delete", snapshotId, a.Id, a.OrganizationId);
    }

    private static string Whole(string[] hashes) => hashes.Length == 1 ? hashes[0] : JsonText.Hash(System.Text.Encoding.UTF8.GetBytes(string.Join('\n', hashes)));
    private static byte[] Pack(StoredFile[] files) { using var ms = new MemoryStream(); using (var z = new BrotliStream(ms, CompressionLevel.Fastest, true)) JsonSerializer.Serialize(z, files, JsonText.Web); return ms.ToArray(); }

    /// <summary>The stored bytes. If they no longer match their hash, the snapshot is marked as damaged and not used.</summary>
    public async Task<IReadOnlyList<SpecFile>> FilesAsync(string org, string snapshotId, CancellationToken ct)
    {
        var row = await tenancy.RunAsync(org, db => db.Set<SnapshotRow>().Where(s => s.OrganizationId == org && s.Id == snapshotId).Select(s => new { s.Files, s.RawHash }).SingleOrDefaultAsync(ct), ct) ?? throw Tenancy.NotFound(); var packed = row.Files; StoredFile[]? files = null;
        try { using var z = new BrotliStream(new MemoryStream(packed), CompressionMode.Decompress); files = JsonSerializer.Deserialize<StoredFile[]>(z, JsonText.Web); } catch (Exception e) when (e is JsonException or InvalidDataException or InvalidOperationException) { }
        if (files is not { Length: > 0 } || files.Any(f => JsonText.Hash(f.Bytes) != f.Hash) || Whole([.. files.Select(f => f.Hash)]) != row.RawHash) { await tenancy.RunAsync(org, db => { db.Add(new CheckRow { OrganizationId = org, SnapshotId = snapshotId, CheckedAt = time.GetUtcNow(), Damaged = true }); return Task.CompletedTask; }, ct); log.InternalError(snapshotId, "snapshot damaged"); throw new CodedException("SPEC_PARSE_FAILED", "The stored document is damaged and was not used.", "Import it again."); }
        return [.. files.Select(f => new SpecFile(f.Uri, f.Bytes, f.Hash))];
    }

    public Task<string?> LatestAsync(string org, string sourceId, CancellationToken ct) => tenancy.RunAsync(org, db => LatestAsync(db, org, sourceId, ct), ct);
    /// <summary>The snapshot that describes the API now. Usually the newest, or an earlier one if the API went back to it.</summary>
    public static Task<string?> LatestAsync(PlatformDb db, string org, string sourceId, CancellationToken ct) => db.Set<SourceRow>().Where(s => s.OrganizationId == org && s.Id == sourceId).Select(s => s.ValidatedSnapshot).SingleOrDefaultAsync(ct);

    public Task<IReadOnlyList<SourceInfo>> ListAsync(string org, string projectId, CancellationToken ct) => tenancy.RunAsync(org, async db =>
        (IReadOnlyList<SourceInfo>)[.. (await db.Set<SourceRow>().AsNoTracking().Where(s => s.OrganizationId == org && s.ProjectId == projectId).OrderBy(s => s.Name).Select(s => new { s, n = db.Set<SnapshotRow>().Count(x => x.OrganizationId == org && x.SourceId == s.Id) }).ToListAsync(ct)).Select(x => Info(x.s, x.n))], ct);
    private static SourceInfo Info(SourceRow s, int n) => new(s.Id, s.ProjectId, s.Name, s.Kind, s.Address is null ? null : SpecFetcher.Mask(s.Address), s.IntervalSeconds, s.ValidatedSnapshot, n, s.LastCheckAt, s.LastSuccessAt, s.LastState, s.LastCode, s.Failures);
    public static async Task<SourceInfo> FindAsync(PlatformDb db, string org, string sourceId, CancellationToken ct) => Info(await db.Set<SourceRow>().AsNoTracking().SingleOrDefaultAsync(s => s.OrganizationId == org && s.Id == sourceId, ct) ?? throw Tenancy.NotFound(), 0);
    /// <summary>The unmasked document address, for resolving relative server addresses.</summary>
    public static Task<string?> AddressAsync(PlatformDb db, string org, string sourceId, CancellationToken ct) => db.Set<SourceRow>().Where(s => s.OrganizationId == org && s.Id == sourceId).Select(s => s.Address).SingleOrDefaultAsync(ct);

    /// <summary>The snapshot after its stored bytes were compared with their hashes.</summary>
    public async Task<SnapshotInfo> VerifiedAsync(string org, string snapshotId, CancellationToken ct) { await FilesAsync(org, snapshotId, ct); return await SnapshotAsync(org, snapshotId, ct); }
    public Task<SnapshotInfo> SnapshotAsync(string org, string snapshotId, CancellationToken ct) => tenancy.RunAsync(org, db => SnapshotAsync(db, org, snapshotId, ct), ct);
    public static async Task<SnapshotInfo> SnapshotAsync(PlatformDb db, string org, string snapshotId, CancellationToken ct)
    {
        var s = await db.Set<SnapshotRow>().Where(x => x.OrganizationId == org && x.Id == snapshotId).Select(x => new { x.Id, x.SourceId, x.Number, x.RawHash, x.CanonicalHash, x.Origin, x.Report }).SingleOrDefaultAsync(ct) ?? throw Tenancy.NotFound();
        var ops = await db.Set<OperationRow>().AsNoTracking().Where(o => o.OrganizationId == org && o.SnapshotId == snapshotId).OrderBy(o => o.Position).ToListAsync(ct);
        var newer = await db.Set<SnapshotRow>().Where(x => x.OrganizationId == org && x.SourceId == s.SourceId && x.Number > s.Number).OrderByDescending(x => x.Number).Select(x => x.Id).FirstOrDefaultAsync(ct);
        var report = JsonSerializer.Deserialize<ImportReport>(s.Report, JsonText.Web)! with { Operations = [.. ops.Select(o => new ImportedOperation(o.Key, o.Method, o.Path, o.Outcome, o.Data is null ? null : JsonSerializer.Deserialize<Operation>(o.Data, JsonText.Web), JsonSerializer.Deserialize<Finding[]>(o.Findings, JsonText.Web)!))] };
        return new(s.Id, s.SourceId, s.Number, s.RawHash, s.CanonicalHash, JsonSerializer.Deserialize<SnapshotOrigin>(s.Origin, JsonText.Web)!, report, newer);
    }

    // ---- schedule ----
    /// <summary>Takes a due source for this process by moving its time. Two processes can never take the same one.</summary>
    public Task<bool> ClaimAsync(string org, string sourceId, CancellationToken ct) => tenancy.RunAsync(org, async db => await db.Database.ExecuteSqlAsync($"update api_sources.source set next_check_at = now() + interval '3 minutes', last_state = 'Fetching' where organization_id = {org} and id = {sourceId} and next_check_at <= now()", ct) == 1, ct);
    public Task<List<(string Org, string Source)>> DueAsync(int max, CancellationToken ct) => tenancy.PlatformAsync(async db => (await db.Database.SqlQuery<Due>($"select organization_id as \"OrganizationId\", source_id as \"SourceId\" from scan.sources_due({max})").ToListAsync(ct)).Select(d => (d.OrganizationId, d.SourceId)).ToList(), ct);
    private sealed record Due(string OrganizationId, string SourceId);
    public Task AskNowAsync(Actor a, string sourceId, CancellationToken ct) { Permissions.Demand(a, Act.EditDraft); return tenancy.RunAsync(a.OrganizationId, async db => { if (await db.Database.ExecuteSqlAsync($"update api_sources.source set next_check_at = now() where organization_id = {a.OrganizationId} and id = {sourceId} and kind = 'url'", ct) == 0) throw Tenancy.NotFound(); }, ct); }

    public Task FinishAsync(string org, string sourceId, string state, string? code, bool ok, TimeSpan? retryAfter, CancellationToken ct) => tenancy.RunAsync(org, async db =>
    {
        var s = await db.Set<SourceRow>().SingleAsync(x => x.OrganizationId == org && x.Id == sourceId, ct); var now = time.GetUtcNow(); s.LastCheckAt = now; s.LastState = state; s.LastCode = code;
        if (ok) { s.Failures = 0; s.LastSuccessAt = now; } else s.Failures++;
        var wait = Next(s.IntervalSeconds, s.Failures, retryAfter); s.NextCheckAt = s.NextCheckAt <= now ? now : now + wait * (0.8 + Random.Shared.NextDouble() * 0.4);
        if (s.NextCheckAt <= now) s.NextCheckAt = now; // somebody asked for a check while this one ran
    }, ct);
    /// <summary>Doubles after each failure up to 15 minutes, unless the normal interval is longer.</summary>
    public static TimeSpan Next(int interval, int failures, TimeSpan? retryAfter)
    {
        var w = failures == 0 ? interval : Math.Max(interval, Math.Min(900, interval * Math.Pow(2, Math.Min(failures, 10)))); var t = TimeSpan.FromSeconds(w);
        return retryAfter is { } r && r > t ? r > TimeSpan.FromHours(1) ? TimeSpan.FromHours(1) : r : t;
    }
}
