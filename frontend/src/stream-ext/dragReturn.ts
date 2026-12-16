import type { InputVec2 } from "@scenewire/input";
import type { ExtensionFrame, ItemQuery } from "@scenewire/render-stream-client";
import type { SplitExtension } from "@scenewire/render-stream-client/worker-entry";

import type { BrowserInputResultEnvelope } from "@/protocol/browserEnvelope";
import {
  RS_GROUP_HAND_CONTAINER, RS_GROUP_HAND_HOLDER, RS_GROUP_HAND_ROOT, RS_GROUP_TARGETING_ARROW
} from "@/stream-ext/groups";

export const DRAG_RETURN_ID = "couchcoop.dragReturn";
export const HOST_SETTLE_FRAMES = 1;
const MAX_PENDING_PICTURES = 64;
const GROUPS = [RS_GROUP_HAND_HOLDER, RS_GROUP_HAND_CONTAINER, RS_GROUP_HAND_ROOT, RS_GROUP_TARGETING_ARROW] as const;

export type HolderPosition = "hand" | "root" | "gone" | "other";

export interface DragReturnPicture {
  readonly seq: number;
  readonly holder: HolderPosition;
  readonly arrow: boolean;
}

type Observe = (picture: DragReturnPicture | null) => void;

export interface DragReturnSource {
  holderFor(item: number): number | null;
  watch(holder: number, observe: Observe): () => void;
}

export function handHolderUnderHit(item: number, query: ItemQuery, holders: ReadonlySet<number>): number | null {
  let current: number | null = item;
  for (let depth = 0; current !== null && depth < 16; depth++) {
    if (holders.has(current)) return current;
    current = query.parent(current);
  }
  return null;
}

export function handHolderPosition(
  holder: number, query: ItemQuery, containers: ReadonlySet<number>, roots: ReadonlySet<number>
): HolderPosition {
  const parent = query.parent(holder);
  if (parent !== null && containers.has(parent)) return "hand";
  if (parent !== null && roots.has(parent)) return "root";
  if (parent === null && query.meta(holder) === null && query.transform(holder) === null) return "gone";
  return "other";
}

/** Sample only the pressed holder, on applied frames. A redraw cannot confirm a release. */
export function createDragReturnEvidence(
  holderFor: DragReturnSource["holderFor"],
  position: (holder: number, query: ItemQuery) => HolderPosition,
  arrowVisible: (query: ItemQuery) => boolean
) {
  let watching: { holder: number; observe: Observe } | null = null;
  const source: DragReturnSource = {
    holderFor,
    watch(holder, observe) {
      const watch = watching = { holder, observe };
      return () => { if (watching === watch) watching = null; };
    }
  };
  return {
    source,
    beforeDraw({ seq, query }: ExtensionFrame) {
      if (watching === null || seq === null) return;
      watching.observe({ seq, holder: position(watching.holder, query), arrow: arrowVisible(query) });
    },
    reset() {
      const watch = watching;
      watching = null;
      watch?.observe(null);
    }
  };
}

