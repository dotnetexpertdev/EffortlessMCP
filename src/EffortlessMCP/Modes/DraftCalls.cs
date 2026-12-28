using EffortlessMCP.Features.Credentials.Contracts;
using EffortlessMCP.Features.McpRuntime.Contracts;
using EffortlessMCP.Features.Observability.Contracts;
using EffortlessMCP.Features.Organizations.Contracts;
using EffortlessMCP.Features.RuntimeFleet.Contracts;
using EffortlessMCP.Features.Security.Contracts;
using EffortlessMCP.Features.ToolRegistry.Contracts;
using EffortlessMCP.Shared;
using EffortlessMCP.Shared.Data;

namespace EffortlessMCP.Modes;

/// <summary>Real calls from the portal and the management API, with the draft of one tool. They pass the same checks as a call from an AI host.</summary>
public sealed class DraftCalls(CatalogueService catalogue, HostedCatalogue hosted, CallPipeline pipeline, CredentialTester tester, Vault vault, ILogger<DraftCalls> log)
{
    private async Task<(Snapshot Snapshot, IAccessView Access, ToolDefinition Tool, ToolInfo Info)> PrepareAsync(Actor a, EnvironmentInfo env, string toolId, CredentialPlacement? proposed, CancellationToken ct)
    {
        Permissions.Demand(a, Act.Test, env.Type); if (env.Delivery != "hosted") throw new CodedException("CONFLICT", "This environment runs on your own computer. Test it there."); hosted.Know(env);
        var info = await catalogue.ToolAsync(a.OrganizationId, toolId, ct); if (info.EnvironmentId != env.Id) throw Tenancy.NotFound(); var (tool, dest, cred) = await catalogue.DefinitionAsync(a.OrganizationId, toolId, ct);
        if (info.State == "Disabled") throw new CodedException("TOOL_UNAVAILABLE", "This tool is disabled, also for tests.", "Allow it again first."); if ((await catalogue.DestinationsAsync(a.OrganizationId, env.Id, ct)).Any(d => d.Id == dest.Id && d.Withdrawn)) throw new CodedException("TOOL_UNAVAILABLE", "This API's address is withdrawn, also for tests.", "Set the address again first.");
        if (proposed is not null) { if (proposed.DestinationId != dest.Id) throw new CodedException("INPUT_INVALID", "Choose a tool of the same API."); if (tool.Auth.Mode != "none") tool = tool with { Auth = tool.Auth with { Mode = "service", CredentialRef = proposed.Ref } }; cred = proposed; }
        var release = new CatalogueRelease(CatalogueRelease.CurrentSchema, env.OrganizationSlug, env.ProjectSlug, env.Slug, 0, [dest], cred is null ? [] : [cred], env.Policy, [tool]);
        return (Snapshot.Compile(release), new AccessView(new("", "", "", env.Disabled, [], new Dictionary<string, int>(), [], [], 0, "", [])), tool, info);
    }

    public async Task<CallOutcome> CallAsync(Actor a, EnvironmentInfo env, string toolId, System.Text.Json.JsonElement args, CancellationToken ct)
    {
        var (snapshot, access, tool, _) = await PrepareAsync(a, env, toolId, null, ct);
        return await pipeline.RunAsync(new() { Snapshot = snapshot, Access = access, Principal = new("portal:" + a.Id, "user", tool.Scopes.ToHashSet(), (tool.Groups ?? []).ToHashSet()), CorrelationId = Ids.New("cor"), Origin = "test", Accepted = DateTimeOffset.UtcNow }, tool.Name, args, ct);
    }

    /// <summary>Tries a stored credential, or one that is not stored yet. Only the result for a stored one is kept.</summary>
    public async Task<CredentialVerdict> TestCredentialAsync(Actor a, EnvironmentInfo env, string name, string toolId, System.Text.Json.JsonElement? args, string? expect, (CredentialPlacement Place, StoredCredential Value)? candidate, CancellationToken ct)
    {
        Permissions.Demand(a, Act.SetCredential, env.Type); var (snapshot, access, tool, info) = await PrepareAsync(a, env, toolId, candidate?.Place, ct);
        if (info.State != "Approved") throw new CodedException("INPUT_INVALID", $"'{tool.Name}' is not approved.", "Choose an approved tool that only reads.");
        var asked = DateTimeOffset.UtcNow; var v = await tester.RunAsync(snapshot, access, name, new(tool.Name, args, string.IsNullOrWhiteSpace(expect) ? null : expect.Trim()), candidate?.Value, "portal:" + a.Id, ct);
        if (candidate is null) await vault.NoteCheckAsync(a.OrganizationId, env.Id, name, v.Result, v.Code, v.Message, tool.Name, a.Id, asked, ct);
        log.Audited("credential.test." + v.Result, name, a.Id, a.OrganizationId); return v;
    }
}
