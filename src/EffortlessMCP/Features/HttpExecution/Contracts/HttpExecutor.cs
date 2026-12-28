using System.Collections.Concurrent;
using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using EffortlessMCP.Features.Credentials.Contracts;
using EffortlessMCP.Features.Security.Contracts;
using EffortlessMCP.Features.ToolRegistry.Contracts;
using EffortlessMCP.Shared;

namespace EffortlessMCP.Features.HttpExecution.Contracts;

/// <summary>What happened. <paramref name="Code"/> is null on success.</summary>
public sealed record ExecutionResult(string? Code, string Message, string? Next, int? Status, JsonElement? Data, int Attempts, DateTimeOffset? SentAt, bool Complete = true, string? Warning = null, bool Accepted = false, string? Link = null)
{
    public static ExecutionResult Fail(string code, string message, string? next, int attempts = 0, int? status = null, DateTimeOffset? sent = null, bool accepted = false) => new(code, message, next, status, null, attempts, sent, Accepted: accepted);
    /// <summary>For an action that the API accepted: how often it was sent.</summary>
    public static string Done(int attempts) => "The action was carried out" + (attempts > 1 ? $". The request was sent {attempts} times." : " and was not repeated.");
}

public sealed record ExecutionRequest(Decision Decision, CatalogueRelease Release, ToolDefinition Tool, BuiltRequest Request, CredentialPlacement? Placement, StoredCredential? Credential, string CorrelationId, DateTimeOffset Deadline);

public sealed record ExecutorOptions(long MaxResponse = 5 * 1024 * 1024, long MaxDecompressed = 20 * 1024 * 1024, int MaxRatio = 20, long ProcessBuffer = 128 * 1024 * 1024, int Retries = 2, TimeSpan? Connect = null)
{
    public const int CallReserve = 512 * 1024, RatioFloor = 1024 * 1024;
}

/// <summary>The one executor for every tool. It knows mappings, not APIs. It sends a request once, unless a person has confirmed that this tool may be repeated.</summary>
public sealed class HttpExecutor(EgressGuard guard, ICallLimiter limiter, TimeProvider time, ExecutorOptions options) : IDisposable
{
    private sealed record Pool(HttpClient Reused, HttpClient Single) { public long LastUsed { get; set; } }
    private readonly ConcurrentDictionary<string, Pool> _pools = new(StringComparer.Ordinal);
    private long _buffered;

