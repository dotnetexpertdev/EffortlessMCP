using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using EffortlessMCP.Features.Observability.Contracts;
using EffortlessMCP.Features.Organizations.Contracts;
using EffortlessMCP.Features.RuntimeFleet.Data;
using EffortlessMCP.Features.ToolRegistry.Contracts;
using EffortlessMCP.Shared;
using EffortlessMCP.Shared.Data;
using Microsoft.EntityFrameworkCore;

namespace EffortlessMCP.Features.RuntimeFleet.Contracts;

public sealed record AccessKeyInfo(string Id, string Name, IReadOnlyList<string> Scopes, string CreatedBy, DateTimeOffset CreatedAt, DateTimeOffset ExpiresAt, DateTimeOffset? RevokedAt, string? Person = null) { public string Prefix => $"{AccessKeys.Prefix}{Id}"; }
public sealed record CodeInfo(string Id, string Hint, string? Label, string State, string CreatedBy, DateTimeOffset CreatedAt, DateTimeOffset ExpiresAt);
public sealed record RuntimeInfo(string Id, string? Label, string Version, string Platform, string State, DateTimeOffset? LastContactAt, int Revision, int Acknowledged, string? LastResult, HeartbeatRequest? Report) { public bool Connected(DateTimeOffset now) => LastContactAt is { } t && now - t < TimeSpan.FromMinutes(3); }
public sealed record RuntimeCaller(string OrganizationId, string RuntimeId, IReadOnlyList<string> Environments);

/// <summary>Access keys, enrolment codes, runtimes and the signed documents that runtimes receive.</summary>
public sealed class FleetService(Tenancy tenancy, ConfigSigner signer, CatalogueService catalogue, TimeProvider time, ILogger<FleetService> log)
{
    public event Action<string, string>? Changed;
    private static CodedException Invalid() => new("ENROLL_INVALID", "The enrolment code cannot be used.", "Create a new code and try again.");

    // ---- access keys ----
    public async Task<(string Key, AccessKeyInfo Info)> CreateKeyAsync(Actor a, string environmentId, string name, IReadOnlyList<string> scopes, int days, CancellationToken ct, bool personal = false)
    {
        name = UntrustedText.Clean(name ?? "", 100).Text; if (name.Length == 0 || scopes.Count == 0 || days is < 1 or > 365) throw new CodedException("INPUT_INVALID", "Enter a name, choose at least one scope, and a life of 1 to 365 days.");
        var r = await tenancy.RunAsync(a.OrganizationId, async db =>
        {
            var env = await OrganizationService.FindAsync(db, a.OrganizationId, environmentId, ct); Permissions.Demand(a, personal ? Act.View : Act.ManageRuntimes, env.Type); if (personal && scopes.Except(OwnScopes(a, env)).Any()) throw new CodedException("PERMISSION_DENIED", "Your role does not allow this for a key of your own."); var (key, id) = AccessKeys.Create(); var now = time.GetUtcNow();
            var row = new AccessKeyRow { OrganizationId = a.OrganizationId, Id = id, EnvironmentId = environmentId, Name = name, UserId = personal ? a.Id : null, Scopes = [.. scopes.Distinct().Order(StringComparer.Ordinal)], CreatedBy = a.Id, CreatedAt = now, ExpiresAt = now.AddDays(days), Hash = Convert.ToHexStringLower(AccessKeys.Hash(await OrganizationService.VerifierKeyAsync(db, a.OrganizationId, environmentId, ct), key)) };
            db.Add(row); log.Audited("access-key.create", id, a.Id, a.OrganizationId); return (key, Info(row));
        }, ct); Changed?.Invoke(a.OrganizationId, environmentId); return r;
    }
    public async Task RevokeKeyAsync(Actor a, string environmentId, string keyId, CancellationToken ct)
    {
        await tenancy.RunAsync(a.OrganizationId, async db =>
        {
            var env = await OrganizationService.FindAsync(db, a.OrganizationId, environmentId, ct); var k = await db.Set<AccessKeyRow>().SingleOrDefaultAsync(x => x.OrganizationId == a.OrganizationId && x.EnvironmentId == environmentId && x.Id == keyId, ct) ?? throw Tenancy.NotFound(); if (k.UserId != a.Id) Permissions.Demand(a, Act.ManageRuntimes, env.Type); k.RevokedAt ??= time.GetUtcNow(); log.Audited("access-key.revoke", keyId, a.Id, a.OrganizationId);
        }, ct); Changed?.Invoke(a.OrganizationId, environmentId);
    }
    private static AccessKeyInfo Info(AccessKeyRow k) => new(k.Id, k.Name, k.Scopes, k.CreatedBy, k.CreatedAt, k.ExpiresAt, k.RevokedAt, k.UserId);
    public Task<IReadOnlyList<AccessKeyInfo>> KeysAsync(string org, string env, CancellationToken ct) => tenancy.RunAsync(org, async db => (IReadOnlyList<AccessKeyInfo>)[.. (await db.Set<AccessKeyRow>().AsNoTracking().Where(k => k.OrganizationId == org && k.EnvironmentId == env).OrderByDescending(k => k.CreatedAt).ToListAsync(ct)).Select(Info)], ct);

