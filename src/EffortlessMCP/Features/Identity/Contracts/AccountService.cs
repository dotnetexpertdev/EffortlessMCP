using System.Collections.Concurrent;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using EffortlessMCP.Features.Identity.Data;
using EffortlessMCP.Features.Observability.Contracts;
using EffortlessMCP.Features.Organizations.Data;
using EffortlessMCP.Shared;
using EffortlessMCP.Shared.Data;
using Microsoft.EntityFrameworkCore;

namespace EffortlessMCP.Features.Identity.Contracts;

/// <summary>People who sign in to the pages. An account starts with an invitation link, and EffortlessMCP sends no e-mail: the person who invites passes the link on.</summary>
public sealed partial class AccountService(Tenancy tenancy, TimeProvider time, ILogger<AccountService> log)
{
    public const int MinPassword = 12; private const int Rounds = 600_000;
    public static readonly TimeSpan InvitationLife = TimeSpan.FromDays(7);
    private readonly ConcurrentDictionary<string, (string? Stamp, DateTimeOffset At)> _stamps = new(StringComparer.Ordinal);

    public static string Email(string? s) => s?.Trim().ToLowerInvariant() is { Length: <= 200 } e && EmailForm().IsMatch(e) ? e : throw new CodedException("INPUT_INVALID", "Enter a valid e-mail address.");
    private static string HashOf(string code) => JsonText.Hash(Encoding.UTF8.GetBytes("effortlessmcp-invitation|" + code));

    private static string Protect(string password) { var salt = RandomNumberGenerator.GetBytes(16); return $"pbkdf2-sha256${Rounds}${Convert.ToBase64String(salt)}${Convert.ToBase64String(Rfc2898DeriveBytes.Pbkdf2(password, salt, Rounds, HashAlgorithmName.SHA256, 32))}"; }
    private static bool Fits(string password, string stored) { var p = stored.Split('$'); return CryptographicOperations.FixedTimeEquals(Rfc2898DeriveBytes.Pbkdf2(password, Convert.FromBase64String(p[2]), int.Parse(p[1], CultureInfo.InvariantCulture), HashAlgorithmName.SHA256, 32), Convert.FromBase64String(p[3])); }
    private static readonly Lazy<string> Nobody = new(() => Protect("nobody has this password"));

    public Task<bool> ExistsAsync(string email, CancellationToken ct) => tenancy.PlatformAsync(db => db.Set<AccountRow>().AnyAsync(a => a.Email == email, ct), ct);
    public Task<bool> AnyAsync(CancellationToken ct) => tenancy.PlatformAsync(db => db.Set<AccountRow>().AnyAsync(ct), ct);

    /// <summary>
    /// Without an organisation it comes from the server itself, and sets the password of an account. For an organisation it never changes an account that exists:
    /// the person must know its password. The membership starts only when the link is used, so nobody gains access through a link of another organisation.
    /// </summary>
    public async Task<string> InviteAsync(string email, bool creator, string by, CancellationToken ct, string? organization = null, string? role = null)
    {
        email = Email(email); var code = B64.Encode(RandomNumberGenerator.GetBytes(32)); var now = time.GetUtcNow();
        await tenancy.PlatformAsync(async db => { await db.Set<InvitationRow>().Where(i => i.Email == email && i.OrganizationId == organization || i.ExpiresAt < now).ExecuteDeleteAsync(ct); db.Add(new InvitationRow { Hash = HashOf(code), Email = email, Creator = creator, OrganizationId = organization, Role = role, CreatedBy = by, ExpiresAt = now + InvitationLife }); return await db.SaveChangesAsync(ct); }, ct);
        log.Audited("account.invite", email, by, organization ?? "-"); return code;
    }
    /// <returns>Known: the person has an account and enters its password instead of choosing one.</returns>
    public Task<(string Email, bool Known)?> InvitedAsync(string code, CancellationToken ct)
    {
        var h = HashOf(code); var now = time.GetUtcNow();
        return tenancy.PlatformAsync<(string Email, bool Known)?>(async db => await db.Set<InvitationRow>().AsNoTracking().FirstOrDefaultAsync(i => i.Hash == h && i.ExpiresAt > now, ct) is { } i ? (i.Email, i.OrganizationId is not null && await db.Set<AccountRow>().AnyAsync(a => a.Email == i.Email, ct)) : null, ct);
    }
    public Task<List<(string Email, string Role)>> PendingAsync(string organization, CancellationToken ct) { var now = time.GetUtcNow(); return tenancy.PlatformAsync(async db => (await db.Set<InvitationRow>().AsNoTracking().Where(i => i.OrganizationId == organization && i.ExpiresAt > now).OrderBy(i => i.Email).ToListAsync(ct)).ConvertAll(i => (i.Email, i.Role!)), ct); }
    public Task<int> CancelAsync(string organization, string email, CancellationToken ct) => tenancy.PlatformAsync(db => db.Set<InvitationRow>().Where(i => i.OrganizationId == organization && i.Email == email).ExecuteDeleteAsync(ct), ct);
    /// <summary>What a person offered to others ends when they lose the right to offer it.</summary>
    public Task<int> CancelFromAsync(string organization, string by, CancellationToken ct) => tenancy.PlatformAsync(db => db.Set<InvitationRow>().Where(i => i.OrganizationId == organization && i.CreatedBy == by).ExecuteDeleteAsync(ct), ct);

