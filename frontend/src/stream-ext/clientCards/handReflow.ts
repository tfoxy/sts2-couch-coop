import type { Affine2D, ExtensionFrame, OverrideTable } from "@scenewire/render-stream-client";

import {
  advanceBlend, changedRoot, clearPose, drawHandover, hostPose, interpolate, itemRoot, samePose,
  startBlend, translatePose, writePose, type Blend, type CardPose, type Handover
} from "./pose";

const SHIFT_MS = 120;

export interface DragWatermark {
  afterFrame?: number;
  failed?: boolean;
}

interface Neighbor {
  pose: CardPose;
  drag: DragWatermark;
  shift: Blend;
  to: Affine2D;
  handover: Handover | null;
  returning: boolean;
  sample?: { seq: number; frame: number | undefined; displayed: Affine2D };
  eligibleAfterFrame?: number;
}

function reachesShift(from: Affine2D, to: Affine2D, current: Affine2D): boolean {
  const dx = to[4] - from[4];
  return Math.sign(dx) * (current[4] - from[4]) >= Math.abs(dx);
}

export function createHandReflow() {
  const neighbors = new Map<number, Neighbor>();

  function remove(id: number, overrides: OverrideTable): void {
    const neighbor = neighbors.get(id);
    if (!neighbor) return;
    clearPose(neighbor.pose, overrides);
    neighbors.delete(id);
  }

  return {
    start(
      frame: ExtensionFrame,
      container: number,
      holder: number,
      holders: ReadonlySet<number>,
      drag: DragWatermark,
      ownedCards: ReadonlyMap<number, unknown>
    ): void {
      const { query, overrides } = frame;
      const slots = [];
      for (const id of query.children(container)) {
        if (!holders.has(id) || !query.visible(id)) continue;
        const pose = hostPose(id, query, overrides);
        if (pose) slots.push({ id, pose });
      }
      slots.sort((a, b) => a.pose[4] - b.pose[4]);
      const gap = slots.findIndex(slot => slot.id === holder);
      if (gap < 0) return;
      for (const [index, slot] of slots.entries()) {
        if (index === gap) continue;
        const card = Array.from(query.children(slot.id)).find(id => query.meta(id)?.path === ".");
        if (card === undefined || ownedCards.has(card) || !query.visible(card)) continue;
        const existing = neighbors.get(card);
        const from = existing?.pose.last ?? hostPose(card, query, overrides);
        if (!from) continue;
        const closer = slots[index + Math.sign(gap - index)].pose;
        // The focused holder can sit above its slot, so read spacing along the hand.
        const shift = (closer[4] - slot.pose[4]) / 2;
        if (shift === 0) continue;
        const to = translatePose(from, shift, 0);
        neighbors.set(card, {
          pose: existing?.pose ?? { id: card, root: itemRoot(card, query), last: from, lift: 0, base: null, raised: false },
          drag, shift: startBlend(from), to, handover: null, returning: false
        });
      }
    },
    take(id: number): CardPose | undefined {
      const neighbor = neighbors.get(id);
      neighbors.delete(id);
      return neighbor?.pose;
    },
    remove,
    reset(overrides: OverrideTable): void {
      for (const id of neighbors.keys()) remove(id, overrides);
    },
    needsAck(drag: DragWatermark): boolean {
      if (drag.afterFrame !== undefined || drag.failed) return false;
      for (const neighbor of neighbors.values()) {
        if (neighbor.drag === drag && !neighbor.returning) return true;
      }
      return false;
    },
    returnToHand(drag: DragWatermark): void {
      for (const neighbor of neighbors.values()) {
        if (neighbor.drag !== drag) continue;
        neighbor.returning = true;
        neighbor.handover = null;
      }
    },
    beforeDraw(frame: ExtensionFrame, hostFrame: number | undefined, now: number): void {
      const { query, overrides, seq } = frame;
      for (const [id, neighbor] of neighbors) {
        const base = hostPose(id, query, overrides);
        if (base === null || changedRoot(neighbor.pose, frame)) {
          if (seq !== null) remove(id, overrides);
          continue;
        }
        if (!neighbor.handover) {
          const previous = neighbor.sample;
          if (seq !== null && seq !== previous?.seq) {
            const displayed = query.displayedTransform?.(id) ?? null;
            if (displayed) {
              // A neighbour can hand over only on an applied sequence after the watermark.
              const stable = previous && samePose(previous.displayed, displayed);
              if (previous?.frame !== undefined && (stable || reachesShift(neighbor.shift.from, neighbor.to, base))) {
                neighbor.eligibleAfterFrame = previous.frame;
              }
              neighbor.sample = { seq, frame: hostFrame, displayed };
            }
          }
          const watermark = neighbor.drag.afterFrame;
          if (neighbor.returning || neighbor.drag.failed ||
              (watermark !== undefined && neighbor.eligibleAfterFrame !== undefined && neighbor.eligibleAfterFrame >= watermark)) {
            neighbor.handover = { lastDrawAt: now };
          }
        }
        if (neighbor.handover) {
          if (!drawHandover(neighbor.pose, frame, base, neighbor.handover, now)) neighbors.delete(id);
        } else {
          const progress = advanceBlend(neighbor.shift, now, SHIFT_MS);
          writePose(neighbor.pose, frame, base, interpolate(neighbor.shift.from, neighbor.to, progress), false);
          if (progress < 1) frame.requestRedraw();
        }
      }
    }
  };
}
