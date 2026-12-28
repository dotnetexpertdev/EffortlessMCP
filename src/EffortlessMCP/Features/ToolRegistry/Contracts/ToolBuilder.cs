using System.Text.Json;
using System.Text.Json.Nodes;
using EffortlessMCP.Features.ApiSources.Contracts;
using EffortlessMCP.Shared;

namespace EffortlessMCP.Features.ToolRegistry.Contracts;

/// <summary>What people decided about one tool. Everything here wins over the document.</summary>
public sealed record ToolChoices(
    string ToolId, string Name, string Risk, string DestinationId, ToolAuth Auth,
    string? Title = null, string? Description = null, bool? Strict = null, string? Idempotency = null, string? IdempotencyHeader = null,
    IReadOnlyList<FixedValue>? Fixed = null, IReadOnlyList<string>? Scopes = null, IReadOnlyList<string>? Groups = null, bool Public = false,
    int TimeoutSeconds = 30, IReadOnlyList<string>? ErrorFields = null, string? PartialErrors = null, string? PartialSuccesses = null,
    IReadOnlyList<int>? NotProcessedStatuses = null, string? StatusCheckTool = null, IReadOnlyList<string>? DecimalStrings = null, PageMapping? Page = null);

/// <summary>Turns an operation and the choices made for it into a published tool. Pure data in, pure data out.</summary>
public static class ToolBuilder
{
    public const string DecimalPattern = "^-?(0|[1-9][0-9]*)(\\.[0-9]+)?$";

    public static ToolDefinition Build(Operation op, ToolChoices c, ToolSource source)
    {
        var defs = new JsonObject(); var props = new JsonObject(); var required = new List<string>(); var bindings = new List<ParamBinding>();
        var isFixed = (c.Fixed ?? []).Select(f => (f.In, Name: f.In == "header" ? f.Name.ToUpperInvariant() : f.Name)).ToHashSet();
        var body = op.Body; var split = body is not null && Split(body, op.Parameters);
        var taken = split ? BodyProperties(body!.Schema).Select(p => p.Name).ToHashSet(StringComparer.Ordinal) : body is null ? [] : new HashSet<string>(StringComparer.Ordinal) { "body" };
        foreach (var p in op.Parameters)
        {
            if (isFixed.Contains((p.In, p.In == "header" ? p.Name.ToUpperInvariant() : p.Name))) continue; // server-owned: never shown, never accepted
            var name = InputName(p.Name); if (!taken.Add(name)) { name = InputName($"{p.Name}_{p.In}"); for (var i = 2; !taken.Add(name); i++) name = InputName($"{p.Name}_{p.In}_{i}"); }
            var s = Hoist(p.Schema, defs);
            if (p.Description is not null && s is JsonObject o && !o.ContainsKey("$ref")) o["description"] = p.Description + (o["description"] is JsonValue v && v.GetValue<string>().StartsWith("Example:", StringComparison.Ordinal) ? $" {v.GetValue<string>()}" : "");
            else if (p.Description is not null) s = new JsonObject { ["description"] = p.Description, ["allOf"] = new JsonArray(s) };
            props[name] = s;
            if (p.Required) required.Add(name);
            bindings.Add(new($"/{SpecSet.Escape(name)}", p.In, p.Name, p.Style, p.Explode, p.AllowReserved, p.Required));
        }
        var map = new BodyMapping("none");
        if (body is not null && split)
        {
            var root = Root(body.Schema); var hoisted = (JsonObject)Hoist(JsonText.Element(root), defs, body.Schema);
            foreach (var (k, v) in ((JsonObject)hoisted["properties"]!).ToList()) { ((JsonObject)hoisted["properties"]!).Remove(k); props[k] = v; }
            if (body.Required) required.AddRange(((JsonArray?)hoisted["required"])?.Select(x => x!.GetValue<string>()) ?? []);
            map = new("merged", body.MediaType, [.. BodyProperties(body.Schema).Select(p => p.Name)], body.Required);
        }
        else if (body is not null)
        {
            props["body"] = Hoist(body.Schema, defs); if (body.Required) required.Add("body");
            map = new("body", body.MediaType, null, body.Required);
        }
        foreach (var f in c.DecimalStrings ?? []) DecimalString(props, f);
        var input = new JsonObject { ["type"] = "object", ["properties"] = props };
        if (required.Count > 0) input["required"] = new JsonArray([.. required.Select(r => (JsonNode)r)]);
        input["additionalProperties"] = false;
        if (defs.Count > 0) input["$defs"] = defs;
        var inputSchema = JsonText.Element<JsonNode>(input);
        if (inputSchema.GetRawText().Length > SchemaConverter.MaxSchemaBytes) throw new CodedException("CONTRACT_UNSUPPORTED", "The tool's inputs are larger than 256 KiB.");

        var documented = Output(op.Responses, c.Page is not null);
        var strict = c.Strict ?? !Risk.IsRead(c.Risk);
        var idempotency = c.Idempotency is null || c.Idempotency == Idempotency.Safe && !Risk.IsRead(c.Risk) ? Idempotency.No : c.Idempotency;
        return new(c.ToolId, c.Name, c.Title ?? op.Summary ?? c.Name, Paged(c.Description ?? Description(op), c.Page), c.Risk, inputSchema, strict ? documented : null,
            new(c.DestinationId, op.Method, op.Path, bindings, c.Fixed ?? [], map), c.Auth,
            new(strict && documented is not null, c.ErrorFields ?? [], c.PartialErrors, c.PartialSuccesses, c.NotProcessedStatuses, strict ? null : documented, [.. op.Responses.Where(r => r.Status.StartsWith('2') && r.MediaType is not null).Select(r => r.MediaType!).Distinct()], c.Page),
            idempotency, c.Scopes ?? [], c.Groups, c.Public, c.TimeoutSeconds, c.IdempotencyHeader, c.StatusCheckTool, source);
    }

