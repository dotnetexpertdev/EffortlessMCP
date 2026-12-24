using System.Net;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Xml.Linq;
using MCPOnce.Features.ApiSources.Contracts;
using MCPOnce.Features.Credentials.Contracts;
using MCPOnce.Features.McpRuntime.Contracts;
using MCPOnce.Features.Observability.Contracts;
using MCPOnce.Features.Organizations.Contracts;
using MCPOnce.Features.RuntimeFleet.Contracts;
using MCPOnce.Features.Security.Contracts;
using MCPOnce.Features.Sync.Contracts;
using MCPOnce.Features.ToolRegistry.Contracts;
using MCPOnce.Shared;
using MCPOnce.Shared.Data;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.DataProtection.KeyManagement;
using Microsoft.AspNetCore.DataProtection.XmlEncryption;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace MCPOnce.Modes;

/// <summary>The management plane, the hosted MCP endpoints, or both.</summary>
public static class HostedMode
{
    public static async Task<int> RunAsync(Options o, string environment, CancellationToken ct = default)
    {
        var surface = o["surface"] ?? "all"; if (surface is not ("management" or "data" or "all")) throw new UsageException("--surface must be management, data or all.");
        string Need(string name, string what) => o[name] ?? throw new UsageException($"Hosted mode needs {what} (MCPONCE_{name.Replace('-', '_').ToUpperInvariant()}).");
        var connection = Need("database", "a PostgreSQL connection"); var rootKey = Need("key-service", "a key service"); var signing = Need("signing-key-file", "the configuration signing key"); var keySet = Need("key-set-file", "the signed key set"); var bootstrap = o["bootstrap-secret-file"];
        if (bootstrap is not null && !Env.IsProof(environment)) throw new UsageException($"The setting 'bootstrap-secret-file' is not allowed in the environment '{environment}'. Remove it.");
        // Production needs a managed key service. That provider is not built yet, so a production start is refused instead of using a file.
        if (!rootKey.StartsWith("file:", StringComparison.Ordinal)) throw new CodedException("PREFLIGHT_FAILED", "This version supports only file:<path> as key service."); if (!Env.IsProof(environment)) throw new CodedException("PREFLIGHT_FAILED", "A key service in a file is allowed only in a Development or Proof environment.");
        var root = Convert.FromBase64String((await File.ReadAllTextAsync(rootKey[5..], ct)).Trim()); if (root.Length != 32) throw new CodedException("PREFLIGHT_FAILED", "The key service file does not hold a 256-bit key.");

        var data = new NpgsqlDataSourceBuilder(connection) { ConnectionStringBuilder = { ApplicationName = "mcponce" } }.Build();
        await using (data)
        {
            var bind = IPAddress.TryParse(o["bind"] ?? "127.0.0.1", out var ip) ? ip : throw new UsageException("--bind must be an IP address."); var port = o.Int("port", 8080, 1, 65535);
            if (await Migrator.CheckAsync(data, ct) is { } why && !await WaitAsync(o, environment, bind, port, data, why, ct)) return Exit.Ok; await Migrator.RefuseUnsafeRoleAsync(data, ct);
            var b = WebApplication.CreateSlimBuilder(new WebApplicationOptions { Args = [], ContentRootPath = AppContext.BaseDirectory, EnvironmentName = environment }); Common.Configure(b, o);
            b.WebHost.UseKestrelCore().ConfigureKestrel(k => { k.AddServerHeader = false; k.Listen(bind, port); });
            var guard = new EgressGuard(new(true, o.All("allow-egress"), o.All("allow-http"), Env.IsProof(environment) ? o.All("fixture") : []));
            var s = b.Services; s.AddSingleton(data).AddSingleton(guard).AddSingleton<CatalogueHost>().AddSingleton<Tenancy>().AddSingleton<IKeyService>(new FileKeyService(root)).AddSingleton(x => new Vault(x.GetRequiredService<Tenancy>(), x.GetRequiredService<IKeyService>(), x.GetRequiredService<TimeProvider>(), x.GetRequiredService<ILogger<Vault>>().CredentialDenied)).AddSingleton<ICredentialSource>(x => x.GetRequiredService<Vault>());
            s.AddSingleton(new ConfigSigner(await File.ReadAllTextAsync(signing, ct), await File.ReadAllTextAsync(keySet, ct), Product.TrustRoot(o["trust-root"], environment)));
            s.AddDbContextFactory<PlatformDb>(x => x.UseNpgsql(data)); s.AddSingleton(new EndpointOptions(true, [.. o.All("allow-host"), .. Uri.TryCreate(o["public-url"], UriKind.Absolute, out var pub) ? [pub.Authority] : Array.Empty<string>()], o["public-url"], o.Int("page-size", 1000, 1, 1000)));
            s.AddSingleton<OrganizationService>().AddSingleton<SpecFetcher>().AddSingleton<SourceService>().AddSingleton<CatalogueService>().AddSingleton<FleetService>().AddSingleton<CaptureService>().AddSingleton<IArgumentCapture>(x => x.GetRequiredService<CaptureService>()).AddSingleton<HostedCatalogue>().AddSingleton<DraftCalls>(); s.AddHostedService(x => x.GetRequiredService<CaptureService>()); s.AddHostedService(x => x.GetRequiredService<HostedCatalogue>());
            var management = surface is "management" or "all";
            if (management)
            {
                s.AddSingleton<SyncService>(); s.AddHostedService(x => x.GetRequiredService<SyncService>()); s.AddSingleton(new Bootstrap(bootstrap is null ? null : (await File.ReadAllTextAsync(bootstrap, ct)).Trim()));
                var keys = Path.Combine(Path.GetFullPath(o["data"] ?? Path.Combine(AppContext.BaseDirectory, "data")), "framework-keys"); RuntimePaths.Own(keys);
                s.AddDataProtection().SetApplicationName("mcponce").PersistKeysToFileSystem(new(keys)); s.Configure<KeyManagementOptions>(k => k.XmlEncryptor = new RingCipher(root)); RingCipher.Root = root;
                s.AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme).AddCookie(c =>
                {
                    c.Cookie.Name = "mcponce-session"; c.Cookie.HttpOnly = true; c.Cookie.SameSite = SameSiteMode.Strict; c.Cookie.SecurePolicy = CookieSecurePolicy.SameAsRequest; c.ExpireTimeSpan = TimeSpan.FromHours(8); c.SlidingExpiration = false; c.LoginPath = "/signin"; c.ReturnUrlParameter = "next";
                    c.Events.OnRedirectToLogin = x => { if (x.Request.Path.StartsWithSegments("/api", StringComparison.Ordinal)) x.Response.StatusCode = 401; else x.Response.Redirect(x.RedirectUri); return Task.CompletedTask; };
                });
                s.AddAuthorization(); s.AddAntiforgery(a => { a.HeaderName = "X-CSRF-Token"; a.Cookie.Name = "mcponce-csrf"; a.Cookie.SameSite = SameSiteMode.Strict; a.FormFieldName = "csrf"; }); s.AddRazorPages(p => p.Conventions.AuthorizeFolder("/").AllowAnonymousToPage("/SignIn")).AddMvcOptions(m => m.MaxModelBindingCollectionSize = 2500);
                s.Configure<Microsoft.AspNetCore.Http.Features.FormOptions>(f => { f.MultipartBodyLengthLimit = SpecLimits.MaxBytes + 64 * 1024; f.ValueCountLimit = 4096; }); s.ConfigureHttpJsonOptions(j => { j.SerializerOptions.MaxDepth = 256; j.SerializerOptions.UnmappedMemberHandling = System.Text.Json.Serialization.JsonUnmappedMemberHandling.Disallow; j.SerializerOptions.DefaultIgnoreCondition = JsonText.Web.DefaultIgnoreCondition; });
            }
            var app = b.Build();
            var proxies = o.All("trusted-proxy").Select(p => IPAddress.TryParse(p, out var a) ? a : throw new UsageException("--trusted-proxy must be an IP address.")).ToHashSet(); if (proxies.Count > 0) app.Use((c, next) => Behind(proxies, c, next));
            app.Use(Errors.HandleAsync);
            if (management) app.Use((c, next) => LargeForms(c, next));
            if (management) app.UseWhen(c => !c.Request.Path.StartsWithSegments("/mcp", StringComparison.Ordinal) && !c.Request.Path.StartsWithSegments("/.well-known", StringComparison.Ordinal), x => x.Use(SecurityHeaders));
            app.UseRouting();
            if (management) { app.UseAuthentication(); app.UseAuthorization(); app.UseAntiforgery(); app.MapRazorPages(); ManagementApi.Map(app); RuntimeApi.Map(app); Assets.Map(app); }
            if (surface is "data" or "all") app.MapMcpRuntime();
            var catalogue = app.Services.GetRequiredService<HostedCatalogue>(); Common.MapHealth(app, () => catalogue.Ready);
            var log = app.Services.GetRequiredService<ILoggerFactory>().CreateLogger("MCPOnce"); log.Started(Product.Version, $"hosted/{surface}", $"{bind}:{port}");
            return await Common.RunAsync(app, log, null, ct);
        }
    }

    /// <summary>Answers health checks while the database is missing or behind, and nothing else. Starts the application as soon as the database fits.</summary>
    /// <returns>False when the process was asked to stop.</returns>
    private static async Task<bool> WaitAsync(Options o, string environment, IPAddress bind, int port, NpgsqlDataSource data, string why, CancellationToken ct)
    {
        var b = WebApplication.CreateSlimBuilder(new WebApplicationOptions { Args = [], ContentRootPath = AppContext.BaseDirectory, EnvironmentName = environment }); Common.Configure(b, o); b.WebHost.UseKestrelCore().ConfigureKestrel(k => { k.AddServerHeader = false; k.Listen(bind, port); });
        await using var app = b.Build(); Common.MapHealth(app, () => false); app.MapFallback(() => Results.StatusCode(503)); var log = app.Services.GetRequiredService<ILoggerFactory>().CreateLogger("MCPOnce"); await app.StartAsync(ct); var said = "";
        while (!app.Lifetime.ApplicationStopping.IsCancellationRequested)
        {
            if (why != said) log.NotReady("PREFLIGHT_FAILED", said = why);
            try { await Task.Delay(TimeSpan.FromSeconds(2), app.Lifetime.ApplicationStopping); } catch (OperationCanceledException) { break; }
            if (await Migrator.CheckAsync(data, ct) is not { } next) { await app.StopAsync(ct); return true; }
            why = next;
        }
        return false;
    }

    /// <summary>
    /// Behind a proxy every caller has the proxy's address, and limits per address would hit everyone at once. The proxy's own statement is used, and only
    /// from an address that the operator named: the last entry is the one that this proxy added itself.
    /// </summary>
    private static Task Behind(HashSet<IPAddress> proxies, HttpContext c, RequestDelegate next)
    {
        IPAddress? Plain(IPAddress? a) => a is { IsIPv4MappedToIPv6: true } ? a.MapToIPv4() : a; var list = c.Request.Headers["X-Forwarded-For"].ToString().Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        for (var i = list.Length - 1; i >= 0 && Plain(c.Connection.RemoteIpAddress) is { } from && proxies.Contains(from) && IPAddress.TryParse(list[i], out var said); i--) c.Connection.RemoteIpAddress = said;
        return next(c);
    }

    /// <summary>A form that is too large cannot be read, not even its token. The page is shown again with the reason instead of an empty error.</summary>
    private static Task LargeForms(HttpContext c, RequestDelegate next)
    {
        if (!HttpMethods.IsPost(c.Request.Method) || !c.Request.HasFormContentType || !(c.Request.ContentLength > SpecLimits.MaxBytes + 64 * 1024)) return next(c);
        c.Response.StatusCode = 303; c.Response.Headers.Location = "/" + c.Request.Path.ToUriComponent().TrimStart('/', '\\') + "?too-large=1"; return Task.CompletedTask;
    }

    private static Task SecurityHeaders(HttpContext c, RequestDelegate next)
    {
        var h = c.Response.Headers; h.ContentSecurityPolicy = "default-src 'none'; style-src 'self'; script-src 'self'; img-src 'self'; font-src 'self'; connect-src 'self'; form-action 'self'; base-uri 'none'; frame-ancestors 'none'";
        h.XContentTypeOptions = "nosniff"; h["Referrer-Policy"] = "no-referrer"; h["Cross-Origin-Opener-Policy"] = "same-origin"; if (!c.Request.Path.StartsWithSegments("/assets", StringComparison.Ordinal)) h.CacheControl = "no-store"; return next(c);
    }
}

