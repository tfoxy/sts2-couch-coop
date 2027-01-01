import { mount } from "@vue/test-utils";
import { afterEach, beforeEach, describe, expect, it, vi, type Mock } from "vitest";
import { nextTick } from "vue";

import MirrorApp from "@/mirror/MirrorApp.vue";
import MirrorView from "@/mirror/MirrorView.vue";
import * as audioEngineModule from "@/audio/audioEngine";
import { mirrorSettings } from "@/mirror/mirrorSettings";
import { RECONNECT_BASE_DELAY_MS } from "@/mirror/reconnectPolicy";

// The browser's join state lives in the page URL, and the page URL is NAVIGABLE.
//
// Three rules, all of them about a phone player being able to get back out of a seat:
//   1. selecting a player PUSHES `?name=<seat>` (it used to replace, so Back skipped straight off the app);
//   2. a granted MULTIPLAYER direct view pushes `?name=` with NO VALUE — the host player's own browser, a state
//      the next load can re-take without the picker (a singleplayer/watch direct view still stamps nothing);
//   3. a Back/Forward that lands on a DIFFERENT join state reloads the page, because a reload is the only reset
//      consistent with every module's lazy `window.location` read.
// The reload itself is injected: jsdom refuses to redefine `location.reload` ([LegacyUnforgeable]).
//
class MockWebSocket extends EventTarget {
  static OPEN = 1;
  static instances: MockWebSocket[] = [];
  static failSharedSeat = false;
  readyState = MockWebSocket.OPEN;
  sent: Record<string, unknown>[] = [];
  url: string;

  constructor(url: string) {
    super();
    this.url = url;
    MockWebSocket.instances.push(this);
    queueMicrotask(() => {
      if (MockWebSocket.failSharedSeat && new URL(url).searchParams.has("seat")) this.close();
      else this.dispatchEvent(new Event("open"));
    });
  }

  send(data: string) {
    this.sent.push(JSON.parse(data) as Record<string, unknown>);
  }

  close() {
    if (this.readyState === 3) return;
    this.readyState = 3;
    this.dispatchEvent(new Event("close"));
  }

  emit(data: unknown) {
    this.dispatchEvent(new MessageEvent("message", { data: JSON.stringify(data) }));
  }

  sentOfType(type: string): Record<string, unknown>[] {
    return this.sent.filter((m) => m.type === type);
  }
}

const HOST_ROW = {
  playerId: "p:1",
  name: "Hosty",
  isHost: true,
  isRunPlayer: true,
  connectionCount: 1,
  disconnected: false,
  isLocal: false,
  netId: null,
  isMirrorSeat: false,
  seatStatus: "ready",
  seatStatusReason: null,
  characterId: null
};
const SEAT_ROW = {
  playerId: "p:1003",
  name: "Alice",
  isHost: false,
  isRunPlayer: true,
  connectionCount: 0,
  disconnected: false,
  isLocal: false,
  netId: 1003,
  isMirrorSeat: true,
  seatStatus: "ready",
  seatStatusReason: null,
  characterId: null
};

function sessionMessage(over: Record<string, unknown> = {}) {
  return {
    type: "session",
    session: { name: null, status: "unassigned", joined: false, playerId: null, connectionCount: 0 },
    players: [HOST_ROW, SEAT_ROW],
    screen: { kind: "run", type: "Run", title: "Run", mirrorMode: "mp-run" },
    hostName: "host",
    hostAccess: { allowed: true, reason: "allowed", generation: 0 },
    scrollAction: true,    ...over
  };
}

const spRun = { kind: "run", type: "Run", title: "Run", mirrorMode: "singleplayer-run" };
// The two character selects share `kind: "lobby"` and differ only in `mirrorMode` — which is exactly
// why the `?name=` rules key off the mirror mode and never off `kind`.
const mainMenu = { kind: "menu", type: "Menu", title: "Menu", mirrorMode: "main-menu" };
const spCharSelect = { kind: "lobby", type: "lobby", title: "Character Select", mirrorMode: "sp-character-select" };
const mpCharSelect = { kind: "lobby", type: "lobby", title: "Character Select", mirrorMode: "mp-character-select" };