    private const string PageNote = " If page.hasMore is true, call again with the values in page.next for more results.";
    private static string Paged(string text, PageMapping? page) => page is null ? text : (text.Length + PageNote.Length > 1024 ? text[..(1024 - PageNote.Length)] : text.TrimEnd()) + PageNote;
    public static string Description(Operation op)
    {
        var s = op.Summary; var d = op.Description;
        var text = s is null ? d : d is null || d.StartsWith(s, StringComparison.Ordinal) ? d ?? s : $"{s.TrimEnd('.')}. {d}";
        return UntrustedText.Clean(text ?? $"{op.Method} {op.Path}", 1024).Text;
    }

    /// <summary>AI services accept only simple argument names. The mapping keeps the real one.</summary>
    private static string InputName(string n)
    {
        var s = new string([.. n.Select(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-' ? c : '_')]).Trim('_');
        return s.Length == 0 ? "value" : s.Length > 64 ? s[..64] : s;
    }

    private static JsonElement Root(JsonElement schema) => schema.TryGetProperty("$ref", out var r) && schema.TryGetProperty("$defs", out var d) && d.TryGetProperty(r.GetString()!["#/$defs/".Length..], out var t) ? t : schema;
    private static JsonElement.ObjectEnumerator BodyProperties(JsonElement schema) => Root(schema).GetProperty("properties").EnumerateObject();

    /// <summary>True when the body's own properties can stand beside the parameters without changing what is accepted.</summary>
    private static bool Split(OperationBody body, IReadOnlyList<OperationParameter> parameters)
    {
        var root = Root(body.Schema);
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("type", out var t) || t.ValueKind != JsonValueKind.String || t.GetString() != "object" || !root.TryGetProperty("properties", out var props) || !props.EnumerateObject().Any()) return false;
        if (!root.TryGetProperty("additionalProperties", out var ap) || ap.ValueKind != JsonValueKind.False) return false;
        if (root.EnumerateObject().Any(p => p.Name is not ("type" or "properties" or "required" or "additionalProperties" or "title" or "description" or "$defs" or "deprecated" or "$comment"))) return false;
        if (!body.Required && root.TryGetProperty("required", out var _)) return false;
        if (root.TryGetProperty("required", out var req) && req.EnumerateArray().Any(r => !props.TryGetProperty(r.GetString()!, out var _))) return false;
        var names = props.EnumerateObject().Select(p => p.Name).ToList();
        return names.All(n => InputName(n) == n) && !names.Intersect(parameters.Select(p => InputName(p.Name))).Any();
    }

    /// <summary>Moves a schema's shared parts into one table. A part with the same name and other content gets a new name.</summary>
    private static JsonNode Hoist(JsonElement schema, JsonObject target, JsonElement? defsFrom = null)
    {
        var node = JsonNode.Parse(schema.GetRawText())!; if (node is not JsonObject o) return node;
        o.Remove("$defs");
        if (!(defsFrom ?? schema).TryGetProperty("$defs", out var defs)) return node;
        var renames = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var d in defs.EnumerateObject())
        {
            var name = d.Name;
            for (var i = 2; target.ContainsKey(name) && !Same(target[name]!, d.Value, defs); i++) name = $"{d.Name}__{i}";
            renames[d.Name] = name;
        }
        foreach (var d in defs.EnumerateObject()) { if (target.ContainsKey(renames[d.Name])) continue; var n = JsonNode.Parse(d.Value.GetRawText())!; Rename(n, renames); target[renames[d.Name]] = n; }
        Rename(node, renames);
        return node;
        // Equal text with only unrenamed references means equal meaning only if the parts it refers to are equal as well; a different neighbour gets its own name, which then changes this text.
        static bool Same(JsonNode a, JsonElement b, JsonElement _) => JsonNode.DeepEquals(a, JsonNode.Parse(b.GetRawText()));
    }

    private static void Rename(JsonNode n, Dictionary<string, string> renames)
    {
        if (n is JsonObject o)
        {
            if (o["$ref"] is JsonValue r && r.TryGetValue(out string? s) && s.StartsWith("#/$defs/", StringComparison.Ordinal) && renames.TryGetValue(s["#/$defs/".Length..], out var to)) o["$ref"] = $"#/$defs/{to}";
            foreach (var (_, v) in o.ToList()) if (v is not null) Rename(v, renames);
        }
        else if (n is JsonArray a) foreach (var x in a) if (x is not null) Rename(x, renames);
    }

    private static void DecimalString(JsonObject props, string pointer)
    {
        JsonNode? at = props; var parts = pointer.Split('/', StringSplitOptions.RemoveEmptyEntries);
        for (var i = 0; i < parts.Length; i++) at = i == 0 ? props[parts[0]] : (at as JsonObject)?["properties"]?[parts[i]];
        if (at is not JsonObject o || o["type"] is not JsonValue t || t.GetValue<string>() is not ("number" or "integer")) throw new CodedException("CATALOG_INVALID", $"'{pointer}' is not a number field, so it cannot be offered as decimal text.");
        foreach (var k in new[] { "minimum", "maximum", "exclusiveMinimum", "exclusiveMaximum", "multipleOf", "format", "default", "enum" }) o.Remove(k);
        o["type"] = "string"; o["pattern"] = DecimalPattern; o[SchemaConverter.WireKeyword] = "number";
        o["description"] = $"{o["description"]?.GetValue<string>()} Decimal number as text, for example \"10.10\".".Trim();
    }

    /// <summary>One schema for every documented success: an object with <c>status</c> and <c>data</c>.</summary>
    private static JsonElement? Output(IReadOnlyList<OperationResponse> responses, bool paged)
    {
        var ok = responses.Where(r => r.Status.StartsWith('2')).ToList();
        if (ok.Count == 0 || ok.Any(r => r.Kind == "json" && r.Schema is null)) return null;
        var defs = new JsonObject(); var forms = new List<JsonNode>();
        foreach (var r in ok)
        {
            var n = r.Kind switch { "json" => Hoist(r.Schema!.Value, defs), "text" => new JsonObject { ["type"] = "string" }, _ => new JsonObject { ["type"] = "null" } };
            if (!forms.Any(f => JsonNode.DeepEquals(f, n))) forms.Add(n);
        }
        var o = new JsonObject
        {
            ["type"] = "object",
            ["properties"] = new JsonObject { ["status"] = new JsonObject { ["type"] = "integer" }, ["data"] = forms.Count == 1 ? forms[0] : new JsonObject { ["anyOf"] = new JsonArray([.. forms]) } },
            ["required"] = new JsonArray("status", "data"),
        };
        if (paged) { o["properties"]!["page"] = McpRuntime.Contracts.Paging.Schema(); o["required"] = new JsonArray("status", "data", "page"); }
        if (defs.Count > 0) o["$defs"] = defs;
        return JsonText.Element<JsonNode>(o);
    }
}
