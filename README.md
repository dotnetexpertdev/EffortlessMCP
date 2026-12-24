# MCPOnce

Turns a web API into an MCP server, so that Claude Code, Cursor, VS Code and other AI applications can use it. You give it the API's OpenAPI (Swagger) description, tick the tools the AI may use, and get an MCP address. The API itself is not changed.

```
AI application  ->  MCPOnce (checks the key, the tool and the inputs)  ->  your API
```

**Status:** an early version for use on your own computer. It has one user, and it is not ready to be put online: it refuses to start in production mode.

## What you need

- Windows 10 or 11
- [Docker Desktop](https://www.docker.com/products/docker-desktop/), for the database
- [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0), version 10.0.401 or later
- An API with an OpenAPI 3.0 or 3.1 description, as JSON or YAML

## Start

```
git clone https://github.com/dotnetexpertdev/MCPOnce.git
cd MCPOnce
.\start.cmd
```

The first start builds the program and takes about a minute, or longer while Docker downloads the database. Then the browser opens. Sign in with the password shown in the window. Keep the window open, and press Ctrl+C to stop.

**For an API on your own computer,** name its port. Otherwise MCPOnce refuses to call it:

```
.\start.cmd -LocalApi 5000
.\start.cmd -LocalApi 5000,5001
```

This works with `http`, not `https`. Write `127.0.0.1` in the links, not `localhost`.

Another port for MCPOnce itself: `.\start.cmd -Port 7500`.

## Make an API ready

1. **Read the API.** Enter a name and the link to the description, for example `https://api.example.com/openapi.json` or `http://127.0.0.1:5000/swagger/v1/swagger.json`. You can also choose a file. Fill in **API address** if the description does not say where the API is, which is common with .NET APIs: `http://127.0.0.1:5000`.
2. **Choose the tools.** Start with a few that only read. Tools marked "changes data" or "check carefully" can change or delete something.
3. **Enter the API's key,** if it needs one. Choose how the API expects it. If the choice is `Header` with the name `Authorization`, write the whole value: `Bearer <your token>`.
4. Choose **Make the MCP server ready**. The page shows the MCP address and an access key. The key is shown only once.

To try it without an API of your own, use `https://petstore3.swagger.io/api/v3/openapi.json` with the key `special-key`.

## Connect an AI application

**Claude Code.** Copy the command from the page and run it in the folder where you use Claude:

```
claude mcp add --transport http my-api http://127.0.0.1:7400/mcp/my-apis/my-api/development --header "Authorization: Bearer <access key>"
claude mcp list
```

**Cursor and others:**

```json
{
  "mcpServers": {
    "my-api": {
      "type": "http",
      "url": "http://127.0.0.1:7400/mcp/my-apis/my-api/development",
      "headers": { "Authorization": "Bearer <access key>" }
    }
  }
}
```

VS Code uses `"servers"` instead of `"mcpServers"`.

Then ask, for example: "Use my-api to list the latest orders."

## Good to know

- **The AI never sees the API's key.** It does see the answers of the API, so use test data.
- **A failed call is not repeated by itself,** so nothing is saved twice.
- **Your data is not in this folder.** It is in Docker (`mcponce-db`, volume `mcponce-data`) and in `%LOCALAPPDATA%\MCPOnce`. That second folder holds the keys that open the data. Do not delete or share it.

## When something does not work

| What you see | What to do |
|---|---|
| "Docker could not do" | Start Docker Desktop |
| A .NET SDK is missing | Install the .NET 10 SDK |
| The address is refused | For an API on your computer, use `-LocalApi <port>` and `127.0.0.1` |
| "The description does not say where the API is" | Fill in **API address** |
| The API rejected the credential | The key or token is wrong or has expired. Open the API again from the start page, enter a new one and save. The connected AI application keeps working |
| The AI application shows no tools | Check that the MCPOnce window is open, and run `claude mcp list` |

## For developers

The program is one ASP.NET Core project in `src/MCPOnce`. Open the folder in VS Code, or `MCPOnce.slnx` in Visual Studio. After a change, stop the program, run `dotnet build`, and start it again.

| Folder | What is in it |
|---|---|
| `Pages` | The web pages |
| `Features` | The work behind them: reading descriptions, tools, credentials, calls |
| `Modes` | Start-up and commands |
| `Shared` | Common code |
| `Migrations` | The database tables |

More options are in [Settings and commands](docs/Settings-and-Commands.md).
