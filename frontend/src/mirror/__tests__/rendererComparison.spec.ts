import { describe, expect, it, vi } from "vitest";
import {
  applyRendererComparisonConfig, comparisonUrl, normalizedComparisonConfig, readRendererComparisonConfig,
  rendererBackendForPageLoad, remountViewerRenderer, applyViewerTextMethod,
  rendererComparisonConfig, rendererComparisonViewRevision, rendererRuntimeStatus, setRendererRuntimeStatus
} from "@/mirror/rendererComparison";

describe("renderer comparison URL", () => {
  it("uses explicit developer backends only on a comparison page load", () => {
    expect(rendererBackendForPageLoad("?rendererCompare=1&stage=rust", "dom")).toBe("rust");
    expect(rendererBackendForPageLoad("?stage=rust", "canvas")).toBe("canvas");
    expect(rendererBackendForPageLoad("?rendererCompare=1&stage=canvas", "dom")).toBe("dom");
  });

  it("initializes comparison mode from an explicit developer URL without changing persisted public settings", async () => {
    const priorUrl = window.location.href;
    const storageKey = "couchcoop.mirrorSettings.v1";
    const priorStorage = localStorage.getItem(storageKey);
    try {
      localStorage.setItem(storageKey, JSON.stringify({ stage: "canvas" }));
      window.history.replaceState(null, "", "/?rendererCompare=1&stage=rust");
      vi.resetModules();
      const settings = await import("@/mirror/mirrorSettings");
      const comparison = await import("@/mirror/rendererComparison");
      expect(settings.mirrorSettings.stage).toBe("canvas");
      expect(settings.mirrorSettings.runtimeStage).toBe("canvas");
      expect(comparison.rendererComparisonConfig.backend).toBe("rust");

      window.history.replaceState(null, "", "/?stage=rust");
      vi.resetModules();
      const ordinarySettings = await import("@/mirror/mirrorSettings");
      const ordinaryComparison = await import("@/mirror/rendererComparison");
      expect(ordinarySettings.mirrorSettings.stage).toBe("canvas");
      expect(ordinaryComparison.rendererComparisonConfig.backend).toBe("canvas");
    } finally {
      window.history.replaceState(null, "", priorUrl);
      if (priorStorage === null) localStorage.removeItem(storageKey);
      else localStorage.setItem(storageKey, priorStorage);
      vi.resetModules();
    }
  });

  it("keeps the Rust/WASM slice behind renderer comparison", () => {
    expect(readRendererComparisonConfig("?rendererCompare=1&stage=rust")).toEqual({ backend: "rust" });
    expect(readRendererComparisonConfig("?stage=rust").backend).toBe("dom");
    const url = new URL(comparisonUrl("http://localhost/?name=Ann", { backend: "rust" }));
    expect(url.searchParams.get("rendererCompare")).toBe("1");
    expect(url.searchParams.get("stage")).toBe("rust");
    expect(url.searchParams.get("name")).toBe("Ann");
  });

  it("ignores retired comparison knobs: the config is the backend alone", () => {
    const search = "?rendererCompare=1&stage=canvas&cmpCpu=off&cmpGpu=off&cmpPixels=layers&cmpStructure=reuse" +
      "&cmpTextCpu=reuse&cmpSource=reuse&cmpAnimation=reference&canvasTextCache=gpu";
    expect(readRendererComparisonConfig(search)).toEqual({ backend: "canvas" });
    const url = new URL(comparisonUrl("http://192.168.1.5:5178/?name=Ann%20Lee&quality=low#game", { backend: "canvas" }));
    expect(url.origin).toBe("http://192.168.1.5:5178");
    expect(url.searchParams.get("name")).toBe("Ann Lee");
    expect(url.searchParams.get("quality")).toBe("low");
    expect(url.hash).toBe("#game");
    expect([...url.searchParams.keys()].some((key) => key.startsWith("cmp"))).toBe(false);
    expect(normalizedComparisonConfig({ backend: "rust" })).toEqual({ backend: "rust" });
  });

  it("does not replace reactive actual config for identical paint reports", () => {
    setRendererRuntimeStatus({ actualConfig: { backend: "canvas" } });
    const first = rendererRuntimeStatus.actualConfig;
    setRendererRuntimeStatus({ actualConfig: { backend: "canvas" } });
    expect(rendererRuntimeStatus.actualConfig).toBe(first);
    setRendererRuntimeStatus({ actualConfig: { backend: "rust" } });
    expect(rendererRuntimeStatus.actualConfig?.backend).toBe("rust");
  });

  it("remounts the scene view for a device text choice without changing backend or URL", () => {
    const before = { ...rendererComparisonConfig }, status = { ...rendererRuntimeStatus };
    const revision = rendererComparisonViewRevision.value;
    const href = window.location.href;
    try {
      Object.assign(rendererComparisonConfig, { backend: "rust" as const });
      setRendererRuntimeStatus({ phase: "active", actualBackend: "rust", reason: null });
      remountViewerRenderer();
      expect(rendererComparisonConfig.backend).toBe("rust");
      expect(rendererComparisonViewRevision.value).toBe(revision + 1);
      expect(rendererRuntimeStatus.phase).toBe("initializing");
      expect(window.location.href).toBe(href);
    } finally {
      Object.assign(rendererComparisonConfig, before);
      rendererComparisonViewRevision.value = revision;
      setRendererRuntimeStatus(status);
    }
  });

  it("clears a text URL override while retaining seat and other parameters", () => {
    const beforeUrl = window.location.href;
    const before = { ...rendererComparisonConfig }, status = { ...rendererRuntimeStatus };
    const revision = rendererComparisonViewRevision.value;
    try {
      window.history.replaceState({ seat: "keep" }, "", "/?name=Ann&textMethod=bitmap&quality=high#game");
      Object.assign(rendererComparisonConfig, { backend: "rust" as const });
      applyViewerTextMethod();
      const url = new URL(window.location.href);
      expect(url.searchParams.has("textMethod")).toBe(false);
      expect(url.searchParams.get("name")).toBe("Ann");
      expect(url.searchParams.get("quality")).toBe("high");
      expect(url.hash).toBe("#game");
      expect(window.history.state).toEqual({ seat: "keep" });
      expect(rendererComparisonConfig.backend).toBe("rust");
      expect(rendererComparisonViewRevision.value).toBe(revision + 1);
    } finally {
      window.history.replaceState(null, "", beforeUrl);
      Object.assign(rendererComparisonConfig, before);
      rendererComparisonViewRevision.value = revision;
      setRendererRuntimeStatus(status);
    }
  });

  it("applies a mode in this document while preserving the exact seat URL", () => {
    const before = { ...rendererComparisonConfig };
    const revision = rendererComparisonViewRevision.value;
    const replaceState = vi.fn();
    const location = { href: "http://192.168.1.5:5178/?name=Ann%20Lee&quality=low#game" };
    const next = { backend: "canvas" as const };
    try {
      applyRendererComparisonConfig(next, { location, history: { state: { keep: true }, replaceState } });
      const url = new URL(replaceState.mock.calls[0][2] as string);
      expect(url.searchParams.get("name")).toBe("Ann Lee");
      expect(url.searchParams.get("quality")).toBe("low");
      expect(url.hash).toBe("#game");
      expect(readRendererComparisonConfig(url.search)).toEqual(next);
      expect(rendererComparisonConfig).toEqual(next);
      expect(rendererComparisonViewRevision.value).toBe(revision + 1);
      expect(rendererRuntimeStatus.phase).toBe("initializing");
      expect(rendererRuntimeStatus.requested).toEqual(next);
      expect(replaceState.mock.calls[0][0]).toEqual({ keep: true });
    } finally {
      Object.assign(rendererComparisonConfig, before);
      rendererComparisonViewRevision.value = revision;
    }
  });

});
