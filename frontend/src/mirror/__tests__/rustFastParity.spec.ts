// End-to-end gate for the Rust producer's CPU work-savers (lazy composition, snapshot reuse, the scene index, the
// hidden-subtree memo, and the retained held-override, offset, wire-spread, tween-root and undrawn-wire patches),
// which are always on. The executor here records instead of drawing; nothing else is stubbed out of the producer
// path (build, retained composition, retained patches, wire patches, snapshot publication).
//
// The reference is `rustFastVerify=1`: every reused or patched answer is shadow-checked against a from-scratch
// recompute (a shadow build, a full scan, a fresh walk), and each family reports its verify runs and mismatches.
// Each scenario runs twice on the same deterministic clock, once as shipped and once verified. The verified run must
// report verify runs where a lane engaged and no mismatch anywhere, and the shipped run must leave the same steps
// and draw the same picture after every submission, so the verify mode cannot hide a divergence of the shipped path.
// Where the gate needs the picture rather than the call sequence, it composes the last admitted scene with every
// later patch applied, the way the executor does, within float32 rounding.
//
// Set COUCHCOOP_RUST_FAST_PARITY_QUERY to gate another query against the verified run of the main scenario.
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import type { DrawList } from "@godot-scene-web/canvas";
import { createClipRectView, createNinePatchView, createQuadView, createTexturedMeshView } from "@godot-scene-web/canvas";
import type { StageTextRecord } from "@/mirror/renderer/stage/stageTypes";
import * as rustScene from "@godot-scene-web/canvas/rust-prototype";
import { applySceneDelta, createMirrorState, parseSceneDelta, type MirrorState } from "@/mirror/sceneTree";

vi.mock("@/render/quality", async (importOriginal) => ({
  ...await importOriginal<typeof import("@/render/quality")>(),
  renderQuality: () => ({ tier: "very-low" }), stagePixelRatio: () => 1,
}));
vi.mock("@/mirror/mirrorSettings", async (importOriginal) => ({
  ...await importOriginal<typeof import("@/mirror/mirrorSettings")>(),
  mirrorSettings: { ...(await importOriginal<typeof import("@/mirror/mirrorSettings")>()).mirrorSettings,
    shaderMode: "off", particleMode: "off", staticBgEnabled: true, spineMode: "static" },
}));
vi.mock("@/mirror/fonts", () => ({ ensureNodeFonts: vi.fn(), fontFaceInjectionVersion: () => 0, loadMirrorFont: vi.fn(async () => undefined) }));

import { createStageMirrorRenderer } from "@/mirror/renderer/stage/createStageMirrorRenderer";
import { readRendererComparisonConfig, rendererComparisonConfig } from "@/mirror/rendererComparison";

/** The shadow-checked reference every scenario is also run under. */
const VERIFY = "rustFastVerify=1";

const PARITY_QUERIES = [
  "",
  ...(process.env.COUCHCOOP_RUST_FAST_PARITY_QUERY ? [process.env.COUCHCOOP_RUST_FAST_PARITY_QUERY] : []),
];

// Captured before any test fakes timers: yielding one real macrotask drains the executor's promise chain.
const realSetTimeout = globalThis.setTimeout.bind(globalThis);
const turn = () => new Promise<void>((resolve) => realSetTimeout(resolve, 0));

const encodeRustScene = rustScene.encodeRustScene as unknown as (input: Record<string, unknown>) => { scene: unknown };

type Submission = Record<string, unknown> & { call: "admit" | "patch" | "present" };

const I = [1, 0, 0, 1, 0, 0];
const xf = (m: readonly number[]) => ({ xAxis: { x: m[0], y: m[1] }, yAxis: { x: m[2], y: m[3] }, origin: { x: m[4], y: m[5] } });
const box = (w: number, h: number) => ({ position: { x: 0, y: 0 }, size: { x: w, y: h } });
const fill = (html: string) => ({ r: 1, g: 1, b: 1, a: 1, html });
const FONT = { resourcePath: "res://fonts/kreon_regular.ttf" };
const BG_SCENE = "res://scenes/backgrounds/glade/glade_background.tscn";
const label = (text: string) => ({ text: { text, fontSize: 20, textColor: { html: "#ffffffff" } }, font: FONT });

function sceneNodes(rewards: boolean): Array<Record<string, unknown>> {
  const node = (id: string, parentId: string | null, nodeType: string, transform: readonly number[],
    extra: Record<string, unknown> = {}) => ({ id, parentId, name: id, nodeType, visible: true, transform: xf(transform), ...extra });
  const nodes = [
    node("stage", null, "Control", I, { localRect: box(1920, 1080) }),
    // A combat backdrop the static background replaces: its subtree is skipped by the build.
    node("combat", "stage", "Control", I, { name: "CombatSceneContainer", localRect: box(1920, 1080) }),
    node("bgc", "combat", "Control", I, { name: "BgContainer", localRect: box(1920, 1080) }),
    node("bg", "bgc", "ColorRect", I, { sceneFilePath: BG_SCENE, localRect: box(1920, 1080), fillColor: fill("#203040ff") }),
    // An opaque static island with text: a static pixel-cache candidate.
    node("panel", "stage", "ColorRect", [1, 0, 0, 1, 100, 120], { localRect: box(300, 200), fillColor: fill("#336699ff") }),
    node("panelLabel", "panel", "Label", [1, 0, 0, 1, 10, 80], { localRect: box(200, 40), ...label("Panel") }),
    node("panelA", "panel", "ColorRect", [1, 0, 0, 1, 10, 10], { localRect: box(50, 50), fillColor: fill("#aa3333ff") }),
    node("panelB", "panel", "ColorRect", [1, 0, 0, 1, 70, 10], { localRect: box(40, 40), fillColor: fill("#33aa33ff") }),
    // A wire-pinned idle loop: retained local-animation patches.
    node("pulse", "stage", "ColorRect", [1, 0, 0, 1, 500, 500], { localRect: box(40, 40), fillColor: fill("#ffcc00ff"),
      pinnedLoopAnim: "mapPointPulse" }),
    // Position tweens: transform overrides until the wire pose arrives, so every frame is a full build.
    node("mover", "stage", "ColorRect", [1, 0, 0, 1, 700, 300], { localRect: box(120, 80), fillColor: fill("#8844ccff") }),
    node("moverHit", "mover", "Control", [1, 0, 0, 1, 10, 10], { name: "Hitbox", localRect: box(100, 60), mouseFilter: 0 }),
    node("moverLabel", "mover", "Label", [1, 0, 0, 1, 0, 90], { localRect: box(120, 30), ...label("Move") }),
    // An opacity tween: retained alpha patches.
    node("fader", "stage", "ColorRect", [1, 0, 0, 1, 1200, 600], { localRect: box(160, 90), fillColor: fill("#cc8844ff") }),
    node("faderLabel", "fader", "Label", I, { localRect: box(160, 30), ...label("Fade") }),
    // A box-less group whose volatile transform upsert is admitted as a retained wire patch.
    node("orbit", "stage", "Node2D", [1, 0, 0, 1, 1500, 200]),
    node("orbitDot", "orbit", "ColorRect", I, { localRect: box(30, 30), fillColor: fill("#ffffffff") }),
    node("orbitLabel", "orbit", "Label", [1, 0, 0, 1, 0, 40], { localRect: box(100, 30), ...label("Orbit") }),
    node("orbitDot2", "orbit", "ColorRect", [1, 0, 0, 1, 40, 0], { localRect: box(30, 30), fillColor: fill("#eeeeeeff") }),
    node("orbitHit", "orbit", "Control", I, { name: "Hitbox", localRect: box(70, 30), mouseFilter: 0 }),
    // A hand holder, present on every step (the scene index): exercises `handPresent`'s candidate scan
    // on every tick, not just the reward steps below.
    node("hand", "stage", "NPlayerHand", I, { localRect: box(400, 300) }),
    node("holder", "hand", "NHandCardHolder", [1, 0, 0, 1, 700, 900], { localRect: box(200, 300) }),
    node("holderHit", "holder", "Control", I, { name: "Hitbox", localRect: box(200, 300), mouseFilter: 0 }),
  ];
  if (rewards) nodes.push(
    node("rewards", "stage", "NRewardsScreen", [1, 0, 0, 1, 800, 200], { localRect: box(400, 500) }),
    node("rowA", "rewards", "NRewardButton", I, { localRect: box(400, 80), fillColor: fill("#444444ff") }),
    node("rowAHit", "rowA", "Control", I, { name: "Hitbox", localRect: box(400, 80), mouseFilter: 0 }),
    node("rowB", "rewards", "NRewardButton", [1, 0, 0, 1, 0, 100], { localRect: box(400, 80), focused: true, fillColor: fill("#555555ff") }),
    node("rowBHit", "rowB", "Control", I, { name: "Hitbox", localRect: box(400, 80), mouseFilter: 0 }),
    // A full-stage opaque curtain painted AFTER the reward rows (a later `stage` child): exercises `coverAbove`'s
    // candidate scan actually finding a cover (the scene index), not just agreeing on an empty miss.
    node("coverCurtain", "stage", "ColorRect", I, { localRect: box(1920, 1080), fillColor: fill("#000000cc") }),
  );
  return nodes;
}

function keyframe(state: MirrorState, rewards: boolean): void {
  const upserts = sceneNodes(rewards);
  applySceneDelta(state, parseSceneDelta({ type: "scene-delta", full: true, screenType: "combat", upserts,
    orderedIds: upserts.map((node) => node.id as string) })!);
}

function delta(state: MirrorState, upserts: Array<Record<string, unknown>>, hints: unknown[] = []): void {
  applySceneDelta(state, parseSceneDelta({ type: "scene-delta", full: false, screenType: "combat", upserts, hints })!);
}

const positionHint = (targetId: string, end: readonly number[], durationMs: number) =>
  ({ targetId, property: "position", durationMs, trans: "Expo", ease: "Out", endTransform: [...end] });

function dumpList(list: DrawList<string>): unknown[] {
  const views = { quad: createQuadView(), ninePatch: createNinePatchView(), texturedMesh: createTexturedMeshView(64, 96),
    clipPush: createClipRectView() };
  const copy = (view: object) => Object.fromEntries(Object.entries(view).map(([key, value]) =>
    [key, ArrayBuffer.isView(value) ? Array.from(value as Float32Array) : value]));
  return Array.from({ length: list.count }, (_, index) => {
    const kind = list.kindNameAt(index);
    const view = kind === "quad" ? list.readQuad(index, views.quad)
      : kind === "ninePatch" ? list.readNinePatch(index, views.ninePatch)
        : kind === "texturedMesh" ? list.readTexturedMesh(index, views.texturedMesh)
          : kind === "clipPush" ? list.readClipRect(index, views.clipPush) : null;
    return { kind, texture: list.textureAt(index), view: view ? copy(view) : null };
  });
}

/** Whether the recording executor advertises clip translation (`translatesClips`), as the Rust executor does. */
let executorTranslatesClips = true;
/** How many coming admissions the recording executor refuses (a pending resource), as a real executor may. */
let executorRefusesAdmits = 0;

function recordingExecutor(log: Submission[]) {
  const stats = { completedFrames: 0, frames: 0, resourcePending: 0, textureFailures: 0, textures: 0,
    contextReady: true, presentationValid: false, objects: 0 };
  const settle = () => { stats.frames++; stats.completedFrames++; stats.presentationValid = true;
    return Promise.resolve({ presented: true }); };
  return {
    stats, app: { renderer: {} }, resize: () => { stats.presentationValid = false; }, dispose: () => {},
    textureSize: () => null, prefetch: () => {}, textureFailureDetails: () => [], setTraceFrameId: () => {},
    bindPixelTexture: () => {}, pollDiagnostics: () => {},
    textOutcomes: () => ({ requested: "native", actual: "native", native: 0, slug: 0, slugCached: 0, reasons: {} }),
    render: () => { throw new Error("the retained Rust path never submits a legacy render"); },
    admitScene: (list: DrawList<string>, texts: readonly StageTextRecord[], plan: unknown) => {
      if (executorRefusesAdmits > 0) { executorRefusesAdmits--; log.push({ call: "admit", refused: true, list: [], texts: [], plan: { primitives: [], groups: [] } });
        return Promise.resolve({ presented: false, reason: "pending resource" }); }
      const encoded = encodeRustScene({ drawList: list, revision: 1, width: 1920, height: 1080, designWidth: 1920,
        designHeight: 1080, resolveTexture: (texture: string) => ({ key: texture, width: 64, height: 64 }), texts, plan,
        resolveText: (record: StageTextRecord) => ({ resource: { key: `text:${record.key}`, width: 4, height: 4 },
          pixels: new Uint8Array(64), width: 4, height: 4, transform: record.transform, alpha: record.alpha }) });
      log.push({ call: "admit", encoded: JSON.stringify(encoded.scene), list: dumpList(list),
        texts: structuredClone(texts), plan: structuredClone(plan) });
      return settle();
    },
    patchScene: (patch: unknown) => { log.push({ call: "patch", patch: structuredClone(patch) }); return settle(); },
    presentScene: () => { log.push({ call: "present" }); return settle(); },
    translatesClips: executorTranslatesClips,
  };
}