    /// <summary>What a member may put in a key of their own. Special scopes are given only by an administrator.</summary>
    public static IReadOnlyList<string> OwnScopes(Actor a, EnvironmentInfo env) => Permissions.ReadsOnly(a.Role) ? [$"{env.ProjectSlug}.read"] : [$"{env.ProjectSlug}.read", $"{env.ProjectSlug}.write"];
    public static Task<Dictionary<string, string>> PeopleAsync(PlatformDb db, string org, string env, CancellationToken ct) => db.Set<AccessKeyRow>().Where(k => k.OrganizationId == org && k.EnvironmentId == env && k.UserId != null && k.RevokedAt == null).ToDictionaryAsync(k => k.Id, k => k.UserId!, ct);
    /// <summary>For a person who leaves or gets another role.</summary>
    internal async Task<List<string>> RevokePersonAsync(PlatformDb db, string org, string person, string actor, CancellationToken ct) { var now = time.GetUtcNow(); var rows = await db.Set<AccessKeyRow>().Where(k => k.OrganizationId == org && k.UserId == person && k.RevokedAt == null).ToListAsync(ct); foreach (var r in rows) { r.RevokedAt = now; log.Audited("access-key.revoke", r.Id, actor, org); } return [.. rows.Select(r => r.EnvironmentId).Distinct()]; }
    internal void Announce(string org, IEnumerable<string> envs) { foreach (var e in envs) Changed?.Invoke(org, e); }

    // ---- what is refused, wherever a call arrives ----
    public async Task<EnvironmentAccess> AccessAsync(PlatformDb db, string org, string envId, int lowestSafe, CancellationToken ct)
    {
        var env = await OrganizationService.FindAsync(db, org, envId, ct); var now = time.GetUtcNow();
        var keys = await db.Set<AccessKeyRow>().AsNoTracking().Where(k => k.OrganizationId == org && k.EnvironmentId == envId && k.RevokedAt == null && k.ExpiresAt > now).OrderBy(k => k.Id).ToListAsync(ct);
        return new(env.OrganizationSlug, env.ProjectSlug, env.Slug, env.Disabled, await CatalogueService.DeniedAsync(db, org, envId, ct), await CatalogueService.NarrowedAsync(db, org, envId, ct), await OrganizationService.RefusedIssuersAsync(db, org, envId, ct), [], lowestSafe, Convert.ToBase64String(await OrganizationService.VerifierKeyAsync(db, org, envId, ct)), [.. keys.Select(k => new KeyVerifier(k.Id, k.Name, k.Hash, k.Scopes, k.ExpiresAt))], !env.Policy.AnonymousAccess);
    }

    // ---- enrolment codes ----
    private const string Alphabet = "0123456789ABCDEFGHJKMNPQRSTVWXYZ";
    private static string HashOf(string code) => JsonText.Hash(Encoding.UTF8.GetBytes($"effortlessmcp-code|{RuntimeProof.NormaliseCode(code)}"));
    private static CodeInfo Info(CodeRow c, DateTimeOffset now) => new(c.Id, c.Hint, c.Label, c.State == "Active" && c.ExpiresAt <= now ? "Expired" : c.State, c.CreatedBy, c.CreatedAt, c.ExpiresAt);

