import { mount } from "@vue/test-utils";
import { afterEach, beforeAll, beforeEach, describe, expect, it, vi } from "vitest";
import { nextTick } from "vue";

// A device that still holds a choice of the retired stream renderer, or a link that asks for it, draws with the
// page's own renderer. The settings store reads storage and the URL when its module loads, so each case loads the
// app afresh.

class MockWebSocket extends EventTarget {
  static OPEN = 1;
  static instances: MockWebSocket[] = [];
  readyState = MockWebSocket.OPEN;
  sent: Record<string, unknown>[] = [];

  constructor(readonly url: string) {
    super();
    MockWebSocket.instances.push(this);
    queueMicrotask(() => this.dispatchEvent(new Event("open")));
  }

  send(data: string) {
    this.sent.push(JSON.parse(data) as Record<string, unknown>);
  }

  close() {
    this.readyState = 3;
  }

  emit(data: unknown) {
    this.dispatchEvent(new MessageEvent("message", { data: JSON.stringify(data) }));
  }
}

const SESSION = {
  type: "session",
  directView: true,
  session: { name: null, status: "unassigned", joined: false, playerId: null, connectionCount: 0 },
  players: [],
  screen: { kind: "run", type: "Run", title: "Run", mirrorMode: "mp-run" },
  hostName: "host",
  hostAccess: { allowed: true, reason: "allowed", generation: 0 },
  scrollAction: true
};

const SCENE = {
  type: "scene-delta",
  full: true,
  screenType: "menu",
  upserts: [{
    id: "root",
    parentId: null,
    name: "Root",
    nodeType: "Control",
    visible: true,
    localRect: { position: { x: 0, y: 0 }, size: { x: 1920, y: 1080 } },
    transform: { xAxis: { x: 1, y: 0 }, yAxis: { x: 0, y: 1 }, origin: { x: 0, y: 0 } }
  }],
  orderedIds: ["root"]
};

const settle = async () => {
  await Promise.resolve();
  await Promise.resolve();
  await nextTick();
  await nextTick();
};

let realWebSocket: unknown;
let app: ReturnType<typeof mount> | null = null;

beforeAll(() => {
  (globalThis as unknown as { ResizeObserver: unknown }).ResizeObserver = class {
    observe(): void {}
    unobserve(): void {}
    disconnect(): void {}
  };
});
beforeEach(() => {
  vi.resetModules();
  sessionStorage.clear();
  localStorage.clear();
  MockWebSocket.instances = [];
  realWebSocket = globalThis.WebSocket;
  (globalThis as unknown as { WebSocket: unknown }).WebSocket = MockWebSocket;
});
afterEach(() => {
  app?.unmount();
  app = null;
  (globalThis as unknown as { WebSocket: unknown }).WebSocket = realWebSocket;
  localStorage.clear();
  sessionStorage.clear();
  document.body.innerHTML = "";
  window.history.replaceState(null, "", "/");
});

describe("a choice of the retired stream renderer", () => {
  it.each([
    ["stored on the device", { renderer: "stream", streamPacing: "balanced" }, "?name="],
    ["asked for by the URL", null, "?name=&renderer=stream&renderStream=ws%3A%2F%2F127.0.0.1%3A1%2Fstream"]
  ])("draws with the page's own renderer when %s", async (_case, stored, search) => {
    window.history.replaceState(null, "", `/${search}`);
    const { MIRROR_SETTINGS_STORAGE_KEY } = await import("@/mirror/mirrorSettings");
    if (stored) {
      localStorage.setItem(MIRROR_SETTINGS_STORAGE_KEY, JSON.stringify(stored));
      vi.resetModules();
    }
    const { default: MirrorApp } = await import("@/mirror/MirrorApp.vue");
    const errors = vi.fn();
    app = mount(MirrorApp, { global: { config: { errorHandler: errors } } });
    await settle();
    const socket = MockWebSocket.instances[0];
    socket.emit(SESSION);
    await settle();
    socket.emit(SCENE);
    await settle();

    expect(app.find('[data-testid="mirror-scene-shell"] .mirror-stage').exists()).toBe(true);
    expect(MockWebSocket.instances.map((instance) => new URL(instance.url).pathname)).toEqual(["/ws"]);
    expect(socket.sent.filter((message) => message.type === "renderer" && message.renderer !== "mirror")).toEqual([]);
    expect(Object.keys(Object.assign({}, ...socket.sent)).filter((name) => name.startsWith("stream"))).toEqual([]);
    expect(errors).not.toHaveBeenCalled();
  });
});
