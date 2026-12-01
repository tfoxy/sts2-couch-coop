import { createQuadView, type DrawList } from "@godot-scene-web/canvas";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { applySceneDelta, createMirrorState, parseSceneDelta, type MirrorState } from "@/mirror/sceneTree";
import {
  __clearSpineSkelRequiredForTest, isSpineSkelRequired, markSpineSkelRequired
} from "@/mirror/spineAttributes";
import type { LoadedSpineClip } from "@/mirror/spineClip";
import {
  createStageMirrorRenderer, type StageRendererDiagnostics
} from "@/mirror/renderer/stage/createStageMirrorRenderer";
import { readRendererComparisonConfig, rendererComparisonConfig } from "@/mirror/rendererComparison";

const { loadSpineClipMock } = vi.hoisted(() => ({ loadSpineClipMock: vi.fn() }));
vi.mock("@/mirror/spineClip", async (importOriginal) => ({
  ...await importOriginal<typeof import("@/mirror/spineClip")>(),
  loadSpineClip: (...args: unknown[]) => loadSpineClipMock(...args)
}));
vi.mock("@/render/quality", async (importOriginal) => ({
  ...await importOriginal<typeof import("@/render/quality")>(),
  renderQuality: () => ({ tier: "very-low" }), stagePixelRatio: () => 1
}));
vi.mock("@/mirror/mirrorSettings", async (importOriginal) => ({
  ...await importOriginal<typeof import("@/mirror/mirrorSettings")>(),
  mirrorSettings: { ...(await importOriginal<typeof import("@/mirror/mirrorSettings")>()).mirrorSettings,
    shaderMode: "off", particleMode: "off", staticBgEnabled: true, spineMode: "static" }
}));

const SCENE = "res://scenes/test/runtime_spine.tscn";
const SKEL = "res://animations/test/runtime.spine_skel_data.tres";
const SCENE_URL = "/spines/scenes/test/runtime_spine.tscn?node=Visual&anim=idle&still=1&t=0.00";
const SKEL_URL = `/spines/scenes/test/runtime_spine.tscn?node=Visual&anim=idle&skel=${encodeURIComponent(SKEL)}&still=1&t=0.00`;
const STILL_URL = "blob:runtime-spine-still";
const renderers: ReturnType<typeof createStageMirrorRenderer>[] = [];

function still(): LoadedSpineClip {
  return {
    canvasWidth: 100, canvasHeight: 200, totalDurationMs: 0,
    localX: -50, localY: -75, localWidth: 100, localHeight: 200,
    frames: [{ index: 0, offsetX: 1, offsetY: 2, width: 10, height: 20,
      durationMs: 0, startMs: 0, png: new Uint8Array(), bitmap: null }],
    stillUrl: STILL_URL, degraded: false, retain: vi.fn(), release: vi.fn(), dispose: vi.fn()
  };
}

function update(state: MirrorState, skelResPath: string | null, name = "Visual") {
  applySceneDelta(state, parseSceneDelta({ type: "scene-delta", full: true, screenType: "run",
    orderedIds: ["spine"], upserts: [{ id: "spine", parentId: null, name, nodeType: "SpineSprite", visible: true,
      transform: { xAxis: { x: 1, y: 0 }, yAxis: { x: 0, y: 1 }, origin: { x: 960, y: 540 } },
      spine: { sceneResPath: SCENE, nodePath: "Visual", animations: ["idle"], skelResPath },
      spineCurrentAnim: "idle", spineTrackTime: 0, spinePaused: true }]
  })!);
}

function harness(skel: string | null = SKEL) {
  const state = createMirrorState();
  update(state, skel);
  const stage = document.createElement("div");
  Object.defineProperties(stage, { clientWidth: { value: 1920 }, clientHeight: { value: 1080 } });
  stage.getBoundingClientRect = () => ({ x: 0, y: 0, left: 0, top: 0, right: 1920, bottom: 1080,
    width: 1920, height: 1080, toJSON() {} });
  document.body.append(stage);
  const submitted: Array<{ texture: string | null; width: number; height: number }> = [];
  const stats = { completedFrames: 0, frames: 0, resourcePending: 0, textureFailures: 0, textures: 0,
    contextReady: true, presentationValid: true };
  const present = () => { stats.frames++; stats.completedFrames++; return { presented: true }; };
  const adapter = {
    stats, resize: vi.fn(), dispose: vi.fn(), prefetch: vi.fn(), textureSize: () => null,
    bindPixelTexture: vi.fn(), textureFailureDetails: () => [], render: vi.fn(() => true),
    admitScene: vi.fn((list: DrawList<string>) => {
      submitted.length = 0;
      for (let i = 0; i < list.count; i++) {
        const q = list.readQuad(i, createQuadView());
        submitted.push({ texture: list.textureAt(i), width: q.w, height: q.h });
      }
      return present();
    }),
    patchScene: vi.fn(present), presentScene: vi.fn(present)
  };
  const renderer = createStageMirrorRenderer(stage, document.createElementNS("http://www.w3.org/2000/svg", "defs"),
    null, undefined, { createExecutor: async () => adapter as never });
  renderers.push(renderer);
  renderer.reconcile(state);
  return { renderer, state, submitted, adapter };
}

const diagnostics = () => (window as unknown as {
  __mirrorRendererDiagnostics(): StageRendererDiagnostics
}).__mirrorRendererDiagnostics();

async function settled() {
  await vi.waitFor(() => {
    expect(diagnostics().readiness).toBe("ready");
    expect(diagnostics().resources.pending).toBe(0);
    expect(diagnostics().draw.completedFrames).toBeGreaterThan(0);
  });
}

