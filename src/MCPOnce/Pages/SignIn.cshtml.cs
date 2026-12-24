using MCPOnce.Modes;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Mvc;

namespace MCPOnce.Pages;

public sealed class SignInModel(Bootstrap bootstrap) : BasePage
{
    [BindProperty(SupportsGet = true)] public string? Next { get; set; }
    public bool Available => bootstrap.Configured;
    public async Task<IActionResult> OnPostAsync(string? secret)
    {
        Need(!string.IsNullOrEmpty(secret), "secret", "Enter the operator secret.");
        if (Problems.Count == 0) { if (bootstrap.SignIn(HttpContext, secret) is { } p) { await HttpContext.SignInAsync(p); return LocalRedirect(Url.IsLocalUrl(Next) ? Next! : "/"); } Problems.Add(("secret", "Sign-in failed. The secret is wrong, or this is not the server's own computer.")); }
        Response.StatusCode = 400; return Page();
    }
    public async Task<IActionResult> OnPostOutAsync() { await HttpContext.SignOutAsync(); return Redirect("/signin"); }
}
