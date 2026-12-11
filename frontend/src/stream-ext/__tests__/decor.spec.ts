import { describe, expect, it, vi } from "vitest";
import type {
  Affine2D, ExtensionFrame, ExtensionSession, ItemMeta, ItemQuery, OverrideTable, OverrideValues
} from "@scenewire/render-stream-client";
import { mulAffine } from "@scenewire/render-stream-client";

import { flameFlickerPose, flamePhaseMs, spinDurationMs } from "@/mirror/animAttributes";
import { createMirrorSettings } from "@/mirror/mirrorSettings";
import { createDecorExtension } from "@/stream-ext/decor";
import { buildStreamExtensions } from "@/stream-ext/extensions";

const identity: Affine2D = [1, 0, 0, 1, 0, 0];
const energy = "res://scenes/combat/energy_counters/ironclad_energy_counter.tscn";
const fireScript = "res://src/Core/Nodes/Vfx/NRestSiteFireVfx.cs";
function meta(id: number, path: string, scene = energy, script: string | null = null): ItemMeta {
  return { id, path, scene, script, node: true, groups: [], meta: {} };
}
function fixture(items: ItemMeta[], parents: Record<number, number> = {}) {
  const hidden = new Set<number>();
  const values = new Map<number, Readonly<Required<OverrideValues>>>();
  const query: ItemQuery = {
    parent: vi.fn((id) => parents[id] ?? null),
    children: vi.fn(() => new Uint32Array()),
    transform: vi.fn((): Affine2D => [0, 1, -1, 0, 250, 120]),
    rect: vi.fn(() => ({ x: 100, y: 50, w: 80, h: 60 })),
    controlRect: vi.fn(() => null), subtreeRect: vi.fn(() => null),
    visible: vi.fn((id) => !hidden.has(id)), meta: vi.fn((id) => items.find((item) => item.id === id) ?? null),
    hitTest: vi.fn(() => null)
  };
  const overrides: OverrideTable = {
    set(id, value) {
      values.set(id, { transform: identity, modulate: [1, 1, 1, 1], visible: true,
        frozen: false, raise: false, clipOutset: [0, 0, 0, 0], ...value });
    },
    translate(id, x, y) { this.set(id, { transform: [1, 0, 0, 1, x, y] }); },
    scaleAbout: vi.fn(), setGlobal: vi.fn(), freeze: vi.fn(), cache: vi.fn(), invalidateStatic: vi.fn(() => false),
    clear: vi.fn((id) => { values.delete(id); }), clearAll: vi.fn(() => values.clear()),
    get: (id) => values.get(id) ?? null,
    effective(id) {
      const own = values.get(id)?.transform ?? identity;
      return parents[id] === undefined ? own : mulAffine(own, this.effective(parents[id]));
    },
    get size() { return values.size; }
  };
  const redraw = vi.fn();
  const session: ExtensionSession = { sessionId: "s", streamId: "s", presentation: null, itemMeta: null,
    requestRedraw: redraw, mouseFilter: vi.fn(), pickOrder: vi.fn() };
  const frame: ExtensionFrame = { seq: 1, now: 200, query, overrides, requestRedraw: redraw };
  const extension = createDecorExtension();
  extension.onSession!(session);
  extension.onItemMeta!({ form: "full", items });
  const draw = (now = 200) => extension.beforeDraw!({ ...frame, now });
  return { extension, draw, query, overrides, values, redraw, session, frame, hidden };
}
function expectMatrix(actual: Affine2D | undefined, expected: Affine2D) {
  expect(actual).toBeDefined();
  expected.forEach((value, index) => expect(actual![index]).toBeCloseTo(value, 9));
}

