# Reverse proxy configs

Alternatives to a tunnel (`cloudflared`/`ngrok`) for exposing Index2SP's webhook listener,
for when you already run one of these on a public-facing box. Use **one** of these, not a
tunnel as well.

- [`nginx.conf`](nginx.conf) — nginx server block
- [`Caddyfile`](Caddyfile) — Caddy (automatic HTTPS)
- [`iis-web.config`](iis-web.config) — IIS, via Application Request Routing + URL Rewrite
  (needs a one-time server-wide setting enabled first — see the comments in the file)

All three assume Index2SP is running on the same machine with its config defaults
(`listenAddress: "127.0.0.1"`, `port: 8787`) and proxy everything through untouched — Index2SP's
own routing already handles `/health` and whatever `webhookPath` you've configured, and 404s
everything else. Each raises the proxy's own request-size limit above Index2SP's 30 MB cap
(Kestrel's own limit for Pebble's audio uploads), since every one of these three defaults lower
than that and would otherwise reject uploads before Index2SP ever sees them.

Point Pebble's webhook at `https://<your-domain><webhookPath>` once the proxy is up, same as
the [tunnel setup](../README.md#set-up) — the choice between tunnel and reverse proxy doesn't
change anything else in Index2SP's own configuration.

## Timeline page

The optional [timeline page](../README.md#configure) lives at `/timeline` on the same listener.
[`iis-timeline-web.config`](iis-timeline-web.config) publishes just that page as its own IIS site
(own hostname, HTTPS), keeping the webhook separate; follow the comments in the file.

Its live feed is a WebSocket on the page's own address (and on `/timeline/live`). Caddy and
cloudflared pass that through on their own; the nginx config has a block for it; IIS needs the
**WebSocket Protocol** feature installed (Server Manager → Web Server → Application Development),
and nothing in web.config (its `webSocket` section is locked, so setting it there breaks the site
with a 500.19).

The webhook configs and tunnels above forward every path, so once the timeline is enabled it's
also reachable, behind its password, on your webhook's hostname. To keep it off there in IIS, add
this rule above the existing one in `iis-web.config`:

```xml
<rule name="No timeline here" stopProcessing="true">
  <match url="^timeline(/.*)?$" />
  <action type="CustomResponse" statusCode="404" statusReason="Not Found" statusDescription="Not Found" />
</rule>
```
