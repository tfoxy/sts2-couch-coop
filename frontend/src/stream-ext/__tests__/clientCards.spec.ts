import { describe, expect, it, vi } from "vitest";
import {
  invertAffine, mulAffine, type Affine2D, type ItemMeta, type ItemQuery, type OverrideTable, type OverrideValues,
  type Rect
} from "@scenewire/render-stream-client";
import { pageLatProbe } from "@/mirror/latProbe";
import { createClientCardsExtension, HANDOVER_MS, RESUME_MS } from "@/stream-ext/clientCards";
import {
  RS_GROUP_CREATURE_RETICLE, RS_GROUP_HAND_CONTAINER, RS_GROUP_HAND_HOLDER, RS_GROUP_HAND_ROOT, RS_GROUP_TARGETING_ARROW
} from "@/stream-ext/groups";

vi.mock("@/mirror/latProbe", () => ({ pageLatProbe: { localReaction: vi.fn() } }));

const ROOT = 1, HAND = 2, CONTAINER = 3, PLAY = 4, OTHER_ROOT = 5;
const OTHER_CONTAINER = 6;
const HOLDER = 10, CARD = 11, HITBOX = 12, ART = 13;
const ARROW = 20, RETICLE_A = 21, RETICLE_B = 22, RETICLE_C = 23;
const LEFT_HOLDER = 30, LEFT_CARD = 31, RIGHT_HOLDER = 40, RIGHT_CARD = 41;
const IDENTITY: Affine2D = [1, 0, 0, 1, 0, 0];
const WIDTH = 120;

function at(x: number, y: number, scale = 1): Affine2D {
  return [scale, 0, 0, scale, x, y];
}

function expectPose(actual: Affine2D, expected: Affine2D): void {
  expected.forEach((value, i) => expect(actual[i]).toBeCloseTo(value, 8));
}

class FakeOverrides implements OverrideTable {
  readonly values = new Map<number, Required<OverrideValues>>();
  readonly writes = new Set<number>();

  constructor(private query: ItemQuery) {}

  set(id: number, o: OverrideValues): void {
    this.writes.add(id);
    this.values.set(id, {
      transform: IDENTITY, modulate: [1, 1, 1, 1], visible: true, frozen: false, raise: false, clipOutset: [0, 0, 0, 0],
      ...o
    });
  }
  setGlobal(id: number, pose: Affine2D): void {
    const base = this.query.displayedTransform?.(id);
    if (!base) return;
    const parent = this.query.parent(id);
    const parentOverride = parent === null ? IDENTITY : this.effective(parent);
    this.set(id, { ...this.get(id), transform: mulAffine(pose, invertAffine(mulAffine(parentOverride, base))) });
  }
  clear(id: number): void { this.values.delete(id); }
  get(id: number): Required<OverrideValues> | null { return this.values.get(id) ?? null; }
  effective(id: number): Affine2D {
    const own = this.get(id)?.transform ?? IDENTITY;
    const parent = this.query.parent(id);
    return parent === null ? own : mulAffine(own, this.effective(parent));
  }
  get size(): number { return this.values.size; }
  translate(): never { throw new Error("expected setGlobal"); }
  scaleAbout(): never { throw new Error("expected setGlobal"); }
  freeze(): never { throw new Error("unexpected freeze"); }
  cache(): never { throw new Error("unexpected cache"); }
  invalidateStatic(): never { throw new Error("unexpected invalidation"); }
  clearAll(): never { throw new Error("unexpected global clear"); }
}

interface Item {
  parent: number | null;
  pose: Affine2D | null;
  rect?: Rect;
  visible?: boolean;
  meta: ItemMeta;
}

