// Records the browser card controller that the guest predictor (../predictor.c) is compared with: the
// controller and its override table are captured at each supplied draw, and ../replay.mjs replays the
// trace through the independently compiled predictor. scripts/test-client-guest.sh runs this file.
// `describe`, `it` and `expect` are Vitest globals: this folder has no packages of its own.
import { writeFileSync } from "node:fs";
import {
  invertAffine, mulAffine, type Affine2D, type ItemMeta, type ItemQuery, type OverrideTable, type OverrideValues,
  type Rect
} from "@scenewire/render-stream-client";

import { createClientCardsExtension } from "./clientCards";
import { createClientCardsAck } from "./clientCardsAck";
import {
  RS_GROUP_CREATURE_RETICLE, RS_GROUP_HAND_CONTAINER, RS_GROUP_HAND_HOLDER, RS_GROUP_HAND_ROOT, RS_GROUP_TARGETING_ARROW
} from "./groups";
import { createHandTargets, type HandTargets } from "./handTargets";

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

function corners({ x, y, w, h }: Rect, [a, b, c, d, tx, ty]: Affine2D): number[][] {
  return [[x, y], [x + w, y], [x, y + h], [x + w, y + h]].map(([u, v]) => [a * u + c * v + tx, b * u + d * v + ty]);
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
  function poseEntry(id = CARD) {
    const holder = id === LEFT_CARD ? LEFT_HOLDER : id === RIGHT_CARD ? RIGHT_HOLDER : HOLDER;
    return overrides.get(query.parent(id) === holder ? holder : id);
  }
  function shown(id = CARD): Affine2D {
    return mulAffine(overrides.effective(id), query.displayedTransform!(id)!);
  }
  reset();
  draw(1, 0, 1);
  return { controller, query, redraw, items, holder, card, arrow, overrides, draw, poseEntry, shown };
}

// The recorder's view of the fixture's items.
const FAN = CONTAINER, HIT = HITBOX;
const NEIGHBORS = [LEFT_HOLDER, RIGHT_HOLDER];
const RETICLES = [RETICLE_A, RETICLE_B, RETICLE_C];
const SURFACE_WIDTH = 1920, SURFACE_HEIGHT = 1080;
const instanceId = "9007199254740999";

