using MCPOnce.Features.ApiSources.Contracts;
using MCPOnce.Features.Credentials.Contracts;
using MCPOnce.Features.Organizations.Contracts;
using MCPOnce.Features.RuntimeFleet.Contracts;
using MCPOnce.Features.ToolRegistry.Contracts;
using MCPOnce.Shared;
using MCPOnce.Shared.Data;
using Microsoft.AspNetCore.Mvc;

namespace MCPOnce.Pages.Env;

/// <summary>The short way, step 2: choose tools, give the API's key, publish and get the MCP address. Development only. Every ticked tool is an approval by the person who ticked it.</summary>
public sealed class QuickModel(OrganizationService o, CatalogueService catalogue, SourceService sources, Vault vault, FleetService fleet) : EnvPage(o)
{
    public IReadOnlyList<ToolInfo> Tools { get; private set; } = [];
    public DestinationInfo? Target { get; private set; }
    public string Kind { get; private set; } = "";
    public string? Parameter { get; private set; }
    public bool HasSecret { get; private set; }
    public bool Live { get; private set; }
    public string? NewKey { get; private set; }
    public HashSet<string>? Picked { get; private set; }
    public string McpAddress => $"{Request.Scheme}://{Request.Host}/mcp/{OrgSlug}/{ProjectSlug}/{EnvSlug}";
    protected override async Task EnterAsync() { await base.EnterAsync(); if (Env.Type != "Development" || Env.Delivery != "hosted") throw Tenancy.NotFound(); }
    protected override async Task LoadAsync()
    {
        var org = Actor.OrganizationId; Tools = (await catalogue.ToolsAsync(org, Env.Id, new(), null, 1000, Ct)).Tools; Target = await catalogue.DestinationsAsync(org, Env.Id, Ct) is [var first, ..] ? first : null; HasSecret = (await vault.StatusAsync(org, Env.Id, Ct)).Count > 0; Live = await catalogue.ActiveAsync(org, Env.Id, Ct) is not null;
        if (Kind.Length == 0 && Target is { } d && await sources.LatestAsync(org, d.SourceId, Ct) is { } id && (await sources.SnapshotAsync(org, id, Ct)).Report.SecuritySchemes.FirstOrDefault(s => s.Type is "apiKey" or "http") is { } s) (Kind, Parameter) = s.Type == "apiKey" ? (s.In == "query" ? "query" : "header", s.ParameterName) : (s.Scheme == "basic" ? "basic" : "bearer", null);
    }
    public Task<IActionResult> OnPostAsync(string[]? pick, string? kind, string? parameter, string? secret, string? origin)
    {
        var items = (pick ?? []).Select(p => p.Split('|')).Where(p => p.Length == 2).DistinctBy(p => p[0]).ToList(); Picked = [.. items.Select(p => p[0])]; Kind = kind ?? ""; Parameter = parameter; Need(items.Count > 0, "tools", "Tick at least one tool.");
        Need(string.IsNullOrEmpty(secret) || Kind.Length > 0, "kind", "Choose how the API expects its key."); Need(Kind != "basic" || string.IsNullOrEmpty(secret) || secret.Contains(':', StringComparison.Ordinal), "secret", "For a user name and password, write user:password.");
        return Show(async () =>
        {
            var org = Actor.OrganizationId; var d = (await catalogue.DestinationsAsync(org, Env.Id, Ct)) is [var first, ..] ? first : throw new CodedException("CATALOG_INVALID", "This API has no address yet.", "Start again from the first step.");
            foreach (var p in items) await catalogue.ApproveAsync(Actor, Env.Id, [(p[0], p[1])], Ct);
            foreach (var t in (await catalogue.ToolsAsync(org, Env.Id, new(State: "Approved"), null, 1000, Ct)).Tools) if (!Picked.Contains(t.Id)) await catalogue.WithdrawAsync(Actor, t.Id, Ct);
            if (!string.IsNullOrEmpty(secret))
            {
                var name = (await catalogue.CredentialsAsync(org, Env.Id, Ct)).FirstOrDefault(c => c.DestinationId == d.Id)?.Name ?? "api-key"; var c = await catalogue.SetCredentialPlaceAsync(Actor, Env.Id, d.Id, name, Kind, parameter, true, origin, Ct);
                using var s = new Secret(secret); await vault.StoreAsync(org, Env.Id, c.Name, c.Origin, s, Actor.Id, Ct);
            }
            var v = await catalogue.ValidateAsync(org, Env.Id, Ct); if (v.Problems.Any(x => x.Message.Contains("needs a credential for", StringComparison.Ordinal))) throw new CodedException("INPUT_INVALID", "This API needs a key.", "Choose how it expects the key, and enter it below."); if (v.Problems.Count > 0) throw new CodedException("CATALOG_INVALID", string.Join(" ", v.Problems.Take(5).Select(x => x.Message)));
            if (v.HasChanges) await catalogue.PublishAsync(Actor, Env.Id, v.DraftRevision, Ids.New("pub"), Ct);
            NewKey = (await fleet.CreateKeyAsync(Actor, Env.Id, "Quick start", [$"{ProjectSlug}.read", $"{ProjectSlug}.write", $"{ProjectSlug}.high-impact"], 90, Ct)).Key;
        }, "secret");
    }
}
