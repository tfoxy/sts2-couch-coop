import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";

import { MAP_LIMIT_HI, MAP_LIMIT_LO } from "@/mirror/eagerScroll";
import {
  activeStageBackend,
  createMirrorRendererFor,
  requestedStageBackend,
  setComparisonStageBackend,
  __setStageBackendForTest,
  type StageBackend
} from "@/mirror/rendererFactory";
import {
  applySceneDelta,
  createMirrorState,
  parseSceneDelta,
  type MirrorState
} from "@/mirror/sceneTree";
import { HAND_RAISE_PX } from "@/mirror/mirrorRenderer";
import { mirrorSettings } from "@/mirror/mirrorSettings";
import type { MirrorRenderer } from "@/mirror/mirrorRenderer";
import { createDrawnQuadReader, measure2dStub, setStageSubmissionObserver } from "./syncStageExecutor";

// The canvas stage's GPU executor is the Rust/WASM engine, which jsdom cannot load; everything above it is real.
vi.mock("@/mirror/renderer/stage/createRustDrawListExecutor", async () => ({
  createRustDrawListExecutor: (await import("./syncStageExecutor")).syncStageExecutor
}));

// THE PUBLIC CANVAS STAGE, through the factory a viewer reaches it by. `?stage=canvas` builds the Rust stage
// (`createRustMirrorRenderer`); only its draw executor is swapped for `syncStageExecutor`, which presents every
// submission at once. What is asserted here is the contract the stage's own runtimes keep above the executor: the
// factory mapping, the frame's hint and accumulator handling, the retained method table, eager scroll, confirm tap,
// tween arming in rendered space, the cosmetic offsets and the readable-hand glide. Drawn positions are read off the
// draw list the stage admitted (`createDrawnQuadReader`), so each fixture node that is read gives itself a distinct fill.

// A stage laid out at its DESIGN box, rendered at `scale` by the stage's own CSS transform. `clientWidth/Height`
// are the layout box (transform-blind, as in a real browser) and `getBoundingClientRect` the rendered one — the
// ratio between them is exactly what the backend measures the stage's scale from.
function stageAt(designW: number, designH: number, scale: number): HTMLElement {
  const stage = document.createElement("div");
  document.body.appendChild(stage);
  Object.defineProperty(stage, "clientWidth", { configurable: true, value: designW });
  Object.defineProperty(stage, "clientHeight", { configurable: true, value: designH });
  stage.getBoundingClientRect = () =>
    ({ left: 0, top: 0, width: designW * scale, height: designH * scale }) as DOMRect;
  return stage;
}

/** A separate canvas host (the letterbox's fitted box), laid out at (0, 0). */
function hostAt(fittedW: number, fittedH: number): HTMLElement {
  const host = document.createElement("div");
  document.body.appendChild(host);
  Object.defineProperty(host, "clientWidth", { configurable: true, value: fittedW });
  Object.defineProperty(host, "clientHeight", { configurable: true, value: fittedH });
  host.getBoundingClientRect = () => ({ left: 0, top: 0, width: fittedW, height: fittedH }) as DOMRect;
  return host;
}

function defsEl(): SVGElement {
  const svg = document.createElementNS("http://www.w3.org/2000/svg", "svg");
  const defs = document.createElementNS("http://www.w3.org/2000/svg", "defs");
  svg.appendChild(defs);
  document.body.appendChild(svg);
  return defs;
}

/** The stage measures native text through a 2D context, which jsdom does not implement. */
function stubCanvasContext(): void {
  vi.spyOn(HTMLCanvasElement.prototype, "getContext").mockImplementation(function (kind: string) {
    return kind === "2d" ? (measure2dStub as unknown as RenderingContext) : null;
  } as typeof HTMLCanvasElement.prototype.getContext);
}

// jsdom has no ResizeObserver: capture the observed targets and let a test deliver the callback itself.
function stubResizeObserver(): { targets: Element[]; fire: () => void } {
  const state: { targets: Element[]; fire: () => void } = { targets: [], fire: () => {} };
  vi.stubGlobal(
    "ResizeObserver",
    class {
      constructor(callback: () => void) {
        state.fire = callback;
      }
      observe(target: Element): void {
        state.targets.push(target);
      }
      disconnect(): void {}
      unobserve(): void {}
    }
  );
  return state;
}

/** A hand-driven rAF: nothing runs until a test calls `flush()`, so the animation loop is deterministic. */
function stubRaf(): { pending: number; flush: () => number } {
  const queue: (FrameRequestCallback | null)[] = [];
  vi.stubGlobal("requestAnimationFrame", (cb: FrameRequestCallback) => {
    queue.push(cb);
    return queue.length;
  });
  // Real cancellation, because the M3 scheduler's contract includes what it does NOT cancel: a spec that could
  // not tell a dropped rAF from a live one would pass whether or not the "never cancel a pending rAF" rule holds.
  vi.stubGlobal("cancelAnimationFrame", (handle: number) => {
    if (handle >= 1 && handle <= queue.length) {
      queue[handle - 1] = null;
    }
  });
  return {
    get pending() {
      return queue.filter((cb) => cb !== null).length;
    },
    flush() {
      const ran = queue.splice(0, queue.length).filter((cb): cb is FrameRequestCallback => cb !== null);
      for (const cb of ran) {
        cb(performance.now());
      }
      return ran.length;
    }
  };
}

/**
 * A hand-driven `setTimeout`, so the M3 PARK is observable: which delay it was armed for, whether a re-arm
 * cancelled it, and what happens when it elapses. Nothing fires until a test calls `fire()`.
 *
 * Only the two-argument `setTimeout(fn, ms)` shape the renderer uses is modelled; a cancelled entry is nulled in
 * place so the handles stay stable (the renderer holds one across a re-arm).
 */
function stubTimers(): {
  pending: number;
  delays: number[];
  fire: () => number;
} {
  const queue: Array<{ fn: () => void; delay: number } | null> = [];
  vi.stubGlobal("setTimeout", (fn: () => void, delay?: number) => {
    queue.push({ fn, delay: delay ?? 0 });
    return queue.length;
  });
  vi.stubGlobal("clearTimeout", (handle: number) => {
    if (handle >= 1 && handle <= queue.length) {
      queue[handle - 1] = null;
    }
  });
  return {
    get pending() {
      return queue.filter((e) => e !== null).length;
    },
    /** The delays of the parks still in flight, in arm order. */
    get delays() {
      return queue.filter((e): e is { fn: () => void; delay: number } => e !== null).map((e) => e.delay);
    },
    fire() {
      const live = queue.splice(0, queue.length).filter((e): e is { fn: () => void; delay: number } => e !== null);
      for (const entry of live) {
        entry.fn();
      }
      return live.length;
    }
  };
}

function canvasIn(stage: HTMLElement): HTMLCanvasElement | null {
  return stage.querySelector<HTMLCanvasElement>("canvas.mirror-rust-stage");
}

/** Select the public canvas stage, as the viewer's stage setting does. */
function selectCanvasStage(): void {
  setComparisonStageBackend("canvas");
}

/**
 * Read drawn positions off every stage built from here on (see the header). `rustFast=0` keeps every frame a full
 * admission, so the admitted list is the frame's whole picture; the retained-patch lane that otherwise re-poses
 * it is held to that same picture by `rustFastParity.spec`.
 */
function watchDrawnQuads(): ReturnType<typeof createDrawnQuadReader> {
  window.history.replaceState(null, "", "/?rustFast=0");
  const reader = createDrawnQuadReader();
  setStageSubmissionObserver(reader.observer);
  return reader;
}

// --- scene fixtures ----------------------------------------------------------------------------------------

interface NodeSpec {
  id: string;
  parentId?: string | null;
  name?: string;
  nodeType?: string;
  x?: number;
  y?: number;
  w?: number;
  h?: number;
  visible?: boolean;
  fillColor?: { r: number; g: number; b: number; a: number };
  text?: string;
  /** The label's own face, as a `res://` path — the wire shape `normalizeFont` reads. */
  font?: string;
  /** A `[b]` role face: Godot swaps to a different FILE rather than synthesising, so it needs its own. */
  richBoldFont?: string;
  richText?: boolean;
  mouseFilter?: number;
  /** The Godot anchor pair. 0/1 STRETCHES on a widened stage; 0/0 on a full-frame box RE-CENTRES instead. */
  anchorLeft?: number;
  anchorRight?: number;
  sceneFilePath?: string;
  textureUrl?: string;
  opacity?: number;
  /** A particle emitter's wire spec. Its own box is 0x0 — a gsw canvas grows around it. */
  particleSpec?: Record<string, unknown>;
  /** A material's resource path. A `GpuParticles2D`'s material IS a ShaderMaterial, so an emitter carries one. */
  shader?: string;
  /** A `SpineSprite`'s static block + the volatile track fields the clip client keys and plays off. */
  spine?: { sceneResPath: string; nodePath?: string };
  spineCurrentAnim?: string;
  spineTrackTime?: number;
  spineLooping?: boolean;
  spinePaused?: boolean;
  /** Producer-owned decorative loop token; the canvas scheduler samples it locally. */
  pinnedLoopAnim?: string;
}

function wireNode(spec: NodeSpec): Record<string, unknown> {
  const out: Record<string, unknown> = {
    id: spec.id,
    parentId: spec.parentId ?? null,
    name: spec.name ?? spec.id,
    nodeType: spec.nodeType ?? "Control",
    transform: { xAxis: { x: 1, y: 0 }, yAxis: { x: 0, y: 1 }, origin: { x: spec.x ?? 0, y: spec.y ?? 0 } },
    localRect: { position: { x: 0, y: 0 }, size: { x: spec.w ?? 200, y: spec.h ?? 100 } },
    visible: spec.visible !== false
  };
  if (spec.fillColor) out.fillColor = spec.fillColor;
  if (spec.text) out.text = { text: spec.text };
  if (spec.font) out.font = { resourcePath: spec.font };
  if (spec.richBoldFont) out.richBoldFont = { resourcePath: spec.richBoldFont };
  if (spec.richText) out.richText = true;
  if (spec.mouseFilter != null) out.mouseFilter = spec.mouseFilter;
  if (spec.anchorLeft != null) out.anchorLeft = spec.anchorLeft;
  if (spec.anchorRight != null) out.anchorRight = spec.anchorRight;
  if (spec.sceneFilePath) out.sceneFilePath = spec.sceneFilePath;
  // The wire spells a texture as `texture: { resourcePath }`, which the parser maps to the host's `/res/` route.
  if (spec.textureUrl) out.texture = { resourcePath: spec.textureUrl };
  if (spec.opacity != null) out.opacity = spec.opacity;
  if (spec.particleSpec) out.particleSpec = spec.particleSpec;
  if (spec.shader) out.shader = { resourcePath: spec.shader };
  if (spec.spine) out.spine = { sceneResPath: spec.spine.sceneResPath, nodePath: spec.spine.nodePath ?? "Sprite" };
  if (spec.spineCurrentAnim) out.spineCurrentAnim = spec.spineCurrentAnim;
  if (spec.spineTrackTime != null) out.spineTrackTime = spec.spineTrackTime;
  if (spec.spineLooping != null) out.spineLooping = spec.spineLooping;
  if (spec.spinePaused != null) out.spinePaused = spec.spinePaused;
  if (spec.pinnedLoopAnim) out.pinnedLoopAnim = spec.pinnedLoopAnim;
  return out;
}

