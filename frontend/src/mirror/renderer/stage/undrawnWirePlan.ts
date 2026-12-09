import { affineInverse, affineMul, type Affine } from "@/mirror/affine";
import { resolveSceneInfo, type HitEntry } from "@/mirror/canvas/hitTest";
import type { DrawnSceneSnapshot } from "@/mirror/renderer/canvas/drawnSceneSnapshot";
import type { CanvasInteractionRuntime } from "@/mirror/renderer/canvas/interactionRuntime";
import type { CanvasVisualState } from "@/mirror/renderer/canvas/visualState";
import { spreadSceneIdentityEnv } from "@/mirror/renderer/staticBackgroundPolicy";
import type { MirrorNode, MirrorState } from "@/mirror/sceneTree";
import { overrideAncestors, sameNodeExceptTransform, touchesOverrideLineage } from "./heldOverrides";
import type { RetainedStageComposition, RetainedStagePatch } from "./retainedComposition";
import { global, type CommittedSpread } from "./retainedTransformPlan";
import { translatedSpanRefusal } from "./translatedSpan";
import { planWireSpread, type AncestorFrame, type WireSpreadPlan } from "./wireSpreadPlan";

// rustSkipUndrawnWire: a wire delta whose every changed node draws nothing is applied and acknowledged without a
// patch, a frame or a present (`planUndrawnWireSkip`). `parts` are the pose replays into `retained` (node matrices
// only), `spread` the shifts the normal path would bank per re-posed span, `spanNodes` every node of those spans
// (filled under verify only).
export type UndrawnWirePlan = { revision: number; nodes: ReadonlyMap<string, MirrorNode>; parts: ReadonlyMap<string, RetainedStagePatch>;
  spread: ReadonlyMap<string, ReadonlyMap<string, number>>; spanNodes: readonly string[] };

export function createUndrawnWireSpan() {
  // `undrawnWireSpan`'s answers, valid for one committed build (`buildEpoch`): the facts it reads are build products.
  let undrawnSpanEpoch = -1;
  const undrawnSpanCache = new Map<string, boolean>();

  /**
   * rustSkipUndrawnWire: does `id`'s committed paint-order span draw nothing? Read straight off the committed build,
   * never re-derived: no node in the span pushed a command (`build.ranges`) or opened a clip (`build.clipRanges`),
   * none has a hit entry, and no captured global (a remote follower's position, an eager-scroll bank, a landing's
   * hand holder) resolves inside it. All four are products of the BUILD — a retained patch moves them but never adds
   * one — so the answer is memoized per build epoch, across every patch and skip in between.
   */
  function undrawnWireSpan(id: string, drawn: DrawnSceneSnapshot): boolean {
    if (undrawnSpanEpoch !== drawn.buildEpoch) { undrawnSpanEpoch = drawn.buildEpoch; undrawnSpanCache.clear(); }
    const cached = undrawnSpanCache.get(id);
    if (cached !== undefined) return cached;
    const order = drawn.paintOrder;
    const entry = order.entries.get(id);
    let result = entry !== undefined;
    if (entry) {
      const { spanStart, spanEnd } = entry;
      for (let i = spanStart; i < spanEnd && result; i++)
        if (drawn.build.ranges.has(order.ids[i]) || drawn.build.clipRanges.has(order.ids[i])) result = false;
      if (result) {
        // `hitEntries` is pushed in the same ascending paint-order walk as every command, so it is sorted by
        // `.order`: a binary search finds whether any entry falls in the span without scanning the whole list.
        const hits = drawn.hitEntries;
        let lo = 0, hi = hits.length;
        while (lo < hi) { const mid = (lo + hi) >>> 1; if (hits[mid].order < spanStart) lo = mid + 1; else hi = mid; }
        if (lo < hits.length && hits[lo].order < spanEnd) result = false;
      }
      if (result) for (const capturedId of drawn.capturedGlobals.keys()) {
        const capturedOrder = order.entries.get(capturedId)?.order;
        if (capturedOrder !== undefined && capturedOrder >= spanStart && capturedOrder < spanEnd) { result = false; break; }
      }
    }
    undrawnSpanCache.set(id, result);
    return result;
  }

  return undrawnWireSpan;
}

