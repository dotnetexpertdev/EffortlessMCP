using System.Text.Json;
using EffortlessMCP.Features.ApiSources.Contracts;
using EffortlessMCP.Shared;

namespace EffortlessMCP.Features.ToolRegistry.Contracts;

/// <summary>What happens to a change, from mild to strict. A tool takes the strictest result among its changes.</summary>
public enum ChangeResult { Compatible, Review, HighImpactReview, Reauthorise, Withdraw }

/// <param name="OldRequestValid">False when a request built from the approved contract may be wrong for the new one.</param>
public sealed record Change(string Type, string Location, string? Old, string? New, ChangeResult Result, bool OldRequestValid = true);
public sealed record ToolChange(ChangeResult Result, bool KeepServing, IReadOnlyList<Change> Changes);

/// <summary>Compares two versions of one operation and decides, by fixed rules, what may happen without a person.</summary>
public static class ChangeRules
{
    public static ToolChange Compare(Operation old, Operation now, string approvedRisk, bool strictOutput)
    {
        var c = new List<Change>();
        if (old.Fingerprints.Destination != now.Fingerprints.Destination) c.Add(new("server-changed", "servers", Join(old.Servers), Join(now.Servers), ChangeResult.Reauthorise, false));
        if (old.Fingerprints.Authentication != now.Fingerprints.Authentication) c.Add(new("authentication-changed", "security", Auth(old), Auth(now), ChangeResult.Reauthorise, false));
        Parameters(old, now, c); Body(old, now, c); Responses(old, now, c, strictOutput);
        if (old.Fingerprints.Input != now.Fingerprints.Input && !c.Any(x => x.Location.StartsWith("parameter", StringComparison.Ordinal) || x.Location.StartsWith("body", StringComparison.Ordinal)) && !SameInput(old, now)) c.Add(Unknown("input"));
        if (Text(old.Summary, now.Summary) || Text(old.Description, now.Description)) c.Add(new("text-changed", "description", Cut(old.Summary ?? old.Description), Cut(now.Summary ?? now.Description), ChangeResult.Review));
        if (old.OperationId != now.OperationId) c.Add(new("operation-id-changed", "operationId", old.OperationId, now.OperationId, ChangeResult.Review));
        if (!old.Deprecated && now.Deprecated) c.Add(new("deprecated", "deprecated", "false", "true", ChangeResult.Compatible));
        var risk = RiskRules.Classify(now).Risk; if (Risk.Rank(risk) > Risk.Rank(RiskRules.Classify(old).Risk) && Risk.Rank(risk) > Risk.Rank(approvedRisk)) c.Add(new("risk-raised", "risk", approvedRisk, risk, ChangeResult.HighImpactReview, false));
        return c.Count == 0 ? new(ChangeResult.Compatible, true, c) : new(c.Max(x => x.Result), c.All(x => x.OldRequestValid), c);
    }

    private static bool Text(string? a, string? b) => (a ?? "") != (b ?? "");
    private static string? Cut(string? s) => s is null ? null : s.Length <= 200 ? s : s[..200] + "…";
    private static string Join(IReadOnlyList<string>? s) => s is null ? "(document servers)" : string.Join(", ", s);
    private static string Auth(Operation o) => o.Security is null ? "(not described)" : o.Security.Count == 0 ? "none" : string.Join(" or ", o.Security.Select(r => string.Join(" and ", r.Schemes.Select(s => s.Value.Count == 0 ? s.Key : $"{s.Key}({string.Join(' ', s.Value)})"))));
    private static Change Unknown(string where) => new("unclassified", where, null, null, ChangeResult.Review, false);
    private static bool SameInput(Operation a, Operation b) { var c = new List<Change>(); foreach (var p in a.Parameters) if (b.Parameters.FirstOrDefault(x => (x.In, x.Name) == (p.In, p.Name)) is { } q) Schema(p.Schema, q.Schema, "parameter", c, request: true, true); if (a.Body is { } x1 && b.Body is { } y) Schema(x1.Schema, y.Schema, "body", c, request: true, true); return c.Count == 0; }

