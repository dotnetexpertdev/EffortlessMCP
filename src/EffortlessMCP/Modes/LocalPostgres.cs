using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using EffortlessMCP.Shared;

namespace EffortlessMCP.Modes;

/// <summary>The PostgreSQL that comes in the download. It listens on this computer only, and its data stays in the data folder.</summary>
public sealed class LocalPostgres
{
    private readonly string _bin, _data; private readonly bool _started;
    public int Port { get; } public string Connection { get; }
    private LocalPostgres(string bin, string data, int port, string password, bool started) { _bin = bin; _data = data; Port = port; _started = started; Connection = $"Host=127.0.0.1;Port={port.ToString(CultureInfo.InvariantCulture)};Username=postgres;Password={password};Database=postgres"; }

    public static string? Folder(Options o) => new[] { o["postgres"], Path.Combine(AppContext.BaseDirectory, "pgsql") }.FirstOrDefault(p => p is not null && File.Exists(Tool(Path.Combine(p, "bin"), "pg_ctl")));
    private static string Tool(string bin, string name) => Path.Combine(bin, OperatingSystem.IsWindows() ? name + ".exe" : name);

    public static async Task<LocalPostgres> StartAsync(string folder, string root, CancellationToken ct)
    {
        var bin = Path.Combine(folder, "bin"); var data = Path.Combine(root, "database"); var secret = Path.Combine(root, "db.txt");
        if (!File.Exists(Path.Combine(data, "PG_VERSION")))
        {
            Console.WriteLine("Preparing the database for the first time..."); if (!File.Exists(secret)) await File.WriteAllTextAsync(secret, Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(24)), ct);
            var made = await RunAsync(bin, "initdb", Path.Combine(root, "database.log"), ct, "-D", data, "-U", "postgres", "-E", "UTF8", "--locale=C", "--auth=scram-sha-256", $"--pwfile={secret}");
            if (made == unchecked((int)0xC0000135)) throw new CodedException("PREFLIGHT_FAILED", "Windows lacks a part that the database needs: the Microsoft Visual C++ Redistributable.", "Install it from https://aka.ms/vs/17/release/vc_redist.x64.exe, then start EffortlessMCP again.");
            if (made != 0) throw new CodedException("PREFLIGHT_FAILED", "The database could not be prepared.", $"Look in {Path.Combine(root, "database.log")}.");
        }
        var password = (await File.ReadAllTextAsync(secret, ct)).Trim();
        if (await RunAsync(bin, "pg_ctl", null, ct, "status", "-D", data) == 0 && Running(data) is { } there) return new(bin, data, there, password, false);
        var port = Free(); var log = Path.Combine(root, "database.log");
        if (await RunAsync(bin, "pg_ctl", null, ct, "start", "-w", "-t", "60", "-D", data, "-l", log, "-o", $"-p {port.ToString(CultureInfo.InvariantCulture)} -c listen_addresses=127.0.0.1{(OperatingSystem.IsWindows() ? "" : " -c unix_socket_directories=''")}") != 0) throw new CodedException("PREFLIGHT_FAILED", "The database did not start.", $"Look in {log}.");
        return new(bin, data, port, password, true);
    }
    /// <summary>The fourth line of this file is the port.</summary>
    private static int? Running(string data) { try { return int.Parse(File.ReadAllLines(Path.Combine(data, "postmaster.pid"))[3], CultureInfo.InvariantCulture); } catch (Exception e) when (e is IOException or FormatException or IndexOutOfRangeException) { return null; } }
    private static int Free() { using var l = new TcpListener(IPAddress.Loopback, 0); l.Start(); return ((IPEndPoint)l.LocalEndpoint).Port; }
    public async Task StopAsync() { if (_started) await RunAsync(_bin, "pg_ctl", null, default, "stop", "-D", _data, "-m", "fast", "-w", "-t", "30"); }

    private static async Task<int> RunAsync(string bin, string tool, string? log, CancellationToken ct, params string[] args)
    {
        // A window of its own that nobody sees: pressing Ctrl+C here must stop the application first, and the database after it.
        var i = new ProcessStartInfo(Tool(bin, tool)) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = log is not null, RedirectStandardOutput = log is not null, WorkingDirectory = bin }; foreach (var a in args) i.ArgumentList.Add(a);
        i.Environment.Remove("PGDATA"); i.Environment.Remove("PGPORT"); using var p = Process.Start(i)!;
        // Not for pg_ctl: the server that it starts would hold the output open for ever.
        if (log is not null) { var o = p.StandardOutput.ReadToEndAsync(ct); await File.AppendAllTextAsync(log, await p.StandardError.ReadToEndAsync(ct) + await o, ct); }
        await p.WaitForExitAsync(ct); return p.ExitCode;
    }
}
