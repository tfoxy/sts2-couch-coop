import { describe, expect, it, vi } from "vitest";
import { recordPredictionTraces } from "./predictionTraces";
import {
  invertAffine, mulAffine, type Affine2D, type ItemMeta, type ItemQuery, type OverrideTable, type OverrideValues,
  type Rect
} from "@scenewire/render-stream-client";
import { BATCH_QUERY, type BatchItemQuery } from "@render-stream-test/extensions";
import { pageLatProbe } from "@/mirror/latProbe";
import { HELD_CARD_DRAG_LIFT_PX, HELD_CARD_PEEK_LIFT_PX } from "@/mirror/raise/constants";
import { createClientCardsExtension, RESUME_MS } from "@/stream-ext/clientCards";
import { createHandTargets, type HandTargets } from "@/stream-ext/handTargets";
import {
  RS_GROUP_CREATURE_RETICLE, RS_GROUP_HAND_CONTAINER, RS_GROUP_HAND_HOLDER, RS_GROUP_HAND_ROOT, RS_GROUP_TARGETING_ARROW
} from "@/stream-ext/groups";

vi.mock("@/mirror/latProbe", () => ({ pageLatProbe: { localReaction: vi.fn() } }));

const ROOT = 1, HAND = 2, CONTAINER = 3, PLAY = 4, OTHER_ROOT = 5;
const OTHER_CONTAINER = 6, NON_CARD = 7;
const HOLDER = 10, CARD = 11, HITBOX = 12, ART = 13, HAND_INDEX = 14;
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

function corners({ x, y, w, h }: Rect, [a, b, c, d, tx, ty]: Affine2D): number[][] {
  return [[x, y], [x + w, y], [x, y + h], [x + w, y + h]].map(([u, v]) => [a * u + c * v + tx, b * u + d * v + ty]);
}

function cornerStep(rect: Rect, previous: Affine2D, current: Affine2D): number {
  const next = corners(rect, current);
  return Math.max(...corners(rect, previous).map(([x, y], i) => Math.hypot(next[i][0] - x, next[i][1] - y)));
}

