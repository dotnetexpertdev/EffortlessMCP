using System.Net;
using System.Net.Http.Headers;
using EffortlessMCP.Features.Security.Contracts;
using EffortlessMCP.Shared;

namespace EffortlessMCP.Features.ApiSources.Contracts;

public sealed record Fetched(byte[]? Bytes, Uri Address, string? ETag, string? LastModified, string? ContentType, TimeSpan? RetryAfter = null);

/// <summary>Downloads documents through the egress guard. Every redirect is checked again; at most 10 MiB and 30 seconds.</summary>
public sealed partial class SpecFetcher(EgressGuard guard) : IDisposable
{
    private readonly HttpClient _http = guard.CreateClient(TimeSpan.FromSeconds(5));
    private static CodedException Unreachable(string why, Exception? e = null) => new("SPEC_UNREACHABLE", why, "Check the address, or upload the document as a file.", e);

    public static Uri Address(string? text)
    {
        if (text is null || text.Length > 2048 || !Uri.TryCreate(text.Trim(), UriKind.Absolute, out var u)) throw new CodedException("INPUT_INVALID", "This is not a complete link. Copy it from the address bar of your browser, for example https://api.example.com/openapi.json.");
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
                using var r = new HttpRequestMessage(HttpMethod.Get, uri); r.Headers.Accept.ParseAdd("application/json, application/yaml;q=0.9, */*;q=0.5"); r.Headers.UserAgent.ParseAdd("EffortlessMCP-Importer/1");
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
        catch (Exception e) when (e is HttpRequestException or IOException) { throw Unreachable("Nothing answers at this address. Is the API running?", e); }
    }
    private static readonly string[] Usual = ["swagger/v1/swagger.json", "openapi/v1.json", "openapi.json", "v3/api-docs", "swagger.json", "swagger/doc.json", "api-docs", "openapi.yaml"];
    /// <summary>
    /// People often have the link of the page that shows the API, for example Swagger UI, and not that of the description behind it. This looks for the
    /// description: in that page, in its scripts, and in the usual places. Only on the same host.
    /// </summary>
    public async Task<(Uri Address, string? Title)> FindAsync(Uri start, CancellationToken ct)
    {
        var first = await TryAsync(start, start.AbsolutePath is "/" or "" || start.AbsolutePath.Contains("swagger", StringComparison.OrdinalIgnoreCase) || start.AbsolutePath.Contains("docs", StringComparison.OrdinalIgnoreCase), ct); if (first is { } f && IsSpec(f.Text)) return (start, Title(f.Text));
        var tried = new HashSet<string>(StringComparer.Ordinal) { start.AbsoluteUri }; var queue = new List<Uri>(); void Add(Uri from, string link) { if (Uri.TryCreate(from, WebUtility.HtmlDecode(link), out var u) && u.GetLeftPart(UriPartial.Authority) == start.GetLeftPart(UriPartial.Authority) && tried.Add(u.AbsoluteUri)) queue.Add(u); }
        if (first is { } page)
        {
            foreach (var l in Links(page.Text)) Add(page.Address, l);
            foreach (var script in Scripts().Matches(page.Text).Select(m => m.Groups[1].Value).Where(x => x.Contains("init", StringComparison.OrdinalIgnoreCase) || x.Contains("index", StringComparison.OrdinalIgnoreCase)).Take(3))
                if (Uri.TryCreate(page.Address, script, out var s) && s.GetLeftPart(UriPartial.Authority) == start.GetLeftPart(UriPartial.Authority) && await TryAsync(s, true, ct) is { } js) foreach (var l in Links(js.Text)) Add(page.Address, l);
        }
        var root = new Uri(start.GetLeftPart(UriPartial.Authority) + "/"); foreach (var u in Usual) Add(root, u);
        foreach (var u in queue.Take(14)) if (await TryAsync(u, true, ct) is { } x && IsSpec(x.Text)) return (u, Title(x.Text));
        throw new CodedException("SPEC_UNREACHABLE", "EffortlessMCP could not find the description of an API at this link.", "Ask the maker of the API for its \"OpenAPI\" or \"Swagger\" link. It often ends with swagger.json or openapi.json.");
    }
    /// <param name="lenient">True where a missing page only means: look further.</param>
    private async Task<(string Text, Uri Address)?> TryAsync(Uri u, bool lenient, CancellationToken ct)
    {
        try { var f = await GetAsync(u, null, null, ct); return (System.Text.Encoding.UTF8.GetString(f.Bytes!), f.Address); }
        catch (CodedException e) when (lenient && e.Code is "SPEC_UNREACHABLE" or "SPEC_AUTH_REQUIRED" && e.Message.Contains("status", StringComparison.Ordinal)) { return null; }
    }
    private static IEnumerable<string> Links(string text) => Quoted().Matches(text).Select(m => m.Groups[1].Value.Replace("\\/", "/", StringComparison.Ordinal)).Where(l => !l.Contains("package.json", StringComparison.Ordinal) && !l.Contains("petstore.swagger.io", StringComparison.Ordinal)).Distinct().Take(8);
    [System.Text.RegularExpressions.GeneratedRegex("""["'](?=[^"']*(?:openapi|swagger|api-docs|api_docs|\.json|\.ya?ml))([^"'\s<>]{1,300}?(?:\.json|\.ya?ml|api-docs(?:/[\w-]+)?|/openapi(?:/[\w.-]+)?))["'\\]""", System.Text.RegularExpressions.RegexOptions.IgnoreCase, 1000)] private static partial System.Text.RegularExpressions.Regex Quoted();
    [System.Text.RegularExpressions.GeneratedRegex("""<script[^>]+src=["']([^"']{1,300})["']""", System.Text.RegularExpressions.RegexOptions.IgnoreCase, 1000)] private static partial System.Text.RegularExpressions.Regex Scripts();
    [System.Text.RegularExpressions.GeneratedRegex("""^\s*["']?(?:openapi|swagger)["']?\s*:""", System.Text.RegularExpressions.RegexOptions.Multiline, 1000)] private static partial System.Text.RegularExpressions.Regex Marker();
    [System.Text.RegularExpressions.GeneratedRegex("""^\s+title:\s*["']?([^"'\r\n]{1,100})""", System.Text.RegularExpressions.RegexOptions.Multiline, 1000)] private static partial System.Text.RegularExpressions.Regex YamlTitle();
    private static bool IsSpec(string text)
    {
        var t = text.AsSpan().TrimStart('\uFEFF').TrimStart(); if (t.Length == 0 || t[0] == '<') return false; if (t[0] != '{') return Marker().IsMatch(text);
        try { using var d = System.Text.Json.JsonDocument.Parse(text.TrimStart('\uFEFF'), new() { MaxDepth = 256 }); return d.RootElement.TryGetProperty("openapi", out _) || d.RootElement.TryGetProperty("swagger", out _); } catch (System.Text.Json.JsonException) { return false; }
    }
    /// <summary>The name that an API gives itself in its description.</summary>
    public static string? Title(string text)
    {
        if (!text.TrimStart('\uFEFF').TrimStart().StartsWith('{')) return YamlTitle().Match(text) is { Success: true } m ? m.Groups[1].Value.Trim() : null;
        try { using var d = System.Text.Json.JsonDocument.Parse(text.TrimStart('\uFEFF'), new() { MaxDepth = 256 }); return d.RootElement.TryGetProperty("info", out var i) && i.ValueKind == System.Text.Json.JsonValueKind.Object && i.TryGetProperty("title", out var t) && t.ValueKind == System.Text.Json.JsonValueKind.String ? t.GetString() : null; } catch (System.Text.Json.JsonException) { return null; }
    }
    private static TimeSpan? Delay(RetryConditionHeaderValue? r) => r?.Delta ?? (r?.Date - DateTimeOffset.UtcNow);
    public void Dispose() => _http.Dispose();
}
