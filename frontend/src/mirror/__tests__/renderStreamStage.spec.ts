import { flushPromises, mount, type VueWrapper } from "@vue/test-utils";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { nextTick } from "vue";

import handCoverScreens from "../../../../tests/fixtures/render-stream/hand-cover-screens.json";

import type {
  ExtensionFrame,
  ItemMeta,
  ItemQuery,
  OverrideTable,
  RenderStreamClient,
  RenderStreamClientOptions,
  RenderStreamEndpoint,
  RenderStreamStats,
  RenderStreamStatus
} from "@scenewire/render-stream-client";
import * as scenewire from "@scenewire/render-stream-client";
import * as workerReceiver from "@scenewire/render-stream-client/worker";

import RenderStreamStage from "@/mirror/RenderStreamStage.vue";
import { RECEIVER_SETTINGS_ID, type ReceiverInit } from "@/stream-ext/receiverSetup";
import MirrorConfirmButton from "@/mirror/MirrorConfirmButton.vue";
import { __resetConfirmTapForTest, __setConfirmSpritesForTest, confirmButtonReady, confirmTap } from "@/mirror/confirmTap";
import type { MirrorClient, MirrorInputMessage } from "@/mirror/mirrorClient";
import { createClientCardsAck, type ClientCardsAck } from "@/mirror/clientCardsAck";
import { createLatProbe } from "@/mirror/latProbe";
import { createMirrorSettings, mirrorSettings } from "@/mirror/mirrorSettings";
import { __resetHandRaiseUiForTest, handRaiseUi } from "@/mirror/handRaiseUi";
import { __resetStageFitForTest, activateDisplayLayout, setLayoutScale } from "@/mirror/stageFit";
import { clearStoredMirrorSettings } from "@/mirror/mirrorSettings";
import * as clientCardsModule from "@/stream-ext/clientCards";
import { DRAG_RETURN_ID } from "@/stream-ext/dragReturn";
import { HAND_PRESENCE_ID } from "@/stream-ext/raisedHand";
import { RS_GROUP_CARD_REWARD_CARD, RS_GROUP_HAND_ROOT, RS_GROUP_HAND_CONTAINER, RS_GROUP_HAND_COVER, RS_GROUP_HAND_HOLDER, RS_GROUP_HOVER_TIP, RS_GROUP_SHOP_ITEM } from "@/stream-ext/groups";
import { pinMainThreadReceiver } from "@/test-utils/streamReceiver";

const probes = vi.hoisted((): { cards?: ClientCardsAck; latency?: ReturnType<typeof createLatProbe> } => ({}));
vi.mock("@/mirror/clientCardsAck", async (importOriginal) => ({
  ...await importOriginal<typeof import("@/mirror/clientCardsAck")>(),
  get clientCardsAck() { return probes.cards; }
}));
vi.mock("@/mirror/latProbe", async (importOriginal) => ({
  ...await importOriginal<typeof import("@/mirror/latProbe")>(),
  get pageLatProbe() { return probes.latency; }
}));

vi.mock("@/mirror/atlasSprite", async (importOriginal) => {
  const actual = await importOriginal<typeof import("@/mirror/atlasSprite")>();
  return {
    ...actual,
    resolveAtlasSprite: vi.fn(async () => ({
      pageUrl: "/test-hand.png",
      region: { x: 10, y: 20, width: 166, height: 121 },
      margin: { x: 2, y: 22, width: 4, height: 27 }
    }))
  };
});

// The stage's own lifecycle against a fake client: it connects on mount,
// shows the loading line until the first drawn frame, emits `failed` on a stop, disposes on unmount, and disposes
// after 60 s in a hidden tab, reconnecting as a fresh join when visible again.

const receiverEndpoint: RenderStreamEndpoint = { url: "ws://127.0.0.1:9/render-stream", resourceBase: "http://127.0.0.1:9",
  token: null, protocol: 24 };
const endpoint: RenderStreamEndpoint = { ...receiverEndpoint, presentation: [1920, 1080] };
const core = { glueUrl: "/g.js", wasmUrl: "/w.wasm", expectedTree: "0ccb21bb561c" };

interface Fake extends RenderStreamClient {
  options: RenderStreamClientOptions;
  connects: number;
  disposed: boolean;
  carrier: RenderStreamStats["carrier"];
  pacing: RenderStreamStats["pacing"];
  pacingFallback: boolean;
  emit(status: RenderStreamStatus): void;
}

let clients: Fake[] = [];
function createClient(options: RenderStreamClientOptions): RenderStreamClient {
  const fake: Fake = {
    options, connects: 0, disposed: false, carrier: null, pacing: options.pacing, pacingFallback: false,
    connect() { fake.connects += 1; },
    setEndpoint: vi.fn(),
    setPacing: vi.fn(),
    setStaticShaders: vi.fn(),
    setDamageRedraw: vi.fn(),
    setStaticParticles: vi.fn(),
    noteLocalInput: vi.fn(),
    hints: () => [],
    cssToPresentation: vi.fn(() => null),
    presentationToCss: vi.fn((r) => r),
    toGame: vi.fn(() => null),
    clientToGame: vi.fn(() => null),
    stats: () => ({ applied: 0, appliesPerSec: 0, creditRttMsP50: null, heapBytes: 0, carrier: fake.carrier, pacing: fake.pacing, pacingFallback: fake.pacingFallback }),
    recording: () => null,
    dispose() { fake.disposed = true; },
    emit(status) { options.onStatus?.(status); }
  };
  clients.push(fake);
  return fake;
}

function createWorkerClient(options: workerReceiver.RenderStreamWorkerClientOptions<unknown>) {
  const publications = new Map<string, unknown>();
  const listeners = new Set<(id: string) => void>();
  const hits = new Map<string, unknown>();
  return Object.assign(createClient(options) as Fake, {
    receiverThread: vi.fn<workerReceiver.WorkerRenderStreamClient["receiverThread"]>(
      () => options.receiverThread === "main" ? "main" : "pending"
    ),
    fallbackReason: () => null,
    published: <T = unknown>(id: string) => publications.get(id) as T | undefined,
    onPublished: (listener: (id: string) => void) => {
      listeners.add(listener);
      return () => { listeners.delete(listener); };
    },
    hitAnnotation: <T = unknown>(id: string) => (hits.get(id) ?? null) as T | null,
    control: vi.fn(),
    testContext: vi.fn(),
    hits,
    publish(id: string, value: unknown) {
      publications.set(id, value);
      for (const listener of listeners) listener(id);
    }
  });
}

let wrapper: VueWrapper | null = null;
let visibility: DocumentVisibilityState = "visible";

function setVisibility(state: DocumentVisibilityState): void {
  visibility = state;
  document.dispatchEvent(new Event("visibilitychange"));
}

beforeEach(() => {
  __resetConfirmTapForTest();
  const sprite = { pageUrl: "/test-atlas.png", region: { x: 0, y: 0, width: 10, height: 10 }, margin: { x: 0, y: 0, width: 0, height: 0 } };
  __setConfirmSpritesForTest({ button: sprite, outline: sprite, tick: sprite });
  clients = [];
  visibility = "visible";
  vi.spyOn(document, "visibilityState", "get").mockImplementation(() => visibility);
  // The stage runs the extension modules on the viewer's saved choices; keep this suite's default mount a pure
  // client (every module off), so the "empty extension list" claim stays the baseline.
  mirrorSettings.streamStaticBg = false;
  mirrorSettings.streamPacing = "fidelity";
  mirrorSettings.streamPacingFallback = false;
  mirrorSettings.streamShaderMode = "dynamic";
  mirrorSettings.streamParticleMode = "dynamic";
  mirrorSettings.streamClientTweens = false;
  mirrorSettings.streamCompressedTextures = false;
  pinMainThreadReceiver();
  mirrorSettings.streamLowLatencyCanvas = false;
  mirrorSettings.streamLowLatencyFloatBuffer = false;
  mirrorSettings.raiseHandCards = false;
  mirrorSettings.uiScaling = false;
  mirrorSettings.raiseHeldCard = false;
  mirrorSettings.confirmTap = false;
});

afterEach(() => {
  wrapper?.unmount();
  wrapper = null;
  probes.cards = undefined;
  probes.latency = undefined;
  vi.restoreAllMocks();
  vi.useRealTimers();
});

const mountStage = (props: Record<string, unknown> = {}) =>
  (wrapper = mount(RenderStreamStage, { props: { endpoint, core, createClient, ...props } }));
function mountDrawnStage(props: Record<string, unknown>) {
  mountStage(props);
  clients.at(-1)!.emit({ kind: "streaming", firstFrame: true });
}
const status = () => wrapper!.find('[data-testid="render-stream-status"]');

