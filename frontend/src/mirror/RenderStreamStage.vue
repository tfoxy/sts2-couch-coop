<script setup lang="ts">
// "Use new renderer (Beta)" — the stage that shows the game through Scenewire's render-stream client: the
// game's own draw calls, replayed on one canvas. Couch chrome only; the protocol loop, the wasm and its teardown
// all belong to `@scenewire/render-stream-client`.
//
// What this component owns:
//   * the <canvas>: a W×1080 backing store, W being the seat's presentation width (`GRC_ROOT_SIZE=presentation:<W>x1080`,
//     the descriptor's `presentation`: at least 1920, sized for the squarest connected viewer),
//     CSS-fitted at the aspect of the last drawn frame, honouring the safe-area padding preference as MirrorView does;
//   * the client's lifetime: created and connected on mount, disposed on unmount (heap, socket, GL context);
//   * the loading line until the first drawn transaction, and "Reconnecting…" while the package backs off;
//   * the hidden tab: rAF stops by itself (so no credit returns and the hub stops publishing to us); after
//     60 s hidden the client is disposed outright, and a visible tab reconnects as a fresh join ON A NEW CANVAS:
//     the package's `dispose()` loses the canvas's WebGL context for good (`WEBGL_lose_context`), and a canvas keeps
//     that lost context, so a client given the old one connects and then draws nothing;
//   * `unauthorized` (the hub refused the token: the seat restarted with a new one): ask MirrorApp ONCE for the
//     seat's current descriptor (`refresh-endpoint`); a changed URL or token reconnects, otherwise the stream stops;
//   * the fallback: failures stop; a negotiated end retires the client while MirrorApp checks the host lifecycle;
//   * the extension modules: interactive stages install them once and update their settings and design width live;
//
// VIEW ONLY when `sendInput` is absent (the dev probe, a receive-only page). With `sendInput`, the stage also owns
// the input channel: pointer events over the canvas → the pointer mapping → the seat socket's `input` message
// (streamInput.ts: Scenewire's pointer capture behind couch's adapter); and the keyboard and gamepad
// (keyPadInput.ts: the same package's captures behind couch's adapter), on the same socket.
import { createTunnelRenderStreamTransport } from "@/tunnel/renderStreamTransport";
import { computed, nextTick, onBeforeUnmount, onMounted, ref, shallowRef, watch } from "vue";

import {
  createRenderStreamClient,
  type RenderStreamClient,
  type RenderStreamClientOptions,
  type RenderStreamCore,
  type RenderStreamEndpoint,
  type RenderStreamStats,
  type RenderStreamStatus,
  type TextureTranscoderOptions
} from "@scenewire/render-stream-client";
import type { RenderStreamWorkerClientOptions, WorkerRenderStreamClient } from "@scenewire/render-stream-client/worker";

import { translate as t } from "@/i18n";
import FullscreenButton from "@/components/FullscreenButton.vue";
import IosInstallButton from "@/components/IosInstallButton.vue";
import SettingsGearButton from "@/components/SettingsGearButton.vue";
import MirrorHandRaiseButton from "@/mirror/MirrorHandRaiseButton.vue";
import { effectiveRaiseHandCards } from "@/mirror/handRaiseUi";
import MirrorConfirmButton from "@/mirror/MirrorConfirmButton.vue";
import { confirmButtonReady, primeConfirmSprites } from "@/mirror/confirmTap";
import type { MirrorClient, MirrorInputMessage } from "@/mirror/mirrorClient";
import { clientCardsAck, createClientCardsAck } from "@/mirror/clientCardsAck";
import { composePacingObservers } from "@/mirror/composePacingObservers";
import { mirrorSettings } from "@/mirror/mirrorSettings";
import { streamChromeGeometry } from "@/mirror/streamChrome";
import { RENDER_STREAM_HIDDEN_DISPOSE_MS, renderStreamConnectionKey } from "@/mirror/renderStreamAvailability";
import { createKeyPadInput, type KeyPadInput } from "@/mirror/keyPadInput";
import { pageLatProbe, type LatStreamProbe } from "@/mirror/latProbe";
import { installRenderStreamRecordingHooks, renderStreamRecorderOptions } from "@/mirror/renderStreamRecord";
import { createStreamInput, type StreamInput } from "@/mirror/streamInput";
import { createClientStreamInputReader, createDirectStreamInputReader, type StreamInputReader } from "@/mirror/streamInputReader";
import { buildStreamExtensions } from "@/stream-ext/extensions";
import type { ClientCardsController } from "@/stream-ext/clientCards";
import type { StreamConfirmState } from "@/stream-ext/confirmTap";
import { HAND_PRESENCE_ID, type HandPresence } from "@/stream-ext/raisedHand";
import { RECEIVER_SETTINGS_ID, setup, type ReceiverInit, type ReceiverSettings } from "@/stream-ext/receiverSetup";

type WorkerOptions = RenderStreamWorkerClientOptions<ReceiverInit>;
type WorkerFactory = (options: WorkerOptions) => WorkerRenderStreamClient;

