using EffortlessMCP.Features.ApiSources.Contracts;
using EffortlessMCP.Features.Credentials.Contracts;
using EffortlessMCP.Features.McpRuntime.Contracts;
using EffortlessMCP.Features.Organizations.Contracts;
using EffortlessMCP.Features.RuntimeFleet.Contracts;
using EffortlessMCP.Features.ToolRegistry.Contracts;
using EffortlessMCP.Modes;
using EffortlessMCP.Shared;
using Microsoft.AspNetCore.Mvc;

namespace EffortlessMCP.Pages.Env;

public sealed class AccessModel(OrganizationService o, CatalogueService catalogue, SourceService sources, Vault vault, FleetService fleet, DraftCalls drafts, ApiSignIn signIn) : EnvPage(o)
{
    public IReadOnlyList<DestinationInfo> Destinations { get; private set; } = [];
    public IReadOnlyList<CredentialInfo> Credentials { get; private set; } = [];
    public Dictionary<string, (string Origin, string SetBy, DateTimeOffset SetAt)> Secrets { get; private set; } = [];
    public Dictionary<string, SecretCheck> Checks { get; private set; } = [];
    public IReadOnlyList<ToolInfo> Readers { get; private set; } = [];
    public string? TestTool { get; private set; }
    public string? TestInput { get; private set; }
    public string? Expect { get; private set; }
    public IReadOnlyList<AccessKeyInfo> Keys { get; private set; } = [];
    public IReadOnlyList<(string Scope, string Text)> Scopes { get; private set; } = [];
    public string? NewKey { get; private set; }
    public string? Failed { get; private set; }
    public SignInRecipe? Entered { get; private set; }
    public Dictionary<string, SignInRecipe> Renewals { get; private set; } = [];
    public string? Kind { get; private set; }
    public string? Parameter { get; private set; }
    public string? KeyName { get; private set; }
    private readonly Dictionary<string, (string Kind, string? Parameter)> _suggested = [];
    public (string Kind, string? Parameter) Suggest(string sourceId) => _suggested.GetValueOrDefault(sourceId, ("header", null));
    public string NewName(DestinationInfo d) { var b = OrganizationService.Suggest(d.SourceName); return Credentials.Any(c => c.Name == b + "-key") ? $"{b}-key-{d.Id[^4..].ToLowerInvariant()}" : b + "-key"; }

    protected override async Task LoadAsync()
    {
        var org = Actor.OrganizationId; Destinations = await catalogue.DestinationsAsync(org, Env.Id, Ct); Credentials = await catalogue.CredentialsAsync(org, Env.Id, Ct); Secrets = await vault.StatusAsync(org, Env.Id, Ct); Checks = await vault.ChecksAsync(org, Env.Id, Ct); Renewals = await vault.RenewalsAsync(org, Env.Id, Ct); Readers = [.. (await catalogue.ToolsAsync(org, Env.Id, new(State: "Approved"), null, 1000, Ct)).Tools.Where(t => Risk.IsRead(t.Risk) && !t.Choices.Public)]; Keys = await fleet.KeysAsync(org, Env.Id, Ct);
        foreach (var d in Destinations) if (await sources.LatestAsync(org, d.SourceId, Ct) is { } id && (await sources.SnapshotAsync(org, id, Ct)).Report.SecuritySchemes.FirstOrDefault(s => s.Type is "apiKey" or "http") is { } s) _suggested[d.SourceId] = s.Type == "apiKey" ? (s.In == "query" ? "query" : "header", s.ParameterName) : (s.Scheme == "basic" ? "basic" : "bearer", null);
        var custom = (await catalogue.ActiveAsync(org, Env.Id, Ct))?.Content.Tools.SelectMany(t => t.Scopes).Distinct() ?? []; string[] standard = [$"{ProjectSlug}.read", $"{ProjectSlug}.write"];
        Scopes = [(standard[0], "Read"), (standard[1], "Change data"), .. custom.Except(standard).Where(s => s != $"{ProjectSlug}.high-impact").Select(s => (s, "Special"))];
    }

