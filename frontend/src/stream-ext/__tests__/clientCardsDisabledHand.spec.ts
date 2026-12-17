import { describe, expect, it } from "vitest";
import { mulAffine, type Affine2D, type ItemMeta, type ItemQuery } from "@scenewire/render-stream-client";
import { ExtensionHost } from "@render-stream-test/extensions";

import { HELD_CARD_DRAG_LIFT_PX, HELD_CARD_PEEK_LIFT_PX } from "@/mirror/raise/constants";
import { createClientCardsExtension } from "@/stream-ext/clientCards";
import { RS_GROUP_HAND_CONTAINER, RS_GROUP_HAND_HOLDER, RS_GROUP_HAND_ROOT } from "@/stream-ext/groups";

const HAND = 1, REPLACEMENT = 2, CONTAINER = 3;
const HOLDER = 10, CARD = 11, NEIGHBOUR = 20, NEIGHBOUR_CARD = 21;
const FOCUS_Y = 871;

const at = (x: number, y: number, scale = 1): Affine2D => [scale, 0, 0, scale, x, y];

function fixture(initialDrop = 100) {
  const { extension, controller } = createClientCardsExtension({
    frameOfSeq: seq => seq, hostSettleFrames: 0, raiseHeldCard: () => true
  });
  const rows: ItemMeta[] = [
    { id: HAND, groups: [RS_GROUP_HAND_ROOT] },
    { id: CONTAINER, groups: [RS_GROUP_HAND_CONTAINER] },
    { id: HOLDER, groups: [RS_GROUP_HAND_HOLDER] },
    { id: CARD, groups: [], path: "." },
    { id: NEIGHBOUR, groups: [RS_GROUP_HAND_HOLDER] },
    { id: NEIGHBOUR_CARD, groups: [], path: "." }
  ].map(row => ({ node: true, meta: {}, ...row }));
  const parents: Record<number, number> = {
    [CONTAINER]: HAND, [HOLDER]: CONTAINER, [CARD]: HOLDER, [NEIGHBOUR]: CONTAINER, [NEIGHBOUR_CARD]: NEIGHBOUR
  };
  const parent = (id: number) => parents[id] ?? null;
  const host = { drop: initialDrop, drawnDrop: initialDrop, focused: false };
  const pose = (id: number, drop: number): Affine2D | null => {
    switch (id) {
      case HAND: return at(0, drop);
      case REPLACEMENT: return at(0, 0);
      case CONTAINER: return at(0, 1080 + drop);
      case HOLDER: case CARD:
        if (parent(HOLDER) === HAND) return at(520, 970);
        return host.focused ? at(500, FOCUS_Y) : at(500, 1030 + drop, 0.8);
      case NEIGHBOUR: case NEIGHBOUR_CARD: return at(host.focused ? 306 : 400, 1030 + drop, 0.8);
      default: return null;
    }
  };
  const query: ItemQuery = {
    parent,
    children: id => Uint32Array.from(rows.filter(row => parent(row.id) === id).map(row => row.id)),
    transform: id => pose(id, id === HAND || parents[CONTAINER] === HAND ? host.drop : 0),
    displayedTransform: id => pose(id, id === HAND || parents[CONTAINER] === HAND ? host.drawnDrop : 0),
    meta: id => rows.find(row => row.id === id) ?? null,
    visible: () => true,
    rect: () => null,
    controlRect: () => null,
    subtreeRect: () => null,
    hitTest: () => null
  };
  const { overrides } = new ExtensionHost([]);
  extension.onItemMeta!({ form: "full", items: rows });
  let now = 0;
  const draw = (seq: number | null = null) => {
    now += 16;
    extension.beforeDraw!({ seq, now, query, overrides, requestRedraw() {} });
  };
  const shown = (holder = HOLDER) => mulAffine(overrides.effective(holder), query.displayedTransform!(holder)!);
  const press = () => {
    controller.down(CARD, 500, 1000, now);
    controller.sent("press", "press");
  };
  const move = (y: number) => controller.move(520, y, now);
  function replaceHand() {
    const row = { id: REPLACEMENT, node: true, meta: {}, groups: [RS_GROUP_HAND_ROOT] };
    rows.push(row);
    parents[CONTAINER] = REPLACEMENT;
    extension.onItemMeta!({ form: "delta", items: [row] });
  }
  draw(1);
  const hostPickup = () => { parents[HOLDER] = HAND; };
  return { host, overrides, controller, draw, shown, press, move, hostPickup, replaceHand };
}

