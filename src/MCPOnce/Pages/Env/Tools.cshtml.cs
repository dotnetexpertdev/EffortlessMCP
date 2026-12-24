using MCPOnce.Features.ApiSources.Contracts;
using MCPOnce.Features.Organizations.Contracts;
using MCPOnce.Features.ToolRegistry.Contracts;
using Microsoft.AspNetCore.Mvc;

namespace MCPOnce.Pages.Env;

public sealed class ToolsModel(OrganizationService o, CatalogueService catalogue, SourceService sources) : EnvPage(o)
{
    [BindProperty(SupportsGet = true)] public string? Q { get; set; }
    [BindProperty(SupportsGet = true)] public string? Risk { get; set; }
    [BindProperty(SupportsGet = true)] public string? State { get; set; }
    [BindProperty(SupportsGet = true)] public bool Warnings { get; set; }
    [BindProperty(SupportsGet = true)] public string? After { get; set; }
    public ToolPage List { get; private set; } = new([], 0, 0, null);
    public Dictionary<string, string> Picked { get; private set; } = [];
    public string? PickNote { get; private set; }
    protected override async Task LoadAsync()
    {
        var f = new ToolFilter(Q, Risk, State, null, Warnings); After = string.IsNullOrEmpty(After) ? null : After; List = await catalogue.ToolsAsync(Actor.OrganizationId, Env.Id, f, After, 50, Ct);
        if (!May(Act.EditDraft) || Request.Query["pick"].FirstOrDefault() is not { } pick) return;
        var all = (await catalogue.ToolsAsync(Actor.OrganizationId, Env.Id, f, null, 2000, Ct)).Tools; var open = all.Where(t => t.State != "Disabled" && (t.State != "Approved" || t.Pending is not null)).ToList(); var chosen = pick == "recommended" ? open.Where(t => t.Recommended).ToList() : [.. open.Where(t => !t.OneByOne)];
        Picked = chosen.ToDictionary(t => t.Id, t => t.Fingerprint); var alone = open.Count(t => t.OneByOne);
        PickNote = pick == "recommended" ? $"{chosen.Count} recommended reads are selected: documented, current and read-only. Check them, then approve." : $"{chosen.Count} are selected.{(alone > 0 ? $" {alone} were left out, because high-impact and unknown tools are approved one at a time." : "")}{(all.Count > open.Count ? $" {all.Count - open.Count} are approved already." : "")}";
        if (pick == "recommended" || Risk is { Length: > 0 } || State is { Length: > 0 }) return;
        var no = new List<ImportedOperation>(); foreach (var s in await sources.ListAsync(Actor.OrganizationId, Env.ProjectId, Ct)) if (s.LatestSnapshotId is { } id) no.AddRange((await sources.SnapshotAsync(Actor.OrganizationId, id, Ct)).Report.Operations.Where(x => x.Operation is null && (string.IsNullOrEmpty(Q) || x.Key.Contains(Q, StringComparison.OrdinalIgnoreCase))));
        if (no.Count > 0) PickNote += $" {no.Count} more in the document cannot become tools: {string.Join("; ", no.SelectMany(x => x.Findings.Select(f => f.Message)).Distinct().Take(3))}";
    }
    public Task<IActionResult> OnPostAsync(string[]? pick)
    {
        var items = (pick ?? []).Select(p => p.Split('|')).Where(p => p.Length == 2).DistinctBy(p => p[0]).Select(p => (p[0], p[1])).ToList(); foreach (var (id, f) in items) Picked[id] = f;
        Need(items.Count > 0, "pick", "Select at least one tool.");
        return Do(async () => { await catalogue.ApproveAsync(Actor, Env.Id, items, Ct); return $"{items.Count} approved. They are not live until you publish."; }, "pick", $"{Base}/tools?q={Uri.EscapeDataString(Q ?? "")}&risk={Risk}&state={State}");
    }
}
