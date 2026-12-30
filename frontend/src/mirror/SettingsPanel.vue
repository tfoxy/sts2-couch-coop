<script setup lang="ts">
import { computed, onBeforeUnmount, ref, watch, type WritableComputedRef } from "vue";
import { translate as t } from "@/i18n";
import { useSafeArea } from "@/composables/useSafeArea";

import { REPRO_UI_ENABLED } from "@/mirror/buildFlags";
import type { MirrorLatency } from "@/mirror/mirrorClient";
import SettingsHelpTip from "@/mirror/SettingsHelpTip.vue";
import { hostBase } from "@/join/hostBase";
import { applyViewerStage, applyViewerTextMethod, rendererRuntimeStatus } from "@/mirror/rendererComparison";
import { setComparisonStageBackend } from "@/mirror/rendererFactory";
import { IMPLEMENTED_RUST_TEXT_METHODS } from "@/mirror/renderer/stage/textMethods";
import {
  EFFECT_MODES,
  STREAM_PARTICLE_MODES,
  STREAM_PACING_MODES,
  STREAM_SHADER_MODES,
  TEXT_METHODS,
  effectivePanelSetting,
  mirrorSettings,
  persistMirrorSetting,
  QUALITY_CHOICES,
  REFRESH_RATE_MAX,
  REFRESH_RATE_MIN,
  REFRESH_RATE_STEP,
  streamRendererActive,
  type EffectMode,
  type TextMethod,
  type MirrorSettings,
  type PersistedSettingKey,
  type QualityChoice,
  type StreamPacing,
  type StreamForcedKey
} from "@/mirror/mirrorSettings";
import { SEAT_SETTING_FIELDS } from "@/mirror/seatSettings";
import {
  renderStreamAvailability,
  renderStreamContext,
  renderStreamCoreCause,
  renderStreamChoosable,
  retryRenderStream,
  syncRuntimeRenderer,
  type RenderStreamCoreCause,
  type RenderStreamUnavailableReason
} from "@/mirror/renderStreamAvailability";
import { applyQualityChoice } from "@/mirror/qualityPreset";
import { detectedRenderQualityTier, type RenderQualityTier } from "@/render/quality";

// Panel labels for the per-viewer effect modes (Dynamic / ½ / ¼ / Static / Off), in EFFECT_MODES order.
const EFFECT_MODE_LABELS: Record<EffectMode, "settings.dynamic" | "settings.dynamicHalf" | "settings.dynamicQuarter" | "settings.static" | "settings.off"> = {
  dynamic: "settings.dynamic",
  "dynamic-half": "settings.dynamicHalf",
  "dynamic-quarter": "settings.dynamicQuarter",
  static: "settings.static",
  off: "settings.off"
};

// Panel labels for the quality ladder. One word per rung, matching the ids and the `?quality=` values exactly —
// High / Medium / Low / Very low / Minimum — so a player and a support log are naming the same thing.
const QUALITY_TIER_LABELS: Record<RenderQualityTier, import("@/i18n").MessageKey> = {
  high: "settings.qualityHigh",
  medium: "settings.qualityMedium",
  low: "settings.qualityLow",
  "very-low": "settings.qualityVeryLow",
  minimum: "settings.qualityMinimum"
};

// The mirror's OWN chrome (NOT a game-scene element): the settings DROPDOWN, hanging from the gear button at the
// top centre (@/components/SettingsGearButton, mounted by MirrorApp — in-game inside the scaled stage so it lands
// in the game's TopBar, on the picker as browser-space chrome). The panel itself is always browser-space fixed
// (outside the scaled 1920x1080 stage) so its text never scales with the game; it hangs from the pressed button's
// measured bottom edge (`panelAnchorTop`) and scrolls within whatever height is left below it.
//
// Splits into CLIENT render toggles (applied purely here) and SERVER settings (sent to the game instance this
// viewer's connection is served by, via the `settings` channel — MirrorApp watches the store and forwards them).
// The latency readout shows both the network RTT and the game end-to-end RTT (measured only while this panel is
// open).
//
// EVERY row explains itself through a "?" tip (SettingsHelpTip) instead of the permanent note paragraphs this
// panel used to carry: those covered fewer than half the rows and were a large share of the panel's HEIGHT, which
// on a phone pushed the bottom of the dropdown off the screen. One always-on note survives — the "Host
// performance" one — because what those three checkboxes DO changes with `directView`, and a viewer must not have
// to open a tip to discover they are freezing the host's own screen.
//
// `directView` = this viewer has no per-seat headless instance; they are watching the HOST's own game in place (a
// singleplayer run, or the [Host] row). Defaults false so a bare `mount(SettingsPanel)` (and any caller that
// predates the prop) reads as the headless case.
const props = withDefaults(
  defineProps<{
    latency: MirrorLatency;
    directView?: boolean;
    audioUnavailable?: boolean;
  }>(),
  {
    directView: false,
    audioUnavailable: false
  }
);
const emit = defineEmits<{ audioGesture: []; streamStillsChange: []; refreshRatePreset: [] }>();

const settings = mirrorSettings;
const { hasSafeArea } = useSafeArea();
const canvasActive = computed(() => settings.runtimeStage === "canvas");
// "Use new renderer (Beta)" is drawing: every row it does not support yet is disabled and shows its forced value
// (mirrorSettings' STREAM_RENDER_OVERRIDES), and Stage is disabled on its saved value.
const streamActive = computed(() => streamRendererActive(settings));
const availableTextMethods = computed(() => TEXT_METHODS.filter((method) => method.available({ implemented: IMPLEMENTED_RUST_TEXT_METHODS })));
const failureReason = computed(() => settings.stage === "canvas" && rendererRuntimeStatus.requested.backend === "canvas" &&
  rendererRuntimeStatus.phase === "failed" ? rendererRuntimeStatus.reason : null);
const audioUsesHttp = computed(() => hostBase().startsWith("http://"));
const audioHelpText = computed(() => `${t("settings.help.audio")}${audioUsesHttp.value ? t("settings.help.audioHttp") : ""}`);

