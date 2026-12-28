using System.Text.Json;
using System.Text.RegularExpressions;
using EffortlessMCP.Shared;

namespace EffortlessMCP.Features.ApiSources.Contracts;

/// <summary>Turns loaded documents into the canonical operation model and a report that accounts for every operation. Same input, same output.</summary>
public static partial class Importer
{
    public const int ModelVersion = 1, RulesVersion = 3;
    private static readonly string[] Methods = ["get", "put", "post", "delete", "options", "head", "patch", "trace"];
    private const string Unsupported = "CONTRACT_UNSUPPORTED";

    /// <param name="log">Receives internal failures with their correlation ID.</param>
    /// <param name="fault">Test hook, called with each operation key.</param>
    public static ImportReport Build(SpecSet set, Action<string, Exception>? log = null, Action<string>? fault = null, CancellationToken ct = default)
    {
        var root = set.Root;
        if (root.Value.ValueKind != JsonValueKind.Object) throw new CodedException("SPEC_PARSE_FAILED", "The document is not an object.");
        var version = Version(root); var v31 = version.StartsWith("3.1.", StringComparison.Ordinal);
        List<Finding> doc = [];
        var paths = root.Get("paths");
        var badDialect = v31 && root.Get("jsonSchemaDialect") is { } dialect && !(dialect.Value.ValueKind == JsonValueKind.String && KnownDialect(dialect.Value.GetString()!)) ? dialect : (SpecNode?)null;
        if (root.Get("webhooks") is { } hooks && hooks.Members().Any()) doc.Add(new("warning", Unsupported, "webhooks", "The document describes webhooks. They are calls from the API to you and cannot become tools.", hooks.Where));
        var schemes = Schemes(set, root, doc);

        var ops = new List<(string Method, string Path, SpecNode Item, SpecNode Op)>(); var broken = new List<ImportedOperation>();
        foreach (var (path, raw) in paths?.Members() ?? [])
        {
            if (!path.StartsWith('/')) { if (!path.StartsWith("x-", StringComparison.Ordinal)) doc.Add(new("warning", "SPEC_PARSE_FAILED", "path-invalid", $"The path '{Short(path)}' does not start with '/'. It is ignored.", raw.Where)); continue; }
            SpecNode item;
            try { item = set.Follow(raw); }
            catch (CodedException e) { broken.Add(Excluded("ANY", path, [new("excluded", e.Code, "path-reference", e.Message, raw.Where, e.Next, $"ANY {path}")])); continue; }
            foreach (var m in Methods) if (item.Get(m) is { } op) ops.Add((m.ToUpperInvariant(), path, item, op));
        }
        if (ops.Count + broken.Count == 0) throw new CodedException("SPEC_PARSE_FAILED", "The document has no usable path, so there is nothing to turn into tools.");
        if (ops.Count > SpecLimits.MaxOperations) throw new CodedException("SPEC_TOO_LARGE", $"The document has {ops.Count} operations. The limit is {SpecLimits.MaxOperations}.", "Split the API into several sources.");

        var ids = ops.Select(o => (Key: $"{o.Method} {o.Path}", Id: o.Op.Text("operationId"))).Where(o => o.Id is not null).GroupBy(o => o.Id!, StringComparer.Ordinal).Where(g => g.Count() > 1).ToDictionary(g => g.Key, g => g.Select(x => x.Key).ToList(), StringComparer.Ordinal);
        var results = new List<ImportedOperation>(broken); var converted = 0L;
        foreach (var (method, path, item, op) in ops)
        {
            ct.ThrowIfCancellationRequested();
            var key = $"{method} {path}"; List<Finding> found = [];
            // Each operation carries its own copy of the shared parts, so a small document can grow a thousandfold.
            if (converted > SpecLimits.MaxConverted) { results.Add(Excluded(method, path, [new("excluded", Unsupported, "document-expands", "The document's shared schemas are repeated so often that this operation no longer fits in the limit for one source.", op.Where, "Split the API into several sources.", key)])); continue; }
            try
            {
                fault?.Invoke(key);
                if (badDialect is { } d) found.Add(new("excluded", Unsupported, "schema-dialect", "The document uses a schema dialect that is not supported.", d.Where, "Use JSON Schema 2020-12.", key));
                var one = One(set, v31, key, method, path, item, op, schemes, ids, found); results.Add(one);
                if (one.Operation is { } made) converted += made.Parameters.Sum(p => (long)p.Schema.GetRawText().Length) + (made.Body?.Schema.GetRawText().Length ?? 0) + made.Responses.Sum(r => (long)(r.Schema?.GetRawText().Length ?? 0));
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                var reference = Ids.New("err"); log?.Invoke(reference, e);
                results.Add(Excluded(method, path, [.. found, new("excluded", Unsupported, "internal-error", $"This operation could not be read because of an error in EffortlessMCP. Reference: {reference}.", op.Where, "Report the reference to support.", key)]));
            }
        }

        var total = doc.Count + results.Sum(r => r.Findings.Count);
        if (total > SpecLimits.MaxFindings)
        {
            // Reasons for exclusion are kept before warnings.
            var room = SpecLimits.MaxFindings;
            doc = [.. doc.Take(room)]; room -= doc.Count;
            var keep = results.SelectMany(r => r.Findings).OrderBy(f => f.Severity == "excluded" ? 0 : 1).Take(room).ToHashSet(ReferenceEqualityComparer.Instance);
            results = [.. results.Select(r => r with { Findings = [.. r.Findings.Where(keep.Contains)] })];
        }
        return new(ModelVersion, RulesVersion, version, Clean(root.Get("info")?.Text("title"), 200), set.CanonicalHash(), Servers(set, root, "document"), [.. schemes.Values], doc, results, total);
    }

