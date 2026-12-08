// Rigid label enlargement from the mirror's readability table. Label leaves compose under
// view-scale widgets and hover-tip roots, which own different item ids.

import type { Affine2D, ExtensionFrame, ItemMeta, ItemQuery, OverrideTable, Rect, RenderStreamExtension } from "@scenewire/render-stream-client";
import { ITEM_ROW_STRIDE, queryEpoch, queryItemRows } from "@scenewire/render-stream-client/extensions";

import {
  resolveTextScaleClasses,
  resolveTextScaleDecls,
  ruleSpecificity,
  STREAM_TEXT_FACTOR_OVERRIDES,
  streamTextScaleOf,
  TEXT_SCALE_CLASS_PREFIX,
  TEXT_SCALE_RULES
} from "@/mirror/textScaleRules";
import { RS_GROUP_HOVER_TIP, VIEW_SCALE_GROUPS } from "@/stream-ext/groups";
import { resolveStreamViewScale } from "@/stream-ext/viewScale";

export type TextPivot = "left" | "center" | "right";

// Item metadata has no label alignment. These edge anchors come from recorded mirror label
// alignment; unlisted labels use the centre. Rigid card-description/type transforms already
// use the centre in the old table, regardless of the text's alignment.
const STREAM_TEXT_PIVOT: Readonly<Record<string, TextPivot>> = {
  "hovertip-description": "left",
  "topbar-hp": "left",
  "topbar-gold": "left",
  "topbar-floor": "left",
  "topbar-timer": "left",
  "topbar-deck-count": "right",
  "star-counter": "left",
  "intent-value": "left",
  "relic-amount": "right"
};

export interface StreamTextScale {
  readonly key: string;
  readonly factor: number;
  readonly pivot: TextPivot;
}

export interface ScaledTextLabel extends StreamTextScale {
  readonly id: number;
}

export type TextScaleDebug = () => readonly ScaledTextLabel[];
const rulesByClass = new Map(TEXT_SCALE_RULES.map((r) => [TEXT_SCALE_CLASS_PREFIX + r.key, r]));
const rewardWidthFactors = new Map(["rewards-screen-label", "reward-button-label"].map((key) => {
  const padding = rulesByClass.get(TEXT_SCALE_CLASS_PREFIX + key)!.self!["padding-right"];
  // Read the old rule's right padding so its centring and the stream's cannot drift.
  return [key, 1 - Number.parseFloat(padding) / 100];
}));

export function resolveStreamTextScale(item: ItemMeta): StreamTextScale | null {
  // Never compete for a widget/root id owned by view-scale or hover-tips, even if a malformed
  // identity matches a label. Their ancestors' overrides will compose with ours normally.
  if (!item.node || item.groups.includes(RS_GROUP_HOVER_TIP) ||
      VIEW_SCALE_GROUPS.some((g) => item.groups.includes(g)) || resolveStreamViewScale(item) !== null) return null;
  const path = item.path === "." ? "" : (item.path ?? null);
  const scene = item.scene ?? null;
  const classes = resolveTextScaleClasses(scene, path);
  if (classes.length === 0) return null;
  // Match the old declaration cascade, including the multiplayer health-bar override.
  const matched = classes.map((c) => rulesByClass.get(c)!).sort((a, b) => ruleSpecificity(a) - ruleSpecificity(b));
  const key = matched[matched.length - 1].key;
  const factor = STREAM_TEXT_FACTOR_OVERRIDES[key] ?? streamTextScaleOf(resolveTextScaleDecls(scene, path));
  return { key, factor, pivot: STREAM_TEXT_PIVOT[key] ?? "center" };
}

/** Edge anchors only apply to unrotated, unskewed labels; a rotated AABB loses that edge. */
export function streamTextPivot(box: Rect, pivot: TextPivot, transform: Affine2D | null): { x: number; y: number } {
  const unrotated = transform !== null && transform[0] > 0 && transform[3] > 0 &&
    Math.abs(transform[1]) < 1e-6 && Math.abs(transform[2]) < 1e-6;
  return { x: textPivotX(box.x, box.w, pivot, unrotated), y: box.y + box.h / 2 };
}

