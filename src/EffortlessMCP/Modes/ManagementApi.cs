using System.Security.Claims;
using System.Text;
using System.Text.Json;
using EffortlessMCP.Features.ApiSources.Contracts;
using EffortlessMCP.Features.Credentials.Contracts;
using EffortlessMCP.Features.McpRuntime.Contracts;
using EffortlessMCP.Features.Organizations.Contracts;
using EffortlessMCP.Features.RuntimeFleet.Contracts;
using EffortlessMCP.Features.Security.Contracts;
using EffortlessMCP.Features.ToolRegistry.Contracts;
using EffortlessMCP.Shared;
using EffortlessMCP.Shared.Data;
using Microsoft.AspNetCore.Antiforgery;

namespace EffortlessMCP.Modes;

/// <summary>The same actions as the pages, as JSON. A browser session and its CSRF token are needed for every change.</summary>
public static class ManagementApi
{
    private sealed record NewOrganization(string Name, string Slug);
    private sealed record NewProject(string Name, string Slug);
    private sealed record Rename(string Name);
    private sealed record NewSource(string Address, bool Permission);
    private sealed record Attach(string SourceId, string Address, Dictionary<string, string>? Variables);
    private sealed record ApproveItem(string ToolId, string Fingerprint);
    private sealed record Classify(string Risk, string Reason);
    private sealed record Choice(bool On);
    private sealed record CredentialPlace(string DestinationId, string Kind, string? Parameter, bool Acknowledged, string? Secret, string? Origin, CredentialTestBody? Test = null);
    private sealed record CredentialTestBody(string ToolId, JsonElement? Arguments = null, string? Expect = null);
    private sealed record CaptureBody(int Hours, IReadOnlyList<string>? Hide = null);
    private sealed record Publish(int DraftRevision);
    private sealed record NewKey(string Name, string[] Scopes, int Days = 90);
    private sealed record NewCode(string? Label, int Minutes = 15);
    private sealed record EnvironmentChange(string? Delivery, bool? SyncCompatible, EnvironmentPolicy? Policy);

    public static string UserId(ClaimsPrincipal p) => p.FindFirstValue(ClaimTypes.NameIdentifier) ?? throw new CodedException("PERMISSION_DENIED", "Sign in first.");
    private static async Task<Actor> Actor(HttpContext c, string org) { var a = (await c.RequestServices.GetRequiredService<OrganizationService>().EnterAsync(UserId(c.User), org, c.RequestAborted)).Actor; Permissions.Demand(a, Act.View); return a; }

