using EffortlessMCP.Features.Organizations.Contracts;
using EffortlessMCP.Features.ToolRegistry.Contracts;
using Microsoft.AspNetCore.Mvc;

namespace EffortlessMCP.Pages.Env;

public sealed class ReadinessModel(OrganizationService o, CatalogueService catalogue, ToolTests tests) : EnvPage(o)
{
    public ReadinessReport Report { get; private set; } = null!;
    public IReadOnlyList<QuestionResult> Questions { get; private set; } = [];
    public IReadOnlyList<ModelAnswer>? Answers { get; private set; }
    public string? Text { get; private set; }
    public string? Expected { get; private set; }
    public bool CanAsk => tests.CanAskClaude;
    public string ModelName => tests.Model;
    protected override async Task LoadAsync() { Report = Readiness.Of((await catalogue.ToolsAsync(Actor.OrganizationId, Env.Id, new(), null, 1000, Ct)).Tools, Env.Rules); Questions = await tests.CheckAsync(Actor, Env, Ct); }
    public Task<IActionResult> OnPostAddAsync(string? text, string? expected) { Text = text; Expected = expected; return Do(async () => { await tests.AddAsync(Actor, Env, text, expected, Ct); return "Added."; }, "text"); }
    public Task<IActionResult> OnPostDeleteAsync(string id) => Do(async () => { await tests.DeleteAsync(Actor, Env, id, Ct); return "Deleted."; });
    public Task<IActionResult> OnPostAskAsync() => Show(async () => Answers = await tests.AskClaudeAsync(Actor, Env, Ct));
}