function stage(): HTMLElement {
  const element = document.createElement("div");
  Object.defineProperties(element, { clientWidth: { value: 1920 }, clientHeight: { value: 1080 } });
  element.getBoundingClientRect = () => ({ x: 0, y: 0, left: 0, top: 0, right: 1920, bottom: 1080, width: 1920, height: 1080, toJSON() {} });
  document.body.append(element);
  return element;
}

type Diagnostics = { draw: Record<string, number>; effective: Record<string, unknown>; frameIdentity: unknown;
  asyncSubmissionRevision: number | null; readiness: string; failure?: string };
const diagnostics = () => (window as unknown as { __mirrorRendererDiagnostics(): Diagnostics }).__mirrorRendererDiagnostics();
const clockAt = (ms: number) => (window as unknown as { __mirrorSetDiagnosticClock(ms: number): Promise<unknown> })
  .__mirrorSetDiagnosticClock(ms);

/** What a scenario script drives: the scene, plus one reconcile (`offer`) or one clock frame (`tick`) per step. */
type ScenarioContext = { state: MirrorState; renderer: ReturnType<typeof createStageMirrorRenderer>;
  offer(step: string): Promise<void>; tick(step: string, at: number): Promise<void> };
type HiddenMemoDiagnostics = { builds: number; bypassedBuilds: number; hits: number; replayedNodes: number;
  verified: number; verifyMismatches: number; missReasons: Record<string, number> };
type HeldOverrideDiagnostics = { heldOverridePatches: number; heldOverrideDeclines: Record<string, number>;
  heldOverrideVerifyRuns?: number; heldOverrideVerifyMismatches?: number; heldOverrideVerifyMaxError?: number;
  heldOverrideVerifyFirstMismatch?: string | null };

type TweenRootDiagnostics = { patches: number; roots: number; declines: Record<string, number>; verifyRuns?: number;
  verifyMismatches?: number; verifyFirstMismatch?: string | null; verifyKinds?: Record<string, number> };
type WireSpreadDiagnostics = { patches: number; spans: number; shifted: number; declines: Record<string, number>;
  verifyRuns?: number; verifyMismatches?: number; verifyFirstMismatch?: string | null; verifyKinds?: Record<string, number> };
type VerifyFamily = { verifyRuns?: number; verifyMismatches?: number; verifyFirstMismatch?: string | null };

async function runScenario(query: string, script?: (context: ScenarioContext) => Promise<void>) {
  window.history.replaceState(null, "", `/?rendererCompare=1&stage=rust&rustDiagnostics=1${query ? `&${query}` : ""}`);
  Object.assign(rendererComparisonConfig, readRendererComparisonConfig());
  vi.stubGlobal("__benchDiagnosticClockMs", 1000);
  const measureText = (value: string) => ({ width: value.length * 10, fontBoundingBoxAscent: 16, fontBoundingBoxDescent: 4,
    actualBoundingBoxAscent: 16, actualBoundingBoxDescent: 4 });
  vi.spyOn(HTMLCanvasElement.prototype, "getContext").mockReturnValue({ font: "", measureText } as never);
  // Only the steps below may produce frames: no animation-frame, park or texture wake runs on its own.
  vi.useFakeTimers({ toFake: ["requestAnimationFrame", "cancelAnimationFrame", "setTimeout", "clearTimeout", "setInterval", "clearInterval"] });
  const log: Submission[] = [];
  const steps: unknown[] = [];
  const renderer = createStageMirrorRenderer(stage(), document.createElementNS("http://www.w3.org/2000/svg", "defs"), null,
    undefined, { createExecutor: async () => recordingExecutor(log) as never });
  const state = createMirrorState();
  const observe = (step: string, result: unknown) => {
    const rects = renderer.interactiveRects().map(({ id, transform, localRect, spreadDx, renderedWidth, raiseDy }) =>
      ({ id, transform: [...transform], localRect, spreadDx, renderedWidth, raiseDy }));
    // Asked twice: the second answer for an unchanged picture must equal the first.
    steps.push({ step, result, submissions: log.length, identity: diagnostics().frameIdentity,
      reward: [renderer.rewardFocusSnapshot(), renderer.rewardFocusSnapshot()], rects,
      // handPresent/coverAbove (the scene index): the hand holder is present every step, the curtain only
      // once rewards are on screen, so this exercises both a steady hit and a hit/miss transition.
      hand: renderer.handPresent(), cover: renderer.coverAbove("rowA") });
  };
  // A reconcile whose presentation is still in flight is re-offered once it settles, as the view does.
  const offer = async (step: string) => {
    const first = renderer.reconcile(state);
    if (first !== false) return observe(step, [first]);
    await turn();
    expect(diagnostics().asyncSubmissionRevision).toBeNull();
    observe(step, [first, renderer.reconcile(state)]);
  };
  const tick = async (step: string, at: number) => observe(step, await clockAt(at));
  const finish = () => {
    const final = diagnostics();
    expect(final.readiness).toBe("ready");
    expect(final.failure).toBeUndefined();
    expect(final.effective.rustFastVerify).toBe(new URLSearchParams(query).get("rustFastVerify") === "1");
    return { log, steps, draw: final.draw, effective: final.effective,
      held: final.effective.rustHeldOverride as HeldOverrideDiagnostics,
      memo: final.effective.rustHiddenMemo as HiddenMemoDiagnostics, offsets: final.effective.rustOffsetPatch,
      spread: final.effective.rustWireSpreadPatch as WireSpreadDiagnostics,
      tween: final.effective.rustTweenRootPatch as TweenRootDiagnostics,
      text: final.effective.rustTextPatch as VerifyFamily,
      skip: final.effective.rustSkipUndrawnWire as { skipped: number } & VerifyFamily };
  };
  try {
    if (script) {
      await script({ state, renderer, offer, tick });
      return finish();
    }
    keyframe(state, false);
    renderer.setStaticBackgroundSource!({ scenePath: BG_SCENE, url: "/bg/glade.png" }, () => {});
    expect(renderer.reconcile(state)).toBe(false);
    await turn();
    await offer("startup");
    for (const at of [1050, 1100]) await tick(`pulse@${at}`, at);
    const moverAt = (m: readonly number[]) => sceneNodes(false).map((row) => row.id === "mover" ? { ...row, transform: xf(m) } : row)
      .filter((row) => row.id === "mover");
    delta(state, [], [positionHint("mover", [1, 0, 0, 1, 760, 340], 300)]);
    await offer("tween");
    for (const at of [1150, 1200, 1250, 1300, 1350, 1400]) await tick(`tween@${at}`, at);
    delta(state, moverAt([1, 0, 0, 1, 760, 340]));
    await offer("tween-landed");
    for (const at of [1450, 1500]) await tick(`settled@${at}`, at);
    delta(state, [], [{ targetId: "fader", property: "modulate:a", durationMs: 200, trans: "Linear", ease: "In", endOpacity: 0.4 }]);
    await offer("fade");
    for (const at of [1550, 1600, 1650, 1700, 1800]) await tick(`fade@${at}`, at);
    delta(state, [{ id: "orbit", parentId: "stage", visible: true, transform: xf([1, 0, 0, 1, 1520, 230]) }]);
    await offer("wire");
    await tick("after-wire", 1850);
    delta(state, [], [positionHint("mover", [1, 0, 0, 1, 700, 300], 200)]);
    await offer("tween-back");
    for (const at of [1900, 1950, 2000, 2050, 2100]) await tick(`tween-back@${at}`, at);
    delta(state, moverAt([1, 0, 0, 1, 700, 300]));
    await offer("tween-back-landed");
    for (const at of [2150, 2200]) await tick(`settled-back@${at}`, at);
    keyframe(state, true);
    await offer("keyframe");
    for (const at of [2350, 2400]) await tick(`rewards@${at}`, at);
    delta(state, [{ id: "orbit", parentId: "stage", visible: true, transform: xf([1, 0, 0, 1, 1490, 210]) }]);
    await offer("wire-rewards");
    await tick("after-wire-rewards", 2450);
    return finish();
  } finally {
    renderer.dispose();
    vi.useRealTimers();
    vi.unstubAllGlobals();
    vi.restoreAllMocks();
  }
}

type PlanPrimitive = { id: string; index: number; parentId?: string };
type PatchPrimitive = { id: string; transform?: number[]; alpha?: number;
  source?: { texture: string | null; x: number; y: number; w: number; h: number } };
const mul = (a: readonly number[], b: readonly number[]) => [a[0] * b[0] + a[2] * b[1], a[1] * b[0] + a[3] * b[1],
  a[0] * b[2] + a[2] * b[3], a[1] * b[2] + a[3] * b[3], a[0] * b[4] + a[2] * b[5] + a[4], a[1] * b[4] + a[3] * b[5] + a[5]];

/**
 * The picture after each submission: the last admitted commands and texts with every later patch applied, the way
 * the executor composes them. A patched transform is local to the primitive's group, so a grouped primitive draws
 * at group · own; an alpha patch rescales the premultiplied tint, as a rebuild at that alpha would have written it.
 * Plan structure (groups, static caches, parents) is not part of the picture and is dropped.
 */
function effectiveFrames(log: Submission[]): unknown[] {
  type Command = { kind: string; texture: string | null; view: Record<string, unknown> | null };
  let base: { list: Command[]; texts: Array<Record<string, unknown>>; byIndex: Map<number, PlanPrimitive> } | null = null;
  const patched = new Map<string, PatchPrimitive>();
  const groups = new Map<string, readonly number[]>();
  /** Clip translations since the last admission, by `clipPush` index. */
  const clipShift = new Map<number, [number, number]>();
  return log.map((entry) => {
    if (entry.call === "admit") {
      const plan = entry.plan as { primitives: PlanPrimitive[]; groups: Array<{ id: string; transform: number[] }> };
      base = { list: entry.list as Command[], texts: entry.texts as Array<Record<string, unknown>>,
        byIndex: new Map(plan.primitives.map((primitive) => [primitive.index, primitive])) };
      patched.clear(); groups.clear(); clipShift.clear();
      for (const group of plan.groups) groups.set(group.id, group.transform);
    } else if (entry.call === "patch") {
      const patch = entry.patch as { primitives: PatchPrimitive[]; groups: Array<{ id: string; transform: number[] }> };
      for (const primitive of patch.primitives) patched.set(primitive.id, { ...patched.get(primitive.id), ...primitive });
      for (const group of patch.groups) groups.set(group.id, group.transform);
      for (const clip of (entry.patch as { clips?: Array<{ index: number; dx: number; dy: number }> }).clips ?? []) {
        const shift = clipShift.get(clip.index) ?? [0, 0];
        clipShift.set(clip.index, [shift[0] + clip.dx, shift[1] + clip.dy]);
      }
    }
    if (!base) return null;
    const place = (matrix: readonly number[], parentId: unknown) =>
      typeof parentId === "string" && groups.has(parentId) ? mul(groups.get(parentId)!, matrix) : [...matrix];
    const commands = base.list.map((command, index) => {
      const shift = command.kind === "clipPush" && command.view ? clipShift.get(index) : undefined;
      if (shift) return { kind: command.kind, texture: command.texture,
        view: { ...command.view, x: (command.view!.x as number) + shift[0], y: (command.view!.y as number) + shift[1] } };
      const primitive = base!.byIndex.get(index);
      if (!primitive || !command.view) return { kind: command.kind, texture: command.texture, view: command.view };
      const view = { ...command.view };
      let texture = command.texture;
      const update = patched.get(primitive.id);
      if (update?.transform) view.m = update.transform;
      if (update?.alpha !== undefined) {
        const ratio = (view.a as number) > 0 ? update.alpha / (view.a as number) : 0;
        for (const channel of ["r", "g", "b"]) view[channel] = (view[channel] as number) * ratio;
        view.a = update.alpha;
      }
      if (update?.source) {
        texture = update.source.texture;
        Object.assign(view, { srcX: update.source.x, srcY: update.source.y, srcW: update.source.w, srcH: update.source.h });
      }
      if (Array.isArray(view.m)) view.m = place(view.m as number[], primitive.parentId);
      return { kind: command.kind, texture, view };
    });
    const texts = base.texts.map(({ parentId, ...text }) => {
      const update = patched.get(`text:${text.key as string}`);
      return { ...text, transform: place(update?.transform ?? (text.transform as number[]), parentId),
        ...(update?.alpha !== undefined ? { alpha: update.alpha } : {}) };
    });
    return { commands, texts };
  });
}