describe("RenderStreamStage", () => {
  describe("confirm art priming", () => {
    let fetchScene: ReturnType<typeof vi.fn>;

    beforeEach(() => {
      __resetConfirmTapForTest();
      const nodes = [["Image", "."], ["Outline", "."], ["Icon", "Image"]].map(([name, parent]) => ({
        name, parent, type: "TextureRect", groups: [],
        properties: [{ name: "texture", value: { type: "ExtResource", path: `res://test/${name}.tres` } }]
      }));
      fetchScene = vi.fn(async () => new Response(JSON.stringify({ kind: "scene", nodes, extResources: [] })));
      vi.stubGlobal("fetch", fetchScene);
      mirrorSettings.confirmTap = true;
    });

    afterEach(() => { vi.unstubAllGlobals(); });

    it("fetches once after the first drawn frame, across reconnects and remounts", async () => {
      mountStage({ sendInput: vi.fn(), inputEnabled: false });
      await flushPromises();
      expect(fetchScene).not.toHaveBeenCalled();
      expect(confirmButtonReady()).toBe(false);
      clients[0].emit({ kind: "streaming", firstFrame: false });
      await flushPromises();
      expect(fetchScene).not.toHaveBeenCalled();

      clients[0].emit({ kind: "streaming", firstFrame: true });
      expect(fetchScene).toHaveBeenCalledTimes(1);
      expect(decodeURIComponent(String(fetchScene.mock.calls[0]?.[0])))
        .toContain("/res/scenes/ui/confirm_button.tscn");
      expect(confirmButtonReady()).toBe(false);
      await flushPromises();
      expect(confirmButtonReady()).toBe(true);

      clients[0].emit({ kind: "reconnecting", attempt: 1, inMs: 1000 });
      clients[0].emit({ kind: "streaming", firstFrame: true });
      await wrapper!.setProps({ presentationEpoch: 1, endpoint: { ...endpoint, presentation: [2340, 1080] } });
      await flushPromises();
      expect(clients).toHaveLength(2);
      clients[1].emit({ kind: "streaming", firstFrame: true });
      wrapper!.unmount();
      mountStage({ sendInput: vi.fn() });
      clients[2].emit({ kind: "streaming", firstFrame: true });
      await flushPromises();
      expect(fetchScene).toHaveBeenCalledTimes(1);
    });

    it("does not prime art for a view-only stage", async () => {
      mountStage();
      clients[0].emit({ kind: "streaming", firstFrame: true });
      await flushPromises();
      expect(fetchScene).not.toHaveBeenCalled();
    });
  });

  describe("pacing", () => {
    it("creates with balanced and changes pacing without replacing the client", async () => {
      mirrorSettings.streamPacing = "balanced";
      mountStage();
      const client = clients[0];
      expect(client.options.pacing).toBe("balanced");
      expect(client.options.creditWindow).toBeUndefined();
      expect(client.options.creditStage).toBeUndefined();
      mirrorSettings.streamPacing = "fidelity";
      await nextTick();
      expect(client.setPacing).toHaveBeenCalledExactlyOnceWith("fidelity");
      expect(clients).toHaveLength(1);
      expect(client.disposed).toBe(false);
    });

    it("accepts a client double without setPacing", async () => {
      mountStage();
      delete clients[0].setPacing;
      mirrorSettings.streamPacing = "balanced";
      await nextTick();
      expect(clients).toHaveLength(1);
      expect(clients[0].disposed).toBe(false);
    });

    it("clears fallback when a pacing change updates stats without a status", async () => {
      mirrorSettings.streamPacing = "balanced";
      mountStage();
      const client = clients[0];
      const frame = () => wrapper!.get('[data-testid="render-stream-stage"]');
      client.pacingFallback = true;
      client.emit({ kind: "streaming", firstFrame: true });
      await nextTick();
      expect(frame().attributes("data-stream-pacing")).toBe("balanced");
      expect(frame().attributes("data-stream-pacing-fallback")).toBe("true");
      expect(mirrorSettings.streamPacingFallback).toBe(true);

      client.setPacing = vi.fn((preset) => {
        client.pacing = preset;
        client.pacingFallback = false;
      });
      mirrorSettings.streamPacing = "fidelity";
      await nextTick();
      expect(client.setPacing).toHaveBeenCalledExactlyOnceWith("fidelity");
      expect(frame().attributes("data-stream-pacing")).toBe("fidelity");
      expect(frame().attributes("data-stream-pacing-fallback")).toBe("false");
      expect(mirrorSettings.streamPacingFallback).toBe(false);
      expect(clients).toHaveLength(1);
      expect(client.disposed).toBe(false);
    });

    it("keeps fallback while a connection retries with sticky pacing stats", async () => {
      mirrorSettings.streamPacing = "balanced";
      mountStage();
      const client = clients[0];
      const frame = () => wrapper!.get('[data-testid="render-stream-stage"]');
      client.carrier = "websocket";
      client.pacingFallback = true;
      client.emit({ kind: "streaming", firstFrame: true });
      await nextTick();
      expect(frame().attributes("data-stream-pacing-fallback")).toBe("true");
      expect(mirrorSettings.streamPacingFallback).toBe(true);

      client.emit({ kind: "connecting" });
      await nextTick();
      expect(frame().attributes("data-stream-carrier")).toBeUndefined();
      expect(frame().attributes("data-stream-pacing")).toBe("balanced");
      expect(frame().attributes("data-stream-pacing-fallback")).toBe("true");
      expect(mirrorSettings.streamPacingFallback).toBe(true);
    });

    it("adopts fallback on streaming statuses and clears it on disposal", async () => {
      vi.useFakeTimers();
      mirrorSettings.streamPacing = "balanced";
      mountStage({ hiddenDisposeMs: 100 });
      const frame = () => wrapper!.get('[data-testid="render-stream-stage"]');
      const client = clients[0];
      client.emit({ kind: "streaming", firstFrame: true });
      await nextTick();
      expect(frame().attributes("data-stream-pacing")).toBe("balanced");
      expect(frame().attributes("data-stream-pacing-fallback")).toBe("false");
      client.pacingFallback = true;
      // A fallback reconnect emits streaming again without a connecting status.
      client.emit({ kind: "streaming", firstFrame: false });
      await nextTick();
      expect(frame().attributes("data-stream-pacing-fallback")).toBe("true");
      expect(mirrorSettings.streamPacingFallback).toBe(true);
      expect(mirrorSettings.streamPacing).toBe("balanced");
      client.emit({ kind: "streaming", firstFrame: true });
      await nextTick();
      expect(mirrorSettings.streamPacingFallback).toBe(true);
      setVisibility("hidden");
      await vi.advanceTimersByTimeAsync(100);
      expect(client.disposed).toBe(true);
      expect(frame().attributes("data-stream-pacing")).toBeUndefined();
      expect(frame().attributes("data-stream-pacing-fallback")).toBe("false");
      expect(mirrorSettings.streamPacingFallback).toBe(false);
      client.emit({ kind: "streaming", firstFrame: true });
      expect(mirrorSettings.streamPacingFallback).toBe(false);
    });
  });

  describe("client tweens", () => {
    it.each([false, true])("uses /24 and fidelity pacing (client tweens %s)", (tweens) => {
      mirrorSettings.streamClientTweens = tweens;
      mountStage();
      expect(clients[0].options).toMatchObject({ endpoint: receiverEndpoint, pacing: "fidelity", clientFlipbooks: true });
      expect(clients[0].options.creditWindow).toBeUndefined();
      expect(clients[0].options.creditStage).toBeUndefined();
      if (tweens) expect(clients[0].options.clientTweens).toBe(true);
      else expect(clients[0].options).not.toHaveProperty("clientTweens");
    });

    it("remounts once per toggle with a fresh canvas and hello options", async () => {
      mirrorSettings.streamClientTweens = true;
      mountStage();
      for (const enabled of [false, true]) {
        const previous = clients.at(-1)!;
        const count = clients.length;
        mirrorSettings.streamClientTweens = enabled;
        await flushPromises();
        expect(clients).toHaveLength(count + 1);
        const current = clients.at(-1)!;
        expect(previous.disposed).toBe(true);
        expect(current.options.canvas).not.toBe(previous.options.canvas);
        expect(current.connects).toBe(1);
        expect(current.options.endpoint.protocol).toBe(24);
        if (enabled) expect(current.options.clientTweens).toBe(true);
        else expect(current.options).not.toHaveProperty("clientTweens");
      }
    });

    it("keeps the tween client mounted when an unrelated setting changes", async () => {
      mirrorSettings.streamClientTweens = true;
      mountStage();
      mirrorSettings.streamClientDecor = !mirrorSettings.streamClientDecor;
      await flushPromises();
      mirrorSettings.streamClientDecor = !mirrorSettings.streamClientDecor;
      await flushPromises();
      expect(clients).toHaveLength(1);
      expect(clients[0].disposed).toBe(false);
    });
  });

  describe("static stream visuals", () => {
    it("keeps one opaque client when static background is toggled", async () => {
      mountStage();
      const client = clients[0];
      mirrorSettings.streamStaticBg = true;
      await nextTick();
      expect(clients).toHaveLength(1);
      expect(client.disposed).toBe(false);
      expect(client.options.transparentClear).toBeUndefined();
      expect(wrapper!.find('[data-testid="stream-static-bg-image"]').exists()).toBe(false);
      mirrorSettings.streamStaticBg = false;
      await nextTick();
      expect(clients).toHaveLength(1);
      expect(client.disposed).toBe(false);
    });

    it.each([false, true])("requests /24 loading previews (client tweens %s)", (tweens) => {
      mirrorSettings.streamClientTweens = tweens;
      mountStage();
      expect(clients[0].options).toMatchObject({
        endpoint: { protocol: 24 }, loadingPlaceholder: "preview", loadingPreview: { page: 64, region: 32 }
      });
    });

    it("creates with static shaders and toggles the live client without recreating it", async () => {
      mirrorSettings.streamShaderMode = "static";
      mountStage();
      const client = clients[0];
      expect(client.options.staticShaders).toBe(true);
      expect(client.options.damageRedraw).toBe(true);
      mirrorSettings.streamShaderMode = "dynamic";
      await nextTick();
      expect(client.setStaticShaders).toHaveBeenLastCalledWith(false);
      expect(client.setDamageRedraw).toHaveBeenLastCalledWith(false);
      mirrorSettings.streamShaderMode = "static";
      await nextTick();
      expect(client.setStaticShaders).toHaveBeenLastCalledWith(true);
      expect(client.setDamageRedraw).toHaveBeenLastCalledWith(true);
      expect(client.setStaticShaders).toHaveBeenCalledTimes(2);
      expect(client.setDamageRedraw).toHaveBeenCalledTimes(2);
      expect(client.disposed).toBe(false);
      expect(client.connects).toBe(1);
      expect(clients).toHaveLength(1);
    });

    it("creates with static particles and updates the live client without recreating it", async () => {
      mirrorSettings.streamParticleMode = "static";
      mountStage();
      expect(clients[0].options.staticParticles).toBe(true);
      mirrorSettings.streamParticleMode = "dynamic";
      await nextTick();
      expect(clients[0].setStaticParticles).toHaveBeenLastCalledWith(false);
      mirrorSettings.streamParticleMode = "static";
      await nextTick();
      expect(clients[0].setStaticParticles).toHaveBeenLastCalledWith(true);
      expect(clients).toHaveLength(1);
    });
  });

  describe("landscape chrome", () => {
    let resize: () => void;
    let canvasRect: DOMRect;
    const observed = new Set<Element>();
    const originalFullscreen = Object.getOwnPropertyDescriptor(document, "fullscreenEnabled");

    beforeEach(() => {
      canvasRect = new DOMRect(60, 27, 2280, 1026);
      observed.clear();
      vi.spyOn(HTMLCanvasElement.prototype, "getBoundingClientRect").mockImplementation(() => canvasRect);
      vi.stubGlobal("ResizeObserver", class {
        constructor(callback: () => void) { resize = callback; }
        observe(element: Element): void { observed.add(element); }
        unobserve(element: Element): void { observed.delete(element); }
        disconnect(): void { observed.clear(); }
      });
      Object.defineProperty(document, "fullscreenEnabled", { configurable: true, value: true });
    });

    afterEach(() => {
      mirrorSettings.panelOpen = false;
      if (originalFullscreen) Object.defineProperty(document, "fullscreenEnabled", originalFullscreen);
      else delete (document as unknown as Record<string, unknown>).fullscreenEnabled;
      vi.unstubAllGlobals();
    });

    it("reports chrome readiness once the canvas has measurable geometry, even before chrome is enabled", async () => {
      canvasRect = new DOMRect();
      mountStage();
      await nextTick();
      expect(wrapper!.emitted("chrome-ready")).toBeUndefined();

      canvasRect = new DOMRect(0, 0, 1920, 1080);
      resize();
      await nextTick();
      expect(wrapper!.emitted("chrome-ready")).toEqual([[]]);
      expect(wrapper!.find(".render-stream-gear").exists()).toBe(false);

      resize();
      await nextTick();
      expect(wrapper!.emitted("chrome-ready")).toEqual([[]]);
    });

    it("uses the measured canvas for size/position and re-anchors an open panel on resize", async () => {
      mountStage({ endpoint: { ...endpoint, presentation: [2400, 1080] }, showChrome: true });
      await nextTick();
      const gear = () => wrapper!.get(".render-stream-gear").element as HTMLElement;
      const fullscreen = () => wrapper!.get(".render-stream-fullscreen").element as HTMLElement;
      expect(gear().style.left).toBe("1162px");
      expect(gear().style.top).toBe("27px");
      expect(gear().style.transform).toBe("scale(0.95)");
      expect(fullscreen().style.left).toBe("1249.4px");
      expect(fullscreen().style.transform).toBe("scale(0.95)");
      expect(wrapper!.get('[data-testid="mirror-settings-toggle"]').classes())
        .not.toContain("settings-gear-button--compact");
      expect(wrapper!.get('[data-testid="fullscreen-button"]').classes()).not.toContain("fullscreen-button--compact");
      const canvas = wrapper!.get("canvas").element;
      expect(observed.has(canvas)).toBe(true);

      mirrorSettings.panelOpen = true;
      await nextTick();
      expect(mirrorSettings.panelAnchorTop).toBe(109);
      canvasRect = new DOMRect(70, 35, 1200, 540);
      resize();
      await nextTick();
      expect(gear().style.left).toBe("650px");
      expect(gear().style.top).toBe("35px");
      expect(gear().style.transform).toBe("scale(0.5)");
      expect(mirrorSettings.panelAnchorTop).toBe(81);
      expect(mirrorSettings.panelOpen).toBe(true);

      // Re-arming replaces the canvas; observation follows the replacement too.
      await wrapper!.setProps({ presentationEpoch: 1, endpoint: { ...endpoint, presentation: [2340, 1080] } });
      await nextTick();
      await nextTick();
      expect(observed.has(canvas)).toBe(false);
      expect(observed.has(wrapper!.get("canvas").element)).toBe(true);
    });

    it("blocks chrome presses from stream input while canvas presses still reach it", async () => {
      const sent: MirrorInputMessage[] = [];
      mountDrawnStage({ showChrome: true, sendInput: (m: MirrorInputMessage) => sent.push(m) });
      clients[0].clientToGame = vi.fn((x: number, y: number) => ({ point: { x, y }, item: null, drawn: { x, y } }));
      const bubbled = vi.fn();
      const frame = wrapper!.get('[data-testid="render-stream-stage"]').element;
      for (const type of ["pointerdown", "pointermove", "pointerup", "pointercancel"]) frame.addEventListener(type, bubbled);
      const mouse = (element: Element, type: string, buttons: number) => {
        const event = new MouseEvent(type, { bubbles: true, cancelable: true, clientX: 10, clientY: 20, buttons });
        Object.defineProperty(event, "pointerType", { value: "mouse" });
        Object.defineProperty(event, "pointerId", { value: 1 });
        element.dispatchEvent(event);
      };
      for (const testId of ["mirror-settings-toggle", "fullscreen-button"]) {
        const button = wrapper!.get(`[data-testid="${testId}"]`).element;
        mouse(button, "pointerdown", 1);
        mouse(button, "pointermove", 1);
        mouse(button, "pointerup", 0);
        mouse(button, "pointercancel", 0);
      }
      expect(bubbled).not.toHaveBeenCalled();
      expect(sent).toEqual([]);
      await wrapper!.get('[data-testid="mirror-settings-toggle"]').trigger("click");
      expect(mirrorSettings.panelOpen).toBe(true);
      expect(sent).toEqual([]);
      mouse(wrapper!.get("canvas").element, "pointerdown", 1);
      mouse(wrapper!.get("canvas").element, "pointerup", 0);
      expect(sent).toHaveLength(2);
    });
  });

  it("mounts one view-only client on its 1920x1080 canvas and connects it", () => {
    mountStage();
    expect(clients).toHaveLength(1);
    const { options } = clients[0];
    expect(options.canvas).toBe(wrapper!.get('[data-testid="render-stream-canvas"]').element);
    expect(options.canvas.width).toBe(1920);
    expect(options.canvas.height).toBe(1080);
    expect((options.extensions ?? []).map((e) => e.id)).toEqual(["couchcoop.intentBob", "couchcoop.decor", "couchcoop.opaqueCover"]);
    expect(options).not.toHaveProperty("pacingObserver");
    expect(options.endpoint).toEqual(receiverEndpoint);
    expect(options.core).toEqual(core);
    expect(options.carrier).toBe("auto");
    expect(clients[0].connects).toBe(1);
  });

  it("observes stream frames alongside latProbe and correlates seat replies", async () => {
    const cards = probes.cards = createClientCardsAck();
    const latency = probes.latency = createLatProbe("?latProbe=1")!;
    const createCards = vi.spyOn(clientCardsModule, "createClientCardsExtension");
    let request = 0;
    const sendInput = vi.fn(() => `input:${++request}`);
    const unsubscribe = vi.fn();
    const onInputResult = vi.fn<MirrorClient["onInputResult"]>(() => unsubscribe);
    mountDrawnStage({ sendInput, onInputResult });
    const stream = clients[0];
    const tx = { seq: 5, frame: 42, arrivalMs: 100 };
    stream.options.pacingObserver?.onTransaction?.(tx);
    expect(cards.debug.seqFrames()).toEqual([tx]);
    expect(latency.take().transactions).toEqual([tx]);
    expect(createCards).toHaveBeenCalledTimes(1);
    expect(createCards.mock.calls[0]![0].frameOfSeq(5)).toBe(42);
    const controller = createCards.mock.results[0]!.value.controller;
    const down = vi.spyOn(controller, "down");
    const sent = vi.spyOn(controller, "sent");
    const inputResult = vi.spyOn(controller, "inputResult");
    const cancel = vi.spyOn(controller, "cancel");
    const up = vi.spyOn(controller, "up");

    stream.clientToGame = vi.fn((x, y) => ({ point: { x: 2 * x, y: 2 * y }, item: 7, drawn: { x, y } }));
    const touch = (type: string, clientX: number) => {
      const event = new MouseEvent(type, { clientX, clientY: 40 });
      Object.defineProperty(event, "pointerType", { value: "touch" });
      Object.defineProperty(event, "pointerId", { value: 1 });
      wrapper!.get("canvas").element.dispatchEvent(event);
    };
    touch("pointerdown", 10);
    touch("pointermove", 25);
    expect(down).toHaveBeenCalledExactlyOnceWith(7, 10, 40, expect.any(Number), 80);
    expect(sendInput).toHaveBeenCalledWith(expect.objectContaining({ kind: "click", pressed: true, ack: true }));
    expect(sent).toHaveBeenCalledExactlyOnceWith("input:2", "press");
    expect(onInputResult).toHaveBeenCalledTimes(1);
    const reply = { type: "input-result", requestId: "input:2", success: true, frame: 42 } as const;
    onInputResult.mock.calls[0]![0](reply);
    expect(inputResult).toHaveBeenCalledExactlyOnceWith(reply);
    expect(cards.debug.acks()).toEqual([
      { requestId: "input:2", kind: "press", sentMs: expect.any(Number), success: true, frame: 42 }
    ]);

    await wrapper!.setProps({ onInputResult: undefined });
    expect(unsubscribe).toHaveBeenCalledTimes(1);
    stream.emit({ kind: "reconnecting", attempt: 1, inMs: 1000 });
    expect(cancel).toHaveBeenCalledTimes(1);
    expect(cards.frameOfSeq(5)).toBeUndefined();
    touch("pointerup", 25);
    expect(up).not.toHaveBeenCalled();
  });

  it("routes the release reply to the drag return check with client cards off", async () => {
    const createCards = vi.spyOn(clientCardsModule, "createClientCardsExtension");
    const onInputResult = vi.fn<MirrorClient["onInputResult"]>(() => () => {});
    const sent: MirrorInputMessage[] = [];
    mountDrawnStage({ sendInput: (message: MirrorInputMessage) => `input:${sent.push(message)}`, onInputResult });
    expect(createCards).not.toHaveBeenCalled();
    expect(onInputResult).toHaveBeenCalledTimes(1);
    const stream = clients[0];
    const extensions = stream.options.extensions!;
    expect(extensions.map(extension => extension.id)).toContain("couchcoop.heldCard");
    const check = extensions.find(extension => extension.id === "couchcoop.dragReturn")!;
    check.onItemMeta?.({ form: "full", items: [
      { id: 1, node: true, groups: [RS_GROUP_HAND_ROOT], meta: {} },
      { id: 2, node: true, groups: [RS_GROUP_HAND_CONTAINER], meta: {} },
      { id: 3, node: true, groups: [RS_GROUP_HAND_HOLDER], meta: {} }
    ] });
    let holderParent = 2;
    const query = { parent: (id: number) => id === 4 ? 3 : id === 3 ? holderParent : null } as ItemQuery;
    function draw(seq: number) {
      stream.options.pacingObserver?.onTransaction?.({ seq, frame: 40 + seq, arrivalMs: 100 });
      check.beforeDraw?.({ seq, query, now: 100, overrides: null as never, requestRedraw() {} });
    }
    draw(1);
    stream.clientToGame = vi.fn((x, y) => ({ point: { x, y }, item: 4, drawn: { x, y } }));
    for (const [type, y] of [["pointerdown", 960], ["pointermove", 930], ["pointerup", 920]] as const) {
      const event = new MouseEvent(type, { clientX: 100, clientY: y });
      Object.defineProperty(event, "pointerType", { value: "touch" });
      Object.defineProperty(event, "pointerId", { value: 1 });
      wrapper!.get("canvas").element.dispatchEvent(event);
    }
    const release = sent.findIndex(m => m.button === "left" && m.pressed === false);
    expect(sent[release]).toMatchObject({ ack: true });
    expect(sent.find(m => m.button === "left" && m.pressed === true)).not.toHaveProperty("ack");
    onInputResult.mock.calls[0]![0]({ type: "input-result", requestId: `input:${release + 1}`, success: true, frame: 41 });
    holderParent = 1;
    draw(2);
    draw(3);
    await Promise.resolve();
    expect(sent.filter(m => m.button === "right")).toEqual([
      { kind: "click", button: "right", pressed: true, coordX: 100, coordY: 920 },
      { kind: "click", button: "right", pressed: false, coordX: 100, coordY: 920 }
    ]);
  });

  it("installs window.__renderStreamStats while mounted and removes it on unmount", async () => {
    const seam = () => (window as unknown as { __renderStreamStats?: () => RenderStreamStats }).__renderStreamStats;
    mountStage();
    clients[0].carrier = "websocket";
    expect(seam()?.()).toMatchObject({ appliesPerSec: 0, carrier: "websocket", receiverThread: "main", fallbackReason: null });
    wrapper!.unmount();
    wrapper = null;
    expect(seam()).toBeUndefined();
  });

  describe("receiver thread", () => {
    const stage = () => wrapper!.get('[data-testid="render-stream-stage"]');
    const stats = () => (window as unknown as { __renderStreamStats: () => unknown }).__renderStreamStats();
    const preloadOptions = { resourceHints: true, prefetchMaxInFlight: 1, prefetchBudgetBytes: 384 << 20 };

    function expectPreloadOptions(options: unknown, negotiated: boolean): void {
      if (negotiated) expect(options).toMatchObject(preloadOptions);
      else for (const key of Object.keys(preloadOptions)) expect(options).not.toHaveProperty(key);
    }

    it.each([false, true])("renegotiates compressed textures when available (worker=%s)", async (worker) => {
      mirrorSettings.streamReceiverWorker = worker;
      const textureTranscoder = { wasmUrl: "https://game.test/app/render-stream/basis_transcoder.wasm" };
      mountStage({ textureTranscoder, createClient: worker ? createWorkerClient : createClient });
      await flushPromises();
      expect(clients[0].options).not.toHaveProperty("textureTranscoder");

      mirrorSettings.streamCompressedTextures = true;
      await flushPromises();
      expect(clients).toHaveLength(2);
      expect(clients[0].disposed).toBe(true);
      expect(clients[1].options).toHaveProperty("textureTranscoder", textureTranscoder);
      if (worker) expect(clients[1].options).toHaveProperty("receiverThread", "worker");

      mirrorSettings.streamCompressedTextures = false;
      await flushPromises();
      expect(clients).toHaveLength(3);
      expect(clients[2].options).not.toHaveProperty("textureTranscoder");
    });

    it.each([false, true])("streams without the transcoder files (worker=%s)", async (worker) => {
      mirrorSettings.streamReceiverWorker = worker;
      mirrorSettings.streamCompressedTextures = true;
      mountStage({ createClient: worker ? createWorkerClient : createClient });
      await flushPromises();
      expect(clients[0].options).not.toHaveProperty("textureTranscoder");

      mirrorSettings.streamCompressedTextures = false;
      await flushPromises();
      expect(clients).toHaveLength(1);
    });

    it.each([true, false])("uses the plain client and gates preload (negotiated=%s)", (negotiated) => {
      const plain = vi.spyOn(scenewire, "createRenderStreamClient").mockImplementation(createClient);
      const split = vi.spyOn(workerReceiver, "createRenderStreamWorkerClient");
      mountStage({ createClient: undefined, negotiated });
      expect(plain).toHaveBeenCalledOnce();
      const options = plain.mock.calls[0][0];
      expect(options).toMatchObject({ extensions: expect.any(Array) });
      expectPreloadOptions(options, negotiated);
      expect(split).not.toHaveBeenCalled();
      expect(stage().attributes("data-receiver-thread")).toBe("main");
      expect(wrapper!.get("canvas").attributes()).toMatchObject({ width: "1920", height: "1080" });
    });

    it("uses the plain client for low-latency drawing when the worker is enabled", async () => {
      const plain = vi.spyOn(scenewire, "createRenderStreamClient").mockImplementation(createClient);
      const split = vi.spyOn(workerReceiver, "createRenderStreamWorkerClient").mockImplementation(createWorkerClient);
      mirrorSettings.streamReceiverWorker = true;
      mirrorSettings.streamLowLatencyCanvas = true;
      mountStage({ createClient: undefined });
      await flushPromises();

      expect(plain).toHaveBeenCalledExactlyOnceWith(expect.objectContaining({ lowLatencyCanvas: true }));
      expect(split).not.toHaveBeenCalled();
      expect(stage().attributes("data-receiver-thread")).toBe("main");
      expect(stats()).toMatchObject({ receiverThread: "main", fallbackReason: null, workerSkipped: "lowLatencyCanvas" });
    });

    it.each(["main", "worker"])("remounts the %s receiver onto a fresh main-thread canvas when low-latency drawing is enabled", async (thread) => {
      const plain = vi.spyOn(scenewire, "createRenderStreamClient").mockImplementation(createClient);
      const split = vi.spyOn(workerReceiver, "createRenderStreamWorkerClient").mockImplementation(createWorkerClient);
      const textureTranscoder = { wasmUrl: "https://game.test/app/render-stream/basis_transcoder.wasm" };
      mirrorSettings.streamReceiverWorker = thread === "worker";
      mirrorSettings.streamCompressedTextures = true;
      mountStage({ createClient: undefined, textureTranscoder });
      await flushPromises();

      const factory = thread === "worker" ? split : plain;
      expect(factory).toHaveBeenCalledOnce();
      expect(thread === "worker" ? plain : split).not.toHaveBeenCalled();
      const first = clients[0];
      const canvas = wrapper!.get("canvas").element;
      expect(first.options.canvas).toBe(canvas);
      expect(first.options).toMatchObject({ lowLatencyCanvas: false, textureTranscoder });
      expect(stage().attributes("data-low-latency-canvas")).toBe("off");
      expect(stats()).not.toHaveProperty("workerSkipped");
      if (thread === "worker") {
        const worker = split.mock.results[0].value as ReturnType<typeof createWorkerClient>;
        worker.receiverThread.mockReturnValue("worker");
        worker.emit({ kind: "streaming", firstFrame: false });
        await nextTick();
        expect(stage().attributes("data-receiver-thread")).toBe("worker");
      }

      mirrorSettings.streamLowLatencyCanvas = true;
      await flushPromises();

      expect(plain).toHaveBeenCalledTimes(thread === "worker" ? 1 : 2);
      expect(split).toHaveBeenCalledTimes(thread === "worker" ? 1 : 0);
      expect(first.disposed).toBe(true);
      const newCanvas = wrapper!.get("canvas").element;
      expect(newCanvas).not.toBe(canvas);
      expect(clients[1].options.canvas).toBe(newCanvas);
      expect(clients[1].options).toMatchObject({ lowLatencyCanvas: true, textureTranscoder });
      expect(stage().attributes("data-low-latency-canvas")).toBe("on");
      expect(stage().attributes("data-receiver-thread")).toBe("main");
      if (thread === "worker") expect(stats()).toHaveProperty("workerSkipped", "lowLatencyCanvas");
      else expect(stats()).not.toHaveProperty("workerSkipped");

      mirrorSettings.streamCompressedTextures = false;
      await flushPromises();
      expect(plain).toHaveBeenCalledTimes(thread === "worker" ? 2 : 3);
      expect(clients[2].options.lowLatencyCanvas).toBe(true);
      expect(clients[2].options).not.toHaveProperty("textureTranscoder");
      expect(clients[2].options).not.toHaveProperty("lowLatencyContext");

      // The drawing buffer is a context attribute too: it needs a fresh canvas.
      const lastCanvas = wrapper!.get("canvas").element;
      mirrorSettings.streamLowLatencyFloatBuffer = true;
      await flushPromises();
      expect(clients[2].disposed).toBe(true);
      expect(wrapper!.get("canvas").element).not.toBe(lastCanvas);
      expect(clients[3].options).toMatchObject({ lowLatencyCanvas: true, lowLatencyContext: { drawingBuffer: "rgba16f" } });
    });

    it.each([false, true])("keeps client cards on the plain client with the worker enabled (low latency=%s)", async (lowLatency) => {
      const plain = vi.spyOn(scenewire, "createRenderStreamClient").mockImplementation(createClient);
      const split = vi.spyOn(workerReceiver, "createRenderStreamWorkerClient");
      probes.cards = createClientCardsAck();
      mirrorSettings.streamReceiverWorker = true;
      mirrorSettings.streamLowLatencyCanvas = lowLatency;
      mountStage({ createClient: undefined, sendInput: vi.fn() });
      await flushPromises();

      expect(plain).toHaveBeenCalledOnce();
      expect(split).not.toHaveBeenCalled();
      const ids = plain.mock.calls[0][0].extensions?.map(({ id }) => id);
      expect(ids).toContain("couch.clientCards");
      expect(ids).not.toContain("couchcoop.heldCard");
      expect(stage().attributes("data-receiver-thread")).toBe("main");
      expect(wrapper!.get("canvas").attributes()).toMatchObject({ width: "1920", height: "1080" });
      expect(stats()).toMatchObject({ receiverThread: "main", fallbackReason: null, workerSkipped: "clientCards" });
    });

    it("uses the worker client and reports Scenewire's actual jsdom fallback", async () => {
      const realFactory = workerReceiver.createRenderStreamWorkerClient;
      const split = vi.spyOn(workerReceiver, "createRenderStreamWorkerClient").mockImplementation((options) => {
        const current = realFactory(options);
        vi.spyOn(current, "connect").mockImplementation(() => {});
        return current;
      });
      mirrorSettings.streamReceiverWorker = true;
      mountStage({ createClient: undefined });
      await flushPromises();
      expect(split).toHaveBeenCalledOnce();
      const options = split.mock.calls[0][0];
      expect(options.receiverThread).toBe("worker");
      expect(options).not.toHaveProperty("extensions");
      expect(structuredClone(options.init)).toEqual(options.init);
      expect(stage().attributes("data-receiver-thread")).toBe("main");
      expect(stats()).toMatchObject({ receiverThread: "main", fallbackReason: "no-offscreen" });
    });

    it("returns a short drag when the worker's applied picture arrives before its frame mapping", async () => {
      let worker: TestWorker;
      class TestWorker {
        onmessage: ((event: MessageEvent) => void) | null = null;
        postMessage = vi.fn<(message: { k: string; v?: number; ext?: string; msg?: unknown }) => void>();
        terminate = vi.fn();
        constructor() { worker = this; }
        deliver(data: unknown) { this.onmessage?.(new MessageEvent("message", { data: structuredClone(data) })); }
      }
      const prototype = HTMLCanvasElement.prototype;
      const transfer = Object.getOwnPropertyDescriptor(prototype, "transferControlToOffscreen");
      Object.defineProperty(prototype, "transferControlToOffscreen", {
        value: () => ({ width: 1920, height: 1080 }), configurable: true
      });
      vi.stubGlobal("OffscreenCanvas", class {});
      vi.stubGlobal("Worker", TestWorker);
      const split = vi.spyOn(workerReceiver, "createRenderStreamWorkerClient");
      const onInputResult = vi.fn<MirrorClient["onInputResult"]>(() => () => {});
      const sent: MirrorInputMessage[] = [];
      try {
        const url = "?clientCards=0&receiverWorker=1&lowLatencyCanvas=0";
        const settings = createMirrorSettings(undefined, url, { storage: null });
        mirrorSettings.streamReceiverWorker = settings.streamReceiverWorker;
        mirrorSettings.streamLowLatencyCanvas = settings.streamLowLatencyCanvas;
        mirrorSettings.raiseHeldCard = false;
        mountStage({
          createClient: undefined, onInputResult,
          sendInput: (message: MirrorInputMessage) => `input:${sent.push(message)}`
        });
        await flushPromises();
        const [options] = split.mock.calls[0]!;
        expect(options.receiverThread).toBe("worker");
        const client = split.mock.results[0]!.value;
        const receiver = options.setup(options.init);
        const check = receiver.extensions.find(e => e.id === DRAG_RETURN_ID)!;
        expect(receiver.extensions.map(e => e.id)).not.toContain("couch.clientCards");
        const init = worker!.postMessage.mock.calls[0]![0];
        expect(init).toMatchObject({ k: "init", observe: { pacing: true, hits: true, slots: false } });
        worker!.deliver({ k: "ready", v: init.v, timeOrigin: performance.timeOrigin });
        const canvas = wrapper!.get("canvas").element as HTMLCanvasElement;
        vi.spyOn(canvas, "getBoundingClientRect").mockReturnValue(new DOMRect(0, 0, 1920, 1080));
        Object.defineProperties(canvas, { clientWidth: { value: 1920 }, clientHeight: { value: 1080 } });
        const rows: ItemMeta[] = [
          { id: 1, node: true, groups: [RS_GROUP_HAND_ROOT], meta: {} },
          { id: 2, node: true, groups: [RS_GROUP_HAND_CONTAINER], meta: {} },
          { id: 3, node: true, groups: [RS_GROUP_HAND_HOLDER], meta: {} }
        ];
        check.onItemMeta?.({ form: "full", items: rows });
        let holderParent = 2;
        const query = { parent: (id: number) => id === 4 ? 3 : id === 3 ? holderParent : null } as ItemQuery;
        const identity = [1, 0, 0, 1, 0, 0] as const;
        const frame = (seq: number) => ({
          k: "frame", conn: 1, seq, tMs: 100, sessionId: "s",
          presentation: [1920, 1080], backing: [1920, 1080]
        });
        const present = (seq: number, mapped: boolean) => {
          check.beforeDraw?.({ seq, query, now: 100, overrides: null as never, requestRedraw() {} });
          const picture = check.publish?.({ seq, query, now: 100, effective: () => identity });
          worker!.deliver({
            ...frame(seq), published: { [DRAG_RETURN_ID]: picture },
            ...(mapped ? { arrivals: [{ seq, frame: 41 + seq, arrivalMs: 100 }] } : {})
          });
        };
        // A tree pick snapshot with one item and an identity coordinate mapping.
        const pick = {
          order: "tree", ratio: [1, 1],
          u32: Uint32Array.of(0, 0, 0, 0, 0, 1, 4, 0),
          f32: Float32Array.of(...identity, 0, 900, 200, 180)
        };
        const holder = check.annotateHit?.(4, query, { seq: 1, query, now: 100, effective: () => identity });
        expect(holder).toBe(3);
        worker!.deliver({ ...frame(1), pick, annotations: { [DRAG_RETURN_ID]: [[4, holder]] } });
        worker!.deliver({ k: "status", status: { kind: "streaming", firstFrame: true }, stats: client.stats() });
        await nextTick();
        expect(stage().attributes("data-receiver-thread")).toBe("worker");
        expect(stats()).toMatchObject({ receiverThread: "worker", fallbackReason: null });
        expect(client.clientToGame(100, 960)).toMatchObject({ item: 4 });
        for (const [type, y] of [["pointerdown", 960], ["pointermove", 930], ["pointerup", 920]] as const) {
          const event = new MouseEvent(type, { clientX: 100, clientY: y });
          Object.defineProperties(event, { pointerType: { value: "touch" }, pointerId: { value: 1 } });
          canvas.dispatchEvent(event);
        }
        const control = worker!.postMessage.mock.calls.map(([message]) => message)
          .find(message => message.k === "control" && message.ext === DRAG_RETURN_ID);
        expect(control?.msg).toBe(3);
        check.onControl?.(control?.msg);
        const release = sent.findIndex(message => message.button === "left" && message.pressed === false);
        expect(sent[release]).toMatchObject({ ack: true });
        onInputResult.mock.calls[0]![0]({ type: "input-result", requestId: `input:${release + 1}`, success: true, frame: 42 });

        holderParent = 1;
        present(2, true);
        present(3, false);
        expect(client.published(DRAG_RETURN_ID)).toEqual({ seq: 3, holder: "root", arrow: false });
        await Promise.resolve();
        expect(sent.filter(message => message.button === "right")).toEqual([]);
        worker!.deliver({ ...frame(3), arrivals: [{ seq: 3, frame: 44, arrivalMs: 100 }] });
        await Promise.resolve();
        expect(sent.filter(message => message.button === "right")).toEqual([
          { kind: "click", button: "right", pressed: true, coordX: 100, coordY: 920 },
          { kind: "click", button: "right", pressed: false, coordX: 100, coordY: 920 }
        ]);
        expect(worker!.postMessage).toHaveBeenCalledWith({ k: "control", ext: DRAG_RETURN_ID, msg: null });
      } finally {
        wrapper?.unmount();
        wrapper = null;
        worker!?.deliver({ k: "disposed" });
        if (transfer) Object.defineProperty(prototype, "transferControlToOffscreen", transfer);
        else Reflect.deleteProperty(prototype, "transferControlToOffscreen");
        vi.unstubAllGlobals();
      }
    });

    it.each([true, false])("gates preload in the receiver worker's init message (negotiated=%s)", async (negotiated) => {
      const postMessage = vi.fn();
      const prototype = HTMLCanvasElement.prototype;
      const transfer = Object.getOwnPropertyDescriptor(prototype, "transferControlToOffscreen");
      Object.defineProperty(prototype, "transferControlToOffscreen", { value: vi.fn(), configurable: true });
      vi.stubGlobal("OffscreenCanvas", class {});
      vi.stubGlobal("Worker", class {
        postMessage = postMessage;
        terminate = vi.fn();
      });
      try {
        mirrorSettings.streamReceiverWorker = true;
        mountStage({ createClient: undefined, negotiated });
        await flushPromises();
        const init = postMessage.mock.calls[0]?.[0];
        expect(init).toMatchObject({ k: "init", options: expect.any(Object) });
        expectPreloadOptions(init.options, negotiated);
      } finally {
        wrapper?.unmount();
        wrapper = null;
        if (transfer) Object.defineProperty(prototype, "transferControlToOffscreen", transfer);
        else Reflect.deleteProperty(prototype, "transferControlToOffscreen");
        vi.unstubAllGlobals();
      }
    });

    it.each(["tunnel", "recorder"])("requests the split client on main with a %s", async (mode) => {
      const previousUrl = location.href;
      if (mode === "recorder") history.replaceState(null, "", "?rsRecord=1");
      else globalThis.__couchCoopTunnel = { WebSocket, fetch, closed: new Promise(() => {}) };
      try {
        mirrorSettings.streamReceiverWorker = true;
        const create = vi.fn(createWorkerClient);
        mountStage({ createClient: create });
        await flushPromises();
        expect(create).toHaveBeenCalledOnce();
        const options = create.mock.calls[0][0];
        expect(options.receiverThread).toBe("main");
        expect(options.canvas.width).toBe(1920);
        expect(options).not.toHaveProperty("extensions");
        if (mode === "recorder") expect(options.recorder).toBeDefined();
        else expect(options.transport).toBeTypeOf("function");
        expect(stats()).toMatchObject({ receiverThread: "main", fallbackReason: null });
      } finally {
        history.replaceState(null, "", previousUrl);
        delete globalThis.__couchCoopTunnel;
      }
    });

    it("keeps the worker canvas on presentation changes and replaces it on a receiver change", async () => {
      const create = vi.fn((options: RenderStreamClientOptions) => "setup" in options
        ? createWorkerClient(options as workerReceiver.RenderStreamWorkerClientOptions<unknown>) : createClient(options));
      mountStage({ createClient: create });
      const first = clients[0];
      mirrorSettings.streamReceiverWorker = true;
      await flushPromises();
      const worker = create.mock.results[1].value as ReturnType<typeof createWorkerClient>;
      expect(first.disposed).toBe(true);
      expect(worker.options.canvas).not.toBe(first.options.canvas);
      expect(worker.options.canvas.width).toBe(1920);
      expect(stage().attributes("data-receiver-thread")).toBe("pending");
      worker.receiverThread.mockReturnValue("worker");
      worker.emit({ kind: "streaming", firstFrame: true });
      await nextTick();
      expect(stage().attributes("data-receiver-thread")).toBe("worker");
      expect(stats()).toMatchObject({ receiverThread: "worker", fallbackReason: null });

      const writeSize = vi.fn();
      for (const dimension of ["width", "height"] as const) {
        Object.defineProperty(worker.options.canvas, dimension, { set: writeSize });
      }
      const resets = wrapper!.emitted("frame-reset")?.length;
      const box = wrapper!.get<HTMLElement>(".render-stream-box").element;
      const aspect = () => box.style.getPropertyValue("--render-stream-aspect");
      await wrapper!.setProps({ endpoint: { ...endpoint, presentation: [2340, 1080] } });
      await flushPromises();
      expect(aspect()).toBe(String(1920 / 1080));
      expect(worker.control).not.toHaveBeenCalled();
      worker.options.onPresentation?.([2340, 1080], "S2");
      await nextTick();
      expect(worker.control).not.toHaveBeenCalled();
      expect(aspect()).toBe(String(2340 / 1080));
      expect(worker.disposed).toBe(false);
      expect(worker.connects).toBe(1);
      expect(wrapper!.get("canvas").element).toBe(worker.options.canvas);
      expect(wrapper!.emitted("frame-reset")).toHaveLength(resets!);
      expect(writeSize).not.toHaveBeenCalled();

      mirrorSettings.streamReceiverWorker = false;
      await flushPromises();
      expect(clients).toHaveLength(3);
      expect(worker.disposed).toBe(true);
      expect(clients[2].options.canvas).not.toBe(worker.options.canvas);
      expect(clients[2].options.canvas.width).toBe(2340);
      expect(stage().attributes("data-receiver-thread")).toBe("main");
    });

    it.each(["main", "worker"] as const)("uses the resized session width on its first draw on %s", async (thread) => {
      mirrorSettings.uiScaling = true;
      mirrorSettings.streamReceiverWorker = thread === "worker";
      mountStage({ createClient: (options: RenderStreamClientOptions | workerReceiver.RenderStreamWorkerClientOptions<unknown>) =>
        "setup" in options ? createWorkerClient(options) : createClient(options) });
      await flushPromises();
      const options = clients[0].options as RenderStreamClientOptions | workerReceiver.RenderStreamWorkerClientOptions<ReceiverInit>;
      expect("setup" in options).toBe(thread === "worker");
      const extensions = "setup" in options
        ? options.setup(options.init).extensions
        : options.extensions;
      const scale = extensions!.find((e) => e.id === "couchcoop.viewScale")!;
      const tips = extensions!.find((e) => e.id === "couchcoop.hoverTips")!;
      const rows: ItemMeta[] = [
        { id: 1, node: true, groups: [RS_GROUP_CARD_REWARD_CARD], meta: {} },
        { id: 2, node: true, groups: [RS_GROUP_HOVER_TIP], meta: {} }
      ];
      const overrides: OverrideTable = {
        set: vi.fn(), translate: vi.fn(), scaleAbout: vi.fn(), setGlobal: vi.fn(), freeze: vi.fn(), cache: vi.fn(),
        invalidateStatic: () => false, clear: vi.fn(), clearAll: vi.fn(), get: () => null,
        effective: () => [1, 0, 0, 1, 0, 0], size: 0
      };
      const query: ItemQuery = {
        parent: () => null, children: (id) => id === 2 ? Uint32Array.of(3) : new Uint32Array(),
        transform: () => [1, 0, 0, 1, 0, 0], rect: () => ({ x: 1990, y: 400, w: 180, h: 120 }),
        controlRect: () => null, subtreeRect: () => null, visible: () => true, meta: () => null, hitTest: () => null
      };
      const frame: ExtensionFrame = { seq: 1, now: 0, query, overrides, requestRedraw: vi.fn() };
      for (const extension of [scale, tips]) {
        extension.onSession!({ sessionId: "S2", streamId: "s", presentation: [2340, 1080], itemMeta: null,
          requestRedraw: frame.requestRedraw, mouseFilter() {}, pickOrder() {} });
        extension.onItemMeta!({ form: "full", items: rows });
        extension.beforeDraw!(frame);
      }
      expect(overrides.set).toHaveBeenCalledWith(1, { transform: [1.15, 0, 0, 1.15, expect.any(Number), expect.any(Number)] });
      expect(overrides.set).toHaveBeenCalledWith(2, { transform: [1.2, 0, 0, 1.2, 1990 * (1 - 1.2), 400 * (1 - 1.2)] });
      expect(wrapper!.get<HTMLElement>(".render-stream-box").element.style.getPropertyValue("--render-stream-aspect"))
        .toBe(String(1920 / 1080));
    });

    it("retires a pending worker import when the stage unmounts", async () => {
      mirrorSettings.streamReceiverWorker = true;
      const create = vi.fn(createWorkerClient);
      mountStage({ createClient: create });
      wrapper!.unmount();
      wrapper = null;
      await flushPromises();
      expect(create).not.toHaveBeenCalled();
    });

    it.each(["plain", "split"])("resets the page latency probe on session start only for the split client (%s)", async (mode) => {
      const split = mode === "split";
      mirrorSettings.streamReceiverWorker = split;
      const latency = probes.latency = createLatProbe("?latProbe=1")!;
      const probe = latency.stream();
      const reset = vi.spyOn(probe, "reset");
      vi.spyOn(latency, "stream").mockReturnValue(probe);
      mountStage({ createClient: split ? createWorkerClient : createClient });
      await flushPromises();
      const current = clients[0];
      current.emit({ kind: "streaming", firstFrame: false });
      expect(reset).toHaveBeenCalledTimes(split ? 1 : 0);
      current.emit({ kind: "streaming", firstFrame: true });
      expect(reset).toHaveBeenCalledTimes(split ? 1 : 0);
      current.emit({ kind: "streaming", firstFrame: false });
      expect(reset).toHaveBeenCalledTimes(split ? 2 : 0);
    });

    it("sends live gate patches and uses published confirm and hand state", async () => {
      vi.spyOn(HTMLCanvasElement.prototype, "getBoundingClientRect").mockReturnValue(new DOMRect(0, 0, 960, 540));
      const confirmId = "couchcoop.confirmTap";
      mirrorSettings.streamReceiverWorker = true;
      mirrorSettings.confirmTap = true;
      probes.latency = createLatProbe("?latProbe=1");
      const create = vi.fn(createWorkerClient);
      mountStage({ createClient: create, sendInput: vi.fn() });
      await flushPromises();
      expect(create.mock.calls[0][0]).toMatchObject({
        clientFlipbooks: true,
        init: { interactive: true, clientFlipbooks: true, latProbe: true, settings: { streamIntentsFrozen: false } }
      });
      const current = create.mock.results[0].value!;
      mirrorSettings.streamIntentsFrozen = true;
      expect(current.control).toHaveBeenLastCalledWith("couchcoop.settings", { streamIntentsFrozen: true });
      mirrorSettings.uiScaling = true;
      expect(current.control).toHaveBeenLastCalledWith("couchcoop.settings", { uiScaling: true });
      handRaiseUi.pressOverride = true;
      expect(current.control).toHaveBeenLastCalledWith("couchcoop.settings", { raiseHandCards: true });
      handRaiseUi.pressOverride = null;
      expect(current.control).toHaveBeenLastCalledWith("couchcoop.settings", { raiseHandCards: false });

      current.clientToGame = () => ({ point: { x: 640, y: 360 }, item: 20, drawn: { x: 640, y: 360 } });
      current.hits.set(confirmId, { id: 10, kind: "shop" });
      current.emit({ kind: "streaming", firstFrame: true });
      for (const type of ["pointerdown", "pointerup"]) {
        const event = new MouseEvent(type, { bubbles: true, cancelable: true, clientX: 640, clientY: 360, button: 0 });
        Object.defineProperties(event, { pointerType: { value: "touch" }, pointerId: { value: 1 } });
        wrapper!.get("canvas").element.dispatchEvent(event);
      }
      expect(current.control).toHaveBeenCalledWith(confirmId, { op: "show", id: 10, kind: "shop" });
      expect(wrapper!.find('[data-testid="mirror-confirm-button"]').exists()).toBe(false);
      const rect = { x: 100, y: 200, w: 300, h: 80 };
      current.publish(confirmId, { targetId: 10, kind: "shop", rect, belowOverlay: true, eligible: true });
      current.publish(HAND_PRESENCE_ID, { present: true, covered: true });
      await nextTick();
      expect(wrapper!.getComponent(MirrorConfirmButton).props("state")).toMatchObject({ targetId: 10, rect, belowOverlay: true });
      expect(wrapper!.get('[data-testid="render-stream-confirm-stage"]').element.getAttribute("style")).toContain("z-index: -1");
      const hand = wrapper!.get<HTMLElement>('[data-testid="render-stream-hand-raise-stage"]');
      expect(hand.element.style.filter || hand.element.style.getPropertyValue("-webkit-filter")).toBe("brightness(0.15)");

      wrapper!.unmount();
      wrapper = null;
      current.control.mockClear();
      mirrorSettings.uiScaling = false;
      expect(current.control).not.toHaveBeenCalled();
    });
  });

  it("opens the carrier ?rsCarrier= forces for the session", () => {
    mirrorSettings.renderStreamCarrier = "websocket";
    try {
      mountStage();
      expect(clients[0].options.carrier).toBe("websocket");
    } finally {
      mirrorSettings.renderStreamCarrier = "auto";
    }
  });

  it("attaches the raise-hand and readability modules on the viewer's saved choices", () => {
    mirrorSettings.raiseHandCards = true;
    mirrorSettings.uiScaling = true;
    mountStage();
    expect((clients[0].options.extensions ?? []).map((e) => e.id))
      .toEqual(["couchcoop.raisedHand", "couchcoop.viewScale", "couchcoop.clipAxis", "couchcoop.intentBob", "couchcoop.hoverTips", "couchcoop.textScale", "couchcoop.decor", "couchcoop.opaqueCover"]);
  });

  it("attaches the held-card and confirm-tap modules on the viewer's saved choices", () => {
    mirrorSettings.raiseHeldCard = true;
    mirrorSettings.confirmTap = true;
    mountStage();
    expect((clients[0].options.extensions ?? []).map((e) => e.id))
      .toEqual(["couchcoop.heldCard", "couchcoop.intentBob", "couchcoop.decor", "couchcoop.confirmTap", "couchcoop.opaqueCover"]);
  });

  it.each(["main", "worker"] as const)("fits the first drawn presentation after a resize during startup on %s", async (thread) => {
    mirrorSettings.streamReceiverWorker = thread === "worker";
    const create = vi.fn(thread === "worker" ? createWorkerClient : createClient);
    mountStage({ negotiated: true, createClient: create, endpoint: { ...endpoint, presentation: [2340, 1080] } });
    await flushPromises();
    const client = clients[0];
    expect("setup" in client.options).toBe(thread === "worker");
    const canvas = wrapper!.get<HTMLCanvasElement>('[data-testid="render-stream-canvas"]').element;
    const box = wrapper!.get<HTMLElement>(".render-stream-box").element;
    const aspect = () => box.style.getPropertyValue("--render-stream-aspect");
    expect(canvas.width).toBe(2340);
    expect(canvas.height).toBe(1080);
    expect(aspect()).toBe(String(2340 / 1080));
    expect(client.options.endpoint.presentation).toBeUndefined();

    client.options.onPresentation?.([1920, 1080], "s-resized");
    client.emit({ kind: "streaming", firstFrame: true });
    await nextTick();
    expect(aspect()).toBe(String(1920 / 1080));
    expect(wrapper!.get("canvas").element).toBe(canvas);
    expect(create).toHaveBeenCalledOnce();
  });

  it("shows the loading line until the first drawn frame, and Reconnecting… while backing off", async () => {
    mountStage();
    expect(status().text()).toBe("Connecting…");
    clients[0].emit({ kind: "streaming", firstFrame: false });
    await nextTick();
    expect(status().text()).toBe("Loading…");
    clients[0].emit({ kind: "streaming", firstFrame: true });
    await nextTick();
    expect(status().exists()).toBe(false);
    clients[0].emit({ kind: "reconnecting", attempt: 1, inMs: 1000 });
    await nextTick();
    expect(status().text()).toBe("Reconnecting…");
  });

  // The join's last step ("the browser displays the game") waits for this: once per mount, on the first drawn frame.
  it("emits first-frame once, on the first drawn frame only", async () => {
    mountStage();
    clients[0].emit({ kind: "streaming", firstFrame: false });
    await nextTick();
    expect(wrapper!.emitted("first-frame")).toBeUndefined();
    clients[0].emit({ kind: "streaming", firstFrame: true });
    clients[0].emit({ kind: "reconnecting", attempt: 1, inMs: 1000 });
    clients[0].emit({ kind: "streaming", firstFrame: true });
    await nextTick();
    expect(wrapper!.emitted("first-frame")).toHaveLength(1);
  });

  // The stage exposes the open carrier on its DOM while a session streams.
  it("names the open carrier in data-stream-carrier while streaming", async () => {
    mountStage();
    const frame = () => wrapper!.get('[data-testid="render-stream-stage"]').attributes("data-stream-carrier");
    expect(frame()).toBeUndefined();
    clients[0].carrier = "webtransport";
    clients[0].emit({ kind: "streaming", firstFrame: false });
    await nextTick();
    expect(frame()).toBe("webtransport");
    clients[0].carrier = null;
    clients[0].emit({ kind: "reconnecting", attempt: 1, inMs: 1000 });
    await nextTick();
    expect(frame()).toBeUndefined();
    clients[0].carrier = "websocket";
    clients[0].emit({ kind: "streaming", firstFrame: true });
    await nextTick();
    expect(frame()).toBe("websocket");
    expect((wrapper!.vm as unknown as { stats(): RenderStreamStats }).stats().carrier).toBe("websocket");
    clients[0].emit({ kind: "failed", reason: "host-error", detail: "capture stopped" });
    await nextTick();
    expect(frame()).toBeUndefined();
  });

  it("emits failed once with the reason and disposes the client", async () => {
    mountStage();
    clients[0].emit({ kind: "failed", reason: "host-error", detail: "capture stopped" });
    clients[0].emit({ kind: "ended" });
    await nextTick();
    expect(wrapper!.emitted("failed")).toEqual([["host-error: capture stopped"]]);
    expect(clients[0].disposed).toBe(true);
  });

  it("disposes the installed extension watchers when client construction fails", async () => {
    const disposers: ReturnType<typeof vi.fn>[] = [];
    const requestRedraw = vi.fn();
    mountStage({
      sendInput: vi.fn(),
      createClient: (options: RenderStreamClientOptions) => {
        for (const extension of options.extensions ?? []) {
          extension.onSession?.({ sessionId: "s", streamId: "s", presentation: null, itemMeta: null, requestRedraw,
            mouseFilter: vi.fn(), pickOrder: vi.fn() });
          if (extension.id === "couchcoop.opaqueCover") continue; // Metadata only, no watchers.
          disposers.push(vi.spyOn(extension, "dispose"));
        }
        throw new Error("no renderer");
      }
    });
    expect(wrapper!.emitted("failed")).toEqual([["receiver-error: no renderer"]]);
    for (const dispose of disposers) expect(dispose).toHaveBeenCalledOnce();
    mirrorSettings.raiseHandCards = true;
    await nextTick();
    expect(requestRedraw).not.toHaveBeenCalled();
  });

  it("still falls back when the failed client's dispose throws", async () => {
    mountStage();
    clients[0].dispose = () => { throw new Error("null pointer passed to rust"); };
    expect(() => clients[0].emit({ kind: "failed", reason: "receiver-error", detail: "lost context" })).toThrow();
    await nextTick();
    expect(wrapper!.emitted("failed")).toEqual([["receiver-error: lost context"]]);
    expect(wrapper!.get('[data-testid="render-stream-stage"]').attributes("data-stream-phase")).toBe("failed");
  });

  it("treats an end record as a stop", async () => {
    mountStage();
    clients[0].emit({ kind: "ended" });
    await nextTick();
    expect(wrapper!.emitted("failed")).toEqual([["ended"]]);
  });

  it("retires a negotiated end immediately and leaves its decision to the app", async () => {
    mountStage();
    await wrapper!.setProps({ negotiated: true });
    clients[0].emit({ kind: "ended" });
    expect(clients[0].disposed).toBe(true);
    expect(wrapper!.emitted("ended")).toEqual([[]]);
    expect(wrapper!.emitted("failed")).toBeUndefined();
    clients[0].emit({ kind: "ended" });
    setVisibility("hidden");
    setVisibility("visible");
    await nextTick();
    expect(wrapper!.emitted("ended")).toHaveLength(1);
    expect(clients).toHaveLength(1);
  });

  it("disposes on unmount", () => {
    mountStage();
    wrapper!.unmount();
    wrapper = null;
    expect(clients[0].disposed).toBe(true);
  });

  it("disposes after 60 s hidden and rejoins fresh when visible; a short hide costs nothing", async () => {
    vi.useFakeTimers();
    mountStage();
    setVisibility("hidden");
    await vi.advanceTimersByTimeAsync(59_000);
    setVisibility("visible");
    expect(clients).toHaveLength(1);
    expect(clients[0].disposed).toBe(false);

    setVisibility("hidden");
    await vi.advanceTimersByTimeAsync(60_000);
    expect(clients[0].disposed).toBe(true);
    expect(wrapper!.get('[data-testid="render-stream-stage"]').attributes("data-stream-phase")).toBe("suspended");

    setVisibility("visible");
    await nextTick();
    expect(clients).toHaveLength(2);
    expect(clients[1].connects).toBe(1);
    // The disposed client lost the old canvas's WebGL context.
    // A fresh canvas lets the new client draw after reconnecting.
    expect(clients[1].options.canvas).not.toBe(clients[0].options.canvas);
    const canvases = wrapper!.findAll('[data-testid="render-stream-canvas"]');
    expect(canvases).toHaveLength(1);
    expect(canvases[0].element).toBe(clients[1].options.canvas);
  });

  describe("unauthorized: one ask for the seat's current descriptor", () => {
    const unauthorized: RenderStreamStatus = { kind: "failed", reason: "live-connect-failed", detail: "unauthorized" };
    const fresh = { ...endpoint, url: "ws://127.0.0.1:11/render-stream", token: "b".repeat(64) };

    it("asks once, then replaces the client with a different descriptor", async () => {
      mountStage();
      clients[0].emit(unauthorized);
      await nextTick();
      expect(wrapper!.emitted("refresh-endpoint")).toHaveLength(1);
      expect(wrapper!.emitted("failed")).toBeUndefined();
      expect(clients[0].disposed).toBe(false);
      expect(status().text()).toBe("Connecting…");

      await wrapper!.setProps({ endpoint: fresh });
      await nextTick();
      expect(clients[0].disposed).toBe(true);
      expect(clients[1].options.endpoint).toEqual({ ...receiverEndpoint, url: fresh.url, token: fresh.token });
      expect(clients[1].connects).toBe(1);
      expect(clients).toHaveLength(2);

      // Asked once: a second refusal before anything drew is a stop.
      clients[1].emit(unauthorized);
      await nextTick();
      expect(wrapper!.emitted("refresh-endpoint")).toHaveLength(1);
      expect(wrapper!.emitted("failed")).toEqual([["live-connect-failed: unauthorized"]]);
    });

    it("stops when the seat answers with the same descriptor", async () => {
      mountStage();
      clients[0].emit(unauthorized);
      await nextTick();
      await wrapper!.setProps({ endpoint: { ...endpoint } });
      expect(wrapper!.emitted("failed")).toEqual([["live-connect-failed: unauthorized"]]);
      expect(clients[0].connects).toBe(1);
      expect(clients[0].disposed).toBe(true);
    });

    it("stops when no descriptor arrives in time", async () => {
      vi.useFakeTimers();
      mountStage({ refreshTimeoutMs: 5_000 });
      clients[0].emit(unauthorized);
      await vi.advanceTimersByTimeAsync(4_999);
      expect(wrapper!.emitted("failed")).toBeUndefined();
      await vi.advanceTimersByTimeAsync(1);
      expect(wrapper!.emitted("failed")).toEqual([["live-connect-failed: unauthorized"]]);
    });

    it("asks again after a drawn frame", async () => {
      mountStage();
      clients[0].emit(unauthorized);
      await wrapper!.setProps({ endpoint: fresh });
      await nextTick();
      clients[1].emit({ kind: "streaming", firstFrame: true });
      clients[1].emit(unauthorized);
      await nextTick();
      expect(wrapper!.emitted("refresh-endpoint")).toHaveLength(2);
      expect(wrapper!.emitted("failed")).toBeUndefined();
    });
  });

  describe("extension modules follow the settings and the presentation mid-session", () => {
    const ids = (c: Fake) => (c.options.extensions ?? []).map((e) => e.id);

    it("toggles every module without disposing, reconnecting or replacing the canvas", async () => {
      mountStage({ sendInput: vi.fn() });
      const original = clients[0];
      const canvas = original.options.canvas;
      expect(ids(original)).toEqual([
        "couchcoop.raisedHand", "couchcoop.viewScale", "couchcoop.clipAxis", "couchcoop.heldCard", "couchcoop.dragReturn", "couchcoop.intentBob", "couchcoop.hoverTips", "couchcoop.textScale", "couchcoop.decor", "couchcoop.staticBackground", "couchcoop.confirmTap", "couchcoop.pointerTargets", "couchcoop.handRaiseChrome", "couchcoop.opaqueCover"
      ]);
      for (const key of ["raiseHandCards", "uiScaling", "raiseHeldCard", "confirmTap", "streamStaticBg"] as const) {
        for (const enabled of [true, false, true]) {
          mirrorSettings[key] = enabled;
          await nextTick();
          await nextTick();
          expect(clients).toHaveLength(1);
          expect(original.disposed).toBe(false);
          expect(original.connects).toBe(1);
          expect(wrapper!.get('[data-testid="render-stream-canvas"]').element).toBe(canvas);
        }
      }
    });

    it("a setting the modules do not read never remounts", async () => {
      mountStage();
      mirrorSettings.tapToFocus = !mirrorSettings.tapToFocus;
      await nextTick();
      await nextTick();
      mirrorSettings.tapToFocus = !mirrorSettings.tapToFocus;
      expect(clients).toHaveLength(1);
      expect(clients[0].disposed).toBe(false);
    });

    it("a seat relaunched at a new presentation width remounts on the new descriptor", async () => {
      mirrorSettings.uiScaling = true;
      mountStage();
      const wide = { ...endpoint, url: "ws://127.0.0.1:12/render-stream", presentation: [2340, 1080] as [number, number] };
      await wrapper!.setProps({ endpoint: wide });
      await nextTick();
      expect(clients[0].disposed).toBe(true);
      expect(clients[0].setEndpoint).not.toHaveBeenCalled(); // the stale client is replaced, not re-pointed
      expect(clients).toHaveLength(2);
      expect(clients[1].options.endpoint).toEqual({ ...receiverEndpoint, url: wide.url });
      expect(clients[1].options.canvas.width).toBe(2340);
      expect(ids(clients[1])).toEqual(["couchcoop.viewScale", "couchcoop.clipAxis", "couchcoop.intentBob", "couchcoop.hoverTips", "couchcoop.textScale", "couchcoop.decor", "couchcoop.opaqueCover"]);
    });

    it("a suspended stage remounts nothing, and builds from the current settings when it wakes", async () => {
      vi.useFakeTimers();
      mountStage();
      setVisibility("hidden");
      await vi.advanceTimersByTimeAsync(60_000);
      mirrorSettings.confirmTap = true;
      await nextTick();
      expect(clients).toHaveLength(1);
      setVisibility("visible");
      await nextTick();
      expect(clients).toHaveLength(2);
      expect(ids(clients[1])).toEqual(["couchcoop.intentBob", "couchcoop.decor", "couchcoop.confirmTap", "couchcoop.opaqueCover"]);
    });
  });

  it.each([[1920, 1920], [2340, 2340], [1920, 2340]])("anchors the shared confirm for presentation %i at picture width %i", async (presentationWidth, width) => {
    let canvasRect = new DOMRect(60, 100, width / 2, 540);
    vi.spyOn(HTMLCanvasElement.prototype, "getBoundingClientRect").mockImplementation(() => canvasRect);
    mirrorSettings.confirmTap = true;
    const sent: MirrorInputMessage[] = [];
    mountDrawnStage({ endpoint: { ...endpoint, presentation: [presentationWidth, 1080] }, sendInput: (m: MirrorInputMessage) => sent.push(m) });
    const fake = clients[0];
    // The tap lands on a shop item's child (20 → 10); its oversized subtree must never size the confirm button.
    fake.clientToGame = vi.fn(() => ({ point: { x: 640, y: 360 }, item: 20, drawn: { x: 640, y: 360 } }));
    const confirm = (fake.options.extensions ?? []).find((e) => e.id === "couchcoop.confirmTap")!;
    const rect = { x: 100, y: 200, w: 300, h: 80 };
    confirm.onItemMeta!({ form: "full", items: [{ id: 10, node: true, groups: [RS_GROUP_SHOP_ITEM], meta: {}, path: "Item" }] });
    confirm.beforeDraw!({
      seq: 1, now: 0, overrides: null as never, requestRedraw: () => {},
      query: {
        parent: (id) => (id === 20 ? 10 : null), children: () => new Uint32Array(0), transform: () => null,
        rect: (id) => (id === 10 ? rect : null), controlRect: () => null, subtreeRect: () => null, visible: () => true, meta: () => null,
        hitTest: () => null
      }
    });

    // A node-mirror selection belongs to its own button, even while the stream is mounted.
    confirmTap.targetId = "node-mirror-option";
    await nextTick();
    expect(wrapper!.find('[data-testid="mirror-confirm-button"]').exists()).toBe(false);
    confirmTap.targetId = null;

    const canvas = wrapper!.get('[data-testid="render-stream-canvas"]').element;
    for (const type of ["pointerdown", "pointerup"]) {
      const event = new MouseEvent(type, { bubbles: true, cancelable: true, clientX: 640, clientY: 360, button: 0 });
      Object.defineProperty(event, "pointerType", { value: "touch" });
      Object.defineProperty(event, "pointerId", { value: 1 });
      canvas.dispatchEvent(event);
    }
    await nextTick();
    const button = () => wrapper!.find('[data-testid="mirror-confirm-button"]');
    expect(button().exists()).toBe(true);
    const component = wrapper!.getComponent(MirrorConfirmButton);
    expect(component.props("state")?.targetId).toBe(10);
    expect(confirmTap.targetId).toBeNull(); // stream input never claims the node mirror's singleton
    expect(wrapper!.find('[data-testid="render-stream-confirm-button"]').exists()).toBe(false);
    expect(button().text()).toBe("");
    expect(button().findAll(".mirror-confirm-paint")).toHaveLength(4);
    await new Promise((resolve) => requestAnimationFrame(resolve));
    await nextTick();
    const buttonStyle = (button().element as HTMLElement).style;
    expect(buttonStyle.translate).toBe("0px 0");
    expect(buttonStyle.transition).toContain("translate 350ms");
    expect(buttonStyle.right).toBe("-40px");
    expect(buttonStyle.bottom).toBe("244px");
    expect(buttonStyle.width).toBe("200px");
    expect(buttonStyle.height).toBe("110px");
    expect(width - parseFloat(buttonStyle.right) - parseFloat(buttonStyle.width)).toBe(width - 160);
    expect(1080 - parseFloat(buttonStyle.bottom) - parseFloat(buttonStyle.height)).toBe(726);
    const layer = () => wrapper!.get('[data-testid="render-stream-confirm-stage"]').element as HTMLElement;
    expect(layer().style.left).toBe("60px");
    expect(layer().style.top).toBe("100px");
    expect(layer().style.width).toBe(`${width}px`);
    expect(layer().style.height).toBe("1080px");
    expect(layer().style.transform).toBe("scale(0.5)");

    // A rotation / letterbox resize moves the whole design stage, retaining the authored slot.
    canvasRect = new DOMRect(110, 20, width, 1080);
    window.dispatchEvent(new Event("resize"));
    await nextTick();
    expect(layer().style.left).toBe("110px");
    expect(layer().style.top).toBe("20px");
    expect(layer().style.transform).toBe("scale(1)");
    expect(fake.presentationToCss).not.toHaveBeenCalled();
    Object.assign(component.props("state")!, { belowOverlay: true });
    await nextTick();
    expect(layer().style.zIndex).toBe("-1");
    expect((button().element as HTMLElement).style.pointerEvents).toBe("none");
    Object.assign(component.props("state")!, { belowOverlay: false });
    await nextTick();
    expect(layer().style.zIndex).toBe("1");
    expect(sent).toEqual([{ kind: "hover", coordX: 640, coordY: 360 }]); // the tap only focused

    // The click a browser synthesizes after that tap lands on the button that just appeared under the finger. It
    // started on the canvas, so it commits nothing; a press on the button itself does.
    await button().trigger("pointerup");
    await button().trigger("click");
    expect(sent).toEqual([{ kind: "hover", coordX: 640, coordY: 360 }]);
    expect(button().exists()).toBe(true);
    await button().trigger("pointerdown");
    await button().trigger("pointercancel");
    await button().trigger("pointerup");
    expect(sent.filter((m) => m.kind === "click")).toHaveLength(0);
    await button().trigger("pointerdown");
    await button().trigger("pointerup");
    await button().trigger("click");
    expect(sent.filter((m) => m.kind === "click")).toHaveLength(1);
    expect(sent.at(-1)).toEqual({ kind: "click", button: "left", coordX: 640, coordY: 360 });
    expect(button().exists()).toBe(true); // retained for the shared exit slide
    expect((button().element as HTMLElement).style.translate).toBe("180px 0");
  });

  it("hands a changed descriptor to the client", async () => {
    mountStage();
    const next = { ...endpoint, url: "ws://127.0.0.1:10/render-stream" };
    await wrapper!.setProps({ endpoint: next });
    await nextTick();
    expect(clients[0].disposed).toBe(true);
    expect(clients[1].options.endpoint).toEqual({ ...receiverEndpoint, url: next.url });
  });

  // The pointer channel (streamInput.ts) sends through `props.sendInput` read live, so a new access generation's
  // sender gets the pointer too. It used to be handed over by value, which pinned the first generation's sender.
  describe("pointer", () => {
    const mouse = (canvas: Element, type: string, x: number, y: number, buttons: number) => {
      const event = new MouseEvent(type, { bubbles: true, cancelable: true, clientX: x, clientY: y, button: 0, buttons });
      Object.defineProperty(event, "pointerType", { value: "mouse" });
      Object.defineProperty(event, "pointerId", { value: 1 });
      canvas.dispatchEvent(event);
    };

    it("sends pointer motion at the end of its event by default, and batches it per frame with ?moveFlush=frame", async () => {
      const frames: FrameRequestCallback[] = [];
      vi.stubGlobal("requestAnimationFrame", (cb: FrameRequestCallback) => frames.push(cb));
      vi.stubGlobal("cancelAnimationFrame", () => {});
      try {
        const sent: MirrorInputMessage[] = [];
        mountDrawnStage({ sendInput: (m: MirrorInputMessage) => sent.push(m) });
        clients[0].clientToGame = vi.fn((x, y) => ({ point: { x, y }, item: null, drawn: { x, y } }));
        let canvas = wrapper!.get('[data-testid="render-stream-canvas"]').element;
        mouse(canvas, "pointermove", 100, 50, 0);
        await Promise.resolve();
        expect(sent).toEqual([{ kind: "hover", coordX: 100, coordY: 50 }]);
        wrapper!.unmount();

        window.history.replaceState(null, "", "?moveFlush=frame");
        const batched: MirrorInputMessage[] = [];
        const before = clients.length;
        mountDrawnStage({ sendInput: (m: MirrorInputMessage) => batched.push(m) });
        clients[before].clientToGame = vi.fn((x, y) => ({ point: { x, y }, item: null, drawn: { x, y } }));
        canvas = wrapper!.get('[data-testid="render-stream-canvas"]').element;
        mouse(canvas, "pointermove", 120, 60, 0);
        await Promise.resolve();
        expect(batched).toEqual([]);
        for (const cb of frames.splice(0)) cb(0);
        expect(batched).toEqual([{ kind: "hover", coordX: 120, coordY: 60 }]);
      } finally {
        window.history.replaceState(null, "", "/");
        vi.unstubAllGlobals();
      }
    });

    it("opens the client's ungated window on every pointer message it sends", async () => {
      const sent: MirrorInputMessage[] = [];
      mountDrawnStage({ sendInput: (m: MirrorInputMessage) => sent.push(m) });
      clients[0].clientToGame = vi.fn((x, y) => ({ point: { x, y }, item: null, drawn: { x, y } }));
      const canvas = wrapper!.get('[data-testid="render-stream-canvas"]').element;
      expect(clients[0].noteLocalInput).not.toHaveBeenCalled();
      mouse(canvas, "pointermove", 100, 50, 0);
      await Promise.resolve();
      expect(sent).toHaveLength(1);
      expect(clients[0].noteLocalInput).toHaveBeenCalledTimes(1);
    });

    it("passes the low-latency QA switches from the URL only when present", () => {
      try {
        mountStage();
        expect(clients[0].options).not.toHaveProperty("lowLatencyGate");
        expect(clients[0].options).not.toHaveProperty("measureGpuLag");
        wrapper!.unmount();
        window.history.replaceState(null, "", "?lowLatencyGate=0&measureGpuLag=1");
        const before = clients.length;
        mountStage();
        expect(clients[before].options).toMatchObject({ lowLatencyGate: false, measureGpuLag: true });
        wrapper!.unmount();
        window.history.replaceState(null, "", "?lowLatencyGate=1");
        const third = clients.length;
        mountStage();
        expect(clients[third].options).toMatchObject({ lowLatencyGate: true });
        expect(clients[third].options).not.toHaveProperty("lowLatencyContext");
        wrapper!.unmount();
        window.history.replaceState(null, "", "?lowLatencyAlpha=0&lowLatencyBuffer=rgba16f");
        const fourth = clients.length;
        mountStage();
        expect(clients[fourth].options).toMatchObject({ lowLatencyContext: { alpha: false, drawingBuffer: "rgba16f" } });
        wrapper!.unmount();
        window.history.replaceState(null, "", "?lowLatencyAlpha=maybe&lowLatencyBuffer=rgb565");
        const fifth = clients.length;
        mountStage();
        expect(clients[fifth].options).not.toHaveProperty("lowLatencyContext");
      } finally {
        window.history.replaceState(null, "", "/");
      }
    });

    it("passes the streamed widget policy to touch input", () => {
      const sent: MirrorInputMessage[] = [];
      mirrorSettings.tapToFocus = true;
      mountDrawnStage({ sendInput: (m: MirrorInputMessage) => sent.push(m) });
      const fake = clients[0];
      fake.clientToGame = vi.fn((x, y) => ({ point: { x, y }, item: 7, drawn: { x, y } }));
      const policy = fake.options.extensions!.find((e) => e.id === "couchcoop.pointerTargets")!;
      policy.beforeDraw!({ query: {
        parent: () => null,
        meta: () => ({ id: 7, node: true, class: "NCard", groups: [], meta: {} })
      } } as never);
      const canvas = wrapper!.get('[data-testid="render-stream-canvas"]').element;
      for (const type of ["pointerdown", "pointerup"]) {
        const event = new MouseEvent(type, { bubbles: true, cancelable: true, clientX: 640, clientY: 360 });
        Object.defineProperty(event, "pointerType", { value: "touch" });
        Object.defineProperty(event, "pointerId", { value: 1 });
        canvas.dispatchEvent(event);
      }
      expect(sent).toEqual([{ kind: "hover", coordX: 640, coordY: 360 }]);
    });

    it("survives an access-generation change: the new sender gets it, a press held from before is retired silently", async () => {
      const oldSend: MirrorInputMessage[] = [];
      const newSend: MirrorInputMessage[] = [];
      mountDrawnStage({ sendInput: (m: MirrorInputMessage) => oldSend.push(m), accessGeneration: 1 });
      clients[0].clientToGame = vi.fn((x: number, y: number) => ({ point: { x: x * 2, y: y * 2 }, item: null, drawn: { x, y } }));
      const canvas = wrapper!.get('[data-testid="render-stream-canvas"]').element;
      mouse(canvas, "pointerdown", 10, 20, 1);
      mouse(canvas, "pointerup", 10, 20, 0);
      expect(oldSend).toEqual([
        { kind: "click", button: "left", pressed: true, coordX: 20, coordY: 40 },
        { kind: "click", button: "left", pressed: false, coordX: 20, coordY: 40 }
      ]);
      mouse(canvas, "pointerdown", 30, 40, 1); // still held when the generation changes

      await wrapper!.setProps({ accessGeneration: 2, sendInput: (m: MirrorInputMessage) => newSend.push(m) });
      expect(oldSend).toHaveLength(3); // retired without a release into the old generation
      expect(newSend).toEqual([]);
      mouse(canvas, "pointerup", 30, 40, 0); // the fresh channel never saw that press: nothing is owed
      expect(newSend).toEqual([]);

      mouse(canvas, "pointerdown", 50, 60, 1);
      mouse(canvas, "pointerup", 50, 60, 0);
      expect(newSend).toEqual([
        { kind: "click", button: "left", pressed: true, coordX: 100, coordY: 120 },
        { kind: "click", button: "left", pressed: false, coordX: 100, coordY: 120 }
      ]);
      expect(oldSend).toHaveLength(3);
      expect(clients).toHaveLength(1); // the client itself is untouched
    });

    it("cancels a pointer press when the revision changes and waits for the matching draw", async () => {
      const sent: MirrorInputMessage[] = [];
      mountStage({ negotiated: true, presentationEpoch: 1, presentationRevision: 3,
        sendInput: (message: MirrorInputMessage) => sent.push(message) });
      const current = clients[0];
      current.clientToGame = vi.fn((x, y) => ({ point: { x, y }, item: null, drawn: { x, y } }));
      current.emit({ kind: "streaming", firstFrame: true });
      const canvas = current.options.canvas;
      mouse(canvas, "pointerdown", 30, 40, 1);
      expect(sent).toMatchObject([{ kind: "click", pressed: true, presentationEpoch: 1, presentationRevision: 3 }]);
      sent.length = 0;

      await wrapper!.setProps({ presentationReady: false, presentationRevision: 4 });
      mouse(canvas, "pointermove", 35, 45, 1);
      expect(sent).toEqual([]);
      // The ready renderer state can identify the width before the descriptor updates.
      await wrapper!.setProps({ presentationReady: true, presentationWidth: 2340, presentationHeight: 1080 });
      mouse(canvas, "pointerdown", 40, 50, 1);
      expect(sent).toEqual([]);
      current.options.onPresentation?.([2340, 1080], "S4");
      await nextTick();

      mouse(canvas, "pointerup", 40, 50, 0);
      expect(sent).toEqual([]);
      mouse(canvas, "pointerdown", 50, 60, 1);
      mouse(canvas, "pointerup", 50, 60, 0);
      expect(sent).toMatchObject([
        { kind: "click", pressed: true, presentationEpoch: 1, presentationRevision: 4 },
        { kind: "click", pressed: false, presentationEpoch: 1, presentationRevision: 4 }
      ]);
      expect(clients).toHaveLength(1);
    });

    it.each([
      { revision: 3, sessionId: "S3", replacement: true },
      { revision: 2, sessionId: "S1", replacement: false }
    ])("waits for readiness and the drawn session $sessionId at the same width", async ({ revision, sessionId, replacement }) => {
      const sent: MirrorInputMessage[] = [];
      mountStage({ negotiated: true, presentationEpoch: 1, presentationRevision: 1, streamSessionId: "S1",
        sendInput: (message: MirrorInputMessage) => sent.push(message) });
      const current = clients[0];
      current.clientToGame = vi.fn((x, y) => ({ point: { x, y }, item: null, drawn: { x, y } }));
      current.emit({ kind: "streaming", firstFrame: true });
      current.options.onPresentation?.([1920, 1080], "S1");
      await nextTick();
      const click = () => {
        mouse(current.options.canvas, "pointerdown", 50, 60, 1);
        mouse(current.options.canvas, "pointerup", 50, 60, 0);
      };
      click();
      expect(sent).toHaveLength(2);
      sent.length = 0;

      if (replacement) {
        await wrapper!.setProps({ endpoint: { ...endpoint, presentation: [2340, 1080] },
          presentationRevision: 2, streamSessionId: "S2" });
        click();
        expect(sent).toEqual([]);
      }
      await wrapper!.setProps({ endpoint, presentationRevision: revision, presentationReady: false, streamSessionId: sessionId });
      click();
      expect(sent).toEqual([]);
      await wrapper!.setProps({ presentationReady: true });
      if (replacement) {
        click();
        expect(sent).toEqual([]);
        current.options.onPresentation?.([1920, 1080], sessionId);
        await nextTick();
      }
      click();
      expect(sent).toMatchObject([
        { kind: "click", pressed: true, presentationRevision: revision },
        { kind: "click", pressed: false, presentationRevision: revision }
      ]);
      expect(clients).toEqual([current]);
    });
  });

  // The keyboard and gamepad ride the stream path too, through the same GSW captures + adapter as MirrorView
  // (keyPadInput.ts), created and disposed with the client.
  describe("keyboard and gamepad", () => {
    type PadFrame = { connected: boolean; mapping: string; buttons: number[]; axes: number[] };
    let pads: PadFrame[] = [];
    const padWith = (down: number[] = []): PadFrame => ({
      connected: true, mapping: "standard", axes: [0, 0, 0, 0],
      buttons: Array.from({ length: 17 }, (_unused, i) => (down.includes(i) ? 1 : 0))
    });
    const key = (type: string, code: string) =>
      window.dispatchEvent(new KeyboardEvent(type, { code, key: code.replace(/^Key/, "").toLowerCase() }));
    const keys = (sent: MirrorInputMessage[]) =>
      sent.filter((m) => m.kind === "key").map((m) => `${m.key}:${m.pressed ? "down" : "up"}`);
    const padEdges = (sent: MirrorInputMessage[]) =>
      sent.filter((m) => m.kind === "pad").map((m) => `${m.input}:${m.pressed ? "down" : "up"}`);

    beforeEach(() => {
      pads = [];
      mirrorSettings.keyboard = true;
      mirrorSettings.gamepad = true;
      Object.defineProperty(navigator, "getGamepads", { configurable: true, value: () => pads });
    });

    afterEach(() => {
      delete (navigator as unknown as { getGamepads?: unknown }).getGamepads;
    });

    it("forwards key edges to sendInput, and stays deaf on a view-only stage", () => {
      const sent: MirrorInputMessage[] = [];
      mountStage({ sendInput: (m: MirrorInputMessage) => sent.push(m) });
      key("keydown", "KeyE");
      key("keyup", "KeyE");
      expect(sent).toEqual([]);
      clients[0].emit({ kind: "streaming", firstFrame: true });
      key("keydown", "KeyE");
      key("keydown", "ShiftLeft"); // not a code the host's key map names
      key("keyup", "KeyE");
      expect(sent).toEqual([
        { kind: "key", key: "KeyE", pressed: true },
        { kind: "key", key: "KeyE", pressed: false }
      ]);
      wrapper!.unmount();
      wrapper = null;

      mountStage();
      expect(() => key("keydown", "KeyE")).not.toThrow();
    });

    it("opens the client's ungated window on every key message it sends, not on ignored keys", () => {
      const sent: MirrorInputMessage[] = [];
      mountDrawnStage({ sendInput: (m: MirrorInputMessage) => sent.push(m) });
      key("keydown", "ShiftLeft");
      expect(clients[0].noteLocalInput).not.toHaveBeenCalled();
      key("keydown", "KeyE");
      key("keyup", "KeyE");
      expect(sent).toHaveLength(2);
      expect(clients[0].noteLocalInput).toHaveBeenCalledTimes(2);
    });

    it("draws with input disabled, then enables input without replacing the client", async () => {
      vi.useFakeTimers();
      const sent: MirrorInputMessage[] = [];
      pads = [padWith()];
      mountStage({ sendInput: (m: MirrorInputMessage) => sent.push(m), inputEnabled: false });
      key("keydown", "KeyE");
      key("keyup", "KeyE");
      pads = [padWith([0])];
      await vi.advanceTimersByTimeAsync(50);
      expect(sent).toEqual([]);
      clients[0].emit({ kind: "streaming", firstFrame: true });
      expect(wrapper!.emitted("first-frame")).toHaveLength(1);
      await wrapper!.setProps({ inputEnabled: true });
      await vi.advanceTimersByTimeAsync(50);
      expect(sent).toEqual([]); // a pad held during the handover is neutralized
      key("keydown", "KeyE");
      key("keyup", "KeyE");
      expect(keys(sent)).toEqual(["KeyE:down", "KeyE:up"]);
      pads = [padWith()];
      await vi.advanceTimersByTimeAsync(50);
      pads = [padWith([0])];
      await vi.advanceTimersByTimeAsync(50);
      expect(padEdges(sent)).toEqual(["faceSouth:down"]);
      expect(clients).toHaveLength(1);
      expect(clients[0].disposed).toBe(false);
      await wrapper!.setProps({ inputEnabled: false });
      const count = sent.length;
      key("keydown", "KeyA");
      expect(sent).toHaveLength(count);
      expect(padEdges(sent)).toEqual(["faceSouth:down"]);
    });

    it("retires held keys silently on a presentation replacement", async () => {
      vi.useFakeTimers();
      const sent: MirrorInputMessage[] = [];
      mountDrawnStage({ sendInput: (m: MirrorInputMessage) => sent.push(m) });
      key("keydown", "KeyA");
      setVisibility("hidden");
      expect(keys(sent)).toEqual(["KeyA:down", "KeyA:up"]);
      await vi.advanceTimersByTimeAsync(60_000); // the hidden dispose
      setVisibility("visible");
      await nextTick();
      expect(clients).toHaveLength(2);
      clients[1].emit({ kind: "streaming", firstFrame: true });
      sent.length = 0;

      key("keydown", "KeyD");
      await wrapper!.setProps({ endpoint: { ...endpoint, url: "ws://127.0.0.1:10/render-stream", presentation: [2340, 1080] } });
      await nextTick();
      await nextTick();
      expect(clients).toHaveLength(3);
      expect(keys(sent)).toEqual(["KeyD:down"]);
      key("keyup", "KeyD"); // the new capture never latched it: no second release
      clients[2].emit({ kind: "streaming", firstFrame: true });
      key("keydown", "KeyW");
      expect(keys(sent)).toEqual(["KeyD:down", "KeyW:down"]);

      wrapper!.unmount();
      wrapper = null;
      expect(keys(sent)).toEqual(["KeyD:down", "KeyW:down"]);
      key("keydown", "KeyE");
      expect(sent).toHaveLength(2);
    });

    it("releases what is held when a setting goes off, and listens again when it comes back", async () => {
      const sent: MirrorInputMessage[] = [];
      mountDrawnStage({ sendInput: (m: MirrorInputMessage) => sent.push(m) });
      key("keydown", "KeyE");
      mirrorSettings.keyboard = false;
      await nextTick();
      expect(keys(sent)).toEqual(["KeyE:down", "KeyE:up"]);
      key("keydown", "KeyE");
      expect(sent).toHaveLength(2);
      mirrorSettings.keyboard = true;
      await nextTick();
      key("keydown", "KeyE");
      expect(keys(sent)).toEqual(["KeyE:down", "KeyE:up", "KeyE:down"]);
    });

    it("sends pad edges, and a new access generation retires the pair silently and neutralizes a held pad", async () => {
      vi.useFakeTimers();
      const oldSend: MirrorInputMessage[] = [];
      const newSend: MirrorInputMessage[] = [];
      pads = [padWith()];
      mountDrawnStage({ sendInput: (m: MirrorInputMessage) => oldSend.push(m), accessGeneration: 1 });
      await vi.advanceTimersByTimeAsync(50);
      pads = [padWith([0])];
      await vi.advanceTimersByTimeAsync(50);
      key("keydown", "KeyA");
      expect(padEdges(oldSend)).toEqual(["faceSouth:down"]);
      expect(keys(oldSend)).toEqual(["KeyA:down"]);

      await wrapper!.setProps({ accessGeneration: 2, sendInput: (m: MirrorInputMessage) => newSend.push(m) });
      await vi.advanceTimersByTimeAsync(50);
      // Retired without a word (no release edges into either generation), and the button still held from before
      // the resume is not pressed into the resumed game.
      expect(oldSend).toHaveLength(2);
      expect(newSend).toEqual([]);
      pads = [padWith()];
      await vi.advanceTimersByTimeAsync(50);
      pads = [padWith([0])];
      await vi.advanceTimersByTimeAsync(50);
      expect(padEdges(newSend)).toEqual(["faceSouth:down"]);
      expect(clients).toHaveLength(1); // the client itself is untouched
    });

    it("gates keys and pads when the resized frame draws before the revision arrives", async () => {
      vi.useFakeTimers();
      const sent: MirrorInputMessage[] = [];
      pads = [padWith()];
      mountStage({ negotiated: true, presentationEpoch: 1, presentationRevision: 3,
        sendInput: (message: MirrorInputMessage) => sent.push(message) });
      const current = clients[0];
      current.emit({ kind: "streaming", firstFrame: true });
      key("keydown", "KeyE");
      expect(sent).toMatchObject([{ kind: "key", pressed: true, presentationRevision: 3 }]);
      sent.length = 0;

      current.options.onPresentation?.([2340, 1080], "S4");
      await nextTick();
      key("keyup", "KeyE");
      key("keydown", "KeyQ");
      key("keyup", "KeyQ");
      pads = [padWith([0])];
      await vi.advanceTimersByTimeAsync(50);
      expect(sent).toEqual([]);

      await wrapper!.setProps({ endpoint: { ...endpoint, presentation: [2340, 1080] }, presentationRevision: 4 });
      await vi.advanceTimersByTimeAsync(50);
      expect(sent).toEqual([]);
      key("keydown", "KeyE");
      key("keyup", "KeyE");
      pads = [padWith()];
      await vi.advanceTimersByTimeAsync(50);
      pads = [padWith([0])];
      await vi.advanceTimersByTimeAsync(50);
      expect(sent).toMatchObject([
        { kind: "key", pressed: true, presentationEpoch: 1, presentationRevision: 4 },
        { kind: "key", pressed: false, presentationEpoch: 1, presentationRevision: 4 },
        { kind: "pad", input: "faceSouth", pressed: true, presentationEpoch: 1, presentationRevision: 4 }
      ]);
      expect(clients).toHaveLength(1);
    });
  });
});


