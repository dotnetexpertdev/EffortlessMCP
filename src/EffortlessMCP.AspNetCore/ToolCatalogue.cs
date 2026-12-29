using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Schema;
using System.Text.Json.Serialization.Metadata;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Json;
using Microsoft.AspNetCore.Http.Metadata;
using Microsoft.AspNetCore.Mvc.ApiExplorer;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace EffortlessMCP.AspNetCore;

internal enum ParameterPlace { Path, Query, Header }

internal sealed record ApiParameter(string Name, ParameterPlace Place);

/// <summary>One API endpoint as a tool.</summary>
/// <param name="Route">The route template with a leading slash, for example /api/orders/{id}.</param>
/// <param name="BodyKey">The name of the input that holds the request body, or null when the endpoint takes none.</param>
internal sealed record ApiTool(string Name, string Title, string Description, string Method, string Route, IReadOnlyList<ApiParameter> Parameters, string? BodyKey, JsonElement InputSchema)
{
    public bool ReadOnly => Method == "GET";
    public bool Destructive => Method == "DELETE";
}

/// <summary>
/// The tools of this application. They come from the list of endpoints that ASP.NET Core keeps itself, which is also where Swagger gets them,
/// so no OpenAPI document is needed.
/// </summary>
internal sealed partial class ToolCatalogue(IApiDescriptionGroupCollectionProvider api, IOptions<EffortlessMcpOptions> options, IOptions<JsonOptions> json, IOptions<Microsoft.AspNetCore.Mvc.JsonOptions> controllerJson, ILogger<ToolCatalogue> log)
{
    private static readonly JsonSchemaExporterOptions Exporter = new() { TreatNullObliviousAsNonNullable = true };
    private IReadOnlyDictionary<string, ApiTool>? _tools;

    /// <summary>Read on first use, when every endpoint has been mapped.</summary>
    public IReadOnlyDictionary<string, ApiTool> Tools => _tools ??= Build();