    private static void Parameters(Operation old, Operation now, List<Change> c)
    {
        foreach (var p in old.Parameters)
        {
            var at = $"parameter {p.In} {p.Name}";
            if (now.Parameters.FirstOrDefault(x => x.In == p.In && x.Name == p.Name) is not { } q) { c.Add(new("input-removed", at, p.Name, null, ChangeResult.Review, false)); continue; }
            if (!p.Required && q.Required) c.Add(new("input-required", at, "optional", "required", ChangeResult.Review, false)); else if (p.Required && !q.Required) c.Add(new("input-optional", at, "required", "optional", ChangeResult.Compatible));
            if ((p.Style, p.Explode, p.AllowReserved) != (q.Style, q.Explode, q.AllowReserved)) c.Add(new("encoding-changed", at, $"{p.Style}, explode {p.Explode}", $"{q.Style}, explode {q.Explode}", ChangeResult.Review, false));
            if (Text(p.Description, q.Description)) c.Add(new("text-changed", at, Cut(p.Description), Cut(q.Description), ChangeResult.Review));
            Schema(p.Schema, q.Schema, at, c, request: true, true);
        }
        foreach (var q in now.Parameters.Where(q => !old.Parameters.Any(p => p.In == q.In && p.Name == q.Name)))
            c.Add(q.Required ? new("input-added-required", $"parameter {q.In} {q.Name}", null, "required: true", ChangeResult.Review, false) : new("input-added", $"parameter {q.In} {q.Name}", null, "required: false", ChangeResult.Compatible));
    }

    private static void Body(Operation old, Operation now, List<Change> c)
    {
        if (old.Body is null && now.Body is null) return;
        if (old.Body is null) { c.Add(now.Body!.Required ? new("input-added-required", "body", null, "required: true", ChangeResult.Review, false) : new("input-added", "body", null, "required: false", ChangeResult.Compatible)); return; }
        if (now.Body is null) { c.Add(new("input-removed", "body", old.Body.MediaType, null, ChangeResult.Review, false)); return; }
        if (old.Body.MediaType != now.Body.MediaType) c.Add(new("content-type-changed", "body", old.Body.MediaType, now.Body.MediaType, ChangeResult.Review, false));
        if (!old.Body.Required && now.Body.Required) c.Add(new("input-required", "body", "optional", "required", ChangeResult.Review, false));
        Schema(old.Body.Schema, now.Body.Schema, "body", c, request: true, true);
    }

    private static void Responses(Operation old, Operation now, List<Change> c, bool strict)
    {
        // No shortcut by fingerprint: that one ignores text, and with a strict schema hosts read the text of answers too.
        var a = old.Responses.Where(r => r.Status.StartsWith('2')).ToList(); var b = now.Responses.Where(r => r.Status.StartsWith('2')).ToList();
        if (!a.Select(r => r.Status).Order(StringComparer.Ordinal).SequenceEqual(b.Select(r => r.Status).Order(StringComparer.Ordinal))) c.Add(new("success-status-changed", "responses", string.Join(", ", a.Select(r => r.Status)), string.Join(", ", b.Select(r => r.Status)), ChangeResult.Review));
        foreach (var p in a)
            if (b.FirstOrDefault(r => r.Status == p.Status) is { } q)
            {
                var at = $"response {p.Status}";
                if (p.Kind != q.Kind || p.MediaType != q.MediaType) c.Add(new("content-type-changed", at, p.MediaType ?? p.Kind, q.MediaType ?? q.Kind, ChangeResult.Review));
                else if (p.Schema is { } x && q.Schema is { } y) Schema(x, y, at, c, request: false, strict);
                else if (p.Schema is null != q.Schema is null) c.Add(new("output-schema-changed", at, p.Schema is null ? "not described" : "described", q.Schema is null ? "not described" : "described", ChangeResult.Review));
            }
    }

    private static readonly string[] Upper = ["maximum", "exclusiveMaximum", "maxLength", "maxItems", "maxProperties"], Lower = ["minimum", "exclusiveMinimum", "minLength", "minItems", "minProperties"];

    private static void Schema(JsonElement old, JsonElement now, string at, List<Change> c, bool request, bool strict) => new Differ(old, now, c, request, strict).Diff(old, now, at, 0);

    private sealed class Differ(JsonElement oldRoot, JsonElement newRoot, List<Change> c, bool request, bool strict)
    {
        private readonly HashSet<string> _seen = [];
        private static JsonElement Follow(JsonElement s, JsonElement root, out string? name)
        {
            name = null;
            for (var i = 0; i < 64 && s.ValueKind == JsonValueKind.Object && s.TryGetProperty("$ref", out var r) && s.EnumerateObject().Count(p => p.Name is not ("$defs" or "description" or "title")) == 1; i++) { name = r.GetString()!; if (!root.TryGetProperty("$defs", out var d) || !d.TryGetProperty(name["#/$defs/".Length..], out s)) return s; }
            return s;
        }

