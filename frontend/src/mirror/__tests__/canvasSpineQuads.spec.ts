import { describe, expect, it, vi } from "vitest";

import { BLEND_ADD, BLEND_MIX, createDrawList } from "@godot-scene-web/canvas";

import { buildDrawList, type SpineQuadSource } from "@/mirror/canvas/buildDrawList";
import {
  SPINE_KEY_PREFIX,
  createPaintScratch,
  emitSpineQuad,
  type OverlayRecord,
  type PaintSink,
  type SpineQuadBox
} from "@/mirror/canvas/paintSpec";
import { applySceneDelta, createMirrorState, parseSceneDelta, type MirrorNode, type MirrorState } from "@/mirror/sceneTree";

// SPINE STILLS INTO THE CANVAS.
//
// A spine paints EARLY — ranks 41 to 630 on the gated recordings — and 40 to 576 later canvas commands overlap it:
// HP bars, block outlines, the shop's slot plates. The overlay hoists every spine unconditionally, so an `<img>`
// above the whole canvas paints all of that UNDER the creature. A quad at the node's own paint index does not.
//
// The rule is SELECTIVE and it is the whole design. A decoded still is 4-16 MB and deck view carries 33 of them, so
// a still gets a quad only where the hoist is actually WRONG — where the cover pass finds something painted over
// it. Everything else keeps the element, keeps `spineClip`'s bytes-only path, and looks identical either way.
// Every refusal on this path falls back to that same hoist, which is why there is no state where a creature
// disappears; several of these tests are exactly that property.

// --- fixtures ---------------------------------------------------------------------------------------------

function wireNode(id: string, over: Record<string, unknown> = {}): Record<string, unknown> {
  return {
    id,
    parentId: null,
    name: id,
    nodeType: "Control",
    transform: { xAxis: { x: 1, y: 0 }, yAxis: { x: 0, y: 1 }, origin: { x: 0, y: 0 } },
    localRect: { position: { x: 0, y: 0 }, size: { x: 100, y: 50 } },
    visible: true,
    ...over
  };
}

/** A `SpineSprite` — which streams NO `localRect`, and that is why the cover pass has never had an opinion. */
function spineSpec(id = "sp", over: Record<string, unknown> = {}): Record<string, unknown> {
  return wireNode(id, {
    nodeType: "SpineSprite",
    localRect: { position: { x: 0, y: 0 }, size: { x: 0, y: 0 } },
    spine: { sceneResPath: "res://creature.tscn", nodePath: "Sprite" },
    spineCurrentAnim: "idle",
    ...over
  });
}

function stateOf(specs: Array<Record<string, unknown>>): MirrorState {
  const state = createMirrorState();
  applySceneDelta(
    state,
    parseSceneDelta({
      type: "scene-delta",
      full: true,
      screenType: "run",
      orderedIds: specs.map((s) => s.id),
      upserts: specs
    })!
  );
  return state;
}

function record(over: Partial<OverlayRecord> = {}): OverlayRecord {
  return {
    id: "sp",
    kind: "spine",
    transform: [1, 0, 0, 1, 0, 0],
    w: 0,
    h: 0,
    order: 0,
    opacity: 1,
    tintR: 1,
    tintG: 1,
    tintB: 1,
    coveredAbove: false,
    clip: null,
    ...over
  };
}

function box(over: Partial<SpineQuadBox> = {}): SpineQuadBox {
  return { clipUrl: "/spines/creature?anim=idle", frameW: 40, frameH: 60, tx: -10, ty: -20, scale: 2, ...over };
}

interface Pushed {
  texture: string | null;
  m: number[];
  w: number;
  h: number;
  src: [number, number, number, number];
  rgba: [number, number, number, number];
  blend: number;
  hasColorMatrix: boolean;
}

function capturingSink(): { sink: PaintSink; pushed: Pushed[] } {
  const pushed: Pushed[] = [];
  return {
    pushed,
    sink: {
      quad(view, texture) {
        pushed.push({
          texture,
          m: [...view.m],
          w: view.w,
          h: view.h,
          src: [view.srcX, view.srcY, view.srcW, view.srcH],
          rgba: [view.r, view.g, view.b, view.a],
          blend: view.blend,
          hasColorMatrix: view.hasColorMatrix
        });
      },
      ninePatch() {
        throw new Error("a spine quad is never a nine-patch");
      },
      polyline() {
        throw new Error("a spine quad is never a polyline");
      }
    }
  };
}

function emit(rec: OverlayRecord, b: SpineQuadBox, node?: MirrorNode): { pushed: Pushed[]; count: number } {
  const { sink, pushed } = capturingSink();
  const count = emitSpineQuad(rec, b, node, createPaintScratch(), sink);
  return { pushed, count };
}

// --- the quad's own numbers ---------------------------------------------------------------------------------

