// STATE → DRAW LIST for the single-canvas mirror stage.
//
// One walk over the paint order (`paintOrder.ts`) that composes what the DOM backend composes — global transform,
// cascaded opacity, cascaded tint, hidden-ness, clip scopes — and, at each node, asks `paintSpec.ts` for the
// commands that paint it. It produces three things:
//
//   * the DRAW LIST itself (caller-owned; this module pushes into it and never creates one),
//   * the OVERLAY RECORDS — the nodes a flat quad list cannot paint (text, WebGL shader surfaces, particle
//     systems, Spine clips, card trails), handed to the DOM overlay. The `fxSource` gives the two gsw
//     RUNTIME kinds a quad as well: the surface a runtime painted, uploaded as a texture and drawn at the node's
//     own paint index. The classification does not move — the node is still an overlay node, it just also has
//     pixels in the list — so the union oracle the offline gate asserts is untouched.
//   * the HIT ENTRIES — the input surfaces, built during THIS walk rather than a second one, so the two can never
//     describe different geometry (`hitTest.ts`).
//
// COMPOSITION IS THE ORACLE'S. Every rule here is the one `scripts/lib/mirror-probe.mjs`'s `walkResolved`
// reproduces offline, which in turn cites `mirrorRenderer`'s own `visit`:
//   * GLOBAL   — a node with no `transform` inherits its parent's global; a streamed matrix composes onto it.
//   * HIDDEN   — this node or any ancestor `visible:false`, plus the ORPHAN hold (a node naming a parent the map
//                does not hold; drawing it at the stage root would collapse it onto the design origin).
//   * OPACITY  — `modAlpha = modulate?.a ?? opacity`, `selfAlpha = selfModulate?.a ?? 1`. The `modulate.a` half
//                CASCADES to children, the self-modulate half applies to the node's OWN paint only.
//   * TINT     — the same split on RGB: `childTint = parentTint × modulate.rgb`, `ownTint = childTint ×
//                self_modulate.rgb` (`mirrorRenderer`'s `childTint` / `ownTint`). Premultiplied into the quad.
// The offline gate (`scripts/verify-canvas-drawlist.mjs`) asserts the two agree node for node on every recording.
//
// THE OVERRIDE CHANNELS. Four inputs let a caller substitute what a node is DRAWN at without touching the wire
// state it was streamed with — the canvas equivalent of the DOM backend writing a style onto an element:
//   * `transformOverrides` — an ABSOLUTE rendered global (a tween/flight sample, and M1a's spread placement).
//   * `alphaOverrides`     — an animated `modulate.a` / `self_modulate.a`, on the same cascade/own-paint split.
//   * `cosmeticOffsets`    — a design-space translate INHERITED by the subtree (the held-card lift, eager scroll).
//   * `captureGlobals`     — the read-back half: what the walk actually baked, for a named handful of nodes.
// `mGame` — the true 1920-space pose a tap is answered with — is deliberately blind to all four.
//
// THE WIDE-SCREEN SPREAD (M1a) is computed HERE, in this walk, by `@/mirror/spreadLayout` — the same pure module
// the DOM walk calls. It is not an override channel: a node's shift is a function of the context its ancestors
// handed it, so it has to be threaded down the walk that is already threading everything else. `SpreadCtx` rides
// beside the transform chain; the node's own absolute `dx` is added to its DRAWN origin (`gSpread`) and to nothing
// else, so `gGame` — what a tap sends — stays true 1920-space at every viewport. At `spreadFactor === 1` the whole
// thing short-circuits to a frozen root context and never allocates.
//
// THE VIEW SCALE rides the same way, through `@/mirror/viewScaleLayout` — again the module the DOM walk uses.
// The DOM applies a stamp by PREPENDING a design-space matrix onto the item's element and letting CSS nesting
// cascade it, so a descendant renders at `V_ancestors · mDesign_N · gStretched_child`: the accumulated stamp
// product LEFT-multiplies the child's own spread-shifted global. A flat list has no nesting, so `vsIn` — that
// product — is threaded down the walk and `gScaled = vsSelf · gSpread` at each node.
//
//   FOLDING THE STAMP INTO `gRaw` INSTEAD WOULD BE WRONG. `gRaw` is what children compose against, and a child's
//   own spread shift `dx` is added AFTER that composition — so folding would leave the child's `dx` UNSCALED
//   while the DOM scales it, an error of `(k−1)·dx` that is exactly 0 at 16:9 and up to ~60 px on the shop's
//   2520-wide stage. `canvasViewScale.spec`'s S9 is that property.
//
// `gGame` is never touched (taps stay true), `gRaw` is never touched (the cascade is the stamp product's job),
// and `capturedGlobals` keeps banking the PRE-scale `gSpread` — the DOM twin writes `el.style.transform` straight
// to the element, bypassing its style cache, so the placement it retains is pre-scale too.
//
// WHAT IS NOT HERE YET, and where it lands:
//   * INCREMENTAL PATCHING. This is a FULL rebuild, every time. The three-tier plan slots in as follows, and the
//     seams for all three already exist:
//       tier 1 — STRUCTURAL (a new `state.orderedIds` reference, or a keyframe): rebuild everything. Today's path;
//                `PaintOrderCache` already detects the signal and drops its sibling sorts on it.
//       tier 2 — SUBTREE (a changed node's paint/clip/box): re-emit the commands inside that node's
//                `[spanStart, spanEnd)` interval. The interval is exactly why `paintOrder` computes spans and
//                asserts they are contiguous — a subtree is one splice, not a scatter.
//       tier 3 — NUMERIC (a transform or a `modulate:a` tween, the dominant hint kinds):
//                overwrite the affected commands' floats in place, with no re-walk at all. That needs a per-node
//                command RANGE, which is what `NodeCommandRange` below records.
//
// Self-contained per the mirror decoupling rule, and — like `paintSpec` — carrying NO RUNTIME dependency on
// `@godot-scene-web/canvas`: the list is injected, so this module runs unchanged under bare Node in the gate.

import type { DrawList } from "@godot-scene-web/canvas";

import { IDENTITY_AFFINE, affineMul, type Affine } from "@/mirror/affine";
import { clipAxisOn } from "@/mirror/nodeStyles";
import { isMapStrokeNode } from "@/mirror/renderer/sharedFlightPolicy";
import { isCombatPileContainer } from "@/mirror/renderer/interactionPolicy";
import { clipAxisOutsetFor } from "@/mirror/renderer/staticBackgroundPolicy";
import {
  MIRROR_DESIGN_WIDTH,
  nodeTypeLeaf,
  type MirrorColor,
  type MirrorNode,
  type MirrorState
} from "@/mirror/sceneTree";
import {
  computeViewScaleStamp,
  designAabbOf,
  opensCardRewardScreen,
  resolveViewScaleForNode,
  viewScaleNominalBox,
  viewScaleStampMatrix,
  type ViewScaleEnv,
  type ViewScaleStamp,
  type ViewScaleStampIndex
} from "@/mirror/viewScaleLayout";
import { computeTipScaleStamp, type TipScaleEnv } from "@/mirror/tipScaleLayout";
import type { TipAabb } from "@/mirror/hoverTipScaleMath";
import { TOOLTIP_TYPE } from "@/mirror/raise/constants";
import { auditSpreadClaim, resetSpreadAudit } from "@/mirror/canvas/spreadAudit";
import {
  applyDrawnFieldRebase,
  computeSpread,
  createSpreadOut,
  rootSpreadCtx,
  spreadDrawBox,
  writeChildSpreadCtx,
  childParentWidth as spreadChildParentWidth,
  type SpreadAffine,
  type SpreadCtx,
  type SpreadEnv,
  type SpreadOut
} from "@/mirror/spreadLayout";

import {
  NO_CLIP_SCOPES,
  buildHitEntry,
  isHitSurfaceCandidate,
  resolveSceneInfo,
  type ClipScope,
  type HitEntry
} from "@/mirror/canvas/hitTest";
import { buildPaintOrder, paintOrderAssertsOn, type PaintOrder } from "@/mirror/canvas/paintOrder";
import {
  beginHiddenMemoBuild,
  type HiddenMemoRecording
} from "@/mirror/canvas/hiddenSubtreeMemo";
import {
  FX_QUAD_KINDS,
  canvasBlend,
  classifyNode,
  createPaintScratch,
  emitFxQuad,
  emitNodePaint,
  emitSpineQuad,
  emitTextGlyphs,
  emitTextQuad,
  emitTrailQuads,
  nodeClipSpec,
  overlayRecordFor,
  placedBoxAabbInto,
  type NodeClass,
  type NodePaintInput,
  type OverlayKind,
  type OverlayRecord,
  type PaintScratch,
  type PaintSink
} from "@/mirror/canvas/paintSpec";

import {
  composeLocalAnimGlobal,
  spreadEnvFor,
  streamedAlphasOf,
  type BuildDrawListOptions,
  type CapturedGlobal,
  type HiddenWalkSummary,
  type StreamedAlphas
} from "@/mirror/canvas/buildDrawListInputs";
import { BACKSTOP_BLACK_EPS, isStageBackstop, markCoveredOverlays } from "@/mirror/canvas/buildDrawListCoverage";

export {
  composeLocalAnimGlobal,
  spreadEnvFor,
  streamedAlphasOf,
  type AlphaOverride,
  type BuildDrawListOptions,
  type CanvasTipScaleEnv,
  type CapturedGlobal,
  type CosmeticOffset,
  type HiddenWalkSummary,
  type LocalAnim,
  type PinnedLocalSource,
  type SpineQuadSource,
  type SpreadRegistry,
  type StreamedAlphas
} from "@/mirror/canvas/buildDrawListInputs";

/**
 * Where one node's OWN PAINT landed in the list — the handle tier-3 numeric patching will overwrite through.
 *
 * Strictly the node's own commands: not its clip push (that is {@link ClipCommandRange}) and not its children's,
 * which is what makes the range splice-able on its own. A node that painted nothing has no entry.
 */
export interface NodeCommandRange {
  /** First command index the node's own paint contributed. */
  start: number;
  /** One past the last. */
  paintEnd: number;
}

