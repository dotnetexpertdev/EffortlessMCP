using EffortlessMCP.Features.Identity.Contracts;
using EffortlessMCP.Modes;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Mvc;

namespace EffortlessMCP.Pages;

public sealed class JoinModel(AccountService accounts, Bootstrap bootstrap) : BasePage
{
    [FromRoute] public string Code { get; set; } = "";
    public string? Email { get; private set; }
    public bool Known { get; private set; }
    protected override async Task LoadAsync() { if (!bootstrap.Configured && Code.Length <= 100 && await accounts.InvitedAsync(Code, Ct) is { } i) (Email, Known) = i; else Email = null; }
    public async Task<IActionResult> OnPostAsync(string? password, string? again)
    {
        await LoadAsync(); if (Email is null) { Response.StatusCode = 400; return Page(); }
        Need(password?.Length is >= AccountService.MinPassword and <= 200, "password", "Choose a password with at least 12 characters."); Need(Known || password == again, "again", "The two passwords are not the same.");
        return await Do(async () => { await HttpContext.SignInAsync(People.Principal(await accounts.JoinAsync(Code, password!, HttpContext.Connection.RemoteIpAddress?.ToString() ?? "-", Ct))); return "Welcome. You are signed in."; }, "password", "/");
    }
}
