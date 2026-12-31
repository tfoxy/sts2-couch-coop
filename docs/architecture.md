# Architecture

CouchCoop turns ordinary web browsers into clients for a Slay the Spire 2 multiplayer session. It does not stream a video of the host's screen. Instead, each browser player is backed by a headless game client that publishes the scene state and accepts the player's input.

This document describes the public architecture at a high level. It intentionally omits private game internals and focuses on the components and engineering trade-offs owned by this project.

## Runtime components

| Component | Technology | Responsibility |
| --- | --- | --- |
| Host mod | C# / .NET | Presents the QR-code join flow, hosts the local browser service, and manages browser seats |
| Headless game client | C# / Godot runtime | Joins the multiplayer session for one browser player and provides that player's game view |
| Hosted client | [Couch Client](https://github.com/tfoxy/godot-couch-client) and [Scenewire](https://github.com/tfoxy/godot-scenewire) | Selects a player, draws the stream and sends input through the session connection |
| Legacy browser client | Vue / TypeScript | Reconstructs the scene, adapts it for small touch screens, and captures player input |
| Mirror protocol | C# and TypeScript consumers | Carries scene snapshots, incremental updates, assets, animations, and input |
| Presentation libraries | [`spirectl`](https://github.com/tfoxy/spirectl) and [`godot-scene-web`](https://github.com/tfoxy/godot-scene-web) | Provide reusable game inspection and Godot-to-web presentation support |

## Join and data flow

```mermaid
sequenceDiagram
    participant P as Phone or browser
    participant H as CouchCoop host mod
    participant C as Headless game client
    participant M as Multiplayer session

    P->>H: Open join URL and choose a name
    H->>C: Launch one isolated client for the player
    C->>M: Join the hosted run
    C-->>P: Publish initial scene state and assets
    C-->>P: Stream incremental scene updates
    P-->>C: Send touch, pointer, and keyboard input
```

The host creates a separate headless client for each browser player. This preserves the game's normal per-player view and multiplayer behavior without requiring the phone to run the native game.

The browser receives a larger initial snapshot and the assets needed by the current view. After that, the protocol favors incremental state changes, animation descriptions, and cached resources.

### Session routes and player selection

The [hosted page](configuration.md#hosted-browser-pages), native apps and
[dedicated web clients](configuration.md#dedicated-https-client) use the game host's
`/client/session/` routes. The same access checks apply to the offer, player list, icons and control
connection. The host sends `Cache-Control: no-store` on the HTTP documents. Each device can request its own
language. The minor 1 offer lists supported language tags in `languages`. Set `lang` to one of those
tags on the offer, profile and player list requests and in the join record. An omitted or unsupported
tag selects English. The offered profile's size and digest describe the exact profile in the requested
language. Player names, IDs, settings values and the game's language are independent of this choice.

1. Request `GET /client/session/offer.json?minor=1`. A reply with `minor: 1` and `players: true` offers
   player selection. If using the profile, request `/client/session/profile.json?minor=1` to match
   the offer. Clients that omit the minor keep the original offer, profile and control records.
   When the older page is enabled, the minor 1 offer includes `otherPage: "/legacy/"`
   at the top level, even when it also includes a `refusal`.
   Resolve it against the game host. The older page uses `/ws` and the original resource routes.
2. With player selection enabled, request `GET /client/session/players.json`. The host publishes a
   complete snapshot when the roster, access or connections change. Reading it starts no seat and
   reserves no place. Compare `revision` to detect a change. Refresh at most once a second while
   displaying the list.
3. Open the WebSocket at `/client/session/control`. Send `join` with the negotiated `minor` and a
   nonblank `name`. In any layer (C, B or A), include the selected row's `id` as `playerId` to
   choose its screen even if the device remembers a different name. Never combine `playerId`
   and `seatId` in a join.

The snapshot sets `nameEntry` when a new name can get a place. Its `players` array contains up
to 64 rows. Each row has an opaque `id`, `name`, `devices` and `joinable`. The host's row has
`host: true`. An unavailable row can give a `reason`. Fetch an optional `icon` using the supplied
path, `/client/session/icon/<character>.png`. Only characters in the current snapshot are served.
Keep the row if the icon is missing or fails to load.

With minor 1 the `seat` reply includes `playerId` for a selection, a name-only join or the host's
screen. The ID belongs to that player and place for this host session. Keep it in memory
and send it with the name after a disconnect. A temporary gap in the roster does not
invalidate an ID. If the place has gone or changed hands, the host uses the name in the same
request. Keep the ID from the new reply.

A manual `seatId` pick in layer B or A shares the current player's screen if another device
holds that place. It does not rename the player. If the place no longer exists, the host
uses the submitted name. The usual screen access and seat availability checks still apply.
See [choosing and rejoining a player](configuration.md#choosing-and-rejoining-a-player).

The minor 1 profile includes the seat-scoped `still_particles` setting with a default of `true`.
The profile can be fetched before player selection, so the first `settings` record after joining
reports the selected screen's actual value. A headless process starts with it on and a windowed
process with it off. Clients without a stored choice use that reported value. Changes are shared
by the viewers of that screen, and the setting lives as long as the game process. See
[Still particles](configuration.md#streaming-the-new-renderer-over-the-lan) for its effect.

When both `autoSeat` and `hostLobby` are false, the minor 1 offer can explain why in
`refusal` with `code` and `text`. A later `denied` record can carry the same codes alongside
its message. Display the text even if the code is unfamiliar. Without a minor, the host omits
`refusal` from the offer and `code` from `denied`.

| Code | Meaning |
| --- | --- |
| `access-off` | The host has turned off access to their screen. |
| `picture-unsupported` | The host cannot capture the requested picture. |
| `name-unknown` | No player in the saved or started game matches the name. |

### Session picture shape

When the minor 1 offer includes `aspect: true` at the top level, clients in any layer can send
`aspect` in `join` if the drawing area is known. Use its width divided by its height, a finite number from
0.25 through 5. After the first `stream`, a viewer can supply or update the ratio without
permission to play. Wait for 400 ms without a layout change, then send a changed ratio with
the current attempt's `viewGeneration`, for example `{"type":"aspect","viewGeneration":1,"aspect":2}`.
The host rejects invalid ratios and updates for another generation without applying them.
Use `stream.descriptor.presentation` for the actual dimensions. The host chooses
[one width for all viewers of a screen](configuration.md#shared-picture-size).

Before resizing or replacing the picture, even at the same size, the host stops accepting input.
Each attached session that sent a valid ratio in this attempt receives a final control record
after earlier queued records, both on the host's screen and through a seat relay.

```json
{"type":"ending","viewGeneration":1,"reason":"presentation"}
```

The host waits up to 2 seconds for the client to close. On `presentation`, release input, close
the connection and immediately join the same player with a fresh generation and the current
ratio. The join waits for the new picture if necessary. Keep the last picture visible with input
disabled until the replacement is drawn. Treat an unknown reason or an unexpected close without
`ending` as a lost connection. Clients without minor 1 or without a valid ratio in this attempt receive
no `ending` when the picture changes.

## Why scene synchronization instead of video

Video streaming would make the phone a thin input device, but the host would also need to render and encode a separate video stream for every player. CouchCoop moves much of the presentation work to the browser instead.

This approach provides several useful properties:

- UI elements remain available as interactive browser-rendered content.
- Touch behavior can be adapted without changing the underlying multiplayer rules.
- Text and controls can be enlarged or rearranged for small screens.
- Assets can be transferred once and reused from memory or local caches.
- Many transitions can play locally without receiving new geometry for every frame.

The trade-off is complexity. The browser must reproduce enough Godot layout, drawing, animation, and hit-testing behavior to remain visually and interactively close to the native client.

## Rendering and performance strategy

The mirror sends scene structure and incremental changes instead of rebuilding the entire view continuously. The browser caches textures and other stable resources, applies supported transitions locally, and handles selected interactions such as scrolling or card movement without waiting for every visual update to make a round trip through the host.

More expensive visual effects can be represented by static frames or rendered at lower quality. Backgrounds can also be flattened into a single image. These defaults reduce network traffic and client rendering cost, especially on older phones.

Stream clients can request the `scenewire_background_root` group to identify the root of a
decorative fight, event or shop backdrop. The host checks the subtree when the root enters
the scene. Buttons, clickable or focusable controls, pickable collision objects and nodes
that process input keep the backdrop live. Default mouse filters on artwork are safe.
If an input target enters later, the host removes the group from its ancestors.

Each browser seat still requires a headless game process. The host therefore trades the cost of multiple rendered video streams for the CPU and memory cost of multiple game clients. Network delays and missed or late scene updates can also produce visual differences that would not occur in a native client.

Browsers sharing a player also share its game viewport. An active old-renderer viewer keeps that viewport at
1920×1080; stream-only viewers may use a wider presentation. Renderer transitions retain the last compatible
scene with input disabled until the replacement presentation is ready, and presentation epochs fence stale
scene updates and gameplay input.

Windowed and headless hosts can also stream their own view. When capture configuration resolves,
an authorized host-view browser can select the new renderer. The browser uses the same presentation
negotiation as a streaming seat; the host relays its own stream to a private loopback capture instead of
a seat connection. Host access checks remain in force,
and presentation epochs fence scene delivery and input during renderer changes.

A windowed host first loads its capture when the host opens the QR/join panel from the lobby or pause
menu, or when any browser connects for a seat or the host's view. It starts in lean tracking mode,
remembering resources for later streaming without per-frame capture work or background threads.
Plain multiplayer without couch use never loads the capture or installs its native hooks. Content
created before that first use, such as an animated main-menu background, may be missing from the stream
until the player leaves that screen.

A host-view request for the new renderer attaches the capture and starts streaming. After the last
streaming viewer leaves or switches to the old renderer, a short grace period allows reconnection
before capture stops and detaches back to lean tracking. A later request attaches it again. The picture
letterboxes inside the player's window, which is never resized, and stopping the stream restores the
player's display settings. Headless hosts and streaming seats load their capture at startup and keep
it attached.

## Touch adaptation

The browser translates touch gestures into the same classes of input expected by the game while adding safeguards for a small screen:

- Cards being dragged are offset above the finger so their targets remain visible.
- Invalid drops return the card or potion instead of leaving it in an ambiguous state.
- Irreversible choices use a first tap for inspection and a second tap for confirmation.
- Long presses expose card details that would normally be reached through mouse input.
- Layout and input coordinates are adjusted together when controls are enlarged or spread across a wider display.

For the new renderer, streaming seats grant the browser each item's instance ID and effective mouse filter.
The render-stream client uses those host filters and Godot tree order to pick pointer targets. CouchCoop's
role groups identify widgets for touch adaptations; they do not override the host's filters.

Pointer messages can carry `targetInstance` as a decimal string alongside the target's scene, path and local
coordinates. The seat resolves the instance first and uses it even if the scene or path has changed. An invalid
or stale instance preserves the supplied coordinate without trying scene and path. Messages without an instance
retain scene-and-path resolution. A resolved target only moves the input coordinate when that coordinate would
miss it; the game handles the resulting input normally.

## Validation

The project uses several layers of validation because a browser mirror can be functionally correct while still looking or feeling wrong:

- C# protocol and mod tests cover message contracts, session behavior, resource limits, and server boundaries.
- Frontend unit tests cover rendering, input classification, layout transforms, and settings.
- Browser end-to-end tests exercise the join and interaction flows.
- Recorded scenarios replay deterministic scene updates without launching the game.
- Live touch harnesses verify gestures against an isolated game instance.
- Rendering and performance are also checked on real devices before high-risk input or rendering changes land.

The commands a contributor needs are in [configuration.md](configuration.md), `scripts/validate.sh` and the test runners listed in `AGENTS.md`.

## Repository map

| Path | Contents |
| --- | --- |
| `src/` | Host mod, server, session management, and shared mirror protocol |
| `frontend/` | Legacy Vue client, Website bootstrap and frontend tests |
| `tests/` | C# protocol, mod, and hosted-server test runners |
| `scripts/` | Packaging, release, validation, replay, and QA tools |
| `docs/` | Configuration, security, architecture, and maintainer documentation |

Players should install a published release rather than build from source. Local development requires a legitimately obtained game installation and the setup described in [Configuration](configuration.md).
