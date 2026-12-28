using EffortlessMCP.Features.Organizations.Contracts;
using Microsoft.AspNetCore.Mvc;

namespace EffortlessMCP.Pages;

public sealed class IndexModel(OrganizationService organizations) : BasePage
{
    public IReadOnlyList<OrganizationInfo> Items { get; private set; } = [];
    [BindProperty] public string? Name { get; set; }
    [BindProperty] public string? Slug { get; set; }
    public bool MayCreate { get; private set; }
    /// <summary>One person on their own computer needs no organisations.</summary>
    public override void OnPageHandlerExecuting(Microsoft.AspNetCore.Mvc.Filters.PageHandlerExecutingContext context) { if (Alone && HttpMethods.IsGet(Request.Method) && !Request.Query.ContainsKey("all")) context.Result = Redirect("/start"); }
    protected override async Task LoadAsync() { Items = await organizations.ForUserAsync(UserId, Ct); MayCreate = await organizations.MayCreateAsync(UserId, Ct); }
    public Task<IActionResult> OnPostAsync()
    {
        Need(!string.IsNullOrWhiteSpace(Name), "name", "Enter a name."); var slug = string.IsNullOrWhiteSpace(Slug) ? OrganizationService.Suggest(Name ?? "") : Slug.Trim();
        return Do(async () => { var o = await organizations.CreateAsync(UserId, Name!, slug, Ct); return $"{o.Name} was created."; }, "slug", $"/o/{slug}");
    }
}
