import type { DrawList } from "@godot-scene-web/canvas";
import { affineInverse, affineMul, type Affine } from "@/mirror/affine";
import type { CapturedGlobal } from "@/mirror/canvas/buildDrawList";
import { resolveSceneInfo, type HitEntry } from "@/mirror/canvas/hitTest";
import { isCardTrailNode, isCardTrailRootNode } from "@/mirror/cardTrail";
import type { DrawnSceneSnapshot } from "@/mirror/renderer/canvas/drawnSceneSnapshot";
import type { CanvasInteractionRuntime, OffsetPatchFrame } from "@/mirror/renderer/canvas/interactionRuntime";
import type { CanvasVisualState } from "@/mirror/renderer/canvas/visualState";
import { spreadSceneIdentityEnv } from "@/mirror/renderer/staticBackgroundPolicy";
import type { MirrorNode, MirrorState } from "@/mirror/sceneTree";
import type { HeldPatchInputs } from "./heldPatchVerification";
import { isPureTranslation, type RetainedStageComposition, type RetainedStagePatch } from "./retainedComposition";
import { translatedSpanRefusal } from "./translatedSpan";
import { planWireSpread, type AncestorFrame } from "./wireSpreadPlan";

// rustOffsetPatch: the committed build's stretch factor and its spread field claimers (mode 1/2), for the
// translated-span refusal. `spreadFieldModeByNode` is refilled by every build attempt, committed or not.
// rustWireSpreadPatch (widened stage only): `dx` is the committed per-node spread shift, the build's value with every
// committed wire patch's moves applied (copy-on-write: the interaction frame data of each snapshot shares it), plus
// the floater owners and the follower lookups the committed build resolved through the registry.
export type CommittedSpread = { factor: number; claimers: ReadonlyMap<string, number>; shifted: ReadonlySet<string>;
  dx: ReadonlyMap<string, number> | null; modes: ReadonlyMap<string, number> | null; ownerReads: ReadonlySet<string>;
  followerPoints: readonly number[] };

// rustOffsetPatch: what a translate patch publishes beyond its commands (the offsets and raise plan it drew and the
// captured globals it moved), plus its planned inputs under verify. A wire translation of captured nodes adds its
// recomputed entries to `captures` and sets `wireCaptured`.
// rustWireSpreadPatch: `spread` is set on every patch whose wire spans the switch re-posed (even with no shift
// change), and holds each span node's new spread shift where it moved along the field.
export type PatchSidecar = { frame?: OffsetPatchFrame; captures?: Map<string, CapturedGlobal>; moved?: ReadonlySet<string>;
  /** rustOffsetPatch: wire roots whose span's offset change the wire patch draws (`foldWireOffsets`), by shift. */
  wireFolds?: ReadonlyMap<string, readonly [number, number]>;
  verify?: HeldPatchInputs; wireCaptured?: boolean; spread?: Map<string, number>; spreadSpans?: number;
  // rustTweenRootPatch: the override bank the patch drew (committed on publication), how many roots it re-posed,
  // and whether an open landing may ride it (no local animation or offset translation moved a landing node).
  tween?: { overrides: Map<string, readonly number[]>; roots: number };
  /** rustTweenRootPatch: an open landing may ride this patch (every landing node it moves was recomputed). */
  landingPatchable?: boolean;
  /** rustTextPatch: the labels whose re-prepared records this patch carries, and its verify inputs. */
  textOwners?: ReadonlySet<string>; textVerify?: HeldPatchInputs };

interface TweenRootBindings {
  readonly visual: CanvasVisualState;
  readonly committedOverrides: ReadonlyMap<string, readonly number[]> | null;
  readonly committedSpread: CommittedSpread;
  readonly retained: RetainedStageComposition | null;
  readonly patchSidecars: WeakMap<RetainedStagePatch, PatchSidecar>;
  readonly list: DrawList<string>;
  readonly fastVerify: boolean;
  readonly EMPTY_SPREAD: ReadonlyMap<string, number>;
  readonly IDENTITY_AFFINE: Affine;
  readonly declineTween: (reason: string, id: string | undefined) => string;
  readonly spanHits: (entries: readonly HitEntry[], id: string) => readonly HitEntry[] | undefined;
  readonly followerAnswersMoved: (points: readonly number[]) => boolean;
  readonly captureHeldInputs: () => HeldPatchInputs;
  tweenRootVisited: number;
}