const props = withDefaults(defineProps<{
  endpoint: RenderStreamEndpoint;
  core: RenderStreamCore;
  textureTranscoder?: TextureTranscoderOptions;
  /** Injectable for specs; return a worker client when passed worker options. */
  createClient?: (options: RenderStreamClientOptions | WorkerOptions) => RenderStreamClient;
  /** The upstream input sender (the seat socket's `input` message); absent ⇒ the stage stays view-only. */
  sendInput?: (message: MirrorInputMessage) => string | null;
  onInputResult?: MirrorClient["onInputResult"];
  handTargets?: MirrorClient["handTargets"];
  /** A hidden stage can draw its first frame while the visible mirror still owns input. */
  inputEnabled?: boolean;
  /** Landscape chrome belongs to the visible picture; the pending stream must not duplicate the mirror's pair. */
  showChrome?: boolean;
  /**
   * The host-access generation the input belongs to (MirrorApp's `hostAccess.generation`). A new one retires the
   * pointer, keyboard and gamepad captures silently and starts fresh ones that ignore a button, finger or pad
   * control still held from before.
   */
  accessGeneration?: number;
  presentationEpoch?: number;
  presentationRevision?: number;
  streamSessionId?: string | null;
  presentationReady?: boolean;
  presentationWidth?: number;
  presentationHeight?: number;
  /** The app settles a negotiated stream's end against the host's current renderer state. */
  negotiated?: boolean;
  hiddenDisposeMs?: number;
  /** How long an `unauthorized` stream waits for the seat's current descriptor before it stops. */
  refreshTimeoutMs?: number;
}>(), {
  createClient: undefined,
  sendInput: undefined,
  onInputResult: undefined,
  inputEnabled: true,
  showChrome: false,
  accessGeneration: undefined,
  presentationEpoch: undefined,
  presentationReady: true,
  negotiated: false,
  hiddenDisposeMs: RENDER_STREAM_HIDDEN_DISPOSE_MS,
  refreshTimeoutMs: 10_000
});

const emit = defineEmits<{
  /** The stream stopped for good this session (`<reason>: <detail>`, or `ended`). */
  failed: [reason: string];
  /** A negotiated stream ended; the app must settle it against the host's current session. */
  ended: [];
  status: [status: RenderStreamStatus];
  /** The current stream negotiated flip-books, or that session has ended. */
  "flipbooks-ready": [ready: boolean];
  /** The current client was retired or created; its replacement must draw before owning input. */
  "frame-reset": [];
  /** The canvas has a measured box, so the app can hand over the landscape controls. */
  "chrome-ready": [];
  /** The stream drew its first frame: the join's "the browser displays the game" step. Once per client. */
  "first-frame": [];
  /** The hub refused our token: send the seat's current descriptor (a new `endpoint` prop), once. */
  "refresh-endpoint": [];
  "open-ios-install": [];
}>();

type Phase = "connecting" | "loading" | "streaming" | "reconnecting" | "suspended" | "failed";

const frameEl = ref<HTMLElement | null>(null);
const canvasEl = ref<HTMLCanvasElement | null>(null);
// Bumped whenever a client has been disposed and another may follow: the <canvas> is keyed on it, so every client gets
// a canvas whose WebGL context nobody has lost yet.
const canvasGeneration = ref(0);
const phase = ref<Phase>("connecting");
const handPresent = ref(false);
const handCovered = ref(false);
// Which carrier the open connection uses (`client.stats().carrier`, read when the session arrives): the stage's
// `data-stream-carrier`, so QA reads the carrier from the DOM instead of from CDP network events. Null while not
// streaming.
const carrier = ref<RenderStreamStats["carrier"]>(null);
const pacing = ref<RenderStreamStats["pacing"]>(null);
const pacingFallback = ref(false);
const receiverThread = ref<ReturnType<WorkerRenderStreamClient["receiverThread"]>>("main");
let client: RenderStreamClient | null = null;
let flipbooksReady = false;
let workerClient: WorkerRenderStreamClient | null = null;
let disposeWorkerBindings: (() => void) | undefined;
let streamProbe: LatStreamProbe | undefined;
const recorder = renderStreamRecorderOptions(typeof window !== "undefined" ? window.location.search : "");
let removeRecordingHooks: (() => void) | undefined;
// The pointer channel is created and disposed alongside the client (the canvas is re-keyed per client generation, so a
// fresh client gets a fresh capture on the fresh canvas), and recreated on a new access generation like the pair
// below. `streamInputEpoch` retires a replaced channel's sends the same way `keyPadEpoch` does.
let streamInput: StreamInput | null = null;
let streamInputEpoch = 0;
// A recreated pointer channel drives the mounted client's input controllers.
let inputReader: StreamInputReader | null = null;
let clientCards: ClientCardsController | null = null;
const inputAcks = clientCardsAck ?? createClientCardsAck();
// The keyboard and gamepad, created and disposed with the client like `streamInput` (unmount, the hidden dispose, an
// extension remount), and recreated on a new access generation. `keyPadEpoch` retires a replaced pair's sends: its
// releases on dispose belong to the old generation, which the host has already let go of.
let keyPadInput: KeyPadInput | null = null;
let keyPadEpoch = 0;
// CONFIRM TAP: reactive state from the current input reader drives the button.
const confirmState = shallowRef<StreamConfirmState | null>(null);
// Bumped when the canvas's CSS box moves or resizes (a resize, a rotation, the safe-area preference), so the confirm
// button's design-space stage is fitted to the picture again.
const layoutTick = ref(0);
let layoutObserver: ResizeObserver | null = null;
// The extension inputs for the current mount, including while the worker factory loads.
let mountedExtensionsKey: string | null = null;
let mountedHandTargets: MirrorClient["handTargets"] | undefined;
let hiddenTimer: ReturnType<typeof setTimeout> | null = null;
let stopped = false;
// Whether the current client has drawn a frame; replacements must report their own first frame.
const firstFrameReported = ref(false);
let clientEpoch = 0;
// The `unauthorized` refresh: asked at most once per stream (re-armed by a drawn frame), and while it is pending
// the descriptor the client was refused with and the timer that gives up on a new one.
let refreshAsked = false;
let refreshPending: { refused: RenderStreamEndpoint; timer: ReturnType<typeof setTimeout> } | null = null;

const UNAUTHORIZED = "live-connect-failed: unauthorized";

