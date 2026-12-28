using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Text;
using EffortlessMCP.Shared;

namespace EffortlessMCP.Features.Security.Contracts;

/// <summary>Where this process may connect. Hosted mode allows nothing private. A private runtime allows only what its administrator listed.</summary>
/// <param name="Allowed">Entries such as <c>10.20.0.5:8443</c>, <c>erp.internal:443</c>, <c>10.20.0.0/24</c>.</param>
/// <param name="PlainHttp">Origins (scheme, host and port) that may use HTTP.</param>
/// <param name="Fixtures">Test servers such as <c>127.0.0.1:7601</c> that hosted mode may reach in a Development or Proof environment. Only literal loopback addresses.</param>
public sealed record EgressRules(bool Hosted, IReadOnlyList<string> Allowed, IReadOnlyList<string> PlainHttp, IReadOnlyList<string>? Fixtures = null);

/// <summary>The only place that creates outbound HTTP handlers. It resolves a name once, checks every address and connects to a checked address.</summary>
public sealed class EgressGuard
{
    private static readonly IPNetwork[] Blocked = [.. new[] {
        "0.0.0.0/8","10.0.0.0/8","100.64.0.0/10","127.0.0.0/8","169.254.0.0/16","172.16.0.0/12","192.0.0.0/24","192.0.2.0/24","192.88.99.0/24","192.168.0.0/16","198.18.0.0/15","198.51.100.0/24","203.0.113.0/24","224.0.0.0/4","240.0.0.0/4",
        "::/96","64:ff9b:1::/48","100::/64","2001::/23","2001:db8::/32","2002::/16","3fff::/20","5f00::/16","fc00::/7","fe80::/10","fec0::/10","ff00::/8" }.Select(IPNetwork.Parse)];
    /// <summary>Cloud metadata services hand out credentials. No setting can permit them.</summary>
    private static readonly IPNetwork[] Metadata = [.. new[] { "169.254.0.0/16", "100.100.100.200/32", "168.63.129.16/32", "fd00:ec2::254/128", "fd20:ce::254/128", "fe80::/10" }.Select(IPNetwork.Parse)];

    private sealed record State(List<IPNetwork> Networks, HashSet<string> Hosts, HashSet<string> Plain);
    private readonly bool _hosted; private readonly System.Collections.Concurrent.ConcurrentDictionary<string, bool> _fixtures = new(StringComparer.Ordinal);
    private volatile State _state = null!;
    /// <summary>Test hook in place of DNS.</summary>
    internal Func<string, CancellationToken, Task<IPAddress[]>> Resolve { get; set; } = static (h, ct) => Dns.GetHostAddressesAsync(h, ct);

    public EgressGuard(EgressRules rules)
    {
        _hosted = rules.Hosted;
        foreach (var f in rules.Fixtures ?? []) _fixtures[f.StartsWith("127.0.0.1:", StringComparison.Ordinal) && ushort.TryParse(f["127.0.0.1:".Length..], out _) ? f : throw Refuse($"'{f}' is not a test server on this computer.")] = true;
        Update(rules.Allowed, rules.PlainHttp);
    }

    /// <summary>For an EffortlessMCP with one user on their own computer: one more program here that it may call, or no longer. Only the literal address 127.0.0.1.</summary>
    public void Local(ushort port, bool allowed) { if (allowed) _fixtures[$"127.0.0.1:{port}"] = true; else _fixtures.TryRemove($"127.0.0.1:{port}", out _); }

    /// <summary>Replaces the local permissions in one step, for example after an administrator accepted a new address.</summary>
    public void Update(IReadOnlyList<string> allowed, IReadOnlyList<string> plainHttp)
    {
        if (_hosted && (allowed.Count > 0 || plainHttp.Count > 0)) throw Refuse("Private addresses can be permitted only on a private runtime.");
        var s = new State([], new(StringComparer.OrdinalIgnoreCase), new(plainHttp, StringComparer.OrdinalIgnoreCase));
        foreach (var a in allowed) Permit(s, a);
        _state = s;
    }

    public static CodedException Refuse(string why, string? next = null) => new("EGRESS_BLOCKED", why, next);

    private static void Permit(State s, string entry)
    {
        if (IPNetwork.TryParse(entry, out var n))
        {
            if (Metadata.Any(m => m.BaseAddress.AddressFamily == n.BaseAddress.AddressFamily && (m.Contains(n.BaseAddress) || n.Contains(m.BaseAddress)))) throw Refuse($"'{entry}' includes a cloud metadata address, which can never be permitted.");
            s.Networks.Add(n); return;
        }
        if (!Uri.TryCreate("tcp://" + entry, UriKind.Absolute, out var u) || u.Port <= 0) throw Refuse($"'{entry}' is not a host with a port, or an address range.", "Use a form such as erp.internal:443 or 10.20.0.0/24.");
        if (IPAddress.TryParse(u.Host.Trim('[', ']'), out var ip) && IsMetadata(ip)) throw Refuse($"'{entry}' is a cloud metadata address, which can never be permitted.");
        s.Hosts.Add($"{u.Host.Trim('[', ']')}:{u.Port}");
    }