/** `id`'s global affine composed by walking `nodes`' parent chain. Shared by `tryRetainedWire`'s own wire-span
 * loop and `rustSkipUndrawnWire`'s planner, so there is exactly one copy of this walk. */
export function global(nodes: ReadonlyMap<string, MirrorNode>, id: string): Affine {
  const chain: MirrorNode[] = [];
  for (let node = nodes.get(id); node; node = node.parentId ? nodes.get(node.parentId) : undefined) chain.push(node);
  let pose: Affine = [1, 0, 0, 1, 0, 0];
  for (let i = chain.length - 1; i >= 0; i--) if (chain[i].transform) pose = affineMul(pose, chain[i].transform as Affine);
  return pose;
}

/** The override roots whose sample moved since the committed bank, or null when the key sets differ. */
export function movedOverrideRoots(current: ReadonlyMap<string, readonly number[]>, committed: ReadonlyMap<string, readonly number[]>): string[] | null {
  if (current.size !== committed.size) return null;
  const moved: string[] = [];
  for (const [id, matrix] of current) {
    const banked = committed.get(id);
    if (!banked || banked.length !== matrix.length) return null;
    for (let i = 0; i < matrix.length; i++) if (!Object.is(matrix[i], banked[i])) { moved.push(id); break; }
  }
  return moved;
}

/** A node's streamed (game) global, composed root-first as the walk composes `gGame`. */
function streamedGameGlobal(nodes: ReadonlyMap<string, MirrorNode>, id: string): Affine {
  const chain: MirrorNode[] = [];
  for (let node = nodes.get(id); node; node = node.parentId ? nodes.get(node.parentId) : undefined) chain.push(node);
  let pose: Affine = [1, 0, 0, 1, 0, 0];
  for (let i = chain.length - 1; i >= 0; i--) if (chain[i].transform) pose = affineMul(pose, chain[i].transform as Affine);
  return pose;
}

/**
 * rustTweenRootPatch: re-pose the span of every override root whose sample moved (a hand holder's pick-up or release
 * tween) and append it to `patch`, or say why it must build.
 *
 * An override is the root's ABSOLUTE rendered global (`gRaw`); its descendants compose through it, and the build
 * re-bases every field claim in the span at the rendered pose. So the span's rendered globals move by
 * `Δ = O_new·O_old⁻¹` while its game globals stay, and each node is re-posed by `T(O + s'ᵢ)·Δ·T(−O − sᵢ)` with `s'ᵢ`
 * from the re-walk (`planWireSpread` with `rendered`). Hits keep `mGame`. Text needs no refusal: the Rust text
 * path rasters at the style's size, keyed without the transform (`createRustDrawListExecutor.textResourceKey`), so
 * a scaled record draws what a rebuild draws. Refused: a clip or polyline in the span (`Δ` scales), a view-scale
 * stamp or candidate in or above it, a nested override, a local animation or source sample in it, a card trail, an
 * overlap with this frame's offset translation, and everything `planWireSpread` refuses.
 */