/**
 * A keyframe (no `into`) or an in-place UPDATE of the nodes named.
 *
 * An update deliberately carries NO `orderedIds`: that field is the whole tree's order, so re-sending it with two
 * upserts in it would drop every other node — a wire shape no producer emits, and one that would make these
 * fixtures test the wrong thing.
 */
function sceneOf(specs: NodeSpec[], into?: MirrorState): MirrorState {
  const state = into ?? createMirrorState();
  const delta: Record<string, unknown> = {
    type: "scene-delta",
    full: into === undefined,
    screenType: "run",
    upserts: specs.map(wireNode)
  };
  if (into === undefined) {
    delta.orderedIds = specs.map((s) => s.id);
  }
  applySceneDelta(state, parseSceneDelta(delta)!);
  return state;
}

/** A scene with something real to paint: a solid backdrop, a label, and a mouse-visible button under it. */
function paintableScene(): MirrorState {
  return sceneOf([
    { id: "Root", parentId: null, w: 1920, h: 1080 },
    {
      id: "Backdrop",
      parentId: "Root",
      w: 1920,
      h: 1080,
      fillColor: { r: 0.1, g: 0.1, b: 0.1, a: 1 }
    },
    {
      id: "Button",
      parentId: "Root",
      x: 100,
      y: 200,
      w: 300,
      h: 80,
      mouseFilter: 0,
      fillColor: { r: 1, g: 0, b: 0, a: 1 }
    },
    { id: "Label", parentId: "Button", x: 0, y: 0, w: 300, h: 80, text: "END TURN" }
  ]);
}

/** A single locally sampled decorative loop, with no wire/action demand. */
function idlePulseScene(): MirrorState {
  return sceneOf([
    { id: "Root", parentId: null, w: 1920, h: 1080 },
    {
      id: "Glow",
      parentId: "Root",
      name: "GlowVfx",
      x: 900,
      y: 800,
      w: 512,
      h: 256,
      fillColor: { r: 1, g: 1, b: 1, a: 1 },
      pinnedLoopAnim: "proceedGlow"
    }
  ]);
}

let renderer: MirrorRenderer | null = null;
let backendAtStart: StageBackend;
let runtimeStageAtStart: typeof mirrorSettings.runtimeStage;

beforeEach(() => {
  document.body.innerHTML = "";
  backendAtStart = requestedStageBackend();
  runtimeStageAtStart = mirrorSettings.runtimeStage;
  mirrorSettings.spineMode = "static";
});

afterEach(() => {
  renderer?.dispose();
  renderer = null;
  __setStageBackendForTest(backendAtStart);
  mirrorSettings.runtimeStage = runtimeStageAtStart;
  setStageSubmissionObserver(null);
  window.history.replaceState(null, "", "/");
  mirrorSettings.spineMode = "static";
  vi.restoreAllMocks();
  vi.unstubAllGlobals();
});

describe("createMirrorRendererFor", () => {
  it("defaults to the DOM backend — no canvas is created", () => {
    // The default with no query at all: what every viewer gets today.
    expect(requestedStageBackend()).toBe("dom");
    const stage = stageAt(1920, 1080, 0.5);
    renderer = createMirrorRendererFor(stage, defsEl())!;
    renderer.reconcile(createMirrorState());
    expect(canvasIn(stage)).toBeNull();
  });

  it("?stage=canvas builds the canvas backend", () => {
    stubCanvasContext();
    selectCanvasStage();
    const stage = stageAt(1920, 1080, 0.5);
    renderer = createMirrorRendererFor(stage, defsEl())!;
    // The public canvas setting is served by the Rust stage: the one canvas, and the backend the status reports.
    expect(canvasIn(stage)).not.toBeNull();
    expect(activeStageBackend()).toBe("rust");
    expect(stage.querySelector(".mirror-node")).toBeNull();
  });

  // The default has geoclips disabled. The backend name is meaningful only after a developer explicitly opts in.
  describe("the geoclip diagnostic follows the mode gate", () => {
    it("names the shipped lane as disabled without assuming a spine paint mode", () => {
      const info = vi.spyOn(console, "info").mockImplementation(() => {});
      __setStageBackendForTest("dom");
      renderer = createMirrorRendererFor(stageAt(1920, 1080, 1), defsEl())!;
      const said = info.mock.calls.map((c) => String(c[0])).join("\n");
      expect(said).toContain("geoclips: disabled");
      expect(said).not.toContain("raster-only");
      expect(said).not.toContain("geoclips: active");
    });

    it("names the DOM path on the DOM backend", () => {
      const info = vi.spyOn(console, "info").mockImplementation(() => {});
      mirrorSettings.spineMode = "auto";
      __setStageBackendForTest("dom");
      renderer = createMirrorRendererFor(stageAt(1920, 1080, 1), defsEl())!;
      const said = info.mock.calls.map((c) => String(c[0])).join("\n");
      expect(said).toContain("geoclips: active");
      expect(said).toContain("DOM");
      expect(said).toContain("mirrorRenderer.ts");
    });
  });
});

describe("the canvas stage's resize wiring", () => {
  // The backing-store law and its dpr/layout matrix are `stageBacking.spec`'s; the stage's resize admission is
  // `stageComposition.spec`'s ("repaints a stationary scene once after a real resize").
  it("observes the stage ONCE when there is no separate host", () => {
    // A doubly-observed element would run the whole resize path twice per frame the browser measures.
    stubCanvasContext();
    selectCanvasStage();
    const observed = stubResizeObserver();
    const stage = stageAt(1920, 1080, 1);
    renderer = createMirrorRendererFor(stage, defsEl())!;
    expect(observed.targets.filter((t) => t === stage)).toHaveLength(1);
  });

  it("puts the canvas in a separate host and sizes the backing store from the host's rect", () => {
    // The letterboxed layout: the stage is the 1920x1080 design box scaled by CSS, and the canvas fills the host
    // (the fitted box) instead. Only the host's rect says how many device pixels the canvas covers, so a host-only
    // layout change must alone re-derive the backing store.
    stubCanvasContext();
    vi.stubGlobal("devicePixelRatio", 1.25);
    selectCanvasStage();
    const resizes: number[][] = [];
    setStageSubmissionObserver({
      resize: (width, height, resolution, designWidth, designHeight) =>
        resizes.push([width, height, resolution ?? NaN, designWidth ?? NaN, designHeight ?? NaN])
    });
    const observed = stubResizeObserver();
    const stage = stageAt(1920, 1080, 0.8);
    const host = hostAt(1536, 864);
    renderer = createMirrorRendererFor(stage, defsEl(), host)!;

    expect(canvasIn(host)).not.toBeNull();
    expect(canvasIn(stage)).toBeNull();
    expect(observed.targets).toContain(stage);
    expect(observed.targets).toContain(host);
    expect(resizes.at(-1)).toEqual([1920, 1080, 1, 1920, 1080]); // 1536 x 1.25, 864 x 1.25

    // The window shrank: only the host's rect moves.
    host.getBoundingClientRect = () => ({ left: 0, top: 0, width: 960, height: 540 }) as DOMRect;
    observed.fire();
    expect(resizes.at(-1)).toEqual([1200, 675, 1, 1920, 1080]); // 960 x 1.25, 540 x 1.25
  });
});

describe("the frame", () => {
  function mount(): { stage: HTMLElement; raf: ReturnType<typeof stubRaf> } {
    stubCanvasContext();
    const raf = stubRaf();
    vi.stubGlobal("devicePixelRatio", 1);
    selectCanvasStage();
    const stage = stageAt(1920, 1080, 1);
    renderer = createMirrorRendererFor(stage, defsEl())!;
    return { stage, raf };
  }

  it("drains a hint list so the same tween is not re-armed on every later frame", () => {
    const { raf } = mount();
    const state = paintableScene();
    state.pendingHints.push({
      targetId: "Button",
      property: "modulate:a",
      durationMs: 300,
      ease: "Out",
      trans: "Quad",
      endTransform: null,
      startTransform: null,
      endOpacity: 0.2,
      startOpacity: null,
      group: null
    } as unknown as MirrorState["pendingHints"][number]);
    renderer!.reconcile(state);
    expect(state.pendingHints.length).toBe(0);
    raf.flush();
  });

  it("CONSUMES the delta's accumulators, so a keyframe cannot re-fire for the rest of the session", () => {
    mount();
    const state = paintableScene();
    expect(state.sceneRewrite).toBe(true); // the keyframe raised it
    expect(state.changedIds.size).toBeGreaterThan(0);

    renderer!.reconcile(state);

    // Both belong to the STATE and are spent by whoever renders the frame that acted on them (the DOM backend
    // clears them at the end of its walk). Left set, `sceneRewrite` would make every later reconcile take the
    // rewrite branch — wiping the override maps that ARE this backend's animation node state — and `changedIds`
    // would grow towards the whole scene instead of describing the delta.
    expect(state.sceneRewrite).toBe(false);
    expect(state.changedIds.size).toBe(0);

    sceneOf([{ id: "Button", parentId: "Root", x: 140, y: 200, w: 300, h: 80, mouseFilter: 0 }], state);
    expect(state.sceneRewrite).toBe(false);
    expect([...state.changedIds]).toEqual(["Button"]);
  });
});

describe("label typefaces", () => {
  function mount(): HTMLElement {
    stubCanvasContext();
    stubRaf();
    selectCanvasStage();
    const stage = stageAt(1920, 1080, 1);
    renderer = createMirrorRendererFor(stage, defsEl())!;
    return stage;
  }

  // A label's `font-family` is only a REQUEST: it resolves to the fallback unless an `@font-face` for that family
  // has been injected. The stage injects its labels' faces itself, rich role faces included.
  function fontSheet(): string {
    return Array.from(document.head.querySelectorAll("style[data-mirror-fonts]"))
      .map((s) => s.textContent ?? "")
      .join("\n");
  }

  function labelWithFonts(): MirrorState {
    return sceneOf([
      { id: "Root", parentId: null, w: 1920, h: 1080 },
      {
        id: "Title",
        parentId: "Root",
        text: "The [b]Ancient[/b] shrine",
        richText: true,
        font: "res://fonts/kreon_regular.ttf",
        richBoldFont: "res://fonts/kreon_bold.ttf"
      }
    ]);
  }

  it("injects the rich ROLE faces too — `[b]` is a different font file, never a synthesised weight", () => {
    mount();
    renderer!.reconcile(labelWithFonts());
    const sheet = fontSheet();
    expect(sheet).toContain('font-family:"kreon_bold"');
    // Declared with NO weight: the file IS the role, and a weight declaration would invite the browser to
    // synthesise against it — the same rule the DOM walk registers role faces under.
    const boldFace = sheet.split("@font-face").find((chunk) => chunk.includes("kreon_bold.ttf")) ?? "";
    expect(boldFace).not.toContain("font-weight");
  });
});