// Seed a fresh canvas from the descriptor. Scenewire owns its backing store after connect.
const displayedPresentation = shallowRef<[number, number]>(props.endpoint.presentation ?? [1920, 1080]);
const drawnStreamSessionId = ref<string | null>(null);
const displayedRevision = computed(() => {
  if (!firstFrameReported.value || !props.presentationReady) return null;
  // A replacement session can have the same size as the last drawn one.
  if (props.streamSessionId) {
    return drawnStreamSessionId.value === props.streamSessionId ? props.presentationRevision : null;
  }
  // A negotiated endpoint can supply dimensions before it has a capture session ID.
  const targetWidth = props.presentationWidth ?? props.endpoint.presentation?.[0] ?? 1920;
  const targetHeight = props.presentationHeight ?? props.endpoint.presentation?.[1] ?? 1080;
  const [width, height] = displayedPresentation.value;
  return width === targetWidth && height === targetHeight ? props.presentationRevision : null;
});
const inputAdmitted = computed(() => firstFrameReported.value && props.inputEnabled && props.presentationReady
  // A standalone capture has its own presentation, independent of the game's control socket.
  && (!props.negotiated || (!props.streamSessionId && props.presentationRevision === undefined)
    || displayedRevision.value === props.presentationRevision));
const boxStyle = computed(() => ({ "--render-stream-aspect": String(displayedPresentation.value[0] / displayedPresentation.value[1]) }));
const chromeGeometry = computed(() => {
  void layoutTick.value;
  const canvas = canvasEl.value;
  return canvas ? streamChromeGeometry(canvas.getBoundingClientRect(), displayedPresentation.value[0]) : null;
});
let chromeReadyReported = false;
watch(chromeGeometry, (geometry) => {
  if (geometry && !chromeReadyReported) {
    chromeReadyReported = true;
    emit("chrome-ready");
  }
}, { flush: "post" });
const chromeStyle = computed(() => {
  const geometry = chromeGeometry.value;
  if (!geometry) return null;
  const style = (rect: typeof geometry.gear) => ({
    left: `${rect.left}px`, top: `${rect.top}px`, transform: `scale(${geometry.scale})`
  });
  return { gear: style(geometry.gear), fullscreen: style(geometry.fullscreen) };
});

// Keep an already-open panel under the visible gear across the handover and later picture resizes.
watch([() => props.showChrome, () => mirrorSettings.panelOpen, chromeGeometry], ([shown, open, geometry]) => {
  if (shown && open && geometry) {
    mirrorSettings.panelAnchorTop = Math.round(geometry.gear.top + geometry.gear.height + 6);
  }
}, { flush: "post" });

const overlayText = computed(() => {
  switch (phase.value) {
    case "connecting": return t("loading.connecting");
    case "loading": return t("loading.loading");
    case "reconnecting": return t("loading.reconnecting");
    default: return null;
  }
});

// Shared buttons live in design pixels over the measured, letterboxed canvas. Stretch the design width so
// bottom-right anchors follow a widescreen seat's right edge, and clip the authored overhang at the picture edge.
const pictureStageStyle = computed(() => {
  void layoutTick.value;
  const rect = canvasEl.value?.getBoundingClientRect();
  if (!rect || rect.height <= 0) return null;
  const scale = rect.height / 1080;
  return {
    left: `${rect.left}px`,
    top: `${rect.top}px`,
    width: `${rect.width / scale}px`,
    height: "1080px",
    transform: `scale(${scale})`
  };
});
const confirmStageStyle = computed(() => pictureStageStyle.value && ({
  ...pictureStageStyle.value,
  // A canvas cannot interleave DOM chrome with its draw calls: sinking the layer behind it masks the button
  // while a game overlay covers its choice; the retained state restores it when that overlay closes.
  zIndex: confirmState.value?.belowOverlay ? "-1" : "1"
}));

const handRaiseStageStyle = computed(() => pictureStageStyle.value && ({
  ...pictureStageStyle.value,
  zIndex: "1",
  // The stream's dimmer cannot paint over DOM chrome; reproduce its darkening while the blocked target
  // leaves pointer events to the canvas below, just as the mirror's scene-ordered button does.
  filter: handCovered.value ? "brightness(0.15)" : undefined
}));

function commitConfirm(event: PointerEvent): void {
  streamInput?.commitConfirm(event);
}

function syncPacingStats(): void {
  const stats = client?.stats();
  pacing.value = stats?.pacing ?? null;
  pacingFallback.value = stats?.pacingFallback ?? false;
  mirrorSettings.streamPacingFallback = pacingFallback.value;
}

function setFlipbooksReady(ready: boolean): void {
  if (flipbooksReady === ready) return;
  flipbooksReady = ready;
  emit("flipbooks-ready", ready);
}

function onStatus(status: RenderStreamStatus): void {
  // The receiver emits streaming only after accepting the session and its requested grant.
  setFlipbooksReady(status.kind === "streaming");
  receiverThread.value = workerClient?.receiverThread() ?? "main";
  emit("status", status);
  carrier.value = status.kind === "streaming" ? client?.stats().carrier ?? null : null;
  syncPacingStats();
  switch (status.kind) {
    case "connecting":
      if (!firstFrameReported.value) phase.value = "connecting";
      break;
    case "streaming":
      // The session arrived first (`firstFrame: false`); the loading line stays up until something has drawn.
      if (status.firstFrame) phase.value = "streaming";
      else if (!firstFrameReported.value) phase.value = "loading";
      if (status.firstFrame) {
        refreshAsked = false;
        if (!firstFrameReported.value) {
          firstFrameReported.value = true;
          // Keep confirm-art extraction out of stream startup; two-step tap covers the load.
          if (confirmState.value && props.sendInput) void primeConfirmSprites();
          if (inputAdmitted.value && streamInput === null && keyPadInput === null) {
            attachStreamInput();
            attachKeyPad();
          }
          emit("first-frame");
        }
      } else {
        streamInput?.resetCardInput();
        if (workerClient) streamProbe?.reset();
      }
      break;
    case "reconnecting":
      streamInput?.resetCardInput();
      inputAcks.resetPending();
      inputAcks.resetFrames();
      phase.value = "reconnecting";
      break;
    case "failed":
      if (status.reason === "live-connect-failed" && status.detail === "unauthorized" && !refreshAsked && client) {
        askForCurrentDescriptor();
        break;
      }
      stop(`${status.reason}: ${status.detail}`);
      break;
    case "ended":
      if (!props.negotiated) stop("ended");
      else {
        clearRefresh();
        stopped = true;
        phase.value = "connecting";
        try {
          disposeClient();
        } finally {
          emit("ended");
        }
      }
      break;
  }
}

