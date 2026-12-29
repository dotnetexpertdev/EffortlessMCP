using System.Text.Json;
using System.Text.Json.Nodes;

namespace EffortlessMCP.AspNetCore;

/// <summary>
/// Reads and writes the tools file (mcp-tools.json). It has one line for each endpoint:
/// "GET /api/orders": true
/// </summary>
internal static class ToolFile
{
    private static readonly JsonSerializerOptions Indented = new() { WriteIndented = true };
    private static readonly JsonDocumentOptions Tolerant = new() { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true };

    /// <summary>Reads the file.</summary>
    /// <param name="problem">Why the file could not be read, or null.</param>
    /// <returns>
    /// Null when there is no file. An empty list when the file cannot be read:
    /// then no tools are offered, so that a mistake in the file never offers more than was chosen.
    /// </returns>
    public static Dictionary<string, bool>? Read(string path, out string? problem)
    {
        problem = null;
        if (!File.Exists(path))
        {
            return null;
        }

        var ticks = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        try
        {
            using var document = JsonDocument.Parse(File.ReadAllText(path), Tolerant);
            foreach (var line in document.RootElement.EnumerateObject())
            {
                // "GET   /api/orders" and "GET /api/orders" mean the same endpoint.
                var key = string.Join(' ', line.Name.Split(' ', StringSplitOptions.RemoveEmptyEntries));
                ticks[key] = line.Value.ValueKind == JsonValueKind.True;
            }
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException or IOException or UnauthorizedAccessException)
        {
            ticks.Clear();
            problem = e.Message;
        }

        return ticks;
    }

    /// <summary>Writes the file, with the endpoints in the order of their routes.</summary>
    public static void Write(string path, IEnumerable<EndpointChoice> endpoints, IReadOnlyDictionary<string, bool> ticks)
    {
        var lines = new JsonObject();
        foreach (var endpoint in endpoints.OrderBy(e => e.Route, StringComparer.Ordinal).ThenBy(e => e.Method, StringComparer.Ordinal))
        {
            var ticked = ticks.TryGetValue(endpoint.Key, out var value) && value;
            lines[endpoint.Key] = ticked;
        }

        File.WriteAllText(path, lines.ToJsonString(Indented) + Environment.NewLine);
    }
}
