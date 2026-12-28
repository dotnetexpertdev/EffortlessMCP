using System.Text;
using System.Text.Json;
using EffortlessMCP.Features.ApiSources.Contracts;
using EffortlessMCP.Features.HttpExecution.Contracts;
using EffortlessMCP.Features.McpRuntime.Contracts;
using EffortlessMCP.Features.Organizations.Contracts;
using EffortlessMCP.Features.RuntimeFleet.Contracts;
using EffortlessMCP.Features.Security.Contracts;
using EffortlessMCP.Features.ToolRegistry.Contracts;
using EffortlessMCP.Modes;
using EffortlessMCP.Shared;
using EffortlessMCP.Shared.Data;
using Microsoft.AspNetCore.Mvc;

namespace EffortlessMCP.Pages.Env;

public sealed record BodyField(string Name, string? Type, bool Required, string? Description);

public sealed class ToolModel(OrganizationService o, CatalogueService catalogue, SourceService sources, DraftCalls drafts) : EnvPage(o)
{
    [FromRoute] public string Id { get; set; } = "";
    public ToolInfo Tool { get; private set; } = null!;
    public SnapshotInfo Snapshot { get; private set; } = null!;
    public DestinationInfo? Destination { get; private set; }
    public IReadOnlyList<(string Action, string Detail, string Actor, DateTimeOffset At)> History { get; private set; } = [];
    public IReadOnlyList<BodyField> BodyFields { get; private set; } = [];
    public string? Arguments { get; private set; }
    public string Example { get; private set; } = "{}";
    public BuiltRequest? Preview { get; private set; }
    public string PreviewText { get; private set; } = "";
    public List<RequestPart> Parts { get; } = [];
    public CallOutcome? Result { get; private set; }

    protected override async Task LoadAsync()
    {
        var org = Actor.OrganizationId; Tool = await catalogue.ToolAsync(org, Id, Ct); if (Tool.EnvironmentId != Env.Id) throw Tenancy.NotFound(); Snapshot = await sources.SnapshotAsync(org, Tool.SnapshotId, Ct);
        Destination = (await catalogue.DestinationsAsync(org, Env.Id, Ct)).FirstOrDefault(d => d.SourceId == Tool.SourceId); History = await catalogue.HistoryAsync(org, Id, Ct);
        if (Destination is null) return;
        var def = (await catalogue.DefinitionAsync(org, Id, Ct)).Tool; var props = def.InputSchema.GetProperty("properties"); var need = def.InputSchema.TryGetProperty("required", out var r) ? r.EnumerateArray().Select(x => x.GetString()).ToHashSet() : [];
        if (def.Request.Body.Mode == "merged") BodyFields = [.. def.Request.Body.Properties!.Select(n => { var p = props.GetProperty(n); return new BodyField(n, Importer.TopType(p), need.Contains(n), p.TryGetProperty("description", out var d) ? d.GetString() : null); })];
        Example = JsonSerializer.Serialize(props.EnumerateObject().Where(p => need.Contains(p.Name)).ToDictionary(p => p.Name, p => Sample(p.Value)), Indented);
    }
    private static readonly JsonSerializerOptions Indented = new(JsonText.Web) { WriteIndented = true };
    private static object? Sample(JsonElement s) => s.ValueKind == JsonValueKind.Object && s.TryGetProperty("enum", out var e) && e.GetArrayLength() > 0 ? e[0] : Importer.TopType(s) switch { "integer" or "number" => 1, "boolean" => true, "array" => Array.Empty<int>(), "object" => new { }, _ => "text" };

    public Task<IActionResult> OnPostApproveAsync(string fingerprint) => Do(async () => { await catalogue.ApproveAsync(Actor, Env.Id, [(Id, fingerprint)], Ct); return "Allowed. Your AI sees it after you publish."; });
    public Task<IActionResult> OnPostWithdrawAsync() => Do(async () => { await catalogue.WithdrawAsync(Actor, Id, Ct); return "No longer allowed. This applies after you publish. To stop it at once, use \"Stop it now\"."; });
    public Task<IActionResult> OnPostDisableAsync() => Do(async () => { await catalogue.SetDisabledAsync(Actor, Id, true, Ct); return "Calls to this tool are refused from now on."; });
    public Task<IActionResult> OnPostEnableAsync() => Do(async () => { await catalogue.SetDisabledAsync(Actor, Id, false, Ct); return "The tool may be called again."; });
    public Task<IActionResult> OnPostClassifyAsync(string risk, string? reason) { Need(reason?.Trim().Length >= 10, "reason", "Give a reason of at least 10 characters."); return Do(async () => { await catalogue.ClassifyAsync(Actor, Id, risk, reason!, Ct); return "Saved."; }, "risk"); }
    public Task<IActionResult> OnPostPublicAsync(bool on) => Do(async () => { await catalogue.SetPublicAsync(Actor, Id, on, Ct); return on ? "It can be offered without sign-in after the next release." : "It needs sign-in again after the next release."; });