    private static string Version(SpecNode root)
    {
        if (root.Get("openapi") is { } v)
        {
            var s = v.Value.ValueKind == JsonValueKind.String ? v.Value.GetString()! : v.Value.GetRawText();
            return VersionPattern().IsMatch(s) ? s : throw Bad($"OpenAPI {Short(s)}");
        }
        if (root.Get("swagger") is { } sw) throw Bad($"Swagger {Short(sw.Value.ToString())}");
        throw new CodedException("SPEC_PARSE_FAILED", "The document has no 'openapi' field, so its version is unknown.", "Add 'openapi: 3.0.3' or 'openapi: 3.1.0' if the document follows that version.");
        static CodedException Bad(string found) => new("SPEC_VERSION_UNSUPPORTED", $"The document is {found}. Accepted versions are OpenAPI 3.0.x and 3.1.x.", "Export the document as OpenAPI 3.0 or 3.1.");
    }

    private static bool KnownDialect(string s) => s is "https://json-schema.org/draft/2020-12/schema" || s.StartsWith("https://spec.openapis.org/oas/3.1/dialect/", StringComparison.Ordinal);
    private static ImportedOperation Excluded(string method, string path, IReadOnlyList<Finding> f) => new($"{method} {path}", method, path, "excluded", null, f);

