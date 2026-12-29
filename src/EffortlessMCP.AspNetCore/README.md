# EffortlessMCP.AspNetCore

Adds an MCP endpoint to an ASP.NET Core application, so that Claude Code, Cursor, VS Code and other AI applications can use its API. The tools are the application's own endpoints. They are found the way Swagger finds them, so no OpenAPI document, no separate server and no database are needed.

**Status:** a first version. It works with .NET 8, 9 and 10.

## Add it

```csharp
builder.Services.AddEffortlessMcp();   // before builder.Build()

app.MapEffortlessMcp();                // after the other Map... calls
```

The endpoint is `/mcp`. Each tool call runs through the application's own pipeline, so its sign-in, permissions and validation apply. The `Authorization` and `Cookie` headers of the AI application are passed on to the endpoint.

To allow only signed-in callers to reach the endpoint at all: `app.MapEffortlessMcp().RequireAuthorization();`

## What becomes a tool

Without settings: every endpoint that reads (GET), and none that changes data.

```json
"EffortlessMcp": {
  "AllowChanges": false,
  "Include": [ "GET /api/orders/*", "ListProducts", "POST /api/orders" ],
  "Exclude": [ "/api/internal/*" ]
}
```

| Setting | Meaning |
|---|---|
| `AllowChanges` | `true`: POST, PUT, PATCH and DELETE endpoints become tools as well |
| `Include` | If given, only these. A tool name, a path, or a method and a path; `*` stands for anything. An endpoint that changes data can be allowed alone by its exact tool name or with its method, as in `POST /api/orders` |
| `Exclude` | Never these |
| `Path` | Where the endpoint is served, normally `/mcp` |
| `ServerName` | The name that AI applications see, normally the name of the application |
| `ForwardHeaders` | Headers that are passed on, besides `Authorization` and `Cookie` |
| `MaxResponseCharacters` | A longer answer is cut off, normally after 100,000 characters |

The same settings can be given in code: `AddEffortlessMcp(o => o.AllowChanges = true)`.

## Names and descriptions

A tool is named after the endpoint's name (`.WithName("ListOrders")`), or its controller and action (`Orders_List`), or its method and path. Its description comes from `.WithSummary(...)` and `.WithDescription(...)`, or `[EndpointSummary]` and `[EndpointDescription]` on a controller action. An AI chooses tools by these texts, so write them.

## Connect Claude Code

```
claude mcp add --transport http my-api http://localhost:5000/mcp
```

With a sign-in: add `--header "Authorization: Bearer <token>"`.

## Not yet

Endpoints that take a form or a file, XML comments as descriptions, OAuth sign-in for ChatGPT and Microsoft 365 Copilot, a page to tick tools, approval, and an audit record.
