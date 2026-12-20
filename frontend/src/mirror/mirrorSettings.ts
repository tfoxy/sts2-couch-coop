// The mirror's live settings store — a plain `reactive()` bag the settings panel binds to, split into three
// concerns, plus the small localStorage layer that makes a viewer's choices survive a reload.
//
//   CLIENT render — applied purely in THIS browser (per-viewer), never sent to the game. MirrorView watches
//     these to create/dispose the WebGL shader + particle runtimes live.
//   SERVER settings — sent to the game instance this viewer's connection is served by (their own headless seat,
//     or — under direct view — the HOST's own game) over the `settings` control channel. The freeze literals here
//     are a local default while the serving instance has not reported its state; the real seed is the `session` envelope's
//     freeze* fields, applied by `seedServerSettingsFromSession` before the first push (MirrorApp).
//   UI — panel open/closed + the latency overlay toggle (both gate the latency probe's cadence; see MirrorApp).
//
// LAYERING (lowest to highest), applied once per page load in `createMirrorSettings`:
//   1. built-in defaults — the product defaults below (quality Auto, shaders Static, particles Static, …). Render
//      settings mean the same thing on a phone and on a desktop (see
//      quality.ts — the one device-dependent part of a static mode is the backing-store scale it renders its
//      single frame at). Note what this means for the QUALITY row: `auto` decides the device levers only and
//      never pushes rows, so detection cannot silently change what a viewer sees.
//   2. device seed — the WebKit first-visit canvas stage, iPhone safe-area padding, stream lite options,
//      low-latency drawing, and two old-renderer effect decisions.
//      The hard-off FLOOR (`?debug` /
//      `?quality=minimum` / a software-WebGL phone has no usable GPU path, so both effect modes read `off` there
//      and the panel says so honestly), which layers 3 and 4 cannot lift; and the iOS EFFECT SEED (both families
//      start `off` on iPhone/iPad — see DEFAULT_SHADER_MODE below), which they can and must. Everything else the
//      tier used to seed per-device is a shared product default now.
//   3. localStorage — what this viewer last chose IN THE PANEL (`couchcoop.mirrorSettings.v1`). Only fields the
//      viewer can actually set are stored, and only the field they touched is written (see persistMirrorSetting).
//   4. URL query — wins FOR THE SESSION (`?shaders=dynamic`, `?stretch=off`, …) and never writes back: a
//      shared debug link must not silently redefine the phone's saved preference. Change the setting in the panel
//      afterwards and THAT is saved, as always.
//   5. The Rust canvas runtime overrides incompatible render values without changing the DOM preferences.
//   6. The NEW RENDERER (Beta, `runtimeRenderer === "stream"`) overrides every row it does not support yet with a
//      forced value (STREAM_RENDER_OVERRIDES), again without writing a saved preference. It outranks layer 5:
//      while the stream draws, neither DOM nor canvas stage is mounted.
//
// NEVER PERSISTED (see NEVER_PERSISTED_SETTING_KEYS): `freeze*` and `streamFreezeSpines` are HOST truth, re-seeded per
// connection from the serving instance; `panelOpen`/`panelAnchorTop` are momentary UI; `effectModePinned` is a
// per-session adaptive-controller flag; `spineMode` is a dev-only `?spineMode=` override with no panel control,
// so it has nothing viewer-set to save.

import { reactive, toRaw } from "vue";
import { isIphonePlatform, isWebKitBrowser } from "@/platform";

import { REPRO_UI_ENABLED } from "@/mirror/buildFlags";
import { isBrowserTouchDevice } from "@/mirror/touchDevice";
import {
  defaultSettingsStorage,
  MIRROR_SETTINGS_STORAGE_KEY,
  readSettingsRecord,
  type MirrorSettingsStorage
} from "@/mirror/settingsStorage";
import {
  effectModeOverride,
  lowLatencyCanvasSeedOff,
  lowLatencyFloatBufferSeedOn,
  parseRenderQualityTier,
  rustCanvasRenderQuality,
  particlesHardOff,
  particlesSeedOff,
  renderQuality,
  RENDER_QUALITY_TIERS,
  shadersHardOff,
  shadersSeedOff,
  type RenderQuality,
  type RenderQualityTier
} from "@/render/quality";
import type { MirrorSettingsPayload } from "@/mirror/mirrorClient";
import { hostBase } from "@/join/hostBase";
import { tunnelRequestUrl } from "@/tunnel/hostTunnel";
import { seatBoolSetting, seatEnumSetting, seatRangeSetting } from "@/mirror/seatSettings";

const refreshRateSetting = seatRangeSetting("refresh_rate");

// The game's headless defaults. The panel starts here and only diverges
// once the viewer flips something.
export const DEFAULT_REFRESH_RATE = refreshRateSetting.default;

// The refresh-rate slider's range (the host applies the value verbatim as Engine.MaxFps). Exported so the panel's
// slider and the stored-value validator can't drift apart.
export const REFRESH_RATE_MIN = refreshRateSetting.min;
export const REFRESH_RATE_MAX = refreshRateSetting.max;
export const REFRESH_RATE_STEP = refreshRateSetting.step;

// THE QUALITY ROW's vocabulary: the render-quality ladder (render/quality.ts — High / Medium / Low / Very low /
// Minimum) plus `auto`, which is the default and means "let this device be detected".
//
// One value, two jobs, which is what makes it a single quality setting rather than a second one:
//   * it IS this device's tier once set (quality.ts' `resolveTier` reads it out of storage, ahead of
//     auto-detection), so the levers no panel row expresses — texture-upload cap, Spine clip fetch, card-trail
//     budget, frozen-effect backing scale, the hard-off floor — follow the rung the player picked;
//   * picking a rung writes the rows that rung implies (qualityPreset.ts), which is what a player sees change.
export type QualityChoice = "auto" | RenderQualityTier;

export const QUALITY_CHOICES: readonly QualityChoice[] = ["auto", ...RENDER_QUALITY_TIERS] as const;

export const DEFAULT_QUALITY_CHOICE: QualityChoice = seatEnumSetting("quality", QUALITY_CHOICES);

// Per-viewer effect mode for the two live WebGL effect families (shaders + particles). A tri-state
// Dynamic / Static / Off, PLUS two web-only reduced-resolution DYNAMIC variants (½-res, ¼-res) that trade
// effect sharpness for GPU fill on a weak phone. "static" = render the effect's art FROZEN (a representative
// single frame, ZERO per-frame cost) — distinct from the SERVER-side "Freeze particles/spines" host CPU savers.
export type EffectMode = "dynamic" | "dynamic-half" | "dynamic-quarter" | "static" | "off";

export interface TextMethodAvailability {
  implemented: ReadonlySet<string>;
}

function textMethod<const Id extends string, const Label extends string, const Help extends string>(
  id: Id, labelKey: Label, helpKey: Help
) {
  return { id, labelKey, helpKey, available: (ctx: TextMethodAvailability) => ctx.implemented.has(id) } as const;
}

export const TEXT_METHODS = [
  textMethod("bitmap", "settings.textMethodBitmap", "settings.help.textMethodBitmap"),
  textMethod("msdf", "settings.textMethodMsdf", "settings.help.textMethodMsdf")
] as const;
export type TextMethod = (typeof TEXT_METHODS)[number]["id"];
export type TextMethodDescriptor = (typeof TEXT_METHODS)[number];
export function parseTextMethod(raw: unknown): TextMethod | undefined {
  return typeof raw === "string" ? TEXT_METHODS.find((method) => method.id === raw)?.id : undefined;
}

export const EFFECT_MODES: readonly EffectMode[] = [
  "dynamic",
  "dynamic-half",
  "dynamic-quarter",
  "static",
  "off",
] as const;