/** The first place two values differ, numbers within relative 1e-5 (float32 lists against float64 patches). */
function firstDifference(a: unknown, b: unknown, ignore: ReadonlySet<string> = new Set(), path = "$"): string | null {
  if (typeof a === "number" && typeof b === "number")
    return Object.is(a, b) || Math.abs(a - b) <= 1e-5 * Math.max(1, Math.abs(a), Math.abs(b)) ? null : `${path}: ${a} vs ${b}`;
  if (a === null || b === null || typeof a !== "object" || typeof b !== "object")
    return Object.is(a, b) ? null : `${path}: ${String(a)} vs ${String(b)}`;
  if (Array.isArray(a) !== Array.isArray(b)) return `${path}: array vs object`;
  const left = a as Record<string, unknown>, right = b as Record<string, unknown>;
  for (const key of new Set([...Object.keys(left), ...Object.keys(right)])) {
    if (ignore.has(key)) continue;
    const difference = firstDifference(left[key], right[key], ignore, `${path}.${key}`);
    if (difference) return difference;
  }
  return null;
}

type ScenarioResult = Awaited<ReturnType<typeof runScenario>>;

/**
 * The picture gate: the same steps (a patch never bumps the build epoch, and its hit poses are composed rather than
 * rebuilt), one submission per reference submission, the same admission wherever the candidate admits, and the same
 * picture after every submission. Returns the positions where a reference admit became a candidate patch.
 */
function expectSamePicture(candidate: ScenarioResult, reference: ScenarioResult): number[] {
  expect(firstDifference(candidate.steps, reference.steps, new Set(["buildEpoch"]))).toBeNull();
  expect(candidate.log.length).toBe(reference.log.length);
  const replaced: number[] = [];
  candidate.log.forEach((entry, index) => {
    const expected = reference.log[index];
    if (entry.call === expected.call) return;
    expect([index, expected.call, entry.call === "admit" ? "admit" : "patch"]).toEqual([index, "admit", "patch"]);
    replaced.push(index);
  });
  candidate.log.forEach((entry, index) => {
    if (entry.call === "admit") expect(entry).toEqual(reference.log[index]);
  });
  const pictures = effectiveFrames(candidate.log), expected = effectiveFrames(reference.log);
  pictures.forEach((picture, index) => expect([index, firstDifference(picture, expected[index])]).toEqual([index, null]));
  return replaced;
}

/**
 * Every shadow check of a `rustFastVerify=1` run agreed with its from-scratch recompute. Each family is listed with
 * its first mismatch, so a failure names the check and what differed.
 */
function expectVerifiedClean(result: ScenarioResult): void {
  const family = (diagnostics: VerifyFamily) => [diagnostics.verifyMismatches, diagnostics.verifyFirstMismatch];
  expect({
    lazyComposition: [result.draw.lazyCompositionVerifyMismatches,
      (result.effective.lazyCompositionVerifyFirstMismatch as string | undefined) ?? null],
    sceneIndex: result.draw.sceneIndexVerifyMismatches,
    raiseIndexCache: result.draw.raiseIndexCacheVerifyMismatches,
    hiddenMemo: result.memo.verifyMismatches,
    heldOverride: [result.held.heldOverrideVerifyMismatches, result.held.heldOverrideVerifyFirstMismatch],
    offset: family(result.offsets as VerifyFamily), tweenRoot: family(result.tween), wireSpread: family(result.spread),
    text: family(result.text), undrawnWire: family(result.skip),
  }).toEqual({ lazyComposition: [0, null], sceneIndex: 0, raiseIndexCache: 0, hiddenMemo: 0, heldOverride: [0, null],
    offset: [0, null], tweenRoot: [0, null], wireSpread: [0, null], text: [0, null], undrawnWire: [0, null] });
}

/**
 * A scenario as shipped and under `rustFastVerify=1`. The verified run is clean, and the shipped run leaves the same
 * steps and the same submissions and pictures: verification never changes what is drawn. (A script with a skipped
 * undrawn wire delta differs by design, since verify runs the normal path for it; see its own test.)
 */
async function runShippedAndVerified(script?: (context: ScenarioContext) => Promise<void>) {
  const shipped = await runScenario("", script);
  const verified = await runScenario(VERIFY, script);
  expectVerifiedClean(verified);
  expect(expectSamePicture(shipped, verified)).toEqual([]);
  expect(shipped.skip.skipped).toBe(0);
  return { shipped, verified };
}

/** The submission each named step ended on. */
const callAtStep = (result: ScenarioResult, name: string) =>
  result.log[(result.steps.find((row) => (row as { step: string }).step === name) as { submissions: number }).submissions - 1].call;

/** Full builds a step submitted: from the previous step's submission count to its own. */
const admitsIn = (result: ScenarioResult, step: string) => {
  const index = result.steps.findIndex((entry) => (entry as { step: string }).step === step);
  const from = index === 0 ? 0 : (result.steps[index - 1] as { submissions: number }).submissions;
  const to = (result.steps[index] as { submissions: number }).submissions;
  return result.log.slice(from, to).filter((entry) => entry.call === "admit").length;
};

// What the main scenario submits as shipped: its lanes are reached only while it keeps at least this many full builds
// (keyframes, a wire change, the reward screen) and retained patches (idle pulse, tween, fade, held-override frames).
const ADMITS_FLOOR = 6;
const PATCHES_FLOOR = 25;

describe("the always-on Rust producer submits the verified scene stream", () => {
  beforeEach(() => { document.body.replaceChildren(); });
  afterEach(() => {
    window.history.replaceState(null, "", "/");
    Object.assign(rendererComparisonConfig, readRendererComparisonConfig());
  });

  it.each(PARITY_QUERIES)("with %s", async (query) => {
    const candidate = await runScenario(query);
    const verified = await runScenario(VERIFY);
    const verify = new URLSearchParams(query).get("rustFastVerify") === "1";
    const calls = (log: Submission[], call: Submission["call"]) => log.filter((entry) => entry.call === call).length;

    // The scenario must reach every lane it claims to cover.
    expect(calls(candidate.log, "admit")).toBeGreaterThanOrEqual(ADMITS_FLOOR);
    expect(calls(candidate.log, "patch")).toBeGreaterThanOrEqual(PATCHES_FLOOR);
    expect(candidate.log.some((entry) => entry.call === "patch" &&
      (entry.patch as { primitives: Array<{ alpha?: number }> }).primitives.some(({ alpha }) => alpha !== undefined))).toBe(true);
    expect(candidate.steps.some((step) => (step as { reward: Array<{ screenId: string | null }> }).reward[0].screenId === "rewards")).toBe(true);
    expect(candidate.log.some((entry) => entry.call === "patch" && JSON.stringify(entry.patch).includes("text:orbitLabel"))).toBe(true);
    // Static pixel caches are never admitted: the Rust serializer would only turn them into identity parents.
    expect(candidate.log.some((entry) => entry.call === "admit" &&
      (entry.plan as { groups: Array<{ id: string }> }).groups.some(({ id }) => id.startsWith("static:")))).toBe(false);

    // The verified run is clean, and the candidate submits exactly what it does.
    expectVerifiedClean(verified);
    if (verify) expectVerifiedClean(candidate);
    expect(candidate.steps).toEqual(verified.steps);
    expect(candidate.log).toEqual(verified.log);

    // Each work-saver actually engaged.
    // This scenario holds an override after each of its two position tweens, until the landing delta drops it.
    expect(candidate.held.heldOverridePatches).toBeGreaterThan(0);
    expect(verified.held.heldOverrideVerifyRuns).toBe(verified.held.heldOverridePatches);
    const admits = calls(candidate.log, "admit");
    expect(candidate.draw.lazyCompositionIndexBuilds).toBeGreaterThan(0);
    // Tween-root patches index every composition they follow, so at most one index per admitted build.
    expect(candidate.draw.lazyCompositionIndexBuilds).toBeLessThanOrEqual(admits);
    expect(candidate.draw.rewardFocusSkips).toBeGreaterThan(0);
    // The scenario actually exercised both a hit and a miss for the hand holder and the cover curtain, the answers
    // the scene index restricts to candidates and the verified run checks against a full scan.
    expect(candidate.steps.some((step) => (step as { hand: boolean }).hand === true)).toBe(true);
    expect(candidate.steps.some((step) => (step as { cover: boolean }).cover === true)).toBe(true);
    expect(candidate.steps.some((step) => (step as { cover: boolean }).cover === false)).toBe(true);
  });
});

const heldNode = (id: string, parentId: string, nodeType: string, transform: readonly number[],
  extra: Record<string, unknown> = {}) => ({ id, parentId, name: id, nodeType, visible: true, transform: xf(transform), ...extra });
const WHITE = { html: "#ffffffff" };

/**
 * The parity scene plus three held-override subjects: a tween lineage (deck > card > art, label, hitbox, and a
 * pulsing gem that animates under the override), a volatile group whose upserts rebuild their colour objects (eye),
 * and an idle-pulsing holder with a child (beacon).
 */
function heldSceneNodes(): Array<Record<string, unknown>> {
  return [...sceneNodes(false),
    heldNode("deck", "stage", "Node2D", [1, 0, 0, 1, 300, 650]),
    heldNode("card", "deck", "Control", I, { localRect: box(150, 200) }),
    heldNode("cardArt", "card", "ColorRect", [1, 0, 0, 1, 10, 10], { localRect: box(130, 150), fillColor: fill("#aa66ccff") }),
    heldNode("cardLabel", "card", "Label", [1, 0, 0, 1, 10, 165], { localRect: box(130, 30), ...label("Card") }),
    heldNode("cardHit", "card", "Control", I, { name: "Hitbox", localRect: box(150, 200), mouseFilter: 0 }),
    heldNode("cardGem", "card", "ColorRect", [1, 0, 0, 1, 60, 40], { localRect: box(30, 30), fillColor: fill("#ffee55ff"),
      pinnedLoopAnim: "mapPointPulse" }),
    heldNode("eye", "stage", "Node2D", [1, 0, 0, 1, 1700, 900], { modulate: WHITE, selfModulate: WHITE }),
    heldNode("eyeDot", "eye", "ColorRect", I, { localRect: box(24, 24), fillColor: fill("#ff3333ff"), modulate: WHITE }),
    heldNode("eyeLabel", "eye", "Label", [1, 0, 0, 1, 0, 30], { localRect: box(80, 30), ...label("Eye") }),
    heldNode("eyeHit", "eye", "Control", I, { name: "Hitbox", localRect: box(24, 24), mouseFilter: 0 }),
    heldNode("beacon", "stage", "Control", [1, 0, 0, 1, 900, 820], { localRect: box(40, 40), pinnedLoopAnim: "mapPointPulse" }),
    heldNode("beaconCore", "beacon", "ColorRect", [1, 0, 0, 1, 10, 10], { localRect: box(20, 20), fillColor: fill("#33ccffff") }),
  ];
}

/** One keyframe row with a new transform: every other field equal by value, as the producer re-sends it. */
const heldRowAt = (id: string, m: readonly number[]) => ({ ...heldSceneNodes().find((row) => row.id === id)!, transform: xf(m) });
/** The eye's volatile upsert: no static fields, and fresh colour objects every time. */
const eyeAt = (x: number, y: number) => ({ id: "eye", parentId: "stage", visible: true, transform: xf([1, 0, 0, 1, x, y]),
  modulate: { ...WHITE }, selfModulate: { ...WHITE } });

