import { describe, expect, it, vi } from "vitest";

import { composePacingObservers } from "@/mirror/composePacingObservers";

describe("composePacingObservers", () => {
  it("omits the observer when none is enabled", () => {
    expect(composePacingObservers()).toBeUndefined();
    expect(composePacingObservers(undefined, undefined)).toBeUndefined();
  });

  it("delivers every pacing event to both observers", () => {
    const observer = () => ({ onTransaction: vi.fn(), onPresent: vi.fn(), onSlot: vi.fn() });
    const first = observer();
    const second = observer();
    const composed = composePacingObservers(first, undefined, second)!;
    const transaction = { seq: 8, frame: 42, arrivalMs: 12 };
    const present = { seqs: [8], newestSeq: 8, tMs: 20 };
    const slot = { k: 2, t: 20, missed: false, stale: false };
    composed.onTransaction!(transaction);
    composed.onPresent!(present);
    composed.onSlot!(slot);
    for (const listener of [first, second]) {
      expect(listener.onTransaction).toHaveBeenCalledExactlyOnceWith(transaction);
      expect(listener.onPresent).toHaveBeenCalledExactlyOnceWith(present);
      expect(listener.onSlot).toHaveBeenCalledExactlyOnceWith(slot);
    }
  });

  it("keeps reporting when an observer throws", () => {
    const onPresent = vi.fn();
    const composed = composePacingObservers({ onPresent: () => { throw new Error("observer failed"); } }, { onPresent })!;
    const present = { seqs: [8], newestSeq: 8, tMs: 20 };
    expect(() => composed.onPresent!(present)).not.toThrow();
    expect(onPresent).toHaveBeenCalledExactlyOnceWith(present);
  });
});