// The hub refused the token we were given. The seat may have restarted with a new one, so ask for its current
// descriptor once and wait for it (the `endpoint` watch below decides).
function askForCurrentDescriptor(): void {
  refreshAsked = true;
  phase.value = "connecting";
  refreshPending = {
    refused: props.endpoint,
    timer: setTimeout(() => {
      refreshPending = null;
      stop(UNAUTHORIZED);
    }, props.refreshTimeoutMs)
  };
  emit("refresh-endpoint");
}

function clearRefresh(): void {
  if (refreshPending !== null) {
    clearTimeout(refreshPending.timer);
    refreshPending = null;
  }
}

function stop(reason: string): void {
  if (stopped) return;
  clearRefresh();
  stopped = true;
  phase.value = "failed";
  // The fallback is emitted whatever the teardown does: this runs inside the client's own status callback, which
  // swallows a throw, so a dispose that threw here used to leave the stage on "failed" over a blank canvas with
  // MirrorApp never told.
  try {
    disposeClient();
  } finally {
    emit("failed", reason);
  }
}

function useWorkerClient(): boolean {
  // Browsers grant low-latency drawing only to a main-thread canvas.
  return mirrorSettings.streamReceiverWorker && !clientCardsAck && !mirrorSettings.streamLowLatencyCanvas;
}

const textureTranscoder = computed(() => mirrorSettings.streamCompressedTextures ? props.textureTranscoder : undefined);

// Tweens and texture encodings need a fresh hello, and context attributes need a fresh canvas.
function extensionsKey(): string {
  return [props.presentationEpoch, props.sendInput !== undefined,
    mirrorSettings.streamClientTweens, textureTranscoder.value?.wasmUrl, useWorkerClient(),
    mirrorSettings.streamLowLatencyCanvas, mirrorSettings.streamLowLatencyFloatBuffer].join("|");
}

function mountClient(): void {
  const canvas = canvasEl.value;
  if (!canvas || mountedExtensionsKey !== null || stopped) return;
  mountedExtensionsKey = extensionsKey();
  mountedHandTargets = props.handTargets;
  firstFrameReported.value = false;
  const epoch = ++clientEpoch;
  emit("frame-reset");
  if (epoch !== clientEpoch || stopped) return;
  if (!useWorkerClient()) {
    connectClient(canvas, epoch);
    return;
  }
  void import("@scenewire/render-stream-client/worker").then(({ createRenderStreamWorkerClient }) => {
    if (epoch === clientEpoch && !stopped && mountedExtensionsKey === extensionsKey()) {
      connectClient(canvas, epoch, createRenderStreamWorkerClient);
    }
  }, (error) => {
    if (epoch === clientEpoch && !stopped) receiverError(error);
  });
}

function receiverError(error: unknown): void {
  stop(`receiver-error: ${error instanceof Error ? error.message : String(error)}`);
}

function updateHandPresence(present: boolean, covered: boolean): void {
  handPresent.value = present;
  handCovered.value = covered;
}

function receiverSettings(): ReceiverSettings {
  return {
    raiseHandCards: effectiveRaiseHandCards.value,
    uiScaling: mirrorSettings.uiScaling,
    raiseHeldCard: mirrorSettings.raiseHeldCard,
    confirmTap: mirrorSettings.confirmTap,
    streamClientDecor: mirrorSettings.streamClientDecor,
    streamDecorFrozen: mirrorSettings.streamDecorFrozen,
    streamIntentsFrozen: mirrorSettings.streamIntentsFrozen,
    streamStaticBg: mirrorSettings.streamStaticBg,
    streamStaticBgMode: mirrorSettings.streamStaticBgMode
  };
}

function bindWorkerClient(current: WorkerRenderStreamClient, interactive: boolean): void {
  const reader = interactive ? createClientStreamInputReader(current) : null;
  inputReader = reader;
  confirmState.value = reader?.confirmTap?.state ?? null;
  const stopHand = interactive ? current.onPublished((id) => {
    if (id !== HAND_PRESENCE_ID) return;
    const presence = current.published<HandPresence>(id);
    updateHandPresence(presence?.present ?? false, presence?.covered ?? false);
  }) : undefined;
  // The worker starts from the initial snapshot. Send only the gate inputs that changed after that.
  const stopSettings = watch(receiverSettings, (next, previous) => {
    const changed = (Object.keys(next) as (keyof ReceiverSettings)[]).filter((key) => next[key] !== previous[key]);
    if (changed.length) current.control(RECEIVER_SETTINGS_ID, Object.fromEntries(changed.map((key) => [key, next[key]])));
  }, { flush: "sync" });
  disposeWorkerBindings = () => {
    stopSettings();
    stopHand?.();
    reader?.dispose();
  };
}