async function heldScript({ state, renderer, offer, tick }: ScenarioContext): Promise<void> {
  const rows = heldSceneNodes();
  applySceneDelta(state, parseSceneDelta({ type: "scene-delta", full: true, screenType: "combat", upserts: rows,
    orderedIds: rows.map((row) => row.id as string) })!);
  renderer.setStaticBackgroundSource!({ scenePath: BG_SCENE, url: "/bg/glade.png" }, () => {});
  expect(renderer.reconcile(state)).toBe(false);
  await turn();
  await offer("startup");
  await tick("pulse@1050", 1050);
  // The card tween ends at 1250 and nothing upserts the card afterwards: its endpoint stays as a held override.
  delta(state, [], [positionHint("card", [1, 0, 0, 1, 340, 600], 200)]);
  await offer("card-tween");
  for (const at of [1100, 1150, 1200, 1250]) await tick(`card-tween@${at}`, at);
  for (const at of [1300, 1350]) await tick(`held@${at}`, at);
  for (const [index, x] of [1720, 1745, 1760].entries()) {
    delta(state, [eyeAt(x, 900 - index * 10)]);
    await offer(`eye-${index}`);
  }
  await tick("held-eye@1400", 1400);
  // Wire changes under and above the held override fall back to full builds; each build banks the override again.
  delta(state, [heldRowAt("cardArt", [1, 0, 0, 1, 14, 12])]);
  await offer("under");
  await tick("held-after-under@1450", 1450);
  delta(state, [heldRowAt("deck", [1, 0, 0, 1, 310, 640])]);
  await offer("above");
  await tick("held-after-above@1500", 1500);
  // A second override arrives through its own tween and is held beside the first.
  delta(state, [], [positionHint("panel", [1, 0, 0, 1, 130, 150], 100)]);
  await offer("panel-tween");
  for (const at of [1550, 1600]) await tick(`panel-tween@${at}`, at);
  await tick("held-two@1650", 1650);
  delta(state, [eyeAt(1700, 880)]);
  await offer("eye-two");
  // The producer lands the panel where its tween ended. The upsert drops the panel's override, so the bank no
  // longer matches: the panel was drawn at the override, and the streamed delta does not start from there.
  delta(state, [heldRowAt("panel", [1, 0, 0, 1, 130, 150])]);
  await offer("on");
  await tick("held-one@1700", 1700);
  // An override under an idle-pulsing holder: the holder's patch would carry the overridden child along.
  delta(state, [], [positionHint("beaconCore", [1, 0, 0, 1, 930, 850], 100)]);
  await offer("beacon-tween");
  for (const at of [1750, 1800]) await tick(`beacon-tween@${at}`, at);
  await tick("beacon-held@1850", 1850);
  await tick("beacon-held@1900", 1900);
}

describe("held transform overrides (retained held-override patches)", () => {
  beforeEach(() => { document.body.replaceChildren(); });
  afterEach(() => {
    window.history.replaceState(null, "", "/");
    Object.assign(rendererComparisonConfig, readRendererComparisonConfig());
  });

  it("patches held overrides, each one matching its shadow full build", async () => {
    const { shipped, verified } = await runShippedAndVerified(heldScript);
    const callAt = (result: ScenarioResult, name: string) => {
      const index = result.steps.findIndex((step) => (step as { step: string }).step === name);
      const before = index > 0 ? (result.steps[index - 1] as { submissions: number }).submissions : 0;
      const after = (result.steps[index] as { submissions: number }).submissions;
      expect([name, after - before]).toEqual([name, 1]);
      return result.log[after - 1].call === "admit" ? "admit" : "patch";
    };

    const patched = ["held@1300", "held@1350", "eye-0", "eye-1", "eye-2", "held-eye@1400", "held-after-under@1450",
      "held-after-above@1500", "held-two@1650", "eye-two", "held-one@1700"];
    const rebuilt = ["under", "above", "on", "beacon-held@1850", "beacon-held@1900"];
    for (const step of patched) expect([step, callAt(shipped, step)]).toEqual([step, "patch"]);
    for (const step of rebuilt) expect([step, callAt(shipped, step)]).toEqual([step, "admit"]);
    // A held patch re-poses the gem that pulses under the override, against the override the build applied.
    const held1300 = (shipped.steps.find((row) => (row as { step: string }).step === "held@1300") as { submissions: number }).submissions - 1;
    expect(JSON.stringify(shipped.log[held1300])).toContain("cardGem:quad:0");
    // The coloured upserts reached the executor as wire patches that moved the eye's dot, label and hitbox.
    for (const step of ["eye-0", "eye-1", "eye-2", "eye-two"]) {
      const index = (shipped.steps.find((row) => (row as { step: string }).step === step) as { submissions: number }).submissions - 1;
      expect(JSON.stringify(shipped.log[index])).toContain("eyeDot:quad:0");
      expect(JSON.stringify(shipped.log[index])).toContain("text:eyeLabel");
    }

    const held = shipped.held;
    expect(held.heldOverridePatches).toBe(patched.length);
    expect(held.heldOverrideDeclines["wire-under-override"]).toBe(2);
    // The card's four tween frames build: the gem pulses inside the tween root's span.
    expect(shipped.tween.declines["tween-root-anim"]).toBe(4);
    // The beacon's two tween frames and its two held frames: the holder's own pulse would carry the overridden
    // child along.
    expect(held.heldOverrideDeclines["anim-over-override"]).toBe(4);
    expect(held.heldOverrideDeclines["transform-overrides"]).toBeGreaterThanOrEqual(1);
    // Its rebuilds at an unchanged revision reuse the committed node map and the static-background skip roots (the
    // main scenario's tween-root patches leave it no such rebuild).
    expect(shipped.draw.snapshotNodeReuses).toBeGreaterThan(0);
    expect(shipped.draw.staticSkipRootReuses).toBeGreaterThan(0);
    // Every held patch was rebuilt in the shadow and matched it, within float32 rounding of the composed pose.
    expect(verified.held.heldOverrideVerifyRuns).toBe(patched.length);
    expect(verified.held.heldOverrideVerifyMaxError).toBeGreaterThan(0);
    expect(verified.held.heldOverrideVerifyMaxError).toBeLessThan(1e-3);
  });

  // The landing delta drops the last override. The committed build still drew the node at that override, so the
  // streamed delta does not start where the picture is; only a bank that remembers the override can refuse it.
  it.each([VERIFY, ""])("rebuild when a landing drops the last override with %s", async (query) => {
    const result = await runScenario(query, async ({ state, renderer, offer, tick }) => {
      const rows = [...sceneNodes(false), heldNode("slot", "stage", "Node2D", [1, 0, 0, 1, 1000, 500]),
        heldNode("slotDot", "slot", "ColorRect", I, { localRect: box(20, 20), fillColor: fill("#ff0000ff") })];
      applySceneDelta(state, parseSceneDelta({ type: "scene-delta", full: true, screenType: "combat", upserts: rows,
        orderedIds: rows.map((row) => row.id as string) })!);
      renderer.setStaticBackgroundSource!({ scenePath: BG_SCENE, url: "/bg/glade.png" }, () => {});
      expect(renderer.reconcile(state)).toBe(false);
      await turn();
      await offer("startup");
      delta(state, [], [positionHint("slot", [1, 0, 0, 1, 1040, 520], 100)]);
      await offer("tween");
      for (const at of [1050, 1100, 1150]) await tick(`tween@${at}`, at);
      await tick("held@1200", 1200);
      delta(state, [{ id: "slot", parentId: "stage", visible: true, transform: xf([1, 0, 0, 1, 1040, 520]) }]);
      await offer("land");
      await tick("after@1250", 1250);
    });
    const at = (name: string) => (result.steps.find((row) => (row as { step: string }).step === name) as { submissions: number }).submissions - 1;
    const frames = effectiveFrames(result.log) as Array<{ commands: Array<{ texture: string | null; view: { m?: number[] } | null }> }>;
    const dot = (index: number) => frames[index].commands.filter((command) => command.view?.m &&
      command.view.m[4] >= 1000 && command.view.m[4] < 1100 && command.view.m[5] >= 480 && command.view.m[5] < 560).map((command) => command.view!.m);
    expect(result.log[at("held@1200")].call).not.toBe("admit");
    expect(result.log[at("land")].call).toBe("admit");
    expect(dot(at("land"))).toEqual([[1, 0, 0, 1, 1040, 520]]);
    expect(dot(at("after@1250"))).toEqual([[1, 0, 0, 1, 1040, 520]]);
    expect(result.held.heldOverrideDeclines["transform-overrides"]).toBeGreaterThanOrEqual(1);
    if (query === VERIFY) expectVerifiedClean(result);
  });

  // A build skips a node whose own opacity is at or below the paint threshold (0.02), so an opacity patch that
  // carries a node across it would keep records a build drops (fading out) or miss a node a build draws (fading
  // in). Both happen here under a held override, whose shadow full build is what each patch is verified against.
  it("rebuild when a fade crosses the paint threshold", async () => {
    const script = async ({ state, renderer, offer, tick }: ScenarioContext) => {
      const rows = heldSceneNodes();
      applySceneDelta(state, parseSceneDelta({ type: "scene-delta", full: true, screenType: "combat", upserts: rows,
        orderedIds: rows.map((row) => row.id as string) })!);
      renderer.setStaticBackgroundSource!({ scenePath: BG_SCENE, url: "/bg/glade.png" }, () => {});
      expect(renderer.reconcile(state)).toBe(false);
      await turn();
      await offer("startup");
      delta(state, [], [positionHint("card", [1, 0, 0, 1, 340, 600], 200)]);
      await offer("card-tween");
      for (const at of [1100, 1200, 1250]) await tick(`card-tween@${at}`, at);
      await tick("held@1300", 1300);
      delta(state, [], [{ targetId: "fader", property: "modulate:a", durationMs: 200, trans: "Linear", ease: "In", endOpacity: 0 }]);
      await offer("fade-out");
      for (const at of [1350, 1400, 1450, 1495, 1499, 1500, 1550]) await tick(`fade-out@${at}`, at);
      delta(state, [], [{ targetId: "fader", property: "modulate:a", durationMs: 300, trans: "Expo", ease: "In",
        startOpacity: 0, endOpacity: 1 }]);
      await offer("fade-in");
      for (const at of [1650, 1700, 1750, 1800, 1850, 1900, 1950]) await tick(`fade-in@${at}`, at);
    };
    const { shipped, verified } = await runShippedAndVerified(script);
    const steps = (result: ScenarioResult) => new Map(result.steps.map((row) => {
      const { step, submissions } = row as { step: string; submissions: number };
      return [step, result.log[submissions - 1]] as const;
    }));
    const calls = steps(shipped);
    // The fade itself still patches on either side of the threshold; the crossings rebuild.
    expect(["fade-out@1350", "fade-out@1400", "fade-in@1850"].map((step) => calls.get(step)!.call)).toEqual(["patch", "patch", "patch"]);
    expect(JSON.stringify(calls.get("fade-out@1400"))).toContain('"alpha"');
    expect(calls.get("fade-out@1499")!.call).toBe("admit");
    expect(shipped.held.heldOverrideDeclines["opacity-paint-threshold"]).toBeGreaterThanOrEqual(2);
    expect(verified.held.heldOverrideVerifyRuns).toBeGreaterThan(0);
  });
});

// A WIDENED stage (the hidden-subtree memo under spread): the parity scene on an anchored stage root, plus a hidden
// drawer whose subtree takes the anchor, box-child, pass-through and positional spread branches. The script stretches the stage
// before the first frame, changes the drawer while it is hidden, shows and hides it, and turns the stretch off and on.
const WIDE = 1.3125;

function wideSceneNodes(): Array<Record<string, unknown>> {
  const rows = sceneNodes(false).map((row) => row.id === "stage" ? { ...row, anchorLeft: 0, anchorRight: 1 } : row);
  const node = (id: string, parentId: string, nodeType: string, transform: readonly number[], extra: Record<string, unknown> = {}) =>
    ({ id, parentId, name: id, nodeType, visible: true, transform: xf(transform), ...extra });
  rows.push(
    node("drawer", "stage", "Control", I, { visible: false, anchorLeft: 0, anchorRight: 1, localRect: box(1920, 1080) }),
    node("drawerRow", "drawer", "HBoxContainer", [1, 0, 0, 1, 200, 700], { anchorLeft: 0, anchorRight: 1,
      containerLayout: "hbox-center", localRect: box(800, 120) }),
    node("drawerA", "drawerRow", "ColorRect", I, { localRect: box(100, 100), fillColor: fill("#22aa88ff") }),
    node("drawerB", "drawerRow", "ColorRect", [1, 0, 0, 1, 120, 0], { localRect: box(100, 100), fillColor: fill("#2288aaff") }),
    node("drawerLabel", "drawerRow", "Label", [1, 0, 0, 1, 240, 0], { localRect: box(200, 40), ...label("Drawer") }),
    node("drawerGroup", "drawer", "Node2D", [1, 0, 0, 1, 1300, 400]),
    node("drawerDot", "drawerGroup", "Sprite2D", I, { localRect: box(40, 40), fillColor: fill("#ff8800ff") }),
    node("drawerHit", "drawerGroup", "Control", I, { name: "Hitbox", anchorLeft: 0, anchorRight: 0, localRect: box(40, 40), mouseFilter: 0 }),
  );
  return rows;
}

