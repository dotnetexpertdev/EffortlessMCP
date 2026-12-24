using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using MCPOnce.Features.Credentials.Data;
using MCPOnce.Shared;
using MCPOnce.Shared.Data;
using Microsoft.EntityFrameworkCore;

namespace MCPOnce.Features.Credentials.Contracts;

/// <summary>Holds the root key. Production uses a managed key service; that provider is added before production hosting.</summary>
public interface IKeyService { ValueTask<byte[]> WrapAsync(byte[] dataKey, byte[] context, CancellationToken ct); ValueTask<byte[]> UnwrapAsync(byte[] wrapped, byte[] context, CancellationToken ct); }

/// <summary>A root key in a file. Accepted only in Development and Proof.</summary>
public sealed class FileKeyService(byte[] root) : IKeyService
{
    public ValueTask<byte[]> WrapAsync(byte[] dataKey, byte[] context, CancellationToken ct) => ValueTask.FromResult(Vault.Seal(root, dataKey, context));
    public ValueTask<byte[]> UnwrapAsync(byte[] wrapped, byte[] context, CancellationToken ct) => ValueTask.FromResult(Vault.Open(root, wrapped, context));
}

/// <summary>Encrypted secrets of hosted environments. There is no way to read one back, except for a call that needs it.</summary>
public sealed class Vault(Tenancy tenancy, IKeyService keys, TimeProvider time, Action<string, string>? denied = null) : ICredentialSource
{
    private sealed record Cached(string Origin, byte[] Wrapped, byte[] Sealed, byte[] Context, DateTimeOffset Read);
    private readonly ConcurrentDictionary<string, Cached> _cache = new(StringComparer.Ordinal);

    internal static byte[] Seal(byte[] key, byte[] plain, byte[] context) { var o = new byte[28 + plain.Length]; RandomNumberGenerator.Fill(o.AsSpan(0, 12)); using var a = new AesGcm(key, 16); a.Encrypt(o.AsSpan(0, 12), plain, o.AsSpan(28), o.AsSpan(12, 16), context); return o; }
    internal static byte[] Open(byte[] key, byte[] b, byte[] context) { var o = new byte[b.Length - 28]; using var a = new AesGcm(key, 16); a.Decrypt(b.AsSpan(0, 12), b.AsSpan(28), b.AsSpan(12, 16), o, context); return o; }
    private static byte[] Context(string org, string environmentId, string name, int version) => Encoding.UTF8.GetBytes($"mcponce-secret|{org}|{environmentId}|{name}|{version}");
    private static string CacheKey(string org, string environmentId, string name) => $"{org}|{environmentId}|{name}";

    public async Task StoreAsync(string org, string environmentId, string name, string origin, Secret value, string actor, CancellationToken ct)
    {
        var text = value.Reveal(); if (text.Length is 0 or > 16 * 1024 || text.AsSpan().ContainsAny('\r', '\n', '\0')) throw new CodedException("INPUT_INVALID", "The secret is empty, too long or has line breaks in it.");
        await tenancy.RunAsync(org, async db =>
        {
            var row = await db.Set<SecretRow>().SingleOrDefaultAsync(s => s.OrganizationId == org && s.EnvironmentId == environmentId && s.Name == name, ct); var version = (row?.Version ?? 0) + 1; var context = Context(org, environmentId, name, version);
            var dek = RandomNumberGenerator.GetBytes(32); var plain = Encoding.UTF8.GetBytes(text);
            if (row is null) db.Add(row = new() { OrganizationId = org, EnvironmentId = environmentId, Name = name });
            row.Version = version; row.Origin = origin; row.WrappedKey = await keys.WrapAsync(dek, context, ct); row.Ciphertext = Seal(dek, plain, context); row.SetBy = actor; row.SetAt = time.GetUtcNow(); await db.Set<CheckRow>().Where(s => s.OrganizationId == org && s.EnvironmentId == environmentId && s.Name == name).ExecuteDeleteAsync(ct);
            CryptographicOperations.ZeroMemory(dek); CryptographicOperations.ZeroMemory(plain);
        }, ct);
        Forget(CacheKey(org, environmentId, name));
    }

