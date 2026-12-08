/**
 * The shape of one completed, atomically published draw-list frame.
 *
 * A build has several products (commands, painter order, hit targets and global
 * matrices); publishing them separately made it too easy for patch/input code
 * to observe an old hit list with a new command stream, so a consumer swaps one
 * snapshot reference only after every product has been built and strict-canvas
 * admission has accepted it.
 */
import type { CapturedGlobal, DrawListBuild } from "@/mirror/canvas/buildDrawList";
import type { HitEntry } from "@/mirror/canvas/hitTest";
import type { PaintOrder } from "@/mirror/canvas/paintOrder";
import type { MirrorNode } from "@/mirror/sceneTree";

/**
 * The retained scene facts that produced a drawn frame.
 *
 * `MirrorState.nodes` is deliberately mutated in place by later wire deltas.
 * A frame consumer must therefore never read that live map beside an older
 * draw list after strict admission has declined a candidate. Node records are
 * replacement values, so a full build can take a shallow map copy without
 * duplicating every node payload. That retained map is advanced only by a
 * later admitted direct patch.
 */
export interface DrawnSceneState {
  readonly nodes: ReadonlyMap<string, MirrorNode>;
  readonly orderedIds: readonly string[];
}

export interface FrameDerivedData<TWireGraph = unknown> {
  readonly wireGraph: TWireGraph;
  readonly wireHitsByNode: ReadonlyMap<string, readonly HitEntry[]>;
  readonly wireOverlayOrders: ReadonlySet<number>;
}

export interface DrawnSceneSnapshot<TWireGraph = unknown> {
  /** The retained scene graph from the same atomically published frame as every product below. */
  readonly scene: DrawnSceneState;
  readonly build: DrawListBuild;
  readonly paintOrder: PaintOrder;
  readonly hitEntries: readonly HitEntry[];
  readonly capturedGlobals: ReadonlyMap<string, CapturedGlobal>;
  /** Monotonic identity for input and patch caches. */
  readonly buildEpoch: number;
  readonly stateRevision: number;
  readonly inputEpoch: number;
  readonly resourceEpoch: number;
  /** Texture readiness identity used by patch admission for this build. */
  readonly textureReadyEpoch: string;
  /** Data derived from this exact build, never from a later mutable walk. */
  readonly derived: FrameDerivedData<TWireGraph>;
}
