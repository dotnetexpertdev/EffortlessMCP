using System.Text.Json;
using EffortlessMCP.Features.ApiSources.Contracts;
using EffortlessMCP.Features.McpRuntime.Contracts;
using EffortlessMCP.Features.Observability.Contracts;
using EffortlessMCP.Features.Organizations.Contracts;
using EffortlessMCP.Features.RuntimeFleet.Contracts;
using EffortlessMCP.Features.ToolRegistry.Data;
using EffortlessMCP.Shared;
using EffortlessMCP.Shared.Data;
using Microsoft.EntityFrameworkCore;

namespace EffortlessMCP.Features.ToolRegistry.Contracts;

/// <summary>Decisions that a person can store for a tool. Everything else follows from the document.</summary>
public sealed record StoredChoices(string? Title = null, string? Description = null, bool Public = false, bool? Strict = null, string? AuthMode = null, IReadOnlyList<FixedValue>? Fixed = null, IReadOnlyList<string>? Scopes = null, IReadOnlyList<string>? Groups = null, string? Idempotency = null, string? IdempotencyHeader = null, int TimeoutSeconds = 30, IReadOnlyList<string>? ErrorFields = null, string? PartialErrors = null, string? PartialSuccesses = null, IReadOnlyList<int>? NotProcessedStatuses = null, IReadOnlyList<string>? DecimalStrings = null, string? StatusCheckTool = null, PageMapping? Page = null);
/// <param name="Stale">The API changed after the decision, so the rules decide again until a person looks.</param>
public sealed record RiskDecision(string Risk, string Reason, string By, DateTimeOffset At, bool Stale = false);
/// <summary>What a person may set for one tool. Null leaves a value as it is; an empty list removes it.</summary>
public sealed record ToolSettings(int? TimeoutSeconds = null, IReadOnlyList<string>? Groups = null, string? Idempotency = null, string? IdempotencyHeader = null, bool? PerUser = null, string? Reason = null,
    IReadOnlyList<string>? ErrorFields = null, string? PartialErrors = null, string? PartialSuccesses = null, IReadOnlyList<int>? NotProcessedStatuses = null, string? StatusCheckTool = null, PageMapping? Page = null, string? Fingerprint = null, string? Address = null);
public sealed record Approval(string By, DateTimeOffset At, string Risk, string Fingerprint);
public sealed record ToolInfo(string Id, string EnvironmentId, string SourceId, string SnapshotId, string OperationKey, string Name, string? NameNote, string Title, string State, string Risk, IReadOnlyList<RiskReason> Reasons, RiskDecision? Decision, IReadOnlyList<string> Suspicious, StoredChoices Choices, Approval? Approval, Operation Operation, ToolChange? Pending, bool IsNew, string Fingerprint, string ComingRisk)
{
    public bool Recommended => State == "Discovered" && ToolRegistry.Contracts.Risk.IsRead(Risk) && !Operation.Deprecated && Operation.Summary is not null && Suspicious.Count == 0;
    public bool OneByOne => ToolRegistry.Contracts.Risk.Rank(ComingRisk) >= 3;
}
public sealed record ToolFilter(string? Search = null, string? Risk = null, string? State = null, string? Source = null, bool Warnings = false);
public sealed record ToolPage(IReadOnlyList<ToolInfo> Tools, int Total, int All, string? Next);
public sealed record DestinationInfo(string Id, string SourceId, string SourceName, string Origin, string BasePath, bool Withdrawn = false);
public sealed record CredentialInfo(string Name, string DestinationId, string Origin, string Kind, string? Parameter);
public sealed record Problem(string Message, string? ToolId = null, string? Area = null);
public sealed record Validation(IReadOnlyList<Problem> Problems, int DraftRevision, int Tools, CatalogueRelease? Candidate, ReleaseInfo? Active, IReadOnlyList<string> Added, IReadOnlyList<string> Removed, IReadOnlyList<string> Changed) { public bool HasChanges => Active is null || Added.Count + Removed.Count + Changed.Count > 0 || SettingsChanged; public bool SettingsChanged { get; init; } }
public sealed record ReleaseInfo(string Id, int Number, string Hash, DateTimeOffset CreatedAt, string CreatedBy, string Summary, int Tools, bool Active);
public sealed record SyncResult(int Compatible, int Waiting, int Withdrawn, int Added, bool Held, int? Release);

/// <summary>Drafts, approvals and releases of one environment. A release is immutable; everything else changes the draft.</summary>
public sealed class CatalogueService(Tenancy tenancy, ConfigSigner signer, TimeProvider time, ILogger<CatalogueService> log)
{
    /// <summary>Raised after a release or a disable, so that this process serves it at once. Other processes find it by themselves.</summary>
    public event Action<string, string>? Changed;
    private void Announce(string org, string env) => Changed?.Invoke(org, env);
    /// <summary>In hosted environments: which credentials have a value, and for which address.</summary>
    public Func<string, string, CancellationToken, Task<IReadOnlyDictionary<string, string>>>? SecretOrigins { get; set; }

    private static T Read<T>(string json) => JsonSerializer.Deserialize<T>(json, JsonText.Web)!;
    private static string Write<T>(T v) => JsonSerializer.Serialize(v, JsonText.Web);
    /// <summary>What a person approves: the contract and the text that hosts will see.</summary>
    public static string Fingerprint(Operation o) => JsonText.CanonicalHash(new { o.Fingerprints.Contract, o.Fingerprints.Text })[..32];

    private async Task<DraftRow> TouchAsync(PlatformDb db, string org, string env, string actor, CancellationToken ct)
    {
        // The row lock makes edits of one environment follow each other.
        await db.Database.ExecuteSqlAsync($"insert into tool_registry.draft (organization_id, environment_id, revision, updated_by) values ({org}, {env}, 0, {actor}) on conflict do nothing", ct);
        var d = await db.Set<DraftRow>().FromSql($"select * from tool_registry.draft where organization_id = {org} and environment_id = {env} for update").SingleAsync(ct); d.Revision++; d.UpdatedAt = time.GetUtcNow(); d.UpdatedBy = actor; return d;
    }
    private void Note(PlatformDb db, string org, string toolId, string action, string detail, string actor) { db.Add(new HistoryRow { OrganizationId = org, ToolId = toolId, Action = action, Detail = detail, Actor = actor, At = time.GetUtcNow() }); log.Audited($"tool.{action}", toolId, actor, org); }

    private static ToolInfo Info(ToolRow t)
    {
        var op = Read<Operation>(t.Operation); var ch = Read<StoredChoices>(t.Choices);
        return new(t.Id, t.EnvironmentId, t.SourceId, t.SnapshotId, t.OperationKey, t.Name, t.NameNote, ch.Title ?? op.Summary ?? t.Name, t.State, t.Risk, Read<RiskReason[]>(t.RiskReasons), t.RiskDecision is null ? null : Read<RiskDecision>(t.RiskDecision), t.Suspicious, ch, t.Approval is null ? null : Read<Approval>(t.Approval), op, t.PendingChange is null ? null : Read<ToolChange>(t.PendingChange), t.PendingChange is not null && t.PendingOperation is null, Fingerprint(t.PendingOperation is null ? op : Read<Operation>(t.PendingOperation)), Coming(t));
    }

