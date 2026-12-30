import type { RenderStreamTapEcho } from "@scenewire/render-stream-client";
import {
  applySceneDelta,
  createMirrorState,
  parseSceneDelta,
  type MirrorState
} from "@/mirror/sceneTree";
import {
  HEADLESS_HOST_DISCONNECTED_REASON,
  RUN_FINISHED_REASON,
  parseBrowserEnvelopeValue,
  parseJoinProgress,
  parseSeatNotice,
  normalizeHostAccess,
  type BrowserHostAccess,
  type BrowserInputResultEnvelope,
  type BrowserJoinProgress,
  type BrowserSeatNotice,
  type BrowserSessionEnvelope
} from "@/protocol/browserEnvelope";
import type { MirrorActionMessage } from "@/mirror/mapNodeTap";
import { createHandTargets, type HandTargets } from "@/stream-ext/handTargets";
import {
  collectClientVitals,
  defaultClientVitalsSources,
  type ClientVitalsSources
} from "@/mirror/clientVitals";
import { publishAtlasManifest } from "@/mirror/imagePrefetch";
import { reproRecorder } from "@/mirror/reproRecorder";
import { sceneAblation } from "@/mirror/sceneAblation";
import { emitWarmAckTrace, warmAckTraceEnabled } from "@/mirror/warmAckTrace";
import { latInput, pageLatProbe, type LatInput } from "@/mirror/latProbe";
import { wirePhase, wirePhaseFlushTail } from "@/mirror/wirePhaseTrace";
import { publishAssetVersion } from "@/join/assetVersion";
import { hostWebSocketCtor } from "@/tunnel/hostTunnel";
import { hostWsUrl } from "@/join/hostBase";
import { hostUrl } from "@/join/hostBase";
import { readVisitId } from "@/join/visitId";
import { rendererPageId } from "@/join/rendererPage";
import {
  lifecycleEvent,
  lifecycleSocketRole,
  lifecycleVisitNonce,
  sceneCheckpoint
} from "@/lifecycleTelemetry";

// Standalone client for the live-tree MIRROR. Opens its own `/ws` connection and renders off `scene-delta`
// messages; it also parses the `session` envelope to drive the join screen — roster + run-vs-lobby — so the
// client needs only `session` + `scene-delta`. Maintains the
// RETAINED node map (applying deltas in place) and bumps `state.revision` so the renderer recomputes.

export type MirrorClientStatus = "connecting" | "connected" | "disconnected";
export const WAKE_PING_TIMEOUT_MS = 3000;
let nextWarmTraceClientId = 0;

// Upstream raw-input replay this (controlling) client sends to the host. Pointer input is COORDINATE-ONLY: a
// design-space (1920x1080) `coordX/coordY` the game hit-tests natively (the mirror resolves it through the visual
// -anchor map — see inputCapture/pointerMap). Keyboard carries a browser `KeyboardEvent.code` in `key` (+
// comma-separated `modifiers`, `pressed`: down/up, omitted = a tap). Mirrors the host's BrowserInputRequestEnvelope
// (which still ALSO accepts `elementId`/offset for the spirectl CLI — the mirror client just never sends them).
export interface MirrorInputMessage {
  // The stage and app forward this symbol through their spreads. JSON omits it from the wire.
  [latInput]?: LatInput;
  // `pad` is the BROWSER GAMEPAD leg (keyPadInput.ts): a device-neutral controller token in `input` plus the
  // `pressed` edge, and nothing else — no coordinate, because a pad press is not a place on the stage. The host
  // names the game's own abstract controller input from the token, so the seat enters native controller mode.
  presentationEpoch?: number;
  presentationRevision?: number;
  kind: "hover" | "click" | "key" | "pad";
  button?: "left" | "right" | "middle" | "wheel-up" | "wheel-down";
  coordX?: number;
  coordY?: number;
  key?: string;
  modifiers?: string;
  // The `pad` kind's token (`faceSouth`, `dpadUp`, `leftTrigger`, `stickLeft`, … — see keyPadInput's PadToken).
  // OPTIONAL, and set by nothing but that kind, so every pointer/keyboard message serialises byte-identically to
  // the pre-gamepad wire. C# twin: BrowserInputRequestEnvelope.Input.
  input?: string;
  pressed?: boolean;
  inputEcho?: RenderStreamTapEcho;
  // COALESCED WHEEL TICKS. How many identical notches this ONE message stands for. The eager-scroll
  // wheel path folds every notch accumulated within an animation frame into a single send (the host injects one
  // queued input per game-thread turn, so a per-notch message stream arrives as a visible trickle). Only ever set
  // on a full `wheel-up`/`wheel-down` click, and OMITTED (not 1) for a single tick, so an un-coalesced wheel event
  // serialises byte-identically to the pre-feature wire. The host clamps 1..20.
  count?: number;
  // POINTER TARGET (hover/click only, identity plus local coordinates). The node the viewer pointed at, as the render stream drew
  // it — its instance scene and its path inside that instance (render-stream `item_meta` scene/path) — and the point
  // in that node's own coordinates. The seat keeps `coordX/coordY` when they still land on that node and otherwise
  // moves the event onto it (C# PointerTargetPlacement). OMITTED when no node was named, so the old mirror and every
  // untargeted message serialise byte-identically to before. C# twin: BrowserInputRequestEnvelope.TargetScene/….
  targetScene?: string;
  targetPath?: string;
  // Decimal Godot instance id, preserved as a string beyond JavaScript integer precision.
  targetInstance?: string;
  localX?: number;
  localY?: number;
  // Request the seat's process frame at injection.
  ack?: true;
}

// The semantic action a mirror viewer uses to park a scrollable surface at an absolute offset.
export const SET_SCROLL_OFFSET_ACTION_ID = "set-scroll-offset";
export const SCROLL_ELEMENT_ID_ARG = "elementId";
export const SCROLL_OFFSET_ARG = "offsetY";

// The host's answer to one absolute-scroll send: the offset the game's own limits CLAMPED the request to. This is
// the fact a client leading the scroll locally cannot derive for itself — its own limit formula is an approximation
// of the game's, and the game's clamp is elastic where the client's is hard — so it is what the eager-scroll settle
// uses to tell "the game refused this travel" from "the game moved this surface itself".
//
// `requestId` is the id of the send it answers. The eager engine keeps the id of its LATEST send per surface and
// ignores anything else, so a throttled gesture's earlier acks (which are, by then, stale statements about a
// position the player has already scrolled past) can never steer the settle.
export interface MirrorScrollAck {
  requestId: string;
  // The clamped, authoritative offset — the container-local Y the game is now heading to.
  offsetY: number;
  // What we asked for, echoed. Equal to `offsetY` unless the game clamped; carried for diagnostics only.
  requestedY: number | null;
  // "map" | "grid" — which surface kind answered. Diagnostics only; the requestId already identifies the send.
  surface: string | null;
}

// Rolling round-trip latency, measured by a `ping`→`pong` echo. TWO buckets, from TWO ping variants sent on the
// same probe tick:
//   NETWORK RTT — the plain `{type:"ping"}` the host answers immediately from its send loop (real congestion).
//     Reported in `lastMs`/`p50`/`p95`/`count` for the settings panel and floating overlay.
//   GAME end-to-end — the `{type:"ping", mainThread:true}` the server answers from the game's MAIN THREAD, so its
//     RTT folds in the game's per-frame processing delay (governed by the refresh rate). Reported in the `game*`
//     fields; stays empty (`gameCount` 0) until/unless the server answers main-thread pings.
// Populated only while a probe is running (`pingIntervalMs` > 0 or `setPingInterval` started it); otherwise it
// stays at zero samples.
export interface MirrorLatency {
  lastMs: number | null;
  p50: number | null;
  p95: number | null;
  count: number;
  gameLastMs: number | null;
  gameP50: number | null;
  gameP95: number | null;
  gameCount: number;
}

// A fresh zero-sample latency snapshot (both buckets empty). Exported so the app can seed its display ref.
export function emptyMirrorLatency(): MirrorLatency {
  return {
    lastMs: null,
    p50: null,
    p95: null,
    count: 0,
    gameLastMs: null,
    gameP50: null,
    gameP95: null,
    gameCount: 0
  };
}

