using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using EffortlessMCP.Features.Identity.Contracts;
using EffortlessMCP.Features.RuntimeFleet.Contracts;
using EffortlessMCP.Shared;
using EffortlessMCP.Shared.Data;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace EffortlessMCP.Modes;

/// <summary>
/// Everything with one command: keys, database, tables and the server. Without a public address it serves one person on this computer.
/// With <c>--public-url</c> it is a server for a team: people have accounts, and it runs as Production.
/// </summary>
public static class StartMode
{
    private static string Root(Options o) => Path.GetFullPath(o["data"] ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData, Environment.SpecialFolderOption.Create), "EffortlessMCP", "app"));

    public static async Task<int> RunAsync(Options o)
    {
        var team = o.Has("public-url"); var root = Root(o); var port = o.Int("port", 7400, 1, 65535); var here = o["public-url"]?.TrimEnd('/') ?? $"http://127.0.0.1:{port}";
        if (!team && await AnswersAsync(here)) { Console.WriteLine($"EffortlessMCP is running already: {here}"); if (!o.Has("no-browser")) Open(await LinkAsync(here, Path.Combine(root, "keys"))); return Exit.Ok; }
        if (!team && Taken(port)) throw new CodedException("PORT_IN_USE", $"Another program uses port {port}.", "Choose another one with --port.");
        if (!team) Console.WriteLine(File.Exists(Path.Combine(root, "app.txt")) ? "\n  EffortlessMCP is starting..." : "\n  EffortlessMCP is getting ready. The first time takes about half a minute...");
        RuntimePaths.Own(root); var keys = Path.Combine(root, "keys"); if (!File.Exists(Path.Combine(keys, "operator.txt"))) LocalKeys.Init(keys); var pw = Path.Combine(root, "app.txt"); if (!File.Exists(pw)) await File.WriteAllTextAsync(pw, Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(24)));
        LocalPostgres? local = null; var admin = o["database"];
        if (admin is null) { var folder = LocalPostgres.Folder(o) ?? throw new CodedException("PREFLIGHT_FAILED", "This copy of EffortlessMCP comes without a database.", "Use the complete download, or name a PostgreSQL 18 server in EFFORTLESSMCP_DATABASE or in appsettings (ConnectionStrings:Database), with a role that may create roles."); local = await LocalPostgres.StartAsync(folder, root, default); admin = local.Connection; }
        admin = new NpgsqlConnectionStringBuilder(admin) { GssEncryptionMode = GssEncryptionMode.Disable }.ConnectionString; // a password is used, and small systems lack the Kerberos library
        // Closing the window ends the process within seconds, so the database is stopped from here as well.
        using var closed = local is null || OperatingSystem.IsWindows() is false ? null : System.Runtime.InteropServices.PosixSignalRegistration.Create(System.Runtime.InteropServices.PosixSignal.SIGHUP, _ => local.StopAsync().Wait(4000));
        try
        {
            var app = (await File.ReadAllTextAsync(pw)).Trim(); await MigrateAsync(admin, app); var c = new NpgsqlConnectionStringBuilder(admin) { Username = "effortlessmcp_app", Password = app };
            o.Set("database", c.ConnectionString); o.Set("key-service", "file:" + Path.Combine(keys, "vault.key")); o.Set("signing-key-file", Path.Combine(keys, "signing.pem")); o.Set("key-set-file", Path.Combine(keys, "keyset.jws")); o.Set("trust-root", Path.Combine(keys, "root.pub")); o.Set("data", Path.Combine(root, "data")); o.Set("port", port.ToString(System.Globalization.CultureInfo.InvariantCulture));
            if (team)
            {
                if (o["owner"] is { } owner) await FirstAsync(admin, owner, here);
                return await HostedMode.RunAsync(o, "Production", selfHosted: true);
            }
            o.Set("public-url", here); o.Set("bootstrap-secret-file", Path.Combine(keys, "operator.txt"));
            foreach (var p in o.All("local-api").SelectMany(x => x.Split([',', ' '], StringSplitOptions.RemoveEmptyEntries))) o.Add("fixture", "127.0.0.1:" + (ushort.TryParse(p, out var n) ? n : throw new UsageException("--local-api needs a port, for example 5000.")));
            Console.WriteLine($"\n  EffortlessMCP is ready.{(o.Has("no-browser") ? "" : " Your browser opens and signs you in.")}\n\n  KEEP THIS WINDOW OPEN while you use EffortlessMCP. Close it to stop.\n\n  If the browser does not open: {here}/start\n  Password, if you are asked:   {(await File.ReadAllTextAsync(Path.Combine(keys, "operator.txt"))).Trim()}\n");
            if (!o.Has("no-browser")) _ = Task.Run(async () => { for (var i = 0; i < 60; i++) { if (await AnswersAsync(here)) { Open(await LinkAsync(here, keys)); return; } await Task.Delay(500); } });
            return await HostedMode.RunAsync(o, "Development");
        }
        finally { if (local is not null) await local.StopAsync(); }
    }

    private static async Task MigrateAsync(string admin, string app)
    {
        for (var i = 1; ; i++) // a database that starts at the same time, for example in Docker, needs a moment
            try { var done = await Migrator.RunAsync(admin, app, default); if (done.Count > 0) Console.WriteLine("The database is ready."); return; }
            catch (PostgresException e) when (!e.IsTransient) { throw new CodedException("PREFLIGHT_FAILED", $"The database refused a statement ({e.SqlState})."); }
            catch (NpgsqlException) when (i < 30) { await Task.Delay(1000); }
            catch (NpgsqlException) { throw new CodedException("BACKEND_UNAVAILABLE", "The database cannot be reached."); }
    }

    private sealed class Factory(NpgsqlDataSource data) : IDbContextFactory<PlatformDb> { public PlatformDb CreateDbContext() => new(new DbContextOptionsBuilder<PlatformDb>().UseNpgsql(data).Options); }
    private static async Task<T> AccountsAsync<T>(string admin, Func<AccountService, Task<T>> work) { await using var data = NpgsqlDataSource.Create(admin); using var logs = LoggerFactory.Create(_ => { }); return await work(new(new Tenancy(new Factory(data)), TimeProvider.System, logs.CreateLogger<AccountService>())); }
    private static Task<bool> FirstAsync(string admin, string email, string address) => AccountsAsync(admin, async a => { if (await a.AnyAsync(default)) return false; Tell(email, address, await a.InviteAsync(email, true, "server", default)); return true; });
    private static void Tell(string email, string address, string code) => Console.WriteLine($"\n  Link for {email}. It works once, for 7 days. Whoever has it can set the password:\n  {address}/join/{code}\n");

    /// <summary>On the server itself: the first person, another person who may make organisations, or a lost password.</summary>
    public static async Task<int> InviteAsync(Options o, string email)
    {
        var address = o["public-url"]?.TrimEnd('/') ?? throw new UsageException("Accounts belong to a server with a public address. Name it in EFFORTLESSMCP_PUBLIC_URL."); var admin = o["database"];
        if (admin is null) { var root = Root(o); admin = LocalPostgres.Folder(o) is { } f && File.Exists(Path.Combine(root, "database", "PG_VERSION")) ? (await LocalPostgres.StartAsync(f, root, default)).Connection : throw new UsageException("EFFORTLESSMCP_DATABASE is needed."); }
        email = AccountService.Email(email); Tell(email, address, await AccountsAsync(admin, a => a.InviteAsync(email, true, "server", default))); return Exit.Ok;
    }

    private static async Task<string> LinkAsync(string here, string keys) { var f = Path.Combine(keys, "operator.txt"); return File.Exists(f) ? $"{here}/signin?handler=Open&code={Bootstrap.Code((await File.ReadAllTextAsync(f)).Trim())}" : here + "/start"; }
    private static bool Taken(int port) { try { using var l = new TcpListener(IPAddress.Loopback, port) { ExclusiveAddressUse = true }; l.Start(); return false; } catch (SocketException) { return true; } }
    private static async Task<bool> AnswersAsync(string address) { try { using var h = new HttpClient { Timeout = TimeSpan.FromSeconds(2) }; return await h.GetStringAsync(new Uri(address + "/health/ready")) == "ready"; } catch (Exception e) when (e is HttpRequestException or OperationCanceledException) { return false; } }
    private static void Open(string address) { try { using var _ = Process.Start(new ProcessStartInfo(address) { UseShellExecute = true }); } catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException or PlatformNotSupportedException) { } }
}
