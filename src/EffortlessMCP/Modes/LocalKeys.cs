using System.Security.Cryptography;
using EffortlessMCP.Features.RuntimeFleet.Contracts;
using EffortlessMCP.Shared;

namespace EffortlessMCP.Modes;

/// <summary>Makes the keys for using EffortlessMCP on one's own computer. A real service keeps its root key on another, offline computer.</summary>
public static class LocalKeys
{
    public static int Init(string folder)
    {
        folder = Path.GetFullPath(folder); if (File.Exists(Path.Combine(folder, "operator.txt"))) throw new CodedException("CONFLICT", "The folder holds keys already. Nothing was changed."); Directory.CreateDirectory(folder);
        using var root = ECDsa.Create(ECCurve.NamedCurves.nistP256); using var online = ECDsa.Create(ECCurve.NamedCurves.nistP256); var open = online.ExportSubjectPublicKeyInfo();
        void Put(string name, string text) => File.WriteAllText(Path.Combine(folder, name), text);
        Put("root.pem", root.ExportPkcs8PrivateKeyPem()); Put("root.pub", Convert.ToBase64String(root.ExportSubjectPublicKeyInfo())); Put("signing.pem", online.ExportPkcs8PrivateKeyPem());
        Put("keyset.jws", Jws.Sign(root, Purpose.KeySet, new KeySet(1, 1, DateTimeOffset.UtcNow, new Dictionary<string, string> { [Jws.KeyId(open)] = Convert.ToBase64String(open) }, new Dictionary<string, RevokedKey>())));
        Put("vault.key", Convert.ToBase64String(RandomNumberGenerator.GetBytes(32))); Put("operator.txt", Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(12))); return Exit.Ok; // last, because it says that the folder is complete
    }
}