    // ---- sources and addresses ----
    /// <summary>Connects a source to an environment under a confirmed address, and lists its operations as discovered tools.</summary>
    /// <param name="address">A full address, or one of the document's server entries.</param>
    public async Task<string> AttachAsync(Actor a, string environmentId, string sourceId, string address, IReadOnlyDictionary<string, string>? variables, Action<Uri> check, CancellationToken ct)
    {
        var id = await tenancy.RunAsync(a.OrganizationId, async db =>
        {
            await LockAsync(db, a.OrganizationId, environmentId, ct); // the environment must not move to the hosted service meanwhile
            var env = await OrganizationService.FindAsync(db, a.OrganizationId, environmentId, ct); Permissions.Demand(a, Act.EditDraft, env.Type); if (env.Type == "Production") Permissions.Demand(a, Act.PublishProduction, env.Type); var src = await SourceService.FindAsync(db, a.OrganizationId, sourceId, ct); if (src.ProjectId != env.ProjectId) throw Tenancy.NotFound();
            var doc = await SourceService.AddressAsync(db, a.OrganizationId, sourceId, ct); var uri = Importer.ResolveServer(address, doc is null ? null : new Uri(doc), variables ?? new Dictionary<string, string>()); check(uri);
            await TouchAsync(db, a.OrganizationId, environmentId, a.Id, ct);
            var d = await db.Set<DestinationRow>().SingleOrDefaultAsync(x => x.OrganizationId == a.OrganizationId && x.EnvironmentId == environmentId && x.SourceId == sourceId, ct);
            if (d is null) db.Add(d = new() { OrganizationId = a.OrganizationId, Id = Ids.New("dst"), EnvironmentId = environmentId, SourceId = sourceId, Name = src.Name });
            var origin = uri.GetLeftPart(UriPartial.Authority); if (env.Delivery == "hosted" && d.Origin != origin) Permissions.DemandPort(a, uri);
            // What a person knew about repeats and risk was about the server at the old address.
            if (d.Origin.Length > 0 && (d.Origin != origin || d.BasePath != uri.AbsolutePath.TrimEnd('/'))) foreach (var t in await db.Set<ToolRow>().Where(t => t.OrganizationId == a.OrganizationId && t.EnvironmentId == environmentId && t.SourceId == sourceId && t.State != "Removed").ToListAsync(ct))
            {
                if (Forget(t)) Note(db, a.OrganizationId, t.Id, "settings", "repeat safety taken back, because the API has a new address", a.Id);
                if (t.RiskDecision is null || Read<RiskDecision>(t.RiskDecision) is not { Stale: false } said || RiskRules.Classify(Read<Operation>(t.Operation)).Risk is var rules && Risk.Rank(said.Risk) >= Risk.Rank(rules)) continue;
                t.RiskDecision = Write(said with { Stale = true }); Note(db, a.OrganizationId, t.Id, "classify", $"{t.Risk} to {rules}: the API has a new address", a.Id); t.Risk = rules;
                if (Read<StoredChoices>(t.Choices) is { Public: true } open) { t.Choices = Write(open with { Public = false, AuthMode = null }); if (t.PublishedName is not null) t.NarrowedAt = int.MaxValue; }
                if (t.State == "Approved") { t.State = "Discovered"; t.Approval = null; }
            }
            if (d.WithdrawnAt is not null) Permissions.Demand(a, Act.ReEnable, env.Type); // setting the address again ends an emergency stop
            d.Origin = origin; d.BasePath = uri.AbsolutePath.TrimEnd('/'); d.WithdrawnAt = null; await db.SaveChangesAsync(ct);
            log.Audited("destination.set", d.Id, a.Id, a.OrganizationId);
            if (await SourceService.LatestAsync(db, a.OrganizationId, sourceId, ct) is { } snap) await DiscoverAsync(db, a.OrganizationId, environmentId, sourceId, await SourceService.SnapshotAsync(db, a.OrganizationId, snap, ct), "Discovered", ct);
            return d.Id;
        }, ct);
        return id;
    }

    /// <summary>Stops every tool of this API in one environment. The release stays as it is; setting the address again lifts the stop.</summary>
    public Task WithdrawAsync(Actor a, string environmentId, string destinationId, CancellationToken ct) => tenancy.RunAsync(a.OrganizationId, async db =>
    {
        var env = await OrganizationService.FindAsync(db, a.OrganizationId, environmentId, ct); Permissions.Demand(a, Act.EmergencyDisable, env.Type); var d = await db.Set<DestinationRow>().SingleOrDefaultAsync(x => x.OrganizationId == a.OrganizationId && x.EnvironmentId == environmentId && x.Id == destinationId, ct) ?? throw Tenancy.NotFound();
        if (d.WithdrawnAt is not null) return; d.WithdrawnAt = time.GetUtcNow(); await TouchAsync(db, a.OrganizationId, environmentId, a.Id, ct); log.Audited("destination.withdraw", d.Id, a.Id, a.OrganizationId);
    }, ct);

    private async Task<int> DiscoverAsync(PlatformDb db, string org, string env, string source, SnapshotInfo snap, string state, CancellationToken ct)
    {
        var tools = await db.Set<ToolRow>().Where(t => t.OrganizationId == org && t.EnvironmentId == env).Select(t => new { t.SourceId, t.OperationKey, t.Name, t.State, t.RemovedAt }).ToListAsync(ct); var limit = time.GetUtcNow().AddDays(-90);
        var have = tools.Where(t => t.SourceId == source && t.State != "Removed").Select(t => t.OperationKey).ToHashSet(StringComparer.Ordinal); var fresh = snap.Report.Operations.Where(o => o.Operation is not null && !have.Contains(o.Key)).ToList();
        var names = Naming.Assign(source, fresh.Select(o => new Naming.Request(o.Key, o.Method, o.Path, o.Operation!.OperationId)), tools.Where(t => t.State != "Removed" || t.RemovedAt > limit).Select(t => t.Name));
        foreach (var o in fresh)
        {
            var op = o.Operation!; var risk = RiskRules.Classify(op); var (name, why) = names[o.Key];
            // A new operation from a check is held back; a read from the first import can be approved directly.
            db.Add(new ToolRow
            {
                OrganizationId = org, Id = Ids.New("tool"), EnvironmentId = env, SourceId = source, OperationKey = o.Key, Name = name, NameKey = Naming.Key(name), NameNote = why, State = state, SnapshotId = snap.Id, Operation = Write(op), Risk = risk.Risk, RiskReasons = Write(risk.Reasons),
                PendingChange = state == "Quarantined" ? Write(new ToolChange(Risk.IsRead(risk.Risk) ? ChangeResult.Review : ChangeResult.HighImpactReview, false, [new("operation-added", o.Key, null, risk.Risk, Risk.IsRead(risk.Risk) ? ChangeResult.Review : ChangeResult.HighImpactReview)])) : null,
                Suspicious = Flags(op),
            });
        }
        await db.SaveChangesAsync(ct); return fresh.Count;
    }

    public Task<IReadOnlyList<DestinationInfo>> DestinationsAsync(string org, string env, CancellationToken ct) => tenancy.RunAsync(org, async db => (IReadOnlyList<DestinationInfo>)await db.Set<DestinationRow>().Where(d => d.OrganizationId == org && d.EnvironmentId == env).OrderBy(d => d.Name).Select(d => new DestinationInfo(d.Id, d.SourceId, d.Name, d.Origin, d.BasePath, d.WithdrawnAt != null)).ToListAsync(ct), ct);
    public Task<IReadOnlyList<CredentialInfo>> CredentialsAsync(string org, string env, CancellationToken ct) => tenancy.RunAsync(org, db => CredentialsAsync(db, org, env, ct), ct);
    private static async Task<IReadOnlyList<CredentialInfo>> CredentialsAsync(PlatformDb db, string org, string env, CancellationToken ct) => await (from c in db.Set<CredentialRefRow>() join d in db.Set<DestinationRow>() on new { c.OrganizationId, Id = c.DestinationId } equals new { d.OrganizationId, d.Id } where c.OrganizationId == org && c.EnvironmentId == env orderby c.Name select new CredentialInfo(c.Name, d.Id, d.Origin, c.Kind, c.Parameter)).ToListAsync(ct);

