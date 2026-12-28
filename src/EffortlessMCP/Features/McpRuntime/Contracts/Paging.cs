using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using EffortlessMCP.Features.HttpExecution.Contracts;
using EffortlessMCP.Features.ToolRegistry.Contracts;
using EffortlessMCP.Shared;

namespace EffortlessMCP.Features.McpRuntime.Contracts;

/// <summary>
/// Reads where the next page begins, for a tool whose publisher said where the API writes it. What the API sends is data:
/// an address in it is never called and never shown. Only the values of inputs that the publisher named are taken from it,
/// and only when it points to the same address and path as the request.
/// </summary>
public static class Paging
{
    public const string LinkHeader = "Link";
    private const int MaxValue = 2000;

    /// <returns>The <c>page</c> object for the result, and a warning when the API's hint could not be used.</returns>
    public static (JsonObject Page, string? Warning) Read(ToolDefinition d, BuiltRequest request, JsonElement arguments, JsonElement? data, string? link)
    {
        var map = d.Response.Page!; string? hint;
        if (map.Next == LinkHeader) hint = Next(link);
        else if (data is not { } body || JsonText.At(body, map.Next) is not { } v) hint = null;
        else if (v.ValueKind is JsonValueKind.Null or JsonValueKind.False) hint = null;
        else if (v.ValueKind == JsonValueKind.String) hint = v.GetString();
        else if (v.ValueKind == JsonValueKind.Number) hint = v.GetRawText();
        else return Refused("the place that should name the next page holds something else.");
        if (string.IsNullOrEmpty(hint)) return (new() { ["hasMore"] = false }, null);

        var next = new JsonObject();
        if (IsAddress(hint))
        {
            if (!Uri.TryCreate(request.Address, UriKind.Absolute, out var sent) || !Uri.TryCreate(sent, hint, out var to)) return Refused("the link to the next page is not a valid address.");
            if (to.GetLeftPart(UriPartial.Authority) != sent.GetLeftPart(UriPartial.Authority) || to.AbsolutePath != sent.AbsolutePath || to.UserInfo.Length > 0) return Refused("the link to the next page points to another address. It was not followed.");
            foreach (var pair in to.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
            {
                var i = pair.IndexOf('=', StringComparison.Ordinal); var name = Text(i < 0 ? pair : pair[..i]); var value = i < 0 ? "" : Text(pair[(i + 1)..]);
                var b = d.Request.Bindings.FirstOrDefault(b => b.In == "query" && b.Name == name && map.Inputs.Contains(Input(b)));
                if (b is null) continue; if (next.ContainsKey(Input(b))) return Refused("the link to the next page names a value twice.");
                next[Input(b)] = Typed(d, Input(b), value);
            }
        }
        else if (map.Inputs.Count == 1) next[map.Inputs[0]] = Typed(d, map.Inputs[0], hint);
        if (next.Count == 0) return Refused("the API's hint about the next page holds none of the expected values.");
        if (next.Any(n => n.Value!.ToString() is var s && (s.Length > MaxValue || s.Any(char.IsControl)))) return Refused("the API's hint about the next page is not usable.");
        // An API that keeps naming the page it has just sent would keep a model asking for ever.
        if (next.All(n => arguments.TryGetProperty(n.Key, out var a) && JsonElement.DeepEquals(a, JsonText.Element(n.Value!)))) return Refused("the API names the same page again as the next one.");
        return (new() { ["hasMore"] = true, ["next"] = next }, null);

        static (JsonObject, string) Refused(string why) => (new() { ["hasMore"] = "unknown", ["problem"] = "RESPONSE_INVALID" }, $"RESPONSE_INVALID for the next page: {why} There may be more results.");
    }

    /// <summary>Added to the output schema of a tool with this mapping.</summary>
    public static JsonObject Schema() => new()
    {
        ["type"] = "object",
        ["properties"] = new JsonObject
        {
            ["hasMore"] = new JsonObject { ["enum"] = new JsonArray(true, false, "unknown") },
            ["next"] = new JsonObject { ["type"] = "object", ["description"] = "Inputs for the next page." },
            ["problem"] = new JsonObject { ["type"] = "string" },
        },
        ["required"] = new JsonArray("hasMore"),
    };

    /// <summary>Why a mapping cannot be published, or null.</summary>
    public static string? Problem(ToolDefinition t)
    {
        if (t.Response.Page is not { } p) return null;
        if (!Risk.IsRead(t.Risk)) return "only a read can have pages.";
        if (p.Next != LinkHeader && !JsonText.IsPointer(p.Next)) return "the place of the next page is not a JSON Pointer such as /next, or Link.";
        var known = t.Request.Bindings.Where(b => b.In == "query").Select(Input).ToHashSet(StringComparer.Ordinal);
        return p.Inputs.Count is 0 or > 5 ? "name one to five inputs that choose the page." : p.Inputs.FirstOrDefault(i => !known.Contains(i)) is { } x ? $"'{UntrustedText.Clean(x, 64).Text}' is not one of its query inputs, so it cannot choose the page." : null;
    }

    private static string Input(ParamBinding b) => b.From[1..].Replace("~1", "/", StringComparison.Ordinal).Replace("~0", "~", StringComparison.Ordinal);
    private static string Text(string s) => Uri.UnescapeDataString(s.Replace('+', ' '));
    /// <summary>A cursor can contain almost anything, also a slash at its start. Only a value with a scheme or a query is an address.</summary>
    private static bool IsAddress(string s) => s.Contains("://", StringComparison.Ordinal) || s[0] is '/' or '?' && s.Contains('?', StringComparison.Ordinal);
    private static JsonValue Typed(ToolDefinition d, string input, string value) =>
        d.InputSchema.GetProperty("properties").TryGetProperty(input, out var s) && ApiSources.Contracts.Importer.TopType(s) is "integer" && value.Length <= 15 && long.TryParse(value, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var n) ? JsonValue.Create(n) : JsonValue.Create(value);

    /// <summary>The target of rel="next" in a Link header.</summary>
    private static string? Next(string? link)
    {
        for (var at = 0; link is not null && link.IndexOf('<', at) is var i and >= 0;)
        {
            var end = link.IndexOf('>', i); if (end < 0) return null; var stop = link.IndexOf('<', end); var rest = link[(end + 1)..(stop < 0 ? link.Length : stop)];
            if (rest.Split(';', ',').Select(p => p.Trim()).Any(p => p.StartsWith("rel", StringComparison.OrdinalIgnoreCase) && p.IndexOf('=', StringComparison.Ordinal) is var e and > 0 && p[(e + 1)..].Trim().Trim('"').Split(' ').Contains("next", StringComparer.OrdinalIgnoreCase))) return link[(i + 1)..end];
            if (stop < 0) return null; at = stop;
        }
        return null;
    }
}
