import type { StageTextRecord as TestStageText } from "@/mirror/renderer/stage/stageTypes";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { mount } from "@vue/test-utils";
import { createQuadView, type DrawList } from "@godot-scene-web/canvas";
import { applySceneDelta, createMirrorState, parseSceneDelta } from "@/mirror/sceneTree";
import { connectMirrorClient } from "@/mirror/mirrorClient";
import MirrorView from "@/mirror/MirrorView.vue";
import { handRaiseUi, __resetHandRaiseUiForTest } from "@/mirror/handRaiseUi";
import * as rendererFactory from "@/mirror/rendererFactory";
import { applyKeyframe, holderId, holderSpec, positionHint, slot, update } from "./handStageHarness";

const control = vi.hoisted(() => ({
  created: [] as Array<Record<string, unknown>>,
}));
const rewardSpy = vi.hoisted(() => vi.fn((_nodes: unknown) => ({ screenId: null, rows: [] })));
const schedulerControl = vi.hoisted(() => ({ arms: vi.fn(), ports: null as any }));
const fontLoader = vi.hoisted(() => ({ load: vi.fn() }));
const rustExecutor = vi.hoisted(() => vi.fn());

vi.mock("@/render/quality", async (importOriginal) => ({
  ...await importOriginal<typeof import("@/render/quality")>(),
  renderQuality: () => ({ tier: "very-low" }), stagePixelRatio: () => 1
}));
vi.mock("@/mirror/mirrorSettings", async (importOriginal) => ({
  ...await importOriginal<typeof import("@/mirror/mirrorSettings")>(),
  mirrorSettings: { ...(await importOriginal<typeof import("@/mirror/mirrorSettings")>()).mirrorSettings,
    shaderMode: "off", particleMode: "off", staticBgEnabled: true, spineMode: "static" }
}));
vi.mock("@/mirror/fonts", () => ({ ensureNodeFonts: vi.fn(), fontFaceInjectionVersion: () => 0, loadMirrorFont: (...args: unknown[]) => fontLoader.load(...args) }));
vi.mock("@/mirror/renderer/stage/createRustDrawListExecutor", () => ({ createRustDrawListExecutor: rustExecutor }));
vi.mock("@/mirror/rewardFocusSnapshot", () => ({ rewardFocusSnapshotFromScene: rewardSpy }));
vi.mock("@/mirror/renderer/canvas/frameScheduler", async (importOriginal) => {
  const actual = await importOriginal<typeof import("@/mirror/renderer/canvas/frameScheduler")>();
  return { ...actual, createCanvasFrameScheduler: (ports: Parameters<typeof actual.createCanvasFrameScheduler>[0]) => {
    schedulerControl.ports = ports as typeof schedulerControl.ports;
    const scheduler = actual.createCanvasFrameScheduler(ports);
    const arm = scheduler.armAnimation.bind(scheduler);
    scheduler.armAnimation = (at: number) => { schedulerControl.arms(at); arm(at); };
    return scheduler;
  } };
});

import { createStageMirrorRenderer, type MirrorDrawExecutorFactory } from "@/mirror/renderer/stage/createStageMirrorRenderer";
import { readRendererComparisonConfig, rendererComparisonConfig, rendererRuntimeStatus } from "@/mirror/rendererComparison";
import type { WarmAckTraceEvent } from "@/mirror/warmAckTrace";
import type { RewardFocusCandidates } from "@/mirror/rewardFocusSnapshot";

function fakeAdapter(asynchronous = false) {
  let accept = true;
  const outcome = <T>(value: T) => asynchronous ? Promise.resolve(value) : value;
  const adapter = {
    stats: { completedFrames: 0, frames: 0, resourcePending: 0, textureFailures: 0, textures: 0,
      contextReady: true, presentationValid: false },
    resize: vi.fn(() => { adapter.stats.presentationValid = false; }), dispose: vi.fn(),
    textureSize: vi.fn((_url: string): { width: number; height: number } | null => null),
    prefetch: vi.fn(), textureFailureDetails: vi.fn(() => []),
    render: vi.fn(() => { adapter.stats.frames++; if (accept && adapter.stats.contextReady) adapter.stats.completedFrames++;
      adapter.stats.presentationValid = accept && adapter.stats.contextReady; return adapter.stats.presentationValid; }),
    admitScene: vi.fn((_list: unknown, _texts: readonly unknown[], _plan: unknown) => {
      adapter.stats.frames++; if (accept && adapter.stats.contextReady) {
        adapter.stats.completedFrames++;
        adapter.stats.presentationValid = true;

      }
      else adapter.stats.presentationValid = false;
      return outcome({ presented: accept && adapter.stats.contextReady, reason: accept && adapter.stats.contextReady ? undefined : "test presentation refused" });
    }),
    patchScene: vi.fn((_patch: unknown) => {
      adapter.stats.frames++; if (accept && adapter.stats.contextReady) adapter.stats.completedFrames++;
      adapter.stats.presentationValid = accept && adapter.stats.contextReady;
      return outcome({ presented: adapter.stats.presentationValid, reason: adapter.stats.presentationValid ? undefined : "test presentation refused" });
    }),
    presentScene: vi.fn(() => {
      adapter.stats.frames++; if (accept && adapter.stats.contextReady) adapter.stats.completedFrames++;
      adapter.stats.presentationValid = accept && adapter.stats.contextReady;
      return outcome({ presented: adapter.stats.presentationValid, reason: adapter.stats.presentationValid ? undefined : "test presentation refused" });
    }),
    setAccept(next: boolean) { accept = next; },
  };
  control.created.push(adapter);
  return adapter;
}

function deferredExecutor() {
  let resolve!: (adapter: ReturnType<typeof fakeAdapter>) => void;
  let reject!: (reason: Error) => void;
  const promise = new Promise<Awaited<ReturnType<MirrorDrawExecutorFactory>>>((accept, decline) => {
    resolve = (adapter) => accept(adapter as never);
    reject = decline;
  });
  return { promise, resolve, reject };
}

function stage() {
  const element = document.createElement("div");
  Object.defineProperties(element, { clientWidth: { value: 1920 }, clientHeight: { value: 1080 } });
  element.getBoundingClientRect = () => ({ x: 0, y: 0, left: 0, top: 0, right: 1920, bottom: 1080, width: 1920, height: 1080, toJSON() {} });
  document.body.append(element);
  return element;
}

function textScene(bob = false) {
  const state = createMirrorState();
  applySceneDelta(state, parseSceneDelta({ type: "scene-delta", full: true,
    screenType: "run", orderedIds: ["root", "label"], upserts: [
      { id: "root", parentId: null, name: "Root", nodeType: "Control", visible: true,
        transform: { xAxis: { x: 1, y: 0 }, yAxis: { x: 0, y: 1 }, origin: { x: 0, y: 0 } },
        localRect: { position: { x: 0, y: 0 }, size: { x: 1920, y: 1080 } } },
      { id: "label", parentId: "root", name: "Label", nodeType: "Label", visible: true,
        transform: { xAxis: { x: 1, y: 0 }, yAxis: { x: 0, y: 1 }, origin: { x: 20, y: 30 } },
        localRect: { position: { x: 0, y: 0 }, size: { x: 200, y: 60 } },
        text: { text: "Synthetic label", fontSize: 20, textColor: { html: "#ffffffff" } } }
    ] })!);
  state.nodes.get("label")!.font = { family: "TestFont", url: "/test-font.ttf", weight: "normal", style: "normal" };
  if (bob) {
    state.nodes.get("root")!.sceneFilePath = "res://scenes/combat/intent.tscn";
    state.nodes.get("root")!.nodeType = "NIntent";
    state.nodes.get("label")!.name = "IntentHolder";
  }
  return state;
}

function animatedColorScene() {
  const state = createMirrorState();
  applySceneDelta(state, parseSceneDelta({ type: "scene-delta", full: true, screenType: "run", orderedIds: ["root"],
    upserts: [{ id: "root", parentId: null, name: "Root", nodeType: "ColorRect", visible: true,
      transform: { xAxis: { x: 1, y: 0 }, yAxis: { x: 0, y: 1 }, origin: { x: 20, y: 30 } },
      localRect: { position: { x: 0, y: 0 }, size: { x: 180, y: 110 } },
      fillColor: { r: 1, g: 1, b: 1, a: 1, html: "#ffffffff" }, pinnedLoopAnim: "mapPointPulse" }],
  })!);
  return state;
}

function treasureRelicNodes() {
  const node = (id: string, parentId: string | null, name: string, nodeType: string, x = 0, y = 0) => ({
    id, parentId, name, nodeType, visible: true,
    transform: { xAxis: { x: 1, y: 0 }, yAxis: { x: 0, y: 1 }, origin: { x, y } },
    localRect: { position: { x: 0, y: 0 }, size: { x: 100, y: 100 } }
  });
  return ["pen_nib", "strike_dummy"].flatMap((relic, i) => [
    node(`holder${i}`, "chest", "TreasureRelicHolder", "NTreasureRoomRelicHolder", 400 + i * 200, 300),
    { ...node(`relic${i}`, `holder${i}`, "Relic", "Control"), sceneFilePath: "res://scenes/relics/relic.tscn" },
    { ...node(`icon${i}`, `relic${i}`, "Icon", "TextureRect"),
      texture: { resourcePath: `res://images/relics/${relic}.png` }, textureStretchMode: 5,
      shader: { resourcePath: "res://shaders/relic.gdshader" },
      shaderParameters: [{ name: "pulse", kind: "number", number: 0 },
        { name: "is_used", kind: "bool", bool: false }, { name: "is_wax", kind: "bool", bool: false }] },
    { ...node(`outline${i}`, `icon${i}`, "Outline", "TextureRect"), visible: false,
      texture: { resourcePath: "res://images/atlases/relic_outline_atlas.png" } },
    { ...node(`uncommon${i}`, `relic${i}`, "UncommonGlow", "GpuParticles2D"), visible: false },
    { ...node(`rare${i}`, `relic${i}`, "RareGlow", "GpuParticles2D"), visible: false },
    node(`vote${i}`, `holder${i}`, "MultiplayerVoteContainer", "Control")
  ]);
}

function cardEffectScene(width = 0.075) {
  const at = (x: number, y: number, sy = 1) => ({
    xAxis: { x: 1, y: 0 }, yAxis: { x: 0, y: sy }, origin: { x, y }
  });
  const rect = (x: number, y: number, width: number, height: number) => ({
    position: { x, y }, size: { x: width, y: height }
  });
  const state = createMirrorState();
  applySceneDelta(state, parseSceneDelta({ type: "scene-delta", full: true, screenType: "run",
    orderedIds: ["back", "ripple", "uncommon", "rare", "front"], upserts: [
      { id: "back", parentId: null, name: "Back", nodeType: "ColorRect", visible: true,
        transform: at(0, 0), localRect: rect(0, 0, 800, 800), fillColor: { html: "#101010ff" } },
      { id: "ripple", parentId: null, name: "Highlight", nodeType: "NCardHighlight", visible: true,
        mouseFilter: 0, transform: at(100, 50), localRect: rect(5, 7, 759, 951),
        fillColor: { html: "#ffffffff" }, modulate: { html: "#4080c0cc" },
        shader: { resourcePath: "res://shaders/card_ripple.gdshader" },
        shaderParameters: [{ name: "width", kind: "number", number: width }] },
      { id: "uncommon", parentId: null, name: "UncommonGlow",
        nodeType: "MegaCrit.Sts2.Core.Nodes.Vfx.Cards.NCardUncommonGlow", visible: true,
        transform: at(400, 300, 1.35), canvasBlendMode: 1, modulate: { html: "#80ffffff" },
        particleSpec: { kind: "GPUParticles2D" } },
      { id: "rare", parentId: null, name: "RareGlow",
        nodeType: "MegaCrit.Sts2.Core.Nodes.Vfx.Cards.NCardRareGlow", visible: true,
        transform: at(700, 500), canvasBlendMode: 1, modulate: { html: "#ffffff80" },
        particleSpec: { kind: "GPUParticles2D" } },
      { id: "front", parentId: null, name: "Front", nodeType: "ColorRect", visible: true,
        transform: at(0, 0), localRect: rect(0, 0, 50, 50), fillColor: { html: "#ffffffff" } }
    ] })!);
  return state;
}

function handScene() {
  const state = createMirrorState();
  applyKeyframe(state, 1);
  return state;
}

function handEndpoint(x: number) {
  const resting = slot(0, 1);
  return [1, 0, 0, 1, x, resting[5]];
}

function measureStub() {
  const measureText = vi.fn((value: string) => ({ width: value.length * 10,
    fontBoundingBoxAscent: 16, fontBoundingBoxDescent: 4, actualBoundingBoxAscent: 16, actualBoundingBoxDescent: 4 }));
  vi.spyOn(HTMLCanvasElement.prototype, "getContext").mockReturnValue({ font: "", measureText } as never);
  return measureText;
}

const diagnostic = () => (window as unknown as {
  __mirrorRendererDiagnostics(): { draw: Record<string, number>; effective: Record<string, number>; frameIdentity: unknown;
    asyncSubmissionRevision: number | null };
}).__mirrorRendererDiagnostics();

async function clockAt(ms: number) {
  return (window as unknown as { __mirrorSetDiagnosticClock(ms: number): Promise<unknown> }).__mirrorSetDiagnosticClock(ms);
}

