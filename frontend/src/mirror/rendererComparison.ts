import { reactive, ref } from "vue";
import { mirrorSettings } from "@/mirror/mirrorSettings";

export type ComparisonBackend = "dom" | "canvas" | "rust";
export interface RendererComparisonConfig {
  backend: ComparisonBackend;
}

export type RendererPhase = "initializing" | "active" | "failed";

export interface RendererRuntimeStatus {
  requested: RendererComparisonConfig;
  actualBackend: ComparisonBackend | null;
  actualConfig: RendererComparisonConfig | null;
  phase: RendererPhase;
  reason: string | null;
}

export function comparisonEnabled(search = typeof window === "undefined" ? "" : window.location.search): boolean {
  return new URLSearchParams(search).get("rendererCompare") === "1";
}

/**
 * Public settings intentionally persist only DOM/Canvas. The developer-only Rust route is
 * honored on a comparison URL load without changing the saved public stage choice.
 */
export function rendererBackendForPageLoad(
  search: string,
  publicStage: "dom" | "canvas"
): ComparisonBackend {
  const params = new URLSearchParams(search);
  const requested = params.get("stage");
  if (comparisonEnabled(search) && requested === "rust") return requested;
  return publicStage;
}

export function readRendererComparisonConfig(search = typeof window === "undefined" ? "" : window.location.search): RendererComparisonConfig {
  const params = new URLSearchParams(search);
  const backend = params.get("stage");
  const config: RendererComparisonConfig = {
    backend: backend === "canvas" || (backend === "rust" && comparisonEnabled(search)) ? backend : "dom"
  };
  return normalizedComparisonConfig(config);
}

/** The current view-mount contract shared by the Canvas and Rust runtimes. */
const initialSearch = typeof window === "undefined" ? "" : window.location.search;
export const rendererComparisonConfig = reactive({
  ...readRendererComparisonConfig(initialSearch),
  backend: rendererBackendForPageLoad(initialSearch, mirrorSettings.stage)
});
/** Remounts only the scene view; the app and its seat-owning sockets remain alive. */
export const rendererComparisonViewRevision = ref(0);

/** Change the public stage without enabling the developer comparison panel or reconnecting the seat. */
export function applyViewerStage(stage: "dom" | "canvas", win = window): void {
  const url = new URL(win.location.href);
  if (url.searchParams.has("stage")) {
    url.searchParams.delete("stage");
    win.history.replaceState(win.history.state ?? null, "", url.toString());
  }
  const next = normalizedComparisonConfig({ ...rendererComparisonConfig, backend: stage });
  Object.assign(rendererComparisonConfig, next);
  setRendererRuntimeStatus({ requested: { ...next }, actualBackend: null, actualConfig: null,
    phase: "initializing", reason: null });
  rendererComparisonViewRevision.value++;
}

/** Recreate only the scene view after a device-local renderer choice changes. */
export function remountViewerRenderer(): void {
  setRendererRuntimeStatus({ requested: { ...rendererComparisonConfig }, actualBackend: null, actualConfig: null,
    phase: "initializing", reason: null });
  rendererComparisonViewRevision.value++;
}

/** A panel choice wins over a session URL override on this and later page loads. */
export function applyViewerTextMethod(win = window): void {
  const url = new URL(win.location.href);
  if (url.searchParams.has("textMethod")) {
    url.searchParams.delete("textMethod");
    win.history.replaceState(win.history.state ?? null, "", url.toString());
  }
  remountViewerRenderer();
}

/** Runtime evidence, separate from what the URL requested. Renderers publish actual admission here. */
export const rendererRuntimeStatus = reactive<RendererRuntimeStatus>({
  requested: rendererComparisonConfig, actualBackend: null, actualConfig: null,
  phase: "initializing", reason: null
});

export function setRendererRuntimeStatus(next: Partial<RendererRuntimeStatus>): void {
  if (next.requested && !sameConfig(rendererRuntimeStatus.requested, next.requested)) rendererRuntimeStatus.requested = next.requested;
  if (next.actualBackend !== undefined && next.actualBackend !== rendererRuntimeStatus.actualBackend) rendererRuntimeStatus.actualBackend = next.actualBackend;
  if (next.phase !== undefined && next.phase !== rendererRuntimeStatus.phase) rendererRuntimeStatus.phase = next.phase;
  if (next.reason !== undefined && next.reason !== rendererRuntimeStatus.reason) rendererRuntimeStatus.reason = next.reason;
  if (next.actualConfig !== undefined && !sameConfig(rendererRuntimeStatus.actualConfig, next.actualConfig)) rendererRuntimeStatus.actualConfig = next.actualConfig;
}

function sameConfig(a: RendererComparisonConfig | null, b: RendererComparisonConfig | null): boolean {
  return a === b || (a !== null && b !== null && a.backend === b.backend);
}

export function normalizedComparisonConfig(config: RendererComparisonConfig): RendererComparisonConfig {
  return { backend: config.backend };
}

/** Only comparison-owned params are rewritten; seat identity and other viewer settings survive. */
export function comparisonUrl(href: string, config: RendererComparisonConfig): string {
  const url = new URL(href);
  const value = normalizedComparisonConfig(config);
  url.searchParams.set("rendererCompare", "1");
  url.searchParams.set("stage", value.backend);
  return url.toString();
}

/** Apply a manual comparison mode within this document. A page navigation
 * closes the host socket and destroys a lobby seat, even when `name` survives. */
export function applyRendererComparisonConfig(config: RendererComparisonConfig,
  env: { location: Pick<Location, "href">; history: Pick<History, "replaceState" | "state"> } = window): void {
  const next = normalizedComparisonConfig(config);
  env.history.replaceState(env.history.state ?? null, "", comparisonUrl(env.location.href, next));
  Object.assign(rendererComparisonConfig, next);
  setRendererRuntimeStatus({ requested: { ...next }, actualBackend: null, actualConfig: null,
    phase: "initializing", reason: null });
  rendererComparisonViewRevision.value++;
}
