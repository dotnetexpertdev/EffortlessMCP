# Settings and commands

This page covers what is easy to get wrong. `effortlessmcp --help` lists every command. An option such as `--allow-host` can also be given as an environment variable: `EFFORTLESSMCP_ALLOW_HOST`.

## One command

`effortlessmcp start` prepares the keys, the database and the tables, and starts the program.

| Option | Meaning |
|---|---|
| `--local-api <port>` | Allow an API on this computer before anyone enters its link. Rarely needed: entering the link on the first page allows it. Can be repeated |
| `--port <number>` | The port of EffortlessMCP, normally 7400 |
| `--data <folder>` | Where everything is kept |
| `--database <connection>` | Use this PostgreSQL 18 server in place of the one in the download. The role must be allowed to create roles |
| `--public-url <https address>` | Run as a server for a team, with accounts. See [Team server](Team-Server.md) |
| `--owner <e-mail>` | The first person of such a server |
| `--anthropic-key-file <file>` | Offer "Ask Claude" on the page *AI readiness* |

## Safety rules

On the page *Settings* of each environment. They apply at once and do not need a release. A private runtime does not know them, so an environment cannot move to one, or publish for one, with these rules switched on.

- **When the AI must ask first.** Somebody with the right role allows one exact request, once. Trying a tool yourself on its page does not ask.
- **Tool search.** The AI gets three tools: find, use a read tool, use a change tool. Add `?view=all` to the MCP address for the whole list, or `?view=search` for the search.
- **Hide personal data.** By the names of fields, and e-mail addresses anywhere in the answer. A name inside a sentence stays visible.
- **Each person with their own account.** See [Team server](Team-Server.md).

## Signing in to an API whose tokens end

Under *Logins and keys*: a user name and password that are sent as JSON, OAuth client credentials, or an OAuth refresh token. EffortlessMCP tries it once before it saves anything, and renews the token shortly before it ends. If the API refuses a token early, that call fails, and the next one signs in again. The failed call is not repeated by itself.

## Test questions with Claude

The check on the page *AI readiness* is free and compares words. If you name a key with `--anthropic-key-file`, a button also asks Claude (`claude-opus-5-6`, or another model with `--anthropic-model`). This costs money on that account, and it sends the questions and the names, descriptions and inputs of the tools to Anthropic, which keeps them for up to 30 days for this model. No tool is run.

## The audit record

Kept for 90 days: time, tool, caller, who allowed it, result, status, duration and reference. No inputs and no answers. Download it as CSV on the page *Activity*.

## The private runtime

| Command | What it does |
|---|---|
| `effortlessmcp install --management <address>` | Installs the service. Run it again to repair it, or to change an option |
| `effortlessmcp status` | Shows what is active, what waits and which credentials are missing |
| `effortlessmcp doctor` | Says what is wrong. It changes nothing |
| `effortlessmcp project accept` | Shows what a new configuration asks for, and accepts it on this computer |
| `effortlessmcp credential set <name>` | Asks for the secret of an API. It stays on this computer |
| `effortlessmcp credential test <name> --tool <read tool>` | Tries the stored secret with one tool that only reads |
| `effortlessmcp config import <file>` | Takes a configuration from a file, for a computer without a connection |

**Repairing or changing the service.** All options are checked before the running service is touched. If the service does not start with new options, the earlier ones are put back.

**Accepting without a person.** `--yes` never accepts a configuration. Use `--accept-file <file>` with one line for each thing that is accepted, exactly as `project accept` shows it:

```
origin https://erp.example.com
risk read-sensitive
access without sign-in
```

`access without sign-in` means that anyone who can reach the runtime may call the tools that are marked as public.

**Listening on the network.** `--bind` with an address other than 127.0.0.1 makes the runtime reachable by other computers. A release that allows access without sign-in and also has tools that are not public then needs a sign-in service. Without one, the runtime refuses the release and keeps the earlier one.

**Secrets and addresses.** A secret is stored for one address of the API. If the address of the API changes, the secret is not sent there. Set it again.

## The hosted service

**Behind a proxy.** Name the address of the proxy with `--trusted-proxy <IP address>`, once for each proxy. Otherwise all callers seem to come from the proxy and share one limit. Name only proxies that you run: the service believes what they say about the caller.

**Keeping the inputs of calls.** To find a fault, an administrator can keep the inputs of calls in Development or Staging for 1 to 24 hours (page *Activity*). It is never possible in Production or for a private runtime. Fields that the API marks as secret or personal, fields with telling names and long tokens are removed first. This cannot recognise everything, so do not switch it on while real personal data is used. The records are deleted 24 hours after the end, or at once with *Stop now and delete the records*.

**How often APIs are checked.** Each API description is checked about once a minute. After a failure the time doubles, up to 15 minutes. The checks of one customer run one after the other and do not hold up those of others.

**What happens after a failed call.** EffortlessMCP sends each call to your API once. It does not repeat a failed call by itself, also not a GET, because some APIs change data on a GET. If you know that a tool only reads, that repeating it has no further effect, or that your API recognises repeats by a key, you can say so on the page of the tool under *If a call fails part way*. You need the right to decide on risk, and you give a reason. The tool is then sent up to three times within its time limit. Publish afterwards. The setting ends when the operation, the API address or the risk class changes.
