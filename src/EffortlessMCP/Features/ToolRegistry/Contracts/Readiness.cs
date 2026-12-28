using System.Text.Json;
using EffortlessMCP.Features.ApiSources.Contracts;
using EffortlessMCP.Features.Guard.Contracts;

namespace EffortlessMCP.Features.ToolRegistry.Contracts;

public sealed record ToolScore(ToolInfo Tool, int Points, IReadOnlyList<(int Lost, string Problem, string Fix)> Findings);
public sealed record ReadinessReport(int Points, IReadOnlyList<ToolScore> Tools, IReadOnlyList<(string Problem, string Fix)> General)
{
    public string Grade => Points switch { >= 90 => "A", >= 80 => "B", >= 70 => "C", >= 60 => "D", _ => "E" };
}

/// <summary>Says how well an AI can understand and safely use the tools. Fixed rules, so the same tools always get the same score.</summary>
public static class Readiness
{
    public static ReadinessReport Of(IReadOnlyList<ToolInfo> all, GuardSettings rules)
    {
        var tools = all.Where(t => t.State == "Approved").ToList(); if (tools.Count == 0) tools = [.. all.Where(t => t.State != "Disabled")];
        var texts = tools.GroupBy(Text, StringComparer.OrdinalIgnoreCase).Where(g => g.Key.Length > 0 && g.Count() > 1).ToDictionary(g => g.Key, g => g.Count(), StringComparer.OrdinalIgnoreCase);
        var scores = tools.Select(t => Score(t, texts)).OrderBy(s => s.Points).ThenBy(s => s.Tool.Name, StringComparer.Ordinal).ToList(); var general = new List<(string, string)>(); var points = scores.Count == 0 ? 0 : (int)Math.Round(scores.Average(s => s.Points));
        if (tools.Count > GuardSettings.ManyTools && rules.ToolSearch == "off") { points -= 10; general.Add(($"{tools.Count} tools are offered in one list. An AI chooses worse from a long list.", "Offer fewer tools, or switch on the tool search under Settings.")); }
        if (rules.Approvals == "off" && tools.Any(t => !Risk.IsRead(t.Risk))) { points -= 10; general.Add(("The AI can change data without asking a person.", "Switch on approvals under Settings.")); }
        return new(Math.Max(0, points), scores, general);
    }
    private static string Text(ToolInfo t) => (t.Choices.Description ?? t.Operation.Summary ?? t.Operation.Description ?? "").Trim();

    private static ToolScore Score(ToolInfo t, Dictionary<string, int> texts)
    {
        var f = new List<(int, string, string)>(); var op = t.Operation; var text = (t.Choices.Description ?? $"{op.Summary} {op.Description}").Trim();
        if (text.Length == 0) f.Add((35, "Nothing says what it does.", "Write a description on the page of the tool.")); else if (text.Length < 20) f.Add((20, "The description is very short.", "Say what it returns and when to use it."));
        if (texts.TryGetValue(Text(t), out var n)) f.Add((20, $"{n} tools have this same description.", "Say how it differs from the others."));
        if (t.NameNote is not null || t.Name.Length > 50) f.Add((10, "The name is long or was made unique with a suffix.", "Give the operation a clear operationId in the API."));
        var inputs = op.Parameters.Select(p => (p.Name, Said: !string.IsNullOrWhiteSpace(p.Description))).ToList();
        if (op.Body is { } b) inputs.AddRange(Importer.Fields(b.Schema).Select(p => (p.Name, p.Value.ValueKind == JsonValueKind.Object && p.Value.TryGetProperty("description", out _))));
        var silent = inputs.Where(i => !i.Said && !i.Name.Equals("id", StringComparison.OrdinalIgnoreCase)).Select(i => i.Name).ToList(); if (silent.Count > 0) f.Add(((int)Math.Ceiling(15.0 * silent.Count / inputs.Count), $"{silent.Count} of {inputs.Count} inputs are not explained: {string.Join(", ", silent.Take(5))}{(silent.Count > 5 ? "..." : "")}.", "Describe them in the API's own description."));
        if (inputs.Count > 20) f.Add((5, $"It has {inputs.Count} inputs.", "Leave out what an AI does not need."));
        if (!op.Responses.Any(r => r.Status.StartsWith('2') && (r.Schema is not null || r.Status == "204"))) f.Add((10, "The API does not describe the answer.", "Describe the successful answer in the API's own description."));
        if (op.Deprecated) f.Add((15, "The API calls it outdated.", "Offer the newer operation instead."));
        if (t.Risk == Risk.Unknown) f.Add((20, "It is not clear whether it changes data.", "Set its risk class on the page of the tool."));
        if (t.Suspicious.Count > 0) f.Add((30, "Its text looks like instructions to an AI.", "Check the text, and write your own description."));
        return new(t, Math.Max(0, 100 - f.Sum(x => x.Item1)), f);
    }
}