    private static ImportedOperation One(SpecSet set, bool v31, string key, string method, string path, SpecNode item, SpecNode op, Dictionary<string, SecurityScheme> schemes, Dictionary<string, List<string>> duplicateIds, List<Finding> f)
    {
        void Out(string rule, string message, SpecNode at, string? next = null, string code = Unsupported) => f.Add(new("excluded", code, rule, message, at.Where, next, key));
        void Warn(string rule, string message, SpecNode at, string? next = null) => f.Add(new("warning", Unsupported, rule, message, at.Where, next, key));

        if (op.Value.ValueKind != JsonValueKind.Object) { Out("operation-malformed", "The operation is not an object.", op, null, "SPEC_PARSE_FAILED"); return Excluded(method, path, f); }
        if (method is "TRACE" or "OPTIONS" or "HEAD") Out("method-unsupported", $"{method} operations do not return data that a tool can use.", op);

        var id = op.Text("operationId");
        if (id is null) Warn("operation-id-missing", "There is no operationId. The tool name comes from the method and path.", op);
        else if (duplicateIds.TryGetValue(id, out var same)) Warn("operation-id-duplicate", $"The operationId '{Short(id)}' is also used by {string.Join(", ", same.Where(s => s != key).Take(5))}.", op);
        if (op.Flag("deprecated")) Warn("deprecated", "The API marks this operation as deprecated.", op);
        if (op.Get("callbacks") is { } cb && cb.Members().Any())
        {
            if (op.Get("responses")?.Members().Where(r => r.Key.StartsWith('2')).All(r => r.Key == "202") == true) Out("callback-required", "The operation finishes later through a call back to you, which a tool cannot receive.", cb);
            else Warn("callback-ignored", "The operation can also call back to you. That part is not available to tools.", cb);
        }

        var security = Security(set.Root, op, schemes, Out);
        var parameters = Parameters(set, v31, key, path, item, op, schemes, security, f, Out, Warn);
        var body = Body(set, v31, key, op, f, Out, Warn);
        var responses = Responses(set, v31, key, op, f, Out, Warn);
        var servers = op.Get("servers") ?? item.Get("servers");
        var urls = servers is { } s0 && s0.Items().Any() ? s0.Items().Select(s => s.Text("url") ?? "/").ToList() : null;
        if (urls is not null && urls.All(u => u.StartsWith("ws:", StringComparison.Ordinal) || u.StartsWith("wss:", StringComparison.Ordinal))) Out("websocket", "The operation uses a WebSocket connection.", servers!.Value);

        if (f.Any(x => x.Severity == "excluded")) return Excluded(method, path, f);
        var summary = Clean(op.Text("summary"), 300); var description = Clean(op.Text("description"), 4000);
        var tags = op.Get("tags")?.Items().Where(t => t.Value.ValueKind == JsonValueKind.String).Select(t => Clean(t.Value.GetString(), 100)!).ToList() ?? [];
        var deprecated = op.Flag("deprecated");
        var prints = new Fingerprints(
            JsonText.CanonicalHash(new { method, path, urls }),
            JsonText.CanonicalHash(new { security = security?.Select(r => r.Schemes.ToDictionary(x => x.Key, x => new { schemes.GetValueOrDefault(x.Key)?.Type, schemes.GetValueOrDefault(x.Key)?.Scheme, schemes.GetValueOrDefault(x.Key)?.In, schemes.GetValueOrDefault(x.Key)?.ParameterName, schemes.GetValueOrDefault(x.Key)?.Detail, Scopes = x.Value.Order(StringComparer.Ordinal) })) }),
            JsonText.CanonicalHash(new { p = parameters.OrderBy(x => x.In + x.Name, StringComparer.Ordinal).Select(x => new { x.Name, x.In, x.Required, x.Style, x.Explode, x.AllowReserved, Schema = ContractOnly(x.Schema) }), b = body is null ? null : new { body.Required, body.MediaType, Schema = ContractOnly(body.Schema) } }),
            JsonText.CanonicalHash(responses.OrderBy(r => r.Status, StringComparer.Ordinal).Select(r => new { r.Status, r.Kind, r.MediaType, Schema = r.Schema is { } sc ? ContractOnly(sc) : (JsonElement?)null })),
            JsonText.CanonicalHash(new { id, summary, description, deprecated, tags = tags.Order(StringComparer.Ordinal), p = parameters.OrderBy(x => x.In + x.Name, StringComparer.Ordinal).Select(x => new { x.Description, x.Schema }), b = body?.Schema, r = responses.OrderBy(r => r.Status, StringComparer.Ordinal).Select(r => r.Schema) }));
        var operation = new Operation(key, method, path, op.Where, id, summary, description, tags, deprecated, parameters, body, responses, security, urls, prints);
        return new(key, method, path, f.Count == 0 ? "supported" : "warned", operation, f);
    }

