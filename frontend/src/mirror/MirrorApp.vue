<script setup lang="ts">
import { pageLatProbe } from "@/mirror/latProbe";
import { computed, defineAsyncComponent, onBeforeUnmount, ref, shallowRef, watch, type Component } from "vue";
import { translate as t } from "@/i18n";

import FullscreenButton from "@/components/FullscreenButton.vue";
import IosInstallButton from "@/components/IosInstallButton.vue";
import PortraitNagOverlay from "@/components/PortraitNagOverlay.vue";
import SettingsGearButton from "@/components/SettingsGearButton.vue";
import { useFullscreen } from "@/composables/useFullscreen";
import { shouldUseFixedChrome, usePortraitViewport } from "@/composables/usePortraitViewport";
import BrowserAdvisory from "@/join/BrowserAdvisory.vue";
import GamepadAdvisory from "@/join/GamepadAdvisory.vue";
import IosInstallOverlay from "@/join/IosInstallOverlay.vue";
import { REPRO_UI_ENABLED } from "@/mirror/buildFlags";
import { reproConsoleSeam, reproRecorder } from "@/mirror/reproRecorder";
import { emitWarmAckTrace, warmAckTraceEnabled } from "@/mirror/warmAckTrace";
import LatencyOverlay from "@/mirror/LatencyOverlay.vue";
import ReproBadge from "@/mirror/ReproBadge.vue";
import SettingsPanel from "@/mirror/SettingsPanel.vue";
import { createAudioEngine, type AudioEngineHandle } from "@/audio/audioEngine";
import { createStreamAudioEngine } from "@/audio/streamAudioEngine";
import MirrorConfirmButton from "@/mirror/MirrorConfirmButton.vue";
import MirrorHandRaiseButton from "@/mirror/MirrorHandRaiseButton.vue";
import MirrorView from "@/mirror/MirrorView.vue";
import {
  currentSeatRendererRequestFor,
  RENDER_STREAM_STAGE_LOAD_TIMEOUT_MS,
  streamSeatAspect,
  parseLanOffer,
  renderStreamAvailability,
  renderStreamContext,
  sessionRenderStreamEndpoint,
  sessionStreamAudioEndpoint,
  stopRenderStream,
  syncRuntimeRenderer
} from "@/mirror/renderStreamAvailability";
import { renderStreamCoreConfig } from "@/mirror/renderStreamCore";
import { streamSeatWidth, useStreamSeatWidth } from "@/mirror/streamSeatWidth";
import { importRenderStreamStage } from "@/mirror/renderStreamStageLoader";
import { rendererComparisonViewRevision } from "@/mirror/rendererComparison";
import StaticBackground from "@/mirror/StaticBackground.vue";
import { designPx } from "@/mirror/stageFit";
import {
  buildSeatMirrorWebSocketUrl,
  buildAudioRenderWebSocketUrl,
  buildAudioSeatWebSocketUrl,
  audioTakeIndexUrl,
  connectMirrorClient,
  emptyMirrorLatency,
  SCROLL_ELEMENT_ID_ARG,
  SCROLL_OFFSET_ARG,
  SET_SCROLL_OFFSET_ACTION_ID,
  type MirrorClient,
  type MirrorClientStatus,
  type MirrorInputMessage,
  type MirrorLatency,
  type MirrorScrollAck
} from "@/mirror/mirrorClient";
import type { MirrorActionMessage } from "@/mirror/mapNodeTap";
import {
  adoptGameTextEffects,
  hasStoredMirrorSetting,
  mirrorSettings,
  seedServerSettingsFromSession,
  serverSettingsPayload,
  staticBgWireValue,
  SERVER_SETTING_KEYS
} from "@/mirror/mirrorSettings";
import { isBrowserTouchDevice } from "@/mirror/touchDevice";
import {
  findAutoRejoinSeat,
  nextReconnectDelayMs,
  reconnectStateAfterDrop,
  reconnectStateAfterReconnect,
  reconnectStateAfterViewRestored,
  rejoinSeatIsBlocked,
  steadyReconnectState,
  RECONNECT_BASE_DELAY_MS,
  type RejoinTarget
} from "@/mirror/reconnectPolicy";
import {
  computeMirrorLoadingState,
  mirrorJoinProgressLine,
  mirrorLoadingLabel,
  mirrorSeatNoticeCopy,
  seatNoticeForRejection
} from "@/mirror/loadingState";
import { createMirrorImagePrefetchGate } from "@/mirror/imagePrefetch";
import {
  admitHostStaticBackground,
  sameStaticBackground,
  staticBackgroundIdentity,
  type HostStaticBackgroundLatch
} from "@/mirror/hostStaticBackground";
import { sceneAblation } from "@/mirror/sceneAblation";
import { createMirrorState } from "@/mirror/sceneTree";
import type {
  BrowserJoinProgress,
  BrowserSeatNotice,
  BrowserSessionEnvelope,
  BrowserStaticBackgroundDescriptor
} from "@/protocol/browserEnvelope";
import MirrorJoinPicker from "@/mirror/MirrorJoinPicker.vue";
import MirrorHostWaiting from "@/mirror/MirrorHostWaiting.vue";
import {
  computeMirrorJoinMode,
  hasNameParam,
  isIosInstallForced,
  isHostOnlyMirrorMode,
  isMultiplayerMirrorMode,
  isNonJoinableMirrorMode,
  joinInfoFromSession,
  mirrorRosterFor,
  readStoredName,
  readUrlNameState,
  rememberJoinedName,
  shouldReloadForUrlNameChange,
  shouldWatchHostStream,
  trimName,
  urlNameStateFor,
  writeUrlNameParam,
  type UrlNameState
} from "@/join/joinModel";

// The ONLY prop, and it exists for testability: a page reload can't be stubbed in jsdom (`location.reload` is
// [LegacyUnforgeable], so neither `vi.spyOn` nor `defineProperty` can touch it), and the back-navigation rule
// below is defined by *when* it reloads. Same seam shape as mirrorClient's `reloadOnServerReload`.
const props = defineProps<{ reloadPage?: () => void }>();
const forceReload = (): void => {
  if (props.reloadPage) {
    props.reloadPage();
    return;
  }
  globalThis.location?.reload();
};

// Maps a server `joinRejection` code to the message the picker shows. The default is the "wrong name" copy the
// product spec calls for (covers a bad `?name=` and a mid-run newcomer picking a non-session player).
//
// Named seat causes are rendered through the seat-notice surface instead — see `onJoinRejected` and
// `seatNoticeForRejection`. Those conditions also reach a redirected viewer on the `seat-notice` channel,
// so both paths use the same translated copy.
const JOIN_REJECTION_MESSAGES: Record<string, "join.notSession" | "join.noFreeInstance" | "join.spawnFailed" | "join.seatUnavailable" | "join.failed" | "join.hostTransportNotStarted"> = {
  "not-a-session-player": "join.notSession",
  "no-free-instance": "join.noFreeInstance",
  "spawn-failed": "join.spawnFailed",
  // The host opened a lobby without ever starting CouchCoop's player transport. Retrying this device cannot
  // create that listener; the host must leave the lobby and try hosting again.
  "host-transport-not-started": "join.hostTransportNotStarted",
  // The picked seat's server-derived seatStatus is not "ready". The picker disables those rows, so this only
  // surfaces when the roster was stale at the moment of the tap.
  "seat-unavailable": "join.seatUnavailable",
  // The host's join handler THREW. Unlike every code above it, this one says nothing about what to do — the
  // reason is a server fault the viewer can't have caused — so the host's own text rides along in
  // `joinRejectionDetail` and is rendered under this line.
  "join-failed": "join.failed"
};
const rejectionMessage = (code: string): string =>
  JOIN_REJECTION_MESSAGES[code] ? t(JOIN_REJECTION_MESSAGES[code]) : code;
// The client-side ceiling on a join: how long "Joining…" may run with the host saying NOTHING at all before we
// give the viewer their form back. Deliberately clear of the host's own spawn deadline — 75s, raised from 60s
// because a low-power host (a Steam Deck) starts a healthy seat past the old one; see
// HeadlessClientManager.DefaultSeatReadyTimeoutSeconds, which is chosen against THIS number. A cold seat that is
// merely slow answers within it and must never be failed here. This only catches a host that never answers,
// which is the one shape neither the rejection channel nor the action-result backstop can see. (An operator who
// raises COUCHCOOP_SEAT_READY_TIMEOUT_SECONDS past 90s on a very slow PC gives that relationship up knowingly:
// the page stops waiting first, and the join fails here instead of being narrated by the host.)
const JOIN_TIMEOUT_MS = 90_000;

// Self-contained mirror app: owns its own `/ws` connection (the standalone mirror client) and renders the
// live tree from the retained delta map. The PRE-JOIN screen (per-seat buttons, a name field where a new
// player may be added, name memory + `?name=` auto-join) is driven by the `session` envelope the mirror
// connection receives — never by the scene.
//
// The client mutates its retained Map in place and bumps `state.revision`; we mirror that into a `revision`
// ref (and `status`/`session`) so Vue recomputes. On a co-op join, the host spawns a headless game instance
// and replies with a shared path or a direct seat port; the app reconnects so the player sees their own view —
// `activeClient` is replaced and `mirrorState` updated.

// Independent warming waits for the first ACTIVE connection's resolved view. Static Neow uses a still and holds
// its packed scenery out of the DOM, so warming its unrelated atlases at the same time only raises
// the initial lifetime peak. The gate is one-shot: leaving that view starts the existing sequence exactly once.
const imagePrefetchGate = sceneAblation.prefetchEnabled ? createMirrorImagePrefetchGate() : null;

// `?latency=1` turns on the ping→pong RTT probe + the on-screen readout (off by default, zero overhead).
const latencyEnabled =
  typeof window !== "undefined" && new URLSearchParams(window.location.search).has("latency");

// ---- REPRO RECORDER (reproRecorder.ts) -------------------------------------------------------------------
//
// The arming point. Everything else about the recorder is already wired at the two places the data flows
// through — the wire taps inside `connectMirrorClient`, the stage listeners inside MirrorView — so this file
// owns only three things: WHEN it runs, WHAT the file's meta says about this session, and the console seam.
//
// PLACED ABOVE THE FIRST `makeClient()` ON PURPOSE. Setup runs top to bottom, so arming further down means the
// first socket is constructed before the recorder exists and its `ctor` line — and, on a fast connect, the
// connect-time keyframe — never reach the file. A bug that only happens on a reload has to have the reload in it.
//
// `?reproBufMb=` resizes the ring for this session only (never persisted): the default 32 MB is ~1–6 minutes of
// combat hindsight, and a phone hunting a rare bug may want more, while a memory-tight device wants less.
const reproParams = typeof window !== "undefined" ? new URLSearchParams(window.location.search) : null;
const reproBufMb = Number(reproParams?.get("reproBufMb"));
if (Number.isFinite(reproBufMb) && reproBufMb > 0) {
  reproRecorder.setBufferCapBytes(reproBufMb * 1024 * 1024);
}

// The badge is UI, so it obeys the build flag — EXCEPT on the explicit URL path. An excluded build that a
// support session armed with `?repro=on` still has to give the player a SAVE button, or the recording it is
// making can never leave the device. Same tri-state reading as the setting's own layering (present and not
// "off" ⇒ armed), so the two can't disagree about what the URL said.
const reproArmedByUrl = reproParams !== null && reproParams.has("repro") && reproParams.get("repro") !== "off";
// The new renderer forces the recorder off (it records the node-geometry wire and input, neither of which exists
// there), so the badge and the arming below read the EFFECTIVE value, not the saved one.
const reproRecorderOn = () => mirrorSettings.reproRecorder && mirrorSettings.runtimeRenderer !== "stream";
const showReproBadge = computed(() => reproRecorderOn() && (REPRO_UI_ENABLED || reproArmedByUrl));

// This is the URL of the module the browser actually executed, not a Git revision inferred by the person
// reading the recording. It catches the useful distinction when a device had an old emitted chunk or a dev server
// from another worktree: a repro tells us which bundle supplied the client behaviour before we replay it.
const moduleBundle = import.meta.url;

// The app-side half of the file's meta. The recorder itself records nothing about the mirror (it has no mirror
// imports by design), so the facts an offline tool needs to interpret a recording — which settings were in
// force, and what geometry the recorded client coordinates were taken against — are supplied from here, read
// fresh at save time.
reproRecorder.setMetaSupplier(() => {
  const stage = typeof document !== "undefined" ? document.querySelector<HTMLElement>(".mirror-stage") : null;
  const rect = stage?.getBoundingClientRect() ?? null;
  return {
    moduleBundle,
    // A plain copy of the reactive store: every field is a primitive, so this is the whole panel state.
    settings: { ...mirrorSettings },
    // The stage's DESIGN width (1920, or the widened value under widescreen stretch) and its on-screen box.
    // Together these are the transform a recorded clientX/clientY was taken through — without them a replay on
    // a differently-shaped window cannot know whether it is reproducing the bug or a different geometry.
    // `designPx` because on the `?stageFit=display` arm the stage's inline width IS its on-screen width (stageFit.ts),
    // and a recording whose `designWidth` equalled `stageRect.w` would tell an offline replay the transform was the
    // identity — the one thing this pair exists to record. Identity on the default arm.
    designWidth: stage ? designPx(Number.parseFloat(stage.style.width)) || null : null,
    stageRect: rect ? { x: rect.x, y: rect.y, w: rect.width, h: rect.height } : null
  };
});

// Arm/disarm from the setting, `immediate` so a saved (or `?repro=on`) choice is recording before the first
// frame rather than after the first change. The setting is the ONLY arming path: the URL param and the build
// flag both act by deciding what that setting is (see mirrorSettings' layering).
watch(
  reproRecorderOn,
  (on) => (on ? reproRecorder.start() : reproRecorder.stop()),
  { immediate: true }
);

// Console/harness seam, same function-per-call idiom as `__mirrorSendInput` and `__mirrorShaderStats`: a desktop
// session can drive the whole recorder from devtools without the badge, the offline replayer reads `stats()` to
// confirm a page really is (or is NOT) recording, and a headless harness takes the file with `serialize()`.
if (typeof window !== "undefined") {
  (window as unknown as { __mirrorRepro?: unknown }).__mirrorRepro = reproConsoleSeam();
}

const status = ref<MirrorClientStatus>("connecting");
const revision = ref(-1);
const latency = ref<MirrorLatency>(emptyMirrorLatency());
const mirrorState = shallowRef(createMirrorState()); // replaced with activeClient.state immediately below
// The latest `session` from the HOST connection — feeds the shared join screen (roster + screen kind).
const joinSession = shallowRef<BrowserSessionEnvelope | null>(null);
// The latest `session` from the HOST socket specifically, whichever socket is active. Differs from `joinSession`
// only after a seat redirect, when `joinSession` is the SEAT's session and this is still the host's: the host
// keeps sending it to the gated socket we hold open, and it is the one source of the static background a seat
// viewer shows (see `seatViewBackground`).
const hostSession = shallowRef<BrowserSessionEnvelope | null>(null);
// True only after the host assigns us a headless game instance and we've reconnected to it.
// Prevents the host's scene stream from showing before the player has joined.
const joined = ref(false);
const audioUnavailable = ref(false);
const audioRoute = ref<string | number | null>(null);
let audioEngine: AudioEngineHandle | null = null;
let audioEngineIdentity: string | null = null;
let audioGestureListener: (() => void) | null = null;
let audioUnlockingEngine: AudioEngineHandle | null = null;
let audioVisibilityGeneration = 0;
// Direct-view (watch the HOST's own stream in place, no redirect): set by the server's `directView` directive
// for a singleplayer run or a host/watch-only selection. Kept SEPARATE from `joined` because the two differ
// everywhere else (no redirect, no `?name=` stamp, a SHARED host socket) — the server-settings channel is the one
// thing they share, and here it addresses the host's OWN game, which the panel says out loud (`directView` is
// passed to SettingsPanel for exactly that).
const directView = ref(false);