describe("MirrorApp — join state in the page URL", () => {
  let realWebSocket: unknown;
  let app: ReturnType<typeof mount> | null = null;
  let reloadPage: Mock<() => void>;

  const settle = async () => {
    await Promise.resolve();
    await Promise.resolve();
    await nextTick();
  };
  const latest = () => MockWebSocket.instances[MockWebSocket.instances.length - 1];
  const mountAt = (search: string, stubScene = false) => {
    window.history.replaceState(null, "", `/${search}`);
    app = mount(MirrorApp, { props: { reloadPage }, global: { stubs: { MirrorView: stubScene } } });
    return app;
  };
  // A Back/Forward press: the browser changes the URL WITHOUT adding an entry, then fires popstate.
  const navigateTo = (search: string) => {
    window.history.replaceState(null, "", `/${search}`);
    window.dispatchEvent(new PopStateEvent("popstate"));
  };
  const rows = () => app!.findAll('[data-testid="player-picker"] button');
  // What the HOST currently believes about this viewer's stream gate. The INITIAL value rides the connect query
  // (`watch=0` = gated, which is how MirrorApp opens every host socket), and every later flip rides a
  // `{"type":"watch","on":bool}` message — so the last such message, or the query when there is none, is the
  // answer that is actually on the wire. The server never reads `?name=`, so
  // "a named seat pulls no bytes" is only true if this stays false.
  const watchOnTheWire = (ws = latest()): boolean => {
    const flips = ws.sentOfType("watch");
    if (flips.length > 0) return flips[flips.length - 1].on === true;
    return !/[?&]watch=0(&|$)/.test(ws.url);
  };
  // The waiting screen, through the real app. Its own root testid is overwritten by MirrorApp's `mirror-status`
  // fallthrough (as the picker's is), so the panel is identified by its CLASS — classes MERGE where attributes
  // are overridden — and its inner testids, which nothing overwrites.
  const waitingTitle = () => app!.find('[data-testid="mirror-host-waiting-title"]');
  const pickerIsUp = () =>
    app!.find(".mirror-join-picker").exists() || app!.find(".title-only-view").exists();

  beforeEach(() => {
    window.history.replaceState(null, "", "/");
    globalThis.sessionStorage?.clear();
    MockWebSocket.instances = [];
    MockWebSocket.failSharedSeat = false;
    realWebSocket = globalThis.WebSocket;
    (globalThis as unknown as { WebSocket: unknown }).WebSocket = MockWebSocket;
    reloadPage = vi.fn(() => {});
  });

  afterEach(() => {
    app?.unmount();
    app = null;
    mirrorSettings.audio = false;
    (globalThis as unknown as { WebSocket: unknown }).WebSocket = realWebSocket;
    window.history.replaceState(null, "", "/");
    vi.useRealTimers();
  });

  it("replaces a revoked host view, ignores stragglers, and resumes only with a fresh full scene", async () => {
    mountAt("?name=", true);
    await settle();
    const socket = latest();
    socket.emit(sessionMessage({ directView: true }));
    await settle();
    const frame = { type: "scene-delta", full: true, screenType: "run",
      upserts: [{ id: "root", name: "Root", nodeType: "Control", visible: true }],
      removedIds: [], orderedIds: ["root"] };
    socket.emit(frame);
    await settle();
    expect(app!.findComponent(MirrorView).exists()).toBe(true);
    const retiredInput = app!.findComponent(MirrorView).props("sendInput")!;
    socket.emit({ type: "host-access", hostAccess: { allowed: false, reason: "menu-open", generation: 1 } });
    socket.emit(frame);
    await settle();
    expect(app!.findComponent(MirrorView).exists()).toBe(false);
    expect(app!.get('[data-testid="host-access-notice"]').text()).toContain("host opened a menu");
    socket.emit({ type: "host-access", hostAccess: { allowed: true, reason: "allowed", generation: 2 } });
    socket.emit({ ...frame, full: false });
    await settle();
    expect(app!.findComponent(MirrorView).exists()).toBe(false);
    socket.emit(frame);
    await settle();
    expect(app!.findComponent(MirrorView).exists()).toBe(true);
    retiredInput({ kind: "click", pressed: false });
    expect(socket.sentOfType("input")).toEqual([]);
    app!.findComponent(MirrorView).props("sendInput")!({ kind: "click", pressed: true });
    expect(socket.sentOfType("input")).toHaveLength(1);
  });

  it("keeps the same view and connection through loading without a privacy notice", async () => {
    mountAt("?name=", true);
    await settle();
    const socket = latest();
    socket.emit(sessionMessage({ directView: true }));
    await settle();
    const frame = { type: "scene-delta", full: true, screenType: "run",
      upserts: [{ id: "root", name: "Root", nodeType: "Control", visible: true }],
      removedIds: [], orderedIds: ["root"] };
    socket.emit(frame);
    await settle();
    const view = app!.findComponent(MirrorView).vm;
    const retiredInput = app!.findComponent(MirrorView).props("sendInput")!;
    const connections = MockWebSocket.instances.length;
    for (const [allowed, generation] of [[false, 1], [true, 2]] as const) {
      socket.emit({ type: "host-access", hostAccess: { allowed,
        reason: allowed ? "allowed" : "transitioning", generation, sceneResetGeneration: 0 } });
      await settle();
      expect(app!.findComponent(MirrorView).vm).toBe(view);
      expect(app!.findComponent(MirrorView).props("sceneReady")).toBe(false);
      expect(app!.find('[data-testid="host-access-notice"]').exists()).toBe(false);
    }
    socket.emit(frame);
    await settle();
    expect(app!.findComponent(MirrorView).vm).toBe(view);
    expect(app!.findComponent(MirrorView).props("sceneReady")).toBe(true);
    expect(MockWebSocket.instances).toHaveLength(connections);
    retiredInput({ kind: "click", pressed: false });
    expect(socket.sentOfType("input")).toEqual([]);
    // A rapid menu/loading/resume sequence may arrive as only its final status.
    socket.emit({ type: "host-access", hostAccess: { allowed: true,
      reason: "allowed", generation: 5, sceneResetGeneration: 1 } });
    await settle();
    expect(app!.findComponent(MirrorView).exists()).toBe(false);
  });

  it.each([false, true])("defers initial host settings until this viewer requests an authorized watch (already allowed: %s)", async (alreadyAllowed) => {
    mountAt("?name=", true);
    await settle();
    const socket = latest();
    socket.emit(sessionMessage({ directView: true, refreshRate: 37,
      hostAccess: { allowed: alreadyAllowed, reason: alreadyAllowed ? "allowed" : "unavailable",
        generation: 1, sceneResetGeneration: 0 } }));
    // onDirectView runs before the Vue watch that requests the host stream.
    expect(socket.sentOfType("settings").filter((message) => "refreshRate" in message)).toEqual([]);
    await settle();
    expect(watchOnTheWire(socket)).toBe(true);
    if (!alreadyAllowed) {
      expect(socket.sentOfType("settings").filter((message) => "refreshRate" in message)).toEqual([]);
    }
    for (let i = 0; i < 2; i++) {
      socket.emit({ type: "host-access", hostAccess: { allowed: true, reason: "allowed",
        generation: 2, sceneResetGeneration: 0 } });
      await settle();
    }
    expect(socket.sentOfType("settings").filter((message) => "refreshRate" in message))
      .toEqual([expect.objectContaining({ refreshRate: 37 })]);
  });

  it.each(["", "?name=Ann", "?name="])("requests solo watch while denied and resumes when allowed (%s)", async (search) => {
    mountAt(search, true);
    await settle();
    const socket = latest();
    socket.emit(sessionMessage({ screen: spRun, players: [], refreshRate: 37,
      hostAccess: { allowed: false, reason: "couch-play-off", generation: 1 } }));
    await settle();
    expect(socket.sentOfType("join")).toEqual([]);
    expect(watchOnTheWire()).toBe(true);
    expect(app!.get('[data-testid="host-access-notice"]').text()).toContain(
      "The host hasn't turned on Couch play for single player. Ask them to open the Couch QR Code on the game screen."
    );
    expect(waitingTitle().exists()).toBe(false);
    expect(socket.sentOfType("settings").filter((message) => "refreshRate" in message)).toEqual([]);
    socket.emit({ type: "host-access", hostAccess: { allowed: true, reason: "allowed", generation: 2 } });
    await settle();
    expect(socket.sentOfType("join")).toEqual([expect.objectContaining({ name: search === "?name=Ann" ? "Ann" : "" })]);
    socket.emit(sessionMessage({ screen: spRun, players: [], directView: true, refreshRate: 37,
      hostAccess: { allowed: true, reason: "allowed", generation: 2 } }));
    socket.emit({ type: "scene-delta", full: true, screenType: "run",
      upserts: [{ id: "root", name: "Root", nodeType: "Control", visible: true }],
      removedIds: [], orderedIds: ["root"] });
    await settle();
    expect(app!.findComponent(MirrorView).exists()).toBe(true);
    expect(app!.find('[data-testid="host-access-notice"]').exists()).toBe(false);
    app!.findComponent(MirrorView).props("sendInput")!({ kind: "click", pressed: true });
    expect(socket.sentOfType("input")).toHaveLength(1);
    expect(socket.sentOfType("settings").filter((message) => "refreshRate" in message))
      .toEqual([expect.objectContaining({ refreshRate: 37 })]);
    expect(window.location.search).toBe(search);
  });

  it.each([false, true])("does not start audio from an unlock that crosses a hidden tab (visible before resolve: %s)", async (showBeforeResolve) => {
    let visibility = "visible";
    const priorVisibility = Object.getOwnPropertyDescriptor(document, "visibilityState");
    Object.defineProperty(document, "visibilityState", { configurable: true, get: () => visibility });
    let resolveUnlock!: (ok: boolean) => void;
    const firstUnlock = new Promise<boolean>(resolve => { resolveUnlock = resolve; });
    const engine = {
      unlock: vi.fn().mockReturnValueOnce(firstUnlock).mockResolvedValue(true),
      start: vi.fn(), stop: vi.fn(), dispose: vi.fn(), setSeatUrl: vi.fn(), reopenSeatLane: vi.fn(() => false)
    };
    const createEngine = vi.spyOn(audioEngineModule, "createAudioEngine").mockReturnValue(engine);
    try {
      mirrorSettings.audio = true;
      mountAt("?name=Alice", true);
      await settle();
      const host = MockWebSocket.instances[0];
      host.emit(sessionMessage());
      await settle();
      host.emit(sessionMessage({ headlessMirrorPath: "/ws?seat=opaque-token" }));
      await settle();
      expect(createEngine).toHaveBeenCalledOnce();
      const socketCount = MockWebSocket.instances.length;
      document.dispatchEvent(new Event("pointerdown", { bubbles: true }));
      expect(engine.unlock).toHaveBeenCalledTimes(1);
      visibility = "hidden";
      document.dispatchEvent(new Event("visibilitychange"));
      expect(engine.stop).toHaveBeenCalled();
      if (showBeforeResolve) {
        visibility = "visible";
        document.dispatchEvent(new Event("visibilitychange"));
      }
      resolveUnlock(true);
      await settle();
      expect(engine.start).not.toHaveBeenCalled();
      expect(MockWebSocket.instances).toHaveLength(socketCount);
      if (!showBeforeResolve) {
        visibility = "visible";
        document.dispatchEvent(new Event("visibilitychange"));
      }
      document.dispatchEvent(new Event("pointerdown", { bubbles: true }));
      await settle();
      expect(engine.unlock).toHaveBeenCalledTimes(2);
      expect(engine.start).toHaveBeenCalledOnce();
    } finally {
      createEngine.mockRestore();
      if (priorVisibility) Object.defineProperty(document, "visibilityState", priorVisibility);
      else Reflect.deleteProperty(document, "visibilityState");
    }
  });

  it("retries a shared seat on the host port while retaining the host socket and audio engine", async () => {
    vi.useFakeTimers({ toFake: ["setTimeout", "clearTimeout"] });
    const engine = {
      unlock: vi.fn().mockResolvedValue(true), start: vi.fn(), stop: vi.fn(), dispose: vi.fn(),
      setSeatUrl: vi.fn(), reopenSeatLane: vi.fn(() => false)
    };
    const createEngine = vi.spyOn(audioEngineModule, "createAudioEngine").mockReturnValue(engine);
    try {
      mirrorSettings.audio = true;
      MockWebSocket.failSharedSeat = true;
      mountAt("");
      await settle();
      const host = latest();
      host.emit(sessionMessage());
      await settle();
      await rows()[1].trigger("click");
      const route = "/ws?seat=opaque-token";
      host.emit(sessionMessage({ headlessMirrorPath: route, headlessMirrorPort: 14000 }));
      await settle();
      const firstSeat = latest();
      expect(new URL(firstSeat.url).origin).toBe(new URL(host.url).origin);
      expect(new URL(firstSeat.url).searchParams.get("seat")).toBe("opaque-token");
      expect(host.readyState).toBe(MockWebSocket.OPEN);
      expect(host.sentOfType("join")).toHaveLength(1);
      expect(createEngine).toHaveBeenCalledOnce();
      document.dispatchEvent(new Event("pointerdown", { bubbles: true }));
      await settle();
      expect(engine.start).toHaveBeenCalledOnce();

      vi.advanceTimersByTime(RECONNECT_BASE_DELAY_MS);
      await settle();
      const retriedSeat = latest();
      expect(retriedSeat).not.toBe(firstSeat);
      expect(retriedSeat.url).toBe(firstSeat.url);
      expect(host.readyState).toBe(MockWebSocket.OPEN);
      expect(host.sentOfType("join")).toHaveLength(1);
      expect(createEngine).toHaveBeenCalledOnce();
      expect(engine.setSeatUrl).not.toHaveBeenCalled();
      expect(engine.dispose).not.toHaveBeenCalled();
    } finally {
      createEngine.mockRestore();
      vi.useRealTimers();
    }
  });

  it("reports a redirected view to the original host, and ignores receipts from an old attempt", async () => {
    mountAt("", true);
    await settle();
    const host = latest();
    host.emit(sessionMessage());
    await settle();
    await rows()[1].trigger("click");
    host.emit(sessionMessage({ headlessMirrorPort: 14000, connectionAttemptId: "join-1" }));
    await settle();
    const child = latest();
    child.emit(sessionMessage());
    child.emit({
      type: "scene-delta", full: true, screenType: "lobby", screenInstanceId: "lobby:1",
      upserts: [{ id: "root", name: "Root", nodeType: "Control", visible: true }],
      removedIds: [], orderedIds: ["root"]
    });
    await settle();
    const view = app!.findComponent(MirrorView);
    expect(view.props("connectionAttemptId")).toBe("join-1");
    expect(host.sentOfType("client-frame-presented")).toEqual([]);
    const present = view.props("onFirstSceneFramePresented")!;
    present("stale-attempt");
    expect(host.sentOfType("client-frame-presented")).toEqual([]);
    present("join-1");
    expect(host.sentOfType("client-frame-presented")).toEqual([
      { type: "client-frame-presented", attemptId: "join-1" }
    ]);
    expect(child.sentOfType("client-frame-presented")).toEqual([]);
    view.props("onSceneRenderError")!("join-1", new Error("decode failed"));
    expect(host.sentOfType("client-view-error")[0]).toMatchObject({
      attemptId: "join-1", detail: "Error: decode failed"
    });
    child.close();
    expect(host.sentOfType("client-view-error").at(-1)).toMatchObject({
      attemptId: "join-1", code: "browser-transport-lost"
    });
    present("join-1");
    expect(host.sentOfType("client-frame-presented")).toHaveLength(1);
  });

  it("pushes ?name=<seat> before sending the join and adds no entry on admission", async () => {
    mountAt("");
    await settle();
    latest().emit(sessionMessage());
    await settle();

    const before = window.history.length;
    await rows()[1].trigger("click"); // the seat row
    expect(window.location.search).toBe("?name=Alice");
    await settle();
    latest().emit(sessionMessage({ headlessMirrorPort: 14000 }));
    await settle();

    expect(window.location.search).toBe("?name=Alice");
    expect(window.history.length).toBe(before + 1); // a PUSH: there is now somewhere to go Back to
    expect(sessionStorage.getItem("couchCoop:lastPlayerName")).toBe("Alice");
  });

  const unavailable = { allowed: false, reason: "unavailable", generation: 0, sceneResetGeneration: 0 };
  const assertNoPrivacy = () => expect(app!.find('[data-testid="host-access-notice"]').exists()).toBe(false);

  it.each([
    ["picker", "path"], ["picker", "port"], ["named URL", "path"], ["named URL", "port"]
  ])("keeps %s player loading independent of coordinator access through a %s redirect", async (entry, route) => {
    mountAt(entry === "picker" ? "?lang=en" : "?lang=en&name=Alice", true);
    await settle();
    const host = latest();
    host.emit(sessionMessage({ screen: mpCharSelect, hostAccess: unavailable }));
    await settle();
    assertNoPrivacy();
    if (entry === "picker") await rows()[1].trigger("click");
    const requestId = host.sentOfType("join")[0].requestId;
    expect(window.location.search).toBe("?lang=en&name=Alice");
    const historyLength = window.history.length;
    expect(app!.get('[data-testid="runtime-screen"]').text()).toBe("Joining…");
    expect(watchOnTheWire(host)).toBe(false);
    host.emit(sessionMessage({ requestId: "session", screen: mpCharSelect, hostAccess: unavailable,
      session: { name: "Alice", status: "joined", joined: true, playerId: "p:1003", connectionCount: 1 } }));
    await settle();
    expect(app!.get('[data-testid="runtime-screen"]').text()).toBe("Joining…");
    for (const allowed of [true, false]) {
      host.emit({ type: "host-access", hostAccess: { ...unavailable, allowed,
        reason: allowed ? "allowed" : "menu-open", generation: allowed ? 1 : 2 } });
      await settle();
      assertNoPrivacy();
      expect(watchOnTheWire(host)).toBe(false);
    }
    host.emit(sessionMessage({ requestId, hostAccess: unavailable,
      ...(route === "path" ? { headlessMirrorPath: "/ws?seat=alice" } : { headlessMirrorPort: 14000 }) }));
    await settle();
    const seat = latest();
    expect(seat).not.toBe(host);
    expect(app!.get('[data-testid="runtime-screen"]').text()).toBe("Loading…");
    host.emit({ type: "host-access", hostAccess: unavailable });
    await settle();
    assertNoPrivacy();
    expect(watchOnTheWire(host)).toBe(false);
    expect(window.history.length).toBe(historyLength);
    seat.emit(sessionMessage());
    seat.emit({ type: "scene-delta", full: true, screenType: "lobby",
      upserts: [{ id: "root", name: "Root", nodeType: "Control", visible: true }],
      removedIds: [], orderedIds: ["root"] });
    await settle();
    expect(app!.findComponent(MirrorView).exists()).toBe(true);
    assertNoPrivacy();
    expect(host.sentOfType("watch").some((message) => message.on)).toBe(false);
  });

  it.each(["picker", "named URL"])("rolls back a rejected initial %s join and retains form prefill", async (entry) => {
    mountAt(entry === "picker" ? "?lang=en" : "?lang=en&name=Alice");
    await settle();
    const host = latest();
    host.emit(sessionMessage({ screen: mpCharSelect, hostAccess: unavailable }));
    await settle();
    if (entry === "picker") await rows()[1].trigger("click");
    const requestId = host.sentOfType("join")[0].requestId;
    const historyLength = window.history.length;
    host.emit(sessionMessage({ requestId, screen: mpCharSelect, hostAccess: unavailable, joinRejection: "no-free-instance" }));
    await settle();
    expect(window.location.search).toBe("?lang=en");
    expect(window.history.length).toBe(historyLength);
    expect((app!.get('input').element as HTMLInputElement).value).toBe("Alice");
    assertNoPrivacy();
    host.emit(sessionMessage({ requestId, headlessMirrorPath: "/ws?seat=late" }));
    await settle();
    expect(latest()).toBe(host);
    expect(host.sentOfType("join")).toHaveLength(1);
    expect(window.location.search).toBe("?lang=en");
    await rows()[1].trigger("click");
    expect(host.sentOfType("join")).toHaveLength(2);
    expect(window.location.search).toBe("?lang=en&name=Alice");
  });

  it("retires a timed-out named join and ignores late progress and admission", async () => {
    vi.useFakeTimers({ toFake: ["setTimeout", "clearTimeout"] });
    mountAt("?name=Alice");
    await settle();
    const host = latest();
    host.emit(sessionMessage({ screen: mpCharSelect, hostAccess: unavailable }));
    await settle();
    const requestId = host.sentOfType("join")[0].requestId;
    await vi.advanceTimersByTimeAsync(90_000);
    await settle();
    expect(window.location.search).toBe("");
    assertNoPrivacy();
    expect((app!.get('input').element as HTMLInputElement).value).toBe("Alice");
    host.emit({ type: "join-progress", requestId, stage: "starting", elapsedMs: 90_001 });
    host.emit(sessionMessage({ requestId, headlessMirrorPort: 14000 }));
    await settle();
    expect(latest()).toBe(host);
    expect(window.location.search).toBe("");
    expect(app!.text()).not.toContain("Joining…");
  });

  it("preserves a pending selection through a recoverable socket drop", async () => {
    vi.useFakeTimers({ toFake: ["setTimeout", "clearTimeout"] });
    mountAt("");
    await settle();
    latest().emit(sessionMessage());
    await settle();
    await rows()[1].trigger("click");
    latest().close();
    await settle();
    expect(window.location.search).toBe("?name=Alice");
    await vi.advanceTimersByTimeAsync(RECONNECT_BASE_DELAY_MS);
    await settle();
    latest().emit(sessionMessage({ hostAccess: unavailable }));
    await settle();
    expect(latest().sentOfType("join")).toEqual([expect.objectContaining({ name: "Alice" })]);
    assertNoPrivacy();
    expect(watchOnTheWire()).toBe(false);
  });

  it("reloads when Back removes the ?name= of a seat we hold", async () => {
    mountAt("");
    await settle();
    latest().emit(sessionMessage());
    await settle();
    await rows()[1].trigger("click");
    await settle();
    latest().emit(sessionMessage({ headlessMirrorPort: 14000 }));
    await settle();
    expect(window.location.search).toBe("?name=Alice");

    navigateTo("");
    expect(reloadPage).toHaveBeenCalledTimes(1);
  });

  // The loop guard. A popstate that does not change the effective join state (a hash change or a
  // duplicate event) must NOT reload — a reload storm here would be indistinguishable from a crash loop.
  it("does not reload for a popstate that leaves the join state alone", async () => {
    mountAt("?name=Alice");
    await settle();
    latest().emit(sessionMessage());
    await settle();
    latest().emit(sessionMessage({ headlessMirrorPort: 14000 }));
    await settle();

    navigateTo("?name=Alice");
    navigateTo("?name=Alice");
    expect(reloadPage).not.toHaveBeenCalled();

    // …and Forward INTO a different seat is a change again.
    navigateTo("?name=Bob");
    expect(reloadPage).toHaveBeenCalledTimes(1);
  });

  // The auto-join path re-stamps the very name it read out of the URL: that must not cost a history entry, or
  // every reload would bury the picker one Back press deeper.
  it("adds no history entry when the URL already names the auto-joined seat", async () => {
    mountAt("?name=Alice");
    await settle();
    const before = window.history.length;
    latest().emit(sessionMessage());
    await settle();
    expect(latest().sentOfType("join")[0]).toMatchObject({ name: "Alice" });

    latest().emit(sessionMessage({ headlessMirrorPort: 14000 }));
    await settle();

    expect(window.location.search).toBe("?name=Alice");
    expect(window.history.length).toBe(before);
  });

  it("pushes an EMPTY ?name= when a multiplayer direct view is granted (the [Host] row)", async () => {
    mountAt("");
    await settle();
    latest().emit(sessionMessage());
    await settle();

    const before = window.history.length;
    await rows()[0].trigger("click"); // the [Host] row
    await settle();
    expect(latest().sentOfType("join")[0]).toMatchObject({ name: "Hosty", playerId: "p:1" });

    latest().emit(sessionMessage({ directView: true }));
    await settle();

    expect(window.location.search).toBe("?name=");
    expect(window.history.length).toBe(before + 1);
    // The marker is NOT a seat name: it must never be remembered as one (that would auto-join a seat later).
    expect(sessionStorage.getItem("couchCoop:lastPlayerName")).toBeNull();
  });

  // A `?name=<host player>` link auto-joins and is answered with this same direct-view directive: the URL
  // already reloads to this view, and it may be a link somebody typed or shared. Canonicalizing it to the empty
  // marker would destroy that for no behavioral gain (and cost a history entry). Caught by e2e's
  // "smoke preserves join URL usability with query params", which is exactly this case.
  it("leaves an existing ?name=<value> alone when it is what produced the direct view", async () => {
    mountAt("?name=Hosty");
    await settle();
    latest().emit(sessionMessage());
    await settle();
    expect(latest().sentOfType("join")[0]).toMatchObject({ name: "Hosty" });

    const before = window.history.length;
    latest().emit(sessionMessage({ directView: true }));
    await settle();

    expect(window.location.search).toBe("?name=Hosty");
    expect(window.history.length).toBe(before);
    // …and Back out of it still reloads (the expected state is the seat-shaped URL we loaded with).
    navigateTo("");
    expect(reloadPage).toHaveBeenCalledTimes(1);
  });

  it("preserves a named host alias and history through reconnect", async () => {
    vi.useFakeTimers({ toFake: ["setTimeout", "clearTimeout"] });
    mountAt("?name=Hosty");
    await settle();
    latest().emit(sessionMessage());
    await settle();
    latest().emit(sessionMessage({ directView: true }));
    await settle();
    const historyLength = window.history.length;
    latest().close();
    await settle();
    await vi.advanceTimersByTimeAsync(RECONNECT_BASE_DELAY_MS);
    await settle();
    latest().emit(sessionMessage({ hostAccess: unavailable }));
    await settle();
    expect(latest().sentOfType("join")).toEqual([expect.objectContaining({ name: "Hosty", playerId: "p:1" })]);
    assertNoPrivacy();
    latest().emit(sessionMessage({ directView: true }));
    await settle();
    assertNoPrivacy();
    expect(window.location.search).toBe("?name=Hosty");
    expect(window.history.length).toBe(historyLength);
  });

  it.each([
    ["a second reconnect", false],
    ["the same socket", false],
    ["a second reconnect after a rejected solo join", true]
  ] as const)(
    "keeps a confirmed host alias through solo play and rejoins the renamed host on %s", async (returnPath, rejectSolo) => {
      vi.useFakeTimers({ toFake: ["setTimeout", "clearTimeout"] });
      mountAt("?name=Hosty", true);
      await settle();

      const reconnect = async () => {
        const previous = latest();
        previous.close();
        await settle();
        await vi.advanceTimersByTimeAsync(RECONNECT_BASE_DELAY_MS);
        await settle();
        expect(latest()).not.toBe(previous);
        return latest();
      };

      const original = latest();
      original.emit(sessionMessage());
      await settle();
      const hostJoins = original.sentOfType("join");
      expect(hostJoins).toEqual([expect.objectContaining({ name: "Hosty" })]);
      original.emit(sessionMessage({ directView: true, requestId: hostJoins[0].requestId }));
      await settle();

      const soloHost = await reconnect();
      const solo = { screen: spRun, players: [] };
      soloHost.emit(sessionMessage(solo));
      await settle();
      const soloJoins = soloHost.sentOfType("join");
      expect(soloJoins).toEqual([expect.objectContaining({ name: "Hosty" })]);
      const reply = rejectSolo ? { joinRejection: "join-failed" } : { directView: true };
      soloHost.emit(sessionMessage({ ...solo, ...reply, requestId: soloJoins[0].requestId }));
      await settle();
      expect(window.location.search).toBe("?name=Hosty");

      const multiplayerHost = returnPath === "a second reconnect" ? await reconnect() : soloHost;
      const priorJoins = multiplayerHost.sentOfType("join").length;
      multiplayerHost.emit(sessionMessage({
        players: [{ ...HOST_ROW, name: "NewHostName" }, SEAT_ROW], hostAccess: unavailable
      }));
      await settle();
      expect(multiplayerHost.sentOfType("join").slice(priorJoins)).toEqual([
        expect.objectContaining({ name: "NewHostName", playerId: "p:1" })
      ]);
      assertNoPrivacy();
    }
  );

  it.each([
    ["?name=Ann", [{ name: "Ann" }]],
    ["", []],
    ["?name=", [{ name: "Hosty", playerId: "p:1" }]]
  ])("restores the URL selection (%s) when a solo viewer reconnects to multiplayer", async (search, expectedJoins) => {
    vi.useFakeTimers({ toFake: ["setTimeout", "clearTimeout"] });
    mountAt(search, true);
    await settle();
    const soloHost = latest();
    const solo = { screen: spRun, players: [] };
    soloHost.emit(sessionMessage(solo));
    await settle();
    const soloJoins = soloHost.sentOfType("join");
    expect(soloJoins).toEqual([expect.objectContaining({ name: search === "?name=Ann" ? "Ann" : "" })]);
    soloHost.emit(sessionMessage({ ...solo, directView: true, requestId: soloJoins[0].requestId }));
    await settle();
    const historyLength = window.history.length;

    soloHost.close();
    await settle();
    await vi.advanceTimersByTimeAsync(RECONNECT_BASE_DELAY_MS);
    await settle();
    const replacement = latest();
    expect(replacement).not.toBe(soloHost);
    replacement.emit(sessionMessage({ players: [HOST_ROW, { ...SEAT_ROW, name: "Ann" }], hostAccess: unavailable }));
    await settle();

    expect(replacement.sentOfType("join")).toEqual(expectedJoins.map((join) => expect.objectContaining(join)));
    if (expectedJoins.length === 0) expect(rows()).toHaveLength(2);
    expect(watchOnTheWire(replacement)).toBe(false);
    assertNoPrivacy();
    expect(window.location.search).toBe(search);
    expect(window.history.length).toBe(historyLength);
  });

  it("returns to the picker on reconnect after a rejected solo host join clears the URL", async () => {
    vi.useFakeTimers({ toFake: ["setTimeout", "clearTimeout"] });
    mountAt("?name=", true);
    await settle();
    const soloHost = latest();
    const solo = { screen: spRun, players: [] };
    soloHost.emit(sessionMessage(solo));
    await settle();
    const soloJoins = soloHost.sentOfType("join");
    expect(soloJoins).toEqual([expect.objectContaining({ name: "" })]);
    soloHost.emit(sessionMessage({ ...solo, requestId: soloJoins[0].requestId, joinRejection: "join-failed" }));
    await settle();
    const searchAfterReject = window.location.search;

    soloHost.close();
    await settle();
    await vi.advanceTimersByTimeAsync(RECONNECT_BASE_DELAY_MS);
    await settle();
    const replacement = latest();
    expect(replacement).not.toBe(soloHost);
    replacement.emit(sessionMessage({ hostAccess: unavailable }));
    await settle();

    expect({ searchAfterReject, joins: replacement.sentOfType("join") }).toEqual({ searchAfterReject: "", joins: [] });
    expect(rows()).toHaveLength(2);
    assertNoPrivacy();
  });

  it("keeps a previously granted player identity when reconnect admission is refused", async () => {
    vi.useFakeTimers({ toFake: ["setTimeout", "clearTimeout"] });
    mountAt("?name=Alice");
    await settle();
    latest().emit(sessionMessage());
    await settle();
    latest().emit(sessionMessage({ headlessMirrorPath: "/ws?seat=alice" }));
    await settle();
    latest().close();
    await settle();
    await vi.advanceTimersByTimeAsync(RECONNECT_BASE_DELAY_MS);
    await settle();
    latest().emit(sessionMessage());
    await settle();
    const host = latest();
    const requestId = host.sentOfType("join")[0].requestId;
    host.emit(sessionMessage({ requestId, joinRejection: "no-free-instance", hostAccess: unavailable }));
    await settle();
    expect(window.location.search).toBe("?name=Alice");
    assertNoPrivacy();
    host.emit(sessionMessage({ hostAccess: unavailable }));
    await settle();
    expect(host.sentOfType("join")).toHaveLength(1);

    // A grant for Alice does not make a new, rejected Bob selection durable.
    host.emit(sessionMessage({ screen: mpCharSelect, hostAccess: unavailable }));
    await settle();
    await app!.get('input').setValue("Bob");
    await app!.get('form').trigger("submit");
    const bobRequestId = host.sentOfType("join")[1].requestId;
    expect(window.location.search).toBe("?name=Bob");
    host.emit(sessionMessage({ requestId: bobRequestId, screen: mpCharSelect,
      joinRejection: "no-free-instance", hostAccess: unavailable }));
    await settle();
    expect(window.location.search).toBe("");
    expect((app!.get('input').element as HTMLInputElement).value).toBe("Bob");
    assertNoPrivacy();
  });

  // A saved-run lobby and a running game answer an unknown name with the player list alone. A later list that has
  // the name must not restart the join.
  it.each([
    ["not-a-session-player", "mp-load-game", null],
    ["not-a-session-player", "mp-run", null],
    ["not-a-session-player", "mp-character-select", "That name is not from a session player."],
    ["spawn-failed", "mp-load-game", "Couldn't start your game view — please try again."]
  ])("refuses a join with %s on %s", async (joinRejection, mirrorMode, message) => {
    const screen = { ...mpCharSelect, mirrorMode };
    mountAt("?name=Bob");
    await settle();
    latest().emit(sessionMessage({ players: [HOST_ROW] }));
    await settle();
    const host = latest();
    const requestId = host.sentOfType("join")[0].requestId;
    // The refusing envelope moves the screen: its own mode decides, not the one the join was sent from.
    host.emit(sessionMessage({ screen, players: [HOST_ROW], requestId, joinRejection }));
    await settle();

    expect(app!.find('[data-testid="player-picker"]').exists()).toBe(true);
    const shown = app!.find('[data-testid="mirror-join-message"]');
    expect(shown.exists() ? shown.text() : null).toBe(message);

    host.emit(sessionMessage({ screen, players: [HOST_ROW, { ...SEAT_ROW, name: "Bob" }] }));
    await settle();
    expect(host.sentOfType("join")).toHaveLength(1);
  });

  // Unchanged behavior, and the reason the marker is gated on the screen: a solo run has no seat to return to
  // and no picker the viewer chose it from, so its (self-requested) direct view stamps nothing.
  it("stamps nothing for a singleplayer direct view", async () => {
    mountAt("");
    await settle();
    latest().emit(sessionMessage({ screen: spRun }));
    await settle();
    latest().emit(sessionMessage({ screen: spRun, directView: true }));
    await settle();

    expect(window.location.search).toBe("");
  });

  it("re-takes the host view on load from an empty ?name= once the multiplayer roster arrives", async () => {
    mountAt("?name=");
    await settle();
    // Nothing to act on before a session: no join, and certainly no seat auto-join (the param has no name).
    expect(latest().sentOfType("join")).toHaveLength(0);

    latest().emit(sessionMessage());
    await settle();

    const joins = latest().sentOfType("join");
    expect(joins).toHaveLength(1);
    expect(joins[0]).toMatchObject({ name: "Hosty", playerId: "p:1" });

    const before = window.history.length;
    latest().emit(sessionMessage({ directView: true }));
    await settle();
    // Already the right URL — the re-stamp is a no-op, so Back still goes to wherever the viewer came from.
    expect(window.location.search).toBe("?name=");
    expect(window.history.length).toBe(before);
  });

  it("requests the host view on the main menu without a roster", async () => {
    mountAt("?name=");
    await settle();
    latest().emit(sessionMessage({ players: [], screen: mainMenu }));
    await settle();
    expect(latest().sentOfType("join")).toEqual([expect.objectContaining({ name: "" })]);
    expect(watchOnTheWire()).toBe(true);
    expect(window.location.search).toBe("?name=");
  });

  it("auto-joins the named seat once after a main-menu direct view reaches multiplayer", async () => {
    mountAt("?name=Ann", true);
    await settle();
    const socket = latest();
    socket.emit(sessionMessage({ screen: mainMenu, players: [] }));
    await settle();
    expect(socket.sentOfType("join")).toEqual([expect.objectContaining({ name: "Ann" })]);
    socket.emit(sessionMessage({ screen: mainMenu, players: [], directView: true }));
    await settle();
    const before = window.history.length;

    socket.emit(sessionMessage({ screen: mpCharSelect }));
    await settle();
    socket.emit(sessionMessage({ screen: mpCharSelect }));
    await settle();
    expect(socket.sentOfType("join")).toEqual([
      expect.objectContaining({ name: "Ann" }),
      expect.objectContaining({ name: "Ann" })
    ]);
    expect(watchOnTheWire()).toBe(false);
    expect(window.location.search).toBe("?name=Ann");
    expect(window.history.length).toBe(before);
  });

  it("auto-joins the named seat after a solo direct view crosses a denied menu into multiplayer", async () => {
    mountAt("?name=Ann", true);
    await settle();
    const socket = latest();
    socket.emit(sessionMessage({ screen: spRun, players: [] }));
    await settle();
    socket.emit(sessionMessage({ screen: spRun, players: [], directView: true }));
    await settle();
    socket.emit(sessionMessage({ screen: mainMenu, players: [],
      hostAccess: { allowed: false, reason: "outside-multiplayer", generation: 1 } }));
    await settle();
    const before = window.history.length;

    socket.emit(sessionMessage({ screen: mpCharSelect,
      hostAccess: { allowed: true, reason: "allowed", generation: 2 } }));
    await settle();
    expect(socket.sentOfType("join")).toEqual([
      expect.objectContaining({ name: "Ann" }),
      expect.objectContaining({ name: "Ann" })
    ]);
    expect(watchOnTheWire()).toBe(false);
    expect(window.location.search).toBe("?name=Ann");
    expect(window.history.length).toBe(before);
  });

  it("re-takes the host row when an empty marker's solo direct view reaches multiplayer", async () => {
    mountAt("?name=", true);
    await settle();
    const socket = latest();
    socket.emit(sessionMessage({ screen: spRun, players: [] }));
    await settle();
    socket.emit(sessionMessage({ screen: spRun, players: [], directView: true }));
    await settle();
    const before = window.history.length;

    socket.emit(sessionMessage({ screen: mpCharSelect }));
    await settle();
    expect(socket.sentOfType("join")).toEqual([
      expect.objectContaining({ name: "" }),
      expect.objectContaining({ name: "Hosty", playerId: "p:1" })
    ]);
    expect(window.location.search).toBe("?name=");
    expect(window.history.length).toBe(before);
  });

  it("returns a no-name solo direct viewer to the multiplayer picker with watch off", async () => {
    mountAt("", true);
    await settle();
    const socket = latest();
    socket.emit(sessionMessage({ screen: spCharSelect, players: [] }));
    await settle();
    socket.emit(sessionMessage({ screen: spCharSelect, players: [], directView: true }));
    await settle();
    const before = window.history.length;

    socket.emit(sessionMessage({ screen: mpCharSelect }));
    await settle();
    expect(socket.sentOfType("join")).toEqual([expect.objectContaining({ name: "" })]);
    expect(app!.find('[data-testid="player-picker"]').exists()).toBe(true);
    expect(watchOnTheWire()).toBe(false);
    expect(window.location.search).toBe("");
    expect(window.history.length).toBe(before);
  });

  it("removes a mounted solo view when an unjoined viewer returns to the multiplayer picker", async () => {
    mountAt("", true);
    await settle();
    const socket = latest();
    socket.emit(sessionMessage({ screen: spCharSelect, players: [] }));
    await settle();
    socket.emit(sessionMessage({ screen: spCharSelect, players: [], directView: true }));
    socket.emit({ type: "scene-delta", full: true, screenType: "lobby",
      upserts: [{ id: "root", name: "Root", nodeType: "Control", visible: true }],
      removedIds: [], orderedIds: ["root"] });
    await settle();
    expect(app!.findComponent(MirrorView).exists()).toBe(true);

    socket.emit(sessionMessage({ screen: mpCharSelect }));
    await settle();
    expect(app!.find('[data-testid="player-picker"]').exists()).toBe(true);
    expect(app!.findComponent(MirrorView).exists()).toBe(false);
    expect(watchOnTheWire(socket)).toBe(false);
  });

  it("re-arms the host-row join when solo admission is answered on a multiplayer screen", async () => {
    mountAt("?name=", true);
    await settle();
    const socket = latest();
    socket.emit(sessionMessage({ screen: spRun, players: [] }));
    await settle();
    const requestId = socket.sentOfType("join")[0].requestId;
    const before = window.history.length;

    socket.emit(sessionMessage({ screen: mpCharSelect, requestId }));
    await settle();
    socket.emit(sessionMessage({ screen: mpCharSelect }));
    await settle();
    expect(socket.sentOfType("join")).toEqual([
      expect.objectContaining({ name: "" }),
      expect.objectContaining({ name: "Hosty", playerId: "p:1" })
    ]);
    expect(window.location.search).toBe("?name=");
    expect(window.history.length).toBe(before);
  });

  it("retains a multiplayer direct grant across multiplayer session updates", async () => {
    mountAt("?name=", true);
    await settle();
    const socket = latest();
    socket.emit(sessionMessage({ screen: mpCharSelect }));
    await settle();
    socket.emit(sessionMessage({ screen: mpCharSelect, directView: true }));
    await settle();
    socket.emit(sessionMessage());
    await settle();
    expect(socket.sentOfType("join")).toEqual([expect.objectContaining({ name: "Hosty", playerId: "p:1" })]);
    expect(app!.find('[data-testid="player-picker"]').exists()).toBe(false);
    expect(watchOnTheWire()).toBe(true);
    expect(window.location.search).toBe("?name=");
  });

  // A multiplayer roster with no host row is not proof that the session moved on under a stale
  // URL — far more often it is a roster that has not caught up with the lobby the host just entered. The empty
  // marker is the durable "I am the browser controlling the host", so a single host-less roster must not delete
  // it: deleting it cost the host player their own view for the rest of the session, recoverable only by knowing
  // to press "Control host". The retry costs nothing — on these screens the marker is already streaming the host.
  it("KEEPS the marker when a multiplayer roster has no host row, and takes the view when one appears", async () => {
    mountAt("?name=");
    await settle();
    const before = window.history.length;
    latest().emit(sessionMessage({ players: [SEAT_ROW] }));
    await settle();

    expect(latest().sentOfType("join")).toHaveLength(0);
    expect(window.location.search).toBe("?name="); // the marker survives a host-less roster
    expect(window.history.length).toBe(before);

    // …and it is still ARMED: the very next session that does carry a host row is acted on. A latch here would
    // have spent the one attempt on the incomplete roster.
    latest().emit(sessionMessage());
    await settle();
    const joins = latest().sentOfType("join");
    expect(joins).toHaveLength(1);
    expect(joins[0]).toMatchObject({ name: "Hosty", playerId: "p:1" });
  });

  it("reloads when Back leaves the host view", async () => {
    mountAt("?name=");
    await settle();
    latest().emit(sessionMessage());
    await settle();
    latest().emit(sessionMessage({ directView: true }));
    await settle();

    navigateTo("");
    expect(reloadPage).toHaveBeenCalledTimes(1);
  });

  for (const [label, screen] of [
    ["the main menu", mainMenu],
    ["a singleplayer character select", spCharSelect],
    ["a singleplayer run", spRun]
  ] as const) {
    for (const search of ["?name=Ann", ""]) {
      it(`${search || "no name"} on ${label} requests the host view`, async () => {
        mountAt(search);
        await settle();
        latest().emit(sessionMessage({ screen, players: [] }));
        await settle();
        expect(waitingTitle().exists()).toBe(false);
        expect(app!.find('[data-testid="player-picker"]').exists()).toBe(false);
        expect(latest().sentOfType("join")).toEqual([expect.objectContaining({ name: search ? "Ann" : "" })]);
        expect(watchOnTheWire()).toBe(true);
        expect(window.location.search).toBe(search);
      });
    }
  }

  // The waiting screen is the diag/e2e scripts' `mirror-status` element, exactly as the picker is: they wait for
  // that testid to disappear as the signal "this viewer now has a game", and a waiting viewer does not.
  it("carries data-testid=mirror-status like the picker it replaces", async () => {
    mountAt("?name=Ann");
    await settle();
    latest().emit(sessionMessage({ screen: { ...mainMenu, mirrorMode: "unsupported" }, players: [] }));
    await settle();

    const status = app!.find('[data-testid="mirror-status"]');
    expect(status.exists()).toBe(true);
    expect(status.classes()).toContain("mirror-host-waiting");
  });

  // The auto-join guard is a "not yet", never a "never": it sits ABOVE the one-shot latch, so the attempt is
  // still there to spend when the host reaches a screen that has seats.
  it.each([
    ["the main menu", mainMenu],
    ["an unclassified screen", { ...mainMenu, mirrorMode: "unsupported" }]
  ])("auto-joins exactly once when the host reaches multiplayer from %s", async (_label, screen) => {
    mountAt("?name=Ann");
    await settle();
    latest().emit(sessionMessage({ screen, players: [],
      hostAccess: { allowed: false, reason: "outside-multiplayer", generation: 0 } }));
    await settle();
    expect(latest().sentOfType("join")).toHaveLength(0);
    expect(waitingTitle().exists()).toBe(screen.mirrorMode === "unsupported");

    latest().emit(sessionMessage({ screen: mpCharSelect }));
    await settle();
    expect(latest().sentOfType("join")).toEqual([expect.objectContaining({ name: "Ann" })]);
    // The join is in flight, so the lifecycle word owns the screen again — the waiting copy would hide the fact
    // that something IS happening.
    expect(waitingTitle().exists()).toBe(false);

    // Further sessions on the same screen add nothing: one attempt, spent once it could succeed.
    latest().emit(sessionMessage({ screen: mpCharSelect }));
    latest().emit(sessionMessage({ screen: mpCharSelect }));
    await settle();
    expect(latest().sentOfType("join")).toHaveLength(1);
  });

  // An unclassified screen still offers the host marker as a way out of seat intent.
  it("control host swaps the seat name for the empty marker and reloads", async () => {
    mountAt("?name=Ann");
    await settle();
    latest().emit(sessionMessage({ screen: { ...mainMenu, mirrorMode: "unsupported" }, players: [] }));
    await settle();

    const before = window.history.length;
    await app!.find('[data-testid="control-host"]').trigger("click");

    expect(window.location.search).toBe("?name=");
    expect(window.history.length).toBe(before + 1);
    expect(reloadPage).toHaveBeenCalledTimes(1);
  });

  // URL seat intent written by a join also applies to a subsequent unclassified screen.
  it("a viewer that lost the run waits on an unclassified host screen", async () => {
    vi.useFakeTimers({ toFake: ["setTimeout", "clearTimeout"] });
    mountAt(""); // no param at load: the marker below is written by the JOIN, not by the URL we arrived on
    await settle();
    latest().emit(sessionMessage());
    await settle();
    await rows()[1].trigger("click"); // the seat row
    expect(window.location.search).toBe("?name=Alice");
    await settle();
    latest().emit(sessionMessage({ headlessMirrorPort: 14000 }));
    await settle();
    expect(window.location.search).toBe("?name=Alice");

    latest().close(); // the headless serving the seat exits — the run is over
    await settle();
    vi.advanceTimersByTime(RECONNECT_BASE_DELAY_MS);
    await settle();
    latest().emit(sessionMessage({ screen: { ...mainMenu, mirrorMode: "unsupported" }, players: [] }));
    await settle();

    expect(waitingTitle().text()).toBe("Waiting for host to start game");
    expect(app!.find('[data-testid="mirror-host-waiting-sub"]').text()).toBe(
      "You'll join as Alice when the host starts a game."
    );
    expect(watchOnTheWire()).toBe(false);
  });

  it("an EMPTY ?name= keeps requesting the main menu while access is denied", async () => {
    mountAt("?name=");
    await settle();
    latest().emit(sessionMessage({ screen: mainMenu, players: [],
      hostAccess: { allowed: false, reason: "outside-multiplayer", generation: 1 } }));
    await settle();
    expect(watchOnTheWire()).toBe(true);
    expect(latest().sentOfType("join")).toHaveLength(0);
    expect(waitingTitle().exists()).toBe(false);
    expect(app!.get('[data-testid="host-access-notice"]').text()).toContain(
      "Access resumes automatically when the host returns to a screen they've shared."
    );
    expect(window.location.search).toBe("?name=");
  });

  // The host's join code lists its other addresses after `#a=`, for the app. A browser that scans it gets this
  // page with the fragment, which nothing here reads.
  it("starts the same with the join link's address list", async () => {
    const started = async (url: string) => {
      MockWebSocket.instances = [];
      mountAt(url);
      await settle();
      latest().emit(sessionMessage());
      await settle();
      const seen = { sockets: MockWebSocket.instances.map((ws) => ws.url), page: app!.html() };
      app!.unmount();
      app = null;
      return seen;
    };

    const plain = await started("");
    const listed = await started("#a=10.0.0.3,172.16.0.4");

    expect(listed).toEqual(plain);
  });

  it("keeps working after the address list in its own URL changes", async () => {
    mountAt("#a=10.0.0.3");
    await settle();
    latest().emit(sessionMessage());
    await settle();
    await rows()[1].trigger("click");
    await settle();
    latest().emit(sessionMessage({ headlessMirrorPort: 14000 }));
    await settle();
    expect(window.location.search + window.location.hash).toBe("?name=Alice#a=10.0.0.3");
    const sockets = MockWebSocket.instances.length;
    // A real WebSocket refuses a URL with a fragment.
    for (const ws of MockWebSocket.instances) expect(new URL(ws.url).hash).toBe("");

    // A real fragment navigation, which fires popstate as a browser does.
    const popped = new Promise((resolve) => window.addEventListener("popstate", resolve, { once: true }));
    window.location.hash = "a=172.16.0.4";
    await popped;
    await settle();

    expect(reloadPage).not.toHaveBeenCalled();
    expect(MockWebSocket.instances).toHaveLength(sockets);
    expect(latest().readyState).toBe(MockWebSocket.OPEN);

    // Back off the seat still reloads, with the list still there.
    navigateTo("#a=10.0.0.3");
    expect(reloadPage).toHaveBeenCalledTimes(1);
  });

  // The listener is per-app: an unmounted mirror must not keep reloading the page from under whatever mounted next.
  it("stops listening for popstate after unmount", async () => {
    mountAt("?name=Alice");
    await settle();
    app!.unmount();
    app = null;

    navigateTo("");
    expect(reloadPage).not.toHaveBeenCalled();
  });
});
