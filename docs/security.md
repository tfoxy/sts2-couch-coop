# Security model

CouchCoop intentionally hosts a join page on the local network. Anyone who can reach that address can open the
client without a password, private link, or confirmation prompt. This keeps the existing couch co-op join flow,
but it also means an untrusted device on the same reachable network can join, send ordinary controls, and disrupt
play. Hosts should use a network whose participants they trust.

The UDP game listener that CouchCoop adds beside Steam, or starts when Steam hosting fails, accepts
connections at `127.0.0.1:33771` only. The local player processes use that listener. Setting
`COUCHCOOP_ENET_ALLOW_LAN=1` on the host opens it to the network for direct game connections such as
`COUCHCOOP_JOIN_HOST` from another PC. The game transport performs no device approval, so anyone who
can reach the port can attempt to join. The game's own ENet hosting option continues to use its normal network bind.

The browser boundary treats request paths, messages, semantic actions, and generated artifacts as untrusted. It
validates decoded resource paths before cache lookup or extraction, resolves filesystem links before serving a
file, and confines static and geoclip reads to their configured roots. `/res/{path}` accepts only an unprefixed,
validated `res://` path and only `raw` (default) or `?format=png`; unsupported formats and resource aliases are
rejected. Browser semantic actions are limited to the two actions used by the shipped client, and their acting
player comes from the served game process or the server-owned connection identity.

Browser access to the host's screen follows the host's persisted couch play mode. The default, **Off**, permits
only multiplayer lobbies and runs, with the native pause menu, Settings, and their submenus closed.
**SoloScreens** also permits single player lobbies and runs, including pause, Settings, and their submenus in
single player; multiplayer retains its menu restriction and the main menu remains blocked. **EveryScreen** permits
every host screen, including the main menu and multiplayer pause and Settings screens. Run summaries remain
accessible wherever their run is permitted. The mode is a local host preference, never sent to browsers or
settable by a browser message. CouchCoop's own host controls are the QR button, the pause-menu QR row, their dialog
and its mode select. A device that watches the host's screen sees them as part of the picture, the join address and
the names of connected devices included; only the older page at `/legacy/` leaves them out. Browser pointer, key and
pad input is refused while one of these dialogs is open, on those controls, and for the QR hotkey, so a device cannot
change the mode. **Off** and
**SoloScreens** suspend access during loading transitions and deny unreadable game state. **EveryScreen**
permits known loading and keeps an existing grant through a temporary gap in screen information. A cold start
with unreadable state and no known loading stays blocked. The server stops host scene transmission
and rejects browser input, browser actions, and settings that change the host process while blocked.
Queued work is invalidated on revocation, held injected controls are cancelled, and an allowed screen resumes with
a fresh snapshot. Browser watch flags and claimed player identities cannot override this policy.

Maps, decks, ordinary gameplay dialogs, and roster updates preserve permitted access. During known run loading in
**Off** or **SoloScreens**, the browser retains its last permitted view while input and scene transmission are
suspended. Control returns after a fresh authorized snapshot is presented. A hard revocation, such as entering
a screen outside the selected mode, clears the view and shows an unavailable message. The scene-reset generation
preserves that clear across rapid updates. In **EveryScreen**, the view stays connected during screen changes.
The server cancels held controls and discards queued input and gameplay actions from before a fade or root
screen replacement.
A host playing through a browser must close a blocked native menu on the game machine. Separate player instances retain their own controls; shared assets,
seat audio, joining, and session coordination remain available. The host audio event lane accepts connections
while host browser access is allowed and closes them on a hard revocation. A frame whose transmission began
before revocation may finish arriving, and previously received frames cannot be erased from a client. This restriction does not add
passwords, kick controls, or protection against interference on permitted screens.

Access monitoring runs only while a browser requests the host view, including a temporarily blocked viewer.
Join-only and separate-player coordination connections do not keep it active. Without host watchers there are
no access-policy evaluations, subscriptions, or scheduled updates; small event-hook checks and bounded loading
bookkeeping remain. Watch requests never grant permission. Each connection also has a watch epoch so queued
input or scene work cannot survive its watch-off/on cycle while another viewer remains connected.

