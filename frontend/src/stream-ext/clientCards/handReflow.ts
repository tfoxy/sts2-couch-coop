import type { Affine2D, ExtensionFrame, OverrideTable } from "@scenewire/render-stream-client";

import {
  advanceBlend, changedRoot, clearPose, drawHandover, hostCardPose, hostPose, interpolate, itemRoot, samePose,
  startBlend, translatePose, writePose, type Blend, type CardPose, type Handover, type HolderOwnership
} from "./pose";

const SHIFT_MS = 120;

export interface DragWatermark {
  afterFrame?: number;
  failed?: boolean;
}

export interface RaisedHandPickup {
  enabled(): boolean;
  setLocalDragging(dragging: boolean): void;
}

interface Pickup {
  container: number;
  holder: number;
  started: boolean;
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

export function createHandReflow(raisedHand?: RaisedHandPickup, ownership?: HolderOwnership) {
  const neighbors = new Map<number, Neighbor>();
  const pickups = new Map<DragWatermark, Pickup>();

  function remove(id: number, overrides: OverrideTable): void {
    const neighbor = neighbors.get(id);
    if (!neighbor) return;
    clearPose(neighbor.pose, overrides);
    neighbors.delete(id);
  }

  function endPickup(drag: DragWatermark): void {
    if (pickups.delete(drag) && pickups.size === 0) raisedHand?.setLocalDragging(false);
  }

  function returnToHand(drag: DragWatermark): void {
    endPickup(drag);
    for (const neighbor of neighbors.values()) {
      if (neighbor.drag !== drag) continue;
      neighbor.returning = true;
      neighbor.handover = null;
    }
  }

  function startShift(
    frame: ExtensionFrame,
    container: number,
    holder: number,
    holders: ReadonlySet<number>,
    drag: DragWatermark,
    ownedCards: ReadonlyMap<number, unknown>,
    unraised = false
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
      const previous = unraised ? undefined : existing?.pose.last;
      const from = previous ?? hostCardPose(card, slot.id, frame, ownership);
      if (!from) continue;
      const closer = slots[index + Math.sign(gap - index)].pose;
      // The focused holder can sit above its slot, so read spacing along the hand.
      const shift = (closer[4] - slot.pose[4]) / 2;
      if (shift === 0) continue;
      const to = translatePose(from, shift, 0);
      neighbors.set(card, {
        pose: existing?.pose ?? {
          id: card, holder: slot.id, root: itemRoot(card, query), last: from, lift: 0, base: null, raised: false, ownership
        },
        drag, shift: startBlend(from), to, handover: null, returning: false
      });
    }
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
      if (raisedHand?.enabled()) {
        // Raised Hand clears its lift earlier in the draw, so every shift starts from an unraised slot.
        if (pickups.size === 0) raisedHand.setLocalDragging(true);
        pickups.set(drag, { container, holder, started: false });
      } else {
        startShift(frame, container, holder, holders, drag, ownedCards);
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
      for (const drag of pickups.keys()) endPickup(drag);
    },
    needsAck(drag: DragWatermark): boolean {
      if (drag.afterFrame !== undefined || drag.failed) return false;
      if (pickups.has(drag)) return true;
      for (const neighbor of neighbors.values()) {
        if (neighbor.drag === drag && !neighbor.returning) return true;
      }
      return false;
    },
    returnToHand,
    beforeDraw(
      frame: ExtensionFrame, hostFrame: number | undefined, now: number,
      holders: ReadonlySet<number>, ownedCards: ReadonlyMap<number, unknown>
    ): void {
      const { query, overrides, seq } = frame;
      for (const [drag, pickup] of pickups) {
        if (seq !== null && query.parent(pickup.holder) !== pickup.container) {
          // The host now owns the fan's tween. Release every neighbour on this draw.
          for (const [id, neighbor] of neighbors) {
            if (neighbor.drag === drag) remove(id, overrides);
          }
          endPickup(drag);
        } else if (drag.failed) {
          returnToHand(drag);
        } else if (!pickup.started) {
          startShift(frame, pickup.container, pickup.holder, holders, drag, ownedCards, true);
          pickup.started = true;
        }
      }
      for (const [id, neighbor] of neighbors) {
        const base = hostCardPose(id, neighbor.pose.holder, frame, ownership);
        if (base === null || changedRoot(neighbor.pose, frame)) {
          if (seq !== null) remove(id, overrides);
          continue;
        }
        if (!neighbor.handover && !pickups.has(neighbor.drag)) {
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
