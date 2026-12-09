import { pointInPlacedRect } from "@/mirror/raiseInverse";
import type { InteractiveRect, MirrorRenderer, TouchStack } from "@/mirror/renderer/contracts";

/**
 * Which press-time touch target was already ready to activate at this native coordinate?
 *
 * The usual answer is the top rendered id. Some DOM scene wrappers cover their sibling reward rows, however,
 * so the focused row can be lower in that visual stack. In that case accept it only when one of its native
 * interactive descendants owns the resolved point. Merely appearing somewhere in the overlapping stack is not
 * enough: touching a different row must retain the ordinary focus-only first tap.
 */
export function focusedTouchTargetAt(
  ids: readonly string[],
  gameX: number,
  gameY: number,
  ready: (id: string) => boolean,
  interactiveRects: (() => InteractiveRect[]) | undefined,
  probes: Partial<Pick<MirrorRenderer, "isUnderNode">>
): string | null {
  const top = ids[0];
  if (top !== undefined && ready(top)) return top;
  if (!interactiveRects || !probes.isUnderNode) return null;

  const rects = interactiveRects();
  for (let i = 1; i < ids.length; i++) {
    const candidate = ids[i];
    if (!ready(candidate)) continue;
    for (const rect of rects) {
      if (
        probes.isUnderNode(rect.id, candidate) &&
        pointInPlacedRect(rect.transform, rect.localRect, gameX, gameY)
      ) {
        return candidate;
      }
    }
  }
  return null;
}

// The eager engine's two facts about a press point, derived from one probe (see BarPointFacts). `designX` is the
// RAW widened-design X the resolve started from; both are local quantities and neither may ride onto the wire.
export function barFactsFor(hits: TouchStack, designX?: number): { rawDesignX?: number; barOccluded: boolean } {
  return {
    ...(designX === undefined ? {} : { rawDesignX: designX }),
    // Anything painted over the strip means the player is touching THAT, not the bar — the card-selection
    // dialog's confirm button overlaps the strip, and its presses were being eaten by the bar's claim.
    barOccluded: hits.topStamp !== null && hits.topStamp !== "bar" && hits.topStamp !== "thumb"
  };
}

/**
 * T2 — was this press on a hand card that READABLE-HAND MODE IS RAISING? Answered from the retained interactive
 * rects, which the resolve already reads, so it costs no DOM probe: `raiseGoverned` is set on exactly the hand's
 * hitboxes and only while the mode is up, and the box is tested where it is DRAWN (shifted by the rect's own
 * cosmetic `raiseDy`), which is where the pointer is.
 *
 * TWO REASONS IT IS THIS AND NOT A HIT-STACK PROBE. One: a `touchTargetsAt` per left press is a DOM probe per
 * press on a path that has never paid for one (two existing tests count exactly that, and the phone-CPU rule is
 * the reason they do). Two: the scope is right by construction — the drop-cancel exists to compensate for the
 * raise, so it must fire exactly where the raise applies. With the mode off the hand is drawn where the game has
 * it, the drop reaches the game's cancel band on its own, and this returns false everywhere.
 *
 * Note the FOCUSED card is governed at `raiseDy` 0 and still matches, which the frozen raise OFFSET could not
 * answer (it is 0,0 there) — and a mouse user hovers before pressing, so that is the common case.
 */
export function pressedRaisedHandCard(
  x: number,
  y: number,
  interactiveRects: (() => InteractiveRect[]) | undefined
): boolean {
  if (!interactiveRects) {
    return false;
  }
  for (const r of interactiveRects()) {
    if (r.raiseGoverned && pointInPlacedRect(r.transform, r.localRect, x, y - r.raiseDy)) {
      return true;
    }
  }
  return false;
}
