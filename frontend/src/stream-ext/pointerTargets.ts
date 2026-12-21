// Resolve host-picked Controls to pointer targets, retaining couch role groups for the fallback climb.
// Host mouse filters select Godot tree order in GSW; couch makes no filter or pick-order statements.

import type { ItemMeta, ItemQuery } from "@scenewire/render-stream-client";
import type { SplitExtension } from "@scenewire/render-stream-client/worker-entry";

import {
  POINTER_TARGET_GROUPS,
  RS_GROUP_CARD_REWARD_CARD,
  RS_GROUP_EVENT_OPTION,
  RS_GROUP_HAND_HOLDER,
  RS_GROUP_REST_SITE,
  RS_GROUP_SHOP_ITEM,
  RS_GROUP_TREASURE_RELIC
} from "@/stream-ext/groups";
import {
  CARD_GRID_SELECTION_SCREEN_TYPE,
  CRYSTAL_SPHERE_CELL_TYPE,
  DECK_CARD_SELECT_SCREEN_TYPE,
  ECHO_CONTAINER,
  MULTIPLAYER_PLAYER_STATE_SCENE_FILE,
  PROCEED_BUTTON_SCENE_FILE_SUFFIX,
  TOUCH_TARGET_TYPES,
  isBlockingButtonType,
  isScrollbarBlockType
} from "@/mirror/renderer/interactionPolicy";
import type { RewardFocusSnapshot } from "@/mirror/renderer/contracts";

/** How deep the identity climb reads (a card art's child → card → holder is a few steps). */
const MAX_CLIMB = 16;

/** The roles the climb stops at. */
const ROLE_GROUPS: readonly string[] = [
  RS_GROUP_HAND_HOLDER,
  RS_GROUP_CARD_REWARD_CARD,
  RS_GROUP_TREASURE_RELIC,
  RS_GROUP_EVENT_OPTION,
  RS_GROUP_SHOP_ITEM,
  RS_GROUP_REST_SITE
];

export const POINTER_TARGETS_ID = "couchcoop.pointerTargets";

export interface PointerTargetModule {
  readonly extension: SplitExtension;
  /** Couch's identity climb: the item a hit stands for, or null for "no target". */
  climb(hit: number, query: ItemQuery): number | null;
  /** The hover-first widget owning a hit, rather than the leaf Control that accepts its input. */
  touchTargetFor(hit: number): number | null;
  isCrystalSphereCell(hit: number): boolean;
  subscribeRewardFocus(listener: (snapshot: RewardFocusSnapshot) => void): () => void;
  isEndTurn(hit: number): boolean;
}

export interface PointerTargetHit {
  readonly touchTarget: number | null;
  readonly endTurn: boolean;
  readonly crystalSphereCell?: true;
}

function typeLeaf(value: string | null | undefined): string {
  return value?.replace(/\.cs$/, "").split(/[/.+]/).pop() ?? "";
}

/** The last `/`-separated segment of an item path ("" for none). */
export function pathLeaf(path: string | null | undefined): string {
  if (!path) return "";
  const i = path.lastIndexOf("/");
  return i < 0 ? path : path.slice(i + 1);
}

const EMPTY_ITEM_TYPES = Object.freeze(["", ""]);
// The receiver replaces the meta object when new metadata arrives for an item.
const itemTypesByMeta = new WeakMap<ItemMeta, readonly string[]>();

export function itemTypes(meta: ItemMeta | null | undefined): readonly string[] {
  if (meta == null) return EMPTY_ITEM_TYPES;
  let types = itemTypesByMeta.get(meta);
  if (types === undefined) {
    types = Object.freeze([typeLeaf(meta.class), typeLeaf(meta.script)]);
    itemTypesByMeta.set(meta, types);
  }
  return types;
}

/** Whether the hit belongs to a copied preview/inspect card rather than an interactive choice. */
export function isCopiedItem(hit: number, query: ItemQuery): boolean {
  let cur: number | null = hit;
  for (let depth = 0; cur !== null && depth < MAX_CLIMB; depth++) {
    if (itemTypes(query.meta(cur)).some((type) => ECHO_CONTAINER.test(type))) return true;
    cur = query.parent(cur);
  }
  return false;
}

export function isCardSelection(meta: ItemMeta | null): boolean {
  return itemTypes(meta).some((type) => type === CARD_GRID_SELECTION_SCREEN_TYPE || type === DECK_CARD_SELECT_SCREEN_TYPE);
}

