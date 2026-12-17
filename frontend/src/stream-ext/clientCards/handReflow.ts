import type { Affine2D, ExtensionFrame, OverrideTable } from "@scenewire/render-stream-client";

import {
  advanceBlend, changedRoot, clearPose, drawReflowHandover, hostCardPose, hostPose, interpolate, itemRoot,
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
  cohort: Cohort;
  started: boolean;
}

interface Cohort {
  drag: DragWatermark;
  handover: Handover | null;
  returning: boolean;
}

interface Neighbor {
  pose: CardPose;
  cohort: Cohort;
  shift: Blend;
  to: Affine2D;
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
    for (const { cohort } of neighbors.values()) {
      if (cohort.drag !== drag) continue;
      cohort.returning = true;
      cohort.handover = null;
      break;
    }
  }

  function startShift(
    frame: ExtensionFrame,
    container: number,
    holder: number,
    holders: ReadonlySet<number>,
    cohort: Cohort,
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
        cohort, shift: startBlend(from), to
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
      const cohort: Cohort = { drag, handover: null, returning: false };
      if (raisedHand?.enabled()) {
        // Raised Hand clears its lift earlier in the draw, so every shift starts from an unraised slot.
        if (pickups.size === 0) raisedHand.setLocalDragging(true);
        pickups.set(drag, { container, holder, cohort, started: false });
      } else {
        startShift(frame, container, holder, holders, cohort, ownedCards);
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
      for (const { cohort } of neighbors.values()) {
        if (cohort.drag === drag && !cohort.returning && !cohort.handover) return true;
      }
      return false;
    },
    returnToHand,
    beforeDraw(
      frame: ExtensionFrame, appliedFrame: number | undefined, now: number,
      holders: ReadonlySet<number>, ownedCards: ReadonlyMap<number, unknown>
    ): void {
      const { query, overrides, seq } = frame;
      for (const [drag, pickup] of pickups) {
        if (seq !== null && query.parent(pickup.holder) !== pickup.container) {
          // The host now owns the fan's tween. Start handing over the whole fan on this draw.
          pickup.cohort.handover = { lastDrawAt: now };
          endPickup(drag);
        } else if (drag.failed) {
          returnToHand(drag);
        } else if (!pickup.started) {
          startShift(frame, pickup.container, pickup.holder, holders, pickup.cohort, ownedCards, true);
          pickup.started = true;
        }
      }
      if (neighbors.size === 0) return;
      const handovers = new Map<Handover, { cards: { pose: CardPose; base: Affine2D }[]; missing: boolean }>();
      for (const [id, { pose, cohort, shift, to }] of neighbors) {
        if (cohort.returning && !pose.entry) {
          remove(id, overrides);
          continue;
        }
        const base = hostCardPose(id, pose.holder, frame, ownership);
        if (seq !== null && (base === null || changedRoot(pose, frame))) {
          remove(id, overrides);
          continue;
        }
        const { drag } = cohort;
        // A late reply can identify a watermark the receiver already drew.
        if (!cohort.handover && !pickups.has(drag) && (cohort.returning || drag.failed ||
            (drag.afterFrame !== undefined && appliedFrame !== undefined && appliedFrame >= drag.afterFrame))) {
          cohort.handover = { lastDrawAt: now };
        }
        if (cohort.handover) {
          let group = handovers.get(cohort.handover);
          if (!group) {
            group = { cards: [], missing: false };
            handovers.set(cohort.handover, group);
          }
          if (base === null) group.missing = true;
          else group.cards.push({ pose, base });
        } else if (base !== null) {
          const progress = advanceBlend(shift, now, SHIFT_MS);
          writePose(pose, frame, base, interpolate(shift.from, to, progress), false);
          if (progress < 1) frame.requestRedraw();
        }
      }
      for (const [handover, { cards, missing }] of handovers) {
        // A local redraw can lack a pose before its removal is applied.
        if (missing) continue;
        if (!drawReflowHandover(cards, frame, handover, now)) {
          for (const { pose } of cards) neighbors.delete(pose.id);
        }
      }
    }
  };
}
