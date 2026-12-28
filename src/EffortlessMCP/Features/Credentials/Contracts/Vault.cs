using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using EffortlessMCP.Features.Credentials.Data;
using EffortlessMCP.Shared;
using EffortlessMCP.Shared.Data;
using Microsoft.EntityFrameworkCore;

namespace EffortlessMCP.Features.Credentials.Contracts;

/// <summary>Holds the root key.</summary>
public interface IKeyService { ValueTask<byte[]> WrapAsync(byte[] dataKey, byte[] context, CancellationToken ct); ValueTask<byte[]> UnwrapAsync(byte[] wrapped, byte[] context, CancellationToken ct); }

/// <summary>A root key in a file. For one's own computer or a company's own server; a service for strangers needs a managed key service.</summary>
public sealed class FileKeyService(byte[] root) : IKeyService
{
    public ValueTask<byte[]> WrapAsync(byte[] dataKey, byte[] context, CancellationToken ct) => ValueTask.FromResult(Vault.Seal(root, dataKey, context));
    public ValueTask<byte[]> UnwrapAsync(byte[] wrapped, byte[] context, CancellationToken ct) => ValueTask.FromResult(Vault.Open(root, wrapped, context));
}

/// <summary>Encrypted secrets of hosted environments. There is no way to read one back, except for a call that needs it.</summary>
public sealed class Vault(Tenancy tenancy, IKeyService keys, TimeProvider time, Action<string, string>? denied = null, ApiSignIn? signIn = null) : ICredentialSource
{
    private sealed record Cached(string Origin, byte[] Wrapped, byte[] Sealed, byte[] Context, DateTimeOffset Read, int Version, string? Renewal);
    /// <param name="Failed">Why the last sign-in did not work. It is not tried again for a minute, so that an account is not locked.</param>
    private sealed record Token(int Version, string Value, DateTimeOffset Got, DateTimeOffset Until, CodedException? Failed = null);
    private readonly ConcurrentDictionary<string, Token> _tokens = new(StringComparer.Ordinal); private readonly ConcurrentDictionary<string, SemaphoreSlim> _turns = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, Cached> _cache = new(StringComparer.Ordinal);

    internal static byte[] Seal(byte[] key, byte[] plain, byte[] context) { var o = new byte[28 + plain.Length]; RandomNumberGenerator.Fill(o.AsSpan(0, 12)); using var a = new AesGcm(key, 16); a.Encrypt(o.AsSpan(0, 12), plain, o.AsSpan(28), o.AsSpan(12, 16), context); return o; }
    internal static byte[] Open(byte[] key, byte[] b, byte[] context) { var o = new byte[b.Length - 28]; using var a = new AesGcm(key, 16); a.Decrypt(b.AsSpan(0, 12), b.AsSpan(28), b.AsSpan(12, 16), o, context); return o; }
    private static byte[] Context(string org, string environmentId, string name, int version) => Encoding.UTF8.GetBytes($"effortlessmcp-secret|{org}|{environmentId}|{name}|{version}");
    private static string CacheKey(string org, string environmentId, string name) => $"{org}|{environmentId}|{name}";

    public async Task StoreAsync(string org, string environmentId, string name, string origin, Secret value, string actor, CancellationToken ct, SignInRecipe? renewal = null)
    {
        var text = value.Reveal(); if (text.Length is 0 or > 16 * 1024 || text.AsSpan().ContainsAny('\r', '\n', '\0')) throw new CodedException("INPUT_INVALID", "The secret is empty, too long or has line breaks in it.");
        await tenancy.RunAsync(org, async db =>
        {
            var row = await db.Set<SecretRow>().SingleOrDefaultAsync(s => s.OrganizationId == org && s.EnvironmentId == environmentId && s.Name == name, ct); var version = (row?.Version ?? (int)(time.GetUtcNow().ToUnixTimeSeconds() - 1_700_000_000)) + 1; /* never a number that a deleted secret had */ var context = Context(org, environmentId, name, version);
            var dek = RandomNumberGenerator.GetBytes(32); var plain = Encoding.UTF8.GetBytes(text);
            if (row is null) db.Add(row = new() { OrganizationId = org, EnvironmentId = environmentId, Name = name });
            row.Version = version; row.Origin = origin; row.WrappedKey = await keys.WrapAsync(dek, context, ct); row.Ciphertext = Seal(dek, plain, context); row.SetBy = actor; row.Renewal = renewal is null ? null : System.Text.Json.JsonSerializer.Serialize(renewal, JsonText.Web); row.SetAt = time.GetUtcNow(); await db.Set<CheckRow>().Where(s => s.OrganizationId == org && s.EnvironmentId == environmentId && s.Name == name).ExecuteDeleteAsync(ct);
            CryptographicOperations.ZeroMemory(dek); CryptographicOperations.ZeroMemory(plain);
        }, ct);
        Forget(CacheKey(org, environmentId, name));
    }

