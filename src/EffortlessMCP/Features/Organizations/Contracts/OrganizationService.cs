using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using EffortlessMCP.Features.Guard.Contracts;
using EffortlessMCP.Features.Identity.Data;
using EffortlessMCP.Features.Observability.Contracts;
using EffortlessMCP.Features.Organizations.Data;
using EffortlessMCP.Features.ToolRegistry.Contracts;
using EffortlessMCP.Shared;
using EffortlessMCP.Shared.Data;
using Microsoft.EntityFrameworkCore;

namespace EffortlessMCP.Features.Organizations.Contracts;

public sealed record OrganizationInfo(string Id, string Name, string Slug, string Role);
public sealed record ProjectInfo(string Id, string Name, string Slug, string ETag, IReadOnlyList<EnvironmentInfo> Environments);
public sealed record EnvironmentInfo(string OrganizationId, string OrganizationSlug, string ProjectId, string ProjectSlug, string ProjectName, string Id, string Name, string Slug, string Type, string Delivery, bool Disabled, bool SyncCompatible, EnvironmentPolicy Policy, string ETag, DateTimeOffset? CaptureUntil = null, GuardSettings? Guard = null) { public GuardSettings Rules => Guard ?? GuardSettings.None; }

public sealed partial class OrganizationService(Tenancy tenancy, ILogger<OrganizationService> log)
{
    private static readonly HashSet<string> Reserved = ["admin", "api", "app", "assets", "auth", "billing", "docs", "health", "help", "hooks", "link", "local", "login", "mcp", "effortlessmcp", "new", "public", "runtime", "settings", "signin", "signout", "status", "support", "system", "well-known", "www"];
    private static readonly string[] Types = ["Development", "Staging", "Production"];
    public async Task<bool> MayCreateAsync(string userId, CancellationToken ct) => userId == LocalOperator || await tenancy.PlatformAsync(db => db.Set<AccountRow>().AnyAsync(x => x.Email == userId && x.Creator, ct), ct);
    /// <summary>The one person of a server on their own computer. Everyone else has an account, named by an e-mail address.</summary>
    public const string LocalOperator = "operator";
    public static EnvironmentPolicy DefaultPolicy { get; } = new(false, [], []);

    public static string Slug(string? s) => s is not null && SlugForm().IsMatch(s) && !Reserved.Contains(s) ? s : throw new CodedException("INPUT_INVALID", "The short name needs 3 to 40 lowercase letters, digits or hyphens, and cannot be a reserved word.");
    public static string Suggest(string name) { var s = Naming.Snake(name).Replace('_', '-'); s = s.Length > 40 ? s[..40].Trim('-') : s; return s.Length == 0 ? "my-api" : s.Length < 3 || Reserved.Contains(s) ? s + "-api" : s; }
    private static string Name(string? s) => UntrustedText.Clean(s ?? "", 100).Text is { Length: > 0 } n ? n : throw new CodedException("INPUT_INVALID", "Enter a name.");

    public async Task<OrganizationInfo> CreateAsync(string userId, string name, string slug, CancellationToken ct)
    {
        name = Name(name); slug = Slug(slug); var id = Ids.New("org"); if (!await MayCreateAsync(userId, ct)) throw new CodedException("PERMISSION_DENIED", "Your account cannot make an organisation.", "Ask the person who runs this server, or join an organisation that exists.");
        // Row security hides other organisations, so the unique index is what decides.
        await tenancy.RunAsync(id, db => { db.Add(new OrganizationRow { OrganizationId = id, Name = name, Slug = slug }); db.Add(new MembershipRow { OrganizationId = id, UserId = userId, Role = "Owner" }); return Task.CompletedTask; }, ct);
        log.Audited("organization.create", id, userId, id); return new(id, name, slug, "Owner");
    }

    public async Task<IReadOnlyList<OrganizationInfo>> ForUserAsync(string userId, CancellationToken ct)
    {
        var ids = await tenancy.PlatformAsync(db => db.Database.SqlQuery<string>($"select scan.organizations_of({userId}) as \"Value\"").ToListAsync(ct), ct); var list = new List<OrganizationInfo>();
        foreach (var id in ids) if (await tenancy.RunAsync(id, db => (from o in db.Set<OrganizationRow>() join m in db.Set<MembershipRow>() on o.OrganizationId equals m.OrganizationId where o.OrganizationId == id && m.UserId == userId && o.State == "Active" select new OrganizationInfo(o.OrganizationId, o.Name, o.Slug, m.Role)).FirstOrDefaultAsync(ct), ct) is { } i) list.Add(i);
        return [.. list.OrderBy(o => o.Name, StringComparer.OrdinalIgnoreCase)];
    }