The join page itself is served with `Cache-Control: no-store` and carries a per-response **visit id** — 16 random
bytes, embedded in the document as `<meta name="couchcoop-visit">`. It is a diagnostic correlation id, not a
credential: it selects nothing, authorises nothing, is accepted back only in the exact minted shape, and is
deliberately not a cookie, because cookies are not port-scoped and one set by the host's port would be sent to
every other service on that machine. The `no-store` is what stops a cache handing several devices one id; the
long-lived caching of hashed application assets is unchanged.

The host keeps a bounded **arrival log** of HTTP requests that reached it — the join page, `/ws`, and refusals —
holding the time, remote address, requested path, outcome, visit id, and a coarse device label parsed from the
User-Agent. It exists because connection records previously began only at the WebSocket upgrade, so a device that
reached the host and failed earlier left no trace at all. It never records a player name: query strings are
discarded, which is where a name would ride. At most 128 entries are retained, repeats of the newest entry are
folded into it rather than added, user-agent parsing is memoised and budgeted per minute, log output is a token
bucket, and no per-address state is kept — so recording an arrival cannot be used to grow this process's memory
or CPU. Entries older than 30 minutes stop being matched and are dropped. The log is copied into a connection
report and written to the host's own log; it is not exposed on any route. It can only describe devices that
reached the host: one that never arrives produces no request and no entry.

Network work is bounded with message, header, handshake, connection, queue, and ping limits. Slow network writes
receive deadlines without disconnecting an otherwise idle player. Managed generated assets use coordinated
reservations, per-entry and total-cache limits, and a free-space reserve. Existing cache hits remain readable;
when a new generated artifact cannot be persisted, supported routes use their raster or in-memory fallback where
available.

Current limits:

| Boundary | Limit |
| --- | --- |
| Browser semantic actions | `SelectMapNode`, `SetScrollOffset` only |
| Refresh rate | 4–60 FPS |
| Inbound WebSocket message | 256 KiB; text only |
| Individual input envelope / pending queue | 4 KiB / 256 ordered events per connection |
| HTTP headers / TLS handshake | 32 KiB within 10 seconds / 15 seconds |
| Active HTTP handling | 128 total, 64 per address |
| Active WebSockets | At least 32; four per supported player when larger |
| Deferred main-thread ping callbacks | One per connection; 128 per process |
| Stalled network write | 30 seconds per transmission chunk |
| Managed cache / free-space reserve | 4 GiB / 2 GiB |
| Generated entry | 128 MiB |
| Retained HTTP arrivals | 128 entries, 30 minutes, 128-character paths |
| Host audio WebSocket inbound | Text only, 1 KiB/message; 64 messages/second with a burst of 128 |
| Host audio lane acknowledgements | Credit must be armed; cumulative integer frames in 0–2^53, nondecreasing and no greater than sent; violations close with `invalid-audio-ack` |
| Host audio take requests | 8 concurrent per socket; extra requests are refused, the socket stays open |
| Seat audio WebSocket inbound | Text only, 1 KiB/message; hello and acknowledgement only |
| Host audio event WebSocket (`/ws?lane=audio`) | Same inbound limits as seat audio. Sends audio events only. |
| Audio outbound queue | 2 seconds/client; lane blocks are dropped before current sounds |
| SFX take | One-shot SFX bus only; at most 10 seconds, with a fade at the cap |
| SFX take memory cache | 64 MiB LRU; disk writes share the managed cache quota and free-space reserve |
| TmpSfx MP3 | Flat `res://debug_audio/*.mp3` only; 2 MiB/file, 8 MiB and 16 entries in memory |

Audio is opt-in for each browser viewer. The host serves only rendered PCM SFX takes and the small validated
TmpSfx MP3 resources. It never serves `.bank` data. Music and ambience are live streams and are never stored.
The private FMOD renderer uses `NOSOUND_NRT` and opens no output device. Rendering and its media clock stop
when the last relevant audio subscriber leaves.