    public Task<(string Code, CodeInfo Info)> CreateCodeAsync(Actor a, string environmentId, string? label, int minutes, CancellationToken ct) => tenancy.RunAsync(a.OrganizationId, async db =>
    {
        var env = await OrganizationService.FindAsync(db, a.OrganizationId, environmentId, ct); Permissions.Demand(a, Act.ManageRuntimes, env.Type); if (env.Delivery != "private") throw new CodedException("CONFLICT", "This environment runs on the hosted service.", "Choose the private runtime for this environment first."); if (minutes is < 5 or > 60) throw new CodedException("INPUT_INVALID", "A code can live for 5 to 60 minutes.");
        label = string.IsNullOrWhiteSpace(label) ? null : UntrustedText.Clean(label, 64).Text; var now = time.GetUtcNow(); await db.Database.ExecuteSqlAsync($"select pg_advisory_xact_lock(hashtextextended({environmentId}, 13))", ct);
        var active = await db.Set<CodeRow>().Where(c => c.OrganizationId == a.OrganizationId && c.EnvironmentId == environmentId && c.State == "Active" && c.ExpiresAt > now).Select(c => c.Hint).ToListAsync(ct); if (active.Count >= 10) throw new CodedException("CONFLICT", $"Ten codes are already active: {string.Join(", ", active)}.", "Cancel one first.");
        var raw = RandomNumberGenerator.GetString(Alphabet, 35); var code = string.Join('-', Enumerable.Range(0, 7).Select(i => raw.Substring(i * 5, 5))); // 175 random bits
        var row = new CodeRow { OrganizationId = a.OrganizationId, Id = Ids.New("enr"), EnvironmentId = environmentId, Hash = HashOf(code), Hint = raw[..4], Label = label, CreatedBy = a.Id, CreatedAt = now, ExpiresAt = now.AddMinutes(minutes) }; db.Add(row); log.Audited("enrolment-code.create", row.Id, a.Id, a.OrganizationId); return (code, Info(row, now));
    }, ct);
    public Task CancelCodeAsync(Actor a, string environmentId, string codeId, CancellationToken ct) => tenancy.RunAsync(a.OrganizationId, async db =>
    {
        var env = await OrganizationService.FindAsync(db, a.OrganizationId, environmentId, ct); Permissions.Demand(a, Act.ManageRuntimes, env.Type);
        if (await db.Set<CodeRow>().Where(c => c.OrganizationId == a.OrganizationId && c.EnvironmentId == environmentId && c.Id == codeId && c.State == "Active").ExecuteUpdateAsync(s => s.SetProperty(c => c.State, "Cancelled"), ct) == 0) throw Tenancy.NotFound(); log.Audited("enrolment-code.cancel", codeId, a.Id, a.OrganizationId);
    }, ct);
    public Task<IReadOnlyList<CodeInfo>> CodesAsync(string org, string env, CancellationToken ct) => tenancy.RunAsync(org, async db => (IReadOnlyList<CodeInfo>)[.. (await db.Set<CodeRow>().AsNoTracking().Where(c => c.OrganizationId == org && c.EnvironmentId == env).OrderByDescending(c => c.CreatedAt).Take(20).ToListAsync(ct)).Select(c => Info(c, time.GetUtcNow()))], ct);

    // ---- enrolment ----
    public string Challenge() => signer.Challenge(time.GetUtcNow());

    /// <summary>Counts an attempt. Counting happens in its own transaction, so a refused attempt still counts.</summary>
    private Task<int> CountAsync(string kind, string subject, CancellationToken ct) => tenancy.PlatformAsync(async db =>
    {
        await db.Database.ExecuteSqlAsync($"insert into platform.attempt (kind, subject) values ({kind}, {subject})", ct); await db.Database.ExecuteSqlAsync($"delete from platform.attempt where at < now() - interval '1 hour'", ct);
        return (await db.Database.SqlQuery<int>($"select count(*)::int as \"Value\" from platform.attempt where kind = {kind} and subject = {subject} and at > now() - interval '10 minutes'").ToListAsync(ct))[0];
    }, ct);