describe("the retained method table", () => {
  function mount(): HTMLElement {
    stubCanvasContext();
    stubRaf();
    selectCanvasStage();
    const stage = stageAt(1920, 1080, 1);
    renderer = createMirrorRendererFor(stage, defsEl())!;
    return stage;
  }

  it("answers hand membership and card identity off the node tree", () => {
    mount();
    renderer!.reconcile(
      sceneOf([
        { id: "Root", parentId: null, w: 1920, h: 1080 },
        { id: "Hand", parentId: "Root", nodeType: "Game.NPlayerHand" },
        { id: "Holder", parentId: "Hand", nodeType: "Game.NHandCardHolder" },
        { id: "Card", parentId: "Holder", nodeType: "Game.NCard" },
        { id: "Loose", parentId: "Root", nodeType: "Game.NCard" }
      ])
    );
    expect(renderer!.handPresent()).toBe(true);
    expect(renderer!.isCardTouchTarget("Card")).toBe(true);
    expect(renderer!.isCardTouchTarget("Root")).toBe(false);
    expect(renderer!.isHandCard("Card")).toBe(true);
    expect(renderer!.isHandCard("Loose")).toBe(false);
    expect(renderer!.isUnderNode("Card", "Hand")).toBe(true);
    expect(renderer!.isUnderNode("Card", "Card")).toBe(true); // inclusive
    expect(renderer!.isUnderNode("Loose", "Hand")).toBe(false);
  });

  it("hides the hand toggle when the holders are under an invisible ancestor", () => {
    mount();
    renderer!.reconcile(
      sceneOf([
        { id: "Root", parentId: null, w: 1920, h: 1080, visible: false },
        { id: "Holder", parentId: "Root", nodeType: "Game.NHandCardHolder" }
      ])
    );
    expect(renderer!.handPresent()).toBe(false);
  });

  it("anchors hand chrome in the canvas paint order and reports a later modal cover", () => {
    mount();
    renderer!.reconcile(
      sceneOf([
        { id: "Root", parentId: null, w: 1920, h: 1080 },
        {
          id: "Piles", parentId: "Root", nodeType: "Game.NCombatPilesContainer",
          sceneFilePath: "res://scenes/combat/combat_piles_container.tscn", w: 1920, h: 1080
        },
        { id: "Hand", parentId: "Root", nodeType: "Game.NPlayerHand" },
        { id: "Holder", parentId: "Hand", nodeType: "Game.NHandCardHolder" },
        { id: "Backstop", parentId: "Root", w: 1920, h: 1080, fillColor: { r: 0, g: 0, b: 0, a: 0.9 } }
      ])
    );
    expect(renderer!.handRaiseUiLayer()).toEqual({
      present: true, anchorId: "Piles", domTarget: null, covered: true, backend: "canvas"
    });
  });

  it("builds interactiveRects from the SAME walk that painted, topmost last", () => {
    mount();
    renderer!.reconcile(paintableScene());
    const rects = renderer!.interactiveRects();
    // Only the mouse-visible Control qualifies; the backdrop and the label do not.
    expect(rects.map((r) => r.id)).toEqual(["Button"]);
    expect(rects[0].transform).toEqual([1, 0, 0, 1, 100, 200]);
    expect(rects[0].localRect).toMatchObject({ width: 300, height: 80 });
    // A second read is the same array — the cache is keyed on the build, not rebuilt per ask.
    expect(renderer!.interactiveRects()).toBe(rects);
  });

  it("answers touchStackAt from the draw list's own hit surfaces", () => {
    mount();
    renderer!.reconcile(
      sceneOf([
        { id: "Root", parentId: null, w: 1920, h: 1080 },
        { id: "Widget", parentId: "Root", nodeType: "Game.NCard", x: 100, y: 200, w: 300, h: 80, mouseFilter: 0 }
      ])
    );
    // The stage is at scale 1 with its origin at 0,0, so a viewport point IS a design point here.
    expect(renderer!.touchStackAt(150, 220).ids).toEqual(["Widget"]);
    expect(renderer!.touchStackAt(1500, 900)).toEqual({
      ids: [],
      blocked: false,
      blockKind: null,
      topStamp: null
    });
  });

  it("reports the end-turn box as the UNION over the scene's rects, and only when the point is on it", () => {
    mount();
    renderer!.reconcile(
      sceneOf([
        { id: "Root", parentId: null, w: 1920, h: 1080 },
        {
          id: "EndTurn",
          parentId: "Root",
          x: 1500,
          y: 900,
          w: 200,
          h: 60,
          mouseFilter: 0,
          sceneFilePath: "res://scenes/ui/end_turn_button.tscn"
        }
      ])
    );
    expect(renderer!.endTurnBoxAt(1550, 920)).toEqual({ minX: 1500, minY: 900, maxX: 1700, maxY: 960 });
    expect(renderer!.endTurnBoxAt(100, 100)).toBeNull();
  });

  it("keeps the raise / spread seams inert until their waves land", () => {
    mount();
    renderer!.reconcile(paintableScene());
    // Empty is not a placeholder here: every caller reads it as "the feature is off", which it is.
    expect(renderer!.raiseInputStamps()).toEqual([]);
    expect(renderer!.viewScaleInputStamps()).toEqual([]);
    // …and a scene with nothing scrollable in it publishes no scroll targets, which is the same statement one
    // wave later: the eager seam is live (see the eager-scroll block below), it just has nothing to offer here.
    expect(renderer!.eagerScrollTargets()).toEqual([]);
    expect(renderer!.__drainDormantHatchForTest()).toBe(false);
    expect(renderer!.__drainRevealStaggerForTest()).toBe(0);
  });
});

// --- EAGER SCROLL ----------------------------------------------------------------------------------
//
// The canvas stage's half of eager scrolling. The SNAPSHOT is `@/mirror/eagerScrollLayout`, which
// `eagerScrollTargets.spec` pins against the DOM backend to the last decimal — so what is asserted here is what
// only this backend can get wrong: that the env answers, that the painted Y comes from the build rather than the
// stream, that the tween loop is what decides "pinned", and that a target arrives with no element to write to.
describe("eager scroll targets", () => {
  function mount(): HTMLElement {
    stubCanvasContext();
    stubRaf();
    selectCanvasStage();
    const stage = stageAt(1920, 1080, 1);
    renderer = createMirrorRendererFor(stage, defsEl())!;
    return stage;
  }

  const MAP_SCREEN = "MegaCrit.Sts2.Core.Nodes.Screens.Map.NMapScreen";
  const CARD_GRID = "MegaCrit.Sts2.Core.Nodes.Cards.NCardGrid";

  function mapScene(offsetY = -600, screenVisible = true): MirrorState {
    return sceneOf([
      { id: "Root", parentId: null, w: 1920, h: 1080 },
      { id: "MapScreen", parentId: "Root", nodeType: MAP_SCREEN, w: 1920, h: 1080, visible: screenVisible },
      { id: "TheMap", parentId: "MapScreen", name: "TheMap", y: offsetY, w: 1920, h: 3240 }
    ]);
  }

  // A deck grid as the wire streams one: the grid frame inset for the top bar, a content-sized ScrollContainer,
  // one materialized holder row, and the right-edge scrollbar with its thumb.
  function gridScene(offsetY = 0): MirrorState {
    return sceneOf([
      { id: "Root", parentId: null, w: 1920, h: 1080 },
      { id: "Grid", parentId: "Root", nodeType: CARD_GRID, y: 80, w: 1920, h: 1002 },
      { id: "Scroll", parentId: "Grid", name: "ScrollContainer", x: 175, y: offsetY, w: 1570, h: 2400 },
      {
        id: "Holder",
        parentId: "Scroll",
        nodeType: "MegaCrit.Sts2.Core.Nodes.Cards.NGridCardHolder",
        x: 225,
        y: 348.8,
        w: 0,
        h: 0
      },
      {
        id: "Bar",
        parentId: "Grid",
        name: "Scrollbar",
        nodeType: "MegaCrit.Sts2.Core.Nodes.GodotExtensions.NScrollbar",
        x: 1820,
        y: 129.6,
        w: 50,
        h: 742
      },
      { id: "Handle", parentId: "Bar", name: "Handle", x: -11, y: -36, w: 72, h: 72 }
    ]);
  }

  it("finds the map container, its viewport, its limits and where the stage PAINTED it", () => {
    mount();
    renderer!.reconcile(mapScene(-600));
    const targets = renderer!.eagerScrollTargets();
    expect(targets).toHaveLength(1);
    const map = targets[0];
    expect(map.kind).toBe("map");
    expect(map.id).toBe("TheMap");
    expect(map.streamedY).toBe(-600);
    expect(map.viewport).toEqual({ minX: 0, minY: 0, maxX: 1920, maxY: 1080 });
    expect(map.limitLo).toBe(MAP_LIMIT_LO);
    expect(map.limitHi).toBe(MAP_LIMIT_HI);
    expect(map.band).toBeNull();
    expect(map.wheelSafe).toBeNull();
    expect(map.pinned).toBe(false);
    expect(map.suppressed).toBe(false);
    // The PAINTED Y, out of the build's captured globals — at rest it agrees with the streamed one.
    expect(map.renderedY).toBe(-600);
    // NO ELEMENT: the offset leaves the engine through `applyLocalOffset`, which is the single writer here.
    expect(map.el ?? null).toBeNull();
  });

  it("reports the PAINTED Y, which lags the streamed one until the stage has drawn it", () => {
    mount();
    const state = mapScene(-600);
    renderer!.reconcile(state);
    // A delta lands and no build has run against it yet — the window in which composing against the streamed
    // value dips the map.
    sceneOf([{ id: "TheMap", parentId: "MapScreen", name: "TheMap", y: -320, w: 1920, h: 3240 }], state);
    const target = renderer!.eagerScrollTargets()[0];
    expect(target.streamedY).toBe(-320);
    expect(target.renderedY).toBe(-600);
  });

  it("drops a scrollable whose SCREEN is hidden", () => {
    mount();
    renderer!.reconcile(mapScene(-600, false));
    expect(renderer!.eagerScrollTargets()).toEqual([]);
  });

  it("suppresses the map while a drawing tool is armed, and only the map", () => {
    mount();
    const armed = sceneOf(
      [{ id: "Quill", parentId: "MapScreen", w: 60, h: 60, textureUrl: "res://art/map/drawing_quill_glow.png" }],
      mapScene(-600)
    );
    renderer!.reconcile(armed);
    expect(renderer!.eagerScrollTargets()[0].suppressed).toBe(true);
  });

  it("hands a card grid its viewport, its limits, its materialized band and the scrollbar strip", () => {
    mount();
    renderer!.reconcile(gridScene(0));
    const grid = renderer!.eagerScrollTargets()[0];
    expect(grid.kind).toBe("grid");
    expect(grid.id).toBe("Scroll");
    expect(grid.streamedY).toBe(0);
    expect(grid.viewport).toEqual({ minX: 0, minY: 80, maxX: 1920, maxY: 1082 });
    expect(grid.limitLo).toBe(1002 - 2400);
    expect(grid.limitHi).toBe(0);
    // One materialized row ⇒ the nominal pitch of slack below it.
    expect(grid.band!.lo).toBeCloseTo(348.8, 3);
    // The strip the engine must not claim, and its thumb.
    expect(grid.scrollbarBox).toEqual({ minX: 1820, minY: 209.6, maxX: 1870, maxY: 951.6 });
    expect(grid.scrollbarRenderedBox).toEqual(grid.scrollbarBox); // 16:9 ⇒ no shift
    expect(grid.bar?.id).toBe("Handle");
    // The gutter between the frame's left edge and the content — where a grid's wheel ticks are injected.
    expect(grid.wheelSafe).toEqual({ x: 87.5, y: 581 });
  });

  it("PINS a container the tween loop is moving", () => {
    mount();
    const sliding = mapScene(-600);
    sliding.pendingHints.push({
      targetId: "TheMap",
      property: "position",
      durationMs: 400,
      ease: "Out",
      trans: "Quad",
      endTransform: [1, 0, 0, 1, 0, 200],
      startTransform: null,
      endOpacity: null,
      startOpacity: null,
      group: null
    } as unknown as MirrorState["pendingHints"][number]);
    renderer!.reconcile(sliding);
    expect(renderer!.eagerScrollTargets()[0].pinned).toBe(true);
  });

  it("does NOT pin one the loop is merely FADING — the alpha channel is no claim on the pixel", () => {
    mount();
    const fading = mapScene(-600);
    fading.pendingHints.push({
      targetId: "TheMap",
      property: "modulate:a",
      durationMs: 400,
      ease: "Out",
      trans: "Quad",
      endTransform: null,
      startTransform: null,
      endOpacity: 0.2,
      startOpacity: null,
      group: null
    } as unknown as MirrorState["pendingHints"][number]);
    renderer!.reconcile(fading);
    // The node is in the loop either way; only the transform tween is a claim on the pixel an offset would write.
    expect(renderer!.eagerScrollTargets()[0].pinned).toBe(false);
  });
});