function textPivotX(x: number, width: number, pivot: TextPivot, unrotated: boolean): number {
  return !unrotated || pivot === "center" ? x + width / 2 : pivot === "left" ? x : x + width;
}

function readRewardTextArea(
  query: ItemQuery, labelId: number, parent: number, widthFactor: number, out: { x: number; w: number }
): boolean {
  const xf = query.transform(parent);
  if (!xf || xf[0] <= 0 || xf[3] <= 0 || Math.abs(xf[1]) > 1e-6 || Math.abs(xf[2]) > 1e-6) return false;
  // Centre inside the Label's laid-out box, independent of ink width and overhanging row art.
  // A zero-sized box measures nothing, so it takes the painted-bounds fallback below.
  const control = query.controlRect(labelId);
  let box = control && control.w > 0 && control.h > 0 ? control : query.rect(parent);
  let x: number;
  let width: number;
  if (box) {
    x = box.x;
    width = box.w;
  } else {
    // An undrawn container has no command rect. Its origin and the row's painted bounds
    // still delimit the space to the right of the icon, without using a measured ink width.
    const row = query.parent(parent);
    box = row === null ? null : query.rect(row) ?? query.subtreeRect(row);
    if (!box) return false;
    x = Math.max(box.x, xf[4]);
    width = box.x + box.w - x;
  }
  if (width <= 0 || box.h <= 0) return false;
  out.x = x;
  out.w = width * widthFactor;
  return true;
}

interface LabelInputs {
  row: number;
  scale: StreamTextScale;
  parentTransform: Float64Array;
  appliedScale: number;
  appliedX: number;
  appliedY: number;
}

function sameScale(a: StreamTextScale, b: StreamTextScale): boolean {
  return a.key === b.key && a.factor === b.factor && a.pivot === b.pivot;
}

function canDrawLabel(rows: Float64Array, row: number): boolean {
  // The batch row holds visibility at 1 and [hasRect, x, y, w, h] from 9 onward.
  return rows[row + 1] !== 0 && rows[row + 9] !== 0 && rows[row + 12] > 0 && rows[row + 13] > 0;
}

function sameRow(rows: Float64Array, row: number, lastRows: Float64Array, lastRow: number): boolean {
  for (let i = 0; i < ITEM_ROW_STRIDE; i++) {
    if (rows[row + i] !== lastRows[lastRow + i]) return false;
  }
  return true;
}

function sameParentTransform(xf: Affine2D, prev: Float64Array): boolean {
  return xf[0] === prev[0] && xf[1] === prev[1] && xf[2] === prev[2] &&
    xf[3] === prev[3] && xf[4] === prev[4] && xf[5] === prev[5];
}

function overrideMatches(xf: Affine2D | undefined, s: number, x: number, y: number): boolean {
  return xf !== undefined && xf[0] === s && xf[1] === 0 && xf[2] === 0 && xf[3] === s && xf[4] === x && xf[5] === y;
}

