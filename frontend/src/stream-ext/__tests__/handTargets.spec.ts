import { expect, it, vi } from "vitest";

import { createHandTargets } from "@/stream-ext/handTargets";

it("replaces the full set and notifies subscribers only on a change", () => {
  const targets = createHandTargets();
  const listener = vi.fn();
  const unsubscribe = targets.onChange(listener);
  const holders = [{ instanceId: "21", single: true }, { instanceId: "22", single: false }];
  expect(targets.isSingleTarget("21")).toBeUndefined();
  targets.replace(holders);
  expect(targets.isSingleTarget("21")).toBe(true);
  expect(targets.isSingleTarget("22")).toBe(false);
  targets.replace([...holders].reverse());
  expect(listener).toHaveBeenCalledTimes(1);
  targets.replace([{ instanceId: "21", single: false }]);
  expect(targets.isSingleTarget("21")).toBe(false);
  expect(targets.isSingleTarget("22")).toBeUndefined();
  expect(listener).toHaveBeenCalledTimes(2);
  unsubscribe();
  targets.replace([]);
  expect(targets.isSingleTarget("21")).toBeUndefined();
  expect(listener).toHaveBeenCalledTimes(2);
});