// Wave 2b — the two confirm-tap rules the canvas backend was missing against `mirrorRenderer`'s. Both are
// classification, not paint: a phantom confirm button commits a click the feature promised never to send, and a
// wrong stacking verdict either hides the button or floats it over a modal.
describe("confirm tap", () => {
  function mount(): HTMLElement {
    stubCanvasContext();
    stubRaf();
    selectCanvasStage();
    const stage = stageAt(1920, 1080, 1);
    renderer = createMirrorRendererFor(stage, defsEl())!;
    return stage;
  }

  /** A card-reward screen: one real reward card, and the same card ECHOED inside a hover preview. */
  function rewardScreen(): MirrorState {
    return sceneOf([
      { id: "Root", parentId: null, w: 1920, h: 1080 },
      {
        id: "Screen",
        parentId: "Root",
        w: 1920,
        h: 1080,
        sceneFilePath: "res://scenes/rewards/card_reward_selection_screen.tscn"
      },
      // The real choice. An NCard root is a 0x0 anchor, so its tap box is the nominal 240x338 about the origin.
      { id: "Card", parentId: "Screen", nodeType: "Game.NCard", x: 500, y: 500, w: 0, h: 0 },
      // …and the preview copy of it, elsewhere on screen, under a container whose TYPE says what it is
      // (`mirrorRenderer.isEchoContainer` matches the node-type leaf, not the name).
      { id: "Preview", parentId: "Screen", nodeType: "Game.NCardPreview", x: 1400, y: 500, w: 400, h: 500 },
      { id: "Echo", parentId: "Preview", nodeType: "Game.NCard", x: 1500, y: 500, w: 0, h: 0 }
    ]);
  }

  it("refuses a confirm button on an ECHOED reward card — a preview is a copy, not the choice", () => {
    mount();
    renderer!.reconcile(rewardScreen());
    // The real card is eligible…
    expect(renderer!.confirmTapAt(500, 500)).toEqual({ id: "Card", kind: "reward" });
    // …and its preview copy, at the same offset inside the echo container, is not.
    expect(renderer!.confirmTapAt(1500, 500)).toBeNull();
  });

  it("classifies a Fake Merchant inventory relic as the ordinary shop confirm target", () => {
    mount();
    renderer!.reconcile(
      sceneOf([
        { id: "Root", parentId: null, w: 1920, h: 1080 },
        {
          id: "Inventory",
          parentId: "Root",
          nodeType: "Game.NFakeMerchantInventory",
          x: 300,
          y: 200,
          w: 1000,
          h: 600,
          sceneFilePath: "res://scenes/events/custom/fake_merchant_inventory.tscn"
        },
        { id: "Relic", parentId: "Inventory", nodeType: "Game.NMerchantRelic", x: 40, y: 10, w: 100, h: 60 }
      ])
    );

    // Fake Merchant is still an event room around the inventory, but the purchase widget is the normal shop relic.
    expect(renderer!.confirmTapAt(340, 210)).toEqual({ id: "Relic", kind: "shop" });
    expect(renderer!.confirmTapAt(500, 500)).toBeNull();
  });

  it("suspends shop-removal confirmation while a visible decision grid is retained above it", () => {
    mount();
    const scene = (gridVisible: boolean): MirrorState =>
      sceneOf([
        { id: "Root", parentId: null, w: 1920, h: 1080 },
        { id: "Removal", parentId: "Root", nodeType: "Game.NMerchantCardRemoval", x: 440, y: 260, w: 100, h: 60 },
        { id: "Cost", parentId: "Removal", x: 440, y: 260, w: 0, h: 0 },
        { id: "Grid", parentId: "Root", nodeType: "Game.NCardGridSelectionScreen", visible: gridVisible, w: 1920, h: 1080 },
        { id: "PickerCard", parentId: "Grid", nodeType: "Game.NCard", x: 600, y: 300, w: 0, h: 0 }
      ]);

    renderer!.reconcile(scene(true));
    expect(renderer!.confirmTapTarget("Removal")).toBeNull();
    expect(renderer!.confirmTapAt(450, 270)).toBeNull();

    renderer!.reconcile(scene(false));
    expect(renderer!.confirmTapTarget("Removal")).toBe("shop");
    expect(renderer!.confirmTapAt(450, 270)).toEqual({ id: "Removal", kind: "shop", retapActivates: true });
  });

  it("matches DOM suppression for the exact visible remove-a-card picker", () => {
    mount();
    const scene = (pickerType: string, visible = true): MirrorState =>
      sceneOf([
        { id: "Root", parentId: null, w: 1920, h: 1080 },
        { id: "Removal", parentId: "Root", nodeType: "Game.NMerchantCardRemoval", x: 440, y: 260, w: 100, h: 60 },
        { id: "Cost", parentId: "Removal", x: 440, y: 260, w: 0, h: 0 },
        { id: "Picker", parentId: "Root", nodeType: `Game.${pickerType}`, visible, w: 1920, h: 1080 },
        { id: "Grid", parentId: "Picker", nodeType: "Game.NCardGrid", w: 1920, h: 1080 },
        { id: "Holder", parentId: "Grid", nodeType: "Game.NGridCardHolder", w: 240, h: 338 },
        { id: "Card", parentId: "Holder", nodeType: "Game.NCard", x: 600, y: 300, w: 0, h: 0 },
      ]);

    renderer!.reconcile(scene("NDeckCardSelectScreen"));
    expect(renderer!.confirmTapTarget("Removal")).toBeNull();
    expect(renderer!.confirmTapAt(450, 270)).toBeNull();
    renderer!.reconcile(scene("NDeckCardSelectScreen", false));
    expect(renderer!.confirmTapAt(450, 270)).toEqual({ id: "Removal", kind: "shop", retapActivates: true });
    renderer!.reconcile(scene("NDeckEnchantSelectScreen"));
    expect(renderer!.confirmTapAt(450, 270)).toEqual({ id: "Removal", kind: "shop", retapActivates: true });
  });

  // THE CONFIRM BOX IS A GLOBAL, and the wire's matrix is not one.
  //
  // `confirmTapAt` is handed an already-resolved GAME point, so every box it tests has to be in game space. This
  // backend read `node.transform` straight off the wire and used it as one — but that matrix is the node's pose
  // RELATIVE TO ITS PARENT. Same
  // class as the tween-arm bug: a card whose local matrix is near-identity gets tested at the design origin
  // instead of where it is. Every confirm target under a placed parent was mis-boxed, which is the whole of the
  // shop / card-reward `confirmTapAt` gap in the parity gate (79.5% / 90.9%) — and it was NOT the view scale, as
  // the divergence table had it: both backends' confirm boxes are game-space, so a visual enlargement cannot
  // move them.
  function localRewardScreen(): MirrorState {
    const state = createMirrorState();
    applySceneDelta(
      state,
      parseSceneDelta({
        type: "scene-delta",
        full: true,
        screenType: "run",
        orderedIds: ["Root", "Screen", "Card"],
        upserts: [
          wireNode({ id: "Root", parentId: null, w: 1920, h: 1080 }),
          // The screen is PLACED: its children's local matrices are offsets inside it.
          wireNode({
            id: "Screen",
            parentId: "Root",
            x: 400,
            y: 400,
            w: 1000,
            h: 600,
            sceneFilePath: "res://scenes/rewards/card_reward_selection_screen.tscn"
          }),
          // Local (100,100) under that screen ⇒ a TRUE game global of (500,500).
          wireNode({ id: "Card", parentId: "Screen", nodeType: "Game.NCard", x: 100, y: 100, w: 0, h: 0 })
        ]
      })!
    );
    return state;
  }

  it("boxes a reward card at its composed GAME global, not at its parent-relative wire matrix", () => {
    mount();
    renderer!.reconcile(localRewardScreen());
    // The nominal 240x338 box is centred on the card's TRUE global (500,500).
    expect(renderer!.confirmTapAt(500, 500)).toEqual({ id: "Card", kind: "reward" });
    expect(renderer!.confirmTapAt(560, 620)).toEqual({ id: "Card", kind: "reward" });
    // …and NOT on the raw local matrix (100,100), which is where the earlier read placed it.
    expect(renderer!.confirmTapAt(100, 100)).toBeNull();
    // Just outside the nominal box on the true global: 500 + 120 = 620 is the edge.
    expect(renderer!.confirmTapAt(640, 500)).toBeNull();
  });

  it("composes a cover's alpha up its ancestor chain before calling it an overlay", () => {
    mount();
    const scene = (parentAlpha: number): MirrorState =>
      sceneOf([
        { id: "Root", parentId: null, w: 1920, h: 1080 },
        { id: "Widget", parentId: "Root", x: 100, y: 100, w: 200, h: 100, fillColor: { r: 1, g: 0, b: 0, a: 1 } },
        // The modal, painted AFTER the widget so it is above it, spanning the whole stage at 0.9 of its own.
        { id: "Modal", parentId: "Root", opacity: parentAlpha, w: 1920, h: 1080 },
        {
          id: "Cover",
          parentId: "Modal",
          w: 1920,
          h: 1080,
          fillColor: { r: 0, g: 0, b: 0, a: 0.9 }
        }
      ]);

    // Opaque parent: 1.0 x 0.9 = 0.9, over the 0.7 floor — the widget IS under a modal.
    renderer!.reconcile(scene(1));
    expect(renderer!.coverAbove("Widget")).toBe(true);

    // Half-faded parent: 0.5 x 0.9 = 0.45, UNDER the floor. Reading the cover's own alpha alone would still say
    // 0.9 and sink the confirm button behind a modal the player can see straight through.
    renderer!.reconcile(scene(0.5));
    expect(renderer!.coverAbove("Widget")).toBe(false);
  });

  it("never raises a confirm button on a combat screen — end turn is not a confirm-eligible choice", () => {
    // confirmTap.ts's whole scope is the five kinds that SPEND a run reward (reward / event / shop / relic /
    // rest). A combat board has none of them, so the honest answer everywhere on it is null — which is what the
    // parity gate's `confirmTapAt` grid asserts against the DOM backend recording by recording.
    mount();
    renderer!.reconcile(paintableScene());
    for (const [x, y] of [
      [100, 100],
      [960, 540],
      [200, 250],
      [1700, 1000]
    ]) {
      expect(renderer!.confirmTapAt(x, y)).toBeNull();
    }
  });
});