describe("stream hand-raise button", () => {
  let now = 10_000;
  beforeEach(() => {
    __resetHandRaiseUiForTest();
    now = 10_000;
    vi.spyOn(performance, "now").mockImplementation(() => now);
    vi.spyOn(HTMLCanvasElement.prototype, "getBoundingClientRect").mockImplementation(() => new DOMRect(60, 27, 1170, 540));
    vi.stubGlobal("Image", class {
      decoding = "";
      src = "";
      decode() { return Promise.resolve(); }
      addEventListener() {}
      removeEventListener() {}
    });
  });
  afterEach(() => {
    __resetHandRaiseUiForTest();
    __resetStageFitForTest();
    clearStoredMirrorSettings();
    vi.unstubAllGlobals();
  });

  function pointer(type: string, id = 1) {
    const event = new Event(type, { bubbles: true, cancelable: true });
    Object.defineProperties(event, {
      pointerId: { value: id }, pointerType: { value: "touch" }, isPrimary: { value: true }, button: { value: 0 }
    });
    wrapper!.get('[data-testid="mirror-hand-raise-button"]').element.dispatchEvent(event);
  }

  // Vue may write the filter through its WebKit alias.
  function stageFilter(stage: HTMLElement): string {
    return stage.style.filter || stage.style.getPropertyValue("-webkit-filter");
  }

  function handFrame(overlay?: keyof typeof handCoverScreens) {
    const fake = clients[0];
    const presence = fake.options.extensions!.find((e) => e.id === "couchcoop.handRaiseChrome")!;
    const raise = fake.options.extensions!.find((e) => e.id === "couchcoop.raisedHand")!;
    const rows: ItemMeta[] = [
      { id: 1, node: true, groups: [RS_GROUP_HAND_ROOT], meta: {} },
      { id: 2, node: true, groups: [RS_GROUP_HAND_CONTAINER], meta: {} },
      { id: 3, node: true, groups: [RS_GROUP_HAND_HOLDER], meta: {} }
    ];
    if (overlay) rows.push({ id: 90, node: true, groups: [RS_GROUP_HAND_COVER], meta: {}, path: overlay });
    for (const e of [presence, raise]) e.onItemMeta!({ form: "full", items: rows });
    let visible = true;
    let covered = false;
    let overlayVisible = true;
    const query: ItemQuery = {
      parent: (id) => id === 3 ? 2 : id === 2 ? 1 : null,
      children: () => new Uint32Array(),
      transform: (id) => [1, 0, 0, 1, 0, id === 3 ? 941 : 1000],
      rect: (id) => id === 90 ? { x: 0, y: 0, w: 300, h: 200 } : { x: 400, y: 900, w: 100, h: 120 },
      controlRect: () => null, subtreeRect: () => null, visible: (id) => id === 90 ? overlayVisible : visible,
      meta: (id) => rows.find((row) => row.id === id) ?? null, hitTest: () => covered ? 99 : 3
    };
    const offsets = new Map<number, number>();
    const overrides: OverrideTable = {
      translate: (id, _x, y) => { offsets.set(id, y); },
      clear: (id) => { offsets.delete(id); },
      set: vi.fn(), scaleAbout: vi.fn(), setGlobal: vi.fn(), freeze: vi.fn(), cache: vi.fn(), invalidateStatic: vi.fn(() => false), clearAll: vi.fn(),
      get: () => null, effective: () => [1, 0, 0, 1, 0, 0], size: 0
    };
    const frame: ExtensionFrame = { seq: 1, now, query, overrides, requestRedraw: vi.fn() };
    return { presence, raise, frame, offsets, hide() { visible = false; }, cover(value: boolean) { covered = value; },
      hideOverlay() { overlayVisible = false; } };
  }

  // The seat's tagger tests read the same cases, so these roots must actually receive the cover group.
  it.each(Object.keys(handCoverScreens) as (keyof typeof handCoverScreens)[])("keeps hand chrome visible, dimmed and input-less under %s even when the holder centre is uncovered", async (overlay) => {
    const sent: MirrorInputMessage[] = [];
    mountDrawnStage({ sendInput: (m: MirrorInputMessage) => sent.push(m) });
    const h = handFrame(overlay);
    h.presence.beforeDraw!(h.frame);
    await flushPromises();
    const button = () => wrapper!.get('[data-testid="mirror-hand-raise-button"]');
    const stage = () => wrapper!.get('[data-testid="render-stream-hand-raise-stage"]').element as HTMLElement;
    expect(button().classes()).toContain("mirror-hand-raise--blocked");
    expect((button().element as HTMLElement).style.pointerEvents).toBe("none");
    expect(stage().style.zIndex).toBe("1");
    expect(stageFilter(stage())).toBe("brightness(0.15)");
    const chrome = wrapper!.get('[data-testid="mirror-hand-raise-chrome"]').element as HTMLElement;
    expect(stage().contains(chrome)).toBe(true);
    expect(chrome.style.visibility).toBe("");
    expect(chrome.style.display).toBe("");
    expect(chrome.style.pointerEvents).toBe("none");
    pointer("pointerdown");
    now += 100;
    pointer("pointerup");
    expect(mirrorSettings.raiseHandCards).toBe(false);
    expect(handRaiseUi.pressOverride).toBeNull();

    // The non-interactive chrome leaves the same canvas input path available at the HUD slot.
    clients[0].clientToGame = vi.fn((x: number, y: number) => ({ point: { x, y }, item: null, drawn: { x, y } }));
    for (const [type, buttons] of [["pointerdown", 1], ["pointerup", 0]] as const) {
      const event = new MouseEvent(type, { bubbles: true, cancelable: true, clientX: 1130, clientY: 542, buttons });
      Object.defineProperties(event, { pointerType: { value: "mouse" }, pointerId: { value: 1 } });
      wrapper!.get("canvas").element.dispatchEvent(event);
    }
    expect(sent.map(({ kind, pressed, coordX, coordY }) => [kind, pressed, coordX, coordY]))
      .toEqual([["click", true, 1130, 542], ["click", false, 1130, 542]]);
    h.hideOverlay();
    h.presence.beforeDraw!({ ...h.frame, seq: 2 });
    await nextTick();
    expect(button().classes()).not.toContain("mirror-hand-raise--blocked");
    expect(stage().style.zIndex).toBe("1");
    expect(stageFilter(stage())).toBe("");
    expect((button().element as HTMLElement).style.pointerEvents).toBe("auto");
    pointer("pointerdown");
    now += 100;
    pointer("pointerup");
    expect(mirrorSettings.raiseHandCards).toBe(true);
  });

  it.each([1920, 2340])("anchors the shared button to a %i-wide picture, and hides it without a visible combat hand", async (width) => {
    // A previous mirror can leave display-layout state behind; stream chrome remains in design pixels.
    activateDisplayLayout(true);
    setLayoutScale(0.4);
    mountStage({ endpoint: { ...endpoint, presentation: [width, 1080] }, sendInput: vi.fn() });
    expect(wrapper!.find('[data-testid="mirror-hand-raise-button"]').exists()).toBe(false);
    const h = handFrame();
    h.presence.beforeDraw!(h.frame);
    await flushPromises();
    const button = wrapper!.get('[data-testid="mirror-hand-raise-button"]').element as HTMLElement;
    const stage = wrapper!.get('[data-testid="render-stream-hand-raise-stage"]').element as HTMLElement;
    const chrome = wrapper!.get('[data-testid="mirror-hand-raise-chrome"]').element as HTMLElement;
    expect(stage.style.left).toBe("60px");
    expect(stage.style.top).toBe("27px");
    expect(stage.style.width).toBe("2340px");
    expect(stage.style.height).toBe("1080px");
    expect(stage.style.transform).toBe("scale(0.5)");
    expect(parseFloat(button.style.right)).toBeCloseTo(145 + 2 * 109 / 170);
    expect(parseFloat(button.style.bottom)).toBeCloseTo(7 + 5 * 109 / 148);
    expect(chrome.style.right).toBe(button.style.right);
    expect(chrome.style.bottom).toBe(button.style.bottom);
    expect(chrome.style.transform).toBe("");
    expect(stage.contains(chrome)).toBe(true);
    expect(button.style.pointerEvents).toBe("auto");
    expect(stage.style.zIndex).toBe("1");
    expect(stageFilter(stage)).toBe("");
    h.hide();
    h.presence.beforeDraw!({ ...h.frame, seq: 2 });
    await nextTick();
    expect(wrapper!.find('[data-testid="mirror-hand-raise-button"]').exists()).toBe(false);
  });

  it("blocks and dims the button under game overlays, cancelling a hold without saving", async () => {
    mountStage({ sendInput: vi.fn() });
    const h = handFrame();
    h.presence.beforeDraw!(h.frame);
    await flushPromises();
    pointer("pointerdown");
    expect(handRaiseUi.pressOverride).toBe(true);
    h.cover(true);
    h.presence.beforeDraw!({ ...h.frame, seq: 2 });
    await nextTick();
    const button = () => wrapper!.get('[data-testid="mirror-hand-raise-button"]');
    const stage = () => wrapper!.get('[data-testid="render-stream-hand-raise-stage"]').element as HTMLElement;
    expect(button().classes()).toContain("mirror-hand-raise--blocked");
    expect(stage().style.zIndex).toBe("1");
    expect(stageFilter(stage())).toBe("brightness(0.15)");
    expect(handRaiseUi.pressOverride).toBeNull();
    pointer("pointerup");
    pointer("pointerdown");
    now += 100;
    pointer("pointerup");
    expect(handRaiseUi.pressOverride).toBeNull();
    expect(mirrorSettings.raiseHandCards).toBe(false);
    h.cover(false);
    h.presence.beforeDraw!({ ...h.frame, seq: null });
    await nextTick();
    expect(stage().style.zIndex).toBe("1");
    expect(stageFilter(stage())).toBe("brightness(0.15)");
    h.presence.beforeDraw!({ ...h.frame, seq: 3 });
    await nextTick();
    expect(button().classes()).not.toContain("mirror-hand-raise--blocked");
    expect(stage().style.zIndex).toBe("1");
    expect(stageFilter(stage())).toBe("");
    expect((button().element as HTMLElement).style.pointerEvents).toBe("auto");
    pointer("pointerdown");
    now += 100;
    pointer("pointerup");
    expect(mirrorSettings.raiseHandCards).toBe(true);
    expect(clients).toHaveLength(1);
  });

  it.each([false, true])("tap at 400ms persists (the old renderer's threshold), a 401ms hold restores, and cancellation retires the override (saved=%s)", async (saved) => {
    mirrorSettings.raiseHandCards = saved;
    const sent: MirrorInputMessage[] = [];
    mountStage({ sendInput: (m: MirrorInputMessage) => sent.push(m) });
    const h = handFrame();
    h.presence.beforeDraw!(h.frame);
    await flushPromises();
    pointer("pointerdown");
    h.raise.beforeDraw!(h.frame);
    expect(h.offsets.get(3) ?? 0).toBe(saved ? 0 : -119);
    expect(mirrorSettings.raiseHandCards).toBe(saved);
    now += 400;
    pointer("pointerup");
    expect(mirrorSettings.raiseHandCards).toBe(!saved);
    expect(handRaiseUi.pressOverride).toBeNull();
    pointer("pointerdown");
    h.raise.beforeDraw!(h.frame);
    expect(h.offsets.get(3) ?? 0).toBe(saved ? -119 : 0);
    now += 401;
    pointer("pointerup");
    h.raise.beforeDraw!(h.frame);
    expect(h.offsets.get(3) ?? 0).toBe(saved ? 0 : -119);
    expect(mirrorSettings.raiseHandCards).toBe(!saved);
    pointer("pointerdown");
    pointer("pointercancel");
    expect(handRaiseUi.pressOverride).toBeNull();
    expect(mirrorSettings.raiseHandCards).toBe(!saved);
    pointer("pointerdown");
    await wrapper!.setProps({ inputEnabled: false });
    expect(handRaiseUi.pressOverride).toBeNull();
    expect(wrapper!.find('[data-testid="mirror-hand-raise-button"]').exists()).toBe(false);
    expect(sent).toEqual([]);
    expect(clients).toHaveLength(1);
    expect(clients[0].disposed).toBe(false);
  });
});