// THE PRODUCT DEFAULTS for the two effect families — deliberately device-INDEPENDENT (the tier still seeds no
// mode; see the layering note above and quality.ts' "what a tier still decides"). The one device answer that
// reaches these families is the iOS seed immediately below, which picks between these constants and `off` for a
// viewer who has never chosen — it does not redefine what either constant MEANS.
//
// BOTH families default to STATIC everywhere, desktop included: the real effect, rendered once at a pinned time, so
// cards/glows/transitions look correct at ~zero ongoing GPU cost. Animated effects are the opt-in (the panel's
// Dynamic / Dynamic ½ / Dynamic ¼).
//
// Particles briefly defaulted to DYNAMIC ¼ — live simulation reads as motion nobody wants frozen — but a live
// simulation is a per-frame GPU pass on every device that shows one, and on a phone that pass lands on top of the
// per-delta shader re-renders (see quality.ts' static-scale note). Static is the product default now, on every
// device; ¼-res dynamic remains one tap away in the panel for anyone who wants the motion back.
//
// What a static mode does NOT decide is the backing-store RESOLUTION it renders that one frame at — that stays a
// device question (quality.ts: staticShaderScale / staticParticleScale, ½ / ¼ on a phone, full on a desktop).
export const DEFAULT_SHADER_MODE: EffectMode = seatEnumSetting("shaders", EFFECT_MODES);
export const DEFAULT_PARTICLE_MODE: EffectMode = seatEnumSetting("particles", EFFECT_MODES);

// THE ONE EXCEPTION, and it is a SEED rather than a second default: on iOS both families start `off`.
//
// Read the layering note above before reading this as a contradiction. The two constants are still what `static`
// means on every device, and every LATER layer is untouched — the seed sits exactly where the constant sat, below
// the viewer's saved choice and below `?shaders=`/`?particles=`, so an iPhone viewer who turns effects back on in
// the panel keeps them, on that visit and every later one. What it is NOT is the `minimum` tier's hard-off lane,
// which the panel cannot lift; the whole point of choosing a seed is that a player can disagree with it.
//
// WHY iOS and why now: WebKit there is being jetsam-killed on this page, and the measured population is particle
// surfaces (quality.ts' shadersSeedOff/particlesSeedOff carries the numbers and, just as importantly, what they
// do not prove). A device-specific first-visit default is the narrowest thing that could help; it costs a viewer
// who disagrees one tap.
function seededShaderMode(quality: RenderQuality): EffectMode {
  return shadersSeedOff(quality) ? "off" : DEFAULT_SHADER_MODE;
}

function seededParticleMode(quality: RenderQuality): EffectMode {
  return particlesSeedOff(quality) ? "off" : DEFAULT_PARTICLE_MODE;
}

// SpineSprite clip playback mode. **The product default is `static`** — every spine renders as a single
// server-baked still frame, on every device. Animated spine clips are multi-MB per node and were the mirror's
// single largest wire + decode cost for a benefit almost nobody could see on a phone, so the panel no longer
// offers the choice at all; the four values survive only as a DEV override (`?spineMode=`) and as the vocabulary
// the two gates in spineAttributes.ts speak:
//   auto    : the tier decides (desktop fetches the animated clip, a weak tier one still, the `minimum` floor
//             nothing).
//   dynamic : always fetch + play the full animated clip, on any tier — the dev escape hatch.
//   static  : fetch a single STILL frame (&still=1) and paint it once — no rAF advance, no multi-MB clip. THE
//             DEFAULT. Still honours the `minimum` floor tier (WebGL-unavailable / the ?debug auto-player), which
//             renders no spines at all — exactly what `auto` did there before this became the default.
//   off     : don't render spines at all (the node is not a spine-clip node, so it also leaves NO zero-box element —
//             see nodeStyles' shared isSpineClipNode gate).
export type SpineMode = "auto" | "dynamic" | "static" | "off";

export const SPINE_MODES: readonly SpineMode[] = ["auto", "dynamic", "static", "off"] as const;

// Parse the DEV-only `?spineMode=` override (auto|dynamic|static|off, case-insensitive). Anything else — including
// an absent param, i.e. every ordinary viewer — → "static".
export function parseSpineMode(raw: string | null): SpineMode {
  const value = raw?.toLowerCase() ?? "";
  return (SPINE_MODES as readonly string[]).includes(value) ? (value as SpineMode) : "static";
}

// Canvas text uses the glyph path for labels it can shape. Missing faces or metrics and unsupported shaping fall
// back to raster text, which preserves browser fallback coverage. The fidelity-floor census is observational;
// it reports low-ppem glyph runs without changing the selected text path.

/** Which renderer draws the game: the node-geometry mirror, or the render-stream (the "new renderer", Beta). */
export type MirrorRenderer = "mirror" | "stream";
/** Which live carrier the new renderer's client opens (godot-scene-web's `RenderStreamCarrier`). */
export type RenderStreamCarrierChoice = "auto" | "websocket" | "webtransport";

export const STREAM_PACING_MODES = ["fidelity", "balanced"] as const;
export type StreamPacing = typeof STREAM_PACING_MODES[number];

export const STREAM_SHADER_MODES = ["dynamic", "static"] as const;
export type StreamShaderMode = typeof STREAM_SHADER_MODES[number];

export const STREAM_PARTICLE_MODES = ["dynamic", "static"] as const;
export type StreamParticleMode = typeof STREAM_PARTICLE_MODES[number];

