// Small numeric and clock helpers shared across the mirror.
//
// IMPORTS NOTHING, on purpose: worker-side code and modules that must stay free of DOM, Vue or mirror imports
// can take these without pulling anything else into their graph. Keep it that way.

/** Clamp to [0, 1]. NaN passes through unchanged (both comparisons are false). */
export function clamp01(value: number): number {
  return value < 0 ? 0 : value > 1 ? 1 : value;
}

/**
 * `performance.now()` where it exists, `Date.now()` otherwise, so a `performance`-less environment (a bare spec)
 * degrades instead of throwing. Reads the global on every call, so a spec's `vi.stubGlobal("performance", …)`
 * still takes effect.
 */
export function nowMs(): number {
  return typeof performance !== "undefined" && typeof performance.now === "function" ? performance.now() : Date.now();
}