    public async Task<EnrolResponse> EnrolAsync(EnrolRequest r, string source, CancellationToken ct)
    {
        var code = RuntimeProof.NormaliseCode(r.Code ?? "");
        if (await CountAsync("enrol-address", source, ct) > 10 || await CountAsync("enrol-code", code.Length < 4 ? "short" : code[..4], ct) > 5) throw new CodedException("RATE_LIMITED", "Too many enrolment attempts.", "Wait ten minutes.");
        var now = time.GetUtcNow(); var hash = HashOf(code); var org = await tenancy.PlatformAsync(async db => (await db.Database.SqlQuery<string?>($"select scan.code({hash}) as \"Value\"").ToListAsync(ct))[0], ct);
        // Every refusal below is the same answer; the order of the checks is not visible to the caller.
        if (org is null || !signer.IsChallenge(r.Challenge ?? "", now) || !Proves(r)) throw Invalid();
        return await tenancy.RunAsync(org, async db =>
        {
            var c = await db.Set<CodeRow>().FromSql($"select * from runtime_fleet.enrollment_code where organization_id = {org} and hash = {hash} for update").SingleAsync(ct); var env = await OrganizationService.FindAsync(db, org, c.EnvironmentId, ct);
            // The request proves that it holds the key, so a runtime that was restarted before the answer came can ask again.
            if (c.State == "Used" && c.UsedKey == r.PublicKey && now - c.UsedAt < TimeSpan.FromMinutes(10)) return Answer(c.RuntimeId!, env);
            if (c.State != "Active" || c.ExpiresAt <= now) throw Invalid();
            var id = Ids.New("rt"); c.State = "Used"; c.UsedAt = now; c.UsedKey = r.PublicKey; c.UsedRequest = r.RequestId; c.RuntimeId = id;
            db.Add(new RuntimeRow { OrganizationId = org, Id = id, Label = c.Label ?? (r.Label is null ? null : UntrustedText.Clean(r.Label, 64).Text), PublicKey = r.PublicKey, Version = UntrustedText.Clean(r.Version ?? "", 40).Text, Platform = UntrustedText.Clean(r.Platform ?? "", 40).Text, CreatedAt = now, LastContactAt = now }); await db.SaveChangesAsync(ct);
            db.Add(new AssignmentRow { OrganizationId = org, RuntimeId = id, EnvironmentId = c.EnvironmentId }); log.Audited("runtime.enrol", id, id, org); return Answer(id, env);
        }, ct);
        EnrolResponse Answer(string id, EnvironmentInfo e) => new(id, e.OrganizationSlug, e.ProjectSlug, e.Slug, [Bundle.CurrentSchema], signer.KeySetDocument);
    }
    private static bool Proves(EnrolRequest r)
    {
        try { using var k = ECDsa.Create(); k.ImportSubjectPublicKeyInfo(Convert.FromBase64String(r.PublicKey), out _); return k.KeySize == 256 && r.RequestId is { Length: > 0 and <= 64 } && k.VerifyData(RuntimeProof.Enrol(r.Code, r.PublicKey, r.RequestId, r.Challenge), Convert.FromBase64String(r.Proof), HashAlgorithmName.SHA256); }
        catch (Exception e) when (e is FormatException or CryptographicException or ArgumentNullException) { return false; }
    }

    // ---- runtimes ----
    /// <summary>Checks the signature, the time and the nonce of a runtime's request.</summary>
    public async Task<RuntimeCaller> AuthenticateAsync(string? runtime, string? timestamp, string? nonce, string? signature, string method, string path, ReadOnlyMemory<byte> body, CancellationToken ct)
    {
        var refused = new CodedException("RUNTIME_UNKNOWN", "The runtime is not known here.", "Enrol it again.");
        if (runtime is null || nonce is not { Length: >= 16 and <= 64 } || signature is null || !long.TryParse(timestamp, NumberStyles.None, CultureInfo.InvariantCulture, out var at) || Math.Abs(time.GetUtcNow().ToUnixTimeSeconds() - at) > 300) throw refused;
        var org = await tenancy.PlatformAsync(async db => (await db.Database.SqlQuery<string?>($"select scan.runtime({runtime}) as \"Value\"").ToListAsync(ct))[0], ct) ?? throw refused;
        var (key, envs) = await tenancy.RunAsync(org, async db => (await db.Set<RuntimeRow>().Where(r => r.OrganizationId == org && r.Id == runtime && r.State == "Active").Select(r => r.PublicKey).SingleOrDefaultAsync(ct), await db.Set<AssignmentRow>().Where(x => x.OrganizationId == org && x.RuntimeId == runtime).Select(x => x.EnvironmentId).ToListAsync(ct)), ct);
        if (key is null) throw refused;
        try { using var k = ECDsa.Create(); k.ImportSubjectPublicKeyInfo(Convert.FromBase64String(key), out _); if (!k.VerifyData(RuntimeProof.Text(method, path, body.Span, timestamp!, nonce), Convert.FromBase64String(signature), HashAlgorithmName.SHA256)) throw refused; } catch (Exception e) when (e is FormatException or CryptographicException) { throw refused; }
        var fresh = await tenancy.PlatformAsync(async db => { await db.Database.ExecuteSqlAsync($"delete from platform.runtime_nonce where runtime_id = {runtime} and at < now() - interval '15 minutes'", ct); return await db.Database.ExecuteSqlAsync($"insert into platform.runtime_nonce (runtime_id, nonce) values ({runtime}, {nonce}) on conflict do nothing", ct) == 1; }, ct);
        return fresh ? new(org, runtime, envs) : throw refused;
    }

