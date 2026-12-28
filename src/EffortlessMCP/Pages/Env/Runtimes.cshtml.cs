using EffortlessMCP.Features.McpRuntime.Contracts;
using EffortlessMCP.Features.Organizations.Contracts;
using EffortlessMCP.Features.RuntimeFleet.Contracts;
using EffortlessMCP.Shared;
using Microsoft.AspNetCore.Mvc;
using System.Text.Json;

namespace EffortlessMCP.Pages.Env;

public sealed class RuntimesModel(OrganizationService o, FleetService fleet, EndpointOptions endpoint) : EnvPage(o)
{
    public IReadOnlyList<RuntimeInfo> Runtimes { get; private set; } = [];
    public IReadOnlyList<CodeInfo> Codes { get; private set; } = [];
    public string? NewCode { get; private set; }
    public CodeInfo? CodeInfo { get; private set; }
    public string Management => McpGate.BaseUrl(HttpContext, endpoint);
    protected override async Task LoadAsync() { Runtimes = await fleet.RuntimesAsync(Actor.OrganizationId, Env.Id, Ct); Codes = await fleet.CodesAsync(Actor.OrganizationId, Env.Id, Ct); }
    public Task<IActionResult> OnPostCodeAsync(string? label, int minutes) { Need(minutes is >= 5 and <= 60, "minutes", "Enter 5 to 60 minutes."); return Show(async () => (NewCode, CodeInfo) = await fleet.CreateCodeAsync(Actor, Env.Id, label, minutes, Ct)); }
    /// <summary>For a runtime that cannot reach this service. The file holds signed documents and no secret.</summary>
    public async Task<IActionResult> OnPostExportAsync(string runtimeId) { try { return File(JsonSerializer.SerializeToUtf8Bytes(await fleet.ExportAsync(Actor, Env.Id, runtimeId, Ct), JsonText.Web), "application/json", $"effortlessmcp-{ProjectSlug}-{EnvSlug}.json"); } catch (CodedException e) { return await Show(() => throw e); } }
    public Task<IActionResult> OnPostCancelAsync(string codeId) => Do(async () => { await fleet.CancelCodeAsync(Actor, Env.Id, codeId, Ct); return "The code is cancelled."; });
}