// Room stills use the host descriptor; char-select uses the seat's pick. Admission follows the scene the seat has
// mounted (see @/mirror/hostStaticBackground for the rule, the latch and the two ways the sockets can disagree).
// Maintained by a SYNC watcher rather than a computed so the latch sees every host and seat envelope in order,
// including those that land while nothing is reading the result (no scene on screen yet). Null while not joined:
// a direct-view / host-watch / picker viewer is already on the host socket, and its own session is the host's.
let hostBackgroundLatch: HostStaticBackgroundLatch | null = null;
const seatViewBackground = shallowRef<BrowserStaticBackgroundDescriptor | null>(null);
watch(
  [joined, () => joinSession.value?.staticBackground ?? null, () => hostSession.value?.staticBackground ?? null],
  ([isJoined, seat, host]) => {
    const next = isJoined
      ? admitHostStaticBackground(seat, host, hostBackgroundLatch)
      : { descriptor: null, latch: null };
    hostBackgroundLatch = next.latch;
    if (!sameStaticBackground(next.descriptor, seatViewBackground.value)) {
      seatViewBackground.value = next.descriptor;
    }
  },
  { flush: "sync", immediate: true }
);
// What StaticBackground is given: the admitted descriptor for a seat view, the serving session's own
// otherwise (the serving socket IS the host there).
const stageBackground = computed<BrowserStaticBackgroundDescriptor | null>(() =>
  joined.value ? seatViewBackground.value : joinSession.value?.staticBackground ?? null
);

// Resolve the one-shot image-prefetch gate against the view the ACTIVE connection is showing, from the same
// descriptor the stage shows. Only a live session resolves a view: a disconnected or session-less active socket
// (a seat that has opened but not yet spoken) leaves the gate held. A seat view whose scene the host has not
// described yet is not resolved either — its picture is still coming, and resolving on "no picture" would start
// the atlas walk under a Neow still that is about to appear.
function resolveInitialView(enabled: boolean = staticBgWireValue(mirrorSettings)): void {
  if (!imagePrefetchGate || unmounted) return;
  const session = activeClient.status === "connected" ? activeClient.session : null;
  if (!session) return;
  if (!joined.value) {
    imagePrefetchGate.resolve(session.staticBackground, enabled);
    return;
  }
  const view = seatViewBackground.value;
  if (view === null && enabled && session.staticBackground) return; // pending on the host
  imagePrefetchGate.resolve(view, enabled);
}
// Rejection message shown on the picker when a join name isn't servable (wrong `?name=`, mid-run newcomer, …).
const joinMessage = ref<string | null>(null);
// The host's own fault text under that message — only ever set for a server-side failure ("join-failed" or the
// action-result backstop). Cleared in lockstep with `joinMessage` everywhere.
const joinDetail = ref<string | null>(null);
// The host's latest word on the join IN FLIGHT (`join-progress`): which step, and how long it has been going.
// Rendered as a second line under "Joining…", because that word alone cannot change for the 20-60s a cold seat
// spawn really takes — which is why a healthy join and a dead one looked identical. Reset on every fresh attempt
// and cleared by every resolution, in exact lockstep with `pendingName` / `joinMessage` / `joinDetail`.
const joinProgress = ref<BrowserJoinProgress | null>(null);
// The host's named verdict about the seat we were GIVEN (`seat-notice`) — a port another program on the host owns,
// a port the host computer blocks locally, or a path from this device to the seat that is blocked.
//
// Deliberately NOT cleared by the redirect, unlike everything above it. The failure this exists for is a join that
// SUCCEEDED: the host's own loopback probe of the seat answers, so it hands us a port and we are redirected to a
// socket this device cannot open — and the screen then says "Loading…" for ever. It lives exactly as long as the
// HOST socket that delivered it, which is the invariant that keeps it from going stale: that socket's session is
// what the host debounces against, so when it goes both sides forget together and the next one is told afresh.
const seatNotice = ref<BrowserSeatNotice | null>(null);

// Intent is chosen before admission; joined/directView describe server-confirmed ownership.
type ViewIntent = "unassigned" | "host" | "player";
let expectedUrlName: UrlNameState = readUrlNameState();
const urlSeatName = ref(expectedUrlName.name);
const viewIntent = ref<ViewIntent>(expectedUrlName.name !== null ? "player" : hasNameParam() ? "host" : "unassigned");
const prefillName = ref(expectedUrlName.name ?? readStoredName(globalThis.sessionStorage) ?? "");
const pendingName = ref<string | null>(null);
const urlSeatIntent = computed(() => viewIntent.value === "player");
let autoJoinSent = false;
let hostViewRequested = false;
let hostOnlyViewRequested = false;
let grantedSelection: UrlNameState | null = null;

function rememberUrlName(value: string | null): void {
  expectedUrlName = urlNameStateFor(value);
  urlSeatName.value = expectedUrlName.name;
  viewIntent.value = value === null ? "unassigned" : value === "" ? "host" : "player";
}

// Stamp `?name=` and remember what we stamped. `push` (the join / host-view stamps) makes the change a real
// navigation the Back button can reverse; `replace` is only for silently dropping a marker nobody navigated to.
function setUrlNameParam(value: string | null, mode: "push" | "replace"): void {
  writeUrlNameParam(value, mode);
  rememberUrlName(value);
}

// BACK / FORWARD. The URL moved under us; if it no longer describes the join state we hold, reload. A reload is
// the only reset that is guaranteed consistent with every module's lazy `window.location` read (several parse
// the search string once, on first access) — and the page it lands on re-runs the whole join dance from the new
// URL: the picker (no param), an auto-join (`?name=Ann`) or an auto host-view (`?name=`). Hot-unwinding a joined
// socket instead would leave the headless instance, the stream gate and the settings channel to be undone by
// hand, which is exactly the sort of half-reset this app has been bitten by before.
function handlePopState(): void {
  if (!shouldReloadForUrlNameChange(expectedUrlName, readUrlNameState())) {
    return; // same effective state (a hash change or repeat event) — never reload on a no-op
  }
  forceReload();
}
if (typeof window !== "undefined") {
  window.addEventListener("popstate", handlePopState);
}
// The panel's Refresh-rate label seeds from a hardcoded default (24); the host reports its REAL baseline on the
// `session` envelope. Seed the store from it ONCE (first session carrying it) so the label is truthful AND the
// on-connect settings push echoes the host's own value (idempotent → connecting never throttles the host).
//
// …UNLESS this viewer has a SAVED refresh rate. Then the envelope seed is skipped and the store keeps the saved
// value, which the one-shot push then carries TO the host — the same seed-then-push order as the freezes, with the
// authority the other way round. That is the whole point of persisting a server-tied field: a phone that chose 12
// fps last night must not be silently put back on the host's baseline every time it reconnects. (`freeze*` stays
// host-truth and is never persisted; see mirrorSettings.)
let refreshRateSeeded = false;

// All clients ever created — closed together on unmount. We keep the HOST connection open
// after redirect (don't close it immediately) so the host doesn't call Release() and kill the
// headless process before the browser has time to establish the new WS connection.
const allClients: MirrorClient[] = [];

// DROP → RECONNECT → REJOIN (parity with the native ConnectionCoordinator; rules in @/mirror/reconnectPolicy).
// A viewer's game view is served by a disposable HEADLESS instance: it EXITS when its connection to the host game
// is permanently gone (host process died, or the run dropped it), which used to leave the browser frozen on its
// last frame forever. Now any drop of the ACTIVE connection falls back to the ORIGINAL host address (the page's
// own origin), reconnects with exponential backoff, and re-runs the join dance — so the seat comes back on its
// own once the host reloads the saved run.
// The seat to reclaim, remembered across the drop (null = nothing to auto-rejoin: never joined, or a rejoin was
// refused). `lastJoinAttempt` holds the in-flight one until the host confirms it with a redirect.
let rejoinTarget: RejoinTarget | null = null;
let lastJoinAttempt: RejoinTarget | null = null;
let reconnectDelayMs = RECONNECT_BASE_DELAY_MS;
let reconnectTimer: ReturnType<typeof setTimeout> | null = null;
let unmounted = false;
const retiredClients = new WeakSet<MirrorClient>();
// ---- HOLDING A SEAT THE DEVICE CANNOT REACH (yet) ---------------------------------------------------------------
//
// The route the host last redirected us to, or null when this device holds no seat. It makes a seat socket
// RETRYABLE without restarting the join — and the reason it has to exist is the worst thing this app has been
// measured doing.
//
// THE LOOP, seen live on a phone whose path to its seat port was blocked (a device-scoped firewall
// rule; guest/AP isolation and a client-isolating router do the same): the join COMPLETES, the browser is
// redirected, and the seat socket never opens. That drop used to run the full `handleActiveClientDrop` teardown,
// whose `reconnectToHost` closes EVERY client — the host socket included. Closing that socket is precisely what
// makes the server `Release()` and kill the seat process, so the auto-rejoin then paid for a fresh 20-60 s cold
// spawn, which was redirected to a port the device still could not reach, and so on: **32 full game-process
// launches from one phone**, every ~43 s, with no end. It also cleared `seatNotice` each time and the respawned
// seat got a fresh speaker, which is why the phone's own diagnosis first appeared at 63.8 s and then flickered
// (~13 s visible per ~43 s period) instead of standing still at ~20 s.
//
// A socket that NEVER OPENED is the one shape that says nothing about the seat: the seat is alive, the host is
// still talking to us, and only this device's path to it is in doubt. So that case holds instead — the host socket
// stays open (it is also the ONLY channel the verdict arrives on; see `onSeatNotice`), the seat URL is retried on
// the same backoff ladder, and the notice is left standing. Every other drop — a seat socket that opened and later
// died, a headless announcing its exit, the host socket itself — is unchanged and still tears down.
let seatViewTarget: string | number | null = null;
// Which clients ever reached `connected`. Read off `mirrorClient.status` at the moment it says so, because by the
// time a `disconnected` notification arrives the status has already been overwritten and "never opened" and "opened
// then dropped" are indistinguishable — which is exactly the distinction the hold above rests on.
const everConnected = new WeakSet<MirrorClient>();
// Armed while a join is in flight (see the `pendingName` watcher); the last line of defence against a
// never-ending "Joining…".
let joinTimeoutTimer: ReturnType<typeof setTimeout> | null = null;
// The drop PHASE + attempt counter (reconnectPolicy owns the rules; this is the reactive cell they live in, so
// the screen can tell a 1s blip — "Reconnecting…", spinner, no copy — from a host that is genuinely gone or a
// seat the host refuses. Deliberately reactive,
// unlike the ladder state above it: the previous version kept everything here non-reactive and therefore had no
// way to say anything but "set the scary message immediately, forever" (that message is gone now — see
// joinNotice — but the phase it was derived from is real and still drives the "Reconnecting…" spinner).
const reconnectState = ref(steadyReconnectState());

// Forward-declared so callbacks can check whether they belong to the current client.
let activeClient: MirrorClient;
// The socket the HOST itself speaks to us on — the one opened against the page's own origin. It is `activeClient`
// until a headless redirect, after which the active client is the SEAT's socket and this one stays open (stream
// gated off) purely so the host does not Release() and kill that seat. That makes it the only channel left when
// the seat cannot be reached, which is exactly when the host has something to say (see `onSeatNotice`).
let hostClient: MirrorClient;
// The host socket remains the status authority after its game-view redirect.
const presentationTarget = shallowRef<{ source: MirrorClient; view: MirrorClient; attemptId: string } | null>(null);
function bindPresentation(source: MirrorClient, view: MirrorClient): void {
  const attemptId = source.session?.connectionAttemptId;
  presentationTarget.value = attemptId ? { source, view, attemptId } : null;
}
function onFirstSceneFramePresented(attemptId: string): void {
  const target = presentationTarget.value;
  if (target?.attemptId === attemptId && target.view === activeClient && activeClient.status === "connected") {
    target.source.sendClientFramePresented(attemptId);
    startClientVitals();
  }
}
function onStreamFrameReset(): void {
  if (!showStream.value) return;
  renderStreamContext.firstFrame = false;
  holdMirrorForStream.value = hasScene();
}
// The new renderer's first drawn frame completes the join exactly as MirrorView's does: "the browser displays the
// game" (the host's LoadingView step waits for it), credited to the attempt this view was bound for.
function onStreamFirstFrame(): void {
  if (!showStream.value) return;
  renderStreamContext.firstFrame = true;
  holdMirrorForStream.value = false;
  const target = presentationTarget.value;
  if (target) onFirstSceneFramePresented(target.attemptId);
}
function onSceneRenderError(attemptId: string, error: unknown): void {
  const target = presentationTarget.value;
  if (target?.attemptId === attemptId && target.view === activeClient) {
    target.source.sendClientViewError(attemptId, error);
  }
}

// THE CLIENT-VITALS CENSUS (see @/mirror/clientVitals). Driven from here rather than from inside the client
// because it reads the DOM, the window and the settings store — none of which the transport should know about.
//
// It starts at the FIRST PRESENTED FRAME and not at connect, and that is the whole design: the census is about
// what the page is HOLDING, and before a frame has been drawn it is holding nothing worth reporting. It is also
// the moment the reported iPhone crash lives inside — first frame at 2169ms, dead at 2788ms — so a 2s cadence
// starting here lands at least one census inside the window that kills the tab.
//
// Sent on the SOURCE client (the host socket) exactly as the frame-presented and view-error receipts are: after a
// headless redirect the seat socket is the one that dies, and a census that rode it would die with it.
const VITALS_CADENCE_MS = 2_000;
let vitalsTimer: ReturnType<typeof setInterval> | null = null;
function pushClientVitals(): void {
  const target = presentationTarget.value;
  if (target && target.view === activeClient && activeClient.status === "connected") {
    target.source.sendClientVitals(target.attemptId);
  }
}
function startClientVitals(): void {
  pushClientVitals();
  if (vitalsTimer === null && typeof setInterval === "function") {
    vitalsTimer = setInterval(pushClientVitals, VITALS_CADENCE_MS);
  }
}
function stopClientVitals(): void {
  if (vitalsTimer !== null) {
    clearInterval(vitalsTimer);
    vitalsTimer = null;
  }
}

// The latency probe runs only while something is actually SHOWING the numbers: the settings panel is open (start on
// open, stop on close), the viewer turned on the floating overlay (which stays up with the panel closed — native
// parity with UiRoot's SettingsPanelOpen || OverlayEnabled), or the legacy `?latency=1` harness path, which keeps it
// on for the whole session. 250ms cadence; 0 = off.
const PROBE_INTERVAL_MS = 250;
const desiredPingIntervalMs = () =>
  mirrorSettings.panelOpen || mirrorSettings.latencyOverlay || latencyEnabled ? PROBE_INTERVAL_MS : 0;

// The joined (headless) connections that have already received the initial settings push (once each, on connect).
const settingsPushed = new WeakSet<MirrorClient>();
// The connections whose reported "Host performance" truth has already been adopted (once each, on their first
// `session`). Per CONNECTION, because the host socket and a redirected headless socket are different games with
// different answers — see seedServerSettingsFromSession.
const hostPerfSeeded = new WeakSet<MirrorClient>();
const streamStillsDefault = isBrowserTouchDevice() ? true : undefined;
const streamStillsSeeded = new WeakSet<MirrorClient>();
const streamStillsRequests = new WeakMap<MirrorClient, { value: boolean; refreshId?: string }>();
let streamStillsSequence = 0;

function adoptStreamStills(c: MirrorClient): void {
  const session = c.session;
  if (!session) return;
  const request = streamStillsRequests.get(c);
  if (request?.refreshId !== undefined) {
    // Only the reply ordered after the latest write can settle a pending edit.
    if (session.requestId !== request.refreshId) return;
    delete request.refreshId;
  } else if (streamStillsSeeded.has(c) || session.requestId?.startsWith("stream-stills:")) {
    // A roster update may have sampled stills before our write and arrived after its reply.
    return;
  }
  if (typeof session.streamFreezeSpines === "boolean") {
    mirrorSettings.streamFreezeSpines = session.streamFreezeSpines;
    streamStillsSeeded.add(c);
  }
}

