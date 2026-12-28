using System.Globalization;
using EffortlessMCP.Features.Security.Contracts;

namespace EffortlessMCP.Modes;

/// <summary>
/// Programs on this computer that EffortlessMCP may call, because its one user typed their address. They are remembered in a file.
/// Exists only for the local single user: a server for a team names such addresses when it starts.
/// </summary>
public sealed class LocalApis
{
    private readonly EgressGuard _guard; private readonly string? _file; private readonly SortedSet<ushort> _ports = []; private readonly Lock _lock = new();
    public LocalApis(EgressGuard guard, string? file)
    {
        _guard = guard; _file = file; if (file is null || !File.Exists(file)) return;
        foreach (var l in File.ReadAllLines(file)) if (ushort.TryParse(l, NumberStyles.None, CultureInfo.InvariantCulture, out var p)) { _ports.Add(p); guard.Local(p, true); }
    }
    public bool Offered => _file is not null;
    public IReadOnlyList<ushort> Ports { get { lock (_lock) return [.. _ports]; } }
    public void Set(ushort port, bool allowed)
    {
        if (_file is null) throw EgressGuard.Refuse("An API on this computer cannot be used here."); lock (_lock) { if (!(allowed ? _ports.Add(port) : _ports.Remove(port))) return; File.WriteAllLines(_file, _ports.Select(p => p.ToString(CultureInfo.InvariantCulture))); _guard.Local(port, allowed); }
    }
    /// <summary>"localhost" and "::1" in the one form that is allowed. Everything else stays as it is.</summary>
    public static string Plain(string address) => Uri.TryCreate(address.Trim(), UriKind.Absolute, out var u) && u.Scheme is "http" or "https" && u.IsLoopback && u.Host != "127.0.0.1" ? new UriBuilder(u) { Host = "127.0.0.1" }.Uri.AbsoluteUri : address.Trim();
}
