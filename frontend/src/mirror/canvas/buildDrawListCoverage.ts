import { affineMul, type Affine } from "@/mirror/affine";
import type { SpineQuadSource } from "@/mirror/canvas/buildDrawListInputs";
import type { OverlayRecord, SpineQuadBox } from "@/mirror/canvas/paintSpec";
import { MIRROR_DESIGN_HEIGHT, type MirrorNode } from "@/mirror/sceneTree";

/**
 * Answer {@link OverlayRecord.coveredAbove} for every record that needs it.
 *
 * THE QUESTION. A DOM overlay above ONE canvas element can only paint above the whole canvas. So the fact the
 * overlay needs about each surface is "does the game paint anything over you?" — because if it does, hoisting the
 * surface reproduces the effect at the cost of hiding the content that belongs on top of it, which for a
 * full-screen background VFX layer means hiding the game. What to DO about that is the overlay's decision; this
 * owns the measurement.
 *
 * THE MEASUREMENT. `coverOrders` / `coverBoxes` hold, in ascending paint order, the placed-box AABB of every node
 * the draw list actually painted. One backward pass turns them into SUFFIX UNIONS — `suffix[i]` is the union AABB
 * of every painted node from `i` on — after which each record is one binary search plus one AABB intersection.
 * O(n) rather than the O(n·m) a per-node scan would be, and the suffix union is the CONSERVATIVE direction: it is
 * a superset of the real later paint, so the pass can answer "covered" for a surface nothing truly overlaps, never
 * the reverse. That bias is the safe one — it withholds an effect rather than letting one hide the game.
 *
 * A ZERO-AREA record is left alone (`coveredAbove` stays false): a `GpuParticles2D` and a playing `SpineSprite`
 * stream no `localRect`, so their record box is a 0x0 anchor at the node origin and their real extent lives in a
 * gsw canvas that grows around it. There is no box to intersect, so the pass has no opinion.
 *
 * …UNLESS a {@link SpineQuadSource} is configured, which is the one thing that can hand a SPINE record a real
 * extent: the DOM overlay knows where the decoded still sits, because it wrote that rect onto the `<img>`. With
 * one, a spine record is measured on THAT box, which is what turns "the cover pass has no opinion about spine"
 * into the selectivity rule A2 is built on. Without one nothing here changes at all.
 */
export function markCoveredOverlays(
  records: OverlayRecord[], spine: SpineQuadSource | null,
  orders: Int32Array, boxes: Float64Array, n: number,
): void {
  if (n === 0) {
    return;
  }
  // Suffix unions, in place, from the back. `coverBoxes[i]` becomes the union of the original [i, n).
  for (let i = n - 2; i >= 0; i--) {
    const at = i * 4;
    const next = at + 4;
    if (boxes[next] < boxes[at]) boxes[at] = boxes[next];
    if (boxes[next + 1] < boxes[at + 1]) boxes[at + 1] = boxes[next + 1];
    if (boxes[next + 2] > boxes[at + 2]) boxes[at + 2] = boxes[next + 2];
    if (boxes[next + 3] > boxes[at + 3]) boxes[at + 3] = boxes[next + 3];
  }
  for (const record of records) {
    const spineBox = spine !== null && record.kind === "spine" ? spine.boxFor(record.id) : null;
    if (spineBox === null && (!(record.w > 0) || !(record.h > 0))) {
      continue;
    }
    // First painted node STRICTLY after this record in paint order.
    let lo = 0;
    let hi = n;
    while (lo < hi) {
      const mid = (lo + hi) >> 1;
      if (orders[mid] > record.order) {
        hi = mid;
      } else {
        lo = mid + 1;
      }
    }
    if (lo >= n) {
      continue; // nothing paints after it — hoisting is exactly right
    }
    const at = lo * 4;
    const box = spineBox === null ? recordAabb(record) : spineAabb(record, spineBox);
    record.coveredAbove =
      boxes[at] < box.maxX &&
      boxes[at + 2] > box.minX &&
      boxes[at + 1] < box.maxY &&
      boxes[at + 3] > box.minY;
  }
}

/**
 * A SPINE record's AABB, from the still's own node-local rect — the same composition `emitSpineQuad` paints and
 * `mountStill` writes onto the element, so the pass measures the pixels that are actually on screen.
 */
function spineAabb(record: OverlayRecord, box: SpineQuadBox): { minX: number; minY: number; maxX: number; maxY: number } {
  const s = box.scale;
  const m = affineMul(record.transform, [s, 0, 0, s, box.tx, box.ty]);
  return boxAabb(m, box.frameW, box.frameH);
}

/** A record's own AABB, from its placement matrix and box — the same four-corner transform the cover boxes use. */
function recordAabb(record: OverlayRecord): { minX: number; minY: number; maxX: number; maxY: number } {
  return boxAabb(record.transform, record.w, record.h);
}

