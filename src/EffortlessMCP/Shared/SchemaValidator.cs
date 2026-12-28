using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Corvus.Text.Json;
using Corvus.Text.Json.RuntimeEvaluator;
using JsonElement = System.Text.Json.JsonElement;
using JsonValueKind = System.Text.Json.JsonValueKind;
using Library = Corvus.Text.Json.Validator.JsonSchema;

namespace EffortlessMCP.Shared;

/// <summary>A compiled JSON Schema 2020-12. Messages say where and what was expected; they never repeat a submitted value.</summary>
public sealed class SchemaValidator
{
    public const int MaxDepth = 64;
    private const string WireKeyword = "x-effortlessmcp-wire", FormatKeyword = "x-effortlessmcp-format";

    /// <summary>
    /// A small schema can ask for an exponential amount of work, for example when each part holds the next one twice. Every visit to a part of the schema is counted.
    /// The limit grows with the size of the value, so that a large honest value passes.
    /// </summary>
    private const long BaseSteps = 50_000, StepsPerNode = 200;
    /// <summary>A small value has two seconds. A large one has more, up to six, because a busy computer needs longer for honest work.</summary>
    private const double BaseSeconds = 2, SecondsPerNode = 0.00004, MostSeconds = 6;

    /// <summary>
    /// The library calls itself for every part inside a part, and a stack that runs full ends the whole process, for every customer. So the parts that are open at once are limited,
    /// and the room that is left on the stack is checked as well. Ordinary schemas stay below 200 even with a value of 60 levels.
    /// </summary>
    private const int MostOpen = 300;

    /// <summary>The library's defaults read other documents from the disk and the network, and write machine code. Neither is wanted here.</summary>
    private static readonly Library.Options Options = new(allowFileSystemAndHttpResolution: false, defaultDialect: JsonSchemaDialect.Draft202012, alwaysAssertFormat: true, codeGeneration: JsonSchemaCodeGeneration.Disabled, regexMatchTimeout: TimeSpan.FromMilliseconds(250));

    /// <summary>
    /// The library keeps every compiled schema for ever under its name, and two threads that compile under one name can receive each other's result.
    /// So a name is never used by two at a time, and it is used again afterwards: nothing is mixed up, and no more schemas are kept than were ever compiled at once.
    /// </summary>
    private static readonly ConcurrentBag<string> Names = [];
    private static int s_names;

    private readonly Library _schema;
    private readonly JsonElement _asked;
    private readonly bool _wire;

    public SchemaValidator(JsonElement schema)
    {
        var copy = JsonNode.Parse(schema.GetRawText(), null, new() { MaxDepth = 512 }); var parts = 0; Prepare(copy, ref _wire, ref parts); _asked = JsonSerializer.SerializeToElement(copy, Deep);
        if (!Names.TryTake(out var name)) name = $"urn:effortlessmcp:schema:{Interlocked.Increment(ref s_names)}";
        try { _schema = Roomy(parts, () => Library.FromText(_asked.GetRawText(), name, Options, refreshCache: true)); }
        catch (Exception e) when (e is JsonSchemaCompilationException or Corvus.Text.Json.JsonException or System.Text.Json.JsonException) { throw new CodedException("CONTRACT_UNSUPPORTED", "The schema cannot be used: " + UntrustedText.Clean(e.Message, 200).Text); }
        finally { Names.Add(name); }
    }

    /// <summary>
    /// The library follows references by calling itself while it compiles, and gives up nowhere. A long chain would end the process. So a larger schema is compiled on a thread of its own,
    /// whose stack has room for a chain through all its parts.
    /// </summary>
    private static Library Roomy(int parts, Func<Library> compile)
    {
        if (parts <= 200) return compile();
        if (parts > MostParts) throw new CodedException("CONTRACT_UNSUPPORTED", $"The schema has more than {MostParts.ToString("N0", CultureInfo.InvariantCulture)} parts.");
        Library? made = null; System.Runtime.ExceptionServices.ExceptionDispatchInfo? wrong = null;
        var t = new Thread(() => { try { made = compile(); } catch (Exception e) { wrong = System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(e); } }, (1 << 20) + parts * StackPerPart) { IsBackground = true }; t.Start(); t.Join(); wrong?.Throw(); return made!.Value;
    }
    private const int MostParts = 20_000, StackPerPart = 4096;

