import type { Affine2D } from "@scenewire/render-stream-client";

import { interpolate } from "@/stream-ext/clientCards/pose";

// Measured from the game's targeting frames.
const BOTTOM_OFFSET_PX = 158.25;
const TARGET_SCALE = 0.75;
const APPROACH_MS = 134;

export function targetingHolderPose([width, height]: readonly [number, number]): Affine2D {
  return [TARGET_SCALE, 0, 0, TARGET_SCALE, width / 2, height - BOTTOM_OFFSET_PX];
}

export function approachTarget(from: Affine2D, to: Affine2D, elapsedMs: number): Affine2D {
  return interpolate(from, to, -Math.expm1(-Math.max(0, elapsedMs) / APPROACH_MS));
}
