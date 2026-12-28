using System.Globalization;
using System.Net;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using EffortlessMCP.Features.Observability.Contracts;
using EffortlessMCP.Features.Security.Contracts;
using EffortlessMCP.Shared;

namespace EffortlessMCP.Features.RuntimeFleet.Contracts;

/// <summary>How a runtime request is signed. Both sides use this.</summary>
public static class RuntimeProof
{
    public const string Runtime = "EffortlessMCP-Runtime", Timestamp = "EffortlessMCP-Timestamp", Nonce = "EffortlessMCP-Nonce", Signature = "EffortlessMCP-Signature";
    public static byte[] Text(string method, string pathAndQuery, ReadOnlySpan<byte> body, string timestamp, string nonce) => Encoding.UTF8.GetBytes($"effortlessmcp-request\n{method}\n{pathAndQuery}\n{JsonText.Hash(body)}\n{timestamp}\n{nonce}");
    public static byte[] Enrol(string code, string publicKey, string requestId, string challenge) => Encoding.UTF8.GetBytes($"effortlessmcp-enrol\n{JsonText.Hash(Encoding.UTF8.GetBytes(NormaliseCode(code)))}\n{publicKey}\n{requestId}\n{challenge}");
    /// <summary>Codes are typed by people: case, spaces and hyphens do not matter, and look-alike letters are read as digits.</summary>
    public static string NormaliseCode(string code) => new([.. code.ToUpperInvariant().Where(char.IsAsciiLetterOrDigit).Select(c => c switch { 'O' => '0', 'I' or 'L' => '1', _ => c })]);
}

/// <summary>Talks to the management plane. Every request except enrolment is signed with the runtime's own key.</summary>
public sealed class ManagementClient : IDisposable
{
    private readonly HttpClient _http; private readonly Uri _base; private readonly TimeProvider _time;
    public ManagementClient(string management, TimeProvider time)
    {
        _base = Uri.TryCreate(management.TrimEnd('/'), UriKind.Absolute, out var u) && u.Host.Length > 0 ? u : throw new CodedException("INPUT_INVALID", "The management address is not a full address.", "Copy it from the page where you made the enrolment code, for example https://effortlessmcp.example.com."); _time = time;
        if (_base.Scheme != "https" && !_base.IsLoopback) throw EgressGuard.Refuse("The management address must use https.");
        // The administrator named this one address, so it is permitted even when it is inside the network.
        var guard = new EgressGuard(new(false, [$"{_base.Host}:{_base.Port}"], _base.Scheme == "http" ? [_base.GetLeftPart(UriPartial.Authority)] : []));
        guard.CheckUri(_base); _http = guard.CreateClient(TimeSpan.FromSeconds(10));
    }

    public async Task<EnrolResponse> EnrolAsync(string code, ECDsa key, string? label, string version, CancellationToken ct)
    {
        var spki = Convert.ToBase64String(key.ExportSubjectPublicKeyInfo()); var id = Ids.New("req"); var attempt = 1; string challenge;
        while (true) // three attempts for both requests together, so that the whole stays within the time the installer waits
            try { challenge = JsonSerializer.Deserialize<JsonElement>((await SendAsync(HttpMethod.Post, "/runtime/v1/enroll/challenge", null, null, null, ct)).Body!).GetProperty("challenge").GetString()!; break; }
            catch (CodedException e) when (e.Code == "BACKEND_UNAVAILABLE" && attempt < 2) { attempt++; await Task.Delay(1000, ct); }
        var proof = Convert.ToBase64String(key.SignData(RuntimeProof.Enrol(code, spki, id, challenge), HashAlgorithmName.SHA256));
        var body = JsonSerializer.SerializeToUtf8Bytes(new EnrolRequest(RuntimeProof.NormaliseCode(code), spki, id, challenge, proof, version, RuntimeInformation.RuntimeIdentifier, label), JsonText.Strict);
        for (; ; attempt++)
            try { return JsonSerializer.Deserialize<EnrolResponse>((await SendAsync(HttpMethod.Post, "/runtime/v1/enroll", body, null, null, ct)).Body!, JsonText.Web)!; }
            catch (CodedException e) when (e.Code == "BACKEND_UNAVAILABLE" && attempt < 3) { await Task.Delay(1000, ct); } // same request ID and key, so a lost answer is given again
    }

