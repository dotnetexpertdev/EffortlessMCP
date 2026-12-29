using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace EffortlessMCP.AspNetCore;

/// <summary>
/// Calls an API endpoint of this application without leaving the process. The request goes through the application's whole pipeline,
/// so its sign-in, permissions, validation and limits apply exactly as for a request from outside.
/// </summary>
internal sealed class ApiInvoker(
    AppPipeline pipeline,
    IServiceScopeFactory scopes,
    IOptions<EffortlessMcpOptions> options,
    IHttpContextAccessor currentRequest)
{
    /// <param name="tool">The tool that the AI called.</param>
    /// <param name="arguments">The inputs that the AI gave.</param>
    /// <param name="caller">The request of the AI application. Its sign-in headers are passed on.</param>
    public async Task<ApiAnswer> InvokeAsync(ApiTool tool, IReadOnlyDictionary<string, JsonElement> arguments, HttpContext caller, CancellationToken cancellation)
    {
        var application = pipeline.Run
            ?? throw new InvalidOperationException("EffortlessMCP could not find the application's request pipeline. Call AddEffortlessMcp() before the application is built.");

        // 1. The address: /api/orders/{id} becomes /api/orders/7.
        var path = RouteTemplate.Fill(tool.Route, name => TextOf(arguments, name), out var missing);
        if (missing is not null)
        {
            return new ApiAnswer(StatusCodes.Status400BadRequest, $"The value '{missing}' is needed.");
        }

        // 2. A new request, with its own services, as every request of the application has.
        await using var scope = scopes.CreateAsyncScope();
        var context = new DefaultHttpContext
        {
            RequestServices = scope.ServiceProvider,
            RequestAborted = cancellation,
        };

        var request = context.Request;
        request.Method = tool.Method;
        request.Path = path;
        request.QueryString = QueryOf(tool, arguments);
        request.Headers.Accept = "application/json";

        // 3. The request looks as if it came from the caller: same host, same address, same sign-in.
        CopyAddress(caller, context);
        CopySignIn(caller, request);
        AddHeaderInputs(tool, arguments, request);

        // 4. The body, and a place for the answer.
        using var body = new MemoryStream(BodyOf(tool, arguments));
        AddBody(context, body);
        using var answer = new MemoryStream();
        context.Response.Body = answer;

        // 5. Run the request through the application.
        await RunAsync(application, context);

        // 6. The status and the text of the answer.
        var text = Encoding.UTF8.GetString(answer.GetBuffer(), 0, (int)answer.Length);
        return new ApiAnswer(context.Response.StatusCode, Shorten(text));
    }

    /// <summary>The inputs that go in the query string: ?search=key. A list becomes the same name several times: ?tag=a&amp;tag=b.</summary>
    private static QueryString QueryOf(ApiTool tool, IReadOnlyDictionary<string, JsonElement> arguments)
    {
        var query = QueryString.Empty;
        foreach (var parameter in tool.Parameters.Where(p => p.Place == ParameterPlace.Query))
        {
            var value = ValueOf(arguments, parameter.Name);
            if (value is null)
            {
                continue;
            }

            if (value.Value.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in value.Value.EnumerateArray())
                {
                    query = query.Add(parameter.Name, TextOf(item));
                }
            }
            else
            {
                query = query.Add(parameter.Name, TextOf(value.Value));
            }
        }

        return query;
    }

    /// <summary>The inputs that go in headers. A sign-in header is never among them: ToolDescriber leaves those out.</summary>
    private static void AddHeaderInputs(ApiTool tool, IReadOnlyDictionary<string, JsonElement> arguments, HttpRequest request)
    {
        foreach (var parameter in tool.Parameters.Where(p => p.Place == ParameterPlace.Header))
        {
            var value = TextOf(arguments, parameter.Name);
            if (value is not null)
            {
                request.Headers[parameter.Name] = value;
            }
        }
    }

    /// <summary>The input "body", as the JSON that the AI wrote. The application reads and checks it by its own rules.</summary>
    private static byte[] BodyOf(ApiTool tool, IReadOnlyDictionary<string, JsonElement> arguments)
    {
        if (tool.BodyKey is null)
        {
            return [];
        }

        var value = ValueOf(arguments, tool.BodyKey);
        return value is null ? [] : Encoding.UTF8.GetBytes(value.Value.GetRawText());
    }

    private static void AddBody(DefaultHttpContext context, MemoryStream body)
    {
        var hasBody = body.Length > 0;
        context.Request.Body = body;

        // With a real request, the web server says whether a body follows, and minimal API endpoints ask for that before they read one.
        context.Features.Set<IHttpRequestBodyDetectionFeature>(new BodyDetection(hasBody));

        if (hasBody)
        {
            context.Request.ContentType = "application/json";
            context.Request.ContentLength = body.Length;
        }
    }

    /// <summary>The scheme and host make the links right that the application writes into its answers. The addresses serve limits and logs that go by IP address.</summary>
    private static void CopyAddress(HttpContext caller, DefaultHttpContext context)
    {
        context.Request.Scheme = caller.Request.Scheme;
        context.Request.Host = caller.Request.Host;
        context.Request.PathBase = caller.Request.PathBase;
        context.Request.Protocol = caller.Request.Protocol;

        context.Connection.RemoteIpAddress = caller.Connection.RemoteIpAddress;
        context.Connection.RemotePort = caller.Connection.RemotePort;
        context.Connection.LocalIpAddress = caller.Connection.LocalIpAddress;
        context.Connection.LocalPort = caller.Connection.LocalPort;
    }

    /// <summary>
    /// Passes on the caller's sign-in: the Authorization and Cookie headers. The application's own authentication reads them,
    /// so the AI can do only what the caller may do.
    /// </summary>
    private void CopySignIn(HttpContext caller, HttpRequest request)
    {
        foreach (var header in options.Value.ForwardHeaders)
        {
            if (caller.Request.Headers.TryGetValue(header, out var value))
            {
                request.Headers[header] = value;
            }
        }
    }

    private async Task RunAsync(RequestDelegate application, DefaultHttpContext context)
    {
        // Code that asks for "the current request" must get the API request, not the MCP request around it.
        var mcpRequest = currentRequest.HttpContext;
        currentRequest.HttpContext = context;
        try
        {
            await application(context);
            await context.Response.CompleteAsync();
        }
        finally
        {
            currentRequest.HttpContext = mcpRequest;
        }
    }

    /// <summary>An AI can hold a limited amount of text, so a very long answer is cut, with a note that says what to do.</summary>
    private string Shorten(string text)
    {
        var longest = options.Value.MaxResponseCharacters;
        if (text.Length <= longest)
        {
            return text;
        }

        return text[..longest] + $"\n[The answer was cut off after {longest} characters. Ask for less, for example with a filter or a smaller page.]";
    }

    /// <summary>The input with this name, or null when the AI did not give it. An AI may write "Id" for "id".</summary>
    private static JsonElement? ValueOf(IReadOnlyDictionary<string, JsonElement> arguments, string name)
    {
        if (!arguments.TryGetValue(name, out var value))
        {
            var otherCase = arguments.Keys.FirstOrDefault(key => string.Equals(key, name, StringComparison.OrdinalIgnoreCase));
            if (otherCase is null)
            {
                return null;
            }

            value = arguments[otherCase];
        }

        var isEmpty = value.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined;
        return isEmpty ? null : value;
    }

    /// <summary>The input with this name as text, or null when the AI did not give it.</summary>
    private static string? TextOf(IReadOnlyDictionary<string, JsonElement> arguments, string name)
    {
        var value = ValueOf(arguments, name);
        return value is null ? null : TextOf(value.Value);
    }

    /// <summary>A JSON value as text for an address or a header: "abc" becomes abc, and 1 stays 1.</summary>
    private static string TextOf(JsonElement value)
    {
        return value.ValueKind switch
        {
            JsonValueKind.String => value.GetString() ?? "",
            JsonValueKind.True => "true",
            JsonValueKind.False => "false",
            _ => value.GetRawText(),
        };
    }

    private sealed class BodyDetection(bool hasBody) : IHttpRequestBodyDetectionFeature
    {
        public bool CanHaveBody => hasBody;
    }
}
