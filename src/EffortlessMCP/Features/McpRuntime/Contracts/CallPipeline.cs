using System.Diagnostics;
using System.Globalization;
using System.Numerics;
using System.Text.Json;
using System.Text.Json.Nodes;
using EffortlessMCP.Features.Credentials.Contracts;
using EffortlessMCP.Features.Guard.Contracts;
using EffortlessMCP.Features.HttpExecution.Contracts;
using EffortlessMCP.Features.Observability.Contracts;
using EffortlessMCP.Features.Security.Contracts;
using EffortlessMCP.Features.ToolRegistry.Contracts;
using EffortlessMCP.Shared;

namespace EffortlessMCP.Features.McpRuntime.Contracts;

/// <summary>One accepted request: the release and access limits it started with, and who is calling.</summary>
public sealed class CallScope
{
    public Snapshot Snapshot { get; set; } = null!;
    public IAccessView Access { get; set; } = null!;
    public Func<IAccessView?>? Now { get; set; }
    public Principal Principal { get; set; } = null!;
    public string CorrelationId { get; set; } = "";
    public bool PublicView { get; set; }
    public string Origin { get; set; } = "mcp";
    /// <summary>The request asks for a stream of news. Its last message has to name that request.</summary>
    public bool Listening { get; set; }
    public DateTimeOffset Accepted { get; set; }
    /// <summary>The address asks for a search instead of the whole list, or for the whole list. Null: as the environment is set.</summary>
    public bool? Search { get; set; }
    /// <summary>The person who allowed this call.</summary>
    public string? ApprovedBy { get; set; }
}

/// <param name="Hidden">The tool does not exist for this caller. The endpoint answers with a protocol error.</param>
public sealed record CallOutcome(bool Hidden, string? Code, string Text, JsonElement? Structured, string? Warning = null, ExecutionResult? Execution = null, IReadOnlyList<string>? Scopes = null)
{
    public bool IsError => Code is not null;
}

/// <summary>The only path from a request to a backend. MCP calls and tests in the portal both use it.</summary>
public sealed class CallPipeline(IPolicyPoint policy, ICallLimiter limiter, ICredentialSource credentials, HttpExecutor executor, IInvocationSink sink, TimeProvider time, ILogger<CallPipeline> log, IArgumentCapture? capture = null, ICallGuard? guard = null)
{
    public const int MaxResult = 100_000;
    /// <summary>One text for every tool a caller cannot see, so that nothing can be learned from it.</summary>
    public const string UnknownTool = "Unknown tool.";

    public async Task<CallOutcome> RunAsync(CallScope s, string name, JsonElement arguments, CancellationToken ct)
    {
        using var span = Telemetry.Source.StartActivity("tools/call"); span?.SetTag("effortlessmcp.correlation_id", s.CorrelationId);
        var start = Stopwatch.GetTimestamp(); CompiledTool? tool = null; CallOutcome o; long backend = 0;
        try { tool = s.Snapshot.ByName.GetValueOrDefault(name); (o, backend) = await RunCoreAsync(s, tool, arguments, ct); }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { o = Fail(s, "CANCELLED", "The caller cancelled the call. Nothing was sent.", null); }
        catch (CodedException e) { o = Fail(s, e.Code, e.Message, e.Next); }
        catch (Exception e) { log.InternalError(s.CorrelationId, e.GetType().Name + " at " + (e.StackTrace?.Split('\n').FirstOrDefault()?.Trim().Split(" in ")[0] ?? "?")); o = Fail(s, "BACKEND_ERROR", "EffortlessMCP could not finish the call because of an internal error.", "Try again. If it happens again, report the reference."); }
        var ms = Stopwatch.GetElapsedTime(start).TotalMilliseconds; var outcome = o.Hidden ? "hidden" : o.Code switch { null => "ok", "OUTCOME_UNKNOWN" => "unknown", "CANCELLED" => "cancelled", _ => "error" };
        if (!o.Hidden && tool is not null)
        {
            var d = tool.Definition; var r = s.Snapshot.Release;
            try
            {
            log.Call(s.CorrelationId, outcome, o.Code, d.ToolId, r.Number, o.Execution?.Status, o.Execution?.Attempts ?? 0, (long)ms, s.Origin);
            sink.Record(new(s.CorrelationId, s.Accepted, r.Organization, r.Project, r.Environment, r.Number, d.ToolId, d.Name, s.Principal.Id, s.Principal.Kind, s.Origin, outcome, o.Code, o.Execution?.Status, o.Execution?.Attempts ?? 0, (long)ms, o.Execution?.SentAt, d.Risk, s.ApprovedBy));
            if (capture?.Wanted(s.Snapshot.Key) is { } hide) capture.Keep(s.Snapshot.Key, s.CorrelationId, d.Name, ArgumentRedactor.Clean(d, arguments, hide));
            }
            catch (Exception) { log.EventLost(s.CorrelationId); } // the call is done; only its record is lost
        }
        var tags = new TagList { { "outcome", outcome }, { "code", o.Code ?? "none" }, { "risk", tool is null || o.Hidden ? "none" : tool.Definition.Risk }, { "status_class", o.Execution?.Status is { } st ? $"{st / 100}xx" : "none" } };
        Telemetry.Calls.Add(1, tags); Telemetry.Duration.Record(ms, tags); if (backend > 0) Telemetry.Overhead.Record(ms - Stopwatch.GetElapsedTime(0, backend).TotalMilliseconds);
        return o;
    }

