using System.Runtime.CompilerServices;
using System.Text.Json;
using EffortlessMCP.Features.Security.Contracts;
using EffortlessMCP.Features.ToolRegistry.Contracts;
using EffortlessMCP.Shared;
using ModelContextProtocol.Protocol;

namespace EffortlessMCP.Features.McpRuntime.Contracts;

/// <summary>
/// Three tools in place of a long list: find, use a read, use a change. A host still sees whether a call changes data.
/// The calls go through the same pipeline as any other, so nothing is allowed here that is not allowed directly.
/// </summary>
public static class SearchView
{
    public const string Find = "find_tools", Read = "use_read_tool", Change = "use_change_tool";
    public static readonly IReadOnlyList<string> Names = [Find, Read, Change];
    private static readonly ConditionalWeakTable<Snapshot, ToolSearch<ToolDefinition>> Indexes = [];
    private static readonly JsonElement FindInput = JsonSerializer.Deserialize<JsonElement>("""{"type":"object","properties":{"query":{"type":"string","minLength":1,"maxLength":500,"description":"What you want to do, in a few words, for example: list overdue notices"},"limit":{"type":"integer","minimum":1,"maximum":20,"description":"How many tools to return. 8 if left out."}},"required":["query"],"additionalProperties":false}""");
    private static readonly JsonElement UseInput = JsonSerializer.Deserialize<JsonElement>("""{"type":"object","properties":{"name":{"type":"string","description":"The exact name from find_tools"},"arguments":{"type":"object","description":"The inputs, as the tool's inputSchema describes them"}},"required":["name"],"additionalProperties":false}""");

    public static IList<Tool> Tools(int count) =>
    [
        new() { Name = Find, Title = "Find tools", Description = $"Searches the {count} tools of this server and returns the best matches with their descriptions and inputs. Always start here. If nothing fits, search again with other words.", InputSchema = FindInput, Annotations = new() { ReadOnlyHint = true, OpenWorldHint = false } },
        new() { Name = Read, Title = "Use a tool that reads", Description = "Runs one tool that find_tools returned with \"changesData\": false.", InputSchema = UseInput, Annotations = new() { ReadOnlyHint = true, OpenWorldHint = false } },
        new() { Name = Change, Title = "Use a tool that changes data", Description = "Runs one tool that find_tools returned with \"changesData\": true. Ask the user first.", InputSchema = UseInput, Annotations = new() { ReadOnlyHint = false, DestructiveHint = true, OpenWorldHint = false } },
    ];

    private static CallToolResult Bad(string why) => new() { IsError = true, Content = [new TextContentBlock { Text = "INPUT_INVALID: " + why }] };

    public static CallToolResult Search(CallScope s, JsonElement args)
    {
        if (!args.TryGetProperty("query", out var q) || q.ValueKind != JsonValueKind.String || q.GetString() is not { Length: > 0 and <= 500 } text) return Bad("Say in 'query' what you want to do."); var limit = args.TryGetProperty("limit", out var l) && l.ValueKind == JsonValueKind.Number && l.TryGetInt32(out var n) ? Math.Clamp(n, 1, 20) : 8;
        var index = Indexes.GetValue(s.Snapshot, x => ToolSearch.Of(x.Release.Tools));
        var found = index.Find(text, int.MaxValue).Select(x => x.Item).Where(t => PolicyPoint.CanSee(s.Principal, t, s.PublicView)).Take(limit).ToList();
        if (found.Count == 0) return new() { Content = [new TextContentBlock { Text = "No tool matches these words. Try others, for example the name of the thing you are looking for." }] };
        var list = JsonSerializer.Serialize(new { tools = found.Select(t => new { name = t.Name, title = t.Title, description = t.Description, changesData = !Risk.IsRead(t.Risk), inputSchema = s.Snapshot.ByName[t.Name].ListedInput }) }, JsonText.Web);
        return new() { Content = [new TextContentBlock { Text = list }] };
    }

    /// <returns>Null when the inner call can go on.</returns>
    public static CallToolResult? Unwrap(CallScope s, string outer, JsonElement given, out string name, out JsonElement args)
    {
        args = given.TryGetProperty("arguments", out var a) ? a : JsonText.Element(new { }); name = given.TryGetProperty("name", out var n) && n.ValueKind == JsonValueKind.String ? n.GetString()! : "";
        if (name.Length == 0 || args.ValueKind != JsonValueKind.Object) return Bad("Give the tool's 'name' and its 'arguments' as an object.");
        // A tool that the caller cannot see gets the same answer as one that does not exist, from the pipeline.
        if (s.Snapshot.ByName.TryGetValue(name, out var t) && PolicyPoint.CanSee(s.Principal, t.Definition, s.PublicView) && Risk.IsRead(t.Definition.Risk) != (outer == Read)) return Bad(outer == Read ? $"This tool changes data. Use {Change} for it, and ask the user first." : $"This tool only reads. Use {Read} for it.");
        return null;
    }
}