async function wideScript({ state, renderer, offer, tick }: ScenarioContext): Promise<void> {
  const rows = wideSceneNodes();
  const rowOf = (id: string, over: Record<string, unknown>) => ({ ...rows.find((row) => row.id === id)!, ...over });
  applySceneDelta(state, parseSceneDelta({ type: "scene-delta", full: true, screenType: "combat", upserts: rows,
    orderedIds: rows.map((row) => row.id as string) })!);
  renderer.setStretch(WIDE);
  renderer.setStaticBackgroundSource!({ scenePath: BG_SCENE, url: "/bg/glade.png" }, () => {});
  expect(renderer.reconcile(state)).toBe(false);
  await turn();
  await offer("startup");
  for (const at of [1050, 1100]) await tick(`pulse@${at}`, at);
  delta(state, [], [positionHint("mover", [1, 0, 0, 1, 760, 340], 200)]);
  await offer("tween");
  for (const at of [1150, 1200, 1250, 1300]) await tick(`tween@${at}`, at);
  delta(state, [rowOf("mover", { transform: xf([1, 0, 0, 1, 760, 340]) })]);
  await offer("tween-landed");
  delta(state, [rowOf("drawerB", { transform: xf([1, 0, 0, 1, 130, 0]) })]);
  await offer("hidden-change");
  await tick("after-hidden-change@1350", 1350);
  delta(state, [rowOf("drawer", { visible: true })]);
  await offer("drawer-shown");
  await tick("drawer-shown@1400", 1400);
  delta(state, [rowOf("drawer", { visible: false })]);
  await offer("drawer-hidden");
  for (const at of [1450, 1500]) await tick(`drawer-hidden@${at}`, at);
  renderer.setStretch(1);
  await turn();
  await offer("stretch-off");
  for (const at of [1550, 1600]) await tick(`stretch-off@${at}`, at);
  renderer.setStretch(WIDE);
  await turn();
  await offer("stretch-on");
  for (const at of [1650, 1700]) await tick(`stretch-on@${at}`, at);
  delta(state, [{ id: "orbit", parentId: "stage", visible: true, transform: xf([1, 0, 0, 1, 1520, 230]) }]);
  await offer("wire");
  await tick("after-wire@1750", 1750);
}

describe("hidden-subtree memo on a widened stage", () => {
  beforeEach(() => { document.body.replaceChildren(); });
  afterEach(() => {
    window.history.replaceState(null, "", "/");
    Object.assign(rendererComparisonConfig, readRendererComparisonConfig());
  });

  // The script's hidden `drawerB` move is an undrawn wire delta: shipped, it is applied without a submission, while
  // verify runs the normal path for it and proves the skip's shadow against that commit. So the two runs are compared
  // step by step, and submission for submission once the skipped step's own submissions are taken out.
  it("replays the hidden drawer under spread and skips its undrawn move, as the verified run draws", async () => {
    const shipped = await runScenario("", wideScript);
    const verified = await runScenario(VERIFY, wideScript);
    expectVerifiedClean(verified);
    // The scene really is widened: the drawer's box child and the stage's anchored children carry shifts.
    expect(shipped.steps.some((step) => (step as { rects: Array<{ spreadDx: number }> }).rects.some(({ spreadDx }) => spreadDx !== 0)))
      .toBe(true);

    // No widened build sat the memo out, and the drawer was replayed under spread (verified, under verify).
    expect(shipped.memo.bypassedBuilds).toBe(0);
    expect(shipped.memo.hits).toBeGreaterThan(0);
    expect(shipped.memo.replayedNodes).toBeGreaterThan(0);
    expect(verified.memo.bypassedBuilds).toBe(0);
    expect(verified.memo.verified).toBeGreaterThan(0);
    // The spread-aware wire patch watches the registry through one wrapper for the renderer's life: the memo keys on
    // the registry's identity, so a wrapper per build would miss (`env`) on every widened build.
    expect(shipped.memo.missReasons.env).toBeGreaterThan(0);
    expect(shipped.memo.missReasons.env).toBeLessThan(shipped.log.filter((entry) => entry.call === "admit").length);

    // Every step leaves the same picture, hit rects, reward focus, hand/cover answers, revision and clock, and the
    // shipped submissions are the verified ones minus exactly those of the skipped step.
    type Step = { step: string; result: unknown; submissions: number };
    const verifiedSteps = verified.steps as Step[], shippedSteps = shipped.steps as Step[];
    const skippedSteps = shippedSteps.flatMap((step, index) => Array.isArray(step.result) && step.result.includes("applied") ? [index] : []);
    expect(skippedSteps.map((index) => shippedSteps[index].step)).toEqual(["hidden-change"]);
    expect(shipped.skip.skipped).toBe(1);
    expect(firstDifference(shippedSteps, verifiedSteps, new Set(["buildEpoch", "presentEpoch", "submissions", "result"]))).toBeNull();
    const pictureAt = (log: Submission[], steps: Step[], index: number) => effectiveFrames(log)[steps[index].submissions - 1];
    shippedSteps.forEach((_, index) =>
      expect([shippedSteps[index].step, firstDifference(pictureAt(shipped.log, shippedSteps, index), pictureAt(verified.log, verifiedSteps, index))])
        .toEqual([shippedSteps[index].step, null]));
    const removed = new Set<number>();
    for (const index of skippedSteps)
      for (let entry = verifiedSteps[index - 1].submissions; entry < verifiedSteps[index].submissions; entry++) removed.add(entry);
    expect(removed.size).toBeGreaterThan(0);
    expect(shipped.log).toEqual(verified.log.filter((_, entry) => !removed.has(entry)));

    expect(verified.skip.skipped).toBe(0);
    expect(verified.skip.verifyRuns).toBe(1);
  });
});

// COSMETIC OFFSETS AS A RETAINED TRANSLATE PATCH. A held card lifts and drops, an ancestor of it
// takes a client-side offset on top, a clipping group takes one (refused: a clip rect is built from the drawn pose),
// and the producer streams a pure translation of the held card itself (captured, recomputed by the wire patch).
function offsetSceneNodes(): Array<Record<string, unknown>> {
  return [...sceneNodes(false),
    heldNode("tray", "stage", "Control", I, { localRect: box(1920, 1080) }),
    heldNode("card", "tray", "NCard", [1, 0, 0, 1, 600, 800], { localRect: box(160, 220) }),
    heldNode("cardFace", "card", "ColorRect", I, { localRect: box(160, 220), fillColor: fill("#aa66ccff") }),
    heldNode("cardLabel", "card", "Label", [1, 0, 0, 1, 10, 180], { localRect: box(140, 30), ...label("Strike") }),
    heldNode("cardHit", "card", "Control", I, { name: "Hitbox", localRect: box(160, 220), mouseFilter: 0 }),
    // A local-animation root under the offset owner `tray`: its whole span moves with the tray's offset.
    heldNode("trayPulse", "tray", "ColorRect", [1, 0, 0, 1, 900, 500], { localRect: box(40, 40), fillColor: fill("#ffcc00ff"),
      pinnedLoopAnim: "mapPointPulse" }),
    heldNode("trayPulseDot", "trayPulse", "ColorRect", [1, 0, 0, 1, 10, 10], { localRect: box(10, 10), fillColor: fill("#ff0000ff") }),
    heldNode("clipper", "stage", "Control", [1, 0, 0, 1, 1300, 700], { localRect: box(200, 200), clipContents: true }),
    heldNode("clipped", "clipper", "ColorRect", [1, 0, 0, 1, 20, 20], { localRect: box(100, 100), fillColor: fill("#22aa88ff") }),
  ];
}

async function offsetScript({ state, renderer, offer, tick }: ScenarioContext): Promise<void> {
  const rows = offsetSceneNodes();
  applySceneDelta(state, parseSceneDelta({ type: "scene-delta", full: true, screenType: "combat", upserts: rows,
    orderedIds: rows.map((row) => row.id as string) })!);
  renderer.setStaticBackgroundSource!({ scenePath: BG_SCENE, url: "/bg/glade.png" }, () => {});
  expect(renderer.reconcile(state)).toBe(false);
  await turn();
  await offer("startup");
  renderer.setHeldCard("card", 0, 900); // a pick-up: the next build captures the card
  await tick("pickup@1050", 1050);
  renderer.setHeldCard("card", 0, 300); // into the play zone: still lifted
  await tick("aim@1100", 1100);
  renderer.setHeldCard("card", 0, 1040); // back to the hand: the lift drops
  await tick("drop@1150", 1150);
  renderer.setHeldCard("card", 0, 300); // and lifts again
  await tick("lift@1200", 1200);
  renderer.applyLocalOffset!("tray", 25); // a new owner the committed build did not capture: one build
  await tick("tray@1250", 1250);
  renderer.applyLocalOffset!("tray", 40); // then nested under the held card's own lift
  await tick("tray-again@1300", 1300);
  renderer.applyLocalOffset!("clipper", 30);
  await tick("clipper@1350", 1350);
  renderer.applyLocalOffset!("clipper", 45);
  await tick("clipper-again@1400", 1400);
  const cardAt = (x: number, y: number) => ({ ...offsetSceneNodes().find((row) => row.id === "card")!, transform: xf([1, 0, 0, 1, x, y]) });
  delta(state, [cardAt(640, 780)]); // the game moves the held card: a translation of a captured node
  await offer("card-moves");
  await tick("after-move@1450", 1450);
  // The game moves the clipping group (a captured offset owner): its clip rect has to move with its children.
  const clipperAt = (x: number, y: number) => ({ ...offsetSceneNodes().find((row) => row.id === "clipper")!,
    transform: xf([1, 0, 0, 1, x, y]) });
  delta(state, [clipperAt(1290, 720)]);
  await offer("clipper-moves");
  await tick("after-clipper@1475", 1475);
  renderer.setHeldCard(null, 0, 0); // let go: a release builds
  await tick("release@1500", 1500);
}

// A STREAMED TRANSLATION OF SEVERAL CAPTURED NODES AT ONCE: the hand container moves, and with it every hand holder
// (each one a captured global) plus their faces, labels and hitboxes. Every holder's captured entry must move.
function handSceneNodes(): Array<Record<string, unknown>> {
  return [...sceneNodes(false),
    heldNode("holder2", "hand", "NHandCardHolder", [1, 0, 0, 1, 920, 900], { localRect: box(200, 300) }),
    heldNode("holder2Face", "holder2", "ColorRect", I, { localRect: box(200, 300), fillColor: fill("#6688aaff") }),
    heldNode("holder2Label", "holder2", "Label", [1, 0, 0, 1, 10, 260], { localRect: box(180, 30), ...label("Defend") }),
    heldNode("holder2Hit", "holder2", "Control", I, { name: "Hitbox", localRect: box(200, 300), mouseFilter: 0 }),
    heldNode("holder3", "hand", "NHandCardHolder", [1, 0, 0, 1, 1140, 900], { localRect: box(200, 300) }),
    heldNode("holder3Face", "holder3", "ColorRect", I, { localRect: box(200, 300), fillColor: fill("#aa8866ff") }),
  ];
}

async function handScript({ state, renderer, offer, tick }: ScenarioContext): Promise<void> {
  const rows = handSceneNodes();
  applySceneDelta(state, parseSceneDelta({ type: "scene-delta", full: true, screenType: "combat", upserts: rows,
    orderedIds: rows.map((row) => row.id as string) })!);
  renderer.setStaticBackgroundSource!({ scenePath: BG_SCENE, url: "/bg/glade.png" }, () => {});
  expect(renderer.reconcile(state)).toBe(false);
  await turn();
  await offer("startup");
  await tick("settled@1050", 1050);
  const handAt = (x: number, y: number) => ({ ...rows.find((row) => row.id === "hand")!, transform: xf([1, 0, 0, 1, x, y]) });
  delta(state, [handAt(30, -20)]); // a pure translation of the hand: three captured holders move with it
  await offer("hand-moves");
  await tick("after-hand@1100", 1100);
  delta(state, [handAt(10, -40)]);
  await offer("hand-moves-again");
  await tick("after-hand-again@1150", 1150);
}

