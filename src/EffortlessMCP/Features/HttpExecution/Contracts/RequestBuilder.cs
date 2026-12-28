using System.Globalization;
using System.Text;
using System.Text.Json;
using EffortlessMCP.Features.ApiSources.Contracts;
using EffortlessMCP.Features.ToolRegistry.Contracts;
using EffortlessMCP.Shared;

namespace EffortlessMCP.Features.HttpExecution.Contracts;

/// <param name="Source"><c>caller</c>, <c>fixed</c>, <c>effortlessmcp</c> or <c>credential</c>.</param>
public sealed record RequestPart(string Location, string Name, string Value, string Source);
/// <summary>A complete request without its credential. The preview shows exactly this, and the executor sends exactly this.</summary>
public sealed record BuiltRequest(string Method, string Address, string Origin, IReadOnlyList<KeyValuePair<string, string>> Headers, byte[]? Body, string? ContentType, IReadOnlyList<RequestPart> Parts);

/// <summary>
/// Turns checked arguments into a request by the published mapping. Rules for special values: an absent optional value and null are left out;
/// an empty text is sent as empty; an empty list is left out. In a path, all of these are refused.
/// </summary>
public static class RequestBuilder
{
    public const string CorrelationHeader = "X-Correlation-ID";
    private static CodedException Invalid(string where, string why) => new("INPUT_INVALID", $"/{where}: {why}");

    /// <param name="digits">JSON Pointers of text values that stand for numbers.</param>
    public static BuiltRequest Build(ToolDefinition tool, Destination destination, JsonElement args, IReadOnlySet<string> digits, string correlationId)
    {
        var m = tool.Request; List<RequestPart> parts = []; List<string> query = []; List<KeyValuePair<string, string>> headers = []; List<string> cookies = [];
        var fixedKeys = m.Fixed.Select(f => (f.In, Name: Case(f.In, f.Name))).ToHashSet();
        var path = m.PathTemplate;
        foreach (var b in m.Bindings)
        {
            if (fixedKeys.Contains((b.In, Case(b.In, b.Name)))) continue; // the publisher's value wins
            var name = b.From[1..].Replace("~1", "/", StringComparison.Ordinal).Replace("~0", "~", StringComparison.Ordinal);
            var has = args.TryGetProperty(name, out var v) && v.ValueKind != JsonValueKind.Null;
            if (!has && b.In != "path") continue;
            switch (b.In)
            {
                case "path":
                    var text = has ? PathValue(b, v, name) : throw Invalid(name, "a path value is required");
                    path = path.Replace($"{{{b.Name}}}", text, StringComparison.Ordinal); parts.Add(new("path", b.Name, text, "caller")); break;
                case "query": foreach (var q in Query(b, v, name)) { query.Add(q); parts.Add(new("query", b.Name, q, "caller")); } break;
                case "header":
                    if (v.ValueKind == JsonValueKind.Array && v.GetArrayLength() == 0) break;
                    var h = Join(v, b.Explode, ",", x => HeaderText(x, name), name); headers.Add(new(b.Name, h)); parts.Add(new("header", b.Name, h, "caller")); break;
                case "cookie":
                    if (v.ValueKind == JsonValueKind.Array && v.GetArrayLength() == 0) break;
                    var c = Join(v, false, ",", x => CookieText(x, name), name); cookies.Add($"{b.Name}={c}"); parts.Add(new("cookie", b.Name, c, "caller")); break;
                default: throw new CodedException("CATALOG_INVALID", "The tool has a mapping this version does not understand.");
            }
        }
        foreach (var f in m.Fixed.Where(f => f.In != "body"))
        {
            parts.Add(new(f.In, f.Name, f.Value, "fixed"));
            switch (f.In)
            {
                case "path": path = path.Replace($"{{{f.Name}}}", Escape(SafeSegment(f.Value, f.Name)), StringComparison.Ordinal); break;
                case "query": query.Add($"{Escape(f.Name)}={Escape(f.Value)}"); break;
                case "header": headers.Add(new(f.Name, HeaderText(f.Value, f.Name))); break;
                case "cookie": cookies.Add($"{f.Name}={CookieText(f.Value, f.Name)}"); break;
            }
        }
        if (cookies.Count > 0) headers.Add(new("Cookie", string.Join("; ", cookies)));
        headers.Add(new("Accept", tool.Response.MediaTypes is { Count: > 0 } mt ? string.Join(", ", mt.Append("*/*;q=0.1")) : "application/json, text/plain;q=0.9, */*;q=0.1"));
        headers.Add(new(CorrelationHeader, correlationId));
        var (body, type) = Body(m, args, digits, parts);

        var root = destination.Origin + destination.BasePath.TrimEnd('/'); var address = root + path + (query.Count > 0 ? "?" + string.Join('&', query) : "");
        Confirm(address, destination, path);
        return new(m.Method, address, destination.Origin, headers, body, type, parts);
    }

