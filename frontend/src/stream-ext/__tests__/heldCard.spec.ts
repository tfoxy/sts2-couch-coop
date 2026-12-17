import { describe, expect, it, vi } from "vitest";

import type { Affine2D, ExtensionFrame, ItemMeta, ItemMetaBatch, ItemQuery, OverrideTable, OverrideValues } from "@scenewire/render-stream-client";

import { HELD_CARD_DRAG_LIFT_PX, HELD_CARD_PEEK_LIFT_PX } from "@/mirror/raise/constants";
import { createHeldCardExtension } from "@/stream-ext/heldCard";
import { HELD_CARD_GROUPS, RS_GROUP_HAND_CONTAINER, RS_GROUP_HAND_HOLDER, RS_GROUP_HAND_ROOT, RS_GROUP_TARGETING_ARROW } from "@/stream-ext/groups";

// The stream's HELD-CARD LIFT module: the identity climb (a card's child → the hand holder's card) and the per-hold
// translate override. The gesture itself is the input channel's; here the controller drives it and the extension's
// beforeDraw applies the pure `raise/heldLift.ts` decision.

function meta(id: number, groups: string[]): ItemMeta {
  return { id, node: true, class: null, script: null, scene: null, path: null, groups, meta: {} };
}

function batch(items: ItemMeta[]): ItemMetaBatch {
  return { form: "full", items };
}

class FakeOverrides implements OverrideTable {
  writes = 0;
  readonly written = new Map<number, number[]>();
  cleared: number[] = [];
  translate(id: number, dx: number, dy: number): void {
    this.writes++;
    this.written.set(id, [dx, dy]);
  }
  set(id: number, o: OverrideValues): void { this.writes++; void id; void o; }
  scaleAbout(): void { this.writes++; }
  setGlobal(): void { this.writes++; }
  freeze(): void { this.writes++; }
  cache(): void { this.writes++; }
  invalidateStatic(): boolean { return false; }
  get(): null { return null; }
  effective(): Affine2D { return [1, 0, 0, 1, 0, 0]; }
  clear(id: number): void { this.writes++; this.cleared.push(id); this.written.delete(id); }
  clearAll(): void { this.writes++; }
  size = 0;
}

/** parent map: id → parent (or null). Visibility defaults true; `visible` overrides it. */
function fakeQuery(parents: Record<number, number | null>, visible: Record<number, boolean> = {}): ItemQuery {
  return {
    parent: (id) => parents[id] ?? null,
    children: () => new Uint32Array(0),
    transform: () => [1, 0, 0, 1, 0, 0],
    rect: () => null,
    controlRect: () => null,
    subtreeRect: () => null,
    visible: (id) => visible[id] ?? true,
    meta: () => null,
    hitTest: () => null
  };
}

function frame(seq: number | null, overrides: OverrideTable, query: ItemQuery): ExtensionFrame {
  return { seq, now: 0, overrides, query, requestRedraw: () => {} };
}

function handPictures() {
  return {
    metadata: batch([meta(10, [RS_GROUP_HAND_HOLDER]), meta(9, [RS_GROUP_HAND_CONTAINER]), meta(8, [RS_GROUP_HAND_ROOT])]),
    inHand: fakeQuery({ 12: 11, 11: 10, 10: 9, 9: 8 }),
    held: fakeQuery({ 12: 11, 11: 10, 10: 8, 9: 8 })
  };
}