function boxAabb(m: Affine | readonly number[], w: number, h: number): { minX: number; minY: number; maxX: number; maxY: number } {
  let minX = Infinity;
  let minY = Infinity;
  let maxX = -Infinity;
  let maxY = -Infinity;
  for (let i = 0; i < 4; i++) {
    const lx = i === 1 || i === 3 ? w : 0;
    const ly = i >= 2 ? h : 0;
    const px = m[0] * lx + m[2] * ly + m[4];
    const py = m[1] * lx + m[3] * ly + m[5];
    if (px < minX) minX = px;
    if (px > maxX) maxX = px;
    if (py < minY) minY = py;
    if (py > maxY) maxY = py;
  }
  return { minX, minY, maxX, maxY };
}

/**
 * Is this node's own paint a STAGE-SPANNING OPAQUE FILL — the thing a dialog puts between the game and itself?
 *
 * `mirrorRenderer.coverAbove`'s predicate, with two of its steps already done by the walk: the composed alpha is
 * `ownOpacity` (that function recomputes it up the ancestor chain) and the pose is the DRAWN one. `deckview`
 * carries ten of these at `#000000d9`, which is why the threshold is 0.7 rather than 1 — the game dims what is
 * behind a sheet rather than replacing it, and the mirror must read that as a cover all the same.
 *
 * `renderW` IS THE WIDTH THE SHEET IS PAINTED AT, which on a widened stage is not `localRect.width`. A dialog's
 * backdrop is a 0/1-anchored Control, so the spread's anchor algebra STRETCHES it — 1920 authored, 2520 drawn at
 * F = 1.3125 — and every one of the three consumers that puts pixels on screen (`emitNodePaint`, the cover pass's
 * box, the overlay clip) reads `renderWidthOverride`. This test read the authored number instead, decided a sheet
 * covering the whole stage covered 1920 of 2520, and answered -1: no backstop at all, at exactly the viewport
 * where the user reported combat labels painting over a dialog.
 *
 * WHAT MUST STAY REFUSED, and it is the reason this is a parameter rather than a `× spreadFactor`. A 0/0-anchored
 * sheet that already fills its frame takes the RE-CENTRING branch (`spreadLayout`'s `fullCanvas`): it is shifted
 * by half the widening and NOT widened, so at 2520 it genuinely covers [300, 2220] and leaves 300 px of game
 * visible down each side. Reading the spread off the factor would call that a cover; reading it off the width the
 * sheet is actually drawn at correctly does not — and a false positive here HIDES dialog text, which is a worse
 * failure than the one being fixed.
 */
export function isStageBackstop(
  node: MirrorNode,
  ownOpacity: number,
  g: Affine,
  designW: number,
  renderW: number | undefined
): boolean {
  const lr = node.localRect;
  if (!node.fillColor || node.shaderId != null || !lr) {
    return false;
  }
  if (ownOpacity * node.fillColor.a < BACKSTOP_COVER_MIN_ALPHA) {
    return false;
  }
  if (Math.abs(g[1]) > 1e-4 || Math.abs(g[2]) > 1e-4 || g[0] <= 0 || g[3] <= 0) {
    return false; // rotated / skewed / mirrored: not a stage-spanning rectangle
  }
  // `placedBoxAabbInto`'s rule, two lines below at the call site — one width answer for paint, cover and this.
  const width = renderW !== undefined && renderW > 0 ? renderW : lr.width;
  const x0 = g[4] + g[0] * lr.x;
  const y0 = g[5] + g[3] * lr.y;
  return (
    x0 <= COVER_EDGE_EPS &&
    y0 <= COVER_EDGE_EPS &&
    x0 + width * g[0] >= designW - COVER_EDGE_EPS &&
    y0 + lr.height * g[3] >= MIRROR_DESIGN_HEIGHT - COVER_EDGE_EPS
  );
}

/** `mirrorRenderer.BACKSTOP_COVER_MIN_ALPHA` / `COVER_EDGE_EPS`, restated for the reason `isStageBackstop` is. */
const BACKSTOP_COVER_MIN_ALPHA = 0.7;
const COVER_EDGE_EPS = 1;
/**
 * How close to black a sheet's fill must be for a covered surface to be DIMMED rather than dropped.
 *
 * The compositing behind {@link DrawListBuild.backstopBlack}: the game draws `result = under·(1 − a) + a·C`. CSS
 * `opacity` can express the first term and has no way at all to express the second, so a sheet with any colour in
 * it is not dimmable — it would come out as a faded label with the sheet's own wash missing. A BLACK sheet makes
 * `a·C` zero and the two agree exactly, which is why this is a threshold on the colour and not on the alpha. One
 * 8-bit step is the tolerance: `#000000d9` is the whole observed population.
 */
export const BACKSTOP_BLACK_EPS = 1 / 255;