/// <summary>The Phase 1 operator: one secret from a file, used only from this computer.</summary>
public sealed class Bootstrap(string? secret)
{
    public const string UserId = "operator"; private int _failures; private DateTimeOffset _since;
    public bool Configured => secret is { Length: >= 16 };
    public ClaimsPrincipal? SignIn(HttpContext c, string? presented)
    {
        if (!Configured || presented is null || c.Connection.RemoteIpAddress is not { } ip || !IPAddress.IsLoopback(ip) || c.Request.Headers.ContainsKey("X-Forwarded-For")) return null;
        lock (this) { var now = DateTimeOffset.UtcNow; if (now - _since > TimeSpan.FromMinutes(10)) { _since = now; _failures = 0; } if (_failures >= 10) throw new CodedException("RATE_LIMITED", "Too many failed attempts.", "Wait ten minutes."); }
        if (!CryptographicOperations.FixedTimeEquals(SHA256.HashData(Encoding.UTF8.GetBytes(presented)), SHA256.HashData(Encoding.UTF8.GetBytes(secret!)))) { lock (this) _failures++; return null; }
        return new(new ClaimsIdentity([new(ClaimTypes.NameIdentifier, UserId)], CookieAuthenticationDefaults.AuthenticationScheme));
    }
}

/// <summary>Encrypts the framework's own keys, which .NET would otherwise write as plain text.</summary>
public sealed class RingCipher : IXmlEncryptor, IXmlDecryptor
{
    internal static byte[]? Root { get; set; }
    private static readonly byte[] Context = "mcponce-framework-keys"u8.ToArray(); private readonly byte[] _root;
    public RingCipher(byte[] root) => _root = root;
    public RingCipher(IServiceProvider _) => _root = Root!; // created by the framework when it reads a key
    public EncryptedXmlInfo Encrypt(XElement plaintextElement) => new(new XElement("sealed", Convert.ToBase64String(Vault.Seal(_root, Encoding.UTF8.GetBytes(plaintextElement.ToString(SaveOptions.DisableFormatting)), Context))), typeof(RingCipher));
    public XElement Decrypt(XElement encryptedElement) => XElement.Parse(Encoding.UTF8.GetString(Vault.Open(_root, Convert.FromBase64String(encryptedElement.Value), Context)));
}