    /// <summary>Makes the account and starts the membership. A link from the server gives an existing account a new password, and every earlier sign-in ends.</summary>
    public async Task<(string Email, string Stamp)> JoinAsync(string code, string password, string source, CancellationToken ct)
    {
        var known = (await InvitedAsync(code, ct))?.Known == true ? await SignInAsync((await InvitedAsync(code, ct))?.Email, password, source, ct) ?? throw new CodedException("INPUT_INVALID", "The password is wrong.", "Enter the password of your account.") : ((string Email, string Stamp)?)null;
        if (password.Length is < MinPassword or > 200) throw new CodedException("INPUT_INVALID", $"Choose a password with {MinPassword} to 200 characters."); var h = HashOf(code); var now = time.GetUtcNow(); var hash = Protect(password); var stamp = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));
        var joined = await tenancy.PlatformAsync(async db =>
        {
            await using var tx = await db.Database.BeginTransactionAsync(ct); var i = await db.Set<InvitationRow>().AsNoTracking().FirstOrDefaultAsync(x => x.Hash == h && x.ExpiresAt > now, ct);
            // The row that is deleted decides, so that a link works once even when it is used twice at the same moment.
            if (i is null || await db.Set<InvitationRow>().Where(x => x.Hash == h).ExecuteDeleteAsync(ct) != 1) throw new CodedException("INPUT_INVALID", "This link was used already, or it has ended.", "Ask for a new one.");
            if (known is { } k) { await tx.CommitAsync(ct); return i; }
            if (password.Contains(i.Email, StringComparison.OrdinalIgnoreCase)) throw new CodedException("INPUT_INVALID", "The password must not hold your e-mail address.");
            var a = await db.Set<AccountRow>().FirstOrDefaultAsync(x => x.Email == i.Email, ct); if (a is not null && i.OrganizationId is not null) throw new CodedException("CONFLICT", "This account was made a moment ago.", "Open the link again."); if (a is null) db.Add(a = new() { Email = i.Email, CreatedAt = now }); a.PasswordHash = hash; a.Stamp = stamp; a.ChangedAt = now; a.Creator |= i.Creator; await db.SaveChangesAsync(ct); await tx.CommitAsync(ct); return i;
        }, ct);
        if (joined.OrganizationId is { } org) await tenancy.RunAsync(org, async db => { if (!await db.Set<MembershipRow>().AnyAsync(m => m.OrganizationId == org && m.UserId == joined.Email, CancellationToken.None)) db.Add(new MembershipRow { OrganizationId = org, UserId = joined.Email, Role = joined.Role! }); }, CancellationToken.None);
        _stamps.TryRemove(joined.Email, out _); log.Audited("account.join", joined.Email, joined.Email, joined.OrganizationId ?? "-"); return known ?? (joined.Email, stamp);
    }

    /// <summary>Null when the address or the password is wrong. Which of the two is not said.</summary>
    public async Task<(string Email, string Stamp)?> SignInAsync(string? email, string? password, string source, CancellationToken ct)
    {
        try { email = Email(email); } catch (CodedException) { return null; } if (password is not { Length: > 0 and <= 200 }) return null;
        if (await CountAsync("signin-address", source, ct) > 30 || await CountAsync("signin-account", email, ct) > 10) throw new CodedException("RATE_LIMITED", "Too many attempts to sign in.", "Wait ten minutes.");
        var a = await tenancy.PlatformAsync(db => db.Set<AccountRow>().AsNoTracking().FirstOrDefaultAsync(x => x.Email == email, ct), ct); var ok = await Task.Run(() => Fits(password, a?.PasswordHash ?? Nobody.Value), ct);
        if (!ok || a is null) { log.Audited("account.sign-in-failed", email, source, "-"); return null; }
        await tenancy.PlatformAsync(db => db.Database.ExecuteSqlAsync($"delete from platform.attempt where kind = 'signin-account' and subject = {email}", ct), ct); log.Audited("account.sign-in", email, email, "-"); return (email, a.Stamp);
    }
    private Task<int> CountAsync(string kind, string subject, CancellationToken ct) => tenancy.PlatformAsync(async db =>
    {
        await db.Database.ExecuteSqlAsync($"insert into platform.attempt (kind, subject) values ({kind}, {subject})", ct); await db.Database.ExecuteSqlAsync($"delete from platform.attempt where at < now() - interval '1 hour'", ct);
        return await db.Database.SqlQuery<int>($"select count(*)::int as \"Value\" from platform.attempt where kind = {kind} and subject = {subject} and at > now() - interval '10 minutes'").SingleAsync(ct);
    }, ct);

    /// <summary>Asked for every page, so a new password ends all earlier sign-ins within seconds.</summary>
    public async Task<bool> CurrentAsync(string email, string? stamp, CancellationToken ct)
    {
        var now = time.GetUtcNow(); if (!_stamps.TryGetValue(email, out var s) || now - s.At > TimeSpan.FromSeconds(10)) _stamps[email] = s = (await tenancy.PlatformAsync(db => db.Set<AccountRow>().Where(a => a.Email == email).Select(a => a.Stamp).FirstOrDefaultAsync(ct), ct), now);
        return s.Stamp is not null && s.Stamp == stamp;
    }
    [GeneratedRegex(@"\A[^\s@|#""<>]+@[^\s@|#""<>]+\.[^\s@|#""<>]+\z", RegexOptions.NonBacktracking)] private static partial Regex EmailForm();
}
