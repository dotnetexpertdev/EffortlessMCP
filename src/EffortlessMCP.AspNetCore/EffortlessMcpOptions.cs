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
    /// Endpoints that are never tools, whatever is ticked or marked. An entry is a tool name, a path, or a method and a path,
    /// and * stands for anything: "DeleteOrder", "/api/internal/*", "DELETE /api/*".
    /// </summary>
    public IList<string> Exclude { get; } = [];

    /// <summary>Headers of the AI application's request that are passed on to the API endpoint, so that it sees the same caller.</summary>
    public IList<string> ForwardHeaders { get; } = ["Authorization", "Cookie"];

    /// <summary>
    /// The file that holds the choice of tools, next to appsettings.json. The page writes it, and it can be edited by hand:
    /// one line for each endpoint, such as "GET /api/orders": true. With this file, only endpoints that are true in it are tools.
    /// </summary>
    public string ToolsFile { get; set; } = "mcp-tools.json";

    /// <summary>
    /// True: while the application runs in the Development environment, a page under the MCP endpoint (/mcp/tools) shows every endpoint
    /// with a tick box, and saves the choice to <see cref="ToolsFile"/>. The page answers only requests from the same computer.
    /// In every other environment there is no such page.
    /// </summary>
    public bool ToolsPage { get; set; } = true;

    /// <summary>A longer answer of the API is cut off, with a note.</summary>
    public int MaxResponseCharacters { get; set; } = 100_000;
}
