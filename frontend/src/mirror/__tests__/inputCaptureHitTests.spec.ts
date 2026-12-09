import { describe, expect, it, vi } from "vitest";

import { barFactsFor, focusedTouchTargetAt, pressedRaisedHandCard } from "@/mirror/inputCapture/hitTests";
import type { InteractiveRect } from "@/mirror/renderer/contracts";

const card: InteractiveRect = {
  id: "card",
  transform: [1, 0, 0, 1, 900, 950],
  localRect: { x: 0, y: 0, width: 120, height: 80 },
  spreadDx: 0,
  renderedWidth: 0,
  raiseDy: -120,
  raiseGoverned: true
};

describe("input capture hit tests", () => {
  it("accepts a ready top hit without reading interactive rects or trying ancestry", () => {
    const interactiveRects = vi.fn(() => [card]);
    const isUnderNode = vi.fn(() => true);

    expect(focusedTouchTargetAt(["top", "lower"], 960, 990, () => true, interactiveRects, { isUnderNode }))
      .toBe("top");
    expect(interactiveRects).not.toHaveBeenCalled();
    expect(isUnderNode).not.toHaveBeenCalled();
  });

  it("accepts a lower ready hit only inside its native interactive descendant", () => {
    const ready = (id: string) => id === "lower";
    const probes = { isUnderNode: (id: string, ancestor: string) => id === "card" && ancestor === "lower" };
    const ids = ["top", "lower"];

    expect(focusedTouchTargetAt(ids, 960, 990, ready, () => [card], probes)).toBe("lower");
    expect(focusedTouchTargetAt(ids, 960, 870, ready, () => [card], probes)).toBeNull();
  });

  it("checks raised hand cards at their drawn positions, including governed cards with zero lift", () => {
    expect(pressedRaisedHandCard(960, 870, () => [card])).toBe(true);
    expect(pressedRaisedHandCard(960, 990, () => [card])).toBe(false);
    expect(pressedRaisedHandCard(960, 990, () => [{ ...card, raiseDy: 0 }])).toBe(true);
    expect(pressedRaisedHandCard(960, 870, () => [{ ...card, raiseGoverned: false }])).toBe(false);
  });

  it("reports a painted obstruction and passes raw design X only when provided", () => {
    const hits = { ids: [], blocked: false, blockKind: null };

    expect(barFactsFor({ ...hits, topStamp: "other" }, 0))
      .toEqual({ rawDesignX: 0, barOccluded: true });
    expect(barFactsFor({ ...hits, topStamp: "thumb" }))
      .toEqual({ barOccluded: false });
  });
});