// The checkbox always reflects the saved choice. MirrorApp requests it on the joined seat socket;
// a saved choice can be switched off if this device can no longer draw. A host refusal disables the control.
const NEW_RENDERER_REASON_KEYS: Record<RenderStreamUnavailableReason, import("@/i18n").MessageKey> = {
  // Refined by its cause below (CORE_CAUSE_KEYS); this is the load-failure sentence.
  "core-build": "settings.newRendererCoreLoadFailed",
  "no-webgl2": "settings.newRendererNoWebgl2",
  "host-view": "settings.newRendererHostView",
  "host-update": "settings.newRendererHostUpdate",
  "host-unavailable": "settings.newRendererHostUnavailable",
  "needs-proxy": "settings.newRendererNeedsProxy",
  // Refined below for a choosable stream before a join.
  "not-streaming": "settings.newRendererNoCapture"
};
// `core-build` says what is wrong with the core and, for a dev build, what fixes it. A release always carries a
// verified core (scripts/verify-release-archive.sh), so a player only ever sees the load failure.
const CORE_CAUSE_KEYS: Record<RenderStreamCoreCause, import("@/i18n").MessageKey> = {
  missing: "settings.newRendererCoreMissing",
  stale: "settings.newRendererCoreStale",
  unverified: "settings.newRendererCoreUnverified",
  "load-failed": "settings.newRendererCoreLoadFailed"
};
const newRenderer = computed<boolean>({
  get: () => settings.renderer === "stream",
  set: (on) => {
    if (on && !renderStreamChoosable.value) return;
    settings.renderer = on ? "stream" : "mirror";
    persistMirrorSetting("renderer", settings.renderer);
    // A deliberate switch is a fresh start: forget this session's stop, then derive what renders.
    renderStreamContext.stopped = null;
    syncRuntimeRenderer(settings);
  }
});
const newRendererDisabled = computed(() => renderStreamAvailability.value.reason === "host-unavailable"
  || (!renderStreamChoosable.value && settings.renderer !== "stream"));
const newRendererReason = computed(() => {
  const reason = renderStreamAvailability.value.reason;
  if (reason === "host-unavailable") {
    switch (renderStreamContext.hostUnavailableReason) {
      case "no-matching-record":
      case "operator-record-mismatch": return t("settings.newRendererGameUnsupported");
      case "no-capture":
      case "os-unsupported":
      case "library-validation":
      case "library-missing": return t("settings.newRendererComputerUnavailable");
      default: return t("settings.newRendererHostUnavailable");
    }
  }
  if (renderStreamContext.stopped) return null;
  if (settings.renderer === "stream" && !renderStreamContext.returningToMirror
    && (renderStreamContext.rendererState?.state === "arming"
    || (renderStreamContext.sessionEndpoint !== null && !renderStreamContext.firstFrame))) {
    return t("settings.newRendererSwitching");
  }
  if (reason === null) return null;
  if (reason === "core-build") return t(CORE_CAUSE_KEYS[renderStreamCoreCause.value ?? "load-failed"]);
  if (reason === "not-streaming") {
    if (renderStreamContext.seatJoined && renderStreamChoosable.value) return null;
    // Before a join: the choice applies when this viewer joins, or this host cannot stream at all.
    return t(renderStreamChoosable.value ? "settings.newRendererAppliesOnJoin" : "settings.newRendererNoCapture");
  }
  return t(NEW_RENDERER_REASON_KEYS[reason]);
});
const newRendererStopped = computed(() => settings.renderer === "stream"
  && renderStreamAvailability.value.reason !== "host-unavailable" ? renderStreamContext.stopped : null);

function selectStage(value: "dom" | "canvas"): void {
  if (streamActive.value) return;
  settings.stage = value;
  settings.runtimeStage = value;
  persistMirrorSetting("stage", value);
  setComparisonStageBackend(value);
  applyViewerStage(value);
}

const stage = computed<"dom" | "canvas">({ get: () => settings.stage, set: selectStage });

function retryCanvas(): void { selectStage("canvas"); }

function unlockAudioOnClick(event: MouseEvent): void {
  const input = event.currentTarget as HTMLInputElement | null;
  if (!input) return;
  // The trusted click itself is the unlock gesture. Read the checkbox's pre-activation value so the
  // preference and AudioContext update in this gesture; let the browser complete the checkbox action.
  audio.value = input.checked;
  if (input.checked) emit("audioGesture");
}

// A two-way binding for a SAVED field: writes the store (as v-model always did) and remembers the new value for
// the next page load. Deliberately a computed SETTER rather than a `@change` handler or a watch on the store: the
// setter runs only when a control in THIS panel is operated, which is exactly the "explicit user change" rule the
// storage layer wants. A store mutation from anywhere else — the host's reported refresh rate, a URL override,
// the per-connection freeze seeding — must never be mistaken for a preference.
function bind<K extends PersistedSettingKey>(key: K): WritableComputedRef<MirrorSettings[K]> {
  return computed({
    get: () => settings[key],
    set: (value) => {
      settings[key] = value;
      persistMirrorSetting(key, value);
    }
  });
}

// THE QUALITY ROW is not a plain `bind`: picking a rung also writes the three rows it implies (qualityPreset),
// each saved through the same per-field write `bind` uses. Reading it back is still just the store, so a viewer
// who then changes one of those rows sees the quality they picked stay put — it is this device's tier, not a
// summary of the rows.
const quality = computed<QualityChoice>({
  get: () => effectivePanelSetting(settings, "quality"),
  set: (value) => { if (!canvasActive.value && !streamActive.value) applyQualityChoice(settings, value); }
});

// The rung auto-detection makes of THIS device, for the Auto entry's label ("Auto (Medium)"). Read once —
// `detectedRenderQualityTier` is memoized and the device's signals don't change mid-session.
const detectedTier = detectedRenderQualityTier();

function qualityLabel(choice: QualityChoice): string {
  return choice === "auto"
    ? t("settings.qualityAuto", { tier: t(QUALITY_TIER_LABELS[detectedTier]) })
    : t(QUALITY_TIER_LABELS[choice]);
}

