using System.Globalization;
using System.Net;
using System.Net.Sockets;
using EffortlessMCP.Features.Credentials.Contracts;
using EffortlessMCP.Features.HttpExecution.Contracts;
using EffortlessMCP.Features.Identity.Contracts;
using EffortlessMCP.Features.McpRuntime.Contracts;
using EffortlessMCP.Features.Observability.Contracts;
using EffortlessMCP.Features.RuntimeFleet.Contracts;
using EffortlessMCP.Features.Security.Contracts;
using EffortlessMCP.Shared;
using Microsoft.Extensions.Hosting.Systemd;
using Microsoft.Extensions.Hosting.WindowsServices;

namespace EffortlessMCP.Modes;

/// <summary>The runtime at the customer's side: MCP endpoints and health, nothing else. No database, no pages, no management routes.</summary>
public static class PrivateMode
{
    private static readonly string[] Forbidden = ["database", "key-service", "billing-key", "billing-provider", "bootstrap-secret-file"];

    public static async Task<int> RunAsync(Options o, string environment)
    {
        foreach (var f in Forbidden) if (o.Has(f)) throw new UsageException($"The setting '{f}' belongs to the hosted service and is not allowed in private mode.");
        var time = TimeProvider.System; var paths = new RuntimePaths(o["data"] ?? RuntimePaths.DefaultRoot, o["logs"]);
        try { return await RunAsync(o, environment, time, paths); } catch (CodedException e) { Doctor.Remember(paths, e); throw; }
    }

    private static async Task<int> RunAsync(Options o, string environment, TimeProvider time, RuntimePaths paths)
    {
        paths.Prepare(); using var hold = paths.Lock();
        var bind = IPAddress.TryParse(o["bind"] ?? "127.0.0.1", out var ip) ? ip : throw new UsageException("--bind must be an IP address."); var port = FreePort(bind, o);
        var host = new CatalogueHost(); var guard = new EgressGuard(new(false, o.All("allow-egress"), o.All("allow-http")));
        var store = new RuntimeStore(paths, Product.TrustRoot(o["trust-root"], environment), host, guard, time, o.All("allow-egress"), o.All("allow-http")) { OnNetwork = !IPAddress.IsLoopback(bind) }; store.Load();
        if (!IPAddress.IsLoopback(bind)) RequireInboundAuthentication(host);

        var b = WebApplication.CreateSlimBuilder(new WebApplicationOptions { Args = [], ContentRootPath = AppContext.BaseDirectory, EnvironmentName = environment });
        Common.Configure(b, o); using var file = new FileLog(paths.Logs); b.Logging.AddProvider(file); b.Host.UseWindowsService(s => s.ServiceName = "EffortlessMCP");
        // .NET looks for systemd in /proc/1, which the unit hides from us. The socket that systemd gives us says the same.
        if (!OperatingSystem.IsWindows() && Environment.GetEnvironmentVariable("NOTIFY_SOCKET") is { Length: > 0 }) b.Services.AddSingleton<ISystemdNotifier, SystemdNotifier>().AddSingleton<IHostLifetime, SystemdLifetime>();
        b.WebHost.UseKestrelCore().ConfigureKestrel(k => { k.AddServerHeader = false; k.Listen(bind, port); });
        var agent = new AgentOptions { Version = Product.Version, Control = TimeSpan.FromSeconds(o.Int("control-seconds", 20, 1, 300)), Heartbeat = TimeSpan.FromSeconds(o.Int("heartbeat-seconds", 60, 1, 600)), Endpoint = o["public-url"] ?? $"http://{(IPAddress.IsLoopback(bind) ? new IPEndPoint(bind, port).ToString() : $"{Dns.GetHostName()}:{port}")}" };
        ILogger? audit = null; var secrets = new SecretStore(paths, KeyFileProtector.Open(paths, o["key-file"]), (name, purpose) => audit?.CredentialDenied(name, purpose));
        b.Services.AddSingleton(paths).AddSingleton(secrets).AddSingleton<ICredentialSource>(secrets).AddSingleton(store).AddSingleton(host).AddSingleton(guard).AddSingleton(agent);
        b.Services.AddSingleton(new EndpointOptions(false, o.All("allow-host"), o["public-url"], o.Int("page-size", 1000, 1, 1000)));
        b.Services.AddHostedService<LocalChannel>().AddHostedService<RuntimeAgent>();
        var app = b.Build();
        app.UseRouting(); app.MapMcpRuntime(); Common.MapHealth(app, () => store.Ready);
        audit = app.Services.GetRequiredService<ILoggerFactory>().CreateLogger("EffortlessMCP"); audit.Started(Product.Version, "private", $"{bind}:{port.ToString(CultureInfo.InvariantCulture)}");
        app.Lifetime.ApplicationStarted.Register(() => Doctor.Remember(paths, null)); return await Common.RunAsync(app, audit, why => Doctor.Remember(paths, new("BACKEND_ERROR", $"The runtime stopped because a part of it failed ({why}).", "Look in its log.")), default);
    }