function connectClient(canvas: HTMLCanvasElement, epoch: number, createWorker?: WorkerFactory): void {
  // The seat can resize while the receiver loads. Seed the stage from the descriptor and let
  // the live session header size the receiver's backing store.
  const { presentation, ...clientEndpoint } = props.endpoint;
  displayedPresentation.value = presentation ?? [1920, 1080];
  const [designWidth, designHeight] = displayedPresentation.value;
  canvas.width = designWidth;
  canvas.height = designHeight;
  const interactive = props.sendInput !== undefined;
  const built = createWorker ? null : buildStreamExtensions({
    settings: mirrorSettings,
    presentationWidth: designWidth,
    interactive,
    clientFlipbooks: true,
    ...(clientCardsAck ? { frameOfSeq: clientCardsAck.frameOfSeq } : {}),
    handTargets: props.handTargets,
    raiseHandCards: () => effectiveRaiseHandCards.value,
    onHandPresent: updateHandPresence
  });
  confirmState.value = built?.confirmTap?.state ?? null;
  streamProbe = pageLatProbe?.stream(createWorker ? () => workerClient : undefined);
  const inputObserver: RenderStreamClientOptions["pacingObserver"] = interactive || clientCardsAck ? {
    onTransaction(info) {
      if (epoch !== clientEpoch || stopped) return;
      inputAcks.observer.onTransaction(info);
      streamInput?.streamTransaction();
    }
  } : undefined;
  const pacingObserver = streamProbe && inputObserver
    ? composePacingObservers(streamProbe.observer, inputObserver)
    : streamProbe?.observer ?? inputObserver;
  try {
    const options: RenderStreamClientOptions = {
      canvas,
      core: props.core,
      lowLatencyCanvas: mirrorSettings.streamLowLatencyCanvas,
      ...(mirrorSettings.streamLowLatencyFloatBuffer ? { lowLatencyContext: { drawingBuffer: "rgba16f" as const } } : {}),
      endpoint: clientEndpoint,
      ...(recorder ? { recorder } : {}),
      ...(mirrorSettings.streamClientTweens ? { clientTweens: true } : {}),
      ...(textureTranscoder.value ? { textureTranscoder: textureTranscoder.value } : {}),
      clientFlipbooks: true,
      // Size the budget to fit the host's curated list (12 atlas pages are about 250 MB raw RGBA, less when
      // block-compressed). Keep pages staged until a draw uses them to trade phone memory for faster first
      // appearance. A host with hints disabled sends nothing to preload.
      // Only negotiated streams have a curated list. A standalone hub can send plain hints for every texture.
      ...(props.negotiated ? { resourceHints: true, prefetchMaxInFlight: 1, prefetchBudgetBytes: 384 << 20 } : {}),
      // Pending textures stay omitted until a preview or full payload arrives.
      loadingPlaceholder: "preview",
      loadingPreview: { page: 64, region: 32 },
      ...(pacingObserver ? { pacingObserver } : undefined),
      pacing: mirrorSettings.streamPacing,
      staticShaders: mirrorSettings.streamShaderMode === "static",
      // Damage-limited redraw is exact; it pays on a weak GPU once shader time is pinned, so it follows
      // the static-shaders setting.
      damageRedraw: mirrorSettings.streamShaderMode === "static",
      staticParticles: mirrorSettings.streamParticleMode === "static",
      ...lowLatencyQaOptions(),
      carrier: mirrorSettings.renderStreamCarrier,
      transport: globalThis.__couchCoopTunnel
        ? createTunnelRenderStreamTransport(globalThis.__couchCoopTunnel) : undefined,
      onPresentation: (size, sessionId) => {
        if (epoch !== clientEpoch || stopped) return;
        displayedPresentation.value = size;
        drawnStreamSessionId.value = sessionId;
      },
      onStatus: (status) => { if (epoch === clientEpoch && !stopped) onStatus(status); }
    };
    if (createWorker) {
      const thread = options.transport || recorder ? "main" : "worker";
      const workerOptions: WorkerOptions = {
        ...options,
        receiverThread: thread,
        worker: () => new Worker(new URL("../stream-ext/streamWorker.ts", import.meta.url), { type: "module" }),
        setup,
        init: { settings: receiverSettings(), designWidth, interactive, clientFlipbooks: true, latProbe: !!streamProbe }
      };
      const current = props.createClient
        ? props.createClient(workerOptions) as WorkerRenderStreamClient
        : createWorker(workerOptions);
      workerClient = current;
      client = current;
      bindWorkerClient(current, interactive);
    } else if (built) {
      client = (props.createClient ?? createRenderStreamClient)({
        ...options,
        extensions: streamProbe ? [...built.extensions, streamProbe.extension] : built.extensions
      });
      inputReader = createDirectStreamInputReader(built, client);
      clientCards = built.clientCards;
    }
  } catch (error) {
    for (const extension of built?.extensions ?? []) extension.dispose?.();
    receiverError(error);
    return;
  }
  phase.value = "connecting";
  client?.connect();
  receiverThread.value = workerClient?.receiverThread() ?? "main";
}

// Send is `props.sendInput` read live (MirrorApp's per-generation sender, which drops anything while
// `hostAccess.allowed` is false), behind this channel's epoch: handing the prop over by value pinned the first
// generation's sender, so after any access-generation change every pointer event was dropped.
function streamInputSender(): MirrorClient["sendInput"] {
  const { presentationEpoch, presentationRevision } = props;
  return (message) => {
    if (!inputAdmitted.value || presentationEpoch !== props.presentationEpoch
      || presentationRevision !== props.presentationRevision) return null;
    noteLocalInput();
    return props.sendInput?.({ ...message,
      ...(presentationEpoch !== undefined ? { presentationEpoch } : {}),
      ...(presentationRevision !== undefined ? { presentationRevision } : {})
    }) ?? null;
  };
}

function attachStreamInput(): void {
  const canvas = canvasEl.value;
  if (!props.sendInput || canvas === null || client === null) return;
  const epoch = streamInputEpoch;
  const send = streamInputSender();
  streamInput = createStreamInput({
    stage: canvas,
    latProbe: streamProbe,
    clientCardsAck,
    frameOfSeq: inputAcks.frameOfSeq,
    ...(clientCards ? { clientCards } : {}),
    getClient: () => client,
    send: (message) => epoch === streamInputEpoch ? send(message) : null,
    tapToFocus: () => mirrorSettings.tapToFocus,
    reader: inputReader ?? undefined,
    raiseHeldCard: () => mirrorSettings.raiseHeldCard,
    raiseHandCards: () => effectiveRaiseHandCards.value,
    unfocusOnRelease: () => mirrorSettings.unfocusOnRelease,
    confirmTapEnabled: () => mirrorSettings.confirmTap,
    confirmButtonReady,
    moveFlush: moveFlushFromUrl()
  });
}

