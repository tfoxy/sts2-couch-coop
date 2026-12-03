import { afterEach, describe, expect, it, vi } from "vitest";
import { webcrypto } from "node:crypto";
import { createClipRectView, createDrawList, createQuadView } from "@godot-scene-web/canvas";
import type { StageScenePlan, StageTextRecord } from "@/mirror/renderer/stage/stageTypes";
import type { ProducerExecutorEvent } from "./producerBuildReasons";
import { createRustDrawListExecutor } from "./createRustDrawListExecutor";
import { createCouchCanvasProfile } from "./couchCanvasProfile";
import { ensureFontFace } from "@/mirror/fonts";

const moduleUrl = (source: string) => `data:text/javascript,${encodeURIComponent(source)}`;

afterEach(() => {
  vi.restoreAllMocks();
  vi.unstubAllGlobals();
  vi.unstubAllEnvs();
  window.history.replaceState({}, "", "/");
  delete (globalThis as Record<string, unknown>).__rustProjectionTest;
  delete (window as unknown as Record<string, unknown>).__mirrorRustStats;
  delete (window as unknown as Record<string, unknown>).__mirrorRustRollbackProbe;
});

describe("Rust execution phase diagnostic", () => {
  it("drops queued submissions across suspension and retains the engine for a fresh full frame", async () => {
    let release!: (value: string) => void;
    const result = JSON.stringify({ presented: true, revision: 1, draws: 1, resourcePending: 0, unsupportedCommands: 0 });
    const engine = {
      backend: "WebGL2", resize: () => {}, dispose: vi.fn(), upload_rgba_batch: () => 0,
      admit_scene: vi.fn(() => JSON.stringify({ accepted: true, revision: 1, unsupportedCommands: 0, resourcePending: 0 })),
      apply_patch: () => "{}", present: vi.fn().mockImplementationOnce(() => new Promise<string>(resolve => { release = resolve; }))
        .mockResolvedValue(result),
    };
    (globalThis as Record<string, unknown>).__rustProjectionTest = { engine };
    vi.stubEnv("VITE_RUST_PROTOTYPE_MODULE_URL", moduleUrl(
      "export default async function init(){return {}};export class RustRenderer{static async create(){return globalThis.__rustProjectionTest.engine}}",
    ));
    vi.stubEnv("VITE_RUST_SCENE_SERIALIZER_URL", moduleUrl(
      "export function encodeRustScene(){return {bytes:new Uint8Array([1]),scene:{version:2,revision:1,resources:[],commands:[]},resources:[],textUploads:[],unsupportedCommands:0}};export function encodeRustPatch(){return null};export function encodeRustResources(){return new Uint8Array(0)}",
    ));
    const renderer = await createRustDrawListExecutor({ canvas: document.createElement("canvas"), width: 1,
      height: 1, designWidth: 1, designHeight: 1, onInvalidate: () => {} });
    try {
      const list = createDrawList<string>(); const quad = createQuadView(); quad.w = quad.h = 1; list.pushQuad(quad);
      const active = renderer.render(list, []);
      await vi.waitFor(() => expect(engine.present).toHaveBeenCalledOnce());
      const queued = renderer.render(list, []);
      renderer.invalidatePendingPresentations?.();
      const fresh = renderer.render(list, []);
      release(result);
      expect(await active).toBe(false);
      expect(await queued).toBe(false);
      expect(await fresh).toBe(true);
      expect(engine.admit_scene).toHaveBeenCalledTimes(2);
      expect(engine.present).toHaveBeenCalledTimes(2);
      expect(engine.dispose).not.toHaveBeenCalled();
    } finally { renderer.dispose(); }
  });

  it("presents supported drawings after another drawing's texture fails", async () => {
    window.history.replaceState({}, "", "/?rustDiagnostics=1");
    vi.stubGlobal("fetch", vi.fn().mockResolvedValue({ ok: false, status: 404, statusText: "Not Found" }));
    const admit = vi.fn(() => JSON.stringify({ accepted: true, revision: 1, unsupportedCommands: 0, resourcePending: 0 }));
    (globalThis as Record<string, unknown>).__rustProjectionTest = { engine: {
      backend: "WebGL2", resize: () => {}, dispose: () => {}, upload_rgba_batch: () => 0,
      admit_scene: admit, apply_patch: () => "{}",
      present: async () => JSON.stringify({ presented: true, revision: 1, draws: 1,
        resourcePending: 0, unsupportedCommands: 0 }),
    } };
    vi.stubEnv("VITE_RUST_PROTOTYPE_MODULE_URL", moduleUrl(
      "export default async function init(){return {}};export class RustRenderer{static async create(){return globalThis.__rustProjectionTest.engine}}",
    ));
    vi.stubEnv("VITE_RUST_SCENE_SERIALIZER_URL", moduleUrl(
      "export function encodeRustScene(input){const omitted=!input.resolveTexture('/lost.png');return {bytes:new Uint8Array([1]),scene:{version:2,revision:1,width:1,height:1,designWidth:1,designHeight:1,resources:[],commands:[{id:'supported',kind:'quad'}]},resources:[],textUploads:[],unsupportedCommands:omitted?1:0,omittedKinds:omitted?{unresolvedResource:1}:{}}};export function encodeRustPatch(){return null};export function encodeRustResources(){return new Uint8Array(0)}",
    ));
    const renderer = await createRustDrawListExecutor({ canvas: document.createElement("canvas"), width: 1,
      height: 1, designWidth: 1, designHeight: 1, onInvalidate: () => {} });
    try {
      const list = createDrawList<string>();
      const quad = createQuadView(); quad.w = quad.h = quad.srcW = quad.srcH = 1;
      list.pushQuad(quad, "/lost.png"); list.pushQuad(quad);
      expect(await renderer.render(list, [])).toBe(false);
      await vi.waitFor(() => expect(renderer.stats.textureFailures).toBe(1));
      expect(await renderer.render(list, [])).toBe(true);
      expect(admit).toHaveBeenCalledOnce();
      expect((window as unknown as { __mirrorRustStats: () => { omittedKinds: Record<string, number> } }).__mirrorRustStats()
        .omittedKinds).toMatchObject({ unresolvedResource: 1 });
    } finally { renderer.dispose(); }
  });

  it("rasterizes Bitmap text on a CPU-backed ink canvas unless rustTextInkReadFrequently=0", async () => {
    vi.stubEnv("VITE_RUST_PROTOTYPE_MODULE_URL", moduleUrl(
      "export default async function init(){return {}};export class RustRenderer{static async create(){return globalThis.__rustProjectionTest.engine}}",
    ));
    vi.stubEnv("VITE_RUST_SCENE_SERIALIZER_URL", moduleUrl(
      "export function encodeRustScene(){return {bytes:new Uint8Array([1]),scene:{version:2,revision:1,resources:[],commands:[]},resources:[],textUploads:[],unsupportedCommands:0}};" +
      "export function encodeRustPatch(){return null};export function encodeRustResources(){return new Uint8Array(0)}",
    ));
    for (const [search, expected] of [["/?rustDiagnostics=1", true], ["/?rustDiagnostics=1&rustTextInkReadFrequently=0", false]] as const) {
      window.history.replaceState({}, "", search);
      (globalThis as Record<string, unknown>).__rustProjectionTest = { engine: {
        backend: "WebGL2", resize: () => {}, dispose: () => {}, upload_rgba_batch: () => 0,
        admit_scene: () => "{}", apply_patch: () => "{}", present: async () => "{}",
      } };
      const renderer = await createRustDrawListExecutor({ canvas: document.createElement("canvas"), width: 1,
        height: 1, designWidth: 1, designHeight: 1, onInvalidate: () => {} });
      try {
        expect((window as unknown as { __mirrorRustStats: () => { textInkReadFrequently: boolean } }).__mirrorRustStats()
          .textInkReadFrequently).toBe(expected);
      } finally { renderer.dispose(); }
    }
  });

  it("presents supported content when the serializer omits two unsupported drawings", async () => {
    window.history.replaceState({}, "", "/?rustDiagnostics=1");
    const admit = vi.fn(() => JSON.stringify({ accepted: true, revision: 1, unsupportedCommands: 0, resourcePending: 0 }));
    (globalThis as Record<string, unknown>).__rustProjectionTest = { engine: {
      backend: "WebGL2", resize: () => {}, dispose: () => {}, upload_rgba_batch: () => 0,
      admit_scene: admit, apply_patch: () => "{}",
      present: async () => JSON.stringify({ presented: true, revision: 1, draws: 1,
        resourcePending: 0, unsupportedCommands: 0 }),
    } };
    vi.stubEnv("VITE_RUST_PROTOTYPE_MODULE_URL", moduleUrl(
      "export default async function init(){return {}};export class RustRenderer{static async create(){return globalThis.__rustProjectionTest.engine}}",
    ));
    vi.stubEnv("VITE_RUST_SCENE_SERIALIZER_URL", moduleUrl(
      "export function encodeRustScene(){return {bytes:new Uint8Array([1]),scene:{version:2,revision:1,width:1,height:1,designWidth:1,designHeight:1,resources:[],commands:[{id:'q',kind:'quad'}]},resources:[],textUploads:[],unsupportedCommands:2,omittedKinds:{polyline:2}}};export function encodeRustPatch(){return null};export function encodeRustResources(){return new Uint8Array(0)}",
    ));
    const renderer = await createRustDrawListExecutor({ canvas: document.createElement("canvas"), width: 1,
      height: 1, designWidth: 1, designHeight: 1, onInvalidate: () => {} });
    const list = createDrawList<string>();
    const quad = createQuadView(); quad.w = quad.h = quad.srcW = quad.srcH = 1; list.pushQuad(quad);
    expect(await renderer.render(list, [])).toBe(true);
    expect(admit).toHaveBeenCalledOnce();
    expect(renderer.stats.scenePreflightFailures).toBe(0);
    expect((window as unknown as { __mirrorRustStats: () => { omittedCommands: number; omittedKinds: Record<string, number> } }).__mirrorRustStats())
      .toMatchObject({ omittedCommands: 2, omittedKinds: { polyline: 2 } });
    renderer.dispose();
  });

  it("joins upload, admission and present to the full tuple and clears refusal identity", async () => {
    const calls: string[] = [];
    const profile = createCouchCanvasProfile(3, "profile-run");
    let identity = "";
    let releasePresent!: () => void;
    const gate = new Promise<void>(resolve => { releasePresent = resolve; });
    let presentCount = 0;
    (globalThis as Record<string, unknown>).__rustProjectionTest = { engine: {
      backend: "WebGL2", resize: () => {}, dispose: () => {},
      set_phase_identity: (run: string, renderer: string, id: number) => {
        identity = `${run}/${renderer}/${id}`; calls.push(`identity:${identity}`);
      },
      upload_rgba_batch: () => { calls.push(`upload:${identity}`); return 1; },
      admit_scene: () => { calls.push(`admit:${identity}`); return JSON.stringify({accepted:false,error:"refused",revision:1,resourcePending:0,unsupportedCommands:0}); },
      apply_patch: () => "{}", present: async () => {
        calls.push(`present:${identity}`);
        if (++presentCount === 1) await gate;
        return JSON.stringify({presented:true,revision:1,draws:1,resourcePending:0,unsupportedCommands:0});
      },
    } };
    vi.stubEnv("VITE_RUST_PROTOTYPE_MODULE_URL", moduleUrl(
      "export default async function init(){return {}};export class RustRenderer{static async create(){return globalThis.__rustProjectionTest.engine}}",
    ));
    vi.stubEnv("VITE_RUST_SCENE_SERIALIZER_URL", moduleUrl(
      "export function encodeRustScene(){return {bytes:new Uint8Array([1]),scene:{version:2,revision:1,resources:[],commands:[]},resources:[],textUploads:[{key:'one',width:1,height:1,pixels:new Uint8Array(4)}],unsupportedCommands:0}};export function encodeRustPatch(){return null};export function encodeRustResources(){return new Uint8Array([2])}",
    ));
    const renderer = await createRustDrawListExecutor({canvas:document.createElement("canvas"),width:1,height:1,
      designWidth:1,designHeight:1,onInvalidate:() => {},profile});
    const operation = profile.begin("full-build",1,1);
    const list = createDrawList<string>();
    const quad = createQuadView(); quad.w = quad.h = quad.srcW = quad.srcH = 1; list.pushQuad(quad);
    expect(await renderer.render(list,[],operation)).toBe(false);
    expect(calls).toEqual(["identity:profile-run/3/1","upload:profile-run/3/1","admit:profile-run/3/1","identity:profile-run/3/0"]);
    expect(profile.snapshot().events.some(event => event.eventType === "outcome" && event.outcome === "refused")).toBe(true);
    const presentOnly = profile.begin("present-only",1,1);
    const firstPresent = renderer.presentScene(undefined,presentOnly);
    await vi.waitFor(() => expect(calls).toContain("present:profile-run/3/2"));
    const nextPresent = profile.begin("present-only",1,1);
    const secondPresent = renderer.presentScene(undefined,nextPresent);
    expect(calls).not.toContain("identity:profile-run/3/3");
    releasePresent();
    await Promise.all([firstPresent,secondPresent]);
    expect(calls.slice(-3)).toEqual(["identity:profile-run/3/3","present:profile-run/3/3","identity:profile-run/3/0"]);
    const waits = profile.snapshot().events.filter(event => event.operationId === 2 && event.phase === "couch.present.wait");
    expect(waits.map(event => event.edge)).toEqual(["start","end"]);
    renderer.dispose();
  });
  it("rejects a requested phase capture when WASM glue has no matching hook", async () => {
    window.history.replaceState({}, "", "/?rustExecutionPhases=1");
    (globalThis as Record<string, unknown>).__rustProjectionTest = { engine: { backend: "webgl2" } };
    vi.stubEnv("VITE_RUST_PROTOTYPE_MODULE_URL", moduleUrl(
      "export default async function init(){return {}};export class RustRenderer{static async create(){return globalThis.__rustProjectionTest.engine}}",
    ));
    vi.stubEnv("VITE_RUST_SCENE_SERIALIZER_URL", moduleUrl("export function encodeRustScene(){}"));
    await expect(createRustDrawListExecutor({ canvas: document.createElement("canvas"), width: 1, height: 1,
      designWidth: 1, designHeight: 1, onInvalidate: () => {} }))
      .rejects.toThrow("requires matching WASM glue");
  });
});

