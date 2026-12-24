using System.Net;
using System.Net.Http.Headers;
using MCPOnce.Features.Security.Contracts;
using MCPOnce.Shared;

namespace MCPOnce.Features.ApiSources.Contracts;

public sealed record Fetched(byte[]? Bytes, Uri Address, string? ETag, string? LastModified, string? ContentType, TimeSpan? RetryAfter = null);

/// <summary>Downloads documents through the egress guard. Every redirect is checked again; at most 10 MiB and 30 seconds.</summary>
public sealed class SpecFetcher(EgressGuard guard) : IDisposable
{
    private readonly HttpClient _http = guard.CreateClient(TimeSpan.FromSeconds(5));
    private static CodedException Unreachable(string why, Exception? e = null) => new("SPEC_UNREACHABLE", why, "Check the address, or upload the document as a file.", e);

    public static Uri Address(string? text)
    {
        if (text is null || text.Length > 2048 || !Uri.TryCreate(text.Trim(), UriKind.Absolute, out var u)) throw new CodedException("INPUT_INVALID", "Enter a full address of up to 2,048 characters, for example https://api.example.com/openapi.json.");
        if (u.UserInfo.Length > 0) throw new CodedException("INPUT_INVALID", "The address holds a user name or password. Remove it.");
        return u.Fragment.Length > 0 ? new Uri(u.GetLeftPart(UriPartial.Query)) : u;
    }
    /// <summary>For display. A query can hold a secret.</summary>
    public static string Mask(string address) => address.IndexOf('?', StringComparison.Ordinal) is >= 0 and var i ? address[..i] + "?…" : address;

    /// <returns>No bytes when the host says that nothing changed.</returns>
    public async Task<Fetched> GetAsync(Uri uri, string? etag, string? lastModified, CancellationToken ct)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct); limit.CancelAfter(TimeSpan.FromSeconds(30));
        var port = uri.Port; // the one that was approved; a redirect does not choose another
        try
        {
            for (var hop = 0; ; hop++)
            {
                guard.CheckUri(uri, port);
                using var r = new HttpRequestMessage(HttpMethod.Get, uri); r.Headers.Accept.ParseAdd("application/json, application/yaml;q=0.9, */*;q=0.5"); r.Headers.UserAgent.ParseAdd("MCPOnce-Importer/1");
                if (hop == 0 && etag is not null) r.Headers.TryAddWithoutValidation("If-None-Match", etag); if (hop == 0 && lastModified is not null) r.Headers.TryAddWithoutValidation("If-Modified-Since", lastModified);
                using var s = await _http.SendAsync(r, HttpCompletionOption.ResponseHeadersRead, limit.Token);
                if (s.StatusCode == HttpStatusCode.NotModified) return new(null, uri, etag, lastModified, null);
                if ((int)s.StatusCode is 301 or 302 or 303 or 307 or 308 && s.Headers.Location is { } l) { if (hop == 5) throw Unreachable("The address redirects more than five times."); var next = new Uri(uri, l); if (uri.Scheme == "https" && next.Scheme != "https") throw EgressGuard.Refuse("The address redirects to an unencrypted address."); uri = next; continue; }
                if (s.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden) throw new CodedException("SPEC_AUTH_REQUIRED", "The document host asks for a sign-in. That is separate from the credential of the API itself.", "Upload the document as a file.");
                if (!s.IsSuccessStatusCode) throw new CodedException("SPEC_UNREACHABLE", $"The document host answered with status {(int)s.StatusCode}.", "Check the address.") { Data = { ["retry"] = Delay(s.Headers.RetryAfter) } };
                if (s.Content.Headers.ContentEncoding.Count > 0) throw Unreachable("The host sent compressed content that was not asked for.");
                await using var body = await s.Content.ReadAsStreamAsync(limit.Token); using var ms = new MemoryStream(); var b = new byte[32 * 1024]; int n;
                while ((n = await body.ReadAsync(b, limit.Token)) > 0) { if (ms.Length + n > SpecLimits.MaxBytes) throw new CodedException("SPEC_TOO_LARGE", "The document is larger than 10 MiB."); ms.Write(b, 0, n); }
                if (s.Content.Headers.ContentLength is { } len && len != ms.Length) throw Unreachable("The document arrived incomplete.");
                return new(ms.ToArray(), uri, s.Headers.ETag?.ToString(), s.Content.Headers.TryGetValues("Last-Modified", out var m) ? m.First() : null, s.Content.Headers.ContentType?.MediaType);
            }
        }
        catch (Exception e) when (EgressGuard.Find(e) is { } blocked) { throw blocked; }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { throw Unreachable("The document did not arrive within 30 seconds."); }
        catch (Exception e) when (e is HttpRequestException or IOException) { throw Unreachable("The document host could not be reached.", e); }
    }
    private static TimeSpan? Delay(RetryConditionHeaderValue? r) => r?.Delta ?? (r?.Date - DateTimeOffset.UtcNow);
    public void Dispose() => _http.Dispose();
}
