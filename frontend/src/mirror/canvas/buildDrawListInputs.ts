import { affineMul, type Affine } from "@/mirror/affine";
import { resolveSceneInfo, type HitMemo } from "@/mirror/canvas/hitTest";
import type { HiddenSubtreeMemo } from "@/mirror/canvas/hiddenSubtreeMemo";
import type { PaintOrderCache } from "@/mirror/canvas/paintOrder";
import type {
  FxQuadSource,
  GlyphFloorProbe,
  NodeClass,
  NodePaintInput,
  OverlayRecord,
  PaintScratch,
  PaintSink,
  SpineQuadBox,
  TextGlyphSource,
  TextQuadSource,
  TextSnap,
  TrailQuadSource
} from "@/mirror/canvas/paintSpec";
import type { SpreadAudit } from "@/mirror/canvas/spreadAudit";
import type { TipAabb } from "@/mirror/hoverTipScaleMath";
import { REMOTE_FOLLOWER_TYPES } from "@/mirror/renderer/interactionPolicy";
import { spreadSceneIdentityEnv } from "@/mirror/renderer/staticBackgroundPolicy";
import { nodeTypeLeaf, type MirrorNode } from "@/mirror/sceneTree";
import { fieldDxAtOriginX, type SpreadEnv, type SpreadOut } from "@/mirror/spreadLayout";
import type { ViewScaleEnv } from "@/mirror/viewScaleLayout";

/** One node's rendered placement, read back through {@link BuildDrawListOptions.captureGlobals}. */
export interface CapturedGlobal {
  /** The node's RENDERED global affine, BEFORE any cosmetic offset — i.e. what the walk baked. */
  g: Affine;
  /** The node's parent's rendered origin Y, so a parent-relative painted Y is `g[5] - parentTy`. */
  parentTy: number;
  /**
   * …and the pose it is ACTUALLY DRAWN AT: `g` with the inherited cosmetic offset and the view-scale product
   * folded in — the matrix the paint block uses. `g` cannot answer for it (it is deliberately pre-offset, because
   * its original consumers compose the NEXT offset against it), and the difference is exactly the readable-hand
   * lift, which is the term a landing measurement has to be able to subtract out rather than guess at.
   */
  drawn: Affine;
  /** Effective CanvasItem self-paint modulation, after cascaded modulate + self_modulate. */
  modulate: readonly [number, number, number, number];
}

/**
 * A node's animated alpha, as the renderer's evaluator resolved it.
 *
 * The two factors are the SAME two the walk composes: `mod` replaces `modulate.a` (and therefore CASCADES to the
 * subtree), `self` replaces `self_modulate.a` (the node's OWN paint alone). Null on a field means "the streamed
 * value stands" — a transform tween running beside no fade writes neither.
 *
 * This is the alpha twin of {@link BuildDrawListOptions.transformOverrides}, and it exists for the same reason: a
 * canvas repaints from the caller's state every frame, so an animated value has to reach the walk as an input
 * rather than as a style already written onto an element.
 */
export interface AlphaOverride {
  mod: number | null;
  self: number | null;
}

/** The two alphas the wire streams for a node, filled into a caller-owned pair. See {@link streamedAlphasOf}. */
export interface StreamedAlphas {
  /** `modulate.a`, falling back to `opacity` — the factor that CASCADES to the subtree. */
  mod: number;
  /** `self_modulate.a` — the node's OWN paint alone. */
  self: number;
}

/**
 * The streamed halves of a node's alpha, which {@link AlphaOverride} substitutes for.
 *
 * Exported because the tier-3 patcher has to answer the same question the walk answers — "what alpha is this node
 * painting at" — for a node it is NOT re-walking, and a restated two-liner there would be a second copy of a rule
 * this file owns. Fills a caller-owned pair so a subtree walk allocates nothing.
 */
export function streamedAlphasOf(node: MirrorNode, out: StreamedAlphas): StreamedAlphas {
  out.mod = node.modulate ? node.modulate.a : node.opacity;
  out.self = node.selfModulate ? node.selfModulate.a : 1;
  return out;
}

/** A cosmetic design-space translation applied to a node AND EVERYTHING UNDER IT. See `cosmeticOffsets`. */
export interface CosmeticOffset {
  dx: number;
  dy: number;
}

