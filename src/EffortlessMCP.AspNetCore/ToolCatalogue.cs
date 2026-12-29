using Microsoft.AspNetCore.Http.Json;
using Microsoft.AspNetCore.Mvc.ApiExplorer;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace EffortlessMCP.AspNetCore;

/// <summary>
/// The tools of this application. They come from the list of endpoints that ASP.NET Core keeps itself,
/// which is also where Swagger gets them, so no OpenAPI document is needed.
/// </summary>
internal sealed partial class ToolCatalogue(
    IApiDescriptionGroupCollectionProvider api,
    IOptions<EffortlessMcpOptions> options,
    IOptions<JsonOptions> minimalApiJson,
    IOptions<Microsoft.AspNetCore.Mvc.JsonOptions> controllerJson,
    IHostEnvironment environment,
    ILogger<ToolCatalogue> log)
{
    /// <summary>What <see cref="Build"/> makes: the tools, every endpoint for the page, and whether a tools file was read.</summary>
    private sealed record Catalogue(IReadOnlyDictionary<string, ApiTool> Tools, IReadOnlyList<EndpointChoice> Endpoints, bool FromFile);

    private volatile Catalogue? _catalogue;

    /// <summary>Made on first use, when every endpoint has been mapped, and again after <see cref="Save"/>.</summary>
    private Catalogue Current => _catalogue ??= Build();

    /// <summary>The tools, by name.</summary>
    public IReadOnlyDictionary<string, ApiTool> Tools => Current.Tools;

    /// <summary>Every API endpoint, tool or not, for the page on which the tools are chosen.</summary>
    public IReadOnlyList<EndpointChoice> Endpoints => Current.Endpoints;

    /// <summary>True when the choice of tools comes from the tools file.</summary>
    public bool FromFile => Current.FromFile;

    /// <summary>The tools file, next to appsettings.json.</summary>
    public string FilePath => Path.Combine(environment.ContentRootPath, options.Value.ToolsFile);

    /// <summary>Writes the ticks of the page to the tools file, and makes the list of tools again.</summary>
    /// <returns>The number of tools.</returns>
    public int Save(IReadOnlyDictionary<string, bool> ticks)
    {
        // Only endpoints that exist are written, whatever was sent. One whose state is fixed elsewhere is left out.
        var canBeTicked = Endpoints.Where(endpoint => endpoint.Fixed is null);
        ToolFile.Write(FilePath, canBeTicked, ticks);

        _catalogue = null;
        return Tools.Count;
    }

    private Catalogue Build()
    {
        var settings = options.Value;

        // The ticks of the page, if somebody has saved them.
        var file = ToolFile.Read(FilePath, out var problem);
        if (problem is not null)
        {
            Unreadable(log, FilePath, problem);
        }

        // Controllers and minimal API endpoints each have their own JSON settings, for example for the names of fields.
        var minimalApiSchemas = ToolDescriber.ForSchemas(minimalApiJson.Value.SerializerOptions);
        var controllerSchemas = ToolDescriber.ForSchemas(controllerJson.Value.JsonSerializerOptions);

        // Every API endpoint of the application, as ASP.NET Core describes it.
        var endpoints = api.ApiDescriptionGroups.Items
            .SelectMany(group => group.Items)
            .Where(IsApiEndpoint)
            .ToList();

        // Once one endpoint is marked as a tool in the code, endpoints without a mark are no longer tools by themselves.
        var anyMarked = endpoints.Any(endpoint => ToolRules.MarkOf(endpoint) == true);
        var onDevelopersComputer = environment.IsDevelopment();

        var tools = new Dictionary<string, ApiTool>(StringComparer.Ordinal);
        var rows = new List<EndpointChoice>();
        var usedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var endpoint in endpoints)
        {
            var method = endpoint.HttpMethod!.ToUpperInvariant();
            var route = RouteTemplate.Clean(endpoint.RelativePath!);
            var name = Unique(ToolDescriber.NameOf(endpoint, method, route), usedNames);
            var mark = ToolRules.MarkOf(endpoint);

            // The tool, or null for an endpoint that cannot be called yet.
            var schemas = endpoint.ActionDescriptor is ControllerActionDescriptor ? controllerSchemas : minimalApiSchemas;
            var tool = ToolDescriber.Describe(endpoint, name, method, route, schemas, settings.ForwardHeaders);

            // Do the marks, the file and the settings want it as a tool?
            var wanted = ToolRules.IsTool(settings, name, method, route, mark, anyMarked, file, onDevelopersComputer);
            if (wanted && tool is not null)
            {
                tools[name] = tool;
            }
            else if (wanted)
            {
                Skipped(log, method, route);
            }

            var isTool = wanted && tool is not null;
            var whyFixed = WhyFixed(settings, tool, mark, name, method, route);
            rows.Add(new EndpointChoice($"{method} {route}", method, route, name, ToolDescriber.SummaryOf(endpoint), isTool, whyFixed));
        }

        Built(log, tools.Count, rows.Count);

        // Say so when the choice of tools needs somebody's attention.
        var nothingChosen = file is null && !anyMarked;
        if (nothingChosen && !onDevelopersComputer)
        {
            NothingChosen(log, settings.ToolsFile);
        }

        var changing = tools.Values.Count(tool => !tool.ReadOnly);
        if (changing > 0)
        {
            ChangesOffered(log, changing);
        }

        return new Catalogue(tools, rows, file is not null);
    }

    /// <summary>True for an endpoint that can be a tool: it has one of the five usual methods, and it is not the MCP endpoint itself.</summary>
    private bool IsApiEndpoint(ApiDescription endpoint)
    {
        if (endpoint.HttpMethod is null || endpoint.RelativePath is null)
        {
            return false;
        }

        var method = endpoint.HttpMethod.ToUpperInvariant();
        if (method is not ("GET" or "POST" or "PUT" or "PATCH" or "DELETE"))
        {
            return false;
        }

        var route = RouteTemplate.Clean(endpoint.RelativePath);
        var mcp = options.Value.Path.TrimEnd('/');
        var isMcpEndpoint = route.Equals(mcp, StringComparison.OrdinalIgnoreCase) || route.StartsWith(mcp + "/", StringComparison.OrdinalIgnoreCase);
        return !isMcpEndpoint;
    }

    /// <summary>Why the page cannot change the tick of an endpoint, or null when it can.</summary>
    private static string? WhyFixed(EffortlessMcpOptions settings, ApiTool? tool, bool? mark, string name, string method, string route)
    {
        if (tool is null)
        {
            return "It takes a form or a file, which is not supported yet.";
        }

        if (mark == true)
        {
            return "Marked as a tool in the code.";
        }

        if (mark == false)
        {
            return "Kept out in the code.";
        }

        if (ToolRules.IsExcluded(settings, name, method, route))
        {
            return "Kept out by the Exclude setting.";
        }

        return null;
    }

    /// <summary>Two endpoints must not have the same tool name. The second becomes name_2, the third name_3.</summary>
    private static string Unique(string name, HashSet<string> usedNames)
    {
        var unique = name;
        var number = 2;
        while (!usedNames.Add(unique))
        {
            unique = $"{name}_{number}";
            number++;
        }

        return unique;
    }

    [LoggerMessage(EventId = 1, Level = LogLevel.Information, Message = "EffortlessMCP offers {Tools} of {Endpoints} API endpoints as tools.")]
    private static partial void Built(ILogger log, int tools, int endpoints);

    [LoggerMessage(EventId = 2, Level = LogLevel.Warning, Message = "EffortlessMCP left out {Method} {Route}: it takes a form or a file, which is not supported yet.")]
    private static partial void Skipped(ILogger log, string method, string route);

    [LoggerMessage(EventId = 4, Level = LogLevel.Warning, Message = "EffortlessMCP offers no tools, because none were chosen. Run the application on your own computer, open the page /mcp/tools, tick the tools and save. Then deploy the file {File} with the application.")]
    private static partial void NothingChosen(ILogger log, string file);

    [LoggerMessage(EventId = 5, Level = LogLevel.Information, Message = "{Tools} of the tools can change data. The sign-in and the permissions of your API decide who may use them.")]
    private static partial void ChangesOffered(ILogger log, int tools);

    [LoggerMessage(EventId = 3, Level = LogLevel.Error, Message = "EffortlessMCP cannot read {File}, so it offers no tools: {Reason}")]
    private static partial void Unreadable(ILogger log, string file, string reason);
}
