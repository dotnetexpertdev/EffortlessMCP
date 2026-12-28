using System.Text.Json;

namespace EffortlessMCP.Features.ToolRegistry.Contracts;

/// <summary>Finds tools by words. It compares words and knows a few synonyms; it does not understand a sentence.</summary>
public sealed class ToolSearch<T>
{
    private static readonly string[][] Same = [["get", "list", "show", "find", "fetch", "read", "view", "search", "see", "display", "retrieve"], ["create", "add", "new", "make", "insert", "register"], ["update", "change", "edit", "modify", "set", "adjust"], ["delete", "remove", "erase"], ["count", "statistic", "stat", "summary", "total", "dashboard", "overview", "metric"], ["customer", "client"], ["user", "member", "person", "people", "account"], ["order", "purchase"], ["bill", "invoice"], ["document", "file", "attachment"], ["due", "deadline", "overdue"]];
    private static readonly HashSet<string> Empty = ["a", "an", "the", "of", "to", "in", "on", "for", "and", "or", "is", "are", "was", "my", "our", "your", "me", "i", "we", "it", "this", "that", "with", "by", "from", "all", "any", "what", "which", "who", "when", "how", "many", "much", "do", "does", "can", "please", "want", "ai", "should", "have", "has", "be", "need", "about", "manage", "handle", "work", "deal", "help", "use"];
    private static readonly Dictionary<string, int> Group = Same.SelectMany((g, i) => g.Select(w => (Word: Stem(w), i))).ToDictionary(x => x.Word, x => x.i, StringComparer.Ordinal);
    private readonly List<(T Item, Dictionary<string, double> Weight, double Central)> _items = []; private readonly Dictionary<string, int> _in = new(StringComparer.Ordinal);

    public ToolSearch(IEnumerable<(T Item, string Name, string? Title, string? Description, IEnumerable<string> Inputs, string Path)> tools)
    {
        foreach (var t in tools)
        {
            var w = new Dictionary<string, double>(StringComparer.Ordinal);
            void Add(string? text, double weight) { foreach (var x in Words(text)) w[x] = Math.Max(w.GetValueOrDefault(x), weight); }
            Add(t.Name, 3); Add(t.Title, 2.5); Add(t.Description, 1); foreach (var i in t.Inputs) Add(i, .5); _items.Add((t.Item, w, 1 / (1 + .08 * Math.Max(0, t.Path.Count(c => c == '/') - 1)))); foreach (var x in w.Keys) _in[x] = _in.GetValueOrDefault(x) + 1;
        }
    }

    public IReadOnlyList<(T Item, double Score)> Find(string query, int max)
    {
        var q = Words(query).Distinct().ToList(); if (q.Count == 0) return [];
        double Score(Dictionary<string, double> w)
        {
            double s = 0; var hits = 0;
            foreach (var x in q)
            {
                var best = w.GetValueOrDefault(x) * Rare(x);
                if (Group.TryGetValue(x, out var g)) foreach (var y in w) if (y.Key != x && Group.TryGetValue(y.Key, out var h) && h == g) best = Math.Max(best, y.Value * .6 * Rare(y.Key));
                if (best > 0) { s += best; hits++; }
            }
            return s * hits / q.Count / (1 + Math.Log(1 + w.Count) / 20); // more of the question, and a shorter tool, come first; Central prefers /notices over /notices/{id}/reminders
        }
        return [.. _items.Select(i => (i.Item, Score: Score(i.Weight) * i.Central)).Where(x => x.Score > 0).OrderByDescending(x => x.Score).Take(max)];
    }
    private double Rare(string w) => Math.Log(1 + (double)_items.Count / (1 + _in.GetValueOrDefault(w)));

    private static IEnumerable<string> Words(string? text) => text is null ? [] : Naming.Snake(text.Length > 2000 ? text[..2000] : text).Split(['_', ' ', '\n', '.', ',', '/', '-', '?', '!', ':', ';', '(', ')', '\'', '"'], StringSplitOptions.RemoveEmptyEntries).Where(w => w.Length > 1 && !Empty.Contains(w)).Select(Stem);
    private static string Stem(string w)
    {
        if (w.Length > 4 && w.EndsWith("ies", StringComparison.Ordinal)) return w[..^3] + "y"; if (w.Length > 5 && w.EndsWith("ing", StringComparison.Ordinal)) w = w[..^3]; else if (w.Length > 4 && w.EndsWith("ed", StringComparison.Ordinal)) w = w[..^2];
        if (w.Length > 3 && w.EndsWith('s') && !w.EndsWith("ss", StringComparison.Ordinal) && !w.EndsWith("us", StringComparison.Ordinal)) w = w[..^1]; return w.Length > 4 && w.EndsWith('e') ? w[..^1] : w;
    }
}

public static class ToolSearch
{
    private static IEnumerable<string> Inputs(JsonElement schema) => schema.ValueKind == JsonValueKind.Object && schema.TryGetProperty("properties", out var p) && p.ValueKind == JsonValueKind.Object ? p.EnumerateObject().Select(x => x.Name).Take(40) : [];
    public static ToolSearch<ToolDefinition> Of(IEnumerable<ToolDefinition> tools) => new(tools.Select(t => (t, t.Name, (string?)t.Title, (string?)t.Description, Inputs(t.InputSchema), t.Request.PathTemplate)));
    public static ToolSearch<ToolInfo> Of(IEnumerable<ToolInfo> tools) => new(tools.Select(t => (t, t.Name, (string?)t.Title, (string?)$"{t.Choices.Description ?? t.Operation.Summary} {t.Operation.Description} {string.Join(' ', t.Operation.Tags)}", t.Operation.Parameters.Select(p => p.Name), t.Operation.Path)));
}
