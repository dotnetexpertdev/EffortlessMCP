using EffortlessMCP.Features.Organizations.Contracts;
using Microsoft.AspNetCore.Mvc;

namespace EffortlessMCP.Pages;

public sealed class ProjectsModel(OrganizationService organizations) : OrgPage(organizations)
{
    public IReadOnlyList<ProjectInfo> Items { get; private set; } = [];
    [BindProperty] public string? Name { get; set; }
    [BindProperty] public string? Slug { get; set; }
    [BindProperty(SupportsGet = true)] public string? After { get; set; }
    protected override async Task LoadAsync() => Items = await Organizations.ProjectsAsync(Actor, After, 100, Ct);
    public Task<IActionResult> OnPostAsync()
    {
        Need(!string.IsNullOrWhiteSpace(Name), "name", "Enter a name."); var slug = string.IsNullOrWhiteSpace(Slug) ? OrganizationService.Suggest(Name ?? "") : Slug.Trim();
        return Do(async () => { await Organizations.CreateProjectAsync(Actor, Name!, slug, Ct); return "The project was created. Start by importing an API."; }, "slug", $"/o/{OrgSlug}/{slug}/development");
    }
}