    /// <summary>Brings the runtime's documents up to date and says which versions exist.</summary>
    public Task<ControlResponse> ControlAsync(RuntimeCaller c, CancellationToken ct) => RefreshAsync(c, true, ct);
    private Task<ControlResponse> RefreshAsync(RuntimeCaller c, bool contact, CancellationToken ct) => tenancy.RunAsync(c.OrganizationId, async db =>
    {
        var org = c.OrganizationId; var rt = await db.Set<RuntimeRow>().FromSql($"select * from runtime_fleet.runtime where organization_id = {org} and id = {c.RuntimeId} for update").SingleAsync(ct); var rows = await db.Set<AssignmentRow>().Where(x => x.OrganizationId == org && x.RuntimeId == c.RuntimeId).ToListAsync(ct); var access = new List<EnvironmentAccess>(); var now = time.GetUtcNow(); if (contact) rt.LastContactAt = now;
        foreach (var a in rows)
        {
            // An environment that moved to hosted leaves its runtimes: they get no new release, and their calls stop.
            var ours = (await OrganizationService.FindAsync(db, org, a.EnvironmentId, ct)).Delivery == "private";
            if (ours && await catalogue.ActiveAsync(db, org, a.EnvironmentId, ct) is { } active)
            {
                var hash = JsonText.CanonicalHash(new { active.Info.Hash, signer.KeyId }); var last = await db.Set<BundleRow>().Where(b => b.OrganizationId == org && b.RuntimeId == c.RuntimeId && b.EnvironmentId == a.EnvironmentId && b.Revision == a.Revision).Select(b => b.ContentHash).SingleOrDefaultAsync(ct);
                if (last != hash) { a.Revision++; db.Add(new BundleRow { OrganizationId = org, RuntimeId = c.RuntimeId, EnvironmentId = a.EnvironmentId, Revision = a.Revision, ContentHash = hash, Document = signer.Sign(Purpose.Bundle, new Bundle(Bundle.CurrentSchema, c.RuntimeId, a.Revision, now, null, active.Content)) }); log.DocumentApplied(c.RuntimeId, "new configuration", a.Revision); }
            }
            var allowed = await AccessAsync(db, org, a.EnvironmentId, a.Revision, ct); access.Add(ours ? allowed : allowed with { Disabled = true });
        }
        var state = JsonText.CanonicalHash(new { access, signer.KeyId }); if (rt.AccessHash != state) { rt.AccessHash = state; rt.AccessVersion++; rt.AccessDocument = signer.Sign(Purpose.Access, new AccessState(1, c.RuntimeId, rt.AccessVersion, now, access)); }
        return new ControlResponse(rows.Count > 0 ? rows[0].Revision : 0, rt.AccessVersion, signer.KeySetVersion);
    }, ct);
    /// <summary>The newest documents of one runtime, for a computer without a connection. The same signatures and the same checks apply there.</summary>
    public async Task<ConfigPackage> ExportAsync(Actor a, string environmentId, string runtimeId, CancellationToken ct)
    {
        Permissions.Demand(a, Act.ManageRuntimes, (await tenancy.RunAsync(a.OrganizationId, db => OrganizationService.FindAsync(db, a.OrganizationId, environmentId, ct), ct)).Type);
        if (!(await RuntimesAsync(a.OrganizationId, environmentId, ct)).Any(r => r.Id == runtimeId && r.State == "Active")) throw Tenancy.NotFound();
        var c = new RuntimeCaller(a.OrganizationId, runtimeId, [environmentId]); await RefreshAsync(c, false, ct);
        if (await ConfigAsync(c, 0, ct) is not { } bundle || await AccessDocumentAsync(c, ct) is not { } access) throw new CodedException("CONFLICT", "There is no release for this runtime yet.", "Publish one first.");
        log.Audited("runtime.export", runtimeId, a.Id, a.OrganizationId); return new(ConfigPackage.Current, KeySet, access, bundle);
    }
    public string KeySet => signer.KeySetDocument;
    public Task<string?> AccessDocumentAsync(RuntimeCaller c, CancellationToken ct) => tenancy.RunAsync(c.OrganizationId, db => db.Set<RuntimeRow>().Where(r => r.OrganizationId == c.OrganizationId && r.Id == c.RuntimeId).Select(r => r.AccessDocument).SingleAsync(ct), ct);
    /// <returns>Null when the runtime already has the newest revision.</returns>
    public Task<string?> ConfigAsync(RuntimeCaller c, int have, CancellationToken ct) => tenancy.RunAsync(c.OrganizationId, db => db.Set<BundleRow>().Where(b => b.OrganizationId == c.OrganizationId && b.RuntimeId == c.RuntimeId && c.Environments.Contains(b.EnvironmentId)).OrderByDescending(b => b.Revision).Select(b => b.Revision == have ? null : b.Document).FirstOrDefaultAsync(ct), ct);
    public Task AcknowledgeAsync(RuntimeCaller c, AckRequest r, CancellationToken ct) => tenancy.RunAsync(c.OrganizationId, async db =>
    {
        var a = await db.Set<AssignmentRow>().FirstAsync(x => x.OrganizationId == c.OrganizationId && x.RuntimeId == c.RuntimeId, ct); if (r.Revision > a.Revision) throw new CodedException("INPUT_INVALID", "That revision does not exist.");
        if (r.Result is "active" or "unchanged") a.Acknowledged = r.Revision; a.LastResult = UntrustedText.Clean($"revision {r.Revision}: {r.Result}{(r.Waiting is { Count: > 0 } w ? $", waiting for {string.Join("; ", w.Take(10))}" : "")}", 500).Text;
    }, ct);
    public Task HeartbeatAsync(RuntimeCaller c, HeartbeatRequest r, CancellationToken ct) => tenancy.RunAsync(c.OrganizationId, async db =>
    {
        var rt = await db.Set<RuntimeRow>().SingleAsync(x => x.OrganizationId == c.OrganizationId && x.Id == c.RuntimeId, ct); rt.LastContactAt = time.GetUtcNow(); rt.Version = UntrustedText.Clean(r.Version ?? "", 40).Text; rt.Platform = UntrustedText.Clean(r.Platform ?? "", 40).Text;
        rt.Report = JsonSerializer.Serialize(r with { Problem = r.Problem is null ? null : UntrustedText.Clean(r.Problem, 300).Text, Endpoint = r.Endpoint is null ? null : UntrustedText.Clean(r.Endpoint, 200).Text, Credentials = r.Credentials.Take(100).ToDictionary(x => UntrustedText.Clean(x.Key, 63).Text, x => x.Value), Rejected = r.Rejected?.Take(100).Select(x => UntrustedText.Clean(x, 63).Text).ToList() }, JsonText.Web);
        if (r.Revision > 0) { var a = await db.Set<AssignmentRow>().FirstAsync(x => x.OrganizationId == c.OrganizationId && x.RuntimeId == c.RuntimeId, ct); if (r.Revision <= a.Revision && r.Revision > a.Acknowledged) a.Acknowledged = r.Revision; if (r.Revision == a.Revision) a.LastResult = $"revision {r.Revision}: active"; }
    }, ct);
    public Task<IReadOnlyList<RuntimeInfo>> RuntimesAsync(string org, string env, CancellationToken ct) => tenancy.RunAsync(org, async db => (IReadOnlyList<RuntimeInfo>)[.. (await (from a in db.Set<AssignmentRow>() join r in db.Set<RuntimeRow>() on new { a.OrganizationId, Id = a.RuntimeId } equals new { r.OrganizationId, r.Id } where a.OrganizationId == org && a.EnvironmentId == env orderby r.CreatedAt descending select new { a, r }).AsNoTracking().ToListAsync(ct)).Select(x => new RuntimeInfo(x.r.Id, x.r.Label, x.r.Version, x.r.Platform, x.r.State, x.r.LastContactAt, x.a.Revision, x.a.Acknowledged, x.a.LastResult, x.r.Report is null ? null : JsonSerializer.Deserialize<HeartbeatRequest>(x.r.Report, JsonText.Web)))], ct);
}