    private static IPAddress Normalise(IPAddress a)
    {
        if (a.IsIPv4MappedToIPv6) return a.MapToIPv4();
        var b = a.GetAddressBytes();
        return b.Length == 16 && new IPNetwork(IPAddress.Parse("64:ff9b::"), 96).Contains(a) ? new IPAddress(b.AsSpan(12, 4)) : a;
    }
    private static bool In(IEnumerable<IPNetwork> list, IPAddress a) => list.Any(n => n.BaseAddress.AddressFamily == a.AddressFamily && n.Contains(a));
    private static bool IsMetadata(IPAddress a) => In(Metadata, Normalise(a));

    public bool IsAllowed(IPAddress raw, string host, int port)
    {
        var a = Normalise(raw);
        if (IsMetadata(a)) return false;
        if (_fixtures.ContainsKey($"{host}:{port}")) return IPAddress.IsLoopback(a);
        return !In(Blocked, a) || In(_state.Networks, a) || _state.Hosts.Contains($"{host.Trim('[', ']')}:{port}");
    }

    /// <summary>Checks the form of an address before anything is resolved.</summary>
    /// <param name="approvedPort">A port that an owner or admin approved for this destination.</param>
    public void CheckUri(Uri uri, int? approvedPort = null)
    {
        if (!uri.IsAbsoluteUri || uri.Scheme is not ("https" or "http")) throw Refuse("Only https addresses can be used.");
        if (uri.UserInfo.Length > 0) throw Refuse("An address cannot contain a user name or password.");
        if (_fixtures.ContainsKey($"{uri.Host}:{uri.Port}")) return;
        if (uri.Scheme == "http" && (_hosted || !IsPlainAllowed(uri))) throw Refuse("The address uses http, which is not protected.", _hosted ? "Use an https address." : "Use https, or let an administrator approve this exact http address on the runtime.");
        if (_hosted && uri.Port != 443 && uri.Port != approvedPort) throw Refuse("Only port 443 is allowed.", "Ask an owner or admin to approve the port for this destination.");
        var host = uri.OriginalString; var s = host.IndexOf("://", StringComparison.Ordinal); host = s < 0 ? uri.Host : host[(s + 3)..].Split('/', '?', '#')[0];
        host = host.StartsWith('[') ? host : host.Split(':')[0];
        if (IsOddNumeric(host)) throw Refuse("The host is written as a number in an unusual form.");
        if (_hosted && (uri.Host.Equals("localhost", StringComparison.OrdinalIgnoreCase) || uri.Host.EndsWith(".localhost", StringComparison.OrdinalIgnoreCase) || uri.Host.EndsWith(".internal", StringComparison.OrdinalIgnoreCase) || uri.Host.EndsWith(".local", StringComparison.OrdinalIgnoreCase))) throw Refuse("The host is a private name.");
    }

    private bool IsPlainAllowed(Uri u) => _state.Plain.Contains(u.GetLeftPart(UriPartial.Authority));

    private static bool IsOddNumeric(string h)
    {
        if (h.Length == 0 || h[0] == '[') return false;
        var labels = h.TrimEnd('.').Split('.'); var last = labels[^1];
        var numeric = last.Length > 0 && (last.All(char.IsAsciiDigit) || last.StartsWith("0x", StringComparison.OrdinalIgnoreCase));
        return numeric && !(labels.Length == 4 && labels.All(l => l.Length is > 0 and <= 3 && l.All(char.IsAsciiDigit) && (l == "0" || l[0] != '0')));
    }