// The render rows the Rust canvas (and the new renderer) force: the effective value is shown, a write is refused.
const renderBlocked = computed(() => canvasActive.value || streamActive.value);
const streamReceiverWorker = bind("streamReceiverWorker");
const streamLowLatencyCanvas = bind("streamLowLatencyCanvas");
const streamLowLatencyFloatBuffer = bind("streamLowLatencyFloatBuffer");
const streamPacing = computed<StreamPacing>({
  get: () => settings.streamPacing,
  set: (value) => {
    settings.streamPacing = value;
    persistMirrorSetting("streamPacing", value);
  }
});
const shaderMode = computed<EffectMode>({
  get: () => effectivePanelSetting(settings, "shaderMode"),
  set: (value) => {
    if (streamActive.value) {
      if (value !== "dynamic" && value !== "static") return;
      settings.streamShaderMode = value;
      persistMirrorSetting("streamShaderMode", value);
    } else if (!canvasActive.value) {
      settings.shaderMode = value;
      persistMirrorSetting("shaderMode", value);
    }
  }
});
const particleMode = computed<EffectMode>({
  get: () => effectivePanelSetting(settings, "particleMode"),
  set: (value) => {
    if (streamActive.value) {
      if (value !== "dynamic" && value !== "static") return;
      settings.streamParticleMode = value;
      persistMirrorSetting("streamParticleMode", value);
    } else if (!canvasActive.value) {
      settings.particleMode = value;
      persistMirrorSetting("particleMode", value);
    }
  }
});
const staticBgEnabled = computed<boolean>({
  get: () => effectivePanelSetting(settings, "staticBgEnabled"),
  set: (value) => {
    if (streamActive.value) {
      settings.streamStaticBg = value;
      persistMirrorSetting("streamStaticBg", value);
    } else if (!canvasActive.value) {
      settings.staticBgEnabled = value;
      persistMirrorSetting("staticBgEnabled", value);
    }
  }
});
const streamStaticBgMode = computed<MirrorSettings["streamStaticBgMode"]>({
  get: () => settings.streamStaticBgMode,
  set: (value) => {
    settings.streamStaticBgMode = value;
    persistMirrorSetting("streamStaticBgMode", value);
  }
});
const streamCompressedTextures = bind("streamCompressedTextures");
const textMethod = computed<TextMethod>({
  get: () => settings.textMethod,
  set: (value) => {
    if (value === settings.textMethod || !availableTextMethods.value.some((method) => method.id === value)) return;
    settings.textMethod = value;
    persistMirrorSetting("textMethod", value);
    applyViewerTextMethod();
  }
});
// `bind` for a row the new renderer may force: it SHOWS the forced value while the stream draws and refuses the
// write, so nothing the viewer saved is touched (un-checking the beta shows it again). `persist` is false for the
// host-truth freezes, which are never saved.
function forcedBind<K extends StreamForcedKey>(key: K, persist = true): WritableComputedRef<MirrorSettings[K]> {
  return computed({
    get: () => effectivePanelSetting(settings, key),
    set: (value) => {
      if (streamActive.value) return;
      settings[key] = value;
      if (persist) persistMirrorSetting(key as K & PersistedSettingKey, value as MirrorSettings[K & PersistedSettingKey]);
    }
  });
}

// Widescreen stretch updates the active stream's requested width. A shared seat uses its squarest viewer
// (at least 16:9), re-arming capture when that width changes.
const stretchEnabled = bind(SEAT_SETTING_FIELDS.stretch.field);
const safeAreaPaddingEnabled = bind("safeAreaPaddingEnabled");
// Raise held card and Un-focus on release run as the held-card stream-ext module plus the input channel's peek /
// drag gesture, so they are the viewer's under the new renderer too.
const raiseHeldCard = bind("raiseHeldCard");
const unfocusOnRelease = bind("unfocusOnRelease");
// Tap to focus is the viewer's under the new renderer too. The input channel implements the touch two-step
// on the hit item's identity, so the saved value chooses whether a touch tap focuses first or plays immediately.
const tapToFocus = bind("tapToFocus");
// Confirm tap runs as the confirm-tap stream-ext module plus the input channel's confirm gesture (a DOM button).
const confirmTap = bind("confirmTap");
// Raise hand cards and Readability scaling run as render-stream extension modules under the new renderer, so
// they are the viewer's there too — their saved value chooses whether the module attaches.
const raiseHandCards = bind("raiseHandCards");
const uiScaling = bind("uiScaling");
const backstopOcclusion = forcedBind("backstopOcclusion");
const refreshRate = bind(SEAT_SETTING_FIELDS.refresh_rate.field);
const tweenReplay = computed<boolean>({
  get: () => effectivePanelSetting(settings, "tweenReplay"),
  set: (value) => {
    const key = streamActive.value ? "streamClientTweens" : "tweenReplay";
    settings[key] = value;
    persistMirrorSetting(key, value);
  }
});
const latencyOverlay = bind("latencyOverlay");
const audio = bind("audio");
const audioUnavailable = computed(() => props.audioUnavailable);
const reproRecorder = forcedBind("reproRecorder");
const freezeParticles = forcedBind("freezeParticles", false);
const freezeSpines = computed<boolean>({
  get: () => effectivePanelSetting(settings, "freezeSpines"),
  set: (value) => {
    if (streamActive.value) {
      settings.streamFreezeSpines = value;
      settings.streamStillsPreference = value;
      persistMirrorSetting("streamStillsPreference", value);
      emit("streamStillsChange");
    } else settings.freezeSpines = value;
  }
});
const freezeDecor = computed<boolean>({
  get: () => effectivePanelSetting(settings, "freezeDecor"),
  set: (value) => {
    if (streamActive.value) {
      settings.streamClientDecor = value;
      persistMirrorSetting("streamClientDecor", value);
    } else settings.freezeDecor = value;
  }
});

// Whether THIS BUILD ships the repro recorder's row at all (buildFlags). A published build sets
// `VITE_REPRO_UI=off` and the row below — and its help tip — are compiled out, because a developer tool in an end
// user's settings panel is a support question waiting to happen. The flag is a module constant, so the `v-if` is
// a constant branch a production build can fold away.
const reproUiEnabled = REPRO_UI_ENABLED;

// Hang the dropdown off the gear that was pressed, and let it use the rest of the viewport (scrolling inside).
const panelStyle = computed(() => ({
  top: `${settings.panelAnchorTop}px`,
  maxHeight: `calc(100vh - ${settings.panelAnchorTop + 12}px)`
}));