// A STREAMED TRANSLATION OF A CLIPPER NOTHING CAPTURES: its clip moves with it on a 16:9 stage. On a widened stage
// the clipper claims the spread field at its own X, which the translation changes: refused, rebuilt.
function clipMoveScript(stretch: number) {
  return async ({ state, renderer, offer, tick }: ScenarioContext): Promise<void> => {
    // An anchored stage hands the widening down, so the clipper (a boxed, unanchored Control) claims the field.
    const rows = offsetSceneNodes().map((row) => row.id === "stage" ? { ...row, anchorLeft: 0, anchorRight: 1 } : row);
    applySceneDelta(state, parseSceneDelta({ type: "scene-delta", full: true, screenType: "combat", upserts: rows,
      orderedIds: rows.map((row) => row.id as string) })!);
    if (stretch !== 1) renderer.setStretch(stretch);
    renderer.setStaticBackgroundSource!({ scenePath: BG_SCENE, url: "/bg/glade.png" }, () => {});
    expect(renderer.reconcile(state)).toBe(false);
    await turn();
    await offer("startup");
    await tick("settled@1050", 1050);
    const clipperAt = (x: number, y: number) => ({ ...rows.find((row) => row.id === "clipper")!, transform: xf([1, 0, 0, 1, x, y]) });
    delta(state, [clipperAt(1290, 720)]);
    await offer("clipper-moves");
    await tick("after-clipper@1100", 1100);
  };
}

// A CLIPPER INSIDE A LOCAL-ANIMATION ROOT'S SPAN, under the offset owner `tray`: the root's frame shift would move the
// clipped content but not the clip, so the shift refuses (`offset-anim-clip`) and the step builds.
async function animClipScript({ state, renderer, offer, tick }: ScenarioContext): Promise<void> {
  const rows = [...offsetSceneNodes(),
    heldNode("pulseClip", "trayPulse", "Control", [1, 0, 0, 1, 2, 2], { localRect: box(30, 30), clipContents: true }),
    heldNode("pulseClipped", "pulseClip", "ColorRect", [1, 0, 0, 1, 5, 5], { localRect: box(40, 40), fillColor: fill("#00ff88ff") })];
  applySceneDelta(state, parseSceneDelta({ type: "scene-delta", full: true, screenType: "combat", upserts: rows,
    orderedIds: rows.map((row) => row.id as string) })!);
  renderer.setStaticBackgroundSource!({ scenePath: BG_SCENE, url: "/bg/glade.png" }, () => {});
  expect(renderer.reconcile(state)).toBe(false);
  await turn();
  await offer("startup");
  renderer.applyLocalOffset!("tray", 25); // a new owner: one build, which captures it
  await tick("tray@1050", 1050);
  renderer.applyLocalOffset!("tray", 40);
  await tick("tray-again@1100", 1100);
}

// AN EAGER-SCROLL ANCHOR (`applyLocalTarget`): a scroll container the player has dragged ahead of the host, which the
// host's ease then moves in wire steps underneath. Every plan re-derives the offset against the base it draws, so a
// wire step and the offset change that cancels it are one span's: the wire patch draws them folded, as one pose.
function anchorSceneNodes(): Array<Record<string, unknown>> {
  return [...sceneNodes(false),
    heldNode("scroller", "stage", "Control", [1, 0, 0, 1, 0, -600], { localRect: box(1920, 2400) }),
    heldNode("scrollerRow", "scroller", "ColorRect", [1, 0, 0, 1, 200, 900], { localRect: box(400, 80), fillColor: fill("#7755aaff") }),
    heldNode("scrollerLabel", "scroller", "Label", [1, 0, 0, 1, 220, 1000], { localRect: box(200, 30), ...label("Floor") }),
    heldNode("scrollerHit", "scrollerRow", "Control", I, { name: "Hitbox", localRect: box(400, 80), mouseFilter: 0 }),
  ];
}

async function anchorScript({ state, renderer, offer, tick }: ScenarioContext): Promise<void> {
  const rows = anchorSceneNodes();
  applySceneDelta(state, parseSceneDelta({ type: "scene-delta", full: true, screenType: "combat", upserts: rows,
    orderedIds: rows.map((row) => row.id as string) })!);
  renderer.setStaticBackgroundSource!({ scenePath: BG_SCENE, url: "/bg/glade.png" }, () => {});
  expect(renderer.reconcile(state)).toBe(false);
  await turn();
  // The drag already leads the host by 200 when the first frame is built, which captures the container.
  renderer.applyLocalTarget!("scroller", -400);
  await offer("startup");
  const scrollerAt = (y: number) => ({ ...rows.find((row) => row.id === "scroller")!, transform: xf([1, 0, 0, 1, 0, y]) });
  renderer.applyLocalTarget!("scroller", -350); // the finger moves on: an offset-only change
  await tick("anchor-moves@1100", 1100);
  for (const [step, y] of [[0, -520], [1, -440], [2, -380]] as const) {
    delta(state, [scrollerAt(y)]); // the host eases toward it; the drawn container must not move
    await offer(`ease${step}`);
    renderer.applyLocalTarget!("scroller", -350); // the view's post-reconcile compose: unchanged
    await tick(`after-ease${step}@${1150 + 50 * step}`, 1150 + 50 * step);
  }
  delta(state, [scrollerAt(-350)]); // the host arrives
  await offer("arrived");
  renderer.applyLocalTarget!("scroller", null); // the engine lets it go
  await tick("released@1350", 1350);
}

describe("cosmetic offsets as a retained translate patch", () => {
  beforeEach(() => { document.body.replaceChildren(); });
  afterEach(() => {
    window.history.replaceState(null, "", "/");
    Object.assign(rendererComparisonConfig, readRendererComparisonConfig());
  });

  type OffsetDiagnostics = { offsetPatches: number; offsetPatchedNodes: number; wireCapturedPatches: number;
    offsetDeclines: Record<string, number>; verifyRuns?: number; verifyMismatches?: number; verifyFirstMismatch?: string | null };

  // With an executor that moves clips (the Rust one), a translated clipper patches too; without one it rebuilds.
  it.each([true, false])("patches what it can, each patch matching its shadow build (clips %s)", async (clips) => {
    executorTranslatesClips = clips;
    try {
      const { shipped, verified } = await runShippedAndVerified(offsetScript);
      // Full builds per step: a step's submissions run from the previous step's count to its own (a held-card
      // request is served at once, then the clock frame submits its own present or patch).
      const clipSteps = ["clipper-again@1400", "clipper-moves"];
      const patched = ["drop@1150", "lift@1200", "tray-again@1300", "card-moves", ...(clips ? clipSteps : [])];
      for (const step of patched) expect([step, admitsIn(shipped, step)]).toEqual([step, 0]);
      // A pick-up, an uncaptured new owner and a release still build, and so does a moved clip nothing can move.
      for (const step of ["pickup@1050", "tray@1250", "clipper@1350", "release@1500", ...(clips ? [] : clipSteps)])
        expect([step, admitsIn(shipped, step)]).toEqual([step, 1]);
      const offsets = shipped.offsets as OffsetDiagnostics;
      if (clips) expect(offsets.offsetDeclines["offset-clip"]).toBeUndefined();
      else expect(offsets.offsetDeclines["offset-clip"]).toBeGreaterThanOrEqual(1);
      expect(offsets.offsetDeclines["offset-uncaptured"]).toBeGreaterThanOrEqual(1);
      // The tray carries a local-animation root along: its frame moves, nothing refuses `offset-anim`.
      expect(offsets.offsetDeclines["offset-anim"]).toBeUndefined();
      expect(offsets.wireCapturedPatches).toBe(clips ? 2 : 1);
      // The clip moves reach the executor as clip translations of the clipper's push.
      const clipMoves = shipped.log.flatMap((entry) => entry.call === "patch"
        ? ((entry.patch as { clips?: Array<{ id: string }> }).clips ?? []).map((clip) => clip.id) : []);
      expect(clipMoves).toEqual(clips ? ["clipper", "clipper"] : []);
      expect((verified.offsets as OffsetDiagnostics).verifyRuns).toBeGreaterThanOrEqual(patched.length);
    } finally {
      executorTranslatesClips = true;
    }
  });

  // The shadow build is the reference for a clipper's wire move.
  // The widened clipper claims the field, so its shift changes with the move: refused by the spread-aware wire patch
  // (`wire-spread-clip`: its clip and children would part).
  it.each([[1, "patch", ""], [WIDE, "admit", "wire-spread-clip"]] as const)(
    "moves an uncaptured clipper's clip only where the spread allows (stretch %s, %s)", async (stretch, call, decline) => {
    const candidate = await runScenario(VERIFY, clipMoveScript(stretch));
    const step = candidate.steps.findIndex((entry) => (entry as { step: string }).step === "clipper-moves");
    const from = (candidate.steps[step - 1] as { submissions: number }).submissions;
    const to = (candidate.steps[step] as { submissions: number }).submissions;
    expect(candidate.log.slice(from, to).map((entry) => entry.call)).toEqual([call]);
    const offsets = candidate.offsets as OffsetDiagnostics;
    if (call === "admit") expect(offsets.offsetDeclines[decline]).toBe(1);
    else expect((candidate.log[to - 1].patch as { clips?: Array<{ id: string; dx: number }> }).clips)
      .toEqual([expect.objectContaining({ id: "clipper", dx: -10, dy: 20 })]);
    // The drawn clip after the step is where a full build puts it.
    const clipX = (picture: unknown) => ((picture as { commands: Array<{ kind: string; view: { x: number } }> }).commands
      .find((command) => command.kind === "clipPush")!.view.x);
    const final = effectiveFrames(candidate.log).at(-1);
    const rebuilt = effectiveFrames(candidate.log.filter((entry) => entry.call === "admit")).at(-1);
    if (call === "patch") expect(clipX(final)).toBeCloseTo(1290, 4);
    else expect(clipX(final)).toBe(clipX(rebuilt));
    expect(offsets.verifyMismatches).toBe(0);
    expect(offsets.verifyRuns).toBe(call === "patch" ? 1 : 0);
    expectVerifiedClean(candidate);
  });

  it("refuses a local-animation root's shift over a clipper in its span", async () => {
    const { shipped } = await runShippedAndVerified(animClipScript);
    const offsets = shipped.offsets as OffsetDiagnostics & { offsetDeclineTypes: Record<string, number> };
    expect(offsets.offsetDeclines["offset-anim-clip"]).toBe(1);
    // The refused shift builds: the step after the captured owner's first build is a full build too.
    expect(admitsIn(shipped, "tray-again@1100")).toBe(1);
  });

  it("draws an eager-scroll anchor's wire steps folded into one pose", async () => {
    const { shipped, verified } = await runShippedAndVerified(anchorScript);
    // The offset-only move patches, and so does each wire step, with the offset change that cancels it folded in —
    // the last one included, where the host arrives and the offset drops to nothing.
    for (const step of ["anchor-moves@1100", "ease0", "ease1", "ease2", "arrived"])
      expect([step, admitsIn(shipped, step)]).toEqual([step, 0]);
    const offsets = shipped.offsets as OffsetDiagnostics & { wireOffsetFolds: number };
    expect(offsets.wireOffsetFolds).toBe(4);
    expect(offsets.offsetDeclines["wire-offset-overlap"]).toBeUndefined();
    expect((verified.offsets as OffsetDiagnostics).verifyRuns).toBeGreaterThanOrEqual(4);
  });

  it("moves every captured node of a streamed translation", async () => {
    const { shipped, verified } = await runShippedAndVerified(handScript);
    // Both hand moves are wire patches, not full builds (`wire-captured-global`).
    for (const step of ["hand-moves", "hand-moves-again"]) expect([step, admitsIn(shipped, step)]).toEqual([step, 0]);
    expect((shipped.offsets as OffsetDiagnostics).wireCapturedPatches).toBe(2);
    // The shadow build compares every captured global, so a holder left at its old pose is a mismatch there.
    expect((verified.offsets as OffsetDiagnostics).verifyRuns).toBe(2);
  });
});

