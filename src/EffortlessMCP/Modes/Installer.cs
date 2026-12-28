using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using EffortlessMCP.Features.RuntimeFleet.Contracts;
using EffortlessMCP.Features.Security.Contracts;
using EffortlessMCP.Shared;

namespace EffortlessMCP.Modes;

public sealed record PackageFile(string Path, string Sha256, long Size);
public sealed record PackageManifest(string Version, string Commit, string Platform, IReadOnlyList<PackageFile> Files);

/// <summary>What the service will be, shown to the administrator before anything changes.</summary>
public sealed record InstallPlan(string Version, string Program, string Data, string Logs, string Service, string Account, IPAddress Bind, int Port, string? Management, IReadOnlyList<string> Extra);

/// <summary>
/// Installs the runtime as a service of the operating system. Everything a run creates is remembered and taken away again if a step fails,
/// until the runtime is enrolled: from then on the code is used up, so the rest is kept and the same command continues.
/// </summary>
public static class Installer
{
    private static readonly string[] Passed = ["public-url", "allow-host", "allow-egress", "allow-http"];

    public static async Task<int> RunAsync(Options o, bool json, CancellationToken ct)
    {
        IServiceHost host = OperatingSystem.IsWindows() ? new WindowsHost() : OperatingSystem.IsLinux() ? new LinuxHost() : throw new CodedException("PLATFORM_UNSUPPORTED", "The service can be installed on Windows and Linux only.");
        host.Preflight(); var source = AppContext.BaseDirectory; var manifest = ReadManifest(source); var before = host.Existing();
        if (before is not null && before.Version != manifest.Version) throw new CodedException("CONFLICT", $"Version {before.Version} is already installed.", "Changing the version of an installed service is not available yet. Nothing was changed.");
        var data = new RuntimePaths(RuntimePaths.DefaultRoot, host.Logs); var enrolled = File.Exists(Path.Combine(data.Config, "identity.json")); var management = o["management"];
        if (!enrolled && management is null) throw new UsageException("--management <address> is needed, from the page where you made the enrolment code.");
        if (management is not null) using (new ManagementClient(management, TimeProvider.System)) { } // refuses an address that is not https
        var bind = IPAddress.TryParse(o["bind"] ?? before?.Bind.ToString() ?? "127.0.0.1", out var ip) ? ip : throw new UsageException("--bind must be an IP address.");
        var port = before is not null && !o.Has("port") ? before.Port : FreePort(bind, o, before?.Port);
        var extra = Passed.SelectMany(n => o.All(n).SelectMany(v => new[] { "--" + n, v })).ToList(); if (extra.Count == 0 && before is not null) extra = [.. before.Extra];
        // Everything that the service would refuse at its start is refused here, before a working service is touched.
        _ = new EgressGuard(new(false, Given(extra, "allow-egress"), Given(extra, "allow-http"))); if (Given(extra, "public-url").Any(u => !Uri.TryCreate(u, UriKind.Absolute, out _))) throw new UsageException("--public-url must be a full address.");
        try { using var l = new TcpListener(bind, 0); l.Start(); } catch (SocketException) { throw new CodedException("PREFLIGHT_FAILED", $"This computer cannot listen on {bind}.", "Use one of its own addresses, or 127.0.0.1."); }
        var plan = new InstallPlan(manifest.Version, Path.Combine(host.Programs, manifest.Version), data.Root, data.Logs, host.Service, host.Account, bind, port, management, extra);
        Say(json, new { step = "preflight", status = "passed" }, null);
        Console.Error.WriteLine($"""
            EffortlessMCP {plan.Version} will make these changes:
              Program   {plan.Program}
              Data      {plan.Data}
              Logs      {plan.Logs}
              Service   {plan.Service} (starts automatically, account {plan.Account})
              Address   http://{new IPEndPoint(bind, port)} ({(IPAddress.IsLoopback(bind) ? "this computer only" : "reachable from the network")})
            {(management is null ? "" : $"  Connects  {management} (outbound)\n")}{(extra.Count == 0 ? "" : $"  Options   {string.Join(' ', extra)}\n")}
            """);
        if (!o.Has("yes") && !Cli.Ask("Continue?")) return Cli.Fail(json, "APPROVAL_REQUIRED", "Nothing was changed.", "Answer y, or add --yes to accept this plan.", Exit.Failed);
        var code = enrolled ? null : Cli.ReadSecret("Enrolment code: ", o.Has("code-stdin")); var journal = new InstallJournal(host.Programs); var step = "files"; var settings = host.Settings();
        try
        {
            host.PlaceFiles(plan, manifest, source, journal); Say(json, new { step, status = "passed", path = plan.Program }, "[1/5] Files installed"); ct.ThrowIfCancellationRequested();
            step = "service"; host.Register(plan, journal); host.Record($"Installation of EffortlessMCP {plan.Version} started."); Say(json, new { step, status = "registered", unit = host.Service }, "[2/5] Service registered"); ct.ThrowIfCancellationRequested();
            step = "start"; host.Start(); await WaitAsync(data, host, ct);
            step = "enroll"; if (code is not null)
            {
                var r = await LocalChannel.SendAsync(data, new("enroll", Secret: code, Management: management, Label: o["label"]), ct); if (!r.Ok) throw new CodedException(r.Code ?? "BACKEND_ERROR", r.Message ?? "", r.Code == "ENROLL_INVALID" ? "Make a new code on the Runtimes page of the environment, then run this command again." : r.Next);
                enrolled = true;
            }
            var s = await StatusAsync(data, ct); Say(json, new { step, status = code is null ? "kept" : "passed", runtimeId = s.GetProperty("runtime").GetString() }, code is null ? "[3/5] Runtime was already enrolled" : "[3/5] Runtime enrolled");
            step = "configuration"; s = await ConfigurationAsync(o, json, data, s, ct);
            step = "health"; await FinishAsync(json, s, plan, ct); journal.Finish(); host.Record($"Installation of EffortlessMCP {plan.Version} finished."); return Exit.Ok;
        }
        catch (Exception e) when (e is not OutOfMemoryException) // whatever went wrong, nothing may be left half installed
        {
            var c = e as CodedException ?? new CodedException(e is UnauthorizedAccessException ? "PERMISSION_DENIED" : e is OperationCanceledException ? "APPROVAL_REQUIRED" : "BACKEND_ERROR", e is OperationCanceledException ? "The installation was stopped." : e is UsageException ? e.Message : $"A file or program could not be used ({e.GetType().Name}).");
            if (host.Denied() is { } denied) Console.Error.WriteLine($"The system's access protection denied: {denied}");
            host.Record($"Installation of EffortlessMCP {plan.Version} failed at step '{step}': {c.Code}.");
            if (!enrolled && step == "enroll") enrolled = await FinishedAsync(data, host);
            if (enrolled)
            {
                var back = settings is not null && settings != host.Settings(); if (back) try { host.Stop(); host.Restore(settings!); host.Start(); } catch (CodedException) { back = false; }
                return Cli.Fail(json, c.Code, $"Step '{step}' failed: {c.Message}", $"{(c.Next is null ? "" : c.Next + " ")}{(back ? "The earlier settings of the service were put back." : "The runtime is enrolled and was kept. To continue, run: effortlessmcp install --yes")}", Exit.For(c));
            }
            var left = journal.Undo(what => host.Remove(what, plan), host.Stop);
            return Cli.Fail(json, c.Code, $"Step '{step}' failed: {c.Message}", $"{(c.Next is null ? "" : c.Next + " ")}{(left.Count == 0 ? "Everything this command created was removed." : $"These could not be removed: {string.Join(", ", left)}.")}", Exit.For(c));
        }
    }