export interface MirrorSettings {
  /** Public stage choice; a fresh WebKit viewer starts on canvas, other viewers on DOM. */
  stage: "dom" | "canvas";
  /** Device-local text rendering for the Rust canvas stage. */
  textMethod: TextMethod;
  /** The live renderer request. A failed Rust canvas can use DOM without changing the saved choice. */
  runtimeStage: "dom" | "canvas";
  /**
   * "Use new renderer (Beta)": draw the game through godot-scene-web's render-stream client (the game's own draw
   * calls) instead of the node-geometry mirror. The SAVED choice, layered `?renderer=stream|mirror` for the
   * session. It applies only while the feature is available (renderStreamAvailability.ts); a saved `stream` on an
   * instance that does not stream stays saved and applies when the seat next streams.
   */
  renderer: MirrorRenderer;
  /**
   * What actually renders now. `stream` only while `renderer` asks for it AND the feature is available AND it has
   * not stopped this session (a failed stream drops this to `mirror` and keeps `renderer`) — the
   * `stage`/`runtimeStage` pattern. Every forced row in STREAM_RENDER_OVERRIDES keys off this field.
   */
  runtimeRenderer: MirrorRenderer;
  /**
   * The QA endpoint (`?renderStream=<ws url>`), session-only. Until the host hands a seat's descriptor out in its
   * `session` envelope this is the only way to point the new renderer at a stream. Validated at parse:
   * anything but an absolute ws(s) URL is dropped.
   */
  renderStreamUrl: string | null;
  /**
   * QA only (`?rsCarrier=auto|websocket|webtransport`, default `auto`), session-only: the client's `carrier`. `auto`
   * prefers WebTransport on a secure page and falls back to the socket once; `websocket` forces ws/wss, so a QA leg can
   * prove wss on a page that would otherwise choose WebTransport.
   */
  renderStreamCarrier: RenderStreamCarrierChoice;
  // Stream-only settings. Keep the instance's spine stills report separate from the viewer's request.
  streamFreezeSpines: boolean;
  streamStillsPreference: boolean | undefined;
  streamPacing: StreamPacing;
  /** Whether balanced fell back for the current connection; never saved. */
  streamPacingFallback: boolean;
  streamShaderMode: StreamShaderMode;
  streamParticleMode: StreamParticleMode;
  streamCompressedTextures: boolean;
  streamStaticBg: boolean;
  streamStaticBgMode: "client" | "host";
  streamClientDecor: boolean;
  streamClientTweens: boolean;
  streamReceiverWorker: boolean;
  streamLowLatencyCanvas: boolean;
  /** Ask the low-latency canvas for a 16-bit float drawing buffer. */
  streamLowLatencyFloatBuffer: boolean;
  /** Effective capture state, adopted on every seat session; never a saved vote. */
  streamDecorFrozen: boolean;
  streamIntentsFrozen: boolean;
  // CLIENT render (browser-only) — THE QUALITY ROW (see QualityChoice). `auto` (the default) leaves this device to
  // auto-detection and leaves every row below at its product default; a rung is this device's tier AND a preset
  // over the three rows it implies (shaders, particles, static background — qualityPreset.ts). The rows stay
  // individually editable afterwards, so this is a starting point, not a lock.
  //
  // Seeded from `?quality=` for the session (which never writes back, so a shared QA link can't redefine a
  // phone's saved choice) — note the URL param seeds only the FIELD, never the preset: `?quality=high` has always
  // meant "tier high, rows as configured", and bench cells depend on that.
  quality: QualityChoice;
  // CLIENT render (browser-only) — the per-viewer effect mode for each family (product defaults above; the tier
  // only floors them to `off` in the hard-off lane). MirrorView watches these to create/dispose + retune the WebGL
  // shader + particle runtimes live (static ⇒ setStaticShaders/setStaticParticles, ½/¼ ⇒ setRenderScale,
  // off ⇒ dispose).
  shaderMode: EffectMode;
  particleMode: EffectMode;
  // CLIENT render (browser-only) — set true the moment the viewer picks an effect mode in the panel, so the
  // auto adaptive-quality controller stops fighting a deliberate panel selection (see adaptiveQuality/MirrorView).
  effectModePinned: boolean;
  // CLIENT layout (browser-only) — keep the mirror clear of screen cutouts and the home indicator.
  // Defaults on only for iPhone; a saved explicit choice overrides the device default.
  safeAreaPaddingEnabled: boolean;
  // CLIENT layout (browser-only) — the wider-than-16:9 stage widening + proportional re-layout (see MirrorView's
  // `design`). Off = classic letterboxed 16:9. Seeded from `?stretch` (on unless the param says otherwise).
  stretchEnabled: boolean;
  // CLIENT layout (browser-only) — cosmetically raise a touch-dragged card above the fingertip (mirrorRenderer's
  // setHeldCard); the coordinate sent to the game never changes. Seeded ON unless `?raiseCard=off`.
  raiseHeldCard: boolean;
  // CLIENT layout (browser-only) — a long-press on a card focuses+raises it (a "peek"); on release, un-focus by
  // hovering up off the hand so the card returns (never a play). Seeded ON unless `?unfocus=off`. Requires
  // raiseHeldCard (the master switch for the held-card feature).
  unfocusOnRelease: boolean;
  // CLIENT input (browser-only) — the two-step touch tap (first tap focuses/arms, re-tap plays). Off ⇒ a single
  // tap plays immediately. Seeded ON unless `?tapFocus=off`.
  tapToFocus: boolean;
  // CLIENT input (browser-only) — on the screens where a tap CONSUMES a run reward (card rewards, event options
  // incl. ancients, shop purchases, multiplayer treasure relics, rest-site choices) a tap only ever FOCUSES, and a
  // client-side confirm button commits (see confirmTap.ts). Takes priority over `tapToFocus` on exactly those
  // widgets — the second tap of the two-step can't consume a reward there — and leaves every other widget to it.
  // Seeded ON unless `?confirmTap=off`.
  confirmTap: boolean;
  // CLIENT layout (browser-only) — READABLE-HAND MODE. The resting hand fan parks the centre card so its bottom
  // hangs below the viewport floor, which is exactly where a card's rules text sits, so on a touch device you can
  // only read a hand one focused card at a time. On, the mirror cosmetically raises every hand card by that
  // overhang and moves each creature's HP bar + powers above its target reticle (intents pushed up to clear them),
  // so a whole hand is readable at a glance. Purely client-side CSS on the mirror's own DOM — the game is never
  // told and no sent coordinate changes (mirrorRenderer's hand-raise pass + raiseInverse.ts).
  //
  // Off by default on every device. `?raiseHand=on` / `?raiseHand=off` forces either way; the panel checkbox and
  // the in-game HUD button both write the same saved field.
  raiseHandCards: boolean;
  // CLIENT layout (browser-only) — READABILITY SCALING, the master switch over every place the mirror draws the
  // game BIGGER than the game does so it reads and taps on a phone. Four families, one checkbox:
  //   * the view-scale table (viewScale.ts) — the rewards panel, the card-reward screen, the shop carpet, event
  //     options, map points / legend / drawing tools, the combat piles, the treasure relic, the "View upgrades" rows;
  //   * the HoverTip 1.2x enlargement (hoverTipScaleMath.ts);
  //   * the per-label generated text-scale table (textScaleClasses.ts);
  //   * the clip-axis outset (clipAxis.ts), which exists ONLY to stop a clipper cropping the enlargements above —
  //     with them gone, the mirror should clip exactly where the game does.
  // OFF is the closest the mirror gets to the game's own geometry, which is what makes it the parity-checking
  // switch AND the escape hatch when an enlargement misplaces something.
  //
  // Seeded ON unless `?uiScale=off`. The tip scale, text scaling, and clip-axis exception follow this product
  // setting directly.
  // Purely client-side on BOTH stage backends — nothing is sent to the game, and the DOM hit boxes / the
  // canvas `mGame` never move (only the view-scale INPUT registry, which is empty with the switch off).
  uiScaling: boolean;
  // CLIENT input (browser-only) — the BROWSER GAMEPAD capture (keyPadInput.ts). On, a pad attached to this
  // device replays its controller inputs into this viewer's seat and the seat enters the game's native controller
  // mode. Default ON everywhere: a pad the browser can see is a pad the player meant to use, and on the plain-HTTP
  // LAN origin there is no pad to see at all (the API is secure-context only), so the default costs nothing there.
  // `?gamepad=off` is the lever for the one case that wants it off — a pad that is driving something else. Read
  // live by the capture, so a flip lands on the next frame.
  gamepad: boolean;
  // CLIENT input (browser-only) — the BROWSER KEYBOARD capture (keyPadInput.ts). On, a key pressed on this
  // device is replayed into this viewer's seat as a real key and the GAME maps it onto its own shortcut, rebinds
  // included. Default ON everywhere: a viewer typing over a game they are driving means the key to go to the game,
  // and a device with no keyboard produces no key events to forward, so the default costs nothing on a phone.
  // `?keyboard=off` is the lever for the case that wants it off — a viewer using the page's own keyboard controls,
  // or a second client that should not steer. Read live by the capture, so a flip lands on the next keystroke.
  keyboard: boolean;
  // CLIENT render (browser-only) — the spine playback mode (see SpineMode). Seeded from the DEV-only
  // `?spineMode=`, default "static" (server-baked stills everywhere; no panel control, never persisted).
  // Consulted at the two spine gates in spineAttributes.ts; MirrorView forces a full re-walk on change so live
  // canvases tear down / remount.
  spineMode: SpineMode;
  // CLIENT render (browser-only) — occlusion gating under the game's OWN full-screen overlay backstops (the map,
  // the deck / card-grid capstone screens, the reward overlays). ONE feature, two effects, both inside
  // mirrorRenderer's occlusion pass:
  //   1. those named backstops qualify as a "cover" at a composed alpha of 0.70 instead of the generic 0.75, so
  //      the LIVE game's `#000000d9` scrim under a `d9` modulate (0.724) engages tier 2 at all;
  //   2. while a tier-2 cover holds, the (now static) <canvas> paint under it is swapped for a still <img> of the
  //      same pixels, which drops its composited layer without changing a pixel through the translucent scrim.
  // The backstop stays TRANSLUCENT either way — nothing is hidden, only de-animated + de-composited. Seeded ON
  // unless `?backstopOcclude=off`; MirrorView forces a full re-walk on change (the cover PRE-FILTER runs in the
  // walk, so a flip has to re-visit every node before the pass can see the new candidate set).
  backstopOcclusion: boolean;
  // CLIENT render (browser-only) — "Static background": replace covered combat, event, and shop scenery with a
  // host-rendered still. While enabled the renderer never builds those live roots, even when the still is pending,
  // failed, or timed out; a missing still leaves the stage blank. Seeded ON unless `?staticBg=off`.
  staticBgEnabled: boolean;
  // CLIENT diagnostics (browser-only) — the REPRO RECORDER (reproRecorder.ts). While on, this browser keeps a
  // rolling in-memory recording of BOTH halves of what drives the mirror (the incoming scene stream and the
  // viewer's own pointer/wheel/key events) so a bug can be saved as a replayable file instead of described. Off
  // by default and never sent to the game — it costs the page a ring buffer and a set of capture-phase input
  // listeners, both of which exist only while it is on.
  //
  // Seeded `?repro=on` / `?repro=off` (tri-state) over the saved choice. The saved choice is IGNORED when this
  // build excluded the recorder's UI (`VITE_REPRO_UI=off`, see buildFlags): a viewer with no switch to find must
  // not be left recording by a value they set on a previous build. The URL param is still honoured there — it is
  // the support escape hatch, and the badge renders on that path so there is a SAVE button to press.
  reproRecorder: boolean;
  // CLIENT ui (browser-only) — show the floating latency readout, including while the settings panel is closed.
  latencyOverlay: boolean;
  // CLIENT audio (browser-only) — opt in to this seat's game sounds. No URL override by design.
  audio: boolean;
  // SERVER (game) — sent over the `settings` channel on change. The three freezes are RECONCILED with the serving
  // instance's own reported state before the first push (see seedServerSettingsFromSession): a headless seat
  // freezes by default, the host's own windowed game freezes nothing until asked, and the panel must show whichever
  // one it is actually talking to. `refreshRate`/`tweenReplay` are the two SERVER fields a viewer's SAVED
  // preference does survive into (see MirrorApp's seed-then-push order contract).
  refreshRate: number;
  freezeParticles: boolean;
  freezeSpines: boolean;
  freezeDecor: boolean;
  tweenReplay: boolean;
  // GAME TRUTH, one-way — the game's own Settings → Text Effects preference on the serving instance, mirrored so
  // the wavy / bouncing rich text stops here when the player stops it there. Read-only in every sense: it is never
  // in `serverSettingsPayload`, has no panel control, and is never persisted (a saved copy would speak for a game
  // whose setting has since moved). Defaults to TRUE, which is the game's default and the safe answer for a host
  // that cannot report. Reaches the DOM as `data-spirectl-text-effects` on the stage; the rules that read it are
  // @spirectl/presentation's.
  textEffects: boolean;
  // SERVER (game) — this client's TRAIL-DRIVE CAPABILITY: it places the card-flight trail root from the
  // declarative flight hint. Not a preference and not a panel control: the current client declares this capability.
  // Never persisted — a capability is a
  // fact about the build that is running, so a saved copy could only ever be a stale claim on the next build.
  //
  // Rides the connect URL and the `settings` payload's `trailDrive` field.
  trailDriveCapable: boolean;
  // UI.
  panelOpen: boolean;
  // UI — the viewport-space Y the settings dropdown hangs from, written by the gear button from its OWN measured
  // bottom edge when it is pressed. The in-game gear rides the scaled stage (its on-screen height and letterbox
  // offset both move with the display), so a hardcoded dropdown offset would sit on top of the button on a large
  // screen and eat the press that closes it again. Seeded to a sane browser-space default for a panel that is
  // opened without a click (tests, `?` harnesses).
  panelAnchorTop: number;
}