// ORDER CONTRACT for the server-side settings, in one place because getting it wrong is invisible until a host
// silently un-freezes:
//   1. SEED — the first `session` a connection delivers reports what THAT instance actually has frozen; adopt it
//      into the store (once per connection). This is what makes the checkboxes truthful the moment a viewer joins,
//      including a direct-view/host-watch viewer, whose game has nothing frozen at all.
//   2. PUSH — the one-shot push, when the connection becomes this viewer's settings channel (joined, or direct
//      view), then echoes the SEEDED values back. Same values in, same values out: a no-op on the instance instead
//      of the stale client defaults it used to stomp them with.
//   3. CHANGE — from there the store is the authority: the SERVER_SETTING_KEYS watch forwards viewer edits.
// Step 1 must precede step 2 on every path, which it does structurally: both call sites below seed first, and the
// session parse in mirrorClient sets `client.session` before it notifies (so `c.session` is the envelope that
// triggered this callback, never the previous one).
// The GAME's Text Effects preference, adopted on EVERY session envelope rather than once per connection. It is
// not a lever this viewer owns (no panel control, never persisted), so there is no edit for a re-read to stomp —
// and re-reading is the whole point: the host re-sends a session envelope on a screen change, which is how a
// player toggling the setting mid-run reaches the phones watching them. Called from both `seedHostPerf` sites,
// deliberately OUTSIDE its once-per-connection guard.
function adoptTextEffects(c: MirrorClient): void {
  adoptGameTextEffects(mirrorSettings, c.session);
}

function seedHostPerf(c: MirrorClient): void {
  adoptTextEffects(c);
  mirrorSettings.streamDecorFrozen = c.session?.streamDecorFrozen === true;
  mirrorSettings.streamIntentsFrozen = c.session?.streamIntentsFrozen === true;
  adoptStreamStills(c);
  if (hostPerfSeeded.has(c)) return;
  // Capture reports effective suspension, not the viewer's preference.
  const renderer = c.session?.rendererState;
  if (renderer?.restoreComplete === false || ["arming", "disarming", "armed"].includes(renderer?.state ?? "")) return;
  // Only a reported state counts as seeded; an unavailable measurement leaves the local defaults in place and stays
  // eligible, so a later reported state still wins.
  if (seedServerSettingsFromSession(mirrorSettings, c.session)) {
    hostPerfSeeded.add(c);
  }
}

// The last server-settings payload each connection was actually sent, so an unchanged one is never re-sent. This is
// what keeps the seed from producing a second message: seeding mutates the store, which wakes the change watch
// below, whose payload is by construction identical to the one-shot push that just went out. (Also idempotent for
// any other repeat — the host applies each field verbatim, so a duplicate is only wire noise, but a duplicate
// arriving while the game is mid-freeze-walk is noise worth not making.)
const lastSettingsSent = new WeakMap<MirrorClient, string>();
function pushServerSettings(c: MirrorClient): boolean {
  if (c.status !== "connected" || !c.session) return false;
  // A direct-view grant requests watching before it authorizes host mutations. Do not consume the
  // initial push (or its deduplication entry) until the watch acknowledgement permits it.
  if (c === hostClient && (!c.watching || !c.hostAccess.allowed)) return false;
  const payload = serverSettingsPayload(mirrorSettings, stageBackground.value?.url,
    streamStaticBgSourceFor.value);
  // Omit the new vote on the faithful path; retract it explicitly after this socket opted in.
  if (!payload.streamStaticParticles && streamStaticParticlesDeclared.has(c)) payload.streamStaticParticles = false;
  const encoded = JSON.stringify(payload);
  const stillsPreference = mirrorSettings.streamStillsPreference;
  const stills = stillsPreference ?? streamStillsDefault;
  const requestStills = mirrorSettings.runtimeRenderer === "stream" && stills !== undefined &&
    streamStillsRequests.get(c)?.value !== stills;
  if (!requestStills && lastSettingsSent.get(c) === encoded) return true;
  lastSettingsSent.set(c, encoded);
  staticBgDeclared.set(c, payload.staticBg ?? false);
  streamStaticBgDeclared.set(c, payload.streamStaticBg ?? false);
  if (payload.streamStaticParticles) streamStaticParticlesDeclared.add(c);
  if (requestStills) {
    const refreshId = `stream-stills:${++streamStillsSequence}`;
    streamStillsRequests.set(c, { value: stills, refreshId });
    c.sendSettings({
      ...payload,
      streamFreezeSpines: stills,
      streamFreezeSpinesDefault: stillsPreference === undefined ? true : undefined
    });
    c.requestSession(refreshId);
  } else c.sendSettings(payload);
  return true;
}

function onStreamStillsChange(): void {
  if (!joined.value && !directView.value) return;
  // An edit may repeat the device default. Keep it eligible for a push even if access is temporarily blocked.
  streamStillsRequests.delete(activeClient);
  if (!pushServerSettings(activeClient)) settingsPushed.delete(activeClient);
}

// The `staticBg` value each connection was last told — its connect URL's, then any `settings` message since.
const staticBgDeclared = new WeakMap<MirrorClient, boolean>();
const streamStaticBgDeclared = new WeakMap<MirrorClient, boolean>();
const streamStaticParticlesDeclared = new WeakSet<MirrorClient>();

// KEEP THE HOST SOCKET'S `staticBg` CURRENT FOR A SEAT VIEWER. The gated host socket is what tells the host this
// device shows the host's stills (it warms them on publish for such a viewer), and after a redirect the store
// watch below only reaches the SEAT socket. So a flip — or one made on the picker before the redirect — is sent
// to the host socket too, as a background-preferences-only message.
//
// NEVER `pushServerSettings(hostClient)` here. The host's `settings` handler applies the refresh-rate and freeze
// levers to the process that RECEIVES the message; for the host socket that is the host's own game, which a seat
// viewer's panel must never throttle or freeze. Absent fields are no-ops there, so these fields touch only
// this connection's own background flags.
function syncHostStaticBg(): void {
  if (!joined.value || hostClient === activeClient || hostClient.status !== "connected") return;
  const staticBg = staticBgWireValue(mirrorSettings);
  const streamStaticBg = mirrorSettings.runtimeRenderer === "stream" && mirrorSettings.streamStaticBg && mirrorSettings.streamStaticBgMode === "host";
  const previousStreamStaticBg = streamStaticBgDeclared.get(hostClient) ?? false;
  if (staticBgDeclared.get(hostClient) === staticBg && previousStreamStaticBg === streamStaticBg) return;
  staticBgDeclared.set(hostClient, staticBg);
  streamStaticBgDeclared.set(hostClient, streamStaticBg);
  hostClient.sendSettings({ staticBg, ...(streamStaticBg || previousStreamStaticBg ? { streamStaticBg } : {}) });
}