    private static List<string> Given(List<string> extra, string name) => [.. extra.Where((_, i) => i % 2 == 1 && extra[i - 1] == "--" + name)];

    /// <summary>The service may have finished enrolling after this command stopped waiting. Then the code is used up, and nothing may be removed.</summary>
    private static async Task<bool> FinishedAsync(RuntimePaths data, IServiceHost host)
    {
        var f = Path.Combine(data.Config, "identity.json"); for (var i = 0; i < 20 && !File.Exists(f); i++) await Task.Delay(250, CancellationToken.None);
        if (File.Exists(f)) return true; try { host.Stop(); } catch (CodedException) { } if (!File.Exists(f)) return false; try { host.Start(); } catch (CodedException) { } return true;
    }

    private static void Say(bool json, object data, string? text) { if (json) Cli.Say(true, data, ""); else if (text is not null) Console.WriteLine(text); }

    private static PackageManifest ReadManifest(string folder)
    {
        var f = Path.Combine(folder, "manifest.json"); if (!File.Exists(f)) throw new CodedException("PREFLIGHT_FAILED", "The package's file list (manifest.json) is missing.", "Unpack the whole package, then run the program inside it.");
        PackageManifest m; try { m = JsonSerializer.Deserialize<PackageManifest>(File.ReadAllBytes(f), JsonText.Web)!; } catch (JsonException) { throw new CodedException("PREFLIGHT_FAILED", "The package's file list is damaged.", "Download the package again."); }
        if (m.Version != Product.Version || m.Files is not { Count: > 0 }) throw new CodedException("PREFLIGHT_FAILED", "The package's file list belongs to another version.", "Download the package again.");
        foreach (var x in m.Files) if (x.Path != Path.GetFileName(x.Path) || !File.Exists(Path.Combine(folder, x.Path)) || HashOf(Path.Combine(folder, x.Path)) != x.Sha256) throw new CodedException("PREFLIGHT_FAILED", $"'{UntrustedName(x.Path)}' differs from the package's file list.", "Download the package again.");
        return m;
    }
    private static string UntrustedName(string s) => new([.. s.Where(c => !char.IsControl(c)).Take(80)]);
    internal static string HashOf(string path) { using var s = File.OpenRead(path); return Convert.ToHexStringLower(SHA256.HashData(s)); }

    /// <summary>Copies beside the final place, checks what arrived, and renames. An existing equal copy is left alone.</summary>
    internal static void Copy(InstallPlan p, PackageManifest m, string source, InstallJournal journal, Action<string> createFolder, Action<string>? finish = null)
    {
        var top = Path.GetDirectoryName(p.Program)!; RuntimePaths.RefuseLink(top); RuntimePaths.RefuseLink(p.Program);
        if (Directory.Exists(p.Program))
        {
            foreach (var f in m.Files) { var at = Path.Combine(p.Program, f.Path); RuntimePaths.RefuseLink(at); if (!File.Exists(at) || HashOf(at) != f.Sha256) throw new CodedException("CONFLICT", $"'{at}' differs from this package.", "Remove that folder yourself if it is not in use, then run the command again."); }
            var known = m.Files.Select(f => f.Path).Append("manifest.json").ToHashSet(StringComparer.Ordinal); if (Directory.EnumerateFileSystemEntries(p.Program).Select(x => Path.GetFileName(x)!).FirstOrDefault(n => !known.Contains(n)) is { } strange) throw new CodedException("CONFLICT", $"'{Path.Combine(p.Program, UntrustedName(strange))}' does not belong to this package.", "Remove it, then run the command again.");
            return;
        }
        if (!Directory.Exists(top)) { createFolder(top); journal.Add("programs"); }
        foreach (var old in Directory.EnumerateDirectories(top, ".new-*")) Directory.Delete(old, recursive: true); // from a run that was cut off
        var staged = Path.Combine(top, ".new-" + Guid.NewGuid().ToString("N")); journal.Add("files"); createFolder(staged);
        foreach (var f in m.Files) { var to = Path.Combine(staged, f.Path); File.Copy(Path.Combine(source, f.Path), to); if (HashOf(to) != f.Sha256) throw new CodedException("PREFLIGHT_FAILED", "A file changed while it was copied.", "Download the package again."); finish?.Invoke(to); }
        File.Copy(Path.Combine(source, "manifest.json"), Path.Combine(staged, "manifest.json")); finish?.Invoke(Path.Combine(staged, "manifest.json")); Directory.Move(staged, p.Program);
    }