    /// <summary>The schema without descriptive text, with lists sorted where order has no meaning. Two contracts that accept the same values compare as equal.</summary>
    public static JsonElement ContractOnly(JsonElement e)
    {
        return JsonSerializer.SerializeToElement(Walk(e, schema: true), JsonText.Web);
        static object? Walk(JsonElement e, bool schema) => e.ValueKind switch
        {
            JsonValueKind.Object => e.EnumerateObject().Where(p => !schema || p.Name is not ("title" or "description" or "$comment" or "deprecated"))
                .ToDictionary(p => p.Name, p => !schema ? Walk(p.Value, true) : p.Name is "properties" or "$defs" or "patternProperties" or "dependentSchemas" ? Walk(p.Value, false)
                    : p.Name is "required" or "enum" && p.Value.ValueKind == JsonValueKind.Array ? p.Value.EnumerateArray().OrderBy(x => x.GetRawText(), StringComparer.Ordinal).ToList()
                    : p.Name is "default" or "const" ? p.Value : Walk(p.Value, true)),
            JsonValueKind.Array => e.EnumerateArray().Select(x => Walk(x, true)).ToList(),
            _ => e,
        };
    }

    private delegate void Report(string rule, string message, SpecNode at, string? next = null, string code = Unsupported);
    private delegate void Note(string rule, string message, SpecNode at, string? next = null);

    private static readonly HashSet<string> OwnedHeaders = new(StringComparer.OrdinalIgnoreCase) { "Accept", "Content-Type", "Authorization", "Cookie", "Host", "Content-Length", "Transfer-Encoding", "Connection", "Forwarded", "Upgrade", "TE", "Trailer", "Expect", "Keep-Alive", "X-Correlation-ID", "Idempotency-Key", "Accept-Encoding", "Content-Encoding", "X-HTTP-Method-Override", "X-HTTP-Method", "X-Method-Override" };
    /// <summary>Headers that only EffortlessMCP may set. A document or a caller can never supply them.</summary>
    public static bool IsOwnedHeader(string name) => OwnedHeaders.Contains(name) || name.StartsWith("X-EffortlessMCP-", StringComparison.OrdinalIgnoreCase) || name.StartsWith("Proxy-", StringComparison.OrdinalIgnoreCase) || name.StartsWith("X-Forwarded-", StringComparison.OrdinalIgnoreCase);

    private static List<OperationParameter> Parameters(SpecSet set, bool v31, string key, string path, SpecNode item, SpecNode op, Dictionary<string, SecurityScheme> schemes, IReadOnlyList<SecurityRequirement>? security, List<Finding> f, Report Out, Note Warn)
    {
        var merged = new List<(string Name, string In, SpecNode Node)>();
        foreach (var source in new[] { item.Get("parameters"), op.Get("parameters") })
            foreach (var raw in source?.Items() ?? [])
            {
                SpecNode p;
                try { p = set.Follow(raw); } catch (CodedException e) { Out("parameter-reference", e.Message, raw, e.Next, e.Code); continue; }
                if (p.Text("name") is not { Length: > 0 } name || p.Text("in") is not ("path" or "query" or "header" or "cookie")) { Out("parameter-malformed", "A parameter has no valid name or location.", raw, null, "SPEC_PARSE_FAILED"); continue; }
                var at = p.Text("in")!; var cmp = at == "header" ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
                var i = merged.FindIndex(m => m.In == at && string.Equals(m.Name, name, cmp));
                if (i >= 0) merged[i] = (name, at, p); else merged.Add((name, at, p));
            }
        var owned = (security ?? []).SelectMany(r => r.Schemes.Keys).Select(k => schemes.GetValueOrDefault(k)).Where(s => s?.Type == "apiKey").Select(s => (s!.In, s.ParameterName)).ToHashSet();
        List<OperationParameter> result = [];
        foreach (var (name, at, p) in merged)
        {
            if (at == "header" && IsOwnedHeader(name)) { Warn("header-owned", $"The header '{Short(name)}' is set by EffortlessMCP, so it is not a tool input.", p); continue; }
            if (owned.Contains((at, name))) { Warn("parameter-credential", $"'{Short(name)}' carries the credential, so it is not a tool input.", p); continue; }
            if (at == "header" && !HeaderName().IsMatch(name)) { Out("parameter-malformed", "A header name contains characters that are not allowed.", p, null, "SPEC_PARSE_FAILED"); continue; }
            if (p.Get("schema") is not { } schema)
            {
                Out("parameter-content", $"The parameter '{Short(name)}' has no schema that can be sent as plain text.", p, "Describe the parameter with 'schema'."); continue;
            }
            var style = p.Text("style") ?? (at is "query" or "cookie" ? "form" : "simple");
            var explode = p.Get("explode") is { } ex ? ex.Value.ValueKind == JsonValueKind.True : style == "form";
            var allowed = at switch { "path" => style is "simple" or "label" or "matrix", "query" => style is "form" or "spaceDelimited" or "pipeDelimited" or "deepObject", "header" => style == "simple", _ => style == "form" };
            if (!allowed) { Out("parameter-style", $"The style '{Short(style)}' is not defined for a {at} parameter.", p); continue; }
            JsonElement converted;
            try { converted = new SchemaConverter(set, v31, true, f, key).Convert(schema); } catch (CodedException e) { Out("schema-unsupported", e.Message, schema, e.Next, e.Code); continue; }
            if (Undefined(at, style, explode, Shape(converted)) is { } why) { Out("parameter-style", $"The parameter '{Short(name)}' {why}, and OpenAPI does not define how to send that.", p); continue; }
            if (at == "path" && !path.Contains($"{{{name}}}", StringComparison.Ordinal)) { Out("path-parameter-mismatch", $"The path does not contain '{{{Short(name)}}}'.", p, null, "SPEC_PARSE_FAILED"); continue; }
            CheckExample(converted, p, Warn);
            result.Add(new(name, at, at == "path" || p.Flag("required"), style, explode, p.Flag("allowReserved"), Clean(p.Text("description"), 1024), converted));
        }
        foreach (Match m in Template().Matches(path)) if (!merged.Any(x => x.In == "path" && x.Name == m.Groups[1].Value)) Out("path-parameter-mismatch", $"The path uses '{{{Short(m.Groups[1].Value)}}}', but no such parameter is described.", op, null, "SPEC_PARSE_FAILED");
        return result;
    }

