using EffortlessMCP.Features.Organizations.Contracts;
using EffortlessMCP.Modes;
using Microsoft.AspNetCore.Mvc;

namespace EffortlessMCP.Pages;

public sealed class TeamModel(OrganizationService o, TeamService team, Bootstrap bootstrap) : OrgPage(o)
{
    public IReadOnlyList<MemberInfo> Members { get; private set; } = [];
    public string? Link { get; private set; }
    public string? For { get; private set; }
    public string? Email { get; private set; }
    public bool Local => bootstrap.Configured;
    protected override async Task LoadAsync() => Members = await team.MembersAsync(Actor, Ct);
    private void Offer(string email, string code) { For = email; Link = $"{Request.Scheme}://{Request.Host}/join/{code}"; }
    public Task<IActionResult> OnPostAddAsync(string? email, string? role)
    {
        Email = email; Need(!Local, "email", "This server has one user.");
        return Show(async () => { Offer(email?.Trim() ?? "", await team.AddAsync(Actor, email ?? "", role ?? "", Ct)); Email = null; }, "email");
    }
    public Task<IActionResult> OnPostAgainAsync(string user) => Show(async () => Offer(user, await team.InviteAgainAsync(Actor, user, Ct)));
    public Task<IActionResult> OnPostRoleAsync(string user, string role) => Do(async () => { await team.ChangeAsync(Actor, user, role, Ct); return $"{user} is now {role}."; });
    public Task<IActionResult> OnPostRemoveAsync(string user) => Do(async () => { await team.ChangeAsync(Actor, user, null, Ct); return $"{user} was removed."; }, null, user == UserId ? "/" : null);
}