export function planTweenRoots(base: DrawnSceneSnapshot, patch: RetainedStagePatch, roots: readonly string[],
  offsetPlan: OffsetTranslation | null, spans: Array<{ start: number; end: number }>, bindings: TweenRootBindings): string | null {
  const { visual, patchSidecars, list, fastVerify, EMPTY_SPREAD, IDENTITY_AFFINE,
    declineTween, spanHits, followerAnswersMoved, captureHeldInputs } = bindings;
  const build = base.build, nodes = base.scene.nodes, current = visual.transformOverrides, committed = bindings.committedOverrides!;
  if (bindings.committedSpread.factor !== visual.spreadFactor || (bindings.committedSpread.factor !== 1 && !bindings.committedSpread.dx))
    return declineTween("tween-root-factor", roots[0]);
  const sidecar = patchSidecars.get(patch) ?? {};
  const sceneEnv = spreadSceneIdentityEnv((node) => resolveSceneInfo(node, nodes));
  const ancestorCache = new Map<string, AncestorFrame | null>();
  let followersStale: boolean | undefined;
  const planned = new Map<string, readonly number[]>();
  const moves = new Map<string, number>();
  let patchedRoots = 0;
  for (const id of roots) {
    const span = build.order.entries.get(id), input = build.nodePaintInputs.get(id);
    // A root the committed build never walked drew nothing to move.
    if (!span || !input) continue;
    if (spans.some((other) => other.start < span.spanEnd && span.spanStart < other.end)) return declineTween("tween-root-nested", id);
    spans.push({ start: span.spanStart, end: span.spanEnd });
    for (let order = span.spanStart; order < span.spanEnd; order++) {
      const node = build.order.ids[order], wire = nodes.get(node);
      if (node !== id && current.has(node)) return declineTween("tween-root-nested", node);
      if (visual.localAnims.has(node) || build.localAnimFrames.has(node)) return declineTween("tween-root-anim", node);
      if (visual.sourceSampledIds.has(node)) return declineTween("tween-root-source", node);
      if (wire && (isCardTrailNode(wire) || isCardTrailRootNode(wire))) return declineTween("tween-root-trail", node);
      const range = build.ranges.get(node);
      if (range) for (let index = range.start; index < range.paintEnd; index++)
        if (list.kindNameAt(index) === "polyline") return declineTween("tween-root-polyline", node);
    }
    for (const root of build.localAnimFrames.keys()) {
      const other = build.order.entries.get(root);
      if (other && other.spanStart < span.spanEnd && span.spanStart < other.spanEnd) return declineTween("tween-root-anim", root);
    }
    // This frame's offsets over the span: one translation `d` for every node (an owner at or above the root
    // moved) folds into each drawn delta, `T(d)·Dᵢ`; an owner inside the span moving on its own does not.
    let shift: readonly [number, number] | null = null;
    if (offsetPlan) for (let order = span.spanStart; order < span.spanEnd; order++) {
      const node = build.order.ids[order], own = offsetPlan.deltas.get(node) ?? null;
      if (order === span.spanStart) { shift = own; continue; }
      if ((own === null) !== (shift === null) || (own && shift && (own[0] !== shift[0] || own[1] !== shift[1])))
        return declineTween("tween-root-offset-overlap", node);
    }
    const old = committed.get(id) as Affine, now = [...current.get(id)!] as Affine;
    const inverse = affineInverse(old);
    if (!inverse) return declineTween("tween-root-noninvertible", id);
    const delta = affineMul(now, inverse);
    {
      let blamed: string | undefined;
      const refusal = translatedSpanRefusal(id, delta, { build, nodes, spreadFactor: 1, fieldModes: bindings.committedSpread.claimers,
        shifted: bindings.committedSpread.shifted, clipsMovable: false, blame: (node) => { blamed = node; } });
      if (refusal) return declineTween(refusal.replace(/^wire-/, "tween-root-"), blamed ?? id);
    }
    const g = streamedGameGlobal(nodes, id);
    const plan = planWireSpread({ rootId: id, before: nodes, after: nodes, order: build.order, gOld: g, gNew: g, delta,
      rendered: { old, now }, gameDelta: IDENTITY_AFFINE, tag: "tween-root",
      drawnRoot: bindings.retained!.logicalNodeMatrix(id, input.global), spreadFactor: bindings.committedSpread.factor,
      dx: bindings.committedSpread.dx ?? EMPTY_SPREAD, ownerReads: bindings.committedSpread.ownerReads, followerPoints: bindings.committedSpread.followerPoints,
      hitsOf: (node) => spanHits(base.hitEntries, node),
      clipRanges: build.clipRanges, sceneEnv, ancestorCache });
    if ("reason" in plan) return declineTween(plan.reason, plan.id);
    if (plan.dx.size && (followersStale ??= followerAnswersMoved(bindings.committedSpread.followerPoints)))
      return declineTween("tween-root-follower-stale", id);
    const shifted = (m: Affine): Affine => shift ? [m[0], m[1], m[2], m[3], m[4] + shift[0], m[5] + shift[1]] : m;
    const nodeDeltas = plan.nodeDeltas && shift ? new Map([...plan.nodeDeltas].map(([node, m]) => [node, shifted(m)])) : plan.nodeDeltas;
    const uniform = shifted(plan.uniform);
    const part = bindings.retained!.patchWireTransform(id, IDENTITY_AFFINE, { nodeDeltas, uniformDrawn: uniform, hitSpreadDx: plan.dx });
    if (!part) return declineTween("tween-root-anim-span", id);
    // Captured globals in the span: `g` is the pre-offset rendered pose `T(s)·gRaw`, `drawn` the drawn one, and
    // `parentTy` the parent's drawn Y (the root's parent did not move).
    const deltaOf = (node: string) => nodeDeltas?.get(node) ?? uniform;
    for (const [captured, value] of base.capturedGlobals) {
      const entry = build.order.entries.get(captured);
      if (!entry || entry.order < span.spanStart || entry.order >= span.spanEnd) continue;
      const s = bindings.committedSpread.factor === 1 ? 0 : bindings.committedSpread.dx?.get(captured) ?? 0, s2 = plan.dx.get(captured) ?? s;
      const g2 = affineMul([1, 0, 0, 1, s2, 0], affineMul(delta, affineMul([1, 0, 0, 1, -s, 0], value.g)));
      const parent = nodes.get(captured)?.parentId;
      // The root's parent is outside the span: only this frame's offsets can move its drawn Y.
      let parentTy = value.parentTy + (parent == null ? 0 : offsetPlan?.deltas.get(parent)?.[1] ?? 0);
      if (captured !== id && parent != null) {
        const parentInput = build.nodePaintInputs.get(parent);
        if (!parentInput) return declineTween("tween-root-capture", captured);
        const m = bindings.retained!.logicalNodeMatrix(parent, parentInput.global), d = deltaOf(parent);
        parentTy = d[1] * m[4] + d[3] * m[5] + d[5];
      }
      (sidecar.captures ??= new Map()).set(captured, { ...value, g: g2, drawn: affineMul(deltaOf(captured), value.drawn), parentTy });
    }
    for (const [node, dx] of plan.dx) moves.set(node, dx);
    // The span's offset translation is in its deltas now: the offset plan must not move it again.
    if (shift) for (let order = span.spanStart; order < span.spanEnd; order++) offsetPlan!.deltas.delete(build.order.ids[order]);
    patch.primitives.push(...part.primitives);
    patch.hits.push(...part.hits);
    patch.nodeMatrices.push(...part.nodeMatrices);
    patch.movedRoots++;
    patchedRoots++;
    bindings.tweenRootVisited += plan.visited;
    planned.set(id, now);
  }
  // Every override, moved or not, by value: the bank the next frame's deltas are measured against.
  const bank = new Map<string, readonly number[]>();
  for (const [id, matrix] of current) bank.set(id, planned.get(id) ?? [...matrix]);
  if (moves.size) { const spread = (sidecar.spread ??= new Map()); for (const [node, dx] of moves) spread.set(node, dx); }
  sidecar.tween = { overrides: bank, roots: patchedRoots };
  if (fastVerify) sidecar.verify ??= captureHeldInputs();
  patchSidecars.set(patch, sidecar);
  return null;
}