    public async Task<bool> DeleteAsync(string org, string environmentId, string name, CancellationToken ct) { var n = await tenancy.RunAsync(org, db => db.Set<SecretRow>().Where(s => s.OrganizationId == org && s.EnvironmentId == environmentId && s.Name == name).ExecuteDeleteAsync(ct), ct); Forget(CacheKey(org, environmentId, name)); return n > 0; }
    /// <summary>After the change is saved, and also for a read that began before it and has not finished: that one must not put the old value back.</summary>
    private void Forget(string key) { _changes.AddOrUpdate(key, 1, (_, v) => v + 1); _cache.TryRemove(key, out _); _tokens.TryRemove(key, out _); }
    private readonly ConcurrentDictionary<string, long> _changes = new(StringComparer.Ordinal);

    /// <summary>Keeps what a test of the stored secret showed, until the secret changes.</summary>
    public Task NoteCheckAsync(string org, string environmentId, string name, string result, string? code, string message, string tool, string actor, DateTimeOffset asked, CancellationToken ct) => tenancy.RunAsync(org, async db =>
    {
        if (!await db.Set<SecretRow>().AnyAsync(s => s.OrganizationId == org && s.EnvironmentId == environmentId && s.Name == name && s.SetAt <= asked, ct)) return; // a newer value was not tested
        var row = await db.Set<CheckRow>().SingleOrDefaultAsync(s => s.OrganizationId == org && s.EnvironmentId == environmentId && s.Name == name, ct); if (row is null) db.Add(row = new() { OrganizationId = org, EnvironmentId = environmentId, Name = name });
        row.Result = result; row.Code = code; row.Message = message.Length > 500 ? message[..500] : message; row.Tool = tool; row.CheckedBy = actor; row.CheckedAt = time.GetUtcNow();
    }, ct);
    public Task<Dictionary<string, SecretCheck>> ChecksAsync(string org, string environmentId, CancellationToken ct) => tenancy.RunAsync(org, async db => (await db.Set<CheckRow>().AsNoTracking().Where(s => s.OrganizationId == org && s.EnvironmentId == environmentId).ToListAsync(ct)).ToDictionary(s => s.Name, s => new SecretCheck(s.Result, s.Code, s.Message, s.Tool, s.CheckedAt)), ct);

    /// <summary>Whether it is set, for which origin, by whom and when. Never the value or anything made from it.</summary>
    public Task<Dictionary<string, (string Origin, string SetBy, DateTimeOffset SetAt)>> StatusAsync(string org, string environmentId, CancellationToken ct) => tenancy.RunAsync(org, async db => (await db.Set<SecretRow>().Where(s => s.OrganizationId == org && s.EnvironmentId == environmentId && !EF.Functions.Like(s.Name, "%|%")).Select(s => new { s.Name, s.Origin, s.SetBy, s.SetAt }).ToListAsync(ct)).ToDictionary(s => s.Name, s => (s.Origin, s.SetBy, s.SetAt)), ct);

    /// <summary>How the stored sign-ins fetch their tokens. The names of shared ones only.</summary>
    public Task<Dictionary<string, SignInRecipe>> RenewalsAsync(string org, string environmentId, CancellationToken ct) => tenancy.RunAsync(org, async db => (await db.Set<SecretRow>().Where(s => s.OrganizationId == org && s.EnvironmentId == environmentId && s.Renewal != null && !EF.Functions.Like(s.Name, "%|%")).Select(s => new { s.Name, s.Renewal }).ToListAsync(ct)).ToDictionary(s => s.Name, s => System.Text.Json.JsonSerializer.Deserialize<SignInRecipe>(s.Renewal!, JsonText.Web)!), ct);