describe("Stage composition initialization", () => {
  beforeEach(() => { rustExecutor.mockReset(); control.created.length = 0; rewardSpy.mockClear(); schedulerControl.arms.mockClear(); schedulerControl.ports = null; fontLoader.load.mockReset(); fontLoader.load.mockResolvedValue(undefined); document.body.replaceChildren(); window.history.replaceState(null, "", "/?rendererCompare=1&stage=rust"); Object.assign(rendererComparisonConfig, readRendererComparisonConfig()); measureStub(); });
  afterEach(() => { vi.restoreAllMocks(); vi.unstubAllGlobals(); window.history.replaceState(null, "", "/"); Object.assign(rendererComparisonConfig, readRendererComparisonConfig()); });

  it("seeds remounted hidden views before executor initialization and restores on showing", async () => {
    vi.stubGlobal("ResizeObserver", class { observe() {} disconnect() {} });
    const state = textScene();
    for (let mountIndex = 0; mountIndex < 2; mountIndex++) {
      const pending = deferredExecutor();
      vi.spyOn(rendererFactory, "createMirrorRendererFor").mockImplementation((host, defs, canvasHost) =>
        createStageMirrorRenderer(host, defs, canvasHost, undefined, { createExecutor: () => pending.promise }));
      const wrapper = mount(MirrorView, { props: { state, revision: state.revision, contextSuspended: true } });
      const adapter = { ...fakeAdapter(true), setContextSuspended: vi.fn() };
      pending.resolve(adapter);
      try {
        await vi.waitFor(() => expect(adapter.setContextSuspended).toHaveBeenCalledWith(true));
        expect(adapter.admitScene).not.toHaveBeenCalled();
        expect(adapter.presentScene).not.toHaveBeenCalled();
        await wrapper.setProps({ contextSuspended: false });
        await vi.waitFor(() => expect(adapter.admitScene).toHaveBeenCalled());
        expect(adapter.setContextSuspended.mock.calls).toEqual([[true], [false]]);
      } finally { wrapper.unmount(); }
    }
  });

  it("keeps hidden reconciles and an in-flight refusal from failing the stage", async () => {
    const adapter = { ...fakeAdapter(true), setContextSuspended: vi.fn() };
    let finish!: (result: { presented: boolean; reason: string }) => void;
    adapter.admitScene.mockImplementationOnce(() => new Promise(resolve => { finish = resolve; }));
    const statuses: string[] = [];
    const renderer = createStageMirrorRenderer(stage(), document.createElementNS("http://www.w3.org/2000/svg", "defs"), null,
      (phase) => statuses.push(phase), { createExecutor: async () => adapter as never });
    try {
      await vi.waitFor(() => expect(statuses).not.toEqual([]));
      const state = textScene();
      renderer.reconcile(state);
      await vi.waitFor(() => expect(adapter.admitScene).toHaveBeenCalledOnce());
      renderer.setContextSuspended!(true);
      finish({ presented: false, reason: "context suspended" });
      await Promise.resolve(); await Promise.resolve();
      for (let frame = 0; frame < 5; frame++) expect(renderer.reconcile(state)).toBe(false);
      expect(adapter.admitScene).toHaveBeenCalledOnce();
      expect(schedulerControl.ports.state()).toBeNull();
      expect(statuses).not.toContain("failed");
      renderer.setContextSuspended!(false);
      renderer.reconcile(state);
      await vi.waitFor(() => expect(adapter.admitScene).toHaveBeenCalledTimes(2));
      expect(statuses).not.toContain("failed");
    } finally { renderer.dispose(); }
  });

  it("returns pending view credit once after a hidden delta is presented on resume", async () => {
    const adapter = fakeAdapter(true);
    const renderer = createStageMirrorRenderer(stage(), document.createElementNS("http://www.w3.org/2000/svg", "defs"), null,
      undefined, { createExecutor: async () => adapter as never });
    const state = animatedColorScene(); state.revision = 30;
    const acks: number[] = [];
    const retry = vi.fn(() => {
      if (renderer.reconcile(state) === false) return "pending" as const;
      acks.push(state.revision);
      return "presented" as const;
    });
    renderer.setReconcilePull?.({ pending: () => false, now: retry, retryNow: retry });
    try {
      expect(renderer.reconcile(state)).toBe(false);
      await clockAt(1000);
      expect(acks).toEqual([30]);
      renderer.setContextSuspended!(true);
      state.revision = 31;
      state.nodes.get("root")!.modulate = { r: 1, g: 0, b: 0, a: 1, html: "#ff0000ff" };
      state.changedIds.add("root");
      expect(renderer.reconcile(state)).toBe(false);
      const admissions = adapter.admitScene.mock.calls.length;
      expect(acks).toEqual([30]);
      renderer.setContextSuspended!(false);
      await clockAt(1036);
      expect(adapter.admitScene).toHaveBeenCalledTimes(admissions + 1);
      expect(retry).toHaveBeenCalledTimes(2);
      expect(acks).toEqual([30, 31]);
      await clockAt(1072);
      expect(acks).toEqual([30, 31]);
    } finally { renderer.dispose(); }
  });

  it.each([false, true])("rebuilds after asynchronous context restoration and returns credit for later wire deltas (admission reset=%s)", async (resetAdmission) => {
    vi.stubGlobal("ResizeObserver", class { observe() {} disconnect() {} });
    vi.useFakeTimers({ toFake: ["requestAnimationFrame", "cancelAnimationFrame"] });
    const frame = async () => {
      for (let turn = 0; turn < 10; turn++) await Promise.resolve();
      vi.advanceTimersToNextFrame();
      for (let turn = 0; turn < 10; turn++) await Promise.resolve();
    };
    const state = animatedColorScene();
    state.nodes.get("root")!.pinnedLoopAnim = null;
    const adapter = fakeAdapter(true);
    const admissions: number[] = [];
    const presents: number[] = [];
    const acks: Array<{ revision: number; presents: number }> = [];
    let released = false;
    let committed: number | null = null;
    let finishRestore!: () => void;
    const restoration = new Promise<void>(resolve => { finishRestore = resolve; });
    let finishPresent!: () => void;
    let holdPresent = false;
    let canvas!: HTMLCanvasElement;
    const executor = {
      ...adapter,
      get contextReleased() { return released; },
      setContextSuspended(suspended: boolean) {
        if (suspended) {
          released = true;
          committed = null;
          adapter.stats.contextReady = false;
          adapter.stats.presentationValid = false;
          queueMicrotask(() => canvas.dispatchEvent(new Event("webglcontextlost", { cancelable: true })));
        }
      },
      admitScene: vi.fn(async (list: DrawList<string>) => {
        const quad = createQuadView();
        list.readQuad(0, quad);
        const x = quad.m[4];
        admissions.push(x);
        if (released) return { presented: false, reason: "context suspended" };
        if (holdPresent) await new Promise<void>(resolve => { finishPresent = resolve; });
        committed = x;
        presents.push(x);
        adapter.stats.frames++;
        adapter.stats.completedFrames++;
        adapter.stats.presentationValid = true;
        return { presented: true };
      }),
      patchScene: vi.fn(async () => ({ presented: committed !== null })),
      presentScene: vi.fn(async () => ({ presented: committed !== null })),
    };
    const previousBackend = rendererFactory.requestedStageBackend();
    rendererFactory.setComparisonStageBackend("rust");
    rustExecutor.mockImplementation(async (options) => {
      canvas = options.canvas;
      void restoration.then(() => {
        released = false;
        adapter.stats.contextReady = true;
        canvas.dispatchEvent(new Event("webglcontextrestored"));
        options.onInvalidate();
      });
      return executor;
    });
    const wrapper = mount(MirrorView, { props: { state, revision: state.revision,
      onSceneRendered: () => acks.push({ revision: state.revision, presents: adapter.stats.completedFrames }) } });
    const delta = async (x: number, color = "#ffffffff") => {
      applySceneDelta(state, parseSceneDelta({ type: "scene-delta", full: false,
        upserts: [{ id: "root", parentId: null, name: "Root", nodeType: "ColorRect", visible: true,
          transform: { xAxis: { x: 1, y: 0 }, yAxis: { x: 0, y: 1 }, origin: { x, y: 30 } },
          localRect: { position: { x: 0, y: 0 }, size: { x: 180, y: 110 } }, fillColor: { html: color } }] })!);
      await wrapper.setProps({ revision: state.revision });
      await frame();
    };
    try {
      await frame();
      expect(presents).toEqual([20]);
      expect(acks).toEqual([{ revision: state.revision, presents: 1 }]);
      await wrapper.setProps({ contextSuspended: true, ...(resetAdmission ? { sceneReady: false } : {}) });
      await delta(120);
      expect(acks).toHaveLength(1);
      expect(committed).toBeNull();
      await wrapper.setProps({ contextSuspended: false, ...(resetAdmission ? { sceneReady: true } : {}) });
      await frame(); // The resume wake runs before the GL restore completes.
      expect(admissions).toEqual([20]);
      expect(acks).toHaveLength(1);
      holdPresent = true;
      finishRestore();
      await frame();
      expect(admissions).toEqual([20, 120]);
      expect(presents).toEqual([20]);
      expect(acks).toHaveLength(1);
      finishPresent();
      await frame();
      expect(presents).toEqual([20, 120]);
      expect(acks).toEqual([{ revision: 1, presents: 1 }, { revision: 2, presents: 2 }]);
      holdPresent = false;
      // A content change needs a new admission; retained patches cannot stand in for the restore build.
      await delta(220, "#00ff00ff");
      expect(presents).toEqual([20, 120, 220]);
      expect(acks).toEqual([{ revision: 1, presents: 1 }, { revision: 2, presents: 2 }, { revision: 3, presents: 3 }]);
      expect(adapter.stats.completedFrames).toBe(3);
      expect(rendererRuntimeStatus.phase).toBe("active");
    } finally {
      wrapper.unmount();
      rendererFactory.setComparisonStageBackend(previousBackend);
      vi.useRealTimers();
    }
  });

  it.each([false, true])("indexes reward nodes added while hidden before resumed paint clears changes (rewrite=%s)", async (rewrite) => {
    const adapter = fakeAdapter(true);
    const renderer = createStageMirrorRenderer(stage(), document.createElementNS("http://www.w3.org/2000/svg", "defs"), null,
      undefined, { createExecutor: async () => adapter as never });
    const state = textScene();
    state.nodes.get("root")!.nodeType = "NRewardsScreen";
    const candidates = () => (rewardSpy.mock.calls.at(-1) as unknown as [unknown, unknown, unknown, unknown, RewardFocusCandidates])[4];
    try {
      renderer.reconcile(state);
      await clockAt(1000);
      renderer.rewardFocusSnapshot();
      expect(candidates().screens.has("root")).toBe(true);
      expect(candidates().buttons.size).toBe(0);
      renderer.setContextSuspended!(true);
      applySceneDelta(state, parseSceneDelta({ type: "scene-delta", full: rewrite, screenType: "run",
        orderedIds: ["root", "label", "reward"], upserts: [
          ...(rewrite ? [...state.nodes.values()] : []),
          { id: "reward", parentId: "root", name: "Reward", nodeType: "NRewardButton", visible: true,
            transform: { xAxis: { x: 1, y: 0 }, yAxis: { x: 0, y: 1 }, origin: { x: 50, y: 50 } },
            localRect: { position: { x: 0, y: 0 }, size: { x: 200, y: 60 } } }
        ] })!);
      expect(renderer.reconcile(state)).toBe(false);
      renderer.setContextSuspended!(false);
      await clockAt(1036);
      expect(state.changedIds.size).toBe(0);
      expect(state.sceneRewrite).toBe(false);
      renderer.rewardFocusSnapshot();
      expect(candidates().screens.has("root")).toBe(true);
      expect(candidates().buttons.has("reward")).toBe(true);
    } finally { renderer.dispose(); }
  });

  async function createReadyHandRenderer() {
    window.history.replaceState(null, "", "/?rendererCompare=1&stage=rust");
    Object.assign(rendererComparisonConfig, readRendererComparisonConfig());
    vi.stubGlobal("__benchDiagnosticClockMs", 1000);
    measureStub();
    const adapter = fakeAdapter(true);
    const renderer = createStageMirrorRenderer(stage(), document.createElementNS("http://www.w3.org/2000/svg", "defs"), null,
      undefined, { createExecutor: async () => adapter as never });
    const state = handScene();
    renderer.setRaiseHandCards(true);
    expect(renderer.reconcile(state)).toBe(false);
    await vi.waitFor(() => expect(diagnostic().frameIdentity).toMatchObject({ revision: state.revision, clock: 1000 }));
    renderer.reconcile(state);
    return { renderer, state, adapter };
  }

  async function submitPendingHandArm() {
    const ready = await createReadyHandRenderer();
    const end = handEndpoint(100);
    update(ready.state, [holderSpec(0, "container", null, { volatile: true })],
      [positionHint(holderId(0), end, 300)], ready.state.orderedIds.slice());
    let release!: (result: { presented: boolean; reason?: string }) => void;
    const callsBefore = ready.adapter.admitScene.mock.calls.length;
    ready.adapter.admitScene.mockImplementationOnce(() => new Promise((resolve) => { release = resolve; }) as never);
    expect(ready.renderer.reconcile(ready.state)).toBe(false);
    await vi.waitFor(() => expect(ready.adapter.admitScene).toHaveBeenCalledTimes(callsBefore + 1));
    return { ...ready, release, end };
  }

  it("exposes Rust hand, landing, and opt-in spread probes without disposing a replacement's readers", () => {
    window.history.replaceState(null, "", "/?stage=canvas&spreadAudit=1");
    Object.assign(rendererComparisonConfig, readRendererComparisonConfig());
    measureStub();
    const create = () => createStageMirrorRenderer(stage(), document.createElementNS("http://www.w3.org/2000/svg", "defs"), null,
      undefined, { createExecutor: async () => fakeAdapter(true) as never });
    const probes = window as unknown as {
      __mirrorHandPoses?: () => { stage: string; holders: unknown[] };
      __mirrorLandingLog?: () => { rows: unknown[] };
      __mirrorSpreadAudit?: () => { rows: unknown[] };
    };
    const oldRenderer = create();
    const handReader = probes.__mirrorHandPoses;
    const landingReader = probes.__mirrorLandingLog;
    const spreadReader = probes.__mirrorSpreadAudit;
    expect(handReader?.().stage).toBe("canvas");
    expect(landingReader?.().rows).toEqual([]);
    expect(spreadReader?.().rows).toEqual([]);

    const newRenderer = create();
    try {
      expect(probes.__mirrorHandPoses).not.toBe(handReader);
      expect(probes.__mirrorLandingLog).not.toBe(landingReader);
      expect(probes.__mirrorSpreadAudit).not.toBe(spreadReader);
      oldRenderer.dispose();
      expect(probes.__mirrorHandPoses?.().stage).toBe("canvas");
      expect(probes.__mirrorLandingLog?.().rows).toEqual([]);
      expect(probes.__mirrorSpreadAudit?.().rows).toEqual([]);
    } finally {
      newRenderer.dispose();
      oldRenderer.dispose();
    }
    expect(probes.__mirrorHandPoses).toBeUndefined();
    expect(probes.__mirrorLandingLog).toBeUndefined();
    expect(probes.__mirrorSpreadAudit).toBeUndefined();
  });

  it("reports async publication without letting an observer throw into rendering", async () => {
    window.history.replaceState(null, "", "/?rendererCompare=1&stage=rust");
    Object.assign(rendererComparisonConfig, readRendererComparisonConfig());
    measureStub();
    const events: WarmAckTraceEvent[] = [];
    vi.stubGlobal("__benchWarmAckTrace", (event: WarmAckTraceEvent) => {
      events.push(event);
      throw new Error("observer failed");
    });
    const renderer = createStageMirrorRenderer(stage(), document.createElementNS("http://www.w3.org/2000/svg", "defs"), null,
      undefined, { createExecutor: async () => fakeAdapter(true) as never });
    try {
      await vi.waitFor(() => expect(control.created).toHaveLength(1));
      const state = animatedColorScene(); state.revision = 31;
      expect(renderer.reconcile(state)).toBe(false);
      await vi.waitFor(() => expect(diagnostic().frameIdentity).toMatchObject({ revision: 31 }));
      expect(events.some(event => event.kind === "renderer-awaiting-ack" && event.revision === 31)).toBe(true);
      expect(events.some(event => event.kind === "renderer-published" && event.revision === 31)).toBe(true);
      expect(events.some(event => event.kind === "renderer-async-published" && event.revision === 31)).toBe(true);
    } finally { renderer.dispose(); }
  });

  it("keeps the landing log passive while a full presentation is pending, then publishes its frozen candidate with matching hits", async () => {
    const { renderer, state, adapter, release, end } = await submitPendingHandArm();
    try {
      expect(renderer.landingLog()).toMatchObject({ openCount: 0, rows: [] });
      release({ presented: true });
      await vi.waitFor(() => expect(diagnostic().frameIdentity).toMatchObject({ revision: state.revision, clock: 1000 }));
      renderer.reconcile(state);
      expect(renderer.landingLog()).toMatchObject({ openCount: 1, rows: [] });

      // Pass the tween end while the producer still has not spoken. This commits another frame but must leave
      // the open landing alone; the next candidate carries the changed streamed pose that can settle it.
      await clockAt(1400);
      expect(renderer.landingLog()).toMatchObject({ openCount: 1, rows: [] });
      const expectedLift = renderer.handPoses().holders.find((row) => row.id === holderId(0))!.raiseDy;
      expect(Math.abs(expectedLift)).toBeGreaterThan(0);

      update(state, [holderSpec(0, "container", end, { volatile: true })], undefined, state.orderedIds.slice());
      let settle!: (result: { presented: boolean; reason?: string }) => void;
      const callsBefore = adapter.admitScene.mock.calls.length;
      adapter.admitScene.mockImplementationOnce(() => new Promise((resolve) => { settle = resolve; }) as never);
      expect(renderer.reconcile(state)).toBe(false);
      await vi.waitFor(() => expect(adapter.admitScene).toHaveBeenCalledTimes(callsBefore + 1));

      const pendingA = renderer.landingLog();
      const pendingB = renderer.landingLog();
      expect(pendingA).toMatchObject({ openCount: 1, rows: [] });
      expect(pendingB).toEqual(pendingA);
      // Change the live raise mode after this picture was built. The pending picture still owns its lift and hit
      // sidecar; the report itself must not run settlement against either the mutable scene or interaction state.
      renderer.setRaiseHandCards(false);
      expect(renderer.landingLog()).toEqual(pendingA);

      settle({ presented: true });
      await vi.waitFor(() => expect(diagnostic().frameIdentity).toMatchObject({
        revision: state.revision, clock: 1400
      }));
      const report = renderer.landingLog();
      expect(report.openCount).toBe(0);
      expect(report.rows).toHaveLength(1);
      const row = report.rows[0]!;
      expect(row.closedBy).toBe("settle");
      expect(row.settleAt).toBe(1400);
      expect(row.raiseDyAtSettle).toBe(expectedLift);
      expect(row.settledGame).toEqual([1, 0, 0, 1, 1060, end[5] + 1080]);

      const committedPose = renderer.handPoses().holders.find((holder) => holder.id === holderId(0))!;
      expect(committedPose.raiseDy).toBe(expectedLift);
      expect(row.settledDrawnRaw).toEqual(committedPose.mDrawn);
      expect(row.settledDrawn).toEqual([
        committedPose.mDrawn[0], committedPose.mDrawn[1], committedPose.mDrawn[2], committedPose.mDrawn[3],
        committedPose.mDrawn[4], committedPose.mDrawn[5] - expectedLift
      ]);
      expect(renderer.handRaiseDebug()).toMatchObject({ enabled: true });
      const stamp = renderer.raiseInputStamps().find((entry) => entry.ownerId === holderId(0));
      expect(stamp?.dy).toBe(expectedLift);
      const hit = renderer.interactiveRects().find((entry) => entry.id === `${holderId(0)}-hitbox`);
      expect(hit?.raiseDy).toBe(expectedLift);
    } finally { renderer.dispose(); }
  });

  it.each(["refused", "superseded", "disposed", "rewrite"] as const)(
    "does not close a landing from a pending full build that is %s",
    async (ending) => {
      const { renderer, state, adapter, release } = await submitPendingHandArm();
      try {
        if (ending === "superseded") {
          update(state, [holderSpec(0, "container", handEndpoint(40), { volatile: true })]);
        } else if (ending === "rewrite") {
          // A keyframe replaces the tree while the arm's candidate is still in flight. The old arm must be cleared
          // with the old landing rows so a later frame cannot publish evidence from the discarded scene.
          applyKeyframe(state, 1);
          expect(renderer.reconcile(state)).toBe(false);
          expect(renderer.landingLog()).toMatchObject({ openCount: 0, rows: [] });
        } else if (ending === "disposed") {
          renderer.dispose();
        }

        release({ presented: ending !== "refused", reason: ending === "refused" ? "test refused" : undefined });
        await Promise.resolve();
        await Promise.resolve();
        await Promise.resolve();
        expect(renderer.landingLog()).toMatchObject({ openCount: 0, rows: [] });
      } finally {
        if (ending !== "disposed") renderer.dispose();
      }
    }
  );

  it("omits a label after its font fails without stopping the Rust stage", async () => {
    measureStub();
    const previousFonts = Object.getOwnPropertyDescriptor(document, "fonts");
    Object.defineProperty(document, "fonts", { configurable: true, value: { check: () => false } });
    let rejectFont!: (reason: Error) => void;
    fontLoader.load.mockImplementationOnce(() => new Promise((_resolve, reject) => { rejectFont = reject; }));
    const statuses: string[] = [];
    const renderer = createStageMirrorRenderer(stage(), document.createElementNS("http://www.w3.org/2000/svg", "defs"), null,
      (phase) => statuses.push(phase), { createExecutor: async () => fakeAdapter(true) as never });
    try {
      await vi.waitFor(() => expect(control.created).toHaveLength(1));
      expect(renderer.reconcile(textScene())).toBe(false);
      expect(fontLoader.load).toHaveBeenCalledOnce();
      expect(statuses).not.toContain("failed");
      rejectFont(new Error("font unavailable"));
      await vi.waitFor(() => expect(statuses).toContain("ready"));
      expect(statuses).not.toContain("failed");
      expect((control.created[0] as ReturnType<typeof fakeAdapter>).admitScene).toHaveBeenCalled();
      expect((window as unknown as { __mirrorRendererDiagnostics(): { omissions?: { nodes: Record<string, string> } } })
        .__mirrorRendererDiagnostics().omissions?.nodes).toMatchObject({ label: "font-load" });
    } finally {
      renderer.dispose();
      if (previousFonts) Object.defineProperty(document, "fonts", previousFonts);
      else Reflect.deleteProperty(document, "fonts");
    }
  });

  it("fails Rust initialization when its text measurement context is unavailable", async () => {
    vi.spyOn(HTMLCanvasElement.prototype, "getContext").mockReturnValue(null);
    const statuses: string[] = [];
    const createExecutor = vi.fn(async () => fakeAdapter(true) as never);
    const renderer = createStageMirrorRenderer(stage(), document.createElementNS("http://www.w3.org/2000/svg", "defs"), null,
      (phase) => statuses.push(phase), { createExecutor });
    try {
      await vi.waitFor(() => expect(statuses).toContain("failed"));
      expect(createExecutor).not.toHaveBeenCalled();
      expect((window as unknown as { __mirrorRendererDiagnostics(): { failure?: string } })
        .__mirrorRendererDiagnostics().failure).toContain("text measurement context unavailable");
    } finally { renderer.dispose(); }
  });

  it.each(["rustFast=0", "rustFast=1"])("keeps supported text and hits after a node refusal (%s)", async (query) => {
    window.history.replaceState(null, "", `/?stage=canvas&${query}`);
    Object.assign(rendererComparisonConfig, readRendererComparisonConfig());
    measureStub();
    const state = textScene();
    const supported = state.nodes.get("label")!;
    supported.mouseFilter = 0;
    const unsupported = { ...supported, id: "unsupported", name: "Unsupported", font: null };
    state.nodes.set(unsupported.id, unsupported);
    state.orderedIds.push(unsupported.id);
    state.changedIds.add(unsupported.id);
    const statuses: string[] = [];
    const renderer = createStageMirrorRenderer(stage(), document.createElementNS("http://www.w3.org/2000/svg", "defs"), null,
      (phase) => statuses.push(phase), { createExecutor: async () => fakeAdapter(true) as never });
    try {
      await vi.waitFor(() => expect(control.created).toHaveLength(1));
      expect(renderer.reconcile(state)).toBe(false);
      await vi.waitFor(() => expect(statuses).toContain("ready"));
      const adapter = control.created[0] as ReturnType<typeof fakeAdapter>;
      const submitted = adapter.admitScene.mock.calls.at(-1)?.[1] as readonly TestStageText[];
      expect(submitted.some((record) => record.labelId === "label")).toBe(true);
      expect(submitted.some((record) => record.labelId === "unsupported")).toBe(false);
      expect(statuses).not.toContain("failed");
      expect(renderer.interactiveRects().some((rect) => rect.id === "label")).toBe(true);
      expect((window as unknown as { __mirrorRendererDiagnostics(): { ready: boolean;
        omissions?: { nodes: Record<string, string> } } }).__mirrorRendererDiagnostics())
        .toMatchObject({ ready: true, omissions: { nodes: { unsupported: "no-font" } } });
    } finally { renderer.dispose(); }
  });

  it.each(["snapshot", "delta"])("draws treasure relic artwork with shaders off from a %s", async (delivery) => {
    const state = createMirrorState();
    const chest = { id: "chest", parentId: null, name: "Chest", nodeType: "Control", visible: true,
      transform: { xAxis: { x: 1, y: 0 }, yAxis: { x: 0, y: 1 }, origin: { x: 0, y: 0 } },
      localRect: { position: { x: 0, y: 0 }, size: { x: 1920, y: 1080 } } };
    const relics = treasureRelicNodes();
    const upserts = delivery === "snapshot" ? [chest, ...relics] : [chest];
    applySceneDelta(state, parseSceneDelta({ type: "scene-delta", full: true, screenType: "run",
      orderedIds: upserts.map(node => node.id), upserts })!);
    const adapter = fakeAdapter(true);
    const renderer = createStageMirrorRenderer(stage(), document.createElementNS("http://www.w3.org/2000/svg", "defs"), null,
      undefined, { createExecutor: async () => adapter as never });
    try {
      renderer.setUiScaling(true);
      renderer.reconcile(state);
      await vi.waitFor(() => expect(adapter.admitScene).toHaveBeenCalled());
      if (delivery === "delta") {
        const before = adapter.admitScene.mock.calls.length;
        applySceneDelta(state, parseSceneDelta({ type: "scene-delta", full: false,
          orderedIds: [chest.id, ...relics.map(node => node.id)], upserts: relics })!);
        renderer.reconcile(state);
        await vi.waitFor(() => expect(adapter.admitScene.mock.calls.length).toBeGreaterThan(before));
      }
      const list = adapter.admitScene.mock.calls.at(-1)?.[0] as DrawList<string>;
      const textures = Array.from({ length: list.count }, (_, i) => list.textureAt(i));
      expect(textures).toEqual(["/res/images/relics/pen_nib.png", "/res/images/relics/strike_dummy.png"]);
      for (const texture of textures) expect(adapter.prefetch).toHaveBeenCalledWith(texture);
      for (let i = 0; i < 2; i++) {
        const q = list.readQuad(i, createQuadView());
        expect([...q.m]).toEqual([1.25, 0, 0, 1.25, 387.5 + i * 200, 275]);
        expect([q.w, q.h, q.a]).toEqual([100, 100, 1]);
        expect(state.nodes.get(`icon${i}`)?.shaderId).toBe("res://shaders/relic.gdshader");
      }
    } finally { renderer.dispose(); }
  });

  it.each(["rustFast=0", "rustFast=1"])("draws ripple and both boxless rarity glows in paint order (%s)", async (query) => {
    window.history.replaceState(null, "", `/?stage=canvas&${query}`);
    Object.assign(rendererComparisonConfig, readRendererComparisonConfig());
    const state = cardEffectScene();
    const adapter = fakeAdapter(true);
    const renderer = createStageMirrorRenderer(stage(), document.createElementNS("http://www.w3.org/2000/svg", "defs"), null,
      undefined, { createExecutor: async () => adapter as never });
    try {
      expect(renderer.reconcile(state)).toBe(false);
      await vi.waitFor(() => expect(adapter.admitScene).toHaveBeenCalled());
      const list = adapter.admitScene.mock.calls.at(-1)?.[0] as DrawList<string>;
      const textures = Array.from({ length: list.count }, (_, i) => list.textureAt(i) ?? "");
      const ripple = textures.findIndex((url) => url.includes("card-ripple"));
      const uncommon = textures.findIndex((url) => url.includes("glow-uncommon"));
      const rare = textures.findIndex((url) => url.includes("glow-rare"));
      expect([ripple, uncommon, rare].every((index) => index >= 0)).toBe(true);
      expect(ripple).toBeLessThan(uncommon);
      expect(uncommon).toBeLessThan(rare);
      expect(rare).toBeLessThan(list.count - 1); // the front fill paints over the effects
      const rippleQuad = list.readQuad(ripple, createQuadView());
      expect([...rippleQuad.m]).toEqual([1, 0, 0, 1, 105, 57]);
      expect([rippleQuad.w, rippleQuad.h, rippleQuad.srcW, rippleQuad.srcH, rippleQuad.blend])
        .toEqual([759, 951, 759, 951, 1]);
      expect(rippleQuad.a).toBeCloseTo(0.8, 2);
      expect(rippleQuad.r).toBeCloseTo((0x40 / 255) * (0xcc / 255), 3);
      expect(rippleQuad.g).toBeCloseTo((0x80 / 255) * (0xcc / 255), 3);
      expect(rippleQuad.b).toBeCloseTo((0xc0 / 255) * (0xcc / 255), 3);
      const uncommonQuad = list.readQuad(uncommon, createQuadView());
      expect([uncommonQuad.w, uncommonQuad.h, uncommonQuad.srcW, uncommonQuad.srcH, uncommonQuad.blend])
        .toEqual([512, 512, 256, 256, 1]);
      expect([...uncommonQuad.m].slice(0, 3)).toEqual([1, 0, 0]);
      expect(uncommonQuad.m[3]).toBeCloseTo(1.35, 5);
      expect(uncommonQuad.m[4]).toBe(144);
      expect(uncommonQuad.m[5]).toBeCloseTo(300 - 256 * 1.35, 5);
      expect(uncommonQuad.r).toBeCloseTo(0x80 / 255, 3);
      const rareQuad = list.readQuad(rare, createQuadView());
      expect([rareQuad.w, rareQuad.h, rareQuad.srcW, rareQuad.srcH, rareQuad.blend])
        .toEqual([768, 768, 384, 384, 1]);
      expect([...rareQuad.m]).toEqual([1, 0, 0, 1, 316, 116]);
      expect(rareQuad.a).toBeCloseTo(0x80 / 255, 3);
      expect(renderer.interactiveRects().some((rect) => rect.id === "ripple")).toBe(true);
    } finally { renderer.dispose(); }
  });

  it("keeps hidden ripples dark while rarity glows still render", async () => {
    window.history.replaceState(null, "", "/?stage=canvas&rustFast=1");
    Object.assign(rendererComparisonConfig, readRendererComparisonConfig());
    const adapter = fakeAdapter(true);
    const renderer = createStageMirrorRenderer(stage(), document.createElementNS("http://www.w3.org/2000/svg", "defs"), null,
      undefined, { createExecutor: async () => adapter as never });
    try {
      expect(renderer.reconcile(cardEffectScene(0))).toBe(false);
      await vi.waitFor(() => expect(adapter.admitScene).toHaveBeenCalled());
      const list = adapter.admitScene.mock.calls.at(-1)?.[0] as DrawList<string>;
      const textures = Array.from({ length: list.count }, (_, i) => list.textureAt(i) ?? "");
      expect(textures.some((url) => url.includes("card-ripple"))).toBe(false);
      expect(textures.some((url) => url.includes("glow-uncommon"))).toBe(true);
      expect(textures.some((url) => url.includes("glow-rare"))).toBe(true);
    } finally { renderer.dispose(); }
  });

  it.each(["rustFast=0", "rustFast=1"])("presents rich event options with their icon and hit target (%s)", async (query) => {
    window.history.replaceState(null, "", `/?stage=canvas&${query}`);
    Object.assign(rendererComparisonConfig, readRendererComparisonConfig());
    measureStub();
    const state = textScene();
    state.nodes.get("root")!.sceneFilePath = "res://scenes/ui/event_option_button.tscn";
    const label = state.nodes.get("label")!;
    label.richText = true;
    label.nodeType = "RichTextLabel";
    label.mouseFilter = 0;
    label.richBoldFont = { family: "BoldFace", url: "/bold.ttf", weight: null, style: null };
    label.richBoldFontSpacingPx = 1;
    label.text = { ...label.text!, text: "[gold][b]Spiked Gauntlets[/b][/gold]\nGain [img]res://icons/energy.png[/img] now" };
    const adapter = fakeAdapter(true);
    adapter.textureSize.mockImplementation((url: string) => url.includes("energy.png") ? { width: 24, height: 24 } : null);
    const statuses: string[] = [];
    const renderer = createStageMirrorRenderer(stage(), document.createElementNS("http://www.w3.org/2000/svg", "defs"), null,
      (phase) => statuses.push(phase), { createExecutor: async () => adapter as never });
    try {
      await vi.waitFor(() => expect(control.created).toHaveLength(1));
      expect(renderer.reconcile(state)).toBe(false);
      await vi.waitFor(() => expect(statuses).toContain("ready"));
      const records = adapter.admitScene.mock.calls.at(-1)?.[1] as readonly TestStageText[];
      expect(records.some((record) => record.key.startsWith("label:") &&
        (record as unknown as { style: { fontFamily: string } }).style.fontFamily === "BoldFace")).toBe(true);
      expect(records.some((record) => "inlineImage" in record)).toBe(true);
      expect(renderer.interactiveRects().some((rect) => rect.id === "label")).toBe(true);
      expect((window as unknown as { __mirrorRendererDiagnostics(): { omissions?: { nodes: Record<string, string> } } })
        .__mirrorRendererDiagnostics().omissions?.nodes?.label).toBeUndefined();
    } finally { renderer.dispose(); }
  });

  it.each(["rustFast=0", "rustFast=1"])("keeps rich words and hits when styles are unavailable (%s)", async (query) => {
    window.history.replaceState(null, "", `/?stage=canvas&${query}`);
    Object.assign(rendererComparisonConfig, readRendererComparisonConfig());
    const state = textScene();
    const label = state.nodes.get("label")!;
    label.richText = true;
    label.nodeType = "RichTextLabel";
    label.mouseFilter = 0;
    label.text = { ...label.text!, text: "[u]Pick[/u] [shake]this[/shake][br][unknown]again" };
    const adapter = fakeAdapter(true);
    const renderer = createStageMirrorRenderer(stage(), document.createElementNS("http://www.w3.org/2000/svg", "defs"), null,
      undefined, { createExecutor: async () => adapter as never });
    try {
      expect(renderer.reconcile(state)).toBe(false);
      await vi.waitFor(() => expect(adapter.admitScene).toHaveBeenCalled());
      const records = adapter.admitScene.mock.calls.at(-1)?.[1] as readonly (TestStageText & { text: string })[];
      const words = records.filter((record) => record.labelId === "label").map((record) => record.text).join(" ");
      expect(words).toContain("Pick");
      expect(words).toContain("this");
      expect(words).toContain("[unknown]again");
      expect(renderer.interactiveRects().some((rect) => rect.id === "label")).toBe(true);
      const diagnostics = (window as unknown as { __mirrorRendererDiagnostics(): {
        omissions?: { nodes: Record<string, string> }; degradations?: Record<string, string> } }).__mirrorRendererDiagnostics();
      expect(diagnostics.omissions?.nodes?.label).toBeUndefined();
      expect(diagnostics.degradations?.label).toContain("rich:font-swap");
      expect(diagnostics.degradations?.label).toContain("rich:effect");
    } finally { renderer.dispose(); }
  });

  it("reports a failed bold face while drawing the event words in the normal face", async () => {
    window.history.replaceState(null, "", "/?stage=canvas");
    Object.assign(rendererComparisonConfig, readRendererComparisonConfig());
    measureStub();
    const previousFonts = Object.getOwnPropertyDescriptor(document, "fonts");
    Object.defineProperty(document, "fonts", { configurable: true, value: {
      check: (font: string) => !font.includes("BoldFace") } });
    fontLoader.load.mockRejectedValueOnce(new Error("bold font unavailable"));
    const state = textScene();
    const label = state.nodes.get("label")!;
    label.richText = true;
    label.richBoldFont = { family: "BoldFace", url: "/bold.ttf", weight: null, style: null };
    label.text = { ...label.text!, text: "[b]Event choice[/b]" };
    const adapter = fakeAdapter(true);
    const renderer = createStageMirrorRenderer(stage(), document.createElementNS("http://www.w3.org/2000/svg", "defs"), null,
      undefined, { createExecutor: async () => adapter as never });
    try {
      await vi.waitFor(() => expect(control.created).toHaveLength(1));
      expect(renderer.reconcile(state)).toBe(false);
      await vi.waitFor(() => expect(adapter.admitScene).toHaveBeenCalled());
      const records = adapter.admitScene.mock.calls.at(-1)?.[1] as readonly TestStageText[];
      expect(records.some((record) => (record as unknown as { style: { fontFamily: string } }).style.fontFamily ===
        "TestFont")).toBe(true);
      expect((window as unknown as { __mirrorRendererDiagnostics(): { degradations?: Record<string, string> } })
        .__mirrorRendererDiagnostics().degradations).toMatchObject({ label: "font-role-fallback:bold" });
    } finally {
      renderer.dispose();
      if (previousFonts) Object.defineProperty(document, "fonts", previousFonts);
      else Reflect.deleteProperty(document, "fonts");
    }
  });

  it("does not synthesize a view completion when no retry callback is installed", async () => {
    window.history.replaceState(null, "", "/?rendererCompare=1&stage=rust");
    Object.assign(rendererComparisonConfig, readRendererComparisonConfig());
    measureStub();
    const events: WarmAckTraceEvent[] = [];
    vi.stubGlobal("__benchWarmAckTrace", (event: WarmAckTraceEvent) => events.push(event));
    const renderer = createStageMirrorRenderer(stage(), document.createElementNS("http://www.w3.org/2000/svg", "defs"), null,
      undefined, { createExecutor: async () => fakeAdapter(true) as never });
    const pull = vi.fn();
    renderer.setReconcilePull?.({ pending: () => false, now: pull });
    try {
      await vi.waitFor(() => expect(control.created).toHaveLength(1));
      const adapter = control.created[0] as ReturnType<typeof fakeAdapter>;
      let release!: (result: { presented: boolean }) => void;
      adapter.admitScene.mockImplementationOnce(() => new Promise((resolve) => { release = resolve; }) as never);
      const older = animatedColorScene(); older.revision = 30;
      expect(renderer.reconcile(older)).toBe(false);
      await vi.waitFor(() => expect(adapter.admitScene).toHaveBeenCalledOnce());

      const newer = animatedColorScene(); newer.revision = 31;
      expect(renderer.reconcile(newer)).toBe(false);
      const stalled = (window as unknown as { __mirrorRendererDiagnostics(): {
        asyncSubmissionRevision: number | null; asyncAwaitingAckRevision: number | null } }).__mirrorRendererDiagnostics();
      expect(stalled.asyncSubmissionRevision).toBe(30);
      expect(stalled.asyncAwaitingAckRevision).not.toBe(31);
      expect(events.some(event => event.kind === "renderer-awaiting-ack" && event.revision === 31)).toBe(false);

      release({ presented: true });
      expect(await clockAt(3036)).toMatchObject({ revision: 31, clock: 3036 });
      expect(events.some(event => event.kind === "renderer-async-published" && event.revision === 31)).toBe(true);
      expect(events.some(event => event.kind === "renderer-pull" && event.revision === 31)).toBe(false);
      expect(pull).not.toHaveBeenCalled();
    } finally { renderer.dispose(); }
  });

  it("retries the pending Rust view after a newer async publication by default", async () => {
    window.history.replaceState(null, "", "/?rendererCompare=1&stage=rust");
    Object.assign(rendererComparisonConfig, readRendererComparisonConfig());
    measureStub();
    const renderer = createStageMirrorRenderer(stage(), document.createElementNS("http://www.w3.org/2000/svg", "defs"), null,
      undefined, { createExecutor: async () => fakeAdapter(true) as never });
    const newer = animatedColorScene(); newer.revision = 31;
    const ack = vi.fn();
    const now = vi.fn(() => {
      if (renderer.reconcile(newer) === false) return "pending" as const;
      ack();
      return "presented" as const;
    });
    renderer.setReconcilePull?.({ pending: () => false, now, retryNow: now });
    try {
      await vi.waitFor(() => expect(control.created).toHaveLength(1));
      const adapter = control.created[0] as ReturnType<typeof fakeAdapter>;
      let release!: (result: { presented: boolean }) => void;
      adapter.admitScene.mockImplementationOnce(() => new Promise((resolve) => { release = resolve; }) as never);
      const older = animatedColorScene(); older.revision = 30;
      expect(renderer.reconcile(older)).toBe(false);
      await vi.waitFor(() => expect(adapter.admitScene).toHaveBeenCalledOnce());
      expect(renderer.reconcile(newer)).toBe(false);
      release({ presented: true });
      await clockAt(3036);
      expect(now).toHaveBeenCalledOnce();
      expect(ack).toHaveBeenCalledOnce();
    } finally { renderer.dispose(); }
  });

  it("synchronizes hand controls after the first frame waits for executor startup", async () => {
    window.history.replaceState(null, "", "/?stage=rust&raiseHand=off");
    Object.assign(rendererComparisonConfig, readRendererComparisonConfig());
    measureStub();
    __resetHandRaiseUiForTest();
    vi.stubGlobal("ResizeObserver", class { observe() {} disconnect() {} });
    const state = createMirrorState();
    applyKeyframe(state, 5);
    update(state, [{ id: "piles", parentId: "root", name: "Piles", nodeType: "NCombatPilesContainer" }],
      undefined, ["root", "piles", ...state.orderedIds.filter((id) => id !== "root")]);
    const adapter = fakeAdapter(true);
    let release!: (value: typeof adapter) => void;
    const executor = new Promise<typeof adapter>((resolve) => { release = resolve; });
    vi.spyOn(rendererFactory, "createMirrorRendererFor").mockImplementation((host, defs, canvasHost) =>
      createStageMirrorRenderer(host, defs, canvasHost, undefined,
        { createExecutor: () => executor as never }));
    const ack = vi.fn();
    const wrapper = mount(MirrorView, { props: { state, revision: state.revision, onSceneRendered: ack } });
    try {
      expect(ack).not.toHaveBeenCalled();
      expect(handRaiseUi.handPresent).toBe(false);
      release(adapter);
      await vi.waitFor(() => expect(adapter.admitScene).toHaveBeenCalled());
      await clockAt(3036);
      await vi.waitFor(() => expect(ack).toHaveBeenCalledOnce());
      expect(handRaiseUi.handPresent).toBe(true);
      expect(handRaiseUi.layer?.anchorId).not.toBeNull();
      await clockAt(3052);
      expect(ack).toHaveBeenCalledOnce();
    } finally { wrapper.unmount(); __resetHandRaiseUiForTest(); }
  });

  it("re-enters the real view and sends the real client scene ack after publication", async () => {
    window.history.replaceState(null, "", "/?rendererCompare=1&stage=rust");
    Object.assign(rendererComparisonConfig, readRendererComparisonConfig());
    measureStub();
    vi.stubGlobal("ResizeObserver", class { observe() {} disconnect() {} });
    class TestSocket extends EventTarget {
      static OPEN = 1;
      static instance: TestSocket;
      readyState = 1;
      sent: Array<{ type: string }> = [];
      constructor(_url: string) { super(); TestSocket.instance = this; queueMicrotask(() => this.dispatchEvent(new Event("open"))); }
      send(data: string) { this.sent.push(JSON.parse(data) as { type: string }); }
      close() { this.readyState = 3; this.dispatchEvent(new Event("close")); }
      emit(data: unknown) { this.dispatchEvent(new MessageEvent("message", { data: JSON.stringify(data) })); }
      acks() { return this.sent.filter(message => message.type === "scene-ack").length; }
    }
    const client = connectMirrorClient({ watch: true, WebSocketCtor: TestSocket as unknown as typeof WebSocket,
      location: { href: "http://localhost/", protocol: "http:" } });
    const socket = TestSocket.instance;
    socket.emit({ type: "host-access", hostAccess: { allowed: true, reason: "allowed", generation: 0 } });
    socket.emit({ type: "scene-delta", full: true, screenType: "run", screenInstanceId: "screen:test",
      upserts: [{ id: "root", name: "Root", nodeType: "Control", visible: true }], removedIds: [], orderedIds: ["root"] });
    const adapter = fakeAdapter(true);
    let release!: (result: { presented: boolean }) => void;
    adapter.admitScene.mockImplementationOnce(() => new Promise((resolve) => { release = resolve; }) as never);
    vi.spyOn(rendererFactory, "createMirrorRendererFor").mockImplementation((host, defs, canvasHost) =>
      createStageMirrorRenderer(host, defs, canvasHost, undefined,
        { createExecutor: async () => adapter as never }));
    const trace: WarmAckTraceEvent[] = [];
    vi.stubGlobal("__benchWarmAckTrace", (event: WarmAckTraceEvent) => trace.push(event));
    const wrapper = mount(MirrorView, { props: { state: client.state, revision: client.state.revision,
      onSceneRendered: () => client.sendSceneAck() } });
    try {
      await vi.waitFor(() => expect(adapter.admitScene).toHaveBeenCalledOnce());
      socket.emit({ type: "scene-delta", full: false, screenType: "run", screenInstanceId: "screen:test",
        upserts: [{ id: "root", name: "Root", nodeType: "Control", visible: true }], removedIds: [], orderedIds: ["root"] });
      const deliveredRevision = client.state.revision;
      await wrapper.setProps({ revision: deliveredRevision });
      await vi.waitFor(() => expect(trace.some(event => event.kind === "view-reconcile-result" && event.revision === deliveredRevision &&
        event.result === "pending")).toBe(true));
      expect(socket.acks()).toBe(0);
      release({ presented: true });
      await clockAt(3036);
      await vi.waitFor(() => expect(socket.acks()).toBe(1));
      expect(trace.some(event => event.kind === "view-on-scene-rendered" && event.revision === deliveredRevision &&
        event.result === "before")).toBe(true);
      expect(trace.some(event => event.kind === "ack-sent" && event.revision === deliveredRevision)).toBe(true);
    } finally { wrapper.unmount(); client.close(); }
  });

  it("keeps the canvas but retires old asynchronous scene credit on suspension", async () => {
    window.history.replaceState(null, "", "/?rendererCompare=1&stage=rust");
    Object.assign(rendererComparisonConfig, readRendererComparisonConfig());
    measureStub();
    const host = stage();
    const adapter = Object.assign(fakeAdapter(), { invalidatePendingPresentations: vi.fn() });
    const renderer = createStageMirrorRenderer(host, document.createElementNS("http://www.w3.org/2000/svg", "defs"), null,
      undefined, { createExecutor: async () => adapter as never });
    const retry = vi.fn(() => "pending" as const);
    renderer.setReconcilePull?.({ pending: () => false, now: retry, retryNow: retry });
    try {
      await Promise.resolve(); await Promise.resolve();
      const initial = animatedColorScene(); initial.revision = 40;
      renderer.reconcile(initial);
      const canvas = host.querySelector("canvas");
      let release!: (result: { presented: boolean }) => void;
      adapter.admitScene.mockImplementationOnce(() => new Promise(resolve => { release = resolve; }) as never);
      const old = animatedColorScene(); old.revision = 41;
      expect(renderer.reconcile(old)).toBe(false);
      renderer.resetTransientState?.();
      expect(adapter.invalidatePendingPresentations).toHaveBeenCalledOnce();
      expect(host.querySelector("canvas")).toBe(canvas);
      const fresh = animatedColorScene(); fresh.revision = 42;
      expect(renderer.reconcile(fresh)).not.toBe(false);
      const calls = retry.mock.calls.length;
      release({ presented: true });
      await Promise.resolve(); await Promise.resolve();
      expect(retry).toHaveBeenCalledTimes(calls);
      expect(host.querySelector("canvas")).toBe(canvas);
      expect(adapter.dispose).not.toHaveBeenCalled();
    } finally { renderer.dispose(); }
  });

  it("does not retry a superseded or disposed Rust view obligation", async () => {
    window.history.replaceState(null, "", "/?rendererCompare=1&stage=rust");
    Object.assign(rendererComparisonConfig, readRendererComparisonConfig());
    measureStub();
    const renderer = createStageMirrorRenderer(stage(), document.createElementNS("http://www.w3.org/2000/svg", "defs"), null,
      undefined, { createExecutor: async () => fakeAdapter(true) as never });
    const newer = animatedColorScene(); newer.revision = 31;
    const latest = animatedColorScene(); latest.revision = 32;
    const pulled: number[] = [];
    const retryLatest = () => {
      pulled.push(latest.revision);
      return renderer.reconcile(latest) === false ? "pending" : "presented";
    };
    renderer.setReconcilePull?.({ pending: () => false, now: retryLatest, retryNow: retryLatest });
    try {
      await vi.waitFor(() => expect(control.created).toHaveLength(1));
      const adapter = control.created[0] as ReturnType<typeof fakeAdapter>;
      let release!: (result: { presented: boolean }) => void;
      adapter.admitScene.mockImplementationOnce(() => new Promise((resolve) => { release = resolve; }) as never);
      const older = animatedColorScene(); older.revision = 30;
      expect(renderer.reconcile(older)).toBe(false);
      await vi.waitFor(() => expect(adapter.admitScene).toHaveBeenCalledOnce());
      expect(renderer.reconcile(newer)).toBe(false);
      expect(renderer.reconcile(latest)).toBe(false);
      release({ presented: true });
      await clockAt(3036);
      expect(pulled).toEqual([32]);
      renderer.dispose();
      await Promise.resolve();
      expect(pulled).toEqual([32]);
    } finally { renderer.dispose(); }
  });

  it("drops an old view obligation on dispose while a remount owns its own ack", async () => {
    window.history.replaceState(null, "", "/?rendererCompare=1&stage=rust");
    Object.assign(rendererComparisonConfig, readRendererComparisonConfig());
    measureStub();
    const oldAdapter = fakeAdapter(true);
    let releaseOld!: (result: { presented: boolean }) => void;
    oldAdapter.admitScene.mockImplementationOnce(() => new Promise((resolve) => { releaseOld = resolve; }) as never);
    const oldRenderer = createStageMirrorRenderer(stage(), document.createElementNS("http://www.w3.org/2000/svg", "defs"), null,
      undefined, { createExecutor: async () => oldAdapter as never });
    const oldPull = vi.fn(() => "presented" as const);
    oldRenderer.setReconcilePull?.({ pending: () => false, now: oldPull, retryNow: oldPull });
    const oldState = animatedColorScene(); oldState.revision = 30;
    const nextState = animatedColorScene(); nextState.revision = 31;
    try {
      expect(oldRenderer.reconcile(oldState)).toBe(false);
      await vi.waitFor(() => expect(oldAdapter.admitScene).toHaveBeenCalledOnce());
      expect(oldRenderer.reconcile(nextState)).toBe(false);
      oldRenderer.dispose();
      releaseOld({ presented: true });
      await Promise.resolve();
      expect(oldPull).not.toHaveBeenCalled();

      const freshAdapter = fakeAdapter(true);
      const freshRenderer = createStageMirrorRenderer(stage(), document.createElementNS("http://www.w3.org/2000/svg", "defs"), null,
        undefined, { createExecutor: async () => freshAdapter as never });
      const freshAck = vi.fn();
      const retryFresh = () => {
        if (freshRenderer.reconcile(nextState) === false) return "pending";
        freshAck();
        return "presented";
      };
      freshRenderer.setReconcilePull?.({ pending: () => false, now: retryFresh, retryNow: retryFresh });
      try {
        expect(freshRenderer.reconcile(nextState)).toBe(false);
        await vi.waitFor(() => expect(freshAck).toHaveBeenCalledOnce());
        expect(oldPull).not.toHaveBeenCalled();
      } finally { freshRenderer.dispose(); }
    } finally { oldRenderer.dispose(); }
  });

  it("defers a reentrant Rust pull once without acknowledging twice", async () => {
    window.history.replaceState(null, "", "/?rendererCompare=1&stage=rust");
    Object.assign(rendererComparisonConfig, readRendererComparisonConfig());
    measureStub();
    const renderer = createStageMirrorRenderer(stage(), document.createElementNS("http://www.w3.org/2000/svg", "defs"), null,
      undefined, { createExecutor: async () => fakeAdapter(true) as never });
    const newer = animatedColorScene(); newer.revision = 31;
    const ack = vi.fn();
    let first = true;
    const now = vi.fn(() => {
      if (first) { first = false; return "reentrant" as const; }
      if (renderer.reconcile(newer) === false) return "pending" as const;
      ack();
      return "presented" as const;
    });
    renderer.setReconcilePull?.({ pending: () => false, now, retryNow: now });
    try {
      await vi.waitFor(() => expect(control.created).toHaveLength(1));
      const adapter = control.created[0] as ReturnType<typeof fakeAdapter>;
      let release!: (result: { presented: boolean }) => void;
      adapter.admitScene.mockImplementationOnce(() => new Promise((resolve) => { release = resolve; }) as never);
      const older = animatedColorScene(); older.revision = 30;
      expect(renderer.reconcile(older)).toBe(false);
      await vi.waitFor(() => expect(adapter.admitScene).toHaveBeenCalledOnce());
      expect(renderer.reconcile(newer)).toBe(false);
      release({ presented: true });
      await clockAt(3036);
      await vi.waitFor(() => expect(ack).toHaveBeenCalledOnce());
      expect(now).toHaveBeenCalledTimes(2);
    } finally { renderer.dispose(); }
  });

  it("emits opt-in Rust startup events from real renderer transitions", async () => {
    window.history.replaceState(null, "", "/?rendererCompare=1&stage=rust");
    Object.assign(rendererComparisonConfig, readRendererComparisonConfig());
    measureStub();
    const events: Array<{ name: string; detail: Record<string, unknown> }> = [];
    vi.stubGlobal("__benchBusyStartupEvent", (name: string, detail: Record<string, unknown>) => {
      events.push({ name, detail });
    });
    const renderer = createStageMirrorRenderer(stage(), document.createElementNS("http://www.w3.org/2000/svg", "defs"), null,
      undefined, { createExecutor: async () => fakeAdapter(true) as never });
    try {
      const state = animatedColorScene();
      expect(renderer.reconcile(state)).toBe(false);
      await vi.waitFor(() => expect(events.some((event) => event.name === "renderer.firstReady")).toBe(true));
      const names = events.map((event) => event.name);
      for (const name of ["renderer.create", "renderer.initStart", "renderer.initComplete",
        "renderer.framePrepare", "renderer.frameSubmit", "renderer.frameComplete", "renderer.firstReady"])
        expect(names).toContain(name);
      expect(events.find((event) => event.name === "renderer.frameComplete")?.detail.revision).toBe(state.revision);
      expect(events.find((event) => event.name === "renderer.firstReady")?.detail.pending).toBe(0);
    } finally { renderer.dispose(); }
  });

  it("maps the successful backend presentation to its committed scene before completion", async () => {
    window.history.replaceState(null, "", "/?rendererCompare=1&stage=rust");
    Object.assign(rendererComparisonConfig, readRendererComparisonConfig());
    vi.stubGlobal("__benchDocumentNonce", "document-1");
    const calls: Array<{ kind: string; detail?: Record<string, unknown> }> = [];
    vi.stubGlobal("__benchStartupCommittedPresentation", (detail: Record<string, unknown>) =>
      calls.push({ kind: "commit", detail }));
    vi.stubGlobal("__benchStartupPresentationComplete", () => calls.push({ kind: "completion" }));
    const adapter = fakeAdapter(true);
    adapter.admitScene.mockImplementationOnce(async () => {
      adapter.stats.completedFrames = 7;
      adapter.stats.presentationValid = true;
      return { presented: true, reason: undefined, revision: 7, completedFrames: 7 };
    });
    const renderer = createStageMirrorRenderer(stage(), document.createElementNS("http://www.w3.org/2000/svg", "defs"), null,
      undefined, { createExecutor: async () => adapter as never });
    try {
      const state = animatedColorScene(); state.revision = 172;
      expect(renderer.reconcile(state)).toBe(false);
      await vi.waitFor(() => expect(calls.some((call) => call.kind === "commit")).toBe(true));
      expect(calls[0]).toMatchObject({ kind: "commit", detail: {
        documentNonce: "document-1", sceneRevision: 172, backendRevision: 7,
        completedFrames: 7, presented: true, frameIdentity: { revision: 172 },
      } });
      expect(calls[1]?.kind).toBe("completion");
      expect(calls.filter((call) => call.kind === "commit" &&
        call.detail?.backendRevision === 7)).toHaveLength(1);
    } finally { renderer.dispose(); }
  });

  it("admits the first scene when Rust initialization finishes before any reconcile", async () => {
    const statuses: string[] = [];
    const executor = deferredExecutor();
    const renderer = createStageMirrorRenderer(stage(), document.createElementNS("http://www.w3.org/2000/svg", "defs"), null,
      (phase) => statuses.push(phase), { createExecutor: () => executor.promise });
    const adapter = fakeAdapter(); executor.resolve(adapter);
    await vi.waitFor(() => expect(statuses).toContain("initializing"));
    expect(adapter.admitScene).not.toHaveBeenCalled();
    expect(renderer.reconcile(createMirrorState())).toBeUndefined();
    expect(adapter.admitScene).toHaveBeenCalledOnce();
    expect(statuses.at(-1)).toBe("ready");
    renderer.dispose();
  });

  it("reports an asynchronous Rust failure without claiming an active preset", async () => {
    const executor = deferredExecutor();
    rustExecutor.mockReturnValueOnce(executor.promise);
    rendererFactory.__setStageBackendForTest("rust");
    const renderer = rendererFactory.createMirrorRendererFor(stage(), document.createElementNS("http://www.w3.org/2000/svg", "defs"))!;
    try {
      expect(rendererRuntimeStatus.phase).toBe("initializing");
      expect(rustExecutor).toHaveBeenCalledOnce();
      executor.reject(new Error("no WebGL"));
      await vi.waitFor(() => expect(rendererRuntimeStatus.phase).toBe("failed"));
      expect(rendererRuntimeStatus.actualBackend).toBe("rust");
      expect(rendererRuntimeStatus.actualConfig).toBeNull();
      expect(rendererRuntimeStatus.reason).toBe("no WebGL");
    } finally { renderer.dispose(); rendererFactory.__setStageBackendForTest("dom"); }
  });

  it("holds offers during initialization and admits only the latest state", async () => {
    const executor = deferredExecutor();
    const renderer = createStageMirrorRenderer(stage(), document.createElementNS("http://www.w3.org/2000/svg", "defs"), null,
      undefined, { createExecutor: () => executor.promise });
    const first = createMirrorState(); first.revision = 1;
    const latest = createMirrorState(); latest.revision = 2;
    expect(renderer.reconcile(first)).toBe(false);
    expect(renderer.reconcile(latest)).toBe(false);
    const adapter = fakeAdapter(); executor.resolve(adapter);
    await vi.waitFor(() => expect(adapter.admitScene).toHaveBeenCalled());
    expect((window as unknown as { __mirrorRendererDiagnostics(): { admittedRevision?: number } }).__mirrorRendererDiagnostics().admittedRevision).toBe(2);
    renderer.dispose();
  });

  it("keeps production-clock animation running after asynchronous first admission", async () => {
    measureStub();
    const executor = deferredExecutor();
    const renderer = createStageMirrorRenderer(stage(), document.createElementNS("http://www.w3.org/2000/svg", "defs"), null,
      undefined, { createExecutor: () => executor.promise });
    try {
      expect(renderer.reconcile(textScene(true))).toBe(false);
      const adapter = fakeAdapter(); executor.resolve(adapter);
      await vi.waitFor(() => expect(adapter.stats.completedFrames).toBeGreaterThan(0));
      const initial = diagnostic();
      await vi.waitFor(() => expect(adapter.stats.completedFrames).toBeGreaterThanOrEqual(initial.draw.completedFrames + 3));
      const after = diagnostic();
      expect(after.effective.buildEpoch).toBe(initial.effective.buildEpoch);
      expect(after.draw.nativeLayouts).toBe(initial.draw.nativeLayouts);
      const poses = adapter.patchScene.mock.calls.flatMap(([patch]) => {
        const value = patch as { groups?: Array<{ transform?: number[] }>; primitives?: Array<{ transform?: number[] }> };
        return [...value.groups ?? [], ...value.primitives ?? []].filter((item) => item.transform).map((item) => JSON.stringify(item.transform));
      });
      expect(new Set(poses).size).toBeGreaterThan(1);
    } finally { renderer.dispose(); }
  });

  it("stays unready across context loss until a post-restore scene presents", async () => {
    measureStub();
    let onInvalidate!: Parameters<MirrorDrawExecutorFactory>[0]["onInvalidate"];
    const executor = deferredExecutor();
    const renderer = createStageMirrorRenderer(stage(), document.createElementNS("http://www.w3.org/2000/svg", "defs"), null,
      undefined, { createExecutor: (options) => { onInvalidate = options.onInvalidate; return executor.promise; } });
    try {
      expect(renderer.reconcile(textScene())).toBe(false);
      const adapter = fakeAdapter(); executor.resolve(adapter);
      await vi.waitFor(() => expect(adapter.admitScene).toHaveBeenCalledOnce());
      expect((diagnostic() as ReturnType<typeof diagnostic> & { ready: boolean }).ready).toBe(true);
      const identity = diagnostic().frameIdentity;
      adapter.stats.contextReady = false; adapter.stats.presentationValid = false;
      onInvalidate("resource");
      await vi.waitFor(() => expect(adapter.admitScene.mock.calls.length).toBeGreaterThanOrEqual(2));
      expect((diagnostic() as ReturnType<typeof diagnostic> & { ready: boolean }).ready).toBe(false);
      expect(diagnostic().frameIdentity).toEqual(identity);

      adapter.stats.contextReady = true; adapter.setAccept(false);
      onInvalidate("resource");
      await vi.waitFor(() => expect(adapter.admitScene.mock.calls.length).toBeGreaterThanOrEqual(3));
      expect((diagnostic() as ReturnType<typeof diagnostic> & { ready: boolean }).ready).toBe(false);
      adapter.setAccept(true);
      onInvalidate("resource");
      await vi.waitFor(() => expect((diagnostic() as ReturnType<typeof diagnostic> & { ready: boolean }).ready).toBe(true));
      expect(adapter.stats.completedFrames).toBeGreaterThan(1);
    } finally { renderer.dispose(); }
  });

  it("repaints a stationary scene once after a real resize and ignores unchanged observer calls", async () => {
    let resizeObserver!: () => void;
    vi.stubGlobal("ResizeObserver", class {
      constructor(callback: ResizeObserverCallback) { resizeObserver = () => callback([], this as unknown as ResizeObserver); }
      observe() {} disconnect() {}
    });
    const host = stage(); let hostWidth = 1920;
    host.getBoundingClientRect = () => ({ x: 0, y: 0, left: 0, top: 0, right: hostWidth, bottom: 1080,
      width: hostWidth, height: 1080, toJSON() {} });
    measureStub();
    const executor = deferredExecutor();
    const renderer = createStageMirrorRenderer(host, document.createElementNS("http://www.w3.org/2000/svg", "defs"), null,
      undefined, { createExecutor: () => executor.promise });
    try {
      expect(renderer.reconcile(textScene())).toBe(false);
      const adapter = fakeAdapter(); executor.resolve(adapter);
      await vi.waitFor(() => expect(adapter.admitScene).toHaveBeenCalledOnce());
      const admissions = adapter.admitScene.mock.calls.length, resizes = adapter.resize.mock.calls.length;
      resizeObserver?.();
      expect(adapter.resize).toHaveBeenCalledTimes(resizes);
      expect(adapter.admitScene).toHaveBeenCalledTimes(admissions);

      hostWidth = 960; resizeObserver?.();
      expect(adapter.resize).toHaveBeenCalledTimes(resizes + 1);
      expect((diagnostic() as ReturnType<typeof diagnostic> & { ready: boolean }).ready).toBe(false);
      await vi.waitFor(() => expect(adapter.admitScene).toHaveBeenCalledTimes(admissions + 1));
      expect((diagnostic() as ReturnType<typeof diagnostic> & { ready: boolean }).ready).toBe(true);
      resizeObserver?.();
      expect(adapter.resize).toHaveBeenCalledTimes(resizes + 1);
      expect(adapter.admitScene).toHaveBeenCalledTimes(admissions + 1);
      renderer.dispose();
      hostWidth = 720; resizeObserver?.();
      expect(adapter.resize).toHaveBeenCalledTimes(resizes + 1);
    } finally { renderer.dispose(); }
  });

  it("fails closed on initialization rejection without constructing a DOM fallback", async () => {
    const host = stage();
    const executor = deferredExecutor();
    const renderer = createStageMirrorRenderer(host, document.createElementNS("http://www.w3.org/2000/svg", "defs"), null,
      undefined, { createExecutor: () => executor.promise });
    executor.reject(new Error("no WebGL"));
    await vi.waitFor(() => expect((window as unknown as { __mirrorRendererDiagnostics(): { readiness: string } }).__mirrorRendererDiagnostics().readiness).toBe("failed"));
    expect(host.querySelectorAll("canvas")).toHaveLength(1);
    expect(renderer.reconcile(createMirrorState())).toBe(false);
    renderer.dispose();
  });

  it("disposes a renderer whose asynchronous initialization resolves after teardown", async () => {
    const executor = deferredExecutor();
    const renderer = createStageMirrorRenderer(stage(), document.createElementNS("http://www.w3.org/2000/svg", "defs"), null,
      undefined, { createExecutor: () => executor.promise });
    renderer.dispose();
    const adapter = fakeAdapter(); executor.resolve(adapter);
    await vi.waitFor(() => expect(adapter.dispose).toHaveBeenCalledOnce());
    expect("__mirrorRendererDiagnostics" in window).toBe(false);
  });

  it("keeps the completed frame identity and hit snapshot while a newer offer is blocked", async () => {
    const executor = deferredExecutor();
    const renderer = createStageMirrorRenderer(stage(), document.createElementNS("http://www.w3.org/2000/svg", "defs"), null,
      undefined, { createExecutor: () => executor.promise });
    const first = createMirrorState(); first.revision = 1;
    renderer.reconcile(first);
    const adapter = fakeAdapter(); executor.resolve(adapter);
    await vi.waitFor(() => expect(adapter.admitScene).toHaveBeenCalled());
    const identity = (window as unknown as { __mirrorFrameIdentity(): unknown }).__mirrorFrameIdentity();
    const hits = renderer.touchStackAt(100, 100);

    adapter.setAccept(false);
    const blocked = createMirrorState(); blocked.revision = 2;
    expect(renderer.reconcile(blocked)).toBe(false);
    expect((window as unknown as { __mirrorFrameIdentity(): unknown }).__mirrorFrameIdentity()).toEqual(identity);
    expect(renderer.touchStackAt(100, 100)).toEqual(hits);
    renderer.rewardFocusSnapshot();
    expect(rewardSpy.mock.calls.at(-1)?.[0]).not.toBe(blocked.nodes);
    renderer.dispose();
  });

  it("publishes successful delta consumption after admission", async () => {
    const executor = deferredExecutor();
    const renderer = createStageMirrorRenderer(stage(), document.createElementNS("http://www.w3.org/2000/svg", "defs"), null,
      undefined, { createExecutor: () => executor.promise });
    const next = createMirrorState(); next.revision = 3; next.sceneRewrite = true; next.changedIds.add("changed");
    renderer.reconcile(next);
    const adapter = fakeAdapter(); executor.resolve(adapter);
    await vi.waitFor(() => expect(adapter.admitScene).toHaveBeenCalled());
    expect(renderer.reconcile(next)).toBeUndefined();
    expect(next.sceneRewrite).toBe(false); expect(next.changedIds.size).toBe(0);
    expect(schedulerControl.arms).toHaveBeenCalled();

    adapter.setAccept(false);
    const completedBefore = adapter.stats.completedFrames;
    expect(schedulerControl.ports!.animation.runBuild(next)).toBe(false);
    expect(adapter.stats.completedFrames).toBe(completedBefore);

    renderer.dispose();
  });

  it("starts and repeats the production idle frame chain after an admitted reconcile", async () => {
    const executor = deferredExecutor();
    const renderer = createStageMirrorRenderer(stage(), document.createElementNS("http://www.w3.org/2000/svg", "defs"), null,
      undefined, { createExecutor: () => executor.promise });
    const next = createMirrorState(); next.revision = 4;
    renderer.reconcile(next);
    const adapter = fakeAdapter(); executor.resolve(adapter);
    await vi.waitFor(() => expect(adapter.admitScene).toHaveBeenCalled());
    schedulerControl.ports.deadlines.passiveDeadline = () => performance.now();
    const before = adapter.stats.completedFrames;
    expect(renderer.reconcile(next)).toBeUndefined();
    await vi.waitFor(() => expect(adapter.stats.completedFrames).toBeGreaterThan(before + 1));
    renderer.dispose();
  });

  it("keeps booking the idle chain on a browser-coarsened real clock, with no pinned diagnostic clock", async () => {
    // Tor/Firefox resistFingerprinting clamps performance.now() resolution (16.67-100 ms): consecutive
    // display frames can read the exact identical value on a REAL, unpinned clock. Unlike a genuinely pinned
    // diagnostic/bench clock (deterministicClock, set only by __mirrorSetDiagnosticClock), a repeat here must
    // never be mistaken for "nothing changed" — isIdleSampleStale's `pinned` argument must stay false, or the
    // idle chain would freeze for good (it does not re-arm once it reports stale) until unrelated input woke
    // it, the exact bug this test exists to catch.
    vi.spyOn(performance, "now").mockReturnValue(1000);
    const executor = deferredExecutor();
    const renderer = createStageMirrorRenderer(stage(), document.createElementNS("http://www.w3.org/2000/svg", "defs"), null,
      undefined, { createExecutor: () => executor.promise });
    const next = createMirrorState(); next.revision = 4;
    renderer.reconcile(next);
    const adapter = fakeAdapter(); executor.resolve(adapter);
    await vi.waitFor(() => expect(adapter.admitScene).toHaveBeenCalled());
    schedulerControl.ports.deadlines.passiveDeadline = () => performance.now();
    const before = adapter.stats.completedFrames;
    expect(renderer.reconcile(next)).toBeUndefined();
    // __mirrorSetDiagnosticClock is never called: deterministicClock stays null throughout.
    await vi.waitFor(() => expect(adapter.stats.completedFrames).toBeGreaterThan(before + 1));
    renderer.dispose();
  });

  it("keeps the drawn identity on failed retained presentation and admits a retry", async () => {
    let onInvalidate!: Parameters<MirrorDrawExecutorFactory>[0]["onInvalidate"];
    const executor = deferredExecutor();
    const renderer = createStageMirrorRenderer(stage(), document.createElementNS("http://www.w3.org/2000/svg", "defs"), null,
      undefined, { createExecutor: (options) => { onInvalidate = options.onInvalidate; return executor.promise; } });
    const state = textScene(); renderer.reconcile(state);
    const adapter = fakeAdapter(); executor.resolve(adapter);
    try {
      await vi.waitFor(() => expect(adapter.admitScene).toHaveBeenCalled());
      renderer.reconcile(state);
      const before = diagnostic();
      const presentations = adapter.presentScene.mock.calls.length;
      adapter.setAccept(false);
      // Rust waits for a successful presentation: a refusal must keep both the clock and drawn snapshot pending.
      let settled = false;
      const clock = clockAt(1000).then(() => { settled = true; });
      await vi.waitFor(() => expect(adapter.presentScene.mock.calls.length).toBeGreaterThan(presentations));
      expect(settled).toBe(false);
      expect(diagnostic().frameIdentity).toEqual(before.frameIdentity);
      expect(diagnostic().draw.completedFrames).toBe(before.draw.completedFrames);
      adapter.setAccept(true); onInvalidate("resource");
      await clock;
      expect(diagnostic().draw.completedFrames).toBeGreaterThan(before.draw.completedFrames);
      expect(diagnostic().frameIdentity).toMatchObject({ clock: 1000 });
      expect(diagnostic().frameIdentity).not.toEqual(before.frameIdentity);
    } finally { renderer.dispose(); }
  });

  it("remeasures native text after font readiness changes and removes its listener on disposal", async () => {
    measureStub();
    const original = Object.getOwnPropertyDescriptor(document, "fonts");
    const fonts = Object.assign(new EventTarget(), { check: () => true, load: vi.fn(async () => []) });
    const remove = vi.spyOn(fonts, "removeEventListener");
    Object.defineProperty(document, "fonts", { configurable: true, value: fonts });
    const executor = deferredExecutor();
    const renderer = createStageMirrorRenderer(stage(), document.createElementNS("http://www.w3.org/2000/svg", "defs"), null,
      undefined, { createExecutor: () => executor.promise });
    try {
      const state = textScene(); renderer.reconcile(state);
      const adapter = fakeAdapter(); executor.resolve(adapter);
      await vi.waitFor(() => expect(adapter.admitScene).toHaveBeenCalled());
      const layouts = diagnostic().draw.nativeLayouts;
      // loadingdone increments fontVersion, so Rust textPrepCache must miss for the unchanged font object.
      fonts.dispatchEvent(new Event("loadingdone"));
      expect(renderer.reconcile(state)).toBeUndefined();
      expect(diagnostic().draw.nativeLayouts).toBe(layouts + 1);
    } finally {
      renderer.dispose(); expect(remove).toHaveBeenCalledWith("loadingdone", expect.any(Function));
      if (original) Object.defineProperty(document, "fonts", original);
      else Reflect.deleteProperty(document, "fonts");
    }
  });

  it("invalidates native layout when the font resource changes under the same CSS family", async () => {
    measureStub();
    const executor = deferredExecutor();
    const renderer = createStageMirrorRenderer(stage(), document.createElementNS("http://www.w3.org/2000/svg", "defs"), null,
      undefined, { createExecutor: () => executor.promise });
    try {
      const state = textScene(); renderer.reconcile(state);
      const adapter = fakeAdapter(); executor.resolve(adapter);
      await vi.waitFor(() => expect(adapter.admitScene).toHaveBeenCalled());
      const layouts = diagnostic().draw.nativeLayouts;
      const label = state.nodes.get("label")!;
      state.nodes.set(label.id, { ...label, font: { ...label.font!, url: "/replacement-font.ttf" } });
      state.changedIds.add(label.id); state.revision++;
      expect(renderer.reconcile(state)).toBeUndefined();
      expect(diagnostic().draw.nativeLayouts).toBe(layouts + 1);
    } finally { renderer.dispose(); }
  });

  it("samples a Rust pinned idle animation from retained commands without another producer build", async () => {
    window.history.replaceState(null, "", "/?rendererCompare=1&stage=rust&rustDiagnostics=1");
    Object.assign(rendererComparisonConfig, readRendererComparisonConfig());
    measureStub();
    const renderer = createStageMirrorRenderer(stage(), document.createElementNS("http://www.w3.org/2000/svg", "defs"), null,
      undefined, { createExecutor: async () => fakeAdapter(true) as never });
    try {
      vi.stubGlobal("__benchDiagnosticClockMs", 1000);
      const state = animatedColorScene();
      expect(renderer.reconcile(state)).toBe(false);
      await vi.waitFor(() => expect((control.created[0]?.stats as { completedFrames: number } | undefined)?.completedFrames).toBeGreaterThan(0));
      expect(renderer.reconcile(state)).toBeUndefined();
      await vi.waitFor(() => expect(diagnostic().draw.completedFrames).toBeGreaterThanOrEqual(4));
      const initial = diagnostic();
      expect(initial.draw.localAnimationCount).toBeGreaterThan(0);
      expect(initial.draw.frameSampleMask).toBe(16);
      await clockAt(1050);
      await vi.waitFor(() => expect(diagnostic().draw.retainedAsyncPublished).toBeGreaterThan(0));
      const after = diagnostic();
      expect(after.draw.producerBuilds).toBe(initial.draw.producerBuilds);
      expect(after.draw.retainedPlanCount).toBeGreaterThan(initial.draw.retainedPlanCount);
      expect((control.created[0]!.patchScene as ReturnType<typeof vi.fn>)).toHaveBeenCalled();
    } finally { renderer.dispose(); vi.unstubAllGlobals(); }
  });

  it("falls back to full Rust admission when retained patch planning requires it", async () => {
    window.history.replaceState(null, "", "/?rendererCompare=1&stage=rust&rustDiagnostics=1");
    Object.assign(rendererComparisonConfig, readRendererComparisonConfig());
    vi.stubGlobal("__benchDiagnosticClockMs", 1000);
    const renderer = createStageMirrorRenderer(stage(), document.createElementNS("http://www.w3.org/2000/svg", "defs"), null,
      undefined, { createExecutor: async () => fakeAdapter(true) as never });
    try {
      const state = animatedColorScene(); state.revision = 21;
      expect(renderer.reconcile(state)).toBe(false);
      await vi.waitFor(() => expect(control.created).toHaveLength(1));
      const adapter = control.created[0] as ReturnType<typeof fakeAdapter>;
      await vi.waitFor(() => expect(adapter.stats.completedFrames).toBeGreaterThan(0));
      expect(renderer.reconcile(state)).toBeUndefined();
      const buildsBeforeFallback = diagnostic().draw.producerBuilds;
      const admissionsBeforeFallback = adapter.admitScene.mock.calls.length;
      adapter.patchScene.mockImplementationOnce(() => Promise.resolve({ presented: false,
        reason: "retained patch requires full scene admission" }) as never);

      await clockAt(1050);

      expect(adapter.patchScene).toHaveBeenCalledOnce();
      expect(adapter.admitScene.mock.calls.length).toBe(admissionsBeforeFallback + 1);
      expect(diagnostic().draw.producerBuilds).toBe(buildsBeforeFallback + 1);
      expect(diagnostic().frameIdentity).toMatchObject({ revision: 21, clock: 1050 });
      expect((window as unknown as { __mirrorRendererDiagnostics(): { readiness: string; failure?: string } })
        .__mirrorRendererDiagnostics()).toMatchObject({ readiness: "ready" });
      expect((window as unknown as { __mirrorRendererDiagnostics(): { failure?: string } })
        .__mirrorRendererDiagnostics().failure).toBeUndefined();
    } finally { renderer.dispose(); vi.unstubAllGlobals(); }
  });

  it("waits for an older Rust presentation before submitting the requested diagnostic clock", async () => {
    window.history.replaceState(null, "", "/?rendererCompare=1&stage=rust&rustDiagnostics=1");
    Object.assign(rendererComparisonConfig, readRendererComparisonConfig());
    const committedScenes: number[] = [];
    vi.stubGlobal("__benchStartupCommittedPresentation", (detail: { sceneRevision: number }) =>
      committedScenes.push(detail.sceneRevision));
    const renderer = createStageMirrorRenderer(stage(), document.createElementNS("http://www.w3.org/2000/svg", "defs"), null,
      undefined, { createExecutor: async () => fakeAdapter(true) as never });
    try {
      await vi.waitFor(() => expect(control.created).toHaveLength(1));
      const adapter = control.created[0] as ReturnType<typeof fakeAdapter>;
      let release!: (result: { presented: boolean }) => void;
      const firstPresentation = new Promise<{ presented: boolean }>((resolve) => { release = resolve; });
      adapter.admitScene.mockImplementationOnce(() => firstPresentation as never);
      const state = animatedColorScene(); state.revision = 9;
      expect(renderer.reconcile(state)).toBe(false);
      await vi.waitFor(() => expect(adapter.admitScene).toHaveBeenCalledOnce());
      let clockSettled = false;
      const clock = clockAt(500).then(() => { clockSettled = true; });
      await Promise.resolve();
      expect(clockSettled).toBe(false);
      expect(adapter.admitScene).toHaveBeenCalledOnce();
      const newer = animatedColorScene(); newer.revision = 10;
      expect(renderer.reconcile(newer)).toBe(false);
      release({ presented: true });
      await clock;
      expect(adapter.admitScene).toHaveBeenCalledTimes(2);
      expect(diagnostic().frameIdentity).toMatchObject({ revision: 10, clock: 500 });
      expect(committedScenes).not.toContain(9);
    } finally { renderer.dispose(); }
  });

  it("wakes a Rust diagnostic clock from late texture completion instead of an animation-frame retry limit", async () => {
    window.history.replaceState(null, "", "/?rendererCompare=1&stage=rust&rustDiagnostics=1");
    Object.assign(rendererComparisonConfig, readRendererComparisonConfig());
    let onInvalidate!: (reason: "resource" | "present") => void;
    const renderer = createStageMirrorRenderer(stage(), document.createElementNS("http://www.w3.org/2000/svg", "defs"), null,
      undefined, { createExecutor: async (options) => {
        onInvalidate = options.onInvalidate;
        return fakeAdapter(true) as never;
      } });
    try {
      await vi.waitFor(() => expect(control.created).toHaveLength(1));
      const adapter = control.created[0] as ReturnType<typeof fakeAdapter>;
      const first = animatedColorScene(); first.revision = 40;
      expect(renderer.reconcile(first)).toBe(false);
      await vi.waitFor(() => expect(diagnostic().frameIdentity).toMatchObject({ revision: 40 }));
      const admit = adapter.admitScene.getMockImplementation()!;
      let textureReady = false;
      adapter.admitScene.mockImplementation((...args) => textureReady
        ? admit(...args) : Promise.resolve({ presented: false, reason: "texture pending" }) as never);
      const next = animatedColorScene(); next.revision = 41; next.sceneRewrite = true;
      expect(renderer.reconcile(next)).toBe(false);
      await vi.waitFor(() => expect(diagnostic().asyncSubmissionRevision).toBeNull());
      const clock = clockAt(500);
      await vi.waitFor(() => expect(adapter.admitScene.mock.calls.length).toBeGreaterThanOrEqual(3));
      // Pinning the clock wakes the scheduler's own idle chain once (see createStageMirrorRenderer's
      // `__mirrorSetDiagnosticClock`), which settles back to stale/quiet after one more genuine attempt. Let
      // that one-time transient finish before capturing the baseline the "no growth" check below compares
      // against, so it is not mistaken for the start of a retry storm.
      await new Promise((resolve) => setTimeout(resolve, 50));
      const admissionsWithoutWake = adapter.admitScene.mock.calls.length;
      await new Promise((resolve) => setTimeout(resolve, 180));
      expect(diagnostic().frameIdentity).toMatchObject({ revision: 40 });
      // No authored cadence cap, but the diagnostic clock is pinned (`deterministicClock`): idle demand is
      // due again only once its sample time actually moves (`visualState.idleDeadline`), so a blocked
      // admission must NOT be retried every display frame while the clock sits still — this would fail if
      // it were (a real regression this test exists to catch, not just the old 30 Hz cadence happening to
      // leave no time for a retry in the window above).
      expect(adapter.admitScene).toHaveBeenCalledTimes(admissionsWithoutWake);
      textureReady = true;
      onInvalidate("resource");
      onInvalidate("resource");
      expect(await clock).toMatchObject({ revision: 41, clock: 500 });
      expect(diagnostic().frameIdentity).toMatchObject({ revision: 41, clock: 500 });
      expect(adapter.admitScene.mock.calls.length - admissionsWithoutWake).toBeLessThanOrEqual(2);
    } finally { renderer.dispose(); }
  });

  it("does not miss a Rust resource wake that occurs during admission", async () => {
    window.history.replaceState(null, "", "/?rendererCompare=1&stage=rust&rustDiagnostics=1");
    Object.assign(rendererComparisonConfig, readRendererComparisonConfig());
    let onInvalidate!: (reason: "resource" | "present") => void;
    const renderer = createStageMirrorRenderer(stage(), document.createElementNS("http://www.w3.org/2000/svg", "defs"), null,
      undefined, { createExecutor: async (options) => {
        onInvalidate = options.onInvalidate;
        return fakeAdapter(true) as never;
      } });
    try {
      await vi.waitFor(() => expect(control.created).toHaveLength(1));
      const adapter = control.created[0] as ReturnType<typeof fakeAdapter>;
      const first = animatedColorScene(); first.revision = 42;
      expect(renderer.reconcile(first)).toBe(false);
      await vi.waitFor(() => expect(diagnostic().frameIdentity).toMatchObject({ revision: 42 }));
      const admit = adapter.admitScene.getMockImplementation()!;
      const next = animatedColorScene(); next.revision = 43; next.sceneRewrite = true;
      adapter.admitScene.mockImplementationOnce(() => Promise.resolve({ presented: false, reason: "texture pending" }) as never);
      expect(renderer.reconcile(next)).toBe(false);
      await vi.waitFor(() => expect(diagnostic().asyncSubmissionRevision).toBeNull());
      adapter.admitScene.mockImplementationOnce((...args) => {
        onInvalidate("resource");
        return Promise.resolve({ presented: false, reason: "texture pending" }) as never;
      });
      adapter.admitScene.mockImplementation(admit);
      expect(await clockAt(600)).toMatchObject({ revision: 43, clock: 600 });
    } finally { renderer.dispose(); }
  });

  it("ends a stalled Rust diagnostic clock on disposal without certifying an older picture", async () => {
    window.history.replaceState(null, "", "/?rendererCompare=1&stage=rust&rustDiagnostics=1");
    Object.assign(rendererComparisonConfig, readRendererComparisonConfig());
    const renderer = createStageMirrorRenderer(stage(), document.createElementNS("http://www.w3.org/2000/svg", "defs"), null,
      undefined, { createExecutor: async () => fakeAdapter(true) as never });
    await vi.waitFor(() => expect(control.created).toHaveLength(1));
    const adapter = control.created[0] as ReturnType<typeof fakeAdapter>;
    const first = animatedColorScene(); first.revision = 44;
    expect(renderer.reconcile(first)).toBe(false);
    await vi.waitFor(() => expect(diagnostic().frameIdentity).toMatchObject({ revision: 44 }));
    adapter.admitScene.mockImplementation(() => Promise.resolve({ presented: false, reason: "texture pending" }) as never);
    const next = animatedColorScene(); next.revision = 45; next.sceneRewrite = true;
    expect(renderer.reconcile(next)).toBe(false);
    await vi.waitFor(() => expect(diagnostic().asyncSubmissionRevision).toBeNull());
    const clock = clockAt(700);
    renderer.dispose();
    await expect(clock).rejects.toThrow(/renderer disposed/);
  });

  it("applies one deadline even when a Rust presentation promise never settles", async () => {
    window.history.replaceState(null, "", "/?rendererCompare=1&stage=rust&rustDiagnostics=1");
    Object.assign(rendererComparisonConfig, readRendererComparisonConfig());
    const renderer = createStageMirrorRenderer(stage(), document.createElementNS("http://www.w3.org/2000/svg", "defs"), null,
      undefined, { createExecutor: async () => fakeAdapter(true) as never });
    try {
      await vi.waitFor(() => expect(control.created).toHaveLength(1));
      const adapter = control.created[0] as ReturnType<typeof fakeAdapter>;
      const first = animatedColorScene(); first.revision = 46;
      expect(renderer.reconcile(first)).toBe(false);
      await vi.waitFor(() => expect(diagnostic().frameIdentity).toMatchObject({ revision: 46 }));
      adapter.admitScene.mockImplementationOnce(() => new Promise(() => {}) as never);
      const next = animatedColorScene(); next.revision = 47; next.sceneRewrite = true;
      expect(renderer.reconcile(next)).toBe(false);
      await vi.waitFor(() => expect(diagnostic().asyncSubmissionRevision).toBe(47));
      await expect(clockAt(800)).rejects.toThrow(/deadline exceeded.*revision 46/);
      expect(diagnostic().frameIdentity).toMatchObject({ revision: 46 });
    } finally { renderer.dispose(); }
  }, 8_000);

  it("supersedes a Rust diagnostic request and certifies only the newer requested clock", async () => {
    window.history.replaceState(null, "", "/?rendererCompare=1&stage=rust&rustDiagnostics=1");
    Object.assign(rendererComparisonConfig, readRendererComparisonConfig());
    let onInvalidate!: (reason: "resource" | "present") => void;
    const renderer = createStageMirrorRenderer(stage(), document.createElementNS("http://www.w3.org/2000/svg", "defs"), null,
      undefined, { createExecutor: async (options) => {
        onInvalidate = options.onInvalidate;
        return fakeAdapter(true) as never;
      } });
    try {
      await vi.waitFor(() => expect(control.created).toHaveLength(1));
      const adapter = control.created[0] as ReturnType<typeof fakeAdapter>;
      const first = animatedColorScene(); first.revision = 48;
      expect(renderer.reconcile(first)).toBe(false);
      await vi.waitFor(() => expect(diagnostic().frameIdentity).toMatchObject({ revision: 48 }));
      const admit = adapter.admitScene.getMockImplementation()!;
      let ready = false;
      adapter.admitScene.mockImplementation((...args) => ready
        ? admit(...args) : Promise.resolve({ presented: false, reason: "texture pending" }) as never);
      const next = animatedColorScene(); next.revision = 49; next.sceneRewrite = true;
      expect(renderer.reconcile(next)).toBe(false);
      await vi.waitFor(() => expect(diagnostic().asyncSubmissionRevision).toBeNull());
      const older = clockAt(900);
      const rejectedOlder = expect(older).rejects.toThrow(/superseded by a newer diagnostic clock/);
      const newer = clockAt(950);
      await rejectedOlder;
      ready = true;
      onInvalidate("resource");
      expect(await newer).toMatchObject({ revision: 49, clock: 950 });
      expect(diagnostic().frameIdentity).toMatchObject({ revision: 49, clock: 950 });
    } finally { renderer.dispose(); }
  });

  it("restores the requested clock when superseding a blocked request with the last committed clock", async () => {
    window.history.replaceState(null, "", "/?rendererCompare=1&stage=rust&rustDiagnostics=1");
    Object.assign(rendererComparisonConfig, readRendererComparisonConfig());
    let onInvalidate!: (reason: "resource" | "present") => void;
    const renderer = createStageMirrorRenderer(stage(), document.createElementNS("http://www.w3.org/2000/svg", "defs"), null,
      undefined, { createExecutor: async (options) => {
        onInvalidate = options.onInvalidate;
        return fakeAdapter(true) as never;
      } });
    try {
      await vi.waitFor(() => expect(control.created).toHaveLength(1));
      const adapter = control.created[0] as ReturnType<typeof fakeAdapter>;
      const state = animatedColorScene(); state.revision = 50;
      expect(renderer.reconcile(state)).toBe(false);
      await vi.waitFor(() => expect(diagnostic().frameIdentity).toMatchObject({ revision: 50 }));
      expect(await clockAt(100)).toMatchObject({ revision: 50, clock: 100 });
      const admit = adapter.admitScene.getMockImplementation()!;
      const patchesBefore = adapter.patchScene.mock.calls.length;
      let resourceReady = false;
      const pending = { presented: false, reason: "texture pending" };
      adapter.patchScene.mockImplementation(() => Promise.resolve(pending) as never);
      adapter.admitScene.mockImplementation((...args) => resourceReady
        ? admit(...args) : Promise.resolve(pending) as never);
      const older = clockAt(200);
      const rejectedOlder = expect(older).rejects.toThrow(/superseded by a newer diagnostic clock/);
      await vi.waitFor(() => expect(adapter.patchScene.mock.calls.length).toBeGreaterThan(patchesBefore));
      const restored = clockAt(100);
      await rejectedOlder;
      resourceReady = true;
      onInvalidate("resource");
      expect(await restored).toMatchObject({ revision: 50, clock: 100 });
      await new Promise((resolve) => setTimeout(resolve, 20));
      expect(diagnostic().frameIdentity).toMatchObject({ revision: 50, clock: 100 });
    } finally { renderer.dispose(); }
  });

  it("leaves diagnostic clock requests uncertified until Rust has a committed picture", async () => {
    window.history.replaceState(null, "", "/?rendererCompare=1&stage=rust&rustDiagnostics=1");
    Object.assign(rendererComparisonConfig, readRendererComparisonConfig());
    const renderer = createStageMirrorRenderer(stage(), document.createElementNS("http://www.w3.org/2000/svg", "defs"), null,
      undefined, { createExecutor: async () => fakeAdapter(true) as never });
    try {
      await vi.waitFor(() => expect(control.created).toHaveLength(1));
      const adapter = control.created[0] as ReturnType<typeof fakeAdapter>;
      adapter.admitScene.mockImplementationOnce(() => Promise.resolve(false) as never);
      adapter.admitScene.mockImplementationOnce(() => Promise.resolve(false) as never);
      const pending = createMirrorState(); pending.revision = 11;
      expect(renderer.reconcile(pending)).toBe(false);
      await vi.waitFor(() => expect((window as unknown as { __mirrorRendererDiagnostics(): { asyncSubmissionRevision: number | null } })
        .__mirrorRendererDiagnostics().asyncSubmissionRevision).toBeNull());
      expect(await clockAt(500)).toBeNull();
      expect(diagnostic().frameIdentity).toBeNull();

      const state = animatedColorScene(); state.revision = 12;
      expect(renderer.reconcile(state)).toBe(false);
      await vi.waitFor(() => expect(diagnostic().frameIdentity).toMatchObject({ revision: 12 }));
      expect(await clockAt(500)).toMatchObject({ revision: 12, clock: 500 });
    } finally { renderer.dispose(); }
  });

});
