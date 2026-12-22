import { describe, expect, it, vi } from "vitest";

import { renderStreamCoreConfig } from "@/mirror/renderStreamCore";

const status = vi.hoisted(() => ({
  expectedTree: "0ccb21bb561c",
  problem: null
}));
vi.mock("virtual:couch-render-stream-core", () => ({ default: status }));

describe("renderStreamCoreConfig", () => {
  it("names the three core files side by side and nothing else to load", () => {
    const config = renderStreamCoreConfig();
    const base = new URL("./", config.core!.wasmUrl).href;
    expect(config).toEqual({
      core: {
        glueUrl: `${base}rs_gsw_wasm_client.js`,
        wasmUrl: `${base}rs_gsw_wasm_bg.wasm`,
        buildUrl: `${base}core-build`,
        expectedTree: "0ccb21bb561c"
      },
      problem: null
    });
  });
});