    public async Task<ExecutionResult> ExecuteAsync(ExecutionRequest x, CancellationToken ct)
    {
        if (!x.Decision.TryUse(x.Tool, x.Release.Number, x.CorrelationId)) return ExecutionResult.Fail("POLICY_DENIED", "The call has no valid permission.", "Try again.");
        var tool = x.Tool; var write = !Risk.IsRead(tool.Risk);
        if (tool.Auth.Mode == "service")
        {
            if (x.Placement is null || x.Credential is null) return ExecutionResult.Fail("CREDENTIAL_REQUIRED", $"The API credential '{tool.Auth.CredentialRef}' is not set.", "Ask the administrator to set it.");
            if (x.Placement.DestinationId != tool.Request.DestinationId || x.Credential.Origin != x.Request.Origin) return ExecutionResult.Fail("CREDENTIAL_REQUIRED", $"The API credential '{tool.Auth.CredentialRef}' was set for another address.", "Ask the administrator to set it again for the new address.");
            if (x.Placement.Kind is "header" or "bearer" && x.Credential.Value.Reveal().Any(c => c is < ' ' or > '~')) return ExecutionResult.Fail("CREDENTIAL_REQUIRED", $"The API credential '{tool.Auth.CredentialRef}' holds characters that cannot be sent in a header. Nothing was sent.", "Ask the administrator to enter it again.");
            if (Collides(x.Request, x.Placement)) return ExecutionResult.Fail("CATALOG_INVALID", "The tool already sets the place that holds the credential.", "Ask the administrator to correct the tool.");
        }
        try { guard.CheckUri(new Uri(x.Request.Origin), new Uri(x.Request.Origin).Port); } catch (CodedException e) { return ExecutionResult.Fail(e.Code, e.Message, e.Next); }
        if (!Reserve(ExecutorOptions.CallReserve)) return ExecutionResult.Fail("RATE_LIMITED", "The server is busy with other answers.", "Wait a few seconds and try again.");
        using var held = new Held(this, ExecutorOptions.CallReserve);
        var left = x.Deadline - time.GetUtcNow(); if (left <= TimeSpan.Zero) return Expired(false, 0, null);
        using var budget = new CancellationTokenSource(left, time); using var both = CancellationTokenSource.CreateLinkedTokenSource(ct, budget.Token);
        IDisposable? slot;
        try { slot = await limiter.EnterBackendAsync($"{x.Release.Organization}|{x.Request.Origin}", x.Release.Policy.InFlightPerBackend, both.Token); }
        catch (OperationCanceledException) { return ct.IsCancellationRequested ? Cancelled(0, null) : Expired(false, 0, null); }
        if (slot is null) return ExecutionResult.Fail("BACKEND_UNAVAILABLE", "Too many calls are waiting for this API. Nothing was sent.", "Wait a few seconds and try again.");
        using (slot)
        {
            var mayRetry = tool.Idempotency switch { Idempotency.Safe => Risk.IsRead(tool.Risk), Idempotency.Idempotent => true, Idempotency.KeySupported => tool.IdempotencyHeader is not null, _ => false };
            var key = tool.Idempotency == Idempotency.KeySupported ? Guid.NewGuid().ToString() : null;
            var past = new Past();
            for (var attempt = 1; ; attempt++)
            {
                if (!x.Decision.StillAllowed) return Settle(tool, write, past, ExecutionResult.Fail("TOOL_UNAVAILABLE", "The tool was disabled while the call was waiting. Nothing more was sent.", "Ask the administrator.", attempt - 1), false, false);
                var (result, retryable, doubt) = await OnceAsync(x, write, mayRetry, key, attempt, held, budget, both.Token, ct); past.FirstSent ??= result.SentAt;
                ExecutionResult Last() => Settle(tool, write, past, result, doubt, ct.IsCancellationRequested);
                if (!retryable || !mayRetry || attempt > Math.Min(options.Retries, 3) || ct.IsCancellationRequested) return Last();
                var cap = Math.Min(2000, 200 * (1 << (attempt - 1))); var delay = TimeSpan.FromMilliseconds(Random.Shared.Next(0, cap + 1));
                if (x.Deadline - time.GetUtcNow() - delay < TimeSpan.FromSeconds(1)) return Last();
                try { await Task.Delay(delay, time, both.Token); } catch (OperationCanceledException) { return Last(); }
                past.Doubt |= doubt;
            }
        }
    }

    /// <summary>What earlier attempts of this call leave behind. The last answer alone does not say what happened.</summary>
    private sealed class Past { public DateTimeOffset? FirstSent { get; set; } public bool Doubt { get; set; } }

    /// <summary>
    /// The one place that decides what a write reports. If any attempt may have been carried out and none was confirmed, the caller is told so,
    /// whatever the last attempt met. "Try again" is offered only where the API promises that a repeat has no further effect: a repeat key lives
    /// for one call, so a second call would carry another key.
    /// </summary>
    private static ExecutionResult Settle(ToolDefinition t, bool write, Past past, ExecutionResult last, bool doubt, bool cancelled)
    {
        last = last with { SentAt = past.FirstSent ?? last.SentAt };
        // Nobody has confirmed that this read has no effect, so "try again" would say too much.
        if (!write && doubt && last is { Code: not null, Status: null or 408 or >= 500 } && !cancelled) return last with { Next = "It was sent once and not repeated. The tool is listed as one that only reads. If that is right, try again in a moment." };
        if (!write || last.Code is null || last.Accepted || !(doubt || past.Doubt)) return last;
        var open = doubt || last.Code is "BACKEND_UNAVAILABLE" or "BACKEND_TIMEOUT" && last.Status is null; // the last attempt settled nothing
        if (t.Idempotency != Idempotency.Idempotent || cancelled || !open) return Unknown(t, last.Attempts, last.SentAt, last.Status, past.Doubt && !doubt);
        return last with { Message = $"{last.Message.Replace(" Nothing was sent.", "", StringComparison.Ordinal)} The change may have been applied; repeating it is safe.", Next = "Try again in a moment." };
    }