function fixture(hostSettleFrames?: number, neighbors = false) {
  const items = new Map<number, Item>();
  function item(id: number, parent: number | null, groups: string[] = [], path: string | null = null, pose = IDENTITY): Item {
    const next = { parent, pose, meta: { id, node: true, groups, path, meta: {} } };
    items.set(id, next);
    return next;
  }

  item(ROOT, null);
  item(OTHER_ROOT, null);
  item(HAND, ROOT, [RS_GROUP_HAND_ROOT]);
  item(CONTAINER, HAND, [RS_GROUP_HAND_CONTAINER]);
  item(OTHER_CONTAINER, HAND, [RS_GROUP_HAND_CONTAINER]);
  item(PLAY, ROOT);
  const holder = item(HOLDER, CONTAINER, [RS_GROUP_HAND_HOLDER], null, at(100, 950, 0.72));
  const card = item(CARD, HOLDER, [], ".", at(100, 950, 0.72));
  card.rect = { x: 100, y: 950, w: WIDTH, h: 180 };
  item(HITBOX, HOLDER, [], "Hitbox");
  item(ART, CARD);
  const neighborParent = neighbors ? CONTAINER : OTHER_CONTAINER;
  item(LEFT_HOLDER, neighborParent, [RS_GROUP_HAND_HOLDER], null, at(20, 950, 0.72));
  item(LEFT_CARD, LEFT_HOLDER, [], ".", at(20, 950, 0.72));
  item(RIGHT_HOLDER, neighborParent, [RS_GROUP_HAND_HOLDER], null, at(220, 950, 0.72));
  item(RIGHT_CARD, RIGHT_HOLDER, [], ".", at(220, 950, 0.72));
  const arrow = item(ARROW, HAND, [RS_GROUP_TARGETING_ARROW]);
  arrow.visible = false;
  for (const [id, x] of [[RETICLE_A, 300], [RETICLE_B, 400], [RETICLE_C, 500]]) {
    const reticle = item(id, ROOT, [RS_GROUP_CREATURE_RETICLE]);
    reticle.rect = { x, y: 930, w: 50, h: 100 };
    reticle.visible = false;
  }

  const query: ItemQuery = {
    parent: (id) => items.get(id)?.parent ?? null,
    children: (id) => Uint32Array.from([...items].filter(([, value]) => value.parent === id).map(([child]) => child)),
    visible: (id) => items.has(id) && items.get(id)!.visible !== false,
    transform: (id) => items.get(id)?.pose ?? null,
    displayedTransform: (id) => items.get(id)?.pose ?? null,
    rect: (id) => items.get(id)?.rect ?? null,
    controlRect: () => null,
    subtreeRect: (id) => items.get(id)?.rect ?? null,
    meta: (id) => items.get(id)?.meta ?? null,
    hitTest: () => null
  };
  const frames = new Map<number, number>();
  const { extension, controller } = createClientCardsExtension({ frameOfSeq: seq => frames.get(seq), hostSettleFrames });
  const overrides = new FakeOverrides(query);
  const requestRedraw = vi.fn();
  const redraw = vi.fn();
  let lastDrawMs = 0;

  function reset() {
    extension.onSession!({ sessionId: "s", streamId: "s", presentation: null, itemMeta: null, requestRedraw, mouseFilter() {}, pickOrder() {} });
    extension.onItemMeta!({ form: "full", items: [...items.values()].map(value => value.meta) });
  }
  function draw(seq: number | null, now: number, hostFrame?: number) {
    lastDrawMs = now;
    if (seq !== null && hostFrame !== undefined) frames.set(seq, hostFrame);
    redraw.mockClear();
    extension.beforeDraw!({ seq, now, query, overrides, requestRedraw: redraw });
  }
  function drawThrough(at: number) {
    for (let now = lastDrawMs + 30; now < at; now += 30) draw(null, now);
    draw(null, at);
  }
  function shown(id = CARD): Affine2D {
    return mulAffine(overrides.effective(id), items.get(id)!.pose!);
  }
  function remove(...ids: number[]) {
    for (const id of ids) items.delete(id);
    extension.onItemsRemoved!(Uint32Array.from(ids));
  }
  function press(hit = HITBOX) {
    controller.down(hit, 200, 1000, 0);
    controller.sent("press", "press");
    draw(null, 0);
  }
  function drag(ack = true) {
    press();
    expect(controller.move(220, 1000, 10)).toEqual({ ack: true });
    controller.sent("drag", "drag");
    holder.parent = HAND;
    if (ack) controller.inputResult({ requestId: "drag", success: true, frame: 1 });
    draw(2, 10, 2);
  }
  function release() {
    controller.up(220, 1000, 20);
    controller.sent("release", "release");
  }

  reset();
  draw(1, 0, 1);
  return {
    extension, controller, overrides, requestRedraw, redraw, items, holder, card, arrow,
    draw, drawThrough, shown, remove, press, drag, release, reset
  };
}

