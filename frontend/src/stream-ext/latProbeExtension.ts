import type { ItemQuery, Rect } from "@scenewire/render-stream-client";
import type { SplitExtension } from "@scenewire/render-stream-client/worker-entry";

export const LAT_PROBE_EXTENSION_ID = "couch-lat-probe";

export type LatProbeRects = Partial<Record<number, Rect | null>>;

export function itemRect(query: ItemQuery, id: number): Rect | null {
  return query.rect(id) ?? query.controlRect(id) ?? query.subtreeRect(id);
}

export function createLatProbeExtension(
  onDraw?: (query: ItemQuery) => void,
  onReset?: () => void
): SplitExtension {
  let pendingItems: readonly number[] = [];
  let publishedItems = false;

  function reset(): void {
    pendingItems = [];
    publishedItems = false;
    onReset?.();
  }

  return {
    id: LAT_PROBE_EXTENSION_ID,
    beforeDraw: onDraw && ((frame) => onDraw(frame.query)),
    onSession: reset,
    dispose: reset,
    annotateHit: (id, query) => itemRect(query, id),
    onControl(message) {
      if (Array.isArray(message)) pendingItems = message;
    },
    publish({ query }) {
      if (pendingItems.length === 0 && !publishedItems) return;
      publishedItems = pendingItems.length !== 0;
      return Object.fromEntries(pendingItems.map((id) => [id, itemRect(query, id)])) satisfies LatProbeRects;
    }
  };
}