    /// <summary>Statuses after which a write may or may not have been carried out. 501 and 505 say that it was not.</summary>
    private static bool Unclear(int status) => status is 408 or (>= 100 and < 200) or (>= 300 and < 400) or (>= 500 and not (501 or 505));

    private static bool Collides(BuiltRequest r, CredentialPlacement p) => p.Kind switch
    {
        "query" => r.Parts.Any(q => q.Location == "query" && string.Equals(q.Name, p.Name, StringComparison.OrdinalIgnoreCase)),
        "header" => r.Headers.Any(h => string.Equals(h.Key, p.Name, StringComparison.OrdinalIgnoreCase)),
        _ => r.Headers.Any(h => string.Equals(h.Key, "Authorization", StringComparison.OrdinalIgnoreCase)),
    };

    private static HttpRequestMessage Message(ExecutionRequest x, string? key)
    {
        var address = x.Request.Address; string? auth = null; KeyValuePair<string, string>? header = null;
        if (x.Placement is { } p && x.Credential is { } c)
            switch (p.Kind)
            {
                case "query": address += $"{(address.Contains('?', StringComparison.Ordinal) ? '&' : '?')}{Uri.EscapeDataString(p.Name!)}={Uri.EscapeDataString(c.Value.Reveal())}"; break;
                case "header": header = new(p.Name!, c.Value.Reveal()); break;
                case "basic": auth = "Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes(c.Value.Reveal())); break;
                case "bearer": auth = "Bearer " + c.Value.Reveal(); break;
                default: throw new CodedException("CATALOG_INVALID", "The credential has a kind this version does not understand.");
            }
        var r = new HttpRequestMessage(new HttpMethod(x.Request.Method), new Uri(address, new UriCreationOptions { DangerousDisablePathAndQueryCanonicalization = true })) { Version = HttpVersion.Version11, VersionPolicy = HttpVersionPolicy.RequestVersionExact };
        EgressGuard.Track(r);
        if (x.Request.Body is { } b) { r.Content = new ByteArrayContent(b); r.Content.Headers.TryAddWithoutValidation("Content-Type", x.Request.ContentType); }
        // .NET keeps some headers, such as Content-Language, with the body. One that cannot be sent stops the call: leaving it out would change its meaning.
        void Add(string name, string value) { if (!r.Headers.TryAddWithoutValidation(name, value) && r.Content?.Headers.TryAddWithoutValidation(name, value) != true) { r.Dispose(); throw new CodedException("CATALOG_INVALID", $"The header '{name}' cannot be sent with this request. Nothing was sent.", "Ask the administrator to correct the tool."); } }
        foreach (var h in x.Request.Headers) Add(h.Key, h.Value);
        r.Headers.TryAddWithoutValidation("Accept-Encoding", "gzip, deflate, br");
        r.Headers.TryAddWithoutValidation("User-Agent", "EffortlessMCP");
        if (key is not null) { if (r.Headers.Contains(x.Tool.IdempotencyHeader!) || string.Equals(header?.Key, x.Tool.IdempotencyHeader, StringComparison.OrdinalIgnoreCase)) { r.Dispose(); throw new CodedException("CATALOG_INVALID", "The header for the repeat key is already used for something else. Nothing was sent.", "Ask the administrator to correct the tool."); } Add(x.Tool.IdempotencyHeader!, key); }
        // Last, so that nothing can change the request after the secret is in it.
        if (auth is not null) r.Headers.TryAddWithoutValidation("Authorization", auth);
        if (header is { } hh) Add(hh.Key, hh.Value);
        return r;
    }

