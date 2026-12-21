import { createDrawList, createQuadView } from "@godot-scene-web/canvas";
import { afterEach, describe, expect, it } from "vitest";

import { buildDrawList } from "@/mirror/canvas/buildDrawList";
import { createMirrorRenderer } from "@/mirror/mirrorRenderer";
import { mirrorSettings } from "@/mirror/mirrorSettings";
import { applySceneDelta, createMirrorState, parseSceneDelta, type MirrorState } from "@/mirror/sceneTree";

const shader = { resourcePath: "res://shaders/scry_reveal.gdshader", resourceType: "Shader" };
const initialMode = mirrorSettings.shaderMode;
const gridSize = 11;
const emptyGrid = () => Array<number>(gridSize * gridSize * 3).fill(0);

function openCell(x: number, y: number, time = 2): number[] {
  const grid = emptyGrid();
  grid.splice((y * gridSize + x) * 3, 3, 1, 0, time);
  return grid;
}

function upsert(state: MirrorState, grid: readonly number[] | null, { full = false, time = 3, margin = 0.25 } = {}): void {
  applySceneDelta(state, parseSceneDelta({
    type: "scene-delta",
    full,
    screenType: "run",
    orderedIds: full ? ["mask"] : undefined,
    upserts: [{
      id: "mask",
      parentId: null,
      name: full ? "ScryMask" : "",
      nodeType: "MegaCrit.Sts2.Core.Nodes.Events.Custom.CrystalSphere.NCrystalSphereMask",
      shader,
      fillColor: { r: 1, g: 1, b: 1, a: 1, html: "#ffffffff" },
      localRect: { position: { x: 0, y: 0 }, size: { x: 660, y: 495 } },
      transform: { xAxis: { x: 1, y: 0 }, yAxis: { x: 0, y: 1 }, origin: { x: 90, y: 60 } },
      visible: true,
      shaderParameters: [
        { name: "uvMargin", kind: "number", number: margin },
        { name: "time", kind: "number", number: time },
        ...(grid === null ? [] : [{ name: "gridFadeParams", kind: "vector3Array", numberArray: grid }])
      ]
    }]
  })!);
}

afterEach(() => { mirrorSettings.shaderMode = initialMode; });

describe("Crystal Sphere cover", () => {
  it("paints synchronously before shader attachment and keeps the cover through deltas and effects-off", ({ onTestFinished }) => {
    const stage = document.createElement("div");
    const defs = document.createElementNS("http://www.w3.org/2000/svg", "defs");
    const renderer = createMirrorRenderer(stage, defs);
    onTestFinished(() => renderer.dispose());
    const state = createMirrorState();
    const mask = () => stage.querySelector('[data-node-id="mask"]')!;
    const path = () => mask().querySelector("[data-mirror-crystal-sphere-cover] path")!;

    mirrorSettings.shaderMode = "dynamic";
    upsert(state, emptyGrid(), { full: true });
    renderer.reconcile(state);
    const covered = path().getAttribute("d");
    expect(covered?.match(/M/g)).toHaveLength(gridSize);
    expect(path().getAttribute("fill")).toBe("#8a8dfa");
    expect(mask().getAttribute("data-godot-shader-webgl")).toBe("1");

    // No shader runtime has attached a canvas. A reveal still updates the cover in this very reconcile.
    upsert(state, openCell(3, 8));
    renderer.reconcile(state);
    const opened = path().getAttribute("d");
    expect(opened).not.toBe(covered);
    expect(opened?.match(/M/g)).toHaveLength(gridSize + 1);

    mirrorSettings.shaderMode = "off";
    renderer.reconcile(state, { forceTextures: true });
    expect(mask().hasAttribute("data-godot-shader-webgl")).toBe(false);
    expect(path().getAttribute("d")).toBe(opened);

    upsert(state, null, { full: true });
    renderer.reconcile(state);
    expect(path().getAttribute("d")).toBe(covered);
  });

  it("keeps static uniforms stable between reveals and settles each new opening", ({ onTestFinished }) => {
    mirrorSettings.shaderMode = "static";
    const stage = document.createElement("div");
    const renderer = createMirrorRenderer(stage, document.createElementNS("http://www.w3.org/2000/svg", "defs"));
    onTestFinished(() => renderer.dispose());
    const state = createMirrorState();
    function uniforms(time: number, since: number) {
      upsert(state, openCell(3, 8, since), { full: true, time });
      renderer.reconcile(state);
      return JSON.parse(stage.querySelector('[data-node-id="mask"]')!.getAttribute("data-godot-shader-params")!);
    }
    const first = uniforms(2, 2);
    expect(first.time).toBeGreaterThan(2);
    expect(uniforms(9, 2)).toEqual(first);
    expect(uniforms(10, 10).time).toBeGreaterThan(10);
  });

  it("emits opaque stage quads around the same inset cell, including after a scene re-entry", () => {
    mirrorSettings.shaderMode = "off";
    const state = createMirrorState();
    const list = createDrawList<string>();
    const quads = () => {
      const built = buildDrawList(state, list, { alphaOverrides: new Map([["mask", { mod: 0.4, self: 1 }]]) });
      expect(built.overlayRecords).toHaveLength(0);
      return Array.from({ length: list.count }, (_, i) => list.readQuad(i, createQuadView()));
    };
    // At this margin, the 660x495 mask's grid starts at (210,150) and cells are 40x30.
    const contains = (items: ReturnType<typeof quads>, x: number, y: number) => items.some(q =>
      x > q.m[4] && x < q.m[4] + q.w && y > q.m[5] && y < q.m[5] + q.h && q.a === 1
    );
    upsert(state, emptyGrid(), { full: true });
    expect(contains(quads(), 350, 405)).toBe(true);
    upsert(state, openCell(3, 8));
    const opened = quads();
    expect(opened[0].r).toBeCloseTo(138 / 255);
    expect(opened[0].g).toBeCloseTo(141 / 255);
    expect(opened[0].b).toBeCloseTo(250 / 255);
    expect(opened[0].a).toBe(1);
    expect(contains(opened, 350, 405)).toBe(false);
    expect(contains(opened, 390, 405)).toBe(true);
    expect(contains(opened, 350, 375)).toBe(true);
    expect(contains(opened, 230, 165)).toBe(false); // clipped corner

    upsert(state, null, { full: true });
    expect(contains(quads(), 350, 405)).toBe(true);
  });

  it.each([
    ["short grid", openCell(3, 8).slice(0, -1), 3, 0.25],
    ["future reveal timestamp", openCell(3, 8), 1, 0.25],
    ["non-finite grid", [...openCell(3, 8).slice(0, -1), NaN], 3, 0.25],
    ["invalid margin", openCell(3, 8), 3, NaN]
  ] as const)("covers every hidden cell when the mask has a %s", (_reason, grid, time, margin) => {
    const state = createMirrorState();
    upsert(state, grid, { full: true, time, margin });
    const list = createDrawList<string>();
    buildDrawList(state, list);
    if (!Number.isFinite(margin)) {
      expect(list.count).toBe(1);
      expect(list.readQuad(0, createQuadView())).toMatchObject({ w: 660, h: 495, a: 1 });
    }
    const center = [350, 405];
    expect(Array.from({ length: list.count }, (_, i) => list.readQuad(i, createQuadView())).some(q =>
      center[0] > q.m[4] && center[0] < q.m[4] + q.w && center[1] > q.m[5] && center[1] < q.m[5] + q.h && q.a === 1
    )).toBe(true);
  });
});