/**
 * The two spread answers a stateless build cannot derive from the state it was handed — both of them lookups into
 * what a PREVIOUS walk resolved, exactly as the DOM walk reads them out of its retained records.
 *
 * Without one, an owner-anchored floater rides its parent and a remote follower takes its own positional claim:
 * both are the DOM's own "cannot resolve" fallbacks, so the degraded answer is a legal spread rather than a hole.
 */
export interface SpreadRegistry {
  /** The cumulative shift of the control an `anchorOwnerId` floater is positioned from. */
  ownerDx(ownerId: string, fallbackDx: number): number;
  /** The shift of whatever content sits under a remote cursor's true game point (`hitTestShift`'s answer). */
  followerShift(gx: number, gy: number): number;
}

/**
 * What a build needs to paint SPINE STILLS inside the canvas instead of hoisting them.
 *
 * THREE QUESTIONS, and they are separate because they are answered by three different things.
 *
 * `boxFor` is the DOM overlay's own committed geometry — where the decoded `<img>` sits inside the node — which
 * this walk cannot derive: a `SpineSprite` streams no `localRect`, which is exactly why its record box is a 0x0
 * anchor and why the cover pass has had no opinion about spine until now. It comes from `overlay.spineQuads()`.
 *
 * `wanted` is the SELECTIVITY, and it carries a deliberate ONE-BUILD LAG. A quad is worth its VRAM only where a
 * hoisted `<img>` is actually WRONG — where the game paints something over the creature — and that is the cover
 * pass's answer, which is only available AFTER the walk that would have to emit the quad. So the caller banks
 * build N's answer and this reads it on build N+1; `spreadDxByNode` has the same discipline for the same reason.
 * The worst case is one frame of today's hoist, and today's hoist is what a refusal falls back to at every step.
 *
 * `admit` NAMES the clip for the build in progress and says whether its pixels are on the GPU — the caller's
 * residency call, wrapped because the pixels are a DOM element and this module never sees one.
 */
export interface SpineQuadSource {
  boxFor(nodeId: string): SpineQuadBox | null;
  wanted(nodeId: string): boolean;
  admit(nodeId: string): boolean;
  /**
   * Optional DOM-free geoclip emission at this semantic Spine position. The
   * native stage list is owned by the source; the facade observes its count so
   * painter order and command ranges remain one stream. `"pending"` suppresses
   * the raster fallback until a stage-owned artifact settles.
   */
  emitMeshes?(record: OverlayRecord, node: MirrorNode): number | "pending";
}

/**
 * The LATCHED WIRE-LOCAL of a map-quill stroke — `mirrorRenderer.pinnedStrokeLocal`'s twin, owned by the
 * caller because the latch is per-STREAM state and this module is stateless.
 *
 * A quill stroke's local transform is the DrawViewport's viewport→screen fit and is CONSTANT for the stroke's
 * life: the stroke never moves inside the viewport, and scrolling the map moves the MapDrawing ANCESTOR. A stale
 * viewport prefix on the producer side therefore drags finished annotations off the map — which is the literal
 * symptom in the user's "map drawings cannot be seen" — and the fix on both backends is to read a stroke's local
 * exactly once.
 *
 * LOCAL, NEVER GLOBAL, and the difference is the whole point: latching the composed global would freeze the
 * annotation ON SCREEN, so the map would scroll out from under it. Substituted for `node.transform` itself, so
 * BOTH `gGame` and `gRaw` carry it — this is a correction to what the wire SAID, not a cosmetic override.
 */
export interface PinnedLocalSource {
  /** The latched local for this stroke, latching `local` on first sight. Never called for anything else. */
  pin(id: string, local: Affine): Affine;
}