    private HttpClient Client(ExecutionRequest x, bool single)
    {
        var key = $"{x.Release.Organization}|{x.Release.Project}|{x.Release.Environment}|{x.Tool.Request.DestinationId}|{x.Request.Origin}"; var now = time.GetUtcNow().ToUnixTimeSeconds();
        var connect = options.Connect ?? TimeSpan.FromSeconds(5);
        var pool = _pools.GetOrAdd(key, _ => new(guard.CreateClient(connect, countEveryRequest: true), guard.CreateClient(connect, reuse: false, countEveryRequest: true)));
        pool.LastUsed = now;
        if (_pools.Count > 1000) foreach (var old in _pools.Where(o => now - o.Value.LastUsed > 600).Take(100)) if (_pools.TryRemove(old)) { old.Value.Reused.Dispose(); old.Value.Single.Dispose(); }
        return single ? pool.Single : pool.Reused;
    }

    /// <summary>
    /// APIs that answer with HTTP/1.0. They close the connection after each answer without saying so, and .NET could give it to the next call while it closes.
    /// That call would fail, because nothing is repeated here. So each call gets its own connection.
    /// </summary>
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, bool> _closing = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>One attempt. <c>Doubt</c>: a request that nobody confirmed as harmless left this process, and nothing says whether it was carried out.</summary>
    private async Task<(ExecutionResult Result, bool Retryable, bool Doubt)> OnceAsync(ExecutionRequest x, bool write, bool mayRepeat, string? key, int attempt, Held held, CancellationTokenSource budget, CancellationToken both, CancellationToken caller)
    {
        var tool = x.Tool; DateTimeOffset? sentAt = time.GetUtcNow();
        using var req = Message(x, key);
        HttpResponseMessage? res = null;
        try
        {
            var origin = req.RequestUri!.GetLeftPart(UriPartial.Authority);
            res = await Client(x, (write && !mayRepeat) || _closing.ContainsKey(origin)).SendAsync(req, HttpCompletionOption.ResponseHeadersRead, both);
            if (res.Version < HttpVersion.Version11 && _closing.Count < 1000) _closing.TryAdd(origin, true);
            var status = (int)res.StatusCode;
            var refused = tool.Response.NotProcessedStatuses?.Contains(status) == true;
            if (status is >= 200 and < 300) return (await SuccessAsync(x, res, status, write, attempt, sentAt, held, both), false, false);
            return (await FailureAsync(x, res, status, refused, attempt, sentAt, held, both), status is 502 or 503 or 504, (write || !mayRepeat) && !refused && Unclear(status));
        }
        catch (Exception e) // also when memory runs out: whoever called must still learn that the request had left
        {
            if (EgressGuard.Find(e) is { } blocked) return (ExecutionResult.Fail(blocked.Code, blocked.Message, blocked.Next, attempt), false, false);
            var sent = EgressGuard.MayHaveBeenSent(req); var doubt = (write || !mayRepeat) && sent;
            if (!sent) sentAt = null;
            if (res is not null && (int)res.StatusCode is >= 200 and < 300 && write) return (Accepted(attempt, (int)res.StatusCode, sentAt), false, false);
            if (caller.IsCancellationRequested) return (Cancelled(attempt, sentAt), false, doubt);
            if (budget.IsCancellationRequested) return (Expired(sent, attempt, sentAt), false, doubt);
            return (Unreachable(e, sent, attempt, sentAt), !(OperatingSystem.IsWindows() && Refused(e)), doubt); // Windows has already tried a refused connection again for two seconds
        }
        finally { res?.Dispose(); }
    }