    private static string? Undefined(string at, string style, bool explode, string shape)
    {
        if (shape == "nested") return "holds lists or objects inside another list or object";
        if (style is "spaceDelimited" or "pipeDelimited" && (explode || shape is not ("array" or "any"))) return $"uses {style} with {(explode ? "explode" : "a value that is not a list")}";
        if (style == "deepObject" && shape is not ("object" or "any")) return "uses deepObject with a value that is not an object";
        if (at == "cookie" && explode && (shape is "array" or "object")) return "is a cookie that holds a list or object";
        return null;
    }

    /// <summary><c>primitive</c>, <c>array</c>, <c>object</c>, <c>nested</c> or <c>any</c>. "any" is checked again when a value is sent.</summary>
    internal static string Shape(JsonElement schema)
    {
        return Of(schema, 0);
        string Of(JsonElement s, int depth)
        {
            if (depth > 8 || s.ValueKind != JsonValueKind.Object) return "any";
            if (s.TryGetProperty("$ref", out var r)) return schema.TryGetProperty("$defs", out var d) && d.TryGetProperty(r.GetString()!["#/$defs/".Length..], out var t) ? Of(t, depth + 1) : "any";
            var types = s.TryGetProperty("type", out var ty) ? ty.ValueKind == JsonValueKind.Array ? ty.EnumerateArray().Select(x => x.GetString()).Where(x => x != "null").ToArray() : [ty.GetString()] : [];
            if (types.Length == 0 && s.TryGetProperty("properties", out var _)) types = ["object"];
            if (types.Contains("array")) return s.TryGetProperty("items", out var i) && Of(i, depth + 1) is "array" or "object" or "nested" ? "nested" : "array";
            if (types.Contains("object")) return s.TryGetProperty("properties", out var p) && p.EnumerateObject().Any(x => Of(x.Value, depth + 1) is "array" or "object" or "nested") ? "nested" : "object";
            return types.Length > 0 ? "primitive" : "any";
        }
    }

