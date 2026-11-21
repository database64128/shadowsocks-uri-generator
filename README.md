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
- Retrieve user credentials automatically from Outline servers, or add credentials manually in plaintext or `base64url`.
- Gather data usage statistics from Outline servers.
- Generate data usage report and export as CSV.
- Manage data usage limit on users and groups. Enforce data limit on Outline servers.
- Generate [SIP002](https://shadowsocks.org/en/spec/SIP002-URI-Scheme.html) `ss://` URLs for users.
- Support for [SIP003](https://shadowsocks.org/en/spec/Plugin.html) plugins.
- Online config delivery with support for [Open Online Config](https://github.com/Shadowsocks-NET/OpenOnlineConfig), [SIP008](https://shadowsocks.org/en/wiki/SIP008-Online-Configuration-Delivery.html), and V2Ray outbound files.
- Run as a service to execute scheduled tasks.
- Easy user interactions via [Telegram bots](https://core.telegram.org/bots).

## Build

Prerequisites: .NET 11 SDK

```console
$ # Build with Release configuration
$ dotnet build -c Release

$ # Publish as framework-dependent
$ dotnet publish ShadowsocksUriGenerator.CLI -c Release

$ # Publish as self-contained for Linux x64
$ dotnet publish ShadowsocksUriGenerator.CLI -c Release \
    -p:PublishSingleFile=true \
    -p:PublishTrimmed=false \
    -p:DebuggerSupport=false \
    -p:EnableUnsafeBinaryFormatterSerialization=false \
    -p:EnableUnsafeUTF7Encoding=false \
    -p:InvariantGlobalization=true \
    -r linux-x64 --self-contained
```

## API Server

The API Server provides an API endpoint for basic management tasks and online config.

To start the server, simple run the binary or start the systemd service:

```console
$ ss-uri-gen-server
```

```console
$ systemctl --user enable --now ss-uri-gen-server.service
```

Some `appsettings.json` samples are included in the project directory. `appsettings.systemd.json` is configured to use the systemd logging format.

API documentation is available at `/swagger/` (Swagger UI) and `/api-docs/`
(ReDoc); the OpenAPI document is at `/swagger/v1/swagger.json`. When using a
reverse-proxy prefix, expose these routes under that prefix too.

To run scheduled tasks in the server, set `ScheduledTasks:Enabled` to `true` in
server configuration (or set the environment variable `ScheduledTasks__Enabled=true`).
The task interval and operations are configured through the existing CLI settings.
The worker is disabled by default to avoid running it twice during an upgrade:
stop the separate `ss-uri-gen service` before enabling it in the server. In the
experimental SQLite delivery mode described below, the worker uses SQLite as well.
A database transaction cannot undo remote calls or generated files; in particular,
SSMv1 statistics cleared remotely can be lost if a request or database commit
fails. Monitor worker errors and maintain independent backups.

To generate API URLs and tokens, make sure to set `ApiServerBaseUrl` and `ApiServerSecretPath`.
The secret path is a **URL-generation setting**, not an access-control rule in the
server. Configure a reverse proxy to accept that prefix and strip it before
forwarding requests to the server's root routes, and restrict direct access to the
server. Treat user IDs and generated links as credentials; a secret path alone is
not a substitute for authentication or transport security.

```console
$ # Set ApiServerBaseUrl and ApiServerSecretPath.
$ ss-uri-gen settings set --api-server-base-url https://example.com --api-server-secret-path 8c1da4d8-8684-4a2c-9abb-57b9d5fa7e52
$ # Get API URLs and tokens from CLI.
$ ss-uri-gen online-config get-links
```

Linked Telegram users can get their API URLs and tokens from the Telegram bot by executing `/get_online_config_links`.

## CLI

The CLI is the primary management tool for Shadowsocks URI Generator.

```console
$ # See usage guide.
$ ss-uri-gen --help

$ # Enter interactive mode (REPL).
$ ss-uri-gen interactive

$ # Configure the scheduled worker; enable it in the server configuration.
$ ss-uri-gen settings set --service-run-interval-secs 3600 --service-pull-from-servers true --service-generate-online-config true

$ # Add users.
$ ss-uri-gen user add MyUserA MyUserB

$ # Add groups.
$ ss-uri-gen group add MyGroupA MyGroupB

$ # Add a new node.
$ ss-uri-gen node add MyGroupA MyNodeA 1.1.1.1 853

$ # Add a new node with v2ray-plugin.
$ ss-uri-gen node add MyGroupB MyNodeB 1.1.1.1 853 --plugin v2ray-plugin --plugin-opts "tls;host=cloudflare-dns.com"

$ # Deactivate a node to exclude it from delivery.
$ ss-uri-gen node deactivate MyGroupB MyNodeB

$ # Join a group.
$ ss-uri-gen user join MyUserB MyGroupB

$ # Add multiple users to a group.
$ ss-uri-gen group add-user MyGroupA MyUserA MyUserB

$ # Add a credential associating MyGroupA with MyUserA.
$ ss-uri-gen user add-credential MyUserA MyGroupA --method aes-256-gcm --password MyPassword

$ # Add a credential in base64url.
$ ss-uri-gen user add-credential MyUserB MyGroupA --userinfo-base64url eGNoYWNoYTIwLWlldGYtcG9seTEzMDU6TXlQYXNzd29yZA

$ # Print a user's ss:// links.
$ ss-uri-gen user get-ss-links MyUserA

$ # Get a user's data usage metrics.
$ ss-uri-gen user get-data-usage MyUserA

$ # Get a group's data usage metrics.
$ ss-uri-gen group get-data-usage MyGroupA

$ # Generate Open Online Config (OOC) v1 files.
$ ss-uri-gen online-config generate

$ # Print all users' Open Online Config (OOC) v1 delivery URLs.
$ ss-uri-gen online-config get-links

$ # Associate a group with an Outline server.
$ ss-uri-gen outline-server add MyGroupA '{"apiUrl":"https://localhost/example","certSha256":"EXAMPLE"}'

$ # Change Outline server settings.
$ ss-uri-gen outline-server set MyGroupA --name MyOutlineA --hostname github.com --metrics true

$ # Pull updates from Outline server.
$ ss-uri-gen outline-server pull MyGroupA

$ # Deploy local configuration to Outline server.
$ ss-uri-gen outline-server deploy MyGroupA

$ # Generate data usage report and export as CSV to current directory.
$ ss-uri-gen report --csv-outdir .

$ # Set default user for Outline server's access key id 0.
$ ss-uri-gen settings set --outline-server-global-default-user MyUserA

$ # Settings: change the online configuration generation output directory to 'sip008'.
$ ss-uri-gen settings set --online-config-output-directory sip008

$ # Rescue tool: reconstruct JSON files from generated online config.
$ ss-uri-gen-rescue --online-config-dir /path/to/online/config --output-dir /path/to/output
```

### SQLite migration (in progress)

The rescue tool can import legacy `Users.json`, `Nodes.json`, `Settings.json`, and
`TelegramBotConfig.json` into a new SQLite database without modifying the source
files. It refuses to overwrite an existing destination:

```console
$ ss-uri-gen-rescue migrate-json --source-dir /path/to/legacy/data --database /path/to/new/data.db
$ # Alternatively, recover the available user and node data from static online config.
$ ss-uri-gen-rescue restore-db --online-config-dir /path/to/online/config --database /path/to/new/data.db
```

Recovery from online config is incomplete: settings and Telegram configuration are
not included, and some server metadata and ownership information cannot be recovered.
Both commands refuse to overwrite a database. Keep independent backups.

The database contains passwords and bot credentials; protect it like the JSON
files. The main CLI supports `settings get/set`, `user`, `group`, and `node`
`add/list/rename/remove`, `group edit/get/add-users/remove-users/list-users/list-user-psks/pull/deploy` and credential commands,
`node edit/list-annotations/activate/deactivate`, tag and ownership commands,
`user join/leave/add-credential/remove-credentials/list-credentials/get-ss-links` and ownership commands, user and group data usage and limits,
Outline server commands, `report`, and `online-config generate/get-links/clean` against SQLite when passed `--sqlite`, for example
`ss-uri-gen --sqlite settings set --service-run-interval-secs 3600`. Other commands reject
`--sqlite` rather than silently accessing JSON. User removal clears database
ownership and Telegram associations; user rename, group pull/deploy, and Outline
operations may call remote servers, whose effects cannot be rolled back if the database transaction fails.
The Telegram configuration CLI also accepts `--sqlite` for `config get/set`; updates preserve existing chat
associations. Without that option both CLIs still use JSON, whose changes are not reflected in
SQLite. Do not remove the JSON files or rely on SQLite as the complete live storage
backend yet. EF Core does not support Native AOT or trimming for these executables.

For isolated server testing only, migrate to `data.db` in the server's working
directory, stop all JSON-based writers and set `Storage:UseSqlite=true` (or
`Storage__UseSqlite=true`). Delivery requests, the webhook bot and the optional
scheduled worker then use the database. The separate long-polling bot also accepts
`Storage__UseSqlite=true`; run only one bot instance at a time. The JSON-backed
CLIs must remain stopped to avoid divergent data. If legacy JSON exists without
`data.db`, SQLite mode refuses to start rather than silently creating an empty
database. It is not a complete migration path.

### Owner management API (experimental)

In isolated SQLite mode, administrators can enable `/manage/v1` for users with
separately provisioned bearer tokens. Generate a random token and its SHA-256
hash with `ss-uri-gen generate-management-token`. Give the token to its user
through a secure channel; place **only the hash**, mapped to that user's ID, in
protected server configuration. User IDs and delivery links are not management
credentials. Multiple tokens may map to the same user. Remove a hash and restart
the server to revoke its token. Protect token output, configuration, backups,
proxy logs and telemetry; never include bearer tokens in URLs or logs.

Example `appsettings.json` (replace the placeholder hash and user ID):

```json
{
  "Storage": { "UseSqlite": true },
  "Management": {
    "Enabled": true,
    "Tokens": { "SHA256_HASH_HEX": "USER_ID" },
    "TrustedProxies": [ "127.0.0.1" ]
  }
}
```

Management requires HTTPS. Direct TLS connections need no trusted proxy entry.
For TLS termination at a reverse proxy, list each proxy's actual socket IP in
`Management:TrustedProxies`. The proxy **must discard client-supplied forwarded
headers** and set its own `X-Forwarded-Proto` based on the client connection;
restrict direct access to the server and trusted proxy ports. Forwarded HTTPS
headers from unlisted peers do not authorize management requests. The server's
existing general forwarded-header behavior trusts all proxies, so restricting
network access remains essential for the rest of the application too.

Use `Authorization: Bearer <token>` with these routes (also documented in Swagger
and ReDoc):

- `GET /manage/v1/groups` lists owned groups; `POST`, `PATCH`, and `DELETE`
  `/manage/v1/groups/{group}` create, rename, and delete an owned group.
- `GET /manage/v1/nodes` lists owned nodes; `POST`, `PUT`, `PATCH`, and `DELETE`
  `/manage/v1/groups/{group}/nodes/{node}` create, update, rename, and delete a node.

Rename requests have JSON body `{ "name": "new-name" }`. Node create/update
requests supply `host`, `port`, optional `plugin`, `pluginVersion`,
`pluginOptions`, `pluginArguments`, `deactivated`, `tags`, and `identityPsks`;
provide arrays for the last two fields. A group owner can create nodes in their
group; only the node owner can update or delete a node. Group rename/delete is
rejected if it would affect another owner's nodes; externally managed groups
cannot be deleted. A successful mutation returns 204, invalid input 400,
unauthenticated requests 401, unauthorized ownership 403, missing resources
404, and conflicts 409. This API shares the experimental mode's limitations:
keep JSON-based writers stopped and maintain independent backups.

## Telegram Bot

The Telegram bot can act as a client portal for your service. The user ID is used as the secret key for authentication.

Send your users their user ID, so they can use `/link <user_id>` to link their Telegram account to their registered user.

See the full [command list](ShadowsocksUriGenerator.Chatbot.Telegram/UpdateHandler.cs) for what the bot can do. Some commands can be disabled in the config.

To host your Telegram bot, register a bot at [Bot Father](https://t.me/BotFather) and get the bot token. For the server webhook, configure `TelegramBotWebhook:Url` and a randomly generated `TelegramBotWebhook:SecretToken` of 32–256 ASCII letters, digits, underscores or hyphens. The server requires this secret and validates Telegram's `X-Telegram-Bot-Api-Secret-Token` header before accepting updates. Existing webhook deployments must set a strong secret before upgrading. Keep the token secret, use HTTPS and configure the proxy to forward the header without logging it.

In experimental SQLite mode, linked users can manage their resources in private
chats. Commands accept a JSON object following the command, so names can contain
spaces. For example:

```text
/create_group {"group":"My group"}
/create_node {"group":"My group","node":"Node A","details":{"host":"example.com","port":8388,"tags":[],"identityPsks":[]}}
/rename_node {"group":"My group","node":"Node A","name":"Node B"}
/delete_node {"group":"My group","node":"Node B"}
/rename_group {"group":"My group","name":"New group"}
/delete_group {"group":"New group"}
```

`/update_node` uses the same fields as `/create_node` and replaces the node's
details; optional fields are the same as the HTTP API. The ownership and
conflict rules above also apply. `/link` and `/unlink` update SQLite atomically.
The commands are also available in the long-polling bot when SQLite mode is enabled;
they are not available in its legacy JSON mode.

For the separate long-polling bot, choose one of the following methods:

```console
$ # Method 1: Set the bot token in the config.
$ ss-uri-gen-chatbot-telegram config set --bot-token "1234567:4TT8bAc8GHUspu3ERYn-KGcvsvGB9u_n4ddy"
$ # Start the bot.
$ ss-uri-gen-chatbot-telegram
```

```console
$ # Method 2: Set the bot token as an environment variable.
$ export TELEGRAM_BOT_TOKEN="1234567:4TT8bAc8GHUspu3ERYn-KGcvsvGB9u_n4ddy"
$ # Start the bot.
$ ss-uri-gen-chatbot-telegram
```

```console
$ # Method 3: Start the bot and pass the bot token as an argument.
$ ss-uri-gen-chatbot-telegram --bot-token "1234567:4TT8bAc8GHUspu3ERYn-KGcvsvGB9u_n4ddy"
```

## License

- This project is licensed under [GPLv3](LICENSE).
- The icons are from [Material Design Icons](https://materialdesignicons.com/) and are licensed under the [Pictogrammers Free License](https://dev.materialdesignicons.com/license).
- [`System.CommandLine`](https://github.com/dotnet/command-line-api) is licensed under the MIT license.
- [`Telegram.Bot`](https://github.com/TelegramBots/Telegram.Bot) and [`Telegram.Bot.Extensions.Polling`](https://github.com/TelegramBots/Telegram.Bot.Extensions.Polling) are licensed under the MIT license.

© 2025 database64128