The synthetic iPhone harness has a separate browser-lifecycle recorder for CI. It is absent during ordinary
hosting: the route and page configuration are created only when the harness receives an explicit, validated
diagnostics directory. A visit receives a fresh 128-bit nonce and a relative same-origin POST endpoint; the page
never learns the directory. The recorder accepts at most 16 KiB per request, 32 events per batch, 16 batches per
visit, four batches per second with a burst of eight, 256 live visits with a 30-minute expiry, and 1 MiB in the
single process JSONL file. Its schema permits only relative timing, lifecycle/visibility, viewport/orientation,
fullscreen, socket-role lifecycle, sanitized error categories, and ordinal scene/render/ack checkpoints. Unknown
fields and values are rejected. URLs, query values, names, scene payloads, error text/stacks, user agents, tokens,
and arbitrary messages have no accepted field and are never persisted.

Cache accounting includes old generated cache generations, staged files, metadata, and ASTC outputs. Shipped
assets and separately configured operator geoclips are excluded. Reservations are shared across processes;
unused capacity from small writes is reconciled periodically, so persistence can be refused conservatively near
the ceiling. Existing files are never evicted. Temporary storage pressure does not create a permanent geoclip
refusal receipt. The supported Spine retry selector is `retry=1`; material and paused-animation variants remain valid.

These controls reduce file disclosure, privileged browser commands, and unbounded memory or disk use. They do not
make the LAN service private, prevent all gameplay interference, or promise uninterrupted play during an active
network attack. Files and networks outside the configured service boundaries remain the operator's responsibility.

## Announcements on the LAN

While players can join, the PC announces itself, so that a device can find it even when the PC's firewall drops the
device's own probe. That is while a multiplayer game is hosted and, with couch play on for solo, from the moment its
single player lobby or pause menu entry is shown until couch play is turned off. Announcing ends with hosting. A
headless seat never announces, and neither does a game that runs without the shared host library.

Every 2 s two UDP datagrams go to port 13336 from each wired or Wi-Fi adapter that has a private address in a
subnet with a prefix of 1 to 30 bits: one to `255.255.255.255` and one to the subnet's directed broadcast address.
Virtual adapters are left out. Anyone on that network can read them. Each holds the message type and version, the
installation's identifier (random, not derived from hardware or accounts), the adapter's own address, the game's port
and this PC's name, and nothing about the game, its players or their accounts.

A device that could not connect may send a trouble message back to the announcing socket: the identifier, the port and
`timeout` or `refused`, with no free text and no names. It counts only when the identifier and port are the announced
ones and it comes from a private address in that adapter's subnet, at most once per source and second, with at most
eight sources kept, in memory, for two minutes each. **A trouble message is never answered**, so it cannot be used to
amplify traffic. It proves nothing about its sender, who could be any device on that network.

## Windows Firewall

While this PC announces a game, the shared host library can check whether Windows Firewall allows the
game's TCP and UDP traffic. The first device trouble report or 90 seconds without an incoming connection
triggers a read-only check. The library checks the Windows network profile (Domain, Private or Public)
of the advertised address if it is still offered, or the first offered address otherwise. Other network
profiles have no bearing on the verdict. If no active network can be identified, the result is unknown.
After the first check, a change of advertised host triggers another check once the library is idle.
The panel and the copied connection report share the result.
Without the library the check and firewall button are unavailable, and the host still reports the lack
of incoming connections after the wait. Set `COUCHCOOP_FIREWALL_PROBE=off` to disable the check and button.

Only a blocking rule or a missing permission makes **Allow through firewall** appear in the affected
row's details in **Connections**. Only a press by the host asks Windows for administrator approval.
The prompt names **Windows PowerShell**. Declining leaves the firewall unchanged. Approving lets the
library make these changes, which persist after the game closes.

- Create or replace an inbound TCP rule and an inbound UDP rule for this installation's game executable.
  They allow connections from the local subnet on any local port, on the selected active network profile
  and any profiles already covered by these rules.
- Disable matching local rules that block the game on the selected active profile. This disables each whole rule
  across all network types it covers. The library leaves the rules in place and skips narrower blocks
  for specific addresses or unrelated ports.

The library checks the firewall again to find out whether the change worked. It leaves managed settings
alone. If either rule name is already used for a different program or for a rule other than Allow, the
library makes no change.

