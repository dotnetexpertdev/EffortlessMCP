using EffortlessMCP.Features.ApiSources.Contracts;
using EffortlessMCP.Features.Organizations.Contracts;
using EffortlessMCP.Features.Security.Contracts;
using EffortlessMCP.Features.ToolRegistry.Contracts;
using EffortlessMCP.Modes;
using EffortlessMCP.Shared;
using Microsoft.AspNetCore.Mvc;

namespace EffortlessMCP.Pages;

/// <summary>The short way, step 1: name an API. Finds its description, makes the organisation and project if they are missing, and sets the address. Also the first page of a local user.</summary>
public sealed class StartModel(OrganizationService organizations, SourceService sources, CatalogueService catalogue, EgressGuard guard, LocalApis local) : BasePage
{
    private const string ExampleLink = "https://petstore3.swagger.io/api/v3/openapi.json";
    public string? Name { get; private set; }
    public string? Address { get; private set; }
    public string? Server { get; private set; }
    public bool Permission { get; private set; }
    /// <summary>Opens the part with the fields that most people do not need.</summary>
    public bool More => Name is { Length: > 0 } || Server is { Length: > 0 } || Problems.Any(p => p.Field is "name" or "server" or "file");
    public IReadOnlyList<ushort> Local => local.Ports;
    [BindProperty(SupportsGet = true)] public bool Example { get; set; }
    public List<(string Name, string Link)> Ready { get; } = [];
    protected override async Task LoadAsync()
    {
        if (Example) Address ??= ExampleLink;
        foreach (var o in await organizations.ForUserAsync(UserId, Ct)) { var (_, a) = await organizations.EnterAsync(UserId, o.Slug, Ct); foreach (var p in await organizations.ProjectsAsync(a, null, 100, Ct)) Ready.Add((p.Name, $"/o/{o.Slug}/{p.Slug}/development")); }
    }
    public Task<IActionResult> OnPostForgetAsync(ushort port) => Do(() => { if (UserId != OrganizationService.LocalOperator) throw EffortlessMCP.Shared.Data.Tenancy.NotFound(); local.Set(port, false); return Task.FromResult<string?>($"EffortlessMCP no longer uses 127.0.0.1:{port}."); }, to: "/start");

    /// <summary>An address that the local user typed is permission to call that program on this computer. An address that only a document names is not.</summary>
    private string Typed(string address, HttpContext c)
    {
        if (!address.Contains("://", StringComparison.Ordinal)) address = (address.StartsWith("localhost", StringComparison.OrdinalIgnoreCase) || address.StartsWith("127.0.0.1", StringComparison.Ordinal) ? "http://" : "https://") + address;
        address = LocalApis.Plain(address); if (UserId != OrganizationService.LocalOperator || !local.Offered || !Uri.TryCreate(address, UriKind.Absolute, out var u) || u.Host != "127.0.0.1") return address;
        if (u.Scheme != "http") throw new CodedException("INPUT_INVALID", "For an API on this computer, use its link that begins with http://, not https://.", "Your API usually shows both when it starts.");
        if (u.Port == c.Connection.LocalPort) throw new CodedException("INPUT_INVALID", "This is the address of EffortlessMCP itself.", "Paste the link of your API.");
        local.Set((ushort)u.Port, true); return address;
    }