function makeClient(url?: string, watchStream = false): MirrorClient {
  if (!sceneAblation.streamsScene) watchStream = false;
  // Seat redirects carry an explicit watched URL; a gate (the app-shell ablation, or the new renderer, which shows
  // no node-geometry scene) must cover the first handshake too, or the seat ships a connect keyframe nobody draws.
  if (url && !watchStream) {
    const gated = new URL(url);
    gated.searchParams.set("watch", "0");
    url = gated.toString();
  }
  const c = connectMirrorClient({
    url,
    // Stream gate. The HOST connection opens GATED: we do not yet know which screen the host is on, and the
    // host ships a full keyframe on connect — so the only way to avoid pulling (and rendering) a multiplayer
    // host's game behind the picker is to start with the stream off. The first `session` arrives immediately and
    // `applyWatchGate` turns it on within one round trip when the host isn't on a multiplayer screen. The
    // redirected (own headless) connection opens UNGATED — it is ours to watch by definition.
    watch: watchStream,
    // Stage-B walk skip: declare the static-background setting on the connect URL, so the host counts this
    // connection correctly from the first byte. Panel flips ride the `settings` push below. Image failures do not
    // change the value. Ignored
    // when an explicit `url` was passed — the headless redirect builds its own query with the same value.
    staticBg: staticBgWireValue(mirrorSettings),
    // Trail drive: declare this build's trail-root capability on the connect URL from the first byte.
    // Same "ignored when an explicit `url` was passed" caveat as staticBg — the redirect builds its own query.
    trailDrive: mirrorSettings.trailDriveCapable,
    pingIntervalMs: desiredPingIntervalMs(),
    onChange() {
      if (unmounted || retiredClients.has(c)) return;
      // ABOVE the staleness guard on purpose: "did this socket ever open?" is a fact about the CLIENT, not about
      // whether it happens to be the active one when it is asked. See `everConnected`.
      if (c.status === "connected") everConnected.add(c);
      // Also above it: after a seat redirect the host socket is no longer active, and its sessions are exactly
      // what a seat viewer's static background comes from. A host session that lets a pending seat view resolve
      // its picture also resolves the prefetch gate (a no-op until the seat socket has a session of its own).
      if (c === hostClient) {
        // This socket still owns the seat and carries its roster/notices after the view redirect. Recover it
        // even when the separate view socket survives a phone wake, before its server-side grace expires.
        if (c.status === "disconnected" && activeClient !== c) {
          status.value = "disconnected";
          // A pending view-only retry belongs to this host. Replace that hold with recovery of the owning pair.
          if (seatViewTarget !== null && reconnectTimer !== null) {
            clearTimeout(reconnectTimer);
            reconnectTimer = null;
          }
          handleActiveClientDrop();
          // Retire its surviving view too: further frames from that old pair must not overwrite recovery state.
          presentationTarget.value = null;
          retiredClients.add(activeClient);
          activeClient.close();
          return;
        }
        hostSession.value = c.session;
        if (activeClient !== c) resolveInitialView();
      }
      if (activeClient !== c) return; // stale callback from a superseded client
      status.value = c.status;
      revision.value = c.state.revision;
      // DATA-ONLY attribution keeps the real retained-state and flow-control path but deliberately mounts no
      // renderer. Return the credit on application itself; do not emit frame-presented lifecycle telemetry for a
      // frame that never existed.
      if (sceneAblation.active && sceneAblation.effective.mode === "data-only") {
        sceneAblation.consumeDataOnlyState(c.state);
        c.sendSceneAck();
      }
      joinSession.value = c.session;
      if (hostOnlyViewRequested && isMultiplayerMirrorMode(c.session?.screen?.mirrorMode ?? null)) {
        // A solo watch grants no multiplayer seat. Resume the URL's original selection without navigating.
        hostOnlyViewRequested = false;
        hostViewRequested = false;
        directView.value = false;
        presentationTarget.value = null;
        viewIntent.value = expectedUrlName.kind === "seat" ? "player"
          : expectedUrlName.kind === "host" ? "host" : "unassigned";
      }
      // Only a live session from the active client resolves a view. The active-client guard above excludes stale
      // redirect callbacks; the connected/session checks (inside) keep disconnect and unmount from releasing a
      // pending Neow gate.
      resolveInitialView();
      // A healthy connection resets the backoff ladder; a dead one starts the fallback (which replaces
      // `activeClient`, so nothing below this line applies to a connection that just went away).
      if (c.status === "connected") {
        reconnectDelayMs = RECONNECT_BASE_DELAY_MS;
        // A HELD seat socket that finally opened is the view coming back, so the "Reconnecting…" the hold put on
        // screen comes down — the same restoration the redirect and direct-view grants perform. Only reachable
        // from a hold: after a redirect the phase is already steady, and a device with no seat has no seat socket.
        if (c !== hostClient && joined.value && reconnectState.value.phase !== "steady") {
          reconnectState.value = reconnectStateAfterViewRestored();
        }
      } else if (c.status === "disconnected") {
        // A VIEW SOCKET THAT NEVER OPENED IS NOT A LOST TRANSPORT, and must not tell the host it was one.
        //
        // `sendClientViewError(..., "browser-transport-lost")` is not a hint: the host's registry takes the
        // browser at its word and FAILS the row with "The browser disconnected from its game view — reload the
        // browser and select the same player to reconnect" (ConnectionRegistry.ClientViewError). For a device
        // that could never open the seat socket at all that is the wrong fix, told to the wrong person, and it
        // is the exact sentence this round exists to stop the host being shown.
        //
        // WHY SILENCE IS BETTER THAN A DIFFERENT MESSAGE HERE. The host is not blind: it has the seat's own
        // arrival evidence and the four-cause verdict that rides on it, which can tell a blocked path from a
        // port another program owns from a seat that is merely still starting — none of which this browser can
        // distinguish. A "transport lost" claim would be a false witness that OUTRANKS that better evidence
        // (it fails the row, where the verdict only warns). So the browser reports the one thing it genuinely
        // observed — nothing — and the host's own verdict is left to speak about the seat.
        //
        // Gated on the plain fact rather than on the hold's preconditions below: a never-opened view socket is
        // no more a witness to transport loss when the host socket happens to have died too. A socket that
        // OPENED and then died is unchanged — that is a real transport loss, and the case the string was
        // written for.
        const target = presentationTarget.value;
        if (target?.view === c && target.source !== c && everConnected.has(c)) {
          target.source.sendClientViewError(target.attemptId, "The game-view WebSocket closed. The browser did not report a more specific cause.", "browser-transport-lost");
        }
        // A seat socket that NEVER OPENED, with the host still talking to us: hold the seat instead of tearing
        // the join down (see `seatViewTarget` for the loop this stops). Everything else falls through unchanged —
        // including a seat socket that opened and later dropped, which really is a view that was lost, and a drop
        // that finds the host socket gone too, where there is nothing left to hold onto.
        if (seatViewTarget !== null && c !== hostClient && !everConnected.has(c)
          && hostClient.status === "connected") {
          holdSeatView(seatViewTarget);
          return;
        }
        handleActiveClientDrop();
        return;
      }
      // Seed the panel's Refresh-rate from the host's REAL baseline (once) BEFORE the settings push below, so the
      // label is truthful and the push echoes the host's own value (idempotent — a fresh watch never throttles the
      // host to the old hardcoded 24). Clamp to the slider's 4..60; a 0/unlimited or out-of-range host maps to 60.
      if (!refreshRateSeeded && typeof c.session?.refreshRate === "number") {
        refreshRateSeeded = true;
        // A saved preference outranks the host's baseline (see the note on `refreshRateSeeded`); the question is
        // marked answered either way so a later envelope can't re-open it mid-session.
        if (!hasStoredMirrorSetting("refreshRate")) {
          const r = c.session.refreshRate;
          mirrorSettings.refreshRate = r >= 4 && r <= 60 ? r : 60;
        }
      }
      // Step 1 of the order contract above: adopt THIS connection's reported freeze state before anything is
      // pushed back to it. The host connection seeds the host's own game (a windowed host: nothing frozen); after a
      // redirect the headless connection re-seeds from the seat's own instance (its env defaults).
      seedHostPerf(c);
      // Push current SERVER settings to the observed connection ONCE, the first time it's connected AND has told us
      // what it is running. This is the joined (headless) socket, OR — for a direct-view / host-watch viewer — the
      // shared HOST socket (they have no own headless instance, so the only observable settings channel IS the
      // host). Subsequent changes go through the store watch. See the shared-host caveat below.
      // WAITING FOR `c.session` is load-bearing, not defensive: a redirected connection is already `joined`, so
      // without it the push fired on OPEN — before the instance's own state had arrived — and shipped the previous
      // connection's values. That briefly un-froze every freshly spawned headless seat (the host socket's
      // "nothing frozen" landing on an instance that freezes by default) until the seeded re-push corrected it.
      if ((joined.value || directView.value) && c.status === "connected" && c.session && !settingsPushed.has(c)) {
        if (pushServerSettings(c)) settingsPushed.add(c);
      }
      // ESCALATION RULE (b): the reconnect SUCCEEDED (live socket + a fresh roster) but the host still refuses the
      // seat we're reclaiming (`offline` mid-run / `stuck`). No number of further attempts can fix that — the host
      // has to reload the saved run — so say so now instead of retrying silently.
      if (c.status === "connected" && reconnectState.value.phase !== "steady") {
        reconnectState.value = reconnectStateAfterReconnect(
          reconnectState.value,
          rejoinSeatIsBlocked(c.session?.players ?? [], rejoinTarget)
        );
      }
      // Seat-targeted rejoin FIRST: it carries the exact playerId, so it must win over a `?name=` auto-join
      // (which only knows a label) when both are armed after a reconnect.
      maybeAutoRejoin();
      maybeAutoJoin();
      maybeAutoHostView();
    },
    onLatency() {
      if (activeClient !== c) return;
      latency.value = { ...c.latency };
    },
    onHeadlessRedirect(target) {
      if (activeClient !== c) return; // prevent double-redirect
      // Selection already stamped the URL. Persist only after the host grants the view;
      // the URL equality guard prevents adding another history entry.
      if (pendingName.value) rememberJoinedName(pendingName.value);
      viewIntent.value = "player";
      grantedSelection = expectedUrlName;
      // The host CONFIRMED this seat, so it is the one to reclaim if the view later drops. Recorded here (not at
      // submit time) so a refused join never arms an auto-rejoin loop.
      rejoinTarget = lastJoinAttempt ?? (pendingName.value ? { name: pendingName.value } : rejoinTarget);
      joined.value = true;
      // The join is DONE — the wait from here is the headless streaming its first frame ("Loading…"), not the
      // host resolving a request ("Joining…"). Leaving `pendingName` set (which it used to be, forever) meant the
      // in-flight state never ended, and — because it also feeds the stream gate and the join-mode computation —
      // that a redirected viewer stayed "mid-join" for the rest of the session.
      pendingName.value = null;
      // A view was restored: clear the drop phase (and with it any escalated notice) + a stale rejection. This is
      // the leak the old code had — nothing but a fresh submit ever cleared the message, so a reconnect that
      // worked perfectly left "the host must reload the saved run" on screen behind the live game.
      reconnectState.value = reconnectStateAfterViewRestored();
      joinMessage.value = null;
      joinDetail.value = null;
      joinProgress.value = null;
      // Gate the source-host socket off. It must stay OPEN (closing it triggers the server's Release(), killing the
      // headless before the redirect lands) but it has no reason to keep receiving bytes — and dropping its
      // streaming registration is what lets a host whose viewers have all redirected away stop its producer.
      c.sendWatch(false);
      // Remember the route BEFORE opening the socket: a connection that never opens is exactly the case the hold
      // exists for, and it needs somewhere to retry.
      seatViewTarget = target;
      openSeatView(target);
      // Do NOT call c.close() here. Closing the host WS triggers Release() on the server,
      // which kills the headless process — before the browser has established the new WS.
      // The host connection is closed on unmount (via allClients) instead.
    },
    onDirectView() {
      if (activeClient !== c) return;
      bindPresentation(c, c);
      viewIntent.value = "host";
      // Watch the host's own stream in place: no redirect, stay on THIS (host) socket. `directView` unlocks
      // showScene. Never `rememberJoinedName` here — this viewer holds no seat and no name, so the seat form of
      // `?name=` would be a lie (and would auto-join a seat on the next reload).
      pendingName.value = null;
      joinMessage.value = null;
      joinDetail.value = null;
      joinProgress.value = null;
      // …but a direct view granted on a MULTIPLAYER screen (lobby / saved-game lobby / mp run) IS a state worth
      // returning to: it is the host player's own browser, or a viewer that picked the [Host] row. Stamp the
      // marker form — `?name=` with NO value — so a reload re-picks the host row instead of dumping the player
      // back on the picker, and Back still leaves. Empty is deliberate: the server never reads the param, so an
      // empty one is invisible to it and inert for every existing reader, while still being a state the next
      // load can see. A singleplayer run / main-menu direct view stamps nothing (unchanged behavior) — there is
      // no seat there to return to, and no picker the viewer chose it from.
      //
      // A param that is ALREADY there is left exactly as it is, value and all. It reloads to this same view (a
      // `?name=<host player>` auto-join is answered with this very directive) and it may be a link somebody
      // typed or shared — rewriting it to the canonical marker would destroy that for no behavioral gain. The
      // marker's job is only to give a view that was chosen by TAPPING a URL of its own.
      const mode = c.session?.screen?.mirrorMode ?? joinSession.value?.screen?.mirrorMode ?? null;
      if (isMultiplayerMirrorMode(mode) && !hasNameParam()) {
        setUrlNameParam("", "push");
      }
      grantedSelection = expectedUrlName;
      // Same restoration as the redirect path: a granted direct-view IS the view coming back, so the drop phase
      // (and any escalated notice) ends here too.
      reconnectState.value = reconnectStateAfterViewRestored();
      directView.value = true;
      // Apply current settings to the observed (host) socket now, so a direct-view viewer's toggles take effect
      // immediately — mirroring the joined push. Caveats, both documented in the panel copy: (a) the levers act on
      // the HOST's OWN game here, so a freeze is VISIBLE on the host's screen (the panel drops its "doesn't change
      // what you see" note for a direct-view viewer); (b) for multi-viewer host-watch the host socket is SHARED, so
      // server settings apply to the one watched game for everyone. Both are fully reversible.
      // Seed first (step 1 of the order contract) so this push echoes the host's own state instead of stomping it —
      // this is the path where the stale hardcoded defaults used to claim three freezes the host does not have.
      seedHostPerf(c);
      if (c.status === "connected" && !settingsPushed.has(c)) {
        if (pushServerSettings(c)) settingsPushed.add(c);
      }
    },
    onJoinRejected(reason, detail) {
      if (activeClient !== c) return;
      presentationTarget.value = null;
      retireJoinIntent(c);
      // Name isn't servable → drop the pending join (recomputes back to the picker) and surface the message.
      pendingName.value = null;
      joinProgress.value = null;
      // A NAMED SEAT CAUSE is the same verdict the `seat-notice` channel carries for a viewer whose join
      // succeeded, arriving instead as the answer that ENDED this one. It renders through that surface — summary,
      // action, and the host's own English underneath — so the player is told which of three unrelated things to
      // fix rather than being invited to retry something a retry cannot fix. The rejection is still terminal:
      // everything below is unchanged, and the picker comes back for the viewer to tap again.
      const verdict = seatNoticeForRejection(reason, detail ?? null);
      // Either way the rejection is the more specific answer about the same attempt, and it owns the screen: the
      // two surfaces are written in lockstep so a stale one can never sit under the other.
      seatNotice.value = verdict;
      joinMessage.value = verdict ? null : rejectionMessage(reason);
      // Only a server FAULT carries detail; every other code is self-describing, and a stale detail under a
      // fresh unrelated rejection would misattribute the cause. (A verdict's own evidence tail rides on the seat
      // notice above, under its localized copy, exactly as it does on the redirect path.)
      joinDetail.value = verdict ? null : detail ?? null;
      // DISARM the auto-rejoin. A refused seat that still reads "ready" on the next session would otherwise be
      // retried on every envelope — a silent request storm. From here the viewer taps the row themselves.
      rejoinTarget = null;
      lastJoinAttempt = null;
    },
    onActionError(message) {
      if (activeClient !== c) return;
      presentationTarget.value = null;
      retireJoinIntent(c);
      // The backstop (see mirrorClient.onActionError): the host faulted on our join and answered on the channel
      // this client otherwise ignores. Treated exactly like a "join-failed" rejection — the difference is only
      // which envelope carried it, and the viewer should not have to care.
      pendingName.value = null;
      joinMessage.value = rejectionMessage("join-failed");
      joinDetail.value = message || null;
      joinProgress.value = null;
      seatNotice.value = null;
      rejoinTarget = null;
      lastJoinAttempt = null;
    },
    // The host's running commentary on the join we are waiting on. The client only ever forwards progress for the
    // join in flight (mirrorClient matches the requestId), so this cannot be re-animated by a straggler about an
    // attempt already abandoned.
    onJoinProgress(progress) {
      if (activeClient !== c) return;
      joinProgress.value = progress;
    },
    // The host's verdict about our seat. Guarded on the HOST socket rather than on `activeClient`, which is the
    // whole point: after a headless redirect the active client is the seat's own socket — the one that, in the
    // case this speaks for, never opens — and the host socket we keep alive is where this arrives. A `none`
    // cause is the host withdrawing it, which lands here as null and takes the message off the screen.
    onSeatNotice(notice) {
      if (hostClient !== c) return;
      seatNotice.value = notice.cause === "none" ? null : notice;
    },
    onScrollAck(ack) {
      if (activeClient !== c) return; // a superseded connection's answer is about a game we are no longer watching
      scrollAck.value = ack;
    },
    onHostGone() {
      if (activeClient !== c) return;
      // The headless serving our view is EXITING (its host game connection is gone for good). Same fallback as a
      // bare socket drop — the `handleActiveClientDrop` guard makes the two arriving together harmless.
      handleActiveClientDrop();
    }
  });
  allClients.push(c);
  // No `url` means the page's own origin, i.e. the host. Recorded here rather than at each call site so the two
  // places that open a host connection (first connect, and the reconnect fallback) cannot disagree.
  if (url === undefined) hostClient = c;
  // Both connect URLs carry the current setting (the seat's is built by openSeatView from the same value).
  staticBgDeclared.set(c, staticBgWireValue(mirrorSettings));
  return c;
}

activeClient = makeClient();
const sendLatClockSamples = pageLatProbe && ((n: number) => activeClient.requestClockSamples?.(n) ?? 0);
if (pageLatProbe) pageLatProbe.sendClockSamples = sendLatClockSamples;
mirrorState.value = activeClient.state;
status.value = activeClient.status;
revision.value = activeClient.state.revision;

// Turning static backgrounds off removes the Neow suppression condition even when no new session envelope is
// needed. Re-read only the active, connected session; a dropped or torn-down connection must leave the gate held.
watch(
  () => staticBgWireValue(mirrorSettings),
  (enabled) => resolveInitialView(enabled)
);
sceneAblation.setStateCounts(() => ({
  revision: activeClient.state.revision,
  nodes: activeClient.state.nodes.size,
  watching: activeClient.watching
}));

// The recorder's keyframe request (reproRecorder.ReproResyncRequester). Installed here rather than beside the
// meta supplier because it is the one recorder wiring that needs a CLIENT; the recorder holds the want until
// this lands, so arming above still gets served. The closure reads `activeClient` at call time, so a reconnect
// or a headless redirect re-points it with no re-install.
reproRecorder.setResyncRequester(() => {
  // Only a connection that is ALREADY streaming may be re-seeded. Toggling the gate on a viewer who is
  // deliberately not watching (sitting on the join picker, where `wantsHostStream` is false) would start pulling
  // a multiplayer host's game in the background — the exact thing the gate exists to prevent — and there are no
  // deltas in the file for a keyframe to make replayable anyway.
  if (status.value !== "connected" || !activeClient.watching) {
    return false;
  }
  activeClient.sendWatch(false);
  activeClient.sendWatch(true);
  return true;
});

const hasScene = () => mirrorState.value.orderedIds.length > 0;

// Shared join-screen inputs derived from the host session (+ connection status).
const joinInfo = computed(() => ({
  ...joinInfoFromSession(joinSession.value, status.value),
  // A roster assignment can precede readiness or outlive a failed launch. Only a view grant ends the picker.
  joined: joined.value || directView.value
}));
// The server's mirror screen discriminator drives the picker mode (name field only in MP character-select).
const mirrorScreen = computed(() => joinSession.value?.screen?.mirrorMode ?? null);
// A device that already HAS a view never shows a roster: in the first-frame gap ("Loading…") the picker would
// offer a second join of the seat we are already holding. That used to be true only by accident — `pendingName`
// was never cleared after a redirect, so the mode stayed title-only — so now that the join state ends properly,
// the real reason is stated here.
const joinMode = computed(() =>
  joined.value || directView.value
    ? "title-only"
    : computeMirrorJoinMode(joinInfo.value, pendingName.value, mirrorScreen.value)
);

