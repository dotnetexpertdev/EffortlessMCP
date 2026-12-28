using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using EffortlessMCP.Shared;

namespace EffortlessMCP.Features.ApiSources.Contracts;

/// <summary>
/// Copies OpenAPI schemas into self-contained JSON Schema 2020-12. It works on the document's own JSON, so nothing is lost in a library's model.
/// Requests are closed (unknown properties are refused); responses stay open.
/// </summary>
public sealed partial class SchemaConverter(SpecSet set, bool v31, bool request, List<Finding> findings, string operation)
{
    /// <summary>Marks a value that callers may send as digits in a string and the backend receives as a number.</summary>
    public const string WireKeyword = "x-effortlessmcp-wire";
    public const int MaxSchemaBytes = 256 * 1024;

    private readonly JsonObject _defs = [];
    private readonly Dictionary<(string, string, bool), string> _names = [];
    private readonly Queue<(string Name, SpecNode Node, bool Open)> _work = new();

    private static readonly HashSet<string> Descriptive = ["title", "description", "default", "deprecated", "$comment", "contentEncoding", "contentMediaType"];
    // Every shared part gets its own name and references by anchor are refused, so $anchor says nothing in the result. Repeating it could make two anchors with one name.
    private static readonly HashSet<string> Dropped = ["$anchor", "discriminator", "xml", "externalDocs", "example", "examples", "readOnly", "writeOnly", "nullable", "$defs", "definitions", "contentSchema"];
    private static readonly HashSet<string> Plain = ["multipleOf", "maximum", "minimum", "maxLength", "minLength", "maxItems", "minItems", "uniqueItems", "maxProperties", "minProperties", "enum", "format"];
    private static readonly HashSet<string> Plain31 = ["exclusiveMaximum", "exclusiveMinimum", "const", "minContains", "maxContains", "dependentRequired"];
    private static readonly HashSet<string> One31 = ["contains", "propertyNames", "unevaluatedItems", "unevaluatedProperties", "if", "then", "else"];

    public JsonElement Convert(SpecNode schema)
    {
        var root = Node(schema, open: !request);
        while (_work.TryDequeue(out var w)) _defs[w.Name] = Node(w.Node, w.Open);
        if (root is not JsonObject o) root = o = root.GetValue<bool>() ? [] : new JsonObject { ["not"] = new JsonObject() };
        if (_defs.Count > 0)
        {
            var sorted = new JsonObject();
            foreach (var (k, v) in _defs.OrderBy(d => d.Key, StringComparer.Ordinal).ToList()) { _defs.Remove(k); sorted[k] = v; }
            o["$defs"] = sorted;
        }
        var e = JsonSerializer.SerializeToElement(root, JsonText.Web);
        if (e.GetRawText().Length > MaxSchemaBytes) throw new CodedException("CONTRACT_UNSUPPORTED", "The schema is larger than 256 KiB.", "Use a smaller contract for this operation.");
        _defs.Clear(); _names.Clear();
        return e;
    }

    private static CodedException Unsupported(SpecNode n, string what) => new("CONTRACT_UNSUPPORTED", $"{what} at {n.Where} cannot be converted without changing its meaning.", "Change the document, or leave this operation out.");

    private string Def(SpecNode target, bool open)
    {
        if (_names.TryGetValue((target.Document, target.Pointer, open), out var name)) return name;
        var last = target.Pointer.Length == 0 ? "root" : target.Pointer[(target.Pointer.LastIndexOf('/') + 1)..];
        var stem = Unsafe().Replace(last, "_") + (open && request ? "_part" : "");
        name = stem; for (var i = 2; _names.ContainsValue(name); i++) name = $"{stem}_{i}";
        _names[(target.Document, target.Pointer, open)] = name;
        _work.Enqueue((name, target, open));
        if (_names.Count > 1000) throw new CodedException("CONTRACT_UNSUPPORTED", "The schema uses more than 1,000 shared parts.");
        return name;
    }