async function furtherBuilds(h: ReturnType<typeof harness>, skel: string | null) {
  for (let i = 0; i < 3; i++) {
    const count = h.adapter.admitScene.mock.calls.length;
    update(h.state, skel, `Visual${i}`);
    h.renderer.reconcile(h.state);
    await vi.waitFor(() => expect(h.adapter.admitScene.mock.calls.length).toBeGreaterThan(count));
  }
}

beforeEach(() => {
  document.body.replaceChildren();
  window.history.replaceState(null, "", "/?rendererCompare=1&stage=rust&rustFast=0");
  Object.assign(rendererComparisonConfig, readRendererComparisonConfig());
  vi.spyOn(HTMLCanvasElement.prototype, "getContext").mockReturnValue({ font: "", measureText: () => ({ width: 0 }) } as never);
  __clearSpineSkelRequiredForTest();
  loadSpineClipMock.mockReset();
  loadSpineClipMock.mockImplementation((url: string) => url === SKEL_URL
    ? Promise.resolve(still()) : Promise.reject(new Error("missing scene skeleton")));
});

afterEach(() => {
  for (const renderer of renderers.splice(0)) renderer.dispose();
  __clearSpineSkelRequiredForTest();
  vi.restoreAllMocks();
  window.history.replaceState(null, "", "/");
  Object.assign(rendererComparisonConfig, readRendererComparisonConfig());
});

describe("stage runtime-injected Spine skeletons", () => {
  it("retries a scene-only failure with the supplied skeleton and emits its still quad", async () => {
    const h = harness();
    await settled();
    expect(loadSpineClipMock.mock.calls).toEqual([[SCENE_URL, { stillImg: true }], [SKEL_URL, { stillImg: true }]]);
    expect(isSpineSkelRequired(h.state.nodes.get("spine")!)).toBe(true);
    expect(h.submitted).toEqual([{ texture: STILL_URL, width: 10, height: 20 }]);
    expect(diagnostics().resources.failed).toBe(0);
    expect(diagnostics().omissions).toBeUndefined();
  });

  it("waits without repeat requests until the streamed skeleton path arrives", async () => {
    const h = harness(null);
    await settled();
    await furtherBuilds(h, null);
    expect(loadSpineClipMock.mock.calls).toEqual([[SCENE_URL, { stillImg: true }]]);
    expect(diagnostics().resources.failed).toBe(0);
    expect(diagnostics().omissions).toBeUndefined();

    update(h.state, SKEL);
    h.renderer.reconcile(h.state);
    await vi.waitFor(() => expect(h.submitted).toEqual([{ texture: STILL_URL, width: 10, height: 20 }]));
    expect(loadSpineClipMock.mock.calls).toEqual([[SCENE_URL, { stillImg: true }], [SKEL_URL, { stillImg: true }]]);
    expect(isSpineSkelRequired(h.state.nodes.get("spine")!)).toBe(true);
    expect(diagnostics().resources.failed).toBe(0);
  });

  it("uses the skeleton on the first request for a pre-marked address", async () => {
    const state = createMirrorState();
    update(state, SKEL);
    markSpineSkelRequired(state.nodes.get("spine")!);
    const h = harness();
    await settled();
    expect(loadSpineClipMock.mock.calls).toEqual([[SKEL_URL, { stillImg: true }]]);
    expect(h.submitted).toEqual([{ texture: STILL_URL, width: 10, height: 20 }]);
  });

  it("keeps an ordinary Spine at one scene-only request even when a skeleton path is supplied", async () => {
    loadSpineClipMock.mockResolvedValue(still());
    const h = harness();
    await settled();
    await furtherBuilds(h, SKEL);
    expect(loadSpineClipMock.mock.calls).toEqual([[SCENE_URL, { stillImg: true }]]);
    expect(h.submitted).toEqual([{ texture: STILL_URL, width: 10, height: 20 }]);
    expect(isSpineSkelRequired(h.state.nodes.get("spine")!)).toBe(false);
  });

  it("reports a final spine-load failure only after both requests fail, without retrying later builds", async () => {
    let rejectRetry!: (reason: Error) => void;
    loadSpineClipMock.mockImplementation((url: string) => url === SKEL_URL
      ? new Promise((_resolve, reject) => { rejectRetry = reject; })
      : Promise.reject(new Error("missing scene skeleton")));
    const h = harness();
    await vi.waitFor(() => expect(loadSpineClipMock).toHaveBeenCalledTimes(2));
    expect(diagnostics().resources.failed).toBe(0);
    expect(diagnostics().omissions).toBeUndefined();
    rejectRetry(new Error("missing skeleton asset"));
    await settled();
    expect(diagnostics().omissions?.nodes).toEqual({ spine: "spine-load" });
    // Existing diagnostics count both the failed resource and the node omitted because of it.
    expect(diagnostics().resources.failed).toBe(2);
    await furtherBuilds(h, SKEL);
    expect(loadSpineClipMock.mock.calls).toEqual([[SCENE_URL, { stillImg: true }], [SKEL_URL, { stillImg: true }]]);
    expect(h.submitted).toEqual([]);
  });

  it("also retries an unusable scene-only still response", async () => {
    loadSpineClipMock.mockResolvedValueOnce({ ...still(), stillUrl: null });
    const h = harness();
    await settled();
    expect(loadSpineClipMock).toHaveBeenCalledTimes(2);
    expect(h.submitted).toEqual([{ texture: STILL_URL, width: 10, height: 20 }]);
    expect(diagnostics().resources.failed).toBe(0);
  });
});
