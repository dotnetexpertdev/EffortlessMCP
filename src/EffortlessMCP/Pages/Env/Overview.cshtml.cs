using EffortlessMCP.Features.ApiSources.Contracts;
using EffortlessMCP.Features.Credentials.Contracts;
using EffortlessMCP.Features.McpRuntime.Contracts;
using EffortlessMCP.Features.Organizations.Contracts;
using EffortlessMCP.Features.RuntimeFleet.Contracts;
using EffortlessMCP.Features.ToolRegistry.Contracts;

namespace EffortlessMCP.Pages.Env;

public sealed class OverviewModel(OrganizationService o, SourceService sources, CatalogueService catalogue, FleetService fleet, Vault vault, EndpointOptions endpoint, CatalogueHost served) : EnvPage(o)
{
    public IReadOnlyList<(bool Done, string Title, string Text, string Link, string Action)> Steps { get; private set; } = [];
    public string? Next => Steps.FirstOrDefault(s => !s.Done).Title;
    public string? Address { get; private set; }
    /// <summary>The short form of this page, for an environment that is in use.</summary>
    public bool Easy => Env.Type == "Development" && Env.Delivery == "hosted";
    public bool Live { get; private set; }
    public IReadOnlyList<ToolInfo> Allowed { get; private set; } = [];
    public DateTimeOffset? Seen { get; private set; }
    public string? Refusal { get; private set; }
    public bool Unpublished { get; private set; }
    /// <summary>Credentials that the API refused in their last test. An environment with one is not ready.</summary>
    public static async Task<IReadOnlyList<string>> Refused(Vault vault, IReadOnlyList<RuntimeInfo> runtimes, string org, string env, string delivery, CancellationToken ct) => delivery == "private" ? [.. runtimes.SelectMany(r => r.Report?.Rejected ?? []).Distinct()] : [.. (await vault.ChecksAsync(org, env, ct)).Where(c => c.Value.Result == "rejected").Select(c => c.Key)];
    protected override async Task LoadAsync()
    {
        var org = Actor.OrganizationId; var src = await sources.ListAsync(org, Env.ProjectId, Ct); var dest = await catalogue.DestinationsAsync(org, Env.Id, Ct); var tools = await catalogue.ToolsAsync(org, Env.Id, new(State: "Approved"), null, 1, Ct); var v = await catalogue.ValidateAsync(org, Env.Id, Ct); var keys = (await fleet.KeysAsync(org, Env.Id, Ct)).Count(k => k.RevokedAt is null); var rts = await fleet.RuntimesAsync(org, Env.Id, Ct);
        var refused = await Refused(vault, rts, org, Env.Id, Env.Delivery, Ct); var missing = Env.Delivery == "private" ? rts.Where(r => r.Report is not null).SelectMany(r => r.Report!.Credentials).Where(c => !c.Value).Select(c => c.Key).Distinct().ToList() : [];
        var credentials = tools.Total > 0 && !v.Problems.Any(p => p.Area == "credentials") && refused.Count == 0 && missing.Count == 0;
        Live = v.Active is not null; Unpublished = Live && v.HasChanges; Refusal = refused.Count > 0 ? string.Join(", ", refused) : null; Seen = served.Seen.TryGetValue(Snapshot.KeyOf(OrgSlug, ProjectSlug, EnvSlug), out var at) ? at : null; if (Easy && Live) Allowed = (await catalogue.ToolsAsync(org, Env.Id, new(State: "Approved"), null, 200, Ct)).Tools;
        Steps =
        [
            (src.Count > 0 && dest.Count > 0, "Add your API", dest.Count > 0 ? $"{dest.Count} API{(dest.Count == 1 ? "" : "s")} connected: {string.Join(", ", dest.Select(d => d.Origin + d.BasePath))}" : src.Count > 0 ? "The description is read. Now choose where the calls go." : "Paste the link to its description, or choose a file.", "apis", src.Count > 0 ? "Choose the address" : "Add an API"),
            (tools.Total > 0, "Choose what the AI may do", tools.All == 0 ? "The AI can use nothing until you allow it." : $"{tools.Total} of {tools.All} tools are allowed.", "tools", "Choose tools"),
            (credentials, "Enter the login of the API", credentials ? "Every allowed tool has what it needs." : refused.Count > 0 ? "The API refused the stored login. Enter it again." : missing.Count > 0 ? $"Enter {string.Join(", ", missing)} on the runtime." : "Tell EffortlessMCP how to sign in to your API.", "access", "Enter the login"),
            (v.Active is not null && !v.HasChanges, "Publish", v.Active is null ? "Until you publish, the AI sees nothing of this." : v.HasChanges ? $"Release {v.Active.Number} is active. There are unpublished changes." : $"Release {v.Active.Number} is active with {v.Active.Tools} tools.", "publish", "Check and publish"),
            (v.Active is not null && refused.Count == 0 && (keys > 0 || Env.Policy.AnonymousAccess || Env.Policy.Issuers.Count > 0) && (Env.Delivery == "hosted" || rts.Any(r => r.Acknowledged > 0)), "Connect", Env.Delivery == "private" ? (rts.Count == 0 ? "This environment runs on your own computer or server. Enrol a runtime there." : $"{rts.Count} runtime{(rts.Count == 1 ? "" : "s")} enrolled.") : "Make a key and enter it in your AI application.", Env.Delivery == "private" ? "runtimes" : "access", Env.Delivery == "private" ? "Runtimes" : "Access keys"),
        ];
        if (v.Active is not null) Address = Env.Delivery == "hosted" ? $"{McpGate.BaseUrl(HttpContext, endpoint)}/mcp/{OrgSlug}/{ProjectSlug}/{EnvSlug}" : rts.FirstOrDefault(r => r.Report?.Endpoint is not null)?.Report!.Endpoint is { } e ? $"{e}/mcp/{ProjectSlug}/{EnvSlug}" : null;
    }
}