// ---- "Use new renderer (Beta)" -------------------------------------------------------------------------------
//
// Retain compatible mirror geometry while the stream warms up, with admission and input closed before the
// request. The seat socket keeps carrying session, settings, input and audio throughout the handover.
const streamRendererOn = computed(() => mirrorSettings.runtimeRenderer === "stream");
const mirrorRequestPending = ref(false);
const mirrorView = shallowRef<InstanceType<typeof MirrorView> | null>(null);
const holdMirrorForStream = ref(false);
const seatRendererDemand = ref<"stream" | "mirror">("mirror");
watch(streamRendererOn, (on) => {
  holdMirrorForStream.value = on && mirrorView.value !== null;
  renderStreamContext.firstFrame = false;
}, { flush: "sync" });
// Loaded on first use: a viewer who never switches the beta on never downloads the client. A chunk that fails or
// stalls (a flaky phone on the LAN) would leave nothing drawn and no `failed` ever emitted, so the load falls back
// like a failed stream: `stopRenderStream("stage-load-failed: …")`, MirrorView mounts and completes the join. Vue's
// own `timeout` / `onError` cannot do this (its timeout never reaches `onError`, and `fail()` rethrows through the
// app error handler), so the loader settles itself with an inert component and reports through the stop reason.
// RENDER_STREAM_STAGE_LOAD_TIMEOUT_MS is sized for one chunk over a slow phone link.
function loadRenderStreamStage(attempt: number): Promise<Component> {
  return new Promise<Component>((resolve) => {
    let settled = false;
    const stop = (detail: string): void => {
      if (settled) return;
      settled = true;
      clearTimeout(timer);
      // Only this attempt's own failure counts: a stopped stream (any reason) or a newer attempt owns the state.
      if (!unmounted && attempt === stageAttempt.value && renderStreamContext.stopped === null) {
        onRenderStreamFailed(`stage-load-failed: ${detail}`, attempt);
      }
      resolve(inertStage);
    };
    const timer = setTimeout(
      () => stop(`timed out after ${RENDER_STREAM_STAGE_LOAD_TIMEOUT_MS / 1000}s`),
      RENDER_STREAM_STAGE_LOAD_TIMEOUT_MS
    );
    importRenderStreamStage().then(
      (module) => {
        if (settled) return;
        settled = true;
        clearTimeout(timer);
        resolve(module.default);
      },
      (error: unknown) => stop(error instanceof Error ? error.message : String(error))
    );
  });
}
const inertStage: Component = { render: () => null };
// Vue caches a loader's result for the life of the wrapper, a failed one included, so every attempt gets a wrapper
// of its own: "Try again" (`stopped` back to null) bumps this and the next mount imports afresh.
const stageAttempt = ref(0);
const streamStageReady = ref(false);
// Keep the capability on the socket that owns the accepted stream so its retraction follows the same route.
let streamFlipbookClient: MirrorClient | null = null;
function setStreamFlipbookClient(next: MirrorClient | null): void {
  if (streamFlipbookClient === next) return;
  streamFlipbookClient?.sendSettings({ streamClientFlipbooks: false });
  streamFlipbookClient = next;
  next?.sendSettings({ streamClientFlipbooks: true });
}
watch(stageAttempt, () => {
  streamStageReady.value = false;
  setStreamFlipbookClient(null);
}, { flush: "sync" });
const streamCallbacks = computed(() => {
  const attempt = stageAttempt.value;
  return {
    failed: (reason: string) => onRenderStreamStageFailed(reason, attempt),
    ended: () => onRenderStreamEnded(attempt),
    flipbooksReady: (ready: boolean) => {
      if (!unmounted && attempt === stageAttempt.value) setStreamFlipbookClient(ready ? activeClient : null);
    },
    frameReset: () => { if (!unmounted && attempt === stageAttempt.value) onStreamFrameReset(); },
    firstFrame: () => { if (attempt === stageAttempt.value) onStreamFirstFrame(); }
  };
});
const RenderStreamStage = computed(() => {
  const attempt = stageAttempt.value;
  return defineAsyncComponent(() => loadRenderStreamStage(attempt));
});
watch(() => renderStreamContext.stopped, (stopped) => { if (stopped === null) stageAttempt.value += 1; });
// The stream's endpoint and core, while it is available. `core` is the served wasm (renderStreamCore.ts).
const { core: renderStreamCore, textureTranscoder } = renderStreamCoreConfig();
const renderStreamEndpoint = computed(() => {
  const availability = renderStreamAvailability.value;
  return availability.available ? availability.endpoint : null;
});
// Only the displayed endpoint owns first-frame history; a QA override ignores session descriptor changes.
watch(() => JSON.stringify(renderStreamEndpoint.value), () => {
  renderStreamContext.firstFrame = false;
  if (renderStreamEndpoint.value !== null) holdMirrorForStream.value = hasScene();
}, { flush: "sync" });
const rendererRequests = new WeakMap<MirrorClient, {
  renderer: "stream" | "mirror"; retry: number; descriptorReceived: boolean; lastSentWidth: number;
  widthRequestPending: { endpoint: string; epoch: number | undefined } | null;
}>();
const rendererRequestRevision = ref(0);
// An end and rendererState arrive on independent sockets. Keep demand until a current presentation or the
// explicitly requested session settles it; an unsolicited, queued session cannot declare this end terminal.
const streamEndPending = shallowRef<{
  client: MirrorClient; request: object; requestId: string; endpoint: string; epoch: number | undefined; reason: string;
} | null>(null);
let streamEndSequence = 0;
function cancelStaleStreamEnd(): void {
  const pending = streamEndPending.value;
  if (pending && (pending.client !== activeClient || activeClient.status !== "connected"
    || mirrorSettings.renderer !== "stream" || rendererRequests.get(activeClient) !== pending.request)) {
    streamEndPending.value = null;
  }
}
watch([status, () => mirrorSettings.renderer, rendererRequestRevision], cancelStaleStreamEnd, { flush: "sync" });
const mirrorSurface = shallowRef<HTMLElement | null>(null);
// A host's renderer state advertises its own capture; the seat LAN offer still describes seats only.
const hostSelfStream = computed(() => hostSession.value?.rendererState !== undefined);
const selfStreamingView = computed(() => directView.value && hostSelfStream.value);
const rendererSession = computed(() => selfStreamingView.value ? hostSession.value : joined.value ? joinSession.value : null);
const streamStaticBgSourceFor = computed(() => staticBackgroundIdentity(rendererSession.value?.staticBackground));
const viewRendererState = computed(() => (selfStreamingView.value ? hostSession.value : joinSession.value)?.rendererState);
watch([directView, hostSelfStream], ([direct, selfStream]) => {
  renderStreamContext.directView = direct;
  renderStreamContext.hostSelfStream = selfStream;
}, { immediate: true });
function rendererIsTransitioning(state: typeof renderStreamContext.rendererState): boolean {
  return state?.state === "arming" || (state?.presentationReady === false
    && ["arming", "disarming", "mirror", "armed"].includes(state.state));
}
watch(
  rendererSession,
  (session) => {
    if (session !== null) mirrorRequestPending.value = false;
    const next = sessionRenderStreamEndpoint(session?.renderStream);
    const state = session?.rendererState ?? null;
    // Layout can settle before capture publishes its descriptor, while the host is still arming.
    const transitioning = rendererIsTransitioning(state);
    const request = rendererRequests.get(activeClient);
    cancelStaleStreamEnd();
    const pending = streamEndPending.value;
    if (pending && session !== null) {
      const replaced = next !== null && (JSON.stringify(next) !== pending.endpoint
        || state?.presentationEpoch !== pending.epoch);
      if (transitioning || replaced) streamEndPending.value = null;
      else if (session.requestId === pending.requestId) {
        streamEndPending.value = null;
        onRenderStreamFailed(state?.state === "failed" ? state.reason ?? t("settings.newRendererFailed") : pending.reason);
      }
    }
    if (next !== null && request?.renderer === "stream") {
      request.descriptorReceived = true;
      // Queued copies of the old session cannot acknowledge a width change, even one back to its old width.
      const widthRequest = request.widthRequestPending;
      const replaced = widthRequest && (JSON.stringify(next) !== widthRequest.endpoint
        || state?.presentationEpoch !== widthRequest.epoch);
      if (replaced && !transitioning && (next.presentation?.[0] ?? 1920) === request.lastSentWidth) {
        request.widthRequestPending = null;
      }
    }
    if (state?.state === "failed" && mirrorSettings.renderer === "stream") {
      onRenderStreamFailed(state.reason ?? t("settings.newRendererFailed"));
    } else if (next === null && (joined.value || selfStreamingView.value) && seatRendererDemand.value === "stream"
      && mirrorSettings.renderStreamUrl === null
      && request?.renderer === "stream" && request.descriptorReceived
      && !transitioning) {
      onRenderStreamFailed("descriptor gone");
    }
    if (session === null || (state?.state === "mirror" && next === null)) {
      renderStreamContext.returningToMirror = false;
    }
    const previousEpoch = renderStreamContext.rendererState?.presentationEpoch;
    if (previousEpoch !== state?.presentationEpoch) {
      renderStreamContext.firstFrame = false;
      if (renderStreamEndpoint.value !== null) holdMirrorForStream.value = hasScene();
    }
    renderStreamContext.rendererState = state;
    renderStreamContext.sessionEndpoint = next;
  },
  { immediate: true }
);
// A self-streaming direct view follows the host capture through the same stage as a joined seat.
watch(
  () => (joined.value && !directView.value) || selfStreamingView.value,
  (on) => { renderStreamContext.seatJoined = on; },
  { immediate: true }
);
// CAR7b: the host's LAN offer, on every host session while it has a capture (absent means none). Read before a join
// too: it decides whether the checkbox can be switched on and whether the seat is asked for the stream.
watch(
  hostSession,
  (session) => {
    if (session === null) return;
    renderStreamContext.lanOffer = parseLanOffer(session.renderStreamLan);
    renderStreamContext.hostUnavailableReason = session.renderStreamUnavailableReason ?? null;
  },
  { immediate: true }
);
// The stage's one ask after `unauthorized`: this seat's current descriptor, in a fresh `session`.
function onRenderStreamRefresh(): void {
  activeClient.requestSession();
}

function requestSeatRenderer(client: MirrorClient, renderer: "stream" | "mirror"): void {
  const selfView = client === hostClient && selfStreamingView.value;
  if ((!selfView && (client === hostClient || !joined.value || directView.value)) || client.status !== "connected" || !client.session
    || mirrorSettings.renderStreamUrl !== null) return;
  if (renderer === "stream" && (renderStreamContext.stopped !== null
    || currentSeatRendererRequestFor("stream", mirrorSettings) !== "stream")) return;
  const previous = rendererRequests.get(client);
  // Denied choices are not delivered: keep the previous request so a grant retries the current choice.
  if (!client.hostAccess.allowed) return;
  const retry = renderStreamContext.retryRequest;
  if (previous?.renderer === renderer && (renderer === "mirror" || previous.retry === retry)) return;
  // A ready shared seat may still be awaiting this page's opt-in. Only a descriptor acknowledged on this
  // connection and request can later be withdrawn. An initial descriptor may already acknowledge the page;
  // subsequent attempts must receive a new session rather than inherit their predecessor's descriptor.
  const aspect = renderer === "stream" ? streamSeatAspect(mirrorSettings) : undefined;
  rendererRequests.set(client, { renderer, retry, widthRequestPending: null, lastSentWidth: streamSeatWidth(aspect),
    descriptorReceived: renderer === "stream" && previous === undefined
      && sessionRenderStreamEndpoint(client.session.renderStream) !== null });
  rendererRequestRevision.value++;
  // Close admission synchronously, before the request can resize the shared seat.
  client.setSceneAdmission(false);
  seatRendererDemand.value = renderer;
  if (renderer === "stream") {
    holdMirrorForStream.value = mirrorView.value !== null;
    renderStreamContext.firstFrame = false;
  } else if (previous?.renderer === "stream") {
    mirrorRequestPending.value = true;
  }
  renderStreamContext.returningToMirror = renderer === "mirror";
  syncRuntimeRenderer(mirrorSettings);
  client.sendRenderer(renderer, aspect);
  if (renderer === "mirror" && mirrorReturnRestored.value) client.setSceneAdmission(true);
}

useStreamSeatWidth({
  request: () => {
    void rendererRequestRevision.value;
    const request = rendererRequests.get(activeClient);
    return status.value === "connected" && activeClient.status === "connected" && request?.renderer === "stream"
      ? request : null;
  },
  surface: mirrorSurface,
  settings: mirrorSettings,
  aspect: () => streamSeatAspect(mirrorSettings),
  send: (aspect) => {
    const request = rendererRequests.get(activeClient);
    if (request) request.widthRequestPending = { endpoint: JSON.stringify(renderStreamContext.sessionEndpoint),
      epoch: viewRendererState.value?.presentationEpoch };
    activeClient.sendRenderer("stream", aspect);
  }
});

// Capability can arrive after the first connected session. Only an admitted, changed request spends a slot.
watch(
  [joined, directView, status, joinSession, hostSession, () => mirrorSettings.renderer,
    () => currentSeatRendererRequestFor("stream", mirrorSettings), () => renderStreamContext.retryRequest,
    () => renderStreamContext.stopped],
  () => requestSeatRenderer(activeClient, mirrorSettings.renderer === "stream"
    && renderStreamContext.stopped === null && currentSeatRendererRequestFor("stream", mirrorSettings) === "stream"
    ? "stream" : "mirror")
);

// Host-only screens request a watch without choosing a seat. Authorization remains server-owned.
// Multiplayer pickers and pending joins stay coordination-only. Watch intent registers mirror demand even
// while presentation readiness holds scene admission; retaining old visuals for a stream never adds demand.
const wantsHostStream = computed(() =>
  sceneAblation.streamsScene && shouldWatchHostStream(
    joinInfo.value, pendingName.value, mirrorScreen.value, joined.value, directView.value, urlSeatIntent.value
  ) && (joined.value || directView.value || isHostOnlyMirrorMode(mirrorScreen.value))
    // Host access is tied to watch intent; scene admission alone closes while its capture streams.
    && (directView.value || (mirrorSettings.renderStreamUrl !== null
      ? !streamRendererOn.value || holdMirrorForStream.value
      : seatRendererDemand.value === "mirror"))
);
// The stream shows where the scene would: on a granted view, once it has somewhere to connect.
const showStream = computed(() =>
  streamRendererOn.value && (joined.value || directView.value) && renderStreamEndpoint.value !== null
  && renderStreamCore !== null && streamEndPending.value === null
);
// Retire a pending chunk load as soon as its stage is no longer wanted. A late rejection or timeout must not
// turn an intentional switch back into a sticky failure.
watch(showStream, (on) => { if (!on) stageAttempt.value += 1; }, { flush: "sync" });
const hostAccess = computed(() => joinSession.value?.hostAccess);
const hostAccessBlocked = computed(() => !hostAccess.value?.allowed);
const hostAccessNoticeKey = computed(() => {
  if (hostAccess.value?.reason === "couch-play-off") return "hostAccess.couchPlayOff";
  if (hostAccess.value?.reason === "menu-open") return "hostAccess.menu";
  return "hostAccess.wait";
});
// Keep the picker usable for other seats; privacy replaces only the host view/waiting surface.
const showHostAccessNotice = computed(() =>
  (viewIntent.value === "host" || (isHostOnlyMirrorMode(mirrorScreen.value) && wantsHostStream.value))
  && status.value === "connected" && joinSession.value !== null
  && !joined.value && !pendingName.value && !joinMessage.value && !seatNotice.value
  && hostAccessBlocked.value && hostAccess.value?.reason !== "transitioning"
);
// Watch intent can request restoration while scene admission waits for a settled mirror presentation.
const mirrorReturnRestored = computed(() => {
  if (mirrorRequestPending.value) return false;
  const state = viewRendererState.value;
  if (state?.presentationEpoch !== undefined) return state.presentationReady === true
    && state.presentationWidth === 1920 && state.presentationHeight === 1080;
  return mirrorSettings.renderStreamUrl !== null || directView.value
    || state?.restoreComplete !== false;
});
const mirrorAdmissionAllowed = computed(() => mirrorReturnRestored.value
  && (mirrorSettings.renderStreamUrl !== null ? !streamRendererOn.value : seatRendererDemand.value === "mirror"));
watch([mirrorAdmissionAllowed, joinSession, hostSession], ([on]) => activeClient.setSceneAdmission(on), { flush: "sync" });
const mirrorSceneReady = computed(() => {
  void revision.value;
  const epoch = viewRendererState.value?.presentationEpoch;
  return mirrorAdmissionAllowed.value && !hostAccessBlocked.value
    && activeClient.sceneGeneration === hostAccess.value?.generation
    && (epoch === undefined || activeClient.scenePresentationEpoch === epoch);
});
const mountMirrorScene = computed(() =>
  sceneAblation.rendersScene && revision.value >= 0 && hasScene()
  && (joined.value || directView.value || wantsHostStream.value)
);
const showScene = computed(() => mountMirrorScene.value && (!showStream.value || !renderStreamContext.firstFrame));

// DROP THE SURFACE GRADIENT WHILE IT IS COVERED (see `.game-surface.surface-covered` in @/styles.css for the
// mechanism and the measurement). `showScene` is the whole condition on purpose: it is the SAME expression that
// shows MirrorView, whose root `.mirror-frame` is the opaque `#000` full-bleed fill doing the covering, so the
// class and the cover it depends on can never be one render apart. Nothing here is backend-specific — the DOM arm
// is covered by that same frame.
//
const surfaceCovered = computed(() => showScene.value || showStream.value);

// ---- WHERE THE BROWSER CHROME LIVES ----------------------------------------------------------------
//
// Two placements for the SAME pair of controls (settings gear + fullscreen):
//   * FIXED browser-space chrome — 44px, `position: fixed`, top centre. Never moves, never scales.
//   * IN-PICTURE — 80x80 design/presentation px inside the mirror stage or over the stream canvas, so it sits
//     in the game's own TopBar and scales with it.
//
// In LANDSCAPE the in-stage placement is right: the stage fills the screen, the buttons land beside the game's
// own top-bar icons and read as part of the UI. In PORTRAIT it is wrong twice over — the stage is letterboxed to
// a strip, so an 80px design button shrinks to a fraction of a finger and MOVES with the letterbox every time the
// viewport changes. The fullscreen button is the worst case, because pressing it is also what rotates the phone:
// the control that gets you out of portrait must not itself be hard to hit in portrait.
//
// So in portrait the pair keeps EXACTLY the pre-game screen's placement — same fixed 44px chrome, same spot —
// and a player who joins from the picker watches nothing move.
const { isPortrait: isPortraitViewport } = usePortraitViewport();
// Keep the fixed pair until the stream stage can place its own, including while its chunk is loading.
// The truth table itself is `shouldUseFixedChrome`, so it can be tested without mounting a whole scene.
const showFixedChrome = computed(() =>
  shouldUseFixedChrome(showScene.value || (showStream.value && streamStageReady.value), isPortraitViewport.value)
);
// The in-picture pair is the complement. During handover the visible mirror owns it; after the swap the stream
// owns it, so there is only one gear anchoring the panel.
const showStageChrome = computed(() => showScene.value && !showFixedChrome.value);
const showStreamChrome = computed(() =>
  showStream.value && streamStageReady.value && !showScene.value && !showFixedChrome.value
);

// Push the stream's server settings before the stage connects. The mirror keeps its watch until the first
// stream frame; returning to it restores its saved settings before the watch gate opens again.
watch(
  () => mirrorSettings.runtimeRenderer,
  () => { if (joined.value || directView.value) pushServerSettings(activeClient); },
  { flush: "sync" }
);
// What renders follows the saved choice, availability and this session's stop (renderStreamAvailability.ts).
watch(
  [() => mirrorSettings.renderer, renderStreamAvailability, () => renderStreamContext.stopped,
    () => renderStreamContext.returningToMirror, () => mirrorSettings.streamClientTweens],
  () => syncRuntimeRenderer(mirrorSettings),
  { immediate: true }
);
// A shared-view re-arm can retire a connecting socket before its rendererState arrives. The stage has
// disposed that receiver; settle its failure like an end with one authoritative session refresh.
function onRenderStreamStageFailed(reason: string, attempt: number): void {
  if (reason.startsWith("live-connect-failed: ") && reason !== "live-connect-failed: unauthorized") {
    onRenderStreamEnded(attempt, reason);
  } else onRenderStreamFailed(reason, attempt);
}

