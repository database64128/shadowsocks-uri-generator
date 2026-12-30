# Reverse Proxy Guide

The Shadowsocks URI Generator API server is required to be used with a reverse proxy.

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

When the proxy strips a path prefix, set `X-Forwarded-Prefix` to that public path without a trailing slash. Swagger UI and ReDoc use it to address the API. At the site root, use `proxy_set_header X-Forwarded-Prefix "";` to suppress any client-supplied prefix.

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
