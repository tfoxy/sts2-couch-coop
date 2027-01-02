# Local Network Access and mixed content: what browsers allow

By default, the "Website" QR option opens the dedicated HTTPS client (`godot-couch.pages.dev`) for an
eligible local IPv4 address. The original Website (`sts2-couch.pages.dev`) serves a tiny bootstrap page and
loads the rest of the client from the host over a WebRTC tunnel or direct HTTP. Both sites depend on browser
rules about an HTTPS page talking to `http://<private IP>:<port>` for the direct HTTP path. See
[the link destinations below](#switching-website-and-domain-name-links-to-a-dedicated-client).

## Why the mode exists

The hostname HTTPS method (the `local-ip.co` secure origin, `SecureOriginProvider.cs`) needs public DNS to answer
for a **private** address. Routers with DNS-rebinding protection, and some DNS servers, refuse — the same class of
environment failure that makes the `.local` mDNS row unreliable. The Website mode takes DNS out of the path: a normal
public origin with a normal certificate, and the host addressed by its literal IPv4 address.

## WebRTC tunnel

**The tunnel is off by default for now.** Bulk transfer over the data channel is much slower than direct LAN HTTP
on phones, so a first load through it takes several times longer. Without the tunnel, the
host does not put `f` in the Website QR and every engine uses the direct path below. Set `COUCHCOOP_LAN_RTC=1` in
the game's environment to turn the tunnel back on, for example to test it. iPhone and iPad have no Website path
while it is off: use the plain LAN link or Direct address (HTTPS).

When the Website QR includes `f`, the browser can open an encrypted WebRTC data channel directly to the host's
LAN port. The QR pins the host certificate's SHA-256 fingerprint: no certificate installation or trust setup is
needed. The tunnel carries the client's HTTP requests and WebSockets and works on iPhone and iPad without the
direct path's mixed-content exemption.

A link that carries `f` tries the tunnel first on every engine, then direct HTTP; on Chromium that avoids the Local
Network Access prompt. For any other candidate host, WebKit (Safari on macOS and every browser on iPhone and iPad)
still tries the tunnel first, while Chromium and other engines try direct HTTP first and use the tunnel only if the
direct attempt fails before the app mounts. That applies to a fingerprint remembered from an earlier scan: bulk
transfer over the data channel is slower than direct LAN HTTP on phones, so a return visit keeps Chromium's working
direct path. Both paths are tried before moving to the next host; the tunnel requires a pinned fingerprint, WebRTC
and service workers.

Add `?tunnel=first` to prefer the tunnel on any engine for testing, or `?tunnel=off` to disable it for
troubleshooting (use `&` instead of `?` when the URL already has a query). A direct-first boot acquires service-worker
control only if it needs to attempt the tunnel.

The tunnel shares the discovery UDP socket: allow inbound **UDP on the same port number as the browser's TCP
listener** (normally 13337; use the port shown by the host). A firewall rule allowing TCP alone does not allow
this UDP traffic. The printed and copied Website URL omits `f` to keep it short; the QR image retains it. A typed
or copied `?h=` URL therefore uses the direct path, so on iPhone and iPad scan the QR. A bare return visit to the
Website origin (no `?h=`) can reuse a fingerprint the browser remembers from an earlier scan.

## The rules the client depends on

These restrictions apply to direct HTTP and WebSocket traffic; tunnel traffic uses the data channel instead.

**Chromium (Chrome, Edge, desktop and Android):**

- An HTTPS page may load `http://<private IPv4 literal>` subresources — `fetch()`, module scripts and their relative
  imports, `import()`, images (a `crossorigin=anonymous` image can be drawn to a canvas without tainting it),
  stylesheets and their `url()`s. These are **not** upgraded to HTTPS because the host is an IP address; the console
  shows a mixed-content *warning*, not a block.
- All of it is gated by the **Local Network Access** permission: a public page reaching a private address prompts
  the user, and without the permission the same requests fail with "Permission was denied for this request to
  access the `local` address space" (WebSockets: `net::ERR_BLOCKED_BY_LOCAL_NETWORK_ACCESS_CHECKS`). Only a window
  can prompt for it.
- **Plain `ws://` from an HTTPS page is version-dependent.** Some Chromium versions exempt a private-IP `ws://` like
  any other subresource; others throw synchronously in the `WebSocket` constructor ("An insecure WebSocket
  connection may not be initiated from a page loaded over HTTPS"), before any network request and regardless of
  the permission. Loopback (`ws://127.0.0.1`) and `wss://` always construct. On a browser that throws, the Website
  link boots the app and then cannot open the game socket.
- Secure WebSocket from a public page to a private address is also in Local Network Access scope. The host's own
  HTTPS link (Direct address (HTTPS) or the secure origin) remains a private-address page.

**Service workers are the exception.** Inside a service worker the private-IP exemption does not apply: a worker's
`fetch()` of `http://<private IP>` is hard-blocked as mixed content. Two consequences shape
`frontend/pages/public/sw.js`:

1. The worker cannot populate a cache of host assets itself; only the window can fetch and `cache.put` them.
2. A worker that calls `respondWith(fetch(request))` for a host URL **breaks a request the browser would have served
   happily**. Because `caches.match` is asynchronous, "respond, then fall back on a miss" is not available either.
   So the worker decides **synchronously, from an in-memory index** of what it holds: a hit is served from the cache
   (a cache hit touches no network and is never mixed-content checked), and anything else returns without calling
   `respondWith`, which hands the request back to the browser untouched.

**WebKit (Safari, every browser on iPhone and iPad):** WebKit has **no** private-IP mixed-content exemption. An HTTPS
page's `fetch`, module script, image and `ws://` to `http://<private IP>` are all blocked outright ("This content was
blocked and must be served over HTTPS"), and there is no Local Network Access permission to grant. The Website link
can reach the host from iPhone and iPad over the WebRTC tunnel when the host supplies `f` in its QR. Without a usable
tunnel, WebKit still cannot use the plain-HTTP direct path; use the plain LAN link, Direct address (HTTPS) or the
secure origin instead. On iPhone and iPad the plain page points players to **Domain name** when that method is
available on the PC, so they can switch to HTTPS.

## How the Website mode is built on these rules

The original Website loads the older page. Its direct fallback works as follows. With a tunnel, the bootstrap bridges these requests through a
service worker and sends WebSocket traffic through the data channel.

```
  Cloudflare Pages  (public HTTPS, stable, deploy-once)
    /                     bootstrap page   — frontend/pages/index.html
    /boot.js              ~5KB             — src/boot/{main,bootstrap}.ts
    /manifest.webmanifest  start_url "/", scope "/", id "/"   <- the PWA identity lives HERE
    /icons/*, /sw.js, /_headers

         |  fetch  http://<ip>:<port>/app-boot.json     (this is what triggers the LNA prompt)
         |  <link> http://<ip>:<port>/legacy/app/index-<hash>.css
         |  <script type=module> http://<ip>:<port>/legacy/app/index-<hash>.js
         v
  The mod's browser server  (http://192.168.x.x:13337, transport unchanged)
    /legacy/app/*  the SPA bundle      /res/ /bg/ /spines/ /models/   assets
    /ws  ->  ws://192.168.x.x:13337/ws
```

**The public origin ships no application code.** It asks the host what to load and loads exactly that, so a player
several mod releases behind runs the client that shipped with their mod: there is no version skew to detect. The
boot manifest is served at `/app-boot.json` by the mod's browser server, which re-emits the frontend build's
`app-boot` artifact — a file with **no extension**, so STS2's mod-manifest scan of `mods/couchcoop/frontend-legacy/` skips
it (emitted by `vite.config.ts` `couchCoopBootManifest`, located by `StaticSpaFileProvider.BootManifestDiskName`).

Boot protocol 1 still accepts both the older `/app/…` URLs and the current `/legacy/app/…`
URLs. The host supplies the paths in `entry` and `css`, so either side can update first.
The Website keeps its own manifest, icons and service worker on its public origin.

What it depends on:

- **`base: "./"`** in `vite.config.ts`. The entry is injected with an absolute host URL and every chunk, stylesheet
  and asset below it resolves relative to the importing module, i.e. also on the host. An absolute `/legacy/app/…` base
  would resolve against the public origin and 404.
- **`@/join/hostBase`**, the one place that answers "where is the host". `hostWsUrl` derives the socket scheme from
  the HOST, never the page: the page is https while the host is plain http, so a page-derived `wss:` reaches nothing.
- **CORS plus an Origin check** in the mod. The bootstrap’s static files use `Access-Control-Allow-Origin: *`
  (`HttpResponseWriter.CorsAllowOrigin` explains why a wildcard is honest here), and `/ws` — the actual capability —
  checks the HTTP Host against the [older page’s host rules](security.md#session-origins), then gates Origin with
  `CouchCoopWebOrigin.IsAllowedWebSocketOrigin`. The Origin check compares the host and ignores the **port**:
  a joined seat is redirected to its own instance on a different port while the page stays on the port it loaded
  from, so a port-sensitive comparison would refuse every seat.

The QR carries the LAN address as `?h=<ip>:<port>` and `start_url` stays a bare `/`, which is what makes an installed
icon survive a DHCP lease change: the address is data in `localStorage` (`@/join/hostStore`), not part of the app's
identity. `OfflineQrCode` retains `h` and the optional tunnel fingerprint `f` while stripping other query keys.

The bootstrap document's `<body>` must stay layout-neutral: the app mounts into `#app` in the bootstrap's document and
letterboxes a 1920x1080 stage against the viewport, so any layout on `<body>` (a centring flexbox, say) moves the
stage off screen and shows a black page with no error. All boot layout lives on `#boot`, removed once the app mounts.

## Switching Website and Domain name links to a dedicated client

The dedicated HTTPS client defaults to `https://godot-couch.pages.dev`. Set `COUCHCOOP_CLIENT_ORIGIN`
before starting the host to use a separate deployment. Use its canonical origin, with no path, credentials,
query or fragment. It must differ from both the original Website origin and the game host. Set the variable
to `0` or `off` to restore the original destinations. An invalid value also disables the dedicated client and
logs a warning. See [Dedicated HTTPS client](configuration.md#dedicated-https-client).

| Method | QR and copied link with the dedicated client off | Default destinations |
| --- | --- | --- |
| LAN address | `http://192.168.1.5:13337/`. The QR may also list the PC's [other addresses](security.md#other-addresses-in-the-join-code) after `#a=`. | Same link |
| Direct address (HTTPS) | `https://192.168.1.5:13337/` when the host's certificate is ready. Devices must trust its CA. | Same link |
| Website | `https://sts2-couch.pages.dev/?h=192.168.1.5:13337`. If the tunnel is available, the QR also carries `f`. | QR and copy use `https://godot-couch.pages.dev/#host=http://192.168.1.5:13337` for an eligible local IPv4 address without a tunnel fingerprint. Otherwise the links stay unchanged. |
| Domain name | `https://192-168-1-5.my.local-ip.co:13337/` once hostname HTTPS is ready | QR and copy use `https://godot-couch.pages.dev/#host=https://192-168-1-5.my.local-ip.co:13337` |

Both dedicated links keep the game address in a fragment that stays out of the request to the
client site. The host accepts browser session requests only from the exact configured client
origin. **Website** over local HTTP is unencrypted and offers live view and extra controls.
Check the address before joining and grant local network access in Chromium. WebKit and
Firefox block this path. Use the native client, the game's own LAN address or HTTPS instead.
**Domain name** still requires working DNS and trusted HTTPS. Only HTTPS offers prediction.

Existing direct links and Website bookmarks keep working. The original Website page reads
`h` and the optional `f` from its query. The dedicated link never carries `f`. Browser storage
is separate for each site.

End active sessions before switching. Set `COUCHCOOP_CLIENT_ORIGIN=off` and restart the host to
restore both original destinations. Unset the variable to restore the default dedicated site. Scan or copy
a new link to replace a saved dedicated link.

## Rehearsing without deploying

```bash
cd frontend
npm run build:pages
cloudflared tunnel --url http://127.0.0.1:4173   # -> https://<random>.trycloudflare.com
# In another terminal, from frontend/, allow that exact hostname in Vite's preview server:
__VITE_ADDITIONAL_SERVER_ALLOWED_HOSTS=<random>.trycloudflare.com npm run preview:pages
# Launch the game separately:
COUCHCOOP_CLIENT_ORIGIN=off COUCHCOOP_WEB_ORIGIN=https://<random>.trycloudflare.com  <launch the game>
```

A quick tunnel is a genuinely public origin, which is all the permission requires, and `COUCHCOOP_WEB_ORIGIN`
repoints the original Website QR with no rebuild.

To exercise only the mixed-content half, an https page served from this machine's LAN address (self-signed) against
a plain-http stand-in host is enough. **The host side must not be `127.0.0.1`:** loopback is potentially trustworthy,
so a loopback subresource of an https page is never mixed content in any engine and every check passes for the wrong
reason. `Content-Security-Policy: treat-as-public-address` on a document (or Chrome's
`--ip-address-space-overrides=<ip>:0=public`) makes Chrome treat it as public, which exercises the permission half
only. For Chrome 157 automation, call CDP `Browser.grantPermissions` for the public origin with all three names:
`["localNetwork", "loopbackNetwork", "localNetworkAccess"]`. Granting only `localNetworkAccess` leaves fetches
blocked; changing the reported `navigator.permissions.query` state alone does not unblock requests.

## Direct-IP HTTPS alternative

**Direct address (HTTPS)** serves the application and all host traffic over trusted HTTPS/WSS at the literal IPv4
address. It does not use the public Website bootstrap or rely on its mixed-content and LNA exceptions, and it avoids
the DNS-rebinding problems of hostname HTTPS. Its trade-off is manual client trust: a per-host local CA must be
transferred through an authenticated channel and explicitly trusted on each device. See
[direct-ip-https.md](direct-ip-https.md).
