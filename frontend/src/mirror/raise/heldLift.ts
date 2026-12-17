// THE HELD-CARD LIFT (and the tooltip that rides it) — shared by the mirror and stream renderers.
//
// A cosmetic touch-only lift of the card this client's finger is holding: a client-side translate composed with
// the node's own pose, never sent to the game, so the targeting-arrow tip and the drop target stay exactly at the
// finger. The decision below was once RESTATED in each stage backend, which is how the two ended up lifting
// differently. It is decided here now, and each backend only applies it.

import { playZoneThreshold } from "@spirectl/presentation/render/play-zone";

import {
  HELD_CARD_DRAG_LIFT_PX,
  HELD_CARD_PEEK_LIFT_PX,
  HELD_LIFT_HYSTERESIS_PX
} from "@/mirror/raise/constants";
import { MIRROR_DESIGN_HEIGHT } from "@/mirror/sceneIdentity";

/** How the finger is holding the card. A drag follows the finger; a peek is a long-press that focuses the card. */
export type HeldMode = "drag" | "peek";

/** The latched half of the gesture — owned by the caller, threaded through {@link decideHeldLift}. */
export interface HeldLiftState {
  /** Is the card currently drawn lifted? */
  lifted: boolean;
  /** Has the finger crossed UP into the play zone at least once during this drag? */
  enteredPlayZone: boolean;
}

/** Everything the decision reads that is not latched. */
export interface HeldLiftInput extends HeldLiftState {
  mode: HeldMode;
  /** Is a targeting arrow visible — the game aiming something? */
  targeting: boolean;
  /** The finger's CURRENT design-space y (== the game mouse y). */
  fingerY: number;
  /** The design-space y the drag started at, which tightens the play-zone line. Null = never grabbed. */
  dragStartY: number | null;
}

/**
 * The lift height for the current gesture, 0 when nothing is lifted.
 *
 * A peeked card has already been raised by the focus itself, so it uses the smaller peek lift; a drag isn't
 * focused, so it uses the bigger drag lift to clear the fingertip.
 */
export function heldLiftPx(held: boolean, mode: HeldMode, lifted: boolean): number {
  if (!held || !lifted) {
    return 0;
  }
  return mode === "peek" ? HELD_CARD_PEEK_LIFT_PX : HELD_CARD_DRAG_LIFT_PX;
}

/**
 * Decide the held card's lift from the current finger position, the gesture mode, and whether the game is aiming.
 *
 * PEEK lifts UNCONDITIONALLY (a focused card pops up on its own, so the still finger no longer sits over it).
 * TARGETING always drops a drag, so the arrow tip reads at the finger.
 * DRAG lifts straight off the pickup. After the first entry into the play zone, the lift follows the line from
 * `playZoneThreshold` and drops on the way back to the hand. The legacy mirror keeps a dead band below the line
 * while lifted to avoid flicker.
 * The stream uses the game line in both directions. The entry latch always uses the raw threshold.
 */
export function decideHeldLift(input: HeldLiftInput, exitHysteresisPx = HELD_LIFT_HYSTERESIS_PX): HeldLiftState {
  if (input.mode === "peek") {
    return { lifted: true, enteredPlayZone: input.enteredPlayZone };
  }
  if (input.targeting) {
    return { lifted: false, enteredPlayZone: input.enteredPlayZone };
  }
  const threshold = playZoneThreshold(MIRROR_DESIGN_HEIGHT, input.dragStartY);
  const enteredPlayZone = input.enteredPlayZone || input.fingerY < threshold;
  const above = input.fingerY < threshold + (input.lifted ? exitHysteresisPx : 0);
  return { lifted: !enteredPlayZone || above, enteredPlayZone };
}