    public static string? TopType(JsonElement schema)
    {
        var s = Resolve(schema, schema) ?? schema;
        return !s.TryGetProperty("type", out var t) ? null : t.ValueKind == JsonValueKind.String ? t.GetString() : t.EnumerateArray().Select(x => x.GetString()).FirstOrDefault(x => x != "null");
    }

    private static JsonElement? Resolve(JsonElement root, JsonElement s) => s.TryGetProperty("$ref", out var r) && root.TryGetProperty("$defs", out var d) && d.TryGetProperty(r.GetString()!["#/$defs/".Length..], out var t) ? t : null;

    /// <summary>The fields of an object, also when the schema only points to it.</summary>
    public static IReadOnlyList<JsonProperty> Fields(JsonElement schema)
    {
        var s = schema; for (var i = 0; i < 16 && s.ValueKind == JsonValueKind.Object; i++) { if (Resolve(schema, s) is { } next) s = next; else break; }
        return s.ValueKind == JsonValueKind.Object && s.TryGetProperty("properties", out var p) && p.ValueKind == JsonValueKind.Object ? [.. p.EnumerateObject()] : [];
    }

    /// <summary>Names of every property the schema mentions, at any depth.</summary>
    public static IEnumerable<string> PropertyNames(JsonElement s)
    {
        if (s.ValueKind == JsonValueKind.Array) { foreach (var x in s.EnumerateArray()) foreach (var n in PropertyNames(x)) yield return n; yield break; }
        if (s.ValueKind != JsonValueKind.Object) yield break;
        foreach (var p in s.EnumerateObject())
        {
            if (p.Name == "properties" && p.Value.ValueKind == JsonValueKind.Object) foreach (var q in p.Value.EnumerateObject()) yield return q.Name;
            if (p.Name is not ("enum" or "const" or "default")) foreach (var n in PropertyNames(p.Value)) yield return n;
        }
    }

    private static string Media(string s) { var i = s.IndexOf(';', StringComparison.Ordinal); return (i < 0 ? s : s[..i]).Trim().ToLowerInvariant(); }
    private static bool IsJson(string m) => m == "application/json" || (m.StartsWith("application/", StringComparison.Ordinal) && m.EndsWith("+json", StringComparison.Ordinal));

    private static OperationBody? Body(SpecSet set, bool v31, string key, SpecNode op, List<Finding> f, Report Out, Note Warn)
    {
        if (op.Get("requestBody") is not { } raw) return null;
        SpecNode body; try { body = set.Follow(raw); } catch (CodedException e) { Out("body-reference", e.Message, raw, e.Next, e.Code); return null; }
        var types = (body.Get("content")?.Members() ?? []).Select(m => (Type: Media(m.Key), m.Node)).ToList();
        if (types.Count == 0) { Out("body-malformed", "The request body lists no content type.", body, null, "SPEC_PARSE_FAILED"); return null; }
        var pick = types.FirstOrDefault(t => t.Type == "application/json"); if (pick.Type is null) pick = types.FirstOrDefault(t => IsJson(t.Type)); if (pick.Type is null) pick = types.FirstOrDefault(t => t.Type is "*/*" or "application/*");
        if (pick.Type is null)
        {
            var all = string.Join(", ", types.Select(t => t.Type).Take(5));
            var rule = types.All(t => t.Type.EndsWith("xml", StringComparison.Ordinal)) ? "body-xml-only" : types.Any(t => t.Type.StartsWith("multipart/", StringComparison.Ordinal) || t.Type == "application/x-www-form-urlencoded") ? "body-form-only" : "body-unsupported";
            Out(rule, $"The operation accepts only {all}. This version sends JSON.", body, "Ask for a JSON version of this operation, or leave it out."); return null;
        }
        if (pick.Node.Get("schema") is not { } schema) { Warn("body-schema-missing", "The request body has no schema, so its content cannot be checked before it is sent.", body); return new(body.Flag("required"), Concrete(pick.Type), JsonText.Element(new { })); }
        try
        {
            var s = new SchemaConverter(set, v31, true, f, key).Convert(schema); CheckExample(s, pick.Node, Warn);
            return new(body.Flag("required"), Concrete(pick.Type), s);
        }
        catch (CodedException e) { Out("schema-unsupported", e.Message, schema, e.Next, e.Code); return null; }
        static string Concrete(string t) => t.Contains('*', StringComparison.Ordinal) ? "application/json" : t;
    }