describe("stream client decorations", () => {
  it.each([2, 3])("reuses layer %i's ring period and rotates about its captured rect centre", (layer) => {
    const path = `Layers/RotationLayers/Layer${layer}`;
    const f = fixture([meta(1, path)]);
    f.draw();
    expectMatrix(f.values.get(1)?.transform, identity); // captured host pose is preserved, even when rotated
    f.draw(200 + spinDurationMs(path)! / 4);
    expectMatrix(f.values.get(1)?.transform, [0, 1, -1, 0, 220, -60]);
    f.draw(200 + spinDurationMs(path)!);
    expectMatrix(f.values.get(1)?.transform, identity);
    expect(f.extension.wants?.fields).toEqual(["path", "scene", "script"]);
  });

  it("excludes star layers, intent holders, nonrotating energy layers and unrelated fire sprites", () => {
    const f = fixture([
      meta(1, "Icon/RotationLayers/Layer1", "res://scenes/combat/star_counter.tscn"),
      meta(2, "Layers/RotationLayers/Layer2", "res://scenes/combat/star_counter.tscn"),
      meta(3, "Enemy/IntentHolder"), meta(4, "Layers/Layer3"),
      meta(5, "SteppedFireMix", "res://scenes/vfx/unrelated.tscn")
    ]);
    f.draw();
    expect(f.values.size).toBe(0);
    expect(f.redraw).not.toHaveBeenCalled();
  });

  it("does no queries or redraw with no bindings, and stops redraw while every binding is hidden", () => {
    const empty = fixture([]);
    empty.draw();
    for (const fn of Object.values(empty.query)) expect(fn).not.toHaveBeenCalled();
    expect(empty.redraw).not.toHaveBeenCalled();
    const f = fixture([meta(1, "Layers/RotationLayers/Layer2")]);
    f.hidden.add(1); f.draw();
    expect(f.redraw).not.toHaveBeenCalled();
    expect(f.query.rect).not.toHaveBeenCalled();
    f.hidden.clear(); f.draw();
    expect(f.redraw).toHaveBeenCalledTimes(1);
    f.hidden.add(1); f.draw(400);
    expect(f.redraw).toHaveBeenCalledTimes(1);
  });

  it("does not schedule redraw for an unpainted bound item", () => {
    const f = fixture([meta(1, "Layers/RotationLayers/Layer2")]);
    vi.mocked(f.query.rect).mockReturnValue(null);
    f.draw();
    expect(f.redraw).not.toHaveBeenCalled();
    expect(f.values.size).toBe(0);
  });

  it("uses one flame phase per frozen root, with independent phases between roots", () => {
    const scene = "res://scenes/vfx/candle.tscn";
    const f = fixture([
      meta(10, ".", scene, fireScript), meta(20, ".", scene, fireScript),
      meta(11, "SteppedFireMix", scene), meta(12, "SteppedFireAdd", scene),
      meta(13, "SteppedFireAdd1", scene), meta(21, "SteppedFireMix", scene)
    ], { 11: 10, 12: 10, 13: 10, 21: 20 });
    f.draw();
    for (const value of f.values.values()) expectMatrix(value.transform, identity);
    f.draw(800);
    const one = f.values.get(11)!.transform;
    expectMatrix(f.values.get(12)?.transform, one);
    expectMatrix(f.values.get(13)?.transform, one);
    expect(f.values.get(21)?.transform).not.toEqual(one);
    const phase = flamePhaseMs("10");
    expect(one[3]).toBeCloseTo(flameFlickerPose(600, phase).scaleY / flameFlickerPose(0, phase).scaleY);
    // Each quad's bottom centre remains anchored.
    expect(one[0] * 140 + one[2] * 110 + one[4]).toBeCloseTo(140);
    expect(one[1] * 140 + one[3] * 110 + one[5]).toBeCloseTo(110);
    expect([...f.values.keys()]).toEqual([11, 12, 13, 21]);
  });

  it.each(["streamClientDecor", "streamDecorFrozen"] as const)("clears its overrides when %s turns off and restarts from the host pose", (key) => {
    const items = [meta(1, "Layers/RotationLayers/Layer2"),
      meta(2, "Icon/RotationLayers/Layer1", "res://scenes/combat/star_counter.tscn")];
    const f = fixture(items);
    const settings = createMirrorSettings(undefined, "", { storage: null });
    settings.streamClientDecor = settings.streamDecorFrozen = true;
    const built = buildStreamExtensions({ settings, interactive: true, presentationWidth: 1920 });
    const decor = built.extensions.find((extension) => extension.id === "couchcoop.decor")!;
    try {
      decor.onSession!(f.session); decor.onItemMeta!({ form: "full", items });
      decor.beforeDraw!(f.frame); decor.beforeDraw!({ ...f.frame, now: 500 });
      expect([...f.values.keys()]).toEqual([1]);
      expect(f.values.get(1)?.transform).not.toEqual(identity);
      expect(f.values.has(2)).toBe(false);
      f.overrides.set(99, { visible: false });
      settings[key] = false;
      // The watch requests one draw to clear the retained override; disabled draws must not sustain it.
      f.redraw.mockClear();
      decor.beforeDraw!({ ...f.frame, now: 800 });
      expect([...f.values.keys()]).toEqual([99]);
      expect(f.values.get(99)?.visible).toBe(false);
      expect(f.redraw).not.toHaveBeenCalled();
      decor.beforeDraw!({ ...f.frame, now: 900 });
      expect(f.redraw).not.toHaveBeenCalled();
      settings[key] = true;
      decor.beforeDraw!({ ...f.frame, now: 1000 });
      expectMatrix(f.values.get(1)?.transform, identity);
    } finally { for (const extension of built.extensions) extension.dispose?.(); }
  });

  it("keeps identity while gated off and requires both wishes and the effective report", () => {
    const f = fixture([meta(1, "Layers/RotationLayers/Layer2")]);
    const settings = createMirrorSettings(undefined, "", { storage: null });
    const built = buildStreamExtensions({ settings, interactive: true, presentationWidth: 1920 });
    const decor = built.extensions.find((extension) => extension.id === "couchcoop.decor")!;
    try {
      decor.onSession!(f.session);
      decor.onItemMeta!({ form: "full", items: [meta(1, "Layers/RotationLayers/Layer2")] });
      decor.beforeDraw!(f.frame);
      expect(f.values.size).toBe(0);
      settings.streamDecorFrozen = true;
      decor.beforeDraw!(f.frame);
      expect(f.values.size).toBe(1);
    } finally { for (const extension of built.extensions) extension.dispose?.(); }
  });

  it("clears removed, replaced and reclassified identities without losing another module's override", () => {
    const f = fixture([meta(1, "Layers/RotationLayers/Layer2"), meta(2, "Layers/RotationLayers/Layer3")]);
    f.draw();
    f.overrides.set(999, { visible: false });
    f.extension.onItemsRemoved!(new Uint32Array([1]));
    f.extension.onItemMeta!({ form: "delta", items: [meta(2, "IntentHolder")] });
    f.draw(400);
    expect([...f.values.keys()]).toEqual([999]);
    f.extension.onItemMeta!({ form: "full", items: [meta(3, "Layers/RotationLayers/Layer2")] });
    f.draw(500);
    expect([...f.values.keys()]).toEqual([999, 3]);
    f.extension.onItemMeta!({ form: "full", items: [] });
    f.draw(600);
    expect([...f.values.keys()]).toEqual([999]);
  });
});

