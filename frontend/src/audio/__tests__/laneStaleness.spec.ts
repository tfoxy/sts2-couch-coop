import { describe, expect, it } from "vitest";
import { LANE_CLOCK_DRIFT_ALLOWANCE, LANE_STALE_MS, LaneStaleness } from "../laneStaleness";

describe("lane arrival staleness", () => {
  it("measures excess delay from the best arrival without a shared clock origin", () => {
    const staleness = new LaneStaleness();
    expect(LANE_STALE_MS).toBe(150);
    expect(staleness.lateness(1000, 10_000_000n)).toBe(0);
    expect(staleness.lateness(1000, 9_800_000n)).toBe(200);
    expect(staleness.lateness(1100, 10_200_000n)).toBe(0);
    expect(staleness.lateness(1100, 10_000_000n)).toBe(200);
  });

  it.each([-100, -50, 0, 50, 100])("allows %i ppm of clock drift", ppm => {
    const staleness = new LaneStaleness();
    expect(LANE_CLOCK_DRIFT_ALLOWANCE).toBe(1e-4);
    staleness.lateness(1000, 10_000_000n);
    for (const elapsedMs of [100_000, 200_000, 1_000_000]) {
      const dueUs = BigInt(Math.round((10_000 + elapsedMs * (1 - ppm / 1e6)) * 1000));
      expect(staleness.lateness(1000 + elapsedMs, dueUs)).toBe(0);
    }
  });

  it("ages the baseline without absorbing excess arrival delay", () => {
    const staleness = new LaneStaleness();
    staleness.lateness(1000, 10_000_000n);
    expect(staleness.lateness(1_001_000, 1_009_800_000n)).toBeCloseTo(100);
    expect(staleness.lateness(2_001_000, 2_009_600_000n)).toBeCloseTo(200);
  });

  it("starts each connection with its own baseline", () => {
    const first = new LaneStaleness(), second = new LaneStaleness();
    first.lateness(1000, 10_000_000n);
    expect(first.lateness(1000, 9_800_000n)).toBe(200);
    expect(second.lateness(1000, 9_800_000n)).toBe(0);
  });
});
