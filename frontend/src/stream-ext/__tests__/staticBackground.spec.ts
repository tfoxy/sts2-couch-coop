import { describe, expect, it, vi } from "vitest";
import type { Affine2D, ExtensionFrame, ExtensionSession, ItemMeta, ItemQuery } from "@godot-scene-web/render-stream-client";
// Exercise the real shared override table, including cache's non-replacing write semantics.
import { ExtensionHost } from "../../../../../godot-scene-web/packages/render-stream-client/src/extensions";

import { createMirrorSettings } from "@/mirror/mirrorSettings";
import { createStaticBackgroundExtension } from "@/stream-ext/staticBackground";
import { buildStreamExtensions } from "@/stream-ext/extensions";
import { createViewScaleExtension } from "@/stream-ext/viewScale";
import { RS_GROUP_CARD_REWARD_CARD } from "@/stream-ext/groups";

const combat = "res://scenes/backgrounds/forest/forest_background.tscn";
const event = "res://scenes/events/background_scenes/neow.tscn";
const merchant = "res://scenes/rooms/merchant_room.tscn";
const charSelect = "res://scenes/screens/char_select/char_select_bg_ironclad.tscn";
function meta(id: number, scene: string, path = "."): ItemMeta {
  return { id, node: true, scene, path, groups: [], meta: {} };
}
// Scene-relative parent paths differ from the background scene's own self-path.
const combatItems = [meta(1, "res://scenes/rooms/combat_room.tscn", "CombatSceneContainer"),
  meta(2, "res://scenes/rooms/combat_room.tscn", "CombatSceneContainer/BgContainer"), meta(3, combat)];
const merchantItems = [meta(1, merchant), meta(2, merchant, "SceneContainer"), meta(3, merchant, "SceneContainer/BgContainer")];

function fixture(items: ItemMeta[], parents: Record<number, number> = { 3: 2, 2: 1 }) {
  const query: ItemQuery = {
    parent: vi.fn((id) => parents[id] ?? null), children: vi.fn(() => new Uint32Array()),
    transform: vi.fn((): Affine2D => [1, 0, 0, 1, 0, 0]),
    rect: vi.fn(() => ({ x: 100, y: 100, w: 100, h: 100 })),
    controlRect: vi.fn(() => null), subtreeRect: vi.fn(() => ({ x: 100, y: 100, w: 100, h: 100 })),
    visible: vi.fn(() => true), meta: vi.fn((id) => items.find((item) => item.id === id) ?? null),
    hitTest: vi.fn(() => null)
  };
  const host = new ExtensionHost([]);
  const overrides = host.overrides;
  const requestRedraw = vi.fn();
  const session: ExtensionSession = { sessionId: "s", streamId: "s", itemMeta: null, requestRedraw,
    mouseFilter: vi.fn(), pickOrder: vi.fn() };
  const frame: ExtensionFrame = { seq: 1, now: 0, query, overrides, requestRedraw };
  const extension = createStaticBackgroundExtension();
  extension.onSession!(session);
  extension.onItemMeta!({ form: "full", items });
  const draw = (seq = 1) => extension.beforeDraw!({ ...frame, seq });
  return { extension, draw, query, overrides, frame, session, parents };
}