describe("stream enemy-intent bob", () => {
  const scene = "res://scenes/combat/intent.tscn";
  const items = [
    meta(1, "IntentHolder", scene), meta(2, "IntentHolder/Intent", scene),
    meta(3, "IntentHolder/Value", scene), meta(4, "IntentHolder/IntentParticle", scene),
    meta(5, "IntentHolder", scene), meta(6, "IntentHolder/Intent", scene),
    meta(7, "IntentHolder", "res://scenes/combat/multiplayer_player_intent.tscn")
  ];
  const parents = { 1: 10, 2: 1, 3: 1, 4: 1, 5: 11, 6: 5 };

  function intentFixture() {
    const f = fixture(items, parents);
    vi.mocked(f.query.transform).mockImplementation((id) => {
      if (id === 10) return [1, 0, 0.5, 2, 0, 0];
      if (id === 11 || id === 5) return [1, 0, 0, 1, 480, 0];
      if (id === 1) return identity;
      return [0, 1, -1, 0, 250, 120];
    });
    const settings = createMirrorSettings(undefined, "", { storage: null });
    settings.streamClientDecor = settings.streamIntentsFrozen = true;
    const { extensions } = buildStreamExtensions({ settings, clientFlipbooks: true, presentationWidth: 1920 });
    const bob = extensions.find((extension) => extension.id === "couchcoop.intentBob")!;
    bob.onSession!(f.session);
    bob.onItemMeta!({ form: "full", items });
    return { ...f, bob, settings, draw: (now: number) => bob.beforeDraw!({ ...f.frame, now }),
      dispose: () => { for (const extension of extensions) extension.dispose?.(); } };
  }

  it.each(["streamClientDecor", "streamIntentsFrozen"] as const)("stays at identity while %s is off", (key) => {
    const f = intentFixture();
    try {
      f.settings[key] = false;
      f.settings.streamDecorFrozen = true;
      f.draw(500);
      expectMatrix(f.overrides.effective(2), identity);
      expect(f.query.transform).not.toHaveBeenCalled();
      f.settings[key] = true;
      f.settings.streamDecorFrozen = false;
      f.draw(500);
      expectMatrix(f.overrides.effective(2), [1, 0, 0, 1, 1, 4]);
      f.settings[key] = false;
      f.draw(600);
      expectMatrix(f.overrides.effective(2), identity);
    } finally { f.dispose(); }
  });

  it("applies one offset from the holder's parent basis to the entire badge", () => {
    const f = intentFixture();
    try {
      f.draw(0);
      for (const id of [1, 2, 3, 4]) expectMatrix(f.overrides.effective(id), [1, 0, 0, 1, -4, -16]);
      expect([...f.values.keys()]).toEqual([1, 5]);
      expect(vi.mocked(f.query.transform).mock.calls).toEqual([[1], [10], [5], [11]]);
      expectMatrix(f.overrides.effective(7), identity);
    } finally { f.dispose(); }
  });

  it.each([
    [0, -8, -18], [500, 2, -8], [1000, -8, 2], [1500, -18, -8], [4_000_000_500, 2, -8]
  ])("matches EffectMath.BobOffsetY at %i ms with a separate phase for each X", (time, first, second) => {
    const f = intentFixture();
    try {
      f.draw(time);
      expectMatrix(f.overrides.effective(2), [1, 0, 0, 1, first / 2, first * 2]);
      expectMatrix(f.overrides.effective(6), [1, 0, 0, 1, 0, second]);
    } finally { f.dispose(); }
  });

  it("clears the bob when a holder is removed or replaced in a metadata snapshot", () => {
    const f = intentFixture();
    try {
      f.draw(0);
      f.bob.onItemsRemoved!(new Uint32Array([1]));
      f.draw(500);
      expectMatrix(f.overrides.effective(2), identity);
      expect([...f.values.keys()]).toEqual([5]);
      f.bob.onItemMeta!({ form: "full", items: [meta(5, "OtherHolder", scene)] });
      f.draw(900);
      expect(f.values.size).toBe(0);
    } finally { f.dispose(); }
  });
});