    internal static void RemoveFiles(InstallPlan p)
    {
        var top = Path.GetDirectoryName(p.Program)!; if (!Directory.Exists(top)) return; foreach (var old in Directory.EnumerateDirectories(top, ".new-*")) Directory.Delete(old, recursive: true);
        for (var i = 0; Directory.Exists(p.Program); i++) try { Directory.Delete(p.Program, recursive: true); } catch (Exception e) when (e is IOException or UnauthorizedAccessException && i < 20) { Thread.Sleep(500); } // a program that has just ended can hold its file for a moment
    }

    private static int FreePort(IPAddress bind, Options o, int? own)
    {
        var first = o.Int("port", 7410, 1, 65535); var last = o.Has("port") ? first : 7429; if (own == first) return first;
        for (var p = first; p <= last; p++) try { using var l = new TcpListener(bind, p) { ExclusiveAddressUse = true }; l.Start(); return p; } catch (SocketException) { }
        throw new CodedException("PORT_IN_USE", first == last ? $"Port {first} is in use." : $"Ports {first} to {last} are in use.", "Free the port, or choose another with --port.");
    }

    private static async Task WaitAsync(RuntimePaths paths, IServiceHost host, CancellationToken ct)
    {
        for (var t = Stopwatch.StartNew(); ;)
        {
            try { await StatusAsync(paths, ct); return; } catch (CodedException e) when (e.Code == "RUNTIME_UNKNOWN") { }
            if (t.Elapsed > TimeSpan.FromSeconds(30) || host.Failed()) throw new CodedException("PREFLIGHT_FAILED", $"The service did not start. {Doctor.LastFailure(paths) ?? host.LastWords() ?? "It gave no reason."}");
            await Task.Delay(300, ct);
        }
    }
    private static async Task<JsonElement> StatusAsync(RuntimePaths paths, CancellationToken ct) => (await LocalChannel.SendAsync(paths, new("status"), ct)) is { Ok: true, Data: { } d } ? d : throw new CodedException("PERMISSION_DENIED", "The service did not answer this account.");

    private static async Task<JsonElement> ConfigurationAsync(Options o, bool json, RuntimePaths paths, JsonElement s, CancellationToken ct)
    {
        for (var t = Stopwatch.StartNew(); s.GetProperty("projects").GetArrayLength() == 0 && t.Elapsed < TimeSpan.FromSeconds(8); await Task.Delay(300, ct)) s = await StatusAsync(paths, ct);
        var list = s.GetProperty("projects"); if (list.GetArrayLength() == 0) { Say(json, new { step = "configuration", status = "missing" }, "[4/5] No release has been published for this environment yet. It is loaded as soon as one is."); return s; }
        if (list.EnumerateArray().Any(p => p.TryGetProperty("pendingRevision", out _)) && await Cli.AcceptAsync(o, json, list, ct)) s = await StatusAsync(paths, ct);
        var first = s.GetProperty("projects")[0]; var pending = first.TryGetProperty("pendingRevision", out var w) ? w.GetInt32() : (int?)null; var active = first.TryGetProperty("revision", out var r) ? r.GetInt32() : (int?)null;
        Say(json, new { step = "configuration", status = pending is null ? "passed" : "waiting", revision = pending ?? active }, pending is null ? $"[4/5] Configuration verified (revision {active})" : $"[4/5] Revision {pending} waits for your acceptance. Run: effortlessmcp project accept"); return s;
    }

    private static async Task FinishAsync(bool json, JsonElement s, InstallPlan plan, CancellationToken ct)
    {
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(5) }; var at = $"http://{new IPEndPoint(plan.Bind.Equals(IPAddress.Any) ? IPAddress.Loopback : plan.Bind.Equals(IPAddress.IPv6Any) ? IPAddress.IPv6Loopback : plan.Bind, plan.Port)}";
        try { if (await http.GetStringAsync(new Uri(at + "/health/live"), ct) != "live") throw new HttpRequestException(); } catch (Exception e) when (e is HttpRequestException or TaskCanceledException) { throw new CodedException("PREFLIGHT_FAILED", $"The service runs, but {at} does not answer.", $"Run: effortlessmcp doctor"); }
        var projects = s.GetProperty("projects").EnumerateArray().Where(p => p.TryGetProperty("revision", out _)).Select(p => $"{at}/mcp/{p.GetProperty("name").GetString()!.Replace('.', '/')}").ToList(); var need = s.GetProperty("credentials").EnumerateArray().Where(c => !c.GetProperty("set").GetBoolean()).Select(c => c.GetProperty("reference").GetString()).Distinct().ToList();
        var next = projects.Count == 0 ? (s.GetProperty("projects").GetArrayLength() == 0 ? "Publish a release for this environment." : "effortlessmcp project accept") : need.Count > 0 ? string.Join("\nNext: ", need.Select(n => $"effortlessmcp credential set {n}")) : "Connect an AI host to the address above.";
        Say(json, new { step = "health", status = "passed", endpoint = projects.FirstOrDefault() ?? at, program = Path.Combine(plan.Program, OperatingSystem.IsWindows() ? "effortlessmcp.exe" : "effortlessmcp"), next }, $"[5/5] Health check passed\nEndpoint: {projects.FirstOrDefault() ?? at}\nProgram: {Path.Combine(plan.Program, OperatingSystem.IsWindows() ? "effortlessmcp.exe" : "effortlessmcp")}\nNext: {next}");
    }

    /// <summary>Runs a program of the operating system by its full path and gives its output. Arguments are never put together as one text.</summary>
    internal static (int Code, string Out) Run(string program, string[] args, byte[]? stdin = null)
    {
        var i = new ProcessStartInfo(program) { RedirectStandardOutput = true, RedirectStandardError = true, RedirectStandardInput = true, UseShellExecute = false, WorkingDirectory = Path.GetPathRoot(Environment.SystemDirectory) is { Length: > 0 } r ? r : "/" }; foreach (var a in args) i.ArgumentList.Add(a);
        i.Environment["LC_ALL"] = "C"; using var p = Process.Start(i)!; var o = p.StandardOutput.ReadToEndAsync(); var e = p.StandardError.ReadToEndAsync(); if (stdin is not null) p.StandardInput.BaseStream.Write(stdin); p.StandardInput.Close();
        if (!p.WaitForExit(90_000)) { p.Kill(true); return (-1, "it did not finish in 90 seconds"); } p.WaitForExit(); return (p.ExitCode, (o.Result + e.Result).Trim());
    }
    internal static string Must(string program, params string[] args) { var (c, t) = Run(program, args); return c == 0 ? t : throw new CodedException("PREFLIGHT_FAILED", $"'{Path.GetFileName(program)} {args.FirstOrDefault()}' failed ({c}): {new string([.. t.ReplaceLineEndings(" ").Take(300)])}"); }
}

