import { createClipRectView, createDrawList, createNinePatchView, createPolylineView, createQuadView,
  createTexturedMeshView, type DrawList } from "@godot-scene-web/canvas";
import { buildDrawList, type AlphaOverride, type BuildDrawListOptions, type CapturedGlobal, type CosmeticOffset,
  type DrawListBuild, type LocalAnim } from "@/mirror/canvas/buildDrawList";
import type { ClipScope } from "@/mirror/canvas/hitTest";
import { createPaintScratch, type NodePaintInput, type OverlayRecord } from "@/mirror/canvas/paintSpec";
import type { MirrorNode, MirrorState } from "@/mirror/sceneTree";
import type { CanvasHandRaiseChrome } from "@/mirror/renderer/contracts";
import type { DrawnSceneSnapshot } from "@/mirror/renderer/canvas/drawnSceneSnapshot";
import type { CanvasInteractionRuntime } from "@/mirror/renderer/canvas/interactionRuntime";
import type { CanvasVisualState } from "@/mirror/renderer/canvas/visualState";
import { isStaticBackgroundSuppressibleRoot, staticBgTargetPathOf } from "@/mirror/renderer/staticBackgroundPolicy";
import { copyTransformOverrides } from "./heldOverrides";
import type { RetainedStageComposition } from "./retainedComposition";
import type { StageTextRecord } from "./stageTypes";

/** The two executor reads verification needs, declared here so this module does not import its renderer back. */
type VerificationExecutor = {
  textureSize(texture: string): { width: number; height: number } | null;
  verifyTextCommands?(records: readonly StageTextRecord[]): string[];
};

export type HeldPatchInputs = { overrides: Map<string, readonly number[]>; alphas: Map<string, AlphaOverride>;
  anims: Map<string, LocalAnim>; substitutes: Map<string, MirrorNode>; offsets: Map<string, CosmeticOffset> };

// rustFastVerify: every verify run that found a mismatch, with all of its notes and the builds and patches that
// led up to it (a short ring, recorded under verify only). Both bounded so a long session cannot grow them.
type HeldVerifyEntry = { run: number; revision: number; clock: number | null; notes: string[]; recent: string[] };
export type VerifyStats = { runs: number; mismatches: number; maxError: number; firstMismatch: string | null; log: HeldVerifyEntry[];
  recent: string[]; kinds: Record<string, number> };
export const verifyStats = (): VerifyStats => ({ runs: 0, mismatches: 0, maxError: 0, firstMismatch: null, log: [], recent: [], kinds: {} });

// rustFastVerify: the visual inputs a held-override patch was planned from, by value, so the shadow build of its
// picture sees the same sample even when the patch publishes asynchronously.
export function captureHeldInputs(
  visual: Pick<CanvasVisualState, "localAnims" | "alphaOverrides" | "transformOverrides" | "frameSubstitutes">,
  interaction: Pick<CanvasInteractionRuntime, "cosmeticOffsets">,
): HeldPatchInputs {
  const anims = new Map<string, LocalAnim>();
  for (const [id, anim] of visual.localAnims) anims.set(id, { pre: anim.pre?.slice() ?? null, post: anim.post?.slice() ?? null });
  const alphas = new Map<string, AlphaOverride>();
  for (const [id, alpha] of visual.alphaOverrides) alphas.set(id, { mod: alpha.mod, self: alpha.self });
  const offsets = new Map<string, CosmeticOffset>();
  for (const [id, offset] of interaction.cosmeticOffsets) offsets.set(id, { ...offset });
  return { overrides: copyTransformOverrides(visual.transformOverrides), alphas, anims,
    substitutes: new Map(visual.frameSubstitutes), offsets };
}

interface HeldVerificationBindings {
  readonly state: MirrorState | null;
  readonly snapshot: DrawnSceneSnapshot | null;
  readonly retained: RetainedStageComposition | null;
  readonly staticBackground: object | null;
  readonly handRaiseChrome: CanvasHandRaiseChrome | null;
  readonly handRaiseChromePainter: NonNullable<BuildDrawListOptions["handRaiseChrome"]>;
  readonly executor: VerificationExecutor | null;
  readonly visual: CanvasVisualState;
  readonly list: DrawList<string>;
  readonly texts: StageTextRecord[];
  readonly textOwners: Map<string, string>;
  readonly textKeysByOwner: Map<string, string[]>;
  readonly textBuildInputs: Map<string, { record: OverlayRecord; insertionIndex: number }>;
  readonly semanticFailures: Map<string, string>;
  readonly spreadDxByNode: Map<string, number>;
  readonly spreadFieldModeByNode: Map<string, number>;
  readonly semanticText: NonNullable<BuildDrawListOptions["semanticText"]>;
  readonly semanticOverlay: (input: NodePaintInput, record: OverlayRecord, index: number, target: DrawList<string>) => void;
  readonly forceEffectStillOverlay: BuildDrawListOptions["forceEffectStillOverlay"];
  readonly retainedDiagnosticFields: ReadonlyMap<string, { alpha?: number }>;
  readonly committedSpread: { readonly dx: ReadonlyMap<string, number> | null };
  readonly liveSpreadCommitted: boolean;
  readonly drawnClock: number | null;
  readonly emptySpread: ReadonlyMap<string, number>;
  nativeLayouts: number;
}

