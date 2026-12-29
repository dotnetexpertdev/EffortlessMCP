using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Schema;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Http.Metadata;
using Microsoft.AspNetCore.Mvc.ApiExplorer;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Routing;

namespace EffortlessMCP.AspNetCore;

/// <summary>Makes the name, the description and the inputs of a tool from the description that ASP.NET Core keeps of an endpoint.</summary>
internal static partial class ToolDescriber
{
    private const int LongestName = 60;
    private static readonly JsonSchemaExporterOptions SchemaExport = new() { TreatNullObliviousAsNonNullable = true };

    [GeneratedRegex("[^A-Za-z0-9]+")]
    private static partial Regex NotLetterOrDigit();

    /// <summary>
    /// A copy of the application's JSON settings for writing the inputs of tools. One thing is changed:
    /// the application also reads a number that was sent as text, but a tool should ask for a plain number.
    /// </summary>
    public static JsonSerializerOptions ForSchemas(JsonSerializerOptions ofApplication)
    {
        return new JsonSerializerOptions(ofApplication)
        {
            NumberHandling = JsonNumberHandling.Strict,
            TypeInfoResolver = ofApplication.TypeInfoResolver ?? new DefaultJsonTypeInfoResolver(),
        };
    }

    /// <summary>The name of the tool: the name that the developer gave the endpoint, or controller and action, or method and route.</summary>
    public static string NameOf(ApiDescription endpoint, string method, string route)
    {
        string name;
        var given = endpoint.ActionDescriptor.EndpointMetadata.OfType<IEndpointNameMetadata>().LastOrDefault()?.EndpointName;
        if (given is not null)
        {
            name = given;                                                   // .WithName("ListOrders")
        }
        else if (endpoint.ActionDescriptor is ControllerActionDescriptor action)
        {
            name = $"{action.ControllerName}_{action.ActionName}";          // Orders_List
        }
        else
        {
            name = $"{method}_{route}".ToLowerInvariant();                  // get_/api/orders
        }

        // Only letters, digits and _ are safe in every AI application: get_api_orders
        name = NotLetterOrDigit().Replace(name, "_").Trim('_');
        if (name.Length == 0)
        {
            name = "tool";
        }

        if (name.Length > LongestName)
        {
            name = name[..LongestName].TrimEnd('_');
        }

        return name;
    }

    /// <summary>The short text that says what the endpoint does, from .WithSummary(...) or [EndpointSummary]. Empty when there is none.</summary>
    public static string SummaryOf(ApiDescription endpoint)
    {
        var summary = endpoint.ActionDescriptor.EndpointMetadata.OfType<IEndpointSummaryMetadata>().LastOrDefault()?.Summary;
        return summary?.Trim() ?? "";
    }

    /// <summary>The longer text, from .WithDescription(...) or [EndpointDescription]. Empty when there is none.</summary>
    public static string DetailsOf(ApiDescription endpoint)
    {
        var details = endpoint.ActionDescriptor.EndpointMetadata.OfType<IEndpointDescriptionMetadata>().LastOrDefault()?.Description;
        return details?.Trim() ?? "";
    }