describe("client card state and handover", () => {
  it("keeps focus while the capture has yet to send its drag press", () => {
    const f = fixture();
    f.controller.down(HITBOX, 200, 1000, 0);
    expect(f.controller.move(220, 1000, 5)).toEqual({ ack: false });
    f.controller.sent("press", "press");
    expect(f.controller.move(228, 1000, 10)).toEqual({ ack: true });
  });

  it("focuses through the holder hitbox or card artwork and unfocuses on lift", () => {
    for (const hit of [HITBOX, ART]) {
      const f = fixture();
      expect(f.controller.handCardFor(hit)).toBe(CARD);
      expect(f.controller.handCardFor(PLAY)).toBeNull();
      f.controller.down(PLAY, 200, 1000, 0);
      f.draw(null, 0);
      expect(f.overrides.size).toBe(0);
      f.press(hit);
      expect(f.overrides.get(CARD)?.raise).toBe(true);
      f.controller.down(LEFT_CARD, 100, 1000, 1);
      expect(f.controller.move(205, 1000, 2)).toEqual({ ack: false });
      f.controller.up(205, 1000, 3);
      f.draw(null, 3);
      f.drawThrough(3 + HANDOVER_MS);
      expect(f.overrides.size).toBe(0);
      expect([...f.overrides.writes]).toEqual([CARD]);
    }
  });

  it.each(["before", "after"])("uses the applied watermark when the release reply arrives %s the stream", order => {
    const f = fixture(3);
    f.drag();
    f.release();
    const last = f.shown();
    const reply = () => f.controller.inputResult({ requestId: "release", success: true, frame: 10 });
    if (order === "before") reply();

    f.card.parent = PLAY;
    f.card.pose = at(350, 680);
    f.remove(HOLDER);
    f.draw(3, 40, 12);
    f.draw(null, 500);
    expectPose(f.shown(), last);
    expect(f.redraw).not.toHaveBeenCalled();
    f.draw(4, 520, 13);
    if (order === "after") {
      expectPose(f.shown(), last);
      expect(f.redraw).not.toHaveBeenCalled();
      reply();
      f.draw(null, 520);
    }

    expectPose(f.shown(), last);
    f.card.pose = at(400, 700);
    f.drawThrough(580);
    expect(f.shown()[4]).toBeCloseTo((last[4] + 400) / 2);
    f.drawThrough(640);
    expect(f.overrides.get(CARD)).toBeNull();
    expect(f.shown()).toEqual(f.card.pose);
  });

  it("releases a crossing hold when the reply arrives after an unmapped applied seq", () => {
    const f = fixture();
    f.drag();
    const last = f.shown()[4];
    expect(f.controller.move(320, 1000, 20)).toEqual({ ack: true });
    f.controller.sent("enter", "crossing");
    f.draw(3, 30, 3);
    f.draw(4, 40);
    f.controller.inputResult({ requestId: "enter", success: true, frame: 2 });
    f.draw(null, 41);
    expect(f.redraw).toHaveBeenCalled();
    f.drawThrough(41 + RESUME_MS);
    expect(f.shown()[4]).toBeCloseTo(last + 100);
  });

  it("settles a release refused at the watermark even after a later picture", () => {
    const f = fixture();
    f.drag();
    f.release();
    f.holder.parent = CONTAINER;
    f.card.pose = at(30, 1000);
    f.draw(3, 30, 3);
    f.holder.parent = HAND;
    f.draw(4, 40, 4);
    f.controller.inputResult({ requestId: "release", success: true, frame: 2 });
    f.draw(null, 41);
    f.drawThrough(41 + HANDOVER_MS);
    expect(f.overrides.get(CARD)).toBeNull();
  });

  it("blocks a drag whose return appears only at the watermark before a late reply", () => {
    const f = fixture();
    f.drag(false);
    f.holder.parent = CONTAINER;
    f.draw(3, 30, 3);
    f.holder.parent = HAND;
    f.draw(4, 40, 4);
    f.draw(5, 50);
    f.controller.inputResult({ requestId: "drag", success: true, frame: 2 });
    f.draw(null, 51);
    f.drawThrough(51 + HANDOVER_MS);
    expect(f.overrides.get(CARD)).toBeNull();
    expect(f.controller.move(320, 1000, 180)).toEqual({ ack: false });
  });

  it("does not settle on host parentage or elapsed time without a watermark", () => {
    const f = fixture();
    f.drag();
    f.release();
    const last = f.shown();
    f.holder.parent = CONTAINER;
    f.card.pose = at(20, 1040);
    f.draw(3, 10_000, 100);
    f.controller.inputResult({ requestId: "release", success: true });
    f.draw(4, 20_000, 200);
    expectPose(f.shown(), last);
    expect(f.redraw).not.toHaveBeenCalled();
  });

  it("blocks a zero-energy drag on a return four seqs after the detach", () => {
    const f = fixture();
    f.drag();
    expect(f.controller.move(245, 1000, 20)).toEqual({ ack: false });
    for (const seq of [3, 4, 5]) f.draw(seq, seq * 20, seq);
    const last = f.shown();
    f.holder.parent = CONTAINER;
    f.draw(6, 120, 6);
    expectPose(f.shown(), last);
    f.drawThrough(180);
    expect(f.shown()[4]).toBeCloseTo((last[4] + 100) / 2);
    f.drawThrough(240);
    expect(f.overrides.get(CARD)).toBeNull();
    f.controller.down(LEFT_CARD, 200, 1000, 241);
    expect(f.controller.move(400, 1000, 251)).toEqual({ ack: false });
    f.controller.up(400, 1000, 252);
    f.draw(null, 260);
    f.press();
    expect(f.overrides.get(CARD)?.raise).toBe(true);
  });

  it("hands off to the host while aiming and holds until the host resolves a targeting release", () => {
    const f = fixture();
    f.drag();
    const last = f.shown();
    f.arrow.visible = true;
    f.card.pose = at(230, 900);
    f.draw(3, 15, 3);
    expectPose(f.shown(), last);
    f.drawThrough(15 + HANDOVER_MS);
    expect(f.overrides.get(CARD)).toBeNull();
    expect(f.controller.move(310, 1000, 145)).toEqual({ ack: true });
    f.controller.sent("aim", "crossing");
    f.controller.inputResult({ requestId: "aim", success: true, frame: 4 });
    f.draw(4, 153, 5);
    expect(f.overrides.get(CARD)).toBeNull();

    f.release();
    f.controller.inputResult({ requestId: "release", success: true, frame: 5 });
    f.draw(5, 160, 6);
    f.controller.cancel();
    f.arrow.visible = false;
    f.card.pose = at(100, 950);
    f.draw(6, 170, 7);
    expect(f.shown()[4]).toBeCloseTo(230);
    expect(f.redraw).not.toHaveBeenCalled();
    f.holder.parent = CONTAINER;
    f.draw(7, 180, 8);
    expect(f.shown()[4]).toBeCloseTo(230);
    f.drawThrough(240);
    expect(f.shown()[4]).toBeCloseTo(165);
    f.drawThrough(300);
    expect(f.overrides.get(CARD)).toBeNull();
    expect(f.overrides.writes.has(HOLDER)).toBe(false);
    expect(f.overrides.writes.has(ARROW)).toBe(false);
  });

  it("confirms a previously settled targeting release when the holder is freed", () => {
    const f = fixture();
    f.drag();
    f.arrow.visible = true;
    f.draw(3, 15, 3);
    f.release();
    f.controller.inputResult({ requestId: "release", success: true, frame: 3 });
    f.draw(4, 22, 4);
    const last = f.shown();
    f.card.parent = PLAY;
    f.card.pose = at(300, 550);
    f.remove(HOLDER);
    f.draw(5, 30, 5);
    expectPose(f.shown(), last);
    f.drawThrough(30 + HANDOVER_MS);
    expect(f.overrides.get(CARD)).toBeNull();
  });

  it.each(["press", "release"] as const)("returns immediately on a failed %s reply", edge => {
    const f = fixture();
    if (edge === "press") f.press();
    else {
      f.drag();
      f.release();
    }
    const last = f.shown();
    f.card.pose = at(30, 1000);
    f.controller.inputResult({ requestId: edge, success: false });
    f.draw(null, 30);
    expectPose(f.shown(), last);
    f.drawThrough(90);
    expect(f.shown()[4]).toBeCloseTo((last[4] + 30) / 2);
    f.drawThrough(150);
    expect(f.overrides.get(CARD)).toBeNull();
  });

  it("returns an unsent release without waiting for host frames", () => {
    const f = fixture();
    f.drag();
    const last = f.shown();
    f.controller.up(220, 1000, 20);
    f.controller.unsent("release");
    f.holder.parent = CONTAINER;
    f.card.pose = at(30, 1000);
    f.draw(null, 21);
    expectPose(f.shown(), last);
    f.drawThrough(21 + HANDOVER_MS);
    expect(f.overrides.get(CARD)).toBeNull();
    expect(f.shown()).toEqual(f.card.pose);
  });

  it("keeps a handover at its furthest progress when draw time goes backwards", () => {
    const f = fixture();
    f.drag();
    f.release();
    const last = f.shown()[4];
    f.card.pose = at(last + HANDOVER_MS, 950);
    f.controller.inputResult({ requestId: "release", success: false });
    f.draw(null, 30);
    f.draw(null, 60);
    expect(f.shown()[4]).toBeCloseTo(last + 30);
    f.draw(null, 49);
    expect(f.shown()[4]).toBeCloseTo(last + 30);
    f.draw(null, 55);
    expect(f.shown()[4]).toBeCloseTo(last + 30);
    f.draw(null, 61);
    expect(f.shown()[4]).toBeCloseTo(last + 31);
  });

  it("advances a handover by at most 33 ms after a 138 ms draw gap", () => {
    const f = fixture();
    f.drag();
    f.release();
    const last = f.shown()[4];
    f.card.pose = at(last + HANDOVER_MS, 950);
    f.controller.inputResult({ requestId: "release", success: false });
    f.draw(null, 30);
    f.draw(null, 168);
    expect(f.shown()[4]).toBeCloseTo(last + 33);
    expect(f.redraw).toHaveBeenCalled();
    f.draw(null, 184);
    expect(f.shown()[4]).toBeCloseTo(last + 49);
  });

  it("keeps an unsent press from starting a drag", () => {
    const f = fixture();
    f.controller.down(HITBOX, 200, 1000, 0);
    f.draw(null, 0);
    expect(f.overrides.get(CARD)?.raise).toBe(true);
    f.controller.unsent("press");
    expect(f.controller.move(310, 1000, 10)).toEqual({ ack: false });
    f.draw(null, 10);
    f.drawThrough(10 + HANDOVER_MS);
    expect(f.overrides.get(CARD)).toBeNull();
  });

  it("takes over a returning card from its last drawn pose on a second touch", () => {
    const f = fixture();
    f.press();
    const focusY = f.shown()[5];
    f.controller.up(200, 1000, 10);
    f.draw(null, 10);
    f.draw(null, 40);
    const last = f.shown();
    f.controller.down(HITBOX, 200, 1000, 40);
    f.controller.sent("second-press", "press");
    f.draw(null, 40);
    expectPose(f.shown(), last);
    expect(f.controller.move(230, 1000, 50)).toEqual({ ack: true });
    f.draw(null, 50);
    expectPose(f.shown(), [last[0], last[1], last[2], last[3], last[4] + 30, focusY]);
    expect(f.controller.move(250, 1000, 60)).toEqual({ ack: false });
    f.draw(null, 60 + HANDOVER_MS);
    expect(f.shown()[4]).toBeCloseTo(last[4] + 50);
    expect(f.overrides.get(CARD)?.raise).toBe(true);
  });

  it.each(["released", "hostTargeting"])("keeps a %s card owned by its pending release on a new touch", phase => {
    const f = fixture();
    f.drag();
    f.release();
    if (phase === "hostTargeting") {
      f.arrow.visible = true;
      f.controller.inputResult({ requestId: "release", success: true, frame: 2 });
      f.draw(3, 30, 3);
    }
    const last = f.shown();
    f.controller.down(HITBOX, 200, 1000, 40);
    f.controller.sent("second-press", "press");
    expect(f.controller.move(250, 1000, 50)).toEqual({ ack: false });
    f.draw(null, 50 + HANDOVER_MS);
    expectPose(f.shown(), last);
  });

  it("releases the finger while keeping different card plays pending", () => {
    const f = fixture();
    f.drag();
    f.release();
    f.controller.down(LEFT_CARD, 20, 1000, 22);
    f.controller.sent("second-press", "press");
    expect(f.controller.move(40, 1000, 24)).toEqual({ ack: true });
    f.items.get(LEFT_HOLDER)!.parent = HAND;
    f.draw(3, 30, 3);
    f.controller.up(40, 1000, 32);
    f.controller.sent("second-release", "release");
    expect(f.overrides.get(CARD)?.raise).toBe(true);
    expect(f.overrides.get(LEFT_CARD)?.raise).toBe(true);
    f.controller.inputResult({ requestId: "second-release", success: false });
    f.draw(null, 40);
    f.drawThrough(160);
    expect(f.overrides.get(LEFT_CARD)).toBeNull();
    expect(f.overrides.get(CARD)?.raise).toBe(true);
  });

  it.each(["card", "both", "root", "null pose"])("drops ownership immediately on %s removal or loss", mode => {
    const f = fixture();
    f.drag();
    f.release();
    if (mode === "card") f.remove(CARD);
    if (mode === "both") f.remove(HOLDER, CARD);
    if (mode === "card" || mode === "both") expect(f.overrides.get(CARD)).toBeNull();
    if (mode === "root") f.card.parent = OTHER_ROOT;
    if (mode === "null pose") f.card.pose = null;
    f.controller.inputResult({ requestId: "release", success: true, frame: 2 });
    f.draw(3, 30, 3);
    expect(f.overrides.get(CARD)).toBeNull();
    expect(f.redraw).not.toHaveBeenCalled();
  });

  it("clears session ownership, the active finger and old replies", () => {
    const f = fixture();
    f.drag();
    f.release();
    f.controller.down(LEFT_CARD, 20, 1000, 25);
    f.draw(null, 26);
    f.reset();
    expect(f.overrides.size).toBe(0);
    f.requestRedraw.mockClear();
    f.controller.inputResult({ requestId: "release", success: true, frame: 2 });
    expect(f.requestRedraw).not.toHaveBeenCalled();
    expect(f.controller.move(500, 1000, 26)).toEqual({ ack: false });
    f.draw(3, 30, 3);
    expect(f.overrides.size).toBe(0);
  });

  it.each([0.5, 1])("bounds a static return of %s card widths at 16.7 ms cadence", widths => {
    const f = fixture();
    f.drag();
    f.release();
    const [, , , , x, y] = f.shown();
    f.card.pose = at(x - WIDTH * widths, y);
    f.holder.parent = CONTAINER;
    f.controller.inputResult({ requestId: "release", success: true, frame: 2 });
    f.draw(3, 30, 3);
    let previous = f.shown();
    let worst = 0;
    for (let present = 1; present <= 8; present++) {
      f.draw(null, 30 + present * 16.7);
      if (present < 8) expect(f.overrides.get(CARD)).not.toBeNull();
      const current = f.shown();
      worst = Math.max(worst, Math.hypot(current[4] - previous[4], current[5] - previous[5]));
      previous = current;
    }
    expect(f.overrides.get(CARD)).toBeNull();
    if (widths === 0.5) expect(worst).toBeLessThanOrEqual(WIDTH / 8);
    else expect(worst).toBeCloseTo(16.7);
  });
});