describe("stream static background", () => {
  it.each([
    ["combat", combatItems, 3], ["event", [meta(1, event)], 1],
    ["merchant", merchantItems, 3], ["char-select", [meta(1, charSelect)], 1]
  ] as const)("caches the %s root from scene-relative metadata", (_name, items, root) => {
    const f = fixture([...items]);
    const cache = vi.spyOn(f.overrides, "cache");
    f.draw();
    expect(cache).toHaveBeenCalledWith(root, true);
    expect(f.overrides.size).toBe(1);
    expect(f.overrides.get(root)?.frozen).toBe(true);
    expect(f.extension.wants?.fields).toEqual(["scene", "path"]);
    expect(f.frame.requestRedraw).not.toHaveBeenCalled();
  });

  it("rechecks only candidate roots on a new transaction without rereading item paths", () => {
    const pathRead = vi.fn(() => "CombatSceneContainer/Actors/Layer/Sprites/Art");
    const others = Array.from({ length: 500 }, (_, index) => ({
      ...meta(index + 10, "res://scenes/rooms/combat_room.tscn"),
      get path() { return pathRead(); }
    }));
    const f = fixture([...others, ...combatItems]);
    f.draw(1);
    pathRead.mockClear();
    vi.mocked(f.query.parent).mockClear();
    f.draw(2);
    // The combat scene root and its inline BgContainer are the only candidates.
    expect(vi.mocked(f.query.parent).mock.calls.length).toBeLessThanOrEqual(4);
    expect(pathRead).not.toHaveBeenCalled();
    expect(f.overrides.get(3)?.frozen).toBe(true);
  });

  it("excludes descendants, layer sub-scenes, unrelated screens and incomplete combat chains", () => {
    const items = [meta(1, event, "Art"), meta(2, charSelect, "Art"), meta(3, combat),
      meta(4, "res://scenes/backgrounds/forest/layers/forest_bg_01.tscn"),
      meta(5, "res://scenes/screens/main_menu.tscn"), meta(6, merchant, "Other/BgContainer"),
      { ...meta(7, event), node: false }, { ...meta(8, event), path: null },
      meta(9, "res://scenes/events/background_scenes/sub/neow.tscn")];
    const f = fixture(items, {});
    f.draw();
    expect(f.overrides.size).toBe(0);
  });

  it("requires both container names and the merchant scene root", () => {
    for (const items of [
      [combatItems[0], meta(2, merchant, "WrongContainer"), combatItems[2]],
      [meta(1, merchant, "SceneContainer"), combatItems[1], combatItems[2]],
      [meta(1, "res://scenes/rooms/rest_site_room.tscn"), merchantItems[1], merchantItems[2]]
    ]) {
      const f = fixture(items);
      f.draw();
      expect(f.overrides.size).toBe(0);
    }
  });

  it.each(["delta", "full", "removal", "parent-removal", "reparent"] as const)("releases caching after %s without erasing a shared transform", (change) => {
    const f = fixture(combatItems);
    f.overrides.translate(3, 20, 30);
    f.draw();
    if (change === "delta") f.extension.onItemMeta!({ form: "delta", items: [meta(3, event, "Art")] });
    if (change === "full") f.extension.onItemMeta!({ form: "full", items: [] });
    if (change === "removal") f.extension.onItemsRemoved!(Uint32Array.of(3));
    if (change === "parent-removal") f.extension.onItemsRemoved!(Uint32Array.of(2));
    if (change === "reparent") delete f.parents[2];
    f.draw(2);
    expect(f.overrides.get(3)).toMatchObject({ frozen: false, transform: [1, 0, 0, 1, 20, 30] });
  });

  it("keeps a viewScale transform on the same id across repeated writes and releases", () => {
    const item = { ...meta(1, event), groups: [RS_GROUP_CARD_REWARD_CARD] };
    const f = fixture([item], {});
    const scale = createViewScaleExtension({ designWidth: 1920 });
    scale.onItemMeta!({ form: "full", items: [item] });
    scale.beforeDraw!(f.frame);
    const transform = f.overrides.get(1)!.transform;
    expect(transform[0]).toBe(1.15);
    f.draw();
    expect(f.overrides.get(1)).toMatchObject({ frozen: true, transform });
    scale.beforeDraw!({ ...f.frame, seq: 2 }); // viewScale replaces the full entry
    f.draw(2);
    expect(f.overrides.get(1)).toMatchObject({ frozen: true, transform });
    f.extension.onItemsRemoved!(Uint32Array.of(1));
    f.draw(3);
    expect(f.overrides.get(1)).toMatchObject({ frozen: false, transform });
  });

  it("does not recreate an entry already dropped by GSW on removal", () => {
    const f = fixture([meta(1, event)]);
    f.draw();
    f.overrides.clear(1); // GSW drops removed entries before notifying modules
    f.extension.onItemsRemoved!(Uint32Array.of(1));
    f.draw(2);
    expect(f.overrides.get(1)).toBeNull();
  });

  it("resets identities on a new session", () => {
    const f = fixture([meta(1, event)]);
    f.draw();
    f.overrides.clearAll(); // GSW resets its retained table on a session change
    f.extension.onSession!(f.session);
    f.draw();
    expect(f.overrides.size).toBe(0);
  });

  it("gates client caching, clears only the cache hold, and keeps metadata current while disabled", () => {
    const f = fixture([meta(1, event)]);
    const settings = createMirrorSettings(undefined, "", { storage: null });
    const built = buildStreamExtensions({ settings, presentationWidth: 1920, interactive: true });
    const extension = built.extensions.find((e) => e.id === "couchcoop.staticBackground")!;
    try {
      extension.onSession!(f.session);
      extension.onItemMeta!({ form: "full", items: [meta(1, event)] });
      extension.beforeDraw!(f.frame);
      for (const fn of Object.values(f.query)) expect(fn).not.toHaveBeenCalled();
      settings.streamStaticBg = true;
      expect(f.frame.requestRedraw).toHaveBeenCalled();
      f.overrides.translate(1, 20, 30);
      extension.beforeDraw!(f.frame);
      expect(f.overrides.get(1)?.frozen).toBe(true);
      settings.streamStaticBg = false;
      for (const fn of Object.values(f.query)) vi.mocked(fn).mockClear();
      extension.beforeDraw!(f.frame);
      extension.beforeDraw!({ ...f.frame, seq: 2 });
      expect(f.overrides.get(1)).toMatchObject({ frozen: false, transform: [1, 0, 0, 1, 20, 30] });
      for (const fn of Object.values(f.query)) expect(fn).not.toHaveBeenCalled();
      extension.onItemMeta!({ form: "full", items: [meta(2, charSelect)] });
      settings.streamStaticBg = true;
      extension.beforeDraw!(f.frame);
      expect(f.overrides.get(1)?.frozen).toBe(false);
      expect(f.overrides.get(2)?.frozen).toBe(true);
      settings.streamStaticBgMode = "host";
      extension.beforeDraw!(f.frame);
      expect(f.overrides.get(2)?.frozen).toBe(false);
      settings.streamStaticBgMode = "client";
      extension.beforeDraw!(f.frame);
      expect(f.overrides.get(2)?.frozen).toBe(true);
    } finally {
      for (const ext of built.extensions) ext.dispose?.();
    }
  });

  it.each([[false, "client"], [true, "host"]] as const)("omits caching on a receive-only page with enabled=%s, mode=%s", (enabled, mode) => {
    const settings = createMirrorSettings(undefined, "", { storage: null });
    settings.streamStaticBg = enabled;
    settings.streamStaticBgMode = mode;
    const built = buildStreamExtensions({ settings, presentationWidth: 1920 });
    try {
      expect(built.extensions.some((ext) => ext.id === "couchcoop.staticBackground")).toBe(false);
    } finally {
      for (const ext of built.extensions) ext.dispose?.();
    }
  });
});