    private static ExecutionResult Unknown(ToolDefinition t, int attempts, DateTimeOffset? sent, int? status, bool earlier) => ExecutionResult.Fail("OUTCOME_UNKNOWN",
        $"The request was sent{(sent is { } s ? $" at {s.UtcDateTime:yyyy-MM-dd HH:mm:ss} UTC" : "")}, but there was no clear answer{(status is { } n ? earlier ? $" to the first attempt, and a repeat was answered with status {n}" : $" (status {n})" : "")}. The action may have happened. Do not repeat this action until you have checked it.",
        t.StatusCheckTool is { } c ? $"Check with the tool '{c}'." : "Check in the application itself, or ask its administrator.", attempts, status, sent);
    private static ExecutionResult Accepted(int attempts, int status, DateTimeOffset? sent) => ExecutionResult.Fail("RESPONSE_INVALID", $"The API accepted the request (status {status}), but its answer could not be read. {ExecutionResult.Done(attempts)}", "Do not repeat it. Check the result in the application.", attempts, status, sent, accepted: true);
    private static ExecutionResult Cancelled(int attempts, DateTimeOffset? sent) => ExecutionResult.Fail("CANCELLED", "The caller cancelled the call.", null, attempts, null, sent);
    private static ExecutionResult Expired(bool sent, int attempts, DateTimeOffset? at) => ExecutionResult.Fail("BACKEND_TIMEOUT", sent ? "The API did not answer in time." : "The time for this call ran out. Nothing was sent.", "Try again, or ask for less data.", attempts, null, at);

    private static bool Refused(Exception? e) { for (; e is not null; e = e.InnerException) if (e is System.Net.Sockets.SocketException { SocketErrorCode: System.Net.Sockets.SocketError.ConnectionRefused }) return true; return false; }

    private static ExecutionResult Unreachable(Exception e, bool sent, int attempts, DateTimeOffset? at)
    {
        var kind = HttpRequestError.Unknown; for (var i = e; i is not null; i = i.InnerException) if (i is HttpRequestException { HttpRequestError: not HttpRequestError.Unknown } h) kind = h.HttpRequestError; // the innermost one knows the cause
        var (why, next) = kind switch
        {
            HttpRequestError.NameResolutionError => ("The API's host name could not be found.", "Check the API address with the administrator."),
            HttpRequestError.SecureConnectionError => ("The API's certificate is not valid or a secure connection failed.", "Ask the API's owner to correct its certificate."),
            _ when !sent => ("The API did not accept a connection.", "Check that the API is running, then try again."),
            _ => ("The connection to the API broke before it answered.", "Try again in a moment."),
        };
        return ExecutionResult.Fail("BACKEND_UNAVAILABLE", why + (sent ? "" : " Nothing was sent."), next, attempts, null, at);
    }

    private async Task<ExecutionResult> SuccessAsync(ExecutionRequest x, HttpResponseMessage res, int status, bool write, int attempts, DateTimeOffset? sent, Held held, CancellationToken ct)
    {
        ExecutionResult Bad(string code, string message, string next) => write
            ? ExecutionResult.Fail(code, $"The API accepted the request (status {status}), but {char.ToLowerInvariant(message[0])}{message[1..]} {ExecutionResult.Done(attempts)}", "Do not repeat it. Check the result in the application.", attempts, status, sent, accepted: true)
            : ExecutionResult.Fail(code, message, next, attempts, status, sent);
        byte[] bytes;
        try { bytes = await ReadAsync(res, held, ct); }
        catch (CodedException e) { return Bad(e.Code, e.Message, e.Next ?? "Ask the administrator to check the API."); }
        if (bytes.Length == 0) return new(null, "", null, status, null, attempts, sent);
        var type = res.Content.Headers.ContentType; var media = type?.MediaType?.ToLowerInvariant();
        var declared = x.Tool.Response.MediaTypes; bool json = IsJson(media), wantsText = declared?.Any(m => m.StartsWith("text/", StringComparison.Ordinal)) == true, wantsJson = declared is not { Count: > 0 } || declared.Any(m => !m.StartsWith("text/", StringComparison.Ordinal));
        if (media is null && wantsJson) json = true;
        if (json ? !wantsJson && declared is { Count: > 0 } : !(media?.StartsWith("text/", StringComparison.Ordinal) == true && (wantsText || (declared is not { Count: > 0 } && media == "text/plain")))) return Bad("RESPONSE_INVALID", "The API answered with a type of content that its description does not mention.", "Ask the administrator to check the API address and its description.");
        var text = Decode(bytes, type); if (text is null) return Bad("RESPONSE_INVALID", "The answer is not valid text in its stated encoding.", "Ask the API's owner.");
        if (!json) return new(null, "", null, status, JsonText.Element(text), attempts, sent);
        JsonElement data;
        try { using var d = JsonDocument.Parse(text, new JsonDocumentOptions { MaxDepth = 64, AllowDuplicateProperties = false }); data = d.RootElement.Clone(); }
        catch (JsonException) { return Bad("RESPONSE_INVALID", "The answer is not valid JSON.", "Ask the API's owner."); }
        var ok = new ExecutionResult(null, "", null, status, data, attempts, sent, Link: x.Tool.Response.Page is not null && res.Headers.TryGetValues("Link", out var links) ? string.Join(", ", links) : null);
        return Partial(x.Tool, status, data) is { } note ? ok with { Complete = false, Warning = note } : ok;
    }