    public static void Map(WebApplication app)
    {
        app.MapGet("/api/v1/session", (HttpContext c, IAntiforgery a) => Results.Ok(new { user = UserId(c.User), csrf = a.GetAndStoreTokens(c).RequestToken })).RequireAuthorization();
        var g = app.MapGroup("/api/v1").RequireAuthorization(); g.AddEndpointFilter(async (x, next) => { var c = x.HttpContext; if (!HttpMethods.IsGet(c.Request.Method)) try { await c.RequestServices.GetRequiredService<IAntiforgery>().ValidateRequestAsync(c); } catch (AntiforgeryValidationException) { throw new CodedException("PERMISSION_DENIED", "The request has no valid CSRF token.", "Read /api/v1/session and send the token in X-CSRF-Token."); } return await next(x); });
        g.MapGet("/organizations", (HttpContext c, OrganizationService s) => s.ForUserAsync(UserId(c.User), c.RequestAborted));
        g.MapPost("/organizations", (HttpContext c, NewOrganization b, OrganizationService s) => s.CreateAsync(UserId(c.User), b.Name, b.Slug, c.RequestAborted));
        g.MapGet("/organizations/{org}", async (HttpContext c, string org, OrganizationService s) => (await s.EnterAsync(UserId(c.User), org, c.RequestAborted)).Organization);
        g.MapGet("/organizations/{org}/projects", async (HttpContext c, string org, string? after, int? size, OrganizationService s) => await s.ProjectsAsync(await Actor(c, org), after, size ?? 100, c.RequestAborted));
        g.MapPost("/organizations/{org}/projects", async (HttpContext c, string org, NewProject b, OrganizationService s) => await s.CreateProjectAsync(await Actor(c, org), b.Name, b.Slug, c.RequestAborted));
        g.MapPatch("/organizations/{org}/projects/{id}", async (HttpContext c, string org, string id, Rename b, OrganizationService s) => { var p = await s.RenameProjectAsync(await Actor(c, org), id, b.Name, c.Request.Headers.IfMatch, c.RequestAborted); c.Response.Headers.ETag = p.ETag; return p; });
        g.MapGet("/organizations/{org}/projects/{id}/environments", async (HttpContext c, string org, string id, OrganizationService s) => await s.EnvironmentsOfAsync((await Actor(c, org)).OrganizationId, id, c.RequestAborted));
        g.MapPost("/organizations/{org}/projects/{id}/sources", async (HttpContext c, string org, string id, NewSource b, SourceService s) => await s.ImportAddressAsync(await Actor(c, org), id, b.Address, b.Permission, c.RequestAborted));
        g.MapGet("/organizations/{org}/projects/{id}/sources", async (HttpContext c, string org, string id, SourceService s) => await s.ListAsync((await Actor(c, org)).OrganizationId, id, c.RequestAborted));
        g.MapGet("/organizations/{org}/snapshots/{id}", async (HttpContext c, string org, string id, SourceService s) => Results.Json(await s.VerifiedAsync((await Actor(c, org)).OrganizationId, id, c.RequestAborted), JsonText.Web));
        g.MapDelete("/organizations/{org}/snapshots/{id}", async (HttpContext c, string org, string id, SourceService s) => { await s.RemoveAsync(await Actor(c, org), id, c.RequestAborted); return Results.NoContent(); });
        g.MapGet("/organizations/{org}/snapshots/{id}/report.csv", async (HttpContext c, string org, string id, SourceService s) => Results.File(Encoding.UTF8.GetBytes(Csv(await s.SnapshotAsync((await Actor(c, org)).OrganizationId, id, c.RequestAborted))), "text/csv", "import-report.csv"));
        g.MapPost("/organizations/{org}/sources/{id}/check", async (HttpContext c, string org, string id, SourceService s) => { await s.AskNowAsync(await Actor(c, org), id, c.RequestAborted); return Results.Accepted(); });

        var e = g.MapGroup("/organizations/{org}/environments/{env}");
        e.MapPatch("", async (HttpContext c, string org, string env, EnvironmentChange b, OrganizationService s, EgressGuard guard) => { foreach (var i in b.Policy?.Issuers ?? []) foreach (var u in new[] { i.Issuer, i.MetadataUrl }) if (Uri.TryCreate(u, UriKind.Absolute, out var at)) guard.CheckUri(at, at.Port); return await s.UpdateEnvironmentAsync(await Actor(c, org), env, c.Request.Headers.IfMatch, b.Delivery, b.SyncCompatible, b.Policy, c.RequestAborted); });
        e.MapPost("/disable", async (HttpContext c, string org, string env, OrganizationService s, HostedCatalogue h) => { await s.SetDisabledAsync(await Actor(c, org), env, true, c.RequestAborted); h.Wake(); return Results.NoContent(); });
        e.MapPost("/enable", async (HttpContext c, string org, string env, OrganizationService s, HostedCatalogue h) => { await s.SetDisabledAsync(await Actor(c, org), env, false, c.RequestAborted); h.Wake(); return Results.NoContent(); });
        e.MapDelete("/destinations/{id}", async (HttpContext c, string org, string env, string id, CatalogueService s) => { await s.WithdrawAsync(await Actor(c, org), env, id, c.RequestAborted); return Results.NoContent(); });
        e.MapPost("/destinations", async (HttpContext c, string org, string env, Attach b, CatalogueService s, EgressGuard guard, OrganizationService o) => { var a = await Actor(c, org); var info = await o.EnvironmentAsync(a.OrganizationId, env, c.RequestAborted); return new { id = await s.AttachAsync(a, env, b.SourceId, b.Address, b.Variables, AddressCheck(info, guard), c.RequestAborted) }; });
        e.MapGet("/tools", async (HttpContext c, string org, string env, string? q, string? risk, string? state, string? after, int? size, CatalogueService s) => Results.Json(await s.ToolsAsync((await Actor(c, org)).OrganizationId, env, new(q, risk, state), after, Math.Clamp(size ?? 50, 1, 1000), c.RequestAborted), JsonText.Web));
        e.MapPost("/approvals", async (HttpContext c, string org, string env, ApproveItem[] b, CatalogueService s) => { await s.ApproveAsync(await Actor(c, org), env, [.. b.Select(x => (x.ToolId, x.Fingerprint))], c.RequestAborted); return Results.NoContent(); });
        e.MapPut("/credentials/{name}", async (HttpContext c, string org, string env, string name, CredentialPlace b, CatalogueService s, Vault v, DraftCalls drafts, OrganizationService o) =>
        {
            var a = await Actor(c, org); CredentialVerdict? verdict = null;
            if (b.Test is { } t && b.Secret is not null) { using var trial = new Secret(b.Secret); verdict = await drafts.TestCredentialAsync(a, await o.EnvironmentAsync(a.OrganizationId, env, c.RequestAborted), name, t.ToolId, t.Arguments, t.Expect, (new(name, b.Kind, b.Parameter, b.DestinationId), new(trial, b.Origin ?? "")), c.RequestAborted); if (!verdict.Ok) throw new CodedException(verdict.Code ?? "RESPONSE_INVALID", $"{verdict.Message} Nothing was saved."); }
            var p = await s.SetCredentialPlaceAsync(a, env, b.DestinationId, name, b.Kind, b.Parameter, b.Acknowledged, b.Origin, c.RequestAborted);
            if (b.Secret is not null) { using var secret = new Secret(b.Secret); await v.StoreAsync(a.OrganizationId, env, name, p.Origin, secret, a.Id, c.RequestAborted); if (verdict is not null) await v.NoteCheckAsync(a.OrganizationId, env, name, verdict.Result, verdict.Code, verdict.Message, verdict.Tool, a.Id, DateTimeOffset.UtcNow, c.RequestAborted); } return p;
        });
        e.MapPost("/credentials/{name}/test", async (HttpContext c, string org, string env, string name, CredentialTestBody b, DraftCalls drafts, OrganizationService o) => { var a = await Actor(c, org); return await drafts.TestCredentialAsync(a, await o.EnvironmentAsync(a.OrganizationId, env, c.RequestAborted), name, b.ToolId, b.Arguments, b.Expect, null, c.RequestAborted); });
        e.MapPost("/capture", async (HttpContext c, string org, string env, CaptureBody b, CaptureService s, HostedCatalogue h) => { await s.StartAsync(await Actor(c, org), env, b.Hours, b.Hide, c.RequestAborted); h.Wake(); return Results.NoContent(); });
        e.MapDelete("/capture", async (HttpContext c, string org, string env, CaptureService s, HostedCatalogue h) => { await s.StopAsync(await Actor(c, org), env, c.RequestAborted); h.Wake(); return Results.NoContent(); });
        e.MapGet("/capture", async (HttpContext c, string org, string env, CaptureService s, OrganizationService o) => { var a = await Actor(c, org); return new { until = (await o.EnvironmentAsync(a.OrganizationId, env, c.RequestAborted)).CaptureUntil, calls = await s.RowsAsync(a, env, 200, c.RequestAborted) }; });
        e.MapPost("/runtimes/{id}/configuration-file", async (HttpContext c, string org, string env, string id, FleetService s) => Results.Json(await s.ExportAsync(await Actor(c, org), env, id, c.RequestAborted), JsonText.Web));
        e.MapGet("/credentials", async (HttpContext c, string org, string env, CatalogueService s, Vault v) => { var a = await Actor(c, org); var set = await v.StatusAsync(a.OrganizationId, env, c.RequestAborted); var checks = await v.ChecksAsync(a.OrganizationId, env, c.RequestAborted); return (await s.CredentialsAsync(a.OrganizationId, env, c.RequestAborted)).Select(x => new { x.Name, x.Origin, x.Kind, x.Parameter, set = set.TryGetValue(x.Name, out var i) && i.Origin == x.Origin, setAt = set.TryGetValue(x.Name, out var j) ? j.SetAt : (DateTimeOffset?)null, check = checks.GetValueOrDefault(x.Name) }); });
        e.MapDelete("/credentials/{name}", async (HttpContext c, string org, string env, string name, Vault v, OrganizationService o) => { var a = await Actor(c, org); Permissions.Demand(a, Act.SetCredential, (await o.EnvironmentAsync(a.OrganizationId, env, c.RequestAborted)).Type); if (name.Contains('|')) throw Tenancy.NotFound(); return await v.DeleteAsync(a.OrganizationId, env, name, c.RequestAborted) ? Results.NoContent() : throw Tenancy.NotFound(); });
        e.MapGet("/validation", async (HttpContext c, string org, string env, CatalogueService s, Vault vault, FleetService fleet, OrganizationService o) => { var a = await Actor(c, org); var v = await s.ValidateAsync(a.OrganizationId, env, c.RequestAborted); var refused = await Pages.Env.OverviewModel.Refused(vault, await fleet.RuntimesAsync(a.OrganizationId, env, c.RequestAborted), a.OrganizationId, env, (await o.EnvironmentAsync(a.OrganizationId, env, c.RequestAborted)).Delivery, c.RequestAborted); return new { ready = v.Problems.Count == 0 && refused.Count == 0, refusedCredentials = refused, v.Problems, v.DraftRevision, v.Tools, v.Added, v.Removed, v.Changed, v.HasChanges }; });
        e.MapPost("/releases", async (HttpContext c, string org, string env, Publish b, CatalogueService s) => await s.PublishAsync(await Actor(c, org), env, b.DraftRevision, c.Request.Headers["Idempotency-Key"].FirstOrDefault(), c.RequestAborted));
        e.MapGet("/releases", async (HttpContext c, string org, string env, CatalogueService s) => await s.ReleasesAsync((await Actor(c, org)).OrganizationId, env, c.RequestAborted));
        e.MapPost("/releases/{id}/restore", async (HttpContext c, string org, string env, string id, CatalogueService s) => { await s.RestoreAsync(await Actor(c, org), env, id, c.RequestAborted); return Results.NoContent(); });
        e.MapPost("/access-keys", async (HttpContext c, string org, string env, NewKey b, FleetService s) => { var (key, info) = await s.CreateKeyAsync(await Actor(c, org), env, b.Name, b.Scopes, b.Days, c.RequestAborted); return new { key, info }; });
        e.MapGet("/access-keys", async (HttpContext c, string org, string env, FleetService s) => await s.KeysAsync((await Actor(c, org)).OrganizationId, env, c.RequestAborted));
        e.MapDelete("/access-keys/{id}", async (HttpContext c, string org, string env, string id, FleetService s) => { await s.RevokeKeyAsync(await Actor(c, org), env, id, c.RequestAborted); return Results.NoContent(); });
        e.MapPost("/enrolment-codes", async (HttpContext c, string org, string env, NewCode b, FleetService s) => { var (code, info) = await s.CreateCodeAsync(await Actor(c, org), env, b.Label, b.Minutes, c.RequestAborted); return new { code, info }; });
        e.MapGet("/enrolment-codes", async (HttpContext c, string org, string env, FleetService s) => await s.CodesAsync((await Actor(c, org)).OrganizationId, env, c.RequestAborted));
        e.MapDelete("/enrolment-codes/{id}", async (HttpContext c, string org, string env, string id, FleetService s) => { await s.CancelCodeAsync(await Actor(c, org), env, id, c.RequestAborted); return Results.NoContent(); });
        e.MapGet("/runtimes", async (HttpContext c, string org, string env, FleetService s) => await s.RuntimesAsync((await Actor(c, org)).OrganizationId, env, c.RequestAborted));

        var t = g.MapGroup("/organizations/{org}/tools/{id}");
        t.MapGet("", async (HttpContext c, string org, string id, CatalogueService s) => Results.Json(await s.ToolAsync((await Actor(c, org)).OrganizationId, id, c.RequestAborted), JsonText.Web));
        t.MapPost("/classify", async (HttpContext c, string org, string id, Classify b, CatalogueService s) => { await s.ClassifyAsync(await Actor(c, org), id, b.Risk, b.Reason, c.RequestAborted); return Results.NoContent(); });
        t.MapPatch("/settings", async (HttpContext c, string org, string id, ToolSettings b, CatalogueService s) => { await s.SetSettingsAsync(await Actor(c, org), id, b, c.RequestAborted); return Results.NoContent(); });
        t.MapPost("/public", async (HttpContext c, string org, string id, Choice b, CatalogueService s) => { await s.SetPublicAsync(await Actor(c, org), id, b.On, c.RequestAborted); return Results.NoContent(); });
        t.MapPost("/withdraw", async (HttpContext c, string org, string id, CatalogueService s) => { await s.WithdrawAsync(await Actor(c, org), id, c.RequestAborted); return Results.NoContent(); });
        t.MapPost("/disable", async (HttpContext c, string org, string id, CatalogueService s) => { await s.SetDisabledAsync(await Actor(c, org), id, true, c.RequestAborted); return Results.NoContent(); });
        t.MapPost("/enable", async (HttpContext c, string org, string id, CatalogueService s) => { await s.SetDisabledAsync(await Actor(c, org), id, false, c.RequestAborted); return Results.NoContent(); });
    }

