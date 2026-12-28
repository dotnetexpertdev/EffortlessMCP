using EffortlessMCP.Features.Credentials.Contracts;
using EffortlessMCP.Features.Organizations.Contracts;
using EffortlessMCP.Features.RuntimeFleet.Contracts;
using EffortlessMCP.Features.ToolRegistry.Contracts;
using EffortlessMCP.Shared;
using EffortlessMCP.Shared.Data;
using Microsoft.AspNetCore.Mvc;

namespace EffortlessMCP.Pages.Env;

/// <summary>What belongs to the signed-in person: their keys and, where each person has one, their account at the API.</summary>
public sealed class MeModel(OrganizationService o, CatalogueService catalogue, Vault vault, ApiSignIn signIn, FleetService fleet) : EnvPage(o)
{
    public IReadOnlyList<CredentialInfo> Places { get; private set; } = [];
    public Dictionary<string, (string Origin, DateTimeOffset SetAt)> Own { get; private set; } = [];
    public Dictionary<string, SignInRecipe> Logins { get; private set; } = [];
    public IReadOnlyList<AccessKeyInfo> Keys { get; private set; } = [];
    public string? NewKey { get; private set; }
    public string McpAddress => $"{Request.Scheme}://{Request.Host}/mcp/{OrgSlug}/{ProjectSlug}/{EnvSlug}";
    protected override async Task LoadAsync()
    {
        var org = Actor.OrganizationId; Keys = [.. (await fleet.KeysAsync(org, Env.Id, Ct)).Where(k => k.Person == Actor.Id)]; if (!Env.Rules.PerUser) return;
        Places = await catalogue.CredentialsAsync(org, Env.Id, Ct); Own = await vault.OwnStatusAsync(org, Env.Id, Actor.Id, Ct); Logins = (await vault.RenewalsAsync(org, Env.Id, Ct)).Where(r => r.Value.Method == "login").ToDictionary();
    }
    public Task<IActionResult> OnPostSignInAsync(string name, string? user, string? secret)
    {
        Need(!string.IsNullOrEmpty(secret), $"secret-{name}", "Enter your password or key.");
        return Do(async () =>
        {
            await LoadAsync(); if (!Env.Rules.PerUser) throw new CodedException("CONFLICT", "Here everyone shares one account at the API."); var c = Places.FirstOrDefault(p => p.Name == name) ?? throw Tenancy.NotFound(); SignInRecipe? recipe = null; var text = secret!;
            if (Logins.TryGetValue(name, out var login)) { var s = new SignInSecret(user?.Trim(), secret, null); recipe = signIn.Check(login, s); await signIn.FetchAsync(recipe, s); text = s.Text(); }
            else if (c.Kind == "basic" && !text.Contains(':', StringComparison.Ordinal)) throw new CodedException("INPUT_INVALID", "Write user:password.");
            using var value = new Secret(text); await vault.StoreAsync(Actor.OrganizationId, Env.Id, Vault.Own(name, Actor.Id), c.Origin, value, Actor.Id, Ct, recipe); return recipe is null ? "Stored. It was not tested." : "You are signed in. EffortlessMCP renews this by itself.";
        }, $"secret-{name}");
    }
    public Task<IActionResult> OnPostSignOutAsync(string name) => Do(async () => { await vault.DeleteAsync(Actor.OrganizationId, Env.Id, Vault.Own(name, Actor.Id), Ct); return "Your sign-in is deleted."; });
    public Task<IActionResult> OnPostRevokeAsync(string keyId) => Do(async () => { await fleet.RevokeKeyAsync(Actor, Env.Id, keyId, Ct); return "The key is revoked."; });
    public Task<IActionResult> OnPostKeyAsync(string? keyName, bool write)
    {
        Need(!string.IsNullOrWhiteSpace(keyName), "keyName", "Enter a name for the key."); Need(Env.Delivery == "hosted", "keyName", "Personal keys work only where EffortlessMCP itself serves the environment.");
        return Show(async () => NewKey = (await fleet.CreateKeyAsync(Actor, Env.Id, keyName!, write ? [$"{ProjectSlug}.read", $"{ProjectSlug}.write"] : [$"{ProjectSlug}.read"], 90, Ct, personal: true)).Key, "keyName");
    }
}
