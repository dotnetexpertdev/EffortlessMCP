using System.Buffers.Binary;
using System.IO.Pipes;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using EffortlessMCP.Features.Observability.Contracts;
using EffortlessMCP.Features.Credentials.Contracts;
using EffortlessMCP.Features.McpRuntime.Contracts;
using EffortlessMCP.Features.Security.Contracts;
using EffortlessMCP.Shared;

namespace EffortlessMCP.Features.RuntimeFleet.Contracts;

public sealed record LocalRequest(string Command, string? Project = null, string? Environment = null, string? Reference = null, string? Secret = null, int Revision = 0, IReadOnlyList<string>? Waiting = null, string? Management = null, string? Label = null, string? Tool = null, string? Input = null, string? Expect = null, ConfigPackage? Package = null);
public sealed record LocalReply(bool Ok, string? Code = null, string? Message = null, string? Next = null, JsonElement? Data = null);

/// <summary>
/// A named pipe on Windows, a Unix socket on Linux; never a network port. The service asks the operating system who is calling
/// and serves only administrators, root and the account it runs under. The list of commands is fixed.
/// </summary>
public sealed class LocalChannel(RuntimePaths paths, RuntimeStore store, SecretStore secrets, AgentOptions agent, CatalogueHost host, CredentialTester tester, TimeProvider time, ILogger<LocalChannel>? log = null) : BackgroundService
{
    /// <summary>A caller who may not use the channel can send only a small request; a configuration file needs more.</summary>
    public const int MaxMessage = 256 * 1024, MaxPackage = 48 * 1024 * 1024;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (OperatingSystem.IsWindows()) await WindowsAsync(stoppingToken); else await UnixAsync(stoppingToken);
    }

    [SupportedOSPlatform("windows")]
    private async Task WindowsAsync(CancellationToken ct)
    {
        using var me = WindowsIdentity.GetCurrent(); var s = new PipeSecurity(); s.SetAccessRuleProtection(true, false);
        foreach (var id in new IdentityReference[] { me.User!, new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null) }) s.AddAccessRule(new PipeAccessRule(id, PipeAccessRights.FullControl, AccessControlType.Allow));
        // An ordinary user may connect only to be told that they need more rights.
        s.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.AuthenticatedUserSid, null), PipeAccessRights.ReadWrite, AccessControlType.Allow));
        s.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.NetworkSid, null), PipeAccessRights.FullControl, AccessControlType.Deny));
        var first = true; var said = false;
        while (!ct.IsCancellationRequested)
        {
            // The first instance must be ours: another process that already owns the name makes this fail instead of listening beside it.
            // Calls go on without the channel, and it is tried again: otherwise any user of this computer could keep the service from running.
            NamedPipeServerStream pipe;
            try { pipe = NamedPipeServerStreamAcl.Create(paths.Channel, PipeDirection.InOut, 16, PipeTransmissionMode.Byte, PipeOptions.Asynchronous | (first ? PipeOptions.FirstPipeInstance : 0), 0, 0, s); first = false; agent.ChannelProblem = null; }
            catch (Exception e) when (first && e is IOException or UnauthorizedAccessException) { agent.ChannelProblem = "PREFLIGHT_FAILED: another program uses the name of the local command channel, so commands such as status do not work. Stop that program."; if (!said) log?.ChannelTaken(); said = true; try { await Task.Delay(2000, ct); } catch (OperationCanceledException) { return; } continue; }
            catch (IOException) { try { await Task.Delay(100, ct); } catch (OperationCanceledException) { return; } continue; } // every place is taken; a silent caller loses its place after 3 seconds
            try { await pipe.WaitForConnectionAsync(ct); } catch (OperationCanceledException) { await pipe.DisposeAsync(); return; }
            _ = Task.Run(async () => { await using (pipe) await ServeAsync(pipe, () => Allowed(pipe, me.User!), ct); }, ct);
        }
    }

    [SupportedOSPlatform("windows")]
    private static bool Allowed(NamedPipeServerStream pipe, SecurityIdentifier self)
    {
        var ok = false;
        pipe.RunAsClient(() => { using var c = WindowsIdentity.GetCurrent(TokenAccessLevels.Query); ok = c.User == self || new WindowsPrincipal(c).IsInRole(WindowsBuiltInRole.Administrator); });
        return ok;
    }

    [UnsupportedOSPlatform("windows")]
    private async Task UnixAsync(CancellationToken ct)
    {
        File.Delete(paths.Channel); using var listener = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        listener.Bind(new UnixDomainSocketEndPoint(paths.Channel)); File.SetUnixFileMode(paths.Channel, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.GroupWrite | UnixFileMode.OtherRead | UnixFileMode.OtherWrite); listener.Listen(8);
        while (!ct.IsCancellationRequested)
        {
            Socket c; try { c = await listener.AcceptAsync(ct); } catch (OperationCanceledException) { break; }
            _ = Task.Run(async () => { using (c) await using (var s = new NetworkStream(c)) await ServeAsync(s, () => Peer(c) is var uid && (uid == 0 || uid == geteuid()), ct); }, ct);
        }
        File.Delete(paths.Channel);
    }

    /// <summary>The user ID that the kernel recorded when the other side connected.</summary>
    private static uint Peer(Socket s) { Span<byte> b = stackalloc byte[12]; return s.GetRawSocketOption(1, 17, b) == 12 ? BinaryPrimitives.ReadUInt32LittleEndian(b[4..]) : uint.MaxValue; }
    [DllImport("libc"), DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)] private static extern uint geteuid();

    private async Task ServeAsync(Stream s, Func<bool> allowed, CancellationToken ct)
    {
        LocalReply reply;
        try
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct); limit.CancelAfter(TimeSpan.FromSeconds(3));
            var r = JsonSerializer.Deserialize<LocalRequest>(await ReadAsync(s, n => n <= MaxMessage || (n <= MaxPackage && allowed()), limit.Token), JsonText.Strict)!; limit.CancelAfter(TimeSpan.FromSeconds(r.Command == "enroll" ? 130 : r.Tool is not null ? 130 : r.Package is not null ? 60 : 10));
            reply = allowed() ? await RunAsync(r, limit.Token) : new(false, "PERMISSION_DENIED", "This command needs an administrator.", OperatingSystem.IsWindows() ? "Run it in an administrator prompt." : "Run it with sudo.");
        }
        catch (CodedException e) { reply = new(false, e.Code, e.Message, e.Next); }
        catch (Exception e) when (e is JsonException or IOException or OperationCanceledException or InvalidOperationException) { reply = new(false, "INPUT_INVALID", "The request could not be read."); }
        using var last = CancellationTokenSource.CreateLinkedTokenSource(ct); last.CancelAfter(TimeSpan.FromSeconds(3));
        try { await WriteAsync(s, JsonSerializer.SerializeToUtf8Bytes(reply, JsonText.Web), last.Token); } catch (Exception e) when (e is IOException or OperationCanceledException) { }
    }

    private static async Task<byte[]> ReadAsync(Stream s, Func<int, bool> fits, CancellationToken ct)
    {
        var h = new byte[4]; await s.ReadExactlyAsync(h, ct); var n = BinaryPrimitives.ReadInt32LittleEndian(h); if (n <= 0 || !fits(n)) throw new IOException("size");
        var b = new byte[n]; await s.ReadExactlyAsync(b, ct); return b;
    }
    private static async Task WriteAsync(Stream s, byte[] b, CancellationToken ct) { var h = new byte[4]; BinaryPrimitives.WriteInt32LittleEndian(h, b.Length); await s.WriteAsync(h, ct); await s.WriteAsync(b, ct); await s.FlushAsync(ct); }

    private async Task<LocalReply> RunAsync(LocalRequest r, CancellationToken ct)
    {
        switch (r.Command)
        {
            case "status":
                var creds = new List<object>(); foreach (var n in store.CredentialNeeds()) creds.Add(new { n.Project, n.Environment, n.Reference, n.Kind, n.Origin, set = await secrets.IsSetAsync("", n.Project, n.Environment, n.Reference, ct), check = agent.Checks.GetValueOrDefault($"{n.Project}|{n.Environment}|{n.Reference}") });
                return new(true, Data: JsonText.Element(new { version = agent.Version, runtime = store.Identity?.Runtime, management = store.Identity?.Management, endpoint = agent.Endpoint, problem = agent.Problem ?? agent.ChannelProblem, lastContact = agent.LastContact, ready = store.Ready, accessVersion = store.AccessVersion, keySetVersion = store.KeySetVersion, projects = store.Status(), credentials = creds }));
            case "enroll":
                var who = await Enrolment.RunAsync(store, secrets, r.Management ?? throw new CodedException("INPUT_INVALID", "The management address is missing."), r.Secret ?? "", r.Label, agent.Version, time, ct); return new(true, Data: JsonText.Element(new { runtime = who.Runtime }));
            case "project-list": return new(true, Data: JsonText.Element(store.Status()));
            case "project-accept": var o = store.Accept($"{r.Project}.{r.Environment}", r.Revision, r.Waiting ?? []); return new(true, Data: JsonText.Element(o));
            case "config-import": return new(true, Data: JsonText.Element(store.Import(r.Package ?? throw new CodedException("INPUT_INVALID", "The file is empty."))));
            case "credential-test": var tested = await TestAsync(r, null, ct); return new(tested.Ok, tested.Code ?? "RESPONSE_INVALID", tested.Message, null, JsonText.Element(tested));
            case "credential-set":
                var need = store.CredentialNeeds().FirstOrDefault(n => n.Project == r.Project && n.Environment == r.Environment && n.Reference == r.Reference);
                if (need.Reference is null) throw new CodedException("NOT_FOUND", $"No active configuration uses a credential named '{r.Reference}'.", "Run: effortlessmcp status");
                if (string.IsNullOrEmpty(r.Secret) || r.Secret.Length > 16 * 1024 || r.Secret.AsSpan().ContainsAny('\r', '\n', '\0')) throw new CodedException("INPUT_INVALID", "The secret is empty, too long or has line breaks in it.");
                CredentialVerdict? verdict = null;
                if (r.Tool is not null) { verdict = await TestAsync(r, new(new Secret(r.Secret), need.Origin), ct); if (!verdict.Ok) return new(false, verdict.Code ?? "RESPONSE_INVALID", $"{verdict.Message} Nothing was stored; an earlier credential stays in use.", null, JsonText.Element(verdict)); }
                secrets.Set(need.Project, need.Environment, need.Reference, need.Origin, r.Secret); var at = $"{need.Project}|{need.Environment}|{need.Reference}"; if (verdict is null) agent.Checks.TryRemove(at, out _); else agent.Checks[at] = verdict; return new(true, Message: $"Set for {need.Origin}.{(verdict is null ? "" : " " + verdict.Message)}");
            case "credential-remove": agent.Checks.TryRemove($"{r.Project}|{r.Environment}|{r.Reference}", out _); return secrets.Remove(r.Project ?? "", r.Environment ?? "", r.Reference ?? "") ? new(true, Message: "Removed.") : throw new CodedException("NOT_FOUND", "That credential is not set.");
            default: throw new CodedException("INPUT_INVALID", "Unknown command.");
        }
    }

    private async Task<CredentialVerdict> TestAsync(LocalRequest r, StoredCredential? candidate, CancellationToken ct)
    {
        if (host.Get(Snapshot.KeyOf(McpGate.LocalOrganization, r.Project ?? "", r.Environment ?? "")) is not { } e) throw new CodedException("NOT_FOUND", $"Nothing is active for '{r.Project}.{r.Environment}'.", "Run: effortlessmcp status");
        var usable = e.Snapshot.Sorted.Where(t => t.Definition.Auth.CredentialRef == r.Reference && ToolRegistry.Contracts.Risk.IsRead(t.Definition.Risk)).Select(t => t.Definition.Name).ToList();
        if (r.Tool is null || !usable.Contains(r.Tool)) throw new CodedException("INPUT_INVALID", usable.Count == 0 ? $"No tool that only reads uses '{r.Reference}', so it cannot be tested." : "Name a tool that only reads and uses this credential.", usable.Count == 0 ? null : $"Add --tool with one of: {string.Join(", ", usable.Take(10))}");
        JsonElement? input = null; try { if (r.Input is not null) input = JsonDocument.Parse(r.Input).RootElement; } catch (JsonException) { throw new CodedException("INPUT_INVALID", "--input is not valid JSON."); }
        var v = await tester.RunAsync(e.Snapshot, e.Access, r.Reference!, new(r.Tool, input, r.Expect), candidate, "local-administrator", ct); if (candidate is null) agent.Checks[$"{r.Project}|{r.Environment}|{r.Reference}"] = v; return v;
    }

    /// <summary>The command-line side.</summary>
    public static async Task<LocalReply> SendAsync(RuntimePaths paths, LocalRequest request, CancellationToken ct)
    {
        var sent = false;
        try
        {
            Stream s;
            if (OperatingSystem.IsWindows()) { var p = new NamedPipeClientStream(".", paths.Channel, PipeDirection.InOut, PipeOptions.Asynchronous, TokenImpersonationLevel.Identification); await p.ConnectAsync(3000, ct); s = p; if (!RuntimePaths.Trusted(p.GetAccessControl().GetOwner(typeof(SecurityIdentifier)))) { await p.DisposeAsync(); throw new CodedException("PERMISSION_DENIED", "Another account answers under the name of the EffortlessMCP runtime. Nothing was sent to it.", "Tell the administrator of this computer. The runtime itself is not running."); } }
            else { var c = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified); await c.ConnectAsync(new UnixDomainSocketEndPoint(paths.Channel), ct); s = new NetworkStream(c, ownsSocket: true); }
            await using (s) { sent = true; await WriteAsync(s, JsonSerializer.SerializeToUtf8Bytes(request, JsonText.Strict), ct); return JsonSerializer.Deserialize<LocalReply>(await ReadAsync(s, n => n <= MaxPackage, ct), JsonText.Web)!; }
        }
        catch (SocketException e) when (e.SocketErrorCode == SocketError.AccessDenied) { throw new CodedException("PERMISSION_DENIED", "This command needs an administrator.", "Run it with sudo."); }
        catch (Exception e) when (sent && request.Command is not ("status" or "project-list") && (e is SocketException or IOException)) { throw new CodedException("OUTCOME_UNKNOWN", "The runtime stopped answering before it replied, so it is not known whether the command was carried out.", "Run: effortlessmcp status", e); }
        catch (Exception e) when (e is TimeoutException or SocketException or IOException) { throw new CodedException("RUNTIME_UNKNOWN", "No running EffortlessMCP runtime was found for this data folder.", "Start the runtime, or name its folder with --data."); }
        catch (UnauthorizedAccessException) { throw new CodedException("PERMISSION_DENIED", "This command needs an administrator.", "Run it as an administrator."); }
    }
}