/** The same hover-first families as the node mirror, resolved through streamed identity. */
export function touchTargetFor(hit: number, query: ItemQuery, loneEventOption = false): number | null {
  if (isCopiedItem(hit, query)) return null;
  let cur: number | null = hit;
  let target: number | null = null;
  for (let depth = 0; cur !== null && depth < MAX_CLIMB; depth++) {
    const meta = query.meta(cur);
    if (isCardSelection(meta) && query.visible(cur)) return null;
    if (target === null) {
      if (meta?.scene?.endsWith(PROCEED_BUTTON_SCENE_FILE_SUFFIX)) return null;
      const leaves = itemTypes(meta);
      if (loneEventOption && (leaves.includes("NEventOptionButton") || meta?.groups.includes(RS_GROUP_EVENT_OPTION))) return null;
      if (leaves.includes(CRYSTAL_SPHERE_CELL_TYPE)) {
        // The stream picker already used the Control box. Only accept the picked cell itself, and honor live Ignore.
        if (cur !== hit || !query.visible(cur) || (meta?.mouseFilter !== "stop" && meta?.mouseFilter !== "pass")) return null;
        target = cur;
      } else if (leaves.some((type) => TOUCH_TARGET_TYPES.has(type)) || hasRole(meta)) target = cur;
      else if (meta?.scene === MULTIPLAYER_PLAYER_STATE_SCENE_FILE && meta.path === ".") target = cur;
      else if (leaves.some((type) => isBlockingButtonType(type) || isScrollbarBlockType(type))) return null;
    }
    cur = query.parent(cur);
  }
  if (target !== null) return target;
  // A reward holder's picked Hitbox is beside its card, rather than inside it. Never guess among multiple cards.
  const parent = query.parent(hit);
  if (parent === null) return null;
  let card: number | null = null;
  for (const sibling of query.children(parent)) {
    if (!query.meta(sibling)?.groups.includes(RS_GROUP_CARD_REWARD_CARD)) continue;
    if (card !== null) return null;
    card = sibling;
  }
  return card;
}

function hasRole(meta: ItemMeta | null): boolean {
  if (meta === null) return false;
  for (const g of meta.groups) if (ROLE_GROUPS.includes(g)) return true;
  return false;
}

/** The climb, pure over the query (the module's index is the query's own `meta`). */
export function climbToTarget(hit: number, query: ItemQuery): number | null {
  const hitMeta = query.meta(hit);
  if (hitMeta?.mouseFilter === "stop" || hitMeta?.mouseFilter === "pass") {
    return hasIdentity(hitMeta) ? hit : null;
  }
  let cur: number | null = hit;
  let firstNode: number | null = null;
  for (let depth = 0; cur !== null && depth < MAX_CLIMB; depth++) {
    const meta = query.meta(cur);
    if (hasRole(meta)) return cur;
    if (firstNode === null && meta?.node === true) firstNode = cur;
    cur = query.parent(cur);
  }
  if (firstNode === null) return null;
  return hasIdentity(query.meta(firstNode)) ? firstNode : null;
}

function hasIdentity(meta: ItemMeta | null): boolean {
  return Boolean(meta?.instanceId || (meta?.scene && meta.path));
}

/** Prefer the row's Hitbox, then its own Control, then another interactive descendant. */
function rewardCenter(id: number, query: ItemQuery): { x: number; y: number } | null {
  let center: { x: number; y: number } | null = null;
  let bestRank = Infinity;
  const visit = (item: number, depth: number): void => {
    if (depth >= MAX_CLIMB || !query.visible(item)) return;
    const meta = query.meta(item);
    const hitbox = meta?.path?.split("/").pop() === "Hitbox";
    if (hitbox || item === id || meta?.mouseFilter === "stop" || meta?.mouseFilter === "pass") {
      const box = query.rect(item);
      const rank = hitbox ? 0 : item === id ? 1 : 2;
      if (box !== null && box.w > 0 && box.h > 0 && rank < bestRank) {
        const x = box.x + box.w / 2;
        const y = box.y + box.h / 2;
        if (Number.isFinite(x) && Number.isFinite(y)) {
          center = { x, y };
          bestRank = rank;
        }
      }
    }
    for (const child of query.children(item)) visit(child, depth + 1);
  };
  visit(id, 0);
  return center;
}

function isEndTurn(hit: number, query: ItemQuery): boolean {
  let cur: number | null = hit;
  for (let depth = 0; cur !== null && depth < MAX_CLIMB; depth++) {
    const meta = query.meta(cur);
    if (meta?.scene?.endsWith("end_turn_button.tscn") || itemTypes(meta).includes("NEndTurnButton")) return true;
    cur = query.parent(cur);
  }
  return false;
}

