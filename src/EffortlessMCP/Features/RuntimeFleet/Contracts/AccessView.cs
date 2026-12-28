using System.Collections.Frozen;
using System.Security.Cryptography;
using System.Text;
using EffortlessMCP.Features.Security.Contracts;

namespace EffortlessMCP.Features.RuntimeFleet.Contracts;

public sealed class AccessView : IAccessView
{
    private readonly FrozenSet<string> _tools, _subjects, _issuers; private readonly FrozenDictionary<string, int> _narrowed; private readonly byte[] _key;
    private readonly FrozenDictionary<string, KeyVerifier> _keys;
    public AccessView(EnvironmentAccess a, bool trustworthy = true)
    {
        Trustworthy = trustworthy; EnvironmentDisabled = a.Disabled; AnonymousRefused = a.AnonymousRefused; _tools = a.DisabledTools.ToFrozenSet(); _subjects = a.RevokedSubjects.ToFrozenSet(); _issuers = a.RefusedIssuers.ToFrozenSet();
        _narrowed = a.NarrowedTools.ToFrozenDictionary(); _keys = a.Keys.ToFrozenDictionary(k => k.Id); _key = Convert.FromBase64String(a.VerifierKey);
    }
    public static AccessView Unverified { get; } = new(new("", "", "", true, [], new Dictionary<string, int>(), [], [], 0, "", []), trustworthy: false);

    public bool EnvironmentDisabled { get; }
    public bool Trustworthy { get; }
    public bool AnonymousRefused { get; }
    public bool IsToolDenied(string toolId, int activeRelease) => _tools.Contains(toolId) || (_narrowed.TryGetValue(toolId, out var at) && activeRelease < at);
    /// <summary>An access key that is no longer listed was revoked, also for a call that began before that.</summary>
    public bool IsSubjectRevoked(string principalId) => _subjects.Contains(principalId) || (principalId.StartsWith("key:", StringComparison.Ordinal) && !_keys.ContainsKey(principalId[4..]));
    public bool IsIssuerRefused(string issuer) => _issuers.Contains(issuer);

    /// <summary>Null for any key that is unknown, altered, expired or from elsewhere. The reason is never given.</summary>
    public KeyVerifier? FindKey(string presented, DateTimeOffset now)
    {
        if (!AccessKeys.TryId(presented, out var id)) return null;
        var hash = AccessKeys.Hash(_key, presented);
        return _keys.TryGetValue(id, out var k) && CryptographicOperations.FixedTimeEquals(Convert.FromHexString(k.Hash), hash) && k.Expires > now ? k : null;
    }
}

/// <summary>Access keys look like <c>mcpo_ID_SECRET</c>. The secret has 256 random bits.</summary>
public static class AccessKeys
{
    public const string Prefix = "mcpo_";
    public static (string Key, string Id) Create()
    {
        var id = Shared.Ids.Base32(RandomNumberGenerator.GetBytes(5)).ToLowerInvariant();
        return ($"{Prefix}{id}_{Shared.Ids.Base32(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant()}", id);
    }
    public static bool TryId(string key, out string id)
    {
        id = ""; if (!key.StartsWith(Prefix, StringComparison.Ordinal) || key.Length != 5 + 8 + 1 + 52 || key[13] != '_') return false;
        id = key[5..13]; return true;
    }
    public static byte[] Hash(byte[] verifierKey, string key) => HMACSHA256.HashData(verifierKey, Encoding.UTF8.GetBytes(key));
}