describe("client card boundary holds", () => {
  it("holds through a quick entry and exit, then resumes on the exit watermark", () => {
    const f = fixture();
    f.drag();
    const last = f.shown()[4];
    expect(f.controller.move(320, 1000, 20)).toEqual({ ack: true });
    f.controller.sent("enter", "crossing");
    expect(f.controller.move(360, 1000, 21)).toEqual({ ack: true });
    f.controller.sent("leave", "crossing");
    f.controller.inputResult({ requestId: "enter", success: true, frame: 3 });
    f.controller.inputResult({ requestId: "leave", success: true, frame: 4 });
    f.draw(3, 37, 4);
    expect(f.shown()[4]).toBeCloseTo(last);
    expect(f.redraw).not.toHaveBeenCalled();
    f.draw(4, 54, 5);
    expect(f.shown()[4]).toBeCloseTo(last);
    f.draw(null, 54 + RESUME_MS / 2);
    expect(f.shown()[4]).toBeCloseTo(last + 70);
    f.draw(null, 54 + RESUME_MS);
    expect(f.shown()[4]).toBeCloseTo(last + 140);
  });

  it("replaces B's pending wait with C's crossing in one sample", () => {
    const f = fixture();
    f.drag();
    const last = f.shown()[4];
    expect(f.controller.move(420, 1000, 20)).toEqual({ ack: true });
    f.controller.sent("b", "crossing");
    f.controller.inputResult({ requestId: "b", success: true, frame: 2 });
    expect(f.controller.move(520, 1000, 21)).toEqual({ ack: true });
    f.controller.sent("c", "crossing");
    f.draw(3, 30, 3);
    expect(f.redraw).not.toHaveBeenCalled();
    f.draw(4, 50, 4);
    expect(f.shown()[4]).toBeCloseTo(last);
    f.controller.inputResult({ requestId: "c", success: true, frame: 3 });
    f.draw(null, 51);
    expect(f.shown()[4]).toBeCloseTo(last);
    f.drawThrough(51 + RESUME_MS);
    expect(f.shown()[4]).toBeCloseTo(last + 300);
  });

  it("ends a failed crossing without waiting for a host frame", () => {
    const f = fixture();
    f.drag();
    const last = f.shown()[4];
    expect(f.controller.move(320, 1000, 20)).toEqual({ ack: true });
    f.controller.sent("rejected", "crossing");
    f.controller.inputResult({ requestId: "rejected", success: false });
    f.draw(null, 25);
    expect(f.shown()[4]).toBeCloseTo(last);
    f.draw(null, 25 + RESUME_MS / 2);
    expect(f.shown()[4]).toBeCloseTo(last + 50);
    f.draw(null, 25 + RESUME_MS);
    expect(f.shown()[4]).toBeCloseTo(last + 100);
  });

  it("advances drag resume by at most 33 ms after a 138 ms draw gap", () => {
    const f = fixture();
    f.drag();
    const last = f.shown()[4];
    expect(f.controller.move(320, 1000, 20)).toEqual({ ack: true });
    f.controller.unsent("crossing");
    f.draw(null, 21);
    f.draw(null, 159);
    expect(f.shown()[4]).toBeCloseTo(last + 100 * 33 / RESUME_MS);
    expect(f.redraw).toHaveBeenCalled();
    f.draw(null, 175);
    expect(f.shown()[4]).toBeCloseTo(last + 100 * 49 / RESUME_MS);
  });

  it("resumes following after an unsent crossing without waiting for a host frame", () => {
    const f = fixture();
    f.drag();
    const last = f.shown();
    expect(f.controller.move(320, 1000, 20)).toEqual({ ack: true });
    f.controller.unsent("crossing");
    f.draw(null, 21);
    expectPose(f.shown(), last);
    f.drawThrough(21 + RESUME_MS);
    expect(f.shown()[4]).toBeCloseTo(last[4] + 100);
  });

  it("releases the hold and hands neighbours back after an unsent drag edge", () => {
    const f = fixture(undefined, true);
    f.press();
    const last = f.shown();
    expect(f.controller.move(310, 1000, 10)).toEqual({ ack: true });
    f.draw(null, 10);
    f.drawThrough(70);
    expect(f.shown(LEFT_CARD)[4]).toBeCloseTo(40);
    f.controller.unsent("drag");
    expect(f.controller.move(330, 1000, 71)).toEqual({ ack: false });
    f.draw(null, 71);
    expectPose(f.shown(), last);
    f.drawThrough(71 + HANDOVER_MS);
    expect(f.shown()[4]).toBeCloseTo(last[4] + 130);
    expect(f.overrides.get(LEFT_CARD)).toBeNull();
    expect(f.overrides.get(RIGHT_CARD)).toBeNull();
  });

  it("uses the drag acknowledgement if the drag-start sample also crosses a boundary", () => {
    const f = fixture();
    f.press();
    const last = f.shown()[4];
    expect(f.controller.move(310, 1000, 10)).toEqual({ ack: true });
    f.controller.sent("drag", "drag");
    f.holder.parent = HAND;
    f.controller.move(325, 1000, 20);
    f.controller.inputResult({ requestId: "drag", success: true, frame: 2 });
    f.draw(2, 22, 2);
    expect(f.shown()[4]).toBeCloseTo(last);
    f.draw(3, 30, 3);
    f.drawThrough(30 + RESUME_MS);
    expect(f.shown()[4]).toBeCloseTo(last + 125);
  });

  it("uses the play-zone line with hysteresis on exit", () => {
    const f = fixture();
    f.drag();
    expect(f.controller.move(220, 905, 20)).toEqual({ ack: false });
    expect(f.controller.move(220, 899, 21)).toEqual({ ack: true });
    expect(f.controller.move(220, 910, 22)).toEqual({ ack: false });
    expect(f.controller.move(220, 939, 23)).toEqual({ ack: false });
    expect(f.controller.move(220, 941, 24)).toEqual({ ack: true });
  });
});

