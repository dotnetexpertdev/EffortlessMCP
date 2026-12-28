using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using EffortlessMCP.Features.RuntimeFleet.Contracts;
using EffortlessMCP.Shared;
using EffortlessMCP.Shared.Data;

namespace EffortlessMCP.Modes;

/// <summary>Commands. Each ends with one of the documented exit codes, and <c>--json</c> gives one JSON object per line.</summary>
public static class Cli
{
    private const string Help = """
        EffortlessMCP makes an HTTP API available to AI hosts through MCP.

          effortlessmcp start [--local-api <port>] [--port <n>] [--no-browser]
          effortlessmcp start --public-url <https address> [--owner <e-mail>]
          effortlessmcp account invite <e-mail>
          effortlessmcp serve --mode private|hosted|selfhosted
          effortlessmcp enroll --management <address> [--label <text>]
          effortlessmcp status [--json]
          effortlessmcp credential set <name> [--tool <read tool> [--input <json>] [--expect <field>]]
          effortlessmcp credential test <name> --tool <read tool> [--input <json>] [--expect <field>]
          effortlessmcp credential remove|list <name>
          effortlessmcp project list
          effortlessmcp project accept [<project>/<environment>] [--accept-file <file>]
          effortlessmcp config import <file>
          effortlessmcp install --management <address> [--port <n>] [--accept-file <file>]
          effortlessmcp doctor [--json]
          effortlessmcp keys init <folder>
          effortlessmcp migrate --database <connection>
          effortlessmcp version [--json]

        Common options: --data <folder>, --json, --yes
        """;

    public static async Task<int> RunAsync(string[] args)
    {
        var json = args.Contains("--json");
        try
        {
            var o = new Options(args); if (o.Has("help") || o.Words.Count == 0) { Console.WriteLine(Help); return o.Words.Count == 0 && !o.Has("help") ? Exit.Usage : Exit.Ok; }
            var environment = Environment.GetEnvironmentVariable("ASPNETCORE_ENVIRONMENT") ?? Environment.GetEnvironmentVariable("DOTNET_ENVIRONMENT") ?? "Production";
            using var stop = new CancellationTokenSource(); if (o.Words[0] is not ("serve" or "start")) Console.CancelKeyPress += (_, e) => { e.Cancel = true; stop.Cancel(); }; var ct = stop.Token;
            return o.Words[0] switch
            {
                "start" => await StartMode.RunAsync(o), "account" when o.Words is [_, "invite", var email] => await StartMode.InviteAsync(o, email), "serve" => await ServeAsync(o, environment), "keys" when o.Words is [_, "init", var folder] => LocalKeys.Init(folder), "version" => Version(json), "enroll" => await EnrolAsync(o, environment, json, ct), "status" => await StatusAsync(o, json, ct),
                "credential" => await CredentialAsync(o, json, ct), "project" => await ProjectAsync(o, json, ct), "config" => await ConfigAsync(o, json, ct), "migrate" => await MigrateAsync(o, ct), "install" => await Installer.RunAsync(o, json, ct), "doctor" => await Doctor.RunAsync(o, json, ct),
                _ => throw new UsageException($"Unknown command '{o.Words[0]}'. Run: effortlessmcp --help"),
            };
        }
        catch (UsageException e) { return Fail(json, "INPUT_INVALID", e.Message, null, Exit.Usage); }
        catch (CodedException e) { return Fail(json, e.Code, e.Message, e.Next, Exit.For(e)); }
        catch (UnauthorizedAccessException) { return Fail(json, "PERMISSION_DENIED", "Access to a file or folder was denied.", OperatingSystem.IsWindows() ? "Run it in an administrator prompt." : "Run it with sudo.", Exit.Permission); }
        catch (OperationCanceledException) { return Exit.Failed; }
        catch (IOException e) { return Fail(json, "BACKEND_ERROR", $"A file or port could not be used ({e.GetType().Name}).", null, Exit.Failed); }
    }
    public static int Fail(bool json, string code, string message, string? next, int exit)
    {
        if (json) Console.WriteLine(JsonSerializer.Serialize(new { status = "failed", code, message, next }, JsonText.Web)); else { Console.Error.WriteLine($"{code}: {message}"); if (next is not null) Console.Error.WriteLine(next); }
        return exit;
    }
    public static void Say(bool json, object data, string text) => Console.WriteLine(json ? JsonSerializer.Serialize(data, JsonText.Web) : text);

