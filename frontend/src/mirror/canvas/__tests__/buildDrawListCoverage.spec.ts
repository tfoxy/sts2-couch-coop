import { expect, it } from "vitest";

import { markCoveredOverlays } from "@/mirror/canvas/buildDrawListCoverage";
import type { OverlayRecord } from "@/mirror/canvas/paintSpec";

function record(order: number, x: number, y: number): OverlayRecord {
  return {
    id: String(order),
    kind: "text",
    transform: [1, 0, 0, 1, x, y],
    w: 4,
    h: 4,
    order,
    opacity: 1,
    tintR: 1,
    tintG: 1,
    tintB: 1,
    coveredAbove: false,
    clip: null
  };
}

it("checks later paint and ignores unused scratch capacity", () => {
  const orders = new Int32Array([1, 4, 7, 0]);
  const boxes = new Float64Array([0, 0, 8, 8, 20, 20, 30, 30, 40, 40, 50, 50, -100, -100, 100, 100]);
  const records = [
    record(0, 0, 0),    // Paint at order 1 overlaps.
    record(1, 0, 0),    // Paint at the same order does not count.
    record(2, 35, 35),  // The suffix union covers the gap between later boxes.
    record(4, 50, 40),  // A shared edge does not overlap.
    record(7, 43, 43)   // The unused fourth box does not count.
  ];

  markCoveredOverlays(records, null, orders, boxes, 3);

  expect(records.map((entry) => entry.coveredAbove)).toEqual([true, false, true, false, false]);
});
