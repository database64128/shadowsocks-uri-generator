# Reverse Proxy Guide

The Shadowsocks URI Generator API server requires HTTPS for registration and management. Usually, a reverse proxy on the same host handles TLS. Behind a CDN, the server can also [handle TLS itself](#direct-tls-behind-a-cdn).

## Trusted proxies

The server ignores forwarded headers by default. Add the proxy's connecting IP address to `Management:TrustedProxies` in `appsettings.json`. For the TCP example below, use `["::1"]`.

For a Unix domain socket, set the Kestrel URL to `http://unix:<socket-path>` and use `proxy_pass http://unix:<socket-path>:/;` in the NGINX example. Replace `<socket-path>` with the same absolute socket path in both settings. Add `unix` to the trusted proxies in `appsettings.json`.

```json
{
  "Management": {
    "TrustedProxies": ["unix"]
  }
}
```

The case-insensitive `unix` entry trusts every Unix domain socket listener in this server. Restrict access to each socket and its parent directory to the server and trusted proxy accounts. You can list TCP proxy IP addresses alongside `unix`.

Configure NGINX to overwrite the client’s forwarded headers. The server uses only the rightmost value of `X-Forwarded-For`, `X-Forwarded-Proto` and `X-Forwarded-Prefix` from a trusted proxy. It ignores `X-Forwarded-Host`.

Set `X-Forwarded-For` to `$remote_addr` to discard any client-supplied address chain. For direct connections this is the client address. Behind Cloudflare, configure [ngx_http_realip_module](https://nginx.org/en/docs/http/ngx_http_realip_module.html) with only Cloudflare’s trusted ranges as shown below so NGINX resolves the client address before forwarding.

When the proxy strips a path prefix, set `X-Forwarded-Prefix` to that public path without a trailing slash. Swagger UI and ReDoc use it to address the API. At the site root, use `proxy_set_header X-Forwarded-Prefix "";` to suppress any client-supplied prefix. Leave `PathBase` empty when the proxy strips that prefix; if the server handles the prefix via `PathBase` instead, forward the path unchanged and do not send `X-Forwarded-Prefix` for the same prefix.

## Local probes

[Connectivity probes](../README.md#connectivity-probes) on the same host may use `/probe/v1` over plain HTTP when they connect directly over loopback or a Unix domain socket. A reverse proxy on that host connects the same way. The server can only tell them apart by the `Forwarded` and `X-Forwarded-*` headers.

> [!WARNING]
> **Always set `X-Forwarded-For` and `X-Forwarded-Proto` in the proxy, as in the example below.** Without any forwarding header, the server mistakes plain HTTP requests from the Internet for a local probe. It would then accept probe tokens and return node credentials without encryption. `proxy_pass` alone does not add these headers.

With the headers in place, `/probe/v1` requires HTTPS through a trusted proxy, just like `/manage/v1`. `/manage/v1` never accepts plain HTTP from local clients.

For stricter setups:

- Give local probes their own Unix domain socket or port, and do not use it for the proxy. For example, set `Urls` to `http://[::1]:20477;http://unix:/run/ss-uri-gen/probe.sock`. The server applies the same rules to every listener, so the proxy still has to set the headers.
- Restrict the socket and its parent directory to the accounts of the server and the probe, for example with directory mode `0750` and a shared group. Anyone who can open the socket can send plain HTTP requests to `/probe/v1`.
- If all probes run on this host, block `/probe/` in the proxy.

## NGINX Example

```nginx
http {
    server {
        location /ad304cf2-98f8-44d3-824d-b8931d5e724c/ {
            # The / at the end is significant.
            proxy_pass http://[::1]:20477/;

            proxy_pass_request_headers on;

            # Other possible values: $proxy_host, $http_host
            proxy_set_header Host $host;

            proxy_set_header X-Forwarded-For $remote_addr;
            proxy_set_header X-Forwarded-Prefix /ad304cf2-98f8-44d3-824d-b8931d5e724c;

            proxy_set_header X-Forwarded-Proto $scheme;

            proxy_set_header Upgrade $http_upgrade;
            proxy_set_header Connection $http_connection;
        }
    }
}
```

If you use Cloudflare reverse proxy, include this snippet in your `http` block:

```nginx
# Trust Cloudflare IP addresses to get client IP.
# Source: https://www.cloudflare.com/ips/
# Last updated: 2021-07-18

set_real_ip_from  103.21.244.0/22;
set_real_ip_from  103.22.200.0/22;
set_real_ip_from  103.31.4.0/22;
set_real_ip_from  104.16.0.0/13;
set_real_ip_from  104.24.0.0/14;
set_real_ip_from  108.162.192.0/18;
set_real_ip_from  131.0.72.0/22;
set_real_ip_from  141.101.64.0/18;
set_real_ip_from  162.158.0.0/15;
set_real_ip_from  172.64.0.0/13;
set_real_ip_from  173.245.48.0/20;
set_real_ip_from  188.114.96.0/20;
set_real_ip_from  190.93.240.0/20;
set_real_ip_from  197.234.240.0/22;
set_real_ip_from  198.41.128.0/17;
set_real_ip_from  2400:cb00::/32;
set_real_ip_from  2606:4700::/32;
set_real_ip_from  2803:f800::/32;
set_real_ip_from  2405:b500::/32;
set_real_ip_from  2405:8100::/32;
set_real_ip_from  2a06:98c0::/29;
set_real_ip_from  2c0f:f248::/32;
real_ip_header    X-Forwarded-For;
real_ip_recursive on;
```

## Direct TLS behind a CDN

The server can accept connections from a CDN without a local reverse proxy. It then has to verify the CDN's TLS client certificate, or anyone who finds the server's address can bypass the CDN.

This example uses Cloudflare's [Authenticated Origin Pulls](https://developers.cloudflare.com/ssl/origin-configuration/authenticated-origin-pull/):

1. In the Cloudflare dashboard, set the encryption mode to **Full (strict)**, and turn on **Always Use HTTPS** and **Authenticated Origin Pulls**.
2. Save [Cloudflare's CA certificate](https://developers.cloudflare.com/ssl/static/authenticated_origin_pull_ca.pem) as `origin-pull-ca.pem` next to `appsettings.json`. This is not the Cloudflare Origin CA certificate.
3. Add the CA and an HTTPS endpoint to `appsettings.json`, then restart the server:

```json
{
  "PathBase": "/ad304cf2-98f8-44d3-824d-b8931d5e724c",
  "ClientCertificates": {
    "TrustedCAPath": "origin-pull-ca.pem"
  },
  "Kestrel": {
    "Endpoints": {
      "Https": {
        "Url": "https://*:443",
        "Certificate": {
          "Path": "origin.pem",
          "KeyPath": "origin.key"
        }
      }
    }
  }
}
```

`PathBase` is optional (leave it empty to serve at `/`). When set, matching is case-sensitive and applies to every route and listener—including Swagger UI, ReDoc, OpenAPI, the Telegram webhook (`TelegramBotWebhook:RoutePattern`), and [local probes](#local-probes) (append `:/<prefix>` to a Unix socket probe `APIBaseUrl`)—and requests outside the prefix return `404`. The other options are [Kestrel's own](https://learn.microsoft.com/aspnet/core/fundamentals/servers/kestrel/endpoints). `Kestrel:Endpoints` replaces `Urls`, so list every listener there, including one for [local probes](#local-probes).

> [!WARNING]
> **Cloudflare's CA certificate is shared by all of its customers.** It proves that a connection comes from Cloudflare, but not that it comes from your zone. Another customer can point their own zone at your server. To rule this out, use zone-level or per-hostname Authenticated Origin Pulls with a client certificate from your own CA, and set `TrustedCAPath` to the root certificate of that CA.

### The CA file

- The file may contain several CA certificates in PEM format. At least one must be a self-signed root certificate that is currently valid. The server does not start if the file contains a damaged certificate, a private key, or a certificate that is not a CA.
- Only these CAs are trusted, not those of the operating system. The client certificate must be valid for client authentication or have no extended key usage.
- The server reads the file only at startup. To replace a CA, add the new certificate next to the old one, starting on a new line, and restart the server. Remove the old one after the CDN has switched, and restart again.
- The server does not check whether a certificate has been revoked.

### Which connections are checked

- When `TrustedCAPath` is set, every HTTPS endpoint requires a client certificate. To make an exception, set `ClientCertificateMode` for a single endpoint or SNI name, for example to `NoCertificate`. An exception for an SNI name applies to every client that sends that name. `Kestrel:EndpointDefaults:ClientCertificateMode` has no effect.
- Plain HTTP and Unix domain socket listeners are not checked. Every listener serves the same routes, so a public listener without the check bypasses it for the whole API.
- Everything that connects to a checked endpoint needs a certificate. Remote probes and the Telegram webhook therefore have to use the CDN's address.
- Management, probe, and webhook tokens are still required.
- Leave HTTP/3 off, which is the default, unless you need it. Cloudflare does not. The check also works with HTTP/3, but .NET may first try to download a missing issuer certificate from a URL that the client chose.

### Differences from a local reverse proxy

- The server only sees the connection from the CDN. It cannot tell whether the client used HTTPS to reach the CDN, so enforce HTTPS there.
- To serve the API under a path prefix without a reverse proxy or CDN path rewriting, set `PathBase` in `appsettings.json` to match `ApiServerBaseUrl`. If the CDN strips that prefix before forwarding, leave `PathBase` empty.
- Logs contain the address of the CDN instead of the client's. `Management:TrustedProxies` accepts only single IP addresses, not the CDN's address ranges.

### Troubleshooting

Rejected connections are not logged by default. To see them, temporarily add this to `Logging:LogLevel`:

```json
"Microsoft.AspNetCore.Server.Kestrel.Https": "Debug"
```

The log shows that a certificate was rejected, but not why. Do not lower the level of `Microsoft.AspNetCore` as a whole, because its logs can contain request paths with delivery secrets.
