using EffortlessMCP.Features.Credentials.Contracts;
using EffortlessMCP.Features.Identity.Contracts;
using EffortlessMCP.Features.Observability.Contracts;
using EffortlessMCP.Features.Organizations.Data;
using EffortlessMCP.Features.RuntimeFleet.Contracts;
using EffortlessMCP.Shared;
using EffortlessMCP.Shared.Data;
using Microsoft.EntityFrameworkCore;

namespace EffortlessMCP.Features.Organizations.Contracts;

public sealed record MemberInfo(string UserId, string Role, bool HasAccount);

/// <summary>Who belongs to an organisation, and with which role.</summary>
public sealed class TeamService(Tenancy tenancy, AccountService accounts, FleetService fleet, Vault vault, ILogger<TeamService> log)
{
    /// <returns>Members, and people who were invited and have not joined yet.</returns>
    public async Task<IReadOnlyList<MemberInfo>> MembersAsync(Actor a, CancellationToken ct)
    {
        Permissions.Demand(a, Act.View); var rows = await tenancy.RunAsync(a.OrganizationId, db => db.Set<MembershipRow>().AsNoTracking().Where(m => m.OrganizationId == a.OrganizationId).OrderBy(m => m.UserId).ToListAsync(ct), ct);
        return [.. rows.Select(m => new MemberInfo(m.UserId, m.Role, true)), .. (await accounts.PendingAsync(a.OrganizationId, ct)).Where(p => rows.All(m => m.UserId != p.Email)).Select(p => new MemberInfo(p.Email, p.Role, false))];
    }

    /// <returns>A code for the invitation link. The membership starts when the person uses it.</returns>
    public async Task<string> AddAsync(Actor a, string email, string role, CancellationToken ct)
    {
        Demand(a, role); email = AccountService.Email(email); if ((await MembersAsync(a, ct)).Any(m => m.UserId == email)) throw new CodedException("CONFLICT", "This person is in the team already, or has a link.");
        return await accounts.InviteAsync(email, false, a.Id, ct, a.OrganizationId, role);
    }
    public async Task<string> InviteAgainAsync(Actor a, string userId, CancellationToken ct)
    {
        Permissions.Demand(a, Act.ManageTeam); var m = (await MembersAsync(a, ct)).FirstOrDefault(x => x.UserId == userId) ?? throw Tenancy.NotFound(); Demand(a, m.Role);
        return m.HasAccount ? throw new CodedException("CONFLICT", "This person has joined already.", $"For a lost password, run this on the server: effortlessmcp account invite {userId}") : await accounts.InviteAsync(userId, false, a.Id, ct, a.OrganizationId, m.Role);
    }

    public async Task ChangeAsync(Actor a, string userId, string? role, CancellationToken ct)
    {
        Permissions.Demand(a, Act.ManageTeam); var known = (await MembersAsync(a, ct)).FirstOrDefault(x => x.UserId == userId) ?? throw Tenancy.NotFound(); Demand(a, known.Role); if (role is not null) Demand(a, role);
        if (!known.HasAccount) { if (role is not null) throw new CodedException("CONFLICT", "This person has not joined yet.", "Remove them and add them again with the other role."); await accounts.CancelAsync(a.OrganizationId, userId, ct); log.Audited("member.uninvite", userId, a.Id, a.OrganizationId); return; }
        // Everything in one transaction: a person never leaves while a key of theirs stays.
        var (envs, secrets) = await tenancy.RunAsync(a.OrganizationId, async db =>
        {
            // One change of the team at a time, so that two owners cannot remove each other and leave nobody.
            await db.Database.ExecuteSqlAsync($"select pg_advisory_xact_lock(hashtextextended({a.OrganizationId}, 19))", ct); var m = await db.Set<MembershipRow>().SingleOrDefaultAsync(x => x.OrganizationId == a.OrganizationId && x.UserId == userId, ct) ?? throw Tenancy.NotFound();
            Demand(a, m.Role); if (m.Role == "Owner" && role != "Owner" && await db.Set<MembershipRow>().CountAsync(x => x.OrganizationId == a.OrganizationId && x.Role == "Owner", ct) == 1) throw new CodedException("CONFLICT", "The team needs an owner.", "Make another person an owner first.");
            if (role is null) db.Remove(m); else m.Role = role; return (await fleet.RevokePersonAsync(db, a.OrganizationId, userId, a.Id, ct), role is null ? await Vault.RemovePersonAsync(db, a.OrganizationId, userId, ct) : []);
        }, ct);
        log.Audited(role is null ? "member.remove" : "member.role", role is null ? userId : $"{userId} as {role}", a.Id, a.OrganizationId); fleet.Announce(a.OrganizationId, envs); vault.Forget(secrets);
        await accounts.CancelFromAsync(a.OrganizationId, userId, CancellationToken.None);
    }
    private static void Demand(Actor a, string role) { Permissions.Demand(a, Act.ManageTeam); if (!Permissions.Roles.Contains(role)) throw new CodedException("INPUT_INVALID", "Choose a role."); if (role == "Owner" && a.Role != "Owner") throw new CodedException("PERMISSION_DENIED", "Only an owner can add, change or remove an owner."); }
}