        public void Diff(JsonElement a, JsonElement b, string at, int depth)
        {
            // Text beside a reference belongs to this place and not to the shared part, so it is compared before the reference is followed.
            if (Reads && (a.ValueKind == JsonValueKind.Object && a.TryGetProperty("$ref", out _) || b.ValueKind == JsonValueKind.Object && b.TryGetProperty("$ref", out _)))
                foreach (var k in new[] { "title", "description" }) if (TextOf(a, k) is var ta && TextOf(b, k) is var tb && ta != tb) c.Add(new("text-changed", at, Cut(ta), Cut(tb), ChangeResult.Review));
            a = Follow(a, oldRoot, out var ra); b = Follow(b, newRoot, out var rb);
            if ((ra ?? rb) is not null && !_seen.Add($"{ra}|{rb}|{(ra is null || rb is null ? at : "")}")) return;
            if (depth > 64) { c.Add(Unknown(at)); return; }
            if (a.ValueKind != JsonValueKind.Object || b.ValueKind != JsonValueKind.Object) { if (!JsonElement.DeepEquals(a, b)) c.Add(Unknown(at)); return; }
            var ran = Required(a); var rbn = Required(b); var needs = !ran.SetEquals(rbn);
            foreach (var k in a.EnumerateObject().Concat(b.EnumerateObject()).Select(p => p.Name).Distinct().ToList())
            {
                var ha = a.TryGetProperty(k, out var x); var hb = b.TryGetProperty(k, out var y);
                if (k == "$ref" && ha && hb) { Diff(Alone(x), Alone(y), at, depth + 1); continue; } // the shared part may differ although its name does not
                if (k is "$defs" or "$comment" or "deprecated" || (ha && hb && JsonElement.DeepEquals(x, y) && !Refers(x) && !(k == "properties" && needs))) continue;
                switch (k)
                {
                    // Names that are described as properties are compared there. This finds the others.
                    case "required": if (ran.Except(rbn).Concat(rbn.Except(ran)).Any(n => !Has(a, n) && !Has(b, n))) Add("required-changed", at, string.Join(", ", ran.Except(rbn)), string.Join(", ", rbn.Except(ran)), ChangeResult.Review, valid: false); break;
                    case "description" or "title": if (Reads) c.Add(new("text-changed", at, ha ? Cut(x.ToString()) : null, hb ? Cut(y.ToString()) : null, ChangeResult.Review)); break;
                    case "properties": Properties(ha ? x : default, hb ? y : default, a, b, at, depth); break;
                    case "items" when ha && hb: Diff(x, y, $"{at}[]", depth + 1); break;
                    case "additionalProperties" when ha && hb && x.ValueKind == JsonValueKind.Object && y.ValueKind == JsonValueKind.Object: Diff(x, y, $"{at}.*", depth + 1); break;
                    case "allOf" or "anyOf" or "oneOf" or "prefixItems" when ha && hb && x.ValueKind == JsonValueKind.Array && y.ValueKind == JsonValueKind.Array && x.GetArrayLength() == y.GetArrayLength():
                        for (var i = 0; i < x.GetArrayLength(); i++) Diff(x[i], y[i], $"{at}/{k}/{i}", depth + 1); break;
                    case "enum": Enum(ha ? x : null, hb ? y : null, at); break;
                    case var _ when Upper.Contains(k) || Lower.Contains(k): Bound(k, ha ? x : null, hb ? y : null, at); break;
                    default: Add($"{k}-changed", at, ha ? x.ToString() : null, hb ? y.ToString() : null, ChangeResult.Review, valid: false); break;
                }
            }
        }
        private static JsonElement Alone(JsonElement name) => JsonText.Element(new System.Text.Json.Nodes.JsonObject { ["$ref"] = name.GetString() });
        /// <summary>True when hosts are given this schema, and so its text.</summary>
        private bool Reads => request || strict;
        private static string? TextOf(JsonElement e, string k) => e.ValueKind == JsonValueKind.Object && e.TryGetProperty("$ref", out _) && e.TryGetProperty(k, out var v) ? v.ToString() : null;
        private static bool Has(JsonElement s, string n) => s.TryGetProperty("properties", out var p) && p.ValueKind == JsonValueKind.Object && p.TryGetProperty(n, out _);
        private static bool Refers(JsonElement e) => e.ValueKind is JsonValueKind.Object or JsonValueKind.Array && e.GetRawText().Contains("\"$ref\"", StringComparison.Ordinal);
        private static HashSet<string> Required(JsonElement s) => s.TryGetProperty("required", out var r) ? [.. r.EnumerateArray().Select(x => x.GetString()!)] : [];
        private void Add(string type, string at, string? o, string? n, ChangeResult r, bool valid = true) => c.Add(new(type, at, Cut(o), Cut(n), r, valid || !request));