/**
 * rustTweenRootPatch: whether every open landing node this patch moves has its captured pose recomputed, so the
 * landing probe can read the patched captures: a node in a tween span (re-posed above) or one this frame's offsets
 * moved (the offset plan recomputes every captured node it moves; landing nodes are captured). A node a moving
 * local animation carries is not.
 */
export function landingRidesSafely(base: DrawnSceneSnapshot, tweenSpans: ReadonlyArray<{ start: number; end: number }>,
  offsetPlan: OffsetTranslation | null, animMovedRoots: number,
  visual: Pick<CanvasVisualState, "collectLandingCaptureIds">): boolean {
  const build = base.build, landingIds = new Set<string>();
  visual.collectLandingCaptureIds(landingIds);
  for (const id of landingIds) {
    const entry = build.order.entries.get(id);
    if (!entry || tweenSpans.some((span) => entry.order >= span.start && entry.order < span.end)) continue;
    if (offsetPlan?.deltas.has(id) && !offsetPlan.captures.has(id)) return false;
    if (animMovedRoots > 0) for (const root of build.localAnimFrames.keys()) {
      const span = build.order.entries.get(root);
      if (span && entry.order >= span.spanStart && entry.order < span.spanEnd) return false;
    }
  }
  return true;
}

export type OffsetTranslation = { deltas: Map<string, [number, number]>; captures: Map<string, CapturedGlobal>; frame: OffsetPatchFrame;
  /** Outermost local-animation roots whose whole span moves by one translation, which the root's frame carries. */
  rootShifts: Map<string, readonly [number, number]>;
  /** Every node the patch moves, root spans included. */
  moved: ReadonlySet<string> };

