using System.Collections.Concurrent;
using System.Text.Json;
using EffortlessMCP.Features.Observability.Contracts;
using EffortlessMCP.Features.McpRuntime.Contracts;
using EffortlessMCP.Features.RuntimeFleet.Contracts;
using EffortlessMCP.Features.Security.Contracts;
using EffortlessMCP.Features.ToolRegistry.Contracts;
using EffortlessMCP.Shared;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;

namespace EffortlessMCP.Features.Identity.Contracts;

/// <summary>Access keys and access tokens take separate paths, chosen by the form of the value. A value that fails one is never tried on the other.</summary>
public sealed class InboundAuthenticator(IssuerKeys keys, TimeProvider time) : IInboundAuthenticator
{
    private static readonly string[] Types = ["at+jwt", "application/at+jwt", "JWT"];
    private static readonly JsonWebTokenHandler Handler = new() { MapInboundClaims = false, MaximumTokenSizeInBytes = 16 * 1024 };

    public async ValueTask<Principal?> AuthenticateAsync(string? authorization, Snapshot snapshot, IAccessView access, string resource, CancellationToken ct)
    {
        if (authorization is null || !authorization.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)) return null;
        var value = authorization[7..].Trim(); if (value.Length is 0 or > 16 * 1024) return null;
        var view = access as AccessView;
        if (value.StartsWith(AccessKeys.Prefix, StringComparison.Ordinal))
            return view?.FindKey(value, time.GetUtcNow()) is { } k ? new("key:" + k.Id, "key", k.Scopes.ToHashSet(StringComparer.Ordinal), new HashSet<string>()) : null;
        JsonWebToken token;
        try { token = Handler.ReadJsonWebToken(value); } catch (Exception e) when (e is ArgumentException or SecurityTokenException) { return null; }
        var issuer = snapshot.Release.Policy.Issuers.FirstOrDefault(i => i.Issuer == token.Issuer);
        if (issuer is null || view?.IsIssuerRefused(issuer.Term) == true) return null;
        var signing = await keys.GetAsync(issuer, token.Kid, ct); if (signing.Count == 0) return null;
        var r = await Handler.ValidateTokenAsync(token, new TokenValidationParameters
        {
            ValidIssuer = issuer.Issuer, ValidAudience = resource, IssuerSigningKeys = signing, ValidAlgorithms = issuer.Algorithms, ValidTypes = Types, TryAllIssuerSigningKeys = false,
            RequireSignedTokens = true, RequireExpirationTime = true, ValidateIssuerSigningKey = true, ClockSkew = TimeSpan.FromSeconds(60),
            LifetimeValidator = (from, to, _, p) => { var now = time.GetUtcNow().UtcDateTime; return to is { } t && t + p.ClockSkew > now && (from is null || from - p.ClockSkew <= now); },
        });
        if (!r.IsValid || string.IsNullOrEmpty(token.Subject)) return null;
        return new($"{issuer.Issuer}#{token.Subject}", "user", Words(token, "scope").Concat(Words(token, "scp")).ToHashSet(StringComparer.Ordinal), Words(token, issuer.GroupsClaim).ToHashSet(StringComparer.Ordinal));
    }

    private static string[] Words(JsonWebToken t, string claim)
    {
        // Read from the verified payload itself: the library's typed lookup does not return a plain text claim as JSON.
        using var d = JsonDocument.Parse(B64.Decode(t.EncodedPayload)); if (!d.RootElement.TryGetProperty(claim, out var v)) return [];
        return v.ValueKind switch { JsonValueKind.String => v.GetString()!.Split(' ', StringSplitOptions.RemoveEmptyEntries), JsonValueKind.Array => [.. v.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String).Select(x => x.GetString()!)], _ => [] };
    }
}