    /// <summary>An organisation that does not exist and one the user is not in look the same.</summary>
    public async Task<(OrganizationInfo Organization, Actor Actor)> EnterAsync(string userId, string slug, CancellationToken ct)
    {
        var id = await tenancy.PlatformAsync(db => db.Database.SqlQuery<string?>($"select scan.organization_by_slug({slug}) as \"Value\"").SingleOrDefaultAsync(ct), ct) ?? throw Tenancy.NotFound();
        var o = await tenancy.RunAsync(id, db => (from x in db.Set<OrganizationRow>() join m in db.Set<MembershipRow>() on x.OrganizationId equals m.OrganizationId where x.OrganizationId == id && m.UserId == userId select new OrganizationInfo(x.OrganizationId, x.Name, x.Slug, m.Role)).FirstOrDefaultAsync(ct), ct) ?? throw Tenancy.NotFound();
        return (o, new(userId, o.Id, o.Role));
    }

    public Task<ProjectInfo> CreateProjectAsync(Actor a, string name, string slug, CancellationToken ct)
    {
        Permissions.Demand(a, Act.ManageProjects); name = Name(name); slug = Slug(slug); var id = Ids.New("prj");
        return tenancy.RunAsync(a.OrganizationId, async db =>
        {
            if (await db.Set<ProjectRow>().AnyAsync(p => p.OrganizationId == a.OrganizationId && p.Slug == slug, ct))
            {
                var taken = await db.Set<ProjectRow>().Where(p => p.OrganizationId == a.OrganizationId).Select(p => p.Slug).ToListAsync(ct); var n = 2; while (taken.Contains($"{slug}-{n}")) n++;
                throw new CodedException("CONFLICT", $"The short name '{slug}' is already used.", $"'{slug}-{n}' is free.");
            }
            db.Add(new ProjectRow { OrganizationId = a.OrganizationId, Id = id, Name = name, Slug = slug });
            foreach (var t in Types)
                db.Add(new EnvironmentRow { OrganizationId = a.OrganizationId, Id = Ids.New("env"), ProjectId = id, Name = t, Slug = t.ToLowerInvariant(), Type = t, VerifierKey = RandomNumberGenerator.GetBytes(32), Policy = JsonSerializer.Serialize(DefaultPolicy, JsonText.Web), Approvals = GuardSettings.Fresh.Approvals, ToolSearch = GuardSettings.Fresh.ToolSearch });
            await db.SaveChangesAsync(ct); log.Audited("project.create", id, a.Id, a.OrganizationId);
            return (await ReadAsync(db, a.OrganizationId, p => p.Id == id, ct))[0];
        }, ct);
    }

    public Task<IReadOnlyList<ProjectInfo>> ProjectsAsync(Actor a, string? after, int size, CancellationToken ct)
    {
        Permissions.Demand(a, Act.View); size = Math.Clamp(size, 1, 100);
        return tenancy.RunAsync(a.OrganizationId, async db => { var page = await db.Set<ProjectRow>().Where(p => p.OrganizationId == a.OrganizationId && (after == null || string.Compare(p.Slug, after) > 0)).OrderBy(p => p.Slug).Take(size).Select(p => p.Id).ToListAsync(ct); return await ReadAsync(db, a.OrganizationId, p => page.Contains(p.Id), ct); }, ct);
    }