// The server-side keys, in payload order. Watching this list is what triggers a `settings` send; iterating it
// keeps `serverSettingsPayload` and any change-watch in lockstep with the payload shape. Two keys differ from
// their payload names: `staticBgEnabled` is sent as `staticBg`, and `trailDriveCapable` as `trailDrive`.
export const SERVER_SETTING_KEYS = [
  "refreshRate",
  "freezeParticles",
  "freezeSpines",
  "streamClientDecor",
  "streamClientTweens",
  "freezeDecor",
  "tweenReplay",
  "staticBgEnabled",
  "trailDriveCapable"
] as const;

// ---------------------------------------------------------------------------------------------------------
// Web-storage layer
// ---------------------------------------------------------------------------------------------------------
//
// The key, the seam and the raw blob read live in `settingsStorage.ts` — a leaf `render/quality.ts` can also
// import (it resolves this device's tier from the saved `quality` below). Re-exported here because this module
// is where everything else asks for them.

export { MIRROR_SETTINGS_STORAGE_KEY, type MirrorSettingsStorage };

/** Fields a viewer can set IN THE PANEL — exactly the fields that are saved. */
export type PersistedSettingKey =
  | "renderer"
  | "stage"
  | "textMethod"
  | "quality"
  | "shaderMode"
  | "particleMode"
  | "streamStillsPreference"
  | "streamPacing"
  | "streamShaderMode"
  | "streamParticleMode"
  | "streamCompressedTextures"
  | "streamStaticBg"
  | "streamStaticBgMode"
  | "streamClientDecor"
  | "streamClientTweens"
  | "streamReceiverWorker"
  | "streamLowLatencyCanvas"
  | "streamLowLatencyFloatBuffer"
  | "safeAreaPaddingEnabled"
  | "stretchEnabled"
  | "raiseHeldCard"
  | "unfocusOnRelease"
  | "tapToFocus"
  | "confirmTap"
  | "raiseHandCards"
  | "uiScaling"
  | "backstopOcclusion"
  | "staticBgEnabled"
  | "reproRecorder"
  | "latencyOverlay"
  | "audio"
  | "refreshRate"
  | "tweenReplay";

export const PERSISTED_SETTING_KEYS: readonly PersistedSettingKey[] = [
  // The new-renderer checkbox. A new key in the existing versioned blob needs no bump: older builds ignore it.
  "renderer",
  "stage",
  "textMethod",
  // PERSISTED, and load-bearing beyond the panel: quality.ts reads this same saved value to resolve the device
  // tier before auto-detection (see QualityChoice).
  "quality",
  "shaderMode",
  "particleMode",
  "streamStillsPreference",
  "streamPacing",
  "streamShaderMode",
  "streamParticleMode",
  "streamCompressedTextures",
  "streamStaticBg",
  "streamStaticBgMode",
  "streamClientDecor",
  "streamClientTweens",
  "streamReceiverWorker",
  "streamLowLatencyCanvas",
  "streamLowLatencyFloatBuffer",
  "safeAreaPaddingEnabled",
  "stretchEnabled",
  "raiseHeldCard",
  "unfocusOnRelease",
  "tapToFocus",
  "confirmTap",
  "raiseHandCards",
  "uiScaling",
  "backstopOcclusion",
  "staticBgEnabled",
  // PERSISTED on purpose, even though it is a diagnostic: recording a bug means playing until it happens, which
  // spans reloads and reconnects, and a switch that forgot itself every page load would be useless for exactly
  // the intermittent bugs it exists to catch. The build flag is what takes it away again (see the field).
  "reproRecorder",
  "latencyOverlay",
  "audio",
  "refreshRate",
  "tweenReplay"
] as const;

