using System.Text.Json;
using Anthropic;
using Anthropic.Exceptions;
using Anthropic.Models.Beta.Messages;
using EffortlessMCP.Features.Guard.Data;
using EffortlessMCP.Features.Observability.Contracts;
using EffortlessMCP.Features.Organizations.Contracts;
using EffortlessMCP.Shared;
using EffortlessMCP.Shared.Data;
using Microsoft.EntityFrameworkCore;

namespace EffortlessMCP.Features.ToolRegistry.Contracts;

/// <param name="Place">Where the word search ranks the expected tool. 0: not among the first eight.</param>
public sealed record QuestionResult(string Id, string Text, string Expected, bool Exists, int Place, IReadOnlyList<string> Found);
public sealed record ModelAnswer(string QuestionId, string? Picked, string? Problem);
/// <summary>The account that pays for questions to a model. Null: only the built-in check is offered.</summary>
public sealed record ModelAccount(string? Key, string Model);

/// <summary>Sample questions and the tool that should answer each. Checked for free with the built-in search and, when a person asks for it, with Claude.</summary>
public sealed class ToolTests(Tenancy tenancy, CatalogueService catalogue, OrganizationService organizations, ModelAccount account, TimeProvider time, ILogger<ToolTests> log)
{
    public const int Max = 50, PerRun = 10;
    public bool CanAskClaude => account.Key is not null;
    public string Model => account.Model;

    public Task AddAsync(Actor a, EnvironmentInfo env, string? text, string? expected, CancellationToken ct) => tenancy.RunAsync(a.OrganizationId, async db =>
    {
        Permissions.Demand(a, Act.EditDraft, env.Type); text = UntrustedText.Clean(text?.Trim() ?? "", 300).Text; if (text.Length < 5) throw new CodedException("INPUT_INVALID", "Write a question as a person would ask it."); expected = expected?.Trim() ?? "";
        if (!await db.Set<Data.ToolRow>().AnyAsync(t => t.OrganizationId == a.OrganizationId && t.EnvironmentId == env.Id && t.Name == expected && t.State != "Removed", ct)) throw new CodedException("INPUT_INVALID", "There is no tool with this name here.");
        if (await db.Set<QuestionRow>().CountAsync(q => q.OrganizationId == a.OrganizationId && q.EnvironmentId == env.Id, ct) >= Max) throw new CodedException("CONFLICT", $"There are {Max} questions already.", "Delete one first.");
        db.Add(new QuestionRow { OrganizationId = a.OrganizationId, Id = Ids.New("qst"), EnvironmentId = env.Id, Text = text, Expected = expected, CreatedBy = a.Id, CreatedAt = time.GetUtcNow() });
    }, ct);
    public Task DeleteAsync(Actor a, EnvironmentInfo env, string id, CancellationToken ct) { Permissions.Demand(a, Act.EditDraft, env.Type); return tenancy.RunAsync(a.OrganizationId, db => db.Set<QuestionRow>().Where(q => q.OrganizationId == a.OrganizationId && q.EnvironmentId == env.Id && q.Id == id).ExecuteDeleteAsync(ct), ct); }

    private Task<List<QuestionRow>> RowsAsync(Actor a, EnvironmentInfo env, CancellationToken ct) => tenancy.RunAsync(a.OrganizationId, db => db.Set<QuestionRow>().AsNoTracking().Where(q => q.OrganizationId == a.OrganizationId && q.EnvironmentId == env.Id).OrderBy(q => q.CreatedAt).ToListAsync(ct), ct);
    private async Task<List<ToolInfo>> OfferedAsync(Actor a, EnvironmentInfo env, CancellationToken ct) => [.. (await catalogue.ToolsAsync(a.OrganizationId, env.Id, new(State: "Approved"), null, 1000, ct)).Tools];

    public async Task<IReadOnlyList<QuestionResult>> CheckAsync(Actor a, EnvironmentInfo env, CancellationToken ct)
    {
        Permissions.Demand(a, Act.View, env.Type); var rows = await RowsAsync(a, env, ct); if (rows.Count == 0) return []; var tools = await OfferedAsync(a, env, ct); var search = ToolSearch.Of(tools);
        return [.. rows.Select(q => { var found = search.Find(q.Text, 8).Select(x => x.Item.Name).ToList(); return new QuestionResult(q.Id, q.Text, q.Expected, tools.Any(t => t.Name == q.Expected), found.IndexOf(q.Expected) + 1, found); })];
    }

    /// <summary>Sends the questions with the names, descriptions and inputs of tools to Anthropic. No tool is run and no data of the API is sent.</summary>
    public async Task<IReadOnlyList<ModelAnswer>> AskClaudeAsync(Actor a, EnvironmentInfo env, CancellationToken ct)
    {
        Permissions.Demand(a, Act.EditDraft, env.Type); if (account.Key is null) throw new CodedException("INPUT_INVALID", "This server has no key for Claude."); _ = await organizations.EnvironmentAsync(a.OrganizationId, env.Id, ct);
        var tools = await OfferedAsync(a, env, ct); if (tools.Count == 0) throw new CodedException("INPUT_INVALID", "Approve some tools first."); var search = ToolSearch.Of(tools); var rows = (await RowsAsync(a, env, ct)).Take(PerRun).ToList(); log.Audited("questions.ask-claude", $"{rows.Count} questions", a.Id, a.OrganizationId);
        using var client = new AnthropicClient { ApiKey = account.Key, MaxRetries = 1, Timeout = TimeSpan.FromSeconds(60) }; var answers = new List<ModelAnswer>();
        foreach (var q in rows)
        {
            // A long list is cut the way the tool search does it, so the test fits what an AI host sees.
            var offered = env.Rules.Searches(tools.Count) || tools.Count > 100 ? [.. search.Find(q.Text, 20).Select(x => x.Item)] : tools; if (offered.Count == 0) { answers.Add(new(q.Id, null, "The search found no tool.")); continue; }
            var definitions = new List<BetaToolUnion>(); foreach (var t in offered) { var d = (await catalogue.DefinitionAsync(a.OrganizationId, t.Id, ct)).Tool; definitions.Add(new BetaTool { Name = d.Name, Description = d.Description, InputSchema = InputSchema.FromRawUnchecked(d.InputSchema.EnumerateObject().ToDictionary(p => p.Name, p => p.Value)) }); }
            try
            {
                var r = await client.Beta.Messages.Create(new MessageCreateParams
                {
                    Model = account.Model, MaxTokens = 4000, OutputConfig = new BetaOutputConfig { Effort = Effort.Low }, Betas = ["server-side-fallback-2026-07-01"], Fallbacks = new Default(), Tools = definitions,
                    System = "This is a test of tool selection. Call the one tool that fits the user's request best. If a needed input is missing, make up a plausible value. Do not ask questions.", Messages = [new BetaUserMessageParam { Content = q.Text }],
                }, ct);
                string? picked = null; foreach (var block in r.Content) if (block.TryPickToolUse(out var use)) { picked = use.Name; break; }
                answers.Add(new(q.Id, picked, r.StopReason?.Raw() == "refusal" ? "Claude declined this question." : picked is null ? "Claude chose no tool." : null));
            }
            catch (AnthropicApiException e) { throw new CodedException("BACKEND_UNAVAILABLE", $"Claude could not be asked (status {(int)e.StatusCode}).", "Check the key, the credit of the account and the model name."); }
            catch (AnthropicException) { throw new CodedException("BACKEND_UNAVAILABLE", "Claude cannot be reached.", "Try again later."); }
        }
        return answers;
    }
}
