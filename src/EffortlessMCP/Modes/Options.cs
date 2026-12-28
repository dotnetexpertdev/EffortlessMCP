using EffortlessMCP.Shared;

namespace EffortlessMCP.Modes;

/// <summary>Command-line options and EFFORTLESSMCP_ settings. An unknown option is an error, so that a typing mistake is never ignored.</summary>
public sealed class Options
{
    private readonly Dictionary<string, List<string>> _values = new(StringComparer.Ordinal);
    public List<string> Words { get; } = [];
    private static readonly HashSet<string> Flags = ["json", "yes", "help", "code-stdin", "secret-stdin", "no-start", "no-browser"];
    private static readonly HashSet<string> Known = ["mode", "surface", "data", "logs", "bind", "port", "public-url", "allow-host", "allow-egress", "allow-http", "fixture", "key-file", "trust-root", "management", "accept-file", "label", "project", "env", "database", "control-seconds", "heartbeat-seconds", "page-size", "app-password-file", "key-service", "signing-key-file", "key-set-file", "bootstrap-secret-file", "trusted-proxy", "tool", "input", "expect", "postgres", "owner", "anthropic-key-file", "anthropic-model", "local-api", .. Flags];
    /// <summary>These could be seen by every user of the computer in the process list.</summary>
    private static readonly HashSet<string> Secret = ["code", "secret", "password", "token", "key"];

    public Options(string[] args)
    {
        for (var i = 0; i < args.Length; i++)
        {
            if (!args[i].StartsWith("--", StringComparison.Ordinal)) { Words.Add(args[i]); continue; }
            var name = args[i][2..]; string? value = null; var eq = name.IndexOf('=', StringComparison.Ordinal); if (eq > 0) { value = name[(eq + 1)..]; name = name[..eq]; }
            if (Secret.Contains(name)) throw new UsageException($"--{name} is not accepted, because other users could see it. The value is asked for, or read from standard input.");
            if (!Known.Contains(name)) throw new UsageException($"Unknown option --{name}.");
            if (Flags.Contains(name)) value ??= "true"; else value ??= ++i < args.Length ? args[i] : throw new UsageException($"--{name} needs a value.");
            if (!_values.TryGetValue(name, out var l)) _values[name] = l = []; l.Add(value);
        }
    }

    public string? this[string name] => _values.TryGetValue(name, out var v) ? v[^1] : Setting(name);
    /// <summary>appsettings.json and appsettings.{environment}.json beside the program. Both may be missing.</summary>
    private static readonly Lazy<IConfiguration> Stored = new(() =>
    {
        var environment = Environment.GetEnvironmentVariable("ASPNETCORE_ENVIRONMENT") ?? Environment.GetEnvironmentVariable("DOTNET_ENVIRONMENT") ?? "Production";
        return new ConfigurationBuilder().SetBasePath(AppContext.BaseDirectory).AddJsonFile("appsettings.json", optional: true).AddJsonFile($"appsettings.{environment}.json", optional: true).Build();
    });

    /// <summary>An environment variable comes first. Then the settings file: the database is ConnectionStrings:Database, everything else is in the section EffortlessMCP under the name of its option.</summary>
    public static string? Setting(string name) =>
        Environment.GetEnvironmentVariable("EFFORTLESSMCP_" + name.Replace('-', '_').ToUpperInvariant()) is { Length: > 0 } v ? v
        : (name == "database" ? Stored.Value.GetConnectionString("Database") : Stored.Value["EffortlessMCP:" + name]) is { Length: > 0 } f ? f : null;
    public void Set(string name, string value) => _values[name] = [value];
    public void Add(string name, string value) => _values[name] = [.. All(name), value];
    public bool Has(string name) => this[name] is not null;
    public IReadOnlyList<string> All(string name) => _values.TryGetValue(name, out var v) ? v : Setting(name)?.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries) ?? [];
    public int Int(string name, int fallback, int min, int max) => this[name] is not { } v ? fallback : int.TryParse(v, out var n) && n >= min && n <= max ? n : throw new UsageException($"--{name} must be a number from {min} to {max}.");
}

public sealed class UsageException(string message) : Exception(message);

public static class Exit
{
    public const int Ok = 0, Failed = 1, Usage = 2, Preflight = 3, Permission = 4, Trust = 5, Network = 6;
    public static int For(CodedException e) => e.Code switch
    {
        "PERMISSION_DENIED" or "PRIVILEGE_REQUIRED" => Permission, "PREFLIGHT_FAILED" or "PLATFORM_UNSUPPORTED" or "PORT_IN_USE" => Preflight,
        "CONFIG_SIGNATURE_INVALID" or "CONFIG_REVISION_STALE" or "UPDATE_SIGNATURE_INVALID" => Trust, "BACKEND_UNAVAILABLE" => Network, _ => Failed,
    };
}
