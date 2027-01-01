# 🌐 Shadowsocks URI Generator

[![Build](https://github.com/database64128/shadowsocks-uri-generator/actions/workflows/build.yml/badge.svg)](https://github.com/database64128/shadowsocks-uri-generator/actions/workflows/build.yml)
[![Release](https://github.com/database64128/shadowsocks-uri-generator/actions/workflows/release.yml/badge.svg)](https://github.com/database64128/shadowsocks-uri-generator/actions/workflows/release.yml)
[![Nuget](https://img.shields.io/nuget/v/ShadowsocksUriGenerator)](https://www.nuget.org/packages/ShadowsocksUriGenerator/)
[![AUR version](https://img.shields.io/aur/version/ss-uri-gen-git?label=ss-uri-gen-git)](https://aur.archlinux.org/packages/ss-uri-gen-git/)
[![AUR version](https://img.shields.io/aur/version/ss-uri-gen-server-git?label=ss-uri-gen-server-git)](https://aur.archlinux.org/packages/ss-uri-gen-server-git/)
[![AUR version](https://img.shields.io/aur/version/ss-uri-gen-chatbot-telegram-git?label=ss-uri-gen-chatbot-telegram-git)](https://aur.archlinux.org/packages/ss-uri-gen-chatbot-telegram-git/)
[![AUR version](https://img.shields.io/aur/version/ss-uri-gen-rescue-git?label=ss-uri-gen-rescue-git)](https://aur.archlinux.org/packages/ss-uri-gen-rescue-git/)

Shadowsocks URI Generator is a management and distribution platform for censorship circumvention services.

## Features

- Manage users, nodes, and groups with intuitive commands.
- API Server for management and online config.
- Deploy and manage [Outline servers](https://github.com/Jigsaw-Code/outline-server).
- Retrieve user credentials automatically from Outline or SSMv1 servers, or add credentials manually.
- Gather data usage statistics from Outline servers.
- Generate data usage report and export as CSV.
- Manage data usage limit on users and groups. Enforce data limit on Outline servers.
- Generate [SIP002](https://shadowsocks.org/en/spec/SIP002-URI-Scheme.html) `ss://` URLs for users.
- Support for [SIP003](https://shadowsocks.org/en/spec/Plugin.html) plugins.
- Dynamic online config delivery with support for [Open Online Config](https://github.com/Shadowsocks-NET/OpenOnlineConfig), [SIP008](https://shadowsocks.org/en/wiki/SIP008-Online-Configuration-Delivery.html), `shadowsocks-go` client configs, and `sing-box` outbound configs.
- Run as a service to execute scheduled tasks.
- Collect node connectivity results from probes in different networks.
- [Assign node tags automatically](#automatic-node-tags) based on probe status.
- Easy user interactions via [Telegram bots](https://core.telegram.org/bots).

## Build

Prerequisites: .NET 11 SDK

```console
$ # Build with Release configuration
$ dotnet build -c Release

$ # Publish as framework-dependent for Linux x64
$ dotnet publish ShadowsocksUriGenerator.CLI -c Release -r linux-x64 --no-self-contained

$ # Publish as self-contained for Linux x64
$ dotnet publish ShadowsocksUriGenerator.CLI -c Release -r linux-x64 --self-contained
```

## API Server

The API Server provides an API endpoint for basic management tasks and online config.

To start the server, simply run the binary or start the systemd service:

```console
$ ss-uri-gen-server
```

```console
# systemctl enable --now ss-uri-gen-server.service
```

The shipped `appsettings.json` starts with scheduled tasks disabled, no trusted
management proxies, and the Telegram webhook disabled (empty URL). Set these
options for your deployment as described below. When running under systemd, the
server automatically uses the systemd console log formatter and sends readiness
and shutdown notifications (`Type=notify`). The SQLite database is configured by
`ConnectionStrings:Storage` (default: `Data Source=data.db`); relative `Data Source`
paths resolve against the working directory, and in-memory, read-only, or
`file:` URI data sources are rejected at startup. The server creates the database
when the file does not exist and no legacy JSON files are present beside it.

API documentation is available at `/swagger/` (Swagger UI) and `/api-docs/`
(ReDoc); the OpenAPI document is at `/openapi/v1.json`. When using a
reverse-proxy prefix or `PathBase`, these routes are served under that prefix.

To run scheduled tasks in the server, configure the `ScheduledTasks` section in
`appsettings.json` (or via `ScheduledTasks__*` environment variables): set
`ScheduledTasks:Enabled` to `true`, `ScheduledTasks:IntervalSecs` (default `900`,
must be `> 0`), `ScheduledTasks:PullFromServers` (default `true`), and
`ScheduledTasks:DeployToServers` (default `false`).
The worker is disabled by default to avoid running it twice during an upgrade:
stop and disable any old `ss-uri-gen.service` before enabling it in the server.
For systemd, set `Environment=ScheduledTasks__Enabled=true` in a drop-in for
`ss-uri-gen-server.service` and restart the server. The server worker uses SQLite.
Enable the worker on only one server instance; multiple workers can repeat the
same remote operations even when they share a database. The worker performs
remote API calls before committing updates in a short SQLite write transaction;
management requests return 503 on lock contention. Failed worker iterations are
logged and retried after 30 seconds without stopping the HTTP server.
A database transaction cannot undo remote calls; in particular, SSMv1 statistics
cleared remotely can be lost if a request or database commit fails. Monitor
worker errors and maintain independent backups.

The `Probing` section (or `Probing__*` environment variables) configures
[connectivity probes](#connectivity-probes). `Probing:MaxProbesPerUser` (default
`10`, must be `> 0`) limits how many probes each user can create through the API.
`Probing:RetentionDays` (default `90`) sets how long completed runs are kept; `0`
keeps them forever. Unfinished runs are always deleted after 24 hours. The cleanup
runs every five minutes and does not depend on `ScheduledTasks:Enabled`.

To accept HTTPS connections only from clients with a trusted TLS client certificate,
such as a CDN, set `ClientCertificates:TrustedCAPath` (or
`ClientCertificates__TrustedCAPath`) to a PEM file with one or more CA certificates.
It is empty by default, which disables the check. A relative path resolves against the
server content root. The server exits with code `1` if the file is missing or invalid.
See [Direct TLS behind a CDN](docs/reverse-proxy-guide.md#direct-tls-behind-a-cdn) for
a Cloudflare example and the limits of this check.

To mount the server under a required path prefix directly (for example when
running behind a CDN without a local reverse proxy), set `PathBase` in
`appsettings.json` (or via the `PathBase` environment variable) to a path
starting with `/` (for example `/8c1da4d8-8684-4a2c-9abb-57b9d5fa7e52`; a single
trailing `/` is trimmed). It is empty by default, which serves from `/`. The
server exits with code `1` if `PathBase` is `/` or contains empty segments, `.`
or `..` segments, whitespace, control characters, `?`, `#`, `\`, or `%`. Prefix
matching is case-sensitive and applies to every route and listener, including
Swagger UI, ReDoc, OpenAPI, the Telegram webhook, and local probes (include the
prefix in `APIBaseUrl`, or append `:/<prefix>` to a Unix socket path); requests
outside the prefix return `404` and cannot bypass it with `X-Forwarded-Prefix`.
Do not strip the same prefix in a reverse proxy or CDN when `PathBase` is set.

To generate API URLs and tokens, set `ApiServerBaseUrl` (including any path
prefix, e.g., `https://example.com/8c1da4d8-8684-4a2c-9abb-57b9d5fa7e52`).
Any path prefix in `ApiServerBaseUrl` is a **URL-generation setting**, not an access-control rule in the
server. Either set `PathBase` in `appsettings.json` or configure a reverse proxy
to accept that prefix and strip it before forwarding requests to the server's
root routes, and restrict direct access to the server. Delivery URLs grant
access to user configurations, so a secret path alone is not a substitute for
authentication or transport security. Delivery URLs contain a secret, not the
user ID. Never expose them in proxy access logs, telemetry or error reports;
configure the reverse proxy and ASP.NET Core logging accordingly. Protect
existing logs and backups because they may already contain delivery credentials.

```console
$ # Set ApiServerBaseUrl (including any reverse-proxy secret path prefix; pass "" to clear).
$ ss-uri-gen settings set --api-server-base-url https://example.com/8c1da4d8-8684-4a2c-9abb-57b9d5fa7e52
$ # Get API URLs and tokens from CLI.
$ ss-uri-gen online-config get-links
```

Linked Telegram users can get their API URLs and tokens from the Telegram bot by executing `/get_online_config_links`.

### TCP Fast Open in online configs

By default, all four formats use each node's TCP Fast Open (TFO) setting.
New nodes default to off. The server emits `true` under the following field
names and omits the field when TFO is off, including when forced off.
`ss://` links are unchanged.

| Format | Field | Supports `forceTFO` |
|---|---|---|
| shadowsocks-go | `dialerTFO` | Yes |
| sing-box | `tcp_fast_open` | Yes |
| SIP008 | `tcp_fast_open` (extension) | No |
| OOCv1 | `tcpFastOpen` (extension) | No |

- All four formats accept `supportsTFO=true` to select nodes with TFO enabled
  or `supportsTFO=false` to select nodes with it disabled. Omit it to include
  both. The filter combines with group, owner and tag filters. The sing-box
  selector lists only the matching nodes. If you pass `supportsTFO` and the
  node named by `selectorDefault` is absent from the final results, the selector
  falls back to the first remaining node.
- **Update existing links.** The shadowsocks-go `disableTFO` and sing-box
  `tcpFastOpen` query parameters have been removed. Use `forceTFO=true` to
  enable TFO on every returned node or `forceTFO=false` to disable it. Without
  an override, links now follow the node settings. Previously, shadowsocks-go
  links without query parameters enabled TFO for every node. After the upgrade,
  TFO defaults to off for nodes that had no `TFO` tag. The shadowsocks-go
  `direct` client uses TFO unless you pass `forceTFO=false`.
- Filtering happens before the override. For example,
  `?supportsTFO=true&forceTFO=false` selects nodes that support TFO and turns
  it off in the generated client config. Neither option changes the database.
  Empty, invalid or repeated values for a supported option return HTTP 400.

## CLI

The CLI is the primary management tool for Shadowsocks URI Generator.

```console
$ # See usage guide.
$ ss-uri-gen --help

$ # Enter interactive mode (REPL).
$ ss-uri-gen interactive

$ # Configure shared database settings (e.g., SSMv1 traffic retention days and API request concurrency).
$ ss-uri-gen settings set --ssm-traffic-retention-days 90 --api-request-concurrency 32

$ # Add users.
$ ss-uri-gen user add MyUserA MyUserB

$ # Add groups. Groups are private by default.
$ ss-uri-gen group add MyGroupA MyGroupB

$ # Create a public group; every user is automatically a member.
$ ss-uri-gen group add MyPublicGroup --type public

$ # Change an existing group between public and private.
$ ss-uri-gen group edit MyPublicGroup --type private

$ # Pull server information or deploy local configuration for all groups.
$ ss-uri-gen group pull
$ ss-uri-gen group deploy

$ # Add a node with TCP Fast Open enabled, then turn it off and check the TFO column.
$ ss-uri-gen node add MyGroupA MyNodeA 1.1.1.1 853 --tcp-fast-open true
$ ss-uri-gen node edit MyGroupA MyNodeA --tcp-fast-open false
$ ss-uri-gen node list MyGroupA

$ # Add a new node with v2ray-plugin.
$ ss-uri-gen node add MyGroupB MyNodeB 1.1.1.1 853 --plugin-name v2ray-plugin --plugin-options "tls;host=cloudflare-dns.com"

$ # Deactivate a node to exclude it from delivery.
$ ss-uri-gen node deactivate MyGroupB MyNodeB

$ # Join a group.
$ ss-uri-gen user join MyUserB MyGroupB

$ # Add multiple users to a group.
$ ss-uri-gen group add-users MyGroupA MyUserA MyUserB

$ # Add a credential associating MyGroupA with MyUserA.
$ ss-uri-gen user add-credential MyUserA aes-256-gcm MyPassword MyGroupA

$ # Print a user's ss:// links.
$ ss-uri-gen user get-ss-links MyUserA

$ # Get a user's data usage metrics.
$ ss-uri-gen user get-data-usage MyUserA

$ # Get a group's data usage metrics.
$ ss-uri-gen group get-data-usage MyGroupA

$ # Print all users' online config API URLs and tokens.
$ ss-uri-gen online-config get-links

$ # Associate a group with an Outline server (optionally setting access key 0's default user and applying per-user data limit).
$ ss-uri-gen outline-server add MyGroupA '{"apiUrl":"https://localhost/example","certSha256":"EXAMPLE"}' --default-user MyUserA --apply-data-limit true

$ # Change Outline server settings.
$ ss-uri-gen outline-server set MyGroupA --name MyOutlineA --hostname github.com --metrics true

$ # Pull updates from Outline server.
$ ss-uri-gen group pull MyGroupA

$ # Deploy local configuration to Outline server.
$ ss-uri-gen group deploy MyGroupA

$ # Generate data usage report and export as CSV to current directory.
$ ss-uri-gen report --csv-outdir .

$ # Create a connectivity probe that tests nodes with MyUserA's credentials. The token is shown once.
$ ss-uri-gen probe add MyUserA MyProbe --down-consecutive-failures 3

$ # Show how each probe currently sees each node in a group.
$ ss-uri-gen probe status --groups MyGroupA

```

Both `node add` and `node edit` accept `--tcp-fast-open <true|false>`. Omitting
the option on edit preserves the current value.

### SQLite migration

Stop all old services and writers before migrating. The rescue tool can import legacy `Users.json`, `Nodes.json`, `Settings.json`, and
`TelegramBotConfig.json` into a new SQLite database without modifying the source
files. It refuses to overwrite an existing destination:

```console
$ ss-uri-gen-rescue migrate-json --source-dir /path/to/legacy/data --database /path/to/new/data.db
```

The migration command refuses to overwrite a database. Keep independent backups.
Imported legacy names remain available for repair. Legacy groups become public
during import only when at least one user exists and every user was already a
member; all other groups become private. The SQLite schema upgrade applies the
same rule. Review the inferred types with `ss-uri-gen group list` after migration.

Static SIP008 file generation and reconstruction have been removed. Existing
published static files and backups are not deleted automatically; remove or
restrict access to them manually because they may contain credentials. Use the
dynamic SIP008 endpoint for delivery instead.

The database contains passwords and management credentials; protect it like the JSON
files. SQLite uses WAL mode; store the database on a local filesystem, and use
SQLite's online backup API or stop all writers and close connections before copying
it. A live `data.db` copy alone may omit committed changes in `data.db-wal`.
WAL permits readers alongside a writer, but SQLite still serializes writers.
The main CLI uses SQLite by default. Scheduled background sync runs in
`ss-uri-gen-server` (the legacy `ss-uri-gen service` CLI subcommand has been
removed): stop any old CLI service before enabling `ScheduledTasks:Enabled` on
the SQLite server.
User removal clears database ownership and Telegram associations; group
pull/deploy and Outline operations may call remote servers, whose effects
cannot be rolled back if the database transaction fails.

`ss-uri-gen-rescue migrate-json` imports `ChatAssociations` from
`TelegramBotConfig.json` into SQLite; Telegram bot settings and tokens are
configured in `appsettings.json` rather than SQLite. EF Core does not support
Native AOT or trimming for these executables.

Place the migrated `data.db` in the working directory shared by the server and
CLIs, or point the server/bot at it with `ConnectionStrings:Storage` (for example
`"Data Source=/path/to/data.db"` or `ConnectionStrings__Storage="Data Source=/path/to/data.db"`). Check the working
directory before starting any executable: an empty unrelated directory creates
a separate empty database. The server, webhook bot,
scheduled worker, and optional separate long-polling bot use SQLite. Run only one bot instance at a time and keep older JSON-backed
processes stopped to prevent divergent data. If legacy JSON exists without
`data.db`, applications refuse to start rather than silently creating an empty
database. Keep the original JSON and independent backups for rollback; changes
made after migration are not written back to JSON.

#### Breaking Configuration & CLI Migration Reference

> **SQLite `v17 -> v18`** — Stop all writers and back up `data.db` and any `-wal` and `-shm` files **before** upgrading. Upgrade the server, CLI, scheduled worker and bot together. Older binaries cannot open v18. The upgrade adds empty `TagRules` and `TagRuleConditions` tables and their indexes in one transaction. It preserves tag order, identity PSKs, TFO, probe history, current status and the revision. The rescue CLI creates v18 directly with no rules. The standalone probe has no database to upgrade.

> **SQLite `v16 -> v17`** — Stop all processes and back up `data.db` and any `-wal` and `-shm` files. Upgrade the server, CLI and bot together because older binaries cannot open v17. The upgrade adds `Nodes.TcpFastOpen` in place. It enables TFO on nodes tagged `TFO` (case-insensitive) and **deletes those tags** in the same transaction. The migration increments `EndpointVersion` for each node converted from a `TFO` tag, resetting its current connectivity status until a probe reports results for the new configuration. Other tags, identity PSKs and probe history are preserved. The rescue CLI applies the same rule when importing legacy JSON. Replace `tag=TFO` in delivery URLs with `supportsTFO=true`.

> **SQLite `v15 -> v16`** — Stop all processes and back up `data.db` and any `-wal` and `-shm` files before upgrading. Older binaries cannot open a v16 database, so upgrade the server, CLI, and bot together. The upgrade adds four empty tables for connectivity probes and leaves existing data unchanged.

> **SQLite `v14 -> v15`** — Stop all processes and back up `data.db` and any `-wal` and `-shm` files before upgrading. Older binaries cannot open a v15 database. The upgrade regenerates invalid or duplicate node UUIDs, keeping each valid UUID only on the first node ordered by group ID and then by name (binary order).

> **Upgrading to SQLite `v14`**: stop all processes and back up `data.db` first, because older binaries cannot open an upgraded database. The upgrade stores each member's current `Users.Name` as their permanent name on the group's Outline or SSMv1 server. If you renamed a user, or removed a member from a private group, and have not deployed that group since, run `ss-uri-gen group deploy <group>` for each affected group before upgrading.

> **Important pre-upgrade checklist (SQLite `v12 -> v13`)**:
> 1. Back up `data.db` (and any `-wal` / `-shm` files after stopping all writers). Older binaries **cannot** open a `v13` database once upgraded.
> 2. Before upgrading, run `ss-uri-gen settings get` with your **existing** binary and record any non-default scheduled-task (`ServiceRunIntervalSecs`, `ServicePullFromServers`, `ServiceDeployToServers`) or Outline association (`OutlineServerGlobalDefaultUser`, `OutlineServerApplyDefaultUserOnAssociation`, `OutlineServerApplyDataLimitOnAssociation`) settings—the `v12 -> v13` upgrade drops those columns permanently.
> 3. Remove any residual `Storage:DatabasePath` key from `appsettings.json` and any `Storage__DatabasePath` environment variable. If either is non-empty, `ss-uri-gen-server` and `ss-uri-gen-chatbot-telegram-long-polling` refuse to start with exit code `1` (even when `ConnectionStrings:Storage` is also configured) rather than silently creating an empty database.

| Legacy Setting / Option / Command | Replacement | Migration Notes |
|---|---|---|
| `TELEGRAM_BOT_TOKEN` environment variable | `TelegramBot:BotToken` in `appsettings.json` or `TelegramBot__BotToken` env var | Standard .NET configuration binding; both hosts validate the token before opening/upgrading SQLite and fail fast on startup if missing or whitespace. |
| `Storage:DatabasePath` (`Storage__DatabasePath`) | `ConnectionStrings:Storage` (`ConnectionStrings__Storage`, default `Data Source=data.db`) | Residual non-empty `Storage:DatabasePath` / `Storage__DatabasePath` causes immediate startup exit (`1`). Relative `Data Source` paths resolve against the working directory; `:memory:`, `Mode=Memory`, `Mode=ReadOnly`, `file:` URIs, and missing files under explicit `Mode=ReadWrite` are rejected. |
| `ServiceRunIntervalSecs`, `ServicePullFromServers`, `ServiceDeployToServers` (SQLite `Settings` / CLI `settings set`) | `ScheduledTasks:IntervalSecs`, `ScheduledTasks:PullFromServers`, `ScheduledTasks:DeployToServers` in `Server/appsettings.json` (or `ScheduledTasks__*`) | Dropped from SQLite `Settings` during the `v12 -> v13` upgrade (a warning is printed to `stderr` if non-default values were present); configure non-default values in `Server/appsettings.json`. |
| `ApiServerSecretPath` (`--api-server-secret-path`) | Merged into `ApiServerBaseUrl` (`--api-server-base-url https://example.com/<prefix>`) | Automatically combined during SQLite `v12 -> v13` upgrade and `ss-uri-gen-rescue migrate-json`. Note: `ss-uri-gen online-config get-links` now exits with code `1` when `ApiServerBaseUrl` is unconfigured. |
| `OutlineServerGlobalDefaultUser`, `OutlineServerApplyDefaultUserOnAssociation`, `OutlineServerApplyDataLimitOnAssociation` | Explicit CLI options on `ss-uri-gen outline-server add`: `--default-user <user>` and `--apply-data-limit <true\|false>` | Dropped from SQLite `Settings`. `--apply-data-limit` still defaults to `true`; pass `--apply-data-limit false` explicitly if you previously disabled `OutlineServerApplyDataLimitOnAssociation`. |
| `UserDataUsageDefaultSortBy`, `GroupDataUsageDefaultSortBy` | `--sort-by`, `--user-sort-by`, `--group-sort-by` CLI options on `get-data-usage` and `report` | Dropped from SQLite `Settings`; CLI defaults remain `DefaultAscending` (users) and `DataUsedDescending` (groups). |
| `ss-uri-gen service` CLI subcommand | `ScheduledTasks:Enabled=true` on `ss-uri-gen-server` | Legacy tombstone subcommand removed from the CLI. |

### Owner management API

The `/manage/v1` API uses separate bearer tokens stored as SHA-256 hashes in
SQLite; user IDs and delivery links are not management credentials. Users can
manage their own tokens through the bot after securely linking their Telegram
account, and administrators can manage tokens with the CLI. Multiple named
tokens can be issued per user. Revocation takes effect without restarting the
server. The API is always registered; with no tokens, all management requests
are unauthorized. To restrict access further, apply network-level controls.

Back up the database before upgrading; older executables cannot read the upgraded schema.
Existing UUIDs remain valid as delivery secrets, while users receive stable numeric
IDs. Delivery secrets are distinct from IDs and management credentials.

To register, an administrator issues a single-use token from the shared database
working directory and securely sends it to the intended user:

```console
$ ss-uri-gen registration issue
$ ss-uri-gen registration issue --hours 48
```

Tokens expire after 24 hours by default; `--hours` accepts 1 through 168. An
advanced user can POST `{ "username": "alice", "registrationToken": "..." }`
to `/registration/v1/users` over HTTPS. The response includes the numeric
`userId` and an `accessToken` shown once. The same registration token cannot be
used again. To obtain your delivery secret without linking Telegram, authenticate
with the access token and call `GET /manage/v1/delivery-secret` (or `POST /manage/v1/delivery-secret/rotate` to replace it). Alternatively,
in private Telegram chat use `/register alice <registration-token>`; this creates
and links the account and shows the management token once. Do not send tokens in public chats. Telegram bot
chats are not end-to-end encrypted. If a response is lost after registration,
contact the administrator to issue a replacement management token via the CLI.

To link an existing account, POST to `/manage/v1/bot-link` with its management
bearer token, then send `/link <link-token>` to the bot in private. The link token
expires after one hour and can be used once; it is not the management token.
Unlink an existing association before changing users.

For CLI administration, run these from the shared database working directory:

```console
$ ss-uri-gen management-token add MyUser laptop <sha256-hex>
$ ss-uri-gen management-token issue MyUser phone
$ ss-uri-gen management-token list MyUser
$ ss-uri-gen management-token revoke MyUser phone
$ ss-uri-gen telegram association list
$ ss-uri-gen telegram association remove <telegram-user-id>
```

`telegram association list` prints each Telegram user ID with its linked user ID and user name.
`telegram association remove` deletes the association directly; it is intended for
operators and is not gated by the bot's self-service association switch.

A token is the unpadded base64url encoding of 32 cryptographically random bytes;
the submitted hash is the hexadecimal SHA-256 of those **bytes**, not the text
encoding. `ss-uri-gen management-token generate` can generate a token and its
hash locally without saving it. The CLI `management-token issue` saves the hash
and prints the token once; protect terminal output and transfer the token securely.
The `add` command accepts uppercase or lowercase hexadecimal. Backups and exported
hashes must remain protected.

Protect tokens, database backups, proxy logs and telemetry; never put bearer
tokens in URLs or logs. Server audit and request logs record non-secret request
paths (redacting secret path segments on delivery routes), the acting user name
and numeric user ID, the client/peer IP address, status codes, and mutation
results without logging passwords, tokens, or delivery secrets; protect those
logs as operational data.

Example `appsettings.json` for a reverse proxy:

```json
{
  "Management": {
    "TrustedProxies": [ "127.0.0.1" ]
  }
}
```

Registration and management require HTTPS. Direct TLS connections need no trusted proxy entry.
A TLS client certificate never replaces a token.
For TLS termination at a reverse proxy, list each proxy's actual socket IP (or `"unix"` for a Unix domain socket) in
`Management:TrustedProxies`. IPv4 loopback and IPv6 loopback are distinct.
The server ignores forwarded headers by default and accepts them only from
listed peers. Restrict direct access to the server and trusted proxy ports.
The proxy **must overwrite client-supplied forwarded headers**. In NGINX,
set `X-Forwarded-Proto` to `$scheme` and `X-Forwarded-For` to `$remote_addr`.
When stripping a path prefix, set
`X-Forwarded-Prefix` to that path without a trailing slash for Swagger UI and
ReDoc. Clear that header at the site root. See the [reverse proxy guide](docs/reverse-proxy-guide.md)
for the NGINX example and Cloudflare setup.

Use `Authorization: Bearer <token>` with these routes (also documented in Swagger
and ReDoc):

- `GET /manage/v1/groups` lists owned groups as `{ "id", "name", "isPublic" }`
  records. `POST /manage/v1/groups` with `{ "name": "alpha" }` creates a private
  group and returns 201 with `{ "id": 1 }`; use that numeric ID in all group
  routes. `PATCH` and `DELETE /manage/v1/groups/{groupId}` rename and delete an
  owned group. Renaming a group does not change its ID.
- `GET /manage/v1/groups/{groupId}/members` lists members of an owned group. Public
  groups list every user. Responses include each member's credential method and
  password when one is configured. `POST /manage/v1/groups/{groupId}/members` with
  `{ "users": ["alice", "bob"] }` adds users to a private group, and
  `DELETE /manage/v1/groups/{groupId}/members/{user}` removes one. These member
  changes return 409 for a public group because every user is already a member.
  `PUT /manage/v1/groups/{groupId}/members/{user}/credential` with
  `{ "method": "aes-256-gcm", "password": "..." }` sets or replaces a member's
  credential, and `DELETE` on the same path clears it without removing the
  membership. Setting a credential for a user who is not yet in a private group
  adds the membership automatically. This lets owners of manually configured
  servers provision the per-user passwords required outside the SSMv1 and
  Outline deployment paths.
- `PUT /manage/v1/groups/{groupId}/type` with `{ "type": "public" }` or
  `{ "type": "private" }` changes visibility. New groups are private until this
  request changes them. Switching to private keeps current members; switching to
  public adds every current user.
- `POST /manage/v1/pull` and `POST /manage/v1/deploy` pull server information or
  deploy local configuration for owned groups. The optional body
  `{ "groups": [1, 2] }` selects groups by numeric ID; an omitted or empty list
  targets every group owned by the authenticated user. The response is
  `{ "groups": [1], "failedGroups": [] }`. Unknown group IDs return 404 and groups
  owned by another user return 403; per-group remote failures are reported in
  `failedGroups` with HTTP 200.
- `GET /manage/v1/nodes` lists owned nodes with their group name, node name, UUID,
  and details. `POST /manage/v1/groups/{groupId}/nodes` with
  `{ "name": "node", "details": { ... } }` creates a node and returns 201 with
  `{ "id": "<UUIDv7>" }`. Use `/manage/v1/nodes/{nodeId}` to replace details
  (`PUT`), change `name`, `tcpFastOpen` or both (`PATCH`), or delete the node
  (`DELETE`). For example, `PATCH` with `{ "tcpFastOpen": true }` leaves the
  name unchanged. A rename alone preserves TFO and the node UUID.
- `GET`, `PUT`, and `DELETE /manage/v1/groups/{groupId}/ssmv1` read, set, and
  remove the SSMv1 server of an owned group. Set requests supply `baseUri` and/or
  `serverMethod`. A changed `baseUri` points the group at the new server but keeps
  the server method and stored traffic statistics; address-specific server info is
  refreshed by the next pull.
- `GET /manage/v1/groups/{groupId}/traffic` and `DELETE` on the same path query
  and remove SSMv1 traffic samples for an owned group. Optional `from` and `to`
  query values accept `yyyy-MM-dd` for whole UTC days (inclusive end) or
  `yyyy-MM-ddTHH:mm:ss` for second-precision instants (exclusive end). Deletion
  requires both values. GET also returns current Outline usage and per-user
  counters.
- `PATCH /manage/v1/user` with `{ "name": "new-name" }` changes the authenticated
  user's username while preserving user IDs, delivery secrets, memberships,
  remote Outline/SSMv1 names, ownership, and management tokens.
- `POST /manage/v1/bot-link` issues a single-use Telegram linking token.
- `GET /manage/v1/delivery-secret` returns the authenticated user's current online config delivery secret.
- `POST /manage/v1/delivery-secret/rotate` replaces the online config delivery secret.

Refreshing the delivery secret invalidates old dynamic URLs. Refresh clients' URLs
using `/get_online_config_links` or the CLI. The bot can refresh the secret with
`/rotate_delivery` in private chat.

Rename requests have JSON body `{ "name": "new-name" }`. Node create requests
use `{ "name": "node", "details": { ... } }`. A node `PUT` sends the details
object directly and replaces it in full. **Omitting `tcpFastOpen` resets it
to `false`, just like `deactivated`.** Details supply `host`, `port`, optional
`plugin`, `pluginVersion`, `pluginOptions`, `pluginArguments`, `deactivated`,
`tcpFastOpen`, `tags`, and `identityPsks`. Provide arrays for the last two
fields. Host, plugin and version are limited to 512 characters each. Options
and arguments allow 65,536 characters each. Each node allows up to 64 manual
tags and 64 identity PSKs of at most 512 characters each. The first occurrence
of each tag managed by [automatic rules](#automatic-node-tags) is exempt from
the limit. Additional copies count even if their case differs. If retiring a
rule leaves more than 64 manual tags, you can still edit other fields by
keeping the tag list unchanged.
Sending an empty `tags` array clears manual tags. Matching managed tags
are restored before the update returns. A group owner can
create nodes in their group; only the node owner can update or delete a node.
Groups linked to Outline or an SSMv1 server accept the same node and group
operations as unlinked groups; group rename/delete is rejected only if it would
affect another owner's nodes. Note that nodes added to an externally managed group
can collide with credentials synchronized from that server, so review such
changes before relying on per-user traffic accounting. Successful creates return
201 with the new ID; successful updates and deletes return 204 (except
`DELETE /manage/v1/groups/{groupId}/traffic`, which returns 200 with
`{ "removedSamples": ... }`); invalid input 400,
unauthenticated requests 401, unauthorized ownership 403, missing resources 404,
and conflicts 409. Keep older JSON-based writers stopped and maintain independent
backups.

### Connectivity probes

A probe tests nodes from its own network and reports the results to the server. It
acts for its owner: it receives every active node without a plugin in the groups
where the owner has a credential, together with that credential. Treat a probe token
like the owner's online config links.

```console
$ ss-uri-gen probe add MyUser MyProbe
$ ss-uri-gen probe edit MyProbe --new-name NewName --down-consecutive-failures 5
$ ss-uri-gen probe edit NewName --owner OtherUser
$ ss-uri-gen probe rotate-token NewName
$ ss-uri-gen probe list --owner OtherUser
$ ss-uri-gen probe status --groups MyGroupA MyGroupB
$ ss-uri-gen probe prune --older-than-days 30
$ ss-uri-gen probe remove NewName
```

The server stores only a hash of each token and shows the token once, when it is
created or replaced. Moving a probe to another owner replaces its token, discards
unfinished runs, and clears the probe's current view of all nodes.

> **After renaming a probe on the server, change the name in the probe's own configuration too.**
> Until the names match, the server rejects new runs with 409. A run that is already in progress can still finish.

Users can manage their own probes with a management token:

- `GET /manage/v1/probes` lists the user's probes with the times of their last run.
- `POST /manage/v1/probes` with `{ "name": "MyProbe", "downConsecutiveFailures": 3 }`
  creates a probe and returns its `id` and `token`. The threshold is optional (1-100).
- `PATCH /manage/v1/probes/{probeId}` changes `name`, `downConsecutiveFailures`, or both.
- `POST /manage/v1/probes/{probeId}/token/rotate` replaces the token.
- `DELETE /manage/v1/probes/{probeId}` deletes the probe and its history.
  It returns 409 if a tag rule references the probe. Only the local administrator can inspect and change those rules.
- `GET /manage/v1/connectivity?groupId=` returns how each probe currently sees each node.
  It lists every pair of a visible node and a probe, so that nodes not tested yet can be
  told from nodes that cannot be tested.
- `GET /manage/v1/nodes/{nodeId}/connectivity` returns past results, newest first. It
  covers the last 24 hours unless `from` or `to` is given, and accepts `probeId`,
  `limit` (default 200, maximum 1000), and `beforeRunId` for the next page.

Everyone can read the connectivity of nodes in public groups. For a private group,
only its members, its owner, and the owner of the node can. Responses never contain
addresses, credentials, or user names, but they do contain probe names.

A node is up when both TCP and UDP work, and one such result is enough to recover. It
is down after `downConsecutiveFailures` failures in a row; a new threshold applies
immediately. Results where the probe itself failed or does not support the node do
not count. Without a current result, a node is `up` with a null `lastObservedAt`.
Changing the node's connection settings or the owner's credential discards the
current status, but not the history. A probe that stops reporting keeps its last
status, so check `lastObservedAt`.

A credential is compared by its current value only. If it is changed and then changed
back before the probe reports again, the earlier status and pending results still apply.

`probeable` only describes the configuration: the node is active and has no plugin, and
the probe's owner has a credential for it. Otherwise it is `false` and there is no
status. It does not consider address families, which the server filters for each run by
the `ipv4` and `ipv6` values that the probe sends.

Probes use their own token with two endpoints:

- `POST /probe/v1/runs` with `{ "name": "MyProbe", "ipv4": true, "ipv6": true }` starts a
  run and returns its integer `runId` and the nodes to test. Each target includes
  a `tcpFastOpen` boolean for its TCP test. Changing that setting advances the
  node's `endpointVersion`, so the server discards results for the previous
  setting, even if the setting changes back. A probe with only one address
  family gets only nodes whose host is an address of that family. A probe can start one
  run every 60 seconds; an earlier request gets 429 with `Retry-After`. A run contains
  at most 10,000 nodes. If the probe can test more, the server rejects the run with 409
  instead of leaving some nodes out.
- `PUT /probe/v1/runs/{runId}/results` submits all results of the newest run at once.
  Return `endpointVersion` and `credentialHash` unchanged: the server drops results for
  nodes or credentials that changed in the meantime. Repeating the request is safe.

Probe tokens and management tokens are not interchangeable. Probes need HTTPS like
management clients, except when they connect directly over loopback or a Unix domain
socket. If a reverse proxy runs on the same host, **it must set forwarding headers**;
see the [reverse proxy guide](docs/reverse-proxy-guide.md#local-probes).

### Automatic node tags

Use `ss-uri-gen tag-rule` (alias `tr`) in the server's data directory. Only
the local CLI manages rules. **Use probes owned by trusted users** because
their reports can change which nodes subscribers receive. Let the probes run
for at least the configured number of consecutive failures before adding rules.
Adding a rule immediately takes over matching manual tags, ignoring case.

For example, use two local probes and two overseas probes to distinguish
local reachability, blocking and a general outage.

```console
$ ss-uri-gen probe list
$ ss-uri-gen tag-rule add reachable --any-up ChinaTelecom ChinaUnicom
$ ss-uri-gen tr add blocked --any-up US-LAX US-SFO --all-down ChinaTelecom ChinaUnicom
$ ss-uri-gen tr add down --all-down US-LAX US-SFO ChinaTelecom ChinaUnicom
$ ss-uri-gen tr list
$ ss-uri-gen tr explain MyGroupA MyNode
```

Each rule names one tag (1–512 characters) and at least one condition.
`--any-up` and `--any-down` require at least one listed probe in the specified
state. `--all-up` and `--all-down` require every listed probe in that state.
Conditions in one rule are combined with AND. Rules for the same tag are
combined with OR. Use the same spelling for the tag in every rule.
To change only the case of a managed tag, remove and recreate its rules or
rename it through a temporary name.
Probe names are case-sensitive. You can also use the numeric IDs from
`probe list`. Use `id:5` to select probe 5 if a probe is named `5`. The `id:`
prefix requires decimal digits with no sign or spaces. Both `add` and `edit`
show each selected probe by name and ID.

A probe can evaluate an active node without a plugin when its owner has a
credential for that group. An `any` condition needs at least one such probe.
An `all` condition needs **every** listed probe to be able to evaluate the node.
If any condition fails this check, the whole rule is inapplicable.
An unprobeable node counts as neither up nor down for that probe.

- If no rule for a tag applies, the node keeps every copy in its original spelling and position.
- If any applicable rule matches, the node gets one copy of the tag in the rule's spelling. If every applicable rule misses, all variants of that tag are removed.
- A probeable node with no current observation defaults to up. Changing the endpoint or credential can invalidate the previous observation. A probe that stops reporting keeps its last status indefinitely.
- Address families affect run targets only. A single-stack probe never receives a domain-name target. Its default up status can therefore prevent an `--all-down` rule from matching that node. Use dual-stack probes for domain names.

Rules are evaluated in the same transaction as an accepted report or a relevant
configuration change. Automatic tags work with the usual subscription filters.
Clearing tags through the CLI, management API or Telegram `tags=` immediately
restores any tags that still match.

`tr explain` opens the database read-only and leaves its contents and schema
unchanged. If no other connection has a [WAL database](https://www.sqlite.org/wal.html)
open, SQLite may need directory write permission to create temporary `-wal`
and `-shm` files. The output shows current tags, probeability, observation
validity, failure counts, latest TCP and UDP results, rule decisions and the action
for each tag (`Would assign`, `Would remove` or `Kept unchanged (not applicable)`).
A local error or unsupported test can update the report time without changing
the failure count.

Use the IDs from `tr list` to edit or remove rules. An edit replaces each
specified condition and keeps the others. Use `--clear-any-up`,
`--clear-all-up`, `--clear-any-down` or `--clear-all-down` to drop a condition.

```console
$ ss-uri-gen tr edit 1 --tag local --clear-any-up --all-up ChinaTelecom ChinaUnicom
$ ss-uri-gen tr remove 1
$ ss-uri-gen tr remove 2 3 --remove-assigned-tags
```

Renaming or deleting the last rule for a tag leaves its assignments as manual
tags. With `--remove-assigned-tags`, deletion clears a retired tag only on
nodes where at least one of the deleted rules applied. If rules remain for
that tag, they alone decide its value even with `--remove-assigned-tags`.
If none of them apply, the node keeps the tag unchanged. Remove all references
before deleting a probe or its owner. The CLI lists the blocking rule IDs and tags.

## Standalone connectivity probe

Use `ss-uri-gen probe` on the management host to [create and manage probes](#connectivity-probes).
Run **`ss-uri-gen-probe`** on the network you want to test. It talks to the API
server and needs no database or SQLite library.

1. On the management host, run `ss-uri-gen probe add MyUser MyProbe`. Save the
   token shown once. It gives access to the owner's node credentials.
2. Download the `ss-uri-gen-probe` archive for your OS and CPU from
   [Releases](https://github.com/database64128/shadowsocks-uri-generator/releases).
   The self-contained build is a trimmed, uncompressed single executable inside
   the `.tar.zst` archive. You can leave out the `.pdb` files. The framework-dependent
   build requires the .NET 11 runtime and the other files in its archive.
   On Linux, the self-contained build requires the system `libicu` package, like the other applications.
3. Create `appsettings.json` in the probe's working directory. Replace the URL,
   name and token below. Restrict read access to the service account, for example
   with mode `0600` on Unix. Enable automatic clock synchronization on the probe
   and nodes. Shadowsocks 2022 allows only 30 seconds of clock skew.
4. Run `ss-uri-gen-probe` from that directory, then check the results with
   `ss-uri-gen probe status` on the management host. Restart `ss-uri-gen-probe`
   after changing its configuration.

```json
{
  "Probes": [
    {
      "Name": "MyProbe",
      "APIBaseUrl": "https://api.example.com",
      "APIToken": "replace-with-the-43-character-probe-token",
      "Interval": "01:00:00",
      "Jitter": "00:05:00",
      "Timeout": "00:00:05",
      "DNSEndpoint": "one.one.one.one:53",
      "Concurrency": 32,
      "IPv4": true,
      "IPv6": true,
      "Fwmark": 0
    }
  ]
}
```

Each entry needs a distinct name matching its token. Use HTTPS for remote
servers. Direct local connections also accept `http://localhost:5000`,
`http://127.0.0.1:5000`, `http://[::1]:5000` or a Unix socket specified as
`http://unix:/run/server.sock`, `unix:/run/server.sock` or `unix:///run/server.sock`.
Append an optional API path prefix after the socket path, for example
`http://unix:/run/server.sock:/prefix`. On Windows, put a slash before the drive
letter, as in `http://unix:/C:/path/server.sock` or `http://unix:/C:/path/server.sock:/prefix`.
Remote HTTPS API requests follow system or environment proxy settings (use
`NO_PROXY` to exclude hosts). Loopback HTTP and HTTPS requests and Unix socket
requests bypass proxies and send no forwarding headers.

- Each entry runs independently. The first run waits a random time from zero
  to `Jitter` (default zero). Subsequent runs start `Interval` plus a fresh
  random delay apart. `Interval` must be at least one minute and `Jitter` at
  most one interval. If a run ends less than 30 seconds after the next one was
  due, the next one starts immediately. After a longer overrun, missed runs are
  skipped. Stopping the service discards unfinished results. Use the `TimeSpan`
  format `[d.]hh:mm:ss`. Write 24 hours as `1.00:00:00`.
- `Concurrency` limits simultaneous nodes per entry (1–256, default 32).
  Each node gets parallel TCP and UDP tests with independent `Timeout` values
  of 1–60 seconds. Enable at least one of `IPv4` and `IPv6`. These flags filter
  targets on the server only. On an IPv4-only machine, set `IPv6` to `false`.
  Resolving a node's address is outside the latency measurement. If the local
  system has no route or lacks support for an address family, the probe can try
  the next resolved address before connecting or sending data.
- The node receives `DNSEndpoint` as a host and port, for example `dns.example.org:53`
  or `[2001:db8::53]:53`. The probe never resolves that name locally. A valid
  matching reply to a query for the root NS records proves connectivity even
  if the resolver returns an error. UDP retries every second with a fresh encrypted packet.
- Each node gets **one TCP test**. If the node has TCP Fast Open enabled, the
  probe supplies the encrypted request at connect time. It never retries a failed
  connection with ordinary TCP. The probe warns once and uses ordinary TCP only
  when the OS explicitly rejects setting the Fast Open socket option. Linux and
  macOS may silently fall back under kernel policy without triggering this warning.
  A successful DNS exchange alone cannot prove
  that data traveled in the SYN, for example when the host has TFO disabled or
  has no cookie yet.
- A 409 when starting a run means that the name and token disagree or the probe
  has more than 10,000 eligible nodes. Check the logged server message. The probe
  waits for the next cycle. It submits the entire run in one PUT and drops the
  report on 404 or 409. For 429, 503 and transient failures, the probe retries
  with exponential backoff and jitter until the next scheduled run. The first
  PUT always gets a full 30 seconds, even if the next run is already due. Only
  its retries are limited by the next scheduled run. Backoff is capped at 60
  seconds. A server's `Retry-After` can extend the wait up to 15 minutes. The
  probe logs any runs it skips during that cooldown.

### Running the probe with systemd

Create a dedicated `ss-uri-gen-probe` system user. Install the executable in
`/usr/bin` and the [service file](systemd/system/ss-uri-gen-probe.service) in
`/etc/systemd/system`. Put the protected configuration in
`/etc/shadowsocks-uri-generator/probe/appsettings.json` and make the service
user its owner. Grant that account access to the socket if using one.

```console
# systemctl daemon-reload
# systemctl enable --now ss-uri-gen-probe.service
# journalctl -u ss-uri-gen-probe.service
```

`Fwmark` defaults to zero. A nonzero unsigned 32-bit value sets `SO_MARK` on
Linux or `SO_USER_COOKIE` on FreeBSD for node TCP and UDP sockets only. API
requests and system DNS lookups are unaffected. At startup the probe checks
each nonzero mark on a temporary UDP socket and exits if it cannot set the mark.
Other platforms reject a nonzero value.
For Linux 5.17 or newer, use `systemctl edit ss-uri-gen-probe.service` to
add the following drop-in and restart the service. On older kernels, replace
`CAP_NET_RAW` with `CAP_NET_ADMIN` (see [socket(7)](https://man7.org/linux/man-pages/man7/socket.7.html)).

```ini
[Service]
AmbientCapabilities=CAP_NET_RAW
CapabilityBoundingSet=CAP_NET_RAW
```

## Telegram Bot

The Telegram bot can act as a client portal for your service. A user ID is not a
secret and does not prove identity. Users can register with an administrator-issued,
single-use registration token in a private chat, or link an existing account using
a single-use linking token created through the authenticated API. Registration
through Telegram automatically links the new account. Telegram bot chats are not
end-to-end encrypted; use the API instead if exposing the token to Telegram is not
acceptable. A linked association authorizes the account immediately; there is no
separate administrator approval step, including for associations imported by the
rescue CLI.

In private chat, linked users can add a locally generated hash with
`/token_add <name> <sha256>`, list their names with `/token_list`, and revoke a
token with `/token_revoke <name>`. Bot token names cannot contain spaces. For
convenience, `/token_generate <name> confirm` generates and stores a token and
sends the plaintext once. This is less secure: the server and Telegram see it,
and Telegram bot chats are not end-to-end encrypted. The command displays this
warning without generating a token if `confirm` is omitted. If delivery fails,
revoke the name before trying again. Never submit the plaintext to `/token_add`.

See the full [command list](ShadowsocksUriGenerator.Chatbot.Telegram/UpdateHandler.cs) for what the bot can do. Some commands can be disabled in the config.

`/list_users` lists account names only. `/list_groups` lists every public group
plus the private groups you own or belong to; group owners are shown, and node
counts are intentionally omitted because they are not meaningful for private
groups.

To host your Telegram bot, register a bot at [Bot Father](https://t.me/BotFather) and get the bot token. For the server webhook, configure `TelegramBotWebhook:Url` and a randomly generated `TelegramBotWebhook:SecretToken` of 32–256 ASCII letters, digits, underscores or hyphens (you can generate one with `ss-uri-gen telegram generate-webhook-secret`). The server requires this secret and validates Telegram's `X-Telegram-Bot-Api-Secret-Token` header before accepting updates. Existing webhook deployments must set a strong secret before upgrading. Keep the token secret, use HTTPS and configure the proxy to forward the header without logging it.

Linked users can manage their resources in private chats. Commands use positional
arguments plus optional `key=value` fields. Wrap a name or value containing
spaces or double quotes in double quotes, doubling any literal double quote
inside. For example, `"Blue ""Desk"""` represents `Blue "Desk"`.

```text
/user_rename "New Name"
/group_create "My group"
/node_create "My group" "Node A" host=example.com port=8388 tcp_fast_open=true tags=tag1,tag2 ipsks=psk1
/node_update "My group" "Node A" port=8389 tcp_fast_open=false deactivated=true
/node_rename "My group" "Node A" "Node B"
/node_delete "My group" "Node B"
/group_rename "My group" "New group"
/group_delete "New group"
/ssmv1_set "New group" https://ssm.example.com/ method=2022-blake3-aes-256-gcm
/ssmv1_get "New group"
/ssmv1_remove "New group"
/list_group_members "New group"
/group_credentials "New group"
/group_generate_credentials "New group" aes-256-gcm alice bob --force
/group_list_user_psks "New group"
/group_credential_set "New group" alice aes-256-gcm "correct horse battery staple"
/group_credential_remove "New group" alice
/group_type_set "New group" public
/group_member_add "New group" alice bob
/group_member_remove "New group" bob
/group_pull "New group"
/group_deploy
```

`/group_pull` and `/group_deploy` default to every group owned by the linked
user; pass one or more group names to limit the operation. Public groups include
all users, so `/group_member_add` and `/group_member_remove` only work on
private groups. Switch a group with `/group_type_set` before changing its member
list. `/list_group_members` is the single member-listing command: group owners
also see the group type and which members have credentials, while other users
see the name-only view when the administrator allows it.
`/group_credentials` shows the member passwords,
`/group_credential_set` stores a password from the command text, and setting a
credential for a user who is not yet a private-group member adds that membership
automatically, matching the CLI. `/group_generate_credentials` generates
credentials for the named users or `--all`; use `--force` to replace existing
ones. `/group_list_user_psks` prints the compact user-to-PSK mapping. Telegram bot
chats are not end-to-end encrypted; use the HTTP API instead if sending passwords
through Telegram is not acceptable.
The CLI `group pull` and `group deploy` commands keep their administrator
behavior: without group names they operate on every group.
`/ssmv1_set` accepts a base URI, a `method` field, or both; omit the base URI to
change only the method of an existing association. `/ssmv1_remove` clears the
association and its stored statistics.

`/node_create` accepts `host`, `port`, `plugin`, `plugin_version`, `plugin_options`,
`plugin_arguments`, `deactivated`, `tcp_fast_open=true|false`, `tags` and `ipsks`.
Node details show the TFO setting. `/node_update` accepts the same fields and
changes only the fields you supply. An empty value clears a text
field, and an empty `tags=` or `ipsks=` clears the list. [Automatic node tags](#automatic-node-tags)
that still match are restored immediately. The ownership and conflict
rules above also apply. `/link` and `/unlink` update SQLite atomically.
The commands are also available in the long-polling bot. When the webhook queue
is full the server returns 503 so Telegram can retry; webhook delivery is not
exactly-once, so check the outcome before repeating a command.

Configure Telegram bot options under the `TelegramBot` section in `appsettings.json`
for either the webhook host (`ss-uri-gen-server`) or the standalone long-polling
host (`ss-uri-gen-chatbot-telegram-long-polling`):

```json
{
  "TelegramBot": {
    "BotToken": "YOUR_BOT_TOKEN",
    "ServiceName": "",
    "UsersCanSeeAllUsers": false,
    "UsersCanSeeAllGroups": false,
    "UsersCanSeeGroupDataUsage": false,
    "UsersCanSeeGroupDataLimit": false,
    "AllowChatAssociation": true
  }
}
```

- `BotToken`: Telegram bot token from BotFather (or set via the standard `TelegramBot__BotToken` environment variable).
- `ServiceName`: Optional service name shown in `/start` welcome messages.
- `UsersCanSeeAllUsers`: Whether users may view all registered users and their usage/limits (default `false`).
- `UsersCanSeeAllGroups`: Whether users may see all groups instead of only public, owned, or joined groups (default `false`).
- `UsersCanSeeGroupDataUsage`: Whether users may query group data usage (default `false`).
- `UsersCanSeeGroupDataLimit`: Whether users may view group data limits (default `false`).
- `AllowChatAssociation`: Whether users can register, link, or unlink their Telegram account via the bot (default `true`).

When using webhook mode in `ss-uri-gen-server`, also configure `TelegramBotWebhook`
in `appsettings.json` (generate `SecretToken` with `ss-uri-gen telegram generate-webhook-secret`):

```json
{
  "TelegramBotWebhook": {
    "RoutePattern": "/flight-attendant",
    "Url": "https://example.com/your-secret-path/flight-attendant",
    "SecretToken": "GENERATED_WEBHOOK_SECRET"
  }
}
```

For the standalone long-polling bot (`ss-uri-gen-chatbot-telegram-long-polling`),
point `ConnectionStrings:Storage` (default `Data Source=data.db`) to the shared SQLite database if
it is not in the working directory, and do not run a webhook bot at the same time:

```console
$ ss-uri-gen-chatbot-telegram-long-polling
```

## License

- This project is licensed under [GPLv3](LICENSE).
- The icons are from [Material Design Icons](https://materialdesignicons.com/) and are licensed under the [Pictogrammers Free License](https://dev.materialdesignicons.com/license).
- [`System.CommandLine`](https://github.com/dotnet/command-line-api) is licensed under the MIT license.
- [`Telegram.Bot`](https://github.com/TelegramBots/Telegram.Bot) is licensed under the MIT license.

© 2026 database64128
