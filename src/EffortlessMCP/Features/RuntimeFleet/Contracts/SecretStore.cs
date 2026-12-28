using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using EffortlessMCP.Features.Credentials.Contracts;
using EffortlessMCP.Shared;

namespace EffortlessMCP.Features.RuntimeFleet.Contracts;

/// <summary>Backend secrets of a private runtime. They are entered here and never leave this computer. Nothing can read one back except a call.</summary>
public sealed class SecretStore(RuntimePaths paths, IProtector protector, Action<string, string>? denied = null) : ICredentialSource
{
    private sealed record Entry(string Origin, string Value);
    private static string Scope(string project, string environment, string reference) => $"{project}/{environment}/{reference}";
    private string FileFor(string scope) => Path.Combine(paths.Secrets, JsonText.Hash(Encoding.UTF8.GetBytes(scope))[..40] + ".sealed");

    public void Set(string project, string environment, string reference, string origin, string value)
    {
        var scope = Scope(project, environment, reference); var plain = JsonSerializer.SerializeToUtf8Bytes(new Entry(origin, value), JsonText.Web);
        try { AtomicFile.Write(FileFor(scope), protector.Protect(plain, scope)); } finally { CryptographicOperations.ZeroMemory(plain); }
    }
    public bool Remove(string project, string environment, string reference)
    {
        var f = FileFor(Scope(project, environment, reference)); if (!File.Exists(f)) return false; File.Delete(f); return true;
    }

    public ValueTask<StoredCredential?> GetAsync(string organization, string project, string environment, string reference, CredentialUse use, CancellationToken ct) { use.Require(reference, denied); return ReadAsync(project, environment, reference); }
    private ValueTask<StoredCredential?> ReadAsync(string project, string environment, string reference)
    {
        var scope = Scope(project, environment, reference); var f = FileFor(scope); if (!File.Exists(f)) return ValueTask.FromResult<StoredCredential?>(null);
        try
        {
            var plain = protector.Unprotect(File.ReadAllBytes(f), scope);
            try { var e = JsonSerializer.Deserialize<Entry>(plain, JsonText.Web)!; return ValueTask.FromResult<StoredCredential?>(new(new(e.Value), e.Origin)); } finally { CryptographicOperations.ZeroMemory(plain); }
        }
        // Copied from another computer, moved to another name, or damaged: it does not exist for us.
        catch (Exception e) when (e is CryptographicException or JsonException or IOException) { return ValueTask.FromResult<StoredCredential?>(null); }
    }
    public async ValueTask<bool> IsSetAsync(string organization, string project, string environment, string reference, CancellationToken ct) { var c = await ReadAsync(project, environment, reference); c?.Value.Dispose(); return c is not null; }

    /// <summary>The runtime's own signing key, sealed like any other secret.</summary>
    public ECDsa? LoadIdentity()
    {
        var f = Path.Combine(paths.Secrets, "identity.sealed"); if (!File.Exists(f)) return null;
        byte[] plain; try { plain = protector.Unprotect(File.ReadAllBytes(f), "identity"); }
        catch (CryptographicException) { throw new CodedException("PREFLIGHT_FAILED", "The runtime's own key cannot be opened here. It was copied from another computer or account, or the protecting key was replaced.", "Restore the original protecting key, or enrol this computer as a new runtime with an empty data folder."); }
        var k = ECDsa.Create(); k.ImportPkcs8PrivateKey(plain, out _); CryptographicOperations.ZeroMemory(plain); return k;
    }
    public void SaveIdentity(ECDsa key) { var plain = key.ExportPkcs8PrivateKey(); AtomicFile.Write(Path.Combine(paths.Secrets, "identity.sealed"), protector.Protect(plain, "identity")); CryptographicOperations.ZeroMemory(plain); }
}
