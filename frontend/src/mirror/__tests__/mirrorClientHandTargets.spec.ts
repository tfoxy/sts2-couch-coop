import { flushPromises, mount } from "@vue/test-utils";
import { expect, it, vi } from "vitest";

import * as scenewire from "@scenewire/render-stream-client";
import MirrorApp from "@/mirror/MirrorApp.vue";
import { connectMirrorClient } from "@/mirror/mirrorClient";
import { mirrorSettings } from "@/mirror/mirrorSettings";
import { renderStreamContext } from "@/mirror/renderStreamAvailability";
import { createClientCardsExtension } from "@/stream-ext/clientCards";
import type { HandTargets } from "@/stream-ext/handTargets";
import { pinMainThreadReceiver } from "@/test-utils/streamReceiver";

vi.mock("@/mirror/renderStreamCore", () => ({
  renderStreamCoreConfig: () => ({ core: { glueUrl: "/g.js", wasmUrl: "/w.wasm", expectedTree: "test" }, problem: null })
}));
vi.mock("@scenewire/render-stream-client", { spy: true });
vi.mock("@/stream-ext/clientCards", { spy: true });

class MockWebSocket extends EventTarget {
  static OPEN = 1;
  static latest: MockWebSocket;
  readyState = MockWebSocket.OPEN;

  constructor() {
    super();
    MockWebSocket.latest = this;
    queueMicrotask(() => this.dispatchEvent(new Event("open")));
  }

  send() {}
  close() { this.dispatchEvent(new Event("close")); }
  emit(value: unknown) {
    this.dispatchEvent(new MessageEvent("message", { data: JSON.stringify(value) }));
  }
}

it("clears a replaced client's store and ignores its straggler snapshots", () => {
  const connect = () => connectMirrorClient({ WebSocketCtor: MockWebSocket as unknown as typeof WebSocket });
  const previous = connect();
  const previousSocket = MockWebSocket.latest;
  const current = connect();
  const currentSocket = MockWebSocket.latest;
  const session = {
    type: "session", hostName: "test", players: [], scrollAction: true,
    hostAccess: { allowed: true, reason: "allowed", generation: 0 },
    screen: { kind: "run", type: "Run", title: "Run", mirrorMode: "mp-run" },
    session: { name: null, status: "unassigned", joined: false, playerId: null, connectionCount: 0 }
  };
  const id = "42";
  const snapshot = (single: boolean) => ({ type: "hand-targets", holders: [{ instanceId: id, single }] });
  try {
    previousSocket.emit(session);
    expect(previous.session?.hostAccess?.allowed).toBe(true);
    previousSocket.emit(snapshot(true));
    expect(previous.handTargets.isSingleTarget(id)).toBe(true);
    previous.retireHandTargets();
    previousSocket.emit(snapshot(true));
    currentSocket.emit(session);
    currentSocket.emit(snapshot(false));
    expect(previous.handTargets.isSingleTarget(id)).toBeUndefined();
    expect(current.handTargets.isSingleTarget(id)).toBe(false);
  } finally {
    previous.close();
    current.close();
  }
});

it("passes the seat snapshot through the app and stage to client cards across stream remounts", async () => {
  vi.stubGlobal("WebSocket", MockWebSocket);
  vi.mocked(scenewire.createRenderStreamClient).mockReturnValue({
    connect: vi.fn(), dispose: vi.fn(), stats: () => ({ applied: 0, appliesPerSec: 0 }), setEndpoint: vi.fn()
  } as unknown as scenewire.RenderStreamClient);
  pinMainThreadReceiver();
  const url = "ws://127.0.0.1:13366/render-stream";
  Object.assign(mirrorSettings, { renderer: "stream", renderStreamUrl: url, audio: false });
  Object.assign(renderStreamContext, { coreProblem: null, webgl2: true, pageLoopback: true });
  const app = mount(MirrorApp);
  try {
    const socket = MockWebSocket.latest;
    const hostAccess = { allowed: true, reason: "allowed", generation: 0 };
    const rendererState = { state: "armed", presentationEpoch: 1, presentationReady: true,
      presentationWidth: 1920, presentationHeight: 1080 };
    const session = {
      type: "session", directView: true, hostName: "host", players: [], scrollAction: true, hostAccess,
      session: { name: null, status: "unassigned", joined: false, playerId: null, connectionCount: 0 },
      screen: { kind: "run", type: "Run", title: "Run", mirrorMode: "mp-run" }, rendererState,
      renderStream: { url, resourceBase: "http://127.0.0.1:13366", token: "c".repeat(64), protocol: 24 }
    };
    const frame = { type: "hand-targets", holders: [{ instanceId: "9007199254740993", single: true }] };
    const settle = async () => { await flushPromises(); await vi.dynamicImportSettled(); await flushPromises(); };
    const cardOptions = () => {
      const args = vi.mocked(createClientCardsExtension).mock.lastCall;
      expect(args).toBeDefined();
      const options = args![0];
      return options as typeof options & { handTargets: HandTargets };
    };

    socket.emit(session);
    socket.emit(frame);
    await settle();
    const targets = cardOptions().handTargets;
    expect(targets.isSingleTarget("9007199254740993")).toBe(true);

    const before = cardOptions();
    mirrorSettings.streamClientTweens = !mirrorSettings.streamClientTweens;
    await settle();
    expect(cardOptions()).not.toBe(before);
    expect(cardOptions().handTargets).toBe(targets);
    expect(targets.isSingleTarget("9007199254740993")).toBe(true);

    socket.emit({ type: "host-access", hostAccess: { allowed: false, reason: "transitioning", generation: 1 } });
    socket.emit(frame);
    expect(targets.isSingleTarget("9007199254740993")).toBeUndefined();
    socket.emit({ type: "host-access", hostAccess: { ...hostAccess, generation: 2 } });
    socket.emit(frame);
    expect(targets.isSingleTarget("9007199254740993")).toBe(true);

    socket.emit({ ...session, directView: false, headlessMirrorPort: 13401,
      hostAccess: { ...hostAccess, generation: 2 } });
    const seatSocket = MockWebSocket.latest;
    expect(seatSocket).not.toBe(socket);
    expect(targets.isSingleTarget("9007199254740993")).toBeUndefined();
    socket.emit(frame);
    expect(targets.isSingleTarget("9007199254740993")).toBeUndefined();

    seatSocket.emit({ ...session, directView: false });
    seatSocket.emit(frame);
    await settle();
    const seatTargets = cardOptions().handTargets;
    expect(seatTargets).not.toBe(targets);
    expect(seatTargets.isSingleTarget("9007199254740993")).toBe(true);
    seatSocket.close();
    expect(seatTargets.isSingleTarget("9007199254740993")).toBeUndefined();
  } finally {
    app.unmount();
    vi.unstubAllGlobals();
  }
});