// WIRE DELTAS ON A WIDENED STAGE: a targeting arrow (a box-less group of sprite segments, each a positional field
// claimer) and a creature's selection reticle (a boxed Control riding the creature's claim, its borders under it). A
// seeded stream rotates, scales and moves them, across the field's clamp at 0 and 1920 too. A plain wire patch cannot
// move such a span (its shifts change with the move); the spread-aware patch re-poses each node by its own drawn
// delta, and must draw the picture and publish the hits its shadow build does.
function wireSpreadNodes(): Array<Record<string, unknown>> {
  const rows = sceneNodes(false).map((row) => row.id === "stage" ? { ...row, anchorLeft: 0, anchorRight: 1 } : row);
  rows.push(
    heldNode("targets", "stage", "Node2D", I),
    heldNode("arrow", "targets", "Node2D", I),
    ...[0, 1, 2, 3].map((i) => heldNode(`seg${i}`, "arrow", "Sprite2D", [1, 0, 0, 1, 600 + 180 * i, 640 - 60 * i],
      { localRect: { position: { x: -20, y: -10 }, size: { x: 40, y: 20 } }, fillColor: fill("#ffffffff") })),
    heldNode("creature", "stage", "NCreature", [1, 0, 0, 1, 1450, 620]),
    heldNode("reticle", "creature", "NSelectionReticle", [1, 0, 0, 1, -100, -100], { anchorLeft: 0, anchorRight: 0, mouseFilter: 0,
      localRect: box(200, 200), fillColor: fill("#22000000") }),
    ...[0, 1, 2, 3].map((i) => heldNode(`border${i}`, "reticle", "TextureRect", [1, 0, 0, 1, (i % 2) * 160, Math.floor(i / 2) * 160],
      { anchorLeft: 0, anchorRight: 0, localRect: box(40, 40), fillColor: fill("#ff4444ff") })),
    // A teammate's targeting indicator over the creature's starting point: it takes the shift of the hit under it,
    // so a span whose hit covers that point (before or after its move) must rebuild.
    heldNode("remoteTarget", "stage", "NRemoteTargetingIndicator", [1, 0, 0, 1, 1450, 620], { localRect: box(24, 24),
      fillColor: fill("#44ccffff") }),
  );
  return rows;
}

/** mulberry32: a tiny seeded generator, so a failing stream can be replayed by its seed. */
function seeded(seed: number): () => number {
  let a = seed >>> 0;
  return () => {
    a = (a + 0x6d2b79f5) >>> 0;
    let t = a;
    t = Math.imul(t ^ (t >>> 15), t | 1);
    t ^= t + Math.imul(t ^ (t >>> 7), t | 61);
    return ((t ^ (t >>> 14)) >>> 0) / 4294967296;
  };
}

function wireSpreadScript(seed: number, stretch: number, steps = 24) {
  return async ({ state, renderer, offer, tick }: ScenarioContext): Promise<void> => {
    const rows = wireSpreadNodes();
    const rowOf = (id: string, transform: readonly number[]) => ({ ...rows.find((row) => row.id === id)!, transform: xf(transform) });
    applySceneDelta(state, parseSceneDelta({ type: "scene-delta", full: true, screenType: "combat", upserts: rows,
      orderedIds: rows.map((row) => row.id as string) })!);
    if (stretch !== 1) renderer.setStretch(stretch);
    renderer.setStaticBackgroundSource!({ scenePath: BG_SCENE, url: "/bg/glade.png" }, () => {});
    expect(renderer.reconcile(state)).toBe(false);
    await turn();
    await offer("startup");
    await tick("settled@1050", 1050);
    const random = seeded(seed);
    const between = (lo: number, hi: number) => lo + (hi - lo) * random();
    const turnScale = (deg: number, k: number, x: number, y: number) => {
      const r = (deg * Math.PI) / 180;
      return [Math.cos(r) * k, Math.sin(r) * k, -Math.sin(r) * k, Math.cos(r) * k, x, y];
    };
    for (let step = 0; step < steps; step++) {
      const pick = Math.floor(random() * 6);
      let upsert: Record<string, unknown>;
      if (pick < 4) {
        // A segment anywhere on (and off) the field, turned and stretched; or the whole arrow group.
        const id = pick === 3 ? "arrow" : `seg${Math.floor(random() * 4)}`;
        upsert = id === "arrow"
          ? rowOf(id, turnScale(between(-25, 25), between(0.8, 1.25), between(-300, 400), between(-150, 150)))
          : rowOf(id, turnScale(between(-70, 70), between(0.6, 1.8), between(-60, 1990), between(200, 900)));
      } else if (pick === 4) {
        // The reticle's pulse: a uniform scale about its centre.
        const k = between(0.9, 1.12);
        upsert = rowOf("reticle", [k, 0, 0, k, -100 + 100 - k * 100, -100 + 100 - k * 100]);
      } else {
        upsert = rowOf("creature", [1, 0, 0, 1, between(900, 1700), between(560, 680)]);
      }
      delta(state, [upsert]);
      await offer(`wire${step}`);
      await tick(`after-wire${step}`, 1100 + 25 * step);
    }
  };
}

describe("wire deltas on a widened stage", () => {
  beforeEach(() => { document.body.replaceChildren(); });
  afterEach(() => {
    window.history.replaceState(null, "", "/");
    Object.assign(rendererComparisonConfig, readRendererComparisonConfig());
  });

  it.each([[1, WIDE], [7, WIDE], [23, WIDE], [5, 1]] as const)("re-poses moving claimers as their shadow builds draw them (seed %s, stretch %s)", async (seed, stretch) => {
    const { shipped, verified } = await runShippedAndVerified(wireSpreadScript(seed, stretch));
    const spread = shipped.spread;
    expect(verified.spread.verifyKinds).toEqual({});
    const wireSteps = shipped.steps.filter((row) => /^wire\d+$/.test((row as { step: string }).step))
      .map((row) => (row as { step: string }).step);
    const patchedSteps = wireSteps.filter((step) => admitsIn(shipped, step) === 0);
    if (stretch === 1) {
      // Nothing is widened: every span patches with the plain wire patch, and nothing is the spread-aware patch's.
      expect(patchedSteps).toEqual(wireSteps);
      expect(spread.patches).toBe(0);
      return;
    }
    // Widened: most steps are spread-aware patches (a step whose span covers the teammate's indicator still builds).
    expect(spread.patches).toBeGreaterThanOrEqual(12);
    expect(patchedSteps.length).toBeGreaterThanOrEqual(spread.patches);
    expect(spread.shifted).toBeGreaterThan(0);
    expect(verified.spread.verifyRuns).toBe(spread.patches);
    if (seed === 7) expect(spread.declines["wire-spread-follower-hit"]).toBeGreaterThan(0);
  });
});

// TWEEN ROOTS AS A RETAINED PATCH: the hand holder's wire-hinted pick-up and release (Expo
// Out, the real `endTransform` shape: a 0.8 scale and a lift) re-pose its span every frame instead of rebuilding. The
// holder carries a face, a label, a hitbox and a positional sprite (a field claimer that re-bases at the drawn pose
// on a widened stage). The holder is a hand holder, so a landing row is open through each tween.
type TweenExtra = Array<Record<string, unknown>>;
function tweenSceneNodes(extra: TweenExtra = []): Array<Record<string, unknown>> {
  return [...sceneNodes(false).map((row) => row.id === "stage" ? { ...row, anchorLeft: 0, anchorRight: 1 } : row),
    heldNode("holderFace", "holder", "ColorRect", I, { localRect: box(200, 300), fillColor: fill("#aa66ccff") }),
    heldNode("holderLabel", "holder", "Label", [1, 0, 0, 1, 10, 260], { localRect: box(180, 30), ...label("Neutralize") }),
    heldNode("holderGem", "holder", "Sprite2D", [1, 0, 0, 1, 100, 40], { localRect: { position: { x: -12, y: -12 }, size: { x: 24, y: 24 } },
      fillColor: fill("#ffee55ff") }),
    ...extra];
}

const expoHint = (targetId: string, end: readonly number[], durationMs: number) =>
  ({ targetId, property: "position", durationMs, trans: "Expo", ease: "Out", endTransform: [...end] });

/** A cosmetic offset per pick-up tick: `(owner, tick index) => dy`, as the held-card lift ramps beside the tween. */
type TweenLift = (index: number) => Array<[string, number]>;
function tweenScript(stretch: number, extra: TweenExtra = [], extraHints: unknown[] = [], report?: { rows?: unknown },
  lift?: TweenLift) {
  return async ({ state, renderer, offer, tick }: ScenarioContext): Promise<void> => {
    const rows = tweenSceneNodes(extra);
    const holderAt = (m: readonly number[]) => ({ ...rows.find((row) => row.id === "holder")!, transform: xf(m) });
    applySceneDelta(state, parseSceneDelta({ type: "scene-delta", full: true, screenType: "combat", upserts: rows,
      orderedIds: rows.map((row) => row.id as string) })!);
    if (stretch !== 1) renderer.setStretch(stretch);
    renderer.setStaticBackgroundSource!({ scenePath: BG_SCENE, url: "/bg/glade.png" }, () => {});
    expect(renderer.reconcile(state)).toBe(false);
    await turn();
    await offer("startup");
    await tick("settled@1050", 1050);
    const up = [0.8, 0, 0, 0.8, 760, 850], down = [1, 0, 0, 1, 700, 900];
    delta(state, [], [expoHint("holder", up, 593), ...extraHints]);
    await offer("pickup");
    for (let at = 1100, index = 0; at <= 1700; at += 40, index++) {
      for (const [owner, dy] of lift?.(index) ?? []) renderer.applyLocalOffset!(owner, dy);
      await tick(`pickup@${at}`, at);
    }
    delta(state, [holderAt(up)]);
    await offer("pickup-landed");
    await tick("lifted@1750", 1750);
    delta(state, [], [expoHint("holder", down, 457)]);
    await offer("release");
    for (let at = 1800; at <= 2300; at += 40) await tick(`release@${at}`, at);
    delta(state, [holderAt(down)]);
    await offer("release-landed");
    await tick("dropped@2350", 2350);
    if (report) report.rows = (window as unknown as { __mirrorLandingLog?: () => { rows: unknown } }).__mirrorLandingLog?.().rows;
  };
}

/** A seeded stream of holder tweens (scale, a little turn, across and off the field) with wire deltas beside them. */
function randomTweenScript(seed: number, stretch: number) {
  return async ({ state, renderer, offer, tick }: ScenarioContext): Promise<void> => {
    const rows = tweenSceneNodes();
    const rowAt = (id: string, m: readonly number[]) => ({ ...rows.find((row) => row.id === id)!, transform: xf(m) });
    applySceneDelta(state, parseSceneDelta({ type: "scene-delta", full: true, screenType: "combat", upserts: rows,
      orderedIds: rows.map((row) => row.id as string) })!);
    if (stretch !== 1) renderer.setStretch(stretch);
    renderer.setStaticBackgroundSource!({ scenePath: BG_SCENE, url: "/bg/glade.png" }, () => {});
    expect(renderer.reconcile(state)).toBe(false);
    await turn();
    await offer("startup");
    const random = seeded(seed);
    const between = (lo: number, hi: number) => lo + (hi - lo) * random();
    let at = 1050;
    for (let tween = 0; tween < 4; tween++) {
      const k = between(0.7, 1.2), r = (between(-10, 10) * Math.PI) / 180;
      const end = [Math.cos(r) * k, Math.sin(r) * k, -Math.sin(r) * k, Math.cos(r) * k, between(-80, 1950), between(700, 950)];
      const duration = Math.round(between(300, 650));
      delta(state, [], [expoHint("holder", end, duration)]);
      await offer(`tween${tween}`);
      for (const stop = at + duration + 80; at < stop;) {
        at += Math.round(between(16, 60));
        if (random() < 0.2) {
          delta(state, [rowAt("orbit", [1, 0, 0, 1, between(1400, 1600), between(150, 250)])]);
          await offer(`wire${tween}@${at}`);
        }
        await tick(`tween${tween}@${at}`, at);
      }
      if (random() < 0.7) {
        delta(state, [rowAt("holder", end)]);
        await offer(`landed${tween}`);
      }
      at += 50;
      await tick(`rest${tween}@${at}`, at);
    }
  };
}