    /// <summary>Tries 7410 to 7429 unless a port was named.</summary>
    private static int FreePort(IPAddress bind, Options o)
    {
        var first = o.Int("port", 7410, 1, 65535); var last = o.Has("port") ? first : 7429;
        for (var p = first; p <= last; p++) try { using var l = new TcpListener(bind, p) { ExclusiveAddressUse = true }; l.Start(); return p; } catch (SocketException) { }
        throw new CodedException("PORT_IN_USE", first == last ? $"Port {first} is in use." : $"Ports {first} to {last} are in use.", "Free the port, or choose another with --port.");
    }

    private static void RequireInboundAuthentication(CatalogueHost host)
    {
        foreach (var k in host.Keys)
            if (host.Get(k) is { Snapshot.Release: var r } && RuntimeStore.NeedsSignIn(r))
                throw new CodedException("PREFLIGHT_FAILED", "The runtime would listen on the network, but no sign-in is configured.", "Configure a sign-in service, or listen on 127.0.0.1 only.");
    }
}

public static class Common
{
    /// <summary>Services that both modes use for calls, and the rules for logging.</summary>
    public static void Configure(WebApplicationBuilder b, Options o)
    {
        b.Logging.ClearProviders().SetMinimumLevel(LogLevel.Warning).AddFilter("EffortlessMCP", LogLevel.Information)
            // The SDK writes tool names chosen by callers. Our own events replace its messages.
            .AddFilter("ModelContextProtocol", LogLevel.None).AddFilter("Microsoft.AspNetCore.Server.Kestrel", LogLevel.Error).AddFilter("Microsoft.AspNetCore.Diagnostics", LogLevel.None)
            // Database messages can quote stored values.
            .AddFilter("Microsoft.EntityFrameworkCore", LogLevel.None).AddFilter("Npgsql", LogLevel.None).AddFilter("Microsoft.AspNetCore.Antiforgery", LogLevel.Error);
        b.Logging.AddSimpleConsole(c => { c.SingleLine = true; c.TimestampFormat = "yyyy-MM-ddTHH:mm:ssZ "; c.UseUtcTimestamp = true; });
        if (WindowsServiceHelpers.IsWindowsService()) b.Logging.AddFilter<Microsoft.Extensions.Logging.EventLog.EventLogLoggerProvider>(null, LogLevel.Warning);
        b.WebHost.ConfigureKestrel(k => { k.Limits.MaxRequestBodySize = 12 * 1024 * 1024; k.Limits.MaxRequestHeadersTotalSize = 32 * 1024; k.Limits.RequestHeadersTimeout = TimeSpan.FromSeconds(15); });
        b.Services.Configure<HostOptions>(h => { h.ShutdownTimeout = TimeSpan.FromSeconds(30); h.BackgroundServiceExceptionBehavior = BackgroundServiceExceptionBehavior.StopHost; });
        b.Services.AddSingleton(TimeProvider.System).AddSingleton<ICallLimiter, ProcessLimiter>().AddSingleton<IPolicyPoint, PolicyPoint>().AddSingleton(new ExecutorOptions()).AddSingleton<HttpExecutor>()
            .AddSingleton<IssuerKeys>().AddSingleton<IInboundAuthenticator, InboundAuthenticator>().AddSingleton<RecentInvocations>().AddSingleton<IInvocationSink>(s => s.GetRequiredService<RecentInvocations>()).AddSingleton<CallPipeline>().AddSingleton<CredentialTester>();
        b.Services.AddMcpRuntime(Product.Version);
        if (Options.Setting("otlp-endpoint") is { } otlp) Tracing.Add(b.Services, new Uri(otlp));
    }

    /// <summary>Runs until it is asked to stop. If a part of the program fails, the end is reported as a failure, so that the service manager starts it again.</summary>
    public static async Task<int> RunAsync(WebApplication app, ILogger log, Action<string>? failed, CancellationToken ct)
    {
        var parts = app.Services.GetServices<IHostedService>().OfType<BackgroundService>().ToList(); var windows = OperatingSystem.IsWindows() ? app.Services.GetService<IHostLifetime>() as System.ServiceProcess.ServiceBase : null; var bad = false;
        // At this moment an ordinary stop has not reached the parts yet, so one that has already ended with an error is the reason for the stop.
        app.Lifetime.ApplicationStopping.Register(() =>
        {
            if (parts.Select(p => p.ExecuteTask).FirstOrDefault(t => t is { IsFaulted: true } or { IsCanceled: true }) is not { } t) return;
            bad = true; if (windows is not null && OperatingSystem.IsWindows()) windows.ExitCode = 1067; /* the process ended unexpectedly */ var why = t.Exception?.GetBaseException().GetType().Name ?? "cancelled"; log.PartFailed(why); failed?.Invoke(why);
        });
        await app.RunAsync(ct); return bad ? Exit.Failed : Environment.ExitCode;
    }

    public static void MapHealth(WebApplication app, Func<bool> ready)
    {
        app.MapGet("/health/live", () => Results.Text("live"));
        app.MapGet("/health/ready", () => ready() ? Results.Text("ready") : Results.Text("not ready", statusCode: 503));
    }
}