const TARGET_MS = 50;

function fmt(value: number | null): string {
  return value === null ? "—" : `${Math.round(value)}ms`;
}

// Quick-pick refresh rates: the headless DEFAULT (24 — never changed on load) plus the smoother steps, up to the
// slider's 60 ceiling (the host applies it verbatim as Engine.MaxFps; the native panel's presets already match).
// The slider still covers the full 4..60 range for fine tuning; these are the one-tap common points (an opt-in
// lever — nothing here alters the default until the viewer taps).
const REFRESH_PRESETS = [24, 30, 40, 60] as const;

const networkOk = computed(() => props.latency.p95 !== null && props.latency.p95 <= TARGET_MS);
// "Game (end-to-end)" times the old renderer's main-thread ping echo, which says nothing about how fast the stream's
// own frames arrive, so its row reads "—" while the new renderer draws.
const hasGame = computed(() => props.latency.gameCount > 0 && !streamActive.value);

// The "Host performance" section acts on whichever game serves this connection, and that changes what the freezes
// MEAN: on a per-seat headless instance nobody is looking at the frozen animation (the browser re-runs it), while
// under direct view the frozen game is the one on the host's TV.
const hostPerfNote = computed(() =>
  props.directView
    ? t("settings.hostOwn") : t(streamActive.value ? "settings.hostStream" : "settings.hostHeadless")
);

// ---------------------------------------------------------------------------------------------------------
// Row help ("?" tips)
// ---------------------------------------------------------------------------------------------------------

type HelpId =
  | "newRenderer"
  | "stage"
  | "textMethod"
  | "quality"
  | "shaders"
  | "particles"
  | "streamCompressedTextures"
  | "staticBg"
  | "streamStaticBgMode"
  | "stretch"
  | "safeAreaPadding"
  | "raiseCard"
  | "unfocus"
  | "tapFocus"
  | "confirmTap"
  | "raiseHand"
  | "uiScaling"
  | "backstop"
  | "repro"
  | "streamPacing"
  | "streamReceiverWorker"
  | "streamLowLatencyCanvas"
  | "streamLowLatencyFloatBuffer"
  | "refreshRate"
  | "tweenReplay"
  | "freezeParticles"
  | "freezeSpines"
  | "freezeDecor"
  | "networkRtt"
  | "gameRtt"
  | "latencyOverlay"
  | "audio";

// One description per row: what it does, and what it trades (performance vs fidelity). Kept in ONE object so a
// row added without help text is obvious at review time.
const HELP_KEYS: Record<HelpId, import("@/i18n").MessageKey> = {
  newRenderer: "settings.help.newRenderer",
  stage: "settings.help.stage",
  textMethod: "settings.help.textMethod",
  quality: "settings.help.quality",
  shaders: "settings.help.shaders", particles: "settings.help.particles", staticBg: "settings.help.staticBg",
  streamCompressedTextures: "settings.help.streamCompressedTextures",
  stretch: "settings.help.stretch", raiseCard: "settings.help.raiseCard", unfocus: "settings.help.unfocus",
  safeAreaPadding: "settings.help.safeAreaPadding",
  tapFocus: "settings.help.tapFocus", confirmTap: "settings.help.confirmTap", raiseHand: "settings.help.raiseHand",
  uiScaling: "settings.help.uiScaling", backstop: "settings.help.backstop", repro: "settings.help.repro",
  streamPacing: "settings.help.streamPacing",
  streamReceiverWorker: "settings.help.streamReceiverWorker",
  streamLowLatencyCanvas: "settings.help.streamLowLatencyCanvas",
  streamLowLatencyFloatBuffer: "settings.help.streamLowLatencyFloatBuffer",
  streamStaticBgMode: "settings.help.streamStaticBgMode",
  refreshRate: "settings.help.refreshRate", tweenReplay: "settings.help.tweenReplay",
  freezeParticles: "settings.help.freezeParticles", freezeSpines: "settings.help.freezeSpines",
  freezeDecor: "settings.help.freezeDecor", networkRtt: "settings.help.networkRtt",
  gameRtt: "settings.help.gameRtt", latencyOverlay: "settings.help.latencyOverlay",
  audio: "settings.help.audio"
};

// ONE tip open at a time — the panel owns the state, the tip component is controlled.
const openHelp = ref<HelpId | null>(null);

function toggleHelp(id: HelpId): void {
  openHelp.value = openHelp.value === id ? null : id;
}

function closeHelp(): void {
  openHelp.value = null;
}

// The props for one row's tip, including its toggle handler. A template of 15 rows × 5 attributes is a worse
// place to hide a typo than one helper. `placement` flips the bubble upward for the bottom-most group, whose
// downward bubble the panel's own scroll box would clip.
function help(id: HelpId, label: string, placement: "below" | "above" = "below", textOverride?: string) {
  return {
    tipId: id,
    label,
    text: textOverride ?? t(HELP_KEYS[id]),
    open: openHelp.value === id,
    placement,
    onToggle: () => toggleHelp(id)
  };
}

// A press anywhere that is not part of the help UI closes the open tip — including a press on the very control
// the tip explains, because reading the tip and then flipping the switch is one gesture, not two.
// `data-settings-help` marks the tip's own button + bubble, so pressing ANOTHER row's icon swaps tips rather than
// closing first and re-opening on the next tap.
function onDocumentPointerDown(event: Event): void {
  const target = event.target;
  if (target instanceof Element && target.closest("[data-settings-help]")) {
    return;
  }
  closeHelp();
}

// Listeners exist only while a tip is open (no idle cost for a panel nobody is reading). Scroll is captured at the
// window so the panel's OWN scroll container counts too: a bubble is anchored to its row, so a scroll would leave
// it pointing at a different one.
function setHelpListeners(on: boolean): void {
  if (typeof document === "undefined") {
    return;
  }
  if (on) {
    document.addEventListener("pointerdown", onDocumentPointerDown, true);
    window.addEventListener("scroll", closeHelp, true);
  } else {
    document.removeEventListener("pointerdown", onDocumentPointerDown, true);
    window.removeEventListener("scroll", closeHelp, true);
  }
}

watch(openHelp, (id) => setHelpListeners(id !== null));