    private static string Case(string location, string name) => location == "header" ? name.ToUpperInvariant() : name;

    /// <summary>Reads the finished address again the way a server would and compares it with what was approved.</summary>
    private static void Confirm(string address, Destination d, string path)
    {
        var bad = new CodedException("INPUT_INVALID", "/: the values do not form a safe address");
        if (!Uri.TryCreate(address, UriKind.Absolute, out var u) || u.GetLeftPart(UriPartial.Authority) != d.Origin || u.Fragment.Length > 0) throw bad;
        var expected = (d.BasePath.TrimEnd('/') + path).Split('/').Length;
        if (!u.AbsolutePath.StartsWith(d.BasePath.TrimEnd('/') + "/", StringComparison.Ordinal) || u.AbsolutePath.Split('/').Length != expected || path.Contains('{', StringComparison.Ordinal)) throw bad;
    }

    private static string Escape(string s) => Uri.EscapeDataString(s);
    private static string EscapeReserved(string s) => string.Concat(s.EnumerateRunes().Select(r => r.IsAscii && ":/?[]@!$'()*,;".Contains((char)r.Value, StringComparison.Ordinal) ? r.ToString() : Uri.EscapeDataString(r.ToString())));

    private static string Scalar(JsonElement e, string where) => e.ValueKind switch
    {
        JsonValueKind.String => WellFormed(e.GetString()!, where),
        JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False => e.GetRawText(),
        JsonValueKind.Null => "",
        _ => throw Invalid(where, "lists and objects inside this value cannot be sent"),
    };
    private static string WellFormed(string s, string where)
    {
        for (var i = 0; i < s.Length; i++) if (char.IsSurrogate(s[i]) && !(char.IsHighSurrogate(s[i]) && i + 1 < s.Length && char.IsLowSurrogate(s[i + 1]) && ++i > 0)) throw Invalid(where, "the text is not valid Unicode");
        return s;
    }

    private static string Join(JsonElement v, bool explode, string separator, Func<string, string> encode, string where) => v.ValueKind switch
    {
        JsonValueKind.Array => string.Join(separator, v.EnumerateArray().Select(x => encode(Scalar(x, where)))),
        JsonValueKind.Object => string.Join(separator, v.EnumerateObject().Select(p => encode(p.Name) + (explode ? "=" : separator) + encode(Scalar(p.Value, where)))),
        _ => encode(Scalar(v, where)),
    };

    /// <summary>Refuses anything that a server might read as another folder, also when it is hidden behind percent-encoding.</summary>
    private static string SafeSegment(string s, string where)
    {
        var x = s;
        for (var i = 0; i < 4; i++)
        {
            if (x.Length == 0 || x.Contains('\0', StringComparison.Ordinal) || x.Split('/', '\\').Any(p => p.Split(';')[0].Trim() is "." or "..")) throw Invalid(where, "this value cannot be used in a path");
            var next = Uri.UnescapeDataString(x); if (next == x) break; x = next;
        }
        return s;
    }

    private static string PathValue(ParamBinding b, JsonElement v, string where)
    {
        string Enc(string s) => Escape(SafeSegment(s, where));
        if (v.ValueKind is JsonValueKind.Array && v.GetArrayLength() == 0 || v.ValueKind is JsonValueKind.Object && !v.EnumerateObject().Any()) throw Invalid(where, "this value cannot be empty in a path");
        var n = Escape(b.Name);
        return b.Style switch
        {
            "label" => "." + Join(v, b.Explode, b.Explode ? "." : ",", Enc, where),
            "matrix" when v.ValueKind == JsonValueKind.Array && b.Explode => string.Concat(v.EnumerateArray().Select(x => $";{n}={Enc(Scalar(x, where))}")),
            "matrix" when v.ValueKind == JsonValueKind.Object && b.Explode => string.Concat(v.EnumerateObject().Select(p => $";{Enc(p.Name)}={Enc(Scalar(p.Value, where))}")),
            "matrix" => $";{n}={Join(v, false, ",", Enc, where)}",
            _ => Join(v, b.Explode, ",", Enc, where),
        };
    }

