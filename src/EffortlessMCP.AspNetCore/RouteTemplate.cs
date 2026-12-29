using System.Text.RegularExpressions;

namespace EffortlessMCP.AspNetCore;

/// <summary>Works with routes such as /api/orders/{id}.</summary>
internal static partial class RouteTemplate
{
    /// <summary>Finds one value in a route: {id}, {id:int}, {id?} or {*rest}. The group "name" is the name alone.</summary>
    [GeneratedRegex(@"\{\*{0,2}(?<name>[^}:=?]+)[^}]*\}")]
    private static partial Regex Value();

    /// <summary>
    /// Makes the route of an endpoint simple: "api/orders/{id:int}" becomes "/api/orders/{id}".
    /// The rule ":int" stays the application's business. The tool needs only the name.
    /// </summary>
    public static string Clean(string relativePath)
    {
        var withoutQuery = relativePath.Split('?')[0];
        var path = "/" + withoutQuery.TrimStart('/');
        return Value().Replace(path, match => IsOptional(match) ? "{" + NameOf(match) + "?}" : "{" + NameOf(match) + "}");
    }

    /// <summary>The names of the values in a route: "/api/orders/{id}" gives "id".</summary>
    public static IReadOnlyList<string> ValueNames(string route)
    {
        return Value().Matches(route).Select(NameOf).ToList();
    }

    /// <summary>
    /// Puts the values into a route: "/api/orders/{id}" becomes "/api/orders/7".
    /// </summary>
    /// <param name="valueOf">Gives the value for a name, or null when there is none.</param>
    /// <param name="missing">The first name that has no value although the route needs one, or null.</param>
    public static string Fill(string route, Func<string, string?> valueOf, out string? missing)
    {
        string? firstMissing = null;

        var path = Value().Replace(route, match =>
        {
            var name = NameOf(match);
            var value = valueOf(name);
            if (value is not null)
            {
                // Escaping keeps a value such as "../admin" from pointing at another route.
                return Uri.EscapeDataString(value);
            }

            if (!IsOptional(match))
            {
                firstMissing ??= name;
            }

            return "";
        });

        missing = firstMissing;

        // An optional value at the end that was left out leaves a slash behind.
        return path.Length > 1 ? path.TrimEnd('/') : path;
    }

    private static string NameOf(Match match)
    {
        return match.Groups["name"].Value;
    }

    private static bool IsOptional(Match match)
    {
        return match.Value.Contains('?', StringComparison.Ordinal);
    }
}
