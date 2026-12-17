import { describe, expect, it, vi } from "vitest";
import { mulAffine, type Affine2D, type ItemQuery } from "@scenewire/render-stream-client";
import { ExtensionHost } from "@render-stream-test/extensions";

import { createHandReflow, type DragWatermark } from "@/stream-ext/clientCards/handReflow";

const CONTAINER = 1, PICKED = 30;
const HOLDERS = [10, 20, PICKED, 40, 50];
const NEIGHBORS = HOLDERS.filter(id => id !== PICKED);
const WIDTH = 120, HEIGHT = 180;
const radians = (degrees: number) => degrees * Math.PI / 180;

function at(x: number, degrees = 0, scale = 1): Affine2D {
  const cos = Math.cos(radians(degrees)) * scale;
  const sin = Math.sin(radians(degrees)) * scale;
  return [cos, sin, -sin, cos, x, 950];
}

function corners([a, b, c, d, x, y]: Affine2D): number[][] {
  return [[0, 0], [WIDTH, 0], [0, HEIGHT], [WIDTH, HEIGHT]].map(([u, v]) => [a * u + c * v + x, b * u + d * v + y]);
}

function cornerStep(from: Affine2D, to: Affine2D): number {
  const next = corners(to);
  return Math.max(...corners(from).map(([x, y], i) => Math.hypot(next[i][0] - x, next[i][1] - y)));
}

function fixture() {
  const positions = new Map(HOLDERS.map((id, i) => [id, at(i * 120)]));
  const holderOf = (id: number) => id % 10 === 1 ? id - 1 : id;
  const transform = (id: number) => positions.get(holderOf(id)) ?? null;
  const query: ItemQuery = {
    parent: id => id === CONTAINER ? null : holderOf(id) === id ? CONTAINER : holderOf(id),
    children: id => Uint32Array.from(id === CONTAINER ? HOLDERS : positions.has(id) ? [id + 1] : []),
    visible: id => transform(id) !== null,
    transform,
    displayedTransform: transform,
    meta: id => ({ id, path: ".", node: true, groups: [], meta: {} }),
    controlRect(id) {
      const pose = transform(id);
      if (pose === null) return null;
      const points = corners(pose);
      const xs = points.map(([x]) => x), ys = points.map(([, y]) => y);
      const x = Math.min(...xs), y = Math.min(...ys);
      return { x, y, w: Math.max(...xs) - x, h: Math.max(...ys) - y };
    },
    rect: () => null,
    subtreeRect: () => null,
    hitTest: () => null
  };
  const { overrides } = new ExtensionHost([]);
  const requestRedraw = vi.fn();
  const reflow = createHandReflow();
  const drag: DragWatermark = {};
  const holders = new Set(HOLDERS);
  const owned = new Map<number, unknown>();
  let now = 0;
  let hostFrame: number | undefined;
  function draw(seq: number | null, dt = 33) {
    now += dt;
    if (seq !== null) hostFrame = seq;
    requestRedraw.mockClear();
    reflow.beforeDraw({ seq, now, query, overrides, requestRedraw }, hostFrame, now, holders, owned);
  }
  reflow.start({ seq: null, now, query, overrides, requestRedraw }, CONTAINER, PICKED, holders, drag, owned);
  draw(null, 0);
  for (let i = 0; i < 4; i++) draw(null);

  function shown(id: number) { return mulAffine(overrides.effective(id), positions.get(id)!); }
  function retained() { return NEIGHBORS.filter(id => overrides.get(id) !== null); }
  function reachWatermark() {
    drag.afterFrame = 8;
    draw(8);
  }
  return { draw, positions, shown, retained, reachWatermark, requestRedraw };
}

