import { describe, expect, it } from "vitest";

import {
  FX_PIXEL_RATIO_ATTR,
  FX_PIXEL_RATIO_MAX,
  FX_PIXEL_RATIO_STEP,
  fxAxisScale,
  fxPixelRatioAttrValue
} from "@/mirror/canvas/fxPixelRatio";

// The number the mirror hands gsw so an fx surface's backing store can be sized for the device pixels it
// really covers (`data-godot-shader-pixel-ratio`). Pure arithmetic.
//
// The scale follows the node's axes, and magnification rounds up to 1/8.

const rotation = (deg: number): number[] => {
  const r = (deg * Math.PI) / 180;
  return [Math.cos(r), Math.sin(r), -Math.sin(r), Math.cos(r), 0, 0];
};

describe("fxAxisScale — AXIS, never the bounding box", () => {
  it("is 1 for the identity", () => {
    expect(fxAxisScale([1, 0, 0, 1, 0, 0])).toBe(1);
  });

  it("is the scale factor for a uniform scale, and translation-blind", () => {
    expect(fxAxisScale([2, 0, 0, 2, 0, 0])).toBe(2);
    expect(fxAxisScale([2, 0, 0, 2, 987, -654])).toBe(2);
  });

  it("is the MEAN of the two axes under a non-uniform scale", () => {
    // A surface under scale(1, 1.5) is drawn at neither axis alone — the same rule, and the same arithmetic,
    // the text raster uses for a run under a non-uniform scale.
    expect(fxAxisScale([1, 0, 0, 1.5, 0, 0])).toBe(1.25);
  });

  it("IS EXACTLY 1 UNDER ANY ROTATION — the whole reason this is not a rect ratio", () => {
    // THE BUG THIS PREVENTS. `getBoundingClientRect()` on a rotated square returns its axis-aligned bounding
    // box, which is `|cos|+|sin|` wider than the square — sqrt(1.5) at 15 degrees, sqrt(2) at 45 — with not
    // one extra device pixel underneath it. Measured on the live combat page: three sibling 220x220 particle
    // surfaces, all at scale 1, rotated 15, 45 and 0 degrees, all three correctly backed at 147x147, and a
    // rect-ratio measurement called two of them under-resolved and the identical third fine.
    for (const deg of [0, 15, 30, 45, 90, 137, -45, 180]) {
      expect(fxAxisScale(rotation(deg))).toBeCloseTo(1, 12);
    }
    // …and the AABB factors those same rotations really have, so the gap is on the record.
    expect(Math.cos(Math.PI / 12) + Math.sin(Math.PI / 12)).toBeCloseTo(Math.sqrt(1.5), 6);
    expect(Math.cos(Math.PI / 4) + Math.sin(Math.PI / 4)).toBeCloseTo(Math.SQRT2, 12);
  });

  it("composes rotation WITH scale — a turned, magnified surface still reports its magnification", () => {
    const r = Math.PI / 4;
    const k = 1.5;
    expect(
      fxAxisScale([k * Math.cos(r), k * Math.sin(r), -k * Math.sin(r), k * Math.cos(r), 0, 0])
    ).toBeCloseTo(k, 12);
  });

  it("refuses a degenerate matrix rather than propagating NaN into an attribute", () => {
    expect(fxAxisScale([Number.NaN, 0, 0, 1, 0, 0])).toBe(1);
    expect(fxAxisScale([Number.POSITIVE_INFINITY, 0, 0, 1, 0, 0])).toBe(1);
  });
});

describe("fxPixelRatioAttrValue — magnification only, quantised UP to 1/8", () => {
  it("writes NOTHING at or below 1:1 — an absent attribute is gsw's byte-identical off-switch", () => {
    expect(fxPixelRatioAttrValue(1)).toBeNull();
    expect(fxPixelRatioAttrValue(0.5)).toBeNull();
    expect(fxPixelRatioAttrValue(0)).toBeNull();
    expect(fxPixelRatioAttrValue(-2)).toBeNull();
    // A minified surface is OVER-resolved: it costs memory and fill but loses no picture, and shrinking a live
    // store to reclaim that re-allocates (and, under the frozen-surface swap, retires a stand-in). This round
    // fixes soft, not fat.
    expect(fxPixelRatioAttrValue(0.66667)).toBeNull();
  });

  it("quantises UP to the next 1/8 step — sqrt(2) at rest becomes 1.5", () => {
    // Rounding to NEAREST would give 1.375 for sqrt(2) (1.41421), leaving the surface short of the pixels it
    // covers — which is the bug, not a smaller version of the fix.
    expect(fxPixelRatioAttrValue(Math.SQRT2)).toBe("1.5");
    expect(fxPixelRatioAttrValue(Math.sqrt(1.5))).toBe("1.25"); // 1.2247 -> 1.25
    expect(fxPixelRatioAttrValue(1.2)).toBe("1.25");
    expect(fxPixelRatioAttrValue(1.5)).toBe("1.5"); // already on a step: unchanged
    expect(fxPixelRatioAttrValue(1.001)).toBe("1.125");
  });

  it("declares its step, so a reader never reverses it out of a threshold", () => {
    expect(FX_PIXEL_RATIO_STEP).toBe(1 / 8);
    // The same step the census's slack uses, which is what makes a surface sized at a quantised value
    // incapable of reading as under-resolved.
    expect(fxPixelRatioAttrValue(1 + FX_PIXEL_RATIO_STEP)).toBe("1.125");
  });

  it("caps at gsw's own ceiling instead of asking for an unbounded allocation", () => {
    expect(fxPixelRatioAttrValue(40)).toBe(String(FX_PIXEL_RATIO_MAX));
    expect(FX_PIXEL_RATIO_MAX).toBe(4);
  });

  it("refuses a non-finite scale outright", () => {
    expect(fxPixelRatioAttrValue(Number.NaN)).toBeNull();
    expect(fxPixelRatioAttrValue(Number.POSITIVE_INFINITY)).toBeNull();
  });

  it("names the attribute gsw reads, verbatim", () => {
    expect(FX_PIXEL_RATIO_ATTR).toBe("data-godot-shader-pixel-ratio");
  });
});