function bounds(rect: Rect, pose: Affine2D): Rect {
  const points = corners(rect, pose);
  const xs = points.map(([x]) => x);
  const ys = points.map(([, y]) => y);
  const x = Math.min(...xs);
  const y = Math.min(...ys);
  return { x, y, w: Math.max(...xs) - x, h: Math.max(...ys) - y };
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

function fixture(
  hostSettleFrames?: number, neighbors = false, raiseHeldCard?: () => boolean,
  options: { handTargets?: HandTargets; presentation?: readonly [number, number] } = {}
) {
  const items = new Map<number, Item>();
  const holderTweens = new Map<number, Affine2D>();
  function item(id: number, parent: number | null, groups: string[] = [], path: string | null = null, pose = IDENTITY): Item {
    const next = { parent, pose, meta: { id, node: true, groups, path, meta: {} } };
    items.set(id, next);
    return next;
  }

  item(ROOT, null);
  item(OTHER_ROOT, null);
  item(HAND, ROOT, [RS_GROUP_HAND_ROOT]);
  item(CONTAINER, HAND, [RS_GROUP_HAND_CONTAINER], null, at(0, 950));
  item(OTHER_CONTAINER, HAND, [RS_GROUP_HAND_CONTAINER]);
  item(PLAY, ROOT);
  item(NON_CARD, ROOT);
  const holder = item(HOLDER, CONTAINER, [RS_GROUP_HAND_HOLDER], null, at(100, 950, 0.72));
  const card = item(CARD, HOLDER, [], ".", at(100, 950, 0.72));
  card.rect = { x: 0, y: 0, w: WIDTH, h: 180 };
  item(HITBOX, HOLDER, [], "Hitbox");
  item(ART, CARD);
  item(HAND_INDEX, HOLDER, [], "HandIndex", at(100, 830, 0.72));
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

  const rectOf = (id: number) => {
    const item = items.get(id);
    return item?.rect && item.pose ? bounds(item.rect, item.pose) : null;
  };
  const query: ItemQuery = {
    parent: (id) => items.get(id)?.parent ?? null,
    children: (id) => Uint32Array.from([...items].filter(([, value]) => value.parent === id).map(([child]) => child)),
    visible: (id) => items.has(id) && items.get(id)!.visible !== false,
    transform: (id) => items.get(id)?.pose ?? null,
    displayedTransform: (id) => {
      const ownTween = holderTweens.get(id);
      if (ownTween) return ownTween;
      const item = items.get(id);
      if (!item?.pose) return null;
      const parentTween = item.parent === null ? undefined : holderTweens.get(item.parent);
      const parentPose = item.parent === null ? null : items.get(item.parent)?.pose;
      return parentTween && parentPose ? mulAffine(parentTween, mulAffine(invertAffine(parentPose), item.pose)) : item.pose;
    },
    rect: rectOf,
    controlRect: () => null,
    subtreeRect: rectOf,
    meta: (id) => items.get(id)?.meta ?? null,
    hitTest: () => null
  };
  const frames = new Map<number, number>();
  const { extension, controller } = createClientCardsExtension({
    frameOfSeq: seq => frames.get(seq), hostSettleFrames, raiseHeldCard, handTargets: options.handTargets
  });
  const overrides = new FakeOverrides(query);
  const requestRedraw = vi.fn();
  const redraw = vi.fn();
  let lastDrawMs = 0;

  function reset() {
    extension.onSession!({ sessionId: "s", streamId: "s", presentation: options.presentation ?? null, itemMeta: null, requestRedraw, mouseFilter() {}, pickOrder() {} });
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
  function poseEntry(id = CARD) {
    const holder = id === LEFT_CARD ? LEFT_HOLDER : id === RIGHT_CARD ? RIGHT_HOLDER : HOLDER;
    return overrides.get(query.parent(id) === holder ? holder : id);
  }
  function drawUntilReleased(id = CARD) {
    for (let present = 0; present < 40 && poseEntry(id); present++) draw(null, lastDrawMs + 16.7);
    expect(poseEntry(id)).toBeNull();
  }
  function shown(id = CARD): Affine2D {
    return mulAffine(overrides.effective(id), query.displayedTransform!(id)!);
  }
  function remove(...ids: number[]) {
    for (const id of ids) items.delete(id);
    extension.onItemsRemoved!(Uint32Array.from(ids));
  }
  function press(hit = HITBOX, y = 1000) {
    controller.down(hit, 200, y, 0);
    controller.sent("press", "press");
    draw(null, 0);
  }
  function drag(ack = true, [x, y] = [220, 1000]) {
    press(HITBOX, y);
    expect(controller.move(x, y, 10)).toEqual({ ack: true });
    controller.sent("drag", "drag");
    holder.parent = HAND;
    if (ack) controller.inputResult({ requestId: "drag", success: true, frame: 1 });
    draw(2, 10, 2);
  }
  function release([x, y] = [220, 1000]) {
    controller.up(x, y, 20);
    controller.sent("release", "release");
  }

  reset();
  draw(1, 0, 1);
  return {
    extension, controller, query, overrides, requestRedraw, redraw, items, holder, card, arrow, holderTweens,
    draw, drawThrough, drawUntilReleased, poseEntry, shown, remove, press, drag, release, reset
  };
}

function returningCard() {
  const f = fixture();
  f.drag();
  f.release();
  f.controller.inputResult({ requestId: "release", success: false });
  return { ...f, last: f.shown() };
}

function risingFocusedCard() {
  const f = fixture();
  f.controller.down(HITBOX, 200, 1000, 0);
  f.draw(null, 0);
  f.controller.sent("focus", "focus");
  f.controller.up(200, 1000, 10);
  f.controller.inputResult({ requestId: "focus", success: true, frame: 1 });
  f.holder.pose = f.card.pose = at(100, 900);
  f.draw(2, 20, 2);
  expectPose(f.shown(), at(100, 741));
  return f;
}

function releasedCard(neighbors = false) {
  const f = fixture(undefined, neighbors);
  f.drag(true, [130, 740]);
  f.controller.inputResult({ requestId: "press", success: true, frame: 1 });
  f.release([130, 740]);
  return f;
}

const CARD_FRAME: Rect = { x: -150, y: -211, w: 300, h: 422 };
const CARD_SUBTREE_WITH_OVERHANG: Rect = { x: -381, y: -379, w: 759, h: 759 };

function useCardSubtree(f: ReturnType<typeof returningCard>, rect: Rect): void {
  f.card.rect = undefined;
  f.query.controlRect = id => id === CARD && f.card.pose
    ? { x: f.card.pose[4], y: f.card.pose[5], w: 0, h: 0 } : null;
  f.query.subtreeRect = id => id === CARD && f.card.pose ? bounds(rect, f.card.pose) : null;
}

describe("client cards held lift", () => {
  function liftedDrag(enabled = true) {
    const f = fixture(undefined, false, () => enabled);
    f.press();
    const pickup = at(220, 1000);
    expect(f.controller.move(220, 1000, 10)).toEqual({ ack: true });
    f.controller.setHeld(HITBOX, 1000, "drag");
    f.controller.sent("drag", "drag");
    f.holder.parent = HAND;
    f.holder.pose = f.card.pose = pickup;
    f.draw(2, 10, 2);
    return { ...f, pickup };
  }

  it.each([true, false])("applies the pickup lift only when enabled (%s)", enabled => {
    const f = liftedDrag(enabled);
    const expectedY = f.pickup[5] - (enabled ? HELD_CARD_DRAG_LIFT_PX : 0);
    expectPose(f.shown(), at(f.pickup[4], expectedY));
  });

  it.each([
    ["stays lifted after a flick returns to 880", 1020, 1020, [853, 520, 880], HELD_CARD_DRAG_LIFT_PX],
    ["drops right at the line", 1020, 1020, [1010, 520, 920], 0],
    ["stays down at 940", 1020, 1020, [1010, 520, 940], 0],
    ["lifts again on re-entry", 1020, 1020, [853, 520, 940, 880], HELD_CARD_DRAG_LIFT_PX],
    ["uses the mapped press for the lift", 1020, 970, [1010, 520, 900], 0],
    ["uses the clamped line for a high grab", 853, 853, [730, 520, 790], HELD_CARD_DRAG_LIFT_PX],
    ["remembers a crossing before the first draw", 1020, 1020, [853, 940], 0, false]
  ] as const)("%s", (_name, drawnPressY, pressY, samples, lift, drawEachMove: boolean = true) => {
    const raised = fixture(undefined, false, () => true);
    const plain = fixture();
    for (const f of [raised, plain]) {
      f.controller.down(HITBOX, 200, drawnPressY, 0, pressY);
      f.controller.sent("press", "press");
    }
    for (const [i, y] of samples.entries()) {
      for (const f of [raised, plain]) {
        const edge = i === 0 ? "drag" : "crossing";
        if (f.controller.move(220, y, 20 + i).ack) f.controller.sent(`move-${i}`, edge);
        f.controller.setHeld(CARD, y, "drag");
        if (drawEachMove || i === samples.length - 1) f.draw(null, 20 + i);
      }
    }
    const [a, b, c, d, x, y] = plain.shown();
    expectPose(raised.shown(), [a, b, c, d, x, y - lift]);
  });

  it("starts the targeting handover at the unlifted pose", () => {
    const f = liftedDrag();
    f.arrow.visible = true;
    f.card.pose = at(230, 900);
    f.draw(3, 15, 3);
    expectPose(f.shown(), f.pickup);
    f.drawUntilReleased();
    expectPose(f.shown(), f.card.pose);
  });

  it("pins the last drawn pose on release and removes the lift when an arrow arrives", () => {
    const f = liftedDrag();
    const drawn = f.shown();
    f.controller.move(250, 950, 15);
    f.controller.setHeld(CARD, 950, "drag");
    f.release();
    f.controller.setHeld(null, 0, "drag");
    f.draw(null, 20);
    expectPose(f.shown(), drawn);
    f.arrow.visible = true;
    f.draw(3, 25, 3);
    expectPose(f.shown(), f.pickup);
  });

  it("removes the remaining lift when an arrow arrives during the host-held handover", () => {
    const f = liftedDrag();
    f.release();
    f.controller.inputResult({ requestId: "release", success: true, frame: 2 });
    f.card.pose = at(f.pickup[4], f.pickup[5] + 200);
    f.draw(3, 30, 3);
    f.draw(null, 46);
    expect(f.shown()[5]).toBeCloseTo(f.pickup[5] - HELD_CARD_DRAG_LIFT_PX + 30);
    f.arrow.visible = true;
    f.draw(4, 60, 4);
    // The last step moved 30 px along the 500 px gap. Of that, 12 px was movement of the unlifted pose.
    expectPose(f.shown(), at(f.pickup[4], f.pickup[5] + 12));
  });

  it("returns a refused release from the last drawn pose even if an arrow is visible", () => {
    const f = liftedDrag();
    const drawn = f.shown();
    f.release();
    f.controller.inputResult({ requestId: "release", success: true, frame: 2 });
    f.holder.parent = CONTAINER;
    f.arrow.visible = true;
    f.draw(3, 30, 3);
    expectPose(f.shown(), drawn);
    f.drawUntilReleased();
    expect(f.shown()).toEqual(f.card.pose);
  });

  it("lifts a peek through predicted focus and the handover to host focus", () => {
    const f = fixture(undefined, false, () => true);
    f.press();
    const predicted = f.shown();
    f.controller.setHeld(CARD, 1000, "peek");
    f.draw(null, 10);
    expectPose(f.shown(), at(predicted[4], predicted[5] - HELD_CARD_PEEK_LIFT_PX));
    f.holder.pose = f.card.pose = at(100, 721);
    f.draw(2, 20, 2);
    expectPose(f.shown(), at(predicted[4], predicted[5] - HELD_CARD_PEEK_LIFT_PX));
    f.draw(null, 36);
    expectPose(f.shown(), at(100, 721 - HELD_CARD_PEEK_LIFT_PX));
  });

  it("lifts a peek on a card already focused by the host at touch-down", () => {
    const f = fixture(undefined, false, () => true);
    f.holder.pose = f.card.pose = at(105, 730);
    f.draw(2, 5, 2);
    f.press();
    f.controller.setHeld(CARD, 1000, "peek");
    f.draw(null, 10);
    expectPose(f.shown(), at(105, 730 - HELD_CARD_PEEK_LIFT_PX));
    f.controller.setHeld(null, 0, "drag");
    f.draw(null, 11);
    expectPose(f.shown(), f.card.pose);
    expect(f.poseEntry()).toBeNull();
  });

  it("clears the lift during an active drag", () => {
    const f = liftedDrag();
    f.requestRedraw.mockClear();
    f.controller.setHeld(null, 0, "drag");
    expect(f.requestRedraw).toHaveBeenCalledOnce();
    f.draw(null, 15);
    expectPose(f.shown(), f.pickup);
  });

  it("lifts a host-held card dragged through the full-screen input item", () => {
    const f = fixture(undefined, false, () => true);
    f.drag();
    f.controller.inputResult({ requestId: "press", success: true, frame: 1 });
    f.release();
    f.controller.inputResult({ requestId: "release", success: true, frame: 2 });
    f.draw(3, 30, 3);
    const last = f.shown();
    expect(f.controller.handCardFor(NON_CARD)).toBeNull();
    f.controller.down(NON_CARD, 775, 1000, 31);
    expect(f.controller.activeCard()).toBe(CARD);
    f.controller.sent("second-press", "press");
    expect(f.controller.move(790, 1008, 35)).toEqual({ ack: true });
    f.controller.setHeld(NON_CARD, 1008, "drag");
    f.draw(null, 35);
    expectPose(f.shown(), at(last[4] + 15, last[5] + 8 - HELD_CARD_DRAG_LIFT_PX));
  });
});

describe("client card state and handover", () => {
  it.each(["focused", "refused"])("keeps a quick tap focused until its hover watermark (%s)", outcome => {
    const f = fixture(1);
    f.press();
    const predicted = f.shown();
    const reply = () => f.controller.inputResult({ requestId: "focus", success: true, frame: 3 });
    f.controller.sent("focus", "focus");
    if (outcome === "focused") reply();
    f.controller.up(200, 1000, 10);
    expect(f.controller.activeCard()).toBeNull();

    f.draw(2, 20, 2);
    f.draw(3, 40, 3);
    f.draw(null, 60);
    expectPose(f.shown(), predicted);

    if (outcome === "focused") f.holder.pose = f.card.pose = predicted;
    f.draw(4, 70, 4);
    if (outcome === "refused") {
      f.draw(null, 80);
      expectPose(f.shown(), predicted);
      reply();
    }
    f.draw(null, 90);
    expectPose(f.shown(), predicted);
    f.drawUntilReleased();
    expectPose(f.shown(), f.card.pose!);
  });

  it.each(["unsent", "failed", "missing frame"])("returns focus to the host when the tap hover is %s", outcome => {
    const f = fixture();
    f.press();
    if (outcome === "unsent") f.controller.unsent("focus");
    else f.controller.sent("focus", "focus");
    f.controller.up(200, 1000, 10);
    if (outcome !== "unsent") f.controller.inputResult({ requestId: "focus", success: outcome === "missing frame" });
    f.draw(null, 20);
    f.drawUntilReleased();
    expectPose(f.shown(), f.card.pose!);
  });

  it.each(["quick tap", "finger held"])("keeps the focus height while the host card rises (%s)", mode => {
    const f = fixture();
    f.press();
    if (mode === "quick tap") {
      f.controller.sent("focus", "focus");
      f.controller.up(200, 1000, 10);
      f.controller.inputResult({ requestId: "focus", success: true, frame: 1 });
    }

    let previousY = f.shown()[5];
    function checkDraw(seq: number | null, now: number) {
      f.draw(seq, now, seq ?? undefined);
      const y = f.shown()[5];
      expect(y).toBeLessThanOrEqual(previousY);
      previousY = y;
    }
    for (const [i, y] of [950, 900, 840, 741].entries()) {
      f.holder.pose = f.card.pose = at(100, y);
      checkDraw(i + 2, 20 + i * 32);
      checkDraw(null, 36 + i * 32);
    }
    expect(f.poseEntry()).toBeNull();
    expectPose(f.shown(), at(100, 741));
  });

  it("returns the card if the host loses focus before it reaches the predicted height", () => {
    const f = fixture();
    f.press();
    const predicted = f.shown();
    f.holder.pose = f.card.pose = at(100, 900);
    f.draw(2, 20, 2);
    f.draw(null, 36);
    expectPose(f.shown(), predicted);

    f.holder.pose = f.card.pose = at(100, 950, 0.72);
    f.draw(3, 50, 3);
    f.draw(null, 66);
    expect(f.shown()[5]).toBeGreaterThan(predicted[5]);
    f.drawUntilReleased();
    expectPose(f.shown(), f.card.pose);
  });

  it.each(["hold", "drag"])("keeps the rising focus prediction on a second touch (%s)", action => {
    const f = risingFocusedCard();
    let previousY = f.shown()[5];
    function checkDraw(seq: number | null, now: number) {
      f.draw(seq, now, seq ?? undefined);
      const y = f.shown()[5];
      expect(y).toBeLessThanOrEqual(previousY);
      previousY = y;
    }

    f.controller.down(HITBOX, 200, 1000, 25);
    checkDraw(null, 30);
    f.holder.pose = f.card.pose = at(100, 880);
    checkDraw(3, 50);
    checkDraw(null, 66);
    if (action === "drag") {
      f.controller.sent("second-press", "press");
      expect(f.controller.move(230, 1000, 70)).toEqual({ ack: true });
      f.draw(null, 70);
      expectPose(f.shown(), at(230, 1000));
      return;
    }

    f.holder.pose = f.card.pose = at(100, 840);
    checkDraw(4, 80);
    checkDraw(null, 96);
    f.holder.pose = f.card.pose = at(100, 741);
    checkDraw(5, 110);
    checkDraw(null, 126);
    expect(f.poseEntry()).toBeNull();
    expectPose(f.shown(), f.card.pose);
  });

  it("hands focus back when the displayed holder tween reaches the prediction without a new host frame", () => {
    const f = risingFocusedCard();
    let previousY = f.shown()[5];
    for (const [i, y] of [880, 840, 741].entries()) {
      f.holderTweens.set(HOLDER, at(100, y));
      f.draw(null, 36 + i * 16);
      const shownY = f.shown()[5];
      expect(shownY).toBeLessThanOrEqual(previousY);
      previousY = shownY;
      if (y > 741) expect(f.poseEntry()?.raise).toBe(true);
    }
    f.drawUntilReleased();
    expect(f.shown()[5]).toBeLessThanOrEqual(previousY);
    expectPose(f.shown(), f.query.displayedTransform!(CARD)!);
  });

  it("lets a new touch drag the same card while the previous tap's focus reply is pending", () => {
    const f = fixture();
    f.controller.down(HITBOX, 200, 1000, 0);
    f.controller.sent("focus", "focus");
    f.draw(null, 0);
    f.controller.up(200, 1000, 10);
    f.controller.down(HITBOX, 210, 1000, 12);
    f.controller.inputResult({ requestId: "focus", success: false });
    f.controller.sent("press", "press");
    expect(f.controller.move(230, 1000, 15)).toEqual({ ack: true });
    f.draw(null, 15);
    expectPose(f.shown(), at(230, 1000));
  });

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
      const labelInCard = mulAffine(invertAffine(f.shown()), f.shown(HAND_INDEX));
      const labelBeforeFocus = f.shown(HAND_INDEX);
      f.press(hit);
      expect(f.shown(HAND_INDEX)).not.toEqual(labelBeforeFocus);
      expectPose(f.shown(HAND_INDEX), mulAffine(f.shown(), labelInCard));
      expect(f.overrides.get(CARD)).toBeNull();
      expect(f.poseEntry()?.raise).toBe(true);
      f.controller.down(LEFT_CARD, 100, 1000, 1);
      expect(f.controller.move(205, 1000, 2)).toEqual({ ack: false });
      f.controller.up(205, 1000, 3);
      f.draw(null, 3);
      f.drawUntilReleased();
      expect(f.overrides.size).toBe(0);
      expect([...f.overrides.writes]).toEqual([HOLDER, HITBOX]);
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
    expect(f.overrides.get(HOLDER)).toBeNull();
    expect(f.overrides.get(HITBOX)).toBeNull();
    expect(f.overrides.get(CARD)?.raise).toBe(true);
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
    f.draw(null, 536.7);
    expect(f.shown()[4]).toBeGreaterThan(last[4]);
    f.drawUntilReleased();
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

  it("waits for the captured frame of a delayed release, then settles on an unchanged picture", () => {
    const f = fixture();
    f.drag();
    f.release();
    const last = f.shown();
    f.controller.inputResult({ requestId: "release", success: true, frame: 10 });
    f.holder.parent = CONTAINER;
    f.card.pose = at(30, 1000);
    // These transactions arrive after delivery callback 10, but were captured earlier.
    f.draw(3, 200, 8);
    f.draw(4, 220, 10);
    f.drawThrough(500);
    expectPose(f.shown(), last);
    // Even when no item changes, a fresh captured frame advances the applied watermark.
    f.draw(5, 520, 11);
    f.drawUntilReleased();
    expectPose(f.shown(), f.card.pose);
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
    f.drawUntilReleased();
  });

  it.each(["reply first", "picture first"])("hands a held card over to the host with the %s", order => {
    const f = releasedCard();
    let previous = f.shown();
    const reply = () => f.controller.inputResult({ requestId: "release", success: true, frame: 2 });
    f.holder.pose = f.card.pose = at(340, 700);
    if (order === "reply first") reply();
    f.draw(3, 30, 3);
    expectPose(f.shown(), previous);
    if (order === "picture first") {
      expect(f.redraw).not.toHaveBeenCalled();
      f.draw(null, 40);
      expectPose(f.shown(), previous);
      reply();
    }

    for (let now = 50; now <= 250; now += 16) {
      f.draw(null, now);
      const shown = f.shown();
      expect(cornerStep(f.card.rect!, previous, shown)).toBeLessThanOrEqual(30.001);
      previous = shown;
    }
    expectPose(previous, f.card.pose);
    expect(f.poseEntry()).toBeNull();
    f.holder.pose = f.card.pose = at(380, 740);
    f.draw(4, 260, 4);
    expectPose(f.shown(), f.card.pose);
    expect(f.redraw).not.toHaveBeenCalled();
  });

  it("pins a host-held card if an arrow appears during handover", () => {
    const f = releasedCard();
    const pinned = f.shown()[4];
    f.controller.inputResult({ requestId: "release", success: true, frame: 2 });
    f.holder.pose = f.card.pose = at(340, 700);
    f.draw(3, 30, 3);
    f.draw(null, 46);
    const last = f.shown();
    expect(last[4]).toBeGreaterThan(pinned);
    expect(last[4]).toBeLessThan(340);
    f.arrow.visible = true;
    f.draw(4, 60, 4);
    expectPose(f.shown(), last);
    expect(f.redraw).not.toHaveBeenCalled();
    f.controller.down(HITBOX, 140, 1000, 61);
    f.controller.sent("second-press", "press");
    expect(f.controller.move(160, 1000, 70)).toEqual({ ack: false });
  });

  it("allows another drag only after the release watermark has been applied", () => {
    const f = releasedCard();
    f.controller.inputResult({ requestId: "release", success: true, frame: 5 });
    f.holder.pose = f.card.pose = at(140, 750);
    f.draw(3, 30, 5);
    f.controller.down(HITBOX, 140, 1000, 31);
    f.controller.sent("early-press", "press");
    expect(f.controller.move(160, 1000, 35)).toEqual({ ack: false });

    f.draw(4, 40, 6);
    f.drawUntilReleased();
    f.controller.down(HITBOX, 140, 1000, 100);
    f.controller.sent("second-press", "press");
    expect(f.controller.move(145, 1000, 103)).toEqual({ ack: false });
    expect(f.controller.move(160, 1000, 110)).toEqual({ ack: true });
    f.draw(null, 110);
    expectPose(f.shown(), at(160, 750));
    expect(f.controller.move(180, 1000, 120)).toEqual({ ack: false });
    f.draw(null, 120);
    expectPose(f.shown(), at(180, 750));
  });

  it("refuses to take over a host-held card while its press request is still pending", () => {
    const f = fixture();
    f.drag();
    f.release();
    f.controller.inputResult({ requestId: "release", success: true, frame: 2 });
    f.draw(3, 30, 3);
    f.controller.down(HITBOX, 200, 1000, 31);
    f.controller.sent("early-press", "press");
    expect(f.controller.move(230, 1000, 35)).toEqual({ ack: false });
    f.controller.inputResult({ requestId: "press", success: true, frame: 1 });
    f.controller.down(HITBOX, 200, 1000, 40);
    f.controller.sent("second-press", "press");
    expect(f.controller.move(230, 1000, 50)).toEqual({ ack: true });
  });

  it("re-grabs the host-held card through a non-card hit at its drawn offset", () => {
    const f = releasedCard();
    f.controller.inputResult({ requestId: "release", success: true, frame: 2 });
    f.holder.pose = f.card.pose = at(340, 700);
    f.draw(3, 30, 3);
    const last = f.shown();
    expect(f.controller.handCardFor(NON_CARD)).toBeNull();
    f.controller.down(NON_CARD, 775, 1000, 31);
    f.draw(null, 32);
    expectPose(f.shown(), last);
    expect(f.controller.move(790, 1008, 33)).toEqual({ ack: false });
    f.controller.sent("second-press", "press");
    expect(f.controller.move(780, 1000, 34)).toEqual({ ack: false });
    expect(f.controller.move(790, 1008, 35)).toEqual({ ack: true });
    f.draw(null, 35);
    expectPose(f.shown(), [last[0], last[1], last[2], last[3], last[4] + 15, last[5] + 8]);
    expect(f.controller.move(810, 1008, 36)).toEqual({ ack: false });
    f.draw(null, 36);
    expectPose(f.shown(), [last[0], last[1], last[2], last[3], last[4] + 35, last[5] + 8]);
  });

  it.each(["no host-held card", "a pending press"])("ignores a non-card hit with %s until the card is eligible", blocker => {
    const f = fixture();
    f.drag();
    f.release();
    const ackPress = () => f.controller.inputResult({ requestId: "press", success: true, frame: 1 });
    if (blocker === "no host-held card") ackPress();
    f.controller.inputResult({ requestId: "release", success: true, frame: 3 });
    f.draw(3, 30, blocker === "no host-held card" ? 3 : 4);
    f.controller.down(NON_CARD, 775, 1000, 31);
    f.controller.sent("early-press", "press");
    expect(f.controller.move(790, 1000, 35)).toEqual({ ack: false });
    if (blocker === "no host-held card") f.draw(4, 40, 4);
    else ackPress();
    f.controller.down(NON_CARD, 775, 1000, 41);
    f.controller.sent("second-press", "press");
    expect(f.controller.move(790, 1000, 45)).toEqual({ ack: true });
  });

  it("ignores a non-card hit while two cards are held", () => {
    const f = releasedCard();
    f.controller.inputResult({ requestId: "release", success: true, frame: 2 });
    f.draw(3, 30, 3);
    f.controller.down(LEFT_CARD, 20, 1000, 31);
    f.controller.sent("left-press", "press");
    expect(f.controller.move(40, 1000, 32)).toEqual({ ack: true });
    f.controller.sent("left-drag", "drag");
    f.items.get(LEFT_HOLDER)!.parent = HAND;
    f.controller.up(40, 1000, 33);
    f.controller.sent("left-release", "release");
    for (const requestId of ["left-press", "left-drag", "left-release"]) {
      f.controller.inputResult({ requestId, success: true, frame: 3 });
    }
    f.draw(4, 40, 4);
    f.controller.down(NON_CARD, 775, 1000, 41);
    f.controller.sent("early-press", "press");
    expect(f.controller.move(790, 1000, 45)).toEqual({ ack: false });

    f.remove(LEFT_HOLDER, LEFT_CARD);
    f.draw(5, 50, 5);
    f.controller.down(NON_CARD, 775, 1000, 51);
    f.controller.sent("second-press", "press");
    expect(f.controller.move(790, 1000, 55)).toEqual({ ack: true });
  });

  it.each(["untouched", "re-grabbed"])("keeps the %s play out of the hand through four held frames and confirmation", touch => {
    const f = releasedCard();
    f.controller.inputResult({ requestId: "release", success: true, frame: 2 });
    f.holder.pose = f.card.pose = at(130, 730);
    for (const seq of [3, 4, 5, 6]) {
      f.draw(seq, seq * 20, seq);
      expect(f.shown()[5]).toBeLessThan(850);
      if (seq === 4 && touch === "re-grabbed") {
        f.controller.down(HITBOX, 130, 1000, 81);
        f.controller.sent("second-press", "press");
        expect(f.controller.move(150, 1000, 90)).toEqual({ ack: true });
      }
    }
    f.card.parent = PLAY;
    f.card.pose = at(300, 550);
    f.remove(HOLDER);
    f.draw(7, 140, 7);
    for (let now = 156; now <= 400; now += 16) {
      f.draw(null, now);
      expect(f.shown()[5]).toBeLessThan(850);
    }
    expect(f.poseEntry()).toBeNull();
    f.controller.down(LEFT_CARD, 20, 1000, 410);
    f.controller.sent("another-press", "press");
    expect(f.controller.move(40, 1000, 420)).toEqual({ ack: true });
  });

  describe.each([HITBOX, NON_CARD].flatMap(hitItem =>
    ["lift", "cancel", "pending release", "acknowledged release"].map(touch => ({ hitItem, touch }))
  ))("after a second touch on item $hitItem ends with $touch", ({ hitItem, touch }) => {
    it.each(["gone", "hand"])("resolves the first release when its holder is %s", outcome => {
      const f = releasedCard(true);
      f.controller.inputResult({ requestId: "release", success: true, frame: 2 });
      f.holder.pose = f.card.pose = at(130, 730);
      function drawHost(seq: number) {
        // Keep the host fan moving while the first release is pending.
        f.items.get(LEFT_CARD)!.pose = at(20 + seq, 950, 0.72);
        f.items.get(RIGHT_CARD)!.pose = at(220 + seq, 950, 0.72);
        f.draw(seq, seq * 30, seq);
      }
      drawHost(3);
      f.drawThrough(100);
      f.requestRedraw.mockClear();
      f.controller.down(hitItem, 130, 1000, 101);
      expect(f.requestRedraw).toHaveBeenCalled();
      if (touch === "cancel") {
        f.controller.cancel();
      } else if (touch === "lift") {
        f.controller.up(130, 1000, 102);
      } else {
        f.controller.sent("second-press", "press");
        expect(f.controller.move(150, 1000, 102)).toEqual({ ack: true });
        f.controller.sent("second-drag", "drag");
        f.draw(null, 110);
        f.controller.up(150, 1000, 111);
        f.controller.sent("second-release", "release");
        if (touch === "acknowledged release") {
          for (const requestId of ["second-press", "second-drag", "second-release"]) {
            f.controller.inputResult({ requestId, success: true, frame: 3 });
          }
        }
      }
      drawHost(4);
      f.drawThrough(140);
      const last = f.shown();
      if (outcome === "gone") {
        f.card.parent = PLAY;
        f.card.pose = at(300, 550);
        f.remove(HOLDER);
      } else {
        f.holder.parent = CONTAINER;
        f.holder.pose = f.card.pose = at(100, 950, 0.72);
      }
      drawHost(5);
      expectPose(f.shown(), last);
      for (let now = 166; now <= 400; now += 16) {
        f.draw(null, now);
        if (outcome === "gone") expect(f.shown()[5]).toBeLessThan(850);
      }
      expect(f.poseEntry()).toBeNull();
      if (outcome === "gone") {
        expect(f.poseEntry(LEFT_CARD)).toBeNull();
        expect(f.poseEntry(RIGHT_CARD)).toBeNull();
        expectPose(f.shown(LEFT_CARD), f.items.get(LEFT_CARD)!.pose!);
        expectPose(f.shown(RIGHT_CARD), f.items.get(RIGHT_CARD)!.pose!);
        f.controller.down(LEFT_CARD, 20, 1000, 410);
        f.controller.sent("another-press", "press");
        expect(f.controller.move(40, 1000, 420)).toEqual({ ack: true });
      } else {
        expectPose(f.shown(), f.card.pose);
        expect(f.poseEntry(LEFT_CARD)).toBeNull();
        expect(f.poseEntry(RIGHT_CARD)).toBeNull();
      }
    });
  });

  describe.each(["lifted", "cancelled", "held through aiming"])("when a second touch is %s", touch => {
    it.each(["gone", "hand"])("pins the original targeting release until its holder is %s", outcome => {
      const f = releasedCard(true);
      f.controller.inputResult({ requestId: "release", success: true, frame: 2 });
      f.holder.pose = f.card.pose = at(130, 740);
      function drawHost(seq: number, now: number) {
        // Keep the host fan moving while the first release is pending.
        f.items.get(LEFT_CARD)!.pose = at(20 + seq, 950, 0.72);
        f.items.get(RIGHT_CARD)!.pose = at(220 + seq, 950, 0.72);
        f.draw(seq, now, seq);
      }
      drawHost(3, 30);
      f.drawThrough(175);
      const pinned = f.shown();
      expectPose(pinned, f.card.pose);
      f.controller.down(HITBOX, 130, 1000, 176);
      if (touch === "lifted") f.controller.up(130, 1000, 177);
      else if (touch === "cancelled") f.controller.cancel();
      else f.controller.sent("second-press", "press");

      f.arrow.visible = true;
      drawHost(4, 190);
      expect(f.redraw).not.toHaveBeenCalled();
      f.arrow.visible = false;
      f.holder.pose = f.card.pose = at(130, 950);
      drawHost(5, 210);
      f.drawThrough(325);
      expect(f.shown()[5]).toBeLessThan(850);
      expectPose(f.shown(), pinned);
      expect(f.redraw).not.toHaveBeenCalled();
      if (touch === "held through aiming") {
        expect(f.controller.move(320, 1000, 326)).toEqual({ ack: false });
        f.controller.up(130, 1000, 327);
        f.controller.inputResult({ requestId: "second-press", success: false });
      }
      f.controller.down(HITBOX, 130, 1000, 328);
      f.controller.sent("third-press", "press");
      expect(f.controller.move(150, 1000, 329)).toEqual({ ack: false });
      f.draw(null, 330);
      expectPose(f.shown(), pinned);
      expect(f.redraw).not.toHaveBeenCalled();

      if (outcome === "gone") {
        f.card.parent = PLAY;
        f.card.pose = at(300, 550);
        f.remove(HOLDER);
      } else {
        f.holder.parent = CONTAINER;
      }
      drawHost(6, 350);
      expectPose(f.shown(), pinned);
      f.drawThrough(600);
      expectPose(f.shown(), f.card.pose);
      expect(f.poseEntry()).toBeNull();
      if (outcome === "gone") {
        expect(f.poseEntry(LEFT_CARD)).toBeNull();
        expect(f.poseEntry(RIGHT_CARD)).toBeNull();
        expectPose(f.shown(LEFT_CARD), f.items.get(LEFT_CARD)!.pose!);
        expectPose(f.shown(RIGHT_CARD), f.items.get(RIGHT_CARD)!.pose!);
      } else {
        expect(f.poseEntry(LEFT_CARD)).toBeNull();
        expect(f.poseEntry(RIGHT_CARD)).toBeNull();
      }
    });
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
    f.drawUntilReleased();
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
    f.draw(null, 136.7);
    expect(f.shown()[4]).toBeLessThan(last[4]);
    f.drawUntilReleased();
    f.controller.down(LEFT_CARD, 200, 1000, 241);
    expect(f.controller.move(400, 1000, 251)).toEqual({ ack: false });
    f.controller.up(400, 1000, 252);
    f.draw(null, 260);
    f.press();
    expect(f.poseEntry()?.raise).toBe(true);
  });

  it("hands off to the host while aiming and holds until the host resolves a targeting release", () => {
    const f = fixture();
    f.drag();
    const last = f.shown();
    f.arrow.visible = true;
    f.card.pose = at(230, 900);
    f.draw(3, 15, 3);
    expectPose(f.shown(), last);
    f.drawUntilReleased();
    expect(f.controller.move(310, 1000, 145)).toEqual({ ack: true });
    f.controller.sent("aim", "crossing");
    f.controller.inputResult({ requestId: "aim", success: true, frame: 4 });
    f.draw(4, 153, 5);
    expect(f.poseEntry()).toBeNull();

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
    f.draw(null, 196.7);
    expect(f.shown()[4]).toBeLessThan(230);
    f.drawUntilReleased();
    expect(f.overrides.writes.has(CARD)).toBe(false);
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
    f.drawUntilReleased();
  });

  it.each(["before", "after"])("keeps a card below the arrow that appears %s its release on empty space", timing => {
    const f = fixture();
    f.drag();
    expect(f.poseEntry()?.raise).toBe(true);
    const writes = vi.spyOn(f.overrides, "set");
    if (timing === "after") f.release();
    f.arrow.visible = true;
    f.card.pose = at(230, 900);
    f.draw(3, 20, 3);
    expect(f.poseEntry()?.raise).toBe(false);
    if (timing === "before") f.release();
    f.draw(null, 21);
    expect(f.poseEntry()?.raise).toBe(false);

    f.arrow.visible = false;
    f.controller.inputResult({ requestId: "release", success: true, frame: 3 });
    f.draw(4, 30, 4);
    expect(f.poseEntry()?.raise).toBe(false);

    f.holder.parent = CONTAINER;
    f.card.pose = at(100, 950, 0.72);
    f.draw(5, 40, 5);
    f.drawUntilReleased();
    expect(writes.mock.calls.filter(([id]) => id === HOLDER).every(([, values]) => values.raise === false)).toBe(true);
  });

  it("pins an aimed release whose arrow disappears before its release watermark", () => {
    const f = fixture();
    f.drag();
    f.controller.inputResult({ requestId: "press", success: true, frame: 1 });
    f.arrow.visible = true;
    f.card.pose = at(230, 740);
    f.draw(3, 20, 3);
    f.drawUntilReleased();
    const aimed = f.shown();
    f.release();
    f.controller.inputResult({ requestId: "release", success: true, frame: 3 });
    f.arrow.visible = false;
    f.card.pose = at(160, 830);
    f.draw(4, 130, 4);
    expect(f.redraw).not.toHaveBeenCalled();
    f.controller.down(HITBOX, 230, 1000, 131);
    f.controller.sent("second-press", "press");
    expect(f.controller.move(250, 1000, 140)).toEqual({ ack: false });
    f.draw(null, 140);
    expectPose(f.shown(), aimed);
    expect(f.redraw).not.toHaveBeenCalled();

    f.card.parent = PLAY;
    f.card.pose = at(300, 550);
    f.remove(HOLDER);
    f.draw(5, 150, 5);
    f.drawUntilReleased();
    expectPose(f.shown(), f.card.pose);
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
    f.draw(null, 46.7);
    expect(f.shown()[4]).toBeLessThan(last[4]);
    f.drawUntilReleased();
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
    f.drawUntilReleased();
    expect(f.shown()).toEqual(f.card.pose);
  });

  it("keeps a handover at its furthest progress when draw time goes backwards", () => {
    const f = returningCard();
    const [a, b, c, d, x, y] = f.last;
    f.card.pose = [a, b, c, d, x + 450, y];
    f.draw(null, 30);
    f.draw(null, 60);
    expect(f.shown()[4]).toBeCloseTo(x + 30);
    f.draw(null, 49);
    expect(f.shown()[4]).toBeCloseTo(x + 30);
    f.draw(null, 55);
    expect(f.shown()[4]).toBeCloseTo(x + 30);
    f.draw(null, 61);
    expect(f.shown()[4]).toBeCloseTo(x + 60);
  });

  it.each([50, 450])("caps a moving host after a 200 ms draw stall with an initial gap of %i px", initialGap => {
    const f = returningCard();
    const rect = f.card.rect!;
    const [a, b, c, d, x, y] = f.last;
    f.card.pose = [a, b, c, d, x + initialGap, y];
    f.draw(null, 30);
    f.draw(null, 46.7);
    let previous = f.shown();
    expect(previous[4]).toBeCloseTo(x + 30);
    f.card.pose = [a, b, c, d, x + initialGap + 100, y];
    f.draw(null, 246.7);
    expect(cornerStep(rect, previous, f.shown())).toBeCloseTo(30, 8);
    expect(f.poseEntry()).not.toBeNull();
    expect(f.redraw).toHaveBeenCalled();

    previous = f.shown();
    for (let present = 1; present <= 17 && f.poseEntry(); present++) {
      f.card.pose = [a, b, c, d, x + initialGap + 100 + present * 60, y];
      f.draw(null, 246.7 + present * 16.7);
      const shown = f.shown();
      expect(cornerStep(rect, previous, shown)).toBeLessThanOrEqual(90 + 1e-8);
      previous = shown;
    }
    expect(f.poseEntry()).toBeNull();
    expectPose(f.shown(), f.card.pose);
  });

  it("keeps an unsent press from starting a drag", () => {
    const f = fixture();
    f.controller.down(HITBOX, 200, 1000, 0);
    f.draw(null, 0);
    expect(f.poseEntry()?.raise).toBe(true);
    f.controller.unsent("press");
    expect(f.controller.move(310, 1000, 10)).toEqual({ ack: false });
    f.draw(null, 10);
    f.drawUntilReleased();
  });

  it("takes over a returning card from its last drawn pose on a second touch", () => {
    const f = fixture();
    f.press();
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
    expectPose(f.shown(), at(230, 1000));
    expect(f.controller.move(250, 1000, 60)).toEqual({ ack: false });
    f.draw(null, 180);
    expectPose(f.shown(), at(250, 1000));
    expect(f.poseEntry()?.raise).toBe(true);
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
    f.draw(null, 170);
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
    expect(f.poseEntry()?.raise).toBe(true);
    expect(f.poseEntry(LEFT_CARD)?.raise).toBe(true);
    f.controller.inputResult({ requestId: "second-release", success: false });
    f.draw(null, 40);
    f.drawUntilReleased(LEFT_CARD);
    expect(f.poseEntry()?.raise).toBe(true);
  });

  it.each(["card", "both", "root", "null pose"])("drops ownership immediately on %s removal or loss", mode => {
    const f = fixture();
    f.drag();
    f.release();
    if (mode === "card") f.remove(CARD);
    if (mode === "both") f.remove(HOLDER, CARD);
    if (mode === "card" || mode === "both") {
      expect(f.overrides.get(HOLDER)).toBeNull();
      expect(f.overrides.get(HITBOX)).toBeNull();
    }
    if (mode === "root") f.card.parent = OTHER_ROOT;
    if (mode === "null pose") f.card.pose = null;
    f.controller.inputResult({ requestId: "release", success: true, frame: 2 });
    f.draw(3, 30, 3);
    expect(f.poseEntry()).toBeNull();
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

  it.each([
    { hostStep: 10, interval: 16.7, cap: 30, bound: 24, geometry: "item" },
    { hostStep: 60, interval: 16.7, cap: 90, bound: 16, geometry: "item" },
    { hostStep: 60, interval: 1000 / 30, cap: 90, bound: 24, geometry: "item" },
    { hostStep: 60, interval: 40, cap: 90, bound: 32, geometry: "item" },
    { hostStep: 60, interval: 16.7, cap: 90, bound: 24, geometry: "subtree" }
  ])("closes a 450 px gap at $hostStep px per present with $interval ms draws and $geometry bounds", ({ hostStep, interval, cap, bound, geometry }) => {
    const f = returningCard();
    if (geometry === "subtree") useCardSubtree(f, CARD_SUBTREE_WITH_OVERHANG);
    const [a, b, c, d, x, y] = f.last;
    let previous = f.last;
    let clearedAt: number | undefined;
    for (let present = 0; present <= bound + 1; present++) {
      f.card.pose = [a, b, c, d, x + 450 + present * hostStep, y];
      f.draw(null, 30 + present * interval);
      const shown = f.shown();
      expect(cornerStep(CARD_FRAME, previous, shown)).toBeLessThanOrEqual(cap + 1e-8);
      previous = shown;
      if (clearedAt !== undefined) {
        expectPose(shown, f.card.pose);
        expect(f.poseEntry()).toBeNull();
        break;
      }
      if (f.poseEntry() === null) {
        expectPose(shown, f.card.pose);
        clearedAt = present;
      }
    }
    expect(clearedAt).toBeDefined();
    expect(clearedAt!).toBeLessThanOrEqual(bound);
  });

  it("completes a 20 px return on the next present", () => {
    const f = returningCard();
    const [a, b, c, d, x, y] = f.last;
    f.card.pose = [a, b, c, d, x + 20, y];
    f.draw(null, 30);
    f.draw(null, 46.7);
    expect(f.poseEntry()).toBeNull();
    expectPose(f.shown(), f.card.pose);
  });

  it("caps rotation and scale using the corners of the queried card rect", () => {
    const f = returningCard();
    const rect = { x: -60, y: -70, w: 130, h: 180 };
    const [, , , , x, y] = f.last;
    f.card.pose = [0.48, 0.36, -0.36, 0.48, x, y];
    f.card.rect = rect;
    f.draw(null, 30);
    let previous = f.shown();
    expect(cornerStep(rect, previous, f.card.pose)).toBeGreaterThan(30);
    f.draw(null, 46.7);
    expect(cornerStep(rect, previous, f.shown())).toBeCloseTo(30, 8);
    previous = f.shown();
    for (let present = 2; present <= 8; present++) {
      f.draw(null, 30 + present * 16.7);
      const shown = f.shown();
      expect(cornerStep(rect, previous, shown)).toBeLessThanOrEqual(30 + 1e-8);
      previous = shown;
    }
    expect(f.poseEntry()).toBeNull();
    expectPose(f.shown(), f.card.pose);
  });

  it.each([
    { change: "scale", scale: 0.72, angle: 0 },
    { change: "rotation", scale: 1, angle: Math.PI / 6 }
  ])("caps $change using the card frame when the Control box is empty", ({ scale, angle }) => {
    const f = returningCard();
    const [, , , , x, y] = f.last;
    const cos = Math.cos(angle) * scale;
    const sin = Math.sin(angle) * scale;
    const host: Affine2D = [cos, sin, -sin, cos, x, y];
    f.card.pose = host;
    useCardSubtree(f, CARD_FRAME);

    expectPose(f.last, at(x, y));
    f.draw(null, 30);
    let previous = f.shown();
    expectPose(previous, f.last);
    for (let present = 1; present <= 8 && f.poseEntry(); present++) {
      f.draw(null, 30 + present * 16.7);
      const shown = f.shown();
      const step = cornerStep(CARD_FRAME, previous, shown);
      expect(step).toBeLessThanOrEqual(30 + 1e-8);
      if (present === 1) {
        expect(step).toBeCloseTo(30, 8);
        expect(f.poseEntry()).not.toBeNull();
      }
      previous = shown;
    }
    expect(f.poseEntry()).toBeNull();
    expectPose(f.shown(), host);
  });

  it("caps the displayed frame when a fixed host pivot scales an oversized subtree", () => {
    const f = returningCard();
    useCardSubtree(f, CARD_SUBTREE_WITH_OVERHANG);
    const [, , , , x, y] = f.last;
    f.card.pose = at(x + 450, y, 0.9);
    f.draw(null, 30);
    const previous = f.shown();
    expectPose(previous, f.last);

    f.card.pose = at(x + 450, y);
    f.draw(null, 46.7);
    expect(cornerStep(CARD_FRAME, previous, f.shown())).toBeLessThanOrEqual(30 + 1e-8);
    expect(f.poseEntry()).not.toBeNull();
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
    expect(f.controller.move(310, 1000, 10)).toEqual({ ack: true });
    f.draw(null, 10);
    f.drawThrough(70);
    expect(f.shown(LEFT_CARD)[4]).toBeCloseTo(40);
    f.controller.unsent("drag");
    expect(f.controller.move(330, 1000, 71)).toEqual({ ack: false });
    f.draw(null, 71);
    expectPose(f.shown(), at(310, 1000));
    f.drawUntilReleased(LEFT_CARD);
    f.drawUntilReleased(RIGHT_CARD);
    f.drawThrough(71 + RESUME_MS);
    expect(f.shown()[4]).toBeCloseTo(330);
  });

  it("uses the drag acknowledgement if the drag-start sample also crosses a boundary", () => {
    const f = fixture();
    f.press();
    expect(f.controller.move(310, 1000, 10)).toEqual({ ack: true });
    f.controller.sent("drag", "drag");
    f.holder.parent = HAND;
    f.controller.move(325, 1000, 20);
    f.controller.inputResult({ requestId: "drag", success: true, frame: 2 });
    f.draw(2, 22, 2);
    expectPose(f.shown(), at(310, 1000));
    f.draw(3, 30, 3);
    f.drawThrough(30 + RESUME_MS);
    expect(f.shown()[4]).toBeCloseTo(325);
  });

  it("holds the first upright drag pose when the pickup immediately enters the play zone", () => {
    const f = fixture();
    f.holder.pose = f.card.pose = [0.79, 0.12, -0.12, 0.79, 100, 950];
    f.controller.down(HITBOX, 200, 1000, 0);
    f.controller.sent("press", "press");
    expect(f.controller.move(220, 850, 10)).toEqual({ ack: true });
    f.controller.sent("drag", "drag");
    f.controller.move(230, 820, 11);
    f.draw(null, 12);
    expectPose(f.shown(), at(220, 850));
    f.draw(null, 28);
    expectPose(f.shown(), at(220, 850));
  });

  it.each(["without", "with"])("holds a flicked pickup at the crossing sample %s a prior focus draw", focusDraw => {
    const f = fixture();
    f.holder.pose = f.card.pose = [0.79, 0.12, -0.12, 0.79, 100, 950];
    f.controller.down(HITBOX, 200, 1000, 0);
    f.controller.sent("press", "press");
    if (focusDraw === "with") f.draw(null, 0);
    expect(f.controller.move(220, 1000, 10)).toEqual({ ack: true });
    f.controller.sent("drag", "drag");
    expect(f.controller.move(240, 800, 11)).toEqual({ ack: true });
    f.controller.sent("crossing", "crossing");
    for (const now of [12, 28]) {
      f.draw(null, now);
      expectPose(f.shown(), at(240, 800));
    }

    f.controller.up(240, 800, 29);
    f.controller.sent("release", "release");
    f.draw(null, 30);
    expectPose(f.shown(), at(240, 800));
    f.holder.parent = HAND;
    f.draw(2, 46, 2);
    expectPose(f.shown(), at(240, 800));
  });

  it.each([
    { focusDraw: false, y: 800 },
    { focusDraw: true, y: 800 },
    { focusDraw: false, y: 980 }
  ])("pins a pickup released before its first drag draw (focus draw: $focusDraw, y: $y)", ({ focusDraw, y }) => {
    const f = fixture();
    f.holder.pose = f.card.pose = [0.79, 0.12, -0.12, 0.79, 100, 950];
    f.controller.down(HITBOX, 200, 1000, 0);
    f.controller.sent("press", "press");
    if (focusDraw) f.draw(null, 0);
    expect(f.controller.move(220, 1000, 10)).toEqual({ ack: true });
    f.controller.sent("drag", "drag");
    const crossing = y === 800;
    expect(f.controller.move(240, y, 11)).toEqual({ ack: crossing });
    if (crossing) f.controller.sent("crossing", "crossing");
    f.controller.up(240, y, 11.5);
    f.controller.sent("release", "release");
    f.draw(null, 12);
    expectPose(f.shown(), at(240, y));
    f.holder.parent = HAND;
    f.draw(2, 28, 2);
    expectPose(f.shown(), at(240, y));
  });

  it("uses the mapped press and current points for both crossings", () => {
    const f = fixture();
    f.controller.down(HITBOX, 200, 1020, 0, 990);
    f.controller.sent("press", "press");
    expect(f.controller.move(220, 940, 10, 945)).toEqual({ ack: true });
    f.controller.sent("drag", "drag");
    expect(f.controller.move(220, 880, 20, 890)).toEqual({ ack: false });
    expect(f.controller.move(220, 880, 21, 889)).toEqual({ ack: true });
    expect(f.controller.move(220, 880, 22, 890)).toEqual({ ack: true });
  });
});

describe("client card targeting prediction", () => {
  const CROSSING_MS = 60;
  const TARGET = at(1201, 921.75, 0.75);
  const INSTANCE_ID = "9007199254740999";

  function heldCard({ single = true, lift = false, immediate = false } = {}) {
    const targets = createHandTargets();
    const f = fixture(undefined, false, () => lift, { handTargets: targets, presentation: [2402, 1080] });
    f.holder.meta = { ...f.holder.meta, instanceId: INSTANCE_ID };
    targets.replace(single ? [{ instanceId: INSTANCE_ID, single: true }] : []);
    f.drag(true, [1782, 1000]);
    f.controller.inputResult({ requestId: "press", success: true, frame: 1 });
    f.controller.up(1782, 1000, 20);
    f.controller.sent("first-release", "release");
    f.controller.inputResult({ requestId: "first-release", success: true, frame: 2 });
    f.holder.pose = f.card.pose = at(1782, 1000);
    f.draw(3, 30, 3);
    f.draw(null, 40);

    expect(f.controller.handCardFor(NON_CARD)).toBeNull();
    f.controller.down(NON_CARD, 1782, 1000, 41);
    expect(f.controller.activeCard()).toBe(CARD);
    f.controller.sent("second-press", "press");
    const y = immediate ? 880 : 1000;
    expect(f.controller.move(1797, y, immediate ? CROSSING_MS : 50)).toEqual({ ack: true });
    f.controller.sent("second-drag", "drag");
    f.controller.setHeld(NON_CARD, y, "drag");
    if (!immediate) f.draw(null, 50);

    function cross() {
      expect(f.controller.move(1797, 880, CROSSING_MS)).toEqual({ ack: true });
      f.controller.sent("line", "crossing");
      f.controller.setHeld(NON_CARD, 880, "drag");
      f.draw(null, CROSSING_MS);
    }
    function reticle() {
      const r = f.items.get(RETICLE_A)!;
      r.rect = { x: 1700, y: 700, w: 200, h: 150 };
      r.visible = true;
      expect(f.controller.move(1800, 780, 75)).toEqual({ ack: true });
      f.controller.sent("reticle", "crossing");
    }
    function hostPose(pose: Affine2D) {
      f.holder.pose = f.card.pose = pose;
    }

    return { ...f, targets, cross, reticle, hostPose };
  }

  it("starts at the play-line crossing, drops the lift, and reaches 63% at 134 ms", () => {
    const f = heldCard({ lift: true });
    expectPose(f.shown(), at(1797, 1000 - HELD_CARD_DRAG_LIFT_PX));
    expect(f.controller.move(1797, 899, 55, 900)).toEqual({ ack: false });
    f.cross();
    expectPose(f.shown(), at(1797, 1000));
    f.draw(null, CROSSING_MS + 134);
    expect(Math.abs(f.shown()[4] - (1797 + (1201 - 1797) * 0.632))).toBeLessThan(2);
    expect(Math.abs(f.shown()[5] - (1000 + (921.75 - 1000) * 0.632))).toBeLessThan(2);
    expect(f.shown()[0]).toBeCloseTo(1 - 0.25 * 0.632, 3);
    expect(f.extension.wants?.fields).toContain("instance_id");
  });

  it.each([false, undefined])("keeps the boundary hold and drag lift for a %s report", single => {
    const f = heldCard({ single: false, lift: true });
    if (single !== undefined) f.targets.replace([{ instanceId: INSTANCE_ID, single }]);
    const last = f.shown();
    f.cross();
    f.draw(null, CROSSING_MS + 134);
    expectPose(f.shown(), last);
    expect(f.redraw).not.toHaveBeenCalled();

    f.reticle();
    f.requestRedraw.mockClear();
    f.controller.inputResult({ requestId: "line", success: true, frame: 4 });
    expect(f.requestRedraw).not.toHaveBeenCalled();
  });

  it("ignores the moving finger while easing to the target", () => {
    const f = heldCard();
    const still = heldCard();
    f.cross();
    still.cross();
    f.controller.move(330, 670, 97);
    f.controller.move(1600, 405, 125);
    f.draw(null, 194);
    still.draw(null, 194);
    expectPose(f.shown(), still.shown());
    expect(f.shown()[4]).toBeCloseTo(1420.26, 1);
    f.draw(null, 600);
    expect(Math.abs(f.shown()[4] - 1201)).toBeLessThan(11);
  });

  it("hands over to a matching arrow frame without a jump", () => {
    const f = heldCard();
    f.cross();
    f.draw(null, 194);
    const previous = f.shown();
    f.hostPose(previous);
    f.arrow.visible = true;
    f.draw(4, 210, 4);
    expect(cornerStep({ x: 0, y: 0, w: WIDTH, h: 180 }, previous, f.shown())).toBeLessThanOrEqual(4);
    expect(f.poseEntry()).toBeNull();
    expect(f.redraw).not.toHaveBeenCalled();
  });

  it("keeps the card offset inside the scaled and centred holder", () => {
    const f = heldCard();
    f.card.pose = at(1782 + 12, 1000 - 162);
    const label = f.items.get(HAND_INDEX)!;
    label.pose = mulAffine(f.holder.pose!, at(5, -235));
    const labelInCard = mulAffine(invertAffine(f.card.pose), label.pose);
    f.cross();
    f.draw(null, 1800);
    expect(f.overrides.get(HOLDER)?.raise).toBe(true);
    expect(f.overrides.get(CARD)).toBeNull();
    expectPose(f.shown(HAND_INDEX), mulAffine(f.shown(), labelInCard));
    expect(Math.abs(f.shown()[4] - (1201 + 12 * 0.75))).toBeLessThan(0.01);
    expect(Math.abs(f.shown()[5] - (921.75 - 162 * 0.75))).toBeLessThan(0.01);
  });

  it("resumes following immediately at the play line", () => {
    const f = heldCard({ lift: true });
    f.cross();
    expect(f.controller.move(600, 899, 125)).toEqual({ ack: false });
    f.controller.setHeld(NON_CARD, 899, "drag");
    f.draw(null, 125);
    const last = f.shown();
    expect(last[4]).toBeGreaterThan(1500);
    expect(f.controller.move(600, 900, 125)).toEqual({ ack: true });
    f.controller.sent("leave", "crossing");
    f.controller.setHeld(NON_CARD, 900, "drag");
    f.draw(null, 125);
    expectPose(f.shown(), last);
    f.drawThrough(125 + RESUME_MS);
    expectPose(f.shown(), at(600, 900));
  });

  it("starts from the drawn pose when a false report turns true above the line", () => {
    const f = heldCard({ single: false });
    f.targets.replace([{ instanceId: INSTANCE_ID, single: false }]);
    f.cross();
    f.controller.inputResult({ requestId: "line", success: true, frame: 4 });
    f.draw(4, 75, 4);
    const last = f.shown();
    f.targets.replace([{ instanceId: INSTANCE_ID, single: true }]);
    f.draw(5, 100, 5);
    expectPose(f.shown(), last);
    f.draw(null, 234);
    expect(Math.abs(f.shown()[4] - (last[4] + (1201 - last[4]) * 0.632))).toBeLessThan(2);
  });

  it("requests the next draw on a new report with a still finger and no host picture", () => {
    const f = heldCard({ single: false });
    f.cross();
    const last = f.shown();
    f.requestRedraw.mockClear();
    f.targets.replace([{ instanceId: INSTANCE_ID, single: true }]);
    expect(f.requestRedraw).toHaveBeenCalledOnce();
    f.draw(null, 100);
    expectPose(f.shown(), last);
    expect(f.redraw).toHaveBeenCalledOnce();
    f.draw(null, 234);
    expect(f.shown()[4]).toBeLessThan(last[4] - 300);

    f.extension.dispose!();
    f.requestRedraw.mockClear();
    f.targets.replace([]);
    expect(f.requestRedraw).not.toHaveBeenCalled();
  });

  it("continues converging on release before the arrow, then hands over to the host", () => {
    const f = heldCard();
    f.cross();
    f.draw(null, 95);
    const released = f.shown();
    f.controller.up(1797, 880, 97);
    f.controller.sent("release", "release");
    f.controller.inputResult({ requestId: "release", success: true, frame: 4 });
    f.draw(4, 135, 5);
    expect(f.shown()[4]).toBeLessThan(released[4] - 100);
    const beforeArrow = f.shown();

    f.arrow.visible = true;
    f.hostPose(at(1710, 960, 0.94));
    f.draw(5, 185, 6);
    expect(f.shown()[4]).toBeLessThan(beforeArrow[4] - 100);
    expect(f.poseEntry()).not.toBeNull();
    f.hostPose(at(1450, 940, 0.87));
    f.draw(6, 280, 7);
    expect(f.shown()[4]).toBeLessThan(1320);
    f.hostPose(TARGET);
    f.draw(7, 800, 8);
    expectPose(f.shown(), TARGET);
    expect(f.poseEntry()).toBeNull();
    f.draw(null, 816);
    expect(f.poseEntry()).toBeNull();
  });

  it.each(["reply", "pictures"])("hands over after two settled held pictures without an arrow (%s first)", first => {
    const f = heldCard();
    f.cross();
    f.draw(null, 95);
    f.controller.up(1797, 880, 97);
    f.controller.sent("release", "release");
    const releaseReply = () => f.controller.inputResult({ requestId: "release", success: true, frame: 4 });
    if (first === "reply") releaseReply();

    f.draw(4, 110, 4);
    f.draw(5, 135, 5);
    const firstSettled = f.shown();
    f.draw(6, 175, 5);
    const last = f.shown();
    expect(last[4]).toBeLessThan(firstSettled[4]);
    expect(f.redraw).toHaveBeenCalledOnce();
    f.draw(7, 200, 6);
    if (first === "pictures") releaseReply();
    f.draw(null, 200);
    if (first === "reply") expectPose(f.shown(), last);
    const handover = f.shown();
    f.draw(8, 217, 7);
    expect(f.shown()[4]).toBeGreaterThan(handover[4]);
    f.drawUntilReleased();
    f.draw(null, 1100);
    expectPose(f.shown(), at(1782, 1000));
    expect(f.poseEntry()).toBeNull();
    expect(f.redraw).not.toHaveBeenCalled();
  });

  function releaseBeforeLateArrow(single: boolean, picturesFirst = false) {
    const f = heldCard({ single });
    f.cross();
    f.draw(null, 95);
    f.controller.up(1797, 880, 97);
    f.controller.sent("release", "release");
    const releaseReply = () => f.controller.inputResult({ requestId: "release", success: true, frame: 4 });
    if (!picturesFirst) releaseReply();
    f.draw(4, 135, 5);
    f.draw(5, 170, 6);
    const beforeArrow = f.shown();

    f.arrow.visible = true;
    f.hostPose(at(1450, 940, 0.87));
    f.draw(6, 185, 7);
    const beforeTargeting = picturesFirst ? f.shown() : beforeArrow;
    if (picturesFirst) {
      releaseReply();
      f.draw(null, 185);
    }
    return { ...f, beforeTargeting };
  }

  it.each(["reply", "pictures"])("resumes centring when the arrow appears after a held release (%s first)", first => {
    const f = releaseBeforeLateArrow(true, first === "pictures");
    let last = f.shown()[4];
    expect(f.redraw).toHaveBeenCalledOnce();
    expectPose(f.shown(), f.beforeTargeting);
    for (const now of [201, 233, 280]) {
      f.draw(null, now);
      expect(f.shown()[4]).toBeLessThan(last);
      expect(f.redraw).toHaveBeenCalledOnce();
      last = f.shown()[4];
    }

    f.hostPose(TARGET);
    f.draw(7, 1200, 8);
    expectPose(f.shown(), TARGET);
    expect(f.poseEntry()).toBeNull();
    expect(f.redraw).not.toHaveBeenCalled();
    f.draw(null, 1216);
    expectPose(f.shown(), TARGET);
    expect(f.poseEntry()).toBeNull();
    expect(f.redraw).not.toHaveBeenCalled();
  });

  it("keeps the held pose through the same late arrow without a single-target report", () => {
    const f = releaseBeforeLateArrow(false);
    f.hostPose(TARGET);
    f.draw(7, 1200, 8);
    expectPose(f.shown(), at(1782, 1000));
    expect(f.redraw).not.toHaveBeenCalled();
  });

  it("restores hand focus after a predicted re-grab is refused on release", () => {
    const f = heldCard();
    f.controller.inputResult({ requestId: "second-drag", success: false });
    f.cross();
    f.controller.inputResult({ requestId: "line", success: true, frame: 3 });
    f.draw(null, 95);
    f.controller.up(1797, 880, 97);
    f.controller.sent("release", "release");
    f.controller.inputResult({ requestId: "release", success: true, frame: 4 });
    f.holder.parent = CONTAINER;
    f.hostPose(at(800, 950, 0.8));
    f.draw(4, 110, 4);
    expect(f.shown()[4]).toBeGreaterThan(1400);
    f.draw(5, 135, 5);
    f.drawUntilReleased();

    f.controller.down(HITBOX, 800, 950, 2000);
    expect(f.controller.activeCard()).toBe(CARD);
    expect(f.controller.wantsFocusAck()).toBe(true);
  });

  it("keeps easing through a lagging host arrow and requests each draw until handover", () => {
    const f = heldCard();
    f.cross();
    f.draw(null, 143);
    let last = f.shown()[4];
    f.arrow.visible = true;
    f.hostPose(at(1607.46, 973, 0.91));
    f.draw(4, 153.8, 4);
    expect(f.shown()[4]).toBeCloseTo(1497, -1);
    for (const now of [153.8, 170, 186, 202, 218, 234]) {
      if (now > 153.8) f.draw(null, now);
      expect(f.shown()[4]).toBeLessThan(last);
      expect(f.redraw).toHaveBeenCalledOnce();
      expect(f.poseEntry()).not.toBeNull();
      last = f.shown()[4];
    }

    f.hostPose(TARGET);
    f.draw(5, 800, 5);
    expectPose(f.shown(), TARGET);
    expect(f.poseEntry()).toBeNull();
    expect(f.redraw).not.toHaveBeenCalled();
  });

  it.each(["reply", "picture"])("returns from the predicted pose when refusal evidence arrives %s first", first => {
    const f = heldCard();
    f.cross();
    f.reticle();
    const dragReply = () => f.controller.inputResult({ requestId: "second-drag", success: true, frame: 6 });
    const lineReply = () => f.controller.inputResult({ requestId: "line", success: true, frame: 3 });
    lineReply();
    f.controller.inputResult({ requestId: "reticle", success: true, frame: 4 });
    if (first === "reply") dragReply();
    f.draw(4, 140, 5);
    expect(f.shown()[4]).toBeLessThan(1550);

    const resting = at(800, 950, 0.8);
    f.holder.parent = CONTAINER;
    f.hostPose(resting);
    f.draw(5, 165, 6);
    expect(f.shown()[4]).toBeGreaterThan(1400);
    const previous = f.shown();
    f.draw(6, 165, 7);
    if (first === "picture") dragReply();
    f.draw(null, 165);
    expectPose(f.shown(), previous);
    f.draw(null, 182);
    expect(f.shown()[4]).toBeLessThan(previous[4]);
    f.drawUntilReleased();
    expectPose(f.shown(), resting);
  });

  it.each([
    { immediate: false, picturesFirst: false },
    { immediate: false, picturesFirst: true },
    { immediate: true, picturesFirst: false },
    { immediate: true, picturesFirst: true }
  ])("resumes after two settled no-arrow frames (drag-start crossing: $immediate, pictures first: $picturesFirst)", ({
    immediate, picturesFirst
  }) => {
    const f = heldCard({ immediate, lift: true });
    if (!immediate) f.cross();
    f.reticle();
    const lineReply = () => f.controller.inputResult({ requestId: immediate ? "second-drag" : "line", success: true, frame: 6 });
    f.controller.inputResult({ requestId: "reticle", success: true, frame: 4 });
    if (!picturesFirst) lineReply();

    f.draw(4, 110, 6);
    f.draw(5, 130, 7);
    f.draw(6, 150, 7);
    f.draw(null, 160);
    const last = f.shown();
    expect(last[4]).toBeLessThan(1520);
    expect(last[5]).toBeGreaterThan(900);
    expect(f.redraw).toHaveBeenCalledOnce();

    f.draw(7, 160, 8);
    if (picturesFirst) lineReply();
    f.draw(null, 160);
    expectPose(f.shown(), last);
    f.controller.move(1720, 760, 161);
    f.controller.setHeld(NON_CARD, 760, "drag");
    f.drawThrough(160 + RESUME_MS);
    expectPose(f.shown(), at(1720, 760 - HELD_CARD_DRAG_LIFT_PX));
  });
});

describe("client card drag query cache", () => {
  function withEpoch(query: ItemQuery) {
    let epoch = 1;
    const batch: BatchItemQuery = {
      [BATCH_QUERY]: { epoch: () => epoch, visibleMany: vi.fn(), rows: vi.fn() }
    };
    Object.assign(query, batch);
    return () => { epoch++; };
  }

  it("reads each reticle and the arrow once across repeated moves in one query epoch", () => {
    const f = fixture();
    withEpoch(f.query);
    const rect = vi.spyOn(f.query, "subtreeRect");
    const visible = vi.spyOn(f.query, "visible");
    f.press();
    expect(rect.mock.calls).toEqual([[RETICLE_A], [RETICLE_B], [RETICLE_C]]);
    expect(f.controller.move(220, 1000, 10)).toEqual({ ack: true });
    expect(f.controller.move(250, 1000, 11)).toEqual({ ack: false });
    expect(f.controller.move(310, 1000, 12)).toEqual({ ack: true });
    expect(f.controller.move(350, 1000, 13)).toEqual({ ack: false });
    expect(rect.mock.calls).toEqual([[RETICLE_A], [RETICLE_B], [RETICLE_C]]);
    expect(visible.mock.calls.filter(([id]) => id === ARROW)).toEqual([[ARROW]]);
  });

  it.each([true, false])("reads an accepted transaction before the next draw (epoch available: %s)", cached => {
    const f = fixture();
    const accept = cached ? withEpoch(f.query) : () => {};
    f.drag();
    const rect = vi.spyOn(f.query, "subtreeRect");
    const visible = vi.spyOn(f.query, "visible");
    f.arrow.visible = true;
    f.items.get(RETICLE_A)!.rect = { x: 250, y: 850, w: 40, h: 100 };
    accept();
    // The arrow disables the play-zone crossing. The next sample enters the moved reticle.
    expect(f.controller.move(220, 880, 20)).toEqual({ ack: false });
    expect(f.controller.move(260, 880, 21)).toEqual({ ack: true });
    expect(rect.mock.calls.filter(([id]) => id === RETICLE_A)).toHaveLength(cached ? 1 : 2);
    expect(visible.mock.calls.filter(([id]) => id === ARROW)).toHaveLength(cached ? 1 : 2);
  });

  it("holds on a reticle crossing in the first drag sample", () => {
    const f = fixture();
    withEpoch(f.query);
    f.press();
    expect(f.controller.move(310, 1000, 10)).toEqual({ ack: true });
    f.controller.sent("drag", "drag");
    f.draw(null, 10);
    expectPose(f.shown(), at(310, 1000));
  });

  it("refreshes the reticles when their metadata groups change at the same epoch", () => {
    const f = fixture();
    withEpoch(f.query);
    f.drag();
    const reticle = f.items.get(RETICLE_A)!.meta;
    f.extension.onItemMeta!({ form: "delta", items: [{ ...reticle, groups: [] }] });
    expect(f.controller.move(310, 1000, 20)).toEqual({ ack: false });
    f.extension.onItemMeta!({ form: "delta", items: [reticle] });
    expect(f.controller.move(360, 1000, 21)).toEqual({ ack: true });
  });

  it("still acknowledges reticle crossings while targeting", () => {
    const f = fixture();
    const accept = withEpoch(f.query);
    f.drag();
    f.arrow.visible = true;
    accept();
    f.draw(3, 15, 3);
    f.drawUntilReleased();
    expect(f.controller.move(250, 1000, 100)).toEqual({ ack: false });
    expect(f.controller.move(310, 1000, 101)).toEqual({ ack: true });
  });
});

describe("client card geometry", () => {
  it.each([-8, 8])("focuses a five-card hand's %s-degree edge card upright at full scale", degrees => {
    const f = fixture();
    const x = degrees < 0 ? 775.65 : 1626.35;
    const radians = degrees * Math.PI / 180;
    const c = 0.8 * Math.cos(radians), s = 0.8 * Math.sin(radians);
    f.items.get(CONTAINER)!.pose = at(0, 1080);
    f.holder.pose = f.card.pose = [c, s, -s, c, x, 1090];
    f.press();
    const pose = f.shown();
    expectPose(pose, at(x, 871));
    expect(pose[5] - pose[3] * 162.5).toBeCloseTo(708.5);
  });

  it.each([false, true])("places the upright holder on the finger after a fresh pickup (focused: %s)", focused => {
    const f = fixture();
    f.holder.pose = focused ? at(100, 741) : [0.79, 0.12, -0.12, 0.79, 100, 950];
    f.card.pose = mulAffine(f.holder.pose, at(10, -5));
    f.press();
    expect(f.controller.move(230, 980, 10)).toEqual({ ack: true });
    f.draw(null, 10);
    expectPose(f.shown(), at(240, 975));
  });

  it("uses tweened holders for focus, neighbour spacing and handover", () => {
    const f = fixture(undefined, true);
    const tweenedCard: Affine2D = [0, 0.8, -0.8, 0, 140, 930];
    const tweenedLeft = at(50, 940, 0.75);
    f.holderTweens.set(HOLDER, tweenedCard);
    f.holderTweens.set(LEFT_HOLDER, tweenedLeft);
    f.draw(null, 0);

    f.press();
    expectPose(f.shown(), at(140, 741));

    expect(f.controller.move(220, 1000, 10)).toEqual({ ack: true });
    f.controller.sent("drag", "drag");
    f.holder.parent = HAND;
    f.draw(2, 10, 2);
    expectPose(f.shown(LEFT_CARD), tweenedLeft);
    f.drawThrough(70);
    expectPose(f.shown(LEFT_CARD), at(72.5, 940, 0.75));
    const dragged = f.shown();
    const shifted = f.shown(LEFT_CARD);

    f.release();
    f.controller.inputResult({ requestId: "release", success: false });
    f.holder.parent = CONTAINER;
    f.holderTweens.set(HOLDER, at(146, 920, 0.82));
    f.holderTweens.set(LEFT_HOLDER, at(60, 936, 0.76));
    f.draw(3, 80, 3);
    expectPose(f.shown(), dragged);
    expectPose(f.shown(LEFT_CARD), shifted);

    const returned = at(152, 910, 0.84);
    const leftReturned = at(65, 934, 0.77);
    f.holderTweens.set(HOLDER, returned);
    f.holderTweens.set(LEFT_HOLDER, leftReturned);
    f.drawUntilReleased();
    f.drawUntilReleased(LEFT_CARD);
    expectPose(f.shown(), returned);
    expectPose(f.shown(LEFT_CARD), leftReturned);
  });

  it("predicts the focus lift through the displayed parent chain and retained ancestor override", () => {
    const f = fixture();
    const parent: Affine2D = [0, 1.5, -1.5, 0, 360, 80];
    const cardLocal = at(10, 15);
    f.items.get(CONTAINER)!.pose = parent;
    f.holder.pose = mulAffine(parent, at(100, 900, 0.72));
    f.card.pose = mulAffine(f.holder.pose, cardLocal);
    f.overrides.set(CONTAINER, { transform: at(0, -25) });

    f.press();
    const focus: Affine2D = [0, 1.5, -1.5, 0, 651, 220];
    expectPose(f.shown(), focus);
    expect(f.poseEntry()?.raise).toBe(true);
    f.holder.pose = mulAffine(parent, at(110, -209));
    f.card.pose = mulAffine(f.holder.pose, cardLocal);
    f.draw(null, 20);
    expectPose(f.shown(), focus);
    f.draw(2, 30, 2);
    expectPose(f.shown(), focus);
    f.overrides.set(CONTAINER, { transform: at(0, -35) });
    f.drawUntilReleased();
    expect(f.shown()[5]).toBeCloseTo(225);
  });

  it("moves the holder to the finger across the drag threshold and holds the last drawn pose on release", () => {
    const f = fixture();
    f.press();
    const focus = f.shown();
    expect(f.controller.move(206, 1002, 10)).toEqual({ ack: false });
    f.draw(null, 10);
    expectPose(f.shown(), focus);
    expect(f.controller.move(215, 995, 20)).toEqual({ ack: true });
    expect(f.controller.move(200, 1000, 21)).toEqual({ ack: false });
    f.draw(null, 21);
    expectPose(f.shown(), at(200, 1000));
    expect(f.poseEntry()?.raise).toBe(true);

    expect(f.controller.move(236, 976, 30)).toEqual({ ack: false });
    f.draw(null, 30);
    const dragged = f.shown();
    expectPose(dragged, at(236, 976));
    f.controller.move(246, 966, 31);
    f.controller.up(250, 962, 32);
    f.controller.sent("release", "release");
    f.draw(null, 33);
    expectPose(f.shown(), dragged);
    expect(f.poseEntry()?.raise).toBe(true);
    f.controller.inputResult({ requestId: "release", success: false });
    f.draw(null, 35);
    f.drawUntilReleased();
  });

  it("follows a single large first move at the finger", () => {
    const f = fixture();
    f.press();
    expect(f.controller.move(580, 980, 10)).toEqual({ ack: true });
    f.draw(null, 10);
    expectPose(f.shown(), at(580, 980));
  });

  it("moves neighbours toward the gap until the drag watermark is applied", () => {
    const f = fixture(undefined, true);
    f.drag(false);
    f.drawThrough(70);
    expect(f.shown(LEFT_CARD)[4]).toBeCloseTo(40);
    expect(f.shown(RIGHT_CARD)[4]).toBeCloseTo(190);
    expect(f.poseEntry(LEFT_CARD)?.raise).toBe(false);

    f.items.get(LEFT_CARD)!.pose = at(65, 950, 0.72);
    f.items.get(RIGHT_CARD)!.pose = at(210, 950, 0.72);
    f.controller.inputResult({ requestId: "drag", success: true, frame: 3 });
    f.draw(3, 80, 3);
    expect(f.shown(LEFT_CARD)[4]).toBeGreaterThan(40);
    expect(f.shown(RIGHT_CARD)[4]).toBeCloseTo(185);
    const left = f.shown(LEFT_CARD), right = f.shown(RIGHT_CARD);

    f.draw(4, 90, 4);
    expectPose(f.shown(LEFT_CARD), left);
    expectPose(f.shown(RIGHT_CARD), right);
    f.drawUntilReleased(RIGHT_CARD);
    expect(f.poseEntry(LEFT_CARD)).toBeNull();
    expect(f.shown(LEFT_CARD)[4]).toBeCloseTo(65);
    expect(f.shown(RIGHT_CARD)[4]).toBeCloseTo(210);
    expect([...f.overrides.writes].sort()).toEqual([HOLDER, HITBOX, LEFT_HOLDER, RIGHT_HOLDER].sort());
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
    f.drawUntilReleased(RIGHT_CARD);
    expect(f.shown(RIGHT_CARD)[4]).toBeCloseTo(210);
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
    f.drawUntilReleased(RIGHT_CARD);
  });

  it.each(["blocked drag", "refused release"])("returns neighbours from their last drawn positions after a %s", outcome => {
    const f = fixture(undefined, true);
    f.drag(false);
    f.drawThrough(70);
    const left = f.shown(LEFT_CARD);
    expect(left[4]).toBeGreaterThan(20);
    f.controller.inputResult({ requestId: "drag", success: true, frame: 2 });
    if (outcome === "refused release") {
      f.release();
      f.controller.inputResult({ requestId: "release", success: true, frame: 2 });
    }
    f.holder.parent = CONTAINER;
    f.draw(3, 90, 3);
    expectPose(f.shown(LEFT_CARD), left);
    f.drawUntilReleased(LEFT_CARD);
    expect(f.shown(LEFT_CARD)[4]).toBeCloseTo(20);
    f.drawUntilReleased(RIGHT_CARD);
    f.drawUntilReleased();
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
    f.drawUntilReleased();

    f.controller.down(HITBOX, 200, 1000, 165);
    f.controller.sent("second", "press");
    f.draw(null, 170);
    f.draw(null, 180);
    expect(reaction.mock.calls).toEqual([["first", 18], ["second", 170]]);
  });
});

export type CardFixtureFactory = typeof fixture;

it("records hand prediction oracle traces", () => {
  recordPredictionTraces(fixture);
});
