import { mount, type VueWrapper } from "@vue/test-utils";
import { afterEach, describe, expect, it, vi } from "vitest";

import type { Recording, RenderStreamClient, RenderStreamClientOptions } from "@scenewire/render-stream-client";
import RenderStreamStage from "@/mirror/RenderStreamStage.vue";
import { pinMainThreadReceiver } from "@/test-utils/streamReceiver";

const MiB = 1024 * 1024;
const pageUrl = window.location.href;
let wrapper: VueWrapper | undefined;

function mountStage(search: string) {
  window.history.replaceState(null, "", search || window.location.pathname);
  pinMainThreadReceiver();
  vi.spyOn(document, "visibilityState", "get").mockReturnValue("visible");
  const recording = vi.fn<() => Recording | null>().mockReturnValue(null);
  const client: RenderStreamClient = {
    connect: vi.fn(),
    setEndpoint: vi.fn(),
    stats: () => ({ applied: 0, appliesPerSec: 0, creditRttMsP50: null, heapBytes: 0, carrier: null }),
    cssToPresentation: () => null,
    presentationToCss: (rect) => rect,
    toGame: () => null,
    clientToGame: () => null,
    dispose: vi.fn(),
    recording,
    hints: () => []
  };
  const createClient = vi.fn((_options: RenderStreamClientOptions) => client);
  wrapper = mount(RenderStreamStage, { props: {
    endpoint: { url: "ws://localhost/render-stream", resourceBase: "http://localhost",
      token: null, protocol: 21, presentation: [1920, 1080] },
    core: { glueUrl: "/core.js", wasmUrl: "/core.wasm", expectedTree: "test" },
    createClient
  } });
  return { options: createClient.mock.calls[0][0], recording };
}

afterEach(() => {
  wrapper?.unmount();
  wrapper = undefined;
  window.history.replaceState(null, "", pageUrl);
  vi.restoreAllMocks();
});

describe("render stream recording", () => {
  it.each(["", "?rsRecord=0&rsRecordMiB=2", "?debug=rsRecord=1"])(
    "leaves the recorder and hooks absent with query %j", (query) => {
      const { options } = mountStage(query);
      expect(options).not.toHaveProperty("recorder");
      expect(window.__couchRsRecording).toBeUndefined();
      expect(window.__couchRsRecordingBase64).toBeUndefined();
    }
  );

  it.each([
    ["?rsRecord=1", 64],
    ["?rsRecord=1&rsRecordMiB=12", 12],
    ["?rsRecord=1&rsRecordMiB=0", 64],
    ["?rsRecord=1&rsRecordMiB=NaN", 64],
    ["?rsRecord=1&rsRecordMiB=9007199254740991", 64]
  ])("caps messages and resources with query %j", (query, cap) => {
    const { options } = mountStage(query);
    expect(options.recorder).toEqual({ maxBytes: cap * MiB, maxResourceBytes: cap * MiB });
  });

  it("exports the current recording on demand and removes the hooks on unmount", () => {
    const { recording } = mountStage("?rsRecord=1");
    expect(recording).not.toHaveBeenCalled();
    expect(window.__couchRsRecording?.()).toBeNull();
    const capture: Recording = { bytes: null, records: 0, fullSeq: 0, overflow: false, resources: new Map() };
    recording.mockReturnValue(capture);
    expect(window.__couchRsRecording?.()).toBe(capture);
    expect(window.__couchRsRecordingBase64?.()).toBeNull();

    const bytes = new Uint8Array(64 * 1024 + 1).map((_, index) => index % 256);
    recording.mockReturnValue({ ...capture, bytes, records: 2, fullSeq: 17 });
    expect(window.__couchRsRecordingBase64?.()).toBe(Buffer.from(bytes).toString("base64"));

    wrapper?.unmount();
    wrapper = undefined;
    expect(window.__couchRsRecording).toBeUndefined();
    expect(window.__couchRsRecordingBase64).toBeUndefined();
  });
});