describe("Rust image byte ownership", () => {
  it.skipIf(!process.env.COUCHCOOP_SCENE_WEB_ROOT)("packs only a nonzero-offset view with the real RSR1 serializer", async () => {
    const source = new Uint8Array([201, 202, 10, 20, 30, 40, 203, 204]);
    const before = [...source];
    const view = new Uint8Array(source.buffer, 2, 4);
    const modulePath = `${process.env.COUCHCOOP_SCENE_WEB_ROOT}/packages/canvas/src/rust-prototype-scene.ts`;
    const { encodeRustResources } = await vi.importActual<{
      encodeRustResources(items: readonly { key: string; width: number; height: number; pixels: Uint8Array }[]): Uint8Array;
    }>(modulePath);
    const packed = encodeRustResources([{ key: "offset", width: 1, height: 1, pixels: view }]);
    const data = new DataView(packed.buffer, packed.byteOffset, packed.byteLength);
    expect([...packed.subarray(0, 4)]).toEqual([82, 83, 82, 49]); // RSR1
    expect(data.getUint32(4, true)).toBe(1);
    expect(data.getUint32(8, true)).toBe(6);
    expect(data.getUint32(12, true)).toBe(1);
    expect(data.getUint32(16, true)).toBe(1);
    expect(data.getUint32(20, true)).toBe(4);
    expect(new TextDecoder().decode(packed.subarray(24, 30))).toBe("offset");
    expect([...packed.subarray(30)]).toEqual([10, 20, 30, 40]);
    expect([...source]).toEqual(before);
    expect(packed.buffer).not.toBe(source.buffer);
  });

  it.each([[false, false], [false, true], [true, false]])(
    "keeps bitmap, canvas and tinted text bytes through an upload retry (zero copy %s, ink readback %s)",
    async (zeroCopy, inkReadFrequently) => {
    const query = new URLSearchParams({ rustDiagnostics: "1", rustTextInkDiagnostics: "1" });
    if (zeroCopy) query.set("rustZeroCopyPixels", "1");
    query.set("rustTextInkReadFrequently", inkReadFrequently ? "1" : "0");
    if (!zeroCopy && !inkReadFrequently) query.set("rustTextInkCorpus", "1");
    window.history.replaceState({}, "", `/?${query}`);
    if (!zeroCopy && !inkReadFrequently) ensureFontFace("Test", "/font.ttf", "400", "normal");
    const previousFonts = Object.getOwnPropertyDescriptor(document, "fonts");
    let fontReady = Boolean(zeroCopy || inkReadFrequently);
    let fontSetStatus = "loading", faceStatus = fontReady ? "loaded" : "unloaded", faceWeight = "400";
    Object.defineProperty(document, "fonts", { configurable: true, value: {
      get status() { return fontSetStatus; }, ready: Promise.resolve(), check: () => fontReady,
      load: async () => [{ family: "Test", style: "normal", weight: faceWeight,
        stretch: "normal", status: faceStatus }],
      forEach: (callback: (face: unknown) => void) => callback({ family: "Test", style: "normal",
        weight: faceWeight, stretch: "normal", status: faceStatus }),
    } });
    vi.stubGlobal("crypto", webcrypto);
    vi.stubGlobal("__benchDocumentNonce", "ink-document-1");
    const inputBuffers = new Map<string, Uint8ClampedArray>();
    let textColor = [100, 100, 100, 255];
    let measureScale = 1;
    const uploaded: Array<Array<{ key: string; bytes: number[]; buffer: ArrayBufferLike; offset: number; length: number }>> = [];
    const inkCanvases = new WeakSet<HTMLCanvasElement>();
    const contextRequests: Array<{ canvas: HTMLCanvasElement; options: unknown }> = [];
    const base = (key: string) => key === "canvas" ? [12, 34, 56, 78]
      : key === "canvas-updated" ? [22, 33, 44, 55]
      : key === "bitmap" ? [91, 82, 73, 64] : textColor;
    vi.spyOn(HTMLCanvasElement.prototype, "getContext").mockImplementation((function (this: HTMLCanvasElement, _kind: string, options?: unknown) {
      const canvas = this;
      contextRequests.push({ canvas, options });
      let source: (CanvasImageSource & { pixelKey?: string }) | null = null;
      return {
        getContextAttributes() { return { alpha: true, willReadFrequently: Boolean((options as { willReadFrequently?: boolean } | undefined)?.willReadFrequently) }; },
        clearRect() {}, drawImage(value: CanvasImageSource) { source = value as typeof source; },
        getImageData(_x: number, _y: number, width: number, height: number) {
          const key = source?.pixelKey ?? (source instanceof HTMLCanvasElement && inkCanvases.has(source) ? "text" : "unknown");
          const length = width * height * 4;
          const data = new Uint8ClampedArray(new ArrayBuffer(length + 5), 3, length);
          const color = base(key);
          for (let index = 0; index < length; index++) data[index] = color[index % 4];
          inputBuffers.set(key, data);
          return { data };
        },
        measureText(value: string) { return { width: value.length * 8 * measureScale, actualBoundingBoxAscent: 10,
          actualBoundingBoxDescent: 3, fontBoundingBoxAscent: 10, fontBoundingBoxDescent: 3 }; },
        fillText() { inkCanvases.add(canvas); }, strokeText() {},
      } as unknown as CanvasRenderingContext2D;
    }) as never);
    vi.stubGlobal("fetch", async (url: string) => url.includes("/font.ttf")
      ? { ok: true, status: 200, arrayBuffer: async () => new Uint8Array([1, 2, 3, 4]).buffer }
      : { ok: true, status: 200, blob: async () => new Blob(["bitmap"]) });
    let bitmapClosed = 0;
    vi.stubGlobal("createImageBitmap", async () => ({ width: 1, height: 1, pixelKey: "bitmap", close() { bitmapClosed++; } }));
    let failUpload = true;
    (globalThis as Record<string, unknown>).__rustProjectionTest = {
      engine: {
        backend: "WebGL2", resize: () => {},
        upload_rgba_batch: () => { if (failUpload) { failUpload = false; throw new Error("upload failed"); } return 0; },
        admit_scene: () => JSON.stringify({ accepted: true, revision: 1, unsupportedCommands: 0, resourcePending: 0 }),
        apply_patch: () => { throw new Error("unexpected patch"); },
        present: async () => JSON.stringify({ presented: true, revision: 1, draws: 2, resourcePending: 0, unsupportedCommands: 0 }),
        dispose: () => {},
      },
      encode: (input: { drawList: ReturnType<typeof createDrawList<string>>; revision: number;
        resolveText(record: StageTextRecord): { resource: { key: string; width: number; height: number }; pixels: Uint8Array } | null }) => {
        const text = input.resolveText({ key: "label", insertionIndex: 2, text: "T", runs: [{ text: "T", color: "#804020" }],
          transform: [1, 0, 0, 1, 0, 0],
          resourceRevision: '1:{"family":"Test","url":"/font.ttf","weight":"400","style":"normal"}',
          style: { fontFamily: "Test", fontSize: 16, fill: "#ffffff" }, tint: 0x8040ff } as StageTextRecord);
        const resources = ["canvas", "bitmap"].map((key) => ({ key, width: 1, height: 1 }));
        return { bytes: new Uint8Array([input.revision]), scene: { version: 2, revision: input.revision,
          width: 1, height: 1, designWidth: 1, designHeight: 1, commands: [], resources: [...resources, text!.resource] },
          resources: [...resources, text!.resource],
          textUploads: [{ ...text!.resource, pixels: text!.pixels }], unsupportedCommands: 0 };
      },
      encodeResources: (items: Array<{ key: string; pixels: Uint8Array }>) => {
        uploaded.push(items.map(({ key, pixels }) => ({ key, bytes: [...pixels], buffer: pixels.buffer,
          offset: pixels.byteOffset, length: pixels.byteLength })));
        return new Uint8Array([1]);
      },
    };
    vi.stubEnv("VITE_RUST_PROTOTYPE_MODULE_URL", moduleUrl(
      "export default async function init(){return {}};export class RustRenderer{static async create(){return globalThis.__rustProjectionTest.engine}}",
    ));
    vi.stubEnv("VITE_RUST_SCENE_SERIALIZER_URL", moduleUrl(
      "export function encodeRustScene(input){return globalThis.__rustProjectionTest.encode(input)};export function encodeRustPatch(){return null};export function encodeRustResources(items){return globalThis.__rustProjectionTest.encodeResources(items)}",
    ));
    const renderer = await createRustDrawListExecutor({ canvas: document.createElement("canvas"), width: 1, height: 1,
      designWidth: 1, designHeight: 1, startupRendererInstance: 27, onInvalidate: () => {} });
    let source: HTMLCanvasElement | null = document.createElement("canvas"); source.width = source.height = 1;
    (source as HTMLCanvasElement & { pixelKey?: string }).pixelKey = "canvas";
    renderer.bindPixelTexture("canvas", source, 1);
    source = null;
    renderer.prefetch("bitmap");
    await vi.waitFor(() => expect(renderer.textureSize("bitmap")).toEqual({ width: 1, height: 1 }));
    expect(bitmapClosed).toBe(1);
    const list = createDrawList<string>();
    const quad = createQuadView(); quad.w = quad.h = quad.srcW = quad.srcH = 1;
    list.pushQuad(quad, "canvas"); list.pushQuad(quad, "bitmap");
    const text = { key: "label", insertionIndex: 2, text: "T", runs: [{ text: "T", color: "#804020" }],
      transform: [1, 0, 0, 1, 0, 0],
      resourceRevision: '1:{"family":"Test","url":"/font.ttf","weight":"400","style":"normal"}',
      style: { fontFamily: "Test", fontSize: 16, fill: "#ffffff" }, tint: 0x8040ff } as StageTextRecord;
    const beforeRenderMs = performance.now();
    await expect(renderer.render(list, [text])).rejects.toThrow("upload failed");
    expect(await renderer.render(list, [text])).toBe(true);
    expect(uploaded).toHaveLength(2);
    expect(uploaded[1].map(({ key }) => key)).toEqual(["canvas", "bitmap", expect.stringMatching(/^text:label:/)]);
    expect(uploaded[1][0].bytes).toEqual([12, 34, 56, 78]);
    expect(uploaded[1][1].bytes).toEqual([91, 82, 73, 64]);
    expect(uploaded[1][2].bytes.slice(0, 4)).toEqual([50, 25, 100, 255]);
    expect([...inputBuffers.get("canvas")!]).toEqual([12, 34, 56, 78]);
    expect([...inputBuffers.get("bitmap")!]).toEqual([91, 82, 73, 64]);
    expect(new Set(uploaded[1].map(({ buffer }) => buffer)).size).toBe(3);
    for (const resource of uploaded[1]) {
      const input = inputBuffers.get(resource.key.startsWith("text:") ? "text" : resource.key)!;
      expect(resource.length).toBe(input.byteLength);
      expect(resource.offset).toBe(zeroCopy ? 3 : 0);
      expect(resource.buffer === input.buffer).toBe(zeroCopy);
    }
    const replacement = document.createElement("canvas"); replacement.width = replacement.height = 1;
    (replacement as HTMLCanvasElement & { pixelKey?: string }).pixelKey = "canvas-updated";
    renderer.bindPixelTexture("canvas", replacement, 1);
    expect(await renderer.render(list, [text])).toBe(true);
    expect(uploaded).toHaveLength(2);
    renderer.bindPixelTexture("canvas", replacement, 2);
    expect(await renderer.render(list, [text])).toBe(true);
    expect(uploaded[2].map(({ key, bytes }) => ({ key, bytes }))).toEqual([{ key: "canvas", bytes: [22, 33, 44, 55] }]);
    const inkRequests = contextRequests.filter(({ canvas }) => inkCanvases.has(canvas));
    expect(inkRequests).toHaveLength(1);
    expect(inkRequests[0].options).toEqual(inkReadFrequently ? { willReadFrequently: true } : undefined);
    const stats = (window as unknown as { __mirrorRustStats(): {
      zeroCopyPixels: boolean; textInkReadFrequently: boolean;
      textInkLastMissSubmission: { revision: number; cacheMisses: number; rasterCount: number;
        rasterBytes: number; readbackMs: number; rasters: Array<{
        width: number; height: number; rgbaBytes: number; readbackMs: number; failed: boolean }> };
      textInkDiagnosticEventLimit: number; textInkDiagnosticOverflow: boolean;
      textInkTimeOrigin: number; textInkDocumentNonce: string; textInkRendererInstance: number;
      textInkDiagnosticEvents: Array<{ recordKey: string; resourceKey: string; submissionRevision: number;
        sceneRevision: number; startMs: number; endMs: number; width: number; height: number; rgbaBytes: number; outcome: string;
        requestedInkWillReadFrequently: boolean; requestedScratchWillReadFrequently: boolean;
        inkContextAttributes: { willReadFrequently: boolean }; scratchContextAttributes: { willReadFrequently: boolean };
        inkDrawMs: number; scratchConversionMs: number; scratchDrawMs: number;
        getImageDataMs: number; pixelViewMs: number }>;
    } }).__mirrorRustStats();
    expect(stats.zeroCopyPixels).toBe(zeroCopy);
    expect(stats.textInkReadFrequently).toBe(inkReadFrequently);
    expect(stats.textInkLastMissSubmission.revision).toBe(1);
    expect(stats.textInkLastMissSubmission.cacheMisses).toBe(1);
    expect(stats.textInkLastMissSubmission.rasterCount).toBe(1);
    expect(stats.textInkLastMissSubmission.rasters).toHaveLength(1);
    const raster = stats.textInkLastMissSubmission.rasters[0];
    expect(raster.width).toBeGreaterThan(0);
    expect(raster.height).toBeGreaterThan(0);
    expect(raster.rgbaBytes).toBe(raster.width * raster.height * 4);
    expect(raster.readbackMs).toBeGreaterThanOrEqual(0);
    expect(raster.failed).toBe(false);
    expect(stats.textInkLastMissSubmission.rasterBytes).toBe(raster.rgbaBytes);
    expect(stats.textInkLastMissSubmission.readbackMs).toBe(raster.readbackMs);
    expect(stats.textInkDiagnosticOverflow).toBe(false);
    expect(stats.textInkTimeOrigin).toBe(performance.timeOrigin);
    expect(stats.textInkDocumentNonce).toBe("ink-document-1");
    expect(stats.textInkRendererInstance).toBe(27);
    expect(stats.textInkDiagnosticEventLimit).toBeGreaterThan(0);
    expect(stats.textInkDiagnosticEvents).toHaveLength(1);
    const event = stats.textInkDiagnosticEvents[0];
    expect(event.recordKey).toBe("label");
    expect(event.resourceKey).toBe(uploaded[1][2].key);
    expect(event.submissionRevision).toBe(1);
    expect(event.sceneRevision).toBe(1);
    expect(event.startMs).toBeGreaterThanOrEqual(beforeRenderMs);
    expect(event.endMs).toBeGreaterThanOrEqual(event.startMs);
    expect(event.endMs).toBeLessThanOrEqual(performance.now());
    expect({ width: event.width, height: event.height, rgbaBytes: event.rgbaBytes })
      .toEqual({ width: raster.width, height: raster.height, rgbaBytes: raster.rgbaBytes });
    expect(event.outcome).toBe("ready");
    expect(event.requestedInkWillReadFrequently).toBe(inkReadFrequently);
    expect(event.inkContextAttributes.willReadFrequently).toBe(inkReadFrequently);
    expect(event.requestedScratchWillReadFrequently).toBe(true);
    expect(event.scratchContextAttributes.willReadFrequently).toBe(true);
    for (const ms of [event.inkDrawMs, event.scratchConversionMs, event.scratchDrawMs,
      event.getImageDataMs, event.pixelViewMs]) expect(ms).toBeGreaterThanOrEqual(0);
    if (!zeroCopy && !inkReadFrequently) {
      const rasterizationsBeforeReplay = renderer.stats.textRasterizations;
      const corpusHook = (window as unknown as { __mirrorRustTextCorpus: {
        prepareFonts(corpus?: unknown): Promise<{ accepted: boolean; unresolved: number[] }>;
        snapshot(): Promise<{ id: string; count: number; preparedRows: Array<{ rgbaSha256: string; rgbaBytes: number }>;
          preparedFontManifest: { assets: Array<{ sha256: string }> };
          productionCssBeforePreparation: unknown; rows: Array<{ input: { record: StageTextRecord;
          fontAsset: { url: string }; fontSetStatus: string; fontReady: boolean }; measurements: { runAdvances: number[] };
          diagnostic: { requestedInkWillReadFrequently: boolean }; rgbaSha256: string; rgbaBytes: number }> }>;
        replay(corpus: unknown, ink: boolean): Promise<{ sourceId: string; rows: Array<{ rgbaSha256: string;
          diagnostic: { requestedInkWillReadFrequently: boolean } }> }>;
        replayPhone(corpus: unknown, ink: boolean): Promise<{ schema: string; sourceId: string; id: string;
          count: number; zeroCopyPixels: boolean; rows: Array<{ inputSha256: string; rgbaSha256: string;
          observedFont: { matchingFaces: Array<{ status: string }> } }> }>;
        chunk(kind: string, id: string, index: number, offset: number, length: number): { base64: string };
        lastFontMismatch(): { rowIndex: number; recordKey: string; expected: { fontReady: boolean;
          matchingFaces: Array<{ family: string }> }; actual: { fontReady: boolean;
          matchingFaces: Array<{ family: string }> }; checks: { ready: boolean } } | null;
      } }).__mirrorRustTextCorpus;
      fontReady = true; faceStatus = "loaded";
      textColor = [101, 100, 101, 255];
      const preparation = await corpusHook.prepareFonts();
      expect(preparation).toMatchObject({ accepted: true, unresolved: [] });
      const corpus = await corpusHook.snapshot();
      expect(corpus.count).toBe(1);
      expect(corpus.rows[0].input.fontReady).toBe(false);
      expect(corpus.preparedRows).toHaveLength(1);
      expect(corpus.preparedFontManifest.assets).toHaveLength(1);
      expect(corpus.rows[0].input.fontSetStatus).toBe("loading");
      expect(corpus.rows[0].input.record.runs).toEqual([{ text: "T", color: "#804020" }]);
      expect(corpus.rows[0].input.fontAsset.url).toBe("/font.ttf");
      expect(corpus.rows[0].measurements.runAdvances).toEqual([8]);
      expect(corpus.rows[0].diagnostic.requestedInkWillReadFrequently).toBe(false);
      const encoded = corpusHook.chunk("capture", corpus.id, 0, 0, corpus.rows[0].rgbaBytes);
      expect([...Uint8Array.from(atob(encoded.base64), (character) => character.charCodeAt(0))].slice(0, 4))
        .toEqual([50, 25, 100, 255]);
      const preparedBytes = corpusHook.chunk("prepared", corpus.id, 0, 0, corpus.preparedRows[0].rgbaBytes);
      expect(preparedBytes.base64).not.toBe(encoded.base64);
      expect(corpusHook.chunk("capture", "wrong-id", 0, 0, 4)).toBeNull();
      await expect(corpusHook.replay({ ...corpus, id: "wrong-id" }, false))
        .rejects.toThrow("identity mismatch");
      fontSetStatus = "loaded";
      await expect(corpusHook.replay(corpus, false)).resolves.toMatchObject({ sourceId: corpus.id });
      fontReady = false;
      await expect(corpusHook.replay(corpus, false)).rejects.toThrow(/"fontReady":false/);
      expect(corpusHook.lastFontMismatch()).toEqual(expect.objectContaining({
        rowIndex: 0, recordKey: "label", checks: expect.objectContaining({ ready: false }),
        expected: expect.objectContaining({ fontReady: true,
          matchingFaces: [expect.objectContaining({ family: "Test" })] }),
        actual: expect.objectContaining({ fontReady: false,
          matchingFaces: [expect.objectContaining({ family: "Test" })] }),
      }));
      fontReady = true;
      const stable = (value: unknown): unknown => Array.isArray(value) ? value.map(stable)
        : value && typeof value === "object"
          ? Object.fromEntries(Object.keys(value).sort()
            .map((key) => [key, stable((value as Record<string, unknown>)[key])])) : value;
      const digest = async (value: unknown) => [...new Uint8Array(await webcrypto.subtle.digest("SHA-256",
        new TextEncoder().encode(JSON.stringify(stable(value)))))]
        .map((byte) => byte.toString(16).padStart(2, "0")).join("");
      const resign = async (mutate: (changed: Record<string, unknown>) => void, inputChanged = false) => {
        const changed = JSON.parse(JSON.stringify(corpus)) as { id: string; rows: Array<{
          input: Record<string, unknown>; inputSha256: string }>;
          preparedRows: unknown; preparedFontManifest: unknown; productionCssBeforePreparation: unknown };
        mutate(changed as unknown as Record<string, unknown>);
        if (inputChanged) changed.rows[0].inputSha256 = await digest(changed.rows[0].input);
        changed.id = await digest({ rows: changed.rows, preparedRows: changed.preparedRows,
          preparedFontManifest: changed.preparedFontManifest,
          productionCssBeforePreparation: changed.productionCssBeforePreparation });
        return changed;
      };
      const changedAsset = await resign((changed) => {
        const input = (changed.rows as Array<{ input: Record<string, unknown> }>)[0].input;
        (input.fontAsset as Record<string, unknown>).url = "/other-font.ttf";
      }, true);
      await expect(corpusHook.replay(changedAsset, false)).rejects.toThrow("prepared input changed");
      const changedDescriptor = await resign((changed) => {
        (changed.rows as Array<{ input: Record<string, unknown> }>)[0].input.font = "italic 16px Test";
      }, true);
      await expect(corpusHook.replay(changedDescriptor, false)).rejects.toThrow("prepared input changed");
      const wrongBytes = await resign((changed) => {
        const manifest = changed.preparedFontManifest as { assets: Array<{ sha256: string }> };
        manifest.assets[0].sha256 = "0".repeat(64);
      });
      expect(await corpusHook.prepareFonts(wrongBytes)).toMatchObject({ accepted: false, unresolved: [0] });
      await expect(corpusHook.replayPhone(wrongBytes, false)).rejects.toThrow("imported fonts have not been prepared");
      await expect(corpusHook.prepareFonts({ ...corpus, schema: "rust-text-corpus/1" }))
        .rejects.toThrow("identity mismatch");
      const malformed = JSON.parse(JSON.stringify(corpus));
      malformed.rows[0].input.record.text = "changed";
      await expect(corpusHook.prepareFonts(malformed)).rejects.toThrow("identity mismatch");
      const missingAssociation = await resign((changed) => {
        const manifest = changed.preparedFontManifest as { assets: Array<{ registered: { cssRule: string } }> };
        manifest.assets[0].registered.cssRule = "@font-face{}";
      });
      expect(await corpusHook.prepareFonts(missingAssociation)).toMatchObject({ accepted: false, unresolved: [0] });
      faceStatus = "unloaded";
      expect(await corpusHook.prepareFonts(corpus)).toMatchObject({ accepted: false, unresolved: [0] });
      faceStatus = "loaded";
      expect(await corpusHook.prepareFonts(corpus)).toMatchObject({ accepted: true, unresolved: [] });
      fontReady = false;
      await expect(corpusHook.replayPhone(corpus, false)).rejects.toThrow("font unavailable");
      fontReady = true;
      textColor = [101, 100, 102, 255];
      const phoneOff = await corpusHook.replayPhone(corpus, false);
      const phoneOn = await corpusHook.replayPhone(corpus, true);
      expect(phoneOff).toMatchObject({ schema: "rust-text-corpus-phone-replay/1",
        sourceId: corpus.id, count: 1, zeroCopyPixels: false });
      expect(phoneOff.rows[0].rgbaSha256).not.toBe(corpus.preparedRows[0].rgbaSha256);
      expect(phoneOn.rows[0].rgbaSha256).toBe(phoneOff.rows[0].rgbaSha256);
      expect(phoneOff.rows[0].inputSha256).toBe(phoneOn.rows[0].inputSha256);
      expect(phoneOff.rows[0].observedFont.matchingFaces).toEqual([
        expect.objectContaining({ status: "loaded" }),
      ]);
      expect(corpusHook.chunk("phone-off", phoneOff.id, 0, 0, 4).base64)
        .toBe(corpusHook.chunk("phone-on", phoneOn.id, 0, 0, 4).base64);
      expect(corpusHook.chunk("phone-off", phoneOn.id, 0, 0, 4)).toBeNull();
      textColor = [101, 100, 101, 255];
      faceStatus = "unloaded";
      await expect(corpusHook.replayPhone(corpus, false)).rejects.toThrow("font unavailable");
      await expect(corpusHook.replay(corpus, false)).rejects.toThrow("font unavailable");
      faceStatus = "loaded";
      faceWeight = "700";
      await expect(corpusHook.replayPhone(corpus, false)).rejects.toThrow("font unavailable");
      await expect(corpusHook.replay(corpus, false)).rejects.toThrow("font unavailable");
      faceWeight = "400";
      measureScale = 2;
      await expect(corpusHook.replay(corpus, false)).rejects.toThrow("font metrics changed");
      measureScale = 1;
      textColor = [101, 100, 102, 255];
      await expect(corpusHook.replay(corpus, false)).rejects.toThrow("pixels changed");
      textColor = [101, 100, 101, 255];
      const replay = await corpusHook.replay(corpus, true);
      expect(replay.sourceId).toBe(corpus.id);
      expect(corpusHook.lastFontMismatch()).toBeNull();
      expect(replay.rows[0].rgbaSha256).toBe(corpus.preparedRows[0].rgbaSha256);
      expect(replay.rows[0].diagnostic.requestedInkWillReadFrequently).toBe(true);
      expect(renderer.stats.textRasterizations).toBe(rasterizationsBeforeReplay);
    }
    renderer.dispose();
    if (previousFonts) Object.defineProperty(document, "fonts", previousFonts);
    else delete (document as { fonts?: FontFaceSet }).fonts;
  });
});