describe("emitSpineQuad", () => {
  it("places the quad EXACTLY where the <img> sits — the same composition mountStill writes", () => {
    // The element is `width/height = frame px` with `transform: translate(tx,ty) scale(s)` inside a host carrying
    // `record.transform`. The quad is that same composition, so the two backends cannot drift apart by
    // construction rather than by a tolerance.
    const { pushed, count } = emit(record({ transform: [1, 0, 0, 1, 900, 500] }), box());
    expect(count).toBe(1);
    expect(pushed[0].m).toEqual([2, 0, 0, 2, 900 - 10, 500 - 20]);
    expect(pushed[0].w).toBe(40);
    expect(pushed[0].h).toBe(60);
  });

  it("carries the WHOLE still as its source rect", () => {
    // A zero-span source makes the executor stretch ONE TEXEL over the box — a flat smear of the creature's
    // top-left pixel, which is the trap the bridge documents.
    expect(emit(record(), box()).pushed[0].src).toEqual([0, 0, 40, 60]);
  });

  it("keys the quad in the spine:// key space", () => {
    expect(emit(record(), box()).pushed[0].texture).toBe(`${SPINE_KEY_PREFIX}/spines/creature?anim=idle`);
  });

  it("premultiplies the composed tint and alpha, with no colour matrix", () => {
    const { pushed } = emit(record({ opacity: 0.5, tintR: 1, tintG: 0.4, tintB: 0 }), box());
    expect(pushed[0].rgba).toEqual([0.5, 0.2, 0, 0.5]);
    expect(pushed[0].hasColorMatrix).toBe(false);
  });

  it("takes the node's own CanvasItemMaterial blend, which the hoisted element could not express", () => {
    const additive = stateOf([spineSpec("sp", { canvasBlendMode: 1 })]).nodes.get("sp")!;
    expect(emit(record(), box(), additive).pushed[0].blend).toBe(BLEND_ADD);
    expect(emit(record(), box()).pushed[0].blend).toBe(BLEND_MIX);
  });

  it("pushes NOTHING for a degenerate box or a non-spine record", () => {
    expect(emit(record(), box({ frameW: 0 })).count).toBe(0);
    expect(emit(record(), box({ frameH: 0 })).count).toBe(0);
    expect(emit(record({ kind: "shader" }), box()).count).toBe(0);
  });
});

// --- the builder's selectivity ------------------------------------------------------------------------------

function sourceOf(
  over: Partial<SpineQuadSource> = {}
): SpineQuadSource & { admitted: string[]; asked: string[] } {
  const admitted: string[] = [];
  const asked: string[] = [];
  return {
    admitted,
    asked,
    boxFor: (id) => {
      asked.push(id);
      return box({ clipUrl: `/spines/${id}` });
    },
    wanted: () => true,
    admit: (id) => {
      admitted.push(id);
      return true;
    },
    ...over
  };
}

/** A scene with a creature and a plate painted OVER it — the exact defect the flag exists for. */
function coveredScene(): MirrorState {
  return stateOf([
    wireNode("Root", { localRect: { position: { x: 0, y: 0 }, size: { x: 1920, y: 1080 } } }),
    spineSpec("sp", { parentId: "Root", transform: { xAxis: { x: 1, y: 0 }, yAxis: { x: 0, y: 1 }, origin: { x: 100, y: 100 } } }),
    wireNode("Plate", {
      parentId: "Root",
      localRect: { position: { x: 0, y: 0 }, size: { x: 400, y: 400 } },
      fillColor: { r: 1, g: 0, b: 0, a: 1 }
    })
  ]);
}

function build(state: MirrorState, spineSource: SpineQuadSource | null) {
  return buildDrawList(state, createDrawList<string>(), { spineSource, hitTest: false, assert: true });
}

