import { invertAffine, mulAffine, type Affine2D, type ExtensionFrame, type ItemQuery } from "@scenewire/render-stream-client";

// The focused card rises 209 px in its holder's parent space and grows from 72% to full size.
const FOCUS = { lift: 209, restingScale: 0.72, scale: 1 } as const;

function holderLocal(parent: Affine2D, holder: Affine2D): Affine2D {
  return mulAffine(invertAffine(parent), holder);
}

function isFocused(local: Affine2D): boolean {
  return Math.hypot(local[0], local[1]) >= FOCUS.scale - 0.001;
}

export function hostFocused(holder: number, query: ItemQuery): boolean {
  const parent = query.parent(holder);
  const inside = parent === null ? null : query.displayedTransform?.(parent) ?? null;
  const shown = query.displayedTransform?.(holder) ?? null;
  return inside !== null && shown !== null && isFocused(holderLocal(inside, shown));
}

export function predictFocus(card: number, holder: number, frame: ExtensionFrame): Affine2D | null {
  const { query, overrides } = frame;
  const parent = query.parent(holder);
  const inside = parent === null ? null : query.displayedTransform?.(parent) ?? null;
  const shown = query.displayedTransform?.(holder) ?? null;
  const cardPose = query.displayedTransform?.(card) ?? null;
  if (!inside || !shown || !cardPose) return null;

  const local = holderLocal(inside, shown);
  if (isFocused(local)) return null;
  const scale = FOCUS.scale / (Math.hypot(local[0], local[1]) || FOCUS.restingScale);
  const focused: Affine2D = [
    local[0] * scale, local[1] * scale, local[2] * scale, local[3] * scale, local[4], local[5] - FOCUS.lift
  ];
  const relativeCard = mulAffine(invertAffine(shown), cardPose);
  return mulAffine(overrides.effective(holder), mulAffine(inside, mulAffine(focused, relativeCard)));
}