    public Task<IActionResult> OnPostAsync(string? name, string? address, IFormFile? file, string? server, bool permission)
    {
        Name = name?.Trim(); Address = address?.Trim(); Server = server?.Trim(); Permission = permission; var upload = file is { Length: > 0 }; Need(!string.IsNullOrEmpty(Address) || upload, "address", "Paste the link to your API, or choose a file."); Need(permission, "permission", "Tick the box if you are allowed to use this API.");
        var to = ""; return Finish(); async Task<IActionResult> Finish() { var r = await Do(Work, Server is { Length: > 0 } && Address is not { Length: > 0 } ? "server" : "address"); return to.Length > 0 && Problems.Count == 0 ? Redirect(to) : r; }
        async Task<string?> Work()
        {
            if (Address is { Length: > 0 }) Address = Typed(Address, HttpContext); if (Server is { Length: > 0 }) Server = Typed(Server, HttpContext);
            var org = await organizations.ForUserAsync(UserId, Ct) is [var mine, ..] ? mine.Slug : (await organizations.CreateAsync(UserId, "My APIs", "my-apis", Ct)).Slug; var (_, a) = await organizations.EnterAsync(UserId, org, Ct);
            string? title; var link = Address; byte[]? bytes = null;
            if (upload) { using var m = new MemoryStream(); await file!.CopyToAsync(m, Ct); bytes = m.ToArray(); title = SpecFetcher.Title(System.Text.Encoding.UTF8.GetString(bytes)) is { } own ? UntrustedText.Clean(own, 100).Text : null; } else (link, title) = await sources.FindAsync(a, Address!, Ct);
            if (string.IsNullOrEmpty(Name)) Name = title is { Length: > 0 } ? title : upload ? Path.GetFileNameWithoutExtension(file!.FileName) : new Uri(link!).Host; var slug = OrganizationService.Suggest(Name); var projects = await organizations.ProjectsAsync(a, null, 100, Ct);
            // Different names can give the same short name, for example names that are not in Latin letters.
            for (var (i, basis) = (2, slug); projects.Any(p => p.Slug == slug && p.Name != Name); i++) slug = $"{(basis.Length > 36 ? basis[..36].TrimEnd('-') : basis)}-{i}";
            // An earlier attempt may have failed after the project was made.
            var project = projects.FirstOrDefault(p => p.Slug == slug) ?? await organizations.CreateProjectAsync(a, Name, slug, Ct); var env = project.Environments.First(e => e.Slug == "development");
            if ((await catalogue.DestinationsAsync(a.OrganizationId, env.Id, Ct)).Count > 0) { Problems.Add(("name", $"You have an API with the name \"{Name}\" already. Open it in the list above, or enter another name here.")); return null; }
            var before = (await sources.ListAsync(a.OrganizationId, project.Id, Ct)).FirstOrDefault(x => upload ? x.Kind == "file" : x.Address == link);
            string snapshot; if (upload) snapshot = (await sources.ImportFileAsync(a, project.Id, before?.Id, file!.FileName, bytes!, permission, Ct)).SnapshotId!; else if (before?.LatestSnapshotId is { } read) snapshot = read; else snapshot = (await sources.ImportAddressAsync(a, project.Id, link!, permission, Ct)).SnapshotId!;
            var s = await sources.SnapshotAsync(a.OrganizationId, snapshot, Ct); if (s.Report.Supported + s.Report.Warned == 0) throw new CodedException("SPEC_INVALID", "EffortlessMCP read the description, but found nothing in it that an AI could use.", "Check that this is the right link."); var first = s.Report.Servers.Count > 0 ? s.Report.Servers[0] : null; var typed = Server is { Length: > 0 }; var target = typed ? Server : first?.Url is { } listed ? LocalApis.Plain(listed) : null;
            // The API is normally where its description is. On this computer that is certain enough; elsewhere a key could go to the wrong place, so a person looks first.
            if (target is null && link is not null) { var origin = new Uri(link).GetLeftPart(UriPartial.Authority); if (origin.StartsWith("http://127.0.0.1:", StringComparison.Ordinal)) target = origin; else { Server = origin; Problems.Add(("server", "The description does not say where the API is. Is the address below right? Then choose Next again. If not, correct it first.")); return null; } }
            if (target is null) { Problems.Add(("server", "The file does not say where the API is. Enter its address, and choose the file again.")); return null; }
            // A document alone never opens another program on this computer.
            if (!typed && local.Offered && Uri.TryCreate(target, UriKind.Absolute, out var t) && t.Host == "127.0.0.1" && !(link is not null && new Uri(link).Authority == t.Authority)) { Server = target; Problems.Add(("server", "The description says that the API runs on this computer, at the address below. Is that right? Then choose Next again.")); return null; }
            var vars = typed ? null : first?.Variables?.ToDictionary(v => v.Key, v => v.Value.Default ?? "");
            await catalogue.AttachAsync(a, env.Id, s.SourceId, target, vars, ManagementApi.AddressCheck(env, guard), Ct); to = $"/o/{org}/{slug}/development/quick"; return "EffortlessMCP has read your API.";
        }
    }
}
