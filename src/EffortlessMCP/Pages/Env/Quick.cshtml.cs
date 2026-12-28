using EffortlessMCP.Features.ApiSources.Contracts;
using EffortlessMCP.Features.Credentials.Contracts;
using EffortlessMCP.Features.McpRuntime.Contracts;
using EffortlessMCP.Features.Organizations.Contracts;
using EffortlessMCP.Features.RuntimeFleet.Contracts;
using EffortlessMCP.Features.ToolRegistry.Contracts;
using EffortlessMCP.Shared;
using EffortlessMCP.Shared.Data;
using Microsoft.AspNetCore.Mvc;

namespace EffortlessMCP.Pages.Env;

/// <summary>The short way, step 2: choose tools, give the API's key, publish and get the MCP address. Development only. Every ticked tool is an approval by the person who ticked it.</summary>
public sealed class QuickModel(OrganizationService o, CatalogueService catalogue, SourceService sources, Vault vault, FleetService fleet, ApiSignIn signIn, CatalogueHost served) : EnvPage(o)
{
    public IReadOnlyList<ToolInfo> Tools { get; private set; } = [];
    public DestinationInfo? Target { get; private set; }
    public string Kind { get; private set; } = "";
    public string? Parameter { get; private set; }
    public bool HasSecret { get; private set; }
    public bool Live { get; private set; }
    public string? NewKey { get; private set; }
    public HashSet<string>? Picked { get; private set; }
    public SignInRecipe? Recipe { get; private set; }
    [BindProperty(SupportsGet = true)] public string? Goal { get; set; }
    public HashSet<string> Suggested { get; private set; } = [];
    /// <summary>A first question for the AI, made from a tool that only reads and needs no input.</summary>
    public string? Ask { get; private set; }
    /// <summary>A long list of ticks that nobody chose is worse than none: an AI picks badly among many tools.</summary>
    private bool _few;
    public bool Ticked(ToolInfo t) => Picked is { } p ? p.Contains(t.Id) : Live ? t.State == "Approved" : _few && t.Recommended;
    /// <summary>A person who has an account gets a key of their own, so that calls are recorded under their name.</summary>
    private bool Personal => Actor.Id != OrganizationService.LocalOperator;
    public string McpAddress => $"{Request.Scheme}://{Request.Host}/mcp/{OrgSlug}/{ProjectSlug}/{EnvSlug}";
    protected override async Task EnterAsync() { await base.EnterAsync(); if (Env.Type != "Development" || Env.Delivery != "hosted") throw Tenancy.NotFound(); }
    protected override async Task LoadAsync()
    {
        var org = Actor.OrganizationId; Tools = (await catalogue.ToolsAsync(org, Env.Id, new(), null, 1000, Ct)).Tools; Target = await catalogue.DestinationsAsync(org, Env.Id, Ct) is [var first, ..] ? first : null; HasSecret = (await vault.StatusAsync(org, Env.Id, Ct)).Count > 0; Live = await catalogue.ActiveAsync(org, Env.Id, Ct) is not null;
        _few = Tools.Count(t => t.Recommended) <= 15; Tools = [.. Tools.OrderBy(t => Risk.Rank(t.Risk) switch { 0 or 1 => 0, 2 => 1, _ => 2 })];
        if (!string.IsNullOrWhiteSpace(Goal))
        {
            var found = ToolSearch.Of(Tools.Where(t => t.State != "Disabled" && !t.OneByOne && t.Suspicious.Count == 0)).Find(Goal.Length > 300 ? Goal[..300] : Goal, 20); var best = found.Count > 0 ? found[0].Score : 0; Suggested = [.. found.Where((x, i) => i < 3 || x.Score > best * .5).Select(x => x.Item.Id)];
            Tools = [.. Tools.OrderByDescending(t => Suggested.Contains(t.Id))]; Picked ??= [.. Suggested, .. Tools.Where(t => t.State == "Approved").Select(t => t.Id)];
        }
        else Tools = [.. Tools.OrderByDescending(Ticked)];
        if (NewKey is not null) Ask = Tools.Where(t => t.State == "Approved" && Risk.IsRead(t.Risk)).OrderBy(t => t.Operation.Parameters.Count(p => p.Required)).FirstOrDefault()?.Title;
        var fresh = Kind.Length == 0 && Problems.Count == 0;
        if (Recipe is null && Target is not null) { Recipe = (await vault.RenewalsAsync(org, Env.Id, Ct)).Values.FirstOrDefault(); if (Kind.Length == 0 && Recipe is { } known) Kind = known.Method; if (Recipe is null && ApiSignIn.Guess(Tools.Select(t => t.Operation)) is { } g) Recipe = new("login", Target.Origin + Target.BasePath.TrimEnd('/') + g.Path, g.User, g.Password); }
        if (Kind.Length == 0 && Target is { } d && await sources.LatestAsync(org, d.SourceId, Ct) is { } id && (await sources.SnapshotAsync(org, id, Ct)).Report.SecuritySchemes.FirstOrDefault(s => s.Type is "apiKey" or "http") is { } s) (Kind, Parameter) = s.Type == "apiKey" ? (s.In == "query" ? "query" : "header", s.ParameterName) : (s.Scheme == "basic" ? "basic" : "bearer", null);
        // Someone who sees the page for the first time: a stored login stays, and signing in is easier than finding a token.
        if (fresh) Kind = HasSecret || Live ? "" : Kind == "bearer" && Recipe is { Address.Length: > 0 } ? "login" : Kind;
    }
    private bool _saved;
    public async Task<IActionResult> OnPostAsync(string[]? pick, string? kind, string? parameter, string? secret, string? origin)
    {
        var items = (pick ?? []).Select(p => p.Split('|')).Where(p => p.Length == 2).DistinctBy(p => p[0]).ToList(); Picked = [.. items.Select(p => p[0])]; Kind = kind ?? ""; if (SignInFields.Is(kind)) Recipe = SignInFields.Shown(Request.Form, kind!); Parameter = parameter; Need(items.Count > 0, "tools", "Tick at least one thing that the AI may do.");
        Need(string.IsNullOrEmpty(secret) || Kind.Length > 0, "kind", "Choose how the API expects its key."); Need(Kind != "basic" || string.IsNullOrEmpty(secret) || secret.Contains(':', StringComparison.Ordinal), "secret", "For a user name and password, write user:password.");
        var page = await Show(async () =>
        {
            var org = Actor.OrganizationId; var d = (await catalogue.DestinationsAsync(org, Env.Id, Ct)) is [var first, ..] ? first : throw new CodedException("CATALOG_INVALID", "This API has no address yet.", "Start again from the first step.");
            foreach (var p in items) await catalogue.ApproveAsync(Actor, Env.Id, [(p[0], p[1])], Ct);
            foreach (var t in (await catalogue.ToolsAsync(org, Env.Id, new(State: "Approved"), null, 1000, Ct)).Tools) if (!Picked.Contains(t.Id)) await catalogue.WithdrawAsync(Actor, t.Id, Ct);
            if (Kind.Length > 0 && string.IsNullOrEmpty(secret) && Request.Form["signInPassword"].ToString().Length == 0 && Request.Form["refreshToken"].ToString().Length == 0 && (await vault.StatusAsync(org, Env.Id, Ct)).Count == 0) throw new CodedException("INPUT_INVALID", SignInFields.Is(Kind) ? "Enter the user name and the password." : "Enter the key or token of the API.", "If the API needs no login, choose \"No, anyone can use it\".");
            SignInRecipe? recipe = null; var place = Kind; if (SignInFields.Is(Kind) && (Request.Form["signInPassword"].ToString().Length > 0 || Request.Form["refreshToken"].ToString().Length > 0)) { var (r, s0, _) = await SignInFields.ReadAsync(Request.Form, Kind, signIn, Actor); (recipe, secret, place) = (r, s0.Text(), "bearer"); }
            if (!string.IsNullOrEmpty(secret))
            {
                var name = (await catalogue.CredentialsAsync(org, Env.Id, Ct)).FirstOrDefault(c => c.DestinationId == d.Id)?.Name ?? "api-key"; var c = await catalogue.SetCredentialPlaceAsync(Actor, Env.Id, d.Id, name, place, parameter, true, origin, Ct);
                using var s = new Secret(secret); await vault.StoreAsync(org, Env.Id, c.Name, c.Origin, s, Actor.Id, Ct, recipe);
            }
            var v = await catalogue.ValidateAsync(org, Env.Id, Ct); if (v.Problems.Any(x => x.Message.Contains("needs a credential for", StringComparison.Ordinal))) throw new CodedException("INPUT_INVALID", "This API needs a login.", "Choose which one under \"Does the API need a login?\" and enter it."); if (v.Problems.Count > 0) throw new CodedException("CATALOG_INVALID", string.Join(" ", v.Problems.Take(5).Select(x => x.Message)));
            if (v.HasChanges) await catalogue.PublishAsync(Actor, Env.Id, v.DraftRevision, Ids.New("pub"), Ct);
            // Someone who changes a live server has connected already. A new key each time would only confuse.
            var now = DateTimeOffset.UtcNow; if ((await fleet.KeysAsync(org, Env.Id, Ct)).Any(k => k.RevokedAt is null && k.ExpiresAt > now && (!Personal || k.Person == Actor.Id))) _saved = true; else await ConnectAsync();
        }, SignInFields.Is(kind) ? "signInUser" : (kind ?? "").Length > 0 ? "secret" : "kind");
        if (!_saved) return page; TempData["notice"] = "Saved. Your AI application can use the new choice now."; return Redirect(Base);
    }
    private async Task ConnectAsync() => NewKey = (await fleet.CreateKeyAsync(Actor, Env.Id, "Quick start", Personal ? FleetService.OwnScopes(Actor, Env) : [$"{ProjectSlug}.read", $"{ProjectSlug}.write", $"{ProjectSlug}.high-impact"], 90, Ct, Personal)).Key;
    /// <summary>Another AI application for a server that is live already. Nothing else changes.</summary>
    public Task<IActionResult> OnPostConnectAsync() => Show(async () => { if (await catalogue.ActiveAsync(Actor.OrganizationId, Env.Id, Ct) is null) throw new CodedException("CONFLICT", "First choose what the AI may do."); await ConnectAsync(); });
    /// <summary>Asked every few seconds by the page that waits for the first contact.</summary>
    public IActionResult OnGetSeen(long since) => new JsonResult(new { seen = served.Seen.TryGetValue(Snapshot.KeyOf(OrgSlug, ProjectSlug, EnvSlug), out var at) && at.ToUnixTimeMilliseconds() >= since });
}