/// <summary>
/// What an unfinished installation has created, written down before each step. A run that fails removes these things. If the run itself is cut off, by a
/// power failure for example, the next run reads the list, and continues or removes them. Things that were there before are never in the list.
/// </summary>
public sealed class InstallJournal
{
    private readonly string _file; private readonly List<string> _made;
    public InstallJournal(string programs) { _file = Path.Combine(programs, "install-journal"); RuntimePaths.RefuseLink(_file); _made = File.Exists(_file) ? [.. File.ReadAllLines(_file).Where(l => l.Length > 0)] : []; }

    public void Add(string what) { if (_made.Contains(what)) return; _made.Add(what); AtomicFile.Write(_file, string.Join('\n', _made)); }
    public void Finish() { _made.Clear(); File.Delete(_file); }

    /// <summary>Removes everything in the list, the last one first, and returns what is still there.</summary>
    public List<string> Undo(Action<string> remove, Action stop)
    {
        var left = new List<string>(); if (_made.Count == 0) return left;
        void Try(string what, Action a) { try { a(); } catch (Exception e) when (e is not OutOfMemoryException) { left.Add(what); } }
        Try("the running service", stop); File.Delete(_file); foreach (var what in Enumerable.Reverse(_made)) Try(what, () => remove(what));
        if (left.Count > 0 && Directory.Exists(Path.GetDirectoryName(_file))) Try("the list of these things", () => AtomicFile.Write(_file, string.Join('\n', _made.Where(left.Contains)))); return left;
    }
}

public interface IServiceHost
{
    string Service { get; } string Account { get; } string Programs { get; } string? Logs { get; }
    /// <summary>Checks rights and platform. Changes nothing.</summary>
    void Preflight();
    InstallPlan? Existing();
    void PlaceFiles(InstallPlan p, PackageManifest m, string source, InstallJournal journal);
    void Register(InstallPlan p, InstallJournal journal);
    /// <summary>What the operating system has stored for this service, so that a repair which fails can put it back.</summary>
    string? Settings(); void Restore(string settings);
    /// <summary>Removes one thing named in the journal. It is not an error if it is gone already.</summary>
    void Remove(string what, InstallPlan p);
    /// <summary>A line in the log of the operating system. It never holds the code or an address.</summary>
    void Record(string text);
    void Start(); void Stop(); bool Failed(); string? LastWords(); string? Denied();
}