export interface DrawListStats {
  /** Live nodes in the state, and the ones the paint order actually reached. */
  nodes: number;
  ordered: number;
  /** Node classification (see `paintSpec`): `canvas ∪ overlay` is the visible painting set. */
  canvas: number;
  overlay: number;
  skip: number;
  /**
   * `canvas` nodes that pushed NO command — and a faithful result, not a hole.
   *
   * The painting predicate's broadest leg is `node.shaderId != null` (`nodeStyles.nodePaintsContent`): a node with a
   * material counts as painting whatever else it carries. A handful per screen — the top bar's HSV-tinted deck
   * button, a `wind_sway` node with a 0x0 box — carry a shader and NOTHING to apply it to (no texture, no fill).
   * The DOM backend paints nothing for them either: an interior node's shader `filter` rides its SELF layer
   * (`splitSelfStyle`), which has no background to filter. They stay classified `canvas` so the painting set keeps
   * matching the oracle exactly; this counter is how that shows up as a number rather than as a silent gap.
   */
  silent: number;
  overlayByKind: Record<OverlayKind, number>;
  /**
   * EFFECT QUADS pushed this build — shader/particle surfaces drawn from the fx source at their own paint index.
   *
   * Always 0 without a {@link BuildDrawListOptions.fxSource}. It is deliberately
   * NOT a subtraction from `overlayByKind`: an fx node is still an overlay node — it still has a host element
   * carrying gsw's attributes, and the union oracle the offline gate asserts is unchanged. This counts the
   * PIXELS that reached the list, which is the difference between "the surface is wired" and "the surface draws".
   */
  fxQuads: number;
  /**
   * SPINE STILLS pushed as quads this build. Always 0 without
   * {@link BuildDrawListOptions.spineBoxes}; the offline gate and most unit builds pass no source at all.
   *
   * SELECTIVE by design, so this is deliberately far below `overlayByKind.spine`: a still is quadded only when
   * the cover pass says the game paints OVER it, which is the one case a hoisted `<img>` gets wrong. A creature
   * nothing overlaps keeps the element, keeps `spineClip`'s bytes-only still (no decoded RGBA on the GPU at all)
   * and looks identical either way.
   */
  spineQuads: number;
  /**
   * CARD-TRAIL QUADS pushed this build — the cells of every live comet's ribbon, at the trail node's own
   * paint index. Always 0 without a {@link BuildDrawListOptions.trailSource}, and 0 on a screen with nothing
   * flying (a trail exists only while a card is moving).
   *
   * Counted rather than derived from `overlayByKind.trail`, and the two are unrelated numbers: a trail node is an
   * overlay node whether or not it has a live point history, and one stroke contributes up to 141 quads.
   */
  trailQuads: number;
  /**
   * TEXT QUADS pushed this build. 0 without a `textSource`, and 0 for every label the path refused, paced or
   * could not raster — so this against `overlayCounts.text` is how many of a screen's labels the canvas owns.
   */
  textQuads: number;
  /**
   * LABELS drawn as OUTLINE GLYPH RUNS this build, and the runs they produced.
   *
   * 0 without a `glyphSource` — the offline gate has none. Two numbers rather than
   * one because they answer different questions: `textGlyphLabels` against `overlayByKind.text` is how much of a
   * screen the glyph path owns, while `textGlyphRuns` is what the executor will spend draw calls on — hb-gpu
   * carries the run's colour, matrix and SPREAD as UNIFORMS, so runs never merge and this IS the draw-call count.
   * One line costs one run per pass it appears in: shadow, outline and fill, so a shadowed outlined label is
   * three per line. A glyph label never also emits a quad; the two paths are exclusive per label.
   */
  textGlyphLabels: number;
  textGlyphRuns: number;
  /** Commands pushed, by kind. */
  commands: number;
  quads: number;
  ninePatches: number;
  polylines: number;
  glyphRuns: number;
  clips: number;
  maxClipDepth: number;
  /** Distinct texture handles referenced (the batch-key floor). */
  textures: number;
  hitEntries: number;
}

/** A clip scope's command interval: the `clipPush` index and its matching `clipPop`. */
export interface ClipCommandRange {
  push: number;
  pop: number;
}

export interface DrawListBuild {
  order: PaintOrder;
  overlayRecords: OverlayRecord[];
  hitEntries: HitEntry[];
  /** Per-node command ranges, for the tier-3 patcher. Only nodes that pushed something appear. */
  ranges: Map<string, NodeCommandRange>;
  /** Composed own-paint inputs used by local canvas chrome updates. */
  nodePaintInputs: ReadonlyMap<string, NodePaintInput>;
  /**
   * Per-clipper command intervals. THE thing the contiguity invariant is checkable against: a clip scope is one
   * interval of the stream, so the executor can scissor across it and the patcher can splice inside it.
   */
  clipRanges: Map<string, ClipCommandRange>;
  /** Client-only hand control command, emitted in the combat-pile anchor's own paint range. */
  handRaiseChromeCommand: number;
  handRaiseAnchorId: string | null;
  /**
   * The nodes this build drew an EFFECT QUAD for. Empty without a {@link BuildDrawListOptions.fxSource}.
   *
   * The overlay's input, and the reason it is a set rather than a count: a host whose surface is in the draw list
   * must stop compositing, while one without a quad must remain composited (unless covered) so an unavailable
   * surface cannot hide an effect.
   */
  fxQuadIds: ReadonlySet<string>;
  /**
   * Strict-stage semantic records that are explicitly proven to paint no
   * pixels (for example gsw's dormant transition binding). They occupy their
   * original overlay-stream position but intentionally emit no command.
   */
  stageOwnedNoopIds: ReadonlySet<string>;
  /**
   * The nodes this build drew a SPINE QUAD for. Empty without {@link BuildDrawListOptions.spineBoxes}.
   *
   * The overlay's input, and a set for the same reason `fxQuadIds` is: a creature the list painted must stop
   * compositing its `<img>`, and one it did NOT must keep it, or turning the flag on would lose a creature.
   */
  spineQuadIds: ReadonlySet<string>;
  /**
   * The nodes this build drew a TRAIL RIBBON for. Empty without a
   * {@link BuildDrawListOptions.trailSource}.
   *
   * The paint dump's input, not the overlay's: a trail record is DROPPED by the overlay on both settings (there
   * has never been an element for it), so nothing downstream has to stop compositing. What the set is for is
   * naming the commands — an untextured quad is otherwise indistinguishable from a solid fill, and the parity
   * comparer needs a `role` to account for these under their own pre-registered class.
   */
  trailQuadIds: ReadonlySet<string>;
  /**
   * The nodes this build drew a TEXT QUAD for. Empty without a {@link BuildDrawListOptions.textSource}.
   *
   * The overlay's input, on `fxQuadIds`' rule rather than `trailQuadIds`': a label the list painted must stop
   * compositing its element, and one it did NOT — a refusal, a pacing, a face that has not loaded — must keep it,
   * or turning the flag on would blank a label. That is what makes every refusal on this path safe.
   */
  textQuadIds: ReadonlySet<string>;
  /** Exact executor commands emitted by either native-glyph or raster text paths. */
  textCommands: ReadonlySet<number>;
  /** Exact executor commands emitted by stage-owned static Spine stills. */
  spineCommands: ReadonlySet<number>;
  /**
   * The view-scale stamps this build applied, in paint order — a PURE PER-BUILD index (native's rule: no
   * cross-build stamp memory, which is what caused the event-option snap-back).
   *
   * Empty whenever the walk ran with no `viewScaleEnv` or with readability scaling disabled. The canvas stage folds it into
   * the GAME-space input registry the pointer inverse consumes.
   */
  viewScaleStamps: ViewScaleStampIndex;
  /**
   * The paint order of the LAST stage-spanning opaque fill this build drew, or -1 when it drew none.
   *
   * THE FACT AN OVERLAY NEEDS ABOUT DEPTH THAT IT CANNOT SEE. Every overlay element paints above the whole
   * canvas, so when the game opens a full-screen dialog — a deck view, a card grid, a shop sheet — the combat
   * screen's own labels keep painting OVER it. That is the second half of the reported overlay-depth problem, and it is not a
   * clip problem: nothing is out of bounds, something opaque was simply painted in front of it.
   *
   * The predicate is `mirrorRenderer.coverAbove`'s, restated HERE because the walk already has the composed
   * alpha and the drawn box: a `canvas`-class node with a `fill_color`, no shader, composed alpha at or above
   * `BACKSTOP_COVER_MIN_ALPHA`, an axis-aligned placement, and a box spanning the design stage to within
   * `COVER_EDGE_EPS`. Deliberately the LAST such fill rather than the first: a screen stacked over a screen
   * (a shop sheet over the map) is two backstops, and only the topmost one decides.
   *
   * It is a NUMBER on the build and changes nothing in the list — acting on it is a consumer's decision. Always
   * computed, so a census can report it on either setting.
   */
  backstopOrder: number;
  /**
   * The COMPOSED ALPHA of that fill — `ownOpacity × fill_color.a`, clamped — or 0 when there is no backstop.
   *
   * `backstopOrder` alone can only answer "drop it or keep it", because a boolean threw this away. The number is
   * what lets a covered surface be DIMMED by exactly what the game dimmed it by: the deck view's sheets are
   * `#000000d9`, i.e. `a = 0.851`, and the DOM arm shows the labels under them at 14.9% — which is what the
   * player's reference actually looks like, and is not the same picture as "gone".
   */
  backstopAlpha: number;
  /** Is that fill BLACK? See {@link BACKSTOP_BLACK_EPS} — the only case CSS `opacity` can reproduce exactly. */
  backstopBlack: boolean;
  /**
   * The four matrices per LOCALLY-ANIMATED node the tier-3 transform patcher re-poses a subtree from.
   *
   * Empty without {@link BuildDrawListOptions.localAnims} — i.e. on every settled screen. A node whose
   * `transformOverrides` entry was in force is deliberately ABSENT rather than
   * approximated; see {@link LocalAnimFrame}.
   */
  localAnimFrames: ReadonlyMap<string, LocalAnimFrame>;
  /** Nodes the view-scale pass resolved an entry for — the patcher's `viewScale` refusal. Empty as above. */
  viewScaleCandidates: ReadonlySet<string>;
  /** Overlay records resolved against a non-empty clip chain — the patcher's `overlayClip` refusal. As above. */
  overlayClipped: ReadonlySet<string>;
  stats: DrawListStats;
}

/**
 * Everything the tier-3 TRANSFORM patcher needs to re-pose ONE local-anim subtree without walking the scene.
 *
 * THE ALGEBRA THIS EXISTS TO SERVE. A local anim never reaches `gGame` — it enters at `ownDraw`/`gRaw` only — so
 * the spread claim, the game pose and the input registry are blind to it BY CONSTRUCTION. And with no view-scale
 * stamp, no cosmetic offset and no clipper INSIDE the subtree (every one of those is a named refusal), every node
 * in the span draws at `m = Cᵢ · g`, with `Cᵢ = outer · T(dxᵢ, 0)` — one shared `outer` and the node's own spread
 * shift. So the whole span re-poses by a left-multiplier: paint quads, atlas regions, injected fx/spine/text quads
 * (which compose `record.transform ∘ local`) and the overlay records themselves.
 *
 * Which is why these matrices are enough: `base` and `wire` recompute `gRaw` at the new phase, `outer` and
 * `spreadDx` build the root's own `C`, and `drawn` is the pose currently IN the list — so the root's `D` is one
 * multiply and one inverse, and the per-node correction (zero for a translating anim) is two multiply-adds off
 * a `dx` the build already banks.
 */