    private static async Task<IReadOnlyList<ProjectInfo>> ReadAsync(PlatformDb db, string org, System.Linq.Expressions.Expression<Func<ProjectRow, bool>> which, CancellationToken ct)
    {
        var slug = await db.Set<OrganizationRow>().Where(o => o.OrganizationId == org).Select(o => o.Slug).SingleAsync(ct);
        var projects = await db.Set<ProjectRow>().Where(p => p.OrganizationId == org).Where(which).OrderBy(p => p.Slug).ToListAsync(ct); var ids = projects.Select(p => p.Id).ToList();
        var envs = await db.Set<EnvironmentRow>().Where(e => e.OrganizationId == org && ids.Contains(e.ProjectId)).ToListAsync(ct);
        return [.. projects.Select(p => new ProjectInfo(p.Id, p.Name, p.Slug, Tag(p.Version), [.. envs.Where(e => e.ProjectId == p.Id).OrderBy(e => e.Type switch { "Development" => 0, "Staging" => 1, _ => 2 }).Select(e => Info(slug, p, e))]))];
    }
    private static string Tag(uint v) => $"\"{v:x}\"";
    private static EnvironmentInfo Info(string org, ProjectRow p, EnvironmentRow e) => new(e.OrganizationId, org, p.Id, p.Slug, p.Name, e.Id, e.Name, e.Slug, e.Type, e.Delivery, e.Disabled, e.SyncCompatible, JsonSerializer.Deserialize<EnvironmentPolicy>(e.Policy, JsonText.Web)!, Tag(e.Version), e.CaptureUntil, new(e.Approvals, e.MaskPersonal, e.MaskFields, e.ToolSearch, e.PerUser));

    public async Task<ProjectInfo> RenameProjectAsync(Actor a, string projectId, string name, string? ifMatch, CancellationToken ct)
    {
        Permissions.Demand(a, Act.ManageProjects); name = Name(name);
        return await tenancy.RunAsync(a.OrganizationId, async db =>
        {
            var p = await db.Set<ProjectRow>().SingleOrDefaultAsync(x => x.OrganizationId == a.OrganizationId && x.Id == projectId, ct) ?? throw Tenancy.NotFound();
            Match(ifMatch, Tag(p.Version), $"The current name is '{p.Name}'."); p.Name = name; await db.SaveChangesAsync(ct); return (await ReadAsync(db, a.OrganizationId, x => x.Id == projectId, ct))[0];
        }, ct);
    }

    public static void Match(string? ifMatch, string current, string now)
    {
        if (string.IsNullOrEmpty(ifMatch)) throw new CodedException("PRECONDITION_REQUIRED", "Send the version you loaded in If-Match.");
        if (ifMatch != current) throw new CodedException("CONFLICT", $"This changed after you opened it. {now}", "Check the current values and save again.");
    }

    public async Task<EnvironmentInfo> EnvironmentAsync(string organizationId, string environmentId, CancellationToken ct) => await tenancy.RunAsync(organizationId, db => FindAsync(db, organizationId, environmentId, ct), ct);
    public static async Task<EnvironmentInfo> FindAsync(PlatformDb db, string org, string environmentId, CancellationToken ct)
    {
        var x = await (from e in db.Set<EnvironmentRow>() join p in db.Set<ProjectRow>() on new { e.OrganizationId, Id = e.ProjectId } equals new { p.OrganizationId, p.Id } join o in db.Set<OrganizationRow>() on e.OrganizationId equals o.OrganizationId where e.OrganizationId == org && e.Id == environmentId select new { e, p, o.Slug }).SingleOrDefaultAsync(ct) ?? throw Tenancy.NotFound();
        return Info(x.Slug, x.p, x.e);
    }
    public Task<IReadOnlyList<EnvironmentInfo>> EnvironmentsOfAsync(string org, string projectId, CancellationToken ct) => tenancy.RunAsync(org, async db => (IReadOnlyList<EnvironmentInfo>)((await ReadAsync(db, org, p => p.Id == projectId, ct)).SingleOrDefault() ?? throw Tenancy.NotFound()).Environments, ct);
    public static Task<byte[]> VerifierKeyAsync(PlatformDb db, string org, string environmentId, CancellationToken ct) => db.Set<EnvironmentRow>().Where(e => e.OrganizationId == org && e.Id == environmentId).Select(e => e.VerifierKey).SingleAsync(ct);

    public static Task<string[]> RefusedIssuersAsync(PlatformDb db, string org, string environmentId, CancellationToken ct) => db.Set<EnvironmentRow>().Where(e => e.OrganizationId == org && e.Id == environmentId).Select(e => e.RefusedIssuers).SingleAsync(ct);

