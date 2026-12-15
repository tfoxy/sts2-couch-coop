import { describe, expect, it, vi } from "vitest";

import type { Affine2D, ExtensionFrame, ExtensionSession, ItemMeta, ItemQuery, OverrideTable, OverrideValues } from "@scenewire/render-stream-client";
import type { SplitExtension } from "@scenewire/render-stream-client/worker-entry";

import { createMirrorSettings } from "@/mirror/mirrorSettings";
import { HELD_CARD_DRAG_LIFT_PX } from "@/mirror/raise/constants";
import { buildStreamExtensions } from "@/stream-ext/extensions";
import { RS_GROUP_HAND_CONTAINER, RS_GROUP_HAND_HOLDER, RS_GROUP_HAND_ROOT, RS_GROUP_SHOP_ITEM } from "@/stream-ext/groups";
import { settingGated } from "@/stream-ext/settingGated";

const rows: ItemMeta[] = [
  { id: 1, groups: [RS_GROUP_HAND_ROOT], path: "Hand" },
  { id: 2, groups: [RS_GROUP_HAND_CONTAINER], path: "Container" },
  { id: 3, groups: [RS_GROUP_HAND_HOLDER], path: "Holder" },
  { id: 4, groups: [], path: "." },
  { id: 5, groups: [RS_GROUP_SHOP_ITEM], path: "Item" },
  { id: 6, groups: [], path: ".", scene: "res://scenes/combat/draw_pile.tscn" }
].map((row) => ({ node: true, meta: {}, ...row }));

function fixture(frameOfSeq?: (seq: number) => number | undefined) {
  const settings = createMirrorSettings(undefined, "", { storage: null });
  settings.raiseHandCards = settings.raiseHeldCard = settings.uiScaling = settings.confirmTap = false;
  const built = buildStreamExtensions({ settings, presentationWidth: 1920, interactive: true, frameOfSeq });
  const parents: Record<number, number> = { 2: 1, 3: 2, 4: 3 };
  const parent = (id: number) => parents[id] ?? null;
  const query: ItemQuery = {
    parent: vi.fn(parent),
    children: vi.fn((id) => Uint32Array.from(rows.filter((row) => parent(row.id) === id).map((row) => row.id))),
    transform: vi.fn((id) => [1, 0, 0, 1, 0, id === 3 ? 941 : 1000] as Affine2D),
    rect: vi.fn(() => ({ x: 80, y: 900, w: 80, h: 80 })),
    controlRect: vi.fn(() => null),
    subtreeRect: vi.fn(() => ({ x: 80, y: 900, w: 80, h: 80 })),
    visible: vi.fn(() => true),
    meta: vi.fn((id) => rows.find((row) => row.id === id) ?? null),
    hitTest: vi.fn(() => null)
  };
  const values = new Map<number, OverrideValues>();
  const overrides: OverrideTable = {
    set: (id, value) => { values.set(id, value); },
    translate: (id, x, y) => { values.set(id, { transform: [1, 0, 0, 1, x, y] }); },
    scaleAbout: vi.fn(), setGlobal: vi.fn(), freeze: vi.fn(), cache: vi.fn(), invalidateStatic: vi.fn(() => false),
    clear: vi.fn((id) => { values.delete(id); }),
    clearAll: vi.fn(() => values.clear()),
    get: vi.fn(() => null),
    effective: () => [1, 0, 0, 1, 0, 0],
    get size() { return values.size; }
  };
  const requestRedraw = vi.fn();
  const session: ExtensionSession = {
    sessionId: "s", streamId: "s", presentation: null, itemMeta: null, requestRedraw,
    mouseFilter: vi.fn(), pickOrder: vi.fn()
  };
  for (const extension of built.extensions) {
    extension.onSession?.(session);
    extension.onItemMeta?.({ form: "full", items: rows });
  }
  const frame: ExtensionFrame = { seq: 1, now: 0, query, overrides, requestRedraw };
  const dispose = () => built.extensions.forEach((extension) => extension.dispose?.());
  return { settings, built, query, overrides, values, requestRedraw, session, frame, dispose };
}