/// <summary>systemd, with a user of its own that can write to two folders and nothing else.</summary>
[UnsupportedOSPlatform("windows")]
public sealed class LinuxHost : IServiceHost
{
    private const string Unit = "/etc/systemd/system/effortlessmcp.service", Etc = "/etc/effortlessmcp", User = "effortlessmcp", KeyName = "secret-key"; private int _systemd;
    public string Service => "effortlessmcp.service"; public string Account => User; public string Programs => "/opt/effortlessmcp"; public string? Logs => "/var/log/effortlessmcp";
    private static readonly string[] Folders = ["/usr/bin/", "/usr/sbin/", "/bin/", "/sbin/"], RestoreLabels = ["-R", "/opt/effortlessmcp"];
    private static string Bin(string n) => Folders.Select(d => d + n).FirstOrDefault(File.Exists) ?? throw new CodedException("PLATFORM_UNSUPPORTED", $"The program '{n}' is missing on this computer.");
    [DllImport("libc"), DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)] private static extern uint geteuid();

    public void Preflight()
    {
        if (!Directory.Exists("/run/systemd/system")) throw new CodedException("PLATFORM_UNSUPPORTED", "This computer does not run systemd.", "Run it in a container, or start it with: effortlessmcp serve --mode private");
        if (geteuid() != 0) throw new CodedException("PRIVILEGE_REQUIRED", "Installing a service needs root.", "Run it with sudo. Nothing was changed.");
        var v = Installer.Must(Bin("systemctl"), "--version"); _systemd = int.TryParse(v.Split(' ', 3).ElementAtOrDefault(1), NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) ? n : 0;
        if (_systemd < 247) throw new CodedException("PLATFORM_UNSUPPORTED", $"systemd {_systemd} is too old. Version 247 or later is needed.");
        foreach (var d in new[] { Programs, Etc, "/var/lib/effortlessmcp", "/var/log/effortlessmcp", Unit, Path.Combine(Etc, KeyName), Path.Combine(Etc, KeyName + ".cred") }) RuntimePaths.RefuseLink(d);
        foreach (var d in new[] { Programs, Etc }) if (Directory.Exists(d) && (Installer.Must(Bin("stat"), "-c", "%u", d) != "0" || (File.GetUnixFileMode(d) & (UnixFileMode.GroupWrite | UnixFileMode.OtherWrite)) != 0)) throw new CodedException("PREFLIGHT_FAILED", $"Other accounts can change '{d}'.", $"Run: chown root:root '{d}' && chmod go-w '{d}'");
    }

    public InstallPlan? Existing()
    {
        if (!File.Exists(Unit) || File.ReadLines(Unit).FirstOrDefault(l => l.StartsWith("ExecStart=", StringComparison.Ordinal)) is not { } line) return null;
        var a = Unquote(line["ExecStart=".Length..]); var port = a.IndexOf("--port"); var bind = a.IndexOf("--bind"); if (port < 0 || bind < 0 || a[0].Split('/') is not [_, "opt", "effortlessmcp", var version, _]) throw new CodedException("CONFLICT", $"'{Unit}' was not made by this program.", "Move it away, then run the command again.");
        return new(version, Path.GetDirectoryName(a[0])!, "", "", Service, Account, IPAddress.Parse(a[bind + 1]), int.Parse(a[port + 1], CultureInfo.InvariantCulture), null, a[(Math.Max(port, bind) + 2)..]);
    }

    public void PlaceFiles(InstallPlan p, PackageManifest m, string source, InstallJournal journal)
    {
        const UnixFileMode open = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute | UnixFileMode.GroupRead | UnixFileMode.GroupExecute | UnixFileMode.OtherRead | UnixFileMode.OtherExecute;
        Installer.Copy(p, m, source, journal, d => { Directory.CreateDirectory(d); File.SetUnixFileMode(d, open); }, f => File.SetUnixFileMode(f, Path.GetFileName(f) == "effortlessmcp" ? open : UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead));
        if (File.Exists("/usr/sbin/restorecon")) Installer.Run("/usr/sbin/restorecon", RestoreLabels);
    }

    public void Register(InstallPlan p, InstallJournal journal)
    {
        if (Installer.Run(Bin("getent"), ["passwd", User]).Code != 0) { journal.Add("user"); Installer.Must(Bin("useradd"), "--system", "--user-group", "--no-create-home", "--home-dir", "/nonexistent", "--shell", "/usr/sbin/nologin", User); }
        if (!Directory.Exists(p.Data)) journal.Add("data"); if (p.Logs is not null && !Directory.Exists(p.Logs)) journal.Add("logs"); // systemd makes them, for the user
        if (!Directory.Exists(Etc)) { journal.Add("settings"); Directory.CreateDirectory(Etc, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute); }
        var sealedKey = Path.Combine(Etc, KeyName + ".cred"); var plainKey = Path.Combine(Etc, KeyName);
        if (!File.Exists(sealedKey) && !File.Exists(plainKey))
        {
            var key = Encoding.ASCII.GetBytes(Convert.ToBase64String(RandomNumberGenerator.GetBytes(32))); journal.Add("key");
            // The operating system seals the key to this computer where it can (systemd 250). Otherwise only root can read the file.
            if (_systemd >= 250 && File.Exists("/usr/bin/systemd-creds") && Installer.Run("/usr/bin/systemd-creds", ["encrypt", "--name=" + KeyName, "-", sealedKey], key).Code == 0) File.SetUnixFileMode(sealedKey, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            else { File.Delete(sealedKey); AtomicFile.Write(plainKey, key); }
            CryptographicOperations.ZeroMemory(key);
        }
        var text = Text(p, File.Exists(sealedKey) ? $"LoadCredentialEncrypted={KeyName}:{sealedKey}" : $"LoadCredential={KeyName}:{plainKey}"); var old = File.Exists(Unit) ? File.ReadAllText(Unit) : null; if (old == text) return;
        if (old is null) journal.Add("service");
        AtomicFile.Write(Unit, text); File.SetUnixFileMode(Unit, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead); Installer.Must(Bin("systemctl"), "daemon-reload"); Installer.Must(Bin("systemctl"), "enable", "effortlessmcp");
        if (old is not null) Installer.Run(Bin("systemctl"), ["stop", "effortlessmcp"]);
    }

    public string? Settings() => File.Exists(Unit) ? File.ReadAllText(Unit) : null;
    public void Restore(string settings) { AtomicFile.Write(Unit, settings); File.SetUnixFileMode(Unit, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead); Installer.Must(Bin("systemctl"), "daemon-reload"); }

    /// <summary>Text for one argument of ExecStart. Percent and dollar signs have a meaning in a unit file.</summary>
    internal static string Quote(string s) => s.Any(char.IsControl) ? throw new UsageException("An option has a control character in it.") : "\"" + s.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("\"", "\\\"", StringComparison.Ordinal).Replace("%", "%%", StringComparison.Ordinal).Replace("$", "$$", StringComparison.Ordinal) + "\"";
    internal static List<string> Unquote(string line)
    {
        var o = new List<string>(); var b = new StringBuilder(); var inside = false;
        for (var i = 0; i < line.Length; i++)
        {
            var c = line[i]; if (c == '"') { if (inside) { o.Add(b.ToString()); b.Clear(); } inside = !inside; }
            else if (inside) { if (c == '\\' || (c is '%' or '$' && i + 1 < line.Length && line[i + 1] == c)) c = line[++i]; b.Append(c); }
        }
        return o;
    }

    internal static string Text(InstallPlan p, string credential) => $"""
        [Unit]
        Description=EffortlessMCP private runtime
        Wants=network-online.target
        After=network-online.target
        StartLimitIntervalSec=300
        StartLimitBurst=5

        [Service]
        Type=notify
        User={User}
        Group={User}
        ExecStart={string.Join(' ', new[] { p.Program + "/effortlessmcp", "serve", "--mode", "private", "--data", p.Data, "--logs", p.Logs, "--bind", p.Bind.ToString(), "--port", p.Port.ToString(CultureInfo.InvariantCulture) }.Concat(p.Extra).Select(Quote))}
        {credential}
        Environment=DOTNET_EnableDiagnostics=0
        Environment=DOTNET_BUNDLE_EXTRACT_BASE_DIR={p.Data}/native
        StateDirectory=effortlessmcp
        StateDirectoryMode=0700
        LogsDirectory=effortlessmcp
        LogsDirectoryMode=0700
        UMask=0077
        KillSignal=SIGTERM
        TimeoutStopSec=35
        Restart=on-failure
        RestartSec=2
        NoNewPrivileges=yes
        CapabilityBoundingSet=
        ProtectSystem=strict
        ProtectHome=yes
        PrivateTmp=yes
        PrivateDevices=yes
        ProtectClock=yes
        ProtectHostname=yes
        ProtectKernelLogs=yes
        ProtectKernelModules=yes
        ProtectKernelTunables=yes
        ProtectControlGroups=yes
        ProtectProc=invisible
        LockPersonality=yes
        RestrictNamespaces=yes
        RestrictRealtime=yes
        RestrictSUIDSGID=yes
        RestrictAddressFamilies=AF_INET AF_INET6 AF_UNIX AF_NETLINK
        SystemCallArchitectures=native

        [Install]
        WantedBy=multi-user.target

        """.ReplaceLineEndings("\n");

    public void Remove(string what, InstallPlan p)
    {
        switch (what)
        {
            case "service": Installer.Run(Bin("systemctl"), ["disable", "--now", "effortlessmcp"]); File.Delete(Unit); Installer.Run(Bin("systemctl"), ["daemon-reload"]); Installer.Run(Bin("systemctl"), ["reset-failed", "effortlessmcp"]); break;
            case "key": File.Delete(Path.Combine(Etc, KeyName + ".cred")); File.Delete(Path.Combine(Etc, KeyName)); break;
            case "settings": if (Directory.Exists(Etc)) Directory.Delete(Etc); break;
            case "logs" when Directory.Exists(p.Logs): Directory.Delete(p.Logs, recursive: true); break;
            case "data" when Directory.Exists(p.Data): Directory.Delete(p.Data, recursive: true); break;
            case "user": if (Installer.Run(Bin("getent"), ["passwd", User]).Code == 0) Installer.Must(Bin("userdel"), User); break;
            case "files": Installer.RemoveFiles(p); break;
            case "programs": if (Directory.Exists(Programs)) Directory.Delete(Programs); break;
            default: break;
        }
    }
    public void Record(string text) { if (File.Exists("/usr/bin/logger")) Installer.Run("/usr/bin/logger", ["-t", "effortlessmcp-install", text]); }
    public void Stop() => Installer.Run(Bin("systemctl"), ["stop", "effortlessmcp"]);
    public void Start() { Installer.Run(Bin("systemctl"), ["reset-failed", "effortlessmcp"]); /* earlier failures must not block a repair */ var (c, t) = Installer.Run(Bin("systemctl"), ["start", "--no-block", "effortlessmcp"]); if (c != 0) throw new CodedException("PREFLIGHT_FAILED", $"The service did not start. {Doctor.LastFailure(new(RuntimePaths.DefaultRoot, Logs)) ?? LastWords() ?? t}"); }
    public bool Failed() => Installer.Run(Bin("systemctl"), ["is-failed", "effortlessmcp"]).Code == 0;
    public string? LastWords() => Installer.Run(Bin("journalctl"), ["-u", "effortlessmcp", "-n", "60", "-o", "cat", "--no-pager"]) is (0, var t) ? t.Split('\n').LastOrDefault(l => l.IndexOf(':', StringComparison.Ordinal) is > 3 and < 40 and var i && l[..i].All(c => char.IsAsciiLetterUpper(c) || c == '_')) : null;
    /// <summary>Where auditd runs, as on Red Hat systems, refusals are in its own file and not in the kernel log.</summary>
    public string? Denied()
    {
        var kernel = Installer.Run(Bin("journalctl"), ["-k", "-n", "200", "-o", "cat", "--no-pager", "--since", "-5min"]) is (0, var t) ? t : ""; var audit = File.Exists("/var/log/audit/audit.log") && Installer.Run(Bin("tail"), ["-n", "400", "/var/log/audit/audit.log"]) is (0, var a) ? a : "";
        var from = DateTimeOffset.UtcNow.AddMinutes(-5).ToUnixTimeSeconds(); bool Recent(string l) => l.IndexOf("msg=audit(", StringComparison.Ordinal) is var i and >= 0 && long.TryParse(l.AsSpan(i + 10, Math.Min(10, l.Length - i - 10)), NumberStyles.None, CultureInfo.InvariantCulture, out var at) && at >= from;
        return kernel.Split('\n').Concat(audit.Split('\n').Where(Recent)).LastOrDefault(l => (l.Contains("avc:  denied", StringComparison.Ordinal) || l.Contains("apparmor=\"DENIED\"", StringComparison.Ordinal)) && l.Contains("effortlessmcp", StringComparison.Ordinal));
    }
}