    public Task<IActionResult> OnPostCredentialAsync(string destinationId, string name, string kind, string? parameter, string? secret, bool acknowledged, string? origin, string? testTool, string? testInput, string? expect)
    {
        Failed = destinationId; Kind = kind; if (SignInFields.Is(kind)) Entered = SignInFields.Shown(Request.Form, kind); Parameter = parameter; TestTool = testTool; TestInput = testInput; Expect = expect; Need(acknowledged, $"ack-{destinationId}", "Confirm that all permitted callers share this account."); Need(kind is not ("header" or "query") || !string.IsNullOrWhiteSpace(parameter), $"parameter-{destinationId}", "Enter the name of the header or parameter.");
        return Do(async () =>
        {
            CredentialVerdict? v = null; SignInRecipe? recipe = null; string? kept = null;
            if (SignInFields.Is(kind))
            {
                Permissions.Demand(Actor, Act.SetCredential, Env.Type); if (Env.Delivery != "hosted") throw new CodedException("INPUT_INVALID", "A private runtime cannot renew tokens yet."); if (origin is null || !Destinations.Concat(await catalogue.DestinationsAsync(Actor.OrganizationId, Env.Id, Ct)).Any(d => d.Id == destinationId && d.Origin == origin)) throw new CodedException("CONFLICT", "The API address changed after you opened this page. Nothing was saved.");
                var (r, s0, token) = await SignInFields.ReadAsync(Request.Form, kind, signIn, Actor); (recipe, kept, secret, kind) = (r, s0.Text(), token, "bearer");
            }
            if (!string.IsNullOrEmpty(secret) && !string.IsNullOrEmpty(testTool) && Env.Delivery == "hosted")
            {
                // Tried before anything is saved, so a mistake never replaces a credential that works.
                using var trial = new Secret(kind == "basic" && !secret.Contains(':', StringComparison.Ordinal) ? throw new CodedException("INPUT_INVALID", "For Basic, write user:password.") : secret);
                v = await drafts.TestCredentialAsync(Actor, Env, name, testTool, Input(testInput), expect, (new(name, kind, kind is "header" or "query" ? parameter?.Trim() : null, destinationId), new(trial, origin ?? "")), Ct);
                if (!v.Ok) throw new CodedException(v.Code ?? "RESPONSE_INVALID", $"{v.Message} Nothing was saved{(Secrets.Count > 0 || (await vault.StatusAsync(Actor.OrganizationId, Env.Id, Ct)).ContainsKey(name) ? "; the earlier credential stays in use" : "")}.");
            }
            var c = await catalogue.SetCredentialPlaceAsync(Actor, Env.Id, destinationId, name, kind, parameter, acknowledged, origin, Ct); if (Env.Delivery == "private") return "Saved. Enter the secret on the runtime after publishing.";
            if (string.IsNullOrEmpty(secret)) return "Saved without a new secret."; if (kind == "basic" && !secret.Contains(':', StringComparison.Ordinal)) throw new CodedException("INPUT_INVALID", "For Basic, write user:password.");
            using var s = new Secret(kept ?? secret); await vault.StoreAsync(Actor.OrganizationId, Env.Id, c.Name, c.Origin, s, Actor.Id, Ct, recipe); if (v is not null) await vault.NoteCheckAsync(Actor.OrganizationId, Env.Id, c.Name, v.Result, v.Code, v.Message, v.Tool, Actor.Id, DateTimeOffset.UtcNow, Ct);
            return $"The secret is stored for {c.Origin}. {(recipe is not null && v is null ? "The sign-in worked. EffortlessMCP renews the token by itself." : v is null ? "It was not tested." : v.Message)}";
        }, $"secret-{destinationId}");
    }
    public Task<IActionResult> OnPostTestCredentialAsync(string name, string? testTool, string? testInput, string? expect)
    {
        TestTool = testTool; TestInput = testInput; Expect = expect; Need(!string.IsNullOrEmpty(testTool), $"check-{name}", "Choose a tool for the test.");
        return Do(async () => { var v = await drafts.TestCredentialAsync(Actor, Env, name, testTool!, Input(testInput), expect, null, Ct); return v.Ok ? v.Message : throw new CodedException(v.Code ?? "RESPONSE_INVALID", v.Message); }, $"check-{name}");
    }
    private static System.Text.Json.JsonElement? Input(string? text) { if (string.IsNullOrWhiteSpace(text)) return null; try { return System.Text.Json.JsonDocument.Parse(text).RootElement; } catch (System.Text.Json.JsonException) { throw new CodedException("INPUT_INVALID", "The inputs for the test are not a JSON object."); } }
    public Task<IActionResult> OnPostRemoveCredentialAsync(string name) => Do(async () => { Permissions.Demand(Actor, Act.SetCredential, Env.Type); if (name.Contains('|')) throw EffortlessMCP.Shared.Data.Tenancy.NotFound(); await vault.DeleteAsync(Actor.OrganizationId, Env.Id, name, Ct); return "The secret is removed. Calls that need it fail until a new one is entered."; });
    public Task<IActionResult> OnPostRevokeKeyAsync(string keyId) => Do(async () => { await fleet.RevokeKeyAsync(Actor, Env.Id, keyId, Ct); return "The key is revoked. Connected runtimes refuse it within a minute."; });
    public Task<IActionResult> OnPostKeyAsync(string? keyName, string[]? scopes, int days)
    {
        KeyName = keyName; Need(!string.IsNullOrWhiteSpace(keyName), "keyName", "Enter a name for the key."); Need(scopes is { Length: > 0 }, "scopes", "Choose what the key allows."); Need(days is >= 1 and <= 365, "days", "Enter 1 to 365 days.");
        return Show(async () => { NewKey = (await fleet.CreateKeyAsync(Actor, Env.Id, keyName!, scopes!, days, Ct)).Key; KeyName = null; });
    }
}
