import { mulAffine, type Affine2D, type ExtensionFrame, type ItemQuery, type OverrideTable } from "@scenewire/render-stream-client";

export const HANDOVER_MS = 120;

// Discard elapsed time beyond one blend step on each draw.
const MAX_BLEND_STEP_MS = 33;

export interface CardPose {
  id: number;
  root: number;
  last: Affine2D;
  base: Affine2D | null;
  raised: boolean;
}

export interface Blend {
  from: Affine2D;
  lastDrawAt: number | null;
  elapsed: number;
}

export function itemRoot(id: number, query: ItemQuery): number {
  for (let parent = query.parent(id); parent !== null; parent = query.parent(id)) id = parent;
  return id;
}

// ItemQuery stops at the root item, so this misses canvas or viewport changes that keep that root.
export function changedRoot(pose: CardPose, frame: ExtensionFrame): boolean {
  return frame.seq !== null && itemRoot(pose.id, frame.query) !== pose.root;
}

export function hostPose(id: number, query: ItemQuery, overrides: OverrideTable): Affine2D | null {
  const displayed = query.displayedTransform?.(id) ?? null;
  const parent = query.parent(id);
  return displayed !== null && parent !== null ? mulAffine(overrides.effective(parent), displayed) : displayed;
}

export function samePose(a: Affine2D, b: Affine2D): boolean {
  return a.every((value, i) => value === b[i]);
}

export function writePose(pose: CardPose, frame: ExtensionFrame, base: Affine2D, next: Affine2D, raise: boolean): boolean {
  const { id } = pose;
  if (pose.base && pose.raised === raise && samePose(base, pose.base) && samePose(next, pose.last)) return false;
  if (pose.raised !== raise) {
    frame.overrides.set(id, { raise });
    pose.raised = raise;
  }
  frame.overrides.setGlobal(id, next);
  pose.base = base;
  pose.last = next;
  return true;
}

export function clearPose(pose: CardPose, overrides: OverrideTable): void {
  if (pose.base === null) return;
  overrides.clear(pose.id);
  pose.base = null;
  pose.raised = false;
}

export function interpolate(from: Affine2D, to: Affine2D, progress: number): Affine2D {
  return [
    from[0] + (to[0] - from[0]) * progress,
    from[1] + (to[1] - from[1]) * progress,
    from[2] + (to[2] - from[2]) * progress,
    from[3] + (to[3] - from[3]) * progress,
    from[4] + (to[4] - from[4]) * progress,
    from[5] + (to[5] - from[5]) * progress
  ];
}

export function startBlend(from: Affine2D, now: number | null = null): Blend {
  return { from, lastDrawAt: now, elapsed: 0 };
}

export function advanceBlend(blend: Blend, now: number, duration: number): number {
  const previous = blend.lastDrawAt ?? now;
  blend.lastDrawAt = Math.max(previous, now);
  blend.elapsed = Math.min(duration, blend.elapsed + Math.min(blend.lastDrawAt - previous, MAX_BLEND_STEP_MS));
  return blend.elapsed / duration;
}

export function drawHandover(pose: CardPose, frame: ExtensionFrame, base: Affine2D, blend: Blend, now: number): boolean {
  const progress = advanceBlend(blend, now, HANDOVER_MS);
  if (progress < 1) {
    writePose(pose, frame, base, interpolate(blend.from, base, progress), pose.raised);
    frame.requestRedraw();
    return true;
  }
  clearPose(pose, frame.overrides);
  pose.last = base;
  return false;
}

export function translatePose(pose: Affine2D, dx: number, dy: number): Affine2D {
  return [pose[0], pose[1], pose[2], pose[3], pose[4] + dx, pose[5] + dy];
}