describe("stream extension live settings", () => {
  it("reacts synchronously to a plain settings control and clears only its own overrides on draw", () => {
    const f = fixture();
    const settings = { enabled: true };
    const listeners = new Set<(enabled: boolean) => void>();
    const control: SplitExtension = {
      id: "couchcoop.settings",
      onControl(patch) {
        const { enabled } = patch as typeof settings;
        if (enabled === settings.enabled) return;
        settings.enabled = enabled;
        for (const listener of listeners) listener(enabled);
      }
    };
    const deactivate = vi.fn();
    const onItemMeta = vi.fn();
    const extension = settingGated({
      id: "gated",
      onItemMeta,
      beforeDraw: ({ overrides }) => overrides.translate(5, 0, -10)
    }, {
      get: () => settings.enabled,
      subscribe(cb) {
        listeners.add(cb);
        return () => { listeners.delete(cb); };
      }
    }, deactivate);
    try {
      extension.onSession?.(f.session);
      f.values.set(999, { visible: false });
      extension.beforeDraw?.(f.frame);
      expect(f.values.get(5)?.transform).toEqual([1, 0, 0, 1, 0, -10]);

      control.onControl?.({ enabled: false });
      expect(deactivate).toHaveBeenCalledTimes(1);
      expect(f.requestRedraw).toHaveBeenCalledTimes(1);
      expect(f.values.has(5)).toBe(true);
      extension.beforeDraw?.(f.frame);
      expect([...f.values.keys()]).toEqual([999]);

      control.onControl?.({ enabled: true });
      expect(onItemMeta).toHaveBeenCalledWith({ form: "delta", items: [] });
      expect(f.requestRedraw).toHaveBeenCalledTimes(2);
      extension.beforeDraw?.(f.frame);
      expect(f.values.has(5)).toBe(true);
    } finally {
      extension.dispose?.();
      f.dispose();
    }
    expect(listeners.size).toBe(0);
  });

  it("keeps the default extension order with client cards off", () => {
    const f = fixture();
    try {
      expect(f.built.extensions.map((extension) => extension.id)).toEqual([
        "couchcoop.raisedHand", "couchcoop.viewScale", "couchcoop.clipAxis", "couchcoop.heldCard", "couchcoop.hoverTips",
        "couchcoop.textScale", "couchcoop.decor", "couchcoop.staticBackground", "couchcoop.confirmTap", "couchcoop.pointerTargets"
      ]);
      expect(f.built.heldCard).not.toBeNull();
      expect(f.built.clientCards).toBeNull();
    } finally {
      f.dispose();
    }
  });

  it("installs client cards after raised hand and stands down held card", () => {
    const f = fixture((seq) => seq);
    try {
      f.settings.raiseHeldCard = true;
      expect(f.built.extensions.map((extension) => extension.id)).toEqual([
        "couchcoop.raisedHand", "couch.clientCards", "couchcoop.viewScale", "couchcoop.clipAxis", "couchcoop.hoverTips",
        "couchcoop.textScale", "couchcoop.decor", "couchcoop.staticBackground", "couchcoop.confirmTap", "couchcoop.pointerTargets"
      ]);
      expect(f.built.clientCards).not.toBeNull();
      expect(f.built.heldCard).toBeNull();
    } finally {
      f.dispose();
    }
  });

  it("also stands down held card on a receive-only stage when client cards are on", () => {
    const settings = createMirrorSettings(undefined, "", { storage: null });
    settings.raiseHandCards = settings.raiseHeldCard = true;
    const built = buildStreamExtensions({ settings, presentationWidth: 1920, frameOfSeq: (seq) => seq });
    try {
      const ids = built.extensions.map((extension) => extension.id);
      expect(ids.slice(0, 2)).toEqual(["couchcoop.raisedHand", "couch.clientCards"]);
      expect(ids).not.toContain("couchcoop.heldCard");
      expect(built.heldCard).toBeNull();
    } finally {
      for (const extension of built.extensions) extension.dispose?.();
    }
  });

  it("redraws and drops the client drag lift when the setting is switched off", () => {
    const f = fixture(seq => seq);
    const extension = f.built.extensions.find(e => e.id === "couch.clientCards")!;
    const cards = f.built.clientCards!;
    f.query.displayedTransform = vi.fn(f.query.transform);
    try {
      const draw = () => extension.beforeDraw!({ ...f.frame, seq: null });
      const lastPose = () => vi.mocked(f.overrides.setGlobal).mock.lastCall?.[1];
      f.settings.raiseHeldCard = true;
      draw();
      cards.down(4, 100, 1000, 0);
      cards.sent("press", "press");
      cards.move(120, 1000, 10);
      cards.setHeld(4, 1000, "drag");
      draw();
      const lifted = lastPose()!;
      expect(lifted[5]).toBe(1000 - HELD_CARD_DRAG_LIFT_PX);

      f.requestRedraw.mockClear();
      f.settings.raiseHeldCard = false;
      expect(f.requestRedraw).toHaveBeenCalledOnce();
      draw();
      expect(lastPose()).toEqual([1, 0, 0, 1, 20, 1000]);
      f.settings.raiseHeldCard = true;
      draw();
      expect(lastPose()).toEqual([1, 0, 0, 1, 20, 1000]);
    } finally {
      f.dispose();
    }
    f.requestRedraw.mockClear();
    f.settings.raiseHeldCard = false;
    expect(f.requestRedraw).not.toHaveBeenCalled();
  });

  it.each([
    ["raiseHandCards", "couchcoop.raisedHand", 3],
    ["uiScaling", "couchcoop.viewScale", 6],
    ["raiseHeldCard", "couchcoop.heldCard", 4],
    ["confirmTap", "couchcoop.confirmTap", null]
  ] as const)("clears %s on disable, skips scene queries while off, and enables without a transaction", (key, id, target) => {
    const f = fixture();
    try {
      const extension = f.built.extensions.find((e) => e.id === id)!;
      extension.beforeDraw!(f.frame);
      for (const fn of Object.values(f.query)) expect(fn).not.toHaveBeenCalled();
      f.settings[key] = true;
      expect(f.requestRedraw).toHaveBeenCalled();
      extension.beforeDraw!(f.frame);
      if (key === "raiseHeldCard") {
        f.built.heldCard!.setHeld(4, 1000, "peek");
        extension.beforeDraw!(f.frame);
      } else if (key === "confirmTap") {
        f.built.confirmTap!.show(5, "shop");
        expect(f.built.confirmTap!.state.targetId).toBe(5);
      }
      if (target !== null) expect(f.values.has(target)).toBe(true);
      if (key === "raiseHandCards") expect(f.values.get(3)?.transform).toEqual([1, 0, 0, 1, 0, -119]);
      // Other modules' entries survive. clearAll() would erase these too.
      f.values.set(999, { visible: false });
      f.settings[key] = false;
      if (key === "confirmTap") expect(f.built.confirmTap!.state.targetId).toBeNull();
      for (const fn of Object.values(f.query)) vi.mocked(fn).mockClear();
      extension.beforeDraw!(f.frame);
      extension.beforeDraw!({ ...f.frame, seq: 2 });
      expect([...f.values.keys()]).toEqual([999]);
      for (const fn of Object.values(f.query)) expect(fn).not.toHaveBeenCalled();
      expect(f.overrides.clearAll).not.toHaveBeenCalled();
      f.settings[key] = true;
      extension.beforeDraw!(f.frame); // same seq as before disable; must invalidate the cached plan
      if (key === "raiseHandCards" || key === "uiScaling") expect(f.values.has(target!)).toBe(true);
      if (key === "raiseHeldCard") expect(f.values.has(4)).toBe(false); // a retired hold never returns
      if (key === "confirmTap") expect(f.built.confirmTap!.state.targetId).toBeNull();
    } finally {
      f.dispose();
    }
    f.requestRedraw.mockClear();
    f.settings[key] = !f.settings[key];
    expect(f.requestRedraw).not.toHaveBeenCalled();
  });
});
