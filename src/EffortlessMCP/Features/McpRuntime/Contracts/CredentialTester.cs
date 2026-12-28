using System.Text.Json;
using EffortlessMCP.Features.Credentials.Contracts;
using EffortlessMCP.Features.HttpExecution.Contracts;
using EffortlessMCP.Features.Observability.Contracts;
using EffortlessMCP.Features.Security.Contracts;
using EffortlessMCP.Features.ToolRegistry.Contracts;
using EffortlessMCP.Shared;

namespace EffortlessMCP.Features.McpRuntime.Contracts;

/// <param name="Result"><c>accepted</c>, <c>rejected</c> (the API refused it), <c>unreachable</c> (nothing was learned about it) or <c>unproven</c> (the API answered, but not in a way that proves it).</param>
public sealed record CredentialVerdict(string Result, string? Code, string Message, string Tool) { public bool Ok => Result == "accepted"; }
/// <param name="Expect">JSON Pointer to a field that only a signed-in caller receives. Many APIs answer 200 with an error inside.</param>
public sealed record CredentialTrial(string Tool, JsonElement? Arguments, string? Expect);

/// <summary>Tries an API credential with one approved read. The call passes the same checks as any other.</summary>
public sealed class CredentialTester(IPolicyPoint policy, ICallLimiter limiter, ICredentialSource stored, HttpExecutor executor, IInvocationSink sink, TimeProvider time, ILogger<CallPipeline> log)
{
    /// <param name="candidate">A secret that is not stored yet, or null for the stored one.</param>
    public async Task<CredentialVerdict> RunAsync(Snapshot snapshot, IAccessView access, string reference, CredentialTrial trial, StoredCredential? candidate, string actor, CancellationToken ct)
    {
        if (!snapshot.ByName.TryGetValue(trial.Tool, out var tool) || !Risk.IsRead(tool.Definition.Risk)) throw new CodedException("INPUT_INVALID", $"'{UntrustedText.Clean(trial.Tool, 64).Text}' is not an approved tool that only reads.", "Choose an approved read tool.");
        if (tool.Definition.Auth.CredentialRef != reference) throw new CodedException("INPUT_INVALID", $"'{trial.Tool}' does not use the credential '{UntrustedText.Clean(reference, 64).Text}'.", "Choose a tool that uses it.");
        if (trial.Expect is { } e && !JsonText.IsPointer(e)) throw new CodedException("INPUT_INVALID", "The expected field must be a JSON Pointer, for example /items/0/id.");
        var args = trial.Arguments ?? JsonText.Element(new { }); if (args.ValueKind != JsonValueKind.Object) throw new CodedException("INPUT_INVALID", "The inputs are not a JSON object.");
        var d = tool.Definition; var pipeline = new CallPipeline(policy, limiter, candidate is null ? stored : new Candidate(candidate), executor, sink, time, log);
        var o = await pipeline.RunAsync(new() { Snapshot = snapshot, Access = access, Principal = new(actor, "user", d.Scopes.ToHashSet(StringComparer.Ordinal), (d.Groups ?? []).ToHashSet(StringComparer.Ordinal)), CorrelationId = Ids.New("cor"), Origin = "test", Accepted = time.GetUtcNow() }, trial.Tool, args, ct);
        return Judge(o, trial);
    }

    public static CredentialVerdict Judge(CallOutcome o, CredentialTrial trial)
    {
        CredentialVerdict V(string result, string message, string? code = null) => new(result, code ?? o.Code, message, trial.Tool);
        if (o.Code is null)
        {
            if (trial.Expect is not { } p) return V("accepted", $"The API answered with status {o.Execution!.Status}. Some APIs do that for a wrong key as well. To be sure, name a field that only a correct sign-in returns.");
            return o.Structured is { } s && s.TryGetProperty("data", out var data) && JsonText.At(data, p) is { ValueKind: not (JsonValueKind.Null or JsonValueKind.Undefined) }
                ? V("accepted", $"The API accepted the credential and returned {p}.") : V("unproven", $"The API answered with status {o.Execution!.Status}, but without {p}. That does not prove that the credential works.", "RESPONSE_INVALID");
        }
        return o.Code switch
        {
            "CREDENTIAL_REJECTED" => V("rejected", "The API refused the credential. Check it with the API's owner and enter it again."),
            "BACKEND_ERROR" when o.Execution?.Status == 403 => V("rejected", "The API does not let this credential read here (status 403). Check its rights with the API's owner.", "CREDENTIAL_REJECTED"),
            "CREDENTIAL_REQUIRED" => V("rejected", "No credential is stored for this address."),
            "BACKEND_UNAVAILABLE" or "BACKEND_TIMEOUT" or "EGRESS_BLOCKED" => V("unreachable", $"The API could not be reached, so nothing is known about the credential. Do not replace it because of this. {First(o.Text)}"),
            _ => V("unproven", $"The test call did not succeed for another reason, so nothing is known about the credential. {First(o.Text)}"),
        };
        static string First(string t) => t.Split('\n')[0];
    }

    private sealed class Candidate(StoredCredential c) : ICredentialSource
    {
        public ValueTask<StoredCredential?> GetAsync(string organization, string project, string environment, string reference, CredentialUse use, CancellationToken ct) { use.Require(reference, null); return new(new StoredCredential(new Secret(c.Value.Reveal()), c.Origin)); }
        public ValueTask<bool> IsSetAsync(string organization, string project, string environment, string reference, CancellationToken ct) => new(true);
    }
}