describe("Rust scene viewport", () => {
  it("uses the widened design size after resize while retaining physical backing size", async () => {
    const resourceEvents: Array<{ name: string; detail: Record<string, unknown> }> = [];
    vi.stubGlobal("__benchDocumentNonce", "document-1");
    vi.stubGlobal("__benchStartupResourceEvent", (name: string, detail: Record<string, unknown>) =>
      resourceEvents.push({ name, detail }));
    const admitted: Array<{ width: number; height: number; designWidth: number; designHeight: number }> = [];
    const resized: Array<[number, number]> = [];
    let presentStarted = false;
    let releasePresent!: () => void;
    const presentGate = new Promise<void>((resolve) => { releasePresent = resolve; });
    (globalThis as Record<string, unknown>).__rustProjectionTest = {
      engine: {
        backend: "WebGL2",
        resize: (width: number, height: number) => resized.push([width, height]),
        upload_rgba_batch: () => 0,
        admit_scene: (bytes: Uint8Array) => {
          admitted.push(JSON.parse(new TextDecoder().decode(bytes)));
          return JSON.stringify({ accepted: true, revision: admitted.length, unsupportedCommands: 0, resourcePending: 0 });
        },
        apply_patch: () => { throw new Error("unexpected patch"); },
        present: async () => {
          if (!presentStarted) { presentStarted = true; await presentGate; }
          return JSON.stringify({ presented: true, revision: admitted.length, draws: 1, resourcePending: 0, unsupportedCommands: 0 });
        },
        dispose: () => {},
      },
      encode: (input: { width: number; height: number; designWidth: number; designHeight: number }) => ({
        bytes: new TextEncoder().encode(JSON.stringify({ width: input.width, height: input.height,
          designWidth: input.designWidth, designHeight: input.designHeight, resources: [] })),
        resources: [], textUploads: [], unsupportedCommands: 0,
      }),
    };
    vi.stubEnv("VITE_RUST_PROTOTYPE_MODULE_URL", moduleUrl(
      "export default async function init(){return {}};export class RustRenderer{static async create(){return globalThis.__rustProjectionTest.engine}}",
    ));
    vi.stubEnv("VITE_RUST_SCENE_SERIALIZER_URL", moduleUrl(
      "export function encodeRustScene(input){return globalThis.__rustProjectionTest.encode(input)};export function encodeRustPatch(){return null};export function encodeRustResources(){return new Uint8Array(0)}",
    ));
    const canvas = document.createElement("canvas");
    const renderer = await createRustDrawListExecutor({ canvas, width: 1748, height: 983,
      designWidth: 1920, designHeight: 1080, startupRendererInstance: 99, onInvalidate: () => {} });
    const list = createDrawList<string>();
    const quad = createQuadView(); quad.w = quad.h = quad.srcW = quad.srcH = 10;
    list.pushQuad(quad);
    const firstPresent = renderer.render(list);
    await vi.waitFor(() => expect(presentStarted).toBe(true));
    renderer.resize(2294, 983, 1, 2520, 1080);
    const resizedPresent = renderer.render(list);
    expect(resized).toEqual([]);
    releasePresent();
    expect(await firstPresent).toMatchObject({ presented: true, revision: 1, completedFrames: 1 });
    expect(await resizedPresent).toMatchObject({ presented: true, revision: 2, completedFrames: 2 });
    expect(resourceEvents.filter((event) => event.name === "present").map((event) => event.detail))
      .toMatchObject([
        { documentNonce: "document-1", rendererInstance: 99, backendRevision: 1, completedFrames: 1 },
        { documentNonce: "document-1", rendererInstance: 99, backendRevision: 2, completedFrames: 2 },
      ]);
    expect(admitted).toEqual([
      { width: 1748, height: 983, designWidth: 1920, designHeight: 1080, resources: [] },
      { width: 2294, height: 983, designWidth: 2520, designHeight: 1080, resources: [] },
    ]);
    expect(resized).toEqual([[2294, 983]]);
    renderer.dispose();
  });

  it("uses typed scene patches, defers full JSON on patch frames, and exposes rollback counters", async () => {
    window.history.replaceState({}, "", "/?rustDiagnostics=1");
    const patches: Array<[unknown, unknown]> = [];
    let presents = 0, acceptedRevision = 0, fullSceneEncodes = 0;
    const scene = (input: { width: number; height: number; designWidth: number; designHeight: number; revision: number }) => ({
      version: 2 as const, revision: input.revision, width: input.width, height: input.height,
      designWidth: input.designWidth, designHeight: input.designHeight, resources: [], commands: [],
    });
    (globalThis as Record<string, unknown>).__rustProjectionTest = {
      engine: {
        backend: "WebGL2", resize: () => {}, upload_rgba_batch: () => 0,
        admit_scene: (bytes: Uint8Array) => {
          acceptedRevision = JSON.parse(new TextDecoder().decode(bytes)).revision;
          return JSON.stringify({ accepted: true, revision: acceptedRevision, unsupportedCommands: 0, resourcePending: 0 });
        },
        apply_patch: (bytes: Uint8Array) => {
          try {
            const patch = JSON.parse(new TextDecoder().decode(bytes));
            if (patch.version === 1) {
              if (patch.baseRevision !== acceptedRevision) return JSON.stringify({ accepted: false, error: "stale base revision" });
              acceptedRevision = patch.revision;
            }
          } catch { acceptedRevision++; }
          return JSON.stringify({ accepted: true, revision: acceptedRevision, unsupportedCommands: 0, resourcePending: 0 });
        },
        present: async () => {
          presents++;
          return JSON.stringify({ presented: true, revision: acceptedRevision, draws: 1, resourcePending: 0, unsupportedCommands: 0,
            drawCalls: presents * 7, bufferCreations: 2, textureCreations: 3, uploadBytes: 99,
            completedPresents: presents, wasmCalls: presents * 4, instanceUploadBytes: presents * 64,
            incrementalPatches: presents - 1, geometryRebuilds: 1, maxSampledTextures: 16 });
        },
        dispose: () => {},
      },
      encode: (input: { width: number; height: number; designWidth: number; designHeight: number }) => {
        const typed = scene({ ...input, revision: presents + 1 });
        return { get bytes() { fullSceneEncodes++; return new TextEncoder().encode(JSON.stringify(typed)); },
          scene: typed, resources: typed.resources, textUploads: [], unsupportedCommands: 0 };
      },
      patch: (previous: unknown, next: unknown) => { patches.push([previous, next]); return new Uint8Array([1]); },
    };
    vi.stubEnv("VITE_RUST_PROTOTYPE_MODULE_URL", moduleUrl(
      "export default async function init(){return {}};export class RustRenderer{static async create(){return globalThis.__rustProjectionTest.engine}}",
    ));
    vi.stubEnv("VITE_RUST_SCENE_SERIALIZER_URL", moduleUrl(
      "export function encodeRustScene(input){return globalThis.__rustProjectionTest.encode(input)};export function encodeRustPatch(a,b){return globalThis.__rustProjectionTest.patch(a,b)};export function encodeRustResources(){return new Uint8Array(0)}",
    ));
    const renderer = await createRustDrawListExecutor({ canvas: document.createElement("canvas"), width: 100, height: 100,
      designWidth: 100, designHeight: 100, onInvalidate: () => {} });
    const list = createDrawList<string>();
    const quad = createQuadView(); quad.w = quad.h = quad.srcW = quad.srcH = 10; list.pushQuad(quad);
    const firstEvents: ProducerExecutorEvent[] = [], secondEvents: ProducerExecutorEvent[] = [];
    expect(await renderer.admitScene(list, [], {} as StageScenePlan, (event) => firstEvents.push(event))).toMatchObject({ presented: true });
    expect(await renderer.admitScene(list, [], {} as StageScenePlan, (event) => secondEvents.push(event))).toMatchObject({ presented: true });
    expect(firstEvents.map((event) => [event.stage, event.operationId, event.mode])).toEqual([
      ["encoded", 1, "full-scene"], ["api-attempt", 1, "full-scene"],
      ["api-accepted", 1, "full-scene"], ["presented", 1, "full-scene"],
    ]);
    expect(secondEvents.map((event) => [event.stage, event.operationId, event.mode])).toEqual([
      ["encoded", 2, "full-scene"], ["api-attempt", 2, "scene-patch"],
      ["api-accepted", 2, "scene-patch"], ["presented", 2, "scene-patch"],
    ]);
    expect(fullSceneEncodes).toBe(1);
    expect(patches).toHaveLength(1);
    expect((patches[0][0] as { version: number }).version).toBe(2);
    expect((patches[0][1] as { version: number }).version).toBe(2);
    const stats = (window as unknown as { __mirrorRustStats(): Record<string, unknown> }).__mirrorRustStats();
    expect(stats).toMatchObject({ rustDrawCalls: 14, rustAllocations: 5, rustUploadBytes: 99,
      rustCompletedPresents: 2, rustWasmCalls: 8, rustInstanceUploadBytes: 128,
      rustIncrementalPatches: 1, rustGeometryRebuilds: 1, rustMaxSampledTextures: 16 });
    expect(await (window as unknown as { __mirrorRustRollbackProbe(): Promise<unknown> }).__mirrorRustRollbackProbe()).toMatchObject({
      available: true, refused: true, resumedPresented: true, expectedRevision: 2, observedRevision: 2, committedRevision: 2,
    });
    renderer.dispose();
  });

  it("stages a direct retained update until its presentation succeeds", async () => {
    window.history.replaceState({}, "", "/?rustDiagnostics=1&rustPhaseTiming=1&rustExecutionPhases=1");
    let acceptedRevision = 0, pendingRevision: number | null = null, presentCount = 0;
    const phaseIds: number[] = [], retainedEvents: ProducerExecutorEvent[] = [];
    let failNextPresentation = false, rejectNextPatch = false, releasePatchPresent!: () => void;
    const patchPresentGate = new Promise<void>((resolve) => { releasePatchPresent = resolve; });
    const retainedInputs: unknown[] = [];
    const makeScene = (input: { width: number; height: number; designWidth: number; designHeight: number; revision: number }) => ({
      version: 2 as const, revision: input.revision, width: input.width, height: input.height,
      designWidth: input.designWidth, designHeight: input.designHeight, resources: [],
      commands: [{ id: "c0", kind: "quad", resource: null, m: [1, 0, 0, 1, 0, 0], w: 10, h: 10,
        src: [0, 0, 10, 10], color: [1, 1, 1, 1], blend: "mix", flipH: false, flipV: false, colorMatrix: null },
      { id: "tlabel", kind: "rasterText", resource: "text:label", m: [1, 0, 0, 1, 9, 9], w: 10, h: 10,
        src: [0, 0, 10, 10], color: [1, 1, 1, 1], blend: "mix", flipH: false, flipV: false, colorMatrix: null }],
    });
    (globalThis as Record<string, unknown>).__rustProjectionTest = {
      engine: {
        backend: "WebGL2", resize: () => {}, upload_rgba_batch: () => 0,
        set_phase_operation_id: (id: number) => { phaseIds.push(id); },
        admit_scene: (bytes: Uint8Array) => {
          const scene = JSON.parse(new TextDecoder().decode(bytes)); acceptedRevision = scene.revision;
          return JSON.stringify({ accepted: true, revision: acceptedRevision, unsupportedCommands: 0, resourcePending: 0 });
        },
        apply_patch: (bytes: Uint8Array) => {
          const patch = JSON.parse(new TextDecoder().decode(bytes));
          if (patch.baseRevision !== acceptedRevision) return JSON.stringify({ accepted: false, error: "stale base revision" });
          if (rejectNextPatch) { rejectNextPatch = false; return JSON.stringify({ accepted: false, revision: acceptedRevision, error: "preflight rejected" }); }
          pendingRevision = patch.revision;
          return JSON.stringify({ accepted: true, revision: pendingRevision, unsupportedCommands: 0, resourcePending: 0 });
        },
        present: async () => {
          presentCount++;
          if (presentCount === 2) await patchPresentGate;
          if (pendingRevision !== null) {
            if (failNextPresentation) { failNextPresentation = false; pendingRevision = null;
              return JSON.stringify({ presented: false, revision: acceptedRevision, error: "GPU validation failed", resourcePending: 0, unsupportedCommands: 0 }); }
            acceptedRevision = pendingRevision; pendingRevision = null;
          }
          return JSON.stringify({ presented: true, revision: acceptedRevision, draws: 1, resourcePending: 0, unsupportedCommands: 0 });
        },
        dispose: () => {},
      },
      encode: (input: { width: number; height: number; designWidth: number; designHeight: number }) => {
        const scene = makeScene({ ...input, revision: presentCount + 1 });
        return { get bytes() { return new TextEncoder().encode(JSON.stringify(scene)); }, scene,
          resources: [], textUploads: [], unsupportedCommands: 0 };
      },
      patch: () => null,
      retained: (base: ReturnType<typeof makeScene>, revision: number, updates: Array<{ id: string; command: Record<string, unknown>; localTransform?: readonly number[] }>, groups: unknown[]) => {
        retainedInputs.push({ baseRevision: base.revision, revision, updates, groups });
        const commands = base.commands.slice();
        const changedIndexes: number[] = [];
        for (const update of updates) {
          const index = commands.findIndex((command) => command.id === update.id);
          if (index < 0) return null;
          commands[index] = update.command as typeof commands[number];
          changedIndexes.push(index);
        }
        const scene = { ...base, revision, commands };
        return { bytes: new TextEncoder().encode(JSON.stringify({ version: 1, baseRevision: base.revision, revision,
          updates: updates.map(({ id, command }) => ({ id, command })) })), scene, changedIndexes };
      },
    };
    vi.stubEnv("VITE_RUST_PROTOTYPE_MODULE_URL", moduleUrl(
      "export default async function init(){return {}};export class RustRenderer{static async create(){return globalThis.__rustProjectionTest.engine}}",
    ));
    vi.stubEnv("VITE_RUST_SCENE_SERIALIZER_URL", moduleUrl(
      "export function encodeRustScene(input){return globalThis.__rustProjectionTest.encode(input)};export function encodeRustPatch(a,b){return globalThis.__rustProjectionTest.patch(a,b)};export function encodeRustRetainedPatch(a,b,c,d){return globalThis.__rustProjectionTest.retained(a,b,c,d)};export function encodeRustResources(){return new Uint8Array(0)}",
    ));
    const renderer = await createRustDrawListExecutor({ canvas: document.createElement("canvas"), width: 100, height: 100,
      designWidth: 100, designHeight: 100, onInvalidate: () => {} });
    const list = createDrawList<string>();
    const quad = createQuadView(); quad.w = quad.h = quad.srcW = quad.srcH = 10; list.pushQuad(quad);
    expect(await renderer.render(list)).toBe(true);
    const patchResult = renderer.patchScene({ primitives: [
      { id: "c0", transform: [1, 0, 0, 1, 7, 0] },
      { id: "text:label", transform: [1, 0, 0, 1, 18, 19] },
    ] }, (event) => retainedEvents.push(event));
    await vi.waitFor(() => expect(presentCount).toBe(2));
    const stats = (window as unknown as { __mirrorRustStats(): Record<string, unknown> }).__mirrorRustStats();
    expect(stats.committedRevision).toBe(1);
    expect(typeof stats.retainedPatchApplyMs).toBe("number");
    expect(typeof stats.sceneEncodeMs).toBe("number");
    expect(typeof stats.sceneDiffMs).toBe("number");
    releasePatchPresent();
    expect(await patchResult).toMatchObject({ presented: true, revision: 2 });
    expect(retainedEvents.map((event) => [event.stage, event.operationId, event.mode])).toEqual([
      ["encoded", 2, "scene-patch"], ["api-attempt", 2, "scene-patch"],
      ["api-accepted", 2, "scene-patch"], ["present-call", 2, "scene-patch"],
      ["presented", 2, "scene-patch"],
    ]);
    const presentOnlyEvents: ProducerExecutorEvent[] = [];
    expect(await renderer.presentScene((event) => presentOnlyEvents.push(event))).toMatchObject({ presented: true });
    expect(presentOnlyEvents.map((event) => [event.stage, event.operationId, event.mode])).toEqual([
      ["api-accepted", 0x80000000, "present-only"],
      ["present-call", 0x80000000, "present-only"],
      ["presented", 0x80000000, "present-only"],
    ]);
    expect(phaseIds).toEqual([1, 2, 0x80000000]);
    expect((window as unknown as { __mirrorRustStats(): Record<string, unknown> }).__mirrorRustStats().committedRevision).toBe(2);
    expect(retainedInputs).toHaveLength(1);
    expect(retainedInputs[0]).toMatchObject({ baseRevision: 1, revision: 2,
      updates: [
        { id: "c0", command: { m: [1, 0, 0, 1, 7, 0] } },
        { id: "tlabel", command: { m: [1, 0, 0, 1, 9, 9] }, localTransform: [1, 0, 0, 1, 18, 19] },
      ], groups: [] });
    failNextPresentation = true;
    expect(await renderer.patchScene({ primitives: [{ id: "c0", transform: [1, 0, 0, 1, 8, 0] }] })).toMatchObject({ presented: false });
    expect((window as unknown as { __mirrorRustStats(): Record<string, unknown> }).__mirrorRustStats().committedRevision).toBe(2);
    expect(await renderer.patchScene({ primitives: [{ id: "c0", transform: [1, 0, 0, 1, 9, 0] }] })).toMatchObject({ presented: true, revision: 4 });
    expect(retainedInputs.slice(1)).toMatchObject([
      { baseRevision: 2, revision: 3 }, { baseRevision: 2, revision: 4 },
    ]);
    rejectNextPatch = true;
    expect(await renderer.patchScene({ primitives: [{ id: "c0", transform: [1, 0, 0, 1, 10, 0] }] })).toMatchObject({ presented: false });
    expect((window as unknown as { __mirrorRustStats(): Record<string, unknown> }).__mirrorRustStats().committedRevision).toBe(4);
    expect(new Set(phaseIds).size).toBe(phaseIds.length);
    const encodedBeforeResizeFallback = retainedInputs.length;
    renderer.resize(200, 100, 1, 200, 100);
    expect(await renderer.patchScene({ primitives: [{ id: "c0", transform: [1, 0, 0, 1, 11, 0] }] }))
      .toMatchObject({ presented: false, reason: "retained patch requires full scene admission" });
    expect(retainedInputs).toHaveLength(encodedBeforeResizeFallback);
    expect((window as unknown as { __mirrorRustStats(): Record<string, unknown> }).__mirrorRustStats().committedRevision).toBe(4);
    renderer.dispose();
  });
});

