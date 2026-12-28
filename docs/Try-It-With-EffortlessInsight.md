# Try EffortlessMCP with one API: EffortlessInsight

About 10 minutes. Everything stays on your computer.

## How it works

```
You ask a question in Claude Code
   -> Claude picks a tool, for example notices_get_all_get
      -> EffortlessMCP checks the access key, the tool and the inputs
         -> EffortlessMCP calls your API with your API token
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

## Step 2. Have a login ready

You need the e-mail address and password of an account in your API, best one made for this. EffortlessMCP signs in with it and renews the token by itself, so you no longer copy a token every 15 minutes. An account with two-step sign-in does not work for this.

## Step 3. Start EffortlessMCP

Double-click `C:\Work\EffortlessMCP\start.cmd`. The browser opens, signed in. Keep the window open.

## Step 4. Paste the link

Paste `http://localhost:59111/swagger`, tick the permission box and choose **Next**. EffortlessMCP finds the rest.

If it asks whether the address of the API is right, it should be `http://127.0.0.1:59111`. Choose **Next** again.

## Step 5. Choose what the AI may do

Your API can do about 469 things. Write `list notices` and choose **Find and tick**. Then keep only a few ticks. For the first try, these three only read:

- `notices_get_all_get`: the list of notices
- `notices_get_by_id_get`: one notice
- `notices_get_statistics_get`: numbers about notices

Under **Does the API need a login?** choose **Yes, an e-mail or user name and a password**, and enter them. The sign-in address should be `http://127.0.0.1:59111/api/v1/auth/login`. EffortlessMCP signs in once to check it, and saves nothing if that fails.

Choose **Next**.

## Step 6. Connect Claude Code

Open **Claude Code** on the page, copy the line and run it in a terminal, in the folder where you will use Claude. Then:

```
claude mcp list
```

It should say `effortless-insight ... Connected`.

## Step 7. Ask

Start `claude` in the same folder and ask:

- "Use effortless-insight to list my notices."
- "How many notices do I have, by status?"
- "Show me the details of the first notice."

Claude shows which tool it wants to use and asks you first. In EffortlessMCP, the page **Activity** shows each call.

**What the AI reads:** answers go to Claude. Use test data, not real customers' notices.

## When something does not work

| What you see | What to do |
|---|---|
| "EffortlessMCP could not sign in to the API" | The password was changed, or the account uses two-step sign-in. Open the API from http://127.0.0.1:7400, choose **Change what it may do**, enter the login again and save. Your ticks and Claude's connection stay |
| No description found | Your API is not running. Open the Swagger page first |
| Claude does not show the tools | Run `claude mcp list` in the same folder, and check that the EffortlessMCP window is open |
| "Docker could not do" | Start Docker Desktop |

## Your next API

Choose **Your APIs** at the top and paste the next link.

To stop, close both windows. To remove it from Claude: `claude mcp remove effortless-insight`.