// The wire's parent-relative matrices mean these fixtures are built so a node's own matrix is NOT its placement: a hand card's is
// (0, 0) about its holder, so anything that mistakes it for a global paints the card in the viewport's corner.
describe("a tween arms from the node's RENDERED GLOBAL, never from its local matrix", () => {
  let drawn: ReturnType<typeof watchDrawnQuads>;
  /** Each fixture node's own fill, so its quad can be found in the admitted list. */
  const fills = new Map<string, [number, number, number]>();

  function mount(): { stage: HTMLElement; raf: ReturnType<typeof stubRaf>; tick: (ms: number) => void } {
    stubCanvasContext();
    const raf = stubRaf();
    drawn = watchDrawnQuads();
    // A CONTROLLED clock: the renderer reads `performance.now()` for every arm, sample and settle, so owning it is
    // what makes a tween's progress (and therefore the pose it paints) exact rather than timing-dependent.
    let clock = 1000;
    vi.spyOn(performance, "now").mockImplementation(() => clock);
    selectCanvasStage();
    const stage = stageAt(1920, 1080, 1);
    renderer = createMirrorRendererFor(stage, defsEl())!;
    return {
      stage,
      raf,
      tick: (ms: number) => {
        clock += ms;
      }
    };
  }

  /**
   * A hand with parent-relative matrices: the hand is placed at (400, 900), each holder offsets along it, and each
   * CARD's own matrix is the identity — its whole placement comes from its ancestors. Card0's rendered global is
   * therefore (500, 900) and Card1's is (700, 900), while both local matrices read (0, 0).
   */
  const HAND: NodeSpec[] = [
    { id: "Root", parentId: null, w: 1920, h: 1080 },
    { id: "Hand", parentId: "Root", nodeType: "Game.NPlayerHand", x: 400, y: 900, w: 1120, h: 338 },
    { id: "Holder0", parentId: "Hand", nodeType: "Game.NHandCardHolder", x: 100, y: 0, w: 240, h: 338 },
    {
      id: "Card0",
      parentId: "Holder0",
      nodeType: "Game.NCard",
      x: 0,
      y: 0,
      w: 240,
      h: 338,
      mouseFilter: 0,
      fillColor: { r: 1, g: 0, b: 0, a: 1 }
    },
    { id: "Holder1", parentId: "Hand", nodeType: "Game.NHandCardHolder", x: 300, y: 0, w: 240, h: 338 },
    {
      id: "Card1",
      parentId: "Holder1",
      nodeType: "Game.NCard",
      x: 0,
      y: 0,
      w: 240,
      h: 338,
      mouseFilter: 0,
      fillColor: { r: 0, g: 1, b: 0, a: 1 }
    }
  ];

  interface HintSpec {
    targetId: string;
    /** The END matrix in the wire's own space — i.e. PARENT-RELATIVE, exactly as the producer authors it. */
    endTransform: number[];
    startTransform?: number[];
    durationMs?: number;
    endOpacity?: number;
  }

  /** A parent-relative delta: a keyframe when `into` is absent, an in-place update (plus hints) otherwise. */
  function localScene(specs: NodeSpec[], hints: HintSpec[] = [], into?: MirrorState): MirrorState {
    for (const spec of specs) if (spec.fillColor) fills.set(spec.id, [spec.fillColor.r, spec.fillColor.g, spec.fillColor.b]);
    const state = into ?? createMirrorState();
    const delta: Record<string, unknown> = {
      type: "scene-delta",
      full: into === undefined,
      screenType: "run",
      upserts: specs.map(wireNode),
      hints: hints.map((h) => ({
        targetId: h.targetId,
        property: "position",
        durationMs: h.durationMs ?? 300,
        trans: "Quad",
        ease: "Out",
        endTransform: h.endTransform,
        startTransform: h.startTransform ?? null,
        endOpacity: h.endOpacity ?? null,
        startOpacity: null,
        group: null
      }))
    };
    if (into === undefined) {
      delta.orderedIds = specs.map((s) => s.id);
    }
    applySceneDelta(state, parseSceneDelta(delta)!);
    return state;
  }

  /** Where the admitted draw list placed a node's own quad. */
  function drawnAt(nodeId: string): { x: number; y: number } {
    const fill = fills.get(nodeId);
    if (!fill) throw new Error(`${nodeId} has no fill in this fixture`);
    const m = drawn.quadMatrix(...fill);
    return { x: m[4], y: m[5] };
  }

  it("does not replay an older fan hint over a newer coalesced holder transform", () => {
    const { raf, tick } = mount();
    const state = localScene(HAND);
    renderer!.reconcile(state);
    localScene([], [{ targetId: "Holder0", endTransform: [1, 0, 0, 1, 150, 0] }], state);
    localScene([{ ...HAND[2], x: 200 }], [], state);
    renderer!.reconcile(state);
    tick(400);
    raf.flush();
    expect(drawnAt("Card0")).toEqual({ x: 600, y: 900 });
  });

  it("keeps a coalesced hint when the later upsert repeats the same holder transform", () => {
    const { raf, tick } = mount();
    const state = localScene(HAND);
    renderer!.reconcile(state);
    localScene([], [{ targetId: "Holder0", endTransform: [1, 0, 0, 1, 150, 0] }], state);
    localScene([{ ...HAND[2] }], [], state);
    renderer!.reconcile(state);
    tick(400);
    raf.flush();
    expect(drawnAt("Card0")).toEqual({ x: 550, y: 900 });
  });

  it("keeps a newer stream when an older queued re-arm targets an active holder", () => {
    const { raf, tick } = mount();
    const state = localScene(HAND);
    renderer!.reconcile(state);
    renderer!.reconcile(localScene([], [{ targetId: "Holder0", endTransform: [1, 0, 0, 1, 150, 0] }], state));
    tick(100);
    raf.flush();
    localScene([], [{ targetId: "Holder0", endTransform: [1, 0, 0, 1, 180, 0] }], state);
    localScene([{ ...HAND[2], x: 200 }], [], state);
    renderer!.reconcile(state);
    tick(400);
    raf.flush();
    expect(drawnAt("Card0")).toEqual({ x: 600, y: 900 });
  });

  it("uses a streamed pose already past a queued batch of holder endpoints", () => {
    const { raf, tick } = mount();
    const state = localScene(HAND);
    renderer!.reconcile(state);
    renderer!.reconcile(localScene(
      [{ ...HAND[2], x: 200 }],
      [
        { targetId: "Holder0", endTransform: [1, 0, 0, 1, 150, 0] },
        { targetId: "Holder0", endTransform: [1, 0, 0, 1, 170, 0] }
      ],
      state
    ));
    tick(400);
    raf.flush();
    expect(drawnAt("Card0")).toEqual({ x: 600, y: 900 });
  });

  it("keeps the last queued endpoint when the streamed pose has not reached it", () => {
    const { raf, tick } = mount();
    const state = localScene(HAND);
    renderer!.reconcile(state);
    renderer!.reconcile(localScene(
      [{ ...HAND[2], x: 200 }],
      [
        { targetId: "Holder0", endTransform: [1, 0, 0, 1, 210, 0] },
        { targetId: "Holder0", endTransform: [1, 0, 0, 1, 220, 0] }
      ],
      state
    ));
    tick(400);
    raf.flush();
    expect(drawnAt("Card0")).toEqual({ x: 620, y: 900 });
  });

  it("arms a start-less hint from the built global — NOT the local matrix, and nowhere near the origin", () => {
    const { raf, tick } = mount();
    // Both cards' own matrices are the identity, so a `from` taken off `node.transform` would be the viewport
    // corner. Confirm the fixture really is that shape before asserting on it.
    const state = localScene(HAND);
    renderer!.reconcile(state);
    expect(state.nodes.get("Card0")!.transform).toEqual([1, 0, 0, 1, 0, 0]);
    expect(drawnAt("Card0")).toEqual({ x: 500, y: 900 });

    // One hint per card, neither declaring a start — the shape 21 of 21 transform hints take in the hover-tip
    // recording. The endpoint is parent-relative and lifts to (500, 700) / (700, 700).
    renderer!.reconcile(
      localScene(
        [],
        [
          { targetId: "Card0", endTransform: [1, 0, 0, 1, 0, -200] },
          { targetId: "Card1", endTransform: [1, 0, 0, 1, 0, -200] }
        ],
        state
      )
    );

    // THE BUG THIS PINS. The very first frame after the arm paints the tween at t=0, i.e. AT its `from`. With the
    // local matrix fed in as the global that was (0, 0) for every hinted card — the mass snap to the viewport
    // corner — followed by an ease back out to the endpoint.
    expect(drawnAt("Card0")).toEqual({ x: 500, y: 900 });
    expect(drawnAt("Card1")).toEqual({ x: 700, y: 900 });

    // …and it really is a running tween, which travels from there to where the lifted endpoint says.
    tick(150);
    raf.flush();
    expect(drawnAt("Card0").y).toBeLessThan(900);
    expect(drawnAt("Card0").y).toBeGreaterThan(700);
    tick(300);
    raf.flush();
    expect(drawnAt("Card0")).toEqual({ x: 500, y: 700 });
  });

  it("arms the FOCUSED (held, captured) card and a plain hand card alike — both from their own rendered poses", () => {
    mount();
    const state = localScene(HAND);
    renderer!.reconcile(state);

    // The user-visible signature of the defect was that almost every hand card jumped EXCEPT the focused one. The
    // held card is the one id the build captures a global for, so it is the one case that could accidentally work;
    // a fix has to put both cards on the same footing.
    renderer!.setHeldCard("Card0", 500, 1000, "peek");
    expect(drawnAt("Card0")).toEqual({ x: 500, y: 780 }); // 900 − the 120px peek lift

    renderer!.reconcile(
      localScene(
        [],
        [
          { targetId: "Card0", endTransform: [1, 0, 0, 1, 0, -200] },
          { targetId: "Card1", endTransform: [1, 0, 0, 1, 0, -200] }
        ],
        state
      )
    );

    // Card1 — never captured, never held — arms from its rendered pose exactly as the held one does.
    expect(drawnAt("Card1")).toEqual({ x: 700, y: 900 });
    // Card0 arms from its PRE-LIFT global (500, 900) and is then drawn with the lift on top, landing back at 780.
    // That is the DOM's own split: the raise is a separate CSS `translate` that rides over the element's baked
    // `matrix()`, so a transform tween interpolates unlifted matrices and never folds the lift into its `from`.
    // Had the lift contaminated the `from`, this would read 660.
    expect(drawnAt("Card0")).toEqual({ x: 500, y: 780 });

    // Dropping the card puts it back on its tween's own pose, with no 300px discontinuity hiding in the `from`.
    renderer!.setHeldCard(null, 0, 0);
    expect(drawnAt("Card0")).toEqual({ x: 500, y: 900 });
  });

  it("DROPS a hint whose target is an orphan — there is no global to arm it in", () => {
    mount();
    // The card names a holder the map does not hold. The producer does emit this: the recording's hand cards are
    // hinted on the very delta that re-parents them, a frame before the new holder is streamed.
    const state = localScene([
      { id: "Root", parentId: null, w: 1920, h: 1080 },
      {
        id: "Orphan",
        parentId: "NotStreamedYet",
        nodeType: "Game.NCard",
        x: 0,
        y: 0,
        w: 240,
        h: 338,
        fillColor: { r: 1, g: 0, b: 0, a: 1 }
      }
    ]);
    renderer!.reconcile(state);
    expect(() => drawnAt("Orphan")).toThrow(); // the build holds an orphan subtree: it paints nothing at all

    renderer!.reconcile(localScene([], [{ targetId: "Orphan", endTransform: [1, 0, 0, 1, 22, -44] }], state));

    // Nothing armed. With no parent there is no global: the arm's `from` would be the node's own matrix and the
    // endpoint would stay parent-relative, so the tween would play out in design-origin coordinates and then
    // hand the subtree that pose the instant the real parent arrived. Still nothing painted, frame after frame.
    expect(() => drawnAt("Orphan")).toThrow();
  });

  it("DROPS the transform channel of a hint whose target was RE-PARENTED before the hint was drained", () => {
    const { raf, tick } = mount();
    // The play layer is streamed from the start and sits AT the scene root, so its global is the identity — the
    // shape that makes this defect visible rather than merely wrong, because an endpoint "lifted" through the
    // identity is its own raw parent-relative numbers.
    const state = localScene([...HAND, { id: "PlayLayer", parentId: "Root", x: 0, y: 0, w: 1920, h: 1080 }]);
    renderer!.reconcile(state);
    expect(drawnAt("Card0")).toEqual({ x: 500, y: 900 });

    // TWO DELTAS, ONE RECONCILE — which is what `pendingHints` is an accumulator FOR, and the ordinary case
    // whenever the client renders slower than the producer streams. The first delta hints the card while it is
    // still in the hand, so its endpoint is relative to Holder0. The second PLAYS it: the producer re-parents the
    // card under the play layer and drives it there itself.
    localScene([], [{ targetId: "Card0", endTransform: [1, 0, 0, 1, 0, -200], endOpacity: 0.5 }], state);
    localScene([{ ...HAND[3], parentId: "PlayLayer", x: 960, y: 440 }], [], state);
    renderer!.reconcile(state);

    // ONLY the transform channel goes: an alpha endpoint is parent-independent, so the same hint's fade still
    // arms — this is a drop of the value the re-parent invalidated, not of the hint.
    // Lifted through the parent the card has NOW, that endpoint is (0, −200): the design origin. The transform
    // channel is dropped instead, so the card paints exactly where the producer put it — this frame…
    expect(drawnAt("Card0")).toEqual({ x: 960, y: 440 });
    // …and every frame after, rather than easing off the top-left corner over the hint's window.
    tick(150);
    raf.flush();
    expect(drawnAt("Card0")).toEqual({ x: 960, y: 440 });
    tick(300);
    raf.flush();
    expect(drawnAt("Card0")).toEqual({ x: 960, y: 440 });
  });

  it("keeps a transform hint whose target was re-parented IN THE SAME DELTA that hinted it", () => {
    const { tick, raf } = mount();
    const state = localScene([...HAND, { id: "PlayLayer", parentId: "Root", x: 300, y: 100, w: 1920, h: 1080 }]);
    renderer!.reconcile(state);

    // The producer re-parents and hints in one breath — the ordinary "the card moved house and here is where it
    // is going" delta. The endpoint IS relative to the new parent, so it must still arm and still lift: (300+40,
    // 100+60).
    renderer!.reconcile(
      localScene(
        [{ ...HAND[3], parentId: "PlayLayer", x: 0, y: 0 }],
        [{ targetId: "Card0", endTransform: [1, 0, 0, 1, 40, 60] }],
        state
      )
    );
    tick(400);
    raf.flush();
    expect(drawnAt("Card0")).toEqual({ x: 340, y: 160 });
  });

  it("does not snap at the settle when the producer re-streams the pinned node's unchanged local pose", () => {
    const { raf, tick } = mount();
    const state = localScene(HAND);
    renderer!.reconcile(state);
    renderer!.reconcile(localScene([], [{ targetId: "Card0", endTransform: [1, 0, 0, 1, 0, -200] }], state));

    // Mid-tween the producer keeps streaming the card — with its pose UNCHANGED, because the pin is one-way and the
    // producer has no idea the client is replaying. The pin catch-up must measure that against the same space it
    // recorded its baseline in: comparing a local matrix to a global baseline reads "changed" every single frame
    // and stashes a bogus pose to replay at the settle.
    tick(100);
    renderer!.reconcile(localScene([HAND[3]], [], state));
    tick(100);
    renderer!.reconcile(localScene([HAND[3]], [], state));

    // Past the settle: the card lands on its ENDPOINT, not on a stashed (0, 0).
    tick(200);
    raf.flush();
    expect(drawnAt("Card0")).toEqual({ x: 500, y: 700 });
  });

  it("catches up to a genuinely moved pose at the settle, in rendered coordinates", () => {
    const { raf, tick } = mount();
    const state = localScene(HAND);
    renderer!.reconcile(state);
    renderer!.reconcile(localScene([], [{ targetId: "Card0", endTransform: [1, 0, 0, 1, 0, -200] }], state));

    // The producer moves the card 50px down its holder while the pin owns it. That IS fresh, so the catch-up
    // applies it at the settle — as the global (500, 950) the walk would have baked, not as the raw local (0, 50).
    tick(100);
    renderer!.reconcile(localScene([{ ...HAND[3], y: 50 }], [], state));

    tick(400);
    raf.flush();
    expect(drawnAt("Card0")).toEqual({ x: 500, y: 950 });
  });
});