describe("client card geometry", () => {
  it("predicts the focus lift through the displayed parent chain and retained holder override", () => {
    const f = fixture();
    const parent: Affine2D = [0, 1.5, -1.5, 0, 360, 80];
    const cardLocal = at(10, 15);
    f.items.get(CONTAINER)!.pose = parent;
    f.holder.pose = mulAffine(parent, at(100, 900, 0.72));
    f.card.pose = mulAffine(f.holder.pose, cardLocal);
    f.overrides.set(HOLDER, { transform: at(0, -25) });

    f.press();
    const focus: Affine2D = [0, 1.5, -1.5, 0, -699, 220];
    expectPose(f.shown(), focus);
    expect(f.overrides.get(CARD)?.raise).toBe(true);
    f.holder.pose = mulAffine(parent, at(110, 690));
    f.card.pose = mulAffine(f.holder.pose, cardLocal);
    f.draw(null, 20);
    expectPose(f.shown(), focus);
    f.draw(2, 30, 2);
    expectPose(f.shown(), focus);
    f.overrides.set(HOLDER, { transform: at(0, -35) });
    f.drawThrough(30 + HANDOVER_MS / 2);
    expect(f.shown()[5]).toBeCloseTo(222.5);
    f.drawThrough(30 + HANDOVER_MS);
    expect(f.overrides.get(CARD)).toBeNull();
    expect(f.shown()[5]).toBeCloseTo(225);
  });

  it("keeps the grab offset across the drag threshold and holds the last drawn pose on release", () => {
    const f = fixture();
    f.press();
    const focus = f.shown();
    expect(f.controller.move(206, 1002, 10)).toEqual({ ack: false });
    expect(f.controller.move(215, 995, 20)).toEqual({ ack: true });
    expect(f.controller.move(200, 1000, 21)).toEqual({ ack: false });
    f.draw(null, 21);
    expectPose(f.shown(), focus);
    expect(f.overrides.get(CARD)?.raise).toBe(true);

    expect(f.controller.move(236, 976, 30)).toEqual({ ack: false });
    f.draw(null, 30);
    const dragged = f.shown();
    expect(dragged[4]).toBeCloseTo(focus[4] + 36);
    expect(dragged[5]).toBeCloseTo(focus[5] - 24);
    f.controller.move(246, 966, 31);
    f.controller.up(250, 962, 32);
    f.controller.sent("release", "release");
    f.draw(null, 33);
    expectPose(f.shown(), dragged);
    expect(f.overrides.get(CARD)?.raise).toBe(true);
    f.controller.inputResult({ requestId: "release", success: false });
    f.draw(null, 35);
    f.drawThrough(35 + HANDOVER_MS);
    expect(f.overrides.get(CARD)).toBeNull();
  });

  it("follows a single large first move at the touch-down offset", () => {
    const f = fixture();
    f.press();
    const focus = f.shown();
    expect(f.controller.move(580, 980, 10)).toEqual({ ack: true });
    f.draw(null, 10);
    expect(f.shown()[4]).toBeCloseTo(focus[4] + 380);
    expect(f.shown()[5]).toBeCloseTo(focus[5] - 20);
  });

  it("moves neighbours toward the gap until their host pose reaches it or stabilizes after the watermark", () => {
    const f = fixture(undefined, true);
    f.drag();
    f.drawThrough(70);
    expect(f.shown(LEFT_CARD)[4]).toBeCloseTo(40);
    expect(f.shown(RIGHT_CARD)[4]).toBeCloseTo(190);
    expect(f.overrides.get(LEFT_CARD)?.raise).toBe(false);

    f.items.get(LEFT_CARD)!.pose = at(65, 950, 0.72);
    f.items.get(RIGHT_CARD)!.pose = at(210, 950, 0.72);
    f.draw(3, 80, 3);
    expect(f.shown(LEFT_CARD)[4]).toBeCloseTo(40);
    expect(f.shown(RIGHT_CARD)[4]).toBeCloseTo(185);
    f.drawThrough(140);
    expect(f.shown(LEFT_CARD)[4]).toBeCloseTo(52.5);
    expect(f.shown(RIGHT_CARD)[4]).toBeCloseTo(160);

    f.draw(4, 150, 4);
    expect(f.shown(RIGHT_CARD)[4]).toBeCloseTo(160);
    f.drawThrough(200);
    expect(f.overrides.get(LEFT_CARD)).toBeNull();
    f.drawThrough(270);
    expect(f.overrides.get(RIGHT_CARD)).toBeNull();
    expect(f.shown(RIGHT_CARD)[4]).toBeCloseTo(210);
    expect([...f.overrides.writes].sort()).toEqual([CARD, LEFT_CARD, RIGHT_CARD].sort());
  });

  it("uses earlier applied reflow evidence when the drag reply arrives late", () => {
    const f = fixture(undefined, true);
    f.drag(false);
    f.draw(3, 40, 3);
    f.items.get(RIGHT_CARD)!.pose = at(210, 950, 0.72);
    f.draw(4, 70, 4);
    const last = f.shown(RIGHT_CARD);
    f.controller.inputResult({ requestId: "drag", success: true, frame: 1 });
    f.draw(null, 80);
    expectPose(f.shown(RIGHT_CARD), last);
    f.drawThrough(140);
    expect(f.shown(RIGHT_CARD)[4]).toBeCloseTo((last[4] + 210) / 2);
    f.drawThrough(200);
    expect(f.overrides.get(RIGHT_CARD)).toBeNull();
  });

  it("hands neighbours over after consecutive unmapped seqs beyond the watermark", () => {
    const f = fixture(undefined, true);
    f.drag();
    f.items.get(RIGHT_CARD)!.pose = at(210, 950, 0.72);
    f.draw(3, 40);
    f.items.get(RIGHT_CARD)!.pose = at(205, 950, 0.72);
    f.draw(4, 70);
    const last = f.shown(RIGHT_CARD);
    f.draw(5, 80);
    expectPose(f.shown(RIGHT_CARD), last);
    f.drawThrough(80 + HANDOVER_MS);
    expect(f.overrides.get(RIGHT_CARD)).toBeNull();
  });

  it.each(["blocked drag", "refused release"])("returns neighbours from their last drawn positions after a %s", outcome => {
    const f = fixture(undefined, true);
    f.drag();
    f.drawThrough(70);
    const left = f.shown(LEFT_CARD);
    if (outcome === "refused release") {
      f.release();
      f.controller.inputResult({ requestId: "release", success: true, frame: 2 });
    }
    f.holder.parent = CONTAINER;
    f.draw(3, 90, 3);
    expectPose(f.shown(LEFT_CARD), left);
    f.drawThrough(150);
    expect(f.shown(LEFT_CARD)[4]).toBeCloseTo(30);
    f.drawThrough(210);
    expect(f.overrides.size).toBe(0);
  });

  it("records the first local draw once per touch, including a press id bound after first draw", () => {
    const f = fixture();
    const reaction = vi.mocked(pageLatProbe!.localReaction);
    reaction.mockClear();
    f.controller.down(HITBOX, 200, 1000, 10);
    f.draw(null, 18);
    f.draw(null, 22);
    expect(reaction).not.toHaveBeenCalled();
    f.controller.sent("first", "press");
    f.controller.move(230, 1000, 30);
    f.draw(null, 35);
    f.controller.cancel();
    f.draw(null, 40);
    f.drawThrough(160);

    f.controller.down(HITBOX, 200, 1000, 165);
    f.controller.sent("second", "press");
    f.draw(null, 170);
    f.draw(null, 180);
    expect(reaction.mock.calls).toEqual([["first", 18], ["second", 170]]);
  });
});
