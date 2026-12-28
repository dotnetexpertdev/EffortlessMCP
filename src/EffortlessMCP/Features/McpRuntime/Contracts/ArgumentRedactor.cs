using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using EffortlessMCP.Features.ToolRegistry.Contracts;

namespace EffortlessMCP.Features.McpRuntime.Contracts;

/// <summary>
/// Prepares the inputs of a call for the short-lived record that an administrator may switch on outside production.
/// A value stays only when the tool describes its field and nothing about the name, the description or the value marks it as sensitive.
/// </summary>
public static partial class ArgumentRedactor
{
    public const string Removed = "[removed]", Unknown = "[removed: not described by the tool]";
    private const int MaxText = 200, MaxTotal = 16_000;
    private static readonly HashSet<string> Secrets = ["password", "passwd", "pwd", "passphrase", "secret", "token", "key", "apikey", "credential", "credentials", "authorization", "auth", "cookie", "session", "pin", "otp", "cvv", "cvc", "card", "cardnumber", "pan", "signature", "certificate"];

    public static string Clean(ToolDefinition tool, JsonElement args, IReadOnlyCollection<string> alsoHide)
    {
        var hide = alsoHide.Select(Naming.Snake).ToHashSet(StringComparer.Ordinal);
        var text = Walk(tool.InputSchema, tool.InputSchema, args, hide, 0)?.ToJsonString() ?? "null"; return text.Length > MaxTotal ? $"\"[not kept: {text.Length} characters]\"" : text;
    }

    private static JsonNode? Walk(JsonElement root, JsonElement schema, JsonElement v, HashSet<string> hide, int depth)
    {
        if (depth > 16 || Marked(root, schema, 0)) return Removed; schema = Resolve(root, schema);
        switch (v.ValueKind)
        {
            case JsonValueKind.Object:
                var o = new JsonObject(); foreach (var p in v.EnumerateObject().Take(200))
                    if (Find(root, schema, p.Name, 0) is not { } s) o[Known(p.Name)] = Unknown;
                    else o[p.Name] = Sensitive(p.Name, hide) ? Removed : Walk(root, s, p.Value, hide, depth + 1);
                return o;
            case JsonValueKind.Array:
                var items = schema.ValueKind == JsonValueKind.Object && schema.TryGetProperty("items", out var i) ? i : default; return new JsonArray([.. v.EnumerateArray().Take(50).Select(x => items.ValueKind == JsonValueKind.Undefined ? Unknown : Walk(root, items, x, hide, depth + 1))]);
            case JsonValueKind.String: var t = v.GetString()!; return Telling(t) ? Removed : t.Length > MaxText ? $"[text of {t.Length} characters]" : t;
            default: return JsonNode.Parse(v.GetRawText());
        }
    }

    /// <summary>The API says that the value is secret or personal: at this place, behind a reference, or in one of the schemas that it is made of.</summary>
    private static bool Marked(JsonElement root, JsonElement s, int depth)
    {
        if (Flag(s, "writeOnly")) return true; s = Resolve(root, s); if (s.ValueKind != JsonValueKind.Object) return false; if (depth > 8) return true;
        if (Flag(s, "writeOnly") || s.TryGetProperty("format", out var f) && f.ValueKind == JsonValueKind.String && f.GetString() is "password" or "email") return true;
        foreach (var k in new[] { "allOf", "oneOf", "anyOf" }) if (s.TryGetProperty(k, out var a) && a.ValueKind == JsonValueKind.Array) foreach (var x in a.EnumerateArray()) if (Marked(root, x, depth + 1)) return true;
        return false;
    }

    private static bool Sensitive(string name, HashSet<string> hide) { var s = Naming.Snake(name); var words = s.Split('_', StringSplitOptions.RemoveEmptyEntries); return hide.Contains(s) || words.Any(w => Secrets.Contains(w) || RiskRules.IsPersonal(w)) || Secrets.Contains(string.Concat(words)) || RiskRules.IsPersonal(string.Concat(words)); }
    private static bool Telling(string t) => Email().IsMatch(t) || t.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) || t.StartsWith("Basic ", StringComparison.OrdinalIgnoreCase) || LongToken().Matches(t).Any(m => m.Value.Any(char.IsAsciiDigit) && m.Value.Any(char.IsAsciiLetter) && !Guid.TryParse(m.Value, out _));
    /// <summary>A name chosen by the caller is caller data too.</summary>
    private static string Known(string name) => $"field of {name.Length} characters";
    private static bool Flag(JsonElement s, string name) => s.ValueKind == JsonValueKind.Object && s.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.True;

    private static JsonElement? Find(JsonElement root, JsonElement schema, string name, int depth)
    {
        schema = Resolve(root, schema); if (depth > 8 || schema.ValueKind != JsonValueKind.Object) return null;
        if (schema.TryGetProperty("properties", out var ps) && ps.ValueKind == JsonValueKind.Object && ps.TryGetProperty(name, out var p)) return p;
        foreach (var k in new[] { "allOf", "oneOf", "anyOf" }) if (schema.TryGetProperty(k, out var a) && a.ValueKind == JsonValueKind.Array) foreach (var x in a.EnumerateArray()) if (Find(root, x, name, depth + 1) is { } hit) return hit;
        return null;
    }
    private static JsonElement Resolve(JsonElement root, JsonElement s)
    {
        for (var i = 0; i < 16 && s.ValueKind == JsonValueKind.Object && s.TryGetProperty("$ref", out var r) && r.GetString() is { } at && at.StartsWith("#/", StringComparison.Ordinal) && Shared.JsonText.At(root, at[1..]) is { } to; i++) s = to;
        return s;
    }
    [GeneratedRegex(@"[^\s@]+@[^\s@]+\.[^\s@]+", RegexOptions.NonBacktracking)] private static partial Regex Email();
    [GeneratedRegex(@"[A-Za-z0-9_\-+/=.]{20,}", RegexOptions.NonBacktracking)] private static partial Regex LongToken();
}