// The DENYLIST, stated as data so a new field can't quietly join the saved set by accident (a spec asserts the
// two lists together cover every key of MirrorSettings):
//   freeze*/streamFreezeSpines — HOST truth. The serving instance reports what IT has frozen and the panel adopts that per
//                      connection; a saved copy would push a stale answer onto a different game.
//   panelOpen/Anchor — momentary UI (and the anchor is a measured pixel of a layout that no longer exists).
//   effectModePinned — a per-session flag for the adaptive controller, not a preference.
//   spineMode        — dev-only `?spineMode=` override; no panel control, so nothing user-set to save.
//   gamepad          — same shape as spineMode: a `?gamepad=off` lever with no panel control (see the field), so
//                      there is no viewer-set value to remember. It moves to the saved set the day the panel
//                      grows a checkbox for it.
//   keyboard         — the keyboard capture's twin of `gamepad`, for the same reason and on the same terms.
//   runtimeRenderer  — the live renderer; it drops to `mirror` when a stream fails, and `renderer` stays saved.
//   renderStream*    — the QA endpoint is per session (`?renderStream=`), like every endpoint: a stream address
//                      describes one host's seat, never this viewer. The QA carrier (`?rsCarrier=`) is also session-only.
export const NEVER_PERSISTED_SETTING_KEYS = [
  "runtimeStage",
  "runtimeRenderer",
  "renderStreamUrl",
  "renderStreamCarrier",
  "effectModePinned",
  "spineMode",
  "gamepad",
  "keyboard",
  "freezeParticles",
  "freezeSpines",
  "streamFreezeSpines",
  "streamDecorFrozen",
  "streamIntentsFrozen",
  "streamPacingFallback",
  "freezeDecor",
  // textEffects — the GAME's setting, not this viewer's. Same reasoning as the freezes: a saved copy would speak
  // for a preference that has since moved, and there is no panel control here to correct it with.
  "textEffects",
  // trailDriveCapable — a CAPABILITY of the build that is running, not a viewer choice. Saving it would let an old
  // stored `true` speak for a build that can no longer drive the trail root (and a stored `false` would silently
  // hold the host's lever off for every viewer on this device, forever, with no panel control to clear it).
  "trailDriveCapable",
  "panelOpen",
  "panelAnchorTop"
] as const;

export type StoredMirrorSettings = Partial<Pick<MirrorSettings, PersistedSettingKey>>;

export function parseMirrorRenderer(raw: unknown): MirrorRenderer | undefined {
  return raw === "mirror" || raw === "stream" ? raw : undefined;
}

/** `?renderStream=`: an absolute ws(s) URL, or null. Anything else is dropped rather than half-used. */
export function parseRenderStreamUrl(raw: string | null): string | null {
  if (!raw) return null;
  try {
    const url = new URL(raw);
    return url.protocol === "ws:" || url.protocol === "wss:" ? url.href : null;
  } catch {
    return null;
  }
}

/** `?rsCarrier=auto|websocket|webtransport`; anything else is `auto`. */
export function parseRenderStreamCarrier(raw: string | null): RenderStreamCarrierChoice {
  return raw === "websocket" || raw === "webtransport" ? raw : "auto";
}

function boolValue(raw: unknown): boolean | undefined {
  return typeof raw === "boolean" ? raw : undefined;
}

// A saved quality choice. "auto" is a real value here (not an absent one), so a viewer who deliberately hands the
// device back to auto-detection keeps that across reloads. Tier names go through the same parser the URL uses, so
// an unknown or retired name is dropped and the default applies.
function qualityChoiceValue(raw: unknown): QualityChoice | undefined {
  if (typeof raw !== "string") {
    return undefined;
  }
  if (raw.toLowerCase() === "auto") {
    return "auto";
  }
  return parseRenderQualityTier(raw) ?? undefined;
}

function effectModeValue(raw: unknown): EffectMode | undefined {
  return typeof raw === "string" && (EFFECT_MODES as readonly string[]).includes(raw)
    ? (raw as EffectMode)
    : undefined;
}

function refreshRateValue(raw: unknown): number | undefined {
  if (typeof raw !== "number" || !Number.isFinite(raw)) {
    return undefined;
  }
  // Out of the slider's range is not a value this panel could have produced — treat it as corrupt rather than
  // clamping it into something the viewer never chose.
  return raw >= REFRESH_RATE_MIN && raw <= REFRESH_RATE_MAX ? raw : undefined;
}

// Per-key validation, so a hand-edited / half-written / older-schema blob can only ever DROP fields — never feed
// the store a mode string the renderer doesn't know or an fps the host would refuse.
const STORED_VALIDATORS: { [K in PersistedSettingKey]: (raw: unknown) => MirrorSettings[K] | undefined } = {
  renderer: parseMirrorRenderer,
  stage: (raw) => raw === "dom" || raw === "canvas" ? raw : undefined,
  textMethod: parseTextMethod,
  quality: qualityChoiceValue,
  shaderMode: effectModeValue,
  particleMode: effectModeValue,
  streamStillsPreference: boolValue,
  streamPacing: (raw) => raw === "fidelity" || raw === "balanced" ? raw : undefined,
  streamShaderMode: (raw) => raw === "dynamic" || raw === "static" ? raw : undefined,
  streamParticleMode: (raw) => raw === "dynamic" || raw === "static" ? raw : undefined,
  streamCompressedTextures: boolValue,
  streamStaticBg: boolValue,
  streamStaticBgMode: (raw) => raw === "client" || raw === "host" ? raw : undefined,
  streamClientDecor: boolValue,
  streamClientTweens: boolValue,
  streamReceiverWorker: boolValue,
  streamLowLatencyCanvas: boolValue,
  streamLowLatencyFloatBuffer: boolValue,
  safeAreaPaddingEnabled: boolValue,
  stretchEnabled: boolValue,
  raiseHeldCard: boolValue,
  unfocusOnRelease: boolValue,
  tapToFocus: boolValue,
  confirmTap: boolValue,
  raiseHandCards: boolValue,
  uiScaling: boolValue,
  backstopOcclusion: boolValue,
  staticBgEnabled: boolValue,
  reproRecorder: boolValue,
  latencyOverlay: boolValue,
  audio: boolValue,
  refreshRate: refreshRateValue,
  tweenReplay: boolValue
};

/** The viewer's saved panel choices: only known keys, only values that pass validation. Never throws. */
export function readStoredMirrorSettings(
  storage: MirrorSettingsStorage | null = defaultSettingsStorage()
): StoredMirrorSettings {
  const record = readSettingsRecord(storage);
  const out: StoredMirrorSettings = {};
  if (!record) {
    return out;
  }
  for (const key of PERSISTED_SETTING_KEYS) {
    const value = STORED_VALIDATORS[key](record[key]);
    if (value !== undefined) {
      // Each validator returns exactly MirrorSettings[key]; the per-key typing is lost by the loop.
      (out as Record<string, unknown>)[key] = value;
    }
  }
  return out;
}

/** Whether this viewer has a SAVED value for one field (MirrorApp asks about `refreshRate` — see its seed rule). */
export function hasStoredMirrorSetting(
  key: PersistedSettingKey,
  storage: MirrorSettingsStorage | null = defaultSettingsStorage()
): boolean {
  return readStoredMirrorSettings(storage)[key] !== undefined;
}

/**
 * Save ONE field the viewer just changed in the panel.
 *
 * Per-field on purpose: the whole store is never written, so a value that came from a URL override (or from the
 * host's own reported state) can't ride along into the saved set behind a change the viewer made to something
 * else. Re-reads + re-validates first, so a foreign/corrupt blob is pruned rather than grown. Best-effort: a
 * browser that refuses storage just doesn't remember.
 */
export function persistMirrorSetting<K extends PersistedSettingKey>(
  key: K,
  value: MirrorSettings[K],
  storage: MirrorSettingsStorage | null = defaultSettingsStorage()
): void {
  if (!storage) {
    return;
  }
  const next: StoredMirrorSettings = { ...readStoredMirrorSettings(storage), [key]: value };
  try {
    storage.setItem(MIRROR_SETTINGS_STORAGE_KEY, JSON.stringify(next));
  } catch {
    // Quota / private mode — the session keeps the value in RAM, it just won't survive a reload.
  }
}

/** Forget every saved choice (tests, and a future "reset to defaults" affordance). */
export function clearStoredMirrorSettings(storage: MirrorSettingsStorage | null = defaultSettingsStorage()): void {
  if (!storage) {
    return;
  }
  try {
    if (storage.removeItem) {
      storage.removeItem(MIRROR_SETTINGS_STORAGE_KEY);
    } else {
      storage.setItem(MIRROR_SETTINGS_STORAGE_KEY, "{}");
    }
  } catch {
    // Nothing to do — a storage that refuses removal also refused the write that created this.
  }
}

// ---------------------------------------------------------------------------------------------------------

