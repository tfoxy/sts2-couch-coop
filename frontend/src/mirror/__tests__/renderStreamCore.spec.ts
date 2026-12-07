import { describe, expect, it, vi } from "vitest";

import { renderStreamCoreConfig } from "@/mirror/renderStreamCore";

const status = vi.hoisted(() => ({
  expectedTree: "0ccb21bb561c",
  problem: null,
  textureTranscoderAvailable: false
}));
vi.mock("virtual:couch-render-stream-core", () => ({ default: status }));

describe("renderStreamCoreConfig", () => {
  it.each([false, true])("sets a transcoder URL beside the core only when served (%s)", (available) => {
    status.textureTranscoderAvailable = available;
    const config = renderStreamCoreConfig();
    expect(config.problem).toBeNull();
    expect(config.core).not.toBeNull();
    if (available) {
      expect(config.textureTranscoder).toEqual({ wasmUrl: new URL("basis_transcoder.wasm", config.core!.wasmUrl).href });
    } else {
      expect(config).not.toHaveProperty("textureTranscoder");
    }
  });
});