    private async ValueTask<Stream> ConnectAsync(SocketsHttpConnectionContext ctx, TimeSpan limit, CancellationToken ct)
    {
        var host = ctx.DnsEndPoint.Host; var port = ctx.DnsEndPoint.Port; IPAddress[] all;
        try { all = IPAddress.TryParse(host.Trim('[', ']'), out var lit) ? [lit] : await Resolve(host, ct); }
        catch (SocketException) { throw new HttpRequestException(HttpRequestError.NameResolutionError, "The host name could not be found."); }
        if (all.Length == 0) throw new HttpRequestException(HttpRequestError.NameResolutionError, "The host name could not be found.");
        if (all.Any(a => !IsAllowed(a, host, port))) throw Refuse("The host leads to an address that is not permitted.", _hosted ? "Use a private runtime for APIs inside your network." : "Let an administrator permit this host on the runtime.");
        Exception? last = null; var some = all.OrderBy(a => a.AddressFamily == AddressFamily.InterNetwork ? 0 : 1).Take(4).ToArray();
        foreach (var ip in some)
        {
            // One silent address must not use up the time of the others. Nothing of the request is sent until a connection stands.
            using var share = CancellationTokenSource.CreateLinkedTokenSource(ct); if (ip != some[^1]) share.CancelAfter(limit / some.Length);
            var s = new Socket(ip.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
            try { await s.ConnectAsync(new IPEndPoint(ip, port), share.Token); return new NetworkStream(s, ownsSocket: true); }
            catch (SocketException e) { s.Dispose(); last = e; }
            catch (OperationCanceledException e) when (!ct.IsCancellationRequested) { s.Dispose(); last = e; }
            catch { s.Dispose(); throw; }
        }
        throw new HttpRequestException(HttpRequestError.ConnectionError, "The host did not accept a connection.", last);
    }

    private static readonly HttpRequestOptionsKey<StrongFlag> SendingKey = new("effortlessmcp.sending");
    private sealed class StrongFlag { public volatile bool Set; }
    /// <summary>Prepares a request so that <see cref="MayHaveBeenSent"/> can tell whether any byte was handed to the network.</summary>
    public static void Track(HttpRequestMessage r) => r.Options.Set(SendingKey, new());
    public static bool MayHaveBeenSent(HttpRequestMessage r) => !r.Options.TryGetValue(SendingKey, out var f) || f.Set;

    /// <param name="reuse">False gives every request its own connection.</param>
    /// <param name="countEveryRequest">True for calls to a customer's API: see <see cref="NoSilentRepeat"/>. Reading documents and keys can be repeated safely, and needs it when the other side closes a kept connection.</param>
    public HttpClient CreateClient(TimeSpan connectTimeout, bool reuse = true, bool countEveryRequest = false) => new(new SocketsHttpHandler
    {
        ConnectCallback = (c, ct) => ConnectAsync(c, connectTimeout, ct), AllowAutoRedirect = false, UseProxy = false, UseCookies = false, AutomaticDecompression = DecompressionMethods.None,
        PooledConnectionLifetime = reuse ? TimeSpan.FromMinutes(5) : TimeSpan.Zero, PooledConnectionIdleTimeout = TimeSpan.FromMinutes(1), ConnectTimeout = connectTimeout, MaxResponseHeadersLength = 64,
        SslOptions = new SslClientAuthenticationOptions { EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13 },
        // Called when a request's headers are written to a connection: the moment from which it may have been sent.
        RequestHeaderEncodingSelector = static (_, r) => { if (r.Options.TryGetValue(SendingKey, out var f)) f.Set = true; return Encoding.ASCII; },
        ActivityHeadersPropagator = null, PlaintextStreamFilter = countEveryRequest ? static (c, _) => new(new NoSilentRepeat(c.PlaintextStream)) : null,
    }) { Timeout = Timeout.InfiniteTimeSpan };

    public static CodedException? Find(Exception? e) { for (; e is not null; e = e.InnerException) if (e is CodedException { Code: "EGRESS_BLOCKED" } c) return c; return null; }
}

/// <summary>
/// .NET sends a request without a body again, up to three times, when the other side closes the connection before it answers. There is no setting for it.
/// The other side may have done the work already, so that must not happen here: only the executor decides about repeats. An end without an answer
/// is therefore reported as an error of the connection, which .NET does not repeat.
/// </summary>
internal sealed class NoSilentRepeat(Stream inner) : Stream
{
    private volatile bool _waiting;
    private int Got(int n, int asked) { if (n > 0) _waiting = false; else if (asked > 0 && _waiting) throw new IOException("The connection was closed without an answer."); return n; }
    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) => Got(await inner.ReadAsync(buffer, cancellationToken), buffer.Length);
    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) => ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
    public override int Read(Span<byte> buffer) => Got(inner.Read(buffer), buffer.Length);
    public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));
    public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default) { _waiting = true; return inner.WriteAsync(buffer, cancellationToken); }
    public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) => WriteAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
    public override void Write(ReadOnlySpan<byte> buffer) { _waiting = true; inner.Write(buffer); }
    public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));
    public override void Flush() => inner.Flush();
    public override Task FlushAsync(CancellationToken cancellationToken) => inner.FlushAsync(cancellationToken);
    public override bool CanRead => true; public override bool CanWrite => true; public override bool CanSeek => false;
    public override long Length => throw new NotSupportedException(); public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException(); public override void SetLength(long value) => throw new NotSupportedException();
    protected override void Dispose(bool disposing) { if (disposing) inner.Dispose(); base.Dispose(disposing); }
    public override async ValueTask DisposeAsync() { await inner.DisposeAsync(); await base.DisposeAsync(); }
}