    private static string? Partial(ToolDefinition t, int status, JsonElement data)
    {
        var failed = t.Response.PartialErrors is { } p && JsonText.At(data, p) is { ValueKind: JsonValueKind.Array } f ? f.GetArrayLength() : 0;
        if (status != 207 && failed == 0) return null;
        var done = t.Response.PartialSuccesses is { } s && JsonText.At(data, s) is { ValueKind: JsonValueKind.Array } o ? o.GetArrayLength() : (int?)null;
        return failed > 0 ? $"Some items failed: {(done is { } n ? $"{n} succeeded and " : "")}{failed} failed. Do not repeat the whole action." : "Some items failed. The answer lists the result of each item. Do not repeat the whole action.";
    }

    private async Task<ExecutionResult> FailureAsync(ExecutionRequest x, HttpResponseMessage res, int status, bool notProcessed, int attempts, DateTimeOffset? sent, Held held, CancellationToken ct)
    {
        ExecutionResult F(string code, string message, string next) => ExecutionResult.Fail(code, message, next, attempts, status, sent);
        if (notProcessed) return F("BACKEND_UNAVAILABLE", $"The API did not process the request (status {status}). Nothing was saved.", "Try again later.");
        switch (status)
        {
            case 401: return F("CREDENTIAL_REJECTED", "The API rejected the credential.", "Ask the administrator to set the API credential again.");
            case 403: return F("BACKEND_ERROR", "The API refused this action for the user or service it was called with (status 403).", "Ask the API's administrator whether this account should have access.");
            case 404: return F("BACKEND_ERROR", "The API did not find the item (status 404).", "Check the identifier.");
            case 429: return F("BACKEND_RATE_LIMITED", "The API is limiting the number of calls (status 429).", "Wait before you try again.");
            case >= 300 and < 400: return F("BACKEND_ERROR", $"The API answered with a redirect (status {status}), which is not followed.", "Ask the administrator to correct the API's base address.");
            case 502 or 503 or 504: return F("BACKEND_UNAVAILABLE", $"The API is not available (status {status}).", "Try again later.");
            case 408: return F("BACKEND_TIMEOUT", "The API did not answer in time (status 408).", "Try again in a moment.");
            case < 200: return F("BACKEND_ERROR", $"The API answered in a way that this server does not support (status {status}).", "Tell the API's owner.");
            case >= 500: return F("BACKEND_ERROR", $"The API failed while it handled the request (status {status}).", "Try again later, or tell the API's owner.");
        }
        var detail = "";
        if (status is 400 or 409 or 422 && x.Tool.Response.ErrorFields.Count > 0)
            try
            {
                using var d = JsonDocument.Parse(await ReadAsync(res, held, ct), new JsonDocumentOptions { MaxDepth = 64 });
                var texts = x.Tool.Response.ErrorFields.Select(f => JsonText.At(d.RootElement, f)).Where(v => v is { ValueKind: JsonValueKind.String or JsonValueKind.Number }).Select(v => UntrustedText.Clean(v!.Value.ToString(), 500).Text);
                detail = string.Join("; ", texts); if (detail.Length > 500) detail = detail[..500];
                if (x.Credential is { } c && detail.Contains(c.Value.Reveal(), StringComparison.Ordinal)) detail = "";
            }
            catch (Exception) { detail = ""; } // the status is known; a damaged explanation does not make it uncertain
        return F("BACKEND_ERROR", $"The API refused the request (status {status}).{(detail.Length > 0 ? $" The API says: \"{detail}\"" : "")}", "Check the values you sent.");
    }

    private static bool IsJson(string? m) => m is "application/json" or "text/json" || (m?.StartsWith("application/", StringComparison.Ordinal) == true && m.EndsWith("+json", StringComparison.Ordinal));


    private static string? Decode(byte[] b, MediaTypeHeaderValue? type)
    {
        var name = type?.CharSet?.Trim('"').ToLowerInvariant() ?? "utf-8";
        Encoding? enc = name switch { "utf-8" or "utf8" => new UTF8Encoding(false, true), "us-ascii" or "ascii" => Encoding.GetEncoding("us-ascii", EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback), "iso-8859-1" or "latin1" => Encoding.Latin1, "utf-16" => new UnicodeEncoding(false, true, true), _ => null };
        if (enc is null) return null;
        try { var s = enc.GetString(b); return s.Length > 0 && s[0] == '\uFEFF' ? s[1..] : s; } catch (DecoderFallbackException) { return null; }
    }

    private static CodedException TooLarge() => new("RESPONSE_TOO_LARGE", "The answer is larger than this server accepts.", "Ask for less, for example with a filter or a smaller page.");

    private async Task<byte[]> ReadAsync(HttpResponseMessage res, Held held, CancellationToken ct)
    {
        var enc = res.Content.Headers.ContentEncoding.Where(e => !string.Equals(e, "identity", StringComparison.OrdinalIgnoreCase)).ToList();
        if (enc.Count > 1) throw new CodedException("RESPONSE_INVALID", "The answer is compressed more than once.");
        await using var raw = new Counting(await res.Content.ReadAsStreamAsync(ct), options.MaxResponse);
        var how = enc.FirstOrDefault()?.ToLowerInvariant();
        Stream s = how switch { null => raw, "gzip" or "x-gzip" => new GZipStream(raw, CompressionMode.Decompress), "deflate" => new ZLibStream(raw, CompressionMode.Decompress), "br" => new Brotli(raw), _ => throw new CodedException("RESPONSE_INVALID", "The answer uses a kind of compression that is not supported.") };
        await using (s)
        {
            using var ms = new MemoryStream(); var chunk = new byte[16 * 1024]; int n;
            try
            {
                while ((n = await s.ReadAsync(chunk, ct)) > 0)
                {
                    ms.Write(chunk, 0, n);
                    if (enc.Count > 0 && (ms.Length > options.MaxDecompressed || (ms.Length > ExecutorOptions.RatioFloor && ms.Length > raw.Total * options.MaxRatio))) throw TooLarge();
                    if (!held.Ensure(ms.Length)) throw new CodedException("RATE_LIMITED", "The server is busy with other answers.", "Wait a few seconds and try again.");
                }
            }
            catch (InvalidDataException) { throw new CodedException("RESPONSE_INVALID", "The compressed answer is damaged."); }
            var all = ms.ToArray(); if (how is not (null or "br") && raw.Total > 0 && !Whole(how == "deflate", raw.Tail, all)) throw new CodedException("RESPONSE_INVALID", "The compressed answer is damaged or cut off.");
            return all;
        }
    }

    /// <summary>.NET returns what it has when compressed data stops early. The check value at the end tells whether everything arrived.</summary>
    private static bool Whole(bool zlib, ReadOnlySpan<byte> tail, ReadOnlySpan<byte> text)
    {
        if (zlib)
        {
            uint a = 1, b = 0; foreach (var c in text) { a = (a + c) % 65521; b = (b + a) % 65521; }
            return tail.Length >= 4 && System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(tail[^4..]) == (b << 16 | a);
        }
        if (tail.Length < 8) return false;
        var size = System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(tail[^4..]); if (size > text.Length) return false;
        var crc = uint.MaxValue; foreach (var c in text[^(int)size..]) crc = Crc[(byte)(crc ^ c)] ^ crc >> 8; // a file can have several parts; the values belong to the last one
        return ~crc == System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(tail[^8..]);
    }
    private static readonly uint[] Crc = [.. Enumerable.Range(0, 256).Select(i => { var c = (uint)i; for (var k = 0; k < 8; k++) c = (c & 1) != 0 ? 0xEDB88320 ^ c >> 1 : c >> 1; return c; })];

    private bool Reserve(long bytes) { if (Interlocked.Add(ref _buffered, bytes) <= options.ProcessBuffer) return true; Interlocked.Add(ref _buffered, -bytes); return false; }

    private sealed class Held(HttpExecutor owner, long bytes) : IDisposable
    {
        private long _bytes = bytes;
        public bool Ensure(long need) { while (_bytes < need) { if (!owner.Reserve(1024 * 1024)) return false; _bytes += 1024 * 1024; } return true; }
        public void Dispose() => Interlocked.Add(ref owner._buffered, -_bytes);
    }

    /// <summary>Brotli has no check value, but its decoder knows whether it reached the end.</summary>
    private sealed class Brotli(Stream inner) : Stream
    {
        private BrotliDecoder _d; private readonly byte[] _in = new byte[16 * 1024]; private int _from, _to; private bool _done;
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            while (!_done)
            {
                var state = _d.Decompress(_in.AsSpan(_from.._to), buffer.Span, out var used, out var made); _from += used;
                if (state == System.Buffers.OperationStatus.InvalidData) throw new InvalidDataException(); _done = state == System.Buffers.OperationStatus.Done;
                if (made > 0) return made; if (_done) break;
                _in.AsSpan(_from.._to).CopyTo(_in); _to -= _from; _from = 0; var n = await inner.ReadAsync(_in.AsMemory(_to), cancellationToken); _to += n;
                if (n == 0) { if (inner is Counting { Total: 0 }) return 0; throw new InvalidDataException(); }
            }
            return _from == _to && await inner.ReadAsync(_in, cancellationToken) == 0 ? 0 : throw new InvalidDataException();
        }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override bool CanRead => true; public override bool CanSeek => false; public override bool CanWrite => false; public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        protected override void Dispose(bool disposing) { if (disposing) _d.Dispose(); base.Dispose(disposing); }
    }

    private sealed class Counting(Stream inner, long max) : Stream
    {
        public long Total { get; private set; }
        /// <summary>The last bytes that were read, at most eight.</summary>
        public byte[] Tail { get; private set; } = [];
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) { var n = await inner.ReadAsync(buffer, cancellationToken); Total += n; if (Total > max) throw TooLarge(); if (n > 0) Tail = n >= 8 ? buffer.Span[(n - 8)..n].ToArray() : [.. Tail.Skip(Math.Max(0, Tail.Length + n - 8)), .. buffer.Span[..n]]; return n; }
        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) => ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override bool CanRead => true; public override bool CanSeek => false; public override bool CanWrite => false; public override long Length => throw new NotSupportedException();
        public override long Position { get => Total; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        protected override void Dispose(bool disposing) { if (disposing) inner.Dispose(); base.Dispose(disposing); }
    }

    public void Dispose() { foreach (var p in _pools.Values) { p.Reused.Dispose(); p.Single.Dispose(); } }
}