    /// <summary>Hosted environments may reach only what the hosted guard permits. A private runtime decides for itself, but plain http is accepted only for this computer or a private name.</summary>
    public static Action<Uri> AddressCheck(EnvironmentInfo env, EgressGuard guard) => uri => { if (env.Delivery == "hosted") guard.CheckUri(uri, uri.Port); else if (uri.Scheme != "https" && uri.Scheme != "http") throw EgressGuard.Refuse("Use an https address."); };

    public static string Csv(SnapshotInfo s)
    {
        var b = new StringBuilder("method,path,outcome,code,reason,location,next\r\n");
        foreach (var o in s.Report.Operations) foreach (var f in o.Findings.Count == 0 ? [null] : o.Findings.Select(x => (Finding?)x)) b.AppendJoin(',', new[] { o.Method, o.Path, o.Outcome, f?.Code, f?.Message, f?.Pointer, f?.Next }.Select(Cell)).Append("\r\n");
        return b.ToString();
        static string Cell(string? v) { v = (v ?? "").ReplaceLineEndings(" "); if (v.Length > 0 && "=+-@\t".Contains(v[0], StringComparison.Ordinal)) v = "'" + v; return $"\"{v.Replace("\"", "\"\"", StringComparison.Ordinal)}\""; }
    }
}

