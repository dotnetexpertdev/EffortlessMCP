# EffortlessMCP.AspNetCore: guide

The package adds an MCP endpoint (`/mcp`) to an ASP.NET Core application. Each API endpoint that you allow becomes a tool, and a tool call runs through the application's own pipeline, inside the same process.

- [Use it](#use-it)
- [How it works](#how-it-works)
- [Limits](#limits)

## Use it

You need an ASP.NET Core application on .NET 8, 9 or 10, with controllers or minimal API endpoints. Swagger is not needed.

### 1. Add the package

```
dotnet add package EffortlessMCP.AspNetCore
```

Until the package is on NuGet, make it from this repository and name the folder as the source:

```
dotnet pack src\EffortlessMCP.AspNetCore -c Release -o artifacts\packages
dotnet add package EffortlessMCP.AspNetCore --source <this repository>\artifacts\packages
```

### 2. Add two lines

```csharp
var builder = WebApplication.CreateBuilder(args);
builder.Services.AddControllers();
builder.Services.AddEffortlessMcp();      // anywhere before builder.Build()

var app = builder.Build();
app.UseAuthentication();
app.UseAuthorization();
app.MapControllers();
app.MapEffortlessMcp();                   // with the other Map... calls

app.Run();
```

The MCP endpoint is now at `/mcp`.

### 3. Choose what becomes a tool

Without settings, every endpoint that reads (`GET`) becomes a tool, and none that changes data. For a large API, name what you want in `appsettings.json`:

```json
"EffortlessMcp": {
  "Include": [ "GET /api/orders*", "POST /api/orders" ],
  "Exclude": [ "/api/orders/export*" ]
}
```

| Setting | Normal value | Meaning |
|---|---|---|
| `Include` | empty | If not empty, only these endpoints become tools |
| `Exclude` | empty | These never become tools |
| `AllowChanges` | `false` | `true`: endpoints that change data (POST, PUT, PATCH, DELETE) become tools as well |
| `Path` | `/mcp` | Where the MCP endpoint is served |
| `ServerName` | name of the application | The name that AI applications see |
| `ForwardHeaders` | `Authorization`, `Cookie` | Headers that are passed on to your endpoints. Entries are added to these two |
| `MaxResponseCharacters` | `100000` | A longer answer is cut off, with a note |

An entry in `Include` or `Exclude` is a tool name, a path, or a method and a path. `*` stands for any text.

| Entry | Matches |
|---|---|
| `ListOrders` | the tool with that name |
| `/api/orders/*` | every endpoint under that path |
| `GET /api/orders*` | only the reading endpoints there |
| `POST /api/orders` | that one endpoint |

While `AllowChanges` is `false`, an endpoint that changes data becomes a tool only if an entry names it exactly: its tool name, or its method and path, as in `POST /api/orders`. A path with `*` does not switch on changes by accident.

The same settings can be given in code: `AddEffortlessMcp(o => o.AllowChanges = true)`.

An endpoint that is hidden from the API description never becomes a tool: `[ApiExplorerSettings(IgnoreApi = true)]`, or `.ExcludeFromDescription()`.

Keep the list short. An AI chooses badly among hundreds of tools.

### 4. Name and describe the tools

An AI chooses a tool by its name and description, so write them.

| | Minimal API | Controller |
|---|---|---|
| Name | `.WithName("ListOrders")` | controller and action: `Orders_List` |
| Summary | `.WithSummary("Lists the orders.")` | `[EndpointSummary("Lists the orders.")]` |
| Details | `.WithDescription("With 'status', only ...")` | `[EndpointDescription("With 'status', only ...")]` |

Without a name, a tool is called after its method and path, for example `get_api_orders_id`.

### 5. Sign-in

**Your endpoints keep their own sign-in.** The `Authorization` and `Cookie` headers that the AI application sends are passed on, and the call goes through `UseAuthentication()` and `UseAuthorization()` like any request. An endpoint with `[Authorize]` answers 401 without a valid token. If your API takes its key in another header, add it to `ForwardHeaders`.

**The MCP endpoint itself is open** unless you close it. Without a sign-in a caller can read the list of tools, but can call only what is open to everybody. To close it:

```csharp
app.MapEffortlessMcp().RequireAuthorization();
```

### 6. Connect an AI application

Claude Code:

```
claude mcp add --transport http my-api http://localhost:5000/mcp --header "Authorization: Bearer <token>"
```

Cursor (`.cursor/mcp.json`):

```json
{ "mcpServers": { "my-api": { "url": "http://localhost:5000/mcp", "headers": { "Authorization": "Bearer <token>" } } } }
```

VS Code (`.vscode/mcp.json`):

```json
{ "servers": { "my-api": { "type": "http", "url": "http://localhost:5000/mcp", "headers": { "Authorization": "Bearer <token>" } } } }
```

Leave out the header if your API needs no sign-in.

### 7. Check it

One request shows the tools:

```
curl -s -X POST http://localhost:5000/mcp -H "Content-Type: application/json" -H "Accept: application/json, text/event-stream" -d "{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"tools/list\",\"params\":{}}"
```

On the first request, the application writes to its log: `EffortlessMCP offers 5 of 7 API endpoints as tools.`

### When something does not work

| What you see | What to do |
|---|---|
| The log says `0 of N` tools | `Include` matches nothing. Compare it with the real paths |
| An endpoint is missing | It changes data and is not allowed, or it is in `Exclude`, or it is hidden from the API description, or it takes a form or a file |
| "Unknown tool." | The tool is not in the list |
| "The API answered with status 401." | The AI application sent no token, or one that has ended |
| "The API answered with status 400." | Your endpoint's validation refused the values. The AI reads the text and usually corrects itself |
| New settings have no effect | Restart the application. The list of tools is built once |

## How it works

```
AI application
   |  POST /mcp
   v
+--------------------------- your application ---------------------------+
|  list the tools  <- built from ASP.NET Core's own list of endpoints     |
|  call a tool     -> a request through your pipeline: routing, sign-in,  |
|                     permissions, validation -> your endpoint            |
+------------------------------------------------------------------------+
```

**The tools.** ASP.NET Core keeps a description of every API endpoint: method, route, parameters and their types. Swagger reads it to write its document. EffortlessMCP reads the same description directly, on the first request to `/mcp`, and makes one tool for each endpoint that the settings allow.

**The inputs of a tool.** Every tool takes one JSON object. Values for the path, the query string and headers are inputs with the parameter's name. The request body is one input named `body`. Services and other things that the application fills in itself are left out. The form of each value follows the JSON settings of the application, so field names and enums look as they do in the API.

**A call.** The tool call becomes an HTTP request (address, query string, headers, body) and is sent through the application's own pipeline without leaving the process. So routing, sign-in, permissions, validation, filters and limits apply exactly as for a request from outside. The status and the body of the answer go back to the AI: the body for a success, and "The API answered with status 404." with the body for a failure.

**Nothing is stored.** There is no database, no session and no stored secret. Every request stands alone, so the application can run on several servers.

The MCP protocol itself is handled by Microsoft's official package, `ModelContextProtocol.AspNetCore`: version 2 on .NET 10, version 1 on .NET 8 and 9.

## Limits

- Endpoints that take a form or a file do not become tools.
- XML comments are not read as descriptions.
- The list of tools is the same for every caller. A call that the caller may not make is still refused.
- There is no OAuth sign-in flow, which ChatGPT and Microsoft 365 Copilot need. Claude Code, Cursor and VS Code send a fixed header.
- A token that ends is not renewed.
- Only the status and the body of an answer reach the AI, not its headers.