export interface LocalAnimFrame {
  /** `gFinal` as this build wrote it — the pose the list currently holds for the node's own paint. */
  drawn: Affine;
  /**
   * The left-multiplier every node in the span SHARES: the accumulated view-scale stamp with this node's own
   * cosmetic offset folded into its translation.
   *
   * NOT the whole of `C` on a widened stage. There `gFinal` picks up a per-node `T(dx, 0)` between this and
   * `gRaw`, and `dx` is each node's own field claim — so the patcher composes `outer · T(dxᵢ, 0)` per node
   * instead of assuming one `C` — still O(1) per command. See {@link LocalAnimFrame.spreadRebased} for the one
   * case where it is refused instead.
   */
  outer: Affine;
  /** The parent's rendered global — what this node composes against. */
  base: Affine;
  /** The node's OWN local matrix, after the map-quill latch. Null for a transform-less node. */
  wire: readonly number[] | null;
  /**
   * This node's own applied spread shift (design px, X only; 0 at factor 1) — the `T(dx, 0)` in its `C`.
   *
   * Banked HERE as well as in `spreadDxOut` so the root's own term cannot be read out of a map that a later build
   * has already re-keyed: it is written on the same line as `drawn`, from the same walk, for the same node.
   */
  spreadDx: number;
  /**
   * Were this span's field claims re-derived from the DRAWN pose (`?spreadEndpoint` AND a transform override on
   * an ANCESTOR)? Then `dx` stops being blind to the idle loop — `applyDrawnFieldRebase` reads `gRaw`, which
   * carries the anim — and the patcher must refuse (`spread`) rather than re-pose against a shift that a rebuild
   * would have moved. Constant over the span: an override INSIDE it is already `spanOverride`.
   */
  spreadRebased: boolean;
}

const IDENTITY_TINT = { r: 1, g: 1, b: 1 } as const;
/**
 * The walk's own `streamedAlphasOf` destination — module-level and reused, for the reason `PaintScratch` is: the
 * walk visits every node in the scene, and a fresh pair per node would put ~3000 objects a build on the wire's
 * cadence. A single builder drives a stage and the walk is synchronous, so it cannot be observed half-filled.
 */
const streamedScratch: StreamedAlphas = { mod: 1, self: 1 };
/** The default emit options — shared, so a build with no texture-size override allocates nothing per node. */
/** …and the fx-quad set every build without an `fxSource` reports, so the flag-off path allocates none. */
const NO_FX_QUAD_IDS: ReadonlySet<string> = new Set<string>();
/** …and its spine twin. */
const NO_SPINE_QUAD_IDS: ReadonlySet<string> = new Set<string>();
/** …and its trail twin. */
const NO_TRAIL_QUAD_IDS: ReadonlySet<string> = new Set<string>();
/** …and its text twin. */
const NO_TEXT_QUAD_IDS: ReadonlySet<string> = new Set<string>();
const NO_COMMAND_INDICES: ReadonlySet<number> = new Set<number>();

// --- the COVER PASS scratch ------------------------------------------------------------------------------------
//
// Module-level and grow-only, for the same reason `PaintScratch` is: the cover pass runs on every build and the
// two arrays it fills are the only per-node state it keeps, so allocating them per build would put a ~1000-entry
// Float64Array on the wire's cadence. A single builder drives a stage, and the pass is a
// synchronous post-step of one build, so a shared scratch cannot be observed half-filled.
let coverOrders = new Int32Array(512);
let coverBoxes = new Float64Array(512 * 4);
let coverCount = 0;

function coverReset(): void {
  coverCount = 0;
}

function coverGrow(): void {
  if (coverCount < coverOrders.length) {
    return;
  }
  const orders = new Int32Array(coverOrders.length * 2);
  orders.set(coverOrders);
  coverOrders = orders;
  const boxes = new Float64Array(coverBoxes.length * 2);
  boxes.set(coverBoxes);
  coverBoxes = boxes;
}

