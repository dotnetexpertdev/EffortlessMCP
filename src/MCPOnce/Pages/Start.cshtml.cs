using MCPOnce.Features.ApiSources.Contracts;
using MCPOnce.Features.Organizations.Contracts;
using MCPOnce.Features.Security.Contracts;
using MCPOnce.Features.ToolRegistry.Contracts;
using MCPOnce.Modes;
using MCPOnce.Shared;
using Microsoft.AspNetCore.Mvc;

namespace MCPOnce.Pages;

/// <summary>The short way, step 1: name an API description. Makes the organisation and project if they are missing, reads the document and sets the address.</summary>
public sealed class StartModel(OrganizationService organizations, SourceService sources, CatalogueService catalogue, EgressGuard guard) : BasePage
{
    public string? Name { get; private set; }
    public string? Address { get; private set; }
    public string? Server { get; private set; }
    public List<(string Name, string Link)> Ready { get; } = [];
    protected override async Task LoadAsync()
    {
        foreach (var o in await organizations.ForUserAsync(UserId, Ct)) { var (_, a) = await organizations.EnterAsync(UserId, o.Slug, Ct); foreach (var p in await organizations.ProjectsAsync(a, null, 100, Ct)) Ready.Add((p.Name, $"/o/{o.Slug}/{p.Slug}/development/quick")); }
    }
    public Task<IActionResult> OnPostAsync(string? name, string? address, IFormFile? file, string? server, bool permission)
    {
        Name = name; Address = address; Server = server; Need(!string.IsNullOrWhiteSpace(name), "name", "Enter a name."); Need(!string.IsNullOrWhiteSpace(address) || file is { Length: > 0 }, "address", "Enter a link to the API description, or choose a file."); Need(permission, "permission", "Confirm that you are allowed to use this API.");
        var to = ""; return Finish(); async Task<IActionResult> Finish() { var r = await Do(Work, "address"); return to.Length > 0 && Problems.Count == 0 ? Redirect(to) : r; }
        async Task<string?> Work()
        {
            var org = await organizations.ForUserAsync(UserId, Ct) is [var mine, ..] ? mine.Slug : (await organizations.CreateAsync(UserId, "My APIs", "my-apis", Ct)).Slug; var (_, a) = await organizations.EnterAsync(UserId, org, Ct); var slug = OrganizationService.Suggest(name!);
            // An earlier attempt may have failed after the project was made.
            var project = (await organizations.ProjectsAsync(a, null, 100, Ct)).FirstOrDefault(p => p.Slug == slug) ?? await organizations.CreateProjectAsync(a, name!, slug, Ct); var env = project.Environments.First(e => e.Slug == "development");
            if ((await catalogue.DestinationsAsync(a.OrganizationId, env.Id, Ct)).Count > 0) throw new CodedException("CONFLICT", "You have an API with this name already.", "Open it from the list below, or choose another name.");
            string snapshot; if (file is { Length: > 0 }) { using var m = new MemoryStream(); await file.CopyToAsync(m, Ct); snapshot = (await sources.ImportFileAsync(a, project.Id, null, file.FileName, m.ToArray(), permission, Ct)).SnapshotId!; } else snapshot = (await sources.ImportAddressAsync(a, project.Id, address!.Trim(), permission, Ct)).SnapshotId!;
            var s = await sources.SnapshotAsync(a.OrganizationId, snapshot, Ct); var first = s.Report.Servers.Count > 0 ? s.Report.Servers[0] : null; var target = string.IsNullOrWhiteSpace(server) ? first?.Url : server.Trim();
            if (target is null) throw new CodedException("INPUT_INVALID", "The description does not say where the API is.", "Enter the API address below.");
            var vars = string.IsNullOrWhiteSpace(server) ? first?.Variables?.ToDictionary(v => v.Key, v => v.Value.Default ?? "") : null;
            await catalogue.AttachAsync(a, env.Id, s.SourceId, target, vars, ManagementApi.AddressCheck(env, guard), Ct); to = $"/o/{org}/{slug}/development/quick"; return "The API was read. Choose what the AI may use.";
        }
    }
}