    private async Task<(CallOutcome, long)> RunCoreAsync(CallScope s, CompiledTool? tool, JsonElement args, CancellationToken ct)
    {
        var r = s.Snapshot.Release; var env = s.Snapshot.Key;
        if (limiter.Count(env, s.Principal.Id, s.Principal.IsAnonymous, r.Policy.CallsPerPrincipal, r.Policy.CallsPerEnvironment) is { } wait) return (Fail(s, "RATE_LIMITED", "Too many calls in the last minute.", $"Wait {wait} seconds and try again."), 0);
        using var slot = await limiter.EnterEnvironmentAsync(env, r.Policy.InFlight, ct);
        if (slot is null) return (Fail(s, "RATE_LIMITED", "Too many calls are running at the same time.", "Wait 1 second and try again."), 0);

        PolicyResult decision;
        using (Telemetry.Source.StartActivity("policy"))
            try { decision = await policy.DecideAsync(new(s.Principal, r, tool?.Definition, s.Access, s.CorrelationId, s.Origin, s.PublicView, s.Now), ct).AsTask().WaitAsync(TimeSpan.FromMilliseconds(250), time, ct); }
            catch (Exception e) when (e is not OperationCanceledException || !ct.IsCancellationRequested) { decision = new(Verdict.Denied, "policy-error"); }
        Telemetry.Decisions.Add(1, new KeyValuePair<string, object?>("reason", decision.Reason));
        if (decision.Verdict != Verdict.Allow || decision.Decision is null)
        {
            log.Denied(s.CorrelationId, decision.Reason, env, decision.Verdict == Verdict.Hidden ? null : tool?.Definition.ToolId);
            return (decision.Verdict switch
            {
                Verdict.Hidden => new(true, "TOOL_UNAVAILABLE", UnknownTool, null),
                Verdict.Unavailable => Fail(s, "TOOL_UNAVAILABLE", "The tool is switched off at the moment.", "Ask the administrator."),
                Verdict.ScopeMissing => Fail(s, "SCOPE_INSUFFICIENT", "Your sign-in does not include a permission this tool needs.", "Sign in again and allow it.") with { Scopes = decision.MissingScopes },
                _ => Fail(s, "POLICY_DENIED", "This call is not allowed.", "Ask the administrator."),
            }, 0);
        }

        var d = tool!.Definition; SchemaValidator.Outcome check;
        using (Telemetry.Source.StartActivity("validate")) check = tool.Input.Check(args);
        if (!check.Ok) return (Fail(s, "INPUT_INVALID", "The values do not match what the tool expects. " + string.Join("; ", check.Problems), "Correct these values and try again."), 0);
        if (!s.Snapshot.Destinations.TryGetValue(d.Request.DestinationId, out var destination)) return (Fail(s, "TOOL_UNAVAILABLE", "The tool's API address was withdrawn.", "Ask the administrator."), 0);
        var request = RequestBuilder.Build(d, destination, args, check.Digits, s.CorrelationId);

        var rules = guard?.Settings(env) ?? GuardSettings.None; var person = rules.PerUser && d.Auth.Mode == "service" ? guard!.PersonOf(env, s.Principal.Id) : null;
        if (rules.PerUser && d.Auth.Mode == "service" && person is null) return (Fail(s, "CREDENTIAL_REQUIRED", "Here each person uses their own API account, and this access key belongs to nobody. Nothing was sent.", $"Make a personal key: {guard!.Link(env, "me")}"), 0);
        // A person who tries a tool in the portal is already deciding about it.
        if (s.Origin != "test" && rules.Asks(d.Risk))
        {
            GuardAnswer answer; using (Telemetry.Source.StartActivity("approval")) answer = await guard!.AskAsync(env, d, s.Principal, request, ct); var link = guard.Link(env, "approvals");
            if (answer.State == "denied") return (Fail(s, "APPROVAL_DENIED", "A person looked at this call and refused it. Nothing was sent.", "Do not try it again. Ask the user what they want instead."), 0);
            if (answer.State == "full") return (Fail(s, "RATE_LIMITED", "Too many calls are waiting for a person. Nothing was sent.", $"Ask the user to decide about them: {link}"), 0);
            if (answer.State != "approved") return (Fail(s, "APPROVAL_REQUIRED", "A person must allow this call first. Nothing was sent.", $"Ask the user to open {link} and decide. After that, call the tool again with exactly the same values."), 0);
            s.ApprovedBy = answer.By; s.Accepted = time.GetUtcNow(); // the time that a person needed does not count
        }

        var deadline = s.Accepted.AddSeconds(d.TimeoutSeconds); CredentialPlacement? place = null; StoredCredential? credential = null;
        if (d.Auth.Mode == "service")
            using (Telemetry.Source.StartActivity("credential"))
            {
                place = r.Credentials.FirstOrDefault(c => c.Ref == d.Auth.CredentialRef);
                try { credential = await credentials.GetAsync(r.Organization, r.Project, r.Environment, d.Auth.CredentialRef!, new(CredentialPurpose.BackendCall, destination.Origin, person), ct).AsTask().WaitAsync(deadline - time.GetUtcNow() is var left && left > TimeSpan.Zero ? left : TimeSpan.Zero, time, ct); }
                catch (TimeoutException) { return (Fail(s, "BACKEND_TIMEOUT", "The API credential could not be read in time. Nothing was sent.", "Try again in a moment."), 0); }
                catch (CodedException e) when (e.Code is "CREDENTIAL_REJECTED" or "BACKEND_UNAVAILABLE" or "EGRESS_BLOCKED") { return (Fail(s, e.Code, e.Message + " Nothing was sent.", e.Next), 0); }
                catch (Exception e) when (e is not OperationCanceledException) { log.Denied(s.CorrelationId, "credential-store", env, d.ToolId); }
                if (credential is null && person is not null) return (Fail(s, "CREDENTIAL_REQUIRED", "You have not signed in to this API yet. Nothing was sent.", $"Sign in to it here: {guard!.Link(env, "me")}"), 0);
            }
        ExecutionResult x; var began = Stopwatch.GetTimestamp(); long spent;
        using (credential?.Value) using (Telemetry.Source.StartActivity("backend"))
        {
            try { x = await executor.ExecuteAsync(new(decision.Decision, r, d, request, place, credential, s.CorrelationId, deadline), ct); }
            catch (Exception e) when (e is not CodedException && Risk.IsRead(d.Risk) && !ct.IsCancellationRequested)
            { log.InternalError(s.CorrelationId, "call: " + e.GetType().Name); return (Fail(s, "BACKEND_ERROR", "EffortlessMCP failed while the request was on its way, so it may have reached the API.", "The tool is listed as one that only reads. If that is right, try again. If it happens again, report the reference."), Stopwatch.GetTimestamp() - began); }
            catch (Exception e) when (e is not CodedException && !Risk.IsRead(d.Risk)) // nobody knows how far it came, so this must not read like a call that can be repeated
            { log.InternalError(s.CorrelationId, "call: " + e.GetType().Name); return (Fail(s, "OUTCOME_UNKNOWN", "EffortlessMCP failed while the request was on its way. The action may have happened. Do not repeat this action until you have checked it.", "Check in the application itself, or ask its administrator."), Stopwatch.GetTimestamp() - began); }
            spent = Stopwatch.GetTimestamp() - began;
        }
        if (x.Code == "CREDENTIAL_REJECTED" && place is not null && credentials.Refused(r.Organization, r.Project, r.Environment, place.Ref, person)) x = x with { Message = "The API no longer accepted the sign-in. EffortlessMCP signs in again for the next call.", Next = "Call the tool once more. If it fails again, ask the administrator to check the API sign-in." };
        using (Telemetry.Source.StartActivity("response"))
            try { return (Respond(s, tool, x, request, args, rules), spent); }
            catch (Exception e) // the call is over, so an answer that cannot be handled must never read like a call that failed
            {
                log.InternalError(s.CorrelationId, "answer: " + e.GetType().Name); var write = !Risk.IsRead(d.Risk);
                return (Fail(s, "RESPONSE_INVALID", write ? $"The API accepted the request (status {x.Status}), but its answer could not be read. {ExecutionResult.Done(x.Attempts)}" : "The API's answer holds text that cannot be read.", write ? "Do not repeat it. Check the result in the application." : "Tell the API's owner.") with { Execution = x }, spent);
            }
    }