    private Dictionary<string, ApiTool> Build()
    {
        var o = options.Value; var own = o.Path.TrimEnd('/');
        // The application also reads a number that was sent as text. A tool should ask for a plain number.
        static JsonSerializerOptions ForSchemas(JsonSerializerOptions source) => new(source) { NumberHandling = System.Text.Json.Serialization.JsonNumberHandling.Strict, TypeInfoResolver = source.TypeInfoResolver ?? new DefaultJsonTypeInfoResolver() };
        // Controllers and minimal API endpoints each have their own JSON settings, for example for the names of fields and for enums.
        var minimal = ForSchemas(json.Value.SerializerOptions); var controllers = ForSchemas(controllerJson.Value.JsonSerializerOptions);
        var tools = new Dictionary<string, ApiTool>(StringComparer.Ordinal); var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase); var seen = 0;
        foreach (var d in api.ApiDescriptionGroups.Items.SelectMany(g => g.Items))
        {
            if (d.HttpMethod is not { } m || d.RelativePath is null) continue;
            var method = m.ToUpperInvariant(); if (method is not ("GET" or "POST" or "PUT" or "PATCH" or "DELETE")) continue;
            // /api/orders/{id:int} becomes /api/orders/{id}: the rule is the application's business, the name is the tool's.
            var route = RouteParameter().Replace("/" + d.RelativePath.Split('?')[0].TrimStart('/'), x => "{" + x.Groups["name"].Value + (x.Value.Contains('?', StringComparison.Ordinal) ? "?" : "") + "}");
            if (route.Equals(own, StringComparison.OrdinalIgnoreCase) || route.StartsWith(own + "/", StringComparison.OrdinalIgnoreCase)) continue;
            seen++; var name = Unique(NameOf(d, method, route), names);
            if (!Selected(o, name, method, route)) continue;
            if (Describe(d, name, method, route, d.ActionDescriptor is ControllerActionDescriptor ? controllers : minimal) is { } tool) tools[name] = tool; else Skipped(log, method, route);
        }
        Built(log, tools.Count, seen);
        return tools;
    }

    /// <summary>Endpoints that read are tools unless excluded. One that changes data needs <see cref="EffortlessMcpOptions.AllowChanges"/>, or an entry that names it exactly.</summary>
    private static bool Selected(EffortlessMcpOptions o, string name, string method, string route)
    {
        var full = $"{method} {route}";
        bool Matches(string p) => Like(p, name) || Like(p, route) || Like(p, full);
        bool Names(string p) => string.Equals(p, name, StringComparison.OrdinalIgnoreCase) || p.StartsWith(method + " ", StringComparison.OrdinalIgnoreCase) && Like(p, full);
        if (o.Exclude.Any(Matches)) return false;
        if (method == "GET" || o.AllowChanges) return o.Include.Count == 0 || o.Include.Any(Matches);
        return o.Include.Any(Names);
    }

    private static bool Like(string pattern, string text) => Regex.IsMatch(text, "^" + Regex.Escape(pattern.Trim()).Replace("\\*", ".*", StringComparison.Ordinal) + "$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    /// <summary>The name that the developer gave the endpoint, or the controller and action, or the method and the path.</summary>
    private static string NameOf(ApiDescription d, string method, string route)
    {
        var given = d.ActionDescriptor.EndpointMetadata.OfType<IEndpointNameMetadata>().LastOrDefault()?.EndpointName;
        var raw = given ?? (d.ActionDescriptor is ControllerActionDescriptor c ? $"{c.ControllerName}_{c.ActionName}" : $"{method}_{route}".ToLowerInvariant());
        var clean = NotInName().Replace(raw, "_").Trim('_'); if (clean.Length == 0) clean = "tool";
        return clean.Length > 60 ? clean[..60].TrimEnd('_') : clean;
    }

    private static string Unique(string name, HashSet<string> taken)
    {
        var unique = name; for (var i = 2; !taken.Add(unique); i++) unique = $"{name}_{i}";
        return unique;
    }

    /// <returns>Null for an endpoint that this version cannot call: one that takes a form or a file.</returns>
    private static ApiTool? Describe(ApiDescription d, string name, string method, string route, JsonSerializerOptions schemas)
    {
        var properties = new JsonObject(); var required = new JsonArray(); var parameters = new List<ApiParameter>(); ApiParameterDescription? body = null;
        var inRoute = RouteParameter().Matches(route).Select(x => x.Groups["name"].Value).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var p in d.ParameterDescriptions)
        {
            var from = p.Source.Id;
            if (from is "Services" or "Special") continue;
            if (from is "Form" or "FormFile") return null;
            if (from == "Body") { body = p; continue; }
            var place = inRoute.Contains(p.Name) ? ParameterPlace.Path : from == "Header" ? ParameterPlace.Header : ParameterPlace.Query;
            if (from == "Path" && place != ParameterPlace.Path || properties.ContainsKey(p.Name)) continue;
            properties[p.Name] = Schema(p.Type, schemas, p.ModelMetadata?.Description); parameters.Add(new(p.Name, place));
            if (p.IsRequired || place == ParameterPlace.Path) required.Add((JsonNode)p.Name);
        }
        // A value in the path that the endpoint does not declare is still needed to build the address.
        foreach (var missing in inRoute.Where(n => !properties.ContainsKey(n)).ToList()) { properties[missing] = new JsonObject { ["type"] = "string" }; parameters.Add(new(missing, ParameterPlace.Path)); required.Add((JsonNode)missing); }
        string? bodyKey = null;
        if (body is not null) { bodyKey = properties.ContainsKey("body") ? "requestBody" : "body"; properties[bodyKey] = Schema(body.Type, schemas, "The request body."); if (body.IsRequired) required.Add((JsonNode)bodyKey); }

        var schema = new JsonObject { ["type"] = "object", ["properties"] = properties }; if (required.Count > 0) schema["required"] = required;
        using var parsed = JsonDocument.Parse(schema.ToJsonString());
        var meta = d.ActionDescriptor.EndpointMetadata; var summary = meta.OfType<IEndpointSummaryMetadata>().LastOrDefault()?.Summary; var details = meta.OfType<IEndpointDescriptionMetadata>().LastOrDefault()?.Description;
        var text = string.Join(" ", new[] { summary, details }.Where(s => !string.IsNullOrWhiteSpace(s)).Select(s => s!.Trim()));
        return new(name, string.IsNullOrWhiteSpace(summary) ? name : summary.Trim(), text.Length > 0 ? $"{text}\n{method} {route}" : $"{method} {route}", method, route, parameters, bodyKey, parsed.RootElement.Clone());
    }

    /// <summary>The form of a value as JSON Schema, by the same rules that the application uses to read and write JSON. A type that has no such form may hold anything.</summary>
    private static JsonNode Schema(Type? type, JsonSerializerOptions schemas, string? description)
    {
        JsonNode node;
        try { node = type is null ? new JsonObject() : JsonSchemaExporter.GetJsonSchemaAsNode(schemas, Nullable.GetUnderlyingType(type) ?? type, Exporter); }
        catch (Exception e) when (e is NotSupportedException or InvalidOperationException or ArgumentException) { node = new JsonObject(); }
        if (node is JsonObject o && !string.IsNullOrWhiteSpace(description) && !o.ContainsKey("description")) o["description"] = description;
        return node;
    }

    [GeneratedRegex("[^A-Za-z0-9]+")] private static partial Regex NotInName();
    /// <summary>{id}, {id:int}, {id?}, {*rest}</summary>
    [GeneratedRegex(@"\{\*{0,2}(?<name>[^}:=?]+)[^}]*\}")] internal static partial Regex RouteParameter();

    [LoggerMessage(EventId = 1, Level = LogLevel.Information, Message = "EffortlessMCP offers {Tools} of {Endpoints} API endpoints as tools.")] private static partial void Built(ILogger log, int tools, int endpoints);
    [LoggerMessage(EventId = 2, Level = LogLevel.Warning, Message = "EffortlessMCP left out {Method} {Route}: it takes a form or a file, which is not supported yet.")] private static partial void Skipped(ILogger log, string method, string route);
}
