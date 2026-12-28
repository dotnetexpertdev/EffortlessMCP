using EffortlessMCP.Features.Organizations.Contracts;
using EffortlessMCP.Features.Security.Contracts;
using EffortlessMCP.Features.ToolRegistry.Contracts;
using EffortlessMCP.Modes;
using Microsoft.AspNetCore.Mvc;

namespace EffortlessMCP.Pages.Env;

public sealed class SettingsModel(OrganizationService o, EgressGuard guard, HostedCatalogue hosted) : EnvPage(o)
{
    public string? Issuer { get; private set; }
    public Task<IActionResult> OnPostDeliveryAsync(string? delivery, string? etag) => Do(async () => { await Organizations.UpdateEnvironmentAsync(Actor, Env.Id, etag, delivery ?? "", null, null, Ct); hosted.Wake(); return "Saved."; }, "delivery");
    public Task<IActionResult> OnPostPolicyAsync(bool sync, bool anonymous, string? issuer, string? etag)
    {
        Issuer = issuer = string.IsNullOrWhiteSpace(issuer) ? null : issuer.Trim(); Need(issuer is null || Uri.TryCreate(issuer, UriKind.Absolute, out _), "issuer", "Enter a full address.");
        return Do(async () =>
        {
            if (issuer is not null && Env.Delivery == "hosted") { var u = new Uri(issuer); guard.CheckUri(u, u.Port); }
            IReadOnlyList<TrustedIssuer> list = issuer is null ? [] : Env.Policy.Issuers.FirstOrDefault(i => i.Issuer == issuer) is { } same ? [same] : [new(issuer, null, ["RS256", "ES256", "PS256"])];
            await Organizations.UpdateEnvironmentAsync(Actor, Env.Id, etag, null, sync, Env.Policy with { AnonymousAccess = anonymous, Issuers = list }, Ct); return "Saved. What you switched off stops at once. Publish to apply what you switched on.";
        }, "issuer");
    }
    public Task<IActionResult> OnPostRulesAsync(string? approvals, string? toolSearch, bool maskPersonal, string? maskFields, bool perUser, string? etag) => Do(async () =>
    {
        hosted.Know(await Organizations.SetRulesAsync(Actor, Env.Id, etag, new(approvals ?? "", maskPersonal, (maskFields ?? "").Split([',', '\n'], StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries), toolSearch ?? "", perUser), Ct), rules: true); hosted.Wake(); return "Saved. The rules apply from now on.";
    }, "rules");
    public Task<IActionResult> OnPostStopAsync(bool stop) => Do(async () => { await Organizations.SetDisabledAsync(Actor, Env.Id, stop, Ct); hosted.Wake(); return stop ? "All calls are refused from now on." : "Calls are allowed again."; });
}