    /// <param name="open">True inside a composition, where the outer schema decides about unknown properties.</param>
    private JsonNode Node(SpecNode n, bool open)
    {
        if (v31 && n.Value.ValueKind is JsonValueKind.True or JsonValueKind.False) return JsonValue.Create(n.Value.GetBoolean());
        if (n.Value.ValueKind != JsonValueKind.Object) throw Unsupported(n, "A schema that is not an object");
        var result = new JsonObject(); var composed = false;
        var refTarget = n.Text("$ref") is { } r ? set.Target(n, r) : (SpecNode?)null;
        if (refTarget is { } t)
        {
            set.Follow(t); // refuses blocked targets and loops made only of references
            // In 3.0 everything beside a reference is ignored. In 3.1 it applies as well.
            var siblings = v31 && n.Value.EnumerateObject().Any(p => p.Name is not ("$ref" or "description" or "title" or "default" or "deprecated" or "examples" or "readOnly" or "writeOnly") && !p.Name.StartsWith("x-", StringComparison.Ordinal));
            composed = siblings;
            result["$ref"] = $"#/$defs/{Def(t, open || siblings)}";
            if (!v31) return result;
        }
        foreach (var (key, v) in n.Members())
        {
            if (key == "$ref" || key.StartsWith("x-", StringComparison.Ordinal) || Dropped.Contains(key)) continue;
            switch (key)
            {
                case "$schema":
                    if (v.Value.ValueKind != JsonValueKind.String || v.Value.GetString()!.TrimEnd('#') != "https://json-schema.org/draft/2020-12/schema") throw Unsupported(v, "Another schema dialect");
                    break;
                case "title" or "description":
                    if (v.Value.ValueKind == JsonValueKind.String) result[key] = UntrustedText.Clean(v.Value.GetString()!, 1024).Text; break;
                case "type": result["type"] = Type(n, v); break;
                case "pattern":
                    if (v.Value.ValueKind != JsonValueKind.String) throw Unsupported(v, "A pattern");
                    if (SafeRegex.TryCompile(v.Value.GetString()!) is null) throw new CodedException("CONTRACT_UNSUPPORTED", $"The text pattern at {v.Where} uses features that cannot be checked safely.", "Simplify the pattern.");
                    result[key] = v.Value.GetString(); break;
                case "exclusiveMinimum" or "exclusiveMaximum" when !v31:
                    if (v.Value.ValueKind == JsonValueKind.True && n.Get(key == "exclusiveMinimum" ? "minimum" : "maximum") is { } bound) result[key] = Copy(bound.Value);
                    else if (v.Value.ValueKind is not (JsonValueKind.True or JsonValueKind.False)) throw Unsupported(v, $"The keyword '{key}'"); break;
                case "minimum" when !v31 && n.Flag("exclusiveMinimum"): break;
                case "maximum" when !v31 && n.Flag("exclusiveMaximum"): break;
                case "required": if (v.Value.ValueKind == JsonValueKind.Array) Required(n, v, result); break;
                case "properties": Properties(v, result); break;
                case "additionalProperties":
                    result[key] = v.Value.ValueKind is JsonValueKind.True or JsonValueKind.False ? JsonValue.Create(v.Value.GetBoolean()) : Node(v, open: !request);
                    if (request && v.Value.ValueKind != JsonValueKind.False) Warn(v, "additional-properties", "The API accepts properties that are not listed. They will be passed on.");
                    break;
                case "items":
                    if (v.Value.ValueKind == JsonValueKind.Array) throw Unsupported(v, "A list of item schemas");
                    result[key] = Node(v, open: !request); break;
                case "allOf" or "anyOf" or "oneOf":
                    composed = true; result[key] = List(v, open: true); break;
                case "not": result[key] = Node(v, open: true); break;
                case "prefixItems" when v31: result[key] = List(v, open: !request); break;
                case "patternProperties" when v31:
                    var pp = new JsonObject();
                    foreach (var (k, c) in v.Members()) { if (SafeRegex.TryCompile(k) is null) throw Unsupported(c, "A property pattern"); pp[k] = Node(c, open: !request); }
                    result[key] = pp; break;
                case "dependentSchemas" when v31:
                    composed = true; var ds = new JsonObject(); foreach (var (k, c) in v.Members()) ds[k] = Node(c, open: true); result[key] = ds; break;
                default:
                    if (Descriptive.Contains(key) || Plain.Contains(key) || (v31 && Plain31.Contains(key))) result[key] = Copy(v.Value) is var copy && SchemaValidator.Sound(key, copy) ? copy : throw Unsupported(v, $"The value of '{key}'");
                    else if (v31 && One31.Contains(key)) { if (key is "if" or "then" or "else") composed = true; result[key] = Node(v, open: key is "if" or "then" or "else" || !request); }
                    else throw Unsupported(v, $"The keyword '{key}'");
                    break;
            }
        }
        if (!v31 && n.Flag("nullable")) Nullable(n, result);
        Int64(result);
        if (request) Hint(result);
        if (request && !open) Close(n, result, composed);
        return result;
    }

    private JsonArray List(SpecNode v, bool open)
    {
        if (v.Value.ValueKind != JsonValueKind.Array || v.Value.GetArrayLength() == 0) throw Unsupported(v, "An empty or malformed list of schemas");
        var a = new JsonArray(); foreach (var x in v.Items()) a.Add(Node(x, open)); return a;
    }

    private static JsonNode? Copy(JsonElement e) => JsonNode.Parse(e.GetRawText());