export function createTextScaleExtension(installDebug?: (debug: TextScaleDebug) => () => void): RenderStreamExtension {
  const desired = new Map<number, StreamTextScale>();
  const applied = new Map<number, ScaledTextLabel>();
  const inputs = new Map<number, LabelInputs>();
  const parents = new Map<number, { generation: number; transform: Affine2D }>();
  let generation = 0;
  let ids = new Float64Array(0);
  let rowsBuf = new Float64Array(0);
  let lastRows = new Float64Array(0);
  const redrawId = new Float64Array(1);
  const redrawRow = new Float64Array(ITEM_ROW_STRIDE);
  const rewardArea = { x: 0, w: 0 };
  let dirty = true;
  let recheckOverrides = false;
  let lastEpoch: number | null = null;
  let overrides: OverrideTable | null = null;
  let removeDebug: (() => void) | undefined;
  const debug = (): readonly ScaledTextLabel[] => [...applied.values()]
    .filter((label) => overrides?.get(label.id) != null);

  function effectiveParent(table: OverrideTable, parent: number): Affine2D {
    const cached = parents.get(parent);
    if (cached?.generation === generation) return cached.transform;
    const transform = table.effective(parent);
    if (cached) {
      cached.generation = generation;
      cached.transform = transform;
    } else parents.set(parent, { generation, transform });
    return transform;
  }

  function updateLabel(
    frame: ExtensionFrame, id: number, scale: StreamTextScale, last: LabelInputs, rows: Float64Array, row: number,
    xf: Affine2D | null, rewardWidthFactor: number | undefined
  ): void {
    if (!canDrawLabel(rows, row)) {
      if (applied.delete(id)) frame.overrides.clear(id);
      return;
    }
    const width = rows[row + 12];
    const unrotated = rows[row + 2] !== 0 && rows[row + 3] > 0 && rows[row + 6] > 0 &&
      Math.abs(rows[row + 4]) < 1e-6 && Math.abs(rows[row + 5]) < 1e-6;
    let pivotX = textPivotX(rows[row + 10], width, scale.pivot, unrotated);
    let pivotY = rows[row + 11] + rows[row + 13] / 2;
    const parent = rows[row];
    const hasArea = rewardWidthFactor !== undefined && parent >= 0 &&
      readRewardTextArea(frame.query, id, parent, rewardWidthFactor, rewardArea);
    // Cap reward enlargement uniformly; labels wider than the area at game size
    // overflow to the right so their left edge stays clear of the icon.
    const s = hasArea ? Math.min(scale.factor, Math.max(1, rewardArea.w / width)) : scale.factor;
    let offsetX = hasArea ? rewardArea.x + Math.max(rewardArea.w, s * width) / 2 - pivotX : 0;
    let offsetY = 0;
    if (xf !== null) {
      // Ancestor overrides act first. Keep the anchor fixed where they now display it.
      const x = pivotX;
      pivotX = xf[0] * x + xf[2] * pivotY + xf[4];
      pivotY = xf[1] * x + xf[3] * pivotY + xf[5];
      // Translation is a vector: map it without the ancestor's origin.
      offsetY = xf[1] * offsetX;
      offsetX *= xf[0];
    }
    const x = pivotX - s * pivotX + offsetX;
    const y = pivotY - s * pivotY + offsetY;
    const label = applied.get(id);
    // This extension owns the label's entry. Re-read the table on first use or when the
    // settings gate may have cleared it, since get() creates an object for an existing entry.
    const changed = label && last.row >= 0 && !recheckOverrides
      ? s !== last.appliedScale || x !== last.appliedX || y !== last.appliedY
      : !overrideMatches(frame.overrides.get(id)?.transform, s, x, y);
    if (changed) {
      if (hasArea) frame.overrides.set(id, { transform: [s, 0, 0, s, x, y] });
      else frame.overrides.scaleAbout(id, s, s, pivotX, pivotY);
    }
    if (!label || !sameScale(label, scale)) applied.set(id, { id, ...scale });
    last.appliedScale = s;
    last.appliedX = x;
    last.appliedY = y;
    if (xf !== null) last.parentTransform.set(xf);
  }

  function rebuildIds(table: OverrideTable): void {
    for (const id of applied.keys()) {
      if (!desired.has(id)) { table.clear(id); applied.delete(id); }
    }
    for (const id of inputs.keys()) {
      if (!desired.has(id)) inputs.delete(id);
    }
    if (ids.length !== desired.size) ids = new Float64Array(desired.size);
    let i = 0;
    for (const id of desired.keys()) ids[i++] = id;
    const length = ids.length * ITEM_ROW_STRIDE;
    if (rowsBuf.length !== length) rowsBuf = new Float64Array(length);
  }

  return {
    id: "couchcoop.textScale",
    wants: { fields: ["scene", "path"], groups: [...VIEW_SCALE_GROUPS, RS_GROUP_HOVER_TIP] },
    onSession() {
      desired.clear();
      applied.clear();
      inputs.clear();
      parents.clear();
      dirty = true;
      recheckOverrides = false;
      overrides = null;
      removeDebug = installDebug?.(debug);
    },
    onItemMeta(batch) {
      if (batch.form === "full") desired.clear();
      // The settings gate sends an empty delta when re-enabled after clearing its writes.
      else if (batch.items.length === 0) recheckOverrides = true;
      for (const item of batch.items) {
        const scale = resolveStreamTextScale(item);
        if (scale === null || scale.factor === 1) desired.delete(item.id);
        else desired.set(item.id, scale);
      }
      dirty = true;
    },
    onItemsRemoved(ids) {
      for (const id of ids) {
        desired.delete(id);
        inputs.delete(id);
      }
      dirty = true;
    },
    beforeDraw(frame) {
      overrides = frame.overrides;
      const epoch = queryEpoch(frame.query);
      generation++;
      if (!dirty && epoch !== null && epoch === lastEpoch) {
        // An input-driven ancestor can move even when the host's item queries are unchanged.
        for (let i = 0; i < ids.length; i++) {
          const id = ids[i];
          const row = i * ITEM_ROW_STRIDE;
          const parent = lastRows[row];
          if (parent < 0 || !canDrawLabel(lastRows, row)) continue;
          const last = inputs.get(id)!;
          const xf = effectiveParent(frame.overrides, parent);
          if (sameParentTransform(xf, last.parentTransform)) continue;
          redrawId[0] = id;
          queryItemRows(frame.query, redrawId, redrawRow);
          updateLabel(frame, id, last.scale, last, redrawRow, 0, xf, rewardWidthFactors.get(last.scale.key));
        }
        return;
      }

      if (dirty) rebuildIds(frame.overrides);
      if (ids.length !== 0) queryItemRows(frame.query, ids, rowsBuf);
      for (let i = 0; i < ids.length; i++) {
        const id = ids[i];
        const row = i * ITEM_ROW_STRIDE;
        const scale = desired.get(id)!;
        let last = inputs.get(id);
        if (last === undefined) {
          last = { row: -1, scale, parentTransform: new Float64Array(6), appliedScale: 0, appliedX: 0, appliedY: 0 };
          inputs.set(id, last);
        }
        const parent = rowsBuf[row];
        const xf = parent >= 0 && canDrawLabel(rowsBuf, row) ? effectiveParent(frame.overrides, parent) : null;
        const rewardWidthFactor = rewardWidthFactors.get(scale.key);
        // Reward placement also depends on the Control and ancestor boxes, outside this row.
        if (last.row < 0 || recheckOverrides || rewardWidthFactor !== undefined || (dirty && !sameScale(last.scale, scale)) ||
            !sameRow(rowsBuf, row, lastRows, last.row) || (xf !== null && !sameParentTransform(xf, last.parentTransform))) {
          updateLabel(frame, id, scale, last, rowsBuf, row, xf, rewardWidthFactor);
        }
        last.row = row;
        last.scale = scale;
      }
      if (lastRows.length !== rowsBuf.length) lastRows = new Float64Array(rowsBuf.length);
      lastRows.set(rowsBuf);
      // Reparenting and scene changes can retire ids without growing the current label list.
      if (parents.size > ids.length * 2) {
        for (const parent of parents.keys()) {
          if (parents.get(parent)!.generation !== generation) parents.delete(parent);
        }
      }
      lastEpoch = epoch;
      dirty = false;
      recheckOverrides = false;
    },
    dispose() {
      desired.clear();
      applied.clear();
      inputs.clear();
      parents.clear();
      overrides = null;
      removeDebug?.();
      removeDebug = undefined;
    }
  };
}
