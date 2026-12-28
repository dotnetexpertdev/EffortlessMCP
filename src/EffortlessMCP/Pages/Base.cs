using EffortlessMCP.Features.Organizations.Contracts;
using EffortlessMCP.Modes;
using EffortlessMCP.Shared;
using EffortlessMCP.Shared.Data;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace EffortlessMCP.Pages;

/// <summary>Everyday words for the terms that the program uses inside.</summary>
public static class Words
{
    public static string Of(string risk) => risk switch { "read-public" => "Only reads", "read-sensitive" => "Reads private data", "write" => "Changes data", "high-impact" => "Be careful", _ => "Not sure: be careful" };
    public static string Colour(string risk) => Features.ToolRegistry.Contracts.Risk.Rank(risk) switch { 0 or 1 => "good", 2 => "warn", _ => "bad" };
    public static string State(string state) => state switch { "Approved" => "Allowed", "Discovered" => "Not allowed", "Waiting" => "New version: check it", "Quarantined" => "Stopped: the API changed", "Disabled" => "Blocked", _ => state };
}

/// <summary>What every page has: the signed-in person, messages, and one way to show problems.</summary>
public abstract class BasePage : PageModel
{
    public List<(string? Field, string Message)> Problems { get; } = [];
    public string? Notice { get; private set; }
    public string UserId => ManagementApi.UserId(User);
    /// <summary>The one person of an EffortlessMCP on their own computer. Teams, roles and accounts mean nothing to them.</summary>
    public bool Alone => User.Identity?.IsAuthenticated == true && UserId == OrganizationService.LocalOperator;
    protected CancellationToken Ct => HttpContext.RequestAborted;
    /// <summary>Loads what the page shows. Called for every GET, and again after a failed change so that entered values stay.</summary>
    protected virtual Task LoadAsync() => Task.CompletedTask;

    public async Task<IActionResult> OnGetAsync() { await LoadAsync(); Notice = TempData["notice"] as string; return Page(); }

    protected void Need(bool ok, string field, string message) { if (!ok) Problems.Add((field, message)); }

    /// <summary>Runs a change. On success it redirects; on failure the same page comes back with a summary of what is wrong.</summary>
    protected async Task<IActionResult> Do(Func<Task<string?>> work, string? field = null, string? to = null)
    {
        if (Problems.Count == 0)
            try { var said = await work(); if (Problems.Count == 0) { TempData["notice"] = said; return Redirect(to ?? Request.Path + Request.QueryString.ToString().Replace("handler=", "from=", StringComparison.Ordinal)); } }
            catch (CodedException e) when (e.Code is not ("NOT_FOUND" or "PERMISSION_DENIED")) { Problems.Add((field, $"{e.Message} {e.Next}".Trim())); }
        Response.StatusCode = 400; ModelState.Clear(); await LoadAsync(); return Page();
    }
    /// <summary>Like <see cref="Do"/>, for results that are shown once and must never be in an address or a cookie.</summary>
    protected async Task<IActionResult> Show(Func<Task> work, string? field = null)
    {
        if (Problems.Count == 0) try { await work(); } catch (CodedException e) when (e.Code is not ("NOT_FOUND" or "PERMISSION_DENIED")) { Problems.Add((field, $"{e.Message} {e.Next}".Trim())); }
        if (Problems.Count > 0) Response.StatusCode = 400; ModelState.Clear(); await LoadAsync(); return Page();
    }
    /// <summary>Who did something: the one local person is "you", and a key belongs to an AI application.</summary>
    public static string Who(string? by) => by == OrganizationService.LocalOperator ? "you" : by?.StartsWith("key:", StringComparison.Ordinal) == true ? $"AI application ({by[4..]})" : by ?? "";
    public static string When(DateTimeOffset? t) => t is { } x ? x.ToString("d MMM yyyy HH:mm:ss 'UTC'", System.Globalization.CultureInfo.InvariantCulture) : "never";
}

public abstract class OrgPage(OrganizationService organizations) : BasePage
{
    [FromRoute(Name = "org")] public string OrgSlug { get; set; } = "";
    public OrganizationInfo Organization { get; private set; } = null!;
    public Actor Actor { get; private set; } = null!;
    protected OrganizationService Organizations => organizations;
    public override async Task OnPageHandlerExecutionAsync(PageHandlerExecutingContext context, PageHandlerExecutionDelegate next) { (Organization, Actor) = await organizations.EnterAsync(UserId, OrgSlug, Ct); await EnterAsync(); await next(); }
    protected virtual Task EnterAsync() => Task.CompletedTask;
}

/// <summary>Pages inside one environment of one project.</summary>
public abstract class EnvPage(OrganizationService organizations) : OrgPage(organizations)
{
    [FromRoute(Name = "project")] public string ProjectSlug { get; set; } = "";
    [FromRoute(Name = "env")] public string EnvSlug { get; set; } = "";
    public EnvironmentInfo Env { get; private set; } = null!;
    public ProjectInfo Project { get; private set; } = null!;
    public string Base => $"/o/{OrgSlug}/{ProjectSlug}/{EnvSlug}";
    protected override async Task EnterAsync()
    {
        string? after = null; do { var page = await Organizations.ProjectsAsync(Actor, after, 100, Ct); Project = page.FirstOrDefault(p => p.Slug == ProjectSlug)!; after = page.Count == 100 ? page[^1].Slug : null; } while (Project is null && after is not null);
        Env = Project?.Environments.FirstOrDefault(e => e.Slug == EnvSlug) ?? throw Tenancy.NotFound(); Permissions.Demand(Actor, Act.View, Env.Type);
    }
    public bool May(Act act) => Permissions.Allows(Actor.Role, act, Env.Type);
}
