import { expect, it } from "vitest";

import * as builder from "@/mirror/canvas/buildDrawList";
import { composeLocalAnimGlobal, spreadEnvFor, streamedAlphasOf } from "@/mirror/canvas/buildDrawListInputs";

it("preserves the draw-list builder's shared helpers", () => {
  expect(builder.composeLocalAnimGlobal).toBe(composeLocalAnimGlobal);
  expect(builder.spreadEnvFor).toBe(spreadEnvFor);
  expect(builder.streamedAlphasOf).toBe(streamedAlphasOf);
});

it("applies a local post-transform to the absolute override", () => {
  const drawn = composeLocalAnimGlobal(
    [2, 0, 0, 2, 100, 200],
    [1, 0, 0, 1, 10, 20],
    [3, 0, 0, 3, 50, 60],
    [1, 0, 0, 1, 4, 5],
    [1, 0, 0, 1, 7, 8]
  );
  expect(drawn).toEqual([3, 0, 0, 3, 71, 84]);
});