        private void Properties(JsonElement x, JsonElement y, JsonElement a, JsonElement b, string at, int depth)
        {
            var ra = Required(a); var rb = Required(b); var px = x.ValueKind == JsonValueKind.Object ? x.EnumerateObject().ToDictionary(p => p.Name, p => p.Value) : []; var py = y.ValueKind == JsonValueKind.Object ? y.EnumerateObject().ToDictionary(p => p.Name, p => p.Value) : [];
            foreach (var (n, v) in px)
            {
                var here = $"{at}.{n}";
                if (!py.TryGetValue(n, out var w)) { Add(request ? "input-removed" : "output-removed", here, n, null, ChangeResult.Review, valid: false); continue; }
                if (request && !ra.Contains(n) && rb.Contains(n)) Add("input-required", here, "optional", "required", ChangeResult.Review, valid: false);
                else if (request && ra.Contains(n) && !rb.Contains(n)) Add("input-optional", here, "required", "optional", ChangeResult.Compatible);
                else if (!request && ra.Contains(n) && !rb.Contains(n)) Add("output-optional", here, "always present", "may be absent", ChangeResult.Review);
                Diff(v, w, here, depth + 1);
            }
            foreach (var n in py.Keys.Where(n => !px.ContainsKey(n)))
                if (request) Add(rb.Contains(n) ? "input-added-required" : "input-added", $"{at}.{n}", null, rb.Contains(n) ? "required: true" : "required: false", rb.Contains(n) ? ChangeResult.Review : ChangeResult.Compatible, valid: !rb.Contains(n));
                else Add("output-added", $"{at}.{n}", null, n, ChangeResult.Compatible);
        }

        private void Enum(JsonElement? x, JsonElement? y, string at)
        {
            if (x is null || y is null) { Add("enum-changed", at, x?.ToString(), y?.ToString(), ChangeResult.Review, valid: y is null); return; }
            var a = x.Value.EnumerateArray().Select(v => v.GetRawText()).ToHashSet(); var b = y.Value.EnumerateArray().Select(v => v.GetRawText()).ToHashSet(); if (a.SetEquals(b)) return;
            if (!request) Add("output-value", at, string.Join(", ", a.Except(b)), string.Join(", ", b.Except(a)), a.IsSubsetOf(b) ? ChangeResult.Compatible : ChangeResult.Review);
            else Add(a.IsSubsetOf(b) ? "input-value-added" : "input-value-removed", at, string.Join(", ", a.Except(b)), string.Join(", ", b.Except(a)), ChangeResult.Review, valid: a.IsSubsetOf(b));
        }

        private void Bound(string k, JsonElement? x, JsonElement? y, string at)
        {
            var upper = Upper.Contains(k); double? o = x is { ValueKind: JsonValueKind.Number } a ? a.GetDouble() : null, n = y is { ValueKind: JsonValueKind.Number } b ? b.GetDouble() : null;
            var wider = n is null || (o is not null && (upper ? n > o : n < o));
            if (request) Add(wider ? "bound-widened" : "bound-narrowed", $"{at} {k}", x?.ToString(), y?.ToString(), wider ? ChangeResult.Compatible : ChangeResult.Review, valid: wider);
            else Add("output-bound-changed", $"{at} {k}", x?.ToString(), y?.ToString(), wider && strict ? ChangeResult.Review : ChangeResult.Compatible);
        }
    }

    /// <summary>
    /// The operation to serve after compatible changes: everything new except inputs and text that did not exist before.
    /// Those stay hidden until a person looks at them. The caller checks the result, and holds the change back if anything new is left.
    /// </summary>
    public static Operation WithoutNewInputs(Operation old, Operation now) =>
        now with
        {
            Parameters = [.. now.Parameters.Select(p => (p, q: old.Parameters.FirstOrDefault(q => q.In == p.In && q.Name == p.Name))).Where(x => x.q is not null).Select(x => x.p with { Schema = Trim(x.q!.Schema, x.p.Schema) })],
            Body = old.Body is null ? null : now.Body is null ? null : now.Body with { Schema = Trim(old.Body.Schema, now.Body.Schema) },
            Responses = [.. now.Responses.Select(r => r.Schema is { } s ? r with { Schema = KnownText(s, Texts(old)) } : r)],
        };