/**
 * rustOffsetPatch, eager-scroll anchors: the wire spans this frame's offset translation folds into, by the shift
 * each one's nodes owe it. Takes those spans out of `plan` (its deltas and `moved`); their captures stay in
 * `plan.captures`, which the wire loop moves on by the wire delta.
 *
 * An anchored scroll container changes its offset by −Δ exactly when the wire moves it by +Δ (the renderer
 * re-derives the offset against the state it is about to draw: `rebaseLocalTargets`), so one span owes both. Posed
 * by both patches, the second pose would be composed from the committed one and drop the first, which is why the
 * wire loop refuses such a span (`wire-offset-overlap`); folded, `patchWireTransform` poses it once with the
 * offset change as its `drawnShift`. Admitted only for a span the offsets move uniformly (every node owes the same
 * shift, none of it through a local-animation root's frame), vertically (an eager scroll; a horizontal one would
 * have to be checked against the widened stage's field claims), under a wire delta that is a pure translation.
 * Anything else stays an overlap and the reconcile builds.
 */
export function foldWireOffsets(next: MirrorState, plan: OffsetTranslation, base: DrawnSceneSnapshot):
  ReadonlyMap<string, readonly [number, number]> | null {
  const order = base.paintOrder;
  let folds: Map<string, readonly [number, number]> | null = null;
  for (const id of next.changedIds) {
    const span = order.entries.get(id);
    if (!span || !plan.moved.has(id)) continue;
    let shift: readonly [number, number] | undefined;
    for (let at = span.spanStart; at < span.spanEnd; at++) {
      const own = plan.deltas.get(order.ids[at]);
      if (!own || (shift && (own[0] !== shift[0] || own[1] !== shift[1]))) { shift = undefined; break; }
      shift ??= own;
    }
    if (!shift || shift[0] !== 0) continue;
    const before = base.scene.nodes.get(id), after = next.nodes.get(id);
    // An unmoved node is not posed by the wire loop at all (a text-only change skips it), so it keeps its offset.
    if (!before?.transform || !after?.transform || before.parentId !== after.parentId ||
      before.transform.every((value, i) => value === after.transform![i])) continue;
    const inverse = affineInverse(global(base.scene.nodes, id));
    if (!inverse || !isPureTranslation(affineMul(global(next.nodes, id), inverse))) continue;
    (folds ??= new Map()).set(id, [shift[0], shift[1]]);
  }
  if (!folds) return null;
  const moved = new Set(plan.moved);
  for (const id of folds.keys()) {
    const span = order.entries.get(id)!;
    for (let at = span.spanStart; at < span.spanEnd; at++) { plan.deltas.delete(order.ids[at]); moved.delete(order.ids[at]); }
  }
  plan.moved = moved;
  return folds;
}

/**
 * rustOffsetPatch: the design-space translation every drawn node owes the cosmetic offsets that changed since the
 * committed build, or the reason a translation cannot express them.
 *
 * The walk adds an owner's offset to its drawn origin as `parentFinal.linear · offset · kIn`, and every
 * descendant inherits it as a plain translation (`buildDrawList.ts`, COSMETIC OFFSET). Offsets never touch a
 * linear part, so the parent's committed drawn linear IS the walk's `parentFinal` linear wherever no view-scale
 * stamp sits above the owner (then `kIn` is 1); a stamped or candidate ancestor is refused. What a translation
 * cannot carry is refused too: a clip rect (built from the drawn pose), a view-scale candidate in the moved set
 * (its stamp is measured where it is drawn), a local-animation root (posed against its own reference), an open
 * landing, and an offset owner the committed build did not capture.
 */