// The SERVER-side settings the panel controls, sent over the `settings` control channel. Every optional field is
// a partial update: an omitted field leaves the server-side connection state unchanged. Client-only render toggles
// (such as shaders) are NOT here — those apply purely in the browser and never touch the game.
export interface MirrorSettingsPayload {
  refreshRate?: number;
  freezeParticles?: boolean;
  freezeSpines?: boolean;
  streamFreezeSpines?: boolean;
  streamClientDecor?: boolean;
  streamClientTweens?: boolean;
  streamClientFlipbooks?: boolean;
  // The seat's current static-background descriptor URL, only after the HOST still loads. Empty retracts it;
  // absent leaves the connection's vote unchanged. Separate from the node mirror's staticBg walk-skip vote.
  streamStaticBgReady?: string;
  streamStaticBg?: boolean;
  // Admitted host still path + query; empty keeps the seat's placeholder until a source is admitted.
  streamStaticBgSource?: string;
  // Full seat descriptor identity for which that source was admitted. Empty retracts it.
  streamStaticBgSourceFor?: string;
  streamStaticParticles?: boolean;
  freezeDecor?: boolean;
  tweenReplay?: boolean;
  // Stage-B walk skip: this viewer's "Static background" setting, independent of image readiness or failure.
  // Per-connection unanimity input on the host: covered scenery is skipped from the producer walk only while
  // EVERY streaming mirror connection reports true. C# twin:
  // BrowserSettingsRequestEnvelope.StaticBg.
  staticBg?: boolean;
  // This viewer's TRAIL-DRIVE capability (it places the card-flight trail root from the declarative flight
  // hint). It is a capability rather than a preference. C# twin: BrowserSettingsRequestEnvelope.TrailDrive.
  trailDrive?: boolean;
}

// The last asset-cache token forwarded to the service worker. Module scope, not per-client: the worker holds ONE
// durable /res/ store for this origin, so what matters is the last value it was told, not which connection told
// it. Reconnects re-send the same token, and the guard keeps that from being a message per reconnect.
let lastPublishedAssetCacheToken: string | null = null;

/**
 * Hand the host's asset-cache token to the service worker, which drops its durable /res/ store when it moves.
 *
 * Deliberately silent everywhere it cannot work: no worker API, no controller yet (the very first load, before
 * `clients.claim()`), or a host too old to send a token. None of those are errors — they mean this origin has no
 * durable store to invalidate, or will get the token on the next envelope, and the build stamp still covers a
 * frontend rebuild on its own.
 */
function publishAssetCacheToken(token: string | null): void {
  if (!token || token === lastPublishedAssetCacheToken) return;
  try {
    const controller = navigator.serviceWorker?.controller;
    if (!controller) return;
    controller.postMessage({ type: "couchcoop-asset-identity", value: token });
    lastPublishedAssetCacheToken = token;
  } catch {
    // A worker that refuses a message is a cache that re-fetches, never a broken mirror.
  }
}

export interface MirrorClient {
  readonly handTargets: HandTargets;
  retireHandTargets(): void;
  /** Opaque, opt-in harness correlation only. */
  diagnosticTraceId?: number;
  hostAccess: BrowserHostAccess;
  /** Access generation whose fresh full scene has been accepted, not necessarily presented yet. */
  sceneGeneration: number | null;
  scenePresentationEpoch: number | null;
  /** Hold queued FULLs as well as partials while another presentation owns the seat. */
  setSceneAdmission(on: boolean): void;
  status: MirrorClientStatus;
  state: MirrorState;
  latency: MirrorLatency;
  // The latest `session` envelope from this connection (roster + screen kind + this viewer's assignment),
  // used by the shared join screen. Null until the first session arrives. The redirect-bearing join reply
  // (carrying `headlessMirrorPath` or `headlessMirrorPort`) also updates this after the redirect.
  session: BrowserSessionEnvelope | null;
  // Returns the request id, or null when the input could not be sent.
  sendInput(message: MirrorInputMessage): string | null;
  onInputResult(listener: (result: BrowserInputResultEnvelope) => void): () => void;
  requestClockSamples?(n: number): number;
  // Send a SEMANTIC action (`{type:"action"}`). The mirror drives gameplay with REAL INPUT, not semantic
  // actions; this channel is for the narrow cases the
  // maintainer has signed off — map travel (`select-map-node`, which also carries the run-global vote a synthetic
  // host-local seat has no map screen for) and the view-only `set-scroll-offset`. No viewer id is
  // sent: the host takes the acting seat from THIS connection (a joined seat's
  // socket is its own headless game; a direct-view socket is the host's game). Fire-and-forget — the host answers
  // with an `action-result` this client ignores (a refused vote simply doesn't travel, as a dead click didn't).
  //
  // Returns the `requestId` the send went out under, or null when input admission or the socket is closed. Every caller
  // but one throws it away; scroll authority needs it, because the absolute-scroll ack is only meaningful when it
  // can be matched to the send it answers (see MirrorScrollAck).
  sendAction(message: MirrorActionMessage): string | null;
  // Flow control: the renderer calls this after rendering a frame so the host releases the next (coalesced)
  // scene delta. This paces the stream to the device's real frame rate — the fix for the slow-client runaway.
  // No-op while the stream gate is off (nothing was rendered, so there is no frame to credit).
  sendSceneAck(): void;
  sendClientFramePresented(attemptId: string): void;
  sendClientViewError(attemptId: string, error: unknown, code?: "browser-render-failed" | "browser-transport-lost"): void;
  // The bounded resource census (see @/mirror/clientVitals for what it carries and why). Throttled HERE rather
  // than only at the caller, because the reason this exists is a page already short of memory: the guard has to
  // hold even if some future caller drives it from a frame callback. Returns whether it actually sent, which is
  // what the specs assert on.
  sendClientVitals(attemptId: string): boolean;
  // STREAM GATE. Turn the host's `scene-delta` stream on/off for THIS connection without reconnecting.
  // OFF: the host sends nothing at all and this client applies nothing (a viewer sitting on the join picker must
  // not pull — or render — a multiplayer host's game in the background). ON: the host replies with a fresh FULL
  // keyframe. The INITIAL value rides the connect URL (`?watch=0`) because only that can suppress the host's
  // connect-time keyframe. Idempotent; a change made before the socket opens is flushed on open.
  // A usable host capture announces stream intent so watch-on does not start its unused node mirror.
  sendWatch(on: boolean, renderer?: "stream"): void;
  // Ask this seat to switch renderer. `aspect` sets the stream's width when starting it; no-op when not open.
  sendRenderer(renderer: "stream" | "mirror", aspect?: number): void;
  // Whether this client currently wants the scene stream (the gate's live value).
  watching: boolean;
  // Send a co-op join request (name-choosing form). The host replies with a `session` message; if the server
  // spawned a headless game instance for this player, the session carries a seat route and
  // `options.onHeadlessRedirect` fires so the app can reconnect to the player's own game view.
  // `playerId` (the picked seat's "p:{netId}") is sent only when the join came from a roster BUTTON; it lets the
  // host resolve the exact seat instead of matching the label, which is what makes a rejoin land on the right netId.
  sendJoin(name: string, playerId?: string): void;
  // Ask the connected instance to send its `session` envelope again (`{type:"session-refresh"}`). The new renderer
  // asks once when its hub refused the token or ended. An optional id distinguishes the answer from queued
  // renderer updates. No-op when not open.
  requestSession(requestId?: string): void;
  // Retire a local join attempt after timeout/rollback. Late replies cannot reopen its view.
  // This does not cancel a server-side spawn or alter the connection's watch request.
  cancelPendingJoin(): void;
  // Send a SERVER-side settings change (refresh rate / freeze toggles / tween-replay / FMOD) over the `settings`
  // control channel. Fire-and-forget; no-op when the socket isn't open. Only the JOINED (headless) connection
  // should be sent to — the caller gates on that so the shared host game is never mutated. Absent fields are
  // no-ops on the host, so the one exception is a `staticBg`-ONLY payload to a seat viewer's gated host socket,
  // which sets that connection's own flag and touches no process lever (MirrorApp's syncHostStaticBg).
  sendSettings(payload: MirrorSettingsPayload): void;
  // Start/stop/reschedule the latency probe at runtime (ms; 0 = off). Used to run the ping→pong probe only while
  // the settings panel is open, without reconnecting. Clears and re-arms the ping timer.
  setPingInterval(intervalMs: number): void;
  close(): void;
}

const LATENCY_WINDOW = 50;

