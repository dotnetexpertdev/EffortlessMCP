using EffortlessMCP.Features.ApiSources.Contracts;
using EffortlessMCP.Features.Organizations.Contracts;
using EffortlessMCP.Features.ToolRegistry.Contracts;
using Microsoft.AspNetCore.Mvc;

namespace EffortlessMCP.Pages.Env;

public sealed class ReportModel(OrganizationService o, SourceService sources, CatalogueService catalogue) : EnvPage(o)
{
    [FromRoute] public string Id { get; set; } = "";
    [BindProperty(SupportsGet = true)] public string? Q { get; set; }
    [BindProperty(SupportsGet = true)] public string? Outcome { get; set; }
    [BindProperty(SupportsGet = true)] public int P { get; set; }
    public SnapshotInfo Snapshot { get; private set; } = null!;
    public IReadOnlyList<ImportedOperation> Rows { get; private set; } = [];
    public bool More { get; private set; }
    public bool CanApply { get; private set; }
    protected override async Task LoadAsync()
    {
        Snapshot = await sources.VerifiedAsync(Actor.OrganizationId, Id, Ct); var all = Snapshot.Report.Operations.Where(x => (string.IsNullOrEmpty(Outcome) || x.Outcome == Outcome) && (string.IsNullOrEmpty(Q) || x.Path.Contains(Q, StringComparison.OrdinalIgnoreCase) || x.Findings.Any(f => f.Code.Contains(Q, StringComparison.OrdinalIgnoreCase)))).ToList();
        P = Math.Max(0, P); Rows = [.. all.Skip(P * 50).Take(50)]; More = all.Count > (P + 1) * 50;
        var src = (await sources.ListAsync(Actor.OrganizationId, Env.ProjectId, Ct)).FirstOrDefault(s => s.Id == Snapshot.SourceId); CanApply = src is { Kind: "file" } && Snapshot.NewerSnapshotId is null && Snapshot.Number > 1 && May(Act.EditDraft) && (await catalogue.DestinationsAsync(Actor.OrganizationId, Env.Id, Ct)).Any(d => d.SourceId == src.Id);
    }
    public Task<IActionResult> OnPostAsync() => Do(async () =>
    {
        await LoadAsync(); if (!CanApply) throw new EffortlessMCP.Shared.CodedException("CONFLICT", "This version cannot be applied here."); Permissions.Demand(Actor, Env.Type == "Production" ? Act.PublishProduction : Act.PublishLow, Env.Type);
        var r = await catalogue.SynchroniseAsync(Actor.OrganizationId, Env.Id, Snapshot.SourceId, Snapshot, true, Ct); return $"{r.Compatible} compatible, {r.Waiting} waiting for review, {r.Withdrawn} withdrawn, {r.Added} new.{(r.Release is { } n ? $" Release {n} was published." : "")}";
    }, null, $"{Base}/tools?state=Waiting");
}
