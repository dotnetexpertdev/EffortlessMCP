# EffortlessMCP.AspNetCore: how to use it and how it works

This document has three parts:

1. [Using it in a .NET API project](#part-1-using-it-in-a-net-api-project)
2. [How it works inside](#part-2-how-it-works-inside)
3. [How the package is built](#part-3-how-the-package-is-built)

In one sentence: the package adds an MCP endpoint (`/mcp`) to an ASP.NET Core application, makes a tool out of each API endpoint that you allow, and carries out a tool call by sending a request through the application's own pipeline, inside the same process.

```
AI application
   |  MCP over HTTP (POST /mcp)
   v
+--------------------------- your application ---------------------------+
|  /mcp  ->  list of tools   <- built from ASP.NET Core's endpoint list   |
|        ->  call a tool     -> a request through your own pipeline:      |
|                               routing, sign-in, permissions, validation |
|                               -> your controller or minimal API endpoint|
+------------------------------------------------------------------------+
```

---

## Part 1. Using it in a .NET API project

### What you need

- An ASP.NET Core application on .NET 8, 9 or 10.
- Endpoints that are controllers with `[ApiController]`, or minimal API endpoints (`app.MapGet(...)` and so on).
- Swagger is **not** needed. If the application has it, nothing changes.

### Step 1. Refer to the package

The package is not on NuGet yet. Use one of these:

**A project reference**, while the package still changes:

```xml
<ItemGroup>
  <ProjectReference Include="<path to this repository>\src\EffortlessMCP.AspNetCore\EffortlessMCP.AspNetCore.csproj" />
</ItemGroup>
```

A build on another computer, in Docker or in CI needs the repository at the same path.

**A package from a folder:**

```
dotnet pack src\EffortlessMCP.AspNetCore -c Release -o artifacts\packages
dotnet add package EffortlessMCP.AspNetCore --version 0.1.0 --source <path to this repository>\artifacts\packages
```

The first line is run in this repository, the second in your application.

NuGet keeps a copy of each version it has seen. If you pack again with the same version number, the application keeps the old copy. Raise `<Version>` in `Directory.Build.props` first.

### Step 2. Add two lines to `Program.cs`

```csharp
var builder = WebApplication.CreateBuilder(args);
builder.Services.AddControllers();
builder.Services.AddEffortlessMcp();      // 1: anywhere before builder.Build()

var app = builder.Build();
app.UseAuthentication();
app.UseAuthorization();
app.MapControllers();
app.MapEffortlessMcp();                   // 2: with the other Map... calls

app.Run();
```

No `using` line is needed. Start the application: the MCP endpoint is at `/mcp`.

### Step 3. Choose what becomes a tool

Without settings:

- every endpoint that reads (`GET`) becomes a tool;
- no endpoint that changes data (`POST`, `PUT`, `PATCH`, `DELETE`) becomes a tool.

For a small API that may be all you need. For a large API, name what you want in `appsettings.json`:

```json
"EffortlessMcp": {
  "Include": [ "GET /api/v1/orders*", "GET /api/v1/customers/*", "POST /api/v1/orders" ],
  "Exclude": [ "/api/v1/orders/export*" ]
}
```

| Setting | Normal value | Meaning |
|---|---|---|
| `Include` | empty | If not empty, only these endpoints become tools |
| `Exclude` | empty | These never become tools. It wins over `Include` |
| `AllowChanges` | `false` | `true`: endpoints that change data become tools as well |
| `Path` | `/mcp` | Where the MCP endpoint is served |
| `ServerName` | name of the application | The name that AI applications see |
| `ForwardHeaders` | `Authorization`, `Cookie` | Headers of the AI application's request that are passed on to your endpoints. Entries are added to these two |
| `MaxResponseCharacters` | `100000` | A longer answer of an endpoint is cut off, with a note |

**How an entry in `Include` or `Exclude` is written.** `*` stands for any text, and capital letters do not matter.

| Entry | Matches |
|---|---|
| `ListOrders` | the tool with that name |
| `/api/v1/orders/*` | every endpoint under that path, by any method that is allowed |
| `GET /api/v1/orders*` | only the reading endpoints there |
| `POST /api/v1/orders` | that one endpoint |

**Endpoints that change data.** With `AllowChanges: false`, such an endpoint becomes a tool only if an entry in `Include` names it exactly: its tool name without `*`, or an entry that starts with its method, such as `POST /api/v1/orders`. An entry such as `/api/v1/orders/*` does not switch on changes by accident.

The same settings can be given in code, and both are applied:

```csharp
builder.Services.AddEffortlessMcp(o => { o.AllowChanges = true; o.Exclude.Add("/api/internal/*"); });
```

**Hiding an endpoint in the code.** An endpoint that ASP.NET Core leaves out of its API description never becomes a tool: `[ApiExplorerSettings(IgnoreApi = true)]` on a controller or action, or `.ExcludeFromDescription()` on a minimal API endpoint. Swagger leaves out the same endpoints.

**Keep the list short.** An AI chooses badly among hundreds of tools, and the list costs it attention on every question. Twenty good tools are better than two hundred.

### Step 4. Give the tools good names and descriptions

An AI decides which tool to use by its name and description, so these texts matter more than anything else.

| | Minimal API | Controller |
|---|---|---|
| Name | `.WithName("ListOrders")` | controller and action: `Orders_List` |
| Summary | `.WithSummary("Lists the orders.")` | `[EndpointSummary("Lists the orders.")]` |
| Details | `.WithDescription("With 'status', only ...")` | `[EndpointDescription("With 'status', only ...")]` |

An endpoint without a name is called after its method and path, for example `get_api_orders_id`. An endpoint without a summary has only `GET /api/orders/{id}` as its description, which is rarely enough.

XML comments (`/// <summary>`) are not read yet.

### Step 5. Sign-in

There are two separate questions.

**Who may call your endpoints through a tool?** Whoever may call them directly. The `Authorization` and `Cookie` headers that the AI application sends to `/mcp` are copied onto the request to your endpoint, and that request goes through `UseAuthentication()` and `UseAuthorization()` like any other. An endpoint with `[Authorize]` answers 401 without a valid token, and the AI is told so. If your API takes its key in another header, add it:

```json
"EffortlessMcp": { "ForwardHeaders": [ "X-Api-Key" ] }
```

**Who may reach `/mcp` at all?** Everybody, unless you say otherwise. Without a sign-in a caller can read the list of tools, with names and descriptions, but can call only what is open to everybody. To close the endpoint itself:

```csharp
app.MapEffortlessMcp().RequireAuthorization();
```

Limits for now: the list of tools is the same for every caller, also for one whose role may not use some of them (the call is still refused). And there is no OAuth sign-in flow, which ChatGPT and Microsoft 365 Copilot need; Claude Code, Cursor, VS Code and Claude custom connectors can send a fixed header.

### Step 6. Connect an AI application

**Claude Code:**

```
claude mcp add --transport http my-api http://localhost:5000/mcp
claude mcp add --transport http my-api http://localhost:5000/mcp --header "Authorization: Bearer <token>"
claude mcp list
```

**Cursor** (`.cursor/mcp.json`):

```json
{ "mcpServers": { "my-api": { "url": "http://localhost:5000/mcp", "headers": { "Authorization": "Bearer <token>" } } } }
```

**VS Code** (`.vscode/mcp.json`):

```json
{ "servers": { "my-api": { "type": "http", "url": "http://localhost:5000/mcp", "headers": { "Authorization": "Bearer <token>" } } } }
```

A token that ends after a few minutes ends the connection with it. The package does not renew tokens. Use a token that lasts, or an API key.

### Step 7. Check it without an AI

One request shows the tools:

```
curl -s -X POST http://localhost:5000/mcp -H "Content-Type: application/json" -H "Accept: application/json, text/event-stream" -d "{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"tools/list\",\"params\":{}}"
```

The answer is one line that starts with `data:` and holds the list. On the first request to `/mcp`, the application also writes to its log:

```
EffortlessMCP offers 5 of 7 API endpoints as tools.
```

### When something does not work

| What you see | Reason and what to do |
|---|---|
| The log says `0 of N` tools | `Include` matches nothing. Compare it with the real paths, which the application's Swagger page or route attributes show |
| An endpoint is missing | It changes data and `AllowChanges` is off, or it is in `Exclude`, or it is hidden from the API description, or it takes a form or a file (the log has a warning for that) |
| "Unknown tool." | The tool is not in the list. The same answer is given for a name that never existed |
| "The API answered with status 401." | The AI application sent no token, or one that has ended. Add the header when you connect it |
| "The API answered with status 400." with a list of fields | Your endpoint's own validation refused the values. The AI reads this text and usually corrects itself |
| "The value 'id' is needed." | A value for the path is missing. The endpoint was not called |
| New settings have no effect | The list of tools is built once. Restart the application |
| "could not find the application's request pipeline" | `AddEffortlessMcp()` was called after `builder.Build()`, or the application is not started in the usual way |

---

## Part 2. How it works inside

The package is four source files in `src/EffortlessMCP.AspNetCore`:

| File | What it holds |
|---|---|
| `EffortlessMcpExtensions.cs` | `AddEffortlessMcp()` and `MapEffortlessMcp()`, and the two MCP handlers: list the tools, call a tool |
| `EffortlessMcpOptions.cs` | The settings |
| `ToolCatalogue.cs` | Turns the application's endpoints into tools |
| `ApiInvoker.cs` | Carries out one tool call inside the process |

The MCP protocol itself (JSON-RPC messages, the HTTP transport, versions of the protocol) is the work of Microsoft's official package, `ModelContextProtocol.AspNetCore`. EffortlessMCP gives it two functions and nothing else.

### What happens at start-up

`AddEffortlessMcp()` registers:

1. **The settings**, read from the configuration section `EffortlessMcp`, then changed by the function you pass, if any.
2. **ASP.NET Core's API description** (`AddEndpointsApiExplorer()`), which is what makes minimal API endpoints appear in the endpoint list. Controllers are in it already.
3. **A start-up filter**, `PipelineFilter`. It is explained under [Calling an endpoint](#calling-an-endpoint-inside-the-process).
4. **`ToolCatalogue` and `ApiInvoker`**, one of each for the application.
5. **The MCP server** of the official SDK, without sessions, with the handler for `tools/list` and the handler for `tools/call`. The name and version of the server are those of the application.

`MapEffortlessMcp()` maps the SDK's endpoint at the path from the settings. It returns the endpoint builder, which is why `.RequireAuthorization()` can follow.

Nothing is read from the endpoint list at start-up. The tools are built on the first request to `/mcp`, when every endpoint has been mapped, and kept for as long as the application runs.

### Where the tools come from

ASP.NET Core keeps a description of every API endpoint: its method, its route, its parameters with their types and where each comes from, and its metadata. The service is `IApiDescriptionGroupCollectionProvider`. Swashbuckle and Microsoft's OpenAPI package read the same service and write an OpenAPI document from it. `ToolCatalogue` reads it directly, so there is no document in between.

For each description, in `ToolCatalogue.Build`:

1. **Is it usable?** It needs a method out of GET, POST, PUT, PATCH and DELETE, and a route. The MCP endpoint itself is left out.
2. **Clean the route.** `/api/orders/{id:int}` becomes `/api/orders/{id}`.
3. **Name it** (`NameOf`): the endpoint's own name, or `Controller_Action`, or method and path in small letters. Everything that is not a letter or digit becomes `_`, the name is cut at 60 characters, and a second endpoint with the same name gets `_2`.
4. **Is it selected?** (`Selected`): the rules of Part 1, step 3.
5. **Describe it** (`Describe`): see below. An endpoint that takes a form or a file is left out here, with a warning in the log.

### The inputs of a tool

Every tool takes one JSON object. `Describe` builds its JSON Schema from the parameters of the endpoint:

| Where ASP.NET Core says the parameter comes from | What the tool gets |
|---|---|
| The path | A required input with the parameter's name |
| The query string | An input with the parameter's name, required if the endpoint requires it |
| A header | The same |
| The body | One input named `body` (`requestBody` if `body` is taken), with the whole form of the body's type |
| A service, the request itself, the user | Nothing. The AI never sees these |
| A form or a file | The endpoint is left out |

A name in the route that the endpoint does not declare becomes a required text input, because the address cannot be built without it.

**The form of each value** comes from .NET's own schema exporter (`JsonSchemaExporter`), with the JSON settings of the application. Controllers and minimal API endpoints have separate JSON settings in ASP.NET Core, and each tool uses the settings of its kind. So if the application writes field names in camel case, or enums as text, the tool asks for exactly that. One setting is changed: the tool asks for a plain number, although the application would also read a number that was sent as text. A type that the exporter cannot describe may hold anything.

**The description** is the summary, then the details, then a line with the method and route. **The marks for the AI application** say whether the tool only reads (GET), whether it destroys (DELETE), and whether repeating it has no further effect (GET, PUT, DELETE). AI applications use them to decide when to ask the person first.

### Calling an endpoint inside the process

This is the central idea. A tool call must not run the endpoint's code directly: that would step around sign-in, permissions, validation, limits and every other middleware. It should also not go out over the network to the application's own address. Instead, the request is sent through the application's pipeline, inside the process.

**Getting hold of the pipeline.** ASP.NET Core builds the pipeline as a chain of functions, each of which gets the next as `next`. `PipelineFilter` is a start-up filter, so it runs before the application's own `Use...` calls. It adds one middleware at the very front that does nothing but remember its `next`, and that `next` is the whole pipeline of the application. It is kept in `AppPipeline`. The middleware returns `next` itself, so ordinary requests do not pass through any extra code.

**One call**, in `ApiInvoker.InvokeAsync`:

1. **Build the address.** Each `{name}` in the route is replaced by the value, escaped for a URL. If a required value is missing, the call ends here with "The value 'id' is needed.", and the endpoint is not called.
2. **Build the query string and headers** from the inputs. A list becomes the same key several times: `?tag=a&tag=b`.
3. **Build the body.** The input `body` is sent as it is, as JSON.
4. **Make a request object** (`DefaultHttpContext`) with its own service scope, so that scoped services such as a database context are new for this call, as for any request. The scheme, host and connection details are those of the AI application's request. The headers named in `ForwardHeaders` are copied from it.
5. **Run the pipeline** with this request. The answer is written to memory.
6. **Read the answer.** The status code and the text of the body are returned. A text longer than `MaxResponseCharacters` is cut off, with a note that tells the AI to ask for less.

While the pipeline runs, `IHttpContextAccessor` points at the new request, so that code that asks for "the current request" gets the API request and not the MCP request around it. Afterwards it points back.

**What the AI gets** (the handler in `EffortlessMcpExtensions.cs`):

| The endpoint answered | The tool result |
|---|---|
| 2xx with a body | The body |
| 2xx without a body | "Completed. The API returned no content (status 204)." |
| Anything else | Marked as an error: "The API answered with status 404." and the body, which usually says why |
| The tool is not in the list | A protocol error: "Unknown tool." |

### What follows from this design

- **The application's own rules apply.** Whatever `[Authorize]`, a policy, a filter or FluentValidation does for a request from outside, it does for a tool call.
- **Nothing is stored.** No database, no file, no session. Every MCP request stands alone, so the application can run on several servers behind a load balancer.
- **No secret is kept.** The caller's own token travels with the call. There is no vault and no shared account.
- **Middleware that the hosting adds in front of the application's own** runs for the request to `/mcp`, but not a second time for the request inside.
- **Only the status and the body come back.** Headers and cookies that an endpoint sets on its answer are dropped.
- **The list of tools is fixed after the first request.** It does not follow endpoints that are added while the application runs, and it is the same for every caller.

---

## Part 3. How the package is built

### The repository

| Path | What it is |
|---|---|
| `src/EffortlessMCP.AspNetCore` | The package |
| `samples/SampleApi` | A small API with minimal API endpoints, one controller and one endpoint that needs a sign-in |
| `Directory.Build.props` | Settings for every project: warnings are errors, analysers on, version number |
| `Directory.Packages.props` | The version of every package, in one place |

### Three frameworks, two versions of the MCP SDK

The package is built for .NET 8, 9 and 10 (`TargetFrameworks` in the project file). Version 2 of the official MCP SDK needs .NET 10. Version 1 is still maintained and serves .NET 8 and 9. So `Directory.Packages.props` chooses by framework:

| Framework | `ModelContextProtocol.AspNetCore` |
|---|---|
| .NET 10 | 2.5.0 |
| .NET 8 and 9 | 1.4.2 |

The two versions differ in one place that the package uses: how sessions are switched off. That line in `EffortlessMcpExtensions.cs` is written twice, inside `#if NET10_0_OR_GREATER`.

On .NET 8 and 9, version 1 of the SDK asks for `System.Text.Json` 10.0.6, which has known vulnerabilities. The package asks for 10.0.16 instead, and an application that uses the package gets that version.

### Build, pack and try

```
dotnet build EffortlessMCP.slnx
dotnet pack src\EffortlessMCP.AspNetCore -o artifacts\packages
dotnet run --project samples\SampleApi --framework net9.0 --urls http://127.0.0.1:5088
```

The sample is built for all three frameworks, so that each can be tried. To allow changes in the sample without editing a file, set the environment variable `EffortlessMcp__AllowChanges=true` before starting it.

### What has been tested, and what has not

Tested, on .NET 8, 9 and 10, with MCP requests sent to the sample by a script:

- the list of tools, from minimal API endpoints and from a controller;
- reading, with values in the path and in the query string;
- an endpoint's own error (404) and a missing value;
- an endpoint that needs a sign-in, without and with a token;
- adding and deleting, allowed and not allowed.

The package also builds inside a real API with about 470 endpoints on .NET 9.

Not tested yet: a call from a real AI application, a running application of that size, header parameters, lists in the query string, and endpoints with unusual parameter types. There are no automated tests.

### Not built yet

- Endpoints that take a form or a file.
- XML comments as descriptions.
- A list of tools that depends on the caller.
- OAuth sign-in, for ChatGPT and Microsoft 365 Copilot.
- Renewing a token that ends.
- A page to see and tick the tools.
- Approval by a person, hiding personal data, and a record of calls.
- A search over the tools, for an API that needs more of them than an AI handles well.