// A negotiated end may precede the host's re-arm notification; ask once before withdrawing stream demand.
function onRenderStreamEnded(attempt: number, reason = "ended"): void {
  if (unmounted || attempt !== stageAttempt.value || renderStreamContext.stopped !== null) return;
  const request = rendererRequests.get(activeClient);
  if (mirrorSettings.renderStreamUrl !== null || request?.renderer !== "stream"
    || activeClient.status !== "connected" || renderStreamEndpoint.value === null) {
    onRenderStreamFailed(reason, attempt);
    return;
  }
  if (streamEndPending.value !== null) return;
  const requestId = `stream-end:${++streamEndSequence}`;
  streamEndPending.value = { client: activeClient, request, requestId,
    endpoint: JSON.stringify(renderStreamEndpoint.value), epoch: viewRendererState.value?.presentationEpoch, reason };
  activeClient.requestSession(requestId);
}

// A stopped stream falls back for the session; the saved renderer choice stays.
function onRenderStreamFailed(reason: string, attempt = stageAttempt.value): void {
  if (unmounted || attempt !== stageAttempt.value || renderStreamContext.stopped !== null) return;
  stopRenderStream(reason, mirrorSettings);
  requestSeatRenderer(activeClient, "mirror");
}

// Watch intent is independent of whether a compatible scene can be admitted yet. Apply it to replacement
// connections too: a fresh seat socket can start watching even when the previous socket's intent was false.
// Renderer state is withheld before watch admission. Speculate from local capabilities; unsupported hosts
// ignore the hint, and the admitted session reconciles it with an explicit renderer request.
watch([wantsHostStream, joinSession], ([on]) => activeClient.sendWatch(on,
  activeClient === hostClient && mirrorSettings.renderer === "stream"
    && hostSession.value?.rendererState?.state !== "failed"
    && renderStreamContext.stopped === null && currentSeatRendererRequestFor("stream", mirrorSettings, true) === "stream"
    ? "stream" : undefined), { immediate: true });
// The pre-game LIFECYCLE state (rules + copy in @/mirror/loadingState): "Connecting…" / "Reconnecting…" /
// "Joining…" / "Loading…", or null when the screen is steady. Non-null also means the picker shows a spinner,
// lets the placeholder outrank a (by then stale) screen title, and hides the steady-state APK hint.
const loadingState = computed(() =>
  computeMirrorLoadingState({
    status: status.value,
    reconnectPhase: reconnectState.value.phase,
    pendingName: pendingName.value,
    hasView: joined.value || directView.value,
    sceneShowing: showScene.value
  })
);

// The heading text: a transient word when something is in flight, otherwise the idle fallback (the picker prefers
// the game's own screen title over this one — see MirrorJoinPicker.titleText).
const joinPlaceholder = computed(
  () =>
    mirrorLoadingLabel(loadingState.value, t) ??
    // Unreachable in practice (every drop schedules a reconnect, which makes the phase non-steady) — kept as an
    // honest fallback for a socket that is down with no recovery armed.
    (status.value === "disconnected" ? t("picker.disconnected") : t("picker.waiting"))
);

// The notice under the heading: a join REJECTION only. A drop contributes nothing at any phase — the escalated
// "the host must reload the saved run" guidance used to live here and was removed, because it was usually a lie:
// the great majority of escalations healed on their own (a slow headless respawn, a wifi roam, a host frame
// hitch) with no host action at all, so the copy told the viewer to go interrupt a game that was fine. A `lost`
// phase now reads exactly like a `reconnecting` one — the spinner and "Reconnecting…" (see loadingState) — which
// is the honest report: we are still trying. The server-authored per-seat reasons in the picker's roster rows
// (seatStatusReason) are untouched; those ARE authoritative about a specific seat.
const joinNotice = computed(() => joinMessage.value);
// The second line under it, for a server fault only. Gated on `joinNotice` so a detail can never outlive the
// message it explains (the two are cleared together everywhere, but this makes the ordering unconditional).
const joinNoticeDetail = computed(() => (joinMessage.value ? joinDetail.value : null));

// The JOIN PROGRESS line, under the "Joining…" heading (copy + stage mapping in @/mirror/loadingState). Gated on
// `pendingName` for the same reason the detail above is gated on its message: the line is a statement about a
// request that is still outstanding, so it must be impossible for it to outlive one — the six resolution paths
// clear `joinProgress` themselves, and this makes that unconditional rather than a rule six call sites keep.
const joinProgressNotice = computed(() =>
  (pendingName.value ? mirrorJoinProgressLine(joinProgress.value, t) : null)
);

// The SEAT NOTICE block: what is true, what to try, and the host's own English technical line under it (copy in
// @/mirror/loadingState). Deliberately NOT gated on `pendingName` the way the progress line above it is — the
// failure it reports is a join that already succeeded, so gating it on an outstanding request would silence it in
// precisely the state it exists for. Its lifetime is the host socket's instead (see `seatNotice`).
const seatNoticeCopy = computed(() => mirrorSeatNoticeCopy(seatNotice.value, t));

// A named viewer waits only on unclassified screens. Solo and main-menu modes request the host view.
const showHostWaiting = computed(
  () =>
    urlSeatIntent.value &&
    !joined.value &&
    !directView.value &&
    !pendingName.value &&
    status.value === "connected" &&
    isNonJoinableMirrorMode(mirrorScreen.value) && !isHostOnlyMirrorMode(mirrorScreen.value)
);

// "Control host" — the waiting screen's one control, and the ONLY writer of the empty host marker on a
// non-multiplayer screen (`onDirectView` still stamps it MP-only). It converts `?name=Ann` into `?name=`: from
// "I am a player waiting for a seat" to "I am the browser controlling the host", which is precisely the state
// that can request a host view when multiplayer is available.
//
// A RELOAD, not an in-place unwind. Several modules parse `location.search` on first
// access, so re-deriving that state by hand here would be the same partial reset the popstate rule already
// refuses to do. The reload lands on the new URL and re-runs the whole join dance from it; Back then restores
// `?name=Ann`, popstate reloads again, and the viewer is on the waiting screen once more — self-consistent in
// both directions. `forceReload` is the injectable seam (jsdom cannot stub `location.reload`).
function onControlHost(): void {
  setUrlNameParam("", "push");
  forceReload();
}

// A renderer's callbacks belong to the access generation that mounted it. Its asynchronous teardown
// may run after permission resumes; old callbacks must never send input or credit into the new scene.
const viewControls = computed(() => {
  void revision.value;
  const generation = hostAccess.value?.generation;
  const displayingStream = streamRendererOn.value;
  const state = mirrorState.value;
  const client = activeClient;
  const epoch = displayingStream ? viewRendererState.value?.presentationEpoch
    : client.scenePresentationEpoch ?? undefined;
  const current = () => client === activeClient && state === mirrorState.value
    && client.hostAccess.allowed && generation === client.hostAccess.generation
    && epoch === client.session?.rendererState?.presentationEpoch
    && (epoch === undefined || client.session?.rendererState?.presentationReady === true)
    && (displayingStream ? renderStreamContext.firstFrame : mirrorSceneReady.value);
  return {
    sendInput: (message: MirrorInputMessage) => current() && (message.presentationEpoch === undefined
      || message.presentationEpoch === epoch)
      ? client.sendInput({ ...message, ...(epoch !== undefined ? { presentationEpoch: epoch } : {}) })
      : null,
    onInputResult: client.onInputResult,
    sendAction: (message: MirrorActionMessage) => { if (current() && (message.presentationEpoch === undefined
      || message.presentationEpoch === epoch)) client.sendAction({ ...message, ...(epoch !== undefined ? { presentationEpoch: epoch } : {}) }); },
    sendScroll: (elementId: string, offsetY: number): string | null => current()
      ? client.sendAction({ semanticActionId: SET_SCROLL_OFFSET_ACTION_ID,
        ...(epoch !== undefined ? { presentationEpoch: epoch } : {}),
        args: { [SCROLL_ELEMENT_ID_ARG]: elementId, [SCROLL_OFFSET_ARG]: offsetY } }) : null,
    sendSceneAck: () => {
      if (!current()) return;
      if (warmAckTraceEnabled()) emitWarmAckTrace({ kind: "app-ack-proxy", revision: client.state.revision,
        activeClientId: client.diagnosticTraceId ?? null });
      client.sendSceneAck();
    }
  };
});
// The latest ack, republished as a fresh object so MirrorView's identity watch sees every one (two acks carrying
// the same clamped offset are two different facts — the second says the game re-confirmed a later send).
const scrollAck = shallowRef<MirrorScrollAck | null>(null);
// Drive the latency probe on the CURRENT connection to match the panel state (open → probe on, closed → off).
function applyPingInterval(): void {
  activeClient.setPingInterval(desiredPingIntervalMs());
}

// Panel open/close — and the overlay toggle, which outlives the panel — drive the probe (network + game RTT)
// without reconnecting.
watch(
  () => mirrorSettings.panelOpen || mirrorSettings.latencyOverlay,
  () => applyPingInterval()
);

// Forward SERVER-side settings changes to the observed connection: the JOINED (headless) socket, or the shared
// HOST socket for a direct-view / host-watch viewer (their only settings channel — see the onDirectView caveat).
// Watching the value list fires exactly when one of the fields changes; the client no-ops if the socket isn't
// open yet (values are held; the on-connect push in makeClient carries them once connected).
watch(
  () => [mirrorSettings.runtimeRenderer, mirrorSettings.streamStaticBg, mirrorSettings.streamStaticBgMode, mirrorSettings.streamParticleMode, stageBackground.value?.url,
    streamStaticBgSourceFor.value,
    ...SERVER_SETTING_KEYS.map((key) => key === "staticBgEnabled"
    ? staticBgWireValue(mirrorSettings) : mirrorSettings[key])],
  () => {
    if (joined.value || directView.value) {
      pushServerSettings(activeClient);
    }
  }
);
// …and a seat viewer's `staticBg` flip reaches the gated HOST socket as well, alone (see syncHostStaticBg).
watch(
  () => [staticBgWireValue(mirrorSettings), mirrorSettings.runtimeRenderer, mirrorSettings.streamStaticBg, mirrorSettings.streamStaticBgMode],
  () => syncHostStaticBg()
);

// ---- the chromeless path (WS1/WS2/WS5) ----------------------------------------------------------------------
//
// Everything below hangs off ONE event: the player tapping their seat. That tap is the only user activation this
// app is guaranteed to get, and `requestFullscreen()` will not run without one — so it is where Android goes
// full-bleed (and, via useFullscreen, gets its landscape lock), and where the iPhone install overlay is armed,
// its payoff finally being concrete. The auto-join paths below (`?name=`, auto-rejoin, direct view) deliberately
// do NOT go through here: no gesture, so fullscreen would just be refused, and an overlay would appear over a
// screen the player never asked for.
const { autoEnter: enterFullscreen, isOrientationLocked } = useFullscreen();
// `?iosInstall=force` arms the overlay on load (there is no seat tap to wait for on a desktop repro) — see
// @/join/joinModel's `isIosInstallForced`. The `?name=` auto-join path below is untouched by this.
const iosInstallArmed = ref(isIosInstallForced());
// Bumped by the re-open pill (@/components/IosInstallButton.vue); the overlay treats any CHANGE as "open now",
// bypassing both the session-only and the persisted dismissal.
const iosInstallOpenTick = ref(0);

function onSeatChosen(name: string, playerId?: string): void {
  void enterFullscreen();
  iosInstallArmed.value = true;
  submitJoin(name, playerId);
}

// `playerId` is the picked SEAT's state player id ("p:1003"), present only for a roster BUTTON tap. It is passed
// straight through so the host resolves the seat's netId exactly rather than matching the display label — which
// matters because a saved seat the host has no remembered name for is labelled with a synthesized "Player 1003".
function submitJoin(name: string, playerId?: string): void {
  const trimmed = trimName(name);
  if (!trimmed || pendingName.value) return;
  presentationTarget.value = null;
  joinMessage.value = null; // clear a prior rejection on a fresh attempt
  joinDetail.value = null;
  // A fresh attempt starts with no progress: the previous one's last stage/elapsed describes a join that is over,
  // and leaving it on screen would show this attempt starting at 40 seconds.
  joinProgress.value = null;
  // …and with no verdict. The host re-publishes one within a tick or two of binding this attempt to a seat if it
  // is still true, so clearing costs nothing and keeps a diagnosis about the seat the viewer just walked away
  // from off the screen of the one they picked instead.
  seatNotice.value = null;
  // …and with no seat held: this attempt will be answered with a port of its own, and a stale one would let a
  // retry ladder keep reaching for the seat the viewer just walked away from.
  seatViewTarget = null;
  const hostSelection = playerId !== undefined
    && joinSession.value?.players?.some((player) => player.playerId === playerId && player.isHost);
  if (hostSelection) {
    // Preserve a shared named-host link, but give a picker selection the host marker.
    if (urlSeatName.value !== trimmed) setUrlNameParam("", "push");
    viewIntent.value = "host";
  } else {
    setUrlNameParam(trimmed, "push");
  }
  autoJoinSent = true;
  pendingName.value = trimmed;
  prefillName.value = trimmed;
  // Held until the host confirms with a redirect, which promotes it to the auto-rejoin target.
  lastJoinAttempt = playerId ? { name: trimmed, playerId } : { name: trimmed };
  // iphone-burst's two loopback servers exercise the exact host-socket-stays-open redirect shape without a
  // headless game process. The document tag is absent outside that synthetic harness.
  const syntheticPort = Number(document.querySelector('meta[name="couchcoop-synthetic-seat"]')?.getAttribute("content"));
  if (Number.isInteger(syntheticPort) && syntheticPort > 0) {
    joined.value = true;
    pendingName.value = null;
    activeClient.sendWatch(false);
    seatViewTarget = syntheticPort;
    openSeatView(syntheticPort);
    return;
  }
  activeClient.sendJoin(trimmed, playerId);
}

// Retiring an initial attempt also undoes its URL selection. A previously granted
// identity survives reconnect failures so a reload can still reclaim that view.
function retireJoinIntent(client: MirrorClient): void {
  client.cancelPendingJoin();
  if (grantedSelection === null || shouldReloadForUrlNameChange(grantedSelection, expectedUrlName)) {
    setUrlNameParam(null, "replace");
  }
}

// ONE place that owns the join timeout, keyed off the in-flight marker itself rather than off each of the six
// call sites that set or clear it (submit, redirect, direct view, rejection, backstop, socket drop). Every
// resolution path already writes `pendingName`, so arming here is automatically disarmed by all of them — which
// is the property that stops this from becoming its own stale-timer bug.
watch(pendingName, (name) => {
  if (joinTimeoutTimer !== null) {
    clearTimeout(joinTimeoutTimer);
    joinTimeoutTimer = null;
  }
  if (!name) return;
  joinTimeoutTimer = setTimeout(() => {
    joinTimeoutTimer = null;
    // Re-check: a resolution racing the timer would already have cleared `pendingName`, and failing a join the
    // host actually granted would drop a viewer out of a seat they hold.
    if (!pendingName.value) return;
    retireJoinIntent(activeClient);
    pendingName.value = null;
    joinMessage.value = t("join.hostNoAnswer");
    joinDetail.value = null;
    joinProgress.value = null;
    // Same disarm as a rejection: whatever we were reaching for is not answering, so stop reaching for it
    // automatically. The viewer taps the row again themselves.
    rejoinTarget = null;
    lastJoinAttempt = null;
  }, JOIN_TIMEOUT_MS);
});