    private CallOutcome Respond(CallScope s, CompiledTool tool, ExecutionResult x, BuiltRequest request, JsonElement args, GuardSettings rules)
    {
        var d = tool.Definition;
        if (x.Code is not null)
        {
            // The status-check tool is named only to a caller who may use it.
            var next = x.Next;
            if (x.Code == "OUTCOME_UNKNOWN" && d.StatusCheckTool is { } c && !(s.Snapshot.ByName.TryGetValue(c, out var ct) && PolicyPoint.CanSee(s.Principal, ct.Definition, s.PublicView))) next = "Check in the application itself, or ask its administrator.";
            return Fail(s, x.Code, Masker.Text(x.Message, rules), next) with { Execution = x };
        }
        string? warning = x.Warning; var read = Risk.IsRead(d.Risk); JsonObject? page = null;
        if (d.Response.Page is not null) { (page, var refused) = Paging.Read(d, request, args, x.Data, x.Link); if (refused is not null) { log.PageRefused(s.CorrelationId, d.ToolId); warning = $"{warning} {refused}".Trim(); } }
        var wrapped = Wrap(x.Status!.Value, x.Data, page);
        if (tool.Output is not null && !tool.Output.Check(wrapped).Ok)
        {
            if (d.Response.Strict) return Fail(s, "RESPONSE_INVALID", !read ? $"The API accepted the request, but its answer does not match its description. {ExecutionResult.Done(x.Attempts)}" : "The API's answer does not match its description.", !read ? "Do not repeat it. Check the result in the application." : "Tell the administrator that the API may have changed.") with { Execution = x };
            warning = $"{warning} The answer differs from the API's description, so some fields may be missing or new.".Trim();
        }
        if (rules.Masks && x.Data is { } open) wrapped = Wrap(x.Status!.Value, Masker.Mask(open, rules), page);
        if (x.Data is null) return new(false, null, x.Status == 202 ? "The API accepted the request and has not finished it yet (status 202)." : $"Completed. The API returned no content (status {x.Status}).", wrapped, warning, x);
        var text = wrapped.GetRawText();
        if (text.Length > MaxResult) return Fail(s, "RESPONSE_TOO_LARGE", $"The answer has {text.Length.ToString("N0", CultureInfo.InvariantCulture)} characters. The limit is {MaxResult.ToString("N0", CultureInfo.InvariantCulture)}.{(Risk.IsRead(d.Risk) ? "" : " The action was carried out.")}", Risk.IsRead(d.Risk) ? "Ask for less, for example with a filter or a smaller page." : "Do not repeat it. Check the result in the application.") with { Execution = x };
        return new(false, null, text, wrapped, warning, x);
    }