/**
 * One node's IDLE-LOOP pose for this frame — the numeric replacement for the CSS animation the DOM backend
 * puts on the same node, sampled by `canvas/idleAnim.ts` from `tweenLoop`'s phase.
 *
 * TWO CHANNELS, because the vocabulary has two shapes and they compose in different places (see the walk):
 *   * `pre`  — a PARENT-space translate, applied ahead of the node's own wire matrix. The enemy-intent bob: the
 *              game moves the HOLDER and its subtree rides along, which is what this spelling reproduces.
 *   * `post` — a node-LOCAL 2x3, applied after the composition. The orb spin and the map-point pulse: a rotation
 *              or a uniform scale about the node's own pivot. Local, so it cannot orbit the design origin — the
 *              failure the DOM backend needs a whole self-layer child to avoid.
 *
 * DRAWN ONLY, and only through `gRaw`. `gGame` — the pose a tap sends to the game — never sees either channel,
 * because the producer has PINNED these loops at rest and the game believes they are still there.
 *
 * The alpha half of the vocabulary (the proceed and end-turn glows) needs no channel here at all: it composes
 * into `alphaOverrides` at the renderer, which keeps an alpha-only idle frame inside the tier-3 patcher.
 */
export interface LocalAnim {
  pre: readonly number[] | null;
  post: readonly number[] | null;
}

/**
 * ONE NODE'S RENDERED GLOBAL under a local anim — the composition law of {@link LocalAnim}, as a function.
 *
 * Exported and shared rather than restated, because the retained TRANSFORM patch has to compute the pose this
 * walk WOULD have produced at a new phase, and two spellings of this law that drift are a wrong picture nobody
 * can see (the patched list is self-consistent; it is just not the list a rebuild would have written). The walk
 * below calls this, `renderer/stage/retainedComposition.ts` calls this, and there is no third copy.
 *
 * `override` wins over the pre/local composition and `post` decorates whatever survives — see the call site for
 * why that order is the DOM's.
 */
export function composeLocalAnimGlobal(
  parentFinal: Affine,
  own: readonly number[] | null | undefined,
  override: readonly number[] | null,
  pre: readonly number[] | null,
  post: readonly number[] | null
): Affine {
  const ownDraw = pre !== null && own != null ? affineMul(pre as Affine, own as Affine) : own;
  let gRaw: Affine =
    override != null
      ? (override as Affine)
      : ownDraw == null
        ? // A transform-less node inherits; a `pre` on one still lands in its parent's space, which is where a
          // translate belongs whichever space the stream is in.
          pre !== null
          ? affineMul(parentFinal, pre as Affine)
          : parentFinal
        : affineMul(parentFinal, ownDraw as Affine);
  if (post !== null) {
    gRaw = affineMul(gRaw, post as Affine);
  }
  return gRaw;
}

/**
 * THE CALLER'S HALF OF THE HOVERTIP SCALE — the two questions a stateless build cannot answer for itself, plus
 * the gate.
 *
 * Everything else the shared policy (`tipScaleLayout`) asks about is a fact of the tree or of this frame's
 * geometry, which the walk has; what it does NOT have is the anchor OWNER. A tip points at an arbitrary node —
 * a hand card, a creature, a reward row — that the walk may not have reached, and whose wide-screen shift is a
 * function of a chain this build has not composed yet. The caller answers it out of the state and the LAST
 * build's shifts, which is precisely what the DOM pass does (it reconstructs the owner from `cParentGlobal` +
 * the retained `record.spreadDx`) and what `SpreadRegistry.ownerDx` already ships for floaters. Worst case the
 * owner's shift is one build old, on a widened stage, for one frame.
 */
export interface CanvasTipScaleEnv {
  /** The readability-scaling setting ⇒ false skips the whole pass for the build. */
  enabled(): boolean;
  /** The topmost interactive rect containing a design point, excluding `exclude` — the resolve's leg (iii). */
  hitTestAt(x: number, y: number, exclude: string): string | null;
  /** The owner's DESIGN-space AABB as it is being drawn (spread shift folded in), or null if unplaceable. */
  ownerBoxOf(ownerId: string): TipAabb | null;
}