describe("tween roots as a retained patch", () => {
  beforeEach(() => { document.body.replaceChildren(); });
  afterEach(() => {
    window.history.replaceState(null, "", "/");
    Object.assign(rendererComparisonConfig, readRendererComparisonConfig());
  });

  /** The landing rows each run closed, collected by running the scenario as shipped and verified. */
  async function runTween(stretch: number, extra: TweenExtra = [], hints: unknown[] = [], lift?: TweenLift) {
    const shippedRows: { rows?: unknown } = {}, verifiedRows: { rows?: unknown } = {};
    const shipped = await runScenario("", tweenScript(stretch, extra, hints, shippedRows, lift));
    const verified = await runScenario(VERIFY, tweenScript(stretch, extra, hints, verifiedRows, lift));
    expectVerifiedClean(verified);
    expect(expectSamePicture(shipped, verified)).toEqual([]);
    expect(firstDifference(shippedRows.rows, verifiedRows.rows)).toBeNull();
    return { shipped, verified, rows: shippedRows.rows as unknown[] | undefined };
  }
  /** Tween frames (`<prefix>@<ms>` clock steps) that patched rather than built. */
  const patchedFrames = (result: ScenarioResult, prefix: string) => result.steps
    .map((row) => (row as { step: string }).step).filter((step) => step.startsWith(`${prefix}@`) && admitsIn(result, step) === 0);

  it.each([[WIDE], [1]] as const)("patches a hand holder's pick-up and release, each patch matching its shadow build (stretch %s)", async (stretch) => {
    const { shipped, verified, rows } = await runTween(stretch);
    // The open landing rows rode the patches and closed, one per tween.
    expect(rows!.length).toBe(2);
    const tween = shipped.tween;
    // Nearly every tween frame of both tweens is a patch.
    expect(tween.patches).toBeGreaterThanOrEqual(24);
    expect(patchedFrames(shipped, "pickup").length + patchedFrames(shipped, "release").length).toBeGreaterThanOrEqual(24);
    expect(verified.tween.verifyKinds).toEqual({});
    expect(verified.tween.verifyRuns).toBe(tween.patches);
  });

  // The held-card lift ramps on the holder (and once on the hand above it) through the pick-up, with the landing row
  // open: the tween patch folds the offset translation into its own deltas, and the offset-only frames patch too.
  it.each([[WIDE], [1]] as const)("folds the lift ramp into the pick-up patch (stretch %s)", async (stretch) => {
    const lift: TweenLift = (index) => index < 16 ? [["holder", -4 * (index + 1)], ...(index === 4 ? [["hand", 3] as [string, number]] : [])] : [];
    const { shipped, verified, rows } = await runTween(stretch, [], [], lift);
    // The landing rows subtract the lift the frame was drawn with (a patched lift ramp, like a rebuilt one).
    expect(rows!.length).toBe(2);
    expect(patchedFrames(shipped, "pickup").length + patchedFrames(shipped, "release").length).toBeGreaterThanOrEqual(20);
    expect(shipped.tween.declines["tween-root-offset-overlap"]).toBeUndefined();
    expect((shipped.offsets as { offsetDeclines: Record<string, number> }).offsetDeclines["offset-landing"]).toBeUndefined();
    expect(verified.tween.verifyRuns).toBeGreaterThan(0);
  });

  it("refuses an offset owner inside the tween span moving on its own", async () => {
    const lift: TweenLift = (index) => index < 4 ? [["holderFace", -5 * (index + 1)]] : [];
    const { shipped } = await runTween(WIDE, [], [], lift);
    expect(shipped.tween.declines["tween-root-offset-overlap"]).toBeGreaterThan(0);
  });

  it.each([[3, WIDE], [17, WIDE], [29, 1]] as const)("matches the shadow builds on a seeded tween stream (seed %s, stretch %s)", async (seed, stretch) => {
    const { shipped, verified } = await runShippedAndVerified(randomTweenScript(seed, stretch));
    expect(shipped.tween.patches).toBeGreaterThan(10);
    expect(verified.tween.verifyRuns).toBe(shipped.tween.patches);
  });

  // Each refusal draws the verified picture and names itself. (The local-animation case runs at 16:9: on a
  // widened stage the composition already refuses an animated root re-based under an override.)
  it.each([
    ["tween-root-clip", [heldNode("holderClip", "holder", "Control", [1, 0, 0, 1, 20, 20], { localRect: box(60, 60), clipContents: true }),
      heldNode("holderClipped", "holderClip", "ColorRect", [1, 0, 0, 1, 5, 5], { localRect: box(80, 80), fillColor: fill("#22aa88ff") })], []],
    ["tween-root-anim", [heldNode("holderPulse", "holder", "ColorRect", [1, 0, 0, 1, 150, 150], { localRect: box(20, 20),
      fillColor: fill("#ffcc00ff"), pinnedLoopAnim: "mapPointPulse" })], []],
    ["tween-root-nested", [], [expoHint("holderFace", [1, 0, 0, 1, 0, -30], 300)]],
  ] as const)("refuses %s", async (reason, extra, hints) => {
    const stretch = reason === "tween-root-anim" ? 1 : WIDE;
    const { shipped, verified } = await runTween(stretch, [...extra], [...hints]);
    expect(shipped.tween.declines[reason]).toBeGreaterThan(0);
    expect(verified.tween.declines[reason]).toBe(shipped.tween.declines[reason]);
  });
});

// A REFUSED FULL PRESENTATION refills the live spread maps with a walk that never committed. The next frame must
// rebuild (no retained patch rides an uncommitted build), and every later spread patch must leave the live map,
// the committed bank and a shadow rebuild in agreement (`rustFastVerify` compares all three).
describe("spread shifts across a refused full presentation", () => {
  beforeEach(() => { document.body.replaceChildren(); });
  afterEach(() => {
    executorRefusesAdmits = 0;
    window.history.replaceState(null, "", "/");
    Object.assign(rendererComparisonConfig, readRendererComparisonConfig());
  });

  it("rebuilds after the refusal and keeps the live map on the committed walk", async () => {
    const result = await runScenario("rustFastVerify=1", async (context) => {
      const { state, offer, tick } = context;
      await wireSpreadScript(5, WIDE, 6)(context);
      const rows = wireSpreadNodes();
      const panelA = rows.find((row) => row.id === "panelA")!;
      executorRefusesAdmits = 1;
      delta(state, [{ ...panelA, fillColor: fill("#aa0000ff") }]);
      await offer("refused-then-rebuilt");
      for (let step = 0; step < 6; step++) {
        const k = 1 + 0.05 * step;
        delta(state, [{ ...rows.find((row) => row.id === "seg1")!, transform: xf([k, 0, 0, k, 200 + 300 * step, 500]) }]);
        await offer(`after-refusal-${step}`);
        await tick(`after-refusal-${step}@${2000 + 25 * step}`, 2000 + 25 * step);
      }
    });
    const refused = result.log.findIndex((entry) => (entry as { refused?: boolean }).refused);
    expect(refused).toBeGreaterThan(0);
    // The refused admission is followed by a full one before any patch.
    expect(result.log.slice(refused + 1).find((entry) => entry.call !== "present")?.call).toBe("admit");
    expect(result.spread.patches).toBeGreaterThan(4);
    expectVerifiedClean(result);
  });
});

// A SETTLED tween on a widened stage. The end-turn button slides in on a game tween whose endpoint is the pose the
// wire already streams, so no landing delta follows; its glow then pulses (an idle loop) under it. The override the
// settle left behind marked the glow's span as drawn-moved, so on a widened stage the glow's local-animation frame was
// spread-rebased and the retained composition refused every patch: one full build per animation frame, until a
// reload. Live, it was the idle combat after spending the last energy.
describe("a tween that settles on its streamed pose (widened stage)", () => {
  beforeEach(() => { document.body.replaceChildren(); });
  afterEach(() => {
    window.history.replaceState(null, "", "/");
    Object.assign(rendererComparisonConfig, readRendererComparisonConfig());
  });

  const REST = [1, 0, 0, 1, 1604, 846];
  const IDLE = [1700, 1750, 1800, 1850, 1900, 1950, 2000];
  function settleRows(): Array<Record<string, unknown>> {
    return [...wideSceneNodes(),
      heldNode("endTurn", "stage", "Control", REST, { localRect: box(250, 120) }),
      heldNode("endTurnFace", "endTurn", "ColorRect", I, { localRect: box(250, 120), fillColor: fill("#335577ff") }),
      heldNode("endTurnGlow", "endTurn", "ColorRect", [1, 0, 0, 1, 25, 10], { localRect: box(200, 100),
        fillColor: fill("#ffdd88ff"), pinnedLoopAnim: "mapPointPulse" })];
  }
  const settleScript = (slideIn: boolean) => async ({ state, renderer, offer, tick }: ScenarioContext) => {
    const rows = settleRows();
    applySceneDelta(state, parseSceneDelta({ type: "scene-delta", full: true, screenType: "combat", upserts: rows,
      orderedIds: rows.map((row) => row.id as string) })!);
    renderer.setStretch(WIDE);
    renderer.setStaticBackgroundSource!({ scenePath: BG_SCENE, url: "/bg/glade.png" }, () => {});
    expect(renderer.reconcile(state)).toBe(false);
    await turn();
    await offer("startup");
    if (slideIn) {
      // Up from below the stage, onto the pose the wire already holds.
      delta(state, [], [{ ...positionHint("endTurn", REST, 300), startTransform: [1, 0, 0, 1, 1604, 1100] }]);
      await offer("slide-in");
      for (const at of [1100, 1200, 1300, 1400]) await tick(`slide-in@${at}`, at);
    } else for (const at of [1100, 1200, 1300, 1400]) await tick(`rest@${at}`, at);
    for (const at of IDLE) await tick(`idle@${at}`, at);
    // A full build of the last idle frame, at the same clock: the reference the patched picture must equal.
    renderer.setStretch(WIDE);
    await offer("rebuild");
    await tick("rebuild", IDLE.at(-1)!);
  };
  const callsAt = (result: ScenarioResult, prefix: string) => result.steps
    .filter((row) => (row as { step: string }).step.startsWith(prefix))
    .map((row) => result.log[(row as { submissions: number }).submissions - 1].call);

  it.each(["", "rustFastVerify=1"])("patches the idle loop under it, and draws what a reload draws, with %s", async (query) => {
    const settled = await runScenario(query, settleScript(true));
    const reloaded = await runScenario(query, settleScript(false));
    // The reload never saw the tween: its idle frames are retained patches. So must the settled page's be.
    expect(callsAt(reloaded, "idle@")).toEqual(IDLE.map(() => "patch"));
    expect(callsAt(settled, "idle@")).toEqual(IDLE.map(() => "patch"));
    expect(settled.draw.settledOverrideReleases).toBe(1);
    expect(settled.draw.transformOverrideCount).toBe(0);
    // The same picture at the same clock, whatever led there.
    expect(firstDifference(effectiveFrames(settled.log).at(-1), effectiveFrames(reloaded.log).at(-1))).toBeNull();
    // …and the patched picture is the one a full build of that frame admits.
    for (const result of [settled, reloaded]) {
      const pictures = effectiveFrames(result.log);
      const at = (name: string) => ([...result.steps].reverse().find((row) => (row as { step: string }).step === name) as
        { submissions: number }).submissions - 1;
      expect(result.log[at("rebuild")].call).toBe("admit");
      expect(firstDifference(pictures[at(`idle@${IDLE.at(-1)}`)], pictures[at("rebuild")])).toBeNull();
    }
  });

  it("keeps an override the wire has not caught up with", async () => {
    // The same slide, onto a pose the wire does not hold yet: the override is the only place the button is drawn.
    const result = await runScenario("", async ({ state, renderer, offer, tick }) => {
      const rows = settleRows();
      applySceneDelta(state, parseSceneDelta({ type: "scene-delta", full: true, screenType: "combat", upserts: rows,
        orderedIds: rows.map((row) => row.id as string) })!);
      renderer.setStretch(WIDE);
      renderer.setStaticBackgroundSource!({ scenePath: BG_SCENE, url: "/bg/glade.png" }, () => {});
      expect(renderer.reconcile(state)).toBe(false);
      await turn();
      await offer("startup");
      delta(state, [], [positionHint("endTurn", [1, 0, 0, 1, 1604, 800], 300)]);
      await offer("slide");
      for (const at of [1100, 1200, 1300, 1400, 1500]) await tick(`slide@${at}`, at);
    });
    expect(result.draw.settledOverrideReleases).toBe(0);
    expect(result.draw.transformOverrideCount).toBe(1);
  });
});