export function planOffsetTranslation(base: DrawnSceneSnapshot,
  interaction: Pick<CanvasInteractionRuntime, "cosmeticOffsets" | "cosmeticOffsetsFor" | "captureOffsetFrame">,
  visual: Pick<CanvasVisualState, "landingArms">, IDENTITY_LINEAR: readonly [1, 0, 0, 1],
  clipsMovable: () => boolean, noteDeclineType: (reason: string, node: MirrorNode | undefined) => void,
): OffsetTranslation | string {
  const committed = interaction.cosmeticOffsetsFor(base), current = interaction.cosmeticOffsets;
  const build = base.build, nodes = base.scene.nodes;
  // rustTweenRootPatch: an open landing is checked once the whole patch is planned (`landingRidesSafely`).
  if (visual.landingArms.length > 0)
    return "offset-landing";
  const deltas = new Map<string, [number, number]>();
  const owners = new Set<string>([...committed.keys(), ...current.keys()]);
  for (const id of owners) {
    const was = committed.get(id), now = current.get(id);
    const ddx = (now?.dx ?? 0) - (was?.dx ?? 0), ddy = (now?.dy ?? 0) - (was?.dy ?? 0);
    if (ddx === 0 && ddy === 0) continue;
    // A node the committed build never walked draws nothing an offset could move.
    if (!build.nodePaintInputs.has(id)) continue;
    const node = nodes.get(id), span = build.order.entries.get(id);
    if (!node || !span) return "offset-missing-span";
    if (now && !base.capturedGlobals.has(id)) return "offset-uncaptured";
    let linear: ArrayLike<number> = IDENTITY_LINEAR;
    if (node.parentId != null) {
      const parent = build.nodePaintInputs.get(node.parentId);
      if (!parent) return "offset-missing-parent";
      linear = parent.global;
    }
    for (let up: string | null | undefined = node.parentId; up != null; up = nodes.get(up)?.parentId)
      if (build.viewScaleCandidates.has(up) || build.viewScaleStamps.has(up)) return "offset-view-scale";
    const dx = linear[0] * ddx + linear[2] * ddy, dy = linear[1] * ddx + linear[3] * ddy;
    for (let order = span.spanStart; order < span.spanEnd; order++) {
      const moved = build.order.ids[order], prior = deltas.get(moved);
      if (prior) { prior[0] += dx; prior[1] += dy; } else deltas.set(moved, [dx, dy]);
    }
  }
  for (const id of deltas.keys()) {
    if (build.clipRanges.has(id) && !clipsMovable()) { noteDeclineType("offset-clip", nodes.get(id)); return "offset-clip"; }
    if (build.viewScaleCandidates.has(id) || build.viewScaleStamps.has(id)) { noteDeclineType("offset-view-scale", nodes.get(id)); return "offset-view-scale"; }
  }
  // A moved local-animation root: its frame's `outer` carries the inherited cosmetic offset, so a span that moves
  // as one translation re-poses as `T · outer · raw` (`retainedComposition.patch`). Only the outermost root of the
  // span is shifted: a nested root's delta is composed under its outer root's, which already carries `T`. The
  // span must move uniformly (no offset owner inside it), and hold no captured global (an animated node's
  // captured pose is the admission phase, which no patch re-poses) and no clipper.
  const moved = new Set(deltas.keys());
  const rootShifts = new Map<string, readonly [number, number]>();
  for (const root of build.localAnimFrames.keys()) {
    const shift = deltas.get(root);
    if (!shift) continue;
    const span = build.order.entries.get(root)!;
    let outermost = true;
    for (const other of build.localAnimFrames.keys()) {
      const enclosing = other === root ? undefined : build.order.entries.get(other);
      if (enclosing && enclosing.spanStart <= span.spanStart && span.spanEnd <= enclosing.spanEnd) { outermost = false; break; }
    }
    if (!outermost) continue;
    for (let order = span.spanStart; order < span.spanEnd; order++) {
      const id = build.order.ids[order], own = deltas.get(id);
      if (!own || own[0] !== shift[0] || own[1] !== shift[1]) { noteDeclineType("offset-anim", nodes.get(root)); return "offset-anim"; }
      if (base.capturedGlobals.has(id)) { noteDeclineType("offset-anim-captured", nodes.get(id)); return "offset-anim-captured"; }
      // The root's frame moves its commands and hits, not a clip rect or a hit clip scope.
      if (build.clipRanges.has(id)) { noteDeclineType("offset-anim-clip", nodes.get(id)); return "offset-anim-clip"; }
    }
    rootShifts.set(root, [shift[0], shift[1]]);
  }
  for (const [root] of rootShifts) {
    const span = build.order.entries.get(root)!;
    for (let order = span.spanStart; order < span.spanEnd; order++) deltas.delete(build.order.ids[order]);
  }
  // A root still in `deltas` sits inside an unshifted root's span (moved by an owner between them): refused.
  for (const id of deltas.keys())
    if (build.localAnimFrames.has(id)) { noteDeclineType("offset-anim", nodes.get(id)); return "offset-anim"; }
  const captures = new Map<string, CapturedGlobal>();
  for (const [id, captured] of base.capturedGlobals) {
    const own = deltas.get(id), parentId = nodes.get(id)?.parentId, ofParent = parentId == null ? undefined : deltas.get(parentId);
    if (!own && !ofParent) continue;
    const drawn = own ? [captured.drawn[0], captured.drawn[1], captured.drawn[2], captured.drawn[3],
      captured.drawn[4] + own[0], captured.drawn[5] + own[1]] as Affine : captured.drawn;
    captures.set(id, { ...captured, drawn, parentTy: captured.parentTy + (ofParent?.[1] ?? 0) });
  }
  return { deltas, captures, frame: interaction.captureOffsetFrame(), rootShifts, moved };
}