    /// <param name="Problems">Empty when valid.</param>
    /// <param name="Digits">JSON Pointers of strings that stand for numbers and must be sent as numbers.</param>
    public sealed record Outcome(IReadOnlyList<string> Problems, IReadOnlySet<string> Digits) { public bool Ok => Problems.Count == 0; }
    private static readonly HashSet<string> None = [];

    public Outcome Check(JsonElement value)
    {
        long nodes = 0; if (Depth(value, 1, ref nodes) > MaxDepth) return new([$"/: nested deeper than {MaxDepth} levels"], None);
        var budget = new Budget(BaseSteps + StepsPerNode * nodes, Math.Min(MostSeconds, BaseSeconds + SecondsPerNode * nodes));
        try
        {
            using var doc = ParsedJsonDocument<Corvus.Text.Json.JsonElement>.Parse(JsonMarshal.GetRawUtf8Value(value).ToArray()); var root = doc.RootElement;
            if (!_wire && _schema.Validate(in root, budget)) return new([], None);
            // Details cost more, so they are collected only where they are needed.
            using var all = JsonSchemaResultsCollector.Create(_wire ? JsonSchemaResultsLevel.Verbose : JsonSchemaResultsLevel.Detailed); budget.Inner = all;
            budget.Explains = !_wire; if (_schema.Validate(in root, budget)) return new([], Digits(all, value));
            if (_wire) { using var why = JsonSchemaResultsCollector.CreateUnrented(JsonSchemaResultsLevel.Detailed); budget.Inner = why; budget.Explains = true; _schema.Validate(in root, budget); return Wrong(why, value, budget.Late); }
            return Wrong(all, value, budget.Late);
        }
        catch (RegexMatchTimeoutException) { return new(["/: the text patterns took too long to check"], None); }
        catch (WorkBudgetException) { return new(["/: the value is too much work to check against this schema"], None); }
        catch (Exception e) when (e is ArgumentException or FormatException or OverflowException) { return new(["/: a name or a number in the value cannot be checked"], None); } // very long names, very large exponents, half characters
        catch (JsonSchemaEvaluationException) { return new(["/: the schema refers to itself without end, so nothing can be checked against it"], None); }
    }

    private Outcome Wrong(JsonSchemaResultsCollector all, JsonElement value, Func<bool> late) => new(Explain(all, value, late) is { Count: > 0 } p ? p : ["/: does not match the expected form"], None);

    private static int Depth(JsonElement e, int at, ref long nodes)
    {
        nodes++;
        if (at > MaxDepth) return at;
        var max = at;
        if (e.ValueKind == JsonValueKind.Object) foreach (var p in e.EnumerateObject()) max = Math.Max(max, Depth(p.Value, at + 1, ref nodes));
        else if (e.ValueKind == JsonValueKind.Array) foreach (var x in e.EnumerateArray()) max = Math.Max(max, Depth(x, at + 1, ref nodes));
        return max;
    }

    private static readonly JsonSerializerOptions Deep = new() { MaxDepth = 512, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }; // messages quote patterns from this copy