    /// <summary>Every description and title that was part of the approved version.</summary>
    private static HashSet<string> Texts(Operation o)
    {
        var known = new HashSet<string>(StringComparer.Ordinal); foreach (var r in o.Responses) if (r.Schema is { } s) Walk(s, schema: true); return known;
        void Walk(JsonElement e, bool schema)
        {
            if (e.ValueKind == JsonValueKind.Array) foreach (var x in e.EnumerateArray()) Walk(x, schema);
            else if (e.ValueKind == JsonValueKind.Object) foreach (var p in e.EnumerateObject()) if (schema && IsText(p.Name, p.Value)) known.Add(p.Value.GetString()!); else if (!schema || p.Name is not ("enum" or "const" or "default")) Walk(p.Value, !(schema && IsMap(p.Name)));
        }
    }
    private static bool IsText(string name, JsonElement v) => name is "description" or "title" or "$comment" && v.ValueKind == JsonValueKind.String;
    private static bool IsMap(string name) => name is "properties" or "$defs" or "patternProperties" or "dependentSchemas";
    private static JsonElement KnownText(JsonElement schema, HashSet<string> known)
    {
        var node = System.Text.Json.Nodes.JsonNode.Parse(schema.GetRawText())!; Walk(node, true); return JsonText.Element(node);
        void Walk(System.Text.Json.Nodes.JsonNode? n, bool schema)
        {
            if (n is System.Text.Json.Nodes.JsonArray a) foreach (var x in a) Walk(x, schema);
            else if (n is System.Text.Json.Nodes.JsonObject o) foreach (var (k, v) in o.ToList()) if (schema && k is "description" or "title" or "$comment" && v is System.Text.Json.Nodes.JsonValue t && t.TryGetValue(out string? s)) { if (schema && !known.Contains(s)) o.Remove(k); } else if (!schema || k is not ("enum" or "const" or "default")) Walk(v, !(schema && IsMap(k)));
        }
    }
    /// <summary>True when the served form may go live without a person: nothing in it is new to what was approved except answers that hold more.</summary>
    public static bool Settled(Operation old, Operation served, string risk, bool strict) => Compare(old, served, risk, strict).Changes.All(c => c.Result == ChangeResult.Compatible && c.Type != "input-added");

    private static JsonElement Trim(JsonElement old, JsonElement now)
    {
        var node = System.Text.Json.Nodes.JsonNode.Parse(now.GetRawText())!; Walk(old, node, old, node, 0, []); return JsonText.Element(node);
        static void Walk(JsonElement a, System.Text.Json.Nodes.JsonNode? b, JsonElement ra, System.Text.Json.Nodes.JsonNode rb, int depth, HashSet<string> seen)
        {
            if (depth > 64 || a.ValueKind != JsonValueKind.Object || b is not System.Text.Json.Nodes.JsonObject o) return;
            if (a.TryGetProperty("$ref", out var x) && x.GetString() is { } xs) { if (!seen.Add("a" + xs + b["$ref"]) || !ra.TryGetProperty("$defs", out var d) || !d.TryGetProperty(xs["#/$defs/".Length..], out a)) return; }
            if (o["$ref"]?.GetValue<string>() is { } ys) { b = rb["$defs"]?[ys["#/$defs/".Length..]]; o = (b as System.Text.Json.Nodes.JsonObject)!; if (o is null) return; }
            if (a.TryGetProperty("properties", out var pa) && o["properties"] is System.Text.Json.Nodes.JsonObject pb)
                foreach (var n in pb.Select(p => p.Key).ToList()) if (!pa.TryGetProperty(n, out var v)) pb.Remove(n); else Walk(v, pb[n], ra, rb, depth + 1, seen);
            foreach (var k in new[] { "items", "additionalProperties" }) if (a.TryGetProperty(k, out var ia)) Walk(ia, o[k], ra, rb, depth + 1, seen);
            foreach (var k in new[] { "allOf", "anyOf", "oneOf", "prefixItems" }) if (a.TryGetProperty(k, out var la) && o[k] is System.Text.Json.Nodes.JsonArray lb) for (var i = 0; i < Math.Min(la.GetArrayLength(), lb.Count); i++) Walk(la[i], lb[i], ra, rb, depth + 1, seen);
        }
    }
}