    /// <returns>Null when nothing changed.</returns>
    public async Task<byte[]?> GetAsync(string path, string runtime, ECDsa key, CancellationToken ct) => (await SendAsync(HttpMethod.Get, path, null, runtime, key, ct)).Body;
    public Task PostAsync<T>(string path, T body, string runtime, ECDsa key, CancellationToken ct) => SendAsync(HttpMethod.Post, path, JsonSerializer.SerializeToUtf8Bytes(body, JsonText.Strict), runtime, key, ct);

    private async Task<(int Status, byte[]? Body)> SendAsync(HttpMethod method, string path, byte[]? body, string? runtime, ECDsa? key, CancellationToken ct)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct); limit.CancelAfter(TimeSpan.FromSeconds(30));
        using var r = new HttpRequestMessage(method, new Uri(_base, path));
        if (body is not null) { r.Content = new ByteArrayContent(body); r.Content.Headers.ContentType = new("application/json"); }
        if (key is not null)
        {
            var ts = _time.GetUtcNow().ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture); var nonce = B64.Encode(RandomNumberGenerator.GetBytes(16));
            r.Headers.Add(RuntimeProof.Runtime, runtime); r.Headers.Add(RuntimeProof.Timestamp, ts); r.Headers.Add(RuntimeProof.Nonce, nonce);
            r.Headers.Add(RuntimeProof.Signature, Convert.ToBase64String(key.SignData(RuntimeProof.Text(method.Method, path, body, ts, nonce), HashAlgorithmName.SHA256)));
        }
        // The answer can also stop half way. That is the same as no answer.
        try { using var res = await _http.SendAsync(r, HttpCompletionOption.ResponseHeadersRead, limit.Token); return await AnswerAsync(res, limit.Token); }
        catch (Exception e) when (e is HttpRequestException or IOException || e is OperationCanceledException && !ct.IsCancellationRequested) { throw EgressGuard.Find(e) ?? new CodedException("BACKEND_UNAVAILABLE", "The management address could not be reached.", "Check the address and the network, then try again.", e); }
    }

    private static async Task<(int Status, byte[]? Body)> AnswerAsync(HttpResponseMessage res, CancellationToken ct)
    {
        if (res.StatusCode is HttpStatusCode.NoContent or HttpStatusCode.NotModified) return ((int)res.StatusCode, null);
        await using var s = await res.Content.ReadAsStreamAsync(ct); using var ms = new MemoryStream(); var b = new byte[16384]; int n;
        while ((n = await s.ReadAsync(b, ct)) > 0) { ms.Write(b, 0, n); if (ms.Length > Jws.MaxBytes) throw new CodedException("CONFIG_INCOMPATIBLE", "The answer from the management address is too large."); }
        if (res.IsSuccessStatusCode) return ((int)res.StatusCode, ms.ToArray());
        var code = "BACKEND_ERROR"; var message = $"The management address answered with status {(int)res.StatusCode}.";
        try { using var d = JsonDocument.Parse(ms.ToArray()); if (d.RootElement.TryGetProperty("code", out var c)) code = c.GetString() ?? code; if (d.RootElement.TryGetProperty("message", out var m)) message = UntrustedText.Clean(m.GetString() ?? message, 300).Text; } catch (Exception e) when (e is JsonException or InvalidOperationException) { }
        throw new CodedException(code, message);
    }
    public void Dispose() => _http.Dispose();
}

