---
title: Environment Variables
description: Every setting Warden reads from the environment.
page-prev: /deploy/
page-next: /examples/
---

None of these need to be set; the defaults work. They matter at deployment time: the port, which sites to watch, and how often to check them.

An environment variable overrides the matching `appsettings.json` value. Each setting has a plain name such as `DOCS_BASE_PATH`. The .NET form with a double underscore, `Docs__BasePath`, works too and wins when both are set.

## Hosting

| Variable | Default | What it does |
| --- | --- | --- |
| `ASPNETCORE_URLS` | `http://localhost:5000` | Address and port. The Docker image sets `http://+:8080`. |
| `ASPNETCORE_ENVIRONMENT` | `Production` | `Development` logs more. |
| `TZ` | `UTC` | Server time zone (IANA name, e.g. `Europe/Amsterdam`). Used for log and cron timestamps, for incident dates written without an offset, and reported in `/api`'s `tz` field. Heartbeat history is always stored in UTC. |
| `PUBLIC_BASE_URL` | none | The origin readers use, e.g. `https://status.example.com`. Used for canonical URLs, feeds, the sitemap and `robots.txt`. An `https` value turns on HSTS and marks requests for that host as https. Without it, the request's `Host` header is used. |
| `ALLOWED_HOSTS` | `*` | Hostnames the server accepts. Set it to the same host as `PUBLIC_BASE_URL`. |
| `PROXY_TRUSTED` | none | Comma-separated proxy IPs or CIDR networks allowed to set `X-Forwarded-For`. |
| `PROXY_TRUST_ANY` | `false` | Trusts the forwarded header from any caller. |

### Behind a reverse proxy

Rate limits are counted per reader IP. Behind nginx, Caddy, or a container ingress, every request has the proxy's IP, so all readers share one limit and a single bot can lock everyone out.

List your proxy to fix that. Loopback is trusted already, so a proxy on the same host needs nothing:

```bash
PROXY_TRUSTED=10.0.0.0/8,172.18.0.5
```

`PROXY_TRUST_ANY=true` skips the list, useful when your ingress has no fixed address. Anyone who can reach the port can then claim any IP, so only use it when nothing but the proxy can reach the container. Warden logs the choice at startup.

## Monitoring