export interface BuildDrawListOptions {
  /** Optional coarse synchronous spans; absent from ordinary production builds. */
  profilePhase?: <T>(phase: "paint-order" | "root-walk" | "overlay-coverage", run: () => T) => T;
  /** Collect exact command ownership for default-off executor ablation diagnostics. */
  diagnosticCommandRoles?: boolean;
  /** One aggregate per successful build; times only outermost invisible/orphan subtree walks. */
  hiddenWalkDiagnostic?: (summary: HiddenWalkSummary) => void;
  semanticBegin?: () => void;
  /** Backend-neutral node paint record collector for gated diagnostics. */
  semanticNode?: (input: NodePaintInput, cls: NodeClass, start: number, end: number) => void;
  /** Experimental semantic text consumer, called at the exact painter boundary before glyph/raster conversion. */
  semanticText?: (input: NodePaintInput, record: OverlayRecord, insertionIndex: number) => boolean;
  /** Experimental backend hook for non-text overlay pixels at their semantic painter position. */
  semanticOverlay?: (input: NodePaintInput, record: OverlayRecord, insertionIndex: number) => void;
  /** Let a backend place a baked effect at a shader or boxless particle node's own paint slot. */
  forceEffectStillOverlay?: (node: MirrorNode) => "shader" | "particles" | null;
  /**
   * Wide-screen stage factor (`stageWidth / 1920`). 1 = no spread, and then the whole spread walk short-circuits:
   * every node's `dx` is 0, `mFinal === mGame`, and no context object is allocated.
   */
  spreadFactor?: number;
  /** See {@link SpreadRegistry}. Null ⇒ the two fallbacks above. */
  spreadRegistry?: SpreadRegistry | null;
  /**
   * The view-scale environment (the readability setting + this backend's scene resolver).
   *
   * Absent or null means the caller does not request the pass: no node-type leaf is resolved, no stamp is measured,
   * `viewScaleStamps` stays empty, and the list keeps its unscaled values. A disabled `env.enabled()` is the same at
   * runtime, because it is read once per build and gates the whole feature on one hoisted boolean.
   */
  viewScaleEnv?: ViewScaleEnv | null;
  /**
   * The HOVERTIP-SCALE environment — the caller's half of `tipScaleLayout` (the anchor-owner resolve
   * and this backend's scene/type lookups). Absent or null means the pass never runs, on the same terms
   * `viewScaleEnv` states: no tip is measured, no stamp is folded, and the list is byte-identical to a build
   * without the feature. The readability-scaling setting reaches it through `enabled()`.
   *
   * The env's `drawnBoxOf` / `childIdsOf` are NOT what measures the tip's children — the walk does that inline,
   * at the pose it is drawing them at this frame (see the tip block in `walk`). What the caller answers is the
   * OWNER: any node on screen, which the walk may not have reached yet.
   */
  tipScaleEnv?: CanvasTipScaleEnv | null;
  /**
   * Per-node ABSOLUTE spread shift, written back for the caller to RETAIN — it is the map a {@link SpreadRegistry}
   * answers `ownerDx` out of on the NEXT build, which is why the builder does not keep it itself. Cleared and
   * refilled per build; left untouched (and therefore stale-but-harmless) while the stage is not widened.
   */
  spreadDxOut?: Map<string, number> | null;
  /**
   * …and WHICH FIELD FORMULA produced each of those shifts ({@link SpreadOut.fieldMode}), for the diagnostic seam
   * alone. Opt-in and absent in production: the answer separates "this node's claim was measured at the wrong
   * pose" (a field claimer whose rebase did not fire) from "this node never claims a field at all" (a rigid rider,
   * an anchor-algebra Control), which are different bugs with the same symptom and cannot be told apart from the
   * shift alone. Written on the same line as `spreadDxOut`, so the two can never describe different nodes.
   */
  spreadFieldModeOut?: Map<string, number> | null;
  /**
   * The stage-wide field audit's sink (`?spreadAudit=1`) — see {@link SpreadAudit}. Null in production and in every
   * spec that does not ask for it, and then not one comparison runs.
   */
  spreadAudit?: SpreadAudit | null;
  /** Per-node RENDERED global substitutions (the DOM walk's `transformOverride`) — tween/flight samples. */
  transformOverrides?: ReadonlyMap<string, readonly number[]> | null;
  /** Per-node animated alpha (see {@link AlphaOverride}). Empty whenever nothing is animating. */
  alphaOverrides?: ReadonlyMap<string, AlphaOverride> | null;
  /**
   * Per-node COSMETIC design-space translations, applied to the node and INHERITED by its whole subtree.
   *
   * The DOM backend's twin is the individual CSS `translate` property (`applyHeldLift`, `applyLocalOffset`): it
   * composes on top of the element's baked `matrix()` and, because the mirror's DOM nests a node's children under
   * it, moves the subtree for free. A flat draw list has no such nesting, so the offset is threaded down the walk
   * and added to each descendant's own drawn origin — which keeps a lifted card root and its art together.
   *
   * DRAWN ONLY. `mGame` — what a tap sends to the game — never sees it, exactly as the DOM lift "never affects
   * hit-testing or what's sent to the game".
   */
  cosmeticOffsets?: ReadonlyMap<string, CosmeticOffset> | null;
  /**
   * Read back the RENDERED global (pre-cosmetic-offset) of a handful of named nodes.
   *
   * The caller needs a node's last-painted placement to compose the NEXT frame's cosmetic offset against it
   * (`scrollRenderedY`). Opt-in and id-keyed rather than a whole-scene map: a per-node `Map.set` over ~3000 nodes
   * would cost more than everything it serves. `parentTy` is the parent's rendered origin Y, so the caller can
   * recover the PARENT-RELATIVE painted Y the DOM backend reports from its element's baked `matrix()`.
   */
  captureGlobals?: { ids: ReadonlySet<string>; out: Map<string, CapturedGlobal> } | null;
  /**
   * Subtree roots the walk must not enter at all — no paint, no overlay record, no hit surface, no descent.
   *
   * The DOM backend's twin is its static-background BUILD HOLD, which folds into `visit`'s `hidden` rather than
   * its `suppressed` precisely so the subtree is never CONSTRUCTED: no element, no atlas canvas, no gsw shader or
   * particle binding below it. A draw list has no construction to hold back, so the equivalent is simply not
   * walking — which is also strictly cheaper than walking a subtree that classifies every node `skip`.
   */
  skipRoots?: ReadonlySet<string> | null;
  /**
   * Per-node stretched paint widths (the DOM walk's `renderWidthOverride`). The spread walk fills these itself
   * for an anchored SPAN it widened; this map is the escape hatch for a caller that wants to force one, and the
   * spread's own answer wins where both apply.
   */
  renderWidthOverrides?: ReadonlyMap<string, number> | null;
  /**
   * THE EFFECT-SURFACE SOURCE (see {@link FxQuadSource}).
   *
   * ABSENT IS THE DEFAULT AND IT MUST STAY BYTE-IDENTICAL. Without one, the `overlay` branch pushes a record and
   * nothing else. That keeps the offline draw-list gate (which has no GL, no gsw runtime and therefore no surfaces)
   * producing its source-free list, float for float — the same contract `viewScaleEnv` has one option up.
   *
   * With one, a shader or particle record ALSO emits a quad at the node's own paint index (see
   * `paintSpec.emitFxQuad`), which is the whole of the "effects into the canvas" path.
   */
  fxSource?: FxQuadSource | null;
  /**
   * Strict single-canvas-only no-op admission. The caller must return true
   * only for a typed proof of zero pixels; it is never a fallback for an
   * unavailable effect producer.
   */
  stageOwnedNoop?: (input: NodePaintInput, record: OverlayRecord) => boolean;
  /**
   * THE SPINE-STILL SOURCE — see {@link SpineQuadSource}.
   *
   * ABSENT MUST STAY BYTE-IDENTICAL, exactly like `fxSource` one option up: without one the
   * `overlay` branch pushes a record and nothing else, the cover pass keeps its "a 0x0 record has no extent, so
   * no opinion" rule, and the offline gate — which has no DOM, no decoded image and therefore no source — builds
   * the same list float for float.
   */
  spineSource?: SpineQuadSource | null;
  /**
   * THE CARD-TRAIL SOURCE — the retired TS canvas renderer's trail integrator supplied one; no current caller does.
   *
   * ABSENT IS BYTE-IDENTICAL, exactly like `fxSource` and `spineSource` above: without one the `overlay` branch
   * pushes a record and nothing else, which is what the offline draw-list gate builds (it has no renderer, so no
   * point histories and no source).
   */
  trailSource?: TrailQuadSource | null;
  /**
   * THE TEXT-RASTER SOURCE — see {@link TextQuadSource}.
   *
   * ABSENT IS THE DEFAULT AND IT MUST STAY BYTE-IDENTICAL, the same contract the three sources above hold: without
   * one the `overlay` branch pushes a text record and nothing else, and the offline draw-list gate — which has no
   * 2D context, no font and therefore no raster — builds the same list float for float.
   *
   * CLASSIFICATION IS UNTOUCHED EITHER WAY. A text node stays `overlay` whether or not its pixels reach the list,
   * exactly as a shader node does under the fx path, so the union oracle the offline gate checks is the same set on both
   * settings. That is why turning this on cannot move a single number in that gate.
   */
  textSource?: TextQuadSource | null;
  /** Default-off same-context GPU label raster. Asked before analytic glyphs. */
  gpuCacheSource?: TextQuadSource | null;
  /**
   * THE GLYPH SOURCE — see {@link TextGlyphSource}.
   *
   * ABSENT IS BYTE-IDENTICAL on the rule every source above holds, and here it is also the ONLY thing that keeps
   * the offline draw-list gate meaningful: that gate has no GL context, no wasm and therefore no shaper, so a
   * build without one must produce the list it always did, float for float.
   *
   * ASKED BEFORE `textSource`, AND THE TWO ARE EXCLUSIVE PER LABEL. A label whose outline the glyph path drew
   * must not also be rastered and blitted on top of itself — that is double ink at a half-pixel offset, which
   * reads as a bolder, blurrier label rather than as an obvious bug. Every one of the glyph source's refusals
   * falls straight through to the raster path below it, so "glyphs first" costs nothing when it declines — which
   * it now does rarely, since the outline stopped being one of them.
   */
  glyphSource?: TextGlyphSource | null;
  /**
   * THE FIDELITY-FLOOR CENSUS for the runs this build emits — see `paintSpec`'s {@link GlyphFloorProbe}.
   *
   * DIAGNOSTIC, and absent is the default: with no probe not one float in the built list changes, which is the
   * rule every option here holds and what keeps the offline gate byte-identical. Only the RENDERER installs one,
   * because only it knows the stage's design-to-device factor.
   */
  glyphFloor?: GlyphFloorProbe | null;
  /**
   * THE DEVICE-PIXEL SNAP for label quads — the grid and the per-label rest test. See `paintSpec`'s
   * {@link TextSnap} for what the snap buys, what it costs, and why rest is asked of the label rather than of the
   * frame.
   *
   * ABSENT IS THE DEFAULT AND IT IS BYTE-IDENTICAL, on the rule every option here holds: without one the composed
   * matrix is passed through untouched, so the offline gate and every pre-existing spec keep the floats they had.
   *
   * STATEFUL, and the caller owns that state: `atRest` is called once per label per build and RECORDS as it
   * answers, so the same object must live across builds.
   */
  textSnap?: TextSnap | null;
  /**
   * PIN A MAP-QUILL STROKE'S WIRE-LOCAL. Absent ⇒ nothing is pinned and every matrix below remains streamed,
   * which is the offline gate's unpinned mode.
   *
   * Consulted for a node carrying stroke geometry and nothing else — see
   * {@link PinnedLocalSource} and the call site.
   */
  pinnedLocals?: PinnedLocalSource | null;
  /**
   * PER-NODE IDLE-LOOP POSES — see {@link LocalAnim}. Absent ⇒ no node is animated and every matrix remains
   * at its streamed pose, which is the offline gate's no-animation mode.
   */
  localAnims?: ReadonlyMap<string, LocalAnim> | null;
  /**
   * Fill `viewScaleCandidates` even when nothing animates locally. The cosmetic-offset patch (`rustOffsetPatch`)
   * reads it: a stamp is measured where the node is drawn, so a candidate cannot be re-posed by a translation.
   */
  trackViewScaleCandidates?: boolean;
  /**
   * PER-NODE PAINT SUBSTITUTES — a shallow clone of the node carrying a DIFFERENT
   * frame's texture fields, used for this node's paint and for nothing else.
   *
   * An enemy intent's glyph is a frame ANIMATION the producer freezes game-side: the wire ships the whole frame
   * set once (sticky) and forces the node's `textureUrl`/`textureRegion`/`textureMargin` to frame 0, leaving the
   * client to cycle the rest. On the DOM backend that is a canvas blit onto the node's own atlas canvas; here it
   * is simply a different source rect, so the substitute needs no new emitter and `emitAtlasRegion` is untouched.
   *
   * Absent ⇒ every node paints exactly what the wire streamed, which is what the offline gate builds. The clone
   * carries the same `parentId`/`name`/`nodeType`, so the walk, the spread, the clip chain and the hit entry are
   * all identical to the wire node's by construction.
   */
  frameSubstitutes?: ReadonlyMap<string, MirrorNode> | null;
  /** Optional canvas-owned CouchCoop HUD paint; absent leaves the draw list byte-identical. */
  handRaiseChrome?: { emit(input: NodePaintInput, scratch: PaintScratch, sink: PaintSink): number } | null;
  /** Reused sibling sorts across builds. Optional; without one every parent is sorted every build. */
  paintOrderCache?: PaintOrderCache;
  /** Comparison-only complete PaintOrder reuse; absent keeps the existing build path. */
  structureReuse?: boolean;
  /**
   * Reused scene-identity / touch-owner walk cache. Optional; without one both walks run per node per build, as
   * they did before. RESET at the top of every build — see {@link HitMemo} for why the lifetime is exactly that.
   */
  hitMemo?: HitMemo;
  /** Reused command payloads. Optional; one is created per build otherwise. */
  scratch?: PaintScratch;
  /** Build hit entries (default true). Off is for a pure paint benchmark. */
  hitTest?: boolean;
  /**
   * Default-off exact memo of what outermost invisible/orphan subtrees publish (`hiddenSubtreeMemo.ts`). The same
   * memo must live across builds; absent walks every hidden subtree, as before.
   */
  hiddenSubtreeMemo?: HiddenSubtreeMemo | null;
  /** Walk memoized subtrees anyway and count where a replay would have differed. Costs the full walk. */
  hiddenSubtreeMemoVerify?: boolean;
  /** Dev/test invariant assertions (default: `paintOrderAssertsOn()`). */
  assert?: boolean;
  /** Texture page sizes; defaults to `textureCache.naturalSize`. See `paintSpec`'s `EmitOptions`. */
  textureSize?: (url: string) => { width: number; height: number } | null;
  /** `reset()` the list before filling it (default true). */
  resetList?: boolean;
  /**
   * Called once per visited node with its classification. A pure OBSERVER seam — the offline gate uses it to
   * compare the builder's `canvas ∪ overlay` set against the independent oracle without the builder having to
   * retain a per-node map it would otherwise never need.
   */
  onNode?: (id: string, cls: NodeClass) => void;
}

