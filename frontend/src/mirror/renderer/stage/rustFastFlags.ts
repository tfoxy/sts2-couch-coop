import { lowLatencyCanvasSeedOff, renderQuality, type RenderQuality } from "@/render/quality";

// URL controls the Rust stage reads that are not producer switches. The producer's CPU work-savers are always on;
// `rustFastVerify=1` (read where it is used) shadow-checks them against from-scratch recomputes.

/**
 * `rustPresent=<mode>` selects the Rust stage's present path. The device default is a preserved WebGL2 canvas,
 * with desynchronization enabled unless the GPU suggests a display pipeline that can freeze the picture.
 * An explicit recognized query value overrides the device default.
 */
export type RustPresentMode = "surface" | "direct" | "preserved" | "preserved-desync";
const RUST_PRESENT_MODES = new Set<RustPresentMode>(["surface", "direct", "preserved", "preserved-desync"]);

export function resolveRustPresentMode(query: URLSearchParams, seedDesync = true): RustPresentMode {
  const value = query.get("rustPresent");
  if (RUST_PRESENT_MODES.has(value as RustPresentMode)) return value as RustPresentMode;
  return seedDesync ? "preserved-desync" : "preserved";
}

export function rustPresentModeFromLocation(quality: RenderQuality = renderQuality()): RustPresentMode {
  return resolveRustPresentMode(new URLSearchParams(window.location.search), !lowLatencyCanvasSeedOff(quality));
}