describe("cosmetic offsets", () => {
  let offsetRaf: { pending: number; flush: () => number };
  let drawn: ReturnType<typeof watchDrawnQuads>;
  const ART = [0, 0, 1] as const;
  const ROW = [0, 1, 1] as const;

  function mount(): HTMLElement {
    stubCanvasContext();
    offsetRaf = stubRaf();
    drawn = watchDrawnQuads();
    selectCanvasStage();
    const stage = stageAt(1920, 1080, 1);
    renderer = createMirrorRendererFor(stage, defsEl())!;
    return stage;
  }

  /**
   * A fill's drawn matrix once the frame has run — the stage folds cosmetic offset writes into its next frame — in
   * CSS `matrix()` spelling. Float32 rounding is undone to the 1/1000 px the fixtures are written in.
   */
  function drawnMatrix(fill: readonly [number, number, number]): string {
    offsetRaf.flush();
    const m = drawn.quadMatrix(...fill).map((v) => Math.round(v * 1000) / 1000);
    return `matrix(${m.join(", ")})`;
  }

  /** The card's arted child carries the INHERITED offset, so it is the honest read of what the lift did. */
  function artY(_stage: HTMLElement): string {
    return drawnMatrix(ART);
  }

  it("lifts a held card AND everything under it, without moving what a tap sends to the game", () => {
    const stage = mount();
    renderer!.reconcile(
      sceneOf([
        { id: "Root", parentId: null, w: 1920, h: 1080 },
        { id: "Card", parentId: "Root", nodeType: "Game.NCard", x: 800, y: 900, w: 240, h: 338, mouseFilter: 0 },
        { id: "CardArt", parentId: "Card", x: 0, y: 0, w: 240, h: 338, fillColor: { r: 0, g: 0, b: 1, a: 1 } }
      ])
    );
    // A peek lifts unconditionally, by the DOM path's own 120px.
    renderer!.setHeldCard("Card", 900, 1000, "peek");
    expect(artY(stage)).toBe("matrix(1, 0, 0, 1, 800, 780)"); // 900 - 120, INHERITED by the child

    // The GAME rect is untouched: the lift is cosmetic and must never change what a tap resolves to.
    expect(renderer!.interactiveRects()[0].transform).toEqual([1, 0, 0, 1, 800, 900]);

    renderer!.setHeldCard(null, 0, 0);
    expect(artY(stage)).toBe("matrix(1, 0, 0, 1, 800, 900)");
  });

  // --- a targeting card is never lifted ------------------------------------------------------------------
  //
  // The DOM backend has had this branch since the lift existed; the canvas shipped with two (peek, play-zone) and a
  // header claiming byte-for-byte parity. The user's report is the difference: a card being AIMED sits raised above
  // the finger with its arrow out, when it should stay flat so the arrow's tip reads at the finger.


  /** A card in hand plus a targeting arrow that starts hidden — the shape a combat scene streams. */
  function targetingScene(): MirrorState {
    return sceneOf([
      { id: "Root", parentId: null, w: 1920, h: 1080 },
      { id: "Card", parentId: "Root", nodeType: "Game.NCard", x: 800, y: 900, w: 240, h: 338, mouseFilter: 0 },
      { id: "CardArt", parentId: "Card", x: 0, y: 0, w: 240, h: 338, fillColor: { r: 0, g: 0, b: 1, a: 1 } },
      { id: "Arrow", parentId: "Root", nodeType: "Combat.NTargetingArrow", x: 0, y: 0, w: 8, h: 8, visible: false }
    ]);
  }

  function setArrowVisible(state: MirrorState, visible: boolean): void {
    sceneOf([{ id: "Arrow", parentId: "Root", nodeType: "Combat.NTargetingArrow", x: 0, y: 0, w: 8, h: 8, visible }], state);
  }

  it("drops a DRAG's lift while a targeting arrow is out, and takes it back when the arrow goes", () => {
    const stage = mount();
    const state = targetingScene();
    renderer!.reconcile(state);

    // A fresh grab lifts off the pickup, by the DOM path's own 300px.
    renderer!.setHeldCard("Card", 900, 1000, "drag");
    expect(artY(stage)).toBe("matrix(1, 0, 0, 1, 800, 600)");

    // The game raises the arrow. Same finger, same zone — the card must go flat, on the reconcile's own
    // unconditional re-decide, without waiting for the finger to move.
    setArrowVisible(state, true);
    renderer!.reconcile(state);
    expect(artY(stage)).toBe("matrix(1, 0, 0, 1, 800, 900)");

    // …and the toggle runs the other way too: the arrow goes, the lift comes back.
    setArrowVisible(state, false);
    renderer!.reconcile(state);
    expect(artY(stage)).toBe("matrix(1, 0, 0, 1, 800, 600)");
  });

  it("re-decides mid-hold on the next finger move as well as on the delta", () => {
    const stage = mount();
    const state = targetingScene();
    renderer!.reconcile(state);
    renderer!.setHeldCard("Card", 900, 1000, "drag");
    setArrowVisible(state, true);
    // No reconcile: the finger reports first. The lift is re-derived from the live state either way.
    renderer!.setHeldCard("Card", 900, 990, "drag");
    expect(artY(stage)).toBe("matrix(1, 0, 0, 1, 800, 900)");
  });

  it("a PEEK still lifts with the arrow out — the DOM's branch order, verbatim", () => {
    const stage = mount();
    const state = targetingScene();
    setArrowVisible(state, true);
    renderer!.reconcile(state);
    // A long-press peek is not an aim: the game pops the focused card up and the still finger must stop covering
    // it. The DOM tests `peek` before the arrow, and so does this.
    renderer!.setHeldCard("Card", 900, 1000, "peek");
    expect(artY(stage)).toBe("matrix(1, 0, 0, 1, 800, 780)");
  });

  it("the arrow rule holds ANYWHERE, not only in the play zone", () => {
    const stage = mount();
    const state = targetingScene();
    setArrowVisible(state, true);
    renderer!.reconcile(state);
    // Dragged high above the play-zone line — where a non-targeting card is lifted — and still flat. This is the
    // DOM rule rather than the report's "in the playable area" phrasing; parity with the arm the player compares
    // against wins, and it is the arm that matches the game.
    renderer!.setHeldCard("Card", 900, 200, "drag");
    expect(artY(stage)).toBe("matrix(1, 0, 0, 1, 800, 900)");
  });

  it("a NEW GRAB re-asks from the live scene rather than keeping the last gesture's answer", () => {
    const stage = mount();
    const state = targetingScene();
    setArrowVisible(state, true);
    renderer!.reconcile(state);
    renderer!.setHeldCard("Card", 900, 1000, "drag");
    expect(artY(stage)).toBe("matrix(1, 0, 0, 1, 800, 900)");

    // The aim ends. Mutated in place WITHOUT a revision bump, which is the only way to observe the invalidation
    // at all: it stands for the DOM clearing `activeTargetingArrows` in its own `setHeldCard`, so the previous
    // gesture can never decide this one's first frame.
    state.nodes.get("Arrow")!.visible = false;
    renderer!.setHeldCard(null, 0, 0);
    renderer!.setHeldCard("Card", 900, 1000, "drag");
    expect(artY(stage)).toBe("matrix(1, 0, 0, 1, 800, 600)");
  });

  it("leaves the play-zone rule alone: a drag that returns to the hand is flat with no arrow anywhere", () => {
    const stage = mount();
    const state = targetingScene();
    renderer!.reconcile(state);
    renderer!.setHeldCard("Card", 900, 1000, "drag"); // picked up, lifted
    expect(artY(stage)).toBe("matrix(1, 0, 0, 1, 800, 600)");
    renderer!.setHeldCard("Card", 900, 100, "drag"); // up into the play zone — latches
    expect(artY(stage)).toBe("matrix(1, 0, 0, 1, 800, 600)");
    renderer!.setHeldCard("Card", 900, 1040, "drag"); // …and back down to the hand
    expect(artY(stage)).toBe("matrix(1, 0, 0, 1, 800, 900)");
  });

  it("parks a local offset over the same channel and reads back what the walk baked", () => {
    mount();
    renderer!.reconcile(
      sceneOf([
        { id: "Root", parentId: null, w: 1920, h: 1080 },
        { id: "Scroller", parentId: "Root", x: 100, y: 240, w: 400, h: 600 },
        { id: "Row", parentId: "Scroller", x: 0, y: 60, w: 400, h: 60, fillColor: { r: 0, g: 1, b: 1, a: 1 } }
      ])
    );
    renderer!.applyLocalOffset("Scroller", -128.456);
    expect(drawnMatrix(ROW)).toBe("matrix(1, 0, 0, 1, 100, 171.544)");
    // The READ half reports the PARENT-RELATIVE baked Y (240 under a root at 0), which is what the eager-scroll
    // engine composes its offset against — and it excludes the offset itself, exactly as the DOM path's does.
    expect(renderer!.scrollRenderedY("Scroller")).toBe(240);
    expect(renderer!.scrollRenderedY("NotAThing")).toBeNull();

    // The deadband: below 0.01 the offset goes back to exactly zero rather than to a near-zero the gates would
    // read back as "moved". The frame flush is the COALESCER: this is the second write of the same frame, so its
    // build is folded into the frame boundary rather than paid for on the spot (see `writeLocalOffset`).
    renderer!.applyLocalOffset("Scroller", 0.001);
    expect(drawnMatrix(ROW)).toBe("matrix(1, 0, 0, 1, 100, 300)");
  });

  // THE CAPTURE SEED. `scrollRenderedY` answers out of the build's captured globals, and the eager
  // engine asks it on the FIRST frame of a gesture, before it has ever written an offset. Seeding the capture set
  // from the offsets alone therefore answered "I don't know" exactly when it mattered (and again after every
  // settle, since a zero offset deletes its entry), which is the 233px first-gesture dip.
  it("banks where it painted a scroll container before anyone has scrolled it", () => {
    mount();
    renderer!.reconcile(
      sceneOf([
        { id: "Root", parentId: null, w: 1920, h: 1080 },
        { id: "MapScreen", parentId: "Root", nodeType: "MegaCrit.Sts2.Core.Nodes.Screens.Map.NMapScreen", w: 1920, h: 1080 },
        { id: "TheMap", parentId: "MapScreen", name: "TheMap", y: -600, w: 1920, h: 3240 },
        { id: "Path", parentId: "TheMap", y: -600, w: 400, h: 60, text: "path" }
      ])
    );
    // No offset has been written and none ever will be in this test: the container is captured because it IS a
    // scroll container.
    expect(renderer!.scrollRenderedY("TheMap")).toBe(-600);
    // …and the seed is exactly that — a node nobody scrolls is still not captured.
    expect(renderer!.scrollRenderedY("Path")).toBeNull();
  });

  it("keeps banking it across a settle, when the offset entry is deleted again", () => {
    mount();
    const scene = sceneOf([
      { id: "Root", parentId: null, w: 1920, h: 1080 },
      { id: "Grid", parentId: "Root", nodeType: "MegaCrit.Sts2.Core.Nodes.Cards.NCardGrid", y: 80, w: 1920, h: 1002 },
      { id: "Scroll", parentId: "Grid", name: "ScrollContainer", x: 175, w: 1570, h: 2400 }
    ]);
    renderer!.reconcile(scene);
    renderer!.applyLocalOffset("Scroll", -240);
    expect(renderer!.scrollRenderedY("Scroll")).toBe(0);
    // The settle: back to rest, which DELETES the cosmetic entry. The capture must survive it, or the next
    // gesture starts blind all over again.
    renderer!.applyLocalOffset("Scroll", 0);
    expect(renderer!.scrollRenderedY("Scroll")).toBe(0);
  });
});