describe("client card neighbour handover", () => {
  it("clears every neighbour on the same draw", () => {
    const f = fixture();
    f.positions.set(10, at(56));
    f.positions.set(50, at(450));
    expect(f.retained()).toEqual(NEIGHBORS);
    f.reachWatermark();
    expect(f.shown(10)[4]).toBe(60);
    expect(f.shown(50)[4]).toBe(420);
    for (let seq = 9; seq < 29 && f.retained().length; seq++) {
      expect(f.retained()).toEqual(NEIGHBORS);
      f.draw(seq);
    }
    expect(f.retained()).toEqual([]);
    expect(cornerStep(f.shown(10), at(56))).toBeCloseTo(0, 8);
    expect(cornerStep(f.shown(50), at(450))).toBeCloseTo(0, 8);
  });

  it("shares the time step and caps elapsed time at 33 ms", () => {
    const f = fixture();
    f.positions.set(10, at(48));
    f.positions.set(20, at(160));
    f.positions.set(40, at(312));
    f.positions.set(50, at(436));
    f.reachWatermark();
    f.draw(null, 100);
    expect(f.shown(10)[4]).toBeCloseTo(60 - 12 * 0.33);
    expect(f.shown(20)[4]).toBeCloseTo(180 - 20 * 0.33);
    const previous = NEIGHBORS.map(f.shown);
    f.draw(null, -10);
    expect(NEIGHBORS.map(f.shown)).toEqual(previous);
  });

  it.each([24, 60])("bounds every corner step through clearing with a %d px gap", gap => {
    const f = fixture();
    f.positions.set(10, at(60 - gap));
    for (const id of NEIGHBORS.slice(1)) f.positions.set(id, f.shown(id));
    f.reachWatermark();
    for (let seq = 9; seq < 29 && f.retained().length; seq++) {
      const previous = NEIGHBORS.map(f.shown);
      const hostBefore = NEIGHBORS.map(id => f.positions.get(id)!);
      // The host keeps moving on these early draws, before settling at its new slot.
      if (gap === 60 && seq <= 11) f.positions.set(10, at(f.positions.get(10)![4] - 3));
      f.draw(seq);
      NEIGHBORS.forEach((id, i) => {
        const hostStep = cornerStep(hostBefore[i], f.positions.get(id)!);
        expect(cornerStep(previous[i], f.shown(id))).toBeLessThanOrEqual(hostStep + 8.000001);
      });
    }
    expect(f.retained()).toEqual([]);
  });

  it("blends a five-degree rotation and scale change within one degree and eight pixels per draw", () => {
    const f = fixture();
    const host = at(60, 5, 0.88);
    f.positions.set(10, host);
    f.reachWatermark();
    for (let seq = 9; seq < 29 && f.retained().length; seq++) {
      const previous = f.shown(10);
      f.draw(seq);
      const next = f.shown(10);
      const angle = (pose: Affine2D) => Math.atan2(pose[1], pose[0]);
      expect(Math.abs(angle(next) - angle(previous))).toBeLessThanOrEqual(radians(1.000001));
      expect(cornerStep(previous, next)).toBeLessThanOrEqual(8.000001);
    }
    expect(f.retained()).toEqual([]);
    expect(f.shown(10)).toEqual(host);
  });

  it("releases the whole cohort while a neighbour is still moving short of its predicted shift", () => {
    const f = fixture();
    f.positions.set(50, at(455));
    f.reachWatermark();
    f.draw(null);
    expect(f.shown(50)[4]).toBeGreaterThan(420);
    let seq = 9;
    for (; seq < 29 && f.retained().length; seq++) {
      const previous = f.shown(50)[4];
      f.positions.set(50, at(f.positions.get(50)![4] - 1));
      expect(f.retained()).toEqual(NEIGHBORS);
      f.draw(seq);
      expect(f.shown(50)[4]).toBeGreaterThan(previous);
    }
    expect(f.retained()).toEqual([]);
    expect(f.shown(50)[4]).toBeLessThan(455);
    expect(f.shown(50)[4]).toBeGreaterThan(420);
    expect(cornerStep(f.shown(50), f.positions.get(50)!)).toBeCloseTo(0, 8);
    expect(f.requestRedraw).not.toHaveBeenCalled();
  });
});