    private static JsonElement Wrap(int status, JsonElement? data, JsonObject? page)
    {
        var buffer = new System.Buffers.ArrayBufferWriter<byte>();
        using (var w = new Utf8JsonWriter(buffer, new JsonWriterOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping, MaxDepth = 128 })) { w.WriteStartObject(); w.WriteNumber("status", status); w.WritePropertyName("data"); if (data is { } d) Copy(w, d); else w.WriteNullValue(); if (page is not null) { w.WritePropertyName("page"); page.WriteTo(w); } w.WriteEndObject(); }
        return JsonSerializer.Deserialize<JsonElement>(buffer.WrittenSpan, Deep);
    }

    private static readonly JsonSerializerOptions Deep = new() { MaxDepth = 128 };
    private static readonly BigInteger Safe = new(9007199254740991);
    /// <summary>Whole numbers that JavaScript cannot hold become text. All other numbers keep their digits.</summary>
    private static void Copy(Utf8JsonWriter w, JsonElement e)
    {
        switch (e.ValueKind)
        {
            case JsonValueKind.Object: w.WriteStartObject(); foreach (var p in e.EnumerateObject()) { w.WritePropertyName(p.Name); Copy(w, p.Value); } w.WriteEndObject(); break;
            case JsonValueKind.Array: w.WriteStartArray(); foreach (var x in e.EnumerateArray()) Copy(w, x); w.WriteEndArray(); break;
            case JsonValueKind.Number:
                var raw = e.GetRawText();
                if (raw.Length > 15 && raw.Length < 400 && BigInteger.TryParse(raw, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var n) && BigInteger.Abs(n) > Safe) w.WriteStringValue(raw); else w.WriteRawValue(raw);
                break;
            default: e.WriteTo(w); break;
        }
    }

    private static CallOutcome Fail(CallScope s, string code, string why, string? next) => new(false, code, $"{code}: {why}{(next is null ? "" : $"\nNext step: {next}")}\nReference: {s.CorrelationId}", null);
}
