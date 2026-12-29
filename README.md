# EffortlessMCP

Adds an MCP endpoint to an ASP.NET Core application, so that Claude Code, Cursor, VS Code and other AI applications can use its API. You add two lines. The tools are the application's own endpoints, found the way Swagger finds them, and the endpoint runs inside the application: no separate server, no database, no OpenAPI document.

```
AI application  ->  /mcp inside your application  ->  your own endpoints, with your own sign-in and validation
```

**Status:** an early version (0.1), for .NET 8, 9 and 10. It is free and open source under the [Apache License 2.0](LICENSE).

## Add it to your application

```csharp
builder.Services.AddEffortlessMcp();   // before builder.Build()

app.MapEffortlessMcp();                // after the other Map... calls
```

Start the application on your computer and open `/mcp/tools` in the browser. Tick the endpoints that an AI may use, and save. Your choice is kept in `mcp-tools.json`, which is deployed with the application.

The short guide is on the [package's page](src/EffortlessMCP.AspNetCore/README.md). The full guide, with how it works inside, is [here](docs/How-It-Works.md).

The package is not on NuGet yet. Until then, refer to the project: `<ProjectReference Include="...\src\EffortlessMCP.AspNetCore\EffortlessMCP.AspNetCore.csproj" />`, or make the package yourself with `dotnet pack src\EffortlessMCP.AspNetCore -o artifacts\packages`.

## Try it with the sample

You need the [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0) (10.0.401 or later).

```
git clone https://github.com/dotnetexpertdev/EffortlessMCP.git
cd EffortlessMCP
dotnet run --project samples\SampleApi --framework net10.0 --urls http://127.0.0.1:5088
```

In another terminal:

```
claude mcp add --transport http sample-api http://127.0.0.1:5088/mcp
claude
```

Ask "Use sample-api to list the products." In VS Code, F5 starts the sample under the debugger.

## Good to know

- **Nothing is offered unless you chose it.** On a server, only the endpoints that you ticked are tools. Only on your own computer, and only until you save, every endpoint that reads (GET) is a tool, so that you can try it at once.
- **The AI acts as the caller.** The `Authorization` and `Cookie` headers of the AI application are passed on to your endpoints, so your own sign-in and permissions decide what it may do.
- **Nobody else can use the page.** It exists only in the Development environment and answers only a browser on the same computer.
- **Keep the list of tools short.** An AI chooses badly among hundreds of tools.
- **The AI reads the answers of your API.** Use test data while you try it.

## For developers

| Folder | What is in it |
|---|---|
| `src/EffortlessMCP.AspNetCore` | The package |
| `samples/SampleApi` | A small API to try it with |
