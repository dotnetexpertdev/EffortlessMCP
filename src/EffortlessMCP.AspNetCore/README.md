# EffortlessMCP.AspNetCore

Adds an MCP endpoint to an ASP.NET Core application, so that Claude Code, Cursor, VS Code and other AI applications can use its API. The tools are the application's own endpoints. They are found the way Swagger finds them, so no OpenAPI document, no separate server and no database are needed.

**Status:** a first version. It works with .NET 8, 9 and 10.

## 1. Add two lines

```csharp
builder.Services.AddEffortlessMcp();   // before builder.Build()

app.MapEffortlessMcp();                // after the other Map... calls
```

Start the application on your computer. Its log shows the next step: `Choose the MCP tools at http://localhost:5000/mcp/tools`

## 2. Tick the tools

Open that page in the browser. Tick the endpoints that an AI may use, and press Save. The choice is written to `mcp-tools.json`, next to `appsettings.json`:

```json
{
  "GET /api/orders": true,
  "POST /api/orders": true,
  "DELETE /api/orders/{id}": false
}
```

Keep this file with your project. It is deployed with the application.

## 3. Connect an AI application

The page shows the command for Claude Code:

```
claude mcp add --transport http my-api http://localhost:5000/mcp
```

With a sign-in: add `--header "Authorization: Bearer <token>"`.

## What is safe by itself

- **Nothing is offered unless you chose it.** On a server, only endpoints that are `true` in `mcp-tools.json` are tools. Without the file there are none. Only on your own computer, and only until you save, every endpoint that reads (GET) is a tool, so that you can try it at once.
- **The AI acts as the caller.** Each call runs through the application's own pipeline, so its sign-in, permissions and validation apply. The `Authorization` and `Cookie` headers of the AI application are passed on, and an AI cannot set them itself.
- **Nobody else can use the page.** It exists only in the Development environment and answers only a browser on the same computer.

The MCP endpoint itself is open. To allow only signed-in callers to reach it: `app.MapEffortlessMcp().RequireAuthorization();`

## Names and descriptions

A tool is named after the endpoint's name (`.WithName("ListOrders")`), or its controller and action (`Orders_List`), or its method and path. Its description comes from `.WithSummary(...)` and `.WithDescription(...)`, or `[EndpointSummary]` and `[EndpointDescription]` on a controller action. An AI chooses tools by these texts, so write them.

## Choosing in the code instead

`[McpTool]` on a controller or action, or `.AsMcpTool()` on a minimal API endpoint, makes it a tool. `[McpIgnore]` or `.ExcludeFromMcp()` keeps it out. The marks need `using EffortlessMCP.AspNetCore;`.

## Settings

None are needed. In `appsettings.json` under `"EffortlessMcp"`:

| Setting | Meaning |
|---|---|
| `Exclude` | Endpoints that can never be tools, whatever is ticked: `"Exclude": [ "/api/internal/*" ]` |
| `Path` | Where the endpoint is served, normally `/mcp` |
| `ServerName` | The name that AI applications see, normally the name of the application |
| `ForwardHeaders` | Sign-in headers that are passed on, besides `Authorization` and `Cookie` |
| `MaxResponseCharacters` | A longer answer is cut off, normally after 100,000 characters |
| `ToolsPage` | `false`: no page for choosing the tools |
| `ToolsFile` | The name of the file that holds the choice, normally `mcp-tools.json` |

## Documentation

The full guide, with what MCP is and how the package works inside: https://github.com/dotnetexpertdev/EffortlessMCP/blob/main/docs/How-It-Works.md

Source code and questions: https://github.com/dotnetexpertdev/EffortlessMCP

## Not yet

Endpoints that take a form or a file, XML comments as descriptions, OAuth sign-in for ChatGPT and Microsoft 365 Copilot, approval by a person, and a record of calls.