// The freeze truth a `session` envelope reports for the instance serving that connection. Tri-state per field: a
// boolean is that instance's real state; null/undefined means the state is unavailable — and an unknown field must
// leave the store alone rather than seed a guess.
export interface ReportedHostFreezes {
  freezeParticles?: boolean | null;
  freezeSpines?: boolean | null;
  freezeDecor?: boolean | null;
  // Not a freeze and not seeded with them — same envelope, same tri-state contract, different lifetime. See
  // `adoptGameTextEffects`.
  textEffects?: boolean | null;
}

// Reconcile the "Host performance" checkboxes with what the serving instance actually has frozen. Called ONCE per
// connection, BEFORE that connection's one-shot settings push (MirrorApp), which is what makes the ordering
// deterministic: the panel adopts the instance's truth first, so the push that follows echoes the instance's own
// values back to it (a no-op) instead of stomping them with the client's stale defaults. Everything after that is
// viewer-driven and flows the other way (store → `settings`).
//
// Why per CONNECTION and not once per session: the host socket and a redirected headless socket are DIFFERENT games
// with different answers (windowed host: nothing frozen; headless seat: all three frozen). Seeding only from the
// first envelope ever seen would push the host's "nothing frozen" onto the headless instance the viewer then joins,
// silently un-freezing it. Returns true when at least one field was seeded (i.e. the host reported).
//
// Note the asymmetry with `refreshRate`/`tweenReplay`, the other two SERVER fields: those ARE the viewer's to
// remember (preferences about their own stream, not truths about the instance), so a saved value wins over the
// envelope and is pushed to the host — see MirrorApp. The freezes are never persisted for exactly this reason.
export function seedServerSettingsFromSession(
  settings: MirrorSettings,
  reported: ReportedHostFreezes | null | undefined
): boolean {
  if (!reported) {
    return false;
  }
  let seeded = false;
  if (typeof reported.freezeParticles === "boolean") {
    settings.freezeParticles = reported.freezeParticles;
    seeded = true;
  }
  if (typeof reported.freezeSpines === "boolean") {
    settings.freezeSpines = reported.freezeSpines;
    seeded = true;
  }
  if (typeof reported.freezeDecor === "boolean") {
    settings.freezeDecor = reported.freezeDecor;
    seeded = true;
  }
  return seeded;
}

/**
 * Adopt the GAME's Settings → Text Effects preference from a `session` envelope.
 *
 * DELIBERATELY NOT PART OF `seedServerSettingsFromSession`, even though it rides the same envelope, because it
 * has the opposite lifetime. The freezes are seeded ONCE per connection: they are levers the viewer then owns in
 * the panel, so a later re-seed would stomp an edit they just made. This one has no panel control and is never
 * the viewer's, so it is re-read on EVERY envelope — which is exactly what makes a mid-run toggle land. The host
 * re-sends a session envelope when the game changes screen, so leaving the game's own settings screen refreshes
 * it with no reconnect.
 *
 * An unreported preference leaves the store alone: absent means "this host cannot say", never "off".
 * Returns true when a value was adopted.
 */
export function adoptGameTextEffects(
  settings: MirrorSettings,
  reported: ReportedHostFreezes | null | undefined
): boolean {
  if (typeof reported?.textEffects !== "boolean") {
    return false;
  }
  settings.textEffects = reported.textEffects;
  return true;
}

// Rust canvas requires a host static background. Image failures do not change the value sent to the host.
// The new renderer draws the live background from the stream, so it never asks for the host's stills.
export function staticBgWireValue(settings: MirrorSettings): boolean {
  if (streamRendererActive(settings)) return false;
  return settings.runtimeStage === "canvas" || settings.staticBgEnabled;
}

// ---------------------------------------------------------------------------------------------------------
// The new renderer (Beta) — forced rows
// ---------------------------------------------------------------------------------------------------------
//
// THE ONE TABLE of what the render-stream does not support yet. While
// `runtimeRenderer === "stream"` each row here is disabled in the panel and SHOWS the value below, which may differ
// from the old renderer's default; its setter refuses. Nothing is ever written: un-checking the beta (or a stream
// failing back to the old renderer) shows every row as the viewer left it. When a feature lands, its row leaves
// this table (and its spec), and the panel binds it normally again.
//
// Rows NOT here are supported as saved: Audio, Safe-area padding, Refresh rate, Show overlay (and the network RTT),
// Widescreen stretch, which updates the active stream's requested width (shared seats use the squarest viewer), and
// Raise hand cards and Readability scaling, which run as opt-in render-stream extension modules
// (stream-ext/raisedHand.ts and viewScale.ts) on the viewer's saved value. Stage is disabled but keeps its saved
// value — see STREAM_DISABLED_ROWS. Tap to focus uses the viewer's setting. The input channel
// (streamInput.ts) implements the touch two-step on the hit item's identity. Raise held card, Un-focus on release
// and Confirm tap leave this table too: they run as the held-card and confirm-tap stream-ext modules plus the input
// channel's peek / confirm gestures. Spine freeze, shaders, particles and static background use their own stream-scoped
// keys instead of the old renderer's defaults.
export type StreamForcedKey =
  | "quality"
  | "backstopOcclusion" | "reproRecorder" | "freezeParticles";

export const STREAM_RENDER_OVERRIDES: { readonly [K in StreamForcedKey]: MirrorSettings[K] } = {
  // No client lever: the stream draws what the game draws.
  quality: "high",
  // A DOM-mirror compositing optimization.
  backstopOcclusion: false,
  // Records the node-geometry wire and input, neither of which exists here.
  reproRecorder: false,
  // A freeze on the streaming seat would freeze what is streamed.
  freezeParticles: false
};

/** Rows disabled under the new renderer that keep showing their saved value (they choose between old backends). */
export const STREAM_DISABLED_ROWS = ["stage"] as const;

/** Whether the new renderer is what draws the game now (the forced rows apply). */
export function streamRendererActive(settings: MirrorSettings): boolean {
  return settings.runtimeRenderer === "stream";
}

/** The forced value of one row while the new renderer draws, or undefined when the row is the viewer's. */
export function streamForcedValue<K extends StreamForcedKey>(settings: MirrorSettings, key: K): MirrorSettings[K] | undefined {
  return streamRendererActive(settings) ? STREAM_RENDER_OVERRIDES[key] : undefined;
}

/**
 * What the settings panel SHOWS for a row: the stream-specific choice or forced value, else the Rust canvas overlay (for
 * the render rows it owns), else the store. A read-only overlay — never a write.
 *
 * Deliberately separate from `effectiveMirrorRenderSettings`, which is the DOM/canvas renderer's own input: the
 * stream unmounts that renderer, and flipping its inputs on the way out would only make it rebuild effect
 * runtimes it is about to dispose.
 */
export function effectivePanelSetting<K extends StreamForcedKey | "shaderMode" | "particleMode" | "staticBgEnabled" | "freezeSpines" | "freezeDecor" | "tweenReplay">(settings: MirrorSettings, key: K): MirrorSettings[K] {
  if (streamRendererActive(settings)) {
    if (key === "shaderMode") return settings.streamShaderMode as MirrorSettings[K];
    if (key === "particleMode") return settings.streamParticleMode as MirrorSettings[K];
    if (key === "staticBgEnabled") return settings.streamStaticBg as MirrorSettings[K];
    if (key === "freezeSpines") return settings.streamFreezeSpines as MirrorSettings[K];
    if (key === "freezeDecor") return settings.streamClientDecor as MirrorSettings[K];
    if (key === "tweenReplay") return settings.streamClientTweens as MirrorSettings[K];
  }
  const forced = key in STREAM_RENDER_OVERRIDES ? streamForcedValue(settings, key as StreamForcedKey) : undefined;
  if (forced !== undefined) return forced as MirrorSettings[K];
  const canvasOverlay: Partial<MirrorSettings> = effectiveMirrorRenderSettings(settings);
  return key in RUST_RENDER_SETTINGS ? canvasOverlay[key] as MirrorSettings[K] : settings[key];
}