// The stream sends pointer motion at the end of the input event that produced it: on a phone whose page draws
// well below the display rate, waiting for the next animation frame delays every drag and targeting move by about
// a page frame, and the seat already merges back-to-back hovers. `?moveFlush=frame` restores frame batching for a
// comparison.
// Low-latency drawing gates animation frames on the GPU but never the frames that answer the viewer's own input:
// every pointer, key and pad message sent to the host opens the client's ungated window.
function noteLocalInput(): void {
  client?.noteLocalInput?.();
}

// QA-only URL switches for low-latency drawing measurements, never saved and absent from the panel:
// `?lowLatencyGate=1|0` turns the client's GPU-fence draw gate on or off (the client's default is off);
// `?measureGpuLag=1` reports per-draw GPU lag on a normal canvas too, so both modes can be compared on the same
// frames. `?damageRegionsMax=`, `?damageAreaMax=` and `?damageCallsMax=` (`off` = no limit) override the damage
// planner's partial-plan limits for A/B measurements; the pixels stay the same. `?lowLatencyAlpha=0|1` and
// `?lowLatencyBuffer=rgba8|srgb8a8|rgba16f` ask the low-latency canvas for an opaque context or another drawing-buffer
// format, for displays that corrupt a single-buffered canvas; `__renderStreamStats().lowLatencyContext` says what was
// granted.
function lowLatencyQaOptions(): Pick<
  RenderStreamClientOptions,
  "lowLatencyGate" | "measureGpuLag" | "damageLimits" | "lowLatencyContext"
> {
  try {
    const params = new URLSearchParams(window.location.search);
    const gate = params.get("lowLatencyGate");
    const limit = (key: string): number | undefined => {
      const raw = params.get(key);
      const value = raw === null ? Number.NaN : Number(raw);
      return Number.isFinite(value) && value > 0 ? value : undefined;
    };
    const regions = limit("damageRegionsMax");
    const area = limit("damageAreaMax");
    const calls = params.get("damageCallsMax") === "off" ? null : limit("damageCallsMax");
    const alpha = params.get("lowLatencyAlpha");
    const buffer = params.get("lowLatencyBuffer");
    const lowLatencyContext: NonNullable<RenderStreamClientOptions["lowLatencyContext"]> = {
      ...(alpha === "0" || alpha === "1" ? { alpha: alpha === "1" } : {}),
      ...(buffer === "rgba8" || buffer === "srgb8a8" || buffer === "rgba16f" ? { drawingBuffer: buffer } : {})
    };
    const damageLimits: NonNullable<RenderStreamClientOptions["damageLimits"]> = {
      ...(regions !== undefined ? { regionsMax: Math.round(regions) } : {}),
      ...(area !== undefined ? { areaMax: area } : {}),
      ...(calls !== undefined ? { callsMax: calls } : {})
    };
    return {
      ...(gate === "0" || gate === "1" ? { lowLatencyGate: gate === "1" } : {}),
      ...(params.get("measureGpuLag") === "1" ? { measureGpuLag: true } : {}),
      ...(Object.keys(damageLimits).length > 0 ? { damageLimits } : {}),
      ...(Object.keys(lowLatencyContext).length > 0 ? { lowLatencyContext } : {})
    };
  } catch {
    return {};
  }
}

function moveFlushFromUrl(): "frame" | "event" {
  try {
    return new URLSearchParams(window.location.search).get("moveFlush") === "frame" ? "frame" : "event";
  } catch {
    return "event";
  }
}

function detachStreamInput(silent: boolean): void {
  if (silent) streamInputEpoch += 1;
  streamInput?.dispose();
  streamInput = null;
}

// Send is `props.sendInput` read live (MirrorApp's per-generation sender, which drops anything while
// `hostAccess.allowed` is false), behind this pair's epoch.
function attachKeyPad(): void {
  if (!props.sendInput) return;
  const epoch = keyPadEpoch;
  const send = streamInputSender();
  keyPadInput = createKeyPadInput({
    send: (message) => {
      if (epoch !== keyPadEpoch) return;
      send(message);
    },
    keyboard: () => mirrorSettings.keyboard,
    gamepad: () => mirrorSettings.gamepad,
    neutralizeHeldOnStart: true,
    stage: canvasEl.value
  });
}

function detachKeyPad(silent: boolean): void {
  if (silent) keyPadEpoch += 1;
  keyPadInput?.dispose();
  keyPadInput = null;
}

function disposeClient(): void {
  clientEpoch += 1;
  setFlipbooksReady(false);
  firstFrameReported.value = false;
  drawnStreamSessionId.value = null;
  detachStreamInput(true);
  detachKeyPad(true);
  disposeWorkerBindings?.();
  disposeWorkerBindings = undefined;
  workerClient = null;
  receiverThread.value = "main";
  inputReader = null;
  clientCards = null;
  handPresent.value = false;
  handCovered.value = false;
  confirmState.value = null;
  mountedExtensionsKey = null;
  mountedHandTargets = undefined;
  carrier.value = null;
  pacing.value = null;
  pacingFallback.value = false;
  mirrorSettings.streamPacingFallback = false;
  const current = client;
  client = null;
  streamProbe = undefined;
  inputAcks.resetPending();
  inputAcks.resetFrames();
  if (current) {
    emit("frame-reset");
    canvasGeneration.value += 1;
    current.dispose();
  }
}

function clearHiddenTimer(): void {
  if (hiddenTimer !== null) {
    clearTimeout(hiddenTimer);
    hiddenTimer = null;
  }
}

