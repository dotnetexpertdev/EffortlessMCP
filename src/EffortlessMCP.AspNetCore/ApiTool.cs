using System.Text.Json;

namespace EffortlessMCP.AspNetCore;

/// <summary>Where an input of a tool goes in the HTTP request.</summary>
internal enum ParameterPlace
{
    Path,
    Query,
    Header,
}

/// <summary>One input of a tool, and where it goes.</summary>
internal sealed record ApiParameter(string Name, ParameterPlace Place);

/// <summary>
/// One API endpoint as a tool. The first four values are what the AI sees.
/// The rest is what is needed to make the HTTP request when the AI calls the tool.
/// </summary>
internal sealed record ApiTool(
    string Name,
    string Title,
    string Description,
    JsonElement InputSchema,
    string Method,
    string Route,
    IReadOnlyList<ApiParameter> Parameters,
    string? BodyKey)
{
    /// <summary>The tool only reads.</summary>
    public bool ReadOnly => Method == "GET";

    /// <summary>The tool deletes.</summary>
    public bool Destructive => Method == "DELETE";

    /// <summary>A second identical call changes nothing more. That is how HTTP defines these three methods.</summary>
    public bool Idempotent => Method is "GET" or "PUT" or "DELETE";
}

/// <summary>The answer of the API to one call.</summary>
internal sealed record ApiAnswer(int Status, string Text)
{
    public bool Succeeded => Status is >= 200 and < 300;
}

/// <summary>One API endpoint as a row of the page on which the tools are chosen.</summary>
/// <param name="Key">The method and the route, such as "GET /api/orders/{id}". This is the endpoint's line in the tools file.</param>
/// <param name="Fixed">Why the tick box cannot be changed on the page, or null when it can.</param>
internal sealed record EndpointChoice(
    string Key,
    string Method,
    string Route,
    string Name,
    string Summary,
    bool IsTool,
    string? Fixed);
