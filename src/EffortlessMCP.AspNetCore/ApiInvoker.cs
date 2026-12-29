using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace EffortlessMCP.AspNetCore;

/// <summary>The application's own request pipeline, from its first middleware on.</summary>
internal sealed class AppPipeline { public RequestDelegate? Next { get; set; } }

/// <summary>Runs before everything that the application adds, and keeps a reference to what follows.</summary>
internal sealed class PipelineFilter(AppPipeline pipeline) : IStartupFilter
{
    public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app => { app.Use(rest => { pipeline.Next = rest; return rest; }); next(app); };
}

internal sealed record ApiAnswer(int Status, string Text);

/// <summary>
/// Calls an API endpoint of this application without leaving the process. The request goes through the application's whole pipeline,
/// so its sign-in, permissions, validation and limits apply exactly as for a request from outside.
/// </summary>
internal sealed class ApiInvoker(AppPipeline pipeline, IServiceScopeFactory scopes, IOptions<EffortlessMcpOptions> options, IHttpContextAccessor accessor)
{
    private sealed class HasBody(bool has) : IHttpRequestBodyDetectionFeature { public bool CanHaveBody => has; }

    /// <param name="caller">The request of the AI application. Its sign-in headers are passed on.</param>
    public async Task<ApiAnswer> InvokeAsync(ApiTool tool, IReadOnlyDictionary<string, JsonElement> arguments, HttpContext caller, CancellationToken ct)
    {
        var next = pipeline.Next ?? throw new InvalidOperationException("EffortlessMCP could not find the application's request pipeline. Call AddEffortlessMcp() before the application is built.");
        string? missing = null;
        var path = ToolCatalogue.RouteParameter().Replace(tool.Route, m =>
        {
            var name = m.Groups["name"].Value; var optional = m.Value.Contains('?', StringComparison.Ordinal);
            if (Find(arguments, name) is { } v) return Uri.EscapeDataString(Text(v));
            if (!optional) missing ??= name;
            return "";
        });
        if (missing is not null) return new(400, $"The value '{missing}' is needed.");
        if (path.Length > 1) path = path.TrimEnd('/');

        var query = QueryString.Empty; var headers = new List<KeyValuePair<string, string>>();
        foreach (var p in tool.Parameters)
        {
            if (p.Place == ParameterPlace.Path || Find(arguments, p.Name) is not { } v) continue;
            if (p.Place == ParameterPlace.Header) headers.Add(new(p.Name, Text(v)));
            else if (v.ValueKind == JsonValueKind.Array) foreach (var item in v.EnumerateArray()) query = query.Add(p.Name, Text(item));
            else query = query.Add(p.Name, Text(v));
        }
        var body = tool.BodyKey is not null && Find(arguments, tool.BodyKey) is { } b ? Encoding.UTF8.GetBytes(b.GetRawText()) : [];

        await using var scope = scopes.CreateAsyncScope();
        var context = new DefaultHttpContext { RequestServices = scope.ServiceProvider, RequestAborted = ct };
        var request = context.Request; request.Method = tool.Method; request.Scheme = caller.Request.Scheme; request.Host = caller.Request.Host; request.PathBase = caller.Request.PathBase; request.Path = path; request.QueryString = query; request.Protocol = caller.Request.Protocol;
        request.Headers.Accept = "application/json";
        foreach (var name in options.Value.ForwardHeaders) if (caller.Request.Headers.TryGetValue(name, out var value)) request.Headers[name] = value;
        foreach (var (name, value) in headers) request.Headers[name] = value;
        context.Connection.RemoteIpAddress = caller.Connection.RemoteIpAddress; context.Connection.RemotePort = caller.Connection.RemotePort; context.Connection.LocalIpAddress = caller.Connection.LocalIpAddress; context.Connection.LocalPort = caller.Connection.LocalPort;
        using var sent = new MemoryStream(body); using var received = new MemoryStream();
        request.Body = sent; context.Features.Set<IHttpRequestBodyDetectionFeature>(new HasBody(body.Length > 0));
        if (body.Length > 0) { request.ContentType = "application/json"; request.ContentLength = body.Length; }
        context.Response.Body = received;

        // Code that asks for "the current request" must get the API request, not the MCP request around it.
        var outer = accessor.HttpContext; accessor.HttpContext = context;
        try { await next(context); await context.Response.CompleteAsync(); }
        finally { accessor.HttpContext = outer; }

        var text = Encoding.UTF8.GetString(received.GetBuffer(), 0, (int)received.Length); var max = options.Value.MaxResponseCharacters;
        if (text.Length > max) text = text[..max] + $"\n[The answer was cut off after {max} characters. Ask for less, for example with a filter or a smaller page.]";
        return new(context.Response.StatusCode, text);
    }

    private static JsonElement? Find(IReadOnlyDictionary<string, JsonElement> arguments, string name)
    {
        if (arguments.TryGetValue(name, out var v)) return v.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined ? null : v;
        foreach (var (key, value) in arguments) if (string.Equals(key, name, StringComparison.OrdinalIgnoreCase)) return value.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined ? null : value;
        return null;
    }

    private static string Text(JsonElement e) => e.ValueKind switch { JsonValueKind.String => e.GetString() ?? "", JsonValueKind.True => "true", JsonValueKind.False => "false", _ => e.GetRawText() };
}