/**
 * rustFastVerify: rebuild the picture a committed held-override patch claims to show, without submitting it, and
 * compare matrices: every owned command (and clip rect), every text record and every hit entry's mFinal/mGame.
 * The shadow writes its own draw list; it borrows the live text and spread scratch the build callbacks fill, and
 * puts both back before returning. Tolerance is relative 1e-5: the list stores float32 while patches compose
 * in float64, so the two spellings of one pose differ in the last bits.
 */
const poseText = (m: ArrayLike<number> | undefined) => m ? `[${Array.from(m, (v) => +v.toFixed(3)).join(",")}]` : "none";
/**
 * `compareCaptures` is the offset family's verify (captured globals move too). `moved` is the set the patch
 * translated (empty for a held-override patch); given, a mismatching command's note carries both poses and what
 * drove the owner.
 */
export function verifyHeldOverridePatch(bindings: HeldVerificationBindings, inputs: HeldPatchInputs, stats: VerifyStats, compareCaptures = false,
  moved?: ReadonlySet<string>, spreadMoves?: ReadonlyMap<string, number>, textContent?: ReadonlySet<string>): void {
  const current = bindings.state, drawn = bindings.snapshot, composition = bindings.retained;
  if (!current || !drawn || !composition) return;
  const { visual, list, texts, textOwners, textKeysByOwner, textBuildInputs, semanticFailures, spreadDxByNode,
    spreadFieldModeByNode, semanticText, semanticOverlay, forceEffectStillOverlay, retainedDiagnosticFields } = bindings;
  stats.runs++;
  const shadowCaptures = new Map<string, CapturedGlobal>();
  const shadow = createDrawList<string>();
  const skipRoots = new Set<string>();
  if (bindings.staticBackground) for (const node of current.nodes.values())
    if (staticBgTargetPathOf(node, current.nodes) !== null && isStaticBackgroundSuppressibleRoot(node, current.nodes)) skipRoots.add(node.id);
  const refill = <K, V>(map: Map<K, V>, entries: ReadonlyArray<[K, V]>) => { map.clear(); for (const [k, v] of entries) map.set(k, v); };
  const liveTexts = texts.slice(), liveOwners = [...textOwners], liveKeys = [...textKeysByOwner], liveFailures = [...semanticFailures];
  const liveTextInputs = [...textBuildInputs];
  const liveDx = [...spreadDxByNode], liveModes = [...spreadFieldModeByNode], liveLayouts = bindings.nativeLayouts;
  texts.length = 0; textOwners.clear(); textKeysByOwner.clear(); textBuildInputs.clear(); semanticFailures.clear(); spreadDxByNode.clear(); spreadFieldModeByNode.clear();
  let reference: DrawListBuild | null = null, referenceTexts: StageTextRecord[] = [], refused: string | null = null;
  let shadowSpread: Map<string, number> | null = null;
  try {
    reference = buildDrawList(current, shadow, { scratch: createPaintScratch(), skipRoots,
      handRaiseChrome: bindings.handRaiseChrome ? bindings.handRaiseChromePainter : null,
      textureSize: (url) => bindings.executor?.textureSize(url) ?? null, spreadFactor: visual.spreadFactor,
      spreadRegistry: visual.spreadRegistry, spreadDxOut: spreadDxByNode, spreadFieldModeOut: spreadFieldModeByNode,
      transformOverrides: inputs.overrides.size ? inputs.overrides : null, alphaOverrides: inputs.alphas.size ? inputs.alphas : null,
      localAnims: inputs.anims.size ? inputs.anims : null, frameSubstitutes: inputs.substitutes.size ? inputs.substitutes : null,
      viewScaleEnv: visual.viewScaleEnv, tipScaleEnv: visual.tipScaleEnv, pinnedLocals: visual.pinnedLocals,
      cosmeticOffsets: inputs.offsets, semanticText,
      captureGlobals: compareCaptures ? { ids: new Set(drawn.capturedGlobals.keys()), out: shadowCaptures } : null,
      semanticOverlay: (input, record, index) => semanticOverlay(input, record, index, shadow),
      forceEffectStillOverlay, assert: false });
    if (semanticFailures.size !== liveFailures.length ||
        [...semanticFailures].some(([id, reason]) => liveFailures.find(([liveId]) => liveId === id)?.[1] !== reason))
      refused = "semantic omissions changed during shadow build";
  } catch (error) {
    refused = error instanceof Error ? error.message : String(error);
  } finally {
    // rustWireSpreadPatch: the shifts the shadow walk banked, against the committed (patched) bank below.
    if (spreadMoves) shadowSpread = new Map(spreadDxByNode);
    referenceTexts = texts.slice();
    texts.length = 0; for (const text of liveTexts) texts.push(text);
    refill(textOwners, liveOwners); refill(textKeysByOwner, liveKeys); refill(semanticFailures, liveFailures);
    refill(textBuildInputs, liveTextInputs);
    refill(spreadDxByNode, liveDx); refill(spreadFieldModeByNode, liveModes); bindings.nativeLayouts = liveLayouts;
  }
  let mismatches = 0;
  const notes: string[] = [];
  const note = (detail: string) => {
    mismatches++; stats.firstMismatch ??= detail; if (notes.length < 32) notes.push(detail);
    const kind = verifyNoteKind(detail);
    stats.kinds[kind] = (stats.kinds[kind] ?? 0) + 1;
  };
  // What a mismatching owner looked like on each side: its opacity and hidden state as drawn and as rebuilt.
  const ownerState = (id: string | undefined) => {
    if (!id) return "owner=?";
    const was = drawn.build.nodePaintInputs.get(id), now = reference?.nodePaintInputs.get(id), node = current.nodes.get(id);
    return `owner=${id} ${node?.nodeType ?? "?"} visible=${node?.visible ?? "?"} opacity ${was?.ownOpacity ?? "-"}` +
      `${was?.hidden ? "(hidden)" : ""}->${now?.ownOpacity ?? "-"}${now?.hidden ? "(hidden)" : ""}`;
  };
  const matches = (expected: ArrayLike<number>, actual: ArrayLike<number> | undefined, count = 6): boolean => {
    if (!actual) return false;
    let within = true;
    for (let i = 0; i < count; i++) {
      const error = Math.abs(expected[i] - actual[i]);
      if (!(error <= 1e-5 * Math.max(1, Math.abs(expected[i]), Math.abs(actual[i])))) within = false;
      if (!(error <= stats.maxError)) stats.maxError = Number.isNaN(error) ? Infinity : error;
    }
    return within;
  };
  if (refused !== null || !reference) note(`shadow build: ${refused}`);
  else {
    const quad = createQuadView(), nine = createNinePatchView(), mesh = createTexturedMeshView();
    const clip = createClipRectView(), liveClip = createClipRectView(), line = createPolylineView(), liveLine = createPolylineView();
    const liveQuad = createQuadView();
    for (const owner of drawn.build.ranges.keys())
      if (!reference.ranges.has(owner)) note(`commands drawn, not rebuilt: ${ownerState(owner)}`);
    for (const [owner, range] of reference.ranges) {
      const committedRange = drawn.build.ranges.get(owner), count = range.paintEnd - range.start;
      if (!committedRange) { note(`commands rebuilt, not drawn: ${ownerState(owner)}`); continue; }
      if (committedRange.paintEnd - committedRange.start !== count) { note(`${owner}: command count ${committedRange.paintEnd - committedRange.start} drawn, ${count} rebuilt`); continue; }
      for (let ordinal = 0; ordinal < count; ordinal++) {
        const index = range.start + ordinal, liveIndex = committedRange.start + ordinal;
        const kind = shadow.kindNameAt(index), key = `${owner}:${kind}:${ordinal}`;
        if (kind !== list.kindNameAt(liveIndex)) note(`${key}: kind`);
        else if (kind === "quad" || kind === "ninePatch" || kind === "texturedMesh") {
          let m: ArrayLike<number> = kind === "quad" ? shadow.readQuad(index, quad).m
            : kind === "ninePatch" ? shadow.readNinePatch(index, nine).m : shadow.readTexturedMesh(index, mesh).m;
          let drawnMatrix: ArrayLike<number> | undefined = composition.logicalMatrix(key);
          if (kind === "quad" && drawnMatrix) {
            // A source patch re-expresses a new atlas frame in the admitted quad's box (a scaled matrix), where a
            // rebuild draws the frame at its own size. Compare what is placed: the matrix times its box.
            const live = list.readQuad(liveIndex, liveQuad);
            const placed = (pose: ArrayLike<number>, w: number, h: number) =>
              [pose[0] * w, pose[1] * w, pose[2] * h, pose[3] * h, pose[4], pose[5]];
            drawnMatrix = placed(drawnMatrix, live.w, live.h);
            m = placed(m, quad.w, quad.h);
          }
          if (!matches(m, drawnMatrix)) note(moved ? `${key} drawn=${poseText(drawnMatrix)} rebuilt=${poseText(m)}` +
            `${moved.has(owner) ? " moved" : ""}${visual.sourceSampledIds.has(owner) ? " source" : ""}` +
            `${visual.localAnims.has(owner) || drawn.build.localAnimFrames.has(owner) ? " anim" : ""}` : key);
        } else if (kind === "polyline") {
          // A polyline is baked in design space; its retained matrix is the delta applied since admission.
          const delta = composition.logicalMatrix(key);
          const rebuilt = shadow.readPolyline(index, line), committed = list.readPolyline(liveIndex, liveLine);
          let within = !!delta && rebuilt.pointCount === committed.pointCount;
          for (let p = 0; within && p < rebuilt.pointCount; p++) {
            const x = committed.points[p * 2], y = committed.points[p * 2 + 1];
            within = matches([rebuilt.points[p * 2], rebuilt.points[p * 2 + 1]],
              [delta![0] * x + delta![2] * y + delta![4], delta![1] * x + delta![3] * y + delta![5]], 2);
          }
          if (!within) note(key);
        } else if (kind === "clipPush") {
          // A clip rect moves only by a committed translation (`rustOffsetPatch`).
          const rebuilt = shadow.readClipRect(index, clip), committed = list.readClipRect(liveIndex, liveClip);
          const [dx, dy] = composition.clipOffset(liveIndex);
          if (!matches([rebuilt.x, rebuilt.y, rebuilt.w, rebuilt.h], [committed.x + dx, committed.y + dy, committed.w, committed.h], 4)) note(key);
        }
      }
    }
    const drawnTexts = new Set(texts.map((record) => record.key)), rebuiltTexts = new Set(referenceTexts.map((record) => record.key));
    for (const record of texts) if (!rebuiltTexts.has(record.key))
      note(`text drawn, not rebuilt: ${record.key} alpha ${record.alpha ?? 1}->${retainedDiagnosticFields.get(`text:${record.key}`)?.alpha ?? "unpatched"} ${ownerState(textOwners.get(record.key))}`);
    for (const record of referenceTexts) {
      if (!drawnTexts.has(record.key)) note(`text rebuilt, not drawn: ${record.key} alpha ${record.alpha ?? 1} ${ownerState(record.labelId)}`);
      else if (!matches(record.transform, composition.logicalMatrix(`text:${record.key}`))) note(`text:${record.key}`);
      else if (textContent?.has(record.labelId ?? "")) {
        // rustTextPatch: a re-prepared label must be the record a rebuild prepares, not just placed like one.
        const drawnRecord = texts.find((entry) => entry.key === record.key);
        // Every field the executor's resource key or command reads: rich runs, both revision keys, style, tint.
        const content = (entry: StageTextRecord | undefined) => {
          const extra = entry as (StageTextRecord & Record<string, unknown>) | undefined;
          return entry && JSON.stringify([entry.text, entry.style, entry.alpha, entry.tint, entry.blend,
            entry.resourceRevision, extra?.contentKey, extra?.runs, extra?.localTransform, entry.insertionIndex,
            extra?.labelId, extra?.msdf, extra?.inlineImage]);
        };
        if (!drawnRecord || content(drawnRecord) !== content(record) || !matches(record.transform, drawnRecord.transform))
          note(`text-content:${record.key} drawn=${JSON.stringify(drawnRecord?.text)} rebuilt=${JSON.stringify(record.text)}`);
      }
    }
    // rustTextPatch: the committed Rust command (and its resource) of each re-prepared label must be the one the
    // executor emits for the rebuilt record, so a stale rich run or font revision cannot hide behind a matching
    // record transform.
    if (textContent?.size && typeof bindings.executor?.verifyTextCommands === "function")
      for (const detail of bindings.executor.verifyTextCommands(referenceTexts.filter((record) => textContent.has(record.labelId ?? ""))))
        note(`text-command:${detail}`);
    // Every clip rect, wherever its push sits: the drawn one (as admitted plus any committed translation) must be
    // the rebuilt one.
    for (const [owner, range] of reference.clipRanges) {
      const committedRange = drawn.build.clipRanges.get(owner);
      if (!committedRange) { note(`clip rebuilt, not drawn: ${owner}`); continue; }
      const rebuilt = shadow.readClipRect(range.push, clip), committed = list.readClipRect(committedRange.push, liveClip);
      const [dx, dy] = composition.clipOffset(committedRange.push);
      if (!matches([rebuilt.x, rebuilt.y, rebuilt.w, rebuilt.h], [committed.x + dx, committed.y + dy, committed.w, committed.h], 4))
        note(`clip:${owner}`);
    }
    for (const owner of drawn.build.clipRanges.keys()) if (!reference.clipRanges.has(owner)) note(`clip drawn, not rebuilt: ${owner}`);
    const sameChain = (a: readonly ClipScope[], b: readonly ClipScope[]) => a.length === b.length && a.every((scope, i) =>
      scope.id === b[i].id && matches([scope.spec.x, scope.spec.y, scope.spec.w, scope.spec.h],
        [b[i].spec.x, b[i].spec.y, b[i].spec.w, b[i].spec.h], 4));
    if (reference.hitEntries.length !== drawn.hitEntries.length)
      note(`hit entries: ${drawn.hitEntries.length} drawn, ${reference.hitEntries.length} rebuilt`);
    else for (let i = 0; i < drawn.hitEntries.length; i++) {
      const rebuilt = reference.hitEntries[i], committed = drawn.hitEntries[i];
      if (rebuilt.nodeId !== committed.nodeId || !matches(rebuilt.mFinal, committed.mFinal) ||
        !matches(rebuilt.mGame, committed.mGame)) note(`hit:${committed.nodeId}${rebuilt.nodeId !== committed.nodeId ? ` vs ${rebuilt.nodeId}` : ""}`);
      else if (!sameChain(rebuilt.clipScopeChain, committed.clipScopeChain)) note(`hit-clip:${committed.nodeId}`);
      else if (spreadMoves && (!matches([rebuilt.spreadDx, rebuilt.renderedWidth], [committed.spreadDx, committed.renderedWidth], 2)))
        note(`spread-hit:${committed.nodeId} drawn=${committed.spreadDx} rebuilt=${rebuilt.spreadDx}`);
    }
  }
  // rustOffsetPatch moves captured globals at publication; the rebuilt captures are their ground truth.
  if (compareCaptures && reference) for (const [id, committed] of drawn.capturedGlobals) {
    const rebuilt = shadowCaptures.get(id);
    if (!rebuilt) note(`captured drawn, not rebuilt: ${id}`);
    else if (!matches(rebuilt.drawn, committed.drawn) || !matches(rebuilt.g, committed.g) ||
      !matches([rebuilt.parentTy], [committed.parentTy], 1)) note(`captured:${id}`);
  }
  // rustWireSpreadPatch: every shift the shadow walk banked is the committed bank's, the patched ones included,
  // and the live map the input side reads between builds holds the same.
  if (shadowSpread && reference) {
    const bank = bindings.committedSpread.dx ?? bindings.emptySpread;
    if (shadowSpread.size !== bank.size) note(`spread-bank: ${bank.size} committed, ${shadowSpread.size} rebuilt`);
    if (bindings.liveSpreadCommitted && shadowSpread.size !== spreadDxByNode.size)
      note(`spread-live: ${spreadDxByNode.size} live, ${shadowSpread.size} rebuilt`);
    for (const [id, dx] of shadowSpread) {
      const committed = bank.get(id), live = spreadDxByNode.get(id);
      if (committed === undefined || !matches([dx], [committed], 1))
        note(`spread:${id} drawn=${committed ?? "none"} rebuilt=${dx}${spreadMoves?.has(id) ? " moved" : ""}`);
      else if (bindings.liveSpreadCommitted && (live === undefined || !matches([dx], [live], 1)))
        note(`spread-live:${id} live=${live ?? "none"} rebuilt=${dx}`);
    }
  }
  stats.mismatches += mismatches;
  if (notes.length && stats.log.length < 16)
    stats.log.push({ run: stats.runs, revision: current.revision, clock: bindings.drawnClock, notes, recent: stats.recent.slice() });
}

/** What a verify note disagreed about: its leading tag, or the command kind in an `owner:kind:ordinal` key. */
function verifyNoteKind(detail: string): string {
  const tagged = /^(hit-clip|spread-hit|spread-bank|spread-live|spread|hit|text|captured|clip|shadow build|commands)\b/.exec(detail);
  if (tagged) return tagged[1];
  const keyed = /:(quad|ninePatch|texturedMesh|polyline|clipPush|kind):/.exec(detail + ":");
  return keyed ? keyed[1] : /command count/.test(detail) ? "command-count" : "other";
}
