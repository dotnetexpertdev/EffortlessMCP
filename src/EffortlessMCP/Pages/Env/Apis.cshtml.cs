using EffortlessMCP.Shared;
using EffortlessMCP.Features.ApiSources.Contracts;
using EffortlessMCP.Features.Organizations.Contracts;
using EffortlessMCP.Features.Security.Contracts;
using EffortlessMCP.Features.ToolRegistry.Contracts;
using EffortlessMCP.Modes;
using Microsoft.AspNetCore.Mvc;

namespace EffortlessMCP.Pages.Env;

public sealed class ApisModel(OrganizationService o, SourceService sources, CatalogueService catalogue, EgressGuard guard) : EnvPage(o)
{
    public IReadOnlyList<SourceInfo> Sources { get; private set; } = [];
    public IReadOnlyList<DestinationInfo> Destinations { get; private set; } = [];
    public Dictionary<string, SnapshotInfo> Snapshots { get; } = [];
    public string? Address { get; private set; }
    public string? Failed { get; private set; }
    public string? Other { get; private set; }
    protected override async Task LoadAsync()
    {
        if (HttpMethods.IsGet(Request.Method) && Request.Query.ContainsKey("too-large")) Problems.Add(("file", "The file is larger than 10 MiB. Nothing was stored. (SPEC_TOO_LARGE)"));
        Sources = await sources.ListAsync(Actor.OrganizationId, Env.ProjectId, Ct); Destinations = await catalogue.DestinationsAsync(Actor.OrganizationId, Env.Id, Ct);
        foreach (var s in Sources) if (s.LatestSnapshotId is { } id) Snapshots[s.Id] = await sources.SnapshotAsync(Actor.OrganizationId, id, Ct);
    }
    public async Task<IActionResult> OnPostImportAsync(string? address, bool permission)
    {
        Address = address; Need(!string.IsNullOrWhiteSpace(address), "address", "Enter the address of the document."); Need(permission, "permission", "Confirm that you are allowed to use this API."); var to = "";
        var r = await Do(async () => { var i = await sources.ImportAddressAsync(Actor, Env.ProjectId, address!, permission, Ct); to = i.SnapshotId!; return "The document was read."; }, "address"); return to.Length > 0 ? Redirect($"{Base}/report/{to}") : r;
    }
    public async Task<IActionResult> OnPostUploadAsync(IFormFile? file, bool permission, string? sourceId)
    {
        Need(file is { Length: > 0 }, "file", "Choose a file."); Need(permission, "permission2", "Confirm that you are allowed to use this API."); var to = "";
        var r = await Do(async () =>
        {
            using var m = new MemoryStream(); await file!.CopyToAsync(m, Ct); var i = await sources.ImportFileAsync(Actor, Env.ProjectId, sourceId, file.FileName, m.ToArray(), permission, Ct);
            if (sourceId is null) { to = i.SnapshotId!; return "The document was read."; }
            if (!i.Changed) return "The file is the same as an earlier version."; to = i.SnapshotId!; return "The new version is stored. Published tools have not changed yet.";
        }, "file"); return to.Length > 0 ? Redirect($"{Base}/report/{to}") : r;
    }
    public Task<IActionResult> OnPostAttachAsync(string sourceId, string? address, string? other)
    {
        Failed = sourceId; Other = other; var a = string.IsNullOrWhiteSpace(other) ? address : other.Trim(); Need(!string.IsNullOrWhiteSpace(a), $"other-{sourceId}", "Choose or enter an address.");
        var vars = Request.Form.Where(f => f.Key.StartsWith("var-", StringComparison.Ordinal)).ToDictionary(f => f.Key[4..], f => f.Value.ToString());
        return Do(async () => { await catalogue.AttachAsync(Actor, Env.Id, sourceId, a!, vars, ManagementApi.AddressCheck(Env, guard), Ct); return "The address is set, and the operations are listed as tools. None is approved yet."; }, $"other-{sourceId}", $"{Base}/tools");
    }
    public Task<IActionResult> OnPostWithdrawAsync(string destinationId, bool sure) => Do(async () => { if (!sure) throw new CodedException("INPUT_INVALID", "Confirm that all tools of this API may stop."); await catalogue.WithdrawAsync(Actor, Env.Id, destinationId, Ct); return "The address is withdrawn. Its tools stop within a minute. Set an address again to use them."; });
    public Task<IActionResult> OnPostCheckAsync(string sourceId) => Do(async () => { await sources.AskNowAsync(Actor, sourceId, Ct); return "The check starts within a few seconds. The result appears under Activity."; });
}