// A hidden tab already stops publishing to us (no rAF ⇒ no credit). Past the grace the client goes entirely, and a
// visible tab is a fresh join, which is what lets the hub drop this connection's carried set meanwhile.
function onVisibilityChange(): void {
  if (document.visibilityState === "hidden") {
    if (mountedExtensionsKey !== null && hiddenTimer === null) {
      hiddenTimer = setTimeout(() => {
        hiddenTimer = null;
        disposeClient();
        phase.value = "suspended";
      }, props.hiddenDisposeMs);
    }
    return;
  }
  clearHiddenTimer();
  // After the key bump the fresh <canvas> exists only once Vue has rendered it.
  if (!client && !stopped) void nextTick(mountClient);
}

// Start a fresh client when its extensions or hello options change. Disposal loses the canvas context, so use a
// fresh canvas. A suspended stage builds from the current values when it next mounts.
function remountIfStale(): void {
  if (stopped || mountedExtensionsKey === null
    || (mountedExtensionsKey === extensionsKey() && mountedHandTargets === props.handTargets)) return;
  if (!client) canvasGeneration.value += 1;
  disposeClient();
  phase.value = "connecting";
  void nextTick(mountClient);
}

watch(extensionsKey, remountIfStale);
watch(() => props.handTargets, remountIfStale);
watch(() => props.sendInput || clientCardsAck ? props.onInputResult : undefined, (subscribe, _, onCleanup) => {
  inputAcks.resetPending();
  if (subscribe) onCleanup(subscribe((reply) => {
    inputAcks.receive(reply);
    clientCards?.inputResult(reply);
    streamInput?.inputResult(reply);
  }));
}, { immediate: true, flush: "sync" });
watch(() => mirrorSettings.streamPacing, (preset) => {
  client?.setPacing?.(preset);
  syncPacingStats();
});
watch(() => mirrorSettings.streamShaderMode, (mode) => {
  client?.setStaticShaders?.(mode === "static");
  client?.setDamageRedraw?.(mode === "static");
});
watch(() => mirrorSettings.streamParticleMode, (mode) => client?.setStaticParticles?.(mode === "static"));

watch([inputAdmitted, () => props.presentationRevision], ([enabled, revision], [, previousRevision]) => {
  if (!enabled || revision !== previousRevision) {
    detachStreamInput(true);
    detachKeyPad(true);
  }
  if (!enabled || !client || stopped) return;
  if (streamInput === null) attachStreamInput();
  if (keyPadInput === null) attachKeyPad();
});

// KEYBOARD + GAMEPAD settings: both captures read them live, so OFF already stops sending; the refresh releases what
// is held at the flip and restarts a parked pad poll when the setting comes back ON.
watch(
  () => [mirrorSettings.keyboard, mirrorSettings.gamepad] as const,
  () => keyPadInput?.refresh()
);

// A new access generation (the host lost access and got it back): the pointer channel and the pair from before are
// retired without a word, and the fresh ones ignore a mouse button, finger or pad control the player is still holding
// until it is released, so a press made before the resume never lands in the resumed game.
watch(() => props.accessGeneration, () => {
  if (streamInput !== null) {
    detachStreamInput(true);
    attachStreamInput();
  }
  if (keyPadInput !== null) {
    detachKeyPad(true);
    attachKeyPad();
  }
});

// A changed connection needs a fresh client. While an `unauthorized` refresh is pending, the next descriptor
// must carry a new credential before we retry.
watch(() => props.endpoint, (endpoint, previous) => {
  if (refreshPending !== null) {
    const refused = refreshPending.refused;
    clearRefresh();
    if (endpoint.url === refused.url && endpoint.token === refused.token) {
      stop(UNAUTHORIZED);
      return;
    }
  } else if (renderStreamConnectionKey(endpoint) === renderStreamConnectionKey(previous)) return;
  // A replacement owns new callbacks and captures even when only its token or carrier changed.
  disposeClient();
  phase.value = "connecting";
  void nextTick(mountClient);
});

function bumpLayout(): void {
  layoutTick.value += 1;
}

watch([displayedPresentation, () => mirrorSettings.safeAreaPaddingEnabled], bumpLayout, { flush: "post" });
watch(canvasEl, (canvas, previous) => {
  if (previous) layoutObserver?.unobserve(previous);
  if (canvas) layoutObserver?.observe(canvas);
}, { flush: "post" });

// `window.__renderStreamStats()` reads the mounted stage's client counters (applies/s, carrier, …) on
// a real page, where the component's own `stats()` is out of reach. Installed while mounted; removed only if it is
// still this stage's.
type StageStats = RenderStreamStats & {
  receiverThread: ReturnType<WorkerRenderStreamClient["receiverThread"]>;
  fallbackReason: ReturnType<WorkerRenderStreamClient["fallbackReason"]>;
  workerSkipped?: "clientCards" | "lowLatencyCanvas";
};
type StatsSeam = { __renderStreamStats?: () => Readonly<StageStats> };
const statsSeam = (): Readonly<StageStats> => ({
  ...readStats(),
  receiverThread: workerClient?.receiverThread() ?? "main",
  fallbackReason: workerClient?.fallbackReason() ?? null,
  ...(clientCardsAck ? { workerSkipped: "clientCards" as const }
    : mirrorSettings.streamReceiverWorker && mirrorSettings.streamLowLatencyCanvas
      ? { workerSkipped: "lowLatencyCanvas" as const } : {})
});

onMounted(() => {
  if (typeof window !== "undefined") (window as unknown as StatsSeam).__renderStreamStats = statsSeam;
  if (recorder) removeRecordingHooks = installRenderStreamRecordingHooks(() => client?.recording() ?? null);
  document.addEventListener("visibilitychange", onVisibilityChange);
  window.addEventListener("resize", bumpLayout);
  window.addEventListener("orientationchange", bumpLayout);
  if (typeof ResizeObserver !== "undefined" && frameEl.value !== null) {
    layoutObserver = new ResizeObserver(bumpLayout);
    layoutObserver.observe(frameEl.value);
    if (canvasEl.value) layoutObserver.observe(canvasEl.value);
  }
  bumpLayout();
  if (document.visibilityState === "hidden") {
    // Mounted in a background tab: wait to be seen rather than pay for a full join nobody watches.
    phase.value = "suspended";
    return;
  }
  mountClient();
});