    /// <summary>
    /// Changes a copy of the schema that only the library sees. The library cannot be taught new rules, so the formats we promise to check and it does not know
    /// become text patterns, and every other format is taken out: it is information only.
    /// </summary>
    private static void Prepare(JsonNode? n, ref bool wire, ref int parts)
    {
        parts++; if (n is not JsonObject o) return;
        foreach (var (k, v) in o)
        {
            if (!Sound(k, v)) throw new CodedException("CONTRACT_UNSUPPORTED", $"The schema cannot be used: '{k}' has a value that is not allowed.");
            if (k is "properties" or "patternProperties" or "$defs" or "definitions" or "dependentSchemas") { if (v is JsonObject map) foreach (var x in map) { if (k == "patternProperties") Safe(x.Key); Prepare(x.Value, ref wire, ref parts); } }
            else if (k is "allOf" or "anyOf" or "oneOf" or "prefixItems") { if (v is JsonArray list) foreach (var x in list) Prepare(x, ref wire, ref parts); }
            else if (k is "items" or "additionalProperties" or "not" or "if" or "then" or "else" or "contains" or "propertyNames" or "unevaluatedItems" or "unevaluatedProperties") Prepare(v, ref wire, ref parts);
            else if (k == "pattern" && v is JsonValue p && p.TryGetValue(out string? text)) Safe(text);
            else if (k == WireKeyword) wire = true;
        }
        o.Remove("$schema"); // always 2020-12: the importer has already translated older versions
        var format = o["format"] is JsonValue f && f.TryGetValue(out string? name) ? name : null; if (format is "date" or "date-time" or "uuid") return;
        o.Remove("format"); if ((format switch { "byte" => Base64, "int64" => Whole64, _ => null }) is not { } rule) return;
        if (o["allOf"] is not JsonArray also) o["allOf"] = also = []; also.Add(new JsonObject { ["pattern"] = rule, [FormatKeyword] = format });
    }

    /// <summary>The library ignores a rule with a wrong value, for example <c>"maxLength": "2"</c>. Then nothing would be checked, so such a schema is refused.</summary>
    internal static bool Sound(string key, JsonNode? v)
    {
        double? number = v is JsonValue n && n.GetValueKind() == JsonValueKind.Number && double.TryParse(n.ToJsonString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var d) ? d : null; static bool Texts(JsonNode? x) => x is JsonArray a && a.All(i => i?.GetValueKind() == JsonValueKind.String);
        return key switch
        {
            "maxLength" or "minLength" or "maxItems" or "minItems" or "maxProperties" or "minProperties" or "maxContains" or "minContains" => number >= 0 && Math.Floor(number.Value) == number,
            "maximum" or "minimum" or "exclusiveMaximum" or "exclusiveMinimum" => number is not null, "multipleOf" => number > 0,
            "uniqueItems" => v?.GetValueKind() is JsonValueKind.True or JsonValueKind.False, "pattern" or "$ref" => v?.GetValueKind() == JsonValueKind.String,
            "type" => v?.GetValueKind() == JsonValueKind.String || Texts(v), "enum" => v is JsonArray, "required" => Texts(v), "dependentRequired" => v is JsonObject o && o.All(p => Texts(p.Value)),
            "properties" or "patternProperties" or "$defs" or "definitions" or "dependentSchemas" => v is JsonObject m && m.All(p => Form(p.Value)), "allOf" or "anyOf" or "oneOf" or "prefixItems" => v is JsonArray l && l.All(Form),
            "items" or "additionalProperties" or "not" or "if" or "then" or "else" or "contains" or "propertyNames" or "unevaluatedItems" or "unevaluatedProperties" => Form(v),
            _ => true,
        };
        static bool Form(JsonNode? x) => x?.GetValueKind() is JsonValueKind.Object or JsonValueKind.True or JsonValueKind.False;
    }

    private const string Base64 = "^(?:[A-Za-z0-9+/]{4})*(?:[A-Za-z0-9+/]{2}==|[A-Za-z0-9+/]{3}=)?$";
    private static readonly string Whole64 = $"^(?:\\+?0*(?:{UpTo("9223372036854775807")})|-0*(?:{UpTo("9223372036854775808")}))$";
    /// <summary>A pattern for the whole numbers from 0 to a limit, without leading zeros.</summary>
    private static string UpTo(string limit) => string.Join('|', Enumerable.Range(0, limit.Length).Where(i => limit[i] > '0').Select(i => $"{limit[..i]}[0-{(char)(limit[i] - 1)}]" + (i == limit.Length - 1 ? "" : $"[0-9]{{{limit.Length - 1 - i}}}")).Append(limit).Prepend($"[0-9]{{1,{limit.Length - 1}}}"));

    private static void Safe(string pattern) { if (SafeRegex.TryCompile(pattern) is null) throw new CodedException("CONTRACT_UNSUPPORTED", "A text pattern cannot be checked safely."); }