/// <summary>Keeps the runtime up to date: a small check every 20 seconds, documents only when they changed, a full report every minute.</summary>
public sealed class RuntimeAgent(RuntimeStore store, SecretStore secrets, TimeProvider time, AgentOptions options, ILogger<RuntimeAgent> log) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // A service is started before it is enrolled. The code arrives over the local channel.
        while (store.Identity is null) try { await Task.Delay(TimeSpan.FromMilliseconds(500), time, stoppingToken); } catch (OperationCanceledException) { return; }
        if (store.Identity is not { Management: { } address, Runtime: { } runtime }) return;
        ECDsa? own; try { own = secrets.LoadIdentity(); } catch (CodedException e) { options.Problem = $"{e.Code}: {e.Message} {e.Next}"; log.ContactFailed(e.Code); return; }
        using var key = own; if (key is null) { options.Problem = "RUNTIME_UNKNOWN: the runtime's own key is missing."; return; }
        using var client = new ManagementClient(address, time); var beat = DateTimeOffset.MinValue; var failures = 0; var rejected = 0;
        while (!stoppingToken.IsCancellationRequested)
        {
            try { rejected = await CheckAsync(client, key, runtime, rejected, stoppingToken); if (time.GetUtcNow() - beat >= options.Heartbeat) { await BeatAsync(client, key, runtime, stoppingToken); beat = time.GetUtcNow(); } options.LastContact = time.GetUtcNow(); options.Problem = null; failures = 0; }
            catch (CodedException e) { options.Problem = $"{e.Code}: {e.Message}"; if (failures++ % 15 == 0) log.ContactFailed(e.Code); }
            catch (Exception e) when (e is not OutOfMemoryException && !stoppingToken.IsCancellationRequested) { options.Problem = "BACKEND_ERROR: the check failed."; if (failures++ % 15 == 0) log.ContactFailed(e.GetType().Name); }
            if (stoppingToken.IsCancellationRequested) return;
            var wait = options.Control * Math.Min(1 << Math.Min(failures, 4), 15); // slower while the address does not answer
            try { await Task.Delay(wait * (0.9 + Random.Shared.NextDouble() * 0.2), time, stoppingToken); } catch (OperationCanceledException) { return; }
        }
    }

    /// <summary>Key set first, then access limits, then configuration: a document is never judged by outdated rules.</summary>
    private async Task<int> CheckAsync(ManagementClient client, ECDsa key, string runtime, int rejected, CancellationToken ct)
    {
        await ReportAsync(client, key, runtime, ct);
        if (await client.GetAsync("/runtime/v1/control", runtime, key, ct) is not { } c) return rejected;
        var now = JsonSerializer.Deserialize<ControlResponse>(c, JsonText.Web)!;
        if (now.KeySetVersion > store.KeySetVersion && await client.GetAsync("/runtime/v1/key-set", runtime, key, ct) is { } ks) Try(runtime, "key set", now.KeySetVersion, () => store.ApplyKeySet(Encoding.UTF8.GetString(ks)));
        if ((now.AccessVersion != store.AccessVersion || !store.Trustworthy) && await client.GetAsync("/runtime/v1/access-state", runtime, key, ct) is { } ac) Try(runtime, "access state", now.AccessVersion, () => store.ApplyAccess(Encoding.UTF8.GetString(ac)));
        var name = store.Identity!.Assignments[0].Split('/') is [_, var p, var e] ? $"{p}.{e}" : ""; var have = Math.Max(store.RevisionOf(name), store.PendingRevisionOf(name));
        if (now.Revision == have || now.Revision == rejected) return rejected;
        if (await client.GetAsync($"/runtime/v1/config?revision={have.ToString(CultureInfo.InvariantCulture)}", runtime, key, ct) is not { } b) return rejected;
        try { var o = store.ApplyBundle(Encoding.UTF8.GetString(b)); if (o.Result == "active") log.DocumentApplied(runtime, "configuration", o.Revision); _owed = new(o.Revision, o.Digest, o.Result, o.Waiting); }
        catch (CodedException x) { log.DocumentRefused(runtime, "configuration", x.Code); _owed = new(now.Revision, null, x.Code, null); rejected = now.Revision; }
        await ReportAsync(client, key, runtime, ct); return rejected;
    }

    private AckRequest? _owed;
    /// <summary>Reports what became of a configuration. Without contact it is sent again at the next check: the configuration itself is in use either way.</summary>
    private async Task ReportAsync(ManagementClient client, ECDsa key, string runtime, CancellationToken ct)
    {
        if (_owed is not { } a) return;
        try { await client.PostAsync("/runtime/v1/ack", a, runtime, key, ct); _owed = null; }
        catch (CodedException e) // it never stops the check: revoked keys and access limits come after it
        { log.ContactFailed(e.Code); if (e.Code is "INPUT_INVALID" or "NOT_FOUND" or "CONFLICT" or "PERMISSION_DENIED" or "CONFIG_INCOMPATIBLE") _owed = null; } // refused, and asking again would not change that
    }

    private void Try(string runtime, string what, int version, Func<bool> apply) { try { if (apply()) log.DocumentApplied(runtime, what, version); } catch (CodedException e) { log.DocumentRefused(runtime, what, e.Code); throw; } }

    private async Task BeatAsync(ManagementClient client, ECDsa key, string runtime, CancellationToken ct)
    {
        var s = store.Status(); var set = new Dictionary<string, bool>();
        foreach (var n in store.CredentialNeeds()) set[n.Reference] = await secrets.IsSetAsync("", n.Project, n.Environment, n.Reference, ct);
        await client.PostAsync("/runtime/v1/heartbeat", new HeartbeatRequest(options.Version, RuntimeInformation.RuntimeIdentifier, (s.Count > 0 ? s[0].Revision : null) ?? 0, store.AccessVersion, s.Any(x => x.Degraded), s.FirstOrDefault(x => x.Problem is not null)?.Problem, set, options.Endpoint, [.. options.Checks.Where(c => c.Value.Result == "rejected").Select(c => c.Key.Split('|')[2]).Distinct()]), runtime, key, ct);
    }
}
public sealed class AgentOptions { /* last test of each credential in this run, by project|environment|name */ public System.Collections.Concurrent.ConcurrentDictionary<string, McpRuntime.Contracts.CredentialVerdict> Checks { get; } = new(StringComparer.Ordinal); public string Version { get; set; } = ""; public TimeSpan Control { get; set; } = TimeSpan.FromSeconds(20); public TimeSpan Heartbeat { get; set; } = TimeSpan.FromSeconds(60); public string? Endpoint { get; set; } public string? Problem { get; set; } public string? ChannelProblem { get; set; } public DateTimeOffset? LastContact { get; set; } }

public static class Enrolment
{
    private static readonly SemaphoreSlim One = new(1, 1);
    public static async Task<Identity> RunAsync(RuntimeStore store, SecretStore secrets, string management, string code, string? label, string version, TimeProvider time, CancellationToken ct)
    {
        await One.WaitAsync(ct);
        try
        {
            if (store.Identity is not null) throw new CodedException("CONFLICT", "This runtime is already enrolled.", "Use another data folder for a second runtime.");
            using var client = new ManagementClient(management, time); using var key = secrets.LoadIdentity() ?? ECDsa.Create(ECCurve.NamedCurves.nistP256); secrets.SaveIdentity(key); // kept first, so that a lost answer can be asked for again
            var r = await client.EnrolAsync(code, key, label, version, ct); if (!r.Schemas.Contains(Bundle.CurrentSchema)) throw new CodedException("CONFIG_INCOMPATIBLE", "The service needs a newer runtime.", "Update the runtime.");
            var id = new Identity(r.Runtime, management, [$"{r.Organization}/{r.Project}/{r.Environment}"]); store.Enrolled(id, r.KeySet); return id;
        }
        finally { One.Release(); }
    }
}