// Open (or re-open) the socket to this device's own seat and hand the app over to it. The HOST socket is not
// touched: it stays open and gated off, because closing it is what makes the server Release() and kill the seat.
// Shared by the redirect and by the hold's retry so the two cannot build a different URL — the query is rebuilt
// from the CURRENT settings each time, so a viewer who changed one while waiting gets it honoured on the retry.
function openSeatView(target: string | number): void {
  audioRoute.value = target;
  activeClient = makeClient(
    buildSeatMirrorWebSocketUrl(
      target,
      undefined,
      staticBgWireValue(mirrorSettings),
      mirrorSettings.trailDriveCapable
    ),
    // Ours to watch by definition — unless the new renderer draws, which watches nothing here.
    !streamRendererOn.value
  );
  bindPresentation(hostClient, activeClient);
  mirrorState.value = activeClient.state;
  status.value = activeClient.status;
  revision.value = activeClient.state.revision;
  if (latencyEnabled && typeof window !== "undefined") {
    (window as unknown as { __mirrorLatency?: () => MirrorLatency }).__mirrorLatency =
      () => ({ ...activeClient.latency });
  }
  // A flip made on the picker never reached the host socket (no settings channel there yet); catch it up now
  // that the host socket is the gated one this seat viewer keeps.
  syncHostStaticBg();
}

function stopAudioEngine(): void {
  audioEngine?.dispose(); audioEngine = null;
  audioEngineIdentity = null;
  audioUnlockingEngine = null;
  if (audioGestureListener) document.removeEventListener("pointerdown", audioGestureListener, true);
  audioGestureListener = null;
}

function armAudioGesture(): void {
  if (audioGestureListener || typeof document === "undefined") return;
  const unlockFromGesture = unlockAudioFromGesture;
  audioGestureListener = unlockFromGesture;
  document.addEventListener("pointerdown", unlockFromGesture, true);
}

const streamAudioEndpoint = computed(() => sessionStreamAudioEndpoint(
  mirrorSettings.runtimeRenderer, rendererSession.value?.renderStream));
watch([() => mirrorSettings.audio, joined, audioRoute, () => JSON.stringify(streamAudioEndpoint.value)], ([enabled, isJoined, target]) => {
  audioUnavailable.value = false;
  if (!enabled || !isJoined || target === null || directView.value || typeof document === "undefined") { stopAudioEngine(); return; }
  if (typeof target !== "string") { stopAudioEngine(); audioUnavailable.value = true; return; }
  const seatUrl = buildAudioSeatWebSocketUrl(target);
  const stream = streamAudioEndpoint.value;
  const identity = stream ? JSON.stringify([target, stream]) : "legacy";
  if (audioEngine && audioEngineIdentity === identity) { if (!stream) audioEngine.setSeatUrl(seatUrl); return; }
  stopAudioEngine();
  audioEngineIdentity = identity;
  if (stream) {
    const demand = new URL(seatUrl);
    demand.searchParams.set("lane", "stream-audio");
    audioEngine = createStreamAudioEngine({ endpoint: stream, demandUrl: demand.href, seatUrl,
      audioDiag: reproParams?.get("audioDiag") === "1",
      onGestureRequired: armAudioGesture,
      onUnavailable: () => { audioUnavailable.value = true; } });
  } else audioEngine = createAudioEngine({
    seatUrl, renderUrl: buildAudioRenderWebSocketUrl(), indexUrl: audioTakeIndexUrl(),
    onUnavailable: () => { audioUnavailable.value = true; }
  });
  // Capture phase only starts WebAudio; it does not prevent or rewrite the viewer's gameplay gesture.
  armAudioGesture();
}, { flush: "sync" });

function unlockAudioFromGesture(): void {
  const engine = audioEngine;
  if (!engine || audioUnlockingEngine === engine || document.visibilityState !== "visible") return;
  const visibilityGeneration = audioVisibilityGeneration;
  audioUnlockingEngine = engine;
  audioUnavailable.value = false;
  void (async () => {
    try {
      const ok = await engine.unlock();
      if (audioEngine !== engine) return;
      if (ok) {
        if (document.visibilityState !== "visible" || visibilityGeneration !== audioVisibilityGeneration) return;
        engine.start();
        if (audioGestureListener) document.removeEventListener("pointerdown", audioGestureListener, true);
        audioGestureListener = null;
      } else audioUnavailable.value = true;
    } catch {
      if (audioEngine === engine) audioUnavailable.value = true;
    } finally {
      if (audioUnlockingEngine === engine) audioUnlockingEngine = null;
    }
  })();
}

function onAudioVisibilityChange(): void {
  if (document.visibilityState !== "visible") { audioVisibilityGeneration++; audioEngine?.stop(); }
  // A hidden-tab resume requires another user gesture to satisfy mobile autoplay policy.
  else if (mirrorSettings.audio && joined.value && audioRoute.value !== null) armAudioGesture();
}
if (typeof document !== "undefined") document.addEventListener("visibilitychange", onAudioVisibilityChange);

// THE HOLD. This device's seat socket never opened; keep the seat and retry its route instead of restarting the
// join (see `seatViewTarget` for the 32-launch loop that teardown produced).
//
// What is deliberately NOT done here, each line of it a thing the teardown does:
//   * the HOST socket is not closed — it is what keeps the seat process alive AND the only channel the host's
//     verdict arrives on;
//   * `joined` / `joinSession` / `rejoinTarget` are untouched, so no `join` is re-sent and no cold spawn is paid
//     for. The seat we hold is the seat we are still trying to reach;
//   * `seatNotice` is left standing. Clearing it is why the phone's diagnosis used to flicker on the respawn
//     period instead of simply being true.
//
// The PHASE does advance, which is what puts the ordinary "Reconnecting…" + spinner under the notice: the honest
// report is that the view is not here and we are still trying. Same `reconnectTimer` guard and same backoff ladder
// as the teardown path, so the two signals one drop produces (`close`, then `error`) schedule exactly one retry.
function holdSeatView(target: string | number): void {
  if (reconnectTimer !== null) return;
  // The socket that just died. Retired on the next attempt rather than left in `allClients`: a hold can legitimately
  // run for hours at the ladder's 10s cap, and every attempt that stayed on that list would keep a dead socket and
  // its retained scene map alive for the life of the page.
  const dead = activeClient;
  reconnectState.value = reconnectStateAfterDrop(reconnectState.value, true);
  reconnectTimer = setTimeout(() => {
    reconnectTimer = null;
    // The seat we were holding must still be the seat we hold — anything that let go of it (a full teardown, a
    // fresh join) already cleared the port, and reaching for it anyway would be this file's own stale-timer bug.
    if (seatViewTarget !== target) return;
    retiredClients.add(dead);
    dead.close();
    const at = allClients.indexOf(dead);
    if (at >= 0) allClients.splice(at, 1);
    openSeatView(target);
  }, reconnectDelayMs);
  reconnectDelayMs = nextReconnectDelayMs(reconnectDelayMs);
}

// The ACTIVE connection went away (socket closed/errored, or a headless told us it is exiting). Fall back to the
// picker on the original host and start reconnecting. Guarded by `reconnectTimer` so the several signals a single
// drop produces (last-gasp envelope, then `close`, then `error`) schedule exactly one attempt.
function handleActiveClientDrop(): void {
  if (reconnectTimer !== null) return;
  // TRANSIENT BY DEFAULT. A drop only advances the phase (reconnectPolicy decides when enough attempts have failed
  // to escalate); the screen shows a brief "Reconnecting…" + spinner meanwhile. The old behavior — the full "the
  // host must reload the saved run" guidance on EVERY drop, including a 1s singleplayer blip that healed itself —
  // told the viewer to go fix something that wasn't broken, and then never took it back.
  reconnectState.value = reconnectStateAfterDrop(reconnectState.value, joined.value || directView.value);
  // A rejection message is about a join dance we are restarting from scratch below; keep the surface for the
  // escalated notice only (which is derived from the phase, never written here).
  joinMessage.value = null;
  joinDetail.value = null;
  joinProgress.value = null;
  // The verdict goes with the socket that delivered it: `reconnectToHost` closes this host connection, and the
  // host forgets what that session was told when it does. Keeping the message would risk it outliving the thing
  // it described with nothing left able to withdraw it — the fresh session is told again if it is still true.
  seatNotice.value = null;
  // Reset the whole join dance, exactly like the native TeardownAndReconnect: the roster/screen we remember is
  // from a game that is gone, and re-running the dance from scratch is what makes the fallback self-healing.
  joined.value = false;
  directView.value = false;
  pendingName.value = null;
  joinSession.value = null;
  hostSession.value = null;
  // Re-run the host handshake to obtain a current view route. The host may retain this seat during its reconnect
  // grace or the run, in which case the next join reuses the same live game.
  seatViewTarget = null;
  reconnectTimer = setTimeout(reconnectToHost, reconnectDelayMs);
  // Grow the ladder for the NEXT attempt; a successful open resets it (see onChange).
  reconnectDelayMs = nextReconnectDelayMs(reconnectDelayMs);
}

// Re-open a fresh HOST connection (no `url` → the page's own origin, i.e. the address the viewer loaded from) and
// hand the app over to it. Close the previous transports first so the new join can reclaim a retained seat
// through one current host connection.
function reconnectToHost(): void {
  reconnectTimer = null;
  presentationTarget.value = null;
  // Retire the old pair before closing either socket. Even delayed close callbacks belong to our teardown and
  // must not schedule another retry or report a healthy view as lost after its replacement is already live.
  allClients.forEach((c) => retiredClients.add(c));
  allClients.forEach((c) => c.close());
  allClients.length = 0;
  // A remembered seat supersedes the `?name=` auto-join (it carries the exact playerId); with no seat to reclaim
  // the `?name=` path re-arms so a URL-driven viewer still lands straight back in. The empty-`?name=` host view
  // re-arms on the same rule: a direct view never records a `rejoinTarget` (there is no seat), so a host viewer
  // whose socket dropped re-takes the host row by itself once the new connection has a roster.
  autoJoinSent = rejoinTarget !== null;
  hostViewRequested = rejoinTarget !== null;
  hostOnlyViewRequested = false;
  activeClient = makeClient();
  mirrorState.value = activeClient.state;
  status.value = activeClient.status;
  revision.value = activeClient.state.revision;
  if (latencyEnabled && typeof window !== "undefined") {
    (window as unknown as { __mirrorLatency?: () => MirrorLatency }).__mirrorLatency =
      () => ({ ...activeClient.latency });
  }
}

// Reclaim the seat this device was granted before the drop, the moment the host offers it again (i.e. once the
// host has reloaded the saved run — mid-run the row reads `offline` and this stays null). No tap required, which
// is the whole point: the viewer's instruction was "wait for the host to reload the run".
function maybeAutoRejoin(): void {
  if (!rejoinTarget || joined.value || directView.value || pendingName.value) return;
  if (status.value !== "connected") return;
  const seat = findAutoRejoinSeat(joinSession.value?.players ?? [], rejoinTarget);
  if (!seat) return;
  submitJoin(seat.name, seat.playerId);
}

// `?name=` in the page URL is an auto-join: once connected (and not already joined/pending), join straight in.
function maybeAutoJoin(): void {
  if (joined.value || directView.value || pendingName.value || viewIntent.value !== "player" || !urlSeatName.value) return;
  if (status.value !== "connected") return;
  // F3 — NOT on a screen the host says nobody can join (main menu, singleplayer character select, singleplayer
  // run, unclassifiable). Sending the join anyway is not merely useless: the host answers `not-a-session-player`,
  // which paints a red "that name is not from a session player" banner over a viewer who did nothing wrong and
  // whose seat may exist five seconds later.
  //
  // WAITING FOR A SESSION AT ALL is half of that guard, and it is a real change: this used to fire the moment the
  // SOCKET opened, i.e. before anything was known about the host's screen, so the screen test alone would never
  // have run. The first `session` arrives immediately on connect (the whole join screen is built from it, and the
  // stream gate refuses to open without one for exactly the same reason), so this costs one envelope, not a
  // round of user-visible waiting.
  //
  // Read from the RAW session, never the `mirrorScreen` computed — an early synchronous `onChange` runs before
  // that computed exists (the same TDZ hazard maybeRequestDirectView documents).
  //
  // Deliberately ABOVE the one-shot latch: the guard is a "not yet", not a "never", so the auto-join must still
  // be armed to fire the moment the host reaches a multiplayer screen. Latching here instead would spend the
  // single attempt on the main menu and strand the viewer on the waiting screen for the rest of the session.
  const session = joinSession.value;
  if (!session) return;
  if (isNonJoinableMirrorMode(session.screen?.mirrorMode ?? null)) return;
  if (autoJoinSent) return;
  autoJoinSent = true;
  submitJoin(urlSeatName.value);
}

// The auto-join's twin for the EMPTY `?name=` marker: this browser was on the host's own view when it was last
// stamped (or reloaded/reconnected out of it), so re-take it the moment a multiplayer roster arrives — same path
// as tapping the [Host] row, so the server answers with the same `directView` directive.
//
// Waits for a MULTIPLAYER screen on purpose: the marker only means anything against an mp roster, and a host that
// is still on the main menu (or mid-load) will produce one shortly.
//
// F3 — A MULTIPLAYER ROSTER WITH NO HOST ROW LEAVES THE MARKER ALONE, and leaves this unlatched so the next
// session tries again. It used to drop the marker and fall back to the picker, on the theory that the session had
// changed under a stale URL. That reads one roster as final, and the empty marker is not that kind of state: it is
// the durable "I am the machine controlling the host" — the answer to "which browser is the TV's own?" — and the
// host-row gap it was deleting itself on is usually a transient one (a session mid-rebuild, a roster that has not
// caught up with a lobby the host just entered). Deleting it there cost the host player their own view for the
// rest of the session, recoverable only by knowing to press "Control host". The marker retains host intent
// while waiting for a supported multiplayer screen.
function maybeAutoHostView(): void {
  if (hostViewRequested || joined.value || directView.value || pendingName.value) return;
  if (status.value !== "connected") return;
  const session = joinSession.value;
  if (!session) return;
  if (isHostOnlyMirrorMode(session.screen?.mirrorMode ?? null)) {
    // Watch demand remains active while denied. Request the direct-view grant once permission arrives,
    // without changing a shared named URL or treating the host view as a multiplayer seat.
    if (!session.hostAccess?.allowed) return;
    hostViewRequested = true;
    hostOnlyViewRequested = true;
    activeClient.sendJoin(urlSeatName.value ?? "");
    return;
  }
  if (viewIntent.value !== "host" || !isMultiplayerMirrorMode(session.screen?.mirrorMode ?? null)) return;
  const host = mirrorRosterFor(session.players ?? []).find((player) => player.isHost);
  if (!host) return; // keep the marker, stay unlatched — a later session may well carry the host row
  hostViewRequested = true;
  submitJoin(host.name, host.playerId);
}

// Expose a latency snapshot for external measurement tooling to poll.
if (latencyEnabled && typeof window !== "undefined") {
  (window as unknown as { __mirrorLatency?: () => MirrorLatency }).__mirrorLatency = () => ({
    ...activeClient.latency
  });
}

// Expose a send-input hook for automated tests and browser-console debugging.
// Protocol-2 callers must supply the epoch of the displayed scene/frame used to choose their coordinates.
// The same readiness gate as captured input prevents a latest-session epoch from admitting unseen geometry.
if (typeof window !== "undefined") {
  (window as unknown as { __mirrorSendInput?: (msg: MirrorInputMessage) => void }).__mirrorSendInput =
    (msg: MirrorInputMessage) => {
      if (viewRendererState.value?.presentationEpoch !== undefined && msg.presentationEpoch === undefined) return;
      viewControls.value.sendInput(msg);
    };
}

