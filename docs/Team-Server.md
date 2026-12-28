# Team server

EffortlessMCP for your company, on your own server. You need a server with Docker, and a name such as `mcp.example.com` that points to it.

```
cd deploy
cp .env.example .env        # fill in DOMAIN, OWNER_EMAIL and DB_PASSWORD
docker compose up -d
docker compose logs effortlessmcp # shows the link with which the first person sets a password
```

Then open `https://<your name>`. The certificate is fetched by itself.

## People

An owner or admin adds people on the page **Team** and passes the link on. EffortlessMCP sends no e-mail. The membership starts when the person uses the link. Someone who has an account on this server already enters their password; a link from a team never changes it.

| Role | May |
|---|---|
| Owner, Admin | Everything, also people and credentials |
| Security reviewer | Decide about risk, approve calls |
| Developer | Prepare tools, approve calls outside Production |
| Operator | Run it, stop it, approve calls |
| Viewer | Look, and use read tools with a personal key |

**A lost password, or another person who may make organisations:** `docker compose exec effortlessmcp effortlessmcp account invite <e-mail>`

Each person makes their own access key under **My keys**, so the record shows who did what. If somebody leaves or gets another role, their personal keys end at once. A key without a person keeps working. Revoke it if the person knew it.

## Each person with their own rights in the API

Under **Settings**, switch on *Each person signs in to the API with their own account*. Everyone then signs in to the API under **My login**, and the AI has only that person's rights. The shared account is no longer used. Signing in through the API's own web page (OAuth with a browser) is not possible yet: people enter a user name and password, or a token.

## APIs inside your network

Private addresses are blocked until you name them in `.env`: `ALLOW_EGRESS=erp.internal:443`. Without https also `ALLOW_HTTP=http://erp.internal:8080`.

## Under the address of your API

The MCP address can also be part of your API's address, for example `https://api.example.com/mcp/...`. The API itself is not changed: your web server passes `/mcp/` on to EffortlessMCP. The pages of EffortlessMCP stay at their own name.

Tell the web server of your API to pass `/mcp/` on. For nginx:

```
location /mcp/ {
    proxy_pass https://mcp.example.com;
    proxy_set_header Host mcp.example.com;
    proxy_ssl_server_name on;
    proxy_ssl_name mcp.example.com;
    proxy_buffering off;
}
```

If your web server reaches EffortlessMCP directly (port 8080 of its container) and keeps the name of your API, set `ALLOW_HOST=api.example.com` in `.env` and run `docker compose up -d`. Otherwise EffortlessMCP refuses the other name.

The pages of EffortlessMCP show the address with its own name. Both work. To use the other one, change the beginning of the address in the AI application. This does not work if your API already uses `/mcp/` itself.

## Backup

You need all three: the database, the keys and `.env`. The database without the keys cannot be read.

```
docker compose exec -T db pg_dumpall -U postgres > effortlessmcp.sql
docker compose exec -T effortlessmcp tar -C /data -cf - . > effortlessmcp-data.tar
```

**To restore** on an empty server, with the same `.env`:

```
docker compose up -d --wait db
docker compose exec -T db psql -q -U postgres postgres < effortlessmcp.sql
docker compose run --rm -T --no-deps --entrypoint tar effortlessmcp -C /data -xf - < effortlessmcp-data.tar
docker compose up -d
```

The message `role "postgres" already exists` is normal. Backups made with `pg_dump`, as an earlier version of this page said, lack the database's users and cannot be restored this way. Make a new one.

Keep the second file and `.env` secret. The file holds the key that opens every stored credential. This file protects you less than a key service such as Azure Key Vault would. EffortlessMCP does not support those yet, so do not run it as a service for other companies.

## Not there yet

Single sign-on for the pages, two-factor sign-in, more than one EffortlessMCP server at a time, and an external review of its security.