    private static Task<int> ServeAsync(Options o, string environment) => o["mode"] switch
    {
        "private" => PrivateMode.RunAsync(o, environment), "hosted" => HostedMode.RunAsync(o, environment), "selfhosted" => HostedMode.RunAsync(o, environment, selfHosted: true),
        null => throw new UsageException("--mode is needed: hosted, private or selfhosted."), var m => throw new UsageException($"Unknown mode '{m}'. Use hosted, private or selfhosted."),
    };

    private static int Version(bool json)
    {
        var rid = System.Runtime.InteropServices.RuntimeInformation.RuntimeIdentifier;
        Say(json, new { version = Product.Version, platform = rid, commit = Product.Commit, mcpRevisions = Product.Revisions, configSchema = new { min = 1, max = Bundle.CurrentSchema } }, $"EffortlessMCP {Product.Version} ({rid})"); return Exit.Ok;
    }

    private static async Task<int> MigrateAsync(Options o, CancellationToken ct)
    {
        var c = o["database"] ?? throw new UsageException("EFFORTLESSMCP_DATABASE or --database is needed, with a role that may create schemas and roles."); var pw = o["app-password-file"] is { } f ? (await File.ReadAllTextAsync(f, ct)).Trim() : null;
        try { var done = await Migrator.RunAsync(c, pw, ct); Console.WriteLine(done.Count == 0 ? "The database is up to date." : $"Applied: {string.Join(", ", done)}"); return Exit.Ok; }
        catch (Npgsql.PostgresException e) { throw new CodedException("PREFLIGHT_FAILED", $"The database refused a statement ({e.SqlState})."); } catch (Npgsql.NpgsqlException) { throw new CodedException("BACKEND_UNAVAILABLE", "The database cannot be reached."); }
    }

    /// <summary>Reads a secret without showing it. Never from an argument.</summary>
    public static string ReadSecret(string prompt, bool fromStdin)
    {
        if (fromStdin || Console.IsInputRedirected) return Console.In.ReadLine()?.TrimEnd('\r') is { Length: > 0 } l ? l : throw new UsageException("Nothing was received on standard input.");
        Console.Error.Write(prompt); var b = new StringBuilder();
        while (true)
        {
            var k = Console.ReadKey(intercept: true); if (k.Key == ConsoleKey.Enter) { Console.Error.WriteLine(); return b.ToString(); }
            if (k.Key == ConsoleKey.Backspace) { if (b.Length > 0) b.Length--; } else if (!char.IsControl(k.KeyChar)) b.Append(k.KeyChar);
        }
    }
    public static bool Ask(string question) { Console.Error.Write(question + " [y/N] "); return Console.ReadLine()?.Trim().ToUpperInvariant() is "Y" or "YES"; }

