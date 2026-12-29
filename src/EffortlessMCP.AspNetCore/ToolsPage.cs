using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace EffortlessMCP.AspNetCore;

/// <summary>
/// The page on which a developer ticks the endpoints that become tools (/mcp/tools). It is mapped only in the Development environment,
/// and it answers only a browser on the same computer, so nobody else can read the list of endpoints or change the choice.
/// The page itself is the file ToolsPage.html.
/// </summary>
internal static partial class ToolsPage
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private static readonly Lazy<string> Html = new(ReadHtml);

    public static void Map(IEndpointRouteBuilder endpoints, string path)
    {
        // "ExcludeFromDescription" keeps the two addresses of the page out of the list of API endpoints, so they can never be tools.
        endpoints.MapGet(path, (HttpContext http, ToolCatalogue catalogue) => Show(http, catalogue, path)).ExcludeFromDescription();
        endpoints.MapPost(path, SaveAsync).ExcludeFromDescription();

        SayWhereThePageIs(endpoints.ServiceProvider, path);
    }

    /// <summary>When the application has started, writes the address of the page to the log, so that the developer can click it.</summary>
    private static void SayWhereThePageIs(IServiceProvider services, string path)
    {
        var started = services.GetRequiredService<IHostApplicationLifetime>().ApplicationStarted;
        var server = services.GetRequiredService<IServer>();
        var log = services.GetRequiredService<ILoggerFactory>().CreateLogger("EffortlessMCP");

        started.Register(() =>
        {
            // The address that the application listens on, such as http://localhost:5000.
            var address = server.Features.Get<IServerAddressesFeature>()?.Addresses.FirstOrDefault();
            if (address is null || !Uri.TryCreate(address, UriKind.Absolute, out var listening))
            {
                return;
            }

            // The page answers only to localhost, whatever name the application listens on.
            var page = $"{listening.Scheme}://localhost:{listening.Port}{path}";
            PageIsAt(log, page);
        });
    }

    [LoggerMessage(EventId = 10, Level = LogLevel.Information, Message = "Choose the MCP tools at {Address}")]
    private static partial void PageIsAt(ILogger log, string address);

    /// <summary>Shows the page, with every endpoint and its tick.</summary>
    private static IResult Show(HttpContext http, ToolCatalogue catalogue, string path)
    {
        if (!IsOnThisComputer(http))
        {
            return Results.NotFound();
        }

        var data = new
        {
            endpoints = catalogue.Endpoints,
            saved = catalogue.FromFile,
            file = Path.GetFileName(catalogue.FilePath),
            path,
            mcp = path[..path.LastIndexOf('/')],        // the MCP endpoint itself: /mcp
        };

        // The serializer writes < and > as \u003C and \u003E, so the data cannot end the script block that it is put in.
        var page = Html.Value.Replace("__DATA__", JsonSerializer.Serialize(data, Json), StringComparison.Ordinal);
        return Results.Content(page, "text/html; charset=utf-8");
    }

    /// <summary>Saves the ticks that the page sends: one line for each endpoint, with true or false.</summary>
    private static async Task<IResult> SaveAsync(HttpContext http, ToolCatalogue catalogue)
    {
        if (!IsOnThisComputer(http) || !IsFromThisPage(http))
        {
            return Results.NotFound();
        }

        // A page of another site cannot send JSON here without the browser asking first, and nothing here allows that.
        if (!http.Request.HasJsonContentType())
        {
            return Results.StatusCode(StatusCodes.Status415UnsupportedMediaType);
        }

        Dictionary<string, bool> ticks;
        try
        {
            ticks = await http.Request.ReadFromJsonAsync<Dictionary<string, bool>>(Json, http.RequestAborted) ?? [];
        }
        catch (JsonException)
        {
            return Results.BadRequest(new { message = "The choice must be JSON: one line for each endpoint, with true or false." });
        }

        try
        {
            var tools = catalogue.Save(ticks);
            return Results.Json(new { tools, file = catalogue.FilePath }, Json);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            var message = $"The file {catalogue.FilePath} could not be written: {e.Message}";
            return Results.Json(new { message }, Json, statusCode: StatusCodes.Status500InternalServerError);
        }
    }

    /// <summary>
    /// True when the request comes from this computer and was addressed to it by a local name (localhost or 127.0.0.1).
    /// The second part stops a foreign site whose name points at this computer.
    /// </summary>
    private static bool IsOnThisComputer(HttpContext http)
    {
        var from = http.Connection.RemoteIpAddress;
        if (from is null || !IPAddress.IsLoopback(from))
        {
            return false;
        }

        var host = http.Request.Host.Host;
        if (host.Equals("localhost", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return IPAddress.TryParse(host.Trim('[', ']'), out var address) && IPAddress.IsLoopback(address);
    }

    /// <summary>A browser says which page sent a request, in the Origin header. It must be this page.</summary>
    private static bool IsFromThisPage(HttpContext http)
    {
        var origin = http.Request.Headers.Origin.ToString();
        if (origin.Length == 0)
        {
            return true;    // Not a browser.
        }

        return Uri.TryCreate(origin, UriKind.Absolute, out var page)
            && string.Equals(page.Authority, http.Request.Host.Value, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>The page is built into the package's DLL.</summary>
    private static string ReadHtml()
    {
        using var stream = typeof(ToolsPage).Assembly.GetManifestResourceStream("EffortlessMCP.AspNetCore.ToolsPage.html")
            ?? throw new InvalidOperationException("The page ToolsPage.html is missing from the package.");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }
}
