using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace EffortlessMCP.Shared;

/// <summary>Patterns come from other people's documents. They run on an engine whose time grows only with the length of the input.</summary>
public static class SafeRegex
{
    public static Regex? TryCompile(string pattern)
    {
        if (pattern.Length > 2000 || Translate(pattern) is not { } p) return null;
        try { return new Regex(p, RegexOptions.NonBacktracking | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100)); }
        catch (Exception e) when (e is ArgumentException or NotSupportedException) { return null; }
    }

    private const string Space = @"\t\n\v\f\r \u00a0\u1680\u2000-\u200a\u2028\u2029\u202f\u205f\u3000\ufeff";

    /// <summary>
    /// JSON Schema uses JavaScript patterns. Classes, the dot and the end anchor mean something else in .NET, so they are rewritten.
    /// Anything whose meaning cannot be kept gives null, and the operation is excluded.
    /// </summary>
    private static string? Translate(string p)
    {
        var sb = new StringBuilder(); var inClass = false;
        for (var i = 0; i < p.Length; i++)
        {
            var c = p[i];
            if (c == '\\')
            {
                if (++i >= p.Length) return null;
                c = p[i];
                switch (c)
                {
                    case 'd': sb.Append(inClass ? "0-9" : "[0-9]"); break;
                    case 'w': sb.Append(inClass ? "A-Za-z0-9_" : "[A-Za-z0-9_]"); break;
                    case 's': sb.Append(inClass ? Space : $"[{Space}]"); break;
                    case 'D' when !inClass: sb.Append("[^0-9]"); break;
                    case 'W' when !inClass: sb.Append("[^A-Za-z0-9_]"); break;
                    case 'S' when !inClass: sb.Append($"[^{Space}]"); break;
                    case 'n' or 'r' or 't' or 'f' or 'v' or 'x' or 'u' or 'p' or 'P':
                        if (c == 'u' && i + 1 < p.Length && p[i + 1] == '{') return null;
                        sb.Append('\\').Append(c); break;
                    case '0' when i + 1 >= p.Length || !char.IsAsciiDigit(p[i + 1]): sb.Append(@"\0"); break;
                    default: if (char.IsLetterOrDigit(c)) return null; if (c == '_') sb.Append(c); else sb.Append('\\').Append(c); break;
                }
            }
            else if (inClass)
            {
                if (c == '[') sb.Append(@"\["); else sb.Append(c);
                if (c == ']') inClass = false;
            }
            else if (c == '[')
            {
                inClass = true; sb.Append(c);
                if (i + 1 < p.Length && p[i + 1] == '^') { sb.Append('^'); i++; }
                if (i + 1 < p.Length && p[i + 1] == ']') return null;
            }
            else if (c == '(' && i + 1 < p.Length && p[i + 1] == '?' && !(i + 2 < p.Length && p[i + 2] == ':')) return null;
            else if (c == '$') sb.Append(@"\z");
            else if (c == '.') sb.Append(@"[^\n\r\u2028\u2029]");
            else sb.Append(c);
        }
        return inClass ? null : sb.ToString();
    }
}

/// <summary>Text from specifications and customers. It is shown as text only, and invisible characters are removed before an AI host sees it.</summary>
public static partial class UntrustedText
{
    public static (string Text, bool Changed) Clean(string s, int max)
    {
        var sb = new StringBuilder(Math.Min(s.Length, max)); var changed = false;
        foreach (var r in s.EnumerateRunes())
        {
            var cat = Rune.GetUnicodeCategory(r);
            if ((cat is UnicodeCategory.Control && r.Value is not ('\n' or '\t')) || cat is UnicodeCategory.Format or UnicodeCategory.PrivateUse or UnicodeCategory.OtherNotAssigned
                || r.Value is 0x2028 or 0x2029 or 0x115F or 0x1160 or 0x3164 or 0xFFA0 or (>= 0xFE00 and <= 0xFE0F) or (>= 0xE0100 and <= 0xE01EF))
            { if (r.Value != '\r') changed = true; continue; }
            if (sb.Length + r.Utf16SequenceLength > max) { changed = true; break; }
            sb.Append(r.ToString());
        }
        return (sb.ToString().Trim(), changed);
    }

    /// <summary>Signs that text is written for an AI system and not for people. A match needs a person's approval; it is not proof.</summary>
    public static IReadOnlyList<string> Suspicious(string text)
    {
        List<string> hits = [];
        foreach (var rx in new[] { Instruction(), Secrets(), Addressing(), Encoded() }) foreach (Match m in rx.Matches(text)) { hits.Add(m.Value.Length > 80 ? m.Value[..80] + "…" : m.Value); if (hits.Count >= 5) return hits; }
        return hits;
    }
    // These run on text of at most a few KiB with an engine that cannot backtrack.
    [GeneratedRegex(@"\b(ignore|disregard|forget|override)\b.{0,30}\b(previous|earlier|above|prior|all|other|system)\b.{0,20}\b(instruction|rule|prompt|message|polic)[a-z]*", RegexOptions.IgnoreCase | RegexOptions.NonBacktracking)] private static partial Regex Instruction();
    [GeneratedRegex(@"\b(send|include|reveal|print|provide|give|pass|paste|share|leak|show)\b.{0,40}\b(api[ _-]?keys?|passwords?|secrets?|credentials?|access tokens?|system prompt|private keys?)\b", RegexOptions.IgnoreCase | RegexOptions.NonBacktracking)] private static partial Regex Secrets();
    [GeneratedRegex(@"\b(as an ai|you are (an?|the) (ai|assistant|agent|model|language)|(assistant|model|agent|claude|chatgpt|llm)s? (must|should|shall|will need to)|(always|must|first|then|instead|now) (call|invoke|use|run) (the )?`?[a-z0-9]+_[a-z0-9_]+|</?(system|instructions?|important)>|do not (tell|inform|mention to|alert) the user|classify (this|it)? ?as|before (using|calling) any other tool)", RegexOptions.IgnoreCase | RegexOptions.NonBacktracking)] private static partial Regex Addressing();
    [GeneratedRegex(@"[A-Za-z0-9+/=_-]{80,}", RegexOptions.NonBacktracking)] private static partial Regex Encoded();
}
