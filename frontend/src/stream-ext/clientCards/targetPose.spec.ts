import { describe, expect, it } from "vitest";
import type { Affine2D } from "@scenewire/render-stream-client";

import { approachTarget, targetingHolderPose } from "@/stream-ext/clientCards/targetPose";

describe("client card targeting pose", () => {
  it.each([[1920, 960], [2402, 1201]])("centres a %i-wide stream at x %i", (width, x) => {
    expect(targetingHolderPose([width, 1080])).toEqual([0.75, 0, 0, 0.75, x, 921.75]);
  });

  it("approaches the target position and scale together", () => {
    const start: Affine2D = [1, 0, 0, 1, 1800, 880];
    const target = targetingHolderPose([2402, 1080]);
    expect(approachTarget(start, target, 0)).toEqual(start);

    const after134 = approachTarget(start, target, 134);
    expect((1800 - after134[4]) / 599).toBeCloseTo(0.63, 2);
    expect((after134[5] - 880) / 41.75).toBeCloseTo(0.63, 2);
    expect(after134[0]).toBeCloseTo(1 - 0.25 * 0.632, 3);

    expect((1800 - approachTarget(start, target, 300)[4]) / 599).toBeLessThan(0.9);
    expect((1800 - approachTarget(start, target, 320)[4]) / 599).toBeGreaterThan(0.9);
    expect(approachTarget(start, target, 3000)[0]).toBeCloseTo(0.75, 8);
  });
});