Targets and check interval are set in `content/config.json`; see the [guide](/guide/#get-your-first-monitor-running) for the `monitoring` block. The only environment setting is the database location:

```json [appsettings.json]
{
  "Monitoring": {
    "DatabasePath": "data/warden.db"
  }
}
```

| Variable | Default | What it does |
| --- | --- | --- |
| `DATABASE_PATH` | `data/warden.db` | Where the SQLite heartbeat history lives, relative to the app unless rooted. |

To move history between hosts: `dotnet Warden.dll --export-db backup.db` writes a copy of the database (safe while Warden is running), and `--import-db backup.db` inserts its rows into the current database, skipping rows that already exist. At startup Warden logs the number of monitors, heartbeats, and the oldest date in the database.

## Content

| Variable | Default | What it does |
| --- | --- | --- |
| `DOCS_ROOT_PATH` | `content` | Path to your content folder. |
| `DOCS_ENABLE_HOT_RELOAD` | `true` | Rebuilds when a file changes. |
| `DOCS_DEFAULT_PAGE` | `index` | Filename used as a folder's own page. |
| `DOCS_BASE_PATH` | none | Subdirectory prefix, such as `/updates`. |
| `DOCS_CONTENT_SECURITY_POLICY` | built in | Replaces the default policy. |
| `DOCS_THEME` | none | Built-in theme name, overriding `config.json`. |

`DOCS_BASE_PATH` prefixes every internal link. Give a static export the same value with `--base-path` so the two agree.

`DOCS_THEME` sets a theme per deployment. It takes precedence over `theme` in `config.json`, and `--theme <name>` on the command line takes precedence over both.

## Health checks

`GET /health` answers `200` with the current build version, page count, and uptime in seconds:

```json
{ "status": "ok", "buildVersion": 17, "pages": 42, "uptimeSeconds": 3600 }
```

It answers `503` with `"status": "empty"` when no content has been built. Point an external uptime monitor at this route; it has no rate limit, so polling every few seconds is fine.

## Bot protection

Puts every page behind a self-hosted [ALTCHA](https://altcha.org) proof-of-work challenge, similar to Cloudflare's "Just a moment..." screen but without fingerprinting. Off by default. `/health` and `/api` stay reachable either way, and so do static files under `/assets` and `/theme`. Unsolved pages answer `503` with a `Retry-After` header. The challenge itself is limited to 60 requests a minute per IP.

```json [appsettings.json]
{
  "Altcha": {
    "Enabled": true
  }
}
```

| Variable | Default | What it does |
| --- | --- | --- |
| `ALTCHA_ENABLED` | `false` | Requires solving a challenge before any page loads. |
| `ALTCHA_SESSION_HOURS` | `24` | How long a solved challenge exempts a visitor from re-solving. |

## Admin panel

Off by default. Set the OIDC variables below to enable `/admin`, where you can toggle and reorder monitors and configure webhook notifications.

Settings saved in the panel are stored in `data/warden.db` and override `config.json`. The restore button next to a section heading removes that section's overrides. **Undo** reverts the last saved change. It does not recover deleted check history.

If `config.json` is invalid: the last valid version loaded since startup stays in use, and the panel shows the line of the error.

| Variable | Default | What it does |
| --- | --- | --- |
| `OIDC_ISSUER` | none | Provider URL. `https`, or `http` on loopback. |
| `OIDC_CLIENT_ID` | none | Client registered with that provider. |
| `OIDC_CLIENT_SECRET` | none | That client's secret. |
| `OIDC_ALLOWED_SUBJECTS` | none | Comma-separated `sub` claims allowed in. |
| `AUTH_PATH` | `auth` | Prefix for the sign-in routes. Letters, digits, `/`, `-`, `_` and `.`. |
| `ADMIN_PATH` | `admin` | Path for the panel itself. Same characters as `AUTH_PATH`. |

Register `https://your-site/auth/callback` as the redirect URI. Warden asks for the `openid` scope only, uses PKCE, and stores no tokens.

`OIDC_ALLOWED_SUBJECTS` requires the `sub` claim. Your provider's user admin should include this value, Keycloak as the user ID, Authentik as `sub`.

Behind a reverse proxy, set `PUBLIC_BASE_URL` to the `https` origin. It sets the scheme of the redirect URI and the `Secure` flag on the session cookie. The proxy must forward the original `Host` header. Without `PUBLIC_BASE_URL`, list the proxy under `PROXY_TRUSTED`.

A session lasts 12 hours.

Session and antiforgery keys are stored in `data/keys/`, next to the database. Mount `data/`, or every container recreate logs everyone out.

## Logs

Warnings and errors go to `logs/warden-<date>.log` beside the binary, one file per day, 14 days kept. `Information` messages go to the console only, so the file stays small.

These settings are in the `Serilog` section of `appsettings.json`: change `path` to write to a mounted volume, or lower `restrictedToMinimumLevel` to log more. `Serilog__WriteTo__1__Args__path` in the environment works too.

## In a container

```yaml [docker-compose.yml]
services:
  warden:
    image: warden
    environment:
      - ASPNETCORE_ENVIRONMENT=Production
    volumes:
      - ./content:/app/content
      - ./data:/app/data
```

Mount `data/` too. That's where the SQLite database and the session keys live; without a volume both reset on every container recreate. The container runs as UID `1654`, so the folder must be writable by that user: `chown -R 1654:1654 data`.

::: Warning
If a setting seems ignored, check the spelling. `DOCS_BASEPATH` is nothing at all; `DOCS_BASE_PATH` is the setting you meant. In the .NET form, a single underscore does nothing: `Docs_BasePath` is ignored, `Docs__BasePath` works.
:::