/** Fill `list` with everything `state` paints, in order. See the header for what is and is not composed yet. */
export function buildDrawList(
  state: MirrorState,
  list: DrawList<string>,
  options: BuildDrawListOptions = {}
): DrawListBuild {
  options.semanticBegin?.();
  const assert = options.assert ?? paintOrderAssertsOn();
  const profilePhase = options.profilePhase;
  const paintOrder = () => buildPaintOrder(state, options.paintOrderCache, {
    assert, reuseCompleteOrder: options.structureReuse === true
  });
  const order = profilePhase ? profilePhase("paint-order", paintOrder) : paintOrder();
  const nodes = state.nodes;
  const hiddenWalk: HiddenWalkSummary | null = options.hiddenWalkDiagnostic ? {
    outerRoots: 0, visited: 0, descendants: 0, elapsedMs: 0, maxRootMs: 0,
    commands: 0, hits: 0, overlays: 0, captures: 0, paintInputs: 0, semanticNodes: 0,
    onNodes: 0, spreadWrites: 0, spreadComputations: 0, viewScaleStamps: 0,
    localAnimFrames: 0, hitCandidates: 0
  } : null;
  const scratch = options.scratch ?? createPaintScratch();
  // CLEARED HERE, and this is the only place it may be: the memo's answers are properties of the node map as it
  // stands right now (an ancestor swap, or a change in how many event options are visible, moves them), so its
  // whole lifetime is this call. A caller that supplies none gets the un-memoized walks.
  const hitMemo = options.hitMemo ?? null;
  hitMemo?.reset();
  const wantHits = options.hitTest !== false;
  const transformOverrides = options.transformOverrides ?? null;
  const renderWidthOverrides = options.renderWidthOverrides ?? null;
  const alphaOverrides = options.alphaOverrides ?? null;
  const cosmeticOffsets = options.cosmeticOffsets ?? null;
  const capture = options.captureGlobals ?? null;
  const skipRoots = options.skipRoots ?? null;
  const fxSource = options.fxSource ?? null;
  const fxQuadIds: Set<string> = fxSource === null ? (NO_FX_QUAD_IDS as Set<string>) : new Set();
  const stageOwnedNoop = options.stageOwnedNoop ?? null;
  const stageOwnedNoopIds = new Set<string>();
  const spineSource = options.spineSource ?? null;
  const spineQuadIds: Set<string> = spineSource === null ? (NO_SPINE_QUAD_IDS as Set<string>) : new Set();
  const spineCommands = options.diagnosticCommandRoles ? new Set<number>() : (NO_COMMAND_INDICES as Set<number>);
  // Trail emission never changes CLASSIFICATION — a trail node stays an `overlay` node, so the union oracle the
  // offline gate asserts remains independent of whether a live trail source has points to emit.
  const trailSource = options.trailSource ?? null;
  const trailQuadIds: Set<string> = trailSource === null ? (NO_TRAIL_QUAD_IDS as Set<string>) : new Set();
  const textSource = options.textSource ?? null;
  const gpuCacheSource = options.gpuCacheSource ?? null;
  const glyphSource = options.glyphSource ?? null;
  const semanticText = options.semanticText ?? null;
  const glyphFloor = options.glyphFloor ?? null;
  // EITHER text source populates it — the glyph path publishes into the same set (its consumers ask whether the
  // canvas drew the label, not how), so the shared empty sentinel is only safe when NEITHER is installed.
  const textQuadIds: Set<string> =
    textSource === null && glyphSource === null && gpuCacheSource === null && semanticText === null ? (NO_TEXT_QUAD_IDS as Set<string>) : new Set();
  const textCommands = options.diagnosticCommandRoles ? new Set<number>() : (NO_COMMAND_INDICES as Set<number>);
  // Guarded to a finite positive grid rather than taken as given: a NaN factor would put NaN in a quad matrix,
  // and a NaN matrix draws nothing at all — a whole screen of text lost to one bad number.
  const textSnap =
    options.textSnap && Number.isFinite(options.textSnap.perDesignPx) && options.textSnap.perDesignPx > 0
      ? options.textSnap
      : null;
  const pinnedLocals = options.pinnedLocals ?? null;
  const localAnims = options.localAnims ?? null;
  const frameSubstitutes = options.frameSubstitutes ?? null;

  // --- the wide-screen spread ------------------------------------------------------------------------------
  //
  // `spreading` is the single gate: false on a 16:9 stage (the overwhelmingly common case), and then not one line
  // below runs — no scene resolve, no context object, no per-node `Map.set`.
  const spreadFactor = options.spreadFactor ?? 1;
  const spreading = spreadFactor !== 1;
  const spreadDxOut = options.spreadDxOut ?? null;
  const spreadFieldModeOut = options.spreadFieldModeOut ?? null;
  const spreadAudit = options.spreadAudit ?? null;
  /** The recording the walk is appending to, while it is inside an outermost hidden root being recorded. */
  let memoRec: HiddenMemoRecording | null = null;
  // A registry answer is a lookup into what OTHER nodes resolved, so a hidden subtree that asks one cannot be
  // replayed from a recording (see `hiddenSubtreeMemo.ts`, THE WIDE-SCREEN SPREAD).
  const spreadEnv: SpreadEnv | null = spreading
    ? spreadEnvFor(nodes, options.spreadRegistry ?? null, spreadFactor, (reason) => {
        if (memoRec !== null) memoRec.refuse = reason;
      })
    : null;
  // Re-base an ANIMATED node's field claim at the pose it is drawn at (`?spreadEndpoint`, shared with the
  // DOM writer, default ON). Hoisted per build like `spreading` itself, and false at 16:9 by construction.
  const spreadRebase = spreading;
  const spreadScratch: SpreadOut | null = spreading ? createSpreadOut() : null;
  const spreadRoot: SpreadCtx | null = spreading ? rootSpreadCtx(spreadFactor, IDENTITY_AFFINE) : null;
  /**
   * A DEPTH-INDEXED stack of reusable child contexts, and why the walk does not just allocate one per node.
   *
   * The wide-screen branch builds a fresh `SpreadCtx` for EVERY node it visits — and on a wide screen (a phone)
   * that branch is live for the whole tree, so it is ~1500 short-lived nine-field objects per build, every build. A combat trace put the collector at a few percent of frame self
   * time.
   *
   * WHAT THIS IS AND IS NOT WORTH, measured rather than assumed. On desktop V8 the pool is worth NOTHING: a
   * ~1500-node build costs the same with per-node allocation and pooled, i.e. inside the noise. Nursery
   * scavenging of small short-lived objects is very nearly free there, and the walk's real allocation cost turned
   * out to be elsewhere (the per-node `names` array and joined path string that `sceneIdentityOf` no longer
   * builds — see `HitMemo`, which removed a large share of the same build's cost). This is kept because it is strictly less
   * garbage on a device whose collector is not desktop V8's, and it is CHEAP and pinned by tests — but it is
   * UNPROVEN, and a device trace is the only thing that can settle it. Do not quote it as a win.
   *
   * WHAT MAKES REUSE SAFE, and it is one property: a context's ONLY consumer is the child recursion it is handed
   * to, and that recursion is synchronous and fully nested. `computeSpread` reads its `ctx` into locals and keeps
   * no reference; nothing else ever sees one. So a context is dead the moment the child loop returns, and the
   * acquire/release pair below brackets exactly that — which makes the free-list a plain stack indexed by walk
   * DEPTH, never more than the tree is deep.
   *
   * Per BUILD rather than per renderer: ~30 objects for a deep tree is not worth another lifetime to reason
   * about, and it keeps the pool from outliving a scene that shrank.
   */
  const spreadPool: SpreadCtx[] = [];
  let spreadDepth = 0;
  function takeSpreadCtx(gGame: SpreadAffine, parentWidth: number, out: SpreadOut): SpreadCtx {
    let ctx = spreadPool[spreadDepth];
    if (ctx === undefined) {
      // Every field assigned in the same order, always, so V8 keeps one hidden class for the whole pool.
      ctx = {
        parentDx: 0,
        deltaParentWidth: 0,
        anchorDelta: 0,
        rideDx: 0,
        parentDxProp: false,
        parentWidth: 0,
        parentGlobal: gGame,
        containerChildAlign: null,
        containerChildVertical: false
      };
      spreadPool.push(ctx);
    }
    spreadDepth++;
    // The children's anchor algebra lifts its claim by the parent's TRUE x-basis, and a local-space child
    // composes against the true global — both unshifted, like the DOM's `childParentGlobal`.
    return writeChildSpreadCtx(ctx, gGame, parentWidth, out);
  }
  if (spreading && spreadDxOut) {
    spreadDxOut.clear();
  }
  if (spreading && spreadFieldModeOut) {
    spreadFieldModeOut.clear();
  }
  if (spreadAudit !== null) {
    // Re-armed even at F = 1, where it will report 0 of 0 — an empty report from a stage that cannot spread must
    // not read like a clean one from a stage that can.
    resetSpreadAudit(spreadAudit);
  }

  // --- the view scale --------------------------------------------------------------------------------------
  //
  // `viewScaling` is the single gate, hoisted the same way `spreading` is: false without an env (or with
  // readability scaling disabled), and then not one line below runs — no `nodeTypeLeaf`, no scene resolve, no `Map.set`.
  const viewScaleEnv = options.viewScaleEnv ?? null;
  const viewScaling = viewScaleEnv !== null && viewScaleEnv.enabled();
  // The stamps are measured in WIDENED-design space (the spread shift is already in `gSpread`), so the on-screen
  // clamp has to know how wide the stage really is — the DOM pass computes the same `designW`.
  const viewScaleDesignW = MIRROR_DESIGN_WIDTH * spreadFactor;
  const viewScaleStamps: ViewScaleStampIndex = new Map();

  // --- the HoverTip scale ------------------------------------------------------------------------------------
  //
  // Same shape as the view scale above, one gate, and the same "no env ⇒ not one line runs" contract. What is
  // different is WHEN the stamp can be known: a view-scale item is measured from its OWN box, so the walk can
  // stamp it on arrival, while a tip's enlargement is measured from the union of its CHILDREN — which the walk
  // has not reached yet. So the tip block measures its children ahead of the descent (`measureTipChildBox`) and
  // only then folds the stamp into the product its subtree inherits.
  const tipScaleEnvOption = options.tipScaleEnv ?? null;
  const tipScaling = tipScaleEnvOption !== null && tipScaleEnvOption.enabled();
  /** This frame's measured tip-child boxes, keyed by child id — filled per tip, read by `tipLayoutEnv`. */
  const tipChildBoxes = new Map<string, TipAabb>();
  /**
   * A SECOND spread scratch, for the child pre-measure only.
   *
   * The walk's own `spreadScratch` has already been consumed into the tip's `childSpread` by the time the tip
   * block runs, so reusing it would be safe TODAY and silently wrong the day anything between them reads it back.
   * Allocated lazily: a stage with no tooltip (or with readability scaling disabled) never makes one.
   */
  let tipSpreadScratch: SpreadOut | null = null;
  /**
   * PRODUCER-ORDER children, parent → ids, built at most once per build and only for a build with a tooltip in it.
   *
   * `order.childrenOf` is this backend's Z-SORTED paint order; the DOM's `childIdsByParent` is the producer's
   * pre-order (`state.orderedIds`). For the tip's own child UNION the difference cannot matter — a union is
   * order-free — but `resolveVisualOwnerId`'s leg (ii) returns the FIRST painting descendant, and there the two
   * orders can name different nodes the moment a sibling carries a `z_index` or `show_behind_parent`. That is the
   * same "two nearly-identical walks" class as the 12-px owner divergence this round found and fixed, so the
   * shared policy is given the DOM's order rather than nearly it.
   *
   * The z-sort is stable within equal z, so on most scenes this map's lists equal `order.childrenOf`'s — which is
   * exactly why the difference is invisible until it is not.
   */
  let tipProducerChildren: Map<string, string[]> | null = null;
  function producerChildIdsOf(id: string): readonly string[] | undefined {
    if (tipProducerChildren === null) {
      tipProducerChildren = new Map();
      for (const nodeId of state.orderedIds) {
        const parentId = nodes.get(nodeId)?.parentId;
        if (parentId == null || !nodes.has(parentId)) {
          continue;
        }
        const list = tipProducerChildren.get(parentId);
        if (list) {
          list.push(nodeId);
        } else {
          tipProducerChildren.set(parentId, [nodeId]);
        }
      }
    }
    return tipProducerChildren.get(id);
  }
  /**
   * The shared policy env (`tipScaleLayout`), assembled from the two halves that know different things: the WALK
   * answers the tree and the geometry it is drawing this frame, the CALLER answers the anchor owner — an
   * arbitrary node the walk may not have reached, which its retained state can place and this build cannot.
   */
  const tipLayoutEnv: TipScaleEnv | null =
    tipScaling && tipScaleEnvOption !== null
      ? {
          designW: () => viewScaleDesignW,
          nodeOf: (id) => nodes.get(id),
          childIdsOf: producerChildIdsOf,
          // A CHILD is answered from this frame's own measure; anything else is the owner, and goes to the caller.
          drawnBoxOf: (id) => tipChildBoxes.get(id) ?? tipScaleEnvOption.ownerBoxOf(id),
          typeLeafOf: (id) => {
            const node = nodes.get(id);
            return node ? nodeTypeLeaf(node.nodeType) : null;
          },
          sceneFileOf: (id) => resolveSceneInfo(id, nodes)?.file ?? null,
          hitTestAt: (x, y, exclude) => tipScaleEnvOption.hitTestAt(x, y, exclude),
          // The owner's own drawn ORIGIN, for the visual-owner resolve's leg (iii). Its box is the caller's
          // answer, so its origin is too — asking the walk would be asking about a node it has not reached.
          originOf: (id) => {
            const box = tipScaleEnvOption.ownerBoxOf(id);
            return box === null ? null : { x: box.x, y: box.y };
          },
          parentIdOf: (id) => nodes.get(id)?.parentId,
          // THIS build's stamps, as far as the walk has got. A tip's owner paints before the tip does (tooltips
          // are drawn on top of what they point at), so the stamp that would move the owner is already in.
          stampOf: (id) => viewScaleStamps.get(id)
        }
      : null;
  // --- what the TRANSFORM patcher is handed ----------------------------------------------------------
  //
  // All three are filled ONLY when something is animating locally, which is the same "null rather than empty" rule
  // `cosmeticOffsets` takes and for the same reason: a settled screen must not pay a `Set.add` per node for a
  // structure that can never be asked a question. With nothing armed they stay empty and this
  // whole seam is three null checks per build.
  const trackingLocalAnims = localAnims !== null;
  const trackingCandidates = trackingLocalAnims || options.trackViewScaleCandidates === true;
  const localAnimFrames = new Map<string, LocalAnimFrame>();
  /**
   * Every node the view-scale pass RESOLVED AN ENTRY FOR, whether or not it produced a stamp.
   *
   * The membership that matters is "could this node's stamp change if it moved", and that is strictly wider than
   * "has a stamp": `computeViewScaleStamp` answers null for a box outside the design stage, so a node the anim
   * moves INTO view gains one — a structural change to the list the patcher cannot express.
   */
  const viewScaleCandidates = new Set<string>();
  /**
   * Overlay records whose `clip` was resolved against a NON-EMPTY enclosing chain.
   *
   * `intersectOverlayClip` returns null when the placed box already sits inside the intersection, which is the
   * common case — so a record under a clipper can flip between "no crop" and "cropped" purely by moving. The
   * clipper itself is outside the span (its own rect does not move), so `clipRanges` cannot see this; the record
   * is where the staleness would land, and this is the set that refuses it.
   */
  const overlayClipped = new Set<string>();

  if (options.resetList !== false) {
    list.reset();
  }
  coverReset();

  const overlayRecords: OverlayRecord[] = [];
  // See `DrawListBuild.backstopOrder`. -1 is "this screen paints no full-stage opaque fill", which is the answer
  // for every combat frame — the backstops are dialogs.
  let backstopOrder = -1;
  let backstopAlpha = 0;
  let backstopBlack = false;
  let handRaiseChromeCommand = -1;
  let handRaiseAnchorId: string | null = null;
  const backstopDesignW = MIRROR_DESIGN_WIDTH * spreadFactor;
  const hitEntries: HitEntry[] = [];
  const ranges = new Map<string, NodeCommandRange>();
  const nodePaintInputs = new Map<string, NodePaintInput>();
  const clipRanges = new Map<string, ClipCommandRange>();
  // A caller that explicitly appends must not receive invented ownership for
  // the preceding stream. It is intentionally marked unknown so a dirty planner
  // declines rather than replays through an unmodelled command.
  const onNode = options.onNode;
  const textures = new Set<string>();
  const overlayByKind: Record<OverlayKind, number> = { text: 0, shader: 0, particles: 0, spine: 0, trail: 0 };
  const stats: DrawListStats = {
    nodes: nodes.size,
    ordered: order.ids.length,
    canvas: 0,
    overlay: 0,
    skip: 0,
    silent: 0,
    overlayByKind,
    fxQuads: 0,
    spineQuads: 0,
    trailQuads: 0,
    textQuads: 0,
    textGlyphLabels: 0,
    textGlyphRuns: 0,
    commands: 0,
    quads: 0,
    ninePatches: 0,
    polylines: 0,
    glyphRuns: 0,
    clips: 0,
    maxClipDepth: 0,
    textures: 0,
    hitEntries: 0
  };

  // The sink is the ONLY place the list is touched for paint, so the per-kind counters cannot drift from it.
  const sink: PaintSink = {
    quad(view, texture) {
      list.pushQuad(view, texture);
      stats.quads++;
      if (texture) {
        textures.add(texture);
      }
    },
    ninePatch(view, texture) {
      list.pushNinePatch(view, texture);
      stats.ninePatches++;
      if (texture) {
        textures.add(texture);
      }
    },
    polyline(view) {
      list.pushPolyline(view);
      stats.polylines++;
    },
    glyphs(view) {
      list.pushGlyphs(view);
      stats.glyphRuns++;
    }
  };

  const emitOptions = { textureSize: options.textureSize };

  // The hidden-walk diagnostic and spread audit need per-node data under hidden roots that the memo doesn't record.
  const hiddenMemo = options.hiddenSubtreeMemo
    ? beginHiddenMemoBuild(options.hiddenSubtreeMemo, {
        eligible: hiddenWalk === null && spreadAudit === null,
        verify: options.hiddenSubtreeMemoVerify === true,
        order,
        nodes,
        viewScaling,
        viewScaleEnv,
        tipScaling,
        clipAxis: clipAxisOn(),
        trackingLocalAnims,
        trackingCandidates,
        pinnedLocals,
        spreadFactor,
        spreadRegistry: options.spreadRegistry ?? null,
        taintKeys: [
          transformOverrides?.keys(), alphaOverrides?.keys(), localAnims?.keys(), frameSubstitutes?.keys(),
          cosmeticOffsets?.keys(), skipRoots, renderWidthOverrides?.keys()
        ],
        // A taint key set too, or recorded and replayed — the memo's `captures` switch decides.
        captureIds: capture?.ids ?? null,
        sink: { nodePaintInputs, viewScaleStamps, viewScaleCandidates, stats, captureOut: capture?.out ?? null,
          spreadDxOut: spreading ? spreadDxOut : null, spreadFieldModeOut: spreading ? spreadFieldModeOut : null, onNode,
          semanticNode: options.semanticNode }
      })
    : null;

  /**
   * THE TIP CHILD PRE-MEASURE: where the walk WOULD draw one direct child of a tip set, one step early.
   *
   * A tooltip's enlargement is a scale about a pivot chosen from the union of its children's boxes, so the stamp
   * cannot be known when the walk arrives at the tip root — and it has to be known there, because the whole
   * subtree inherits it. This runs the same composition the recursion below runs, for the tip's direct children
   * only (never deeper: the union is over DIRECT children, `tipScaleLayout.tipChildBoxes`), and hands back the
   * design-space AABB.
   *
   * IT IS THE WALK'S OWN LAW, minus two legs that provably cannot apply to a tip child, named so a reader can
   * check rather than trust: the map-quill LOCAL LATCH (`pinnedLocals`, gated on `linePoints` + `isMapStrokeNode`
   * — a tip child is not a map stroke) and the FRAME SUBSTITUTE (a shallow clone differing only in texture
   * fields, which no geometry here reads). Everything that CAN move a tip child is here: the transform override a
   * tween writes, the idle-loop composition, and the wide-screen field claim — including its drawn-pose rebase,
   * because a tip that is animating in is exactly a subtree whose claim must follow where it is drawn.
   *
   * Null when the child has no box to measure.
   */
  const measureTipChildBox = (
    childId: string,
    tipGGame: Affine,
    tipGRaw: Affine,
    childSpreadCtx: SpreadCtx | null,
    tipDrawnMoved: boolean
  ): TipAabb | null => {
    const node = nodes.get(childId);
    if (!node || node.localRect == null) {
      return null;
    }
    const own = node.transform;
    const gGame: Affine = own == null ? tipGGame : affineMul(tipGGame, own as Affine);
    const override = transformOverrides?.get(childId) ?? null;
    const anim = localAnims === null ? null : (localAnims.get(childId) ?? null);
    const gRaw: Affine =
      anim === null
        ? override != null
          ? (override as Affine)
          : own == null
            ? tipGRaw
            : affineMul(tipGRaw, own as Affine)
        : composeLocalAnimGlobal(tipGRaw, own, override, anim.pre, anim.post);
    let dx = 0;
    if (childSpreadCtx !== null && spreadEnv !== null) {
      const scratch = (tipSpreadScratch ??= createSpreadOut());
      const spreadBox = spreadDrawBox(node);
      computeSpread(childId, node, childSpreadCtx, gGame, spreadBox, spreadFactor, spreadEnv, scratch);
      if (spreadRebase && (tipDrawnMoved || override != null)) {
        applyDrawnFieldRebase(scratch, node, gRaw, spreadBox, spreadFactor);
      }
      dx = scratch.dx;
    }
    const gSpread: Affine = dx === 0 ? gRaw : [gRaw[0], gRaw[1], gRaw[2], gRaw[3], gRaw[4] + dx, gRaw[5]];
    return designAabbOf(gSpread, node.localRect);
  };

  // The scene-identity lookup the clip-axis resolve takes, made once per build rather than once per node.
  const sceneInfoOf = (id: string) => resolveSceneInfo(id, nodes);

  const walk = (
    id: string,
    parentGame: Affine,
    parentFinal: Affine,
    cascadeAlpha: number,
    tintR: number,
    tintG: number,
    tintB: number,
    ancestorHidden: boolean,
    clipChain: readonly ClipScope[],
    offX: number,
    offY: number,
    parentDrawTy: number,
    spreadCtx: SpreadCtx | null,
    vsIn: Affine | null,
    // …and the same product with every HOVERTIP stamp left OUT — what the HIT entries are built from. Identical
    // to `vsIn` (the same object) everywhere outside a tooltip subtree, which is everywhere but a few nodes.
    vsHitIn: Affine | null,
    inCardReward: boolean,
    // IS THIS NODE DRAWN SOMEWHERE ITS STREAMED POSE DOES NOT SAY? True for a node carrying a transform override
    // and for EVERY DESCENDANT of one, because a descendant composes through the moved ancestor (`parentFinal`)
    // while its own `gGame` still reads the pose the wire last sent. See the rebase call below for why the flag
    // has to reach them: a tween targets a zero-size holder, and it is the holder's painted children that carry
    // the field claims the picture is made of.
    parentDrawnMoved: boolean,
    // …and the same question for the IDLE LOOP, which moves a node without the claim being allowed to follow. Only
    // the audit reads it, to tell an expected divergence from a defect.
    parentAnimMoved: boolean
  ): void => {
    const wireNode = nodes.get(id);
    if (!wireNode || (skipRoots !== null && skipRoots.has(id))) {
      return;
    }
    // The animating glyph's own frame, if this node has one. A shallow clone that differs only in its
    // texture fields, so every other answer below is the wire node's.
    const node = frameSubstitutes === null ? wireNode : (frameSubstitutes.get(id) ?? wireNode);
    // An OUTERMOST hidden root (the same test as `hidden` below, first on its path): the memo either replays
    // what this subtree published last time and returns, or hands back a recording for the walk below to fill.
    let memoRoot: HiddenMemoRecording | null = null;
    if (hiddenMemo !== null && !ancestorHidden &&
        (node.visible === false || (node.parentId != null && !nodes.has(node.parentId)))) {
      const entered = hiddenMemo.enter(id, node, parentGame, parentFinal, cascadeAlpha, tintR, tintG, tintB, offX,
        offY, parentDrawTy, vsIn, vsHitIn, inCardReward, parentDrawnMoved, parentAnimMoved, spreadCtx, list.count,
        hitEntries.length, overlayRecords.length);
      if (entered === true) {
        return;
      }
      memoRoot = memoRec = entered;
    }
    const diagnosticHidden = hiddenWalk !== null &&
      (ancestorHidden || node.visible === false || (node.parentId != null && !nodes.has(node.parentId)));
    const outerHidden = diagnosticHidden && !ancestorHidden;
    const hiddenStarted = outerHidden ? performance.now() : 0;
    const hiddenCommandStart = outerHidden ? list.count : 0;
    const hiddenHitStart = outerHidden ? hitEntries.length : 0;
    const hiddenOverlayStart = outerHidden ? overlayRecords.length : 0;
    if (outerHidden) hiddenWalk!.outerRoots++;
    // GLOBAL — see the header. `gGame` is the TRUE 1920-space global the wire's coordinates live in; `gFinal` is
    // where it is DRAWN. The two diverge whenever a tween override, a cosmetic offset or the wide-screen spread is
    // in force.
    //
    // THE ONE SUBSTITUTION THAT REACHES `gGame`: a map-quill stroke's local is the DrawViewport fit and never
    // legitimately changes, so it is LATCHED (see `PinnedLocalSource`). This is a correction to what the wire
    // said rather than a cosmetic override, which is why it goes in here — ahead of the split — instead of
    // through `transformOverrides`. The guard is the DOM twin's, in its order: only a node that carries stroke
    // geometry can reach `isMapStrokeNode` at all, so every other node in the scene pays one hot property read.
    const wire = node.transform;
    const pinned = pinnedLocals !== null && wire != null && node.linePoints != null && isMapStrokeNode(node);
    if (pinned && memoRec !== null) memoRec.refuse = "pin";
    const own = pinned ? pinnedLocals.pin(id, wire as Affine) : wire;
    const gGame: Affine = own == null ? parentGame : affineMul(parentGame, own as Affine);
    const override = transformOverrides?.get(id) ?? null;
    // THE IDLE LOOP, and the whole of its composition law. `pre` is a PARENT-space translate applied ahead
    // of the node's own wire matrix (the intent bob, which the game runs on the holder so its subtree rides it);
    // `post` is a node-LOCAL conjugation applied after the composition (the orb spin, the map pulse — a rotation
    // or a uniform scale about the node's own pivot, which is what stops it orbiting). Neither reaches `gGame`
    // above: a tap sends the pose the game believes in, and the game believes the loop is pinned at rest.
    const anim = localAnims === null ? null : (localAnims.get(id) ?? null);
    // The node's own rendered global, WITHOUT its spread shift and WITHOUT the inherited cosmetic offset. This is
    // what descendants compose against — and it has to be the UNSHIFTED one, because each node claims its OWN
    // ABSOLUTE `dx` off the squeeze field: composing children against a shifted parent would add the parent's
    // claim to the child's and spread the scene twice. (The DOM walk divides the parent's shift back out through
    // its nested-element inverse; a flat list simply never puts it in.)
    //
    // The `post` half lands AFTER the override, deliberately: a tween sample is an absolute rendered global, and a
    // loop decorates whatever pose the node is drawn at — which is exactly what the DOM's CSS animation does over
    // a baked matrix. Children compose against this, so a spinning group spins its subtree, as the game's does.
    // All of that is `composeLocalAnimGlobal`, shared with the patcher so the two cannot drift.
    const gRaw: Affine =
      anim === null
        ? override != null
          ? (override as Affine)
          : own == null
            ? parentFinal
            : affineMul(parentFinal, own as Affine)
        : composeLocalAnimGlobal(parentFinal, own, override, anim.pre, anim.post);

    // …and whether that rendered global is somewhere the WIRE does not say it is. An override says so for this node
    // and, by composition, for its whole subtree. A local anim deliberately does NOT set it: the idle loop is a
    // cosmetic decoration the game believes is pinned at rest, and a field claim must not become a function of one
    // (the retained patch's spread rebase reasons about exactly that).
    const drawnMoved = parentDrawnMoved || override != null;
    const animMoved = parentAnimMoved || anim !== null;

    // WIDE-SCREEN SPREAD — where this node lands on the squeeze field, and what its children inherit. Evaluated at
    // `gGame` (the node's TRUE pose), exactly as the DOM walk evaluates it at its own `gNode`.
    let spreadDx = 0;
    let spreadWidth = 0;
    let spreadProp = false;
    let childSpread: SpreadCtx | null = null;
    if (spreadCtx !== null && spreadEnv !== null && spreadScratch !== null) {
      const spreadBox = spreadDrawBox(node);
      computeSpread(id, node, spreadCtx, gGame, spreadBox, spreadFactor, spreadEnv, spreadScratch);
      if (diagnosticHidden) hiddenWalk!.spreadComputations++;
      // …and, for a node something is ANIMATING, at the pose it is actually DRAWN at. The walk above
      // measures the field at `gGame` because that is where the GAME has the node; an override says where the
      // client is drawing it this frame, and a field claim is a function of the claimer's own rendered X. Only
      // the two field modes move — see `applyDrawnFieldRebase` for why a rider must not.
      //
      // WHAT SEES THE CORRECTED CLAIM, deliberately: this node's `gSpread` (so the card is DRAWN where it flies)
      // and therefore its paint, its view-scale stamp, its `capturedGlobals` bank (Y-only consumers) and its
      // `mFinal`; the hit entry's `spreadDx`/`renderedWidth` (the input inverse must invert the pose on screen);
      // the `spreadDxOut` bank, whence next build's `ownerDx` and the comet's head sample — so the trail stays
      // glued to the corrected card, one build late exactly as it is today.
      //
      // WHAT DOES NOT, and must not: `gGame`. A tap is answered in true 1920-space at every viewport and through
      // every animation, which is the invariant the hit-grid gate holds this to.
      //
      // IT IS THE WHOLE MOVED SUBTREE, not just the node the override is on — and getting that wrong is what the
      // landing defect was. A hand tween targets the HOLDER, a zero-size positioner that paints nothing;
      // the pixels belong to its descendants, which compose position through the moved holder (`gRaw` carries the
      // move) while claiming the field at their own `gGame` — which the producer FREEZES for the window's whole
      // length. So the card was drawn `travel · (F − 1)` off and snapped when the settle delta thawed `gGame`.
      // Measured at 8.0 / 15.7 / 23.8 design px for a three-card focus at F = 1.3125.
      //
      // `gRaw` rather than `override`: it IS the override for the node carrying one (identical when there is no
      // local anim), and it is the drawn-but-unshifted global for everything below — which is precisely the pose a
      // claim must be evaluated at. Mode-0 riders are unaffected (`applyDrawnFieldRebase` returns early on them)
      // and keep taking the ancestor's already-corrected `childRideDx`.
      if (spreadRebase && drawnMoved) {
        applyDrawnFieldRebase(spreadScratch, node, gRaw, spreadBox, spreadFactor);
      }
      spreadDx = spreadScratch.dx;
      spreadWidth = spreadScratch.renderWidthOverride;
      spreadProp = spreadScratch.spreadMode;
      if (spreadAudit !== null) {
        // Read here, off the scratch's final values and BEFORE `takeSpreadCtx` hands them on — the audit's whole
        // claim is about what this node was drawn with, so it must not be re-derived from anything downstream.
        auditSpreadClaim(
          spreadAudit,
          id,
          node,
          spreadScratch.fieldMode,
          spreadDx,
          gGame,
          gRaw,
          spreadBox,
          spreadFactor,
          drawnMoved,
          animMoved
        );
      }
      // POOLED, and released at the very bottom of this frame — see `takeSpreadCtx` for why that is sound.
      childSpread = takeSpreadCtx(gGame, spreadChildParentWidth(node, spreadCtx.parentWidth), spreadScratch);
      if (spreadDxOut) {
        spreadDxOut.set(id, spreadDx);
        if (diagnosticHidden) hiddenWalk!.spreadWrites++;
      }
      if (spreadFieldModeOut) {
        spreadFieldModeOut.set(id, spreadScratch.fieldMode);
      }
      // Banked whether or not this build has the out maps: a later build that does may replay the recording.
      if (memoRec !== null) {
        memoRec.spreadIds.push(id);
        memoRec.spreadDx.push(spreadDx);
        memoRec.spreadModes.push(spreadScratch.fieldMode);
      }
    }
    // The node's own DRAWN placement: its rendered global shifted onto the field. X only — the spread is entirely
    // horizontal, which is the whole reason the raise needs its own vertical inverse (raiseInverse.ts).
    const gSpread: Affine =
      spreadDx === 0 ? gRaw : [gRaw[0], gRaw[1], gRaw[2], gRaw[3], gRaw[4] + spreadDx, gRaw[5]];

    // COSMETIC OFFSET — this node's own, plus everything inherited from its ancestors. Applied to the DRAWN
    // origin only, and never to `gGame`. Resolved HERE, above the view-scale block, because it is an input to it
    // (see the stamp's measured box below) as well as to `gFinal`.
    //
    // IT IS BANKED IN DESIGN SPACE AT ITS OWNER, and that is a correction the settle step needed. The DOM twin
    // is the individual CSS `translate` property on the OWNER's element, which nesting then carries down: a
    // descendant inherits the owner's translate through the owner's own transform, so stamps applied BELOW the
    // owner cannot scale it. Multiplying every descendant's inherited offset by ITS OWN accumulated stamp — which
    // is what this did — moved a travelable map point's icon by `offset x 1.5` while the map moved by `offset`,
    // so the icons drifted 50% of every scroll and snapped back when a delta landed. That is the reported "map
    // icons are not client-side scrolled; they lag behind", visible across the map's quads.
    //
    // The case the old spelling was written for still holds, because the owner's OWN factor is applied at the
    // owner: a held card lifted inside a card-reward group that scales 1.25x still rides that group's factor,
    // while the card's own stamp does not stretch its own lift.
    // …AND IT IS EXPRESSED IN THE OWNER'S PARENT SPACE, which is the second half of the same DOM twin. CSS applies
    // the individual `translate` property BEFORE the element's own `transform`, so the vector rides every ancestor
    // transform and none of the owner's own — i.e. it is a translation in the PARENT's basis, not in screen px.
    // Mapping it through `parentFinal`'s linear part is that rule, exactly:
    //
    //     (a c)   (dx)          a·dx + c·dy          the identity chain every recorded frame has ⇒ (dx, dy),
    //     (b d) · (dy)     =    b·dx + d·dy          i.e. byte-for-byte what this line did before.
    //
    // The RAISE is what makes this matter: its dy is measured in CREATURE-LOCAL px (a reticle top, a power row's
    // height — see `raise/creatureHud`), so a creature chain that is not the identity draws the DOM's shift and
    // this one's at different heights, which is one mechanism of the mismatch.
    const ownOffset = cosmeticOffsets?.get(id) ?? null;
    const kIn = vsIn === null ? 1 : vsIn[0];
    const ownDx = ownOffset ? parentFinal[0] * ownOffset.dx + parentFinal[2] * ownOffset.dy : 0;
    const ownDy = ownOffset ? parentFinal[1] * ownOffset.dx + parentFinal[3] * ownOffset.dy : 0;
    const drawOffX = ownOffset ? offX + ownDx * kIn : offX;
    const drawOffY = ownOffset ? offY + ownDy * kIn : offY;

    // VIEW SCALE — is this node an enlarged item, and what does its subtree inherit? Measured AT `gSpread`,
    // which is where the node is actually drawn this frame (tween override + spread shift included). The DOM
    // pass has to substitute a tween ENDPOINT for a group instead (`?viewScaleTweenStamp`), because its stamp is
    // prepended onto an element whose base transform the pin already holds AT the endpoint; here there is no pin
    // and no base — the walk re-measures every frame, so measuring where it paints is the same rule, and the two
    // converge exactly at settle.
    let vsSelf = vsIn;
    let vsHitSelf = vsHitIn;
    let childInCardReward = inCardReward;
    if (viewScaling && viewScaleEnv !== null) {
      const leaf = nodeTypeLeaf(node.nodeType);
      childInCardReward = inCardReward || opensCardRewardScreen(leaf);
      const entry = resolveViewScaleForNode(id, node, leaf, inCardReward, viewScaleEnv);
      if (entry !== null && node.localRect != null) {
        if (trackingCandidates) {
          // BEFORE the stamp is measured, so a node that would GAIN one by moving is in the set too — see
          // `viewScaleCandidates`.
          viewScaleCandidates.add(id);
          if (memoRec !== null) memoRec.candidates.push(id);
        }
        let box = designAabbOf(gSpread, node.localRect);
        // A card-reward `NCard` streams a 0x0 box (its art lives in descendants) — measure the nominal card.
        if ((box.w <= 0 || box.h <= 0) && !entry.isGroup) {
          box = viewScaleNominalBox(gSpread[4], gSpread[5]);
        }
        // MEASURE WHERE THE NODE IS DRAWN, not where the wire last put it.
        //
        // `gSpread` is the pre-offset pose, so a node a client-side scroll has moved is measured at a stale
        // place: `computeViewScaleStamp` answers NULL for a box fully outside the design stage, so a map point
        // SCROLLED INTO VIEW keeps scale 1 until a wire delta lands, and the anchored clamp re-derives from the
        // un-scrolled box on every build. Both are the same staleness.
        //
        // The algebra is exact rather than approximate, and the pivot is why. Measuring at the shifted box gives
        // a stamp about `p + d`; this walk applies the stamp to the UNSHIFTED pose and adds `d` afterwards, and
        // `T(d)·S(p) === S(p+d)·T(d)` — so subtracting `d` back out of the pivot makes the two compositions the
        // same affine. The clamp offset is a translation and commutes, so it is untouched, and the published
        // `box` stays UNSHIFTED because the input registry's contract is game-space rects (the pointer inverse
        // compensates for the offset before it ever asks).
        const shiftX = drawOffX;
        const shiftY = drawOffY;
        const measured =
          shiftX === 0 && shiftY === 0 ? box : { x: box.x + shiftX, y: box.y + shiftY, w: box.w, h: box.h };
        const res = computeViewScaleStamp(measured, entry, viewScaleDesignW);
        if (res !== null) {
          if (measured !== box) {
            res.pivotX -= shiftX;
            res.pivotY -= shiftY;
          }
          const published: ViewScaleStamp = {
            pivotX: res.pivotX,
            pivotY: res.pivotY,
            k: entry.scale,
            offsetX: res.offsetX,
            offsetY: res.offsetY,
            box,
            spreadDx,
            isGroup: entry.isGroup
          };
          viewScaleStamps.set(id, published);
          if (memoRec !== null) {
            memoRec.stampIds.push(id);
            memoRec.stamps.push(published);
          }
          if (diagnosticHidden) hiddenWalk!.viewScaleStamps++;
          const stamp = viewScaleStampMatrix(entry.scale, res);
          vsSelf = vsIn === null ? stamp : affineMul(vsIn, stamp);
          // The VIEW scale reaches the hit entries too — unchanged behaviour, and deliberate: the enlarged widget
          // is the thing a finger is aiming at. Only the tip stamp below is paint-only.
          vsHitSelf = vsHitIn === null ? stamp : affineMul(vsHitIn, stamp);
        }
      }
    }

    // HOVERTIP SCALE — the tip set's 1.2x enlargement, folded into the SAME product for the same reason: the DOM
    // stage prepends it to the tip root's element and CSS nesting carries it down, so here it has to left-multiply
    // the whole subtree's drawn poses. Composed INSIDE any enclosing view-scale stamp (`vsSelf ∘ tip`), which is
    // what the DOM's element nesting does when a tooltip renders inside an enlarged card-reward group.
    //
    // Measured BEFORE the descent, because the stamp is a function of the children's boxes and it has to be known
    // by the time they are drawn — see `measureTipChildBox`. The measure is thrown away immediately: this map is
    // scratch for the one `computeTipScaleStamp` call below, not a per-build index anyone else reads.
    //
    // NOT PUBLISHED to `viewScaleStamps`. That map is the GAME-space INPUT registry's source, and a tooltip is
    // not a tap target on either stage (the DOM pass publishes nothing either).
    //
    // AND NOT IN THE HIT ENTRIES EITHER — `vsHitSelf` below is why, and it is a measured correction rather than a
    // precaution. This backend hit-tests against the DRAWN pose (`hitStack` tests `mFinal`), so a stamp folded
    // into `gFinal` moves the touch surfaces with the pixels. That is the canvas's standing behaviour for the
    // VIEW scale, where the enlarged item is the tap target. A tooltip is not: it is a decoration the DOM
    // deliberately leaves at its streamed box for input, and its subtree's non-echo descendants DO carry hit
    // entries (the echo exclusion keys on a node's OWN `HoverTip*` leaf, so an inner `NinePatchRect` is a hit
    // surface). Scaling those moved six hit-grid samples at the bottom-right of `wscrisp-hovertip` from
    // `blocked` to not-blocked, against a DOM arm that still blocked them. So the tip stamp reaches the paint and
    // nothing else.
    if (tipScaling && tipLayoutEnv !== null && nodeTypeLeaf(node.nodeType) === TOOLTIP_TYPE) {
      if (memoRec !== null) memoRec.refuse = "tip";
      const tipKids = order.childrenOf(id);
      if (tipKids.length > 0) {
        tipChildBoxes.clear();
        for (const cid of tipKids) {
          const box = measureTipChildBox(cid, gGame, gRaw, childSpread, drawnMoved);
          if (box !== null) {
            tipChildBoxes.set(cid, box);
          }
        }
        const tipStamp = computeTipScaleStamp(id, tipLayoutEnv);
        tipChildBoxes.clear();
        if (tipStamp !== null) {
          vsSelf = vsSelf === null ? tipStamp.matrix : affineMul(vsSelf, tipStamp.matrix);
          if (trackingCandidates) {
            // The `viewScale` refusal, reused: a stamped tip is a node whose drawn pose carries a factor the
            // tier-3 patcher does not model, and its span must rebuild rather than be re-posed numerically.
            viewScaleCandidates.add(id);
          }
        }
      }
    }

    // The accumulated stamp product LEFT-multiplies this node's drawn pose — see the header. Children recurse
    // with `vsSelf` and with `gGame`/`gRaw` UNCHANGED, so the product cascades exactly like CSS nesting does.
    const gScaled: Affine = vsSelf === null ? gSpread : affineMul(vsSelf, gSpread);
    // …and the same composition minus the tip stamps, for the hit entry. `vsHitSelf === vsSelf` is the common
    // case (the same object), and then this is the same matrix rather than a second multiply.
    const gHitScaled: Affine =
      vsHitSelf === vsSelf ? gScaled : vsHitSelf === null ? gSpread : affineMul(vsHitSelf, gSpread);

    const gFinal: Affine =
      drawOffX === 0 && drawOffY === 0
        ? gScaled
        : [gScaled[0], gScaled[1], gScaled[2], gScaled[3], gScaled[4] + drawOffX, gScaled[5] + drawOffY];
    const gHitFinal: Affine =
      gHitScaled === gScaled
        ? gFinal
        : drawOffX === 0 && drawOffY === 0
          ? gHitScaled
          : [
              gHitScaled[0],
              gHitScaled[1],
              gHitScaled[2],
              gHitScaled[3],
              gHitScaled[4] + drawOffX,
              gHitScaled[5] + drawOffY
            ];

    // HAND THE PATCHER THIS NODE'S FOUR MATRICES. See {@link LocalAnimFrame} for what each is for.
    //
    // OMITTED WHEN AN OVERRIDE IS IN FORCE, and that omission is load-bearing: with `override != null` the node's
    // `gRaw` is an absolute tween pose that ignores `pre` entirely, so `base`/`wire` no longer reconstruct it and
    // a patcher recomputing from them would place the node somewhere the walk never would. Absent is exactly the
    // right answer — the patcher's `unknownAnim` refusal reads a missing entry as "rebuild".
    if (trackingLocalAnims && anim !== null && override == null) {
      localAnimFrames.set(id, {
        drawn: gFinal,
        // `T(off) · vsSelf`, inline: a left translation only adds into the translation column.
        outer:
          vsSelf === null
            ? [1, 0, 0, 1, drawOffX, drawOffY]
            : [vsSelf[0], vsSelf[1], vsSelf[2], vsSelf[3], vsSelf[4] + drawOffX, vsSelf[5] + drawOffY],
        base: parentFinal,
        wire: own ?? null,
        spreadDx,
        // The rebase is what makes a field claim a function of the DRAWN pose, and a local anim moves the drawn
        // pose. `drawnMoved` is false for the anim itself (deliberately — see above), so this is only ever true
        // under an ANCESTOR's transform override, which is exactly the case the patcher has to give up on.
        spreadRebased: spreadRebase && drawnMoved
      });
      if (diagnosticHidden) hiddenWalk!.localAnimFrames++;
      if (memoRec !== null) memoRec.refuse = "anim";
    }

    // The captured global is the node's DRAWN placement including its spread shift — the DOM twin reads the baked
    // `matrix()` off the element, which carries the same shift. Its consumers (`scrollRenderedY`, the held-card
    // lift) are Y-only, so at 16:9 this is the same value it always was.
    const orphan = node.parentId != null && !nodes.has(node.parentId);
    const hidden = ancestorHidden || node.visible === false || orphan;
    if (diagnosticHidden) {
      hiddenWalk!.visited++;
      if (ancestorHidden) hiddenWalk!.descendants++;
    }
    const alphaOverride = alphaOverrides?.get(id) ?? null;
    // Through the exported helper, so the patcher's copy of this rule IS this rule (see `streamedAlphasOf`).
    streamedAlphasOf(node, streamedScratch);
    const modAlpha = alphaOverride?.mod ?? streamedScratch.mod;
    const selfAlpha = alphaOverride?.self ?? streamedScratch.self;
    const cascadeOpacity = cascadeAlpha * modAlpha;
    const ownOpacity = cascadeOpacity * selfAlpha;
    const modRgb = rgbOf(node.modulate);
    const childR = tintR * modRgb.r;
    const childG = tintG * modRgb.g;
    const childB = tintB * modRgb.b;
    const selfRgb = rgbOf(node.selfModulate);
    const ownR = childR * selfRgb.r;
    const ownG = childG * selfRgb.g;
    const ownB = childB * selfRgb.b;

    // The spread's own anchored-span widening wins where it applies; the option map is the caller's escape hatch.
    const renderWidthOverride = spreadWidth !== 0 ? spreadWidth : renderWidthOverrides?.get(id);
    const input: NodePaintInput = {
      node,
      global: gFinal,
      ownOpacity,
      tintR: ownR,
      tintG: ownG,
      tintB: ownB,
      hidden,
      order: order.orderOf(id),
      renderWidthOverride,
      // The readability-scaling gate the DOM asks when it writes the style, asked here at the source because the
      // outset is baked into the paint input.
      clipAxisOutsetX: clipAxisOn() ? clipAxisOutsetFor(id, node, sceneInfoOf) : undefined,
      nodes
    };
    nodePaintInputs.set(id, input);
    if (diagnosticHidden) hiddenWalk!.paintInputs++;
    let memoInput = -1;
    if (memoRec !== null) {
      memoInput = memoRec.inputs.length;
      memoRec.inputIds.push(id);
      memoRec.inputs.push(input);
    }
    if (capture !== null && capture.ids.has(id)) {
      const captured: CapturedGlobal = {
        g: gSpread, parentTy: parentDrawTy, drawn: gFinal, modulate: [ownR, ownG, ownB, ownOpacity]
      };
      capture.out.set(id, captured);
      if (diagnosticHidden) hiddenWalk!.captures++;
      if (memoRec !== null) {
        memoRec.captureIds.push(id);
        memoRec.captures.push(captured);
      }
    }

    // CLIP — opened before the whole subtree (behind children included: they are inside the clipper's box in the
    // DOM too) and closed after it. Skipped entirely for a hidden subtree, which paints nothing to clip; that
    // keeps push/pop balanced on one boolean rather than on two independently-evaluated conditions.
    const clip = hidden ? null : nodeClipSpec(input);
    let childChain = clipChain;
    let clipPushIndex = -1;
    if (clip) {
      clipPushIndex = list.pushClipRect(clip);
      stats.clips++;
      const scope: ClipScope = { id, spec: clip };
      childChain = clipChain === NO_CLIP_SCOPES ? [scope] : clipChain.concat(scope);
    }

    const kids = order.childrenOf(id);
    const behind = order.behindCountOf(id);
    for (let i = 0; i < behind; i++) {
      walk(kids[i], gGame, gRaw, cascadeOpacity, childR, childG, childB, hidden, childChain, drawOffX, drawOffY, gFinal[5], childSpread, vsSelf, vsHitSelf, childInCardReward, drawnMoved, animMoved);
    }

    // SELF. `paintStart` is taken HERE, after the behind children: the range must be the node's own commands and
    // nothing else, or a parent's range would swallow its behind subtree and stop being splice-able.
    const paintStart = list.count;
    const forcedEffectOverlay = node.shaderId != null || node.particleSpec != null
      ? options.forceEffectStillOverlay?.(node) ?? null : null;
    const cls: NodeClass = classifyNode(node, ownOpacity, hidden, forcedEffectOverlay);
    if (cls === "canvas") {
      stats.canvas++;
      if (emitNodePaint(input, scratch, sink, emitOptions) === 0) {
        stats.silent++;
      } else {
        if (
          input.order > backstopOrder &&
          isStageBackstop(node, ownOpacity, gFinal, backstopDesignW, renderWidthOverride)
        ) {
          backstopOrder = input.order;
          // …AND THE FILL ITSELF, which is what decides whether a covered surface can be DIMMED instead of
          // dropped. The walk is the only place both factors exist at once, and `isStageBackstop` collapses them
          // to a boolean — so they are taken here rather than re-derived by a consumer that has neither.
          const fill = node.fillColor!;
          backstopAlpha = Math.min(1, Math.max(0, ownOpacity * fill.a));
          backstopBlack = fill.r <= BACKSTOP_BLACK_EPS && fill.g <= BACKSTOP_BLACK_EPS && fill.b <= BACKSTOP_BLACK_EPS;
        }
        // The cover pass's input: what this node actually painted, in paint order. A `silent` node contributed no
        // command, so it covers nothing and is deliberately not banked.
        coverGrow();
        if (placedBoxAabbInto(input, coverBoxes, coverCount * 4)) {
          coverOrders[coverCount] = input.order;
          coverCount++;
        }
      }
    } else if (cls === "overlay") {
      stats.overlay++;
      // THE ENCLOSING CHAIN, not `childChain`: a node's own clip scope crops its own ink, which is the direction
      // that loses a label's outline (see `intersectOverlayClip`). This is the same chain `buildHitEntry` below
      // is handed for this node, so paint and touch crop on one rule.
      const record = overlayRecordFor(input, clipChain, forcedEffectOverlay);
      if (record) {
        overlayRecords.push(record);
        overlayByKind[record.kind]++;
        options.semanticOverlay?.(input, record, list.count);
        if (trackingLocalAnims && clipChain.length > 0) {
          // See `overlayClipped`: this record's crop is a function of WHERE its box lands inside the enclosing
          // intersection, so moving it can add or remove a crop the patcher has no way to recompute.
          overlayClipped.add(id);
        }
        // The effect surface's own pixels, RIGHT HERE, at the node's paint index. Emitting from inside the
        // walk is what makes the quad free of every problem the DOM overlay has with depth: it lands between the
        // commands the game paints before and after this node, inside whatever clip scopes are open, and inside
        // the node's own `NodeCommandRange` for the tier-3 patcher — none of which needed a line of new plumbing.
        //
        // NOT banked into the cover pass. `coverBoxes` feeds `OverlayRecord.coveredAbove`, whose only consumer is
        // the HOIST RULE — which is inert for exactly these kinds once the flag is on (and which a follow-up
        // retires outright). Banking them would change `coveredAbove` for the OTHER records under the flag and
        // for nothing else, i.e. it would move a number no one reads.
        if (stageOwnedNoop?.(input, record) === true) {
          stageOwnedNoopIds.add(record.id);
        } else if (fxSource !== null && FX_QUAD_KINDS.has(record.kind)) {
          const screen = fxSource.emitScreen?.(input, record) ?? 0;
          if (screen === "pending") {
            // Strict admission owns the pending semantic record and prevents
            // presentation; never substitute a DOM effect host.
          } else if (screen > 0 || emitFxQuad(input, record, scratch, sink, fxSource) > 0) {
            stats.fxQuads++;
            fxQuadIds.add(record.id);
          }
        }
        // …and the SPINE twin (A2), SELECTIVE. A still is worth its VRAM only where the hoisted `<img>` is
        // actually wrong — where the game paints over the creature — so `wanted` gates on the PREVIOUS build's
        // cover answer (see `SpineQuadSource`). Every "no" on this path falls back to today's hoist, which is why
        // there is no state in which a creature disappears.
        //
        // Multi-frame clips are NOT reachable here at all: `overlay.spineQuads()` publishes only committed
        // single-frame stills, so `boxFor` answers null for an animating creature and it keeps its canvas.
        const spineStart = list.count;
        if (spineSource !== null && record.kind === "spine" && spineSource.wanted(record.id)) {
          const meshes = node === undefined ? 0 : spineSource.emitMeshes?.(record, node) ?? 0;
          if (meshes === "pending") {
            // A strict source owns the upcoming frame but must not present a
            // partial raster/DOM substitute while it is loading.
          } else if (meshes > 0) {
            stats.spineQuads += meshes;
            spineQuadIds.add(record.id);
          } else {
            const box = spineSource.boxFor(record.id);
            if (box !== null && spineSource.admit(record.id) && emitSpineQuad(record, box, node, scratch, sink) > 0) {
            stats.spineQuads++;
            spineQuadIds.add(record.id);
            }
          }
        }
        if (options.diagnosticCommandRoles && record.kind === "spine") for (let command = spineStart; command < list.count; command++) spineCommands.add(command);
        // …and the CARD TRAIL (A4). Unlike the two above, this surface has no other way to reach the screen on
        // this backend at all: the overlay has never had an element for a trail, so before this the comet simply
        // was not drawn. The strip is the client's own integration of the card's motion (`trailSource`), and
        // emitting it HERE is what puts it under everything the game paints over a flying card.
        if (trailSource !== null && record.kind === "trail") {
          const pushed = emitTrailQuads(input, record, scratch, sink, trailSource);
          if (pushed > 0) {
            stats.trailQuads += pushed;
            trailQuadIds.add(record.id);
          }
        }
        // …and the LABEL. `boxFor` resolves the spec, lays the text out and rasters it, all inside this
        // build — the same "uploading happens where a budget can see it" rule the other three registries take.
        // Every null is safe by the same argument the spine branch makes: no quad means the DOM overlay keeps its
        // element and the label renders exactly as it does today.
        const textStart = list.count;
        if (record.kind === "text") {
          const semanticDrawn = semanticText?.(input, record, list.count) === true;
          if (semanticDrawn) {
            textQuadIds.add(record.id);
          }
          // THE GLYPH PATH FIRST, WHEN THERE IS ONE, and only then the raster — see `glyphSource` for why the
          // two are exclusive per label (drawing both is double ink at a half-pixel offset, which reads as a
          // bolder, blurrier label rather than as a bug). `runs === 0` is every one of the glyph path's five
          // refusals plus "the pass drew nothing", and it falls straight through to the raster below.
          let runs = 0;
          let richPending = false;
          let cached = false;
          const cacheEligible = node !== undefined && canvasBlend(node) === 0 && (!node.richText || glyphSource?.emitRich === undefined);
          if (!semanticDrawn && gpuCacheSource !== null && !cacheEligible) gpuCacheSource.fallback?.("unsupported");
          if (!semanticDrawn && gpuCacheSource !== null && cacheEligible) {
            const box = gpuCacheSource.boxFor(record);
            if (box !== null && emitTextQuad(record, box, node, scratch, sink, null) > 0) {
              cached = true;
              stats.textQuads++;
              textQuadIds.add(record.id);
            }
          }
          if (!semanticDrawn && !cached && glyphSource?.emitRich !== undefined && node !== undefined && node.richText) {
            const emitted = glyphSource.emitRich(input, record, scratch, sink);
            if (emitted === "pending") {
              richPending = true;
            } else {
              runs = emitted;
            }
          } else if (!semanticDrawn && !cached && glyphSource !== null) {
            const block = glyphSource.blockFor(record);
            if (block === "pending") {
              richPending = true;
            } else if (block !== null) {
              runs = emitTextGlyphs(record, block, scratch, sink, glyphFloor);
            }
          }
          if (runs > 0) {
            stats.textGlyphLabels++;
            stats.textGlyphRuns += runs;
            // The SAME id set the raster path publishes. Its consumers ask "did the canvas draw this label", not
            // "how" — the overlay drops its element on either answer, and a label drawn as outlines that kept a
            // hoisted element would render twice.
            textQuadIds.add(record.id);
          } else if (!semanticDrawn && !cached && !richPending && textSource !== null) {
            const box = textSource.boxFor(record);
            if (box !== null && emitTextQuad(record, box, node, scratch, sink, textSnap) > 0) {
              stats.textQuads++;
              textQuadIds.add(record.id);
            }
          }
        }
        if (options.diagnosticCommandRoles && record.kind === "text") for (let command = textStart; command < list.count; command++) textCommands.add(command);
      }
    } else {
      stats.skip++;
    }
    if (!hidden && isCombatPileContainer(node)) {
      handRaiseAnchorId = id;
      if (options.handRaiseChrome) {
        const beforeChrome = list.count;
        options.handRaiseChrome.emit(input, scratch, sink);
        if (list.count > beforeChrome) handRaiseChromeCommand = beforeChrome;
      }
    }
    if (onNode) {
      onNode(id, cls);
      if (diagnosticHidden) hiddenWalk!.onNodes++;
    }
    const paintEnd = list.count;
    options.semanticNode?.(input, cls, paintStart, paintEnd);
    if (diagnosticHidden && options.semanticNode) hiddenWalk!.semanticNodes++;
    if (memoRec !== null) {
      memoRec.emitIds.push(id);
      memoRec.emitIdx.push(memoInput);
      if (cls !== "skip") memoRec.refuse = "class";
    }
    if (paintEnd > paintStart) {
      ranges.set(id, { start: paintStart, paintEnd });
    }

    if (wantHits && isHitSurfaceCandidate(node)) {
      if (diagnosticHidden) hiddenWalk!.hitCandidates++;
      const entry = buildHitEntry({
        node,
        nodes,
        memo: hitMemo,
        order: input.order,
        // The DRAWN pose MINUS any hover-tip stamp — see the tip block for the six samples that says. Identical
        // to `gFinal` for every node outside a tooltip subtree.
        mFinal: gHitFinal,
        mGame: gGame,
        clipScopeChain: clipChain,
        paints: cls !== "skip",
        hidden,
        spreadDx,
        renderedWidth: spreadWidth,
        spreadProp
      });
      if (entry) {
        hitEntries.push(entry);
      }
    }

    for (let i = behind; i < kids.length; i++) {
      walk(kids[i], gGame, gRaw, cascadeOpacity, childR, childG, childB, hidden, childChain, drawOffX, drawOffY, gFinal[5], childSpread, vsSelf, vsHitSelf, childInCardReward, drawnMoved, animMoved);
    }

    if (clip) {
      const pop = list.popClip();
      clipRanges.set(id, { push: clipPushIndex, pop });
    }
    if (childSpread !== null) {
      // AFTER both child loops, which are this context's only readers. Paired with the `takeSpreadCtx` above on
      // every path out of this frame, so the pool's cursor is always the walk's current depth.
      spreadDepth--;
    }
    if (outerHidden) {
      const elapsed = performance.now() - hiddenStarted;
      hiddenWalk!.elapsedMs += elapsed;
      hiddenWalk!.maxRootMs = Math.max(hiddenWalk!.maxRootMs, elapsed);
      hiddenWalk!.commands += list.count - hiddenCommandStart;
      hiddenWalk!.hits += hitEntries.length - hiddenHitStart;
      hiddenWalk!.overlays += overlayRecords.length - hiddenOverlayStart;
    }
    if (memoRoot !== null) {
      hiddenMemo!.finish(memoRoot, list.count, hitEntries.length, overlayRecords.length);
      memoRec = null;
    }
  };

  const walkRoots = () => { for (const id of order.rootIds) {
    walk(
      id,
      IDENTITY_AFFINE,
      IDENTITY_AFFINE,
      1,
      IDENTITY_TINT.r,
      IDENTITY_TINT.g,
      IDENTITY_TINT.b,
      false,
      NO_CLIP_SCOPES,
      0,
      0,
      0,
      spreadRoot,
      null,
      null,
      false,
      false,
      false
    );
  } };
  if (profilePhase) profilePhase("root-walk", walkRoots);
  else walkRoots();
  hiddenMemo?.end();

  if (profilePhase) profilePhase("overlay-coverage", () => markCoveredOverlays(overlayRecords, spineSource, coverOrders, coverBoxes, coverCount));
  else markCoveredOverlays(overlayRecords, spineSource, coverOrders, coverBoxes, coverCount);

  stats.commands = list.count;
  stats.textures = textures.size;
  stats.hitEntries = hitEntries.length;
  stats.maxClipDepth = list.maxClipDepth;
  if (assert && list.clipDepth !== 0) {
    throw new Error(`[buildDrawList] unbalanced clip stack: ${list.clipDepth} scope(s) left open`);
  }
  if (hiddenWalk !== null) options.hiddenWalkDiagnostic!(hiddenWalk);

  return {
    order,
    overlayRecords,
    hitEntries,
    ranges,
    nodePaintInputs,
    clipRanges,
    handRaiseChromeCommand,
    handRaiseAnchorId,
    fxQuadIds,
    stageOwnedNoopIds,
    spineQuadIds,
    trailQuadIds,
    textQuadIds,
    textCommands,
    spineCommands,
    viewScaleStamps,
    backstopOrder,
    backstopAlpha,
    backstopBlack,
    localAnimFrames,
    viewScaleCandidates,
    overlayClipped,
    stats
  };
}

function rgbOf(color: MirrorColor | null): { r: number; g: number; b: number } {
  return color ? color : IDENTITY_TINT;
}