function percentile(sorted: number[], p: number): number | null {
  if (sorted.length === 0) {
    return null;
  }
  const index = Math.min(sorted.length - 1, Math.max(0, Math.ceil((p / 100) * sorted.length) - 1));
  return sorted[index];
}

export function connectMirrorClient(options: {
  // Explicit WebSocket URL. When provided, skips URL derivation from `location`; use this to reconnect to
  // a headless game instance after `onHeadlessRedirect` fires.
  url?: string;
  // Called after the connection status changes OR a delta is applied (state.revision bumped).
  onChange?: () => void;
  // Called for a newly received session envelope, before onChange.
  onSession?: () => void;
  // Called after a `pong` updates the rolling latency (kept separate from `onChange` so the render path
  // isn't woken by latency probes).
  onLatency?: () => void;
  // Called when the host responds to a `join` request with a shared path or a direct seat port.
  // The app reconnects to the same host through the given route to get its own game view.
  onHeadlessRedirect?: (target: string | number) => void;
  // Called when the join reply directs the viewer to WATCH THE HOST's own stream in place (no redirect):
  // the host seat was selected. The app renders the permitted host stream directly.
  onDirectView?: () => void;
  // Called when the join reply rejects the requested name (`joinRejection` code). The app shows the picker
  // with a mapped message instead of redirecting. `detail` is the host's own fault text, present only for the
  // "join-failed" code (a throw inside the host's join handler), and rendered under the mapped line.
  onJoinRejected?: (reason: string, detail?: string | null) => void;
  // BACKSTOP for a join that fails in a way nobody converted into `joinRejection`. The host answers a faulted
  // message with an `action-result` error — a type this client otherwise ignores entirely (see sendAction) — so
  // before this existed a server-side throw during a join was delivered, dropped, and the picker spun on
  // "Joining…" forever. Fired ONLY while a join is in flight, so an unrelated refused action (e.g. a map-node
  // vote the game turned down) can never clear the form. The app treats it as that join failing.
  onActionError?: (message: string) => void;
  // The host's running commentary on a join it has not answered yet (`join-progress`): stage, step and how long
  // it has been going. Fired ONLY for the join currently in flight — a progress carrying any other `requestId` is
  // about an attempt this client has already abandoned, and letting it through would re-animate a screen the
  // viewer has moved on from. The app renders it as a second line under "Joining…", which is the whole reason a
  // 40-second seat spawn no longer looks identical to a dead one.
  onJoinProgress?: (progress: BrowserJoinProgress) => void;
  // The host's named verdict about the seat THIS viewer was given (`seat-notice`): a port another program on the
  // host owns, a port the host computer blocks locally, or a path from this device to the seat that is blocked.
  // Fired whether or not a join is in flight — the case it exists for is a join that already succeeded and a
  // redirect to a port this device cannot open — and a `none` cause withdraws whatever was last shown.
  onSeatNotice?: (notice: BrowserSeatNotice) => void;
  // The ABSOLUTE-SCROLL ack (see MirrorScrollAck). The one `action-result` this client reads for its
  // VALUE rather than for the fact that it failed. Fired only for a SUCCESSFUL `set-scroll-offset` result, i.e.
  // strictly after the join backstop above has had its look, so nothing about join failure changes.
  onScrollAck?: (ack: MirrorScrollAck) => void;
  // When > 0, send pings at this interval (ms) and track the round trips in `client.latency`.
  pingIntervalMs?: number;
  // Whether this connection starts WATCHING the host's scene stream. Defaults to true.
  // False appends `watch=0` to the derived URL, so the host sends no connect keyframe and no
  // deltas until `sendWatch(true)`. Ignored when an explicit `url` is supplied — that URL carries its own query.
  watch?: boolean;
  // Stage-B walk skip: whether this viewer shows the static combat background at connect time. The derived URL
  // always carries the canonical `staticBg=0|1` selector; later flips ride the `settings` control message.
  // Ignored when an explicit `url` is supplied — that URL carries its own query.
  staticBg?: boolean;
  // Trail drive: whether this viewer drives the card-flight trail root from its declarative flight hint. The
  // derived URL always carries the canonical `trailDrive=0|1` selector; later flips ride the settings payload.
  // Ignored when an explicit `url` is supplied — that URL carries its own query.
  trailDrive?: boolean;
  WebSocketCtor?: typeof WebSocket;
  location?: Pick<Location, "href" | "protocol">;
  reloadOnServerReload?: () => void;
  // A headless instance is exiting after losing its host connection or completing a run. The app returns to
  // the original host. For a completed run, notify it before publishing the disconnected status.
  onHostGone?: (reason: string) => void;
  // TEST SEAM for the client-vitals census: where it reads the page from. Production leaves it unset and gets
  // `defaultClientVitalsSources()`, which reads the real document, window and settings store.
  vitalsSources?: ClientVitalsSources;
  // DEV attribution seam. Production and application callers use the module singleton; focused tests may inject
  // an isolated receipt owner without mutating the pre-navigation global.
  sceneAblationRuntime?: Pick<typeof sceneAblation, "noteSceneDelta" | "noteCreditReturned">;
} = {}): MirrorClient {
  const sourceLocation = options.location ?? window.location;
  const vitalsSources = options.vitalsSources ?? defaultClientVitalsSources();
  const WebSocketCtor = options.WebSocketCtor ?? hostWebSocketCtor();
  const sceneAblationRuntime = options.sceneAblationRuntime ?? sceneAblation;
  const diagnosticSocketRole = lifecycleSocketRole(options.url !== undefined);
  const state = createMirrorState();
  const traceClientId = warmAckTraceEnabled() ? ++nextWarmTraceClientId : null;
  const latency: MirrorLatency = emptyMirrorLatency();
  // The gate's desired value, and what the HOST currently believes (seeded from the connect URL) so a flip is
  // sent exactly once and a pre-open change is flushed on open.
  let watching = options.watch !== false;
  let hostWatching = watching;
  const handTargets = createHandTargets();
  const clearHandTargets = () => handTargets.replace([]);
  let acceptsHandTargets = true;
  const client: MirrorClient = {
    handTargets,
    retireHandTargets() {
      acceptsHandTargets = false;
      clearHandTargets();
    },
    hostAccess: normalizeHostAccess(null),
    sceneGeneration: null,
    scenePresentationEpoch: null,
    setSceneAdmission,
    status: "connecting",
    state,
    latency,
    session: null,
    watching,
    sendInput,
    onInputResult,
    sendAction,
    sendSceneAck,
    sendClientFramePresented,
    sendClientViewError,
    sendClientVitals,
    sendJoin,
    requestSession,
    cancelPendingJoin,
    sendSettings,
    sendWatch,
    sendRenderer,
    setPingInterval,
    close
  };
  if (traceClientId !== null) client.diagnosticTraceId = traceClientId;
  const notify = () => options.onChange?.();
  const reloadOnServerReload = options.reloadOnServerReload ?? (() => globalThis.location.reload());

  const socket = new WebSocketCtor(
    options.url
      ?? buildMirrorWebSocketUrl(
        sourceLocation,
        watching,
        options.staticBg === true,
        options.trailDrive === true)
  );

  // REPRO RECORDER (reproRecorder.ts) — the OUTGOING tap. Every tap lives inside `connectMirrorClient`, which is
  // what makes this complete without any registration machinery: a session can run through several clients (the
  // host socket, a headless redirect, a reconnect ladder — see MirrorApp's `allClients`) and each one is tapped
  // as it is built.
  //
  // Wrapping the socket INSTANCE's `send` — rather than adding a call at each of the six send sites — is the only
  // version of this that cannot rot: a seventh send site added later is captured for free, and an own property
  // shadows the prototype method, so the test doubles injected through `WebSocketCtor` are wrapped exactly as a
  // real WebSocket is. The recorder early-outs on a boolean when it is not armed, which is the entire cost a
  // viewer who never turns it on pays here.
  const nativeSend = socket.send.bind(socket);
  socket.send = (data: Parameters<typeof nativeSend>[0]): void => {
    reproRecorder.tapWireOut(data, diagnosticSocketRole);
    nativeSend(data);
  };
  reproRecorder.tapWsLifecycle("ctor", diagnosticSocketRole);

  let joinSequence = 0;
  // Whether a `join` we sent is still unanswered. Gates the `action-result` backstop below so it only ever speaks
  // for a join. Set on send; cleared by whichever session directive resolves the join, by the backstop itself,
  // and on close (a dropped socket resets the whole dance app-side anyway).
  let joinPending = false;
  // …and WHICH join that is. `join-progress` carries the requestId it describes, so a straggler about a previous
  // attempt (a retry after a timeout, a seat the viewer gave up on) can be told from live progress and dropped.
  // Cleared in exact lockstep with `joinPending` — the two answer the same question from different angles.
  let joinRequestId: string | null = null;
  let inputSequence = 0;
  let inputResultListeners: Set<(result: BrowserInputResultEnvelope) => void> | undefined;
  const inputRequestPrefix = pageLatProbe
    ? `input:${crypto.getRandomValues(new Uint32Array(4)).join("-")}:`
    : "input:";
  const clockSamples = pageLatProbe ? new Map<number, number>() : undefined;
  let settingsSequence = 0;
  let actionSequence = 0;
  // How many scene deltas have been APPLIED since the last `scene-ack` left this client — the flow-control
  // ledger sendSceneAck spends. See the comment on sendSceneAck for why it is counted this way.
  let deltasSinceAck = 0;

  // One rolling RTT bucket per ping variant. Each keeps its OWN single-outstanding guard: if a pong is slow we
  // must NOT keep firing that variant (queued pongs would inflate the very number we're measuring), and a stale
  // outstanding ping times out so the probe recovers. Buckets are independent so a slow game main-thread pong
  // never blocks the network probe (or vice-versa).
  interface LatencyBucket {
    samples: number[];
    outstanding: boolean;
    deadline: number;
  }
  const networkBucket: LatencyBucket = { samples: [], outstanding: false, deadline: 0 };
  const gameBucket: LatencyBucket = { samples: [], outstanding: false, deadline: 0 };
  let pingTimer: ReturnType<typeof setInterval> | null = null;
  // Mutable probe interval (ms; 0 = off). Seeded from options; changed live via setPingInterval.
  let pingIntervalMs = options.pingIntervalMs ?? 0;
  const PING_TIMEOUT_MS = 2000;
  let closed = false;
  let wakeSequence = 0;
  let wakeToken: number | null = null;
  let wakeTimer: ReturnType<typeof setTimeout> | null = null;
  const wakeDocument = typeof document === "undefined" ? null : document;
  const wakeWindow = typeof window === "undefined" ? null : window;

  // A suspended phone may resume with an OPEN socket that never produces close/error. Validate the round trip
  // once when the page returns or the network comes back; ordinary connected time adds no recurring probe.
  // Negative echo tokens cannot collide with RTT timestamps or clock-sample tokens.
  function checkConnectionAfterWake(): void {
    if (closed || client.status !== "connected" || wakeDocument?.visibilityState === "hidden") return;
    if (socket.readyState !== WebSocketCtor.OPEN) {
      failWakeConnection();
      return;
    }
    if (wakeTimer !== null) return; // pageshow, visibility and online can describe the same wake
    wakeToken = --wakeSequence;
    wakeTimer = setTimeout(() => {
      cancelWakeProbe();
      if (wakeDocument?.visibilityState !== "hidden") failWakeConnection();
    }, WAKE_PING_TIMEOUT_MS);
    try { socket.send(JSON.stringify({ type: "ping", t0: wakeToken })); }
    catch { failWakeConnection(); }
  }

  function cancelWakeProbe(): void {
    if (wakeTimer !== null) clearTimeout(wakeTimer);
    wakeTimer = null;
    wakeToken = null;
  }

  function onWakeVisibilityChange(): void {
    if (wakeDocument?.visibilityState === "hidden") cancelWakeProbe();
    else checkConnectionAfterWake();
  }

  function stopWakeChecks(): void {
    cancelWakeProbe();
    wakeDocument?.removeEventListener("visibilitychange", onWakeVisibilityChange);
    wakeWindow?.removeEventListener("pageshow", checkConnectionAfterWake);
    wakeWindow?.removeEventListener("online", checkConnectionAfterWake);
    wakeWindow?.removeEventListener("pagehide", cancelWakeProbe);
  }

  function finishConnection(): void {
    closed = true;
    clearHandTargets();
    stopWakeChecks();
    stopPing();
    cancelPendingJoin();
    const changed = client.status !== "disconnected";
    client.status = "disconnected";
    if (changed) notify();
  }

  function failWakeConnection(): void {
    // Publish the drop before asking the browser to close: a stale transport may never deliver onclose.
    finishConnection();
    try { socket.close(); } catch { /* The app's ordinary reconnect ladder already owns recovery. */ }
  }

  wakeDocument?.addEventListener("visibilitychange", onWakeVisibilityChange);
  wakeWindow?.addEventListener("pageshow", checkConnectionAfterWake);
  wakeWindow?.addEventListener("online", checkConnectionAfterWake);
  wakeWindow?.addEventListener("pagehide", cancelWakeProbe);

  function recordRtt(bucket: LatencyBucket, mainThread: boolean, rtt: number): void {
    bucket.outstanding = false;
    if (!Number.isFinite(rtt) || rtt < 0) {
      return;
    }
    bucket.samples.push(rtt);
    if (bucket.samples.length > LATENCY_WINDOW) {
      bucket.samples.shift();
    }
    const sorted = [...bucket.samples].sort((a, b) => a - b);
    if (mainThread) {
      latency.gameLastMs = rtt;
      latency.gameP50 = percentile(sorted, 50);
      latency.gameP95 = percentile(sorted, 95);
      latency.gameCount = bucket.samples.length;
    } else {
      latency.lastMs = rtt;
      latency.p50 = percentile(sorted, 50);
      latency.p95 = percentile(sorted, 95);
      latency.count = bucket.samples.length;
    }
    options.onLatency?.();
  }

  // Send one probe of a variant (guarded by its own bucket's single-outstanding flag).
  function sendProbe(bucket: LatencyBucket, mainThread: boolean): void {
    if (socket.readyState !== WebSocketCtor.OPEN) {
      return;
    }
    const now = performance.now();
    if (bucket.outstanding && now < bucket.deadline) {
      return; // a previous ping of this variant is still in flight (and hasn't timed out) — don't pile on
    }
    bucket.outstanding = true;
    bucket.deadline = now + PING_TIMEOUT_MS;
    try {
      // The network variant is the bare `{type:"ping"}` the host answers immediately; the game variant adds
      // `mainThread:true` so the server round-trips it through the game's main thread.
      socket.send(JSON.stringify(mainThread ? { type: "ping", t0: now, mainThread: true } : { type: "ping", t0: now }));
    } catch {
      bucket.outstanding = false; // racing close — allow the next attempt
    }
  }

  if (clockSamples) {
    let nextClockToken = 2 ** 48;
    client.requestClockSamples = (n) => {
      if (socket.readyState !== WebSocketCtor.OPEN || !Number.isFinite(n)) return 0;
      let sent = 0;
      const limit = Math.min(Math.floor(n), 256 - clockSamples.size);
      while (sent < limit) {
        const tSend = performance.now();
        // Reserve tokens above the page clock to keep this burst separate from the RTT panel.
        const token = nextClockToken++;
        try {
          socket.send(JSON.stringify({ type: "ping", t0: token }));
        } catch {
          break;
        }
        clockSamples.set(token, tSend);
        sent += 1;
      }
      return sent;
    };
  }

  function sendPing(): void {
    sendProbe(networkBucket, false);
    sendProbe(gameBucket, true);
  }

  function startPing(): void {
    if (pingTimer !== null || pingIntervalMs <= 0) {
      return;
    }
    sendPing();
    pingTimer = setInterval(sendPing, pingIntervalMs);
  }

  // Change the probe cadence live (0 = off). Clears any existing timer and re-arms if we're connected + on.
  function setPingInterval(intervalMs: number): void {
    pingIntervalMs = Math.max(0, intervalMs);
    stopPing();
    if (client.status === "connected" && pingIntervalMs > 0) {
      startPing();
    }
  }

  function stopPing(): void {
    if (pingTimer !== null) {
      clearInterval(pingTimer);
      pingTimer = null;
    }
  }

  let sceneAdmission = true;
  let presentationEpoch: number | null = null;
  let presentationReady = true;
  let mirrorCompatible = true;

  function retireScene(): void {
    awaitingFullScene = true;
    client.sceneGeneration = null;
    client.scenePresentationEpoch = null;
    deltasSinceAck = 0;
    state.pendingHints.length = 0;
    state.pendingCardFlights.length = 0;
  }

  function setSceneAdmission(on: boolean): void {
    if (sceneAdmission === on) return;
    sceneAdmission = on;
    retireScene();
  }

  function sendInput(message: MirrorInputMessage): string | null {
    // Gated on hostAccess.allowed (the viewer is authorized to control this seat), NOT on `watching`: the old
    // mirror only controlled while it pulled the node-geometry scene, but the new renderer controls the
    // same seat through the stream while `watch` is off, and a receive-only page has no `sendInput` wired.
    if (!client.hostAccess.allowed || socket.readyState !== WebSocketCtor.OPEN
      || (presentationEpoch !== null && (!presentationReady || message.presentationEpoch !== presentationEpoch))
      || (message.presentationRevision !== undefined
        && message.presentationRevision !== client.session?.rendererState?.presentationRevision)) {
      return null;
    }
    inputSequence += 1;
    const requestId = `${inputRequestPrefix}${inputSequence}`;
    let sentId: string | null = null;
    try {
      const payload = JSON.stringify({ type: "input", requestId, ...message, ack: message.ack === true ? true : undefined });
      const probe = pageLatProbe && message[latInput];
      const sendMs = probe ? performance.now() : 0;
      socket.send(payload);
      sentId = requestId;
      if (probe) probe.stream.sent(requestId, probe, sendMs);
    } catch {
      // A racing close between the readyState check and send — drop it; input is best-effort.
    }
    return sentId;
  }

  function onInputResult(listener: (result: BrowserInputResultEnvelope) => void): () => void {
    (inputResultListeners ??= new Set()).add(listener);
    return () => { inputResultListeners?.delete(listener); };
  }

  function sendAction(message: MirrorActionMessage): string | null {
    if (!watching || !sceneAdmission || !client.hostAccess.allowed || socket.readyState !== WebSocketCtor.OPEN
      || (presentationEpoch !== null && (!presentationReady || awaitingFullScene
        || client.scenePresentationEpoch !== presentationEpoch || message.presentationEpoch !== presentationEpoch))) {
      return null;
    }
    actionSequence += 1;
    const requestId = `action:${actionSequence}`;
    try {
      socket.send(JSON.stringify({
        type: "action",
        requestId,
        semanticActionId: message.semanticActionId,
        ...(message.presentationEpoch !== undefined ? { presentationEpoch: message.presentationEpoch } : {}),
        // Omitted (not sent as an empty object) when there are no args, so the envelope stays minimal.
        ...(message.args && Object.keys(message.args).length ? { args: message.args } : {})
      }));
      return requestId;
    } catch {
      // A racing close between the readyState check and send — drop it; a tap is best-effort like any input.
      return null;
    }
  }

  // Flow control: the host holds ONE binary send credit and this ack grants it idempotently
  // (CouchCoopWebSocketConnection.GrantSceneCredit). One ack closes every delta applied since the prior ack;
  // timeout-delivered bursts can therefore produce several applied deltas for one acknowledgement.
  //
  // The caller is "a frame was rendered", which is NOT the same thing: a render is also scheduled by a texture's
  // natural size resolving, an atlas region finishing its bake, the aspect/spread change, and the spine /
  // backstop-occlusion / static-bg setting watchers. Each of those used to send an ack granting a credit the host
  // was never holding — a pure per-send tax on a mid-range Android phone, and the texture/atlas pair fire constantly during
  // a combat texture storm.
  //
  // The ledger is therefore "deltas applied SINCE THE LAST ACK", not "this render consumed a delta". That
  // distinction is what makes it stall-proof: whichever render happens to run next pays off the outstanding
  // delta, including the case where the delta was consumed by a reconcile that does not ack at all (the
  // mount-time one). Frames that consumed nothing new send nothing; the host's 500ms self-heal remains the
  // backstop it always was for a delta that never reaches a render.
  const SCENE_ACK = '{"type":"scene-ack"}';

  function sendConnectionReceipt(attemptId: string, fields: Record<string, string | number>): boolean {
    if (!attemptId || attemptId.length > 128 || socket.readyState !== WebSocketCtor.OPEN) return false;
    try {
      socket.send(JSON.stringify({ ...fields, attemptId }));
      return true;
    } catch {
      return false; // Racing close.
    }
  }

  function sendClientFramePresented(attemptId: string): void {
    sendConnectionReceipt(attemptId, { type: "client-frame-presented" });
  }

  function sendClientViewError(attemptId: string, error: unknown, code?: "browser-render-failed" | "browser-transport-lost"): void {
    lifecycleEvent({ kind: "error", category: code === "browser-transport-lost" ? "transport" : "render" });
    const detail = error instanceof Error ? `${error.name}: ${error.message}` : String(error);
    sendConnectionReceipt(attemptId, {
      type: "client-view-error", code: code ?? "browser-render-failed", detail: detail.slice(0, 2048)
    });
  }

  // The census cadence. Slow on purpose: its value is "what was this page holding shortly before it died", and a
  // kill is not something you can sample your way closer to — the host keeps only the latest, and every send is a
  // JSON.stringify plus a DOM census on a device we already suspect is struggling. 2s costs nothing and is far
  // inside the ~600ms-after-first-frame window the reported crash occupied.
  const VITALS_INTERVAL_MS = 2_000;
  let lastVitalsAt = Number.NEGATIVE_INFINITY;

  function sendClientVitals(attemptId: string): boolean {
    const now = performance.now();
    if (now - lastVitalsAt < VITALS_INTERVAL_MS) return false;
    const vitals = collectClientVitals(vitalsSources);
    // Stamped BEFORE the send so a throw (a racing close) still spends the slot: a socket that is going away is
    // not a reason to start censusing the DOM every frame.
    lastVitalsAt = now;
    return sendConnectionReceipt(attemptId, { type: "client-vitals", ...vitals });
  }

  function sendSceneAck(): void {
    if (warmAckTraceEnabled()) emitWarmAckTrace({ kind: "ack-attempt", clientId: traceClientId,
      socketId: traceClientId, revision: state.revision, deltasSinceAck, watching,
      readyState: socket.readyState });
    if (deltasSinceAck === 0 || !watching || socket.readyState !== WebSocketCtor.OPEN) {
      if (warmAckTraceEnabled()) emitWarmAckTrace({ kind: "ack-guard", clientId: traceClientId,
        socketId: traceClientId, revision: state.revision, deltasSinceAck, watching,
        readyState: socket.readyState, guard: deltasSinceAck === 0 ? "empty" :
          !watching ? "watch-off" : "socket-not-open" });
      return;
    }
    deltasSinceAck = 0;
    try {
      socket.send(SCENE_ACK);
      if (warmAckTraceEnabled()) emitWarmAckTrace({ kind: "ack-sent", clientId: traceClientId,
        socketId: traceClientId, revision: state.revision, deltasSinceAck, watching,
        readyState: socket.readyState });
      sceneAblationRuntime.noteCreditReturned();
      sceneCheckpoint("ack-sent");
    } catch {
      if (warmAckTraceEnabled()) emitWarmAckTrace({ kind: "ack-send-error", clientId: traceClientId,
        socketId: traceClientId, revision: state.revision, deltasSinceAck, watching,
        readyState: socket.readyState });
      // Racing close — drop it; the host's self-heal timeout re-grants credit if an ack is lost.
    }
  }

  let watchRenderer: "stream" | undefined;

  function sendWatch(on: boolean, renderer?: "stream"): void {
    watchRenderer = on ? renderer : undefined;
    if (on !== watching) {
      awaitingFullScene = true;
      client.sceneGeneration = null;
      client.scenePresentationEpoch = null;
      deltasSinceAck = 0;
      state.pendingHints.length = 0;
      state.pendingCardFlights.length = 0;
    }
    watching = on;
    client.watching = on;
    flushWatch();
  }

  function flushWatch(): void {
    if (socket.readyState !== WebSocketCtor.OPEN || hostWatching === watching) {
      return;
    }
    hostWatching = watching;
    try {
      socket.send(JSON.stringify({ type: "watch", on: watching,
        ...(watching && watchRenderer === "stream" ? { renderer: "stream", rendererProtocol: 2 } : {}) }));
    } catch {
      // Racing close — drop it; a reconnect re-establishes the gate through the connect URL.
      hostWatching = !watching;
    }
  }

  function sendRenderer(renderer: "stream" | "mirror", aspect?: number): void {
    if (socket.readyState !== WebSocketCtor.OPEN) return;
    try {
      socket.send(JSON.stringify({ type: "renderer", rendererProtocol: 2, renderer,
        ...(renderer === "stream" && finiteAspect(aspect) ? { aspect } : {}) }));
    } catch {
      // Racing close — drop it; a reconnect applies the saved choice after its first session.
    }
  }

  function sendJoin(name: string, playerId?: string): void {
    if (socket.readyState !== WebSocketCtor.OPEN) {
      return;
    }
    joinSequence += 1;
    const requestId = `join:${joinSequence}`;
    // This page's pre-WebSocket identity (see join/visitId.ts). The host merges the `GET /` that preceded
    // this socket into THIS connection's row with it; a page that has none joins byte-identically to before.
    const visit = readVisitId();
    try {
      socket.send(JSON.stringify({
        type: "join",
        rendererProtocol: 2,
        requestId,
        name: name.trim(),
        // Omitted (not null) when there is no picked seat, so a free-text join's bytes are exactly as before.
        ...(playerId ? { playerId } : {}),
        ...(visit ? { visit } : {})
      }));
      joinPending = true;
      joinRequestId = requestId;
    } catch {
      // Racing close — drop it.
    }
  }

  function requestSession(requestId?: string): void {
    if (socket.readyState !== WebSocketCtor.OPEN) {
      return;
    }
    try {
      socket.send(JSON.stringify({ type: "session-refresh", ...(requestId ? { requestId } : {}) }));
    } catch {
      // Racing close — drop it; a reconnect sends a fresh session anyway.
    }
  }

  function cancelPendingJoin(): void {
    joinPending = false;
    joinRequestId = null;
  }

  function sendSettings(payload: MirrorSettingsPayload): void {
    if (socket.readyState !== WebSocketCtor.OPEN) {
      return;
    }
    // Connection capabilities remain available while the shared host is private.
    if (!client.hostAccess.allowed) {
      payload = Object.fromEntries(Object.entries(payload).filter(([key]) =>
        key === "staticBg" || key === "streamStaticBg" || key === "streamStaticBgSource" || key === "streamStaticBgSourceFor"
        || key === "streamClientFlipbooks" || key === "trailDrive" || key === "tweenReplay"));
      if (Object.keys(payload).length === 0) return;
    }
    settingsSequence += 1;
    try {
      socket.send(JSON.stringify({ type: "settings", requestId: `settings:${settingsSequence}`, ...payload }));
    } catch {
      // Racing close — drop it; the panel re-sends on the next change.
    }
  }

  socket.addEventListener("open", () => {
    if (closed) return;
    lifecycleEvent({ kind: "ws-open", role: diagnosticSocketRole });
    reproRecorder.tapWsLifecycle("open", diagnosticSocketRole);
    client.status = "connected";
    // Flush a gate change made between construction and open (e.g. the first session already told us the host
    // isn't on a multiplayer screen while the socket was still connecting).
    flushWatch();
    notify();
    startPing();
  });

  let awaitingFullScene = true;

  function updateHostAccess(access: BrowserHostAccess): void {
    if (access.generation < client.hostAccess.generation) return;
    const changed = access.generation !== client.hostAccess.generation;
    const clear = access.sceneResetGeneration !== client.hostAccess.sceneResetGeneration
      || (!access.allowed && access.reason !== "transitioning");
    if (clear) {
      // A sticky reset epoch also catches a protected screen hidden by coalesced status updates.
      const revision = state.revision + 1;
      const epoch = state.sceneRootEpoch + 1;
      Object.assign(state, createMirrorState(), { revision, sceneRootEpoch: epoch, sceneRewrite: true });
    }
    if (changed || clear || !access.allowed) {
      state.pendingHints.length = 0;
      state.pendingCardFlights.length = 0;
      awaitingFullScene = true;
      client.sceneGeneration = null;
      client.scenePresentationEpoch = null;
      deltasSinceAck = 0;
    }
    client.hostAccess = access;
    if (client.session) client.session = { ...client.session, hostAccess: access };
    if (clear || !access.allowed) clearHandTargets();
  }

  socket.addEventListener("message", (event) => {
    if (closed) return;
    const clockRecvMs = clockSamples?.size ? performance.now() : 0;
    const data = String((event as MessageEvent).data);
    // REPRO RECORDER — the INCOMING tap, deliberately the first statement after the string coercion: ABOVE the
    // JSON.parse (a malformed frame is evidence too) and ABOVE the `watching` gate below, so the stragglers a
    // gated viewer drops are in the file. "The client received it and ignored it" and "the host never sent it"
    // are different bugs, and this is the only place they can still be told apart.
    reproRecorder.tapWireIn(data, diagnosticSocketRole);
    let raw: unknown;
    try {
      raw = wirePhase("json-parse", () => JSON.parse(data));
    } catch {
      return;
    }

    if (raw && typeof raw === "object" && (raw as { type?: unknown }).type === "host-access") {
      updateHostAccess(normalizeHostAccess((raw as { hostAccess?: unknown }).hostAccess));
      notify();
      return;
    }

    if ((raw as { type?: unknown } | null)?.type === "hand-targets") {
      if (acceptsHandTargets && client.session && client.hostAccess.allowed) {
        let envelope;
        try { envelope = parseBrowserEnvelopeValue(raw); }
        catch { return; }
        if (envelope.type === "hand-targets") handTargets.replace(envelope.holders);
      }
      return;
    }

    // `pong` carries the client's `t0` back — compute RTT and skip the render path. `mainThread:true` echoes the
    // game-variant ping (answered from the game's main thread), so it lands in the game bucket; anything else is
    // the network variant.
    if (raw && typeof raw === "object" && (raw as { type?: unknown }).type === "pong") {
      const t0 = (raw as { t0?: unknown }).t0;
      if (typeof t0 === "number") {
        const tSend = clockSamples?.get(t0);
        if (tSend !== undefined && clockSamples?.delete(t0)) {
          const seatMonoUs = (raw as { seatMonoUs?: unknown }).seatMonoUs;
          if (typeof seatMonoUs === "number" && Number.isFinite(seatMonoUs)) {
            pageLatProbe?.recordClock({ t_send: tSend, t_recv: clockRecvMs, seatMonoUs });
          }
          return;
        }
        const mainThread = (raw as { mainThread?: unknown }).mainThread === true;
        if (t0 < 0) {
          if (!mainThread && t0 === wakeToken) cancelWakeProbe();
          return;
        }
        recordRtt(mainThread ? gameBucket : networkBucket, mainThread, performance.now() - t0);
      }
      return;
    }

    if (raw && typeof raw === "object" && (raw as { type?: unknown }).type === "server-reload") {
      const reason = (raw as { reason?: unknown }).reason;
      if (reason === RUN_FINISHED_REASON && options.onHostGone) {
        // Let the app retire the completed view before onChange can report a transport failure for it.
        options.onHostGone(reason);
        finishConnection();
        return;
      }
      finishConnection();
      // A HEADLESS instance's last gasp before it exits (its host game connection is permanently gone) is NOT a
      // "the server is coming back, reload" — the port this socket points at is going away. Hand it to the app,
      // which falls back to the original host, instead of reloading the page against a dying instance.
      if (reason === HEADLESS_HOST_DISCONNECTED_REASON && options.onHostGone) {
        options.onHostGone(reason);
        return;
      }
      setTimeout(reloadOnServerReload, 50);
      return;
    }

    // Raw input replies are independent of the UI and of the scene watch gate.
    if (raw && typeof raw === "object" && (raw as { type?: unknown }).type === "input-result") {
      if (inputResultListeners?.size) {
        const result = parseBrowserEnvelopeValue(raw);
        if (result.type === "input-result") {
          for (const listener of inputResultListeners) listener(result);
        }
      }
      return;
    }

    // The `action-result` BACKSTOP. This client is otherwise deliberately deaf to action results, but the host's
    // receive loop answers ANY faulted message — a join included — with exactly this envelope, so a server-side
    // throw during a join used to vanish here and leave the picker spinning. While a join is outstanding, an
    // error-carrying result is that join failing. Placed ABOVE the `watching` gate on purpose: a viewer sitting on
    // the join picker has the scene stream turned OFF, which is precisely when this needs to fire.
    if (raw && typeof raw === "object" && (raw as { type?: unknown }).type === "action-result") {
      const code = (raw as { code?: unknown }).code;
      const requestId = (raw as { requestId?: unknown }).requestId;
      if (joinPending && (requestId == null || requestId === joinRequestId)
        && typeof code === "string" && code.length > 0) {
        cancelPendingJoin();
        const message = (raw as { message?: unknown }).message;
        options.onActionError?.(typeof message === "string" && message ? message : code);
        return;
      }
      // The ABSOLUTE-SCROLL ack. Deliberately BELOW the backstop, and reading only SUCCESSFUL results, so
      // the "a faulted message during a join is that join failing" rule keeps first refusal on every error-carrying
      // envelope exactly as it did before this existed.
      const ack = readScrollAck(raw);
      if (ack) {
        options.onScrollAck?.(ack);
      }
      return;
    }

    // `join-progress` — the host saying what it is doing about the join we are waiting on. ABOVE the `watching`
    // gate for exactly the reason the backstop above it is: a viewer sitting on the join picker has the scene
    // stream turned OFF, which is precisely the state this speaks for. (Dropped here, it would be silence during
    // the one wait that most needs a voice.)
    //
    // Matched against the join IN FLIGHT. A progress for any other requestId is a straggler about an attempt this
    // client has abandoned — a retry after the join timeout, a seat the viewer walked away from — and rendering
    // it would restart a countdown on a screen that has moved on.
    if (raw && typeof raw === "object" && (raw as { type?: unknown }).type === "join-progress") {
      const progress = parseJoinProgress(raw);
      if (progress && joinPending && progress.requestId === joinRequestId) {
        options.onJoinProgress?.(progress);
      }
      return;
    }

    // `seat-notice` — the host's named verdict about why this viewer's seat is not serving them. ABOVE the
    // `watching` gate, and — unlike the progress above it — NOT tied to a join in flight: the case it exists for
    // is a viewer whose join already SUCCEEDED and who was redirected to a seat port their device cannot open.
    // That viewer's stream gate on this socket is shut (the redirect turns it off, and the socket stays open only
    // so the host does not Release() the seat), so a handler below the gate would be silent during precisely the
    // wait this speaks for.
    if (raw && typeof raw === "object" && (raw as { type?: unknown }).type === "seat-notice") {
      const notice = parseSeatNotice(raw);
      if (notice) {
        options.onSeatNotice?.(notice);
      }
      return;
    }

    // `session` carries the roster + screen kind (for the shared join screen) and — on a join reply — one of
    // directives: `directView` (watch the host stream in place), `headlessMirrorPath` / `headlessMirrorPort`
    // (redirect to this player's own headless game view), or `joinRejection` (name not servable → show picker +
    // message). Parse + surface the session first (so the form updates), then act on the directive in order.
    if (raw && typeof raw === "object" && (raw as { type?: unknown }).type === "session") {
      let parsed: BrowserSessionEnvelope | null = null;
      try {
        // The already-parsed value, NOT the string: `raw` above is this exact frame, and re-parsing it here
        // doubled the JSON cost of every session envelope for nothing.
        const envelope = parseBrowserEnvelopeValue(raw);
        if (envelope.type === "session") {
          // Join replies carry the request id we sent. A timeout, retry, completed join or rollback
          // retires that id; reject its entire reply before it can replace the current assignment.
          // Roster pushes and explicit watch replies are independent session updates.
          if (envelope.requestId?.startsWith("join:") && envelope.requestId !== joinRequestId) return;
          const hasJoinDirective = envelope.directView === true
            || typeof envelope.headlessMirrorPath === "string"
            || typeof envelope.headlessMirrorPort === "number"
            || typeof envelope.joinRejection === "string";
          // Legacy replies may omit ids. Once an attempt is retired they cannot reopen it; an active
          // join still accepts these replies, as does initial unsolicited direct-view bootstrap.
          if (!envelope.requestId && hasJoinDirective && !joinPending && joinSequence > 0) return;
          const presentation = envelope.rendererState;
          if (presentationEpoch !== null && presentation?.presentationEpoch !== undefined
            && presentation.presentationEpoch < presentationEpoch) return;
          if (presentation?.presentationEpoch !== undefined) {
            const ready = presentation.presentationReady === true;
            const compatible = presentation.presentationWidth === 1920 && presentation.presentationHeight === 1080;
            if (presentationEpoch !== presentation.presentationEpoch || presentationReady !== ready || mirrorCompatible !== compatible) {
              retireScene();
            }
            presentationEpoch = presentation.presentationEpoch;
            presentationReady = ready;
            mirrorCompatible = compatible;
          } else if (presentationEpoch !== null) {
            presentationReady = false;
            retireScene();
          }
          parsed = envelope;
          updateHostAccess(envelope.hostAccess ?? normalizeHostAccess(null));
          client.session = { ...envelope, hostAccess: client.hostAccess };
          // The host's game build, latched for the two clients of it: every asset URL this page mints from
          // here on (`?b=` — @/join/assetVersion), and the service worker's durable /res/ store, which drops
          // the entries stranded under the previous build's URLs. Both from the one envelope field, so the
          // page and the worker can never disagree about which build they are caching for.
          publishAssetVersion(envelope.assetCacheToken ?? null);
          publishAssetCacheToken(envelope.assetCacheToken ?? null);
          // The atlas pages this host's build actually ships. Latched module-side, where the idle prefetch
          // reads it: on a first connect the prefetch chain is already walking by the time this lands, and it
          // re-checks per page, so the answer binds the pages further down the list (the card atlas).
          publishAtlasManifest(envelope.atlasManifest ?? null);
          options.onSession?.();
          notify();
        }
      } catch {
        // Malformed session — ignore; the form falls back to its placeholder.
      }

      if (parsed?.directView === true) {
        cancelPendingJoin();
        options.onDirectView?.();
      } else if (typeof parsed?.headlessMirrorPath === "string") {
        cancelPendingJoin();
        if (isValidSharedMirrorPath(parsed.headlessMirrorPath)) {
          options.onHeadlessRedirect?.(parsed.headlessMirrorPath);
        } else {
          options.onJoinRejected?.("join-failed", "The host supplied an invalid shared seat route.");
        }
      } else if (typeof parsed?.headlessMirrorPort === "number") {
        cancelPendingJoin();
        // A tunnel can address host routes only; a port carries no shared-seat capability.
        if (globalThis.__couchCoopTunnel) {
          console.warn("[couch-coop] Tunnel seat redirect requires headlessMirrorPath; the host supplied only a port.");
          options.onJoinRejected?.("join-failed");
        } else options.onHeadlessRedirect?.(parsed.headlessMirrorPort);
      } else if (typeof parsed?.joinRejection === "string") {
        cancelPendingJoin();
        // A rejection is TERMINAL on its own — it is not cross-checked against `session.joined`. It used to be,
        // and that was the "the join screen spins forever" bug: the host derives `session` from the name→roster
        // assignment, which happily reports `joined: true` for a name it just refused to serve, so the guard
        // dropped the rejection, `pendingName` was never cleared, and the viewer waited on a seat that was never
        // coming. Newer hosts no longer send the contradictory pair, but the client must not depend on that —
        // the two directives above already take precedence, so nothing else can be swallowed here.
        options.onJoinRejected?.(parsed.joinRejection, parsed.joinRejectionDetail ?? null);
      }
      return;
    }

    // Stream gate: while off the host sends no scene-delta at all — drop any in-flight straggler rather than
    // parsing/applying it, so a gated viewer schedules NO mirror render work (and never acks a frame).
    if (!watching || !sceneAdmission || !presentationReady || !mirrorCompatible || !client.hostAccess.allowed) {
      return;
    }
    if (presentationEpoch !== null && (raw as { presentationEpoch?: unknown })?.presentationEpoch !== presentationEpoch) return;

    let delta;
    try {
      delta = wirePhase("parse-scene-delta", () => parseSceneDelta(raw));
    } catch {
      // A frame that is not a scene delta (session/error/anything a future host adds) — ignored.
      return;
    }

    if (delta) {
      if (awaitingFullScene && !delta.full) return;
      awaitingFullScene = false;
      client.sceneGeneration = client.hostAccess.generation;
      client.scenePresentationEpoch = presentationEpoch;
      sceneCheckpoint("scene-received");
      wirePhase("apply-scene-delta", () => applySceneDelta(state, delta));
      sceneAblationRuntime.noteSceneDelta(data);
      // The host spent a send credit on this delta; the next rendered frame owes it an ack (see sendSceneAck).
      deltasSinceAck += 1;
      wirePhaseFlushTail("notify", notify);
    }
  });

  socket.addEventListener("close", (event) => {
    const diagnosticClose: {
      kind: "ws-close";
      role: "host" | "seat";
      code?: number;
      clean?: boolean;
    } = {
      kind: "ws-close",
      role: diagnosticSocketRole,
      clean: event.wasClean
    };
    // WebSocket uses 1000..4999 for reportable close codes. Some engines expose 0 when no protocol code exists;
    // omit it rather than making the strict diagnostics endpoint reject an otherwise valid final batch.
    if (event.code >= 1000 && event.code <= 4999) diagnosticClose.code = event.code;
    lifecycleEvent(diagnosticClose);
    reproRecorder.tapWsLifecycle("close", diagnosticSocketRole);
    finishConnection();
  });

  socket.addEventListener("error", () => lifecycleEvent({
    kind: "ws-error",
    role: diagnosticSocketRole,
    category: "transport"
  }));

  socket.addEventListener("error", () => {
    finishConnection();
  });

  function close() {
    closed = true;
    clearHandTargets();
    stopWakeChecks();
    stopPing();
    socket.close();
  }

  return client;
}