describe("presentation replacement", () => {
  it("waits for the current client's frame when input is enabled before it draws", async () => {
    const sent: MirrorInputMessage[] = [];
    mountStage({ presentationEpoch: 7, inputEnabled: false,
      sendInput: (m: MirrorInputMessage) => sent.push(m) });
    const press = () => {
      window.dispatchEvent(new KeyboardEvent("keydown", { code: "KeyQ" }));
      window.dispatchEvent(new KeyboardEvent("keyup", { code: "KeyQ" }));
    };
    await wrapper!.setProps({ inputEnabled: true });
    press();
    expect(sent).toEqual([]);

    clients[0].emit({ kind: "streaming", firstFrame: true });
    press();
    expect(sent).toMatchObject([
      { kind: "key", key: "KeyQ", pressed: true, presentationEpoch: 7 },
      { kind: "key", key: "KeyQ", pressed: false, presentationEpoch: 7 }
    ]);
  });

  it("stamps displayed epochs and silently retires held input on replacement", async () => {
    const sent: MirrorInputMessage[] = [];
    mountStage({ presentationEpoch: 3, sendInput: (m: MirrorInputMessage) => sent.push(m) });
    const key = (type: string, code = "KeyE") => window.dispatchEvent(new KeyboardEvent(type, { code }));
    key("keydown");
    expect(sent).toEqual([]);
    clients[0].emit({ kind: "streaming", firstFrame: true });
    key("keydown");
    expect(sent).toMatchObject([{ kind: "key", key: "KeyE", pressed: true, presentationEpoch: 3 }]);
    sent.length = 0;
    await wrapper!.setProps({ presentationEpoch: 4 });
    await nextTick();
    key("keyup");
    expect(sent).toEqual([]);
    clients[1].emit({ kind: "streaming", firstFrame: true });
    key("keydown", "KeyQ");
    key("keyup", "KeyQ");
    expect(sent).toMatchObject([
      { kind: "key", key: "KeyQ", pressed: true, presentationEpoch: 4 },
      { kind: "key", key: "KeyQ", pressed: false, presentationEpoch: 4 }
    ]);
  });

  it("reports a first frame for each client and ignores retired status callbacks", async () => {
    mountStage({ presentationEpoch: 1 });
    clients[0].emit({ kind: "streaming", firstFrame: true });
    expect(wrapper!.emitted("first-frame")).toHaveLength(1);
    await wrapper!.setProps({ presentationEpoch: 2 });
    await nextTick();
    expect(clients).toHaveLength(2);
    expect(clients[1].options.canvas).not.toBe(clients[0].options.canvas);
    clients[0].emit({ kind: "streaming", firstFrame: true });
    clients[0].emit({ kind: "ended" });
    expect(wrapper!.emitted("failed")).toBeUndefined();
    expect(wrapper!.emitted("first-frame")).toHaveLength(1);
    clients[1].emit({ kind: "streaming", firstFrame: true });
    expect(wrapper!.emitted("first-frame")).toHaveLength(2);
  });

  it.each([
    { presentation: [2340, 1080] as [number, number] },
    { webTransport: { url: "https://localhost:9/render-stream", certificateHashes: ["a".repeat(64)] } }
  ])("requires refreshed credentials after unauthorized (%j)", async (change) => {
    mountStage();
    clients[0].emit({ kind: "failed", reason: "live-connect-failed", detail: "unauthorized" });
    await wrapper!.setProps({ endpoint: { ...endpoint, ...change } });
    expect(clients).toHaveLength(1);
    expect(wrapper!.emitted("failed")).toEqual([["live-connect-failed: unauthorized"]]);
  });
});