// rustFast WP3 — the executor-side half: a style-string WeakMap cache, a prefetch-skip for a repeated texture, the
// GSW serializer's `fast` options + cached command index (feature-detected), and the wasm dedupe toggle.
describe("rustFast WP3 executor switches", () => {
  function mockInkContext(): void {
    vi.spyOn(HTMLCanvasElement.prototype, "getContext").mockImplementation((function (this: HTMLCanvasElement) {
      return {
        getContextAttributes() { return { alpha: true }; },
        clearRect() {}, drawImage() {},
        getImageData(_x: number, _y: number, width: number, height: number) {
          return { data: new Uint8ClampedArray(Math.max(1, width) * Math.max(1, height) * 4) };
        },
        measureText(value: string) {
          return { width: value.length * 8, actualBoundingBoxAscent: 10, actualBoundingBoxDescent: 3,
            fontBoundingBoxAscent: 10, fontBoundingBoxDescent: 3 };
        },
        fillText() {}, strokeText() {},
      } as unknown as CanvasRenderingContext2D;
    }) as never);
  }

  function stubEngineAndSerializer(serializerSource: string): void {
    vi.stubEnv("VITE_RUST_PROTOTYPE_MODULE_URL", moduleUrl(
      "export default async function init(){return {}};export class RustRenderer{static async create(){return globalThis.__rustProjectionTest.engine}}",
    ));
    vi.stubEnv("VITE_RUST_SCENE_SERIALIZER_URL", moduleUrl(serializerSource));
  }

  // rustOffsetPatch: a clip translation reaches the Rust wire as a `clipPush` replacement, through the real serializer.
  it("encodes a clip translation as a clipPush replacement and advertises it only when the serializer can", async () => {
    let acceptedRevision = 0;
    const patches: unknown[] = [];
    (globalThis as Record<string, unknown>).__rustProjectionTest = {
      engine: { backend: "WebGL2", resize: () => {}, dispose: () => {}, upload_rgba_batch: () => 0,
        admit_scene: (bytes: Uint8Array) => { acceptedRevision = JSON.parse(new TextDecoder().decode(bytes)).revision;
          return JSON.stringify({ accepted: true, revision: acceptedRevision, unsupportedCommands: 0, resourcePending: 0 }); },
        apply_patch: (bytes: Uint8Array) => { const patch = JSON.parse(new TextDecoder().decode(bytes)); patches.push(patch);
          acceptedRevision = patch.revision;
          return JSON.stringify({ accepted: true, revision: acceptedRevision, unsupportedCommands: 0, resourcePending: 0 }); },
        present: async () => JSON.stringify({ presented: true, revision: acceptedRevision, draws: 1, resourcePending: 0, unsupportedCommands: 0 }) },
    };
    vi.stubEnv("VITE_RUST_PROTOTYPE_MODULE_URL", moduleUrl(
      "export default async function init(){return {}};export class RustRenderer{static async create(){return globalThis.__rustProjectionTest.engine}}",
    ));
    const renderer = await createRustDrawListExecutor({ canvas: document.createElement("canvas"), width: 40, height: 40,
      designWidth: 40, designHeight: 40, onInvalidate: () => {} });
    expect(renderer.translatesClips).toBe(true);
    const list = createDrawList<string>();
    const clip = createClipRectView(); clip.x = 2; clip.y = 3; clip.w = 10; clip.h = 12; clip.cornerRadius = 1;
    list.pushClipRect(clip);
    const quad = createQuadView(); quad.w = quad.h = 4; list.pushQuad(quad);
    list.popClip();
    expect(await renderer.admitScene(list, [], { primitives: [{ id: "q", index: 1 }], groups: [] })).toMatchObject({ presented: true });
    expect(await renderer.patchScene({ primitives: [{ id: "q", transform: [1, 0, 0, 1, 5, -2] }],
      clips: [{ id: "clipper", index: 0, dx: 5, dy: -2, totalDx: 5, totalDy: -2 }] })).toMatchObject({ presented: true });
    const [patch] = patches as Array<{ updates: Array<{ id: string; command: Record<string, unknown> }> }>;
    expect(patch.updates.find((update) => update.id === "c0")!.command)
      .toEqual({ id: "c0", kind: "clipPush", rect: [7, 1, 10, 12], radius: 1, outset: 0 });
    // A second move places the clip at the admitted rect plus its total translation (never a running sum).
    expect(await renderer.patchScene({ primitives: [], clips: [{ id: "clipper", index: 0, dx: 1, dy: 1, totalDx: 6, totalDy: -1 }] }))
      .toMatchObject({ presented: true });
    expect((patches[1] as typeof patch).updates).toEqual([{ id: "c0",
      command: { id: "c0", kind: "clipPush", rect: [8, 2, 10, 12], radius: 1, outset: 0 } }]);
    // A clip index the scene does not hold is a full admission, never a guess.
    expect(await renderer.patchScene({ primitives: [], clips: [{ id: "clipper", index: 1, dx: 1, dy: 1, totalDx: 1, totalDy: 1 }] }))
      .toMatchObject({ presented: false, reason: "retained patch requires full scene admission" });
    renderer.dispose();

    // A serializer that refuses a clip replacement (one that predates the clip translation) is not advertised.
    stubEngineAndSerializer(
      "export function encodeRustScene(){return {bytes:new Uint8Array([1]),scene:{version:2,revision:1,width:1,height:1,designWidth:1,designHeight:1,resources:[],commands:[]},resources:[],textUploads:[],unsupportedCommands:0}};" +
      "export function encodeRustPatch(){return null};export function encodeRustResources(){return new Uint8Array(0)};" +
      "export function encodeRustRetainedPatch(){return null}",
    );
    const older = await createRustDrawListExecutor({ canvas: document.createElement("canvas"), width: 1, height: 1,
      designWidth: 1, designHeight: 1, onInvalidate: () => {} });
    expect(older.translatesClips).toBe(false);
    older.dispose();
  });

  it("reuses one JSON.stringify of a style object shared by two text records when textPrepCache is on", async () => {
    window.history.replaceState({}, "", "/?rustTextPrepCache=1&rustDiagnostics=1");
    mockInkContext();
    (globalThis as Record<string, unknown>).__rustProjectionTest = {
      engine: { backend: "WebGL2", resize: () => {}, dispose: () => {}, upload_rgba_batch: () => 0,
        admit_scene: () => JSON.stringify({ accepted: true, revision: 1, unsupportedCommands: 0, resourcePending: 0 }),
        apply_patch: () => "{}",
        present: async () => JSON.stringify({ presented: true, revision: 1, draws: 2, resourcePending: 0, unsupportedCommands: 0 }) },
      encode: (input: { texts: readonly StageTextRecord[];
        resolveText: (record: StageTextRecord) => { resource: { key: string; width: number; height: number }; pixels: Uint8Array } | null }) => {
        const results = input.texts.map((record) => input.resolveText(record)!);
        return { bytes: new Uint8Array([1]), scene: { version: 2, revision: 1, resources: [], commands: [] },
          resources: results.map((r) => r.resource),
          textUploads: results.map((r) => ({ ...r.resource, pixels: r.pixels })), unsupportedCommands: 0 };
      },
    };
    stubEngineAndSerializer(
      "export function encodeRustScene(input){return globalThis.__rustProjectionTest.encode(input)};export function encodeRustPatch(){return null};export function encodeRustResources(){return new Uint8Array([2])}",
    );
    const renderer = await createRustDrawListExecutor({ canvas: document.createElement("canvas"), width: 1, height: 1,
      designWidth: 1, designHeight: 1, onInvalidate: () => {} });
    const style = { fontFamily: "Test", fontSize: 16, fill: "#ffffff" };
    const textA = { key: "a", insertionIndex: 0, text: "Hi", transform: [1, 0, 0, 1, 0, 0],
      resourceRevision: "1:font", style } as StageTextRecord;
    const textB = { key: "b", insertionIndex: 1, text: "Yo", transform: [1, 0, 0, 1, 0, 0],
      resourceRevision: "1:font", style } as StageTextRecord; // the SAME style object reference as `textA`
    expect(await renderer.render(createDrawList<string>(), [textA, textB])).toBe(true);
    const stats = (window as unknown as { __mirrorRustStats(): { styleCacheHits: number; styleCacheMisses: number } })
      .__mirrorRustStats();
    expect(stats.styleCacheMisses).toBe(1);
    expect(stats.styleCacheHits).toBe(1);
    renderer.dispose();
  });

  it("never populates the style cache when textPrepCache is off", async () => {
    window.history.replaceState({}, "", "/?rustTextPrepCache=0&rustDiagnostics=1");
    mockInkContext();
    (globalThis as Record<string, unknown>).__rustProjectionTest = {
      engine: { backend: "WebGL2", resize: () => {}, dispose: () => {}, upload_rgba_batch: () => 0,
        admit_scene: () => JSON.stringify({ accepted: true, revision: 1, unsupportedCommands: 0, resourcePending: 0 }),
        apply_patch: () => "{}",
        present: async () => JSON.stringify({ presented: true, revision: 1, draws: 2, resourcePending: 0, unsupportedCommands: 0 }) },
      encode: (input: { texts: readonly StageTextRecord[];
        resolveText: (record: StageTextRecord) => { resource: { key: string; width: number; height: number }; pixels: Uint8Array } | null }) => {
        const results = input.texts.map((record) => input.resolveText(record)!);
        return { bytes: new Uint8Array([1]), scene: { version: 2, revision: 1, resources: [], commands: [] },
          resources: results.map((r) => r.resource),
          textUploads: results.map((r) => ({ ...r.resource, pixels: r.pixels })), unsupportedCommands: 0 };
      },
    };
    stubEngineAndSerializer(
      "export function encodeRustScene(input){return globalThis.__rustProjectionTest.encode(input)};export function encodeRustPatch(){return null};export function encodeRustResources(){return new Uint8Array([2])}",
    );
    const renderer = await createRustDrawListExecutor({ canvas: document.createElement("canvas"), width: 1, height: 1,
      designWidth: 1, designHeight: 1, onInvalidate: () => {} });
    const style = { fontFamily: "Test", fontSize: 16, fill: "#ffffff" };
    const textA = { key: "a", insertionIndex: 0, text: "Hi", transform: [1, 0, 0, 1, 0, 0],
      resourceRevision: "1:font", style } as StageTextRecord;
    const textB = { key: "b", insertionIndex: 1, text: "Yo", transform: [1, 0, 0, 1, 0, 0],
      resourceRevision: "1:font", style } as StageTextRecord;
    expect(await renderer.render(createDrawList<string>(), [textA, textB])).toBe(true);
    const stats = (window as unknown as { __mirrorRustStats(): { styleCacheHits: number; styleCacheMisses: number } })
      .__mirrorRustStats();
    expect(stats).toMatchObject({ styleCacheHits: 0, styleCacheMisses: 0 });
    renderer.dispose();
  });

  it.each([[true], [false]])("skips a redundant prefetch only when snapshotReuse is %s", async (on) => {
    window.history.replaceState({}, "", on ? "/?rustSnapshotReuse=1&rustDiagnostics=1" : "/?rustSnapshotReuse=0&rustDiagnostics=1");
    vi.stubGlobal("fetch", () => Promise.reject(new Error("blocked in test")));
    (globalThis as Record<string, unknown>).__rustProjectionTest = { engine: {
      backend: "WebGL2", resize: () => {}, dispose: () => {}, upload_rgba_batch: () => 0,
      admit_scene: () => JSON.stringify({ accepted: true, revision: 1, unsupportedCommands: 0, resourcePending: 0 }),
      apply_patch: () => "{}",
      present: async () => JSON.stringify({ presented: true, revision: 1, draws: 1, resourcePending: 0, unsupportedCommands: 0 }),
    } };
    stubEngineAndSerializer(
      "export function encodeRustScene(){return {bytes:new Uint8Array([1]),scene:{version:2,revision:1,resources:[],commands:[]},resources:[],textUploads:[],unsupportedCommands:0}};export function encodeRustPatch(){return null};export function encodeRustResources(){return new Uint8Array([2])}",
    );
    const renderer = await createRustDrawListExecutor({ canvas: document.createElement("canvas"), width: 1, height: 1,
      designWidth: 1, designHeight: 1, onInvalidate: () => {} });
    const list = createDrawList<string>();
    const quad = createQuadView(); quad.w = quad.h = quad.srcW = quad.srcH = 1;
    // [a, a, b, a] — a run of the SAME texture only skips the repeat, never a texture seen earlier in the scene.
    list.pushQuad(quad, "atlas-a"); list.pushQuad(quad, "atlas-a"); list.pushQuad(quad, "atlas-b"); list.pushQuad(quad, "atlas-a");
    void Promise.resolve(renderer.render(list)).catch(() => {});
    const stats = (window as unknown as { __mirrorRustStats(): { prefetchSkips: number } }).__mirrorRustStats();
    expect(stats.prefetchSkips).toBe(on ? 1 : 0);
    renderer.dispose();
  });

  it.each([[true], [false]])("passes fast:true to encodeRustScene and encodeRustPatch only when fastSerializer is %s", async (on) => {
    window.history.replaceState({}, "", on ? "/?rustFastSerializer=1" : "/?rustFastSerializer=0");
    let sceneFastFlag: boolean | undefined;
    let patchOptions: unknown;
    const scene = (revision: number) => ({ version: 2 as const, revision, width: 1, height: 1, designWidth: 1, designHeight: 1,
      resources: [], commands: [] });
    (globalThis as Record<string, unknown>).__rustProjectionTest = {
      engine: { backend: "WebGL2", resize: () => {}, dispose: () => {}, upload_rgba_batch: () => 0,
        admit_scene: () => JSON.stringify({ accepted: true, revision: 1, unsupportedCommands: 0, resourcePending: 0 }),
        apply_patch: () => JSON.stringify({ accepted: true, revision: 2, unsupportedCommands: 0, resourcePending: 0 }),
        present: async () => JSON.stringify({ presented: true, revision: 1, draws: 1, resourcePending: 0, unsupportedCommands: 0 }) },
      encode: (input: { revision: number; fast?: boolean }) => { sceneFastFlag = input.fast;
        const typed = scene(input.revision);
        return { bytes: new TextEncoder().encode(JSON.stringify(typed)), scene: typed, resources: [], textUploads: [], unsupportedCommands: 0 }; },
      patch: (_a: unknown, _b: unknown, _hint: unknown, options: unknown) => { patchOptions = options; return new Uint8Array([1]); },
    };
    stubEngineAndSerializer(
      "export function encodeRustScene(input){return globalThis.__rustProjectionTest.encode(input)};export function encodeRustPatch(a,b,c,d){return globalThis.__rustProjectionTest.patch(a,b,c,d)};export function encodeRustResources(){return new Uint8Array(0)}",
    );
    const renderer = await createRustDrawListExecutor({ canvas: document.createElement("canvas"), width: 1, height: 1,
      designWidth: 1, designHeight: 1, onInvalidate: () => {} });
    const list = createDrawList<string>();
    const quad = createQuadView(); quad.w = quad.h = quad.srcW = quad.srcH = 1; list.pushQuad(quad);
    expect(await renderer.render(list)).toBe(true); // full-scene admission — exercises encodeRustScene
    expect(await renderer.render(list)).toBe(true); // second build — committedTypedScene is set, exercises encodeRustPatch
    expect(sceneFastFlag).toBe(on ? true : undefined);
    expect(patchOptions).toEqual(on ? { fast: true } : undefined);
    renderer.dispose();
  });

  it("consults the serializer's cached command index for a retained patch when fastSerializer is on and the index is present", async () => {
    window.history.replaceState({}, "", "/?rustFastSerializer=1");
    let acceptedRevision = 0;
    const scene = (revision: number) => ({ version: 2 as const, revision, width: 1, height: 1, designWidth: 1, designHeight: 1,
      resources: [], commands: [
        { id: "c0", kind: "quad", resource: null, m: [1, 0, 0, 1, 0, 0], w: 1, h: 1, src: [0, 0, 1, 1],
          color: [1, 1, 1, 1], blend: "mix", flipH: false, flipV: false, colorMatrix: null },
        { id: "tlabel", kind: "rasterText", resource: "text:label", m: [1, 0, 0, 1, 0, 0], w: 1, h: 1, src: [0, 0, 1, 1],
          color: [1, 1, 1, 1], blend: "mix", flipH: false, flipV: false, colorMatrix: null },
      ] });
    const retainedCalls: Array<Array<{ id: string; command: { kind: string; resource: unknown }; localTransform?: readonly number[] }>> = [];
    (globalThis as Record<string, unknown>).__rustProjectionTest = {
      engine: { backend: "WebGL2", resize: () => {}, dispose: () => {}, upload_rgba_batch: () => 0,
        admit_scene: (bytes: Uint8Array) => { acceptedRevision = JSON.parse(new TextDecoder().decode(bytes)).revision;
          return JSON.stringify({ accepted: true, revision: acceptedRevision, unsupportedCommands: 0, resourcePending: 0 }); },
        apply_patch: () => JSON.stringify({ accepted: true, revision: acceptedRevision, unsupportedCommands: 0, resourcePending: 0 }),
        present: async () => JSON.stringify({ presented: true, revision: acceptedRevision, draws: 1, resourcePending: 0, unsupportedCommands: 0 }) },
      encode: (input: { revision: number }) => {
        const typed = scene(input.revision);
        return { bytes: new TextEncoder().encode(JSON.stringify(typed)), scene: typed, resources: [], textUploads: [], unsupportedCommands: 0 };
      },
      // DELIBERATELY SWAPPED relative to the commands' real array positions (c0 is really index 0, tlabel index 1).
      // `encodeRetainedPatch` treats "quad" and "rasterText" alike for its kind gate, so a swap does not refuse —
      // but it DOES change which command gets copied as the update base and whether the transform lands on `m`
      // or `localTransform` (rasterText-only). That difference is the observable proof the index was consulted.
      commandIndex: () => new Map([["c0", 1], ["tlabel", 0]]),
      retained: (base: unknown, revision: number, updates: typeof retainedCalls[number]) => {
        retainedCalls.push(updates);
        return { bytes: new Uint8Array([9]), scene: { ...(base as { commands: unknown[] }), revision }, changedIndexes: [] };
      },
    };
    stubEngineAndSerializer(
      "export function encodeRustScene(input){return globalThis.__rustProjectionTest.encode(input)};" +
      "export function encodeRustPatch(){return null};" +
      "export function encodeRustResources(){return new Uint8Array(0)};" +
      "export function encodeRustRetainedPatch(a,b,c,d){return globalThis.__rustProjectionTest.retained(a,b,c,d)};" +
      "export function rustSceneCommandIndex(scene){return globalThis.__rustProjectionTest.commandIndex(scene)}",
    );
    const renderer = await createRustDrawListExecutor({ canvas: document.createElement("canvas"), width: 1, height: 1,
      designWidth: 1, designHeight: 1, onInvalidate: () => {} });
    const list = createDrawList<string>();
    const quad = createQuadView(); quad.w = quad.h = quad.srcW = quad.srcH = 1; list.pushQuad(quad);
    expect(await renderer.render(list)).toBe(true);
    const result = await renderer.patchScene({ primitives: [{ id: "c0", transform: [1, 0, 0, 1, 5, 0] }] });
    expect(result).toMatchObject({ presented: true });
    expect(retainedCalls).toHaveLength(1);
    const [update] = retainedCalls[0];
    expect(update.id).toBe("c0");
    // Proof the SWAPPED index was consulted: "c0" resolved to commands[1] (the "tlabel"/rasterText command), not
    // its own real quad at commands[0] — a correct rebuild could never produce a rasterText base for "c0".
    expect(update.command.kind).toBe("rasterText");
    expect(update.command.resource).toBe("text:label");
    expect(update.localTransform).toEqual([1, 0, 0, 1, 5, 0]);
    renderer.dispose();
  });

  it("retains glyphRun transform and alpha without another resource upload", async () => {
    let revision = 0;
    const uploaded = vi.fn(() => 0);
    const updates: Array<{ id: string; command: Record<string, unknown>; localTransform?: readonly number[] }> = [];
    const scene = (next: number) => ({ version: 2 as const, revision: next, width: 1, height: 1,
      designWidth: 1, designHeight: 1, resources: [], commands: [{ id: "tlabel", kind: "glyphRun",
        atlas: "msdf:atlas:1", m: [1, 0, 0, 1, 0, 0], alpha: 1, glyphs: [], method: "msdf" }] });
    (globalThis as Record<string, unknown>).__rustProjectionTest = {
      engine: { backend: "WebGL2", resize: () => {}, dispose: () => {}, upload_rgba_batch: uploaded,
        admit_scene: () => JSON.stringify({ accepted: true, revision: ++revision, resourcePending: 0 }),
        apply_patch: () => JSON.stringify({ accepted: true, revision: ++revision, resourcePending: 0 }),
        present: async () => JSON.stringify({ presented: true, revision, draws: 1, resourcePending: 0 }) },
      encode: (input: { revision: number }) => ({ bytes: new Uint8Array([1]), scene: scene(input.revision),
        resources: [], textUploads: [], unsupportedCommands: 0 }),
      retained: (base: ReturnType<typeof scene>, next: number, changes: typeof updates) => {
        updates.push(...changes);
        return { bytes: new Uint8Array([2]), scene: { ...base, revision: next }, changedIndexes: [0] };
      },
    };
    stubEngineAndSerializer(
      "export function encodeRustScene(input){return globalThis.__rustProjectionTest.encode(input)};" +
      "export function encodeRustPatch(){return null};export function encodeRustResources(){return new Uint8Array(0)};" +
      "export function encodeRustRetainedPatch(a,b,c){return globalThis.__rustProjectionTest.retained(a,b,c)}",
    );
    const renderer = await createRustDrawListExecutor({ canvas: document.createElement("canvas"), width: 1,
      height: 1, designWidth: 1, designHeight: 1, onInvalidate: () => {} });
    const list = createDrawList<string>();
    const quad = createQuadView(); quad.w = quad.h = quad.srcW = quad.srcH = 1; list.pushQuad(quad);
    expect(await renderer.render(list)).toBe(true);
    expect(await renderer.patchScene({ primitives: [{ id: "text:label", transform: [1, 0, 0, 1, 9, 2], alpha: 0.4 }] }))
      .toMatchObject({ presented: true });
    expect(updates).toHaveLength(1);
    expect(updates[0].localTransform).toEqual([1, 0, 0, 1, 9, 2]);
    expect(updates[0].command).toMatchObject({ kind: "glyphRun", alpha: 0.4 });
    expect(uploaded).not.toHaveBeenCalled();
    renderer.dispose();
  });

  it("recreates the Rust surface after context restoration and admits a fresh scene", async () => {
    const canvas = document.createElement("canvas");
    let creates = 0, admissions = 0;
    (globalThis as Record<string, unknown>).__rustProjectionTest = { create: () => {
      creates++;
      return { backend: "WebGL2", resize: () => {}, dispose: () => {}, upload_rgba_batch: () => 0,
        admit_scene: () => JSON.stringify({ accepted: true, revision: ++admissions, resourcePending: 0 }),
        apply_patch: () => JSON.stringify({ accepted: true, revision: ++admissions, resourcePending: 0 }),
        present: async () => JSON.stringify({ presented: true, revision: admissions, draws: 1, resourcePending: 0 }) };
    } };
    vi.stubEnv("VITE_RUST_PROTOTYPE_MODULE_URL", moduleUrl(
      "export default async function init(){return {}};export class RustRenderer{static async create(){return globalThis.__rustProjectionTest.create()}}",
    ));
    vi.stubEnv("VITE_RUST_SCENE_SERIALIZER_URL", moduleUrl(
      "export function encodeRustScene(input){return {bytes:new Uint8Array([1]),scene:{version:2,revision:input.revision,width:1,height:1,designWidth:1,designHeight:1,resources:[],commands:[{id:'c0',kind:'quad'}]},resources:[],textUploads:[],unsupportedCommands:0}};" +
      "export function encodeRustPatch(){return null};export function encodeRustResources(){return new Uint8Array(0)}",
    ));
    const renderer = await createRustDrawListExecutor({ canvas, width: 1, height: 1, designWidth: 1,
      designHeight: 1, onInvalidate: () => {} });
    const list = createDrawList<string>();
    const quad = createQuadView(); quad.w = quad.h = quad.srcW = quad.srcH = 1; list.pushQuad(quad);
    expect(await renderer.render(list)).toBe(true);
    const lost = new Event("webglcontextlost", { cancelable: true });
    canvas.dispatchEvent(lost);
    expect(lost.defaultPrevented).toBe(true);
    expect(renderer.stats.contextReady).toBe(false);
    canvas.dispatchEvent(new Event("webglcontextrestored"));
    await vi.waitFor(() => expect(creates).toBe(2));
    expect(renderer.stats.contextReady).toBe(true);
    expect(await renderer.render(list)).toBe(true);
    expect(admissions).toBe(2);
    renderer.dispose();
  });

  it("falls back to rebuilding its own command index when the serializer offers none", async () => {
    window.history.replaceState({}, "", "/?rustFastSerializer=1");
    let acceptedRevision = 0;
    const scene = (revision: number) => ({ version: 2 as const, revision, width: 1, height: 1, designWidth: 1, designHeight: 1,
      resources: [], commands: [
        { id: "c0", kind: "quad", resource: null, m: [1, 0, 0, 1, 0, 0], w: 1, h: 1, src: [0, 0, 1, 1],
          color: [1, 1, 1, 1], blend: "mix", flipH: false, flipV: false, colorMatrix: null },
      ] });
    const retainedCalls: unknown[] = [];
    (globalThis as Record<string, unknown>).__rustProjectionTest = {
      engine: { backend: "WebGL2", resize: () => {}, dispose: () => {}, upload_rgba_batch: () => 0,
        admit_scene: (bytes: Uint8Array) => { acceptedRevision = JSON.parse(new TextDecoder().decode(bytes)).revision;
          return JSON.stringify({ accepted: true, revision: acceptedRevision, unsupportedCommands: 0, resourcePending: 0 }); },
        apply_patch: () => JSON.stringify({ accepted: true, revision: acceptedRevision, unsupportedCommands: 0, resourcePending: 0 }),
        present: async () => JSON.stringify({ presented: true, revision: acceptedRevision, draws: 1, resourcePending: 0, unsupportedCommands: 0 }) },
      encode: (input: { revision: number }) => {
        const typed = scene(input.revision);
        return { bytes: new TextEncoder().encode(JSON.stringify(typed)), scene: typed, resources: [], textUploads: [], unsupportedCommands: 0 };
      },
      retained: (base: ReturnType<typeof scene>, revision: number,
        updates: Array<{ id: string; command: Record<string, unknown> }>) => {
        retainedCalls.push({ base, revision, updates });
        const commands = base.commands.slice();
        const changedIndexes: number[] = [];
        for (const update of updates) {
          const index = commands.findIndex((command) => command.id === update.id);
          commands[index] = update.command as typeof commands[number];
          changedIndexes.push(index);
        }
        return { bytes: new Uint8Array([9]), scene: { ...base, revision, commands }, changedIndexes };
      },
      // No `rustSceneCommandIndex` export at all — see the serializer module source below.
    };
    stubEngineAndSerializer(
      "export function encodeRustScene(input){return globalThis.__rustProjectionTest.encode(input)};" +
      "export function encodeRustPatch(){return null};" +
      "export function encodeRustResources(){return new Uint8Array(0)};" +
      "export function encodeRustRetainedPatch(a,b,c,d){return globalThis.__rustProjectionTest.retained(a,b,c,d)}",
    );
    const renderer = await createRustDrawListExecutor({ canvas: document.createElement("canvas"), width: 1, height: 1,
      designWidth: 1, designHeight: 1, onInvalidate: () => {} });
    const list = createDrawList<string>();
    const quad = createQuadView(); quad.w = quad.h = quad.srcW = quad.srcH = 1; list.pushQuad(quad);
    expect(await renderer.render(list)).toBe(true);
    const result = await renderer.patchScene({ primitives: [{ id: "c0", transform: [1, 0, 0, 1, 5, 0] }] });
    expect(result).toMatchObject({ presented: true });
    expect(retainedCalls).toHaveLength(1);
    renderer.dispose();
  });

  it.each([[true], [false]])("calls set_draw_state_dedupe once after create only when drawStateDedupe is %s", async (on) => {
    window.history.replaceState({}, "", on ? "/?rustDrawStateDedupe=1" : "/?rustDrawStateDedupe=0");
    const dedupeCalls: boolean[] = [];
    (globalThis as Record<string, unknown>).__rustProjectionTest = { engine: {
      backend: "WebGL2", resize: () => {}, dispose: () => {}, upload_rgba_batch: () => 0,
      admit_scene: () => JSON.stringify({ accepted: true, revision: 1, unsupportedCommands: 0, resourcePending: 0 }),
      apply_patch: () => "{}",
      present: async () => JSON.stringify({ presented: true, revision: 1, draws: 0, resourcePending: 0, unsupportedCommands: 0 }),
      set_draw_state_dedupe: (enabled: boolean) => dedupeCalls.push(enabled),
    } };
    stubEngineAndSerializer(
      "export function encodeRustScene(){return {bytes:new Uint8Array([1]),scene:{version:2,revision:1,resources:[],commands:[]},resources:[],textUploads:[],unsupportedCommands:0}};export function encodeRustPatch(){return null};export function encodeRustResources(){return new Uint8Array(0)}",
    );
    const renderer = await createRustDrawListExecutor({ canvas: document.createElement("canvas"), width: 1, height: 1,
      designWidth: 1, designHeight: 1, onInvalidate: () => {} });
    expect(dedupeCalls).toEqual(on ? [true] : []);
    renderer.dispose();
  });

  it("re-applies every engine setting to the engine a context restore creates, and resets damage diagnostics", async () => {
    window.history.replaceState({}, "", "/?rustFastVerify=1");
    const canvas = document.createElement("canvas");
    const engines: Array<{ calls: string[] }> = [];
    let admissions = 0;
    (globalThis as Record<string, unknown>).__rustProjectionTest = { create: () => {
      const calls: string[] = [];
      const index = engines.push({ calls }) - 1;
      return { backend: "WebGL2", resize: () => {}, dispose: () => {}, upload_rgba_batch: () => 0,
        set_draw_state_dedupe: (on: boolean) => calls.push(`dedupe:${on}`),
        set_damage_present: (on: boolean) => calls.push(`damage:${on}`),
        set_damage_verify: (on: boolean) => calls.push(`verify:${on}`),
        admit_scene: () => JSON.stringify({ accepted: true, revision: ++admissions, resourcePending: 0 }),
        apply_patch: () => JSON.stringify({ accepted: true, revision: ++admissions, resourcePending: 0 }),
        present: async () => JSON.stringify({ presented: true, revision: admissions, draws: 3, resourcePending: 0,
          damage: "full", damageStats: { partialPresents: 0, fullPresents: index + 1, skippedPresents: 0,
            partialPixels: 0, partialDraws: 0, verifyMismatches: 0, verifyChecks: 0 } }) };
    } };
    vi.stubEnv("VITE_RUST_PROTOTYPE_MODULE_URL", moduleUrl(
      "export default async function init(){return {}};export class RustRenderer{static async create(){return globalThis.__rustProjectionTest.create()}}",
    ));
    vi.stubEnv("VITE_RUST_SCENE_SERIALIZER_URL", moduleUrl(
      "export function encodeRustScene(input){return {bytes:new Uint8Array([1]),scene:{version:2,revision:input.revision,width:1,height:1,designWidth:1,designHeight:1,resources:[],commands:[{id:'c0',kind:'quad'}]},resources:[],textUploads:[],unsupportedCommands:0}};" +
      "export function encodeRustPatch(){return null};export function encodeRustResources(){return new Uint8Array(0)}",
    ));
    const renderer = await createRustDrawListExecutor({ canvas, width: 1, height: 1, designWidth: 1,
      designHeight: 1, onInvalidate: () => {} });
    const list = createDrawList<string>();
    const quad = createQuadView(); quad.w = quad.h = quad.srcW = quad.srcH = 1; list.pushQuad(quad);
    expect(await renderer.render(list)).toBe(true);
    expect(renderer.rustDamage).toMatchObject({ fullPresents: 1, last: "full" });
    canvas.dispatchEvent(new Event("webglcontextlost", { cancelable: true }));
    canvas.dispatchEvent(new Event("webglcontextrestored"));
    await vi.waitFor(() => expect(engines).toHaveLength(2));
    await vi.waitFor(() => expect(renderer.stats.contextReady).toBe(true));
    const expected = ["dedupe:true", "damage:true", "verify:true"];
    expect(engines[0].calls).toEqual(expected);
    expect(engines[1].calls).toEqual(expected);
    // The restored engine has reported nothing yet: no stale counters from the lost one.
    expect(renderer.rustDamage).toBeNull();
    expect(await renderer.render(list)).toBe(true);
    expect(renderer.rustDamage).toMatchObject({ fullPresents: 2, last: "full" });
    renderer.dispose();
  });

  it("does not throw when set_draw_state_dedupe is absent from the glue, even with the flag on", async () => {
    window.history.replaceState({}, "", "/?rustDrawStateDedupe=1");
    (globalThis as Record<string, unknown>).__rustProjectionTest = { engine: {
      backend: "WebGL2", resize: () => {}, dispose: () => {}, upload_rgba_batch: () => 0,
      admit_scene: () => JSON.stringify({ accepted: true, revision: 1, unsupportedCommands: 0, resourcePending: 0 }),
      apply_patch: () => "{}",
      present: async () => JSON.stringify({ presented: true, revision: 1, draws: 0, resourcePending: 0, unsupportedCommands: 0 }),
      // deliberately no set_draw_state_dedupe — simulates a wasm glue build that predates it
    } };
    stubEngineAndSerializer(
      "export function encodeRustScene(){return {bytes:new Uint8Array([1]),scene:{version:2,revision:1,resources:[],commands:[]},resources:[],textUploads:[],unsupportedCommands:0}};export function encodeRustPatch(){return null};export function encodeRustResources(){return new Uint8Array(0)}",
    );
    const renderer = await createRustDrawListExecutor({ canvas: document.createElement("canvas"), width: 1, height: 1,
      designWidth: 1, designHeight: 1, onInvalidate: () => {} });
    renderer.dispose();
  });
});

