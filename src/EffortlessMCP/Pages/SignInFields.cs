using EffortlessMCP.Features.Credentials.Contracts;
using EffortlessMCP.Features.Organizations.Contracts;
using EffortlessMCP.Shared;
using EffortlessMCP.Shared.Data;
using Microsoft.AspNetCore.Http;

namespace EffortlessMCP.Pages;

/// <summary>The part of a form that says how EffortlessMCP signs in to an API whose tokens end.</summary>
public sealed record SignInFields(string Suffix, SignInRecipe? Recipe, bool Open)
{
    public static string Name(string method) => method switch { "login" => "User name and password", "client-credentials" => "OAuth with a client ID and secret", "refresh" => "OAuth with a refresh token", _ => method };
    public static bool Is(string? kind) => kind is not null && SignInRecipe.Methods.Contains(kind);
    /// <summary>Reads the form, signs in once to prove that it works, and returns what is stored and the first token.</summary>
    public static async Task<(SignInRecipe Recipe, SignInSecret Secret, string Token)> ReadAsync(IFormCollection f, string method, ApiSignIn signIn, Actor a)
    {
        var s = new SignInSecret(f["signInUser"].ToString().Trim(), f["signInPassword"], method == "refresh" ? f["refreshToken"].ToString().Trim() : null); var r = signIn.Check(new(method, f["signInAddress"].ToString(), f["userField"], f["passwordField"], f["scope"], f["clientInHeader"] == "true", f["tokenField"]), s);
        Permissions.DemandPort(a, new Uri(r.Address)); FetchedToken t; try { t = await signIn.FetchAsync(r, s); } catch (CodedException e) when (e.Code == "CREDENTIAL_REJECTED") { throw new CodedException(e.Code, e.Message, method == "login" ? "Check the user name and the password, and enter them again." : "Check what you entered."); } return (r, t.Refresh is { Length: > 0 } next ? s with { Refresh = next } : s, t.Value);
    }
    /// <summary>What was entered, without the secrets, to fill in the form again.</summary>
    public static SignInRecipe Shown(IFormCollection f, string method) => new(method, f["signInAddress"].ToString(), f["userField"], f["passwordField"], f["scope"], f["clientInHeader"] == "true", f["tokenField"]);
}