describe("tunnel render-stream transport", () => {
  it("passes a transport for stream control, binary records and SW-prefixed resource reads", async () => {
    const base = `${location.origin}/~h/abcdefghijklmnopqrstuv`;
    let socket!: WebSocket;
    const sent: string[] = [];
    const close = vi.fn();
    const Socket = class {
      static OPEN = 1;
      readyState = 1;
      binaryType = "blob";
      onopen: WebSocket["onopen"] = null;
      onmessage: WebSocket["onmessage"] = null;
      onclose: WebSocket["onclose"] = null;
      onerror: WebSocket["onerror"] = null;
      constructor(readonly url: string, readonly protocols: string[]) { socket = this as unknown as WebSocket; }
      send(text: string) { sent.push(text); }
      close = close;
    } as unknown as typeof WebSocket;
    const fetcher = vi.fn(async () => new Response(new Uint8Array([1, 2, 3]), { headers: { "content-length": "3" } }));
    globalThis.__couchCoopTunnel = { WebSocket: Socket, fetch: fetcher, closed: new Promise(() => {}) };
    try {
      mountStage();
      await nextTick();
      const factory = clients[0]!.options.transport;
      expect(factory).toBeTypeOf("function");
      const on = { open: vi.fn(), message: vi.fn(), close: vi.fn() };
      const transport = factory!({ ...endpoint, url: `${base.replace(/^http/, "ws")}/render-stream/seat`, resourceBase: base }, "render-stream.24", on);
      expect(socket.url).toBe(`${base.replace(/^http/, "ws")}/render-stream/seat`);
      socket.onopen?.call(socket, new Event("open"));
      expect(on.open).toHaveBeenCalledOnce();
      const binary = new Uint8Array([7]).buffer;
      socket.onmessage?.call(socket, new MessageEvent("message", { data: binary }));
      expect(on.message).toHaveBeenCalledWith(binary);
      transport.send("hello");
      expect(sent).toEqual(["hello"]);
      const signal = new AbortController().signal;
      const response = await transport.fetchResource("/res/card", { token: "pin", signal, stream: true });
      expect(fetcher).toHaveBeenCalledWith(`${base}/res/card`, { headers: { Authorization: "Bearer pin" }, signal, cache: "default", credentials: "omit" });
      expect(response.status).toBe(200);
      expect(response.stream).toBeInstanceOf(ReadableStream);
      expect(response.sizeHint).toBe(3);
      transport.close(1000, "done");
      expect(close).toHaveBeenCalledWith(1000, "done");
      socket.onclose?.call(socket, new CloseEvent("close", { code: 1006 }));
      expect(on.close).toHaveBeenCalledWith(1006, "");
    } finally { delete globalThis.__couchCoopTunnel; }
  });

  it("leaves direct transport selection unchanged without a tunnel", async () => {
    mountStage();
    await nextTick();
    expect(clients[0]!.options.transport).toBeUndefined();
  });
});