/// <summary>A Windows service under its own virtual account.</summary>
[SupportedOSPlatform("windows")]
public sealed class WindowsHost : IServiceHost
{
    private const string Name = "EffortlessMCP"; private static readonly string Sc = Path.Combine(Environment.SystemDirectory, "sc.exe");
    public string Service => Name; public string Account => @"NT SERVICE\EffortlessMCP"; public string Programs => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "EffortlessMCP"); public string? Logs => null;
    private static string Key => $@"SYSTEM\CurrentControlSet\Services\{Name}";

    public void Preflight()
    {
        using var me = WindowsIdentity.GetCurrent(); if (!new WindowsPrincipal(me).IsInRole(WindowsBuiltInRole.Administrator)) throw new CodedException("PRIVILEGE_REQUIRED", "Installing a service needs an administrator.", "Open a terminal with 'Run as administrator' and run the command again. Nothing was changed.");
        if (Environment.OSVersion.Version.Build < 17763) throw new CodedException("PLATFORM_UNSUPPORTED", "Windows Server 2019, Windows 10 version 1809, or later is needed.");
        foreach (var d in new[] { Programs, RuntimePaths.DefaultRoot }) RuntimePaths.RefuseLink(d);
        // Any user can make a folder in ProgramData. One that somebody else prepared is never used.
        if (Directory.Exists(RuntimePaths.DefaultRoot)) RuntimePaths.CheckWindows(RuntimePaths.DefaultRoot);
    }

    public InstallPlan? Existing()
    {
        using var k = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(Key); if (k?.GetValue("ImagePath") is not string line) return null;
        var a = Split(line); var port = a.IndexOf("--port"); var bind = a.IndexOf("--bind"); if (port < 0 || bind < 0 || !a[0].StartsWith(Programs + "\\", StringComparison.OrdinalIgnoreCase)) throw new CodedException("CONFLICT", "A service named EffortlessMCP exists that was not made by this program.", "Remove it, then run the command again.");
        var folder = Path.GetDirectoryName(a[0])!; return new(Path.GetFileName(folder), folder, "", "", Service, Account, IPAddress.Parse(a[bind + 1]), int.Parse(a[port + 1], CultureInfo.InvariantCulture), null, a[(Math.Max(port, bind) + 2)..]);
    }

    public void PlaceFiles(InstallPlan p, PackageManifest m, string source, InstallJournal journal) => Installer.Copy(p, m, source, journal, d => Directory.CreateDirectory(d));

    public void Register(InstallPlan p, InstallJournal journal)
    {
        var line = string.Join(' ', new[] { Path.Combine(p.Program, "effortlessmcp.exe"), "serve", "--mode", "private", "--data", p.Data, "--bind", p.Bind.ToString(), "--port", p.Port.ToString(CultureInfo.InvariantCulture) }.Concat(p.Extra).Select(Quote));
        using (var k = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(Key))
            if (k is null) { journal.Add("service"); Installer.Must(Sc, "create", Name, "binPath=", line, "obj=", Account, "start=", "auto", "DisplayName=", "EffortlessMCP private runtime"); }
            else if ((string?)k.GetValue("ImagePath") != line) { Stop(); Installer.Must(Sc, "config", Name, "binPath=", line); }
        Recovery(); Installer.Must(Sc, "failureflag", Name, "1"); Installer.Must(Sc, "sidtype", Name, "unrestricted");
        using (var k = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(Key, writable: true)!) k.SetValue("Environment", new[] { "DOTNET_EnableDiagnostics=0", $"DOTNET_BUNDLE_EXTRACT_BASE_DIR={Path.Combine(p.Data, "native")}" }, Microsoft.Win32.RegistryValueKind.MultiString);
        if (!EventLog.SourceExists(Name)) { journal.Add("event source"); EventLog.CreateEventSource(Name, "Application"); }
        if (Directory.Exists(p.Data)) { RuntimePaths.CheckWindows(p.Data); return; }
        journal.Add("data"); var s = new DirectorySecurity(); s.SetAccessRuleProtection(true, false); foreach (var (id, rights) in new (IdentityReference, FileSystemRights)[] { (new NTAccount(Account).Translate(typeof(SecurityIdentifier)), FileSystemRights.Modify), (new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null), FileSystemRights.FullControl), (new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null), FileSystemRights.FullControl) })
            s.AddAccessRule(new FileSystemAccessRule(id, rights, InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
        new DirectoryInfo(p.Data).Create(s); RuntimePaths.CheckWindows(p.Data); // checked again: it may have appeared a moment before
    }

    public string? Settings() { using var k = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(Key); return k?.GetValue("ImagePath") as string; }
    public void Restore(string settings) => Installer.Must(Sc, "config", Name, "binPath=", settings);

    /// <summary>The rules of CommandLineToArgvW: a backslash is special only before a quotation mark.</summary>
    internal static string Quote(string s)
    {
        if (s.Any(char.IsControl)) throw new UsageException("An option has a control character in it."); var b = new StringBuilder("\""); var slashes = 0;
        foreach (var c in s) { if (c == '\\') { slashes++; continue; } b.Append('\\', c == '"' ? slashes * 2 + 1 : slashes).Append(c); slashes = 0; }
        return b.Append('\\', slashes * 2).Append('"').ToString();
    }
    internal static List<string> Split(string line)
    {
        var o = new List<string>(); var b = new StringBuilder(); var inside = false; var slashes = 0;
        foreach (var c in line)
        {
            if (c == '\\') { slashes++; continue; }
            if (c == '"') { b.Append('\\', slashes / 2); if (slashes % 2 == 1) b.Append('"'); else { if (inside) { o.Add(b.ToString()); b.Clear(); } inside = !inside; } slashes = 0; continue; }
            b.Append('\\', slashes); slashes = 0; if (inside) b.Append(c); else b.Clear();
        }
        return o;
    }

    public void Remove(string what, InstallPlan p)
    {
        switch (what)
        {
            case "data" when Directory.Exists(p.Data): Directory.Delete(p.Data, recursive: true); break;
            case "event source": if (EventLog.SourceExists(Name)) EventLog.DeleteEventSource(Name); break;
            case "service": using (var k = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(Key)) if (k is null) return; Installer.Must(Sc, "delete", Name); break;
            case "files": Installer.RemoveFiles(p); break;
            case "programs": if (Directory.Exists(Programs)) Directory.Delete(Programs); break;
            default: break;
        }
    }
    public void Record(string text) { try { EventLog.WriteEntry(Name, text, EventLogEntryType.Information, 1); } catch (Exception e) when (e is InvalidOperationException or ArgumentException or System.ComponentModel.Win32Exception or System.Security.SecurityException) { } }

    /// <summary>Asks the service to stop and waits until its process has ended, because until then its files are in use.</summary>
    public void Stop()
    {
        var text = Installer.Run(Sc, ["queryex", Name]).Out; var id = text.Split('\n').Select(l => l.Split(':', 2)).Where(l => l.Length == 2 && l[0].Trim() == "PID").Select(l => int.TryParse(l[1], out var n) ? n : 0).FirstOrDefault();
        Installer.Run(Sc, ["stop", Name]); if (id == 0) return;
        for (var i = 0; i < 80; i++) { try { Process.GetProcessById(id).Dispose(); } catch (ArgumentException) { return; } Thread.Sleep(500); }
        throw new CodedException("PREFLIGHT_FAILED", "The service did not stop within 40 seconds.");
    }

    /// <summary>Starts again after 2, 5, 10 and 30 seconds, and then no more until five minutes have passed without a failure.</summary>
    private static void Recovery()
    {
        int[] steps = [1, 2000, 1, 5000, 1, 10_000, 1, 30_000, 0, 0]; var memory = Marshal.AllocHGlobal(steps.Length * 4); Marshal.Copy(steps, 0, memory, steps.Length); var a = new FailureActions { Reset = 300, Count = 5, Actions = memory };
        var m = OpenSCManagerW(null, null, 1); var h = m == 0 ? 0 : OpenServiceW(m, Name, 0x12); // change the configuration, and start: Windows asks for both when a restart is among the actions
        try { if (h == 0 || !ChangeServiceConfig2W(h, 2, ref a)) throw new System.ComponentModel.Win32Exception(); } finally { if (h != 0) CloseServiceHandle(h); if (m != 0) CloseServiceHandle(m); Marshal.FreeHGlobal(memory); }
    }
    [StructLayout(LayoutKind.Sequential)] private struct FailureActions { public uint Reset; public nint RebootMessage; public nint Command; public uint Count; public nint Actions; }
    [DllImport("advapi32", CharSet = CharSet.Unicode, SetLastError = true), DefaultDllImportSearchPaths(DllImportSearchPath.System32)] private static extern nint OpenSCManagerW(string? machine, string? database, uint access);
    [DllImport("advapi32", CharSet = CharSet.Unicode, SetLastError = true), DefaultDllImportSearchPaths(DllImportSearchPath.System32)] private static extern nint OpenServiceW(nint manager, string name, uint access);
    [DllImport("advapi32", SetLastError = true), DefaultDllImportSearchPaths(DllImportSearchPath.System32)] private static extern bool ChangeServiceConfig2W(nint service, uint level, ref FailureActions info);
    [DllImport("advapi32"), DefaultDllImportSearchPaths(DllImportSearchPath.System32)] private static extern bool CloseServiceHandle(nint handle);

    public void Start() { if (!Installer.Run(Sc, ["query", Name]).Out.Contains("RUNNING", StringComparison.Ordinal)) Installer.Must(Sc, "start", Name); }
    public bool Failed() => Installer.Run(Sc, ["query", Name]).Out.Contains("STOPPED", StringComparison.Ordinal);
    public string? LastWords() => null; public string? Denied() => null;
}