The library refuses to ask for approval if the executable path cannot safely identify a program in a
rule, if it cannot open the machine's `exefile` class or keep the library loaded during the prompt, or if
it cannot read the relevant user settings. It also refuses when the current user's settings could
redirect Windows PowerShell or load another program into it before the script runs. This includes
environment names starting with `COR_`, `COMPLUS_` or `APPDOMAIN_MANAGER_`, overrides of `windir` or
`SystemRoot`, and per-user .NET Framework settings named `Version`, `InstallRoot` or starting with `COR_`.
The check covers the current user's settings before the prompt. It cannot cover changes made during the
prompt or the settings of another account used for approval. If the library cannot ask or confirm a
change, the panel shows how to allow the game manually.

## Other addresses in the join code

The QR code of a plain address link (**Direct address**, not the `.local` name) also lists up to three other private
addresses of this PC after `#a=`, so that the app can still join from a code made for the wrong adapter. Anyone who
scans or photographs the code learns them. The text shown and the copied link do not carry them, and a game that runs
without the shared host library adds none.

## Session origins

The page at `/` uses the host's own session endpoints. For a browser request with an Origin
header, the host accepts its own scheme, host and port or the exact
[dedicated client origin](configuration.md#dedicated-https-client), which defaults to
`https://godot-couch.pages.dev`. Set `COUCHCOOP_CLIENT_ORIGIN=off` or `0` to disable that
origin. The Website bootstrap uses the older page's separate `/ws` rules. Native clients may
omit Origin when the older page is enabled, and disabling the older page closes its external
`/ws` routes for every client.

Over HTTP, session requests also check the peer's address and the Host header. A peer with a
private or loopback address may name:

- a [local IPv4 address](configuration.md#dedicated-https-client), or a name ending in `.local`
  with one or more preceding labels (ASCII letters, digits and interior hyphens);
- the PC's IPv4 address that the connection arrived at, such as a VPN's `100.64.x.x`;
- the PC's own name, whole and in any letter case;
- `localhost`, when the connection arrived at a loopback address.

Any other peer, a VPN's included, is accepted only when the connection arrived at an IPv4
address of the PC that is neither private nor loopback, and Host is that address or the PC's
own name. A request that a router forwards to a private address is therefore refused. IPv6
literals are refused, and so is a public name, even one that points at the PC. The host reads
no adapter list and looks up no name. A connection that did not arrive over TCP, such as a
data channel's, accepts only a private or loopback peer naming a local address or `.local`
name.

The older page's plain HTTP `/ws` routes check the Host header regardless of the peer's
address. Any IP literal, single-label names (including `localhost`), names ending in `.local`,
and the exact name in `COUCHCOOP_ADVERTISED_HOST` are allowed, including its browser ASCII spelling.
A missing or empty Host is allowed. A non-empty Host must parse as an authority, including a valid
port in 1–65535 if present.
A player using their own DNS name over plain HTTP must set that variable on the host.
This preserves existing IP-based connections, including forwarded ports and VPN addresses.
Other DNS names are refused even with a matching Origin. HTTPS and the tunnel keep their
existing admission rules.

A PC whose network adapter has a public IPv4 address is therefore reachable at it **without
encryption**, as with the older page. Use HTTPS or a firewall rule where that matters.

## New renderer over the LAN

Normal new-renderer traffic enters through CouchCoop's existing browser endpoint. The host resolves an opaque
seat route to a live player instance and forwards the permitted stream and resource requests over its authenticated
private seat connection. The capture listener binds to loopback by default; a browser does not need direct access
to a separate capture port. Direct capture exposure is reserved for explicit QA configuration.

- **Authorization.** CouchCoop validates the browser origin before forwarding. Route resolution uses server-owned
  seat state and rejects expired or unavailable seats; the routes cannot select arbitrary upstream addresses or
  paths. The capture still validates its per-arm token, delivered only over the authorized control connection to
  clients of the new renderer. Tokens are not placed in URLs or logs.
- **Resources.** Resource routes preserve bearer authentication, conditional requests, compression and private
  caching. The relay translates the capture's internal-origin CORS response into a grant for the original validated
  browser origin. Failed requests are not turned into reusable cached resources.
- **Input.** Rendering traffic and resources use the relay; gameplay input continues over the player's CouchCoop
  control socket. Input is tied to the presentation actually displayed and rejected when its presentation epoch
  is stale. A change of picture cancels held input before changing the coordinate space.
- **Confidentiality.** The external transport matches the selected host endpoint: HTTPS uses secure WebSocket and
  HTTPS resource requests; HTTP uses unencrypted WebSocket and HTTP. The relay does not add encryption to an HTTP
  connection or bypass browser mixed-content and Local Network Access restrictions.
- **Failure isolation.** A refused or timed-out rendering request is handled as a request failure rather than proof
  that the player's game instance has failed.

The public Website bootstrap uses the selected host endpoint under the same browser restrictions as its control
connection; see [local-network-access.md](local-network-access.md).

## WebTransport for session clients

This is on by default (`shared`). An environment variable can choose the extra ports (`seat`) or turn it off, and so
can the earlier host dialog
([configuration.md](configuration.md#webtransport-for-session-clients)). It adds a UDP path from a session client to
the game instance of that client's own player.

- **What is forwarded** (`shared`). The host's UDP socket on the browser port passes a client's encrypted QUIC
  datagrams, unchanged and unread, to one game instance on the host machine, and passes that instance's datagrams
  back.
- **To whom.** The host admits a client when it sends the stream description over the control connection. The
  admission names that connection's IPv4 address, the port the host itself gave the instance, and a connection ID
  prefix derived from the player's opaque route; nothing the instance says chooses the target. A new source port is
  accepted only from that address, with a well-formed first QUIC datagram carrying the prefix, and then forms a
  flow. Each admission has at most 4 flows at once, and a flow ends after 60 seconds without traffic. The admission
  ends with the control connection and with the host. When the control connection ends, no further flow is accepted,
  and the flows it has go on for at most 2 more seconds, so that the client's closing packets reach the instance; a
  newer admission of the same route, or the host closing its socket, ends them at once. Any other datagram is not
  forwarded. After its first datagram a flow is recognized by source address and port alone, which another machine on
  the network can forge; what it injects still fails QUIC's own authentication.
- **Direct ports** (`seat`). Each game instance started for a session client listens for WebTransport on every
  network interface for as long as it runs, also after the choice changes. The host does not filter by client address
  there; the capture's per-arm token authorizes the stream, as over WebSocket.
- **Changing the choice.** It applies to later joins. A client already admitted to the host's socket keeps its
  admission until its control connection ends.
- **What the encryption proves.** The game instance uses a certificate it generates itself. The client learns that
  certificate's hash over the control connection and accepts only that certificate. The stream is therefore only as
  trustworthy as the control connection: with an `http://` host, someone who can change the traffic can substitute
  their own address and hash, so the encryption does not prove which host the client reached. An `https://` host
  protects the hash in transit.

## Sound for session clients

A session client that asks can receive the audio of its own player's game instance, with no setting on the host
([configuration.md](configuration.md#sound-for-session-clients)).

- **What crosses the network.** The sound the host renders for the instance and the game's sound samples it plays. No
  FMOD library or bank is sent. The client's own messages say only whether it listens.
- **When.** Only while the client says that it listens. The host's work for it starts then and ends when the client
  turns sound off, leaves, loses its connection or changes seats. Revoking access to the host's view does not end it,
  just as it does not end that client's watching.
- **To whom.** Only a client whose join asked for sound is told the track's credential, over its control connection.
  The credential is separate from the stream's: it gives access to that instance's sound, not to its picture or its
  input. The host's view has none, and the older page gets none.
- **Confidentiality.** As for the stream: an `http://` host sends it unencrypted.
- **Switching it off.** Set `COUCHCOOP_AUDIO=off` before launching the host.

## Direct-IP HTTPS trust

The optional **Direct address (HTTPS)** method uses a persistent local CA per host installation. It is
explicitly configured through the native host UI; a remembered preference does not create an authority.
Clients install and trust the public root through verified local transfer. There is no HTTP root-download
bootstrap and no browser certificate-error bypass. Root trust authorizes this host beyond the game URL;
the setup UI states that scope and provides removal and replacement instructions.

CA signing keys remain in protected per-user storage and never enter browser routes, frontend roots,
seat processes, exports or diagnostics. Only public DER certificates are exported; seats may receive
protected leaf credentials. IP SANs, independent hostname/IP readiness, and certificate selection preserve
identity validation. Address changes and leaf renewal retain the root; root expiry or invalidity requires
explicit replacement and trust installation on every client. See [setup and lifecycle](direct-ip-https.md).