    private static IEnumerable<string> Query(ParamBinding b, JsonElement v, string where)
    {
        var n = Escape(b.Name); Func<string, string> enc = b.AllowReserved ? EscapeReserved : Escape;
        if (v.ValueKind == JsonValueKind.Array)
        {
            if (v.GetArrayLength() == 0) return [];
            if (b.Style == "form" && b.Explode) return [.. v.EnumerateArray().Select(x => $"{n}={enc(Scalar(x, where))}")];
            return [$"{n}={Join(v, false, b.Style switch { "spaceDelimited" => "%20", "pipeDelimited" => "%7C", _ => "," }, enc, where)}"];
        }
        if (v.ValueKind == JsonValueKind.Object)
        {
            if (b.Style == "deepObject") return [.. v.EnumerateObject().Where(p => p.Value.ValueKind != JsonValueKind.Null).Select(p => $"{n}%5B{Escape(p.Name)}%5D={enc(Scalar(p.Value, where))}")];
            if (!v.EnumerateObject().Any()) return [];
            if (b.Explode) return [.. v.EnumerateObject().Select(p => $"{Escape(p.Name)}={enc(Scalar(p.Value, where))}")];
        }
        else if (b.Style == "deepObject") throw Invalid(where, "this value must be an object");
        return [$"{n}={Join(v, false, ",", enc, where)}"];
    }

    private static string HeaderText(string s, string where) =>
        s.All(c => c is >= ' ' and <= '~' or '\t') && s.Trim(' ', '\t').Length == s.Length ? s : throw Invalid(where, "this value has characters that a header cannot hold");
    private static string CookieText(string s, string where) =>
        s.All(c => c is > ' ' and <= '~' and not ('"' or ',' or ';' or '\\')) ? s : throw Invalid(where, "this value has characters that a cookie cannot hold");

    private static (byte[]? Body, string? Type) Body(RequestMapping m, JsonElement args, IReadOnlySet<string> digits, List<RequestPart> parts)
    {
        var set = m.Fixed.Where(f => f.In == "body").ToList();
        if (m.Body.Mode == "none") return (null, null);
        using var ms = new MemoryStream();
        using (var w = new Utf8JsonWriter(ms, new JsonWriterOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping, MaxDepth = 128 }))
        {
            if (m.Body.Mode == "body")
            {
                if (!args.TryGetProperty("body", out var b)) return (null, null);
                Write(w, b, "/body", digits);
            }
            else
            {
                var any = false; w.WriteStartObject();
                foreach (var p in m.Body.Properties ?? [])
                    if (!set.Any(f => f.Name == p) && args.TryGetProperty(p, out var v)) { any = true; w.WritePropertyName(p); Write(w, v, "/" + SpecSet.Escape(p), digits); }
                foreach (var f in set) { any = true; w.WritePropertyName(f.Name); w.WriteRawValue(f.Value); parts.Add(new("body", f.Name, f.Value, "fixed")); }
                w.WriteEndObject();
                if (!any && !m.Body.Required) return (null, null);
            }
        }
        var bytes = ms.ToArray(); parts.Add(new("body", "", Encoding.UTF8.GetString(bytes), "caller"));
        return (bytes, $"{m.Body.ContentType}; charset=utf-8");
    }

    /// <summary>Text goes into the request without quotes only if it is a number and nothing else.</summary>
    private static bool IsNumber(string s) { try { using var d = JsonDocument.Parse(s); return d.RootElement.ValueKind == JsonValueKind.Number && !char.IsWhiteSpace(s[0]) && !char.IsWhiteSpace(s[^1]); } catch (JsonException) { return false; } }

    /// <summary>Numbers keep their original digits. Text that stands for a number loses its quotes.</summary>
    private static void Write(Utf8JsonWriter w, JsonElement e, string at, IReadOnlySet<string> digits)
    {
        switch (e.ValueKind)
        {
            case JsonValueKind.Object: w.WriteStartObject(); foreach (var p in e.EnumerateObject()) { w.WritePropertyName(p.Name); Write(w, p.Value, $"{at}/{SpecSet.Escape(p.Name)}", digits); } w.WriteEndObject(); break;
            case JsonValueKind.Array: w.WriteStartArray(); var i = 0; foreach (var x in e.EnumerateArray()) Write(w, x, $"{at}/{(i++).ToString(CultureInfo.InvariantCulture)}", digits); w.WriteEndArray(); break;
            case JsonValueKind.Number: w.WriteRawValue(e.GetRawText()); break;
            case JsonValueKind.String when digits.Contains(at) && IsNumber(e.GetString()!): w.WriteRawValue(e.GetString()!); break;
            default: e.WriteTo(w); break;
        }
    }
}