function recordPredictionTraces(): void {
  const traces: Record<string, object[]> = {};

  function start(name: string, single = false, fan = false) {
    const targets = createHandTargets();
    const ack = createClientCardsAck();
    const f = fixture(1, fan, undefined, { handTargets: targets, presentation: [SURFACE_WIDTH, SURFACE_HEIGHT] });
    f.holder.meta = { ...f.holder.meta, instanceId };
    targets.replace([{ instanceId, single }]);
    if (!fan) f.holder.parent = HAND;
    const steps: object[] = [];
    traces[name] = steps;
    const events: number[][] = [], replies: number[][] = [];
    const sent = new Map<number, { gesture: number; kind: number }>();
    let gesture = 0, request = 0, seq = 1, frame = 1, dragging = false;
    let x = 200, y = 1000;
    const holders = fan ? [HOLDER, ...NEIGHBORS] : [HOLDER];

    function input(kind: number, ms: number, marked: boolean, gameY = y): number {
      const id = ++request;
      const press = kind === 3, release = kind === 6;
      sent.set(id, { gesture, kind });
      ack.sent(String(id), press ? "press" : release ? "release" : "hover", ms);
      if (marked) f.controller.sent(String(id), press ? "press" : release ? "release" : kind === 4 ? "drag" : "crossing");
      events.push([gesture, 1, kind, id, HOLDER, 1, ms, x, y, x, gameY, dragging ? 8 : 0]);
      return id;
    }
    function press(ms: number, px = 200, py = 1000): number {
      x = px; y = py; gesture++; dragging = false;
      f.controller.down(HIT, x, y, ms, y);
      expect(f.controller.activeCard()).toBe(HOLDER + 1);
      events.push([gesture, 1, 1, 0, HOLDER, 1, ms, x, y, x, y, 0]);
      return input(3, ms, true);
    }
    function move(ms: number, px: number, py: number, crossing: boolean, gameY = py): number {
      x = px; y = py;
      const kind = dragging ? 5 : 4;
      dragging = true;
      const marked = f.controller.move(x, y, ms, y).ack;
      expect(marked, name + " at " + ms).toBe(crossing);
      return input(kind, ms, marked, gameY);
    }
    function release(ms: number): number {
      f.controller.up(x, y, ms);
      dragging = false;
      return input(6, ms, true);
    }
    function reply(id: number, ms: number, at: number, success = true) {
      const requestId = String(id);
      ack.receive({ type: "input-result", requestId, success, frame: at });
      const result = ack.debug.acks().find(row => row.requestId === requestId)!;
      f.controller.inputResult(result);
      const origin = sent.get(id)!;
      replies.push([origin.gesture, id, origin.kind, result.success ? 1 : 2, result.frame!, ms]);
    }
    function draw(now: number, next?: number) {
      if (next !== undefined) {
        ack.observer.onTransaction({ seq: ++seq, frame: next, arrivalMs: now });
        frame = ack.frameOfSeq(seq)!;
      }
      f.draw(next === undefined ? null : seq, now, frame);
      const objects = holders.map(id => {
        const holder = f.items.get(id)!;
        const bits = (id === HOLDER && single ? 1 : 0) | (holder.parent === FAN ? 2 : 4) | (f.arrow.visible ? 8 : 0);
        return { id, bits, bounds: [0, 0, 120, 180], pose: holder.pose! };
      });
      const reticles = RETICLES.map(id => {
        const { x, y, w, h } = f.query.subtreeRect(id)!;
        return { id, bits: 32, bounds: [x, y, w, h], pose: [1, 0, 0, 1, 0, 0] };
      });
      const pictures = next === undefined ? [] : [[seq, frame, HOLDER, 1, 0, objects[0].bits]];
      const expected = holders.flatMap(id => {
        const entry = f.poseEntry(id + 1);
        return entry ? [{ id, pose: f.shown(id + 1), raise: entry.raise }] : [];
      });
      steps.push({
        now, seq, frame, objects: [...objects, ...reticles], events: events.splice(0), replies: replies.splice(0),
        pictures, expected, redraw: f.redraw.mock.calls.length > 0
      });
    }
    return { f, press, move, release, reply, draw };
  }

  {
    const t = start("fan and refused release", false, true);
    t.press(0);
    t.move(10, 220, 1000, true);
    for (const time of [10, 40, 70, 100, 130]) t.draw(time);
    expect(t.f.shown(31)[4]).toBeCloseTo(60);
    expect(t.f.shown(41)[4]).toBeCloseTo(160);
    const release = t.release(131);
    t.reply(release, 132, 3, false);
    for (let i = 0; i <= 27; i++) t.draw(132 + i * 20);
    expect(t.f.overrides.size).toBe(0);
  }
  for (const released of [false, true]) {
    const t = start("ordered reticle samples " + (released ? "released" : "held"));
    t.press(0);
    t.move(10, 220, 1000, true);
    t.draw(10);
    const enter = t.move(11, 300, 1000, true);
    t.move(12, 350, 1000, false);
    t.move(13, 351, 1000, true);
    const last = t.move(14, 410, 1000, true);
    t.move(15, 440, 1000, false);
    if (released) t.release(16);
    t.reply(enter, 17, 1);
    t.draw(17, 2);
    expect(t.f.shown()[4]).toBeCloseTo(220);
    t.reply(last, 18, 2);
    t.draw(18, 3);
    t.draw(48);
    t.draw(78);
    expect(t.f.shown()[4]).toBeCloseTo(released ? 220 : 440);
  }
  for (const late of [false, true]) {
    const t = start("play line " + (late ? "pictures first" : "reply first"), true);
    t.f.items.get(21)!.rect = { x: 400, y: 700, w: 100, h: 120 };
    t.press(0);
    t.move(10, 220, 1000, true);
    t.draw(10);
    t.move(12, 220, 900, false, 880);
    const line = t.move(14, 220, 899, true, 920);
    const reticle = t.move(15, 420, 780, true);
    t.reply(reticle, 16, 2);
    if (!late) t.reply(line, 16, 4);
    t.draw(16, 3);
    t.draw(148, 4);
    expect(t.f.shown()[4]).toBeCloseTo(220 + (960 - 220) * (1 - Math.exp(-1)), 4);
    t.draw(150, 5);
    t.draw(160);
    t.draw(170, 6);
    if (late) { t.reply(line, 170, 4); t.draw(170); }
    t.draw(200);
    t.draw(230);
    expect(t.f.shown()[4]).toBeCloseTo(420);
  }
  {
    const t = start("failed drag restores only the fan", false, true);
    t.press(0);
    const drag = t.move(10, 220, 1000, true);
    t.draw(10);
    t.draw(40);
    t.draw(70);
    t.reply(drag, 71, 2, false);
    t.draw(71);
    t.move(72, 240, 980, false);
    t.draw(91);
    expect(t.f.shown()[4]).toBeCloseTo(240);
    expect(t.f.shown(31)[4]).toBeLessThan(40);
  }
  {
    const t = start("failed play line keeps aiming", true);
    t.press(0);
    t.move(10, 220, 1000, true);
    t.draw(10);
    const line = t.move(20, 260, 800, true);
    t.draw(20);
    t.reply(line, 25, 2, false);
    t.draw(25, 3);
    t.draw(154, 4);
    expect(t.f.shown()[4]).toBeCloseTo(220 + (960 - 220) * (1 - Math.exp(-1)), 4);
  }
  {
    const t = start("failed boundary resumes following");
    t.press(0);
    t.move(10, 220, 1000, true);
    t.draw(10);
    const crossing = t.move(20, 310, 1000, true);
    t.draw(20);
    t.reply(crossing, 25, 2, false);
    t.draw(25);
    t.draw(55);
    t.draw(85);
    expect(t.f.shown()[4]).toBeCloseTo(310);
  }
  {
    const t = start("failed crossing after release", true);
    t.press(0);
    t.move(10, 220, 1000, true);
    t.draw(10);
    const crossing = t.move(20, 260, 800, true);
    t.draw(20);
    const release = t.release(25);
    t.draw(30);
    t.reply(crossing, 40, 2, false);
    t.draw(40, 3);
    t.draw(154);
    expect(t.f.shown()[4]).toBeCloseTo(220 + (960 - 220) * (1 - Math.exp(-1)), 4);
    t.reply(release, 155, 4);
    t.draw(160, 5);
    t.draw(180, 6);
  }
  {
    const t = start("late arrow after release", true);
    t.press(0);
    t.move(10, 220, 1000, true);
    t.draw(10);
    t.move(20, 260, 800, true);
    t.draw(20);
    const release = t.release(25);
    t.reply(release, 26, 3);
    t.draw(50, 4);
    t.draw(80, 5);
    t.draw(90);
    t.f.arrow.visible = true;
    t.draw(110, 6);
    t.draw(244);
    const pose = t.f.shown();
    t.f.holder.pose = t.f.card.pose = pose;
    t.draw(250, 7);
    expect(t.f.poseEntry()).toBeNull();
  }
  {
    const t = start("re-grab held card", true);
    const press = t.press(0);
    const drag = t.move(10, 310, 910, true);
    t.reply(drag, 11, 1);
    t.reply(press, 11, 1);
    t.draw(11, 2);
    const release = t.release(20);
    t.reply(release, 21, 2);
    t.f.holder.pose = t.f.card.pose = [1, 0, 0, 1, 310, 910];
    t.draw(30, 3);
    t.draw(40);
    t.press(41, 305, 910);
    t.move(50, 330, 910, true);
    t.draw(50);
    expect(t.f.shown()[4]).toBeCloseTo(335);
    t.move(55, 330, 800, true);
    t.draw(55);
    t.draw(189);
  }
  if (process.env.COUCH_PREDICTION_TRACE) {
    writeFileSync(process.env.COUCH_PREDICTION_TRACE, JSON.stringify(traces));
  }
}

it("records hand prediction oracle traces", () => {
  recordPredictionTraces();
});