describe("heldCard — identity + override", () => {
  it("annotates a picked child with the hand card id", () => {
    const { extension } = createHeldCardExtension();
    const q = fakeQuery({ 12: 11, 11: 10 });
    extension.onItemMeta!(batch([meta(10, [RS_GROUP_HAND_HOLDER])]));
    const draw = frame(1, new FakeOverrides(), q);
    const published = { ...draw, effective: draw.overrides.effective };
    expect(structuredClone(extension.annotateHit!(12, q, published))).toBe(11);
    expect(extension.annotateHit!(10, q, published)).toBeNull();
  });

  it("handles cloned hold and release controls against the receiver's live query", () => {
    const { extension } = createHeldCardExtension();
    const q = fakeQuery({ 12: 11, 11: 10 });
    const overrides = new FakeOverrides();
    const requestRedraw = vi.fn();
    extension.onSession!({ sessionId: "s", streamId: "s", presentation: null, itemMeta: null, requestRedraw, mouseFilter: vi.fn(), pickOrder: vi.fn() });
    extension.onItemMeta!(batch([meta(10, [RS_GROUP_HAND_HOLDER])]));
    extension.beforeDraw!(frame(1, overrides, q));

    extension.onControl!(structuredClone({ op: "setHeld", item: 12, gameY: 900, mode: "peek" }));
    expect(requestRedraw).toHaveBeenCalledTimes(1);
    extension.beforeDraw!(frame(1, overrides, q));
    expect(overrides.written.get(11)).toEqual([0, -HELD_CARD_PEEK_LIFT_PX]);

    extension.onControl!(structuredClone({ op: "setHeld", item: null, gameY: 900, mode: "drag" }));
    expect(requestRedraw).toHaveBeenCalledTimes(2);
    extension.beforeDraw!(frame(1, overrides, q));
    expect(overrides.written.has(11)).toBe(false);
  });

  it("asks for the held-card groups and paths", () => {
    const { extension } = createHeldCardExtension();
    expect([...(extension.wants?.groups ?? [])].sort()).toEqual([...HELD_CARD_GROUPS].slice().sort());
    expect(extension.wants?.fields).toEqual(["path"]);
    expect(extension.wants?.metaKeys).toBeUndefined();
  });

  it.each(["peek", "drag"] as const)("draws the host's card during a disabled %s", mode => {
    const { extension, controller } = createHeldCardExtension();
    const { metadata, inHand } = handPictures();
    const overrides = new FakeOverrides();
    let drop = 100;
    inHand.transform = id => [1, 0, 0, 1, 0, id === 8 ? drop : 0];
    extension.onItemMeta!(metadata);
    extension.beforeDraw!(frame(1, overrides, inHand));
    expect(controller.handCardFor(12)).toBe(11);
    for (const y of [1000, 800, 850]) {
      controller.setHeld(12, y, mode, 1000);
      extension.beforeDraw!(frame(null, overrides, inHand));
      expect(overrides.written.size).toBe(0);
    }

    drop = 0;
    extension.beforeDraw!(frame(2, overrides, inHand));
    expect(overrides.written.get(11)).toEqual([0, -(mode === "peek" ? HELD_CARD_PEEK_LIFT_PX : HELD_CARD_DRAG_LIFT_PX)]);
    drop = 100;
    extension.beforeDraw!(frame(3, overrides, inHand));
    expect(overrides.written.size).toBe(0);
  });

  it.each([
    ["stays lifted after a flick returns to 880", 1020, [853, 520, 880], true],
    ["drops right at the line", 1020, [1010, 520, 920], false],
    ["stays down at 940", 1020, [1010, 520, 940], false],
    ["uses the clamped line for a high grab", 853, [730, 520, 790], true],
    ["remembers a crossing before the first draw", 1020, [853, 940], false, false]
  ] as const)("%s using the press from the input control", (_name, pressGameY, samples, lifted, drawEachMove: boolean = true) => {
    const { extension } = createHeldCardExtension();
    const { metadata, held } = handPictures();
    const overrides = new FakeOverrides();
    extension.onItemMeta!(metadata);
    extension.beforeDraw!(frame(1, overrides, held));

    for (const [i, gameY] of samples.entries()) {
      extension.onControl!(structuredClone({ op: "setHeld", item: 12, gameY, mode: "drag", pressGameY }));
      if (drawEachMove || i === samples.length - 1) extension.beforeDraw!(frame(null, overrides, held));
    }
    expect(overrides.written.get(11)).toEqual(lifted ? [0, -HELD_CARD_DRAG_LIFT_PX] : undefined);
  });

  it("climbs from a card's child to the hand holder's card", () => {
    const { extension, controller } = createHeldCardExtension();
    const query = fakeQuery({
      12: 11, // a card's leaf child
      11: 10, // the card (holder's direct child)
      10: 9,  // the hand holder
      9: null // the hand container
    });
    const overrides = new FakeOverrides();
    extension.onItemMeta!(batch([meta(10, [RS_GROUP_HAND_HOLDER])]));
    extension.beforeDraw!(frame(1, overrides, query)); // captures the query

    expect(controller.handCardFor(12)).toBe(11);
    expect(controller.handCardFor(11)).toBe(11);
    expect(controller.handCardFor(99)).toBeNull(); // not under any hand holder
    extension.dispose!();
  });

  it("resolves the holder's Hitbox to its sibling card and lifts that card", () => {
    const { extension, controller } = createHeldCardExtension();
    const query: ItemQuery = {
      ...fakeQuery({ 12: 10, 11: 10, 10: null }),
      children: (id) => Uint32Array.from(id === 10 ? [12, 11] : []),
      meta: (id) => ({ ...meta(id, []), path: id === 11 ? "." : "Hitbox" })
    };
    const overrides = new FakeOverrides();
    extension.onItemMeta!(batch([meta(10, [RS_GROUP_HAND_HOLDER])]));
    extension.beforeDraw!(frame(1, overrides, query));
    expect(controller.handCardFor(12)).toBe(11);
    controller.setHeld(12, 1000, "peek");
    extension.beforeDraw!(frame(2, overrides, query));
    expect(overrides.written.get(11)).toEqual([0, -HELD_CARD_PEEK_LIFT_PX]);
    expect(overrides.written.has(12)).toBe(false);
    extension.dispose!();
  });

  it("keeps the peek lift when the holder is in the hand and when it returns", () => {
    const { extension, controller } = createHeldCardExtension();
    const { metadata, inHand, held } = handPictures();
    const overrides = new FakeOverrides();
    extension.onItemMeta!(metadata);
    extension.beforeDraw!(frame(1, overrides, inHand));

    controller.setHeld(12, 1000, "peek");
    extension.beforeDraw!(frame(null, overrides, inHand));
    expect(overrides.written.get(11)).toEqual([0, -HELD_CARD_PEEK_LIFT_PX]);
    extension.beforeDraw!(frame(2, overrides, held));
    extension.beforeDraw!(frame(3, overrides, inHand));
    expect(overrides.written.get(11)).toEqual([0, -HELD_CARD_PEEK_LIFT_PX]);
    extension.dispose!();
  });

  it("writes the bigger drag lift on a touch drag, then drops it while a targeting arrow is visible", () => {
    const { extension, controller } = createHeldCardExtension();
    // The arrow (30) is not visible at first (the game is not aiming), so the drag lift applies.
    let query = fakeQuery({ 12: 11, 11: 10, 10: 9, 9: null, 30: null }, { 30: false });
    const overrides = new FakeOverrides();
    extension.onItemMeta!(batch([meta(10, [RS_GROUP_HAND_HOLDER]), meta(30, [RS_GROUP_TARGETING_ARROW])]));
    extension.beforeDraw!(frame(1, overrides, query));

    controller.setHeld(12, 1000, "drag", 1000); // picked up at the bottom: lifted straight off the pickup
    extension.beforeDraw!(frame(2, overrides, query));
    expect(overrides.written.get(11)).toEqual([0, -HELD_CARD_DRAG_LIFT_PX]);

    // The game starts aiming: the arrow's visible flips on, and the drag lift drops so the arrow tip reads at the finger.
    query = fakeQuery({ 12: 11, 11: 10, 10: 9, 9: null, 30: null }, { 30: true });
    extension.beforeDraw!(frame(3, overrides, query));
    expect(overrides.written.has(11)).toBe(false);
    extension.dispose!();
  });

  it("drops the drag lift on the first applied return to the hand until the next pickup", () => {
    const { extension, controller } = createHeldCardExtension();
    const { metadata, inHand, held } = handPictures();
    const overrides = new FakeOverrides();
    extension.onItemMeta!(metadata);
    extension.beforeDraw!(frame(1, overrides, inHand));

    controller.setHeld(12, 1000, "drag", 1000);
    extension.beforeDraw!(frame(null, overrides, inHand));
    expect(overrides.written.get(11)).toEqual([0, -HELD_CARD_DRAG_LIFT_PX]);
    extension.beforeDraw!(frame(2, overrides, inHand));
    expect(overrides.written.get(11)).toEqual([0, -HELD_CARD_DRAG_LIFT_PX]);
    extension.beforeDraw!(frame(3, overrides, held));
    expect(overrides.written.get(11)).toEqual([0, -HELD_CARD_DRAG_LIFT_PX]);

    controller.setHeld(12, 500, "drag", 1000);
    extension.beforeDraw!(frame(null, overrides, inHand));
    expect(overrides.written.get(11)).toEqual([0, -HELD_CARD_DRAG_LIFT_PX]);
    extension.beforeDraw!(frame(4, overrides, inHand));
    expect(overrides.written.has(11)).toBe(false);

    controller.setHeld(12, 400, "drag", 1000);
    extension.beforeDraw!(frame(null, overrides, inHand));
    expect(overrides.written.has(11)).toBe(false);
    extension.beforeDraw!(frame(5, overrides, held));
    expect(overrides.written.has(11)).toBe(false);

    controller.setHeld(null, 0, "drag");
    extension.beforeDraw!(frame(6, overrides, inHand));
    controller.setHeld(12, 1000, "drag", 1000);
    extension.beforeDraw!(frame(7, overrides, held));
    expect(overrides.written.get(11)).toEqual([0, -HELD_CARD_DRAG_LIFT_PX]);
    extension.dispose!();
  });

  it("clears the lift when the hold ends (setHeld null)", () => {
    const { extension, controller } = createHeldCardExtension();
    const query = fakeQuery({ 12: 11, 11: 10, 10: 9, 9: null });
    const overrides = new FakeOverrides();
    extension.onItemMeta!(batch([meta(10, [RS_GROUP_HAND_HOLDER])]));
    extension.beforeDraw!(frame(1, overrides, query));

    controller.setHeld(12, 1000, "peek");
    extension.beforeDraw!(frame(2, overrides, query));
    expect(overrides.written.has(11)).toBe(true);

    controller.setHeld(null, 0, "drag");
    extension.beforeDraw!(frame(3, overrides, query));
    expect(overrides.written.has(11)).toBe(false);
    extension.dispose!();
  });

  it("does not lift a drawn item that is not under a hand card", () => {
    const { extension, controller } = createHeldCardExtension();
    const query = fakeQuery({ 12: 11, 11: 99, 99: null }); // 99 is not a hand holder
    const overrides = new FakeOverrides();
    extension.onItemMeta!(batch([meta(10, [RS_GROUP_HAND_HOLDER])]));
    extension.beforeDraw!(frame(1, overrides, query));

    controller.setHeld(12, 1000, "peek");
    extension.beforeDraw!(frame(2, overrides, query));
    expect(overrides.written.size).toBe(0);
    extension.dispose!();
  });

  it("asks the session for a redraw on every hold change, so the lift shows without waiting for a transaction", () => {
    const { extension, controller } = createHeldCardExtension();
    const query = fakeQuery({ 12: 11, 11: 10, 10: 9, 9: null });
    const overrides = new FakeOverrides();
    let redraws = 0;
    extension.onSession!({ sessionId: "s", streamId: "t", presentation: null, itemMeta: null, requestRedraw: () => { redraws++; }, mouseFilter: () => {}, pickOrder: () => {} });
    extension.onItemMeta!(batch([meta(10, [RS_GROUP_HAND_HOLDER])]));
    extension.beforeDraw!(frame(1, overrides, query));

    controller.setHeld(12, 1000, "peek");
    expect(redraws).toBe(1);
    // The redraw is a seq-null frame: it applies the lift though no transaction arrived.
    extension.beforeDraw!({ seq: null, now: 0, overrides, query, requestRedraw: () => {} });
    expect(overrides.written.get(11)).toEqual([0, -HELD_CARD_PEEK_LIFT_PX]);

    controller.setHeld(12, 900, "drag", 1000); // the finger moved
    expect(redraws).toBe(2);
    controller.setHeld(null, 0, "drag");
    expect(redraws).toBe(3);
    controller.setHeld(null, 0, "drag"); // already clear: nothing to redraw
    expect(redraws).toBe(3);
    extension.dispose!();
  });
});
