using EffortlessMCP.Features.Guard.Contracts;
using EffortlessMCP.Features.Organizations.Contracts;
using EffortlessMCP.Features.ToolRegistry.Contracts;
using Microsoft.AspNetCore.Mvc;

namespace EffortlessMCP.Pages.Env;

public sealed class ApprovalsModel(OrganizationService o, GuardService guard, CatalogueService catalogue) : EnvPage(o)
{
    public IReadOnlyList<WaitingCall> Waiting { get; private set; } = [];
    public IReadOnlyList<DecidedCall> Decided { get; private set; } = [];
    private Dictionary<string, string> _titles = [];
    public string Title(string tool) => _titles.GetValueOrDefault(tool, tool);
    protected override async Task LoadAsync()
    {
        if (!May(Act.DecideCalls)) return; (Waiting, Decided) = await guard.ApprovalsAsync(Actor, Env, Ct);
        if (Waiting.Count + Decided.Count > 0) _titles = (await catalogue.ToolsAsync(Actor.OrganizationId, Env.Id, new(), null, 2000, Ct)).Tools.DistinctBy(t => t.Name).ToDictionary(t => t.Name, t => t.Title);
    }
    public async Task<IActionResult> OnGetCountAsync() => new JsonResult(new { waiting = await guard.WaitingCountAsync(Actor, Env, Ct) });
    /// <summary>What is sent, as names and values. The exact request is always shown as well, because only that is complete.</summary>
    public static IReadOnlyList<(string Name, string Value)> Values(ShownRequest r)
    {
        var list = new List<(string, string)>(); var q = r.Address.IndexOf('?', StringComparison.Ordinal);
        if (q >= 0) foreach (var (k, v) in Microsoft.AspNetCore.WebUtilities.QueryHelpers.ParseQuery(r.Address[q..])) list.Add((k, v.ToString()));
        if (r.Body is { Length: > 0 } b) try { using var d = System.Text.Json.JsonDocument.Parse(b); if (d.RootElement.ValueKind == System.Text.Json.JsonValueKind.Object) foreach (var p in d.RootElement.EnumerateObject()) list.Add((p.Name, p.Value.ToString())); } catch (System.Text.Json.JsonException) { }
        return [.. list.Take(40).Select(x => (x.Item1, x.Item2.Length > 300 ? x.Item2[..300] + "..." : x.Item2))];
    }
    public Task<IActionResult> OnPostDecideAsync(string id, bool allow) => Do(async () => { await guard.DecideAsync(Actor, Env, id, allow, Ct); return allow ? "Allowed, this one time. If your AI has stopped waiting, tell it to try again within 10 minutes." : "Refused. Nothing was sent."; });
}
