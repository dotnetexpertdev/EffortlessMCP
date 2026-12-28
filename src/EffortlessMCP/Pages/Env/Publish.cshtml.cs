using EffortlessMCP.Features.Organizations.Contracts;
using EffortlessMCP.Features.ToolRegistry.Contracts;
using Microsoft.AspNetCore.Mvc;

namespace EffortlessMCP.Pages.Env;

public sealed class PublishModel(OrganizationService o, CatalogueService catalogue) : EnvPage(o)
{
    public Validation Check { get; private set; } = null!;
    public IReadOnlyList<ReleaseInfo> Releases { get; private set; } = [];
    protected override async Task LoadAsync() { Check = await catalogue.ValidateAsync(Actor.OrganizationId, Env.Id, Ct); Releases = await catalogue.ReleasesAsync(Actor.OrganizationId, Env.Id, Ct); }
    public Task<IActionResult> OnPostPublishAsync(int revision, string key) => Do(async () => { var r = await catalogue.PublishAsync(Actor, Env.Id, revision, key, Ct); return $"Release {r.Number} is published with {r.Tools} tools."; });
    public Task<IActionResult> OnPostRestoreAsync(string releaseId) => Do(async () => { await catalogue.RestoreAsync(Actor, Env.Id, releaseId, Ct); return "The release is active again."; });
}