describe("rustPresent executor present modes", () => {
  type PresentDiagnostics = { rustPresentMode: string; rustBlitPixels: { total: number; last: number | null } };
  const asDiagnostics = (renderer: unknown) => renderer as PresentDiagnostics;

  function presentEngine(overrides: Partial<{ present: string; blitPixels: number }> = {}) {
    return { backend: "WebGL2", resize: () => {}, dispose: () => {}, upload_rgba_batch: () => 0,
      admit_scene: () => JSON.stringify({ accepted: true, revision: 1, unsupportedCommands: 0, resourcePending: 0 }),
      apply_patch: () => "{}",
      present: async () => JSON.stringify({ presented: true, revision: 1, draws: 1, resourcePending: 0,
        unsupportedCommands: 0, ...overrides }) };
  }

  const serializerSource = "export function encodeRustScene(){return {bytes:new Uint8Array([1])," +
    "scene:{version:2,revision:1,resources:[],commands:[]},resources:[],textUploads:[],unsupportedCommands:0}};" +
    "export function encodeRustPatch(){return null};export function encodeRustResources(){return new Uint8Array(0)}";

  it("creates through createWithPresent(preserved-desync) by default when the glue supports it", async () => {
    window.history.replaceState({}, "", "/");
    const calls: Array<{ method: string; mode?: string }> = [];
    const engine = presentEngine();
    (globalThis as Record<string, unknown>).__rustProjectionTest = {
      create: () => { calls.push({ method: "create" }); return engine; },
      createWithPresent: (_canvas: unknown, mode: string) => { calls.push({ method: "createWithPresent", mode }); return engine; },
    };
    vi.stubEnv("VITE_RUST_PROTOTYPE_MODULE_URL", moduleUrl(
      "export default async function init(){return {}};export class RustRenderer{" +
      "static async create(){return globalThis.__rustProjectionTest.create()}" +
      "static async createWithPresent(canvas,mode){return globalThis.__rustProjectionTest.createWithPresent(canvas,mode)}}",
    ));
    vi.stubEnv("VITE_RUST_SCENE_SERIALIZER_URL", moduleUrl(serializerSource));
    const renderer = await createRustDrawListExecutor({ canvas: document.createElement("canvas"), width: 1, height: 1,
      designWidth: 1, designHeight: 1, onInvalidate: () => {} });
    expect(calls).toEqual([{ method: "createWithPresent", mode: "preserved-desync" }]);
    expect(asDiagnostics(renderer).rustPresentMode).toBe("preserved-desync");
    renderer.dispose();
  });

  it("falls back to create, with a one-time console note, when the glue has no createWithPresent", async () => {
    window.history.replaceState({}, "", "/?rustPresent=preserved");
    const note = vi.spyOn(console, "info").mockImplementation(() => {});
    const calls: string[] = [];
    const engine = presentEngine();
    (globalThis as Record<string, unknown>).__rustProjectionTest = {
      create: () => { calls.push("create"); return engine; },
      // deliberately no createWithPresent — simulates glue built before present modes existed
    };
    vi.stubEnv("VITE_RUST_PROTOTYPE_MODULE_URL", moduleUrl(
      "export default async function init(){return {}};export class RustRenderer{" +
      "static async create(){return globalThis.__rustProjectionTest.create()}}",
    ));
    vi.stubEnv("VITE_RUST_SCENE_SERIALIZER_URL", moduleUrl(serializerSource));
    const canvas = document.createElement("canvas");
    const renderer = await createRustDrawListExecutor({ canvas, width: 1, height: 1, designWidth: 1,
      designHeight: 1, onInvalidate: () => {} });
    expect(calls).toEqual(["create"]);
    expect(asDiagnostics(renderer).rustPresentMode).toBe("surface");
    expect(note).toHaveBeenCalledTimes(1);
    // A later context restore (same unsupported glue) rebuilds without a second note.
    canvas.dispatchEvent(new Event("webglcontextlost", { cancelable: true }));
    canvas.dispatchEvent(new Event("webglcontextrestored"));
    await vi.waitFor(() => expect(calls).toEqual(["create", "create"]));
    expect(note).toHaveBeenCalledTimes(1);
    renderer.dispose();
  });

  it("never calls createWithPresent when rustPresent=surface, even if the glue has it", async () => {
    window.history.replaceState({}, "", "/?rustPresent=surface");
    const note = vi.spyOn(console, "info").mockImplementation(() => {});
    const calls: string[] = [];
    const engine = presentEngine();
    (globalThis as Record<string, unknown>).__rustProjectionTest = {
      create: () => { calls.push("create"); return engine; },
      createWithPresent: () => { calls.push("createWithPresent"); return engine; },
    };
    vi.stubEnv("VITE_RUST_PROTOTYPE_MODULE_URL", moduleUrl(
      "export default async function init(){return {}};export class RustRenderer{" +
      "static async create(){return globalThis.__rustProjectionTest.create()}" +
      "static async createWithPresent(){return globalThis.__rustProjectionTest.createWithPresent()}}",
    ));
    vi.stubEnv("VITE_RUST_SCENE_SERIALIZER_URL", moduleUrl(serializerSource));
    const renderer = await createRustDrawListExecutor({ canvas: document.createElement("canvas"), width: 1, height: 1,
      designWidth: 1, designHeight: 1, onInvalidate: () => {} });
    expect(calls).toEqual(["create"]);
    expect(asDiagnostics(renderer).rustPresentMode).toBe("surface");
    expect(note).not.toHaveBeenCalled();
    renderer.dispose();
  });

  it("accumulates blitPixels across presents and keeps the last value", async () => {
    window.history.replaceState({}, "", "/?rustPresent=preserved");
    let call = 0;
    const engine = { backend: "WebGL2", resize: () => {}, dispose: () => {}, upload_rgba_batch: () => 0,
      admit_scene: () => JSON.stringify({ accepted: true, revision: 1, unsupportedCommands: 0, resourcePending: 0 }),
      apply_patch: () => "{}",
      present: async () => {
        call++;
        return JSON.stringify({ presented: true, revision: call, draws: 1, resourcePending: 0, unsupportedCommands: 0,
          present: "preserved", blitPixels: call === 1 ? 100 : 40 });
      } };
    (globalThis as Record<string, unknown>).__rustProjectionTest = {
      create: () => engine, createWithPresent: () => engine,
    };
    vi.stubEnv("VITE_RUST_PROTOTYPE_MODULE_URL", moduleUrl(
      "export default async function init(){return {}};export class RustRenderer{" +
      "static async create(){return globalThis.__rustProjectionTest.create()}" +
      "static async createWithPresent(){return globalThis.__rustProjectionTest.createWithPresent()}}",
    ));
    vi.stubEnv("VITE_RUST_SCENE_SERIALIZER_URL", moduleUrl(serializerSource));
    const renderer = await createRustDrawListExecutor({ canvas: document.createElement("canvas"), width: 1, height: 1,
      designWidth: 1, designHeight: 1, onInvalidate: () => {} });
    const diagnostics = asDiagnostics(renderer);
    const list = createDrawList<string>();
    const quad = createQuadView(); quad.w = quad.h = quad.srcW = quad.srcH = 1; list.pushQuad(quad);
    expect(await renderer.render(list)).toBe(true);
    expect(diagnostics.rustBlitPixels).toEqual({ total: 100, last: 100 });
    expect(diagnostics.rustPresentMode).toBe("preserved");
    expect(await renderer.presentScene()).toMatchObject({ presented: true });
    expect(diagnostics.rustBlitPixels).toEqual({ total: 140, last: 40 });
    renderer.dispose();
  });
});

