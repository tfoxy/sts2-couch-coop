// Capture the production controller and override table at each supplied draw.
// The offline replay compares the independently compiled predictor to this file.
import { writeFileSync } from "node:fs";
import { expect } from "vitest";
import { createClientCardsAck } from "@/mirror/clientCardsAck";
import { createHandTargets } from "@/stream-ext/handTargets";
import type { CardFixtureFactory } from "./clientCards.spec";

const HAND = 2, FAN = 3, HOLDER = 10, HIT = 12;
const NEIGHBORS = [30, 40];
const RETICLES = [21, 22, 23];
const WIDTH = 1920, HEIGHT = 1080;
const instanceId = "9007199254740999";

export function recordPredictionTraces(fixture: CardFixtureFactory): void {
  const traces: Record<string, object[]> = {};

  function start(name: string, single = false, fan = false) {
    const targets = createHandTargets();
    const ack = createClientCardsAck();
    const f = fixture(1, fan, undefined, { handTargets: targets, presentation: [WIDTH, HEIGHT] });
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