/// <summary>Signing keys of the trusted sign-in services. Read hourly, once more for an unknown key, and never used after 24 hours without contact.</summary>
public sealed class IssuerKeys(EgressGuard guard, TimeProvider time, ILogger<IssuerKeys>? log = null) : IDisposable
{
    private sealed record Held(IReadOnlyList<SecurityKey> Keys, DateTimeOffset Fetched);
    private sealed class Entry { public volatile Held Have = new([], DateTimeOffset.MinValue); public DateTimeOffset Tried = DateTimeOffset.MinValue; public Task Reading = Task.CompletedTask; public readonly Lock Turn = new(); }
    private readonly ConcurrentDictionary<(string Issuer, string Metadata), Entry> _entries = new();
    private readonly HttpClient _http = guard.CreateClient(TimeSpan.FromSeconds(5));

    public async Task<IReadOnlyList<SecurityKey>> GetAsync(TrustedIssuer issuer, string? keyId, CancellationToken ct)
    {
        var e = _entries.GetOrAdd((issuer.Issuer, MetadataOf(issuer)), _ => new()); var now = time.GetUtcNow();
        if (now - e.Have.Fetched > TimeSpan.FromHours(1) || !e.Have.Keys.Any(k => k.KeyId == keyId))
        {
            // Everybody waits for the same reading, and it belongs to nobody: a caller who hangs up must not take the keys from the others.
            Task reading; lock (e.Turn) { if (e.Reading.IsCompleted && now - e.Tried > TimeSpan.FromMinutes(1)) { e.Tried = now; e.Reading = Task.Run(() => ReadKeysAsync(e, issuer, now), CancellationToken.None); } reading = e.Reading; }
            await reading.WaitAsync(ct);
        }
        var have = e.Have; return now - have.Fetched < TimeSpan.FromHours(24) ? [.. have.Keys.Where(k => k.KeyId == keyId)] : [];
    }

    private async Task ReadKeysAsync(Entry e, TrustedIssuer issuer, DateTimeOffset now)
    {
        try { e.Have = new(await FetchAsync(issuer), now); }
        catch (Exception x) { log?.KeysNotRead(new Uri(issuer.Issuer).Host, Reason(x)); } // the cached keys stay in use
    }

    /// <summary>The kinds of failure, never their text: that can hold what the other side sent.</summary>
    private static string Reason(Exception? x) { var names = new List<string>(); for (; x is not null; x = x.InnerException) names.Add(x is CodedException c ? c.Code : x.GetType().Name); return string.Join(" < ", names); }

    /// <summary>The address that is really read. The cache uses it as well, so two customers share an entry only when they mean the same address.</summary>
    private static string MetadataOf(TrustedIssuer i) => string.IsNullOrWhiteSpace(i.MetadataUrl) ? i.Issuer.TrimEnd('/') + "/.well-known/openid-configuration" : i.MetadataUrl;

    private async Task<IReadOnlyList<SecurityKey>> FetchAsync(TrustedIssuer issuer)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(10)); var at = new Uri(MetadataOf(issuer));
        using var meta = JsonDocument.Parse(await ReadAsync(at, at.Port, limit.Token));
        if (meta.RootElement.GetProperty("issuer").GetString() != issuer.Issuer) throw new InvalidOperationException("issuer");
        var set = new JsonWebKeySet(System.Text.Encoding.UTF8.GetString(await ReadAsync(new Uri(meta.RootElement.GetProperty("jwks_uri").GetString()!), at.Port, limit.Token)));
        return [.. set.Keys.Where(k => k.Kty is "RSA" or "EC" && k.Use is null or "" or "sig")];
    }

    private async Task<byte[]> ReadAsync(Uri uri, int approvedPort, CancellationToken ct)
    {
        guard.CheckUri(uri, approvedPort);
        using var res = await _http.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, ct); res.EnsureSuccessStatusCode();
        await using var s = await res.Content.ReadAsStreamAsync(ct); using var ms = new MemoryStream(); var b = new byte[8192]; int n;
        while ((n = await s.ReadAsync(b, ct)) > 0) { ms.Write(b, 0, n); if (ms.Length > 256 * 1024) throw new InvalidOperationException("size"); }
        return ms.ToArray();
    }
    public void Dispose() => _http.Dispose();
}