    // ---- each person's own account ----
    public static string Own(string reference, string person) => $"{reference}|{person}";
    public Task<Dictionary<string, (string Origin, DateTimeOffset SetAt)>> OwnStatusAsync(string org, string environmentId, string person, CancellationToken ct) => tenancy.RunAsync(org, async db => { var end = "|" + person; return (await db.Set<SecretRow>().Where(s => s.OrganizationId == org && s.EnvironmentId == environmentId && s.Name.EndsWith(end)).Select(s => new { s.Name, s.Origin, s.SetAt }).ToListAsync(ct)).ToDictionary(s => s.Name[..^end.Length], s => (s.Origin, s.SetAt)); }, ct);
    /// <summary>Deletes everything that a person stored in an organisation they leave.</summary>
    internal static async Task<List<string>> RemovePersonAsync(PlatformDb db, string org, string person, CancellationToken ct) { var end = "|" + person; var rows = await db.Set<SecretRow>().Where(s => s.OrganizationId == org && s.Name.EndsWith(end)).ToListAsync(ct); db.RemoveRange(rows); return [.. rows.Select(r => CacheKey(org, r.EnvironmentId, r.Name))]; }
    internal void Forget(IEnumerable<string> removed) { foreach (var k in removed) Forget(k); }

    // ---- tokens that end ----
    /// <summary>Runs to its end even if the caller hangs up: a refresh token that was exchanged must be stored, or the sign-in is lost.</summary>
    private async Task<string> TokenAsync(string key, string org, string env, string reference, Cached c, string secret)
    {
        var turn = _turns.GetOrAdd(key, _ => new(1)); await turn.WaitAsync();
        try
        {
            var now = time.GetUtcNow(); if (_tokens.TryGetValue(key, out var t) && t.Version >= c.Version && t.Until > now) return t.Failed is { } f ? throw f : t.Value;
            // An administrator, another process or a call before this one may have changed the sign-in while this call waited for its turn. Address and secret are read together.
            var seen = _changes.GetValueOrDefault(key); static CodedException Moved() => new("BACKEND_UNAVAILABLE", "The API sign-in was changed at this moment.", "Try again.");
            try { var latest = await LoadAsync(org, env, reference, CancellationToken.None); if (latest?.Renewal is null) throw Moved(); if (latest.Version != c.Version) { c = latest; secret = await OpenAsync(c, CancellationToken.None); } }
            catch (Exception e) when (e is not CodedException && _changes.GetValueOrDefault(key) == seen && !c.Renewal!.Contains("\"refresh\"", StringComparison.Ordinal)) { } // a short database outage does not stop a login
            var recipe = System.Text.Json.JsonSerializer.Deserialize<SignInRecipe>(c.Renewal!, JsonText.Web)!; var s = SignInSecret.Of(secret);
            try
            {
                var got = await signIn!.FetchAsync(recipe, s); var version = c.Version;
                if (got.Refresh is { Length: > 0 } next && next != s.Refresh) version = await RotateAsync(org, env, reference, c, s with { Refresh = next }) ?? throw Moved();
                if (_changes.GetValueOrDefault(key) != seen) throw Moved(); var mine = _tokens[key] = new(version, got.Value, now, got.Until);
                if (_changes.GetValueOrDefault(key) != seen) { _tokens.TryRemove(KeyValuePair.Create(key, mine)); throw Moved(); } return got.Value;
            }
            catch (CodedException e) when (_changes.GetValueOrDefault(key) == seen) { _tokens[key] = new(c.Version, "", now, now.AddMinutes(e.Code == "BACKEND_UNAVAILABLE" ? 0.1 : 1), e); throw; }
        }
        finally { turn.Release(); }
    }
    /// <returns>Null when the stored sign-in is no longer the one that was used.</returns>
    private async Task<int?> RotateAsync(string org, string env, string reference, Cached c, SignInSecret next)
    {
        var version = c.Version + 1; var context = Context(org, env, reference, version); var dek = RandomNumberGenerator.GetBytes(32); var wrapped = await keys.WrapAsync(dek, context, CancellationToken.None); var body = Seal(dek, Encoding.UTF8.GetBytes(next.Text()), context); CryptographicOperations.ZeroMemory(dek);
        var changed = 0; for (var i = 1; ; i++)
            try { changed = await tenancy.RunAsync(org, db => db.Set<SecretRow>().Where(s => s.OrganizationId == org && s.EnvironmentId == env && s.Name == reference && s.Version == c.Version).ExecuteUpdateAsync(s => s.SetProperty(x => x.Version, version).SetProperty(x => x.WrappedKey, wrapped).SetProperty(x => x.Ciphertext, body), CancellationToken.None), CancellationToken.None); break; }
            catch (Exception e) when (i < 5 && e is not CodedException) { await Task.Delay(200 * i); }
        _cache.TryRemove(CacheKey(org, env, reference), out _); return changed == 1 ? version : null;
    }
    public bool Refused(string organization, string project, string environment, string reference, string? person)
    {
        if (OrganizationIdOf(organization) is not { } org || EnvironmentIdOf(organization, project, environment) is not { } env) return false; var key = CacheKey(org, env, person is null ? reference : Own(reference, person));
        // A new token that is refused at once will not get better with another one.
        return _tokens.TryGetValue(key, out var t) && t.Failed is null && time.GetUtcNow() - t.Got > TimeSpan.FromSeconds(20) && _tokens.TryRemove(KeyValuePair.Create(key, t));
    }

