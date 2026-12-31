import {
  invertAffine, mulAffine, type Affine2D, type ExtensionFrame, type ItemQuery, type OverrideTable, type Point, type Rect
} from "@scenewire/render-stream-client";

/** The last `/`-separated segment of an item path ("" for none). */
function pathLeaf(path: string | null | undefined): string {
  if (!path) return "";
  const i = path.lastIndexOf("/");
  return i < 0 ? path : path.slice(i + 1);
}

const MAX_HANDOVER_STEP_PX = 30;
const REFLOW_HANDOVER_MS = 100;
const MAX_REFLOW_EXTRA_PX = 8;
const MAX_REFLOW_ANGLE = Math.PI / 180;
const FALLBACK_CARD_RECT: Rect = { x: 0, y: 0, w: 240, h: 336 };

// Discard elapsed time beyond one blend step on each draw.
const MAX_BLEND_STEP_MS = 33;

export interface CardPose {
  id: number;
  holder: number;
  root: number;
  last: Affine2D;
  /** Cosmetic offset applied to the last pose, outside the gesture's geometry. */
  lift: number;
  base: Affine2D | null;
  raised: boolean;
  entry?: { id: number; hitbox?: number; holderLift: number };
  ownership?: HolderOwnership;
}

export interface HolderOwnership {
  claimed: Set<number>;
  lift(id: number): number | undefined;
  restore(id: number): void;
}

export interface Blend {
  from: Affine2D;
  lastDrawAt: number | null;
  elapsed: number;
}

export interface Handover {
  lastDrawAt: number;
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
  // The receiver's displayed base already includes ancestor tweens, including the card's holder.
  // Apply the parent's effective extension transform to that base.
  const displayed = query.displayedTransform?.(id) ?? null;
  const parent = query.parent(id);
  return displayed !== null && parent !== null ? mulAffine(overrides.effective(parent), displayed) : displayed;
}

export function hostCardPose(
  id: number, holder: number, { query, overrides }: ExtensionFrame, ownership?: HolderOwnership
): Affine2D | null {
  if (query.parent(id) !== holder) return hostPose(id, query, overrides);
  const displayed = query.displayedTransform?.(id) ?? null;
  if (displayed === null) return null;
  // Start above the holder's entry so prediction never feeds back into the host baseline.
  const ancestor = query.parent(holder);
  const base = ancestor === null ? displayed : mulAffine(overrides.effective(ancestor), displayed);
  const lift = ownership?.lift(holder) ?? 0;
  return lift === 0 ? base : translatePose(base, 0, lift);
}

export function samePose(a: Affine2D, b: Affine2D): boolean {
  return a.every((value, i) => value === b[i]);
}

export function writePose(
  pose: CardPose, frame: ExtensionFrame, base: Affine2D, next: Affine2D, raise: boolean, lift = 0
): boolean {
  const { query, overrides } = frame;
  const { holder, ownership } = pose;
  const attached = query.parent(pose.id) === holder;
  const id = attached ? holder : pose.id;
  const holderLift = attached ? ownership?.lift(holder) ?? 0 : 0;
  let hitbox: number | undefined;
  if (attached) {
    for (const child of query.children(holder)) {
      if (pathLeaf(query.meta(child)?.path) === "Hitbox") {
        hitbox = child;
        break;
      }
    }
  }
  const previous = pose.entry;
  if (pose.base && previous?.id === id && previous.hitbox === hitbox && previous.holderLift === holderLift &&
      pose.raised === raise && pose.lift === lift &&
      samePose(base, pose.base) && samePose(next, pose.last)) return false;

  if (previous && previous.id !== id) clearEntry(pose, overrides);
  else if (previous?.hitbox !== undefined && previous.hitbox !== hitbox) overrides.clear(previous.hitbox);
  if (attached) ownership?.claimed.add(holder);

  const drawn = lift === 0 ? next : translatePose(next, 0, -lift);
  // The card and holder share the same effective delta. Remove the host card pose,
  // then compose the lift from that baseline into the holder's single entry.
  const transform = mulAffine(mulAffine(drawn, invertAffine(base)), [1, 0, 0, 1, 0, holderLift]);
  overrides.set(id, { transform, raise });
  if (hitbox !== undefined) {
    // Keep the input control on its host geometry, including Raise Hand and ancestors.
    overrides.set(hitbox, { transform: translatePose(invertAffine(transform), 0, holderLift) });
  }
  pose.entry = { id, hitbox, holderLift };
  pose.raised = raise;
  pose.base = base;
  pose.last = next;
  pose.lift = lift;
  return true;
}