    private static List<OperationResponse> Responses(SpecSet set, bool v31, string key, SpecNode op, List<Finding> f, Report Out, Note Warn)
    {
        List<OperationResponse> result = [];
        foreach (var (status, raw) in op.Get("responses")?.Members() ?? [])
        {
            if (status.StartsWith("x-", StringComparison.Ordinal)) continue;
            var success = status.StartsWith('2'); SpecNode r;
            try { r = set.Follow(raw); } catch (CodedException e) { if (success) Out("response-reference", e.Message, raw, e.Next, e.Code); continue; }
            if (status == "101") { Out("websocket", "The operation upgrades to a WebSocket connection.", r); continue; }
            var types = (r.Get("content")?.Members() ?? []).Select(m => (Type: Media(m.Key), m.Node)).ToList();
            if (types.Count == 0) { result.Add(new(status.ToUpperInvariant(), "empty", null, null)); continue; }
            var pick = types.FirstOrDefault(t => t.Type == "application/json"); if (pick.Type is null) pick = types.FirstOrDefault(t => IsJson(t.Type)); if (pick.Type is null) pick = types.FirstOrDefault(t => t.Type is "*/*" or "application/*");
            if (pick.Type is not null)
            {
                JsonElement? schema = null;
                if (pick.Node.Get("schema") is { } s)
                    try { schema = new SchemaConverter(set, v31, false, f, key).Convert(s); }
                    catch (CodedException e) { if (success) Out("schema-unsupported", e.Message, s, e.Next, e.Code); else continue; }
                result.Add(new(status.ToUpperInvariant(), "json", pick.Type, schema)); continue;
            }
            var text = types.FirstOrDefault(t => t.Type.StartsWith("text/", StringComparison.Ordinal) && t.Type is not ("text/event-stream" or "text/xml"));
            if (text.Type is not null) { result.Add(new(status.ToUpperInvariant(), "text", text.Type, null)); continue; }
            if (!success) continue;
            if (types.Any(t => t.Type is "text/event-stream" or "application/x-ndjson" or "application/json-seq")) Out("response-stream", "The operation answers with a stream of events, which a tool result cannot hold.", r, "Use an operation that returns a complete answer.");
            else Out("response-unsupported", $"The operation returns only {string.Join(", ", types.Select(t => t.Type).Take(5))}. This version reads JSON and text.", r, "Ask for a JSON version of this operation, or leave it out.");
        }
        if (!result.Any(r => r.Status.StartsWith('2') && (r.Schema is not null || r.Kind != "json"))) Warn("response-schema-missing", "The document does not describe a successful answer, so results cannot be checked.", op);
        return result;
    }

    private static Dictionary<string, SecurityScheme> Schemes(SpecSet set, SpecNode root, List<Finding> doc)
    {
        var result = new Dictionary<string, SecurityScheme>(StringComparer.Ordinal);
        foreach (var (name, raw) in root.Get("components")?.Get("securitySchemes")?.Members() ?? [])
        {
            try
            {
                var s = set.Follow(raw); var type = s.Text("type") ?? "";
                var detail = type switch { "oauth2" => s.Get("flows")?.Value.GetRawText(), "openIdConnect" => s.Text("openIdConnectUrl"), _ => null };
                result[name] = new(name, type, s.Text("scheme")?.ToLowerInvariant(), s.Text("in"), s.Text("name"), detail);
            }
            catch (CodedException e) { doc.Add(new("warning", e.Code, "security-scheme-reference", e.Message, raw.Where)); }
        }
        return result;
    }

    /// <summary>Which single method of authentication EffortlessMCP can perform for a requirement, or null.</summary>
    public static bool CanPerform(SecurityRequirement r, IReadOnlyDictionary<string, SecurityScheme> schemes) =>
        r.Schemes.Count == 0 || (r.Schemes.Count == 1 && schemes.TryGetValue(r.Schemes.Keys.First(), out var s) && (s.Type is "oauth2" or "openIdConnect" || (s.Type == "apiKey" && s.In is ("header" or "query") && !string.IsNullOrEmpty(s.ParameterName)) || (s.Type == "http" && s.Scheme is ("basic" or "bearer"))));

