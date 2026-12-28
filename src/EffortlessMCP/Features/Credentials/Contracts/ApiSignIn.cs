using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using EffortlessMCP.Features.Security.Contracts;
using EffortlessMCP.Features.ToolRegistry.Contracts;
using EffortlessMCP.Shared;

namespace EffortlessMCP.Features.Credentials.Contracts;

/// <summary>How a new token is fetched. It holds no secret.</summary>
/// <param name="Method"><c>login</c> (user name and password as JSON), <c>client-credentials</c> or <c>refresh</c> (both OAuth 2).</param>
/// <param name="Basic">The OAuth client signs in with a header instead of the body.</param>
/// <param name="TokenField">JSON Pointer to the token in the answer. Null: the usual names are looked for.</param>
public sealed record SignInRecipe(string Method, string Address, string? UserField = null, string? PasswordField = null, string? Scope = null, bool Basic = false, string? TokenField = null)
{
    public static readonly IReadOnlyList<string> Methods = ["login", "client-credentials", "refresh"];
    public string Host => new Uri(Address).GetLeftPart(UriPartial.Authority);
}
/// <summary>What is encrypted for a sign-in.</summary>
public sealed record SignInSecret(string? User, string? Password, string? Refresh)
{
    public string Text() => JsonSerializer.Serialize(this, JsonText.Web);
    public static SignInSecret Of(string text) => JsonSerializer.Deserialize<SignInSecret>(text, JsonText.Web)!;
}
public sealed record FetchedToken(string Value, DateTimeOffset Until, string? Refresh);

/// <summary>Fetches tokens for APIs whose tokens end after a short time.</summary>
public sealed class ApiSignIn(EgressGuard guard, TimeProvider time) : IDisposable
{
    private readonly HttpClient _http = guard.CreateClient(TimeSpan.FromSeconds(5), countEveryRequest: true);
    private static readonly HashSet<string> TokenNames = ["accesstoken", "token", "jwt", "idtoken", "bearertoken", "authtoken"], LifeNames = ["expiresin", "expires", "expiresinseconds"];

    /// <summary>Checks what a person entered, before anything is stored or sent.</summary>
    public SignInRecipe Check(SignInRecipe r, SignInSecret s)
    {
        static CodedException Bad(string why) => new("INPUT_INVALID", why); static string? T(string? v) => string.IsNullOrWhiteSpace(v) ? null : v.Trim();
        if (!SignInRecipe.Methods.Contains(r.Method)) throw Bad("Choose how EffortlessMCP signs in."); if (!Uri.TryCreate(T(r.Address), UriKind.Absolute, out var u) || u.Fragment.Length > 0) throw Bad("Enter the full sign-in address."); guard.CheckUri(u, u.Port);
        if (r.Method != "refresh" && (string.IsNullOrEmpty(s.User) || string.IsNullOrEmpty(s.Password))) throw Bad(r.Method == "login" ? "Enter the user name and the password." : "Enter the client ID and the client secret."); if (r.Method == "refresh" && string.IsNullOrEmpty(s.Refresh)) throw Bad("Enter the refresh token.");
        if (T(r.TokenField) is { } p && !JsonText.IsPointer(p)) throw Bad("Write the place of the token like /data/accessToken.");
        return r with { Address = u.AbsoluteUri, UserField = r.Method == "login" ? T(r.UserField) ?? "email" : null, PasswordField = r.Method == "login" ? T(r.PasswordField) ?? "password" : null, Scope = r.Method == "login" ? null : T(r.Scope), Basic = r.Method != "login" && r.Basic, TokenField = T(r.TokenField) };
    }