/// <summary>What private runtimes use. No browser session is accepted here.</summary>
public static class RuntimeApi
{
    public static void Map(WebApplication app)
    {
        var g = app.MapGroup("/runtime/v1").AllowAnonymous().DisableAntiforgery();
        g.MapPost("/enroll/challenge", (FleetService f) => new { challenge = f.Challenge() });
        g.MapPost("/enroll", async (HttpContext c, FleetService f) => Results.Json(await f.EnrolAsync(Read<EnrolRequest>(await BodyAsync(c, 16 * 1024)), c.Connection.RemoteIpAddress?.ToString() ?? "unknown", c.RequestAborted), JsonText.Web));
        g.MapGet("/control", async (HttpContext c, FleetService f) => Results.Json(await f.ControlAsync((await Caller(c, f)).Caller, c.RequestAborted), JsonText.Web));
        g.MapGet("/key-set", async (HttpContext c, FleetService f) => { await Caller(c, f); return Results.Text(f.KeySet); });
        g.MapGet("/access-state", async (HttpContext c, FleetService f) => await f.AccessDocumentAsync((await Caller(c, f)).Caller, c.RequestAborted) is { } d ? Results.Text(d) : Results.NoContent());
        g.MapGet("/config", async (HttpContext c, int? revision, FleetService f) => await f.ConfigAsync((await Caller(c, f)).Caller, revision ?? 0, c.RequestAborted) is { } d ? Results.Text(d) : Results.NoContent());
        g.MapPost("/ack", async (HttpContext c, FleetService f) => { var (r, b) = await Caller(c, f); await f.AcknowledgeAsync(r, Read<AckRequest>(b), c.RequestAborted); return Results.NoContent(); });
        g.MapPost("/heartbeat", async (HttpContext c, FleetService f) => { var (r, b) = await Caller(c, f); await f.HeartbeatAsync(r, Read<HeartbeatRequest>(b), c.RequestAborted); return Results.NoContent(); });
    }
    private static T Read<T>(byte[] b) { try { return JsonSerializer.Deserialize<T>(b, JsonText.Strict)!; } catch (JsonException) { throw new CodedException("INPUT_INVALID", "The request could not be read."); } }
    private static async Task<byte[]> BodyAsync(HttpContext c, int max) { using var m = new MemoryStream(); var b = new byte[8192]; int n; while ((n = await c.Request.Body.ReadAsync(b, c.RequestAborted)) > 0) { m.Write(b, 0, n); if (m.Length > max) throw new CodedException("INPUT_INVALID", "The request is too large."); } return m.ToArray(); }
    private static async Task<(RuntimeCaller Caller, byte[] Body)> Caller(HttpContext c, FleetService f)
    {
        var body = HttpMethods.IsPost(c.Request.Method) ? await BodyAsync(c, 256 * 1024) : []; string? H(string n) => c.Request.Headers[n].Count == 1 ? c.Request.Headers[n].ToString() : null;
        return (await f.AuthenticateAsync(H(RuntimeProof.Runtime), H(RuntimeProof.Timestamp), H(RuntimeProof.Nonce), H(RuntimeProof.Signature), c.Request.Method, c.Request.Path + c.Request.QueryString, body, c.RequestAborted), body);
    }
}