    private static HashSet<string> Digits(JsonSchemaResultsCollector all, JsonElement value)
    {
        var found = new HashSet<string>(StringComparer.Ordinal);
        foreach (var r in all.EnumerateResults()) if (r.IsMatch && Keyword(r.GetEvaluationLocationText()) == WireKeyword && r.GetDocumentEvaluationLocationText() is var at && Find(value, at) is { ValueKind: JsonValueKind.String }) found.Add(at);
        return found;
    }

    /// <summary>Keywords that only pass on a failure found deeper down.</summary>
    private static readonly HashSet<string> Carriers = ["properties", "patternProperties", "items", "prefixItems", "allOf", "$ref", "$dynamicRef", "then", "else", "dependentSchemas", "propertyNames", "if"];

    /// <summary>A person needs a few reasons and not all. So the work ends with the time for the check, and only the first failures are looked at.</summary>
    private List<string> Explain(JsonSchemaResultsCollector all, JsonElement value, Func<bool> late)
    {
        var problems = new List<string>(); var choices = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal); var failed = new List<(string At, string Place)>();
        foreach (var r in all.EnumerateResults())
        {
            if (late()) break;
            if (!r.IsMatch && r.GetEvaluationLocationText() is var way && (way.EndsWith("/anyOf", StringComparison.Ordinal) || way.EndsWith("/oneOf", StringComparison.Ordinal))) { if (!choices.TryGetValue(way, out var at)) choices[way] = at = new(StringComparer.Ordinal); at.Add(r.GetDocumentEvaluationLocationText()); }
        }
        foreach (var r in all.EnumerateResults())
        {
            if (failed.Count >= 1000 || late()) break;
            if (!r.IsMatch && r.GetDocumentEvaluationLocationText() is var at && Counts(at, r.GetEvaluationLocationText(), choices)) failed.Add((at, r.GetSchemaEvaluationLocationText()));
        }
        var refused = failed.Where(f => f.At.Length > 0 && Read(f.Place) is { ValueKind: JsonValueKind.False }).ToHashSet(); // a value that no form allows, often a property too many
        foreach (var (at, place) in failed)
        {
            if (problems.Count >= 10 || late()) break;
            var name = at.Length == 0 ? "/" : at; string? say = null;
            if (refused.Contains((at, place))) say = "this property is not accepted here";
            else if (Keyword(place) is { } key && !Carriers.Contains(key) && Read(place) is var rule)
                if (key == "required" && rule is { ValueKind: JsonValueKind.Array } names)
                {
                    // The library names the missing property, so its owner is one level up.
                    name = at[..Math.Max(0, at.LastIndexOf('/'))]; if (Find(value, name) is not { ValueKind: JsonValueKind.Object } o) continue;
                    say = $"missing {string.Join(", ", names.EnumerateArray().Select(n => n.GetString()!).Where(n => !o.TryGetProperty(n, out _)))}"; if (name.Length == 0) name = "/";
                }
                else if (key == "contains" && Find(value, at) is not { ValueKind: JsonValueKind.Array }) continue; // one item that did not match is no mistake
                else if (key is "additionalProperties" or "unevaluatedProperties" or "unevaluatedItems" && refused.Any(x => x.Place == place)) continue;
                else say = key == "pattern" && Read(place[..place.LastIndexOf('/')] + "/" + FormatKeyword) is { } format ? Expected("format", format) : Expected(key, rule);
            if (say is not null && $"{name}: {say}" is var line && !problems.Contains(line)) problems.Add(line);
        }
        return problems;
    }

    /// <summary>
    /// The list also holds what failed inside a form that did not have to match. That explains something only where the whole choice failed too,
    /// for example "missing b" after "must match one of the allowed forms". What failed inside a condition or a "not" is no mistake.
    /// </summary>
    private static bool Counts(string at, string way, Dictionary<string, HashSet<string>> choices)
    {
        var words = way.Split('/');
        for (var i = 1; i < words.Length - 1; i++)
        {
            if (words[i] is "properties" or "patternProperties" or "dependentSchemas" or "allOf" or "prefixItems" or "$defs") { i++; continue; }
            if (words[i] is "if" or "not" or "contains") return false;
            if (words[i] is not ("anyOf" or "oneOf")) continue;
            var choice = string.Join('/', words[..(i + 1)]); if (!choices.TryGetValue(choice, out var places) || !Holds(places, at)) return false;
            i++;
        }
        return true;
    }

    /// <summary>Whether a place, or one that it lies in, is in the set.</summary>
    private static bool Holds(HashSet<string> places, string at) { while (!places.Contains(at)) { var up = at.LastIndexOf('/'); if (up < 0) return false; at = at[..up]; } return true; }

    /// <summary>The keyword a place ends with, or null when it ends at a whole schema: in <c>/properties/required</c> the last word is the name of a property.</summary>
    private static string? Keyword(string place)
    {
        var words = place.Split('/'); string? key = null;
        for (var i = 1; i < words.Length; i++)
        {
            key = words[i];
            if (key is "properties" or "patternProperties" or "$defs" or "definitions" or "dependentSchemas" or "allOf" or "anyOf" or "oneOf" or "prefixItems" && i + 1 < words.Length) { i++; key = null; }
        }
        return key;
    }

    private JsonElement? Read(string place) => Find(_asked, place);
    private static JsonElement? Find(JsonElement cur, string pointer)
    {
        foreach (var raw in pointer.Split('/').Skip(1))
        {
            var part = raw.Replace("~1", "/", StringComparison.Ordinal).Replace("~0", "~", StringComparison.Ordinal);
            if (cur.ValueKind == JsonValueKind.Object && cur.TryGetProperty(part, out var n)) cur = n;
            else if (cur.ValueKind == JsonValueKind.Array && int.TryParse(part, NumberStyles.None, CultureInfo.InvariantCulture, out var i) && i < cur.GetArrayLength()) cur = cur[i];
            else return null;
        }
        return cur;
    }

    private static string Expected(string keyword, JsonElement? v)
    {
        var text = v is { } e && e.ValueKind is not (JsonValueKind.Object) ? e.GetRawText() : null;
        if (text?.Length > 200) text = text[..200] + "…";
        return keyword switch
        {
            "type" => $"expected type {text}",
            "enum" or "const" => $"expected one of {text}",
            "additionalProperties" or "unevaluatedProperties" => "this property is not accepted here",
            "format" => v?.GetString() switch { "date" => "expected a date such as 2026-03-31", "date-time" => "expected a date and time such as 2026-03-31T09:00:00+05:30", "uuid" => "expected a UUID", "byte" => "expected base64 text", "int64" => "expected a 64-bit whole number", _ => "expected another format" },
            "oneOf" => "must match exactly one of the allowed forms",
            "anyOf" => "must match one of the allowed forms",
            "pattern" => $"must match the pattern {text}",
            _ when text is not null => $"must satisfy {keyword} {text}",
            _ => $"must satisfy {keyword}",
        };
    }

    private sealed class WorkBudgetException : Exception;

    /// <summary>Stands between the library and its list of results, because this is the only place where the library can be stopped. One object serves one check.</summary>
    private sealed class Budget(long steps, double seconds) : IJsonSchemaResultsCollector
    {
        private readonly long _end = Stopwatch.GetTimestamp() + (long)(seconds * Stopwatch.Frequency); private long _left = steps; private int _next, _open;
        public IJsonSchemaResultsCollector? Inner { get; set; }
        public bool Explains { get; set; }
        private void Step() { if (--_left < 0 || ++_open > MostOpen || !RuntimeHelpers.TryEnsureSufficientExecutionStack()) throw new WorkBudgetException(); Clock(); }
        public bool Late() => Stopwatch.GetTimestamp() > _end;
        private void Clock() { if (Stopwatch.GetTimestamp() > _end) throw new WorkBudgetException(); }
        public int BeginChildContext(int parent, JsonSchemaPathProvider? eval, JsonSchemaPathProvider? schema, JsonSchemaPathProvider? at) { Step(); return Inner?.BeginChildContext(parent, eval, schema, at) ?? ++_next; }
        public int BeginChildContext(int parent, ReadOnlySpan<byte> name, JsonSchemaPathProvider? eval, JsonSchemaPathProvider? schema) { Step(); return Inner?.BeginChildContext(parent, name, eval, schema) ?? ++_next; }
        public int BeginChildContext(int parent, int item, JsonSchemaPathProvider? eval, JsonSchemaPathProvider? schema) { Step(); return Inner?.BeginChildContext(parent, item, eval, schema) ?? ++_next; }
        public int BeginChildContext<T>(int parent, T x, JsonSchemaPathProvider<T>? eval, JsonSchemaPathProvider<T>? schema, JsonSchemaPathProvider<T>? at) { Step(); return Inner?.BeginChildContext(parent, x, eval, schema, at) ?? ++_next; }
        public int BeginChildContextUnescaped(int parent, ReadOnlySpan<byte> name, JsonSchemaPathProvider? eval, JsonSchemaPathProvider? schema) { Step(); return Inner?.BeginChildContextUnescaped(parent, name, eval, schema) ?? ++_next; }
        public void CommitChildContext(int n, bool parent, bool child, JsonSchemaMessageProvider? m) { _open--; Inner?.CommitChildContext(n, parent, child, m); }
        public void CommitChildContext<T>(int n, bool parent, bool child, T x, JsonSchemaMessageProvider<T>? m) { _open--; Inner?.CommitChildContext(n, parent, child, x, m); }
        /// <summary>A form that did not match is kept in the list, so that the person can be told why. It does not change the result.</summary>
        public void PopChildContext(int n) { _open--; if (Explains) Inner?.CommitChildContext(n, false, false, null); else Inner?.PopChildContext(n); }
        public void EvaluatedBooleanSchema(bool ok, JsonSchemaMessageProvider? m) { Clock(); Inner?.EvaluatedBooleanSchema(ok, m); }
        public void EvaluatedBooleanSchema<T>(bool ok, T x, JsonSchemaMessageProvider<T>? m) { Clock(); Inner?.EvaluatedBooleanSchema(ok, x, m); }
        public void EvaluatedKeyword(bool ok, JsonSchemaMessageProvider? m, ReadOnlySpan<byte> word) { Clock(); Inner?.EvaluatedKeyword(ok, m, word); }
        public void EvaluatedKeyword<T>(bool ok, T x, JsonSchemaMessageProvider<T>? m, ReadOnlySpan<byte> word) { Clock(); Inner?.EvaluatedKeyword(ok, x, m, word); }
        public void EvaluatedKeywordForProperty(bool ok, JsonSchemaMessageProvider? m, ReadOnlySpan<byte> name, ReadOnlySpan<byte> word) { Clock(); Inner?.EvaluatedKeywordForProperty(ok, m, name, word); }
        public void EvaluatedKeywordForProperty<T>(bool ok, T x, JsonSchemaMessageProvider<T>? m, ReadOnlySpan<byte> name, ReadOnlySpan<byte> word) { Clock(); Inner?.EvaluatedKeywordForProperty(ok, x, m, name, word); }
        public void EvaluatedKeywordPath(bool ok, JsonSchemaMessageProvider m, JsonSchemaPathProvider word) { Clock(); Inner?.EvaluatedKeywordPath(ok, m, word); }
        public void EvaluatedKeywordPath<T>(bool ok, T x, JsonSchemaMessageProvider<T> m, JsonSchemaPathProvider<T> word) { Clock(); Inner?.EvaluatedKeywordPath(ok, x, m, word); }
        public void IgnoredKeyword(JsonSchemaMessageProvider? m, ReadOnlySpan<byte> word) { Clock(); Inner?.IgnoredKeyword(m, word); }
        public void IgnoredKeyword<T>(T x, JsonSchemaMessageProvider<T>? m, ReadOnlySpan<byte> word) { Clock(); Inner?.IgnoredKeyword(x, m, word); }
        public void Dispose() { }
    }
}