function sameRewardFocus(a: RewardFocusSnapshot, b: RewardFocusSnapshot): boolean {
  return a === b || (a.screenId === b.screenId && a.rows.length === b.rows.length && a.rows.every((row, i) => {
    const other = b.rows[i];
    return row.id === other.id && row.focused === other.focused && row.covered === other.covered &&
      row.gameCenter?.x === other.gameCenter?.x && row.gameCenter?.y === other.gameCenter?.y;
  }));
}

export function createPointerTargetModule(): PointerTargetModule {
  let query: ItemQuery | null = null;
  const eventOptions = new Set<number>();
  const rewardItems = new Map<number, "screen" | "row">();
  const rewardListeners = new Set<(snapshot: RewardFocusSnapshot) => void>();
  let rewardSnapshot: RewardFocusSnapshot = { screenId: null, rows: [] };
  let published: RewardFocusSnapshot | undefined;
  let rewardSeq: number | null = null;
  let loneEventOption = false;
  const extension: SplitExtension = {
    id: POINTER_TARGETS_ID,
    wants: { fields: ["scene", "path", "instance_id", "mouse_filter", "class", "script"], groups: [...POINTER_TARGET_GROUPS] },
    onSession() { published = undefined; },
    annotateHit(item, q): PointerTargetHit | null {
      const touchTarget = touchTargetFor(item, q, loneEventOption);
      const endTurn = isEndTurn(item, q);
      if (touchTarget === item && itemTypes(q.meta(item)).includes(CRYSTAL_SPHERE_CELL_TYPE)) {
        return { touchTarget, endTurn, crystalSphereCell: true };
      }
      return touchTarget === null && !endTurn ? null : { touchTarget, endTurn };
    },
    publish() {
      if (published && sameRewardFocus(published, rewardSnapshot)) return;
      published = rewardSnapshot;
      return published;
    },
    onItemMeta(batch) {
      if (batch.form === "full") { eventOptions.clear(); rewardItems.clear(); rewardSeq = null; }
      for (const meta of batch.items) {
        if (meta.groups.includes(RS_GROUP_EVENT_OPTION) || itemTypes(meta).includes("NEventOptionButton")) eventOptions.add(meta.id);
        else eventOptions.delete(meta.id);
        const types = itemTypes(meta);
        if (types.includes("NRewardsScreen")) rewardItems.set(meta.id, "screen");
        else if (types.includes("NRewardButton")) rewardItems.set(meta.id, "row");
        else rewardItems.delete(meta.id);
      }
    },
    onItemsRemoved: (ids) => { for (const id of ids) { eventOptions.delete(id); rewardItems.delete(id); } },
    beforeDraw: (frame) => {
      query = frame.query;
      let visibleOptions = 0;
      for (const id of eventOptions) if (query.visible(id)) visibleOptions++;
      loneEventOption = visibleOptions === 1;
      // Reward focus follows accepted scene transactions, not extension redraws or a game-state poll.
      if (frame.seq === null || frame.seq === rewardSeq) return;
      rewardSeq = frame.seq;
      const screen = [...rewardItems].find(([id, role]) => role === "screen" && frame.query.visible(id))?.[0];
      const rows: RewardFocusSnapshot["rows"] = [];
      const visit = (id: number, depth: number): void => {
        if (depth >= MAX_CLIMB || !frame.query.visible(id)) return;
        if (rewardItems.get(id) === "row") {
          const gameCenter = rewardCenter(id, frame.query);
          let covered = false;
          if (gameCenter !== null) {
            const [a, b, c, d, tx, ty] = frame.overrides.effective(id);
            const top = frame.query.hitTest(a * gameCenter.x + c * gameCenter.y + tx, b * gameCenter.x + d * gameCenter.y + ty);
            covered = top !== null && touchTargetFor(top, frame.query) !== id;
          }
          rows.push({ id: String(id), focused: false, covered, gameCenter });
          return;
        }
        for (const child of frame.query.children(id)) visit(child, depth + 1);
      };
      if (screen !== undefined) visit(screen, 0);
      rewardSnapshot = { screenId: screen === undefined ? null : String(screen), rows };
      for (const listener of rewardListeners) listener(rewardSnapshot);
    },
    dispose: () => { query = null; eventOptions.clear(); rewardItems.clear(); rewardListeners.clear(); }
  };

  return {
    extension,
    climb: climbToTarget,
    subscribeRewardFocus(listener) {
      rewardListeners.add(listener);
      listener(rewardSnapshot);
      return () => { rewardListeners.delete(listener); };
    },
    touchTargetFor: (hit) => query === null ? null : touchTargetFor(hit, query, loneEventOption),
    isCrystalSphereCell: (hit) => itemTypes(query?.meta(hit)).includes(CRYSTAL_SPHERE_CELL_TYPE),
    isEndTurn: (hit) => query !== null && isEndTurn(hit, query)
  };
}