// --- the frame scheduler's arming, through the stage ---------------------------------------------------------------
//
// The scheduler's own arm rules (parks, re-arms, pulls) are `canvasFrameScheduler.spec`'s. What is asserted here is
// that the stage hands it the right demand: none for a still scene, an immediate frame for an idle loop.
describe("the animation scheduler's arming", () => {
  function mount(): {
    stage: HTMLElement;
    raf: ReturnType<typeof stubRaf>;
    timers: ReturnType<typeof stubTimers>;
  } {
    stubCanvasContext();
    const raf = stubRaf();
    const timers = stubTimers();
    vi.stubGlobal("devicePixelRatio", 1);
    selectCanvasStage();
    const stage = stageAt(1920, 1080, 1);
    renderer = createMirrorRendererFor(stage, defsEl())!;
    return { stage, raf, timers };
  }

  function tweenHint(targetId: string, durationMs: number): MirrorState["pendingHints"][number] {
    return {
      targetId,
      property: "position",
      durationMs,
      ease: "Out",
      trans: "Quad",
      endTransform: [1, 0, 0, 1, 1500, 900],
      startTransform: null,
      endOpacity: null,
      startOpacity: null,
      group: null
    } as unknown as MirrorState["pendingHints"][number];
  }

  it("parks completely when nothing is armed — no rAF and no timer", () => {
    const { raf, timers } = mount();
    renderer!.reconcile(paintableScene());
    expect(raf.pending).toBe(0);
    expect(timers.pending).toBe(0);
  });

  it("books an immediate rAF for idle demand — no authored cadence timer anymore", () => {
    let now = 1000;
    vi.spyOn(performance, "now").mockImplementation(() => now);
    const { raf, timers } = mount();
    const state = idlePulseScene();
    renderer!.reconcile(state);

    // No authored cadence cap: an active idle loop is due on every display frame, like DOM's compositor
    // animations, so it books an immediate rAF rather than parking a 30 Hz timer.
    expect(raf.pending).toBe(1);
    expect(timers.pending).toBe(0);

    now += 34;
    raf.flush();
    // The idle tick re-arms itself the same way, frame after frame.
    expect(raf.pending).toBe(1);
    expect(timers.pending).toBe(0);

    state.pendingHints.push(tweenHint("Glow", 4000));
    renderer!.reconcile(state);
    // A genuine action keeps the historical immediate rAF behavior; there is no park left to pre-empt.
    expect(raf.pending).toBe(1);
    expect(timers.pending).toBe(0);
  });
});