    private JsonNode Type(SpecNode schema, SpecNode v)
    {
        if (v.Value.ValueKind == JsonValueKind.String && v.Value.GetString() is "string" or "number" or "integer" or "boolean" or "object" or "array" || (v31 && v.Value.ValueKind is JsonValueKind.String && v.Value.GetString() == "null")) return Copy(v.Value)!;
        if (v31 && v.Value.ValueKind == JsonValueKind.Array) return Copy(v.Value)!;
        throw Unsupported(schema, $"The type '{v.Value.GetRawText()}'");
    }

    private void Nullable(SpecNode n, JsonObject result)
    {
        if (result["type"] is not JsonValue t) return; // without a type in the same object, nullable has no effect
        result["type"] = new JsonArray(t.GetValue<string>(), "null");
        if (result["enum"] is JsonArray e && !e.Any(x => x is null)) Warn(n, "nullable-enum", "The value is marked nullable, but its list of allowed values does not contain null, so null is refused.");
    }

    /// <summary>Drops properties that do not travel in this direction, and stops requiring them.</summary>
    private bool WrongDirection(SpecNode property)
    {
        var flag = request ? "readOnly" : "writeOnly";
        if (property.Flag(flag)) return true;
        return property.Text("$ref") is not null && set.Follow(property).Flag(flag);
    }

    private void Properties(SpecNode v, JsonObject result)
    {
        var props = new JsonObject();
        foreach (var (k, p) in v.Members()) if (!WrongDirection(p)) { props[k] = Node(p, open: !request); if (request && (p.Flag("writeOnly") || p.Text("$ref") is not null && set.Follow(p).Flag("writeOnly")) && props[k] is JsonObject o) o["writeOnly"] = true; } // often a secret, so it must stay recognisable
        result["properties"] = props;
    }

    private void Required(SpecNode schema, SpecNode v, JsonObject result)
    {
        var props = schema.Get("properties");
        var kept = v.Items().Where(x => x.Value.ValueKind == JsonValueKind.String && !(props?.Get(x.Value.GetString()!) is { } p && WrongDirection(p))).Select(x => x.Value.GetString()!).Distinct(StringComparer.Ordinal).ToList();
        if (kept.Count > 0) result["required"] = new JsonArray([.. kept.Select(k => (JsonNode)k)]);
    }

    private void Close(SpecNode n, JsonObject result, bool composed)
    {
        if (result.ContainsKey("additionalProperties") || result.ContainsKey("unevaluatedProperties")) return;
        if (composed) { result["unevaluatedProperties"] = false; return; }
        if (result.ContainsKey("properties")) { result["additionalProperties"] = false; return; }
        if (result["type"] is JsonValue t && t.GetValue<string>() == "object" && !result.ContainsKey("patternProperties")) Warn(n, "free-form-object", "The API describes this value only as an object, so any properties are passed on.");
    }

    /// <summary>JavaScript clients cannot hold every 64-bit number, so digits in a string are accepted, and returned when the number is too large.</summary>
    private void Int64(JsonObject s)
    {
        if (s["format"] is not JsonValue f || !f.TryGetValue(out string? fmt) || fmt != "int64")
        {
            // A response integer without a stated small size may still be too large for JavaScript clients.
            if (request || s["type"] is null || s["format"] is JsonValue g && g.TryGetValue(out string? gf) && gf == "int32" || s["maximum"] is JsonValue m && m.TryGetValue(out double max) && max <= 9007199254740991) return;
        }
        var types = s["type"] switch { JsonValue v => [v.GetValue<string>()], JsonArray a => a.Select(x => x!.GetValue<string>()).ToArray(), _ => Array.Empty<string>() };
        if (!types.Contains("integer") || types.Contains("string") || s.ContainsKey("enum") || s.ContainsKey("const")) return;
        s["type"] = new JsonArray([.. types.Append("string").Select(x => (JsonNode)x)]);
        s["pattern"] = "^-?(0|[1-9][0-9]{0,18})$";
        s[WireKeyword] = "number";
    }

    private static void Hint(JsonObject s)
    {
        var example = s["format"] is JsonValue f && f.TryGetValue(out string? fmt) ? fmt switch { "date" => "2026-03-31", "date-time" => "2026-03-31T09:00:00+05:30", _ => null } : null;
        if (example is null) return;
        var text = s["description"]?.GetValue<string>();
        s["description"] = string.IsNullOrEmpty(text) ? $"Example: {example}" : $"{text} (example: {example})";
    }

    private void Warn(SpecNode n, string rule, string message)
    {
        if (!findings.Any(f => f.Rule == rule && f.Pointer == n.Where)) findings.Add(new("warning", "CONTRACT_UNSUPPORTED", rule, message, n.Where, null, operation));
    }

    [GeneratedRegex("[^A-Za-z0-9_.-]")] private static partial Regex Unsafe();
}