/** Host evidence for interactive receivers without client-card prediction, independent of the lift setting. */
export function createDragReturnExtension(): { extension: SplitExtension; source: DragReturnSource } {
  const groups = new Map(GROUPS.map(group => [group, new Set<number>()]));
  const holders = groups.get(RS_GROUP_HAND_HOLDER)!;
  const containers = groups.get(RS_GROUP_HAND_CONTAINER)!;
  const roots = groups.get(RS_GROUP_HAND_ROOT)!;
  const arrows = groups.get(RS_GROUP_TARGETING_ARROW)!;
  let query: ItemQuery | null = null;
  let publication: DragReturnPicture | null | undefined;
  let stopPublishing: (() => void) | undefined;
  const evidence = createDragReturnEvidence(
    (item) => query && handHolderUnderHit(item, query, holders),
    (holder, q) => handHolderPosition(holder, q, containers, roots),
    (q) => {
      for (const id of arrows) if (q.visible(id)) return true;
      return false;
    }
  );
  function reset(): void {
    evidence.reset();
    query = null;
    for (const ids of groups.values()) ids.clear();
  }
  return {
    source: evidence.source,
    extension: {
      id: DRAG_RETURN_ID,
      wants: { groups: GROUPS },
      onSession: reset,
      onItemMeta(batch) {
        if (batch.form === "full") for (const ids of groups.values()) ids.clear();
        for (const item of batch.items) {
          for (const [group, ids] of groups) {
            if (item.groups.includes(group)) ids.add(item.id);
            else ids.delete(item.id);
          }
        }
      },
      onItemsRemoved(removed) {
        for (const id of removed) for (const ids of groups.values()) ids.delete(id);
      },
      annotateHit: (item, q) => handHolderUnderHit(item, q, holders),
      beforeDraw(frame) {
        query = frame.query;
        evidence.beforeDraw(frame);
      },
      onControl(holder) {
        stopPublishing?.();
        publication = undefined;
        stopPublishing = typeof holder === "number"
          ? evidence.source.watch(holder, (picture) => { publication = picture; })
          : undefined;
      },
      publish() {
        const picture = publication;
        publication = undefined;
        return picture;
      },
      dispose: reset
    }
  };
}

/** A short drag can leave the card held. Once the host confirms it stayed held, right click returns it. */
export function createDragReturnCheck(
  source: DragReturnSource,
  frameOfSeq: (seq: number) => number | undefined,
  onHostHeld: (at: InputVec2) => void
) {
  let stopWatching: (() => void) | undefined;
  let release: { at: InputVec2; id: string; frame?: number; held: number; heldFrame?: number; seq: number } | null = null;
  const pictures: DragReturnPicture[] = [];
  let scheduled = false;

  function cancel(): void {
    stopWatching?.();
    stopWatching = undefined;
    release = null;
    pictures.length = 0;
  }

  function evaluate(): void {
    if (release?.frame === undefined) return;
    const { frame, at } = release;
    // Read through the latest picture before acting, including when the reply arrived after several draws.
    while (pictures.length > 0) {
      const picture = pictures[0]!;
      const hostFrame = frameOfSeq(picture.seq);
      if (hostFrame === undefined) return;
      pictures.shift();
      if (hostFrame < frame) continue;
      const settled = hostFrame >= frame + HOST_SETTLE_FRAMES;
      if (picture.arrow || picture.holder === "gone" || (settled && picture.holder === "hand")) {
        cancel();
        return;
      }
      if (settled) {
        if (picture.holder !== "root") {
          release.held = 0;
          release.heldFrame = undefined;
        } else if (hostFrame !== release.heldFrame) {
          release.held++;
          release.heldFrame = hostFrame;
        }
      }
    }
    if (release.held < 2) return;
    cancel();
    onHostHeld(at);
  }

  function schedule(): void {
    if (scheduled || release?.frame === undefined || pictures.length === 0) return;
    scheduled = true;
    // Worker publications can precede the frame mapping within the same message.
    queueMicrotask(() => {
      scheduled = false;
      evaluate();
    });
  }

  return {
    start(holder: number) {
      cancel();
      stopWatching = source.watch(holder, (picture) => {
        if (picture === null) return cancel();
        if (release === null || picture.seq <= release.seq) return;
        if (pictures.length === MAX_PENDING_PICTURES) return cancel();
        release.seq = picture.seq;
        pictures.push(picture);
        schedule();
      });
    },
    pressed: () => stopWatching !== undefined && release === null,
    released(at: InputVec2, requestId: string | null) {
      if (requestId === null) return cancel();
      release = { at, id: requestId, held: 0, seq: -Infinity };
    },
    inputResult({ requestId, success, frame }: BrowserInputResultEnvelope) {
      if (release === null || release.id !== requestId || release.frame !== undefined) return;
      if (success !== true || frame === undefined) return cancel();
      release.frame = frame;
      schedule();
    },
    mapped: schedule,
    cancel
  };
}