/// <summary>Says what is wrong with an installed or running runtime. It changes nothing and shows no secret.</summary>
public static class Doctor
{
    private const string FailureFile = "start-failure.txt";
    public static void Remember(RuntimePaths p, CodedException? e)
    {
        try { var f = Path.Combine(p.Logs, FailureFile); if (e is null) File.Delete(f); else if (Directory.Exists(p.Logs)) AtomicFile.Write(f, $"{e.Code}: {e.Message}{(e.Next is null ? "" : " " + e.Next)}"); } catch (Exception x) when (x is IOException or UnauthorizedAccessException) { }
    }
    public static string? LastFailure(RuntimePaths p) { try { return File.ReadAllText(Path.Combine(p.Logs, FailureFile)); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; } }

    public static async Task<int> RunAsync(Options o, bool json, CancellationToken ct)
    {
        IServiceHost? host = o.Has("data") ? null : OperatingSystem.IsWindows() ? new WindowsHost() : new LinuxHost(); var paths = new RuntimePaths(o["data"] ?? RuntimePaths.DefaultRoot, o["logs"] ?? host?.Logs); var bad = 0; JsonElement? s = null;
        void Line(string check, bool ok, string text) { if (!ok) bad++; Cli.Say(json, new { check, status = ok ? "passed" : "failed", message = text }, $"{(ok ? "ok      " : "PROBLEM ")}{check}: {text}"); }
        try { var r = await LocalChannel.SendAsync(paths, new("status"), ct); s = r.Ok ? r.Data : throw new CodedException(r.Code!, r.Message!, r.Next); Line("service", true, "it runs and answers"); }
        catch (CodedException e) when (e.Code == "PERMISSION_DENIED") { throw; }
        catch (CodedException) when (host?.Denied() is { } denied) { Line("service", false, $"it does not run. The system's access protection denied: {denied.Trim()}"); }
        catch (CodedException) { Line("service", false, (LastFailure(paths) ?? host?.LastWords()) is { } why ? $"it does not run. The last start failed: {why}" : "it does not run, and no failed start was recorded."); }
        try { if (Directory.Exists(paths.Root)) { paths.CheckPermissions(); Line("folders", true, "only the service and administrators can reach them"); } else Line("folders", false, $"'{paths.Root}' does not exist. Run: effortlessmcp install"); } catch (CodedException e) { Line("folders", false, $"{e.Message} {e.Next}"); } catch (Exception e) when (e is UnauthorizedAccessException or IOException) { Line("folders", false, "they cannot be read by this account"); }
        try { var free = new DriveInfo(Directory.Exists(paths.Logs) ? paths.Logs : AppContext.BaseDirectory).AvailableFreeSpace / 1024 / 1024; Line("disk", free >= 200, $"{free} MiB free{(free < 200 ? ", so logging has stopped. Calls go on" : "")}"); } catch (IOException) { }
        if (s is { } x)
        {
            Line("enrolment", x.TryGetProperty("runtime", out var id) && id.ValueKind == JsonValueKind.String, id.ValueKind == JsonValueKind.String ? $"{id}" : "this runtime is not enrolled. Run: effortlessmcp enroll --management <address>");
            if (x.TryGetProperty("problem", out var p) && p.ValueKind == JsonValueKind.String) Line("management", false, p.GetString()!); else if (x.TryGetProperty("lastContact", out var c) && c.ValueKind == JsonValueKind.String) Line("management", true, $"last contact {c}");
            Line("configuration", x.GetProperty("ready").GetBoolean(), x.GetProperty("ready").GetBoolean() ? "active" : x.GetProperty("projects").EnumerateArray().Any(q => q.TryGetProperty("pendingRevision", out _)) ? "a revision waits for your acceptance. Run: effortlessmcp project accept" : "no configuration is active");
            foreach (var q in x.GetProperty("projects").EnumerateArray()) if (q.TryGetProperty("problem", out var w) && w.ValueKind == JsonValueKind.String) Line(q.GetProperty("name").GetString()!, false, w.GetString()!);
            foreach (var q in x.GetProperty("credentials").EnumerateArray()) if (!q.GetProperty("set").GetBoolean()) Line("credential", false, $"'{q.GetProperty("reference").GetString()}' for {q.GetProperty("origin").GetString()} is missing. Run: effortlessmcp credential set {q.GetProperty("reference").GetString()}");
        }
        return bad == 0 ? Exit.Ok : Exit.Failed;
    }
}
