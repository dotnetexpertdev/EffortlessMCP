using System.Diagnostics;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using EffortlessMCP.Shared;

namespace EffortlessMCP.Features.RuntimeFleet.Contracts;

/// <summary>Folders of a private runtime, with permissions checked every time it starts.</summary>
public sealed class RuntimePaths
{
    public string Root { get; }
    public string Config => Path.Combine(Root, "config");
    public string Secrets => Path.Combine(Root, "secrets");
    public string Logs { get; }
    public string Channel { get; }

    public RuntimePaths(string root, string? logs = null)
    {
        Root = Path.GetFullPath(root); Logs = logs is null ? Path.Combine(Root, "logs") : Path.GetFullPath(logs);
        Channel = OperatingSystem.IsWindows() ? "effortlessmcp-" + JsonText.Hash(Encoding.UTF8.GetBytes(Root.ToUpperInvariant()))[..24] : Path.Combine(Root, "control.sock");
    }

    public static string DefaultRoot => OperatingSystem.IsWindows() ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "EffortlessMCP") : "/var/lib/effortlessmcp";

    public void Prepare()
    {
        foreach (var d in new[] { Root, Config, Secrets, Logs })
        {
            RefuseLink(d);
            if (Directory.Exists(d)) continue;
            if (OperatingSystem.IsWindows()) CreateWindows(d); else Directory.CreateDirectory(d, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
        CheckPermissions();
    }

    /// <summary>Stops when another account could read a secret or change what is served.</summary>
    public void CheckPermissions()
    {
        if (OperatingSystem.IsWindows()) CheckWindows(Root);
        foreach (var d in new[] { Secrets, Config })
            foreach (var p in Directory.EnumerateFileSystemEntries(d, "*", SearchOption.AllDirectories).Prepend(d))
            {
                RefuseLink(p);
                if (OperatingSystem.IsWindows()) CheckWindows(p);
                else if ((File.GetUnixFileMode(p) & (UnixFileMode.GroupRead | UnixFileMode.GroupWrite | UnixFileMode.GroupExecute | UnixFileMode.OtherRead | UnixFileMode.OtherWrite | UnixFileMode.OtherExecute)) != 0)
                    throw new CodedException("PREFLIGHT_FAILED", $"Other accounts can reach '{p}'.", $"Run: chmod -R go-rwx '{d}'");
            }
    }

    /// <summary>Makes a folder that only this account can open, whatever the default rights of the session are. On Windows it inherits the rights of the folder above.</summary>
    public static void Own(string path)
    {
        Directory.CreateDirectory(path); if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }

    public static void RefuseLink(string path)
    {
        var i = Directory.Exists(path) ? (FileSystemInfo)new DirectoryInfo(path) : new FileInfo(path);
        if (i.Exists && i.LinkTarget is not null) throw new CodedException("PREFLIGHT_FAILED", $"'{path}' is a link to another place.", "Remove the link and start again.");
    }

    [SupportedOSPlatform("windows")]
    private static void CreateWindows(string path)
    {
        using var me = WindowsIdentity.GetCurrent(); var s = new DirectorySecurity(); s.SetAccessRuleProtection(true, false);
        foreach (var id in new IdentityReference[] { me.User!, new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null), new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null) })
            s.AddAccessRule(new FileSystemAccessRule(id, FileSystemRights.FullControl, InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!); new DirectoryInfo(path).Create(s);
    }

    /// <summary>The service's own account. Windows derives the number from the name, so it is known before the service exists.</summary>
    private const string ServiceSid = "S-1-5-80-401363065-3569993048-793092966-486264043-297374119";
    /// <summary>This account, the service, administrators and the system. Nobody else may own or reach the data.</summary>
    [SupportedOSPlatform("windows")]
    public static bool Trusted(IdentityReference? who)
    {
        using var me = WindowsIdentity.GetCurrent();
        return who is SecurityIdentifier s && (s == me.User || s.Value == ServiceSid || s.IsWellKnown(WellKnownSidType.BuiltinAdministratorsSid) || s.IsWellKnown(WellKnownSidType.LocalSystemSid));
    }

    [SupportedOSPlatform("windows")]
    public static void CheckWindows(string path)
    {
        FileSystemSecurity s = Directory.Exists(path) ? new DirectoryInfo(path).GetAccessControl() : new FileInfo(path).GetAccessControl();
        if (!Trusted(s.GetOwner(typeof(SecurityIdentifier)))) throw new CodedException("PREFLIGHT_FAILED", $"'{path}' belongs to another account.", "Look at what is in it, move it away, and start again.");
        foreach (FileSystemAccessRule r in s.GetAccessRules(true, true, typeof(SecurityIdentifier)))
            if (r.AccessControlType == AccessControlType.Allow && !Trusted(r.IdentityReference)) throw new CodedException("PREFLIGHT_FAILED", $"Other accounts can reach '{path}'.", $"Run in an administrator prompt: icacls \"{path}\" /inheritance:r /remove:g *{((SecurityIdentifier)r.IdentityReference).Value}");
    }

    /// <summary>One process per data folder. The holder's process ID is in the lock file.</summary>
    public FileStream Lock()
    {
        var path = Path.Combine(Root, "runtime.lock"); RefuseLink(path);
        try
        {
            var o = new FileStreamOptions { Mode = FileMode.OpenOrCreate, Access = FileAccess.ReadWrite, Share = OperatingSystem.IsWindows() ? FileShare.Read : FileShare.None };
            if (!OperatingSystem.IsWindows()) o.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            var f = new FileStream(path, o);
            f.SetLength(0); f.Write(Encoding.ASCII.GetBytes(Environment.ProcessId.ToString(System.Globalization.CultureInfo.InvariantCulture))); f.Flush(true); return f;
        }
        catch (IOException)
        {
            var holder = "another process"; try { using var r = new StreamReader(new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite)); holder = $"process {r.ReadToEnd()}"; } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            throw new CodedException("PREFLIGHT_FAILED", $"The data folder is already in use by {holder}.", "Stop that process, or choose another data folder.");
        }
    }
}

