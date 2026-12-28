using EffortlessMCP.Features.Identity.Contracts;
using EffortlessMCP.Modes;
using EffortlessMCP.Shared;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Mvc;

namespace EffortlessMCP.Pages;

public sealed class SignInModel(Bootstrap bootstrap, AccountService accounts) : BasePage
{
    [BindProperty(SupportsGet = true)] public string? Next { get; set; }
    public string? Email { get; private set; }
    public bool Local => bootstrap.Configured;
    /// <summary>The link that the program opens by itself.</summary>
    public async Task<IActionResult> OnGetOpenAsync(string? code)
    {
        if (bootstrap.SignInWithCode(HttpContext, code) is { } p) { await HttpContext.SignInAsync(p); return LocalRedirect("/start"); }
        if (User.Identity?.IsAuthenticated == true) return LocalRedirect("/start");
        Problems.Add((null, "This link was used already, or it is too old. Start EffortlessMCP again and it opens a new one, or enter the password below.")); return Page();
    }
    public async Task<IActionResult> OnPostAsync(string? email, string? secret)
    {
        Email = email; Need(Local || !string.IsNullOrWhiteSpace(email), "email", "Enter your e-mail address."); Need(!string.IsNullOrEmpty(secret), "secret", "Enter the password.");
        if (Problems.Count == 0)
            try
            {
                var p = Local ? bootstrap.SignIn(HttpContext, secret) : await accounts.SignInAsync(email, secret, HttpContext.Connection.RemoteIpAddress?.ToString() ?? "-", Ct) is { } a ? People.Principal(a) : null;
                if (p is not null) { await HttpContext.SignInAsync(p); return LocalRedirect(Url.IsLocalUrl(Next) ? Next! : "/"); }
                Problems.Add(("secret", Local ? "This password is not right. Copy it again from the EffortlessMCP window, without spaces before or after it." : "The e-mail address or the password is not right."));
            }
            catch (CodedException e) when (e.Code == "RATE_LIMITED") { Problems.Add((null, $"{e.Message} {e.Next}")); }
        Response.StatusCode = 400; return Page();
    }
    public async Task<IActionResult> OnPostOutAsync() { await HttpContext.SignOutAsync(); return Redirect("/signin"); }
}