/** Rust's supported scene contract is an overlay, never a write to DOM preferences. */
type EffectiveMirrorRenderSettings = {
  quality: QualityChoice; shaderMode: EffectMode; particleMode: EffectMode;
  staticBgEnabled: boolean; spineMode: SpineMode;
};
const RUST_RENDER_SETTINGS: EffectiveMirrorRenderSettings = {
  quality: "very-low", shaderMode: "off", particleMode: "off",
  staticBgEnabled: true, spineMode: "static"
};

export function effectiveMirrorRenderSettings(settings: MirrorSettings): EffectiveMirrorRenderSettings {
  return settings.runtimeStage === "canvas" ? RUST_RENDER_SETTINGS : settings;
}

let rustQualityBase: RenderQuality | undefined;
let rustQualityCached: RenderQuality | undefined;
export function effectiveMirrorQuality(settings: MirrorSettings = mirrorSettings): RenderQuality {
  const base = renderQuality();
  if (settings.runtimeStage !== "canvas") return base;
  if (rustQualityBase !== base || !rustQualityCached) {
    rustQualityBase = base;
    rustQualityCached = rustCanvasRenderQuality(base);
  }
  return rustQualityCached;
}

// Extract just the SERVER-side fields as a `settings` payload (drops the client-only render toggles + UI state).
// Two entries' payload keys differ from their store keys: `staticBgEnabled` is sent as `staticBg`, and
// `trailDriveCapable` is sent as `trailDrive`.
//
// Old-renderer freeze preferences are sent unchanged; stream spine stills use their own optional field.
// The native capture override controls suspension. `staticBg`
// off (see staticBgWireValue) and `tweenReplay` off (it only feeds the node-mirror wire, which nobody watches while
// the stream draws); every other field is sent as saved — `refreshRate` is the one that matters, since the capture
// publishes per host frame. The store is untouched, so the next push after the beta is switched off restores the
// instance's freezes and its tween replay.
export function serverSettingsPayload(settings: MirrorSettings, staticBackgroundUrl?: string | null, seatStaticBackgroundId = ""): MirrorSettingsPayload {
  const stream = streamRendererActive(settings);
  const hostStaticBg = settings.streamStaticBg && settings.streamStaticBgMode === "host";
  let source = "";
  if (stream && hostStaticBg && staticBackgroundUrl) {
    const url = tunnelRequestUrl(staticBackgroundUrl, hostBase() || "http://background.invalid");
    source = url.pathname + url.search;
  }
  return {
    refreshRate: settings.refreshRate,
    freezeParticles: settings.freezeParticles,
    freezeSpines: settings.freezeSpines,
    freezeDecor: settings.freezeDecor,
    tweenReplay: stream ? false : settings.tweenReplay,
    staticBg: staticBgWireValue(settings),
    trailDrive: settings.trailDriveCapable,
    ...(stream ? {
      streamStaticBg: hostStaticBg,
      streamStaticBgSource: source,
      streamStaticBgSourceFor: source ? seatStaticBackgroundId : "",
      streamClientDecor: settings.streamClientDecor,
      streamClientTweens: settings.streamClientTweens
    } : {}),
    ...(stream && settings.streamParticleMode === "static" ? { streamStaticParticles: true } : {})
  };
}

// A "default-ON, `?flag=off` disables it" query switch, as a TRI-state: null when the param is absent at all.
// The absent case is what the storage layer needs — the old `get(x) !== "off"` idiom couldn't tell "the viewer
// asked for it" from "nobody said anything", so a URL that says nothing would have overwritten a saved choice.
function urlOffFlag(params: URLSearchParams, key: string): boolean | null {
  if (!params.has(key)) {
    return null;
  }
  return params.get(key) !== "off";
}

export interface CreateMirrorSettingsOptions {
  /** Injectable web-storage seam. Omit for localStorage; pass `null` for a store that reads/writes nothing. */
  storage?: MirrorSettingsStorage | null;
  /**
   * Whether THIS BUILD compiled in the repro recorder's UI (buildFlags' `REPRO_UI_ENABLED`). Injectable so a
   * test can exercise the excluded build without a second bundle. See `reproRecorder`'s layering below.
   */
  reproUiEnabled?: boolean;
  /** Injectable browser identity for first-visit renderer and layout defaults. */
  userAgent?: string | null;
  maxTouchPoints?: number;
}

