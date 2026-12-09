import { describe, expect, it } from "vitest";

import {
  FX_PIXEL_RATIO_ATTR,
  FX_PIXEL_RATIO_MAX,
  FX_PIXEL_RATIO_STEP,
  fxPixelRatioAttrValue
} from "@/mirror/canvas/fxPixelRatio";

// The number the mirror hands gsw so an fx surface's backing store can be sized for the device pixels it
// really covers (`data-godot-shader-pixel-ratio`). Pure arithmetic.
//
// Magnification rounds up to 1/8.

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