    /// <summary>Set by the hosted catalogue: turns the names in a release into the environment's ID.</summary>
    public Func<string, string, string, string?> EnvironmentIdOf { get; set; } = (_, _, _) => null;
    public Func<string, string?> OrganizationIdOf { get; set; } = _ => null;

    public ValueTask<StoredCredential?> GetAsync(string organization, string project, string environment, string reference, CredentialUse use, CancellationToken ct) { use.Require(reference, denied); return ReadAsync(organization, project, environment, use.Person is { } p ? Own(reference, p) : reference, ct); }
    private Task<Cached?> LoadAsync(string org, string env, string reference, CancellationToken ct) => tenancy.RunAsync(org, async db => await db.Set<SecretRow>().AsNoTracking().SingleOrDefaultAsync(s => s.OrganizationId == org && s.EnvironmentId == env && s.Name == reference, ct) is { } r ? new Cached(r.Origin, r.WrappedKey, r.Ciphertext, Context(org, env, reference, r.Version), time.GetUtcNow(), r.Version, r.Renewal) : null, ct);
    private async Task<string> OpenAsync(Cached c, CancellationToken ct) { var dek = await keys.UnwrapAsync(c.Wrapped, c.Context, ct); var plain = Open(dek, c.Sealed, c.Context); var text = Encoding.UTF8.GetString(plain); CryptographicOperations.ZeroMemory(dek); CryptographicOperations.ZeroMemory(plain); return text; }
    private async ValueTask<StoredCredential?> ReadAsync(string organization, string project, string environment, string reference, CancellationToken ct)
    {
        if (OrganizationIdOf(organization) is not { } org || EnvironmentIdOf(organization, project, environment) is not { } env) return null;
        var key = CacheKey(org, env, reference); var now = time.GetUtcNow(); var seen = _changes.GetValueOrDefault(key); _cache.TryGetValue(key, out var c);
        // Encrypted data may be reused for 15 minutes, so that a short database outage does not stop calls. A fresh copy is preferred after one minute.
        if (c is null || now - c.Read > TimeSpan.FromMinutes(1))
            try { c = await LoadAsync(org, env, reference, ct); if (c is null) _cache.TryRemove(key, out _); else { _cache[key] = c; if (_changes.GetValueOrDefault(key) != seen) _cache.TryRemove(key, out _); } }
            catch (Exception e) when (e is not OperationCanceledException) { if (c is null || now - c.Read > TimeSpan.FromMinutes(15)) return null; }
        if (c is null) return null;
        string text; try { text = await OpenAsync(c, ct); } catch (CryptographicException) { return null; }
        if (c.Renewal is null) return new StoredCredential(new(text), c.Origin); if (signIn is null) return null;
        return new StoredCredential(new(await TokenAsync(key, org, env, reference, c, text).WaitAsync(ct)), c.Origin);
    }
    public async ValueTask<bool> IsSetAsync(string organization, string project, string environment, string reference, CancellationToken ct) { var c = await ReadAsync(organization, project, environment, reference, ct); c?.Value.Dispose(); return c is not null; }
}