// Build a fresh reactive store, layering defaults < tier floor < saved choices < URL query (see the module
// header). `search` and `options.storage` are injectable for tests.
export function createMirrorSettings(
  quality: RenderQuality = renderQuality(),
  search: string = typeof window !== "undefined" ? window.location.search : "",
  options: CreateMirrorSettingsOptions = {}
): MirrorSettings {
  const params = new URLSearchParams(search);
  const saved = readStoredMirrorSettings(options.storage === undefined ? defaultSettingsStorage() : options.storage);
  const reproUiEnabled = options.reproUiEnabled ?? REPRO_UI_ENABLED;
  const userAgent = options.userAgent === undefined
    ? (typeof navigator === "undefined" ? null : navigator.userAgent) : options.userAgent;
  const maxTouchPoints = options.maxTouchPoints === undefined
    ? (typeof navigator === "undefined" ? 0 : navigator.maxTouchPoints) : options.maxTouchPoints;
  const stage = params.get("stage") === "dom" || params.get("stage") === "canvas"
    ? params.get("stage") as "dom" | "canvas"
    : saved.stage ?? (isWebKitBrowser(userAgent, maxTouchPoints) ? "canvas" : seatEnumSetting("stage", ["dom", "canvas"]));
  // `?renderer=` wins for the session, then the saved checkbox. `runtimeRenderer` starts on the old renderer and is
  // promoted by `syncRuntimeRenderer` (renderStreamAvailability.ts) once the feature is known to be available.
  const renderer = parseMirrorRenderer(params.get("renderer")) ?? saved.renderer ?? seatEnumSetting("renderer", ["mirror", "stream"]);
  const streamLite = isBrowserTouchDevice();
  return reactive<MirrorSettings>({
    renderer,
    runtimeRenderer: "mirror",
    renderStreamUrl: parseRenderStreamUrl(params.get("renderStream")),
    renderStreamCarrier: parseRenderStreamCarrier(params.get("rsCarrier")),
    stage,
    textMethod: parseTextMethod(params.get("textMethod")) ?? saved.textMethod
      ?? seatEnumSetting("text_method", TEXT_METHODS.map(method => method.id)),
    runtimeStage: stage,
    // THE QUALITY ROW. `?quality=` wins for the session so the panel tells the truth about the tier this page is
    // actually running (quality.ts resolved it from the same param), then the viewer's saved rung, then `auto`.
    // Seeding the FIELD is all this does — the preset rows are written only when a control in the panel is
    // operated, because `?quality=high` has always meant "tier high, rows as configured" and bench cells that
    // pair it with `?shaders=`/`?particles=` depend on that.
    quality: parseRenderQualityTier(params.get("quality")) ?? saved.quality ?? DEFAULT_QUALITY_CHOICE,
    // `?shaders=` / `?particles=` win for the session (the documented way to A/B an effect from a link); then the
    // viewer's saved choice; then the seeded product default (`static`, or `off` on iOS — seededShaderMode).
    // Note the position of that last term: it is where the bare constant used to be, so a saved choice and a URL
    // override both still outrank it. The device contributes one thing ABOVE all of them, the hard-off lane,
    // applied as a floor so the panel never offers a mode that physically cannot run.
    shaderMode: shadersHardOff(quality)
      ? "off"
      : (effectModeOverride(search, "shaders") ?? saved.shaderMode ?? seededShaderMode(quality)),
    particleMode: particlesHardOff(quality)
      ? "off"
      : (effectModeOverride(search, "particles") ?? saved.particleMode ?? seededParticleMode(quality)),
    streamFreezeSpines: seatBoolSetting("stream_freeze_spines"),
    streamStillsPreference: saved.streamStillsPreference,
    streamPacing: STORED_VALIDATORS.streamPacing(params.get("pacing")) ?? saved.streamPacing
      ?? seatEnumSetting("stream_pacing", STREAM_PACING_MODES),
    streamPacingFallback: false,
    // Shaders, particles and spines stay live everywhere: they cost little and a frozen one loses fidelity.
    streamShaderMode: saved.streamShaderMode ?? seatEnumSetting("stream_shaders", STREAM_SHADER_MODES),
    streamParticleMode: saved.streamParticleMode ?? seatEnumSetting("stream_particles", STREAM_PARTICLE_MODES),
    // On for phones and tablets (graphics and heap memory), off for desktop browsers, which take block textures.
    streamCompressedTextures: saved.streamCompressedTextures ?? (streamLite || seatBoolSetting("stream_compressed_textures")),
    // The background is the one lite row phones and tablets default to: it is the GPU-heavy layer, and the weakest
    // part of a phone is its GPU. The client freezes it from textures (`streamStaticBgMode` "client").
    streamStaticBg: saved.streamStaticBg ?? (streamLite || seatBoolSetting("stream_static_bg")),
    streamStaticBgMode: saved.streamStaticBgMode ?? seatEnumSetting("stream_static_bg_mode", ["client", "host"]),
    streamClientDecor: saved.streamClientDecor ?? seatBoolSetting("stream_freeze_decor"),
    streamClientTweens: saved.streamClientTweens ?? seatBoolSetting("stream_tween_replay"),
    streamReceiverWorker: params.get("receiverWorker") === "0" ? false
      : urlOffFlag(params, "receiverWorker") ?? saved.streamReceiverWorker ?? seatBoolSetting("stream_receiver_worker"),
    streamLowLatencyCanvas: params.get("lowLatencyCanvas") === "0" ? false
      : urlOffFlag(params, "lowLatencyCanvas") ?? saved.streamLowLatencyCanvas
        ?? (!lowLatencyCanvasSeedOff(quality) && seatBoolSetting("stream_low_latency_canvas")),
    streamLowLatencyFloatBuffer: saved.streamLowLatencyFloatBuffer ?? (lowLatencyFloatBufferSeedOn(quality) || seatBoolSetting("stream_low_latency_float_buffer")),
    streamDecorFrozen: false,
    streamIntentsFrozen: false,
    effectModePinned: false,
    safeAreaPaddingEnabled: saved.safeAreaPaddingEnabled ?? (isIphonePlatform(userAgent) || seatBoolSetting("safe_area_padding")),
    stretchEnabled: urlOffFlag(params, "stretch") ?? saved.stretchEnabled ?? seatBoolSetting("stretch"),
    raiseHeldCard: urlOffFlag(params, "raiseCard") ?? saved.raiseHeldCard ?? seatBoolSetting("raise_held_card"),
    unfocusOnRelease: urlOffFlag(params, "unfocus") ?? saved.unfocusOnRelease ?? seatBoolSetting("unfocus_on_release"),
    tapToFocus: urlOffFlag(params, "tapFocus") ?? saved.tapToFocus ?? seatBoolSetting("tap_to_focus"),
    confirmTap: urlOffFlag(params, "confirmTap") ?? saved.confirmTap ?? seatBoolSetting("confirm_tap"),
    // READABLE-HAND MODE. Query wins for the session, then the viewer's saved choice, then the product default:
    // off everywhere until the viewer deliberately enables it.
    raiseHandCards: urlOffFlag(params, "raiseHand") ?? saved.raiseHandCards ?? seatBoolSetting("raise_hand_cards"),
    // READABILITY SCALING (see the field): ON everywhere by default — the enlargements are what make the mirror
    // playable on a phone, and a desktop viewer comparing against the game turns them off deliberately.
    uiScaling: urlOffFlag(params, "uiScale") ?? saved.uiScaling ?? seatBoolSetting("ui_scaling"),
    // BROWSER GAMEPAD: on unless the URL says otherwise. Nothing saved to layer over — see the denylist entry.
    gamepad: urlOffFlag(params, "gamepad") ?? true,
    // BROWSER KEYBOARD: the same, on the same terms.
    keyboard: urlOffFlag(params, "keyboard") ?? true,
    spineMode: parseSpineMode(params.get("spineMode")),
    backstopOcclusion: urlOffFlag(params, "backstopOcclude") ?? saved.backstopOcclusion ?? seatBoolSetting("backstop_occlusion"),
    staticBgEnabled: urlOffFlag(params, "staticBg") ?? saved.staticBgEnabled ?? seatBoolSetting("static_bg"),
    // REPRO RECORDER. `?repro=on|off` wins for the session; otherwise the viewer's saved choice — but ONLY in a
    // build that still shows the switch. In an excluded build the saved value is dropped rather than layered, so
    // a `true` left behind by a previous build cannot arm a recorder the viewer has no way to see or stop. Note
    // the order: the URL param is read either way, which is what keeps the support escape hatch working there.
    reproRecorder: urlOffFlag(params, "repro") ?? (reproUiEnabled ? (saved.reproRecorder ?? false) : false),
    latencyOverlay: saved.latencyOverlay ?? seatBoolSetting("latency_overlay"),
    audio: saved.audio ?? seatBoolSetting("audio"),
    // A saved refresh rate is this viewer's preference and outranks the host's reported baseline — MirrorApp skips
    // its session seed when one exists, so the on-connect push carries the saved value to the game.
    refreshRate: saved.refreshRate ?? DEFAULT_REFRESH_RATE,
    // Local defaults while no session measurement is available. A reported state overwrites these per connection
    // via seedServerSettingsFromSession before the first push.
    // Never persisted — they describe the instance, not the viewer.
    freezeParticles: seatBoolSetting("freeze_particles"),
    freezeSpines: seatBoolSetting("freeze_spines"),
    freezeDecor: seatBoolSetting("freeze_decor"),
    tweenReplay: saved.tweenReplay ?? seatBoolSetting("tween_replay"),
    // The game's default, and the right answer for a host that cannot report its preference: a viewer who has
    // never turned text effects off should see the text move.
    textEffects: true,
    // Capability, declared by the build rather than chosen by the viewer: the current browser always drives
    // the trail root. Deliberately NOT layered over a saved value — see the denylist entry.
    trailDriveCapable: true,
    panelOpen: false,
    panelAnchorTop: 56
  });
}

// The app-wide singleton the panel + MirrorView + MirrorApp all share.
export const mirrorSettings = createMirrorSettings();

// `spineMode` off the raw object, bypassing the reactive Proxy's `get` trap — PERF: `isCreaturePlaceholderNode`,
// `isSpineClipNode`, `isSpineStillMode` and `isGeoclipPlaybackEnabled` (creaturePlaceholder.ts, spineAttributes.ts)
// call this once per node on every producer build, and the dependency-tracking `get` trap `reactive()` installs
// cost ~29ms of a phone trace there for a field nothing ever reassigns outside the parse above (`spineMode` has no
// panel control and is never persisted — see NEVER_PERSISTED_SETTING_KEYS). `toRaw` returns the exact object the
// Proxy writes through, so this is a live read of that object's CURRENT field, not a frozen snapshot: a direct
// `mirrorSettings.spineMode = …` (a spec standing in for a `?spineMode=` reload) is visible here immediately,
// same as reading the proxy — the only thing this skips is the trap itself.
const mirrorSettingsRaw: MirrorSettings = toRaw(mirrorSettings);

export function rawSpineMode(): SpineMode {
  return mirrorSettingsRaw.spineMode;
}

// `effectiveMirrorRenderSettings(mirrorSettings).spineMode`, without the Proxy `get` trap on `spineMode` — same
// canvas-forces-static rule (`RUST_RENDER_SETTINGS.spineMode` is always `"static"`), same result by construction.
// `runtimeStage` stays a live Proxy read: unlike `spineMode` it DOES change after load (a failed Rust canvas
// falls back to DOM — see the field), so only the field that is provably load-time-only moves off the proxy.
export function effectiveSpineMode(): SpineMode {
  return mirrorSettings.runtimeStage === "canvas" ? RUST_RENDER_SETTINGS.spineMode : rawSpineMode();
}