describe("rustGlBackend executor backend choice", () => {
  type GlDiagnostics = { rustPresentMode: string; rustGlBackend: boolean; rustGlRefused: boolean;
    rustGlRefusals: { create: number; restore: number } };
  const engine = (backend: string, extra: Record<string, unknown> = {}) => ({ backend, resize: () => {},
    dispose: () => {}, upload_rgba_batch: () => 0,
    admit_scene: () => JSON.stringify({ accepted: true, revision: 1, unsupportedCommands: 0, resourcePending: 0 }),
    apply_patch: () => "{}",
    present: async () => JSON.stringify({ presented: true, revision: 1, draws: 1, resourcePending: 0, unsupportedCommands: 0 }),
    ...extra });
  const serializerSource = "export function encodeRustScene(){return {bytes:new Uint8Array([1])," +
    "scene:{version:2,revision:1,resources:[],commands:[]},resources:[],textUploads:[],unsupportedCommands:0}};" +
    "export function encodeRustPatch(){return null};export function encodeRustResources(){return new Uint8Array(0)}";
  async function createWith(query: string, glue: { createWithGl?: (mode: string) => unknown }, onInvalidate = () => {}) {
    window.history.replaceState({}, "", query);
    const calls: string[] = [];
    (globalThis as Record<string, unknown>).__rustGlTest = {
      create: () => { calls.push("create"); return engine("webgl2"); },
      createWithPresent: (mode: string) => { calls.push(`createWithPresent:${mode}`); return engine("webgl2"); },
      createWithGl: (mode: string) => { calls.push(`createWithGl:${mode}`); return glue.createWithGl!(mode); },
    };
    vi.stubEnv("VITE_RUST_PROTOTYPE_MODULE_URL", moduleUrl(
      "export default async function init(){return {}};export class RustRenderer{" +
      "static async create(){return globalThis.__rustGlTest.create()}" +
      "static async createWithPresent(canvas,mode){return globalThis.__rustGlTest.createWithPresent(mode)}" +
      (glue.createWithGl ? "static async createWithGl(canvas,mode){return globalThis.__rustGlTest.createWithGl(mode)}" : "") + "}",
    ));
    vi.stubEnv("VITE_RUST_SCENE_SERIALIZER_URL", moduleUrl(serializerSource));
    const canvas = document.createElement("canvas");
    const renderer = await createRustDrawListExecutor({ canvas, width: 1, height: 1,
      designWidth: 1, designHeight: 1, onInvalidate });
    return { renderer, calls, canvas, diagnostics: renderer as unknown as GlDiagnostics };
  }
  const loseAndRestore = (canvas: HTMLCanvasElement) => {
    canvas.dispatchEvent(new Event("webglcontextlost", { cancelable: true }));
    canvas.dispatchEvent(new Event("webglcontextrestored"));
  };

  function fakeContext(canvas: HTMLCanvasElement, dispatch = true) {
    let lossDispatching = false;
    const rejectedRestore = vi.fn();
    const dispatchLost = () => {
      lossDispatching = true;
      try { canvas.dispatchEvent(new Event("webglcontextlost", { cancelable: true })); }
      finally { lossDispatching = false; }
    };
    const extension = {
      loseContext: vi.fn(() => { if (dispatch) queueMicrotask(dispatchLost); }),
      restoreContext: vi.fn(() => {
        if (lossDispatching) { rejectedRestore(); return; }
        if (dispatch) queueMicrotask(() => canvas.dispatchEvent(new Event("webglcontextrestored")));
      })
    };
    const getExtension = vi.fn(() => extension);
    const getContext = vi.spyOn(canvas, "getContext").mockReturnValue({ getExtension } as never);
    return { extension, getContext, getExtension, dispatchLost, rejectedRestore };
  }

  it("releases and restores once per visibility cycle using the same extension and existing restore path", async () => {
    const restore = vi.fn(() => true), invalidate = vi.fn();
    const gl = engine("webgl2-gl", { restore_context: restore });
    const { renderer, canvas, diagnostics } = await createWith("/?rustDiagnostics=1", { createWithGl: () => gl }, invalidate);
    const { extension, getExtension } = fakeContext(canvas);
    try {
      const list = createDrawList<string>(); const quad = createQuadView(); quad.w = quad.h = 1; list.pushQuad(quad);
      expect(await renderer.render(list)).toBe(true);
      expect(extension.loseContext).not.toHaveBeenCalled();
      for (let cycle = 1; cycle <= 2; cycle++) {
        renderer.setContextSuspended!(true);
        renderer.setContextSuspended!(true);
        await Promise.resolve();
        expect(extension.loseContext).toHaveBeenCalledTimes(cycle);
        expect(renderer.stats.contextReady).toBe(false);
        renderer.setContextSuspended!(false);
        renderer.setContextSuspended!(false);
        await vi.waitFor(() => expect(invalidate).toHaveBeenCalledTimes(cycle));
        expect(extension.restoreContext).toHaveBeenCalledTimes(cycle);
        expect(restore).toHaveBeenCalledTimes(cycle);
        expect(renderer.stats.contextReady).toBe(true);
        expect(await renderer.render(list)).toBe(true);
      }
      expect(getExtension).toHaveBeenCalledTimes(2);
      expect(diagnostics.rustGlRefusals).toEqual({ create: 0, restore: 0 });
      expect(diagnostics.rustGlRefused).toBe(false);
      expect((window as unknown as { __mirrorRustStats(): unknown }).__mirrorRustStats()).toMatchObject({
        contextReleases: 2, contextRestores: 2, contextReleased: false, contextSuspended: false
      });
    } finally { renderer.dispose(); }
  });

  it("keeps full, patch, idle, resize and present-only calls quiet while deliberately released", async () => {
    const present = vi.fn(async () => JSON.stringify({ presented: true, revision: 1, draws: 1, resourcePending: 0 }));
    const resize = vi.fn(), admit = vi.fn();
    const { renderer, canvas, diagnostics } = await createWith("/", { createWithGl: () => engine("webgl2-gl", {
      present, resize, admit_scene: admit
    }) });
    fakeContext(canvas);
    const info = vi.spyOn(console, "info"), warn = vi.spyOn(console, "warn");
    try {
      renderer.setContextSuspended!(true);
      await Promise.resolve();
      const list = createDrawList<string>(); const quad = createQuadView(); quad.w = quad.h = 1; list.pushQuad(quad);
      for (let frame = 0; frame < 5; frame++) {
        expect(await renderer.render(list)).toBe(false);
        expect(await renderer.presentScene()).toMatchObject({ presented: false });
        expect(await renderer.patchScene({} as never)).toMatchObject({ presented: false });
        (renderer as unknown as { presentIdle(t: number): number }).presentIdle(frame);
        renderer.resize(2, 2);
      }
      await Promise.resolve();
      expect(present).not.toHaveBeenCalled(); expect(admit).not.toHaveBeenCalled(); expect(resize).not.toHaveBeenCalled();
      expect(info).not.toHaveBeenCalled(); expect(warn).not.toHaveBeenCalled();
      expect(renderer.stats.scenePresentationFailures).toBe(0);
      expect(diagnostics.rustGlRefusals).toEqual({ create: 0, restore: 0 });
    } finally { renderer.dispose(); }
  });

  it("defers an early restore request until after loss dispatch finishes", async () => {
    const restore = vi.fn(() => true), invalidate = vi.fn();
    const { renderer, canvas } = await createWith("/", { createWithGl: () => engine("webgl2-gl", { restore_context: restore }) }, invalidate);
    const { extension, rejectedRestore } = fakeContext(canvas);
    try {
      renderer.setContextSuspended!(true);
      renderer.setContextSuspended!(false);
      renderer.setContextSuspended!(false);
      await Promise.resolve();
      expect(extension.restoreContext).not.toHaveBeenCalled();
      await vi.waitFor(() => expect(invalidate).toHaveBeenCalledOnce());
      expect(rejectedRestore).not.toHaveBeenCalled();
      expect(extension.restoreContext).toHaveBeenCalledOnce();
      expect(restore).toHaveBeenCalledOnce();
      expect(renderer.contextReleased).toBe(false);
    } finally { renderer.dispose(); }
  });

  it.each(["suspended", "disposed"])("cancels a deferred restore when %s before its task runs", async (reason) => {
    const { renderer, canvas } = await createWith("/", { createWithGl: () => engine("webgl2-gl") });
    const { extension, dispatchLost } = fakeContext(canvas, false);
    try {
      renderer.setContextSuspended!(true);
      renderer.setContextSuspended!(false);
      dispatchLost();
      if (reason === "disposed") renderer.dispose();
      else renderer.setContextSuspended!(true);
      await new Promise(resolve => setTimeout(resolve, 0));
      expect(extension.restoreContext).not.toHaveBeenCalled();
    } finally { renderer.dispose(); }
  });

  it("releases again when hidden during restoration", async () => {
    const restore = vi.fn(() => true), invalidate = vi.fn();
    const { renderer, canvas } = await createWith("/", { createWithGl: () => engine("webgl2-gl", { restore_context: restore }) }, invalidate);
    const { extension, dispatchLost, rejectedRestore } = fakeContext(canvas, false);
    try {
      renderer.setContextSuspended!(true);
      renderer.setContextSuspended!(false);
      expect(extension.restoreContext).not.toHaveBeenCalled();
      dispatchLost();
      await vi.waitFor(() => expect(extension.restoreContext).toHaveBeenCalledOnce());
      expect(rejectedRestore).not.toHaveBeenCalled();
      // A new hide during restoration must release the restored context again.
      renderer.setContextSuspended!(true);
      canvas.dispatchEvent(new Event("webglcontextrestored"));
      await vi.waitFor(() => expect(extension.loseContext).toHaveBeenCalledTimes(2));
      expect(invalidate).not.toHaveBeenCalled();
      canvas.dispatchEvent(new Event("webglcontextlost", { cancelable: true }));
      renderer.setContextSuspended!(false);
      await vi.waitFor(() => expect(extension.restoreContext).toHaveBeenCalledTimes(2));
      canvas.dispatchEvent(new Event("webglcontextrestored"));
      await vi.waitFor(() => expect(invalidate).toHaveBeenCalledOnce());
      expect(restore).toHaveBeenCalledTimes(2);
    } finally { renderer.dispose(); }
  });

  it("discards a present rejected by deliberate context loss without recording a failure", async () => {
    let reject!: (error: Error) => void;
    const present = vi.fn(() => new Promise<string>((_resolve, fail) => { reject = fail; }));
    const { renderer, canvas, diagnostics } = await createWith("/", { createWithGl: () => engine("webgl2-gl", { present }) });
    fakeContext(canvas);
    try {
      const pending = renderer.presentScene();
      expect(present).toHaveBeenCalledOnce();
      renderer.setContextSuspended!(true);
      reject(new Error("context lost"));
      expect(await pending).toMatchObject({ presented: false });
      expect(renderer.stats.scenePresentationFailures).toBe(0);
      expect(diagnostics.rustGlRefused).toBe(false);
    } finally { renderer.dispose(); }
  });

  it("rebuilds the wgpu executor after a deliberate release through the same canvas events", async () => {
    const invalidate = vi.fn();
    const { renderer, canvas, calls } = await createWith("/", {}, invalidate);
    const { extension } = fakeContext(canvas);
    try {
      renderer.setContextSuspended!(true);
      await Promise.resolve();
      renderer.setContextSuspended!(false);
      await vi.waitFor(() => expect(invalidate).toHaveBeenCalledOnce());
      expect(extension.loseContext).toHaveBeenCalledOnce();
      expect(extension.restoreContext).toHaveBeenCalledOnce();
      expect(calls).toEqual(["createWithPresent:preserved-desync", "createWithPresent:preserved-desync"]);
    } finally { renderer.dispose(); }
  });

  it("does nothing when no WebGL stage context exists", async () => {
    const { renderer, canvas, diagnostics } = await createWith("/", {});
    vi.spyOn(canvas, "getContext").mockReturnValue(null);
    renderer.setContextSuspended!(true);
    renderer.setContextSuspended!(false);
    expect(renderer.stats.contextReady).toBe(true);
    expect(diagnostics.rustGlRefusals).toEqual({ create: 0, restore: 0 });
    renderer.dispose();
  });

  it("creates through createWithGl in the default present mode when the glue has it", async () => {
    const { renderer, calls, diagnostics } = await createWith("/", { createWithGl: () => engine("webgl2-gl") });
    expect(calls).toEqual(["createWithGl:preserved-desync"]);
    expect(diagnostics.rustGlBackend).toBe(true);
    expect(diagnostics.rustPresentMode).toBe("preserved-desync");
    renderer.dispose();
  });

  it("stays on wgpu under rustGlBackend=0, and under rustPresent=surface", async () => {
    for (const [query, expected] of [["/?rustGlBackend=0", "createWithPresent:preserved-desync"],
      ["/?rustPresent=surface", "create"]] as const) {
      const { renderer, calls, diagnostics } = await createWith(query, { createWithGl: () => engine("webgl2-gl") });
      expect(calls).toEqual([expected]);
      expect(diagnostics.rustGlBackend).toBe(false);
      renderer.dispose();
    }
  });

  it("falls back to wgpu when createWithGl is missing (silently) or refuses (logged, counted)", async () => {
    const note = vi.spyOn(console, "info").mockImplementation(() => {});
    const missing = await createWith("/?rustPresent=direct", {});
    expect(missing.calls).toEqual(["createWithPresent:direct"]);
    expect(missing.diagnostics.rustGlBackend).toBe(false);
    expect(missing.diagnostics.rustGlRefused).toBe(false);
    missing.renderer.dispose();
    const refused = await createWith("/?rustPresent=direct", { createWithGl: () => { throw new Error("no context"); } });
    expect(refused.calls).toEqual(["createWithGl:direct", "createWithPresent:direct"]);
    expect(refused.diagnostics.rustGlBackend).toBe(false);
    expect(refused.diagnostics.rustGlRefusals).toEqual({ create: 1, restore: 0 });
    expect(note).toHaveBeenCalledTimes(1);
    refused.renderer.dispose();
  });

  it("restores a GL engine in place on webglcontextrestored, without rebuilding or switching backend", async () => {
    let restores = 0;
    const gl = engine("webgl2-gl", { restore_context: () => { restores++; return true; } });
    const { renderer, calls, canvas, diagnostics } = await createWith("/", { createWithGl: () => gl });
    loseAndRestore(canvas);
    await vi.waitFor(() => expect(restores).toBe(1));
    expect(calls).toEqual(["createWithGl:preserved-desync"]);
    expect(diagnostics.rustGlBackend).toBe(true);
    expect(diagnostics.rustGlRefusals).toEqual({ create: 0, restore: 0 });
    renderer.dispose();
  });

  it("latches GL off once refused: a refused in-place restore rebuilds on wgpu and later restores never retry GL", async () => {
    const note = vi.spyOn(console, "info").mockImplementation(() => {});
    const gl = engine("webgl2-gl", { restore_context: () => false });
    const { renderer, calls, canvas, diagnostics } = await createWith("/", { createWithGl: () => gl });
    loseAndRestore(canvas);
    await vi.waitFor(() => expect(calls).toEqual(["createWithGl:preserved-desync", "createWithPresent:preserved-desync"]));
    await vi.waitFor(() => expect(diagnostics.rustGlBackend).toBe(false));
    expect(diagnostics.rustGlRefused).toBe(true);
    expect(diagnostics.rustGlRefusals).toEqual({ create: 0, restore: 1 });
    loseAndRestore(canvas);
    await vi.waitFor(() => expect(calls).toHaveLength(3));
    expect(calls[2]).toBe("createWithPresent:preserved-desync");
    expect(note).toHaveBeenCalledTimes(1);
    renderer.dispose();
  });
});