    public Task<EnvironmentInfo> UpdateEnvironmentAsync(Actor a, string environmentId, string? ifMatch, string? delivery, bool? syncCompatible, EnvironmentPolicy? policy, CancellationToken ct) => tenancy.RunAsync(a.OrganizationId, async db =>
    {
        var e = await db.Set<EnvironmentRow>().SingleOrDefaultAsync(x => x.OrganizationId == a.OrganizationId && x.Id == environmentId, ct) ?? throw Tenancy.NotFound();
        Permissions.Demand(a, policy is null && syncCompatible is null ? Act.ManageProjects : Act.SetPolicy, e.Type); Match(ifMatch, Tag(e.Version), "Another person saved these settings.");
        // A private runtime may use any port. What was entered for it is checked when the hosted service takes over.
        if (delivery == "hosted" && e.Delivery != "hosted")
        {
            await db.Database.ExecuteSqlAsync($"select pg_advisory_xact_lock(hashtextextended({a.OrganizationId + environmentId}, 7))", ct); // as for a release or an address, so that none arrives meanwhile
            var live = await db.Database.SqlQuery<string>($"""
                with active as (select r.content::json as c from tool_registry.activation x join tool_registry.release r on r.organization_id = x.organization_id and r.id = x.release_id where x.organization_id = {a.OrganizationId} and x.environment_id = {environmentId} order by x.id desc limit 1)
                select d->>'origin' as "Value" from active, json_array_elements(c->'destinations') d
                union select coalesce(i->>k, '') from active, json_array_elements(c->'policy'->'issuers') i, unnest(array['issuer', 'metadataUrl']) k
                """).ToListAsync(ct);
            var there = await db.Database.SqlQuery<string>($"select origin as \"Value\" from tool_registry.destination where organization_id = {a.OrganizationId} and environment_id = {environmentId} and origin <> ''").ToListAsync(ct);
            var signIn = (policy ?? JsonSerializer.Deserialize<EnvironmentPolicy>(e.Policy, JsonText.Web))?.Issuers?.SelectMany(i => new[] { i?.Issuer, i?.MetadataUrl }) ?? [];
            foreach (var u in there.Concat(live).Concat(signIn)) if (Uri.TryCreate(u, UriKind.Absolute, out var at)) Permissions.DemandPort(a, at);
        }
        if (delivery is not null) e.Delivery = delivery is "hosted" or "private" ? delivery : throw new CodedException("INPUT_INVALID", "Choose where the environment runs.");
        if (e.Delivery == "private" && (e.Approvals != "off" || e.MaskPersonal || e.MaskFields.Length > 0 || e.PerUser)) throw new CodedException("CONFLICT", "A private runtime cannot ask a person first, hide personal data or use each person's own account.", "Somebody who may change the safety rules must switch these off first.");
        if (syncCompatible is { } s) e.SyncCompatible = s; if (delivery is not null && e.Type == "Production") Permissions.Demand(a, Act.PublishProduction, e.Type); // it changes who serves the live tools
        if (policy is not null)
        {
            policy = Checked(policy);
            if ((delivery ?? e.Delivery) == "hosted") { var had = JsonSerializer.Deserialize<EnvironmentPolicy>(e.Policy, JsonText.Web)?.Issuers?.SelectMany(i => new[] { i.Issuer, i.MetadataUrl }).ToHashSet() ?? []; foreach (var u in policy.Issuers.SelectMany(i => new[] { i.Issuer, i.MetadataUrl })) if (u is not null && !had.Contains(u)) Permissions.DemandPort(a, new Uri(u)); }
            var keep = policy.Issuers.Select(i => i.Term).ToHashSet(); e.RefusedIssuers = [.. e.RefusedIssuers.Concat(JsonSerializer.Deserialize<EnvironmentPolicy>(e.Policy, JsonText.Web)?.Issuers?.Select(i => i.Term) ?? []).Distinct().Where(i => !keep.Contains(i))];
            e.Policy = JsonSerializer.Serialize(policy, JsonText.Web);
        }
        await db.SaveChangesAsync(ct); log.Audited("environment.update", environmentId, a.Id, a.OrganizationId); return await FindAsync(db, a.OrganizationId, environmentId, ct);
    }, ct);