onBeforeUnmount(() => {
  if (pageLatProbe && pageLatProbe.sendClockSamples === sendLatClockSamples) pageLatProbe.sendClockSamples = undefined;
  stopAudioEngine();
  if (typeof document !== "undefined") document.removeEventListener("visibilitychange", onAudioVisibilityChange);
  // Closing a socket can synchronously notify a disconnect; teardown must not start another connection.
  unmounted = true;
  setStreamFlipbookClient(null);
  stopClientVitals();
  if (reconnectTimer !== null) {
    clearTimeout(reconnectTimer);
    reconnectTimer = null;
  }
  if (joinTimeoutTimer !== null) {
    clearTimeout(joinTimeoutTimer);
    joinTimeoutTimer = null;
  }
  if (typeof window !== "undefined") {
    window.removeEventListener("popstate", handlePopState);
    // The seam is a closure over THIS app instance; leaving it installed would let a console call reach a
    // recorder configured by a component that no longer exists (same rule as MirrorView's probe seams).
    delete (window as unknown as { __mirrorRepro?: unknown }).__mirrorRepro;
  }
  // Stop the recording with the app: the supplier closes over this instance's DOM, and a torn-down app has no
  // stage to hear anyway. The buffer survives (see reproRecorder.stop) so nothing already captured is lost.
  reproRecorder.setMetaSupplier(null);
  reproRecorder.setResyncRequester(null);
  reproRecorder.stop();
  sceneAblation.setStateCounts(null);
  allClients.forEach((c) => c.close());
});
</script>

<template>
  <main
    ref="mirrorSurface"
    class="game-surface mirror-surface"
    :class="{ 'surface-covered': surfaceCovered }"
    data-testid="mirror-surface"
  >
    <!-- Keep compatible geometry mounted through streaming; sceneReady holds reconciliation and input. -->
    <div
      v-if="mountMirrorScene"
      class="mirror-scene-shell"
      :class="{ 'mirror-scene-hidden': !showScene }"
      :inert="!showScene || !mirrorSceneReady || undefined"
      :aria-hidden="!showScene || undefined"
      data-testid="mirror-scene-shell"
    >
      <MirrorView
        ref="mirrorView"
        :key="`${rendererComparisonViewRevision}:${hostAccess?.sceneResetGeneration ?? 0}`"
        :state="mirrorState"
        :revision="revision"
        :access-generation="hostAccess?.generation"
        :scene-ready="mirrorSceneReady"
        :context-suspended="!showScene && showStream && renderStreamContext.firstFrame"
        :defer-confirm-sprites="streamRendererOn || seatRendererDemand === 'stream'"
        :send-input="viewControls.sendInput"
        :send-action="viewControls.sendAction"
        :send-scroll="viewControls.sendScroll"
        :scroll-ack="scrollAck"
        :on-scene-rendered="viewControls.sendSceneAck"
        :connection-attempt-id="presentationTarget?.attemptId"
        :connected="status === 'connected'"
        :on-first-scene-frame-presented="onFirstSceneFramePresented"
        :on-scene-render-error="onSceneRenderError"
      >
        <!-- STAGE-A "Static background": the host-rendered combat bg image. Beneath everything via its own
             most-negative z-index (slot DOM order is NOT stable — the reconciler's full-walk reorder moves the
             mirror roots ahead of all foreign stage children, e.g. on a resize/fullscreen toggle).
             Descriptor = `stageBackground`: the serving connection's own session envelope on the host socket; for
             a SEAT view, the HOST's descriptor admitted against the scene the seat has mounted (the seat's own URL
             is never shown — the host's `/bg/` route does not render it). A seat view is also host-authoritative:
             no wire-minted URL, and a wire/descriptor disagreement leaves the stage blank.
             IN THE `underlay` SLOT, which is the one piece of stage content that has to paint UNDER the game rather
             than over it: on the canvas arm MirrorView renders that slot in its own design-space layer below the
             stage canvas, and on the DOM arm it renders it in the stage exactly where it has always been. -->
        <template #underlay>
          <StaticBackground
            :descriptor="stageBackground"
            :host-authoritative="joined"
            :state="mirrorState"
            :revision="revision"
          />
        </template>
        <!-- Browser-client controls injected into the design-space stage so they scale with the game and sit
             inside the game's own TopBar. The GEAR owns the exact horizontal centre; fullscreen is offset to its
             right (see `.mirror-topbar-gear` / `.mirror-topbar-fullscreen`) — deliberately NOT centred as a pair,
             so the settings button lands on the same spot on every screen.
             LANDSCAPE ONLY: in portrait the same pair renders as fixed browser chrome below (see showFixedChrome),
             because an 80px design button inside a letterboxed portrait stage is both tiny and mobile.
             Stop pointer events here so inputCapture.onPointerDown (which calls preventDefault,
             killing the click event) never sees presses on these buttons. -->
        <div
          v-if="showStageChrome"
          class="mirror-topbar-btn mirror-topbar-gear"
          @pointermove.stop
          @pointerdown.stop
          @pointerup.stop
          @pointercancel.stop
        >
          <SettingsGearButton />
        </div>
        <div
          v-if="showStageChrome"
          class="mirror-topbar-btn mirror-topbar-fullscreen"
          @pointermove.stop
          @pointerdown.stop
          @pointerup.stop
          @pointercancel.stop
        >
          <!-- Mutually exclusive by construction (one needs element fullscreen, the other its absence) — never
               both at once, so sharing this slot never doubles up. -->
          <FullscreenButton />
          <IosInstallButton @open="iosInstallOpenTick++" />
        </div>
        <!-- CONFIRM TAP: the client-side confirm button for choices a tap cannot take back (see confirmTap.ts). In
             the design-space stage like the chrome above, because it has to land on the game's own authored slot and
             scale with it — but unlike the chrome it decides its own stacking, since it must sit UNDER the game's
             modal overlays. Renders nothing at all unless a tap has focused one of those choices. -->
        <MirrorConfirmButton />
        <!-- READABLE-HAND MODE: the client-side toggle that raises the whole hand so every card can be read at a
             glance (see mirrorRenderer's hand-raise pass). In the design-space stage like the chrome above, because
             it sits on the game's own bottom-right HUD grid and has to scale and re-anchor with it. Renders only
             while a combat hand is on screen. -->
        <MirrorHandRaiseButton />
      </MirrorView>
    </div>
    <!-- "Use new renderer (Beta)": the game's own draw calls through the render-stream client. With the INP2 input
         channel, pointer input maps through INP1 and rides the same seat socket as MirrorView's inputCapture, and so do
         the keyboard and gamepad (keyPadInput.ts, the same pair MirrorView creates). Landscape chrome follows the
         stream canvas once it replaces the mirror. A stop falls back to MirrorView above for the session. -->
    <div
      v-if="showStream && renderStreamEndpoint && renderStreamCore"
      class="mirror-stream-shell"
      :class="{ 'mirror-stream-pending': holdMirrorForStream }"
      :inert="holdMirrorForStream"
      :aria-hidden="holdMirrorForStream || undefined"
      data-testid="mirror-stream-shell"
    >
      <RenderStreamStage
        :endpoint="renderStreamEndpoint"
        :core="renderStreamCore"
        :texture-transcoder="textureTranscoder"
        :send-input="viewControls.sendInput"
        :on-input-result="viewControls.onInputResult"
        :input-enabled="renderStreamContext.firstFrame && !hostAccessBlocked && viewRendererState?.presentationReady !== false"
        :presentation-epoch="viewRendererState?.presentationEpoch"
        :negotiated="mirrorSettings.renderStreamUrl === null"
        :show-chrome="showStreamChrome"
        :access-generation="hostAccess?.generation"
        @failed="streamCallbacks.failed"
        @ended="streamCallbacks.ended"
        @flipbooks-ready="streamCallbacks.flipbooksReady"
        @chrome-ready="streamStageReady = true"
        @frame-reset="streamCallbacks.frameReset"
        @first-frame="streamCallbacks.firstFrame"
        @refresh-endpoint="onRenderStreamRefresh"
        @open-ios-install="iosInstallOpenTick++"
      />
    </div>
    <!-- Pre-join screen: mirror player picker (host badged [Host]) + a name field only in MP
         character-select. The stack (not the picker itself) is the centered grid item of `.game-surface`, so
         the WS4 browser advisory can sit directly ABOVE the seat list without the two competing for the same
         grid cell — and, being 100% wide, it leaves the panel's own `min(46rem, 76%)` resolving against exactly
         the same containing block as before. -->
    <div v-if="!showScene && !showStream" class="mirror-join-stack">
      <!-- Sized by the wrapper, not by a class on the component: a child's root carries both scope ids at equal
           specificity, so styling it from here would be a stylesheet-order coin toss. The wrapper contributes
           exactly zero height on every browser we have no report against (no gap on the stack, no margin here —
           the advisory owns its own). -->
      <div class="mirror-join-advisory">
        <BrowserAdvisory />
        <!-- The GAMEPAD advisory shares this wrapper (and costs exactly nothing when it has nothing to say): a
             controller only works on the secure origins, and the moment to say so is BEFORE the player joins,
             while the host's other QR rows are still one screen away. Both own their own top margin, so the two
             stack correctly on the rare browser that earns both lines. -->
        <GamepadAdvisory />
      </div>
      <section v-if="showHostAccessNotice" class="mirror-access-notice" data-testid="host-access-notice" role="status">
        <h2>{{ t('hostAccess.title') }}</h2>
        <p>{{ t(hostAccessNoticeKey) }}</p>
      </section>
      <MirrorHostWaiting
        v-else-if="showHostWaiting"
        data-testid="mirror-status"
        :seat-name="urlSeatName"
        :message="joinNotice"
        :detail="joinNoticeDetail"
        @control-host="onControlHost"
      />
      <MirrorJoinPicker
        v-else
        data-testid="mirror-status"
        :mode="joinMode"
        :screen-title="joinInfo.screenTitle"
        :players="joinInfo.players"
        :pending-join-name="pendingName"
        :prefill-name="prefillName"
        :kicker="t('app.mirror')"
        :placeholder="joinPlaceholder"
        :transient="loadingState !== null"
        :progress="joinProgressNotice"
        :seat-notice="seatNoticeCopy"
        :message="joinNotice"
        :detail="joinNoticeDetail"
        @join="onSeatChosen"
      />
    </div>
    <!-- FIXED browser-space chrome. The picker has no game UI to scale with, so the SAME gear renders here at
         the top centre — one settings control, one place to look for it, joined or not. Fullscreen rides beside
         it exactly as it does in game (gear on the centre line, fullscreen to its right), so a phone can go
         full-bleed BEFORE joining rather than watching the picker under the browser chrome. FullscreenButton
         renders nothing at all where the Fullscreen API is unavailable/forbidden.
         In PORTRAIT this placement is kept once the game is up too, so the pair never jumps or shrinks
         at the moment the scene appears (see showFixedChrome). No pointer-event guard is needed here, unlike the
         in-stage wrappers: this chrome is a SIBLING of the letterboxed stage, and inputCapture's listeners are
         attached to the stage element itself, so a tap on these buttons is never seen by the mirror input path. -->
    <div v-if="showFixedChrome" class="mirror-chrome-gear">
      <SettingsGearButton compact />
    </div>
    <div v-if="showFixedChrome" class="mirror-chrome-fullscreen">
      <FullscreenButton compact />
      <IosInstallButton compact @open="iosInstallOpenTick++" />
    </div>
    <!-- Floating latency readout: the `?latency=1` harness path forces it on for the whole session; the settings
         panel's "Show overlay" checkbox is the viewer-facing switch (and keeps working with the panel closed). -->
    <LatencyOverlay v-if="latencyEnabled || mirrorSettings.latencyOverlay" :latency="latency" />
    <!-- REPRO RECORDER's REC pill: fixed browser-space chrome at the top LEFT, a sibling of the letterboxed
         stage so a press on MARKER/SAVE is never seen by inputCapture and never enters the recording. Rendered
         only while the recorder is armed, and only in a build that ships the tool (or a session that asked for
         it by URL — the support escape hatch). -->
    <ReproBadge v-if="showReproBadge" />
    <!-- Browser-only chrome: settings panel + dual (network / game) latency readout. Fixed in browser space
         (a sibling of the letterboxed stage), visible regardless of join state. -->
    <SettingsPanel :latency="latency" :direct-view="directView" :audio-unavailable="audioUnavailable"
      @audio-gesture="unlockAudioFromGesture" @stream-stills-change="onStreamStillsChange" />
    <!-- WS1: armed by the seat tap, and self-gating on "iOS Safari, not already a home-screen app, not already
         dismissed" — so it renders nothing at all on Android, on desktop, and in the installed app.
         `openRequest` is the re-open pill's manual channel (@/components/IosInstallButton.vue), which lives in
         the fullscreen slot above. -->
    <IosInstallOverlay
      :armed="iosInstallArmed"
      :open-request="iosInstallOpenTick"
      @close="iosInstallArmed = false"
    />
    <!-- WS3: only over the LIVE GAME (a portrait picker reads fine), and never when WS2's landscape lock was
         granted — the browser is holding the phone for us then. -->
    <PortraitNagOverlay :active="showScene || showStream" :suppressed="isOrientationLocked" />
  </main>
</template>

<style scoped>
.mirror-surface {
  position: relative;
}

/* CouchCoop's handover shells retain each view's layout while it is hidden. */
.mirror-scene-shell,
.mirror-stream-shell {
  position: absolute;
  inset: 0;
}

.mirror-stream-pending,
.mirror-scene-hidden {
  visibility: hidden;
  pointer-events: none;
}

/* The pre-join column: the WS4 advisory stacked directly above the picker panel, the pair centered as ONE grid
   item of `.game-surface`. 100% wide on purpose — the panel inside sizes itself `min(46rem, 76%)` against its
   containing block, so anything narrower here would silently shrink the picker that shipped before this. */
.mirror-join-stack {
  display: flex;
  flex-direction: column;
  align-items: center;
  width: 100%;
  min-width: 0;
}

/* Match the panel's own width (styles.css `.assignment-panel`, including its 720px breakpoint) so the advisory
   reads as part of the same card stack rather than as a page banner. CouchCoop's OWN join chrome, not
   @spirectl/godot-scene-web presentation DOM. */
.mirror-join-advisory {
  width: min(46rem, 76%);
}

@media (max-width: 720px) {
  .mirror-join-advisory {
    width: 84%;
  }
}

/* Positions the browser-client buttons in the design-space top bar of the mirror stage (1920px wide). The
   stage's scale transform carries them to the correct on-screen size and position. z-index:10 keeps them above
   game nodes. The game's TopBar keeps its natural layout (no shift). */
.mirror-topbar-btn {
  position: absolute;
  top: 0;
  z-index: 10;
}

/* The GEAR is the anchor: its 80px box is centred on the stage's exact horizontal middle. */
.mirror-topbar-gear {
  left: 50%;
  transform: translateX(-50%);
}

/* Fullscreen sits to the gear's RIGHT with a 12px design-px gap — the pair is intentionally NOT centred as a
   group, so widening the row (or dropping a button) never moves the settings gear off the middle.
   50% + half the gear (40px) + the gap (12px). */
.mirror-topbar-fullscreen {
  left: calc(50% + 52px);
}

/* Browser-space (FIXED) placement: same gear, top centre, unscaled. Used pre-join — where there is no game UI to
   scale with — and, once the game is up, in PORTRAIT, where the letterboxed stage would shrink and move it. Above
   the picker panel but below the settings dropdown's own chrome layer. */
.mirror-chrome-gear {
  position: fixed;
  top: 6px;
  left: 50%;
  transform: translateX(-50%);
  z-index: 2147483645;
}

/* Fullscreen to the gear's RIGHT, the same not-centred-as-a-pair idiom as the in-stage row: the gear keeps the
   exact centre line on every screen, joined or not. 50% + half the compact gear (22px) + a 6px gap. NO
   translateX — that is the gear's centring, and applying it here would slide this button back over it. */
.mirror-chrome-fullscreen {
  position: fixed;
  top: 6px;
  left: calc(50% + 28px);
  z-index: 2147483645;
}
</style>

<style scoped>
.mirror-access-notice { text-align: center; max-width: 42rem; margin: auto; padding: 2rem; }
</style>
