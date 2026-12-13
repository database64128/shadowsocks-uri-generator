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

Configure NGINX to overwrite `X-Forwarded-Proto` and `X-Real-IP`. The server uses the rightmost protocol and a single valid `X-Real-IP`, falling back to the rightmost `X-Forwarded-For` address. It ignores `X-Forwarded-Host`. If you use Cloudflare, configure its IP ranges once in NGINX's [real IP module](https://nginx.org/en/docs/http/ngx_http_realip_module.html) so `$remote_addr` contains the client IP.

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

            proxy_set_header X-Real-IP $remote_addr;

            # Use this if this is the terminating reverse proxy.
            # $proxy_add_x_forwarded_for is an alias for '$http_x_forwarded_for, $remote_addr'.
            proxy_set_header X-Forwarded-For $proxy_add_x_forwarded_for;

            # Use this if the incoming traffic is proxied.
            #proxy_set_header X-Forwarded-For '$http_x_forwarded_for, $realip_remote_addr';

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
