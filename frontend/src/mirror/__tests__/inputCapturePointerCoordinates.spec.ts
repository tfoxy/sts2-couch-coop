import { describe, expect, it, vi } from "vitest";

import { createPointerCoordinates } from "@/mirror/inputCapture/pointerCoordinates";

function createCoordinates() {
  let dx = 300;
  const spreadPainterAt = vi.fn(() => ({ dx, prop: false, widthPx: 200 }));
  const getBoundingClientRect = vi.fn(() => new DOMRect(0, 0, 960, 540));
  const coordinates = createPointerCoordinates({
    stage: { getBoundingClientRect },
    designWidth: () => 2520,
    probes: { spreadPainterAt }
  });

  return {
    coordinates,
    getBoundingClientRect,
    spreadPainterAt,
    setPainterShift(value: number) {
      dx = value;
    }
  };
}

describe("input capture pointer coordinates", () => {
  it("replays the press mapping during the gesture and resolves fresh on release", () => {
    const { coordinates, spreadPainterAt, setPainterShift } = createCoordinates();

    expect(coordinates.hasFrozenCoord()).toBe(false);
    expect(coordinates.freezeAt(480, 270)).toMatchObject({ coordX: 960, coordY: 540, designX: 1260 });
    expect(coordinates.hasFrozenCoord()).toBe(true);

    setPainterShift(400);
    expect(coordinates.frozenCoord(480, 270)).toEqual({ coordX: 960, coordY: 540 });
    expect(spreadPainterAt).toHaveBeenCalledTimes(1);

    expect(coordinates.designCoord(480, 270)).toEqual({ coordX: 860, coordY: 540 });
    expect(spreadPainterAt).toHaveBeenCalledTimes(2);
    coordinates.clearFreeze();
    expect(coordinates.hasFrozenCoord()).toBe(false);
  });

  it("invalidates both the stage rect and the hover memo", () => {
    vi.useFakeTimers();
    try {
      const { coordinates, getBoundingClientRect, spreadPainterAt, setPainterShift } = createCoordinates();

      expect(coordinates.hoverCoord(480, 270)).toEqual({ coordX: 960, coordY: 540 });
      setPainterShift(400);
      expect(coordinates.hoverCoord(480, 270)).toEqual({ coordX: 960, coordY: 540 });
      expect(getBoundingClientRect).toHaveBeenCalledTimes(1);
      expect(spreadPainterAt).toHaveBeenCalledTimes(1);

      coordinates.invalidateRect();
      expect(coordinates.hoverCoord(480, 270)).toEqual({ coordX: 860, coordY: 540 });
      expect(getBoundingClientRect).toHaveBeenCalledTimes(2);
      expect(spreadPainterAt).toHaveBeenCalledTimes(2);
    } finally {
      vi.useRealTimers();
    }
  });
});