function clearEntry({ entry, holder, ownership }: CardPose, overrides: OverrideTable): void {
  if (!entry) return;
  if (entry.hitbox !== undefined) overrides.clear(entry.hitbox);
  overrides.clear(entry.id);
  if (entry.id === holder) {
    ownership?.claimed.delete(holder);
    ownership?.restore(holder);
  }
}

export function clearPose(pose: CardPose, overrides: OverrideTable): void {
  clearEntry(pose, overrides);
  pose.entry = undefined;
  pose.base = null;
  pose.raised = false;
  pose.lift = 0;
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

function rectCorners({ x, y, w, h }: Rect): Point[] {
  return [{ x, y }, { x: x + w, y }, { x, y: y + h }, { x: x + w, y: y + h }];
}

function transformPoint([a, b, c, d, tx, ty]: Affine2D, { x, y }: Point): Point {
  return { x: a * x + c * y + tx, y: b * x + d * y + ty };
}

function positiveRect(rect: Rect | null): Rect | null {
  return rect && rect.w > 0 && rect.h > 0 ? rect : null;
}

function cardCorners(id: number, query: ItemQuery): { corners: Point[]; enclosing: boolean } {
  // A card can have an empty Control box and draw its frame through its children.
  const ownRect = positiveRect(query.controlRect(id)) ?? positiveRect(query.rect(id));
  const rect = ownRect ?? positiveRect(query.subtreeRect(id));
  const transform = rect && query.transform(id);
  if (!rect || !transform || transform[0] * transform[3] === transform[1] * transform[2]) {
    return { corners: rectCorners(FALLBACK_CARD_RECT), enclosing: false };
  }

  // ItemQuery returns an axis-aligned global box. Its width and height are the local
  // widths scaled by the absolute affine coefficients, and its centre maps directly back.
  const inverse = invertAffine(transform);
  const [a, b, c, d] = transform.map(Math.abs);
  const det = a * d - b * c;
  if (Math.abs(det) > 0.001 * (a * d + b * c)) {
    const w = (d * rect.w - c * rect.h) / det;
    const h = (a * rect.h - b * rect.w) / det;
    if (w > 0 && h > 0) {
      const centre = transformPoint(inverse, { x: rect.x + rect.w / 2, y: rect.y + rect.h / 2 });
      const corners = rectCorners({ x: centre.x - w / 2, y: centre.y - h / 2, w, h });
      return { corners, enclosing: ownRect === null };
    }
  }
  // At a near-diagonal angle, the inverse of the global box still encloses the card.
  return { corners: rectCorners(rect).map(point => transformPoint(inverse, point)), enclosing: true };
}

function cornerDistance(from: Affine2D, to: Affine2D, corners: Point[]): number {
  const [a, b, c, d, tx, ty] = from.map((value, i) => to[i] - value);
  let distance = 0;
  for (const { x, y } of corners) {
    distance = Math.max(distance, Math.hypot(a * x + c * y + tx, b * x + d * y + ty));
  }
  return distance;
}

function reflowAngleLimit([a, b]: Affine2D, [c, d]: Affine2D): number {
  const gap = Math.abs(Math.atan2(a * d - b * c, a * c + b * d));
  if (gap <= MAX_REFLOW_ANGLE) return 1;
  // Find where the interpolated x-axis crosses the angular limit, even if its scale changes.
  const from = Math.hypot(a, b) * Math.sin(MAX_REFLOW_ANGLE);
  const to = Math.hypot(c, d) * Math.sin(gap - MAX_REFLOW_ANGLE);
  return from / (from + to);
}

export function drawReflowHandover(
  cards: readonly { pose: CardPose; base: Affine2D }[], frame: ExtensionFrame, handover: Handover, now: number
): boolean {
  const steps = cards.map(({ pose, base }) => {
    const attached = frame.query.parent(pose.id) === pose.holder;
    const holderLift = attached ? pose.ownership?.lift(pose.holder) ?? 0 : 0;
    const liftDelta = holderLift - (pose.entry?.holderLift ?? 0);
    // Apply Raise Hand immediately, outside the streamed motion budget.
    const from = liftDelta === 0 ? pose.last : translatePose(pose.last, 0, liftDelta);
    const previousBase = pose.base && liftDelta !== 0 ? translatePose(pose.base, 0, liftDelta) : pose.base;
    return { pose, base, from, previousBase };
  });
  const elapsed = now - handover.lastDrawAt;
  let progress = 0;
  if (elapsed > 0) {
    handover.lastDrawAt = now;
    let limit = 1;
    for (const { pose, base, from, previousBase } of steps) {
      const { corners } = cardCorners(pose.id, frame.query);
      const hostStep = previousBase ? cornerDistance(previousBase, base, corners) : 0;
      const cap = hostStep + MAX_REFLOW_EXTRA_PX;
      const gap = cornerDistance(from, base, corners);
      if (gap > cap) limit = Math.min(limit, cap / gap);
      limit = Math.min(limit, reflowAngleLimit(from, base));
    }
    if (limit === 1) {
      for (const { pose, base } of cards) {
        clearPose(pose, frame.overrides);
        pose.last = base;
      }
      return false;
    }
    progress = Math.min(limit, Math.min(elapsed, MAX_BLEND_STEP_MS) / REFLOW_HANDOVER_MS);
  }
  for (const { pose, base, from } of steps) {
    writePose(pose, frame, base, interpolate(from, base, progress), false);
  }
  frame.requestRedraw();
  return true;
}

// The worst corner step, including the draw that clears the override, defaults to a 30 px cap.
// Prorate the host step to at most 33 ms of the interval. With enclosing bounds, measure
// that step at the pivot so overhanging art cannot raise the cap. If the resulting host
// step exceeds 30 px, allow it plus 30 px to catch up during a fast fly-out.
export function drawHandover(
  pose: CardPose, frame: ExtensionFrame, base: Affine2D, handover: Handover, now: number,
  heldLift?: number, raise = pose.raised
): boolean {
  let next = pose.last;
  // A live lift applies instantly to both ends. After release the handover starts from
  // the pose last drawn and carries only the remaining lift at each interpolation step.
  let lift = heldLift ?? pose.lift;
  const targetLift = heldLift ?? 0;
  const elapsed = now - handover.lastDrawAt;
  if (elapsed > 0) {
    handover.lastDrawAt = now;
    const { corners, enclosing } = cardCorners(pose.id, frame.query);
    const liftGap = lift - targetLift;
    const from = liftGap === 0 ? pose.last : translatePose(pose.last, 0, -liftGap);
    const gap = cornerDistance(from, base, corners);
    let rawHostStep = 0;
    if (pose.base) {
      rawHostStep = enclosing
        ? Math.hypot(base[4] - pose.base[4], base[5] - pose.base[5])
        : cornerDistance(pose.base, base, corners);
    }
    const hostStep = rawHostStep * Math.min(1, MAX_BLEND_STEP_MS / elapsed);
    const cap = hostStep > MAX_HANDOVER_STEP_PX ? hostStep + MAX_HANDOVER_STEP_PX : MAX_HANDOVER_STEP_PX;
    if (gap <= cap) {
      clearPose(pose, frame.overrides);
      pose.last = base;
      return false;
    }
    // An affine interpolation moves each corner by this fraction of its gap.
    const progress = cap / gap;
    next = interpolate(pose.last, base, progress);
    lift -= liftGap * progress;
  }
  writePose(pose, frame, base, next, raise, lift);
  frame.requestRedraw();
  return true;
}

export function translatePose(pose: Affine2D, dx: number, dy: number): Affine2D {
  return [pose[0], pose[1], pose[2], pose[3], pose[4] + dx, pose[5] + dy];
}