/** Observational synchronous work under outermost invisible/orphan roots; no scene content or IDs. */
export interface HiddenWalkSummary {
  outerRoots: number;
  visited: number;
  descendants: number;
  elapsedMs: number;
  maxRootMs: number;
  commands: number;
  hits: number;
  overlays: number;
  captures: number;
  paintInputs: number;
  semanticNodes: number;
  onNodes: number;
  spreadWrites: number;
  spreadComputations: number;
  viewScaleStamps: number;
  localAnimFrames: number;
  hitCandidates: number;
}

/**
 * The spread environment for one build: the three SCENE-IDENTITY branches (shared verbatim with the DOM walk, so
 * the two stages can never disagree about which nodes re-centre) plus the two REGISTRY answers, which come from
 * the caller's retained state or fall back the way the DOM walk falls back when it cannot resolve them.
 */
export function spreadEnvFor(
  nodes: ReadonlyMap<string, MirrorNode>,
  registry: SpreadRegistry | null,
  spreadFactor: number,
  // Told before each registry lookup: the answer depends on state outside the asking node's subtree.
  onRegistryRead: (reason: "spread-owner" | "spread-follower") => void
): SpreadEnv {
  return {
    ...spreadSceneIdentityEnv((id) => resolveSceneInfo(id, nodes)),
    // No registry ⇒ ride the parent, which is what the DOM walk does for a floater whose owner has no record yet.
    ownerDx: (ownerId, fallbackDx) => {
      if (registry === null) return fallbackDx;
      onRegistryRead("spread-owner");
      return registry.ownerDx(ownerId, fallbackDx);
    },
    // …and a follower with nothing resolvable under it takes a POSITIONAL claim at its own game X, which is
    // `hitTestShift`'s own no-painting-anchor fallback.
    remoteFollowerDx: (node, gx, gy) => {
      if (!REMOTE_FOLLOWER_TYPES.has(nodeTypeLeaf(node.nodeType))) return null;
      if (registry === null) return fieldDxAtOriginX(gx, spreadFactor);
      onRegistryRead("spread-follower");
      return registry.followerShift(gx, gy);
    }
  };
}
