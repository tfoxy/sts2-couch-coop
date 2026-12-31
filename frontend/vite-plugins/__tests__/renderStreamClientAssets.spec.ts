// @vitest-environment node
import { mkdtempSync, rmSync, writeFileSync } from "node:fs";
import { tmpdir } from "node:os";
import { join } from "node:path";

import { afterEach, describe, expect, it } from "vitest";

import {
  RENDER_STREAM_CORE_FILES,
  renderStreamClientAssets,
  renderStreamCoreStatus
} from "../renderStreamClientAssets";

// The new renderer's core is usable only when all three files exist and `build.json`'s tree is the aliased GSW
// sources' tree: a stale core paired with newer TS is a silent protocol mismatch, so it must never mount.

const dirs: string[] = [];
// Scenewire's build writes these beside the core; the page never loads them.
const transcoderFiles = ["basis_transcoder.wasm", "basis-worker.js"];
function buildDir(tree: string | null, files: readonly string[] = RENDER_STREAM_CORE_FILES): string {
  const dir = mkdtempSync(join(tmpdir(), "couch-rs-core-"));
  dirs.push(dir);
  for (const name of files) {
    writeFileSync(join(dir, name), name === "build.json" ? JSON.stringify({ rs_core_tree: tree }) : "x");
  }
  return dir;
}

afterEach(() => {
  for (const dir of dirs.splice(0)) rmSync(dir, { recursive: true, force: true });
});

describe("renderStreamCoreStatus", () => {
  it("accepts a build of the expected tree, dirty suffix included", () => {
    expect(renderStreamCoreStatus(buildDir("0ccb21bb561c"), "0ccb21bb561c")).toEqual({ expectedTree: "0ccb21bb561c", problem: null });
    expect(renderStreamCoreStatus(buildDir("0ccb21bb561c-dirty"), "0ccb21bb561c-dirty").problem).toBeNull();
  });

  it("refuses a missing file, another tree, or an unknown expected tree", () => {
    expect(renderStreamCoreStatus(buildDir("a", ["build.json"]), "a").problem).toBe("missing");
    expect(renderStreamCoreStatus(join(tmpdir(), "couch-rs-core-none"), "a").problem).toBe("missing");
    expect(renderStreamCoreStatus(buildDir("0ccb21bb561c"), "111111111111").problem).toBe("stale");
    expect(renderStreamCoreStatus(buildDir("0ccb21bb561c"), null).problem).toBe("unverified");
  });

  it("states the verdict through the virtual module", async () => {
    const plugin = renderStreamClientAssets({ dir: buildDir("abc"), scenewireRoot: "/scenewire", coreTree: () => "abc" });
    const resolveId = plugin.resolveId as (id: string) => string | undefined;
    const load = plugin.load as (id: string) => string | undefined;
    const id = resolveId("virtual:couch-render-stream-core");
    expect(id).toBeDefined();
    expect(load(id!)).toBe('export default {"expectedTree":"abc","problem":null};\n');
    expect(resolveId("@/mirror/renderStreamCore")).toBeUndefined();
  });

  it("emits only the core from a build that also holds the Basis transcoder", () => {
    const plugin = renderStreamClientAssets({
      dir: buildDir("abc", [...RENDER_STREAM_CORE_FILES, ...transcoderFiles]), scenewireRoot: "/scenewire", coreTree: () => "abc"
    });
    const emitted: string[] = [];
    const generateBundle = plugin.generateBundle as (this: unknown) => void;
    generateBundle.call({ emitFile: (file: { fileName: string }) => { emitted.push(file.fileName); }, warn: () => {} });
    expect(emitted).toHaveLength(RENDER_STREAM_CORE_FILES.length);
    expect(emitted.filter((name) => name.includes("basis"))).toEqual([]);
  });

  it("emits the build record without a .json extension, so the game never reads it as a mod manifest", () => {
    const plugin = renderStreamClientAssets({ dir: buildDir("abc"), scenewireRoot: "/scenewire", coreTree: () => "abc" });
    const emitted: string[] = [];
    const generateBundle = plugin.generateBundle as (this: unknown) => void;
    generateBundle.call({ emitFile: (file: { fileName: string }) => { emitted.push(file.fileName); }, warn: () => {} });
    expect(emitted.sort()).toEqual(["app/render-stream/core-build", "app/render-stream/rs_gsw_wasm_bg.wasm",
      "app/render-stream/rs_gsw_wasm_client.js"]);
    expect(emitted.some((name) => name.endsWith(".json"))).toBe(false);
  });

  it("serves the core without caching in dev, and never the Basis transcoder", () => {
    const dir = buildDir("abc", [...RENDER_STREAM_CORE_FILES, ...transcoderFiles]);
    const plugin = renderStreamClientAssets({ dir, scenewireRoot: "/scenewire", coreTree: () => "abc" });
    let middleware: ((req: { url: string }, res: Record<string, unknown>, next: () => void) => void) | null = null;
    (plugin.configureServer as (dev: unknown) => void)({ middlewares: { use: (fn: typeof middleware) => { middleware = fn; } } });
    const headers: Record<string, string> = {};
    let body: unknown = null;
    const res = { statusCode: 200, setHeader: (k: string, v: string) => { headers[k] = v; }, end: (b: unknown) => { body = b; } };
    let passed = false;
    middleware!({ url: "/legacy/app/render-stream/core-build" }, res, () => { passed = true; });
    expect(passed).toBe(false);
    expect(headers["Content-Type"]).toBe("application/json");
    expect(JSON.parse(String(body))).toEqual({ rs_core_tree: "abc" });
    for (const [name, mime] of [["rs_gsw_wasm_bg.wasm", "application/wasm"], ["rs_gsw_wasm_client.js", "text/javascript"]]) {
      delete headers["Cache-Control"];
      middleware!({ url: `/legacy/app/render-stream/${name}` }, res, () => { passed = true; });
      expect(passed).toBe(false);
      expect(headers["Content-Type"]).toBe(mime);
      expect(headers["Cache-Control"]).toBe("no-store");
      expect(String(body)).toBe("x");
    }
    for (const name of transcoderFiles) {
      passed = false;
      middleware!({ url: `/legacy/app/render-stream/${name}` }, res, () => { passed = true; });
      expect(passed).toBe(true);
    }
    passed = false;
    rmSync(join(dir, "rs_gsw_wasm_client.js"));
    middleware!({ url: "/legacy/app/render-stream/rs_gsw_wasm_client.js" }, res, () => { passed = true; });
    expect(passed).toBe(false);
    expect(res.statusCode).toBe(404);
    middleware!({ url: "/legacy/app/render-stream/build.json" }, res, () => { passed = true; });
    expect(passed).toBe(true);
  });
});