    private static readonly HashSet<string> Signed = ["RS256", "RS384", "RS512", "PS256", "PS384", "PS512", "ES256", "ES384", "ES512"];
    /// <summary>What is stored is complete and well formed, so that nothing that reads it later can fail on it.</summary>
    private static EnvironmentPolicy Checked(EnvironmentPolicy p)
    {
        static CodedException Bad(string why) => new("INPUT_INVALID", why); static bool Web(string? s) => s is { Length: <= 2000 } && Uri.TryCreate(s, UriKind.Absolute, out var u) && u.Scheme is "https" or "http" && u.UserInfo.Length == 0 && u.Fragment.Length == 0;
        var issuers = (p.Issuers ?? []).Select(i => i is null || !Web(i.Issuer) ? throw Bad("The address of a sign-in service is not valid.") : i with { MetadataUrl = string.IsNullOrWhiteSpace(i.MetadataUrl) ? null : Web(i.MetadataUrl) ? i.MetadataUrl : throw Bad("The address of the sign-in service's metadata is not valid."), Algorithms = i.Algorithms is not { Count: > 0 } g ? ["RS256", "ES256", "PS256"] : g.All(Signed.Contains) ? g : throw Bad("The sign-in service may use only RS256, RS384, RS512, PS256, PS384, PS512, ES256, ES384 or ES512."), GroupsClaim = string.IsNullOrWhiteSpace(i.GroupsClaim) ? "groups" : i.GroupsClaim }).ToList();
        if (issuers.Count > 10 || (p.AllowedOrigins?.Count ?? 0) > 100 || p.AllowedOrigins?.Any(string.IsNullOrEmpty) == true) throw Bad("The list of sign-in services or web origins is not valid.");
        return p with { Issuers = issuers, AllowedOrigins = p.AllowedOrigins ?? [] };
    }

    /// <summary>Rules for every call. They take effect at once and do not wait for a release.</summary>
    public Task<EnvironmentInfo> SetRulesAsync(Actor a, string environmentId, string? ifMatch, GuardSettings r, CancellationToken ct) => tenancy.RunAsync(a.OrganizationId, async db =>
    {
        var e = await db.Set<EnvironmentRow>().SingleOrDefaultAsync(x => x.OrganizationId == a.OrganizationId && x.Id == environmentId, ct) ?? throw Tenancy.NotFound(); Permissions.Demand(a, Act.SetPolicy, e.Type); Match(ifMatch, Tag(e.Version), "Another person saved these settings.");
        if (r.Approvals is not ("off" or "high-impact" or "writes") || r.ToolSearch is not ("off" or "auto" or "on")) throw new CodedException("INPUT_INVALID", "Choose one of the offered values.");
        var fields = (r.MaskFields ?? []).Select(f => f.Trim()).Where(f => f.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToArray(); if (fields.Length > 100 || fields.Any(f => f.Length > 100)) throw new CodedException("INPUT_INVALID", "Name at most 100 fields to hide.");
        if (e.Delivery == "private" && (r.Approvals != "off" || r.MaskPersonal || fields.Length > 0 || r.PerUser)) throw new CodedException("CONFLICT", "A private runtime does not know these rules, so they would not protect anything.");
        if (e.PerUser && !r.PerUser && await db.Database.SqlQuery<bool>($"select exists(select 1 from tool_registry.tool where organization_id = {a.OrganizationId} and environment_id = {environmentId} and choices::json->>'authMode' = 'per-user') as \"Value\"").SingleAsync(ct)) throw new CodedException("CONFLICT", "Some tools must use each person's own API account.", "Change that in the settings of these tools first.");
        e.Approvals = r.Approvals; e.MaskPersonal = r.MaskPersonal; e.MaskFields = fields; e.ToolSearch = r.ToolSearch; e.PerUser = r.PerUser; await db.SaveChangesAsync(ct); log.Audited("environment.rules", environmentId, a.Id, a.OrganizationId); return await FindAsync(db, a.OrganizationId, environmentId, ct);
    }, ct);

    /// <summary>Takes effect at once and does not wait for a release.</summary>
    public Task SetDisabledAsync(Actor a, string environmentId, bool disabled, CancellationToken ct) => tenancy.RunAsync(a.OrganizationId, async db =>
    {
        var e = await db.Set<EnvironmentRow>().SingleOrDefaultAsync(x => x.OrganizationId == a.OrganizationId && x.Id == environmentId, ct) ?? throw Tenancy.NotFound();
        Permissions.Demand(a, disabled ? Act.EmergencyDisable : Act.ReEnable, e.Type); e.Disabled = disabled; log.Audited(disabled ? "environment.disable" : "environment.enable", environmentId, a.Id, a.OrganizationId);
    }, ct);

    [GeneratedRegex("^[a-z0-9](?:[a-z0-9-]{1,38})[a-z0-9]\\z")] private static partial Regex SlugForm();
}