interface UndrawnWireBindings {
  readonly visual: Pick<CanvasVisualState, "landingArms" | "hasOpenLanding" | "spreadFactor" | "transformOverrides">;
  readonly interaction: Pick<CanvasInteractionRuntime, "offsetPending" | "cosmeticOffsetsMatch">;
  readonly committedSpread: CommittedSpread;
  readonly fastVerify: boolean;
  readonly EMPTY_SPREAD: ReadonlyMap<string, number>;
  readonly clipsMovable: () => boolean;
  readonly undrawnWireSpan: ReturnType<typeof createUndrawnWireSpan>;
  readonly spanHits: (entries: readonly HitEntry[], id: string) => readonly HitEntry[] | undefined;
  readonly followerAnswersMoved: (points: readonly number[]) => boolean;
}

/**
 * rustSkipUndrawnWire: a plan that applies this wire delta to the committed state without a patch, a frame or a
 * present, or null (the normal path runs). Called once the delta's inputs have landed (held lift, hand raise) and
 * BEFORE any visual is sampled: a skip samples nothing, so every tween step, settle, idle-loop phase and landing
 * stays exactly where the last drawn frame left it, for the scheduler's own next tick to draw at its own time.
 *
 * Every changed node must qualify, or nothing is skipped (a delta that mixes drawn and undrawn nodes takes the
 * normal path unchanged). Per node, the same refusals the normal per-id wire loop applies, so a node skips only
 * where the normal path would have retained-patched it — never where it would have built:
 * - structure: same parent, a transform before AND after (null↔set is the normal path's `wire-structure`), every
 *   other field equal (a `visible` flip, a resource or key change counts as a change);
 * - no held-override lineage, no overlap with another changed id's span, an invertible committed pose;
 * - a committed span that draws nothing (`undrawnWireSpan`);
 * - `translatedSpanRefusal`, and on a spread-aware stage `planWireSpread` itself, whose refusals include an owner
 *   a floater was resolved against that is the node, an ancestor or a descendant of it (`related`) while any
 *   shift in the span changes, and a follower hit under the span;
 * - a pose replay into `retained` that adds no primitive, hit or clip.
 * Outside the node: no landing, and the cosmetic offsets still the committed ones (no lift or raise to draw).
 */