onBeforeUnmount(() => {
  removeRecordingHooks?.();
  if (typeof window !== "undefined" && (window as unknown as StatsSeam).__renderStreamStats === statsSeam) {
    delete (window as unknown as StatsSeam).__renderStreamStats;
  }
  document.removeEventListener("visibilitychange", onVisibilityChange);
  window.removeEventListener("resize", bumpLayout);
  window.removeEventListener("orientationchange", bumpLayout);
  layoutObserver?.disconnect();
  layoutObserver = null;
  clearHiddenTimer();
  clearRefresh();
  stopped = true;
  disposeClient();
});

/** The client's cheap counters (applies/s, credit RTT, heap, carrier); zeros while no client is mounted. */
function readStats(): Readonly<RenderStreamStats> {
  return client?.stats() ?? { applied: 0, appliesPerSec: 0, creditRttMsP50: null, heapBytes: 0, carrier: null };
}

defineExpose({
  stats: readStats,
  phase
});
</script>

<template>
  <div
    ref="frameEl"
    class="render-stream-frame"
    :class="{ 'render-stream-frame-safe-area': mirrorSettings.safeAreaPaddingEnabled }"
    data-testid="render-stream-stage"
    :data-stream-phase="phase"
    :data-receiver-thread="receiverThread"
    :data-low-latency-canvas="mirrorSettings.streamLowLatencyCanvas ? 'on' : 'off'"
    :data-stream-carrier="carrier ?? undefined"
    :data-stream-pacing="pacing ?? undefined"
    :data-stream-pacing-fallback="pacingFallback"
  >
    <div class="render-stream-box" :style="boxStyle">
      <canvas
        :key="canvasGeneration"
        ref="canvasEl"
        class="render-stream-canvas"
        data-testid="render-stream-canvas"
      />
    </div>
    <template v-if="showChrome">
      <div
        class="render-stream-chrome render-stream-gear"
        :style="chromeStyle?.gear ?? { visibility: 'hidden' }"
        @pointermove.stop
        @pointerdown.stop
        @pointerup.stop
        @pointercancel.stop
        @click.stop
      >
        <SettingsGearButton />
      </div>
      <div
        class="render-stream-chrome render-stream-fullscreen"
        :style="chromeStyle?.fullscreen ?? { visibility: 'hidden' }"
        @pointermove.stop
        @pointerdown.stop
        @pointerup.stop
        @pointercancel.stop
        @click.stop
      >
        <FullscreenButton />
        <IosInstallButton @open="emit('open-ios-install')" />
      </div>
    </template>
    <p v-if="overlayText" class="render-stream-status" role="status" data-testid="render-stream-status">{{ overlayText }}</p>
    <div
      v-if="handPresent && inputEnabled && sendInput"
      class="render-stream-hand-raise-stage"
      data-testid="render-stream-hand-raise-stage"
      :style="handRaiseStageStyle ?? { visibility: 'hidden' }"
    >
      <MirrorHandRaiseButton :stream-hand-present="handPresent" :stream-covered="handCovered" />
    </div>
    <div
      v-if="confirmState && inputEnabled && sendInput"
      class="render-stream-confirm-stage"
      data-testid="render-stream-confirm-stage"
      :style="confirmStageStyle ?? { visibility: 'hidden' }"
    >
      <MirrorConfirmButton :state="confirmState" :commit="commitConfirm" />
    </div>
  </div>
</template>

<style scoped>
/* Couch's own chrome around the stream: the same full-bleed black frame as MirrorView's `.mirror-frame`, with the
   same safe-area inset when that preference is on. */
.render-stream-frame {
  position: absolute;
  inset: 0;
  overflow: hidden;
  background: #000;
}

.render-stream-frame-safe-area {
  inset:
    var(--surface-inset-top, 0px) var(--surface-inset-right, 0px)
    var(--surface-inset-bottom, 0px) var(--surface-inset-left, 0px);
}

/* Letterboxed at the seat's current presentation aspect (at least 16:9, shared by all connected viewers): the
   largest such box inside the frame, centred. */
.render-stream-box {
  position: absolute;
  inset: 0;
  container-type: size;
  display: flex;
  align-items: center;
  justify-content: center;
}

.render-stream-canvas {
  display: block;
  /* The canvas is a game surface driven by pointer events, so it must keep all touches from browser pan/zoom.
     .game-surface's `touch-action: manipulation` still allows panning, so without this a phone drag past the slop
     arrives as `pointercancel`; and a long press must not start a text selection. MirrorView's stage does the same. */
  touch-action: none;
  user-select: none;
  -webkit-user-select: none;
  width: min(100cqw, calc(100cqh * var(--render-stream-aspect, 1.7777778)));
  height: min(100cqh, calc(100cqw / var(--render-stream-aspect, 1.7777778)));
}

.render-stream-status {
  position: absolute;
  left: 50%;
  top: 50%;
  margin: 0;
  transform: translate(-50%, -50%);
  color: rgba(255, 255, 255, 0.75);
  font-family: system-ui, -apple-system, "Segoe UI", sans-serif;
  font-size: 15px;
  pointer-events: none;
}

/* The same 80px controls as the mirror's top bar, scaled from the measured canvas rather than the viewport. */
.render-stream-chrome {
  position: fixed;
  display: flex;
  z-index: 10;
  transform-origin: top left;
}

/* Couch's own design-space layers, clipped and scaled to the stream picture. Controls opt into input. */
.render-stream-confirm-stage,
.render-stream-hand-raise-stage {
  position: fixed;
  transform-origin: top left;
  overflow: hidden;
  pointer-events: none;
}
</style>
