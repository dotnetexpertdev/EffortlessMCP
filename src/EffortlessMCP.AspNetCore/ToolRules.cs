using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Mvc.ApiExplorer;

namespace EffortlessMCP.AspNetCore;

/// <summary>Decides which endpoints are tools.</summary>
internal static class ToolRules
{
    /// <summary>
    /// The mark that the developer put on an endpoint in the code:
    /// true for [McpTool] or .AsMcpTool(), false for [McpIgnore] or .ExcludeFromMcp(), null without a mark.
    /// </summary>
    public static bool? MarkOf(ApiDescription endpoint)
    {
        // ASP.NET Core lists a controller's attributes first and the action's after them, so the last mark is the nearest one.
        var mark = endpoint.ActionDescriptor.EndpointMetadata.OfType<IMcpToolMark>().LastOrDefault();
        return mark?.IsTool;
    }

    /// <summary>
    /// Is this endpoint a tool? The questions are asked in this order, and the first that has an answer decides.
    /// </summary>
    /// <param name="mark">The mark in the code, from <see cref="MarkOf"/>.</param>
    /// <param name="anyMarked">True when at least one endpoint of the application is marked as a tool.</param>
    /// <param name="file">The tools file, or null when there is none.</param>
    /// <param name="onDevelopersComputer">True when the application runs in the Development environment.</param>
    public static bool IsTool(EffortlessMcpOptions options, string name, string method, string route, bool? mark, bool anyMarked, IReadOnlyDictionary<string, bool>? file, bool onDevelopersComputer)
    {
        // 1. Kept out in the code or by the Exclude setting: never a tool.
        if (mark == false || IsExcluded(options, name, method, route))
        {
            return false;
        }

        // 2. Marked as a tool in the code: a tool, also when it changes data.
        if (mark == true)
        {
            return true;
        }

        // 3. With a tools file: only what is ticked in it. An endpoint that was added later is not in the file, so it is not a tool.
        if (file is not null)
        {
            return file.TryGetValue($"{method} {route}", out var ticked) && ticked;
        }

        // 4. Somebody has started to mark endpoints in the code: endpoints without a mark are not tools.
        if (anyMarked)
        {
            return false;
        }

        // 5. Nothing was chosen. On a developer's computer, every endpoint that reads is a tool, so that the package can be tried at once.
        //    Everywhere else nothing is a tool: an application never offers its API to an AI unless somebody chose that.
        return onDevelopersComputer && method == "GET";
    }

    /// <summary>True when the Exclude setting names this endpoint.</summary>
    public static bool IsExcluded(EffortlessMcpOptions options, string name, string method, string route)
    {
        return options.Exclude.Any(pattern => Matches(pattern, name, method, route));
    }

    /// <summary>A pattern fits an endpoint by its tool name, by its route, or by its method and route.</summary>
    private static bool Matches(string pattern, string name, string method, string route)
    {
        return Like(pattern, name) || Like(pattern, route) || Like(pattern, $"{method} {route}");
    }

    /// <summary>Compares a text with a pattern in which * stands for any text. Capital letters do not matter.</summary>
    private static bool Like(string pattern, string text)
    {
        var escaped = Regex.Escape(pattern.Trim());
        var withStars = escaped.Replace("\\*", ".*", StringComparison.Ordinal);
        return Regex.IsMatch(text, "^" + withStars + "$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    }
}
