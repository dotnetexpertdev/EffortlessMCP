namespace EffortlessMCP.AspNetCore;

/// <summary>Says whether an endpoint is an MCP tool. On an endpoint with several, the nearest one counts: an action's before its controller's.</summary>
internal interface IMcpToolMark
{
    bool IsTool { get; }
}

/// <summary>
/// Makes an endpoint an MCP tool, also one that changes data. On a controller, it marks every action.
/// Once one endpoint in the application is marked, only marked endpoints are tools.
/// For a minimal API endpoint, use <c>.AsMcpTool()</c>.
/// </summary>
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Method)]
public sealed class McpToolAttribute : Attribute, IMcpToolMark
{
    bool IMcpToolMark.IsTool => true;
}

/// <summary>
/// Keeps an endpoint, or every action of a controller, from being an MCP tool.
/// For a minimal API endpoint, use <c>.ExcludeFromMcp()</c>.
/// </summary>
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Method)]
public sealed class McpIgnoreAttribute : Attribute, IMcpToolMark
{
    bool IMcpToolMark.IsTool => false;
}
