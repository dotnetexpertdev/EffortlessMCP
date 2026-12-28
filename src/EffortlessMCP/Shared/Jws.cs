using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace EffortlessMCP.Shared;

/// <summary>What a signed document is for. A signature made for one purpose is worthless for another.</summary>
public static class Purpose
{
    public const string Bundle = "effortlessmcp-config+jws", KeySet = "effortlessmcp-keyset+jws", Access = "effortlessmcp-access+jws", RuntimeRequest = "effortlessmcp-request+jws", Update = "effortlessmcp-update+jws", Release = "effortlessmcp-release+jws";
}

/// <summary>Compact JWS with ES256 only. The header is compared with the expected values and never chooses how to verify.</summary>
public static class Jws
{
    public const int MaxBytes = 25 * 1024 * 1024;
    private static CodedException Bad() => new("CONFIG_SIGNATURE_INVALID", "The signature is not valid for this document.");

    public static string KeyId(ReadOnlySpan<byte> publicKey) => B64.Encode(SHA256.HashData(publicKey))[..16];

    public static string Sign<T>(ECDsa key, string purpose, T payload)
    {
        var h = B64.Encode(Encoding.UTF8.GetBytes($$"""{"alg":"ES256","kid":"{{KeyId(key.ExportSubjectPublicKeyInfo())}}","typ":"{{purpose}}"}"""));
        var p = B64.Encode(JsonSerializer.SerializeToUtf8Bytes(payload, JsonText.Strict));
        return $"{h}.{p}.{B64.Encode(key.SignData(Encoding.ASCII.GetBytes($"{h}.{p}"), HashAlgorithmName.SHA256))}";
    }

    /// <summary>Order: size, form, key, purpose, signature. The payload is not looked at until all of them pass.</summary>
    /// <param name="keyFor">Gives the public key for a key ID, or null when the key is unknown or revoked.</param>
    public static (T Payload, string KeyId) Verify<T>(string jws, string purpose, Func<string, byte[]?> keyFor)
    {
        if (jws.Length > MaxBytes) throw new CodedException("CONFIG_INCOMPATIBLE", "The document is larger than 25 MiB.");
        var parts = jws.Trim().Split('.'); string kid;
        if (parts.Length != 3) throw Bad();
        try
        {
            using var hd = JsonDocument.Parse(B64.Decode(parts[0]), new JsonDocumentOptions { AllowDuplicateProperties = false }); var h = hd.RootElement;
            if (h.ValueKind != JsonValueKind.Object || h.EnumerateObject().Count() != 3 || h.GetProperty("alg").GetString() != "ES256" || h.GetProperty("typ").GetString() != purpose) throw Bad();
            kid = h.GetProperty("kid").GetString()!;
            var spki = keyFor(kid) ?? throw Bad();
            using var k = ECDsa.Create(); k.ImportSubjectPublicKeyInfo(spki, out _);
            if (k.KeySize != 256 || !k.VerifyData(Encoding.ASCII.GetBytes($"{parts[0]}.{parts[1]}"), B64.Decode(parts[2]), HashAlgorithmName.SHA256)) throw Bad();
        }
        catch (Exception e) when (e is FormatException or KeyNotFoundException or InvalidOperationException or JsonException or CryptographicException or ArgumentException) { throw Bad(); }
        try { return (JsonSerializer.Deserialize<T>(B64.Decode(parts[1]), JsonText.Strict) ?? throw new JsonException(), kid); }
        catch (Exception e) when (e is JsonException or FormatException) { throw new CodedException("CONFIG_INCOMPATIBLE", "The document has a form that this version does not understand.", "Update the runtime."); }
    }
}