// Read an `action-result` as an ABSOLUTE-SCROLL ack, or null when it is not one.
//
// The wire shape is the host's ordinary action reply: the envelope echoes the `semanticActionId` we sent, and the
// spirectl result rides nested under `result.result` with the handler's answer in its `values` bag. Those values
// are a C# `Dictionary<string,string>`, so the offsets arrive as STRINGS and are parsed here — a non-finite or
// missing `offsetY` means "this result says nothing about a position" and the ack is refused rather than coerced,
// because the settle would otherwise glide the surface to zero.
//
// Exported for the unit tests; the client itself only calls it from the message loop.
export function readScrollAck(raw: unknown): MirrorScrollAck | null {
  if (!raw || typeof raw !== "object") {
    return null;
  }
  const envelope = raw as { requestId?: unknown; semanticActionId?: unknown; code?: unknown; result?: unknown };
  if (envelope.semanticActionId !== SET_SCROLL_OFFSET_ACTION_ID) {
    return null;
  }
  if (typeof envelope.requestId !== "string" || envelope.requestId.length === 0) {
    return null; // an ack that cannot be matched to its send is worse than no ack at all
  }
  if (typeof envelope.code === "string" && envelope.code.length > 0) {
    return null; // a refusal, not an answer
  }
  const outer = envelope.result;
  if (!outer || typeof outer !== "object") {
    return null;
  }
  const inner = (outer as { result?: unknown }).result;
  const values = (inner && typeof inner === "object" ? (inner as { values?: unknown }).values : null)
    ?? (outer as { values?: unknown }).values;
  if (!values || typeof values !== "object") {
    return null;
  }
  const bag = values as Record<string, unknown>;
  const offsetY = finiteWireNumber(bag[SCROLL_OFFSET_ARG]);
  if (offsetY === null) {
    return null;
  }
  const surface = bag["surface"];
  return {
    requestId: envelope.requestId,
    offsetY,
    requestedY: finiteWireNumber(bag["requestedY"]),
    surface: typeof surface === "string" ? surface : null
  };
}

