import { expect, it } from "vitest";
import type { DrawnSceneSnapshot } from "@/mirror/renderer/canvas/drawnSceneSnapshot";
import { createUndrawnWireSpan } from "./undrawnWirePlan";

function drawnSpan(buildEpoch: number, product?: "command" | "clip" | "hit" | "capture"): DrawnSceneSnapshot {
  return {
    buildEpoch,
    paintOrder: {
      ids: ["before", "root", "child", "after"],
      entries: new Map([
        ["root", { order: 1, spanStart: 1, spanEnd: 3 }],
        ["child", { order: 2, spanStart: 2, spanEnd: 3 }],
        ["after", { order: 3, spanStart: 3, spanEnd: 4 }],
      ]),
    },
    build: {
      ranges: new Map(product === "command" ? [["child", { start: 0, paintEnd: 1 }]] : []),
      clipRanges: new Map(product === "clip" ? [["child", { push: 0, pop: 1 }]] : []),
    },
    hitEntries: product === "hit" ? [{ order: 0 }, { order: 2 }, { order: 3 }] : [{ order: 0 }, { order: 3 }],
    capturedGlobals: new Map([[product === "capture" ? "child" : "after", {}]]),
  } as unknown as DrawnSceneSnapshot;
}

it.each(["command", "clip", "hit", "capture"] as const)("refuses to skip a span containing a descendant %s", (product) => {
  expect(createUndrawnWireSpan()("root", drawnSpan(1, product))).toBe(false);
});

it("keeps the answer across snapshot wrappers and refreshes it for a new build", () => {
  const undrawn = createUndrawnWireSpan();
  const first = drawnSpan(1);
  expect(undrawn("root", first)).toBe(true);
  expect(undrawn("missing", first)).toBe(false);

  const wrapper = { ...first, get hitEntries(): DrawnSceneSnapshot["hitEntries"] {
    throw new Error("A cached span should not read the hit list again");
  } };
  expect(undrawn("root", wrapper)).toBe(true);
  const second = drawnSpan(2, "hit");
  expect(undrawn("root", second)).toBe(false);
  expect(createUndrawnWireSpan()("root", drawnSpan(2))).toBe(true);
});
