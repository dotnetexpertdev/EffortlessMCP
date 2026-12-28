using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using EffortlessMCP.Shared;
using SharpYaml;
using SharpYaml.Events;

namespace EffortlessMCP.Features.ApiSources.Contracts;

public static class SpecLimits
{
    public const int MaxBytes = 10 * 1024 * 1024, MaxExpanded = 20 * 1024 * 1024, MaxDepth = 64, MaxExternalDocuments = 50, MaxOperations = 2000, MaxFindings = 1000, MaxConverted = 64 * 1024 * 1024;
}

/// <summary>Turns JSON or YAML into one compact JSON tree. Nothing is executed, constructed or fetched.</summary>
public static partial class SpecReader
{
    public static JsonDocument Parse(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length > SpecLimits.MaxBytes) throw new CodedException("SPEC_TOO_LARGE", "The document is larger than 10 MiB.", "Remove unused parts or split the API into several sources.");
        if (bytes.StartsWith("\uFEFF"u8)) bytes = bytes[3..];
        var i = bytes.IndexOfAnyExcept(" \t\r\n"u8);
        if (i < 0) throw new CodedException("SPEC_PARSE_FAILED", "The document is empty.");
        return bytes[i] == (byte)'{' ? ParseJson(bytes.ToArray()) : ParseJson(YamlToJson(bytes));
    }

    private static JsonDocument ParseJson(byte[] json)
    {
        try { Check(json); return JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = SpecLimits.MaxDepth, AllowDuplicateProperties = false }); }
        catch (JsonException e) when (e.Message.Contains("depth", StringComparison.OrdinalIgnoreCase)) { throw new CodedException("SPEC_REF_LIMIT", "The document is nested deeper than 64 levels."); }
        catch (JsonException e) { throw new CodedException("SPEC_PARSE_FAILED", $"The document is not valid JSON at line {e.LineNumber + 1}, position {e.BytePositionInLine + 1}."); }
    }

    /// <summary>Text that is no text: half of a character, or the character zero. Neither can be stored, so it is refused here with the name of the place.</summary>
    private static void Check(byte[] json)
    {
        if (!System.Text.Unicode.Utf8.IsValid(json)) throw new CodedException("SPEC_PARSE_FAILED", "The document is not valid UTF-8.");
        if (json.AsSpan().IndexOf("\\u0000"u8) < 0 && json.AsSpan().IndexOf("\\ud"u8) < 0 && json.AsSpan().IndexOf("\\uD"u8) < 0) return;
        var r = new Utf8JsonReader(json, new JsonReaderOptions { MaxDepth = SpecLimits.MaxDepth }); var near = "";
        while (r.Read())
        {
            if (r.TokenType is not (JsonTokenType.String or JsonTokenType.PropertyName)) continue;
            string? s; try { s = r.GetString(); } catch (InvalidOperationException) { s = null; }
            if (s is null || s.Contains('\0', StringComparison.Ordinal)) throw new CodedException("SPEC_PARSE_FAILED", $"A text {(near.Length > 0 ? $"near '{UntrustedText.Clean(near, 60).Text}' " : "")}holds a character that is not allowed (\\u0000, or half of a character).");
            if (r.TokenType == JsonTokenType.PropertyName) near = s;
        }
    }

    private static byte[] YamlToJson(ReadOnlySpan<byte> utf8)
    {
        string text;
        try { text = new UTF8Encoding(false, throwOnInvalidBytes: true).GetString(utf8); }
        catch (DecoderFallbackException) { throw new CodedException("SPEC_PARSE_FAILED", "The document is not valid UTF-8."); }
        try { using var w = new YamlWriter(Parser.CreateParser(new StringReader(text))); return w.Run(); }
        catch (YamlException e) when (e.Message.Contains("nesting depth", StringComparison.OrdinalIgnoreCase)) { throw new CodedException("SPEC_REF_LIMIT", "The document is nested deeper than 64 levels."); }
        catch (YamlException e) { throw new CodedException("SPEC_PARSE_FAILED", $"The document is not valid YAML at line {e.Start.Line + 1}, column {e.Start.Column + 1}."); }
    }

    /// <summary>
    /// Writes JSON text while reading YAML events. An alias copies the text its anchor produced, so the expanded size is known before memory is used.
    /// Core schema only: text, null, booleans and numbers. Any other tag is refused.
    /// </summary>
    private sealed partial class YamlWriter(IParser parser) : IDisposable
    {
        private readonly MemoryStream _out = new();
        private readonly Dictionary<string, byte[]> _anchors = new(StringComparer.Ordinal);
        private int _depth;
        public void Dispose() => _out.Dispose();

        public byte[] Run()
        {
            Next(); Expect<StreamStart>(); Expect<DocumentStart>();
            Node();
            Expect<DocumentEnd>();
            if (parser.Current is DocumentStart d) throw Fail(d, "The file holds more than one YAML document");
            return _out.ToArray();
        }

        private void Next() { if (!parser.MoveNext()) throw new CodedException("SPEC_PARSE_FAILED", "The YAML document ends too early."); }
        private void Expect<T>() where T : ParsingEvent { if (parser.Current is not T) throw Fail(parser.Current!, "Unexpected YAML structure"); Next(); }
        private static CodedException Fail(ParsingEvent e, string why) => new("SPEC_PARSE_FAILED", $"{why} at line {e.Start.Line + 1}, column {e.Start.Column + 1}.");
        private void Text(string s) => _out.Write(Encoding.UTF8.GetBytes(s));
        private void Quoted(string s) => _out.Write(JsonSerializer.SerializeToUtf8Bytes(s, JsonText.Web));

        private void Budget(long extra = 0)
        {
            if (_out.Length + extra > SpecLimits.MaxExpanded) throw new CodedException("SPEC_TOO_LARGE", "The YAML document grows beyond 20 MiB when its aliases are expanded.");
        }

        private void Node()
        {
            var start = _out.Length;
            var e = parser.Current!;
            string? anchor = null;
            switch (e)
            {
                case AnchorAlias a:
                    if (!_anchors.TryGetValue(a.Value, out var copy)) throw Fail(e, "An alias refers to an unknown or unfinished anchor");
                    Budget(copy.Length); _out.Write(copy); Next(); return;
                case Scalar s:
                    anchor = s.Anchor; CheckTag(s, s.Tag); Value(s); Next(); break;
                case SequenceStart q:
                    anchor = q.Anchor; CheckTag(q, q.Tag); Enter(); Next(); Text("[");
                    for (var first = true; parser.Current is not SequenceEnd; first = false) { if (!first) Text(","); Node(); Budget(); }
                    Text("]"); _depth--; Next(); break;
                case MappingStart m:
                    anchor = m.Anchor; CheckTag(m, m.Tag); Enter(); Next(); Mapping(start); _depth--; Next(); break;
                default: throw Fail(e, "Unexpected YAML structure");
            }
            Budget();
            if (!string.IsNullOrEmpty(anchor)) _anchors[anchor] = _out.GetBuffer().AsSpan((int)start, (int)(_out.Length - start)).ToArray();
        }

        private void Enter() { if (++_depth > SpecLimits.MaxDepth) throw new CodedException("SPEC_REF_LIMIT", "The document is nested deeper than 64 levels."); }

        private void Mapping(long start)
        {
            Text("{");
            var keys = new HashSet<string>(StringComparer.Ordinal); List<byte[]> merges = [];
            var first = true;
            while (parser.Current is not MappingEnd)
            {
                if (parser.Current is not Scalar k) throw Fail(parser.Current!, "A mapping key must be plain text");
                CheckTag(k, k.Tag); Next();
                if (k.Value == "<<" && k.Style == ScalarStyle.Plain)
                {
                    if (merges.Count > 0) throw Fail(k, "A mapping key appears twice"); // a list after one '<<' does the same
                    var at = _out.Length; Node();
                    merges.Add(_out.GetBuffer().AsSpan((int)at, (int)(_out.Length - at)).ToArray());
                    _out.SetLength(at); continue;
                }
                if (!keys.Add(k.Value)) throw Fail(k, "A mapping key appears twice");
                if (!first) Text(","); first = false;
                Quoted(k.Value); Text(":"); Node(); Budget();
            }
            foreach (var m in merges)
            {
                using var d = JsonDocument.Parse(m, new JsonDocumentOptions { MaxDepth = SpecLimits.MaxDepth });
                var parts = d.RootElement.ValueKind switch { JsonValueKind.Object => [d.RootElement], JsonValueKind.Array => d.RootElement.EnumerateArray().ToArray(), _ => throw new CodedException("SPEC_PARSE_FAILED", "A YAML merge key must point to a mapping.") };
                foreach (var p in parts)
                {
                    if (p.ValueKind != JsonValueKind.Object) throw new CodedException("SPEC_PARSE_FAILED", "A YAML merge key must point to a mapping.");
                    foreach (var x in p.EnumerateObject())
                        if (keys.Add(x.Name)) { if (!first) Text(","); first = false; Quoted(x.Name); Text(":"); Text(x.Value.GetRawText()); Budget(); }
                }
            }
            Text("}");
        }

        private static void CheckTag(ParsingEvent e, string? tag)
        {
            if (string.IsNullOrEmpty(tag) || tag == "!") return;
            if (tag.StartsWith("tag:yaml.org,2002:", StringComparison.Ordinal) && tag[18..] is "str" or "int" or "float" or "bool" or "null" or "map" or "seq") return;
            throw Fail(e, "The YAML tag is not allowed");
        }

        private void Value(Scalar s)
        {
            var v = s.Value;
            var tag = s.Tag?.StartsWith("tag:yaml.org,2002:", StringComparison.Ordinal) == true ? s.Tag[18..] : s.Tag == "!" ? "str" : null;
            if (tag == "str" || (tag is null && s.Style != ScalarStyle.Plain)) { Quoted(v); return; }
            if (v is "" or "~" or "null" or "Null" or "NULL") { Text("null"); return; }
            if (v is "true" or "True" or "TRUE") { Text("true"); return; }
            if (v is "false" or "False" or "FALSE") { Text("false"); return; }
            if (JsonNumber().IsMatch(v)) { Text(v); return; }
            if (YamlInt().IsMatch(v))
            {
                var neg = v[0] == '-'; var digits = v.TrimStart('+', '-').TrimStart('0');
                Text(digits.Length == 0 ? "0" : (neg ? "-" : "") + digits); return;
            }
            if (Hex().IsMatch(v)) { Text(System.Numerics.BigInteger.Parse("0" + v[2..], System.Globalization.NumberStyles.HexNumber, null).ToString(null, null)); return; }
            if (Octal().IsMatch(v)) { Text(v[2..].Aggregate(System.Numerics.BigInteger.Zero, (a, c) => a * 8 + (c - '0')).ToString(null, null)); return; }
            if (YamlFloat().IsMatch(v) && v.Length < 64)
            {
                var t = v.TrimStart('+'); var neg = t[0] == '-'; if (neg) t = t[1..];
                var exp = t.IndexOfAny(['e', 'E']); var m = exp < 0 ? t : t[..exp]; var rest = exp < 0 ? "" : t[exp..];
                var dot = m.IndexOf('.'); var whole = (dot < 0 ? m : m[..dot]).TrimStart('0'); var frac = dot < 0 ? "" : m[(dot + 1)..];
                Text((neg ? "-" : "") + (whole.Length == 0 ? "0" : whole) + (frac.Length == 0 ? "" : "." + frac) + rest); return;
            }
            if (tag is not null) throw Fail(s, "The value does not fit its YAML tag");
            Quoted(v);
        }

        [GeneratedRegex(@"^-?(0|[1-9][0-9]*)(\.[0-9]+)?([eE][-+]?[0-9]+)?\z")] private static partial Regex JsonNumber();
        [GeneratedRegex(@"^[-+]?[0-9]+\z")] private static partial Regex YamlInt();
        [GeneratedRegex(@"^0x[0-9a-fA-F]{1,64}\z")] private static partial Regex Hex();
        [GeneratedRegex(@"^0o[0-7]{1,64}\z")] private static partial Regex Octal();
        [GeneratedRegex(@"^[-+]?(\.[0-9]+|[0-9]+(\.[0-9]*)?)([eE][-+]?[0-9]+)?\z")] private static partial Regex YamlFloat();
    }
}
