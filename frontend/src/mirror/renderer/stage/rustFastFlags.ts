// URL controls the Rust stage reads that are not producer switches. The producer's CPU work-savers are always on;
// `rustFastVerify=1` (read where it is used) shadow-checks them against from-scratch recomputes.

/**
 * `rustPresent=<mode>`: which present path the GSW Rust engine uses. Absent or unrecognized resolves to
 * "preserved-desync" (a preserved, desynchronized WebGL2 canvas: the only mode with a noise-clearing phone
 * GPU-process saving, −17.6%; made the default by the maintainer after a live look, Oct 3 — Chrome scales a
 * desynchronized canvas with a different filter, so edges are not pixel-identical to the other modes).
 * `direct` (one full-surface pass, no wgpu Surface), `surface` (the wgpu Surface path) and `preserved` stay
 * selectable for comparison. Only the Rust backend reads it.
 */
export type RustPresentMode = "surface" | "direct" | "preserved" | "preserved-desync";
const RUST_PRESENT_MODES = new Set<RustPresentMode>(["surface", "direct", "preserved", "preserved-desync"]);

export function resolveRustPresentMode(query: URLSearchParams): RustPresentMode {
  const value = query.get("rustPresent");
  return RUST_PRESENT_MODES.has(value as RustPresentMode) ? value as RustPresentMode : "preserved-desync";
}

export function rustPresentModeFromLocation(): RustPresentMode {
  return resolveRustPresentMode(new URLSearchParams(window.location.search));
}