// ---------------------------------------------------------------------------------------------------------------
// THE RAISE HAS A TIME DIMENSION
// ---------------------------------------------------------------------------------------------------------------
//
// The DOM raises a hand card by writing a CSS `translate` on its element, and `.mirror-hand-raisable` carries
// `transition: translate 160ms ease-out`, so the raise-all button glides. This stage adds a cosmetic offset the
// walk composes — which had no time in it at all — so the same button teleported every card. `offsetRamp.ts` is
// the module; this is the wiring, and what it has to prove is that the glide RUNS (frames get booked, the pose
// moves, it arrives) and that nothing which did not ask for a ramp got one.
describe("readable-hand raise: the glide", () => {
  let drawn: ReturnType<typeof watchDrawnQuads>;

  function mount(): { stage: HTMLElement; raf: ReturnType<typeof stubRaf>; tick: (ms: number) => void } {
    stubCanvasContext();
    const raf = stubRaf();
    drawn = watchDrawnQuads();
    let clock = 1000;
    vi.spyOn(performance, "now").mockImplementation(() => clock);
    selectCanvasStage();
    const stage = stageAt(1920, 1080, 1);
    renderer = createMirrorRendererFor(stage, defsEl())!;
    return { stage, raf, tick: (ms: number) => (clock += ms) };
  }

  /**
   * A raisable hand with parent-relative matrices: the root, the CardHolderContainer the fan hangs off, and one
   * holder resting BELOW the ramp's start so it takes the whole 119 px lift.
   */
  function handScene(): MirrorState {
    const state = createMirrorState();
    applySceneDelta(
      state,
      parseSceneDelta({
        type: "scene-delta",
        full: true,
        screenType: "run",
        orderedIds: ["Root", "Hand", "CardHolderContainer", "Holder0", "Card0"],
        upserts: [
          { id: "Root", parentId: null, w: 1920, h: 1080 },
          { id: "Hand", parentId: "Root", nodeType: "Game.NPlayerHand", x: 400, y: 1080, w: 1120, h: 338 },
          { id: "CardHolderContainer", parentId: "Hand", name: "CardHolderContainer", x: 0, y: 0, w: 1120, h: 338 },
          { id: "Holder0", parentId: "CardHolderContainer", nodeType: "Game.NHandCardHolder", x: 100, y: 0, w: 0, h: 0 },
          {
            id: "Card0",
            parentId: "Holder0",
            nodeType: "Game.NCard",
            x: 0,
            y: 0,
            w: 240,
            h: 338,
            mouseFilter: 0,
            fillColor: { r: 1, g: 0, b: 0, a: 1 }
          }
        ].map(wireNode)
      })!
    );
    return state;
  }

  it("uses the current canvas snapshot's painted card owner, never a prior patch footprint", () => {
    const { raf } = mount();
    const state = createMirrorState();
    applySceneDelta(
      state,
      parseSceneDelta({
        type: "scene-delta", full: true, screenType: "run",
        orderedIds: ["Root", "Hand", "CardHolderContainer", "Holder0", "Hitbox0", "Card0", "Glow0", "Holder1", "Hitbox1", "Glow1"],
        upserts: [
          { id: "Root", parentId: null, w: 1920, h: 1080 },
          { id: "Hand", parentId: "Root", nodeType: "Game.NPlayerHand", x: 400, y: 1080, w: 1120, h: 338 },
          { id: "CardHolderContainer", parentId: "Hand", name: "CardHolderContainer", x: 0, y: 0, w: 1120, h: 338 },
          { id: "Holder0", parentId: "CardHolderContainer", nodeType: "Game.NHandCardHolder", x: 100, y: 0, w: 0, h: 0 },
          { id: "Hitbox0", parentId: "Holder0", name: "Hitbox", x: 0, y: 0, w: 300, h: 422, mouseFilter: 0 },
          { id: "Card0", parentId: "Holder0", nodeType: "ColorRect", x: 0, y: 0, w: 300, h: 422, fillColor: { r: 1, g: 0, b: 0, a: 1 } },
          // The real card's glow is wider than its input surface. It paints, but must never create a raise claim
          // outside Holder0's current hitbox/art-overhang footprint.
          { id: "Glow0", parentId: "Holder0", nodeType: "ColorRect", x: 300, y: 0, w: 100, h: 422, fillColor: { r: 1, g: 1, b: 0, a: 1 } },
          // This later neighbour's glow covers Holder0's face, while Holder1's own hitbox is elsewhere. The
          // provenance walk must skip it and continue down to Holder0's correctly bounded card paint.
          { id: "Holder1", parentId: "CardHolderContainer", nodeType: "Game.NHandCardHolder", x: 600, y: 0, w: 0, h: 0 },
          { id: "Hitbox1", parentId: "Holder1", name: "Hitbox", x: 0, y: 0, w: 300, h: 422, mouseFilter: 0 },
          { id: "Glow1", parentId: "Holder1", nodeType: "ColorRect", x: -500, y: 0, w: 300, h: 422, fillColor: { r: 0, g: 1, b: 0, a: 1 } },
        ].map(wireNode),
      })!,
    );
    renderer!.setRaiseHandCards(true);
    renderer!.reconcile(state);
    raf.flush();
    const rects = renderer!.interactiveRects();
    const hit = rects.find((r) => r.id === "Hitbox0");
    if (!hit) throw new Error(`missing hitbox ${JSON.stringify(rects)}`);
    const probeX = hit.transform[4] + hit.localRect.x + hit.localRect.width / 2 + hit.spreadDx;
    const probeY = hit.transform[5] + hit.localRect.y + hit.localRect.height / 2 + hit.raiseDy;
    expect(renderer!.raisedHandVisualClaimAt?.(probeX, probeY)).toEqual({ ownerId: "Holder0" });
    expect(renderer!.raisedHandTouchTargetClaim?.("Card0")).toEqual({ ownerId: "Holder0" });
    expect(renderer!.raisedHandTouchTargetClaim?.("missing-card")).toBeNull();
    expect(renderer!.raisedHandVisualClaimAt?.(probeX + hit.localRect.width / 2 + 50, probeY)).toBeNull();

    // A direct transform patch publishes a NEW DrawnSceneSnapshot. The old footprint must not survive through the
    // interaction sidecar cache, while the newly painted position names the same holder.
    applySceneDelta(state, parseSceneDelta({
      type: "scene-delta", full: false, screenType: "run",
      upserts: [wireNode({ id: "Holder0", parentId: "CardHolderContainer", nodeType: "Game.NHandCardHolder", x: 600, y: 0, w: 0, h: 0 })],
    })!);
    renderer!.reconcile(state);
    raf.flush();
    expect(renderer!.raisedHandVisualClaimAt?.(probeX, probeY)).toBeNull();
    expect(renderer!.raisedHandVisualClaimAt?.(probeX + 500, probeY)).toEqual({ ownerId: "Holder0" });
  });

  it("bridges an exact top touch target after its focused holder settles at native dy zero", () => {
    const { raf } = mount();
    const state = createMirrorState();
    applySceneDelta(
      state,
      parseSceneDelta({
        type: "scene-delta", full: true, screenType: "run",
        orderedIds: ["Root", "Hand", "CardHolderContainer", "Holder0", "Hitbox0", "Card0", "Holder1", "Hitbox1", "Card1"],
        upserts: [
          { id: "Root", parentId: null, w: 1920, h: 1080 },
          { id: "Hand", parentId: "Root", nodeType: "Game.NPlayerHand", x: 400, y: 1080, w: 1120, h: 338 },
          { id: "CardHolderContainer", parentId: "Hand", name: "CardHolderContainer", x: 0, y: 0, w: 1120, h: 338 },
          { id: "Holder0", parentId: "CardHolderContainer", nodeType: "Game.NHandCardHolder", x: 100, y: -209, w: 0, h: 0 },
          { id: "Hitbox0", parentId: "Holder0", name: "Hitbox", x: 0, y: 0, w: 300, h: 422, mouseFilter: 0 },
          { id: "Card0", parentId: "Holder0", nodeType: "Game.NCard", x: 0, y: 0, w: 300, h: 422, mouseFilter: 0 },
          { id: "Holder1", parentId: "CardHolderContainer", nodeType: "Game.NHandCardHolder", x: 600, y: -50, w: 0, h: 0 },
          { id: "Hitbox1", parentId: "Holder1", name: "Hitbox", x: 0, y: 0, w: 300, h: 422, mouseFilter: 0 },
          { id: "Card1", parentId: "Holder1", nodeType: "Game.NCard", x: 0, y: 0, w: 300, h: 422, mouseFilter: 0 },
        ].map(wireNode),
      })!,
    );
    renderer!.setRaiseHandCards(true);
    renderer!.reconcile(state);
    raf.flush();

    const rects = renderer!.interactiveRects();
    expect(rects.find((rect) => rect.id === "Hitbox0")?.raiseDy).toBe(0);
    expect(rects.find((rect) => rect.id === "Hitbox1")?.raiseDy).toBe(-HAND_RAISE_PX);
    expect(renderer!.raisedHandTouchTargetClaim?.("Card0")).toEqual({ ownerId: "Holder0" });
  });

  /** The card's own drawn Y in the admitted list — the holder is a zero-size anchor and paints nothing. */
  function cardY(): number {
    return drawn.quadMatrix(1, 0, 0)[5];
  }

  it("GLIDES the hand up over 160 ms instead of teleporting it", () => {
    const { raf, tick } = mount();
    renderer!.reconcile(handScene());
    const rest = cardY();

    // The flip is leg 1 of the timing rule: the whole hand moves on the DOM's own 160 ms ease-out.
    renderer!.setRaiseHandCards(true);
    // THE DEFECT THIS PINS: before the ramp, this same call painted the full lift on the spot.
    expect(cardY()).toBe(rest);
    expect(raf.pending).toBeGreaterThan(0); // …and it booked the frames to draw the glide

    tick(80);
    raf.flush();
    const midway = cardY();
    expect(midway).toBeLessThan(rest);
    expect(midway).toBeGreaterThan(rest - HAND_RAISE_PX);
    // Ease-OUT: past halfway by the halfway point.
    expect(rest - midway).toBeGreaterThan(HAND_RAISE_PX / 2);

    tick(80);
    raf.flush();
    expect(cardY()).toBe(rest - HAND_RAISE_PX); // arrived, exactly

    // …and it lets go: nothing is left booked for a ramp that has arrived.
    raf.flush();
    tick(200);
    expect(raf.flush()).toBe(0);
  });

  it("glides back DOWN when the mode goes off", () => {
    const { raf, tick } = mount();
    renderer!.reconcile(handScene());
    const rest = cardY();
    renderer!.setRaiseHandCards(true);
    tick(200);
    raf.flush();
    expect(cardY()).toBe(rest - HAND_RAISE_PX);

    renderer!.setRaiseHandCards(false);
    expect(cardY()).toBe(rest - HAND_RAISE_PX); // still up on the frame the flip lands
    tick(80);
    raf.flush();
    expect(cardY()).toBeGreaterThan(rest - HAND_RAISE_PX);
    expect(cardY()).toBeLessThan(rest);
    tick(80);
    raf.flush();
    expect(cardY()).toBe(rest);
  });

  it("leaves every OTHER cosmetic offset a step function — the held-card lift is still instant", () => {
    const { raf } = mount();
    renderer!.reconcile(
      sceneOf([
        { id: "Root", parentId: null, w: 1920, h: 1080 },
        { id: "Card", parentId: "Root", nodeType: "Game.NCard", x: 800, y: 900, w: 240, h: 338, mouseFilter: 0 },
        { id: "CardArt", parentId: "Card", x: 0, y: 0, w: 240, h: 338, fillColor: { r: 0, g: 0, b: 1, a: 1 } }
      ])
    );
    // A peek passes no timing, so its whole 120 px lands on the very next frame, not over a ramp.
    renderer!.setHeldCard("Card", 900, 1000, "peek");
    raf.flush();
    expect(drawn.quadMatrix(0, 0, 1)[5]).toBe(780);
  });
});