    /// <summary>Makes the tool for one endpoint.</summary>
    /// <param name="schemas">The JSON settings of the endpoint's kind, from <see cref="ForSchemas"/>.</param>
    /// <param name="signInHeaders">The headers that are passed on from the caller, such as Authorization.</param>
    /// <returns>Null for an endpoint that cannot be called yet: one that takes a form or a file.</returns>
    public static ApiTool? Describe(ApiDescription endpoint, string name, string method, string route, JsonSerializerOptions schemas, IEnumerable<string> signInHeaders)
    {
        var inputs = new JsonObject();                  // "properties" of the input schema
        var required = new JsonArray();                 // "required" of the input schema
        var parameters = new List<ApiParameter>();      // where each input goes in the request
        ApiParameterDescription? body = null;
        var inRoute = RouteTemplate.ValueNames(route).ToHashSet(StringComparer.OrdinalIgnoreCase);

        foreach (var parameter in endpoint.ParameterDescriptions)
        {
            // ASP.NET Core says where each parameter of the endpoint comes from.
            var source = parameter.Source.Id;

            if (source is "Services" or "Special")
            {
                continue;       // A service, the request, the signed-in user: the application fills these in. The AI must not see them.
            }

            if (source is "Form" or "FormFile")
            {
                return null;    // Not supported yet.
            }

            if (source == "Body")
            {
                body = parameter;
                continue;       // Added below, after the other inputs.
            }

            if (source == "Header" && signInHeaders.Contains(parameter.Name, StringComparer.OrdinalIgnoreCase))
            {
                continue;       // A sign-in header comes from the caller. The AI must not set it, so it is not an input.
            }

            ParameterPlace place;
            if (inRoute.Contains(parameter.Name))
            {
                place = ParameterPlace.Path;
            }
            else if (source == "Header")
            {
                place = ParameterPlace.Header;
            }
            else if (source == "Path")
            {
                continue;       // A path value that the route does not have: nowhere to put it.
            }
            else
            {
                place = ParameterPlace.Query;
            }

            if (inputs.ContainsKey(parameter.Name))
            {
                continue;       // The same name twice: the first one counts.
            }

            inputs[parameter.Name] = SchemaOf(parameter.Type, schemas, parameter.ModelMetadata?.Description);
            parameters.Add(new ApiParameter(parameter.Name, place));

            // A value in the path is always needed: without it there is no address.
            if (parameter.IsRequired || place == ParameterPlace.Path)
            {
                required.Add((JsonNode)parameter.Name);
            }
        }

        // A value in the route that the endpoint does not declare is still needed to build the address.
        foreach (var routeValue in inRoute)
        {
            if (!inputs.ContainsKey(routeValue))
            {
                inputs[routeValue] = new JsonObject { ["type"] = "string" };
                parameters.Add(new ApiParameter(routeValue, ParameterPlace.Path));
                required.Add((JsonNode)routeValue);
            }
        }

        // The whole request body is one input.
        string? bodyKey = null;
        if (body is not null)
        {
            bodyKey = inputs.ContainsKey("body") ? "requestBody" : "body";
            inputs[bodyKey] = SchemaOf(body.Type, schemas, "The request body.");
            if (body.IsRequired)
            {
                required.Add((JsonNode)bodyKey);
            }
        }

        var schema = new JsonObject { ["type"] = "object", ["properties"] = inputs };
        if (required.Count > 0)
        {
            schema["required"] = required;
        }

        var summary = SummaryOf(endpoint);
        var details = DetailsOf(endpoint);
        var title = summary.Length > 0 ? summary : name;

        // The description always ends with the method and the route, which an AI understands well.
        var description = $"{summary} {details}".Trim();
        description = description.Length > 0 ? $"{description}\n{method} {route}" : $"{method} {route}";

        return new ApiTool(name, title, description, ToElement(schema), method, route, parameters, bodyKey);
    }

    /// <summary>
    /// The form of a value as JSON Schema, such as {"type":"integer"}. .NET writes it by the JSON settings of the application,
    /// so the tool asks for exactly what the API reads. A type that has no such form may hold anything: {}.
    /// </summary>
    private static JsonNode SchemaOf(Type? type, JsonSerializerOptions schemas, string? description)
    {
        JsonNode schema;
        try
        {
            if (type is null)
            {
                schema = new JsonObject();
            }
            else
            {
                // int? is described as int. Whether a value may be left out is said by "required".
                var plainType = Nullable.GetUnderlyingType(type) ?? type;
                schema = JsonSchemaExporter.GetJsonSchemaAsNode(schemas, plainType, SchemaExport);
            }
        }
        catch (Exception e) when (e is NotSupportedException or InvalidOperationException or ArgumentException)
        {
            schema = new JsonObject();
        }

        if (schema is JsonObject withFields && !string.IsNullOrWhiteSpace(description) && !withFields.ContainsKey("description"))
        {
            withFields["description"] = description;
        }

        return schema;
    }

    /// <summary>The MCP SDK wants the schema as a JsonElement.</summary>
    private static JsonElement ToElement(JsonObject schema)
    {
        using var document = JsonDocument.Parse(schema.ToJsonString());
        return document.RootElement.Clone();
    }
}