/// <summary>Protects bytes so that only this service on this machine can read them.</summary>
public interface IProtector { byte[] Protect(byte[] plain, string purpose); byte[] Unprotect(byte[] sealedBytes, string purpose); }

[SupportedOSPlatform("windows")]
public sealed class WindowsProtector : IProtector
{
    // Never LocalMachine: any process on the computer could open that.
    public byte[] Protect(byte[] plain, string purpose) => ProtectedData.Protect(plain, Encoding.UTF8.GetBytes(purpose), DataProtectionScope.CurrentUser);
    public byte[] Unprotect(byte[] sealedBytes, string purpose)
    {
        // Windows opens a LocalMachine blob whatever scope is asked for, so its own flag is read: after the version, provider, key version and key ID.
        if (sealedBytes.Length < 44 || (BitConverter.ToUInt32(sealedBytes, 40) & 4) != 0) throw new CryptographicException("This secret was protected for the whole computer, not for this service.");
        return ProtectedData.Unprotect(sealedBytes, Encoding.UTF8.GetBytes(purpose), DataProtectionScope.CurrentUser);
    }
}

/// <summary>AES-256-GCM with a key that is kept outside the secrets folder.</summary>
public sealed class KeyFileProtector(byte[] key) : IProtector
{
    public byte[] Protect(byte[] plain, string purpose)
    {
        var o = new byte[12 + 16 + plain.Length]; RandomNumberGenerator.Fill(o.AsSpan(0, 12));
        using var a = new AesGcm(key, 16); a.Encrypt(o.AsSpan(0, 12), plain, o.AsSpan(28), o.AsSpan(12, 16), Encoding.UTF8.GetBytes(purpose)); return o;
    }
    public byte[] Unprotect(byte[] sealedBytes, string purpose)
    {
        if (sealedBytes.Length < 28) throw new CryptographicException("short");
        var o = new byte[sealedBytes.Length - 28];
        using var a = new AesGcm(key, 16); a.Decrypt(sealedBytes.AsSpan(0, 12), sealedBytes.AsSpan(28), sealedBytes.AsSpan(12, 16), o, Encoding.UTF8.GetBytes(purpose)); return o;
    }

    /// <summary>The key comes from systemd, from a file named by the administrator, or, for a run by hand, from a file beside the data.</summary>
    public static IProtector Open(RuntimePaths paths, string? keyFile)
    {
        if (OperatingSystem.IsWindows()) return new WindowsProtector();
        var systemd = Environment.GetEnvironmentVariable("CREDENTIALS_DIRECTORY") is { Length: > 0 } c ? Path.Combine(c, "secret-key") : null;
        var file = systemd is not null && File.Exists(systemd) ? systemd : keyFile;
        if (file is null)
        {
            file = Path.Combine(paths.Root, "secret-key");
            if (!File.Exists(file)) AtomicFile.Write(file, Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)));
        }
        RuntimePaths.RefuseLink(file);
        if (file != systemd && (File.GetUnixFileMode(file) & (UnixFileMode.OtherRead | UnixFileMode.OtherWrite | UnixFileMode.GroupWrite)) != 0) throw new CodedException("PREFLIGHT_FAILED", $"Other accounts can reach '{file}'.", $"Run: chmod 0400 '{file}'");
        byte[] key; try { key = Convert.FromBase64String(File.ReadAllText(file).Trim()); } catch (FormatException) { key = []; }
        return key.Length == 32 ? new KeyFileProtector(key) : throw new CodedException("PREFLIGHT_FAILED", $"'{file}' does not hold a 256-bit key in base64.", "Create it with: openssl rand -base64 32");
    }
}
