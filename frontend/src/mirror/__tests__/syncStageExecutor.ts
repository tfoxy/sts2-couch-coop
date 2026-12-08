// THE CANVAS STAGE IN JSDOM — the production stage with its GPU executor swapped for one that presents at once.
//
// The public "canvas" stage is `createRustMirrorRenderer`: `createStageMirrorRenderer` (producer, scheduler,
// resource gates, interaction runtime) over the Rust/WASM draw executor. jsdom cannot load the WASM engine, so a spec
// that wants the canvas stage's behaviour keeps everything above the executor real and swaps only the executor.
//
// Not a `.spec.ts`, so vitest's default include glob does not collect it as a test file.

import { createQuadView, type DrawList } from "@godot-scene-web/canvas";
import type {
  ClipTranslatingScenePatch,
  MirrorDrawExecutor,
  MirrorDrawExecutorFactory
} from "@/mirror/renderer/stage/createStageMirrorRenderer";

/** What a spec may watch the stage submit. */
export interface StageSubmissionObserver {
  /** `plan` is the retained composition's primitive/group plan the stage admitted with the list. */
  admit?(list: DrawList<string>, plan?: unknown): void;
  patch?(patch: ClipTranslatingScenePatch): void;
  /** Every `executor.resize(...)` call, with the stage's arguments as given. */
  resize?(width: number, height: number, resolution?: number, designWidth?: number, designHeight?: number): void;
}

/**
 * A draw executor that presents every submission at once.
 *
 * The factory result is a SYNCHRONOUS thenable: the stage installs its executor inside `createExecutor(...).then`, so
 * the stage is ready the moment it is built and a spec's fake clock alone decides which frame anything happens on.
 */
export function createSyncStageExecutor(observer?: StageSubmissionObserver): MirrorDrawExecutorFactory {
  return (() => syncExecutor(observer ?? ambientObserver)) as unknown as MirrorDrawExecutorFactory;
}

let ambientObserver: StageSubmissionObserver = {};

/**
 * Watch the submissions of every stage `syncStageExecutor` builds from now on — the seam for a spec that reaches the
 * stage through `createMirrorRendererFor` with the Rust executor module mocked. Reset it in `afterEach`.
 */
export function setStageSubmissionObserver(observer: StageSubmissionObserver | null): void {
  ambientObserver = observer ?? {};
}

export const syncStageExecutor = createSyncStageExecutor();

function syncExecutor(observer: StageSubmissionObserver): PromiseLike<MirrorDrawExecutor> {
  const stats = { frames: 0, completedFrames: 0, objects: 0, created: 0, updated: 0, destroyed: 0, textures: 0,
    frameTextures: 0, gpuTextures: 0, gpuTextureSlots: 0, textureLoads: 0, textureFailures: 0, resourcePending: 0,
    textRasterizations: 0, textInvalidations: 0, refusedEffects: 0, refusedGlyphs: 0, blockedPendingFrames: 0,
    blockedRefusedFrames: 0, sceneAdmissions: 0, scenePatches: 0, sceneChangedObjects: 0, scenePreflightFailures: 0,
    scenePresentationFailures: 0, contextReady: true, presentationValid: false };
  const present = () => {
    stats.frames++;
    stats.completedFrames++;
    stats.presentationValid = true;
    return { presented: true };
  };
  const executor = {
    stats,
    resize: (width: number, height: number, resolution?: number, designWidth?: number, designHeight?: number) =>
      observer.resize?.(width, height, resolution, designWidth, designHeight),
    prefetch() {}, bindPixelTexture() {}, textureSize: () => null, textureFailureDetails: () => [],
    dispose() {}, render: () => present().presented, presentScene: present,
    admitScene: (list: DrawList<string>, _texts: unknown, plan: unknown) => { observer.admit?.(list, plan); return present(); },
    patchScene: (patch: ClipTranslatingScenePatch) => { observer.patch?.(patch); return present(); }
  } as unknown as MirrorDrawExecutor;
  return {
    then(onCreated: (created: MirrorDrawExecutor) => void) {
      onCreated(executor);
      return { catch: () => undefined };
    }
  } as unknown as PromiseLike<MirrorDrawExecutor>;
}

type PlanPrimitive = { id: string; index: number; parentId?: string };
type PlanGroup = { id: string; transform: readonly number[] };
const mul = (a: readonly number[], b: readonly number[]) => [a[0] * b[0] + a[2] * b[1], a[1] * b[0] + a[3] * b[1],
  a[0] * b[2] + a[2] * b[3], a[1] * b[2] + a[3] * b[3], a[0] * b[4] + a[2] * b[5] + a[4], a[1] * b[4] + a[3] * b[5] + a[5]];

/**
 * The drawn matrix of the one quad filled with this colour — a node's own placement when a fixture gives each node a
 * distinct fill. It reads the last admitted list with every retained patch since applied (primitive transforms and
 * group transforms), so it reports what the stage presents now, whether that frame was a build or a patch. The quad
 * is identified by its admitted fill; an alpha patch does not change which quad it is.
 */
export function createDrawnQuadReader(): { observer: StageSubmissionObserver; quadMatrix(r: number, g: number, b: number): number[] } {
  let last: DrawList<string> | null = null;
  const primitives = new Map<number, PlanPrimitive>();
  const groups = new Map<string, readonly number[]>();
  const transforms = new Map<string, readonly number[]>();
  const view = createQuadView();
  return {
    observer: {
      admit(list, plan) {
        last = list;
        primitives.clear(); groups.clear(); transforms.clear();
        const admitted = plan as { primitives?: PlanPrimitive[]; groups?: PlanGroup[] } | undefined;
        for (const primitive of admitted?.primitives ?? []) primitives.set(primitive.index, primitive);
        for (const group of admitted?.groups ?? []) groups.set(group.id, group.transform);
      },
      patch(patch) {
        for (const primitive of patch.primitives ?? []) if (primitive.transform) transforms.set(primitive.id, primitive.transform);
        for (const group of patch.groups ?? []) if (group.transform) groups.set(group.id, group.transform);
      }
    },
    quadMatrix(r, g, b) {
      if (!last) throw new Error("the stage admitted no scene");
      for (let index = 0; index < last.count; index++) {
        if (last.kindNameAt(index) !== "quad") continue;
        last.readQuad(index, view);
        if (view.r !== r || view.g !== g || view.b !== b) continue;
        const primitive = primitives.get(index);
        const local = (primitive && transforms.get(primitive.id)) ?? Array.from(view.m);
        const group = primitive?.parentId !== undefined ? groups.get(primitive.parentId) : undefined;
        return group ? mul(group, local) : [...local];
      }
      throw new Error(`no quad filled rgb(${r}, ${g}, ${b}) in the last admitted list`);
    }
  };
}

/** The 2D context the stage measures native text with; widths are 10 px per character. */
export const measure2dStub = {
  font: "",
  measureText: (text: string) => ({ width: text.length * 10, fontBoundingBoxAscent: 16, fontBoundingBoxDescent: 4,
    actualBoundingBoxAscent: 16, actualBoundingBoxDescent: 4 })
};
