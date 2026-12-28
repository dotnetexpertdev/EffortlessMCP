# EffortlessMCP

Turns a web API into an MCP server, so that Claude Code, Cursor, VS Code and other AI applications can use it. You paste the link to your API, tick what the AI may do, and connect your AI application. The API itself is not changed.

```
AI application  ->  EffortlessMCP (checks the key, the tool and the inputs)  ->  your API
```

**Status:** an early version (0.1). It is free and open source under the [Apache License 2.0](LICENSE).

What it does that a plain converter does not:

- **A person allows risky calls.** Before the AI changes data, you see the exact request and allow or refuse it.
- **It suggests the tools.** Write "show open orders" and it ticks what fits. For a large API, the AI gets a search instead of hundreds of tools.
- **It stays signed in.** It signs in to your API and renews the token by itself.
- **It can hide personal data** from the AI.
- **It grades your API** for AI use, says what to improve, and checks your own sample questions.
- **It keeps an audit record:** who called what, when, and who allowed it. You can download it.

## Start on Windows

1. Unpack `effortlessmcp-<version>-win-x64.zip`.
2. Double-click **Start EffortlessMCP.cmd**. The browser opens, signed in.

It needs no Docker, no .NET and no installation. The first start takes about half a minute. Keep the window open while you use EffortlessMCP, and close it to stop. Windows may warn about an unknown publisher, because the program is not signed yet.

To use another port for EffortlessMCP itself: `"Start EffortlessMCP.cmd" --port 7500`.

## Start on a server, for a team

People then have their own accounts and roles, and it runs behind https. See [Team server](docs/Team-Server.md).

## Start from the source code

You need the [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0) (10.0.401 or later) and a PostgreSQL 18 server, or [Docker Desktop](https://www.docker.com/products/docker-desktop/) to run one.

```
git clone https://github.com/dotnetexpertdev/EffortlessMCP.git
cd EffortlessMCP
.\start.cmd
```

The database is the PostgreSQL 18 server that you name in `src/EffortlessMCP/appsettings.Development.json`, with a role that may create roles:

```json
{ "ConnectionStrings": { "Database": "Host=127.0.0.1;Port=5432;Username=postgres;Password=...;Database=postgres" } }
```

Git ignores that file, because it holds a password. Without a server of your own, `.\start.ps1 -Docker` starts one in Docker Desktop. In VS Code, F5 starts the program under the debugger.

To make the Windows download yourself: `powershell -ExecutionPolicy Bypass -File deploy\pack.ps1`.

## Three steps

1. **Your API.** Paste the link to it and choose **Next**. The page that shows your API is fine, for example `http://localhost:5000/swagger`. A link to the description itself (`openapi.json`) works too, and so does a file.
2. **What the AI may do.** Tick it. For a large API, first write in a few words what you want help with, and EffortlessMCP ticks what fits. Then say how to sign in to the API, if it needs a login.
3. **Connect your AI.** Choose your application and follow the steps. The page says when it is connected.

No API at hand? Choose **Try it with an example**. Its API key is `special-key`.

For an API on this computer, use its `http` link, not `https`. Entering the link allows EffortlessMCP to call that program. You can take this back on the first page.

You can change everything later: open your API from the first page.

## When the AI wants to change data

The call waits, and every EffortlessMCP page says so. Look at the request, and allow or refuse it. The AI waits up to 40 seconds. If you need longer, decide later and ask the AI to try again within 10 minutes. You can change this under **Settings**. APIs that you added with an earlier version do not ask until you switch it on.

## Good to know

- **Hiding personal data is off** until you switch it on under **Settings**. It goes by the names of fields and cannot recognise everything.
- **The AI never sees the API's key.** It does see the answers of the API, so use test data.
- **A failed call is not repeated by itself,** so nothing is saved twice.
- **Your data is not in this folder.** The Windows download keeps it in `%LOCALAPPDATA%\EffortlessMCP\app`, with the keys that open it. Do not delete or share that folder. Started from the source code, it is in Docker (volume `effortlessmcp-data`) and in `%LOCALAPPDATA%\EffortlessMCP`. The two do not share their data.

## When something does not work

| What you see | What to do |
|---|---|
| Windows lacks the Visual C++ Redistributable | Install it from the link in the message, and start again |
| "Docker could not do" (source code only) | Start Docker Desktop |
| "Could not find the description of an API" | Check that your API is running. Otherwise ask its maker for the OpenAPI or Swagger link |
| "The description does not say where the API is" | Check the address that EffortlessMCP suggests, and choose **Next** again |
| The API rejected the credential | The key is wrong or has expired. Open your API and enter the login again. If tokens end after a while, choose user name and password: EffortlessMCP then renews them. The connected AI application keeps working |
| "A person must allow this call first" | Open **Approvals** and answer |
| The AI application shows no tools | Check that the EffortlessMCP window is open, and run `claude mcp list` |

## For developers

The program is one ASP.NET Core project in `src/EffortlessMCP`. Open the folder in VS Code, or `EffortlessMCP.slnx` in Visual Studio. After a change, stop the program, run `dotnet build`, and start it again.

| Folder | What is in it |
|---|---|
| `Pages` | The web pages |
| `Features` | The work behind them: reading descriptions, tools, credentials, calls |
| `Modes` | Start-up and commands |
| `Shared` | Common code |
| `Migrations` | The database tables |

More options are in [Settings and commands](docs/Settings-and-Commands.md).
