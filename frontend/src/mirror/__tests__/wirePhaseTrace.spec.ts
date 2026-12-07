import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";

import { wirePhase, wirePhaseFlushTail } from "@/mirror/wirePhaseTrace";

type TraceGlobal = typeof globalThis & { __benchWarmAckTrace?: (event: unknown) => void };

function wireEntries(): PerformanceEntry[] {
  return performance.getEntries().filter((entry) => entry.name.startsWith("mirror-wire:"));
}

function flushMicrotasks(): Promise<void> {
  return new Promise((resolve) => setTimeout(resolve, 0));
}

describe("wirePhaseTrace", () => {
  let measured: string[];

  beforeEach(() => {
    performance.clearMarks();
    performance.clearMeasures();
    (globalThis as TraceGlobal).__benchWarmAckTrace = () => {};
    measured = [];
    const measure = performance.measure.bind(performance);
    vi.spyOn(performance, "measure").mockImplementation(((name: string, start?: string, end?: string) => {
      measured.push(name);
      return measure(name, start, end);
    }) as typeof performance.measure);
  });

  afterEach(() => {
    vi.restoreAllMocks();
    delete (globalThis as TraceGlobal).__benchWarmAckTrace;
  });

  it("leaves the timeline untouched and creates no entries when no bench is observing", () => {
    delete (globalThis as TraceGlobal).__benchWarmAckTrace;
    expect(wirePhase("json-parse", () => 7)).toBe(7);
    expect(measured).toEqual([]);
    expect(wireEntries()).toEqual([]);
  });

  it("measures a phase and then clears its marks and measure", () => {
    expect(wirePhase("json-parse", () => 42)).toBe(42);
    expect(measured).toEqual(["mirror-wire:json-parse"]);
    expect(wireEntries()).toEqual([]);
  });

  it("clears the entries of a phase whose body throws, still measuring it", () => {
    expect(() => wirePhase("apply-scene-delta", () => { throw new Error("boom"); })).toThrow("boom");
    expect(measured).toEqual(["mirror-wire:apply-scene-delta"]);
    expect(wireEntries()).toEqual([]);
  });

  it("keeps an outer same-named phase's start mark until the outer phase is measured", () => {
    wirePhase("json-parse", () => wirePhase("json-parse", () => 1));
    expect(measured).toEqual(["mirror-wire:json-parse", "mirror-wire:json-parse"]);
    expect(wireEntries()).toEqual([]);
  });

  it("measures the sync part and the flush tail, then clears every entry", async () => {
    wirePhaseFlushTail("notify", () => {});
    expect(measured).toEqual(["mirror-wire:notify:sync"]);
    await flushMicrotasks();
    expect(measured).toEqual(["mirror-wire:notify:sync", "mirror-wire:notify:flush-tail"]);
    expect(wireEntries()).toEqual([]);
  });

  it("keeps the sync-end mark for every flush tail still pending under the same name", async () => {
    wirePhaseFlushTail("notify", () => {});
    wirePhaseFlushTail("notify", () => {});
    await flushMicrotasks();
    expect(measured).toEqual([
      "mirror-wire:notify:sync",
      "mirror-wire:notify:sync",
      "mirror-wire:notify:flush-tail",
      "mirror-wire:notify:flush-tail"
    ]);
    expect(wireEntries()).toEqual([]);
  });

  it("clears the start mark when the flush-tail body throws, measuring nothing", async () => {
    expect(() => wirePhaseFlushTail("notify", () => { throw new Error("boom"); })).toThrow("boom");
    await flushMicrotasks();
    expect(measured).toEqual([]);
    expect(wireEntries()).toEqual([]);
    wirePhaseFlushTail("notify", () => {});
    await flushMicrotasks();
    expect(wireEntries()).toEqual([]);
  });
});