/// <summary>One place that turns failures into answers.</summary>
public static class Errors
{
    public static int Status(string code) => code switch { "INPUT_INVALID" or "ENROLL_INVALID" => 400, "RUNTIME_UNKNOWN" => 401, "PERMISSION_DENIED" => 403, "NOT_FOUND" => 404, "CONFLICT" or "APPROVAL_REQUIRED" => 409, "SPEC_TOO_LARGE" => 413, "PRECONDITION_REQUIRED" => 428, "RATE_LIMITED" => 429, _ => 422 };
    public static async Task HandleAsync(HttpContext c, RequestDelegate next)
    {
        try { await next(c); }
        catch (Exception e) when (!c.Response.HasStarted && e is not OperationCanceledException)
        {
            var coded = e as CodedException ?? (e is BadHttpRequestException b ? new CodedException(b.StatusCode == 413 ? "SPEC_TOO_LARGE" : "INPUT_INVALID", b.StatusCode == 413 ? "The request is too large." : "The request could not be read.") : null); var id = Ids.New("cor");
            if (coded is null) c.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger("MCPOnce").InternalError(id, e.GetType().Name + " at " + (e.StackTrace?.Split('\n').FirstOrDefault(l => l.Contains("MCPOnce", StringComparison.Ordinal))?.Trim() ?? "?"));
            var page = c.Request.Headers.Accept.ToString().Contains("text/html", StringComparison.Ordinal); var status = coded is null ? 500 : Status(coded.Code); var message = coded?.Message ?? "Something went wrong inside MCPOnce."; var next1 = coded?.Next ?? (coded is null ? "Try again. If it happens again, report the reference." : null);
            c.Response.Clear(); c.Response.StatusCode = status; c.Response.Headers.CacheControl = "no-store"; c.Response.Headers.ContentSecurityPolicy = "default-src 'none'; style-src 'self'; frame-ancestors 'none'";
            if (!page) { await c.Response.WriteAsJsonAsync(new { code = coded?.Code ?? "INTERNAL_ERROR", message, next = next1, correlationId = id }, JsonText.Web); return; }
            static string H(string? s) => WebUtility.HtmlEncode(s ?? ""); c.Response.ContentType = "text/html; charset=utf-8";
            await c.Response.WriteAsync($"<!DOCTYPE html><html lang=\"en-GB\"><head><meta charset=\"utf-8\"><meta name=\"viewport\" content=\"width=device-width\"><title>{H(status == 404 ? "Not found" : "Problem")} - MCPOnce</title><link rel=\"stylesheet\" href=\"/assets/site.css\"></head><body><main class=\"alone\"><h1>{(status == 404 ? "Page not found" : "This did not work")}</h1><p>{H(message)}</p><p>{H(next1)}</p><p class=\"quiet\">{H(coded?.Code ?? "INTERNAL_ERROR")} · {H(id)}</p><p><a href=\"/\">Go to the start page</a></p></main></body></html>");
        }
    }
}

public static class Assets
{
    public static void Map(WebApplication app)
    {
        foreach (var (file, type) in new[] { ("site.css", "text/css"), ("site.js", "text/javascript"), ("icon.svg", "image/svg+xml") })
        {
            using var s = typeof(Assets).Assembly.GetManifestResourceStream($"MCPOnce.wwwroot.{file}")!; using var m = new MemoryStream(); s.CopyTo(m); var bytes = m.ToArray(); var tag = new Microsoft.Net.Http.Headers.EntityTagHeaderValue($"\"{JsonText.Hash(bytes)[..16]}\"");
            app.MapGet($"/assets/{file}", (HttpContext c) => { c.Response.Headers.CacheControl = "no-cache"; return Results.Bytes(bytes, type, entityTag: tag); }).AllowAnonymous();
        }
    }
}