    private static List<SecurityRequirement>? Security(SpecNode root, SpecNode op, Dictionary<string, SecurityScheme> schemes, Report Out)
    {
        var node = op.Get("security") ?? root.Get("security");
        if (node is not { } n) return null;
        var list = n.Items().Select(r => new SecurityRequirement(r.Members().ToDictionary(m => m.Key, m => (IReadOnlyList<string>)m.Node.Items().Select(x => x.Value.ToString()).ToList(), StringComparer.Ordinal))).ToList();
        if (list.Count > 0 && !list.Any(r => CanPerform(r, schemes))) Out("auth-unsupported", "The operation needs a kind of sign-in that this version cannot perform.", n, "Supported: one API key in a header or query, Basic, Bearer or OAuth.", "AUTH_UNSUPPORTED");
        return list;
    }

    private static List<ServerCandidate> Servers(SpecSet set, SpecNode node, string scope) =>
        [.. (node.Get("servers")?.Items() ?? []).Select(s => new ServerCandidate(s.Text("url") ?? "/", Clean(s.Text("description"), 200),
            s.Get("variables")?.Members().ToDictionary(v => v.Key, v => new ServerVariable(v.Node.Text("default"), v.Node.Get("enum")?.Items().Select(x => x.Value.ToString()).ToList()), StringComparer.Ordinal), scope))];

    /// <summary>Resolves a server entry against the document's own address, with every variable fixed by the user.</summary>
    public static Uri ResolveServer(string url, Uri? document, IReadOnlyDictionary<string, string> values)
    {
        var text = Template().Replace(url, m => values.TryGetValue(m.Groups[1].Value, out var v) && ServerValue().IsMatch(v) ? v : throw new CodedException("CATALOG_INVALID", $"Choose a value for '{Short(m.Groups[1].Value)}' in the server address."));
        Uri? uri;
        if (Uri.TryCreate(text, UriKind.Absolute, out uri) && uri.Scheme is "http" or "https") { }
        else if (document is null) throw new CodedException("CATALOG_INVALID", "The document gives a relative server address, and an uploaded file has no address of its own.", "Enter the full address of the API.");
        else if (!Uri.TryCreate(document, text, out uri)) throw new CodedException("CATALOG_INVALID", "The server address is not valid.");
        if (uri!.UserInfo.Length > 0 || uri.Query.Length > 0 || uri.Fragment.Length > 0) throw new CodedException("CATALOG_INVALID", "A server address cannot hold a user name, a query or a fragment.");
        return new Uri(uri.GetLeftPart(UriPartial.Path).TrimEnd('/'));
    }

    private static void CheckExample(JsonElement schema, SpecNode holder, Note Warn)
    {
        var example = holder.Get("example") ?? holder.Get("examples")?.Members().Select(m => m.Node.Get("value")).FirstOrDefault(v => v is not null);
        if (example is not { } e) return;
        try { if (!new SchemaValidator(schema).Check(e.Value).Ok) Warn("example-mismatch", "An example in the document does not match its own schema.", e); }
        catch (Exception) { /* an example can never stop an import */ }
    }

    private static string? Clean(string? s, int max) => string.IsNullOrWhiteSpace(s) ? null : UntrustedText.Clean(s, max).Text;
    private static string Short(string s) => s.Length <= 80 ? s : s[..80] + "…";
    [GeneratedRegex(@"^3\.[01]\.[0-9]+(-[A-Za-z0-9.]+)?\z")] private static partial Regex VersionPattern();
    [GeneratedRegex(@"\{([^{}/]+)\}")] private static partial Regex Template();
    [GeneratedRegex(@"^[A-Za-z0-9._:-]{1,200}\z")] private static partial Regex ServerValue();
    [GeneratedRegex(@"^[!#$%&'*+.^_`|~0-9A-Za-z-]+\z")] private static partial Regex HeaderName();
}
