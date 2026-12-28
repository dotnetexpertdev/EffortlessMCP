using System.Security.Cryptography;
using System.Text;
using EffortlessMCP.Shared;

namespace EffortlessMCP.Features.ToolRegistry.Contracts;

/// <summary>Tool names. Hosts cut long names, so names differ within their first 40 characters.</summary>
public static class Naming
{
    public const int MaxLength = 64, Distinct = 40;

    /// <summary>Published conversion table for letters outside a-z. Anything not listed is a separator.</summary>
    private const string From = "àáâãäåāăąçćĉċčďđèéêëēĕėęěĝğġģĥħìíîïĩīĭįıĵķĺļľŀłñńņňòóôõöøōŏőŕŗřśŝşšţťŧùúûüũūŭůűųŵýÿŷźżž";
    private const string To = "aaaaaaaaacccccddeeeeeeeeegggghhiiiiiiiiijklllllnnnnooooooooorrrsssstttuuuuuuuuuuwyyyzzz";

    public static string Default(string? operationId, string method, string path)
    {
        var id = operationId is null ? "" : Snake(operationId);
        var name = id.Length > 0 ? id : Snake($"{method} {path.Replace("{", "by ", StringComparison.Ordinal).Replace("}", "", StringComparison.Ordinal)}");
        if (name.Length == 0 || !char.IsAsciiLetterLower(name[0])) name = $"{method.ToLowerInvariant()}_{name}".TrimEnd('_');
        return Cut(name, MaxLength);
    }

    /// <summary>Lower snake case: Customers.GetById gives customers_get_by_id, HTTPServer gives http_server.</summary>
    public static string Snake(string s)
    {
        var sb = new StringBuilder();
        for (var i = 0; i < s.Length; i++)
        {
            var c = s[i]; var lower = char.ToLowerInvariant(c);
            var mapped = char.IsAsciiLetterOrDigit(lower) ? lower.ToString() : lower switch { 'ß' => "ss", 'æ' => "ae", 'œ' => "oe", 'þ' => "th", _ => From.IndexOf(lower, StringComparison.Ordinal) is >= 0 and var at ? To[at].ToString() : null };
            if (mapped is null) { if (sb.Length > 0 && sb[^1] != '_') sb.Append('_'); continue; }
            var boundary = char.IsUpper(c) && i > 0 && (char.IsLower(s[i - 1]) || char.IsDigit(s[i - 1]) || (char.IsUpper(s[i - 1]) && i + 1 < s.Length && char.IsLower(s[i + 1])));
            if (boundary && sb.Length > 0 && sb[^1] != '_') sb.Append('_');
            sb.Append(mapped);
        }
        return sb.ToString().Trim('_');
    }

    private static readonly HashSet<string> WithBody = new(StringComparer.OrdinalIgnoreCase) { "Allow", "Expires", "Last-Modified" };
    /// <summary>True for a header that can carry a repeat key: one that nothing else sets, and that is sent with every request.</summary>
    public static bool IsKeyHeader(string h) => h.Length is > 0 and <= 100 && h.All(c => char.IsAsciiLetterOrDigit(c) || c == '-') && !WithBody.Contains(h) && !h.StartsWith("Content-", StringComparison.OrdinalIgnoreCase) && !h.Equals("User-Agent", StringComparison.OrdinalIgnoreCase)
        && (h.Equals("Idempotency-Key", StringComparison.OrdinalIgnoreCase) || !ApiSources.Contracts.Importer.IsOwnedHeader(h));

    private static string Cut(string s, int max) => s.Length <= max ? s : s[..max].TrimEnd('_');
    public static string Key(string name) { var l = name.ToLowerInvariant(); return l.Length <= Distinct ? l : l[..Distinct]; }
    public static bool IsValid(string name) => name.Length is > 0 and <= MaxLength && char.IsAsciiLetterLower(name[0]) && name.All(c => char.IsAsciiLetterLower(c) || char.IsAsciiDigit(c) || c == '_');

    public sealed record Request(string OperationKey, string Method, string Path, string? OperationId);

    /// <param name="taken">Published names and names still reserved after a tool was removed. They never change.</param>
    /// <returns>A name for each operation key, and why it differs from the plain form.</returns>
    public static IReadOnlyDictionary<string, (string Name, string? Why)> Assign(string source, IEnumerable<Request> requests, IEnumerable<string> taken)
    {
        var used = taken.Select(Key).ToHashSet(StringComparer.Ordinal); var reserved = used.ToHashSet(StringComparer.Ordinal);
        var all = requests.Select(r => (Request: r, Name: Default(r.OperationId, r.Method, r.Path))).OrderBy(r => r.Request.OperationKey, StringComparer.Ordinal).ToList();
        var result = new Dictionary<string, (string, string?)>(StringComparer.Ordinal);
        foreach (var g in all.GroupBy(r => Key(r.Name)).OrderBy(g => g.Count()))
        {
            if (g.Count() == 1 && used.Add(g.Key)) { result[g.First().Request.OperationKey] = (g.First().Name, null); continue; }
            var why = reserved.Contains(g.Key) ? "The plain name belongs to a published tool, or to one removed within the last 90 days." : "Several operations would have the same first 40 characters.";
            foreach (var (r, name) in g)
                for (var n = 0; ; n++)
                {
                    var suffix = Ids.Base32(SHA256.HashData(Encoding.UTF8.GetBytes($"{source}|{r.Method}|{r.Path}|{n}")).AsSpan(0, 5))[..6].ToLowerInvariant();
                    var final = $"{Cut(name, Distinct - 7)}_{suffix}";
                    if (used.Add(Key(final))) { result[r.OperationKey] = (final, why); break; }
                }
        }
        return result;
    }
}
