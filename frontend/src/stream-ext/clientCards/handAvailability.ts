import type { ItemQuery } from "@scenewire/render-stream-client";

// The hand drops on screen while it does not take plays. Allow for subpixel noise at rest.
const HAND_DROP_EPSILON_PX = 1;

export function handRootFor(holder: number, query: ItemQuery, roots: ReadonlySet<number>): number | null {
  const parent = query.parent(holder);
  if (parent === null || roots.has(parent)) return parent;
  const grandparent = query.parent(parent);
  return grandparent !== null && roots.has(grandparent) ? grandparent : null;
}

export function handIsDisabled(root: number | null, query: ItemQuery): boolean {
  return root !== null && (query.transform(root)?.[5] ?? 0) > HAND_DROP_EPSILON_PX;
}