describe("client cards while the hand is disabled", () => {
  it.each([100, 40])("predicts the enabled focus height with a %s px displayed drop and no peek lift", drawnDrop => {
    const f = fixture(0);
    f.host.drop = 100;
    f.host.drawnDrop = drawnDrop;
    f.press();
    f.controller.setHeld(CARD, 1000, "peek");
    f.draw();
    expect(f.shown()).toEqual(at(500, FOCUS_Y));

    f.host.focused = true;
    f.draw(2);
    f.draw();
    expect(f.overrides.get(HOLDER)).toBeNull();
    expect(f.shown()).toEqual(at(500, FOCUS_Y));
  });

  it("acknowledges the drag and lets the host focus and unfocus without predicting a pickup or reflow", () => {
    const f = fixture();
    f.press();
    expect(f.move(970)).toEqual({ ack: true });
    f.controller.sent("drag", "drag");
    f.controller.setHeld(CARD, 970, "drag");
    f.draw();
    expect(f.shown()).toEqual(at(500, FOCUS_Y));
    expect(f.overrides.get(NEIGHBOUR)).toBeNull();

    f.host.focused = true;
    f.draw(2);
    expect(f.move(800)).toEqual({ ack: true });
    f.controller.sent("crossing", "crossing");
    f.controller.inputResult({ requestId: "drag", success: true, frame: 2 });
    f.draw();
    expect(f.shown()).toEqual(at(500, FOCUS_Y));
    expect(f.shown(NEIGHBOUR)).toEqual(at(306, 1130, 0.8));
    expect(f.move(1000)).toEqual({ ack: false });

    f.host.focused = false;
    f.draw(3);
    expect(f.shown()).toEqual(at(500, 1130, 0.8));
    expect(f.shown(NEIGHBOUR)).toEqual(at(400, 1130, 0.8));
    expect(f.overrides.size).toBe(0);
  });

  it("returns the card and neighbours through the refusal handover when the hand disables mid-drag", () => {
    const f = fixture(0);
    f.press();
    expect(f.move(970)).toEqual({ ack: true });
    f.controller.sent("drag", "drag");
    for (let frame = 0; frame < 6; frame++) f.draw();
    const pickup = f.shown();
    expect(pickup).toEqual(at(520, 970));
    expect(f.shown(NEIGHBOUR)[4]).toBeGreaterThan(400);

    f.host.drop = f.host.drawnDrop = 100;
    f.host.focused = true;
    f.draw(2);
    expect(f.shown()).toEqual(pickup);
    f.move(800);
    f.draw();
    expect(f.shown()[5]).toBeLessThan(pickup[5]);
    for (let frame = 0; frame < 32; frame++) f.draw();
    expect(f.shown()).toEqual(at(500, FOCUS_Y));
    expect(f.shown(NEIGHBOUR)).toEqual(at(306, 1130, 0.8));
    expect(f.overrides.size).toBe(0);
  });

  it("acknowledges the next drag if a refused drag still has a pending crossing reply", () => {
    const f = fixture(0);
    f.press();
    expect(f.move(970)).toEqual({ ack: true });
    f.controller.sent("drag", "drag");
    for (let i = 0; i < 4; i++) f.draw();
    expect(f.move(800)).toEqual({ ack: true });
    f.controller.sent("crossing", "crossing");
    f.draw();

    f.host.drop = f.host.drawnDrop = 100;
    f.host.focused = true;
    f.draw(2);
    f.controller.inputResult({ requestId: "press", success: true, frame: 2 });
    f.controller.inputResult({ requestId: "drag", success: true, frame: 2 });
    f.draw(3);
    f.controller.up(520, 820, 64);
    f.draw();

    f.controller.down(CARD, 500, 1000, 200);
    expect(f.controller.activeCard()).toBe(CARD);
    f.controller.sent("p2", "press");
    expect(f.move(970)).toEqual({ ack: true });
  });

  it("keeps predicted focus after a quick drag-release until the host takes over", () => {
    const f = fixture(100);
    f.press();
    f.draw();
    expect(f.shown()).toEqual(at(500, FOCUS_Y));
    expect(f.controller.move(509, 1000, 40)).toEqual({ ack: true });
    f.controller.sent("drag", "drag");
    f.controller.up(509, 1000, 48);
    f.controller.sent("release", "release");
    f.draw();
    expect(f.shown()).toEqual(at(500, FOCUS_Y));

    f.host.focused = true;
    f.draw(2);
    expect(f.shown()).toEqual(at(500, FOCUS_Y));
    f.draw();
    expect(f.overrides.get(HOLDER)).toBeNull();
    f.controller.inputResult({ requestId: "release", success: true, frame: 2 });

    f.host.focused = false;
    f.draw(3);
    expect(f.shown()).toEqual(at(500, 1130, 0.8));
    expect(f.overrides.get(HOLDER)).toBeNull();
  });

  it("leaves the host's neighbour pose alone when the hand disables before the first pickup draw", () => {
    const f = fixture(0);
    f.press();
    expect(f.move(970)).toEqual({ ack: true });
    f.controller.sent("drag", "drag");

    f.host.drop = f.host.drawnDrop = 100;
    f.host.focused = true;
    f.draw(2);
    expect(f.shown(NEIGHBOUR)).toEqual(at(306, 1130, 0.8));
    expect(f.overrides.get(NEIGHBOUR)).toBeNull();
  });

  it.each([0, 40])("acknowledges a non-card re-grab after an ease-window pickup released at y %s", releaseDrop => {
    const f = fixture(40);
    f.press();
    expect(f.move(970)).toEqual({ ack: true });
    f.controller.sent("drag", "drag");
    f.draw();
    expect(f.shown()).toEqual(at(500, FOCUS_Y));

    f.hostPickup();
    f.controller.inputResult({ requestId: "press", success: true, frame: 2 });
    f.controller.inputResult({ requestId: "drag", success: true, frame: 2 });
    f.draw(2);
    f.host.drop = f.host.drawnDrop = releaseDrop;
    f.draw(3);
    f.controller.up(520, 970, 64);
    f.controller.sent("release", "release");
    f.controller.inputResult({ requestId: "release", success: true, frame: 4 });
    f.draw();
    const releaseOverride = f.overrides.get(HOLDER);
    f.draw(4);
    const appliedOverride = f.overrides.get(HOLDER);
    f.host.drop = f.host.drawnDrop = 0;
    f.draw(5);

    f.controller.down(999, 520, 970, 128);
    expect(f.controller.activeCard()).toBe(CARD);
    f.controller.sent("re-grab", "press");
    expect(f.move(940)).toEqual({ ack: true });
    expect(releaseOverride).toBeNull();
    expect(appliedOverride).toBeNull();
  });

  it("allows the next pickup after the hand returns to y zero", () => {
    const f = fixture(2);
    f.press();
    expect(f.move(970)).toEqual({ ack: true });
    f.draw();
    expect(f.shown()).toEqual(at(500, FOCUS_Y));
    f.controller.cancel();
    for (let frame = 0; frame < 16; frame++) f.draw();

    f.host.drop = f.host.drawnDrop = 0;
    f.draw(2);
    f.press();
    expect(f.move(970)).toEqual({ ack: true });
    f.draw();
    expect(f.shown()).toEqual(at(520, 970));
  });

  it("uses a replacement hand root's own transform for the next pickup", () => {
    const f = fixture();
    f.press();
    expect(f.move(970)).toEqual({ ack: true });
    f.draw();
    expect(f.shown()).toEqual(at(500, FOCUS_Y));
    f.controller.cancel();
    for (let frame = 0; frame < 16; frame++) f.draw();

    f.replaceHand();
    f.draw(2);
    f.press();
    expect(f.move(970)).toEqual({ ack: true });
    f.draw();
    expect(f.shown()).toEqual(at(520, 970));
  });

  it("keeps enabled peek, pickup, drag lift and neighbour reflow", () => {
    const f = fixture(0);
    f.press();
    f.controller.setHeld(CARD, 1000, "peek");
    f.draw();
    expect(f.shown()).toEqual(at(500, FOCUS_Y - HELD_CARD_PEEK_LIFT_PX));

    expect(f.move(970)).toEqual({ ack: true });
    f.controller.setHeld(CARD, 970, "drag");
    f.draw();
    expect(f.shown()).toEqual(at(520, 970 - HELD_CARD_DRAG_LIFT_PX));
    expect(f.overrides.get(NEIGHBOUR)).not.toBeNull();
  });
});