    public Task<IActionResult> OnPostTextAsync(string? title, string? description) => Do(async () => { await catalogue.SetTextAsync(Actor, Id, title, description, Ct); return "Saved. It applies from the next release."; }, "description");

    public Task<IActionResult> OnPostSettingsAsync(string? timeout, string? groups, string? repeat, string? header, string? why, bool perUser, string? errorFields, string? failedItems, string? doneItems, string? notProcessed, string? checkTool, string? pageFrom, string? pageInputs, string? fingerprint, string? address)
    {
        var ok = int.TryParse(timeout, System.Globalization.CultureInfo.InvariantCulture, out var s); Need(ok && s is >= 1 and <= 120, "timeout", "The time limit must be from 1 to 120 seconds."); var decide = May(Act.ClassifyRisk);
        static string[] List(string? t) => (t ?? "").Split([',', '\n'], StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries); List<int> statuses = [];
        foreach (var x in List(notProcessed)) if (int.TryParse(x, System.Globalization.CultureInfo.InvariantCulture, out var n)) statuses.Add(n); else Need(false, "notProcessed", "Write status numbers, for example 503.");
        return Do(async () => { await catalogue.SetSettingsAsync(Actor, Id, new(s, decide ? [.. (groups ?? "").Split([',', '\n'], StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)] : null, decide ? repeat ?? "" : null, string.IsNullOrWhiteSpace(header) ? null : header.Trim(), decide ? perUser : null, why,
            List(errorFields), (failedItems ?? "").Trim(), (doneItems ?? "").Trim(), decide ? statuses : null, (checkTool ?? "").Trim(), new((pageFrom ?? "").Trim(), List(pageInputs)), fingerprint, address ?? ""), Ct); return "Saved. It applies from the next release. If you changed or took back that a call may be repeated, calls to this tool are refused until then."; }, "timeout");
    }

    private JsonElement Parse(string? text) { Arguments = text; try { var e = JsonDocument.Parse(string.IsNullOrWhiteSpace(text) ? "{}" : text).RootElement; if (e.ValueKind == JsonValueKind.Object) return e; } catch (JsonException) { } throw new CodedException("INPUT_INVALID", "The inputs are not a JSON object."); }

    public Task<IActionResult> OnPostPreviewAsync(string? arguments) => Show(async () =>
    {
        var args = Parse(arguments); var (tool, dest, cred) = await catalogue.DefinitionAsync(Actor.OrganizationId, Id, Ct); var check = new SchemaValidator(tool.InputSchema).Check(args); if (!check.Ok) throw new CodedException("INPUT_INVALID", $"{string.Join(" ", check.Problems.Take(10))}");
        Preview = RequestBuilder.Build(tool, dest, args, check.Digits, "(new for each call)"); Parts.AddRange(Preview.Parts); var address = Preview.Address; var headers = Preview.Headers.Select(h => $"{h.Key}: {h.Value}").ToList();
        if (cred is not null)
        {
            var mark = $"[credential: {cred.Ref}]"; if (cred.Kind == "query") address += (address.Contains('?', StringComparison.Ordinal) ? "&" : "?") + $"{Uri.EscapeDataString(cred.Name!)}={mark}"; else headers.Add(cred.Kind switch { "basic" => $"Authorization: Basic {mark}", "bearer" => $"Authorization: Bearer {mark}", _ => $"{cred.Name}: {mark}" });
            Parts.Add(new(cred.Kind == "query" ? "query" : "header", cred.Name ?? "Authorization", mark, "credential"));
        }
        if (Preview.ContentType is not null) headers.Add($"Content-Type: {Preview.ContentType}");
        PreviewText = $"{Preview.Method} {address}\n{string.Join('\n', headers)}{(Preview.Body is null ? "" : "\n\n" + Encoding.UTF8.GetString(Preview.Body))}";
    }, "arguments");

    /// <summary>One real call with the draft of this tool. It passes the same checks as a call from an AI host.</summary>
    public Task<IActionResult> OnPostCallAsync(string? arguments) => Show(async () =>
    {
        Result = await drafts.CallAsync(Actor, Env, Id, Parse(arguments), Ct);
    }, "arguments");
}