    public async Task<FetchedToken> FetchAsync(SignInRecipe r, SignInSecret s)
    {
        static CodedException Refused(string why) => new("CREDENTIAL_REJECTED", $"EffortlessMCP could not sign in to the API. {why}", "Ask the administrator to check the API sign-in."); static CodedException Away(string why) => new("BACKEND_UNAVAILABLE", $"The sign-in service of the API {why}.", "Try again later.");
        var uri = new Uri(r.Address); guard.CheckUri(uri, uri.Port); using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(10)); using var q = new HttpRequestMessage(HttpMethod.Post, uri); q.Headers.Accept.ParseAdd("application/json");
        if (r.Method == "login") q.Content = new ByteArrayContent(JsonSerializer.SerializeToUtf8Bytes(new Dictionary<string, string?> { [r.UserField!] = s.User, [r.PasswordField!] = s.Password })) { Headers = { ContentType = new("application/json") } };
        else
        {
            var f = new Dictionary<string, string> { ["grant_type"] = r.Method == "refresh" ? "refresh_token" : "client_credentials" }; if (r.Method == "refresh") f["refresh_token"] = s.Refresh!; if (r.Scope is { } scope) f["scope"] = scope;
            if (r.Basic && s.User is { Length: > 0 }) q.Headers.Authorization = new AuthenticationHeaderValue("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes($"{Uri.EscapeDataString(s.User)}:{Uri.EscapeDataString(s.Password ?? "")}")));
            else { if (s.User is { Length: > 0 } id) f["client_id"] = id; if (s.Password is { Length: > 0 } secret) f["client_secret"] = secret; }
            q.Content = new FormUrlEncodedContent(f);
        }
        byte[] body; int status;
        try
        {
            using var a = await _http.SendAsync(q, HttpCompletionOption.ResponseHeadersRead, limit.Token); status = (int)a.StatusCode; await using var stream = await a.Content.ReadAsStreamAsync(limit.Token); using var m = new MemoryStream(); var b = new byte[8192]; int n;
            while ((n = await stream.ReadAsync(b, limit.Token)) > 0) { m.Write(b, 0, n); if (m.Length > 256 * 1024) throw Refused("The answer of the sign-in address is too large."); } body = m.ToArray();
        }
        catch (OperationCanceledException) { throw Away("did not answer in time"); }
        catch (Exception e) when (e is HttpRequestException or IOException) { throw EgressGuard.Find(e) ?? Away("cannot be reached"); }
        if (status is >= 500 or 408 or 429) throw Away($"is not available (status {status})"); if (status is >= 300 and < 400) throw Refused($"The sign-in address answered with a redirect (status {status}).");
        JsonElement root; try { root = JsonSerializer.Deserialize<JsonElement>(body); } catch (JsonException) { throw Refused(status >= 400 ? $"The sign-in was refused (status {status})." : "The answer of the sign-in address is not JSON."); }
        if (status >= 400) throw Refused($"The sign-in was refused (status {status}{(root.ValueKind == JsonValueKind.Object && root.TryGetProperty("error", out var why) && why.ValueKind == JsonValueKind.String ? ", " + UntrustedText.Clean(why.GetString()!, 60).Text : "")}).");
        var token = r.TokenField is { } at ? JsonText.At(root, at) is { ValueKind: JsonValueKind.String } v ? v.GetString() : null : Find(root, TokenNames, JsonValueKind.String, 3)?.GetString();
        if (string.IsNullOrEmpty(token) || token.Length > 16 * 1024 || token.Any(c => c is < '!' or > '~')) throw Refused(r.TokenField is null ? "The answer has no token under a usual name. Say where it is, for example /data/accessToken." : $"The answer has no token at {r.TokenField}.");
        var now = time.GetUtcNow(); var seconds = Find(root, LifeNames, JsonValueKind.Number, 3) is { } life && life.TryGetDouble(out var x) && x is > 0 and < 31536000 ? x : Ends(token) is { } end ? (end - now).TotalSeconds : 300;
        // Renewed a little early, so that a token does not end while a call is on its way.
        return new(token, now.AddSeconds(Math.Max(5, seconds - Math.Min(60, seconds / 5))), r.Method == "refresh" ? Find(root, ["refreshtoken"], JsonValueKind.String, 3)?.GetString() : null);
    }

    private static JsonElement? Find(JsonElement e, HashSet<string> names, JsonValueKind kind, int depth)
    {
        if (e.ValueKind != JsonValueKind.Object) return null;
        foreach (var p in e.EnumerateObject()) if (p.Value.ValueKind == kind && names.Contains(p.Name.Replace("_", "", StringComparison.Ordinal).Replace("-", "", StringComparison.Ordinal).ToLowerInvariant())) return p.Value;
        if (depth > 0) foreach (var p in e.EnumerateObject()) if (Find(p.Value, names, kind, depth - 1) is { } found) return found;
        return null;
    }
    /// <summary>The end that a JWT states about itself. Only used to renew in time, so its signature does not matter.</summary>
    private static DateTimeOffset? Ends(string token)
    {
        var p = token.Split('.'); if (p.Length != 3) return null;
        try { using var d = JsonDocument.Parse(B64.Decode(p[1])); return d.RootElement.TryGetProperty("exp", out var e) && e.TryGetInt64(out var s) ? DateTimeOffset.FromUnixTimeSeconds(s) : null; } catch (Exception e) when (e is FormatException or JsonException or ArgumentException or InvalidOperationException) { return null; }
    }

    /// <summary>Looks for the API's own sign-in in its description, to fill in the form.</summary>
    public static (string Path, string User, string Password)? Guess(IEnumerable<Features.ApiSources.Contracts.Operation> operations)
    {
        static string? Pick(JsonElement schema, params string[] words) => words.Select(w => Features.ApiSources.Contracts.Importer.Fields(schema).Select(x => x.Name).FirstOrDefault(n => n.Equals(w, StringComparison.OrdinalIgnoreCase))).FirstOrDefault(n => n is not null);
        foreach (var o in operations.Where(o => o.Method.Equals("post", StringComparison.OrdinalIgnoreCase) && o.Body is not null && o.Path.Split('/', StringSplitOptions.RemoveEmptyEntries) is [.., var last] && last.Replace("-", "", StringComparison.Ordinal).ToLowerInvariant() is "login" or "signin" or "token" or "authenticate" or "auth").OrderBy(o => o.Path.Contains("admin", StringComparison.OrdinalIgnoreCase)).ThenBy(o => o.Path.Length))
            if (Pick(o.Body!.Schema, "email", "username", "user", "login", "userName") is { } user && Pick(o.Body.Schema, "password", "pass") is { } password) return (o.Path, user, password);
        return null;
    }
    public void Dispose() => _http.Dispose();
}