    /// <summary>Says where a credential goes. The secret itself is stored elsewhere.</summary>
    public Task<CredentialInfo> SetCredentialPlaceAsync(Actor a, string environmentId, string destinationId, string name, string kind, string? parameter, bool acknowledged, string? shownOrigin, CancellationToken ct) => tenancy.RunAsync(a.OrganizationId, async db =>
    {
        var env = await OrganizationService.FindAsync(db, a.OrganizationId, environmentId, ct); Permissions.Demand(a, Act.SetCredential, env.Type);
        if (!System.Text.RegularExpressions.Regex.IsMatch(name ?? "", @"^[a-z0-9][a-z0-9-]{0,62}\z", System.Text.RegularExpressions.RegexOptions.NonBacktracking)) throw new CodedException("INPUT_INVALID", "The credential name needs lowercase letters, digits or hyphens, up to 63 characters.");
        if (kind is not ("header" or "query" or "basic" or "bearer")) throw new CodedException("INPUT_INVALID", "Choose how the API expects the credential.");
        parameter = kind is "header" or "query" ? parameter?.Trim() : null;
        if (kind is "header" or "query" && (string.IsNullOrEmpty(parameter) || parameter.Length > 100 || !parameter.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.' or '$') || (kind == "header" && Importer.IsOwnedHeader(parameter) && !parameter.Equals("Authorization", StringComparison.OrdinalIgnoreCase)))) throw new CodedException("INPUT_INVALID", "Enter the exact name of the header or query parameter.");
        if (!acknowledged) throw new CodedException("INPUT_INVALID", "Confirm that every permitted caller shares this account's access to the API.");
        var d = await db.Set<DestinationRow>().SingleOrDefaultAsync(x => x.OrganizationId == a.OrganizationId && x.EnvironmentId == environmentId && x.Id == destinationId, ct) ?? throw Tenancy.NotFound();
        if (shownOrigin != d.Origin) throw new CodedException("CONFLICT", shownOrigin is null ? "Name the address that the credential is for." : "The API address changed after you opened this page. Nothing was saved.", $"Check that {d.Origin} is right, then enter the credential again.");
        if (kind is "basic" or "bearer" && d.Origin.StartsWith("http:", StringComparison.Ordinal) && env.Delivery == "hosted" && !new Uri(d.Origin).IsLoopback) throw new CodedException("EGRESS_BLOCKED", "This kind of credential needs an https address.");
        await TouchAsync(db, a.OrganizationId, environmentId, a.Id, ct);
        var c = await db.Set<CredentialRefRow>().SingleOrDefaultAsync(x => x.OrganizationId == a.OrganizationId && x.EnvironmentId == environmentId && x.Name == name, ct);
        if (c is null) db.Add(c = new() { OrganizationId = a.OrganizationId, EnvironmentId = environmentId, Name = name! });
        c.DestinationId = destinationId; c.Kind = kind; c.Parameter = parameter; log.Audited("credential.place", name!, a.Id, a.OrganizationId); return new CredentialInfo(name!, destinationId, d.Origin, kind, parameter);
    }, ct);

    // ---- tools ----
    public Task<ToolPage> ToolsAsync(string org, string env, ToolFilter f, string? after, int size, CancellationToken ct) => tenancy.RunAsync(org, async db =>
    {
        var all = db.Set<ToolRow>().AsNoTracking().Where(t => t.OrganizationId == org && t.EnvironmentId == env && t.State != "Removed"); var q = all; var count = await all.CountAsync(ct);
        if (!string.IsNullOrWhiteSpace(f.Search)) { var s = $"%{f.Search.Trim().Replace("\\", "\\\\", StringComparison.Ordinal).Replace("%", "\\%", StringComparison.Ordinal).Replace("_", "\\_", StringComparison.Ordinal)}%"; q = q.Where(t => EF.Functions.ILike(t.Name, s) || EF.Functions.ILike(t.OperationKey, s) || EF.Functions.ILike(EF.Property<string>(t, "SearchText"), s)); }
        if (f.Risk is { Length: > 0 }) q = q.Where(t => t.Risk == f.Risk); if (f.State is { Length: > 0 }) q = f.State == "Waiting" ? q.Where(t => t.PendingChange != null) : q.Where(t => t.State == f.State); if (f.Source is { Length: > 0 }) q = q.Where(t => t.SourceId == f.Source); if (f.Warnings) q = q.Where(t => t.Suspicious.Length > 0 || t.NameNote != null);
        var total = await q.CountAsync(ct); var rows = await q.Where(t => after == null || string.Compare(t.Name, after) > 0).OrderBy(t => t.Name).Take(size + 1).ToListAsync(ct);
        return new ToolPage([.. rows.Take(size).Select(Info)], total, count, rows.Count > size ? rows[size - 1].Name : null);
    }, ct);
    public Task<ToolInfo> ToolAsync(string org, string toolId, CancellationToken ct) => tenancy.RunAsync(org, async db => Info(await db.Set<ToolRow>().AsNoTracking().SingleOrDefaultAsync(t => t.OrganizationId == org && t.Id == toolId, ct) ?? throw Tenancy.NotFound()), ct);
    public Task<IReadOnlyList<(string Action, string Detail, string Actor, DateTimeOffset At)>> HistoryAsync(string org, string toolId, CancellationToken ct) => tenancy.RunAsync(org, async db => (IReadOnlyList<(string, string, string, DateTimeOffset)>)[.. (await db.Set<HistoryRow>().Where(h => h.OrganizationId == org && h.ToolId == toolId).OrderByDescending(h => h.Id).Take(50).ToListAsync(ct)).Select(h => (h.Action, h.Detail, h.Actor, h.At))], ct);

    /// <param name="items">Tool ID and the fingerprint that the person saw.</param>
    public Task ApproveAsync(Actor a, string environmentId, IReadOnlyList<(string ToolId, string Fingerprint)> items, CancellationToken ct) => tenancy.RunAsync(a.OrganizationId, async db =>
    {
        var env = await OrganizationService.FindAsync(db, a.OrganizationId, environmentId, ct); Permissions.Demand(a, Act.EditDraft, env.Type); if (items.Count == 0) throw new CodedException("INPUT_INVALID", "Select at least one tool.");
        await TouchAsync(db, a.OrganizationId, environmentId, a.Id, ct); var ids = items.Select(i => i.ToolId).Distinct().ToList(); var tools = await db.Set<ToolRow>().Where(t => t.OrganizationId == a.OrganizationId && t.EnvironmentId == environmentId && ids.Contains(t.Id) && t.State != "Removed").ToListAsync(ct);
        if (tools.Count != ids.Count) throw Tenancy.NotFound();
        if (tools.Any(t => Risk.Rank(Coming(t)) >= 3) && tools.Count > 1) throw new CodedException("APPROVAL_REQUIRED", "Tools with high impact or unknown risk are approved one at a time.", "Open each one, check it and approve it there.");
        if (tools.Count(t => Coming(t) == Risk.Write) > 20) throw new CodedException("APPROVAL_REQUIRED", "Up to 20 tools that change data can be approved together.");
        if (tools.Any(t => Risk.Rank(Coming(t)) >= 3)) Permissions.Demand(a, Act.ApproveRisky, env.Type);
        if (tools.FirstOrDefault(t => t.State == "Disabled") is { } off) throw Off(off);
        foreach (var t in tools) await OwnServerAsync(db, t, ct);
        foreach (var t in tools)
        {
            var op = Read<Operation>(t.PendingOperation ?? t.Operation); var seen = Fingerprint(op);
            if (items.First(i => i.ToolId == t.Id).Fingerprint != seen) throw new CodedException("CONFLICT", $"'{t.Name}' changed after you opened the page.", "Check the new version and approve it again.");
            if (t.PendingOperation is not null) { Reclassify(t, Read<Operation>(t.Operation), op, approving: true); t.Operation = t.PendingOperation; t.SnapshotId = t.PendingSnapshotId!; t.Suspicious = Flags(op); }
            t.PendingOperation = t.PendingSnapshotId = t.PendingChange = null; t.State = "Approved"; t.Approval = Write(new Approval(a.Id, time.GetUtcNow(), t.Risk, seen)); Note(db, a.OrganizationId, t.Id, "approve", $"{t.Risk} {seen}", a.Id);
        }
    }, ct);

    /// <summary>An operation that names its own server may be approved only if that is the address a person confirmed.</summary>
    private static async Task OwnServerAsync(PlatformDb db, ToolRow t, CancellationToken ct)
    {
        if (Read<Operation>(t.PendingOperation ?? t.Operation).Servers is not { Count: > 0 } servers) return;
        var d = await db.Set<DestinationRow>().AsNoTracking().SingleAsync(x => x.OrganizationId == t.OrganizationId && x.EnvironmentId == t.EnvironmentId && x.SourceId == t.SourceId, ct); var doc = await SourceService.AddressAsync(db, t.OrganizationId, t.SourceId, ct);
        foreach (var s in servers)
            try { if (Importer.ResolveServer(s, doc is null ? null : new Uri(doc), new Dictionary<string, string>()) is var u && u.GetLeftPart(UriPartial.Authority) == d.Origin && u.AbsolutePath.TrimEnd('/') == d.BasePath) return; } catch (CodedException) { }
        throw new CodedException("CATALOG_INVALID", $"'{t.Name}' uses another server ({UntrustedText.Clean(string.Join(", ", servers), 200).Text}), and only {d.Origin}{d.BasePath} is confirmed.", "Put that operation in a document of its own and import it with its own address.");
    }

    private async Task EditAsync(Actor a, string toolId, Act act, Action<PlatformDb, ToolRow, EnvironmentInfo> edit, CancellationToken ct)
    {
        if (await ChangeAsync(a, toolId, act, edit, ct) is { } env) Announce(a.OrganizationId, env);
    }
    /// <returns>The environment, if calls to the tool are refused from now on.</returns>
    private Task<string?> ChangeAsync(Actor a, string toolId, Act act, Action<PlatformDb, ToolRow, EnvironmentInfo> edit, CancellationToken ct) => tenancy.RunAsync(a.OrganizationId, async db =>
    {
        var t = await db.Set<ToolRow>().SingleOrDefaultAsync(x => x.OrganizationId == a.OrganizationId && x.Id == toolId && x.State != "Removed", ct) ?? throw Tenancy.NotFound(); var env = await OrganizationService.FindAsync(db, a.OrganizationId, t.EnvironmentId, ct); Permissions.Demand(a, act, env.Type);
        await TouchAsync(db, a.OrganizationId, t.EnvironmentId, a.Id, ct); var limit = t.NarrowedAt; edit(db, t, env); return t.NarrowedAt == int.MaxValue && limit != int.MaxValue ? t.EnvironmentId : null;
    }, ct);
    /// <summary>Only the person who may switch a tool on again ends an emergency stop. Approving it or withdrawing the approval must not do it as a side effect.</summary>
    private static CodedException Off(ToolRow t) => new("CONFLICT", $"'{t.Name}' is disabled.", "Enable it first. That needs the right to end an emergency stop.");
    public Task WithdrawAsync(Actor a, string toolId, CancellationToken ct) => EditAsync(a, toolId, Act.EditDraft, (db, t, _) => { if (t.State == "Disabled") throw Off(t); t.State = "Discovered"; t.Approval = null; Note(db, a.OrganizationId, t.Id, "withdraw", "", a.Id); }, ct);
    /// <summary>Offers a tool to callers who have not signed in. It is a security decision, and never drops a credential that the API needs.</summary>
    public Task SetPublicAsync(Actor a, string toolId, bool on, CancellationToken ct) => EditAsync(a, toolId, Act.ClassifyRisk, (db, t, _) =>
    {
        if (on && NeedsAuth(Read<Operation>(t.Operation))) throw new CodedException("POLICY_DENIED", "This tool uses an API credential. Without sign-in, anyone could use that account.", "Offer only tools that need no credential.");
        if (on && t.Risk != Risk.ReadPublic) throw new CodedException("POLICY_DENIED", "Only a tool classified as public read can be offered without sign-in.", "Classify it first.");
        t.Choices = Write(Read<StoredChoices>(t.Choices) with { Public = on, AuthMode = on ? "none" : null }); Note(db, a.OrganizationId, t.Id, on ? "public-on" : "public-off", "", a.Id); log.Audited(on ? "tool.public-on" : "tool.public-off", t.Id, a.Id, a.OrganizationId);
    }, ct);
    public Task ClassifyAsync(Actor a, string toolId, string risk, string reason, CancellationToken ct) => EditAsync(a, toolId, Act.ClassifyRisk, (db, t, _) =>
    {
        reason = Reason(reason); if (!Risk.All.Contains(risk) || risk == Risk.Unknown) throw new CodedException("INPUT_INVALID", "Choose a class.");
        var lower = Risk.Rank(risk) < Risk.Rank(t.Risk); t.RiskDecision = Write(new RiskDecision(risk, reason, a.Id, time.GetUtcNow())); var before = t.Risk; t.Risk = risk;
        if (risk != Risk.ReadPublic && Read<StoredChoices>(t.Choices) is { Public: true } c) { t.Choices = Write(c with { Public = false, AuthMode = null }); if (t.PublishedName is not null) t.NarrowedAt = int.MaxValue; } // stops at once, not at the next release
        if (before != risk && Forget(t)) { Note(db, a.OrganizationId, t.Id, "settings", "repeat safety taken back, because the class changed", a.Id); if (!lower && t.PublishedName is not null) t.NarrowedAt = int.MaxValue; } // what was said belongs to the former class
        if (!lower && t.State == "Approved" && before != risk) { t.State = "Discovered"; t.Approval = null; } // a stricter class needs a new approval
        Note(db, a.OrganizationId, t.Id, "classify", $"{before} to {risk}: {reason}", a.Id);
    }, ct);
    private static string Reason(string? text) => UntrustedText.Clean(text?.Trim() ?? "", 500).Text is { Length: >= 10 } r ? r : throw new CodedException("INPUT_INVALID", "Give a reason of at least 10 characters.");

    /// <summary>The words that AI hosts see. Empty: what the API's description says.</summary>
    public Task SetTextAsync(Actor a, string toolId, string? title, string? description, CancellationToken ct) => EditAsync(a, toolId, Act.EditDraft, (db, t, _) =>
    {
        static string? T(string? s, int max) => string.IsNullOrWhiteSpace(s) ? null : s.Trim().Length > max ? throw new CodedException("INPUT_INVALID", $"The text is longer than {max} characters.") : UntrustedText.Clean(s.Trim(), max).Text;
        t.Choices = Write(Read<StoredChoices>(t.Choices) with { Title = T(title, 100), Description = T(description, 1000) }); Note(db, a.OrganizationId, t.Id, "text", T(description, 1000) ?? "as the API describes it", a.Id);
    }, ct);

    /// <summary>Changes how a tool is called. Repeat safety and who may use it are security decisions; the time limit is not.</summary>
    public Task SetSettingsAsync(Actor a, string toolId, ToolSettings s, CancellationToken ct) => EditAsync(a, toolId, Act.EditDraft, (db, t, env) =>
    {
        var c = Read<StoredChoices>(t.Choices); var done = new List<string>();
        // A person confirms the request that they saw. If it changed meanwhile, they have to look again.
        void Seen()
        {
            var d = db.Set<DestinationRow>().Where(x => x.OrganizationId == t.OrganizationId && x.EnvironmentId == t.EnvironmentId && x.SourceId == t.SourceId).Select(x => x.Origin + x.BasePath).SingleOrDefault() ?? "";
            if (s.Fingerprint is null || s.Address is null) throw new CodedException("INPUT_INVALID", "Name the fingerprint and the API address that this is about.");
            if (s.Fingerprint != Fingerprint(Read<Operation>(t.PendingOperation ?? t.Operation)) || s.Address != d) throw new CodedException("CONFLICT", "The tool or its API address changed after you opened this page. Nothing was saved.", "Look at the tool again, then decide.");
        }
        if (s.TimeoutSeconds is { } seconds && seconds != c.TimeoutSeconds) { if (seconds is < 1 or > 120) throw new CodedException("INPUT_INVALID", "The time limit must be from 1 to 120 seconds."); c = c with { TimeoutSeconds = seconds }; done.Add($"time limit {seconds} s"); }
        if (s.Groups is { } g && !g.Order(StringComparer.Ordinal).SequenceEqual((c.Groups ?? []).Order(StringComparer.Ordinal)))
        {
            Permissions.Demand(a, Act.ClassifyRisk, env.Type); if (g.Count > 50 || g.Any(x => x.Length is 0 or > 200 || UntrustedText.Clean(x, 200).Text != x)) throw new CodedException("INPUT_INVALID", "Use up to 50 group names of up to 200 characters.");
            c = c with { Groups = g.Count == 0 ? null : [.. g.Distinct(StringComparer.Ordinal)] }; done.Add(g.Count == 0 ? "all groups" : $"groups {string.Join(", ", g)}");
        }
        if (s.Idempotency is { } i && (i != (c.Idempotency ?? "") || s.IdempotencyHeader != c.IdempotencyHeader))
        {
            if (i is "" or Idempotency.No)
            {
                Stop();
                c = c with { Idempotency = i.Length == 0 ? null : i, IdempotencyHeader = null };
            }
            else
            {
                Permissions.Demand(a, Act.ClassifyRisk, env.Type); if (i is not (Idempotency.Safe or Idempotency.Idempotent or Idempotency.KeySupported)) throw new CodedException("INPUT_INVALID", "Choose how the API treats a repeated request.");
                if (i == Idempotency.Safe && !Risk.IsRead(t.Risk)) throw new CodedException("INPUT_INVALID", "Only a tool in a read class can be confirmed as one that only reads.", "Classify it first.");
                if (i == Idempotency.KeySupported && (s.IdempotencyHeader is not { } h || !Naming.IsKeyHeader(h))) throw new CodedException("INPUT_INVALID", "Give the name of the header that carries the key.");
                Seen(); done.Add($"because {Reason(s.Reason)}"); Stop(); c = c with { Idempotency = i, IdempotencyHeader = i == Idempotency.KeySupported ? s.IdempotencyHeader : null };
            }
            // What was confirmed before no longer holds. The active release would go on repeating, and an older one could bring it back. So calls stop until the next release, which needs the same right as confirming.
            void Stop() { if (c.Idempotency is null or Idempotency.No || t.PublishedName is null) return; Permissions.Demand(a, Act.ClassifyRisk, env.Type); t.NarrowedAt = int.MaxValue; done.Add("calls are refused until the next release"); }
            done.Insert(0, $"repeat safety {(i.Length == 0 ? Idempotency.No : i)}");
        }
        if (s.PerUser is { } per && per != (c.AuthMode == "per-user")) { Permissions.Demand(a, Act.ClassifyRisk, env.Type); c = c with { AuthMode = per ? "per-user" : null, Public = c.Public && !per }; done.Add(per ? "each person's own API account" : "shared API account"); }
        void Pointer(string p) { if (!JsonText.IsPointer(p)) throw new CodedException("INPUT_INVALID", $"'{UntrustedText.Clean(p, 60).Text}' is not a place in an answer. Write it like /error/message."); }
        if (s.ErrorFields is { } ef && !ef.SequenceEqual(c.ErrorFields ?? [])) { if (ef.Count > 5) throw new CodedException("INPUT_INVALID", "Name up to five fields with the reason for a refusal."); foreach (var p in ef) Pointer(p); c = c with { ErrorFields = ef.Count == 0 ? null : ef }; done.Add($"reasons shown from {(ef.Count == 0 ? "nowhere" : string.Join(", ", ef))}"); }
        if (s.PartialErrors is { } pe && pe != (c.PartialErrors ?? "")) { if (pe.Length > 0) Pointer(pe); c = c with { PartialErrors = pe.Length == 0 ? null : pe }; done.Add($"failed items in {(pe.Length == 0 ? "no field" : pe)}"); }
        if (s.PartialSuccesses is { } ps && ps != (c.PartialSuccesses ?? "")) { if (ps.Length > 0) Pointer(ps); c = c with { PartialSuccesses = ps.Length == 0 ? null : ps }; done.Add($"finished items in {(ps.Length == 0 ? "no field" : ps)}"); }
        if (s.NotProcessedStatuses is { } np && !np.Order().SequenceEqual((c.NotProcessedStatuses ?? []).Order()))
        {
            // It turns "may have happened" into "did not happen", so it needs the same care as a lower risk class.
            Permissions.Demand(a, Act.ClassifyRisk, env.Type); if (np.Count > 10 || np.Any(x => x is < 400 or > 599)) throw new CodedException("INPUT_INVALID", "Only a status from 400 to 599 can mean that nothing was processed.");
            if (np.Except(c.NotProcessedStatuses ?? []).Any()) { Seen(); done.Add($"because {Reason(s.Reason)}"); }
            if (t.PublishedName is not null && c.NotProcessedStatuses?.Except(np).Any() == true) { t.NarrowedAt = int.MaxValue; done.Add("calls are refused until the next release"); } // it would go on saying that nothing was saved
            c = c with { NotProcessedStatuses = np.Count == 0 ? null : [.. np.Distinct().Order()] }; done.Insert(0, np.Count == 0 ? "no status means not processed" : $"status {string.Join(", ", np)} means not processed");
        }
        if (s.StatusCheckTool is { } sc && sc != (c.StatusCheckTool ?? ""))
        {
            if (sc.Length > 0 && !db.Set<ToolRow>().Any(x => x.OrganizationId == t.OrganizationId && x.EnvironmentId == t.EnvironmentId && x.Name == sc && x.Id != t.Id && x.State != "Removed" && (x.Risk == Risk.ReadPublic || x.Risk == Risk.ReadSensitive))) throw new CodedException("INPUT_INVALID", $"'{UntrustedText.Clean(sc, 64).Text}' is not another tool here that only reads.");
            c = c with { StatusCheckTool = sc.Length == 0 ? null : sc }; done.Add(sc.Length == 0 ? "no check tool" : $"check tool {sc}");
        }
        if (s.Page is { } pg && (pg.Next.Length == 0 ? c.Page is not null : c.Page is null || c.Page.Next != pg.Next || !c.Page.Inputs.SequenceEqual(pg.Inputs)))
        {
            c = c with { Page = pg.Next.Length == 0 ? null : pg }; var op = Read<Operation>(t.Operation); if (c.Page is not null && ToolBuilder.Build(op, new(t.Id, t.Name, t.Risk, "", new("none"), Page: c.Page), new("", "", "", "")) is var trial && McpRuntime.Contracts.Paging.Problem(trial) is { } why) throw new CodedException("INPUT_INVALID", $"Pages: {why}");
            done.Add(c.Page is null ? "no pages" : $"next page from {pg.Next} into {string.Join(", ", pg.Inputs)}");
        }
        if (done.Count == 0) return; t.Choices = Write(c); Note(db, a.OrganizationId, t.Id, "settings", string.Join("; ", done), a.Id); log.Audited("tool.settings", t.Id, a.Id, a.OrganizationId);
    }, ct);
    /// <summary>Stops calls at once, before any release.</summary>
    public async Task SetDisabledAsync(Actor a, string toolId, bool disabled, CancellationToken ct)
    {
        var env = ""; await EditAsync(a, toolId, disabled ? Act.EmergencyDisable : Act.ReEnable, (db, t, _) =>
        {
            env = t.EnvironmentId; if (disabled && (t.State == "Disabled" || t.State != "Approved" && t.PublishedName is null) || !disabled && t.State != "Disabled") throw new CodedException("CONFLICT", disabled ? "Only an approved or published tool that is not disabled yet can be disabled." : "The tool is not disabled.");
            // A change that arrived meanwhile and cannot be served keeps the tool off until someone has checked it.
            t.State = disabled ? "Disabled" : t.PendingChange is not null && !Read<ToolChange>(t.PendingChange).KeepServing ? "Quarantined" : t.Approval is null ? "Discovered" : "Approved"; Note(db, a.OrganizationId, t.Id, disabled ? "disable" : "enable", "", a.Id);
        }, ct); Announce(a.OrganizationId, env);
    }

    // ---- building ----
    /// <summary>The definition a tool would have if it were published now.</summary>
    public Task<(ToolDefinition Tool, Destination Destination, CredentialPlacement? Credential)> DefinitionAsync(string org, string toolId, CancellationToken ct) => tenancy.RunAsync(org, async db =>
    {
        var t = await db.Set<ToolRow>().AsNoTracking().SingleOrDefaultAsync(x => x.OrganizationId == org && x.Id == toolId, ct) ?? throw Tenancy.NotFound(); var env = await OrganizationService.FindAsync(db, org, t.EnvironmentId, ct);
        var d = await db.Set<DestinationRow>().AsNoTracking().SingleAsync(x => x.OrganizationId == org && x.EnvironmentId == t.EnvironmentId && x.SourceId == t.SourceId, ct); var creds = await CredentialsAsync(db, org, t.EnvironmentId, ct);
        var def = Build(t, d, creds, env, "", []); return (def, new Destination(d.Id, d.Name, d.Origin, d.BasePath), creds.Where(c => c.Name == def.Auth.CredentialRef).Select(c => new CredentialPlacement(c.Name, c.Kind, c.Parameter, c.DestinationId)).FirstOrDefault());
    }, ct);

    private static bool NeedsAuth(Operation o) => o.Security is { Count: > 0 } s && !s.Any(r => r.Schemes.Count == 0);
    private static ToolDefinition Build(ToolRow t, DestinationRow d, IReadOnlyList<CredentialInfo> creds, EnvironmentInfo env, string snapshotHash, List<Problem> problems)
    {
        var op = Read<Operation>(t.Operation); var c = Read<StoredChoices>(t.Choices); var cred = creds.FirstOrDefault(x => x.DestinationId == d.Id);
        if (c.AuthMode == "per-user" && !env.Rules.PerUser) problems.Add(new($"{t.Name} must use each person's own API account. Switch on 'each person signs in to the API' under Settings, or change this tool.", t.Id, "credentials"));
        var service = c.AuthMode is { } m ? m is "service" or "per-user" : NeedsAuth(op) || (op.Security is null && cred is not null && !c.Public);
        if (service && cred is null) problems.Add(new($"{t.Name} needs a credential for {d.Origin}, and none is set up.", t.Id, "credentials"));
        var word = t.Risk switch { Risk.ReadPublic or Risk.ReadSensitive => "read", Risk.Write => "write", _ => "high-impact" };
        return ToolBuilder.Build(op, new(t.Id, t.Name, t.Risk, d.Id, service ? new("service", cred?.Name ?? "missing") : new("none"), c.Title, c.Description, c.Strict, c.Idempotency, c.IdempotencyHeader, c.Fixed, c.Scopes ?? (c.Public ? [] : [$"{env.ProjectSlug}.{word}"]), c.Groups, c.Public, c.TimeoutSeconds, c.ErrorFields, c.PartialErrors, c.PartialSuccesses, c.NotProcessedStatuses, c.StatusCheckTool, c.DecimalStrings, c.Page), new(t.SourceId, t.SnapshotId, snapshotHash, op.Pointer));
    }

    private async Task<Validation> ValidateAsync(PlatformDb db, string org, string envId, CancellationToken ct)
    {
        var env = await OrganizationService.FindAsync(db, org, envId, ct); var problems = new List<Problem>(); var draft = await db.Set<DraftRow>().AsNoTracking().SingleOrDefaultAsync(d => d.OrganizationId == org && d.EnvironmentId == envId, ct);
        var rows = await db.Set<ToolRow>().AsNoTracking().Where(t => t.OrganizationId == org && t.EnvironmentId == envId && t.State == "Approved").OrderBy(t => t.Name).ToListAsync(ct); var dests = await db.Set<DestinationRow>().AsNoTracking().Where(d => d.OrganizationId == org && d.EnvironmentId == envId && d.WithdrawnAt == null).ToListAsync(ct); var creds = await CredentialsAsync(db, org, envId, ct);
        var hashes = new Dictionary<string, string>(); foreach (var s in rows.Select(r => r.SnapshotId).Distinct()) hashes[s] = (await db.Database.SqlQuery<string>($"select raw_hash as \"Value\" from api_sources.snapshot where organization_id = {org} and id = {s}").ToListAsync(ct))[0];
        if (rows.Count == 0) problems.Add(new("No tool is approved.", null, "tools"));
        var tools = new List<ToolDefinition>();
        foreach (var t in rows)
        {
            if (t.Approval is null || Read<Approval>(t.Approval) is var ap && (ap.Fingerprint != Fingerprint(Read<Operation>(t.Operation)) || Risk.Rank(ap.Risk) < Risk.Rank(t.Risk))) { problems.Add(new($"{t.Name} changed after it was approved.", t.Id, "tools")); continue; }
            if (dests.FirstOrDefault(d => d.SourceId == t.SourceId) is not { } d) { problems.Add(new($"{t.Name} has no API address in this environment.", t.Id, "address")); continue; }
            try { tools.Add(Build(t, d, creds, env, hashes[t.SnapshotId], problems)); } catch (CodedException e) { problems.Add(new($"{t.Name}: {e.Message}", t.Id, "tools")); }
        }
        var used = tools.Select(t => t.Request.DestinationId).ToHashSet(); var refs = tools.Select(t => t.Auth.CredentialRef).ToHashSet();
        var candidate = new CatalogueRelease(CatalogueRelease.CurrentSchema, env.OrganizationSlug, env.ProjectSlug, env.Slug, 0, [.. dests.Where(d => used.Contains(d.Id)).OrderBy(d => d.Id, StringComparer.Ordinal).Select(d => new Destination(d.Id, d.Name, d.Origin, d.BasePath))], [.. creds.Where(c => refs.Contains(c.Name)).Select(c => new CredentialPlacement(c.Name, c.Kind, c.Parameter, c.DestinationId))], env.Policy, tools);
        if (!problems.Any(p => p.Area == "credentials")) problems.AddRange(Snapshot.Problems(candidate).Select(p => new Problem(p, rows.FirstOrDefault(r => p.StartsWith(r.Name + ":", StringComparison.Ordinal))?.Id)));
        if (env.Delivery == "private" && (env.Rules.Approvals != "off" || env.Rules.Masks || env.Rules.PerUser)) problems.Add(new("A private runtime cannot ask a person first, hide personal data or use each person's own account. Switch these rules off under Settings, or let EffortlessMCP itself serve this environment.", null, "settings"));
        if (env.Delivery == "hosted" && !env.Rules.PerUser && SecretOrigins is { } get)
        {
            var set = await get(org, envId, ct); foreach (var c in candidate.Credentials) if (!set.TryGetValue(c.Ref, out var o)) problems.Add(new($"The credential '{c.Ref}' has no value yet.", null, "credentials")); else if (o != candidate.Destinations.First(d => d.Id == c.DestinationId).Origin) problems.Add(new($"The credential '{c.Ref}' was entered for {o}. Enter it again for the new address.", null, "credentials"));
        }
        var active = await ActiveAsync(db, org, envId, ct); var before = active?.Content; string Core(ToolDefinition t) => JsonText.CanonicalHash(t with { Source = null });
        var old = before?.Tools.ToDictionary(t => t.Name, Core) ?? []; var now = tools.ToDictionary(t => t.Name, Core);
        return new(problems, draft?.Revision ?? 0, tools.Count, candidate, active?.Info, [.. now.Keys.Except(old.Keys)], [.. old.Keys.Except(now.Keys)], [.. now.Where(t => old.TryGetValue(t.Key, out var h) && h != t.Value).Select(t => t.Key)])
        { SettingsChanged = before is not null && JsonText.CanonicalHash(candidate with { Tools = [], Number = 0 }) != JsonText.CanonicalHash(before with { Tools = [], Number = 0 }) };
    }
    public Task<Validation> ValidateAsync(string org, string env, CancellationToken ct) => tenancy.RunAsync(org, db => ValidateAsync(db, org, env, ct), ct);

    /// <summary>True when a person chose a milder class than the rules, and the request or sign-in is no longer what they looked at.</summary>
    private static bool Lowered(ToolRow t, Operation old, Operation now, bool approving = false) => t.RiskDecision is not null && Read<RiskDecision>(t.RiskDecision) is { Stale: false } d && Asks(t, old, now, approving) && Risk.Rank(d.Risk) < Risk.Rank(RiskRules.Classify(now).Risk);
    /// <summary>True when the request, the sign-in or the server is not what it was. An input that a check held back is already in the stored fingerprint, so the waiting change has to be asked as well.</summary>
    private static bool Asks(ToolRow t, Operation old, Operation now, bool approving) => (old.Fingerprints.Input, old.Fingerprints.Authentication, old.Fingerprints.Destination) != (now.Fingerprints.Input, now.Fingerprints.Authentication, now.Fingerprints.Destination)
        || approving && t.PendingChange is not null && Read<ToolChange>(t.PendingChange).Changes.Any(c => c.Type.StartsWith("input-", StringComparison.Ordinal));
    /// <summary>The class a tool gets when its waiting change is approved. Who may approve it, and how, follows from this one.</summary>
    private static string Coming(ToolRow t)
    {
        if (t.PendingOperation is null) return t.Risk; var now = Read<Operation>(t.PendingOperation);
        return t.RiskDecision is not null && Read<RiskDecision>(t.RiskDecision) is { Stale: false } && !Lowered(t, Read<Operation>(t.Operation), now, approving: true) ? t.Risk : RiskRules.Classify(now).Risk;
    }
    /// <summary>A field name that is long enough to say something, as words.</summary>
    private static string? Sentence(string name) => name.Length > 24 && name.AsSpan().ContainsAny(" _-.") ? name.Replace('_', ' ').Replace('-', ' ').Replace('.', ' ') : null;
    /// <summary>Every text of an operation that a model could read, including the descriptions, values and long names of fields.</summary>
    private static string[] Flags(params Operation[] ops)
    {
        var b = new System.Text.StringBuilder();
        void Walk(JsonElement e)
        {
            if (e.ValueKind == JsonValueKind.Array) foreach (var x in e.EnumerateArray()) if (x.ValueKind == JsonValueKind.String) b.Append(x.GetString()).Append('\n'); else Walk(x);
            else if (e.ValueKind == JsonValueKind.Object) foreach (var p in e.EnumerateObject()) { if (Sentence(p.Name) is { } said) b.Append(said).Append('\n'); if (p.Value.ValueKind == JsonValueKind.String) { if (p.Name is "summary" or "description" or "title" or "$comment") b.Append(p.Value.GetString()).Append('\n'); } else Walk(p.Value); }
        }
        foreach (var o in ops) Walk(JsonSerializer.SerializeToElement(o, JsonText.Web)); return [.. UntrustedText.Suspicious(b.ToString())];
    }
    /// <summary>Takes back what a person said about repeats and about statuses that mean "not processed". Without it, a write is sent once.</summary>
    private static bool Forget(ToolRow t)
    {
        var c = Read<StoredChoices>(t.Choices); if (c.Idempotency is null or Idempotency.No && c.NotProcessedStatuses is null) return false;
        t.Choices = Write(c with { Idempotency = c.Idempotency == Idempotency.No ? c.Idempotency : null, IdempotencyHeader = null, NotProcessedStatuses = null }); return true;
    }
    private static void Reclassify(ToolRow t, Operation old, Operation now, bool approving = false)
    {
        var decided = t.RiskDecision is null ? null : Read<RiskDecision>(t.RiskDecision); var r = RiskRules.Classify(now); if (Lowered(t, old, now, approving)) { t.RiskDecision = Write(decided! with { Stale = true }); decided = null; if (Read<StoredChoices>(t.Choices) is { Public: true } c) { t.Choices = Write(c with { Public = false, AuthMode = null }); if (t.PublishedName is not null) t.NarrowedAt = int.MaxValue; } }
        // The same call may now do something else, so what was said about repeating it no longer counts.
        if (Asks(t, old, now, approving)) Forget(t);
        var was = t.Risk; if (decided is null or { Stale: true }) t.Risk = r.Risk; if (was != t.Risk) Forget(t); t.RiskReasons = Write(r.Reasons);
    }

    // ---- releases ----
    public async Task<ReleaseInfo> PublishAsync(Actor a, string environmentId, int draftRevision, string? idempotencyKey, CancellationToken ct)
    {
        var r = await tenancy.RunAsync(a.OrganizationId, async db =>
        {
            var env = await OrganizationService.FindAsync(db, a.OrganizationId, environmentId, ct); await LockAsync(db, a.OrganizationId, environmentId, ct); var hash = JsonText.CanonicalHash(new { environmentId, draftRevision });
            if (idempotencyKey is not null && await Idempotent.FindAsync(db, a.OrganizationId, $"publish:{idempotencyKey}", hash, ct) is { } had) return (await ReleasesAsync(db, a.OrganizationId, environmentId, ct)).First(x => x.Id == had);
            // Every edit takes this row first, so what is checked here is what is published.
            await db.Database.ExecuteSqlAsync($"select 1 from tool_registry.draft where organization_id = {a.OrganizationId} and environment_id = {environmentId} for update", ct);
            var v = await ValidateAsync(db, a.OrganizationId, environmentId, ct); Permissions.Demand(a, ToPublish(env, v.Candidate!), env.Type);
            if (v.DraftRevision != draftRevision) throw new CodedException("CONFLICT", "The draft changed after you checked it.", "Check it again and publish.");
            if (v.Problems.Count > 0) throw new CodedException("CATALOG_INVALID", string.Join(" ", v.Problems.Take(20).Select(p => p.Message)));
            var made = await ReleaseAsync(db, a.OrganizationId, environmentId, v, a.Id, "publish", ct);
            if (idempotencyKey is not null) await Idempotent.SaveAsync(db, a.OrganizationId, $"publish:{idempotencyKey}", hash, made.Id, ct);
            return made;
        }, ct);
        Announce(a.OrganizationId, environmentId); return r;
    }

    /// <summary>The right that a release needs. A restored release needs the same one as a new release with the same content.</summary>
    private static Act ToPublish(EnvironmentInfo env, CatalogueRelease r) => env.Type == "Production" || env.Type != "Development" && r.Tools.Any(t => !Risk.IsRead(t.Risk)) ? Act.PublishProduction : Act.PublishLow;
    private static Task<int> LockAsync(PlatformDb db, string org, string env, CancellationToken ct) => db.Database.ExecuteSqlAsync($"select pg_advisory_xact_lock(hashtextextended({org + env}, 7))", ct);

    private async Task<ReleaseInfo> ReleaseAsync(PlatformDb db, string org, string env, Validation v, string actor, string reason, CancellationToken ct)
    {
        var number = (await db.Set<ReleaseRow>().Where(r => r.OrganizationId == org && r.EnvironmentId == env).MaxAsync(r => (int?)r.Number, ct) ?? 0) + 1; var content = v.Candidate! with { Number = number };
        var text = System.Text.Encoding.UTF8.GetString(JsonText.Canonical(JsonSerializer.SerializeToElement(content, JsonText.Strict))); var hash = JsonText.Hash(System.Text.Encoding.UTF8.GetBytes(text)); var id = Ids.New("rel");
        await NarrowAsync(db, org, env, content, reason != "sync", ct);
        var summary = v.Active is null ? $"First release with {v.Tools} tools" : string.Join(", ", new[] { (v.Added.Count, "added"), (v.Removed.Count, "removed"), (v.Changed.Count, "changed") }.Where(x => x.Item1 > 0).Select(x => $"{x.Item1} {x.Item2}").DefaultIfEmpty("Settings changed"));
        db.Add(new ReleaseRow { OrganizationId = org, Id = id, EnvironmentId = env, Number = number, Content = text, Hash = hash, Signature = signer.Sign(Purpose.Release, new ReleaseSeal(org, env, number, hash)), CreatedAt = time.GetUtcNow(), CreatedBy = actor, Summary = summary }); await db.SaveChangesAsync(ct);
        db.Add(new ActivationRow { OrganizationId = org, EnvironmentId = env, ReleaseId = id, Reason = reason, Actor = actor, At = time.GetUtcNow() });
        await db.Set<ToolRow>().Where(t => t.OrganizationId == org && t.EnvironmentId == env && t.State == "Approved").ExecuteUpdateAsync(s => s.SetProperty(t => t.PublishedName, t => t.Name), ct);
        log.Audited("release.publish", id, actor, org); return new(id, number, hash, time.GetUtcNow(), actor, summary, v.Tools, true);
    }
    /// <summary>Remembers which tools this release offers to fewer people, so that no older release can give the wider access back.</summary>
    private async Task NarrowAsync(PlatformDb db, string org, string env, CatalogueRelease next, bool byPerson, CancellationToken ct)
    {
        static bool Narrower(ToolDefinition was, ToolDefinition now) => was.Public && !now.Public || now.Scopes.Except(was.Scopes).Any() || now.Groups is { Count: > 0 } g && (was.Groups is not { Count: > 0 } w || w.Except(g).Any())
            // Fewer repeats is a correction as well: an older release must not bring back that a write is sent twice.
            || was.Idempotency != Idempotency.No && now.Idempotency == Idempotency.No || was.Idempotency is Idempotency.Safe or Idempotency.Idempotent && now.Idempotency == Idempotency.KeySupported || was.Idempotency == Idempotency.KeySupported && now.Idempotency == Idempotency.KeySupported && was.IdempotencyHeader != now.IdempotencyHeader || was.Response.NotProcessedStatuses?.Except(now.Response.NotProcessedStatuses ?? []).Any() == true;
        var before = (await ActiveAsync(db, org, env, ct))?.Content.Tools.ToDictionary(t => t.ToolId) ?? [];
        // A tool that was away is compared with its last published form, however long ago that was.
        var back = next.Tools.Select(t => t.ToolId).Where(t => !before.ContainsKey(t)).ToList(); var away = back.Count == 0 ? [] : await db.Set<ToolRow>().Where(t => t.OrganizationId == org && t.EnvironmentId == env && back.Contains(t.Id) && t.PublishedName != null).Select(t => t.Id).ToHashSetAsync(ct);
        if (away.Count > 0) await foreach (var r in db.Set<ReleaseRow>().AsNoTracking().Where(r => r.OrganizationId == org && r.EnvironmentId == env).OrderByDescending(r => r.Number).AsAsyncEnumerable().WithCancellation(ct)) { foreach (var t in Open(r).Tools) if (away.Remove(t.ToolId)) before[t.ToolId] = t; if (away.Count == 0) break; }
        var less = next.Tools.Where(t => before.TryGetValue(t.ToolId, out var was) && Narrower(was, t)).Select(t => t.ToolId).ToList(); var closed = next.Tools.Where(t => byPerson || !t.Public).Select(t => t.ToolId).ToList();
        await db.Set<ToolRow>().Where(t => t.OrganizationId == org && t.EnvironmentId == env && (less.Contains(t.Id) || t.NarrowedAt == int.MaxValue && closed.Contains(t.Id))).ExecuteUpdateAsync(s => s.SetProperty(t => t.NarrowedAt, next.Number), ct);
    }
    public static Task<Dictionary<string, int>> NarrowedAsync(PlatformDb db, string org, string env, CancellationToken ct) => db.Set<ToolRow>().Where(t => t.OrganizationId == org && t.EnvironmentId == env && t.NarrowedAt != null && t.State != "Removed").OrderBy(t => t.Id).ToDictionaryAsync(t => t.Id, t => t.NarrowedAt!.Value, ct);
    private sealed record ReleaseSeal(string Organization, string Environment, int Number, string Hash);

    /// <summary>Makes an earlier release current again. The release itself does not change, and what was withdrawn stays withdrawn.</summary>
    public async Task RestoreAsync(Actor a, string environmentId, string releaseId, CancellationToken ct)
    {
        await tenancy.RunAsync(a.OrganizationId, async db =>
        {
            await LockAsync(db, a.OrganizationId, environmentId, ct); var env = await OrganizationService.FindAsync(db, a.OrganizationId, environmentId, ct);
            var r = await db.Set<ReleaseRow>().AsNoTracking().SingleOrDefaultAsync(x => x.OrganizationId == a.OrganizationId && x.EnvironmentId == environmentId && x.Id == releaseId, ct) ?? throw Tenancy.NotFound(); var content = Open(r); Permissions.Demand(a, ToPublish(env, content), env.Type);
            if (env.Delivery == "private" && (env.Rules.Approvals != "off" || env.Rules.Masks || env.Rules.PerUser)) throw new CodedException("CONFLICT", "A private runtime cannot keep the safety rules of this environment.", "Switch them off under Settings first.");
            // The release can be from a time when the environment was private and any port was fine.
            if (env.Delivery == "hosted") foreach (var u in content.Destinations.Select(d => d.Origin).Concat(content.Policy.Issuers.SelectMany(i => new[] { i.Issuer, i.MetadataUrl }))) if (Uri.TryCreate(u, UriKind.Absolute, out var at)) Permissions.DemandPort(a, at);
            await db.Database.ExecuteSqlAsync($"select 1 from tool_registry.draft where organization_id = {a.OrganizationId} and environment_id = {environmentId} for update", ct); // an edit takes this row before the tools, so a restore does too
            // A tool whose approval was taken back does not return with an old release. It returns when it is approved and published again.
            var ids = content.Tools.Select(t => t.ToolId).ToList(); await db.Set<ToolRow>().Where(t => t.OrganizationId == a.OrganizationId && t.EnvironmentId == environmentId && t.State == "Discovered" && t.PublishedName != null && ids.Contains(t.Id)).ExecuteUpdateAsync(s => s.SetProperty(t => t.NarrowedAt, int.MaxValue), ct);
            db.Add(new ActivationRow { OrganizationId = a.OrganizationId, EnvironmentId = environmentId, ReleaseId = r.Id, Reason = "restore", Actor = a.Id, At = time.GetUtcNow() }); log.Audited("release.restore", r.Id, a.Id, a.OrganizationId);
        }, ct); Announce(a.OrganizationId, environmentId);
    }

    /// <summary>The stored text must match its hash and its signature, or it is not used.</summary>
    private CatalogueRelease Open(ReleaseRow r)
    {
        if (JsonText.Hash(System.Text.Encoding.UTF8.GetBytes(r.Content)) != r.Hash || signer.Verify<ReleaseSeal>(r.Signature, Purpose.Release) != new ReleaseSeal(r.OrganizationId, r.EnvironmentId, r.Number, r.Hash)) throw new CodedException("CONFIG_SIGNATURE_INVALID", $"Release {r.Number} was changed after it was published.");
        return JsonSerializer.Deserialize<CatalogueRelease>(r.Content, JsonText.Strict)!;
    }
    public async Task<(ReleaseInfo Info, CatalogueRelease Content)?> ActiveAsync(PlatformDb db, string org, string env, CancellationToken ct)
    {
        var id = await db.Set<ActivationRow>().Where(x => x.OrganizationId == org && x.EnvironmentId == env).OrderByDescending(x => x.Id).Select(x => x.ReleaseId).FirstOrDefaultAsync(ct); if (id is null) return null;
        var r = await db.Set<ReleaseRow>().AsNoTracking().SingleAsync(x => x.OrganizationId == org && x.Id == id, ct); var c = Open(r); return (new(r.Id, r.Number, r.Hash, r.CreatedAt, r.CreatedBy, r.Summary, c.Tools.Count, true), c);
    }
    public static Task<string?> ActiveIdAsync(PlatformDb db, string org, string env, CancellationToken ct) => db.Set<ActivationRow>().Where(x => x.OrganizationId == org && x.EnvironmentId == env).OrderByDescending(x => x.Id).Select(x => x.ReleaseId).FirstOrDefaultAsync(ct);
    private static async Task<IReadOnlyList<ReleaseInfo>> ReleasesAsync(PlatformDb db, string org, string env, CancellationToken ct)
    {
        var active = await ActiveIdAsync(db, org, env, ct); var rows = await db.Set<ReleaseRow>().AsNoTracking().Where(r => r.OrganizationId == org && r.EnvironmentId == env).OrderByDescending(r => r.Number).Take(50).Select(r => new { r.Id, r.Number, r.Hash, r.CreatedAt, r.CreatedBy, r.Summary, r.Content }).ToListAsync(ct);
        return [.. rows.Select(r => { using var d = JsonDocument.Parse(r.Content, new() { MaxDepth = 256 }); return new ReleaseInfo(r.Id, r.Number, r.Hash, r.CreatedAt, r.CreatedBy, r.Summary, d.RootElement.GetProperty("tools").GetArrayLength(), r.Id == active); })];
    }
    public Task<IReadOnlyList<ReleaseInfo>> ReleasesAsync(string org, string env, CancellationToken ct) => tenancy.RunAsync(org, db => ReleasesAsync(db, org, env, ct), ct);
    public Task<(ReleaseInfo Info, CatalogueRelease Content)?> ActiveAsync(string org, string env, CancellationToken ct) => tenancy.RunAsync(org, db => ActiveAsync(db, org, env, ct), ct);

    /// <summary>Tools that must not be called whatever release is active: disabled by a person, or withdrawn because the API dropped them.</summary>
    public static Task<List<string>> DeniedAsync(PlatformDb db, string org, string env, CancellationToken ct) => db.Set<ToolRow>().Where(t => t.OrganizationId == org && t.EnvironmentId == env && t.PublishedName != null && (t.State == "Disabled" || t.State == "Removed" || t.State == "Quarantined" || db.Set<DestinationRow>().Any(d => d.OrganizationId == org && d.EnvironmentId == env && d.SourceId == t.SourceId && d.WithdrawnAt != null))).OrderBy(t => t.Id).Select(t => t.Id).ToListAsync(ct);

    // ---- synchronisation ----
    public Task<List<string>> EnvironmentsOfAsync(string org, string sourceId, CancellationToken ct) => tenancy.RunAsync(org, db => db.Set<DestinationRow>().Where(d => d.OrganizationId == org && d.SourceId == sourceId).Select(d => d.EnvironmentId).ToListAsync(ct), ct);

    /// <summary>
    /// Applies a new description of the API. Removals take effect at once, compatible changes are published if the environment allows it, and everything else waits for a person.
    /// </summary>
    /// <param name="confirmed">True when a second check confirmed a change that removes many tools.</param>
    public async Task<SyncResult> SynchroniseAsync(string org, string env, string sourceId, SnapshotInfo snap, bool confirmed, CancellationToken ct)
    {
        var result = await tenancy.RunAsync(org, async db =>
        {
            await LockAsync(db, org, env, ct); var info = await OrganizationService.FindAsync(db, org, env, ct);
            var rows = await db.Set<ToolRow>().Where(t => t.OrganizationId == org && t.EnvironmentId == env && t.SourceId == sourceId && t.State != "Removed").ToListAsync(ct); var now = snap.Report.Operations.Where(o => o.Operation is not null).ToDictionary(o => o.Key, o => o.Operation!, StringComparer.Ordinal);
            var live = rows.Where(t => t.State == "Approved" && t.PublishedName is not null).ToList(); var gone = live.Count(t => !now.ContainsKey(t.OperationKey));
            if (!confirmed && live.Count > 0 && (now.Count == 0 || gone * 2 > live.Count)) return new SyncResult(0, 0, 0, 0, true, null);
            int compatible = 0, waiting = 0, withdrawn = 0; await TouchAsync(db, org, env, "sync", ct);
            // A check may publish only its own changes. A tool that a person is still editing keeps its published form.
            var active = await ActiveAsync(db, org, env, ct); var dest = await db.Set<DestinationRow>().AsNoTracking().SingleOrDefaultAsync(d => d.OrganizationId == org && d.EnvironmentId == env && d.SourceId == sourceId, ct); var creds = await CredentialsAsync(db, org, env, ct); var drop = new HashSet<string>(); var replace = new Dictionary<string, ToolDefinition>();
            string Core(ToolDefinition d) => JsonText.CanonicalHash(d with { Source = null });
            ToolDefinition Define(ToolRow row) => Build(row, dest!, creds, info, snap.RawHash, []);
            foreach (var t in rows)
            {
                if (!now.TryGetValue(t.OperationKey, out var op))
                {
                    if (t.PublishedName is not null) { withdrawn++; drop.Add(t.Id); }
                    t.State = "Removed"; t.RemovedAt = time.GetUtcNow(); t.PendingOperation = t.PendingSnapshotId = t.PendingChange = null; Note(db, org, t.Id, "removed", $"snapshot {snap.Id}", "sync"); continue;
                }
                var old = Read<Operation>(t.Operation);
                if (t.State is "Discovered" || (t.State == "Quarantined" && t.PendingOperation is null)) // nobody approved it yet, so there is nothing to protect
                { if (Fingerprint(old) != Fingerprint(op)) { t.Operation = Write(op); t.SnapshotId = snap.Id; Reclassify(t, old, op); t.Suspicious = Flags(op); } continue; }
                var ch = Read<StoredChoices>(t.Choices); var strict = ch.Strict ?? !Risk.IsRead(t.Risk); var change = ChangeRules.Compare(old, op, t.Risk, strict);
                if (change.Changes.Count == 0) { if (t.PendingChange is not null) { t.PendingOperation = t.PendingSnapshotId = t.PendingChange = null; t.Suspicious = Flags(old); if (t.State == "Quarantined") t.State = "Approved"; } continue; } // the API went back to what was approved
                var served = ChangeRules.WithoutNewInputs(old, op); var flagged = Flags(old);
                if (change.Result == ChangeResult.Compatible && info.SyncCompatible && !Lowered(t, old, op) && ChangeRules.Settled(old, served, t.Risk, strict) && !Flags(served).Except(flagged).Any())
                {
                    var clean = active?.Content.Tools.FirstOrDefault(x => x.ToolId == t.Id) is { } published && Core(published) == Core(Define(t)); var ap = Read<Approval>(t.Approval!); var hidden = change.Changes.Where(c => c.Type == "input-added").ToList();
                    if (strict && served.Responses.Zip(op.Responses).Any(r => r.First.Schema?.GetRawText().Length != r.Second.Schema?.GetRawText().Length)) hidden.Add(new("output-text-added", "responses", null, "new descriptions, not shown to AI hosts yet", ChangeResult.Review));
                    served = served with { Fingerprints = op.Fingerprints }; t.Operation = Write(served); t.SnapshotId = snap.Id; t.Suspicious = Flags(served, op); t.Approval = Write(ap with { Fingerprint = Fingerprint(served) }); if (t.State == "Quarantined") t.State = "Approved";
                    if (hidden.Count > 0) { t.PendingOperation = Write(op); t.PendingSnapshotId = snap.Id; t.PendingChange = Write(change with { Changes = hidden }); } else t.PendingOperation = t.PendingSnapshotId = t.PendingChange = null;
                    if (clean) replace[t.Id] = Define(t); compatible++; Note(db, org, t.Id, "compatible-change", string.Join("; ", change.Changes.Take(10).Select(c => $"{c.Type} {c.Location}")), "sync"); continue;
                }
                waiting++; var text = Write(op); if (t.PendingOperation == text) continue;
                t.PendingOperation = text; t.PendingSnapshotId = snap.Id; t.PendingChange = Write(change); t.Suspicious = Flags(old, op); if (t.RiskDecision is not null) Reclassify(t, old, op); Note(db, org, t.Id, "change-waiting", string.Join("; ", change.Changes.Take(10).Select(c => $"{c.Type} {c.Location}")), "sync");
                if (t.State == "Approved" && !change.KeepServing) { t.State = "Quarantined"; if (t.PublishedName is not null) { withdrawn++; drop.Add(t.Id); } }
            }
            await db.SaveChangesAsync(ct); var added = await DiscoverAsync(db, org, env, sourceId, snap, "Quarantined", ct); int? release = null;
            if (active is { } current)
            {
                var was = current.Content.Tools.ToDictionary(x => x.ToolId, Core);
                // While an old release is active, a tool that was limited later is refused by comparing numbers. A new release gets a higher number, so such a tool must not be in it.
                if (current.Content.Tools.Any(x => drop.Contains(x.ToolId) || replace.TryGetValue(x.ToolId, out var r) && was[x.ToolId] != Core(r)))
                { var limited = await NarrowedAsync(db, org, env, ct); drop.UnionWith(current.Content.Tools.Where(x => limited.TryGetValue(x.ToolId, out var n) && n > current.Info.Number).Select(x => x.ToolId)); }
                var tools = current.Content.Tools.Where(x => !drop.Contains(x.ToolId)).Select(x => replace.GetValueOrDefault(x.ToolId) ?? x).ToList();
                var removed = current.Content.Tools.Where(x => drop.Contains(x.ToolId)).Select(x => x.Name).ToList(); var changed = tools.Where(x => was[x.ToolId] != Core(x)).Select(x => x.Name).ToList(); var next = current.Content with { Tools = tools };
                if (removed.Count + changed.Count > 0 && Snapshot.Problems(next).Count == 0) release = (await ReleaseAsync(db, org, env, new([], 0, tools.Count, next, current.Info, [], removed, changed), "sync", "sync", ct)).Number;
            }
            return new SyncResult(compatible, waiting, withdrawn, added, false, release);
        }, ct);
        Announce(org, env); return result;
    }
}
