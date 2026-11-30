import { describe, expect, it } from "vitest";
import { AUDIO_LANE_BLOCK_FRAMES, AUDIO_SAMPLE_RATE } from "./audioWire";
import { LaneJitterBuffer } from "./laneJitterBuffer";

describe("LaneJitterBuffer slot scheduling", () => {
  it("keeps a late but playable block in its slot", () => {
    const jitter = new LaneJitterBuffer();
    jitter.acceptAtUs(0, 1_000_000, 10);
    const next = jitter.acceptAtUs(1, 1_010_667, 10.040);
    expect(next.reanchored).toBe(false);
    expect(next.scheduleAt).toBeCloseTo(10.070667, 6);
    expect(next.dropped).toBe(0);
  });

  it("keeps post-hold burst blocks in consecutive slots", () => {
    const jitter = new LaneJitterBuffer();
    const blockSec = AUDIO_LANE_BLOCK_FRAMES / AUDIO_SAMPLE_RATE;
    let previous = jitter.acceptAtUs(0, 1_000_000, 10).scheduleAt;
    let reanchors = 0;
    for (let index = 1; index <= 5; index++) {
      const next = jitter.acceptAtUs(index, 1_000_000 + index * 10_667, 10.050);
      reanchors += Number(next.reanchored);
      expect(next.scheduleAt).toBeCloseTo(previous + blockSec, 6);
      previous = next.scheduleAt;
    }
    expect(reanchors).toBe(0);
  });

  it("reanchors when a block's slot has passed", () => {
    const jitter = new LaneJitterBuffer();
    jitter.acceptAtUs(0, 1_000_000, 10);
    const next = jitter.acceptAtUs(1, 1_010_667, 10.0710);
    expect(next.reanchored).toBe(true);
    expect(next.scheduleAt).toBeCloseTo(10.131, 6);
  });

  it("still reanchors a block more than 15 ms early", () => {
    const jitter = new LaneJitterBuffer();
    jitter.acceptAtUs(0, 1_000_000, 10);
    const next = jitter.acceptAtUs(1, 1_010_667, 9.99);
    expect(next.reanchored).toBe(true);
    expect(next.scheduleAt).toBeCloseTo(10.05, 6);
  });
});