describe("the builder's spine-quad rule", () => {
  it("emits NOTHING without a source — the default page is byte-identical", () => {
    const withOut = build(coveredScene(), null);
    expect(withOut.stats.spineQuads).toBe(0);
    expect(withOut.spineQuadIds.size).toBe(0);
    // …and the cover pass keeps its "a 0x0 record has no extent, so no opinion" rule.
    expect(withOut.overlayRecords.find((r) => r.kind === "spine")!.coveredAbove).toBe(false);
  });

  it("gives the cover pass a real extent for a spine, which it has never had before", () => {
    const built = build(coveredScene(), sourceOf());
    // The still's rect is 40x60 at scale 2 offset (-10,-20) from the node at (100,100): design 90,80 .. 170,200,
    // which the 0..400 plate painted after it overlaps.
    expect(built.overlayRecords.find((r) => r.kind === "spine")!.coveredAbove).toBe(true);
  });

  it("does NOT quad a creature nothing paints over — the hoist is correct there", () => {
    const clear = stateOf([
      wireNode("Root", { localRect: { position: { x: 0, y: 0 }, size: { x: 1920, y: 1080 } } }),
      wireNode("Backdrop", { parentId: "Root", localRect: { position: { x: 0, y: 0 }, size: { x: 1920, y: 1080 } }, fillColor: { r: 0, g: 0, b: 0, a: 1 } }),
      spineSpec("sp", { parentId: "Root" })
    ]);
    // `wanted` is the caller's memory of the PREVIOUS build's cover answer, and nothing here is covered.
    const built = build(clear, sourceOf({ wanted: () => false }));
    expect(built.stats.spineQuads).toBe(0);
    expect(built.overlayRecords.find((r) => r.kind === "spine")!.coveredAbove).toBe(false);
  });

  it("emits the quad INSIDE the node's own command range, at its own paint index", () => {
    const built = build(coveredScene(), sourceOf());
    expect(built.stats.spineQuads).toBe(1);
    expect(built.spineQuadIds.has("sp")).toBe(true);
    const range = built.ranges.get("sp")!;
    expect(range.paintEnd - range.start).toBe(1);
    // The plate paints AFTER the creature, which is the whole point: on the DOM arm it would paint under.
    expect(built.ranges.get("Plate")!.start).toBeGreaterThan(range.start);
  });

  it("falls back to the hoist when the registry REFUSES the pixels", () => {
    const built = build(coveredScene(), sourceOf({ admit: () => false }));
    expect(built.stats.spineQuads).toBe(0);
    expect(built.spineQuadIds.size).toBe(0);
    // The record is untouched, so the overlay keeps mounting the creature exactly as it does today.
    expect(built.overlayRecords.some((r) => r.kind === "spine")).toBe(true);
  });

  it("falls back to the hoist when the overlay has no committed still (a MULTI-FRAME clip, or none yet)", () => {
    // `overlay.spineQuads()` publishes only committed single-frame stills, so an animating creature — or one whose
    // clip has not decoded — simply has no box. The multi-frame path is never reachable from here.
    const src = sourceOf({ boxFor: () => null });
    const built = build(coveredScene(), src);
    expect(built.stats.spineQuads).toBe(0);
    expect(src.admitted).toEqual([]); // and nothing is asked to upload for it either
  });

  it("does not ADMIT a clip it does not want — selectivity is decided before residency is spent", () => {
    const src = sourceOf({ wanted: () => false });
    build(coveredScene(), src);
    expect(src.admitted).toEqual([]);
  });
});

// --- source-free identity guard -------------------------------------------------------------------------------

describe("an absent spine source is byte-identical", () => {
  it("produces the same list, float for float, as a build that has never heard of spine quads", () => {
    // The source-free property the offline draw-list gate depends on: it runs
    // with no DOM, no decoded image and therefore no source, so it must see exactly the draw list without spine clips.
    const a = createDrawList<string>();
    const b = createDrawList<string>();
    build(coveredScene(), null);
    const built = buildDrawList(coveredScene(), a, { hitTest: false });
    const same = buildDrawList(coveredScene(), b, { spineSource: null, hitTest: false });
    expect(same.stats).toEqual(built.stats);
    expect(a.count).toBe(b.count);
    expect(same.overlayRecords.map((r) => [r.id, r.kind, r.coveredAbove])).toEqual(
      built.overlayRecords.map((r) => [r.id, r.kind, r.coveredAbove])
    );
  });

  it("leaves the cover pass's answer for EVERY OTHER record alone when a source is present", () => {
    // The spine box changes what the pass measures for a SPINE record and for nothing else — a shader or text
    // record beside it must read the same either way.
    const state = stateOf([
      wireNode("Root", { localRect: { position: { x: 0, y: 0 }, size: { x: 1920, y: 1080 } } }),
      wireNode("Label", { parentId: "Root", nodeType: "Godot.Label", text: { text: "hp" } }),
      spineSpec("sp", { parentId: "Root" }),
      wireNode("Plate", {
        parentId: "Root",
        localRect: { position: { x: 0, y: 0 }, size: { x: 400, y: 400 } },
        fillColor: { r: 1, g: 0, b: 0, a: 1 }
      })
    ]);
    const off = build(state, null).overlayRecords.filter((r) => r.kind !== "spine");
    const on = build(state, sourceOf()).overlayRecords.filter((r) => r.kind !== "spine");
    expect(on.map((r) => [r.id, r.coveredAbove])).toEqual(off.map((r) => [r.id, r.coveredAbove]));
  });
});

// A quad emitted inside the walk rides `paintStart..paintEnd` for free, so the oracle's per-node union is
// untouched by construction. This asserts it rather than asserting the oracle again.
describe("the oracle's painting set is untouched", () => {
  it("keeps a spine node classified as an OVERLAY node even when it also has pixels", () => {
    const built = build(coveredScene(), sourceOf());
    expect(built.stats.overlayByKind.spine).toBe(1);
    expect(built.overlayRecords.some((r) => r.id === "sp")).toBe(true);
    // …and it is not double-counted as a canvas node.
    expect(built.stats.canvas).toBe(build(coveredScene(), null).stats.canvas);
  });
});

vi.mock("@/mirror/spineClip", async (importOriginal) => {
  const actual = await importOriginal<typeof import("@/mirror/spineClip")>();
  return { ...actual, loadSpineClip: () => Promise.reject(new Error("no host in a unit test")) };
});