    /// <summary>Enrols a stopped runtime, or asks a running service to do it so that only the service's own account can open the key.</summary>
    private static async Task<int> EnrolAsync(Options o, string environment, bool json, CancellationToken ct)
    {
        var management = o["management"] ?? throw new UsageException("--management <address> is needed."); var paths = new RuntimePaths(o["data"] ?? RuntimePaths.DefaultRoot, o["logs"]); string id;
        if (await RunningAsync(paths, ct))
        {
            var a = await LocalChannel.SendAsync(paths, new("enroll", Secret: ReadSecret("Enrolment code: ", o.Has("code-stdin")), Management: management, Label: o["label"]), ct); if (!a.Ok) throw new CodedException(a.Code ?? "BACKEND_ERROR", a.Message ?? "", a.Next);
            id = a.Data!.Value.GetProperty("runtime").GetString()!; Say(json, new { step = "enroll", status = "passed", runtimeId = id }, $"Enrolled as {id}. The running service uses it now."); return Exit.Ok;
        }
        // Root does not write into the folder of a service that has less rights. The service enrols itself.
        if (OperatingSystem.IsLinux() && Environment.IsPrivilegedProcess && paths.Root == RuntimePaths.DefaultRoot && File.Exists("/etc/systemd/system/effortlessmcp.service")) throw new CodedException("CONFLICT", "The EffortlessMCP service is installed but not running.", "Start it first: sudo systemctl start effortlessmcp. Then run this command again.");
        paths.Prepare(); using var hold = paths.Lock(); if (File.Exists(Path.Combine(paths.Config, "identity.json"))) throw new CodedException("CONFLICT", "This runtime is already enrolled.", "Use another data folder for a second runtime.");
        var store = new RuntimeStore(paths, Product.TrustRoot(o["trust-root"], environment), new(), new(new(false, [], [])), TimeProvider.System); store.Load(); var secrets = new SecretStore(paths, KeyFileProtector.Open(paths, o["key-file"]));
        id = (await Enrolment.RunAsync(store, secrets, management, ReadSecret("Enrolment code: ", o.Has("code-stdin")), o["label"], Product.Version, TimeProvider.System, ct)).Runtime;
        Say(json, new { step = "enroll", status = "passed", runtimeId = id }, $"Enrolled as {id}.\nStart it with: effortlessmcp serve --mode private{(o["data"] is { } d ? $" --data \"{d}\"" : "")}"); return Exit.Ok;
    }
    private static async Task<bool> RunningAsync(RuntimePaths paths, CancellationToken ct) { if (!File.Exists(Path.Combine(paths.Root, "runtime.lock"))) return false; try { var r = await LocalChannel.SendAsync(paths, new("status"), ct); return r.Code == "PERMISSION_DENIED" ? throw new CodedException(r.Code, r.Message!, r.Next) : r.Ok; } catch (CodedException e) when (e.Code == "RUNTIME_UNKNOWN") { return false; } }

    private static async Task<JsonElement> AskAsync(Options o, LocalRequest r, CancellationToken ct)
    {
        var a = await LocalChannel.SendAsync(new(o["data"] ?? RuntimePaths.DefaultRoot, o["logs"]), r, ct); if (!a.Ok) throw new CodedException(a.Code ?? "BACKEND_ERROR", a.Message ?? "", a.Next); return a.Data ?? JsonText.Element(new { message = a.Message });
    }

    private static async Task<int> StatusAsync(Options o, bool json, CancellationToken ct)
    {
        var s = await AskAsync(o, new("status"), ct); if (json) { Console.WriteLine(s.GetRawText()); return Exit.Ok; }
        string T(JsonElement e, string n) => e.TryGetProperty(n, out var v) ? v.ToString() : "-"; Console.WriteLine($"EffortlessMCP {T(s, "version")}, runtime {T(s, "runtime")}, {(s.GetProperty("ready").GetBoolean() ? "ready" : "not ready")}"); Console.WriteLine($"Address: {T(s, "endpoint")}");
        foreach (var p in s.GetProperty("projects").EnumerateArray()) { Console.WriteLine($"{T(p, "name")}: release {T(p, "release")}, {T(p, "tools")} tools, revision {T(p, "revision")}{(p.TryGetProperty("problem", out var x) ? $"\n  Problem: {x}" : "")}"); foreach (var w in p.GetProperty("waiting").EnumerateArray()) Console.WriteLine($"  Waiting for your acceptance: {w}"); }
        foreach (var c in s.GetProperty("credentials").EnumerateArray()) Console.WriteLine($"Credential {T(c, "reference")} for {T(c, "origin")}: {(c.GetProperty("set").GetBoolean() ? "set" : "missing")}"); return Exit.Ok;
    }

    private static async Task<int> CredentialAsync(Options o, bool json, CancellationToken ct)
    {
        var action = o.Words.ElementAtOrDefault(1); var name = o.Words.ElementAtOrDefault(2); var all = (await AskAsync(o, new("status"), ct)).GetProperty("credentials"); if (action == "list") { Console.WriteLine(json ? all.GetRawText() : string.Join('\n', all.EnumerateArray().Select(c => $"{c.GetProperty("reference")} for {c.GetProperty("origin")}: {(c.GetProperty("set").GetBoolean() ? "set" : "missing")}"))); return Exit.Ok; }
        if (action is not ("set" or "remove" or "test") || name is null) throw new UsageException("Use: effortlessmcp credential set <name>, credential test <name>, credential remove <name> or credential list");
        var found = all.EnumerateArray().Where(c => c.GetProperty("reference").GetString() == name && (o["project"] is null || c.GetProperty("project").GetString() == o["project"]) && (o["env"] is null || c.GetProperty("environment").GetString() == o["env"])).ToList();
        if (found.Count != 1) throw new CodedException("NOT_FOUND", found.Count == 0 ? $"No active configuration uses a credential named '{name}'." : $"Several projects use '{name}'.", found.Count == 0 ? "Run: effortlessmcp status" : "Name one with --project and --env.");
        var f = found[0]; string S(string n) => f.GetProperty(n).GetString()!;
        if (action == "remove") { if (!o.Has("yes") && !Ask($"Remove '{name}' for {S("origin")}? Calls that need it will fail.")) return Fail(json, "APPROVAL_REQUIRED", $"'{name}' was not removed.", "Answer y, or add --yes.", Exit.Failed); await AskAsync(o, new("credential-remove", S("project"), S("environment"), name), ct); Say(json, new { status = "removed", name }, "Removed."); return Exit.Ok; }
        if (action == "test") { var v = await AskAsync(o, new("credential-test", S("project"), S("environment"), name, Tool: o["tool"], Input: o["input"], Expect: o["expect"]), ct); Say(json, new { status = "accepted", name, tool = v.GetProperty("tool").GetString(), message = v.GetProperty("message").GetString() }, v.GetProperty("message").GetString()!); return Exit.Ok; }
        Console.Error.WriteLine($"The secret is used only for {S("origin")} and stays on this computer.{(S("kind") == "basic" ? " Write user:password." : "")}"); await AskAsync(o, new("credential-set", S("project"), S("environment"), name, ReadSecret("Secret: ", o.Has("secret-stdin")), Tool: o["tool"], Input: o["input"], Expect: o["expect"]), ct); Say(json, new { status = "set", name, origin = S("origin"), tested = o["tool"] is not null }, $"Set for {S("origin")}.{(o["tool"] is null ? $" It was not tested. To test it, run: effortlessmcp credential test {name} --tool <read tool>" : " The API accepted it.")}"); return Exit.Ok;
    }

    /// <summary>For a computer without a connection: takes the file that the portal offers for this runtime.</summary>
    private static async Task<int> ConfigAsync(Options o, bool json, CancellationToken ct)
    {
        if (o.Words.ElementAtOrDefault(1) != "import" || o.Words.ElementAtOrDefault(2) is not { } file) throw new UsageException("Use: effortlessmcp config import <file>");
        ConfigPackage p; try { if (new FileInfo(file).Length > LocalChannel.MaxPackage / 2) throw new CodedException("INPUT_INVALID", "The file is too large to be a configuration."); p = JsonSerializer.Deserialize<ConfigPackage>(await File.ReadAllTextAsync(file, ct), JsonText.Strict) ?? throw new JsonException(); }
        catch (JsonException) { throw new CodedException("CONFIG_SIGNATURE_INVALID", "The file is not a complete configuration. Nothing was changed.", "Download it again."); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { throw new CodedException("INPUT_INVALID", "The file could not be read."); }
        var r = await AskAsync(o, new("config-import", Package: p), ct); var result = r.GetProperty("result").GetString(); Say(json, new { status = result, revision = r.GetProperty("revision").GetInt32() }, result switch { "unchanged" => "This configuration is already active.", "active" => $"Revision {r.GetProperty("revision")} is active.", _ => "Checked. It asks for more than was accepted on this computer." });
        return result != "pending" || await AcceptAsync(o, json, await AskAsync(o, new("project-list"), ct), ct, all: true) ? Exit.Ok : Exit.Failed;
    }

    private static async Task<int> ProjectAsync(Options o, bool json, CancellationToken ct)
    {
        var list = await AskAsync(o, new("project-list"), ct); if (o.Words.ElementAtOrDefault(1) == "list") { Console.WriteLine(json ? list.GetRawText() : string.Join('\n', list.EnumerateArray().Select(p => $"{p.GetProperty("name")}: {(p.TryGetProperty("revision", out var r) ? $"revision {r}" : "nothing active")}{(p.TryGetProperty("pendingRevision", out var w) ? $", revision {w} waits for acceptance" : "")}"))); return Exit.Ok; }
        if (o.Words.ElementAtOrDefault(1) != "accept") throw new UsageException("Use: effortlessmcp project list, or project accept [<project>/<environment>]");
        return await AcceptAsync(o, json, list, ct) ? Exit.Ok : Exit.Failed;
    }

    /// <summary>Shows what waits and asks. An unattended run accepts only what a file lists word for word; <c>--yes</c> alone never accepts.</summary>
    public static async Task<bool> AcceptAsync(Options o, bool json, JsonElement list, CancellationToken ct, bool all = false)
    {
        var name = all ? null : o.Words.ElementAtOrDefault(2)?.Replace('/', '.'); var waiting = list.EnumerateArray().Where(p => p.TryGetProperty("pendingRevision", out _) && (name is null || p.GetProperty("name").GetString() == name)).ToList();
        if (waiting.Count == 0) { Say(json, new { status = "nothing-waiting" }, "Nothing is waiting."); return true; } var done = true;
        foreach (var p in waiting)
        {
            var n = p.GetProperty("name").GetString()!; var wants = p.GetProperty("waiting").EnumerateArray().Select(w => w.GetString()!).ToList(); Console.Error.WriteLine($"{n}, revision {p.GetProperty("pendingRevision")}, asks for:"); foreach (var w in wants) Console.Error.WriteLine($"  {w}");
            if (o["accept-file"] is { } file) { var allowed = (await File.ReadAllLinesAsync(file, ct)).Select(l => l.Trim()).Where(l => l.Length > 0 && l[0] != '#').ToHashSet(StringComparer.Ordinal); if (wants.Where(w => !allowed.Contains(w)).ToList() is { Count: > 0 } missing) { Fail(json, "APPROVAL_REQUIRED", $"The file does not list: {string.Join("; ", missing)}", "Nothing was accepted.", 1); done = false; continue; } }
            else if (!Ask("Accept this on this computer?")) { Say(json, new { status = "not-accepted", project = n }, "Not accepted. The earlier configuration stays in use."); done = false; continue; }
            var i = n.IndexOf('.', StringComparison.Ordinal); await AskAsync(o, new("project-accept", n[..i], n[(i + 1)..], Revision: p.GetProperty("pendingRevision").GetInt32(), Waiting: wants), ct); Say(json, new { status = "accepted", project = n, revision = p.GetProperty("pendingRevision").GetInt32() }, "Accepted and active.");
        }
        return done;
    }
}