export function planUndrawnWireSkip(next: MirrorState, drawn: DrawnSceneSnapshot, composition: RetainedStageComposition,
  bindings: UndrawnWireBindings, decline: (reason: string) => null): UndrawnWirePlan | null {
  const { visual, interaction, fastVerify, EMPTY_SPREAD, clipsMovable, undrawnWireSpan, spanHits,
    followerAnswersMoved } = bindings;
  if (visual.landingArms.length > 0 || visual.hasOpenLanding()) return decline("landing");
  if (interaction.offsetPending || !interaction.cosmeticOffsetsMatch(drawn)) return decline("offset-pending");
  if ((bindings.committedSpread.factor !== visual.spreadFactor || (bindings.committedSpread.factor !== 1 && !bindings.committedSpread.dx)))
    return decline("wire-spread-factor");
  const heldLineage = visual.transformOverrides.size
    ? overrideAncestors(visual.transformOverrides, next.nodes) : null;
  // Every id passes the cheap checks before any id is planned, so a later rejection wastes no spread re-walk or
  // pose replay on the ids before it.
  const candidates: Array<{ id: string; after: MirrorNode; spanStart: number; spanEnd: number; gOld: Affine; gNew: Affine; delta: Affine }> = [];
  for (const id of next.changedIds) {
    const before = drawn.scene.nodes.get(id), after = next.nodes.get(id);
    if (!before || !after || before.parentId !== after.parentId || !before.transform || !after.transform) return decline("structure");
    // Every field but the transform, across BOTH nodes' keys: a field only `after` carries is a change too.
    if (!sameNodeExceptTransform(before, after))
      return decline("nontransform-change");
    if (heldLineage && touchesOverrideLineage(id, visual.transformOverrides, heldLineage, next.nodes)) return decline("under-override");
    const span = drawn.paintOrder.entries.get(id);
    if (!span) return decline("unspanned");
    if (candidates.some((other) => other.spanStart < span.spanEnd && span.spanStart < other.spanEnd)) return decline("overlapping-span");
    if (!undrawnWireSpan(id, drawn)) return decline("drawn");
    const gOld = global(drawn.scene.nodes, id), gNew = global(next.nodes, id);
    const inverse = affineInverse(gOld);
    if (!inverse) return decline("noninvertible");
    const delta = affineMul(gNew, inverse);
    if (translatedSpanRefusal(id, delta, { build: drawn.build, nodes: drawn.scene.nodes,
      spreadFactor: 1, fieldModes: bindings.committedSpread.claimers, shifted: bindings.committedSpread.shifted,
      clipsMovable: clipsMovable() })) return decline("translated-span");
    candidates.push({ id, after, spanStart: span.spanStart, spanEnd: span.spanEnd, gOld, gNew, delta });
  }
  const nodes = new Map<string, MirrorNode>(), parts = new Map<string, RetainedStagePatch>();
  const spread = new Map<string, ReadonlyMap<string, number>>();
  const spanNodes: string[] = [];
  let spreadScene: ReturnType<typeof spreadSceneIdentityEnv> | undefined;
  let ancestorCache: Map<string, AncestorFrame | null> | undefined;
  let followersStale: boolean | undefined;
  for (const { id, after, spanStart, spanEnd, gOld, gNew, delta } of candidates) {
    let spreadPlan: WireSpreadPlan | null = null;
    {
      const input = drawn.build.nodePaintInputs.get(id);
      const committedHits = drawn.hitEntries;
      const planned = planWireSpread({ rootId: id, before: drawn.scene.nodes, after: next.nodes, order: drawn.paintOrder,
        gOld, gNew, delta, drawnRoot: input ? composition.logicalNodeMatrix(id, input.global) : null,
        spreadFactor: bindings.committedSpread.factor, dx: bindings.committedSpread.dx ?? EMPTY_SPREAD, ownerReads: bindings.committedSpread.ownerReads,
        followerPoints: bindings.committedSpread.followerPoints, hitsOf: (node) => spanHits(committedHits, node),
        clipRanges: drawn.build.clipRanges, sceneEnv: (spreadScene ??= spreadSceneIdentityEnv((node) => resolveSceneInfo(node, next.nodes))),
        ancestorCache: (ancestorCache ??= new Map()) });
      if ("reason" in planned) return decline(planned.reason);
      if (planned.reposed && (followersStale ??= followerAnswersMoved(bindings.committedSpread.followerPoints)))
        return decline("wire-spread-follower-stale");
      spreadPlan = planned;
      // The shifts the normal path banks for a re-posed span (`sidecar.spread`), so the committed bank matches.
      if (planned.reposed) spread.set(id, planned.dx);
    }
    const part = composition.patchWireTransform(id, delta, spreadPlan ? { clips: false, nodeDeltas: spreadPlan.nodeDeltas,
      uniformDrawn: spreadPlan.uniform, hitSpreadDx: spreadPlan.dx } : { clips: false });
    if (!part) return decline("wire-transform-unsupported");
    if (part.primitives.length > 0 || part.hits.length > 0 || (part.clips?.length ?? 0) > 0) return decline("drawn-part");
    nodes.set(id, after);
    parts.set(id, part);
    // Verify's spread-bank comparison only.
    if (fastVerify) for (let order = spanStart; order < spanEnd; order++) spanNodes.push(drawn.paintOrder.ids[order]);
  }
  return { revision: next.revision, nodes, parts, spread, spanNodes };
}