describe("rustFast WP1 bounded Bitmap text cache (rustTextEvict)", () => {
  function mockInkContext(): void {
    vi.spyOn(HTMLCanvasElement.prototype, "getContext").mockImplementation((function (this: HTMLCanvasElement) {
      return {
        getContextAttributes() { return { alpha: true }; },
        clearRect() {}, drawImage() {},
        getImageData(_x: number, _y: number, width: number, height: number) {
          return { data: new Uint8ClampedArray(Math.max(1, width) * Math.max(1, height) * 4) };
        },
        measureText(value: string) {
          return { width: value.length * 8, actualBoundingBoxAscent: 10, actualBoundingBoxDescent: 3,
            fontBoundingBoxAscent: 10, fontBoundingBoxDescent: 3 };
        },
        fillText() {}, strokeText() {},
      } as unknown as CanvasRenderingContext2D;
    }) as never);
  }

  function stubEngineAndSerializer(serializerSource: string): void {
    vi.stubEnv("VITE_RUST_PROTOTYPE_MODULE_URL", moduleUrl(
      "export default async function init(){return {}};export class RustRenderer{static async create(){return globalThis.__rustProjectionTest.engine}}",
    ));
    vi.stubEnv("VITE_RUST_SCENE_SERIALIZER_URL", moduleUrl(serializerSource));
  }

  // A one-label scene whose `text` changes every commit, like the idle-combat clock: each commit's resource
  // list carries only the CURRENT text's key, so the previous one becomes unreferenced one commit later.
  const labelRecord = (text: string): StageTextRecord => ({ key: "label", insertionIndex: 0, text,
    runs: [{ text }], transform: [1, 0, 0, 1, 0, 0],
    style: { fontFamily: "sans-serif", fontSize: 16, fill: "#ffffff" } } as StageTextRecord);

  function setUpRenderer(releaseCalls: Array<ReadonlyArray<{ operation: string; key: string }>>,
    uploadCalls: string[][] = []) {
    (globalThis as Record<string, unknown>).__rustProjectionTest = {
      engine: { backend: "WebGL2", resize: () => {}, dispose: () => {},
        upload_rgba_batch: () => 0,
        admit_scene: () => JSON.stringify({ accepted: true, revision: 1, unsupportedCommands: 0, resourcePending: 0 }),
        apply_patch: () => { throw new Error("unexpected patch"); },
        present: async () => JSON.stringify({ presented: true, revision: 1, draws: 1, resourcePending: 0, unsupportedCommands: 0 }) },
      encode: (input: { revision: number; texts: readonly StageTextRecord[];
        resolveText(record: StageTextRecord): { resource: { key: string; width: number; height: number }; pixels: Uint8Array } | null }) => {
        const resolved = input.resolveText(input.texts[0])!;
        return { bytes: new Uint8Array([1]), scene: { version: 2, revision: input.revision, width: 1, height: 1,
          designWidth: 1, designHeight: 1, commands: [], resources: [resolved.resource] },
          resources: [resolved.resource], textUploads: [{ ...resolved.resource, pixels: resolved.pixels }], unsupportedCommands: 0 };
      },
      releaseCalls,
      uploadCalls,
    };
    stubEngineAndSerializer(
      "export function encodeRustScene(input){return globalThis.__rustProjectionTest.encode(input)};" +
      "export function encodeRustPatch(){return null};" +
      "export function encodeRustResources(items){globalThis.__rustProjectionTest.uploadCalls.push(items.map((item)=>item.key));return new Uint8Array(items.length)};" +
      "export function encodeRustResourceUpdates(items){globalThis.__rustProjectionTest.releaseCalls.push(items);return new Uint8Array(0)}",
    );
    return createRustDrawListExecutor({ canvas: document.createElement("canvas"), width: 1, height: 1,
      designWidth: 1, designHeight: 1, onInvalidate: () => {} });
  }

  it("bounds the Bitmap cache, releases Rust textures for keys the committed scene dropped, and re-rasterises AND re-uploads a released key on reuse", async () => {
    mockInkContext();
    const getContextSpy = vi.spyOn(HTMLCanvasElement.prototype, "getContext");
    const releaseCalls: Array<ReadonlyArray<{ operation: string; key: string }>> = [];
    const uploadCalls: string[][] = [];
    const renderer = await setUpRenderer(releaseCalls, uploadCalls);
    try {
      // Drive enough distinct labels to overflow the ~96-key recently-unreferenced pool: each commit only
      // references its OWN text, so the one before it becomes unreferenced one commit later.
      for (let i = 0; i < 110; i++) expect(await renderer.render(createDrawList<string>(), [labelRecord(`T${i}`)])).toBe(true);
      expect(renderer.rustTextEvictions).toBeGreaterThan(0);
      // The Bitmap cache never grew past "the eviction pool, plus the one label currently on screen".
      expect(renderer.rustTextCacheResources).toBeLessThanOrEqual(97);
      const released = releaseCalls.flat().filter((op) => op.operation === "release").map((op) => op.key);
      expect(released.some((key) => key.includes(":T0:"))).toBe(true); // the oldest label was released
      // Re-submitting the released label re-rasterises (2 fresh getContext calls: ink and readPixels' scratch
      // canvas; the measuring context is reused) rather than serving the evicted cache entry — AND the fresh bytes actually reach a
      // new Rust upload batch, not just the JS cache (a re-raster that is never re-uploaded would leave the
      // Rust texture released while the scene keeps referencing it).
      const before = getContextSpy.mock.calls.length;
      const uploadsBefore = uploadCalls.length;
      expect(await renderer.render(createDrawList<string>(), [labelRecord("T0")])).toBe(true);
      expect(getContextSpy.mock.calls.length).toBe(before + 2);
      expect(uploadCalls.length).toBeGreaterThan(uploadsBefore);
      expect(uploadCalls.at(-1)!.some((key) => key.includes(":T0:"))).toBe(true);
    } finally { renderer.dispose(); }
  });

  it("does not re-rasterise a label still inside the recently-unreferenced pool", async () => {
    mockInkContext();
    const getContextSpy = vi.spyOn(HTMLCanvasElement.prototype, "getContext");
    const renderer = await setUpRenderer([]);
    try {
      expect(await renderer.render(createDrawList<string>(), [labelRecord("steady")])).toBe(true);
      expect(await renderer.render(createDrawList<string>(), [labelRecord("other")])).toBe(true);
      const before = getContextSpy.mock.calls.length;
      // "steady" dropped out of reference only once (one commit ago); the pool protects it from a re-raster.
      expect(await renderer.render(createDrawList<string>(), [labelRecord("steady")])).toBe(true);
      expect(getContextSpy.mock.calls.length).toBe(before);
      expect(renderer.rustTextEvictions).toBe(0);
    } finally { renderer.dispose(); }
  });

  it("never evicts or releases anything with the switch off, matching today's unbounded cache", async () => {
    window.history.replaceState({}, "", "/?rustTextEvict=0");
    mockInkContext();
    const releaseCalls: Array<ReadonlyArray<{ operation: string; key: string }>> = [];
    const renderer = await setUpRenderer(releaseCalls);
    try {
      for (let i = 0; i < 110; i++) expect(await renderer.render(createDrawList<string>(), [labelRecord(`T${i}`)])).toBe(true);
      expect(releaseCalls).toHaveLength(0);
      expect(renderer.rustTextEvictions).toBe(0);
      expect(renderer.rustTextCacheResources).toBe(110); // every distinct label is still cached
    } finally { renderer.dispose(); }
  });

  // The invariant: "no eviction while a key is in flight." `asyncSubmissionRevision` (the
  // mirror renderer above this executor) is expected to serialize builds, but this proves the EXECUTOR does
  // not merely trust that: two `render()` calls fired back-to-back, with neither awaited before the other
  // starts, race exactly the way a caller bug (or a future caller) could.
  it("never evicts a key a still-encoding sibling submission needs, even when two renders overlap", async () => {
    mockInkContext();
    const getContextSpy = vi.spyOn(HTMLCanvasElement.prototype, "getContext");
    const releaseCalls: Array<ReadonlyArray<{ operation: string; key: string }>> = [];
    const renderer = await setUpRenderer(releaseCalls);
    try {
      // Fill the recently-unreferenced pool to EXACTLY its limit, no overflow yet: T0..T95 pooled, T96 the
      // one currently-referenced key. 97 sequential (awaited) commits, so this part of the setup is race-free.
      for (let i = 0; i <= 96; i++) expect(await renderer.render(createDrawList<string>(), [labelRecord(`T${i}`)])).toBe(true);
      expect(releaseCalls).toHaveLength(0);
      // Build A (references "T97") would normally push the pool one over its limit and evict the oldest
      // pooled key, "T0". Build B (references "T0") is started here WITHOUT awaiting A first — both
      // `render()` calls run their synchronous encode-and-pin prefix in this same synchronous stretch of
      // code, before either's queued continuation (a microtask) gets a chance to run, so B's pin on "T0" is
      // already recorded by the time A's continuation — including A's own eviction decision — executes.
      const getContextBeforeOverlap = getContextSpy.mock.calls.length;
      const pendingA = renderer.render(createDrawList<string>(), [labelRecord("T97")]);
      const pendingB = renderer.render(createDrawList<string>(), [labelRecord("T0")]);
      expect(await pendingA).toBe(true);
      expect(await pendingB).toBe(true);
      // "T0" must never be released, no matter how much ORDINARY pool churn the rest of the pair causes:
      // once A settles, "T97" (A's own key, now abandoned by B's scene) becomes a fresh pool candidate and
      // legitimately evicts something else on B's own commit — that is normal eviction, not the race this
      // test exists to close, so this deliberately does not assert a total eviction count of zero.
      const released = releaseCalls.flat().filter((op) => op.operation === "release").map((op) => op.key);
      expect(released.some((key) => key.includes(":T0:"))).toBe(false);
      // The strongest proof "T0" survived: exactly 2 fresh getContext calls happened (ink and readPixels'
      // scratch canvas; the measuring context is reused) — ALL of them "T97"'s own first-ever raster (a brand new key). "T0"
      // contributed none: B's encode found it still cached. A release followed by a forced re-raster would
      // show up as 2 MORE calls than this.
      expect(getContextSpy.mock.calls.length).toBe(getContextBeforeOverlap + 2);
    } finally { renderer.dispose(); }
  });
});

