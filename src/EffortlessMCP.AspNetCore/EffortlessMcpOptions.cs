namespace EffortlessMCP.AspNetCore;

/// <summary>Settings of the MCP endpoint. They are also read from the configuration section "EffortlessMcp", for example in appsettings.json.</summary>
public sealed class EffortlessMcpOptions
{
    /// <summary>The name of the configuration section.</summary>
    public const string Section = "EffortlessMcp";

    /// <summary>Where the MCP endpoint is served.</summary>
    public string Path { get; set; } = "/mcp";

    /// <summary>The name that AI applications see. Normally the name of the application.</summary>
    public string? ServerName { get; set; }

    /// <summary>
    /// False: only endpoints that read (GET) become tools. True: endpoints that change data (POST, PUT, PATCH, DELETE) become tools as well.
    /// An endpoint that changes data can also be allowed alone, by its tool name or as "POST /api/orders" in <see cref="Include"/>.
    /// </summary>
    public bool AllowChanges { get; set; }

    /// <summary>
    /// If not empty, only these endpoints become tools. An entry is a tool name, a path, or a method and a path, and * stands for anything:
    /// "ListOrders", "/api/orders/*", "GET /api/*".
    /// </summary>
    public IList<string> Include { get; } = [];

    /// <summary>Endpoints that never become tools. Written like <see cref="Include"/>.</summary>
    public IList<string> Exclude { get; } = [];

    /// <summary>Headers of the AI application's request that are passed on to the API endpoint, so that it sees the same caller.</summary>
    public IList<string> ForwardHeaders { get; } = ["Authorization", "Cookie"];

    /// <summary>A longer answer of the API is cut off, with a note.</summary>
    public int MaxResponseCharacters { get; set; } = 100_000;
}