// A streaming-seat request's `aspect` is sent only as a finite positive number (JSON has no NaN; it would be `null`).
function finiteAspect(aspect: number | undefined): aspect is number {
  return typeof aspect === "number" && Number.isFinite(aspect) && aspect > 0;
}

// One value out of the result's string bag, or null. Deliberately NOT bare `Number(...)`: `Number("")` and
// `Number(null)` are both 0, a perfectly finite number that names the TOP of the content — so a truncated or
// absent value would read as a real answer and glide the surface all the way home.
function finiteWireNumber(raw: unknown): number | null {
  if (typeof raw === "number") {
    return Number.isFinite(raw) ? raw : null;
  }
  if (typeof raw !== "string" || raw.trim().length === 0) {
    return null;
  }
  const parsed = Number(raw);
  return Number.isFinite(parsed) ? parsed : null;
}

export function buildMirrorWebSocketUrl(
  sourceLocation: Pick<Location, "href" | "protocol"> = window.location,
  watch = true,
  staticBg = false,
  trailDrive = false
): string {
  // Scheme + authority come from the HOST BASE, not the page: under the public-origin bootstrap the page
  // is https while the host is plain http, and a `wss:` derived from the page would have nothing
  // listening for it. In host-served mode `hostWsUrl` falls back to the page href, so this is unchanged.
  const wsUrl = new URL(hostWsUrl("/ws", sourceLocation.href));
  wsUrl.searchParams.set("watch", watch ? "1" : "0");
  wsUrl.searchParams.set("staticBg", staticBg ? "1" : "0");
  wsUrl.searchParams.set("cardFlight", "1");
  wsUrl.searchParams.set("handTween", "1");
  wsUrl.searchParams.set("trailDrive", trailDrive ? "1" : "0");
  const diagnosticVisit = lifecycleVisitNonce();
  if (diagnosticVisit) wsUrl.searchParams.set("diagnosticVisit", diagnosticVisit);
  return wsUrl.toString();
}