describe("rustTextPatch executor", () => {
  function mockInkContext(): void {
    vi.spyOn(HTMLCanvasElement.prototype, "getContext").mockImplementation((function (this: HTMLCanvasElement) {
      return {
        getContextAttributes() { return { alpha: true }; },
        clearRect() {}, drawImage() {},
        getImageData(_x: number, _y: number, width: number, height: number) {
          return { data: new Uint8ClampedArray(Math.max(1, width) * Math.max(1, height) * 4) };
        },
        measureText(value: string) {
          return { width: value.length * 8, actualBoundingBoxAscent: 10, actualBoundingBoxDescent: 3,
            fontBoundingBoxAscent: 10, fontBoundingBoxDescent: 3 };
        },
        fillText() {}, strokeText() {},
      } as unknown as CanvasRenderingContext2D;
    }) as never);
  }
  const clock = (text: string): StageTextRecord => ({ key: "clock:0:0", insertionIndex: 1, text, labelId: "clock",
    runs: [{ text }], transform: [1, 0, 0, 1, 4, 4],
    style: { fontFamily: "sans-serif", fontSize: 16, fill: "#ffffff" } } as StageTextRecord);
  // The real serializer; an engine that logs every call and accepts whatever it is handed.
  async function setUp(engineExtras: Record<string, unknown> = { patch_resources: true }) {
    const calls: Array<{ call: string; body?: Record<string, unknown>; bytes?: number }> = [];
    let revision = 0;
    (globalThis as Record<string, unknown>).__rustProjectionTest = {
      engine: { backend: "WebGL2", resize: () => {}, dispose: () => {}, ...engineExtras,
        upload_rgba_batch: (bytes: Uint8Array) => { calls.push({ call: "upload", bytes: bytes.byteLength,
          body: { magic: new TextDecoder().decode(bytes.subarray(0, 4)) } }); return 0; },
        admit_scene: (bytes: Uint8Array) => { const body = JSON.parse(new TextDecoder().decode(bytes)); revision = body.revision;
          calls.push({ call: "admit", body });
          return JSON.stringify({ accepted: true, revision, unsupportedCommands: 0, resourcePending: 0 }); },
        apply_patch: (bytes: Uint8Array) => { const body = JSON.parse(new TextDecoder().decode(bytes)); revision = body.revision;
          calls.push({ call: "patch", body });
          return JSON.stringify({ accepted: true, revision, unsupportedCommands: 0, resourcePending: 0 }); },
        present: async () => JSON.stringify({ presented: true, revision, draws: 1, resourcePending: 0, unsupportedCommands: 0 }) },
    };
    vi.stubEnv("VITE_RUST_PROTOTYPE_MODULE_URL", moduleUrl(
      "export default async function init(){return {}};export class RustRenderer{static async create(){return globalThis.__rustProjectionTest.engine}}",
    ));
    const renderer = await createRustDrawListExecutor({ canvas: document.createElement("canvas"), width: 40, height: 40,
      designWidth: 40, designHeight: 40, onInvalidate: () => {} });
    const list = createDrawList<string>();
    const quad = createQuadView(); quad.w = quad.h = 4; list.pushQuad(quad);
    expect(await renderer.admitScene(list, [clock("04:00")], { primitives: [{ id: "q", index: 0 }], groups: [] }))
      .toMatchObject({ presented: true });
    return { renderer: renderer as typeof renderer & { patchesText?: boolean; rustTextCacheResources?: number;
      rustTextEvictions?: number }, calls };
  }

  it("uploads the new raster, then patches the label with the next resource list, and evicts through the tracker", async () => {
    window.history.replaceState({}, "", "/?rustFastVerify=1");
    mockInkContext();
    const { renderer, calls } = await setUp();
    try {
      expect(renderer.patchesText).toBe(true);
      const admitted = calls.find((entry) => entry.call === "admit")!.body!;
      const oldKey = (admitted.resources as Array<{ key: string }>).find((resource) => resource.key.startsWith("text:"))!.key;
      calls.length = 0;
      expect(await renderer.patchScene({ primitives: [], groups: [], texts: [clock("04:01")] }))
        .toMatchObject({ presented: true });
      expect(calls.map((entry) => entry.call)).toEqual(["upload", "patch"]);
      const patch = calls[1].body as { updates: Array<{ id: string; command: Record<string, unknown> }>;
        resources: Array<{ key: string }> };
      expect(patch.updates).toHaveLength(1);
      expect(patch.updates[0]).toMatchObject({ id: "tclock:0:0", command: { kind: "rasterText" } });
      const newKey = patch.updates[0].command.resource as string;
      expect(newKey).toContain(":04:01:");
      // The verify hook, side-effect free: the committed command is the one the patch's own carrier produces, and
      // a rebuilt record asking for anything else (here other text, hence another raster key) is reported.
      const verify = (renderer as unknown as { verifyTextCommands(records: StageTextRecord[]): string[] }).verifyTextCommands;
      const uploadsBefore = calls.length;
      expect(verify([clock("04:01")])).toEqual([]);
      expect(verify([clock("04:59")])).toEqual(["tclock:0:0: patched record differs from the rebuilt one"]);
      expect(verify([{ ...clock("04:01"), key: "nope:0:0" } as StageTextRecord])).toEqual(["tnope:0:0: no command"]);
      expect(calls.length).toBe(uploadsBefore);
      expect(patch.resources.map((resource) => resource.key)).toContain(newKey);
      expect(patch.resources.map((resource) => resource.key)).not.toContain(oldKey);
      // A clock ticking well past the eviction pool keeps the Bitmap cache bounded: the patch path reports each
      // commit to the same tracker a full build does, so replaced keys age out and the current one never does.
      for (let i = 2; i < 130; i++)
        expect(await renderer.patchScene({ primitives: [], groups: [], texts: [clock(`04:${String(i).padStart(3, "0")}`)] }))
          .toMatchObject({ presented: true });
      expect(renderer.rustTextEvictions).toBeGreaterThan(0);
      expect(renderer.rustTextCacheResources).toBeLessThanOrEqual(97);
      expect(calls.filter((entry) => entry.call === "admit")).toHaveLength(0);
    } finally { renderer.dispose(); }
  });

  it("includes msdf.baselinePx in the Bitmap resource key, so a baseline-only shift still re-rasterises", async () => {
    mockInkContext();
    const { renderer, calls } = await setUp();
    try {
      const admitted = calls.find((entry) => entry.call === "admit")!.body!;
      const oldKey = (admitted.resources as Array<{ key: string }>).find((resource) => resource.key.startsWith("text:"))!.key;
      // Same text, with an outline added this time; this alone already changes the resource key (the stroke
      // is part of `record.style`), so this patch is only the setup for the real proof below.
      const outlined = (text: string, baselinePx: number): StageTextRecord => ({ ...clock(text),
        style: { ...clock(text).style, stroke: { color: "#000000", width: 4 } },
        msdf: { url: "/res/fixture.ttf", faceKey: "fixture", measuredAdvance: 40, baselinePx } } as StageTextRecord);
      calls.length = 0;
      expect(await renderer.patchScene({ primitives: [], groups: [], texts: [outlined("04:00", 18)] }))
        .toMatchObject({ presented: true });
      const firstPatch = calls.find((entry) => entry.call === "patch")!.body as
        { updates: Array<{ command: Record<string, unknown> }> };
      const firstKey = firstPatch.updates[0].command.resource as string;
      expect(firstKey).not.toBe(oldKey);
      // SAME text, style and tint as the patch above — ONLY `msdf.baselinePx` differs (18 -> 26), exactly the
      // shape of the real-world case: a sibling rich-text run on the same line changing the line's shared
      // ascent/descent shifts THIS run's producer-computed baseline without touching its own text/style/tint.
      // Without baselinePx in the key, this would silently keep serving the stale raster at the old baseline.
      calls.length = 0;
      expect(await renderer.patchScene({ primitives: [], groups: [], texts: [outlined("04:00", 26)] }))
        .toMatchObject({ presented: true });
      const secondPatch = calls.find((entry) => entry.call === "patch")!.body as
        { updates: Array<{ command: Record<string, unknown> }> };
      const secondKey = secondPatch.updates[0].command.resource as string;
      expect(secondKey).not.toBe(firstKey);
    } finally { renderer.dispose(); }
  });

  it("is not advertised, and a text patch refuses, without the renderer capability or with the switch off", async () => {
    mockInkContext();
    const older = await setUp({});
    try {
      expect(older.renderer.patchesText).toBe(false);
      expect(await older.renderer.patchScene({ primitives: [], groups: [], texts: [clock("04:01")] }))
        .toMatchObject({ presented: false, reason: "retained patch requires full scene admission" });
    } finally { older.renderer.dispose(); }
    window.history.replaceState({}, "", "/?rustTextPatch=0");
    const off = await setUp();
    try { expect(off.renderer.patchesText).toBe(false); } finally { off.renderer.dispose(); }
  });
});
