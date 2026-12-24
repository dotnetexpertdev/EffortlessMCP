# Try MCPOnce with one API: EffortlessInsight

About 10 minutes. Everything stays on your computer.

## How it works

```
You ask a question in Claude Code
   -> Claude picks a tool, for example notices_get_all_get
      -> MCPOnce checks the access key, the tool and the inputs
         -> MCPOnce calls your API with your API token
      <- your API answers
   <- Claude reads the answer and replies to you
```

Your API is not changed. Claude never sees the API token. It can use only the tools that you tick.

## Step 1. Start your API

Start Docker Desktop and whatever EffortlessInsight normally needs (PostgreSQL and Redis on your computer). Then:

```
cd C:\Work\EffortlessInsight\apps\effortless-insight-api\src\EffortlessInsight.Api
dotnet run --launch-profile Local
```

**Use the profile `Local`.** It uses the database on your own computer. Without a profile setting, the API falls back to a database on another server (13.126.249.33).

Check: http://localhost:59111/swagger opens in the browser.

## Step 2. Get a token from your API

1. In Swagger, open `POST /api/v1/auth/login` and choose **Try it out**.
2. Enter this with your own login, then **Execute**:
   ```
   { "email": "you@example.com", "password": "your password" }
   ```
3. Copy the value of `accessToken` from the answer.

The token works for about **15 minutes**. That is a setting of your API. If your account uses two-step sign-in, finish it with `POST /api/v1/auth/2fa/login`.

## Step 3. Start MCPOnce

In a second window:

```
C:\Work\MCPOnce\start.cmd -LocalApi 59111
```

`59111` is the port of your API. Without it, MCPOnce refuses to call an API on this computer. The browser opens. Sign in with the password shown in the window, and keep the window open.

## Step 4. Read the API

| Field | Enter |
|---|---|
| Name | `EffortlessInsight` |
| Link to the description | `http://127.0.0.1:59111/swagger/v1/swagger.json` |
| API address | `http://127.0.0.1:59111` |

Write `127.0.0.1`, not `localhost`. Tick the permission box and choose **Read the API**. You should see about 469 tools.

## Step 5. Choose three tools

Type in **Find a tool**, and tick these. All three only read:

- `notices_get_all_get`: the list of notices
- `notices_get_by_id_get`: one notice
- `notices_get_statistics_get`: numbers about notices

Do not tick everything. An AI chooses badly between hundreds of tools.

Under **Key for the API**, keep `Header` and `Authorization`. In **Key**, enter the word `Bearer`, a space, and your token:

```
Bearer eyJhbGciOi...
```

Choose **Make the MCP server ready**.

## Step 6. Connect Claude Code

Copy the `claude mcp add ...` command from the page and run it in a terminal, in the folder where you will use Claude. Then:

```
claude mcp list
```

It should say `effortless-insight ... Connected`.

## Step 7. Ask

Start `claude` in the same folder and ask:

- "Use effortless-insight to list my notices."
- "How many notices do I have, by status?"
- "Show me the details of the first notice."

Claude shows which tool it wants to use and asks you first. In MCPOnce, the page **Activity** shows each call.

**What the AI reads:** answers go to Claude. Use test data, not real customers' notices.

## When something does not work

| What you see | What to do |
|---|---|
| The API refuses the credential, after about 15 minutes | The token has expired. Get a new one (step 2), open the API from http://127.0.0.1:7400/start, enter it in **Key** and save. Your ticks stay. Claude's connection stays too, so ignore the new access key |
| The address is refused when reading the API | Start MCPOnce with `-LocalApi 59111` and write `127.0.0.1` |
| The description cannot be reached | Your API is not running. Open the Swagger page first |
| Claude does not show the tools | Run `claude mcp list` in the same folder, and check that the MCPOnce window is open |
| "Docker could not do" | Start Docker Desktop |

## Your next API

Use the same steps with another name, port and link. For two APIs at once: `start.cmd -LocalApi 59111,5000`.

To stop, close both windows. To remove it from Claude: `claude mcp remove effortless-insight`.
