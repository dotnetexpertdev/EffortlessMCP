using System.Security.Cryptography;
using EffortlessMCP.Shared;

namespace EffortlessMCP.Features.RuntimeFleet.Contracts;

/// <summary>Signs configuration with the online key. The offline root, which this process never sees, signed the key set that names it.</summary>
public sealed class ConfigSigner : IDisposable
{
    private readonly ECDsa _key; private readonly KeySet _set; private readonly byte[] _challenge;
    public string KeySetDocument { get; }
    public int KeySetVersion => _set.Version;
    public string KeyId { get; }

    public ConfigSigner(string privateKeyPem, string keySet, byte[] trustRoot)
    {
        _key = ECDsa.Create(); _key.ImportFromPem(privateKeyPem); KeyId = Jws.KeyId(_key.ExportSubjectPublicKeyInfo()); KeySetDocument = keySet.Trim();
        _set = Jws.Verify<KeySet>(KeySetDocument, Purpose.KeySet, id => id == Jws.KeyId(trustRoot) ? trustRoot : null).Payload;
        if (!_set.Active.ContainsKey(KeyId)) throw new CodedException("PREFLIGHT_FAILED", "The signing key is not listed in the key set.", "Sign a new key set with the offline root.");
        _challenge = SHA256.HashData([.. "effortlessmcp-challenge"u8, .. _key.ExportPkcs8PrivateKey()]);
    }
    public string Sign<T>(string purpose, T payload) => Jws.Sign(_key, purpose, payload);
    public T Verify<T>(string jws, string purpose) => Jws.Verify<T>(jws, purpose, id => _set.Active.TryGetValue(id, out var k) ? Convert.FromBase64String(k) : null).Payload;

    /// <summary>A challenge that proves itself, so that nothing is stored for a caller who is not known yet.</summary>
    public string Challenge(DateTimeOffset now) { var t = $"{now.ToUnixTimeSeconds()}.{B64.Encode(RandomNumberGenerator.GetBytes(16))}"; return $"{t}.{B64.Encode(HMACSHA256.HashData(_challenge, System.Text.Encoding.ASCII.GetBytes(t)))}"; }
    public bool IsChallenge(string c, DateTimeOffset now)
    {
        var p = c.Split('.'); if (p.Length != 3 || !long.TryParse(p[0], out var at) || now.ToUnixTimeSeconds() - at is < 0 or > 300) return false;
        try { return CryptographicOperations.FixedTimeEquals(B64.Decode(p[2]), HMACSHA256.HashData(_challenge, System.Text.Encoding.ASCII.GetBytes($"{p[0]}.{p[1]}"))); } catch (FormatException) { return false; }
    }
    public void Dispose() => _key.Dispose();
}
