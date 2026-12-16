import { invertAffine, mulAffine, type Affine2D, type ExtensionFrame, type ItemQuery } from "@scenewire/render-stream-client";

import { HAND_RAISE_RAMP_END_Y } from "@/mirror/raise/constants";
import { samePose } from "@/stream-ext/clientCards/pose";

const FOCUS_HEIGHT_EPSILON_PX = 1;

function holderLocal(parent: Affine2D, holder: Affine2D): Affine2D {
  return mulAffine(invertAffine(parent), holder);
}

function isFocused(local: Affine2D): boolean {
  return Math.hypot(local[0], local[1]) >= 0.999;
}

export function hostFocused(holder: number, query: ItemQuery): boolean {
  const parent = query.parent(holder);
  const inside = parent === null ? null : query.displayedTransform?.(parent) ?? null;
  const shown = query.displayedTransform?.(holder) ?? null;
  return inside !== null && shown !== null && isFocused(holderLocal(inside, shown));
}

export function cardInHolder(card: number, holder: number, query: ItemQuery): Affine2D | null {
  const shown = query.displayedTransform?.(holder) ?? null;
  const cardPose = query.displayedTransform?.(card) ?? null;
  return shown && cardPose ? mulAffine(invertAffine(shown), cardPose) : null;
}

export function hostAtFocusHeight(host: Affine2D, focus: Affine2D): boolean {
  const [, , downX, downY, x, y] = focus;
  const gap = ((host[4] - x) * downX + (host[5] - y) * downY) / Math.hypot(downX, downY);
  return gap <= FOCUS_HEIGHT_EPSILON_PX;
}

export function predictFocus(holder: number, relativeCard: Affine2D, frame: ExtensionFrame, holderLift?: number): Affine2D | null {
  const { query, overrides } = frame;
  const parent = query.parent(holder);
  if (parent === null) return null;
  const inside = query.displayedTransform?.(parent) ?? null;
  const shown = query.displayedTransform?.(holder) ?? null;
  if (!inside || !shown) return null;

  const local = holderLocal(inside, shown);
  if (isFocused(local)) return null;
  // Every slot in the fan shares the same upright focus height.
  const focused: Affine2D = [1, 0, 0, 1, local[4], HAND_RAISE_RAMP_END_Y];
  // Raise Hand's own holder translation reaches zero at the focus height.
  const own = holderLift === undefined ? undefined : overrides.get(holder)?.transform;
  const lifted = holderLift !== undefined && own && samePose(own, [1, 0, 0, 1, 0, holderLift]);
  return mulAffine(overrides.effective(lifted ? parent : holder), mulAffine(inside, mulAffine(focused, relativeCard)));
}