// A shared seat route is supplied by the host, but may never replace the host authority. A root-relative
// path keeps the socket on the host even when the page was loaded from a public origin.
function isValidSharedMirrorPath(path: string): boolean {
  return path.startsWith("/") && !path.startsWith("//") && !path.includes("\\") && !path.includes("#");
}

// After assignment, open this seat on the HOST origin. A string target is the shared route on the host port;
// a numeric target is the existing direct route on the seat's own port.
export function buildSeatMirrorWebSocketUrl(
  target: string | number,
  sourceLocation: Pick<Location, "href" | "protocol"> = window.location,
  staticBg = false,
  trailDrive = false,
  // This page's visit id, carried to the SEAT so its own arrival log can answer "did this device ever reach
  // me?" — the observation that turns the host's *network path* verdict from an inference into evidence.
  // Defaults to the document's own id; pass null to send none. Optional on the wire: unlike watch/staticBg,
  // an absent `visit` is not a contract error, so an older client or a hand-built URL connects unchanged.
  visit: string | null = readVisitId()
): string {
  if (typeof target === "string" && !isValidSharedMirrorPath(target)) {
    throw new Error("Invalid shared seat route.");
  }
  const wsUrl = new URL(hostWsUrl(typeof target === "string" ? target : "/ws", sourceLocation.href));
  if (typeof target === "number") {
    if (globalThis.__couchCoopTunnel) throw new Error("Tunnel seats require a shared route.");
    wsUrl.port = String(target);
  }
  wsUrl.searchParams.set("watch", "1");
  wsUrl.searchParams.set("staticBg", staticBg ? "1" : "0");
  wsUrl.searchParams.set("cardFlight", "1");
  wsUrl.searchParams.set("handTween", "1");
  wsUrl.searchParams.set("trailDrive", trailDrive ? "1" : "0");
  if (visit) wsUrl.searchParams.set("visit", visit);
  const pageId = rendererPageId();
  if (pageId) wsUrl.searchParams.set("rendererPage", pageId);
  const diagnosticVisit = lifecycleVisitNonce();
  if (diagnosticVisit) wsUrl.searchParams.set("diagnosticVisit", diagnosticVisit);
  return wsUrl.toString();
}

/** Host-authoritative endpoints for the optional audio engine. */
export function buildAudioRenderWebSocketUrl(pageHref: string = window.location.href): string {
  return hostWsUrl("/audio", pageHref);
}

export function buildAudioHostWebSocketUrl(pageHref: string = window.location.href): string {
  return hostWsUrl("/ws?lane=audio", pageHref);
}

export function buildAudioSeatWebSocketUrl(
  target: string | number,
  pageLocation: Pick<Location, "href" | "protocol"> = window.location
): string {
  const url = new URL(buildSeatMirrorWebSocketUrl(target, pageLocation));
  url.searchParams.set("lane", "audio");
  // Keep the routed seat selector when the host supplied one; the audio relay is admitted by that same route.
  url.searchParams.delete("watch");
  url.searchParams.delete("staticBg");
  url.searchParams.delete("cardFlight");
  url.searchParams.delete("handTween");
  url.searchParams.delete("trailDrive");
  url.searchParams.delete("rendererPage");
  return url.toString();
}

export function audioTakeIndexUrl(): string { return hostUrl("/audio/takes"); }