// Closing the panel closes the tip with it — re-opening to find a stale bubble hovering over a row is exactly the
// kind of ghost that makes chrome feel broken, and the gear that closes the panel is outside this component's DOM
// (so the outside-press rule above never sees it).
watch(
  () => settings.panelOpen,
  (open) => {
    if (!open) {
      closeHelp();
    }
  }
);

onBeforeUnmount(() => setHelpListeners(false));
</script>

<template>
  <div class="settings-chrome" data-testid="mirror-settings">
    <section
      v-if="settings.panelOpen"
      class="settings-panel"
      :style="panelStyle"
      data-testid="mirror-settings-panel"
      @scroll="closeHelp"
    >
      <h2 class="settings-heading">{{ t('settings.heading') }}</h2>

      <div class="settings-group">
        <p class="settings-group-label">{{ t('settings.thisDevice') }}</p>
        <!-- FIRST in the group, before Stage: the new renderer replaces what every row below configures. -->
        <div class="settings-item">
          <label class="settings-row">
            <input type="checkbox" v-model="newRenderer" :disabled="newRendererDisabled" data-testid="mirror-renderer" />
            <span>{{ t('settings.newRenderer') }}</span>
          </label>
          <SettingsHelpTip v-bind="help('newRenderer', t('settings.newRenderer'))" />
        </div>
        <p v-if="newRendererReason" class="settings-note" role="status" data-testid="mirror-renderer-reason">{{ newRendererReason }}</p>
        <p v-if="newRendererStopped" role="status" data-testid="mirror-renderer-stopped">
          {{ t('settings.newRendererStopped', { reason: newRendererStopped }) }}
          <button type="button" @click="retryRenderStream()">{{ t('boot.tryAgain') }}</button>
        </p>
        <div class="settings-item">
          <label class="settings-row settings-row-select">
            <span>{{ t('settings.stage') }}</span>
            <select v-model="stage" :disabled="streamActive" data-testid="mirror-stage">
              <option value="dom">{{ t('settings.stageDom') }}</option>
              <option value="canvas">{{ t('settings.stageCanvas') }}</option>
            </select>
          </label>
          <SettingsHelpTip v-bind="help('stage', t('settings.stage'), 'below', streamActive ? t('settings.help.stageStream') : undefined)" />
        </div>
        <p v-if="failureReason" role="status" data-testid="mirror-stage-failure">
          {{ t('settings.stageFailure', { reason: failureReason }) }}
          <button type="button" @click="retryCanvas">{{ t('boot.tryAgain') }}</button>
        </p>
        <div v-if="canvasActive && !streamActive && availableTextMethods.length > 1" class="settings-item">
          <label class="settings-row settings-row-select">
            <span>{{ t('settings.textMethod') }}</span>
            <select v-model="textMethod" data-testid="mirror-text-method">
              <option v-for="method in availableTextMethods" :key="method.id" :value="method.id">{{ t(method.labelKey) }}</option>
            </select>
          </label>
          <SettingsHelpTip v-bind="help('textMethod', t('settings.textMethod'))" />
        </div>
        <!-- Quality sits below Stage and above the render rows whose preset it controls. -->
        <div class="settings-item">
          <label class="settings-row settings-row-select">
            <span>{{ t('settings.quality') }}</span>
            <select v-model="quality" :disabled="renderBlocked" data-testid="mirror-quality">
              <option v-for="choice in QUALITY_CHOICES" :key="choice" :value="choice">{{ qualityLabel(choice) }}</option>
            </select>
          </label>
          <SettingsHelpTip v-bind="help('quality', t('settings.quality'))" />
        </div>
        <div class="settings-item">
          <label class="settings-row settings-row-select">
            <span>{{ t('settings.shaders') }}</span>
            <select v-model="shaderMode" :disabled="canvasActive && !streamActive" data-testid="mirror-shader-mode">
              <option v-for="mode in (streamActive ? STREAM_SHADER_MODES : EFFECT_MODES)" :key="mode" :value="mode">{{ t(EFFECT_MODE_LABELS[mode]) }}</option>
            </select>
          </label>
          <SettingsHelpTip v-bind="help('shaders', t('settings.shaders'), 'below', streamActive ? t('settings.help.streamShaders') : undefined)" />
        </div>
        <div class="settings-item">
          <label class="settings-row settings-row-select">
            <span>{{ t('settings.particles') }}</span>
            <select v-model="particleMode" :disabled="canvasActive && !streamActive" data-testid="mirror-particle-mode">
              <option v-for="mode in (streamActive ? STREAM_PARTICLE_MODES : EFFECT_MODES)" :key="mode" :value="mode">{{ t(EFFECT_MODE_LABELS[mode]) }}</option>
            </select>
          </label>
          <SettingsHelpTip v-bind="help('particles', t('settings.particles'), 'below', streamActive ? t('settings.help.streamParticles') : undefined)" />
        </div>
        <div v-if="streamActive" class="settings-item">
          <label class="settings-row">
            <input type="checkbox" v-model="streamCompressedTextures" data-testid="mirror-stream-compressed-textures" />
            <span>{{ t('settings.streamCompressedTextures') }}</span>
          </label>
          <SettingsHelpTip v-bind="help('streamCompressedTextures', t('settings.streamCompressedTextures'))" />
        </div>
        <div class="settings-item">
          <label class="settings-row">
            <input type="checkbox" v-model="audio" data-testid="mirror-audio" @click="unlockAudioOnClick" />
            <span>{{ t('settings.audio') }}</span>
          </label>
          <SettingsHelpTip
            v-bind="help('audio', t('settings.audio'), 'below', audioHelpText)"
          />
        </div>
        <p v-if="audioUnavailable" role="status" data-testid="mirror-audio-unavailable">{{ t('settings.audioUnavailable') }}</p>
        <div class="settings-item">
          <label class="settings-row">
            <input type="checkbox" v-model="staticBgEnabled" :disabled="canvasActive && !streamActive" data-testid="mirror-static-bg" />
            <span>{{ t('settings.staticBg') }}</span>
          </label>
          <SettingsHelpTip v-bind="help('staticBg', t('settings.staticBg'), 'below', streamActive ? t('settings.help.streamStaticBg') : undefined)" />
        </div>
        <div v-if="streamActive" class="settings-item">
          <label class="settings-row settings-row-select">
            <span>{{ t('settings.streamStaticBgMode') }}</span>
            <select v-model="streamStaticBgMode" :disabled="!staticBgEnabled" data-testid="mirror-stream-static-bg-mode">
              <option value="client">{{ t('settings.streamStaticBgClient') }}</option>
              <option value="host">{{ t('settings.streamStaticBgHost') }}</option>
            </select>
          </label>
          <SettingsHelpTip v-bind="help('streamStaticBgMode', t('settings.streamStaticBgMode'))" />
        </div>
        <div v-if="hasSafeArea" class="settings-item">
          <label class="settings-row">
            <input type="checkbox" v-model="safeAreaPaddingEnabled" data-testid="mirror-safe-area-padding" />
            <span>{{ t('settings.safeAreaPadding') }}</span>
          </label>
          <SettingsHelpTip v-bind="help('safeAreaPadding', t('settings.safeAreaPadding'))" />
        </div>
        <div class="settings-item">
          <label class="settings-row">
            <input type="checkbox" v-model="stretchEnabled" data-testid="mirror-stretch" />
            <span>{{ t(SEAT_SETTING_FIELDS.stretch.labelKey) }}</span>
          </label>
          <SettingsHelpTip v-bind="help('stretch', t(SEAT_SETTING_FIELDS.stretch.labelKey))" />
        </div>
        <div class="settings-item">
          <label class="settings-row">
            <input type="checkbox" v-model="raiseHeldCard" data-testid="mirror-raise-card" />
            <span>{{ t('settings.raiseCard') }}</span>
          </label>
          <SettingsHelpTip v-bind="help('raiseCard', t('settings.raiseCard'))" />
        </div>
        <div class="settings-item">
          <label class="settings-row">
            <input type="checkbox" v-model="unfocusOnRelease" data-testid="mirror-unfocus" />
            <span>{{ t('settings.unfocus') }}</span>
          </label>
          <SettingsHelpTip v-bind="help('unfocus', t('settings.unfocus'))" />
        </div>
        <div class="settings-item">
          <label class="settings-row">
            <input type="checkbox" v-model="tapToFocus" data-testid="mirror-tap-focus" />
            <span>{{ t('settings.tapFocus') }}</span>
          </label>
          <SettingsHelpTip v-bind="help('tapFocus', t('settings.tapFocus'))" />
        </div>
        <div class="settings-item">
          <label class="settings-row">
            <input type="checkbox" v-model="confirmTap" data-testid="mirror-confirm-tap" />
            <span>{{ t('settings.confirmTap') }}</span>
          </label>
          <SettingsHelpTip v-bind="help('confirmTap', t('settings.confirmTap'))" />
        </div>
        <div class="settings-item">
          <label class="settings-row">
            <input type="checkbox" v-model="raiseHandCards" data-testid="mirror-raise-hand" />
            <span>{{ t('settings.raiseHand') }}</span>
          </label>
          <SettingsHelpTip v-bind="help('raiseHand', t('settings.raiseHand'))" />
        </div>
        <div class="settings-item">
          <label class="settings-row">
            <input type="checkbox" v-model="uiScaling" data-testid="mirror-ui-scaling" />
            <span>{{ t('settings.uiScaling') }}</span>
          </label>
          <SettingsHelpTip v-bind="help('uiScaling', t('settings.uiScaling'))" />
        </div>
        <div class="settings-item">
          <label class="settings-row">
            <input
              type="checkbox"
              v-model="backstopOcclusion"
              :disabled="streamActive"
              data-testid="mirror-backstop-occlusion"
            />
            <span>{{ t('settings.backstop') }}</span>
          </label>
          <SettingsHelpTip v-bind="help('backstop', t('settings.backstop'))" />
        </div>
        <!-- DIAGNOSTIC, and last in the group on purpose: it is not a preference about how the game looks. The
             whole row (and its tip) is compiled out of a build with VITE_REPRO_UI=off — see `reproUiEnabled`. -->
        <div v-if="reproUiEnabled" class="settings-item">
          <label class="settings-row">
            <input type="checkbox" v-model="reproRecorder" :disabled="streamActive" data-testid="mirror-repro-recorder" />
            <span>{{ t('settings.repro') }}</span>
          </label>
          <SettingsHelpTip v-bind="help('repro', t('settings.repro'))" />
        </div>
      </div>

      <div class="settings-group">
        <p class="settings-group-label">{{ t('settings.streamThisPlayer') }}</p>
        <div v-if="streamActive" class="settings-item">
          <label class="settings-row">
            <input type="checkbox" v-model="streamReceiverWorker" data-testid="mirror-stream-receiver-worker" />
            <span>{{ t('settings.streamReceiverWorker') }}</span>
          </label>
          <SettingsHelpTip v-bind="help('streamReceiverWorker', t('settings.streamReceiverWorker'))" />
        </div>
        <div v-if="streamActive" class="settings-item">
          <label class="settings-row">
            <input type="checkbox" v-model="streamLowLatencyCanvas" data-testid="mirror-stream-low-latency-canvas" />
            <span>{{ t('settings.streamLowLatencyCanvas') }}</span>
          </label>
          <SettingsHelpTip v-bind="help('streamLowLatencyCanvas', t('settings.streamLowLatencyCanvas'))" />
        </div>
        <div v-if="streamActive && streamLowLatencyCanvas" class="settings-item">
          <label class="settings-row">
            <input type="checkbox" v-model="streamLowLatencyFloatBuffer" data-testid="mirror-stream-low-latency-float-buffer" />
            <span>{{ t('settings.streamLowLatencyFloatBuffer') }}</span>
          </label>
          <SettingsHelpTip v-bind="help('streamLowLatencyFloatBuffer', t('settings.streamLowLatencyFloatBuffer'))" />
        </div>
        <div v-if="streamActive" class="settings-item">
          <label class="settings-row settings-row-select">
            <span>{{ t('settings.streamPacing') }}</span>
            <select v-model="streamPacing" data-testid="mirror-stream-pacing">
              <option v-for="mode in STREAM_PACING_MODES" :key="mode" :value="mode">
                {{ t(mode === 'fidelity' ? 'settings.streamPacingFidelity' : 'settings.streamPacingBalanced') }}
              </option>
            </select>
          </label>
          <SettingsHelpTip v-bind="help('streamPacing', t('settings.streamPacing'))" />
        </div>
        <p v-if="streamActive && settings.streamPacingFallback" class="settings-group-note" data-testid="mirror-stream-pacing-fallback">
          {{ t('settings.streamPacingFallback') }}
        </p>
        <div class="settings-item settings-item-top">
          <label class="settings-row settings-row-slider">
            <span>{{ t(SEAT_SETTING_FIELDS.refresh_rate.labelKey) }}</span>
            <input
              type="range"
              :min="REFRESH_RATE_MIN"
              :max="REFRESH_RATE_MAX"
              :step="REFRESH_RATE_STEP"
              v-model.number="refreshRate"
              data-testid="mirror-refresh-rate"
            />
            <span class="settings-value">{{ settings.refreshRate }} fps</span>
          </label>
          <SettingsHelpTip v-bind="help('refreshRate', t(SEAT_SETTING_FIELDS.refresh_rate.labelKey))" />
        </div>
        <!-- Quick presets alongside the slider so the common choices are one tap on a phone. Lowering the rate
             slows scene UPDATES (less phone + host CPU) while card motion stays smooth via CSS tween replay —
             the lever to reach for on a weak device; 30/40 are smoother if the device can spare it. -->
        <div class="settings-presets" role="group" :aria-label="t('settings.refreshPresets')">
          <button
            v-for="preset in REFRESH_PRESETS"
            :key="preset"
            type="button"
            class="settings-preset"
            :class="{ 'settings-preset-active': settings.refreshRate === preset }"
            :aria-pressed="settings.refreshRate === preset"
            @click="refreshRate = preset; emit('refreshRatePreset')"
          >
            {{ preset }}
          </button>
        </div>
        <div class="settings-item">
          <label class="settings-row">
            <input type="checkbox" v-model="tweenReplay" data-testid="mirror-tween-replay" />
            <span>{{ t(streamActive ? 'settings.streamClientTweens' : 'settings.tweenReplay') }}</span>
          </label>
          <SettingsHelpTip v-bind="help('tweenReplay', t(streamActive ? 'settings.streamClientTweens' : 'settings.tweenReplay'), 'below', streamActive ? t('settings.help.streamClientTweens') : undefined)" />
        </div>
      </div>

      <div class="settings-group">
        <p class="settings-group-label">{{ t('settings.hostPerformance') }}</p>
        <!-- The one surviving always-on note: `directView` changes what these three checkboxes do (they freeze
             the host's own screen), which is not something a viewer should have to open a tip to discover. -->
        <p class="settings-group-note" data-testid="mirror-host-perf-note">{{ hostPerfNote }}</p>
        <div class="settings-item">
          <label class="settings-row">
            <input type="checkbox" v-model="freezeParticles" :disabled="streamActive" data-testid="mirror-freeze-particles" />
            <span>{{ t('settings.freezeParticles') }}</span>
          </label>
          <SettingsHelpTip v-bind="help('freezeParticles', t('settings.freezeParticles'))" />
        </div>
        <div class="settings-item">
          <label class="settings-row">
            <input type="checkbox" v-model="freezeSpines" data-testid="mirror-freeze-spines" />
            <span>{{ t('settings.freezeSpines') }}</span>
          </label>
          <SettingsHelpTip v-bind="help('freezeSpines', t('settings.freezeSpines'), 'below', streamActive ? t('settings.help.streamFreezeSpines') : undefined)" />
        </div>
        <div class="settings-item">
          <label class="settings-row settings-row-advanced">
            <input type="checkbox" v-model="freezeDecor" data-testid="mirror-freeze-decor" />
            <span>{{ t(streamActive ? 'settings.streamClientDecor' : 'settings.freezeDecor') }} <em>{{ t('settings.advancedSuffix') }}</em></span>
          </label>
          <SettingsHelpTip v-bind="help('freezeDecor', t(streamActive ? 'settings.streamClientDecor' : 'settings.freezeDecor'), 'below', streamActive ? t('settings.help.streamClientDecor') : undefined)" />
        </div>
      </div>

      <div class="settings-group settings-latency" data-testid="mirror-settings-latency">
        <p class="settings-group-label">{{ t('settings.latency') }}</p>
        <div class="settings-item">
          <div class="settings-latency-row" :class="{ 'latency-ok': networkOk, 'latency-bad': !networkOk }">
            <span class="settings-latency-name">{{ t('settings.networkRtt') }}</span>
            <span class="settings-latency-stat">p50 {{ fmt(latency.p50) }}</span>
            <span class="settings-latency-stat">p95 {{ fmt(latency.p95) }}</span>
          </div>
          <SettingsHelpTip v-bind="help('networkRtt', t('settings.networkRtt'), 'above')" />
        </div>
        <div class="settings-item">
          <div class="settings-latency-row" data-testid="mirror-game-rtt">
            <span class="settings-latency-name">{{ t('settings.gameEndToEnd') }}</span>
            <template v-if="hasGame">
              <span class="settings-latency-stat">p50 {{ fmt(latency.gameP50) }}</span>
              <span class="settings-latency-stat">p95 {{ fmt(latency.gameP95) }}</span>
            </template>
            <span v-else class="settings-latency-stat">—</span>
          </div>
          <SettingsHelpTip v-bind="help('gameRtt', t('settings.gameRtt'), 'above')" />
        </div>
        <!-- The same numbers as a floating on-screen overlay that stays up with this panel CLOSED (native parity:
             the client's own overlay checkbox). MirrorApp keeps the ping probe running while it's on. -->
        <div class="settings-item">
          <label class="settings-row">
            <input type="checkbox" v-model="latencyOverlay" data-testid="mirror-latency-overlay" />
            <span>{{ t('settings.latencyOverlay') }}</span>
          </label>
          <SettingsHelpTip v-bind="help('latencyOverlay', t('settings.latencyOverlay'), 'above')" />
        </div>
      </div>
    </section>
  </div>
</template>

<style scoped>
/* A pass-through wrapper: the wrapper itself never eats game input; only the panel is interactive. */
.settings-chrome {
  position: fixed;
  inset: 0;
  z-index: 2147483646;
  pointer-events: none;
}

/* DROPDOWN: hangs from the gear button at the top centre. `top`/`max-height` are set inline from the button's
   measured bottom edge (see panelStyle) — the in-game gear rides the scaled stage, so its on-screen bottom moves
   with the display and a hardcoded offset would cover the button itself. */
.settings-panel {
  position: fixed;
  left: 50%;
  transform: translateX(-50%);
  width: 244px;
  overflow-y: auto;
  /* Momentum scrolling on iOS for the capped-height dropdown. */
  -webkit-overflow-scrolling: touch;
  pointer-events: auto;
  padding: 12px 14px;
  border-radius: 10px;
  background: rgba(14, 17, 23, 0.92);
  color: #eee;
  box-shadow: inset 0 0 0 1px rgba(255, 255, 255, 0.14), 0 8px 24px rgba(0, 0, 0, 0.5);
  font-family: system-ui, -apple-system, "Segoe UI", sans-serif;
  font-size: 13px;
  line-height: 1.3;
  user-select: none;
}

.settings-heading {
  margin: 0 0 8px;
  font-size: 13px;
  font-weight: 700;
  letter-spacing: 0.02em;
}

.settings-group {
  padding: 8px 0;
  border-top: 1px solid rgba(255, 255, 255, 0.1);
}

.settings-group-label {
  margin: 0 0 6px;
  font-size: 11px;
  font-weight: 700;
  text-transform: uppercase;
  letter-spacing: 0.06em;
  opacity: 0.6;
}

.settings-note {
  margin: 0 0 4px;
  font-size: 11px;
  line-height: 1.25;
  opacity: 0.7;
}

.settings-group-note {
  margin: -2px 0 6px;
  font-size: 11px;
  line-height: 1.25;
  opacity: 0.55;
}

/* One ROW = its control plus the "?" that explains it. `relative` is what the tip's bubble hangs from, so an open
   tip overlays the rows below instead of re-flowing the panel (opening one must never move the control the
   viewer's thumb is already on). */
.settings-item {
  position: relative;
  display: flex;
  align-items: center;
  gap: 4px;
}

/* Multi-line rows (the refresh slider) keep the "?" on the LABEL's line rather than centred on the whole block. */
.settings-item-top {
  align-items: flex-start;
}

.settings-item > .settings-row,
.settings-item > .settings-latency-row {
  flex: 1 1 auto;
  min-width: 0;
}

.settings-row {
  display: flex;
  align-items: center;
  gap: 8px;
  padding: 3px 0;
  cursor: pointer;
}

.settings-row input[type="checkbox"] {
  cursor: pointer;
}

/* Effect-mode rows: label on the left, the segmented <select> filling the rest. */
.settings-row-select {
  justify-content: space-between;
}

.settings-row-select select {
  flex: 0 0 auto;
  min-width: 108px;
  padding: 3px 6px;
  border: 1px solid rgba(255, 255, 255, 0.18);
  border-radius: 6px;
  background: rgba(20, 24, 32, 0.9);
  color: #eee;
  font: inherit;
  font-size: 12px;
  cursor: pointer;
}

/* WebKit paints selects with its native control surface unless appearance is reset. Keep every select consistent
   with the settings panel, including disabled controls, and draw the chevron once the native one is gone. */
@supports (-webkit-appearance: none) {
  .settings-row-select select {
    -webkit-appearance: none;
    appearance: none;
    padding-right: 24px;
    background-color: rgba(20, 24, 32, 0.9);
    background-image:
      linear-gradient(45deg, transparent 50%, var(--settings-select-chevron, #eee) 50%),
      linear-gradient(135deg, var(--settings-select-chevron, #eee) 50%, transparent 50%);
    background-position:
      calc(100% - 11px) 50%,
      calc(100% - 6px) 50%;
    background-repeat: no-repeat;
    background-size: 6px 6px;
    color: #eee;
  }

  .settings-row-select select:disabled {
    --settings-select-chevron: rgba(238, 238, 238, 0.55);
    background-color: rgba(20, 24, 32, 0.65);
    color: rgba(238, 238, 238, 0.55);
    cursor: not-allowed;
  }

  .settings-row-select select option {
    background-color: #141820;
    color: #eee;
  }
}

.settings-row-slider {
  flex-wrap: wrap;
}

.settings-row-slider input[type="range"] {
  flex: 1 1 100%;
  cursor: pointer;
}

/* Refresh-rate quick-pick chips under the slider. */
.settings-presets {
  display: flex;
  gap: 6px;
  padding: 4px 0 2px;
}

.settings-preset {
  flex: 1 1 auto;
  padding: 3px 0;
  border: 1px solid rgba(255, 255, 255, 0.18);
  border-radius: 6px;
  background: rgba(255, 255, 255, 0.04);
  color: #ddd;
  font: inherit;
  font-size: 12px;
  font-variant-numeric: tabular-nums;
  cursor: pointer;
}

.settings-preset:hover {
  background: rgba(255, 255, 255, 0.1);
}

.settings-preset-active {
  background: rgba(90, 150, 240, 0.32);
  border-color: rgba(120, 175, 255, 0.7);
  color: #fff;
}

.settings-value {
  font-variant-numeric: tabular-nums;
  opacity: 0.85;
}

.settings-row-advanced {
  opacity: 0.78;
}

.settings-row-advanced em {
  font-style: normal;
  opacity: 0.6;
  font-size: 11px;
}

.settings-latency-row {
  display: flex;
  gap: 8px;
  align-items: baseline;
  padding: 2px 0;
  font-family: ui-monospace, "SF Mono", Menlo, Consolas, monospace;
  font-size: 12px;
}

.settings-latency-name {
  flex: 1 1 auto;
  font-family: system-ui, -apple-system, "Segoe UI", sans-serif;
  opacity: 0.75;
}

.settings-latency-stat {
  font-variant-numeric: tabular-nums;
  opacity: 0.85;
}

.settings-latency-row.latency-ok .settings-latency-stat {
  color: #2ecc71;
}

.settings-latency-row.latency-bad .settings-latency-stat {
  color: #e74c3c;
}
</style>