    public async Task<bool> DeleteAsync(string org, string environmentId, string name, CancellationToken ct) { var n = await tenancy.RunAsync(org, db => db.Set<SecretRow>().Where(s => s.OrganizationId == org && s.EnvironmentId == environmentId && s.Name == name).ExecuteDeleteAsync(ct), ct); Forget(CacheKey(org, environmentId, name)); return n > 0; }
    /// <summary>After the change is saved, and also for a read that began before it and has not finished: that one must not put the old value back.</summary>
    private void Forget(string key) { _changes.AddOrUpdate(key, 1, (_, v) => v + 1); _cache.TryRemove(key, out _); }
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
    public Task<Dictionary<string, (string Origin, string SetBy, DateTimeOffset SetAt)>> StatusAsync(string org, string environmentId, CancellationToken ct) => tenancy.RunAsync(org, async db => (await db.Set<SecretRow>().Where(s => s.OrganizationId == org && s.EnvironmentId == environmentId).Select(s => new { s.Name, s.Origin, s.SetBy, s.SetAt }).ToListAsync(ct)).ToDictionary(s => s.Name, s => (s.Origin, s.SetBy, s.SetAt)), ct);

    /// <summary>Set by the hosted catalogue: turns the names in a release into the environment's ID.</summary>
    public Func<string, string, string, string?> EnvironmentIdOf { get; set; } = (_, _, _) => null;
    public Func<string, string?> OrganizationIdOf { get; set; } = _ => null;

    public ValueTask<StoredCredential?> GetAsync(string organization, string project, string environment, string reference, CredentialUse use, CancellationToken ct) { use.Require(reference, denied); return ReadAsync(organization, project, environment, reference, ct); }
    private async ValueTask<StoredCredential?> ReadAsync(string organization, string project, string environment, string reference, CancellationToken ct)
    {
        if (OrganizationIdOf(organization) is not { } org || EnvironmentIdOf(organization, project, environment) is not { } env) return null;
        var key = CacheKey(org, env, reference); var now = time.GetUtcNow(); var seen = _changes.GetValueOrDefault(key); _cache.TryGetValue(key, out var c);
        // Encrypted data may be reused for 15 minutes, so that a short database outage does not stop calls. A fresh copy is preferred after one minute.
        if (c is null || now - c.Read > TimeSpan.FromMinutes(1))
            try { c = await tenancy.RunAsync(org, async db => await db.Set<SecretRow>().AsNoTracking().SingleOrDefaultAsync(s => s.OrganizationId == org && s.EnvironmentId == env && s.Name == reference, ct) is { } r ? new Cached(r.Origin, r.WrappedKey, r.Ciphertext, Context(org, env, reference, r.Version), now) : null, ct); if (c is null) _cache.TryRemove(key, out _); else { _cache[key] = c; if (_changes.GetValueOrDefault(key) != seen) _cache.TryRemove(key, out _); } }
            catch (Exception e) when (e is not OperationCanceledException) { if (c is null || now - c.Read > TimeSpan.FromMinutes(15)) return null; }
        if (c is null) return null;
        try { var dek = await keys.UnwrapAsync(c.Wrapped, c.Context, ct); var plain = Open(dek, c.Sealed, c.Context); var s = new StoredCredential(new(Encoding.UTF8.GetString(plain)), c.Origin); CryptographicOperations.ZeroMemory(dek); CryptographicOperations.ZeroMemory(plain); return s; }
        catch (CryptographicException) { return null; }
    }
    public async ValueTask<bool> IsSetAsync(string organization, string project, string environment, string reference, CancellationToken ct) { var c = await ReadAsync(organization, project, environment, reference, ct); c?.Value.Dispose(); return c is not null; }
}
