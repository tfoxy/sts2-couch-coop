// The game's BASE design resolution. These are the DEFAULT/MINIMUM design-space dimensions: the game uses
// stretch mode canvas_items + aspect "expand", so the real viewport grows past the base in whichever axis the
// window is longer (a square headless instance renders ~1920x1920). MirrorView therefore derives the actual
// design size from the live root scene node (never below these) and scales-to-fit/letterboxes around it; rects
// are in that design space.
export const MIRROR_DESIGN_WIDTH = 1920;
export const MIRROR_DESIGN_HEIGHT = 1080;

// The key set is bounded by the game's type names. Reuse the leaf across node walks.
const nodeTypeLeafMemo = new Map<string, string>();
export function nodeTypeLeaf(nodeType: string): string {
  let leaf = nodeTypeLeafMemo.get(nodeType);
  if (leaf === undefined) {
    leaf = nodeType.slice(nodeType.lastIndexOf(".") + 1);
    nodeTypeLeafMemo.set(nodeType, leaf);
  }
  return leaf;
}
