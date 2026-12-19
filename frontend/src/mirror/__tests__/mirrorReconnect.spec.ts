import { mount } from "@vue/test-utils";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { nextTick } from "vue";

import MirrorApp from "@/mirror/MirrorApp.vue";
import { connectMirrorClient, WAKE_PING_TIMEOUT_MS } from "@/mirror/mirrorClient";
import {
  findAutoRejoinSeat,
  nextReconnectDelayMs,
  reconnectStateAfterDrop,
  reconnectStateAfterReconnect,
  reconnectStateAfterViewRestored,
  rejoinSeatIsBlocked,
  steadyReconnectState,
  RECONNECT_BASE_DELAY_MS,
  RECONNECT_ESCALATE_AFTER_ATTEMPTS,
  RECONNECT_MAX_DELAY_MS,
  type ReconnectState
} from "@/mirror/reconnectPolicy";
import { HEADLESS_HOST_DISCONNECTED_REASON, RUN_FINISHED_REASON, type BrowserPlayerOption } from "@/protocol/browserEnvelope";

// Web half. A viewer's game view is served by a disposable HEADLESS instance; when that instance's own
// connection to the host game dies for good it now EXITS, after a last-gasp `server-reload` carrying
// HEADLESS_HOST_DISCONNECTED_REASON. The browser must NOT treat that as "the server is coming back, reload the
// page" (the port is going away) — it falls back to the original host and reconnects with the same backoff ladder
// the native client uses, so the seat is reclaimed automatically.
//
// NOTE the escalated "Lost the game connection — the host must reload the saved run" notice is GONE (it was wrong
// far more often than right: most escalations healed on their own). The PHASE machine below is unchanged, but no
// phase renders copy — a `lost` viewer sees the same "Reconnecting…" + spinner a `reconnecting` one does.
// Native twins: ConnectionCoordinator.OnSocketServerReload / ScheduleReconnect / TeardownAndReconnect.

class MockWebSocket extends EventTarget {
  static OPEN = 1;
  static instances: MockWebSocket[] = [];
  // When false a new socket ERRORS instead of opening — a host that is genuinely gone (connection refused),
  // which is what the attempt ladder is counting.
  static autoOpen = true;
  readyState = MockWebSocket.OPEN;
  sent: unknown[] = [];
  url: string;

  constructor(url: string) {
    super();
    this.url = url;
    MockWebSocket.instances.push(this);
    const opens = MockWebSocket.autoOpen;
    queueMicrotask(() => {
      if (opens) {
        this.dispatchEvent(new Event("open"));
        return;
      }
      this.readyState = 3;
      this.dispatchEvent(new Event("error"));
    });
  }

  send(data: string) {
    this.sent.push(JSON.parse(data));
  }

  // Faithful to the real WebSocket: closing an already-closed socket fires nothing. (The app closes every past
  // client on each reconnect, so a re-dispatching mock would invent extra drops.)
  close() {
    if (this.readyState === 3) {
      return;
    }
    this.readyState = 3;
    this.dispatchEvent(new Event("close"));
  }

  emit(data: unknown) {
    this.dispatchEvent(new MessageEvent("message", { data: JSON.stringify(data) }));
  }

  sentOfType(type: string): Record<string, unknown>[] {
    return this.sent.filter((m): m is Record<string, unknown> => (m as { type?: unknown }).type === type);
  }
}

function connect(options: { onHostGone?: (reason: string) => void; reloadOnServerReload?: () => void; onChange?: () => void } = {}) {
  MockWebSocket.instances = [];
  const client = connectMirrorClient({
    ...options,
    WebSocketCtor: MockWebSocket as unknown as typeof WebSocket,
    location: { href: "http://localhost/", protocol: "http:" }
  });
  return { client, socket: MockWebSocket.instances[0] };
}

function seat(over: Partial<BrowserPlayerOption> = {}): BrowserPlayerOption {
  return {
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
    characterId: null,
    ...over
  };
}

describe("mirror client — headless host-gone envelope", () => {
  afterEach(() => vi.useRealTimers());

  it("routes the headless last gasp to onHostGone instead of reloading the page", () => {
    vi.useFakeTimers();
    const onHostGone = vi.fn();
    const reloadOnServerReload = vi.fn();
    const { client, socket } = connect({ onHostGone, reloadOnServerReload });

    socket.emit({
      type: "server-reload",
      requestId: "server-reload",
      reason: HEADLESS_HOST_DISCONNECTED_REASON
    });
    vi.advanceTimersByTime(500);

    expect(onHostGone).toHaveBeenCalledWith(HEADLESS_HOST_DISCONNECTED_REASON);
    expect(reloadOnServerReload).not.toHaveBeenCalled();
    expect(client.status).toBe("disconnected");
  });

  it("announces a completed run before publishing the disconnected status, without reloading", () => {
    vi.useFakeTimers();
    const order: string[] = [];
    const reloadOnServerReload = vi.fn();
    const { client, socket } = connect({
      onHostGone: (reason) => order.push(reason),
      onChange: () => order.push("change"),
      reloadOnServerReload
    });
    socket.emit({ type: "server-reload", reason: RUN_FINISHED_REASON });
    vi.advanceTimersByTime(500);
    expect(order).toEqual([RUN_FINISHED_REASON, "change"]);
    expect(client.status).toBe("disconnected");
    expect(reloadOnServerReload).not.toHaveBeenCalled();
  });

  it("still reloads for an ordinary server-reload (the hot-reload path is unchanged)", () => {
    vi.useFakeTimers();
    const onHostGone = vi.fn();
    const reloadOnServerReload = vi.fn();
    const { socket } = connect({ onHostGone, reloadOnServerReload });

    socket.emit({ type: "server-reload", requestId: "server-reload", reason: "server-reload" });
    vi.advanceTimersByTime(500);

    expect(reloadOnServerReload).toHaveBeenCalledTimes(1);
    expect(onHostGone).not.toHaveBeenCalled();
  });

  it("falls back to the reload when no onHostGone handler is wired (older consumer)", () => {
    vi.useFakeTimers();
    const reloadOnServerReload = vi.fn();
    const { socket } = connect({ reloadOnServerReload });

    socket.emit({ type: "server-reload", reason: HEADLESS_HOST_DISCONNECTED_REASON });
    vi.advanceTimersByTime(500);

    expect(reloadOnServerReload).toHaveBeenCalledTimes(1);
  });
});

describe("reconnect backoff ladder", () => {
  it("doubles up to the cap (1s → 2s → 4s → 8s → 10s), matching the native client", () => {
    let delay = RECONNECT_BASE_DELAY_MS;
    const ladder = [delay];
    for (let i = 0; i < 5; i++) {
      delay = nextReconnectDelayMs(delay);
      ladder.push(delay);
    }
    expect(ladder).toEqual([1000, 2000, 4000, 8000, 10000, 10000]);
    expect(RECONNECT_MAX_DELAY_MS).toBe(10000);
  });

  it("normalizes a nonsense previous delay back to the base step", () => {
    expect(nextReconnectDelayMs(0)).toBe(RECONNECT_BASE_DELAY_MS * 2);
    expect(nextReconnectDelayMs(Number.NaN)).toBe(RECONNECT_BASE_DELAY_MS * 2);
    expect(nextReconnectDelayMs(-5)).toBe(RECONNECT_BASE_DELAY_MS * 2);
  });
});

describe("auto-rejoin seat selection", () => {
  it("matches the remembered seat by playerId and requires it to be ready", () => {
    const players = [seat(), seat({ playerId: "p:1002", name: "Bob", netId: 1002 })];
    expect(findAutoRejoinSeat(players, { name: "whatever", playerId: "p:1003" })?.playerId).toBe("p:1003");
    // The label is NOT the key: an unnamed saved seat renders as a synthesized "Player 1003".
    expect(findAutoRejoinSeat(players, { name: "Player 1003", playerId: "p:1003" })?.name).toBe("Alice");
  });

  it("does not rejoin a seat the host has disabled (this is the mid-run state)", () => {
    const offline = [seat({ seatStatus: "offline", seatStatusReason: "Disconnected — the host must reload the saved run to let this seat rejoin" })];
    expect(findAutoRejoinSeat(offline, { name: "Alice", playerId: "p:1003" })).toBeNull();
    const stuck = [seat({ seatStatus: "stuck", seatStatusReason: "Cannot rejoin — host must restart the game" })];
    expect(findAutoRejoinSeat(stuck, { name: "Alice", playerId: "p:1003" })).toBeNull();
  });

  it("falls back to a name match for a `?name=` join, but only on a real mirror seat", () => {
    expect(findAutoRejoinSeat([seat()], { name: "Alice" })?.playerId).toBe("p:1003");
    expect(findAutoRejoinSeat([seat({ isMirrorSeat: false })], { name: "Alice" })).toBeNull();
  });

  it("never auto-claims the host row, and is a no-op with nothing remembered", () => {
    const host = [seat({ playerId: "p:1", name: "Hosty", isHost: true, netId: 1, isMirrorSeat: false })];
    expect(findAutoRejoinSeat(host, { name: "Hosty", playerId: "p:1" })).toBeNull();
    expect(findAutoRejoinSeat([seat()], null)).toBeNull();
  });

});

describe("rejoin seat blocked (escalation rule b input)", () => {
  it("is true for the two statuses the host refuses", () => {
    const target = { name: "Alice", playerId: "p:1003" };
    expect(rejoinSeatIsBlocked([seat({ seatStatus: "offline" })], target)).toBe(true);
    expect(rejoinSeatIsBlocked([seat({ seatStatus: "stuck" })], target)).toBe(true);
  });

  it("is false for a seat we can actually have back", () => {
    expect(rejoinSeatIsBlocked([seat()], { name: "Alice", playerId: "p:1003" })).toBe(false);
  });

  it("is false when the seat is simply not on this roster (a guess is not a diagnosis)", () => {
    expect(rejoinSeatIsBlocked([seat({ playerId: "p:1002", netId: 1002 })], { name: "x", playerId: "p:1003" }))
      .toBe(false);
    expect(rejoinSeatIsBlocked([], { name: "Alice", playerId: "p:1003" })).toBe(false);
    expect(rejoinSeatIsBlocked([seat()], null)).toBe(false);
  });

  it("never reads a status off the HOST row (meaningless there), and matches names like the rejoin does", () => {
    const host = [seat({ playerId: "p:1", name: "Hosty", isHost: true, netId: 1, seatStatus: "offline" })];
    expect(rejoinSeatIsBlocked(host, { name: "Hosty", playerId: "p:1" })).toBe(false);
    // `?name=` join (no playerId): the same mirror-seat-only name fallback findAutoRejoinSeat uses.
    expect(rejoinSeatIsBlocked([seat({ seatStatus: "offline" })], { name: "Alice" })).toBe(true);
    expect(rejoinSeatIsBlocked([seat({ seatStatus: "offline", isMirrorSeat: false })], { name: "Alice" }))
      .toBe(false);
  });
});

// The drop PHASE. Before this, every drop (including a 1s singleplayer blip) painted the full "the
// host must reload the saved run" guidance, and nothing ever took it back down.
describe("reconnect phase state machine", () => {
  const drop = (state: ReconnectState, hadView = true) => reconnectStateAfterDrop(state, hadView);

  it("starts steady and silent", () => {
    expect(steadyReconnectState()).toEqual({ phase: "steady", failedAttempts: 0, hadView: false });
  });

  it("treats the FIRST drop as transient: reconnecting, zero attempts", () => {
    const state = drop(steadyReconnectState());
    expect(state.phase).toBe("reconnecting");
    expect(state.failedAttempts).toBe(0);
  });

  it("counts the retries and escalates on the third failure (rule a)", () => {
    let state = drop(steadyReconnectState()); // the original loss
    const phases: string[] = [];
    for (let i = 0; i < RECONNECT_ESCALATE_AFTER_ATTEMPTS; i++) {
      state = drop(state); // one reconnect attempt that failed
      phases.push(state.phase);
    }
    expect(phases).toEqual(["reconnecting", "reconnecting", "lost"]);
    expect(state.failedAttempts).toBe(RECONNECT_ESCALATE_AFTER_ATTEMPTS);
  });

  it("never escalates for a device that never had a view (it has nothing to 'rejoin')", () => {
    let state = drop(steadyReconnectState(), false);
    for (let i = 0; i < 6; i++) {
      state = drop(state, false);
    }
    expect(state.phase).toBe("reconnecting");
  });

  it("remembers `hadView` across the chain (the app clears joined/directView on the first drop)", () => {
    let state = drop(steadyReconnectState(), true);
    for (let i = 0; i < RECONNECT_ESCALATE_AFTER_ATTEMPTS; i++) {
      state = drop(state, false); // every later call reports "no view" — the flag must survive
    }
    expect(state.phase).toBe("lost");
  });

  it("stays lost across further drops", () => {
    let state = drop(steadyReconnectState());
    for (let i = 0; i < RECONNECT_ESCALATE_AFTER_ATTEMPTS + 2; i++) {
      state = drop(state);
    }
    expect(state.phase).toBe("lost");
  });

  it("escalates at once when a SUCCESSFUL reconnect finds the seat refused (rule b)", () => {
    const reconnecting = drop(steadyReconnectState());
    const state = reconnectStateAfterReconnect(reconnecting, true);
    expect(state.phase).toBe("lost");
    // No attempt ladder needed: this is knowable from the roster the moment the socket is back.
    expect(state.failedAttempts).toBe(0);
  });

  it("stays quiet when the reconnect finds the seat ready, or the viewer never had one", () => {
    const reconnecting = drop(steadyReconnectState());
    expect(reconnectStateAfterReconnect(reconnecting, false)).toBe(reconnecting);
    const noView = drop(steadyReconnectState(), false);
    expect(reconnectStateAfterReconnect(noView, true).phase).toBe("reconnecting");
    // A steady viewer's blocked seat is the picker's own business (disabled row + the server's reason).
    expect(reconnectStateAfterReconnect(steadyReconnectState(), true).phase).toBe("steady");
  });

  it("clears phase and counter when a view is restored", () => {
    let state = drop(steadyReconnectState());
    for (let i = 0; i < RECONNECT_ESCALATE_AFTER_ATTEMPTS; i++) {
      state = drop(state);
    }
    expect(state.phase).toBe("lost");
    const restored = reconnectStateAfterViewRestored();
    expect(restored).toEqual(steadyReconnectState());
    // …and the next blip starts the ladder from scratch rather than re-escalating instantly.
    expect(drop(restored).phase).toBe("reconnecting");
  });
});

// The WIRING, driven through the real component: a drop drill on a mounted MirrorApp with a fake socket. The pure
// rules above can't catch the two defects that actually bit users — the message being written on every drop, and
// nothing ever clearing it — because both live in the app's callbacks, not in the policy.
describe("MirrorApp drop drills", () => {
  const ANDROID_UA =
    "Mozilla/5.0 (Linux; Android 14; Pixel 7) AppleWebKit/537.36 Chrome/126 Mobile Safari/537.36";
  let realWebSocket: unknown;
  let app: ReturnType<typeof mount> | null = null;

  // The socket "open"/"error" events ride a microtask, so only the TIMER apis are faked (a faked queueMicrotask
  // would deadlock the settle helper below).
  const settle = async () => {
    await Promise.resolve();
    await Promise.resolve();
    await nextTick();
  };

  function sessionMessage(over: Record<string, unknown> = {}, seatStatus: "ready" | "offline" | "stuck" | "finished" = "ready") {
    return {
      type: "session",
      session: { name: null, status: "unassigned", joined: false, playerId: null, connectionCount: 0 },
      players: [
        { playerId: "p:1", name: "Hosty", isHost: true, isRunPlayer: true, connectionCount: 1, disconnected: false, isLocal: false, netId: null, isMirrorSeat: false, seatStatus: "ready", seatStatusReason: null, characterId: null },
        {
          playerId: "p:1003",
          name: "Alice",
          isHost: false,
          isRunPlayer: true,
          connectionCount: 0,
          disconnected: false,
          isLocal: false,
          netId: 1003,
          isMirrorSeat: true,
          seatStatus,
          seatStatusReason: seatStatus === "ready" ? null : "Disconnected — the host must reload the saved run",
          characterId: null
        }
      ],
      screen: { kind: "run", type: "Run", title: "Run", mirrorMode: "mp-run" },
      hostName: "host",
      hostAccess: { allowed: true, reason: "allowed", generation: 0 },
      scrollAction: true,      ...over
    };
  }

  const latest = () => MockWebSocket.instances[MockWebSocket.instances.length - 1];
  const heading = () => app!.find("h1").text();
  const notice = () => app!.find('[data-testid="mirror-join-message"]');
  const spinner = () => app!.find('[data-testid="mirror-spinner"]');

  /** Mount → connect → session → tap Alice → host redirects us to our own headless. Ends JOINED, no frames yet. */
  async function joinASeat(openView = true) {
    app = mount(MirrorApp);
    await settle();
    latest().emit(sessionMessage());
    await settle();
    // Steady picker: no heading at all and no spinner. (The game's own screen name was dropped from a
    // steady picker — the <h1> is now reserved for the lifecycle words asserted below.)
    expect(app.find("h1").exists()).toBe(false);
    expect(spinner().exists()).toBe(false);
    expect(app.find('[data-testid="android-install-hint"]').exists()).toBe(false);

    const rows = app.findAll('[data-testid="player-picker"] button');
    await rows[1].trigger("click");
    await settle();
    expect(heading()).toBe("Joining…");

    MockWebSocket.autoOpen = openView;
    latest().emit(sessionMessage({ headlessMirrorPort: 14000, connectionAttemptId: "attempt-1" }));
    await settle();
    if (!openView) return;
    // Redirected to our own headless: the join is over ("Joining…" must not stick), the frames are what's left.
    expect(heading()).toBe("Loading…");
    expect(spinner().exists()).toBe(true);
    expect(notice().exists()).toBe(false);
    // …and no roster is offered while we wait: we already hold the seat, so a row here could only double-join.
    expect(app!.find('[data-testid="player-picker"]').exists()).toBe(false);
  }

  beforeEach(() => {
    // A confirmed join stamps `?name=` on the page URL (+ sessionStorage) so a reload auto-joins — which would
    // make the NEXT drill auto-join before it ever reaches its picker. Start every one from a clean address bar.
    window.history.replaceState(null, "", "/");
    globalThis.sessionStorage?.clear();
    MockWebSocket.instances = [];
    MockWebSocket.autoOpen = true;
    realWebSocket = globalThis.WebSocket;
    (globalThis as unknown as { WebSocket: unknown }).WebSocket = MockWebSocket;
    Object.defineProperty(navigator, "userAgent", { value: ANDROID_UA, configurable: true });
    vi.useFakeTimers({ toFake: ["setTimeout", "clearTimeout"] });
  });

  afterEach(() => {
    app?.unmount();
    app = null;
    vi.useRealTimers();
    (globalThis as unknown as { WebSocket: unknown }).WebSocket = realWebSocket;
    Reflect.deleteProperty(navigator, "userAgent");
  });

  it("shows Connecting… before the first socket opens", async () => {
    MockWebSocket.autoOpen = false; // hold the socket in its pre-open state
    app = mount(MirrorApp);
    expect(heading()).toBe("Connecting…");
    expect(spinner().exists()).toBe(true);
    expect(notice().exists()).toBe(false);
  });

  // THE regression: a transient blip used to paint "Lost the game connection — the host must reload the saved
  // run" and then leave it there forever, even though the seat came back on its own a second later.
  it("a transient blip shows ONLY Reconnecting…, then heals with no leftover copy", async () => {
    await joinASeat();

    latest().close(); // the headless serving our view goes away for a moment
    await settle();
    expect(MockWebSocket.instances[0].sentOfType("client-view-error")).toEqual([
      expect.objectContaining({ attemptId: "attempt-1", code: "browser-transport-lost" })
    ]);
    expect(heading()).toBe("Reconnecting…");
    expect(spinner().exists()).toBe(true);
    expect(notice().exists()).toBe(false);

    vi.advanceTimersByTime(RECONNECT_BASE_DELAY_MS); // the first ladder step reaches a healthy host
    await settle();
    latest().emit(sessionMessage()); // our seat is ready again → auto-rejoin, no tap
    await settle();
    expect(heading()).toBe("Joining…");
    expect(latest().sentOfType("join")).toHaveLength(1);

    latest().emit(sessionMessage({ headlessMirrorPort: 14001 }));
    await settle();
    expect(heading()).toBe("Loading…");
    expect(notice().exists()).toBe(false); // nothing scary was ever shown, and nothing lingers
  });

  it.each(["mp-character-select", "mp-load-game"])("waits calmly after a completed run and lets the viewer pick again in %s", async (mirrorMode) => {
    await joinASeat();
    const host = MockWebSocket.instances[0];
    const seatView = latest();
    expect(window.location.search).toBe("?name=Alice");

    const expectWaiting = () => {
      expect(heading()).toBe("Run complete. Waiting for the host to start the next run.");
      expect(spinner().exists()).toBe(false);
      expect(notice().exists()).toBe(false);
      expect(app!.find('[data-testid="host-access-notice"]').exists()).toBe(false);
      expect(app!.find('[data-testid="player-picker"]').exists()).toBe(false);
    };

    seatView.emit({ type: "server-reload", reason: RUN_FINISHED_REASON });
    seatView.close();
    await settle();
    expect(host.sentOfType("client-view-error")).toHaveLength(0);
    expect(window.location.search).toBe("");
    expectWaiting();

    vi.advanceTimersByTime(RECONNECT_BASE_DELAY_MS);
    await settle();
    const newHost = latest();
    expect(newHost).not.toBe(seatView);
    newHost.emit(sessionMessage({}, "finished"));
    await settle();
    expectWaiting();

    // The host can spend time on a private or shared main menu between runs.
    for (const allowed of [false, true]) {
      newHost.emit(sessionMessage({
        screen: { kind: "menu", type: "MainMenu", title: "Main Menu", mirrorMode: "main-menu" },
        hostAccess: { allowed, reason: allowed ? "allowed" : "menu-open", generation: allowed ? 2 : 1 }
      }));
      await settle();
      expectWaiting();
      expect(newHost.sentOfType("watch").some((message) => message.on)).toBe(false);
      expect(newHost.sentOfType("join")).toHaveLength(0);
    }

    newHost.emit(sessionMessage({ screen: { kind: "lobby", type: "Lobby", title: "Lobby", mirrorMode } }));
    await settle();
    expect(newHost.sentOfType("join")).toHaveLength(0);
    expect(app!.find("h1").exists()).toBe(false);
    expect(spinner().exists()).toBe(false);
    const row = app!.findAll('[data-testid="player-picker"] button')[1];
    expect(row.attributes("disabled")).toBeUndefined();
    if (mirrorMode === "mp-character-select") {
      expect((app!.get('[data-testid="join-name-input"]').element as HTMLInputElement).value).toBe("Alice");
    }
    await row.trigger("click");
    expect(newHost.sentOfType("join")).toEqual([
      expect.objectContaining({ name: "Alice", playerId: "p:1003" })
    ]);
  });

  it("recognizes a finished seat from the host roster when the reload envelope was missed", async () => {
    await joinASeat();
    latest().close();
    await settle();
    vi.advanceTimersByTime(RECONNECT_BASE_DELAY_MS);
    await settle();
    const host = latest();
    host.emit(sessionMessage({}, "finished"));
    await settle();
    expect(heading()).toBe("Run complete. Waiting for the host to start the next run.");
    expect(spinner().exists()).toBe(false);
    expect(window.location.search).toBe("");
    host.emit(sessionMessage({ screen: { kind: "lobby", type: "Lobby", title: "Lobby", mirrorMode: "mp-character-select" } }));
    await settle();
    expect(host.sentOfType("join")).toHaveLength(0);
    expect(app!.find('[data-testid="player-picker"]').exists()).toBe(true);
  });

  it("retires the view when the owning host publishes a finished seat before the view socket closes", async () => {
    await joinASeat();
    const host = MockWebSocket.instances[0];
    host.emit(sessionMessage({}, "finished"));
    latest().close();
    await settle();
    expect(host.sentOfType("client-view-error")).toHaveLength(0);
    expect(heading()).toBe("Run complete. Waiting for the host to start the next run.");
    expect(window.location.search).toBe("");

    vi.advanceTimersByTime(RECONNECT_BASE_DELAY_MS);
    await settle();
    expect(MockWebSocket.instances).toHaveLength(3);
    latest().close();
    await settle();
    expect(heading()).toBe("Run complete. Waiting for the host to start the next run.");
    expect(spinner().exists()).toBe(false);
  });

  it.each(["mp-character-select", "mp-load-game"])("learns run completion from the owning host on its main menu before %s", async (mirrorMode) => {
    await joinASeat();
    const host = MockWebSocket.instances[0];
    const seatView = latest();
    const menu = (allowed: boolean) => sessionMessage({
      players: [],
      screen: { kind: "menu", type: "MainMenu", title: "Main Menu", mirrorMode: "main-menu" },
      hostAccess: { allowed, reason: allowed ? "allowed" : "menu-open", generation: allowed ? 2 : 1 }
    });
    const expectWaiting = () => {
      expect(heading()).toBe("Run complete. Waiting for the host to start the next run.");
      expect(spinner().exists()).toBe(false);
      expect(app!.find('[data-testid="host-access-notice"]').exists()).toBe(false);
      expect(app!.find('[data-testid="player-picker"]').exists()).toBe(false);
      expect(window.location.search).toBe("");
    };

    host.emit(menu(false));
    host.emit({ type: "seat-notice", cause: "run-finished" });
    expect(seatView.readyState).toBe(3); // the seat view is retired without any server-reload
    seatView.close();
    await settle();
    expectWaiting();
    expect(host.sentOfType("client-view-error")).toHaveLength(0);
    expect(host.sentOfType("watch").some(message => message.on)).toBe(false);
    host.emit(menu(true));
    await settle();
    expectWaiting();
    expect(host.sentOfType("join")).toHaveLength(1); // the original join

    vi.advanceTimersByTime(RECONNECT_BASE_DELAY_MS);
    await settle();
    const newHost = latest();
    expect(newHost).not.toBe(host);
    expect(newHost).not.toBe(seatView);
    expect(newHost.url).toContain("watch=0");
    for (const allowed of [false, true]) {
      newHost.emit(menu(allowed));
      await settle();
      expectWaiting();
      expect(newHost.sentOfType("watch").some(message => message.on)).toBe(false);
      expect(newHost.sentOfType("join")).toHaveLength(0);
    }

    newHost.emit(sessionMessage({ screen: { kind: "lobby", type: "Lobby", title: "Lobby", mirrorMode } }));
    await settle();
    expect(newHost.sentOfType("join")).toHaveLength(0);
    expect(app!.find('[data-testid="player-picker"]').exists()).toBe(true);
    expect(app!.find("h1").exists()).toBe(false);
  });

  it("cancels a held seat retry when the owning host announces completion", async () => {
    await joinASeat(false);
    const host = MockWebSocket.instances[0];
    expect(heading()).toBe("Reconnecting…");
    expect(host.sentOfType("client-view-error")).toHaveLength(0);

    host.emit({ type: "seat-notice", cause: "run-finished" });
    await settle();
    expect(heading()).toBe("Run complete. Waiting for the host to start the next run.");
    expect(spinner().exists()).toBe(false);

    MockWebSocket.autoOpen = true;
    vi.advanceTimersByTime(RECONNECT_MAX_DELAY_MS);
    await settle();
    const newHost = latest();
    expect(MockWebSocket.instances).toHaveLength(3);
    expect(newHost.url).toBe(host.url);
    expect(host.sentOfType("client-view-error")).toHaveLength(0);
    expect(heading()).toBe("Run complete. Waiting for the host to start the next run.");
  });

  it("accepts owning host completion even after the view has already dropped", async () => {
    await joinASeat();
    const host = MockWebSocket.instances[0];
    latest().close();
    await settle();
    expect(heading()).toBe("Reconnecting…");
    host.emit({ type: "seat-notice", cause: "run-finished" });
    await settle();
    expect(heading()).toBe("Run complete. Waiting for the host to start the next run.");
    expect(spinner().exists()).toBe(false);
    expect(window.location.search).toBe("");
  });

  it("waits for the next lobby when opening a named link to a finished seat", async () => {
    window.history.replaceState(null, "", "/?name=Alice");
    app = mount(MirrorApp);
    await settle();
    latest().emit(sessionMessage({}, "finished"));
    await settle();
    expect(latest().sentOfType("join")).toHaveLength(0);
    expect(heading()).toBe("Run complete. Waiting for the host to start the next run.");
    expect(window.location.search).toBe("");
    latest().emit(sessionMessage({ screen: { kind: "lobby", type: "Lobby", title: "Lobby", mirrorMode: "mp-character-select" } }));
    await settle();
    expect(latest().sentOfType("join")).toHaveLength(0);
    expect((app!.get('[data-testid="join-name-input"]').element as HTMLInputElement).value).toBe("Alice");
  });

  it("automatically reclaims the seat after resume even when the old socket never fires close", async () => {
    await joinASeat();
    const deadSeat = latest();
    const previous = MockWebSocket.instances.map(socket => ({ socket, close: socket.close.bind(socket) }));
    // Both the host and view transport went stale while locked, and neither will deliver onclose.
    for (const { socket } of previous) socket.close = () => { socket.readyState = 3; };
    try {
      window.dispatchEvent(new Event("pageshow"));
      for (const { socket } of previous) expect(socket.sentOfType("ping")).toHaveLength(1);
      vi.advanceTimersByTime(WAKE_PING_TIMEOUT_MS);
      await settle();
      for (const { socket } of previous) expect(socket.readyState).toBe(3);
      expect(heading()).toBe("Reconnecting…");

      vi.advanceTimersByTime(RECONNECT_BASE_DELAY_MS);
      await settle();
      expect(latest()).not.toBe(deadSeat);
      latest().emit(sessionMessage());
      await settle();
      expect(latest().sentOfType("join")).toEqual([
        expect.objectContaining({ name: "Alice", playerId: "p:1003" })
      ]);
      latest().emit(sessionMessage({ headlessMirrorPort: 14000 }));
      await settle();
      expect(heading()).toBe("Loading…");
      expect(notice().exists()).toBe(false);
    } finally {
      for (const { socket, close } of previous) socket.close = close;
    }
  });

  it("rejoins when only the owning host socket goes stale without retiring its replacement twice", async () => {
    await joinASeat();
    const oldHost = MockWebSocket.instances[0];
    const healthyView = latest();
    window.dispatchEvent(new Event("pageshow"));
    healthyView.emit({ type: "pong", t0: healthyView.sentOfType("ping")[0].t0 });
    vi.advanceTimersByTime(WAKE_PING_TIMEOUT_MS - 1);
    expect(healthyView.readyState).toBe(MockWebSocket.OPEN);
    vi.advanceTimersByTime(1);
    await settle();
    expect(oldHost.readyState).toBe(3);
    expect(healthyView.readyState).toBe(3);
    expect(heading()).toBe("Reconnecting…");

    vi.advanceTimersByTime(RECONNECT_BASE_DELAY_MS);
    await settle();
    expect(healthyView.readyState).toBe(3);
    expect(MockWebSocket.instances).toHaveLength(3);
    const newHost = latest();
    newHost.emit(sessionMessage());
    await settle();
    expect(newHost.sentOfType("join")).toEqual([
      expect.objectContaining({ name: "Alice", playerId: "p:1003" })
    ]);
    newHost.emit(sessionMessage({ headlessMirrorPort: 14000 }));
    await settle();
    const newView = latest();
    expect(MockWebSocket.instances).toHaveLength(4);

    // Synchronous close during teardown and late callbacks from the retired pair must not create another retry.
    oldHost.dispatchEvent(new Event("close"));
    healthyView.dispatchEvent(new Event("close"));
    vi.advanceTimersByTime(RECONNECT_MAX_DELAY_MS);
    await settle();
    expect(MockWebSocket.instances).toHaveLength(4);
    expect(latest()).toBe(newView);
    expect(newHost.readyState).toBe(MockWebSocket.OPEN);
    expect(heading()).toBe("Loading…");
  });

  it("stays on the plain Reconnecting… state however long the retries keep failing (rule a)", async () => {
    await joinASeat();

    MockWebSocket.autoOpen = false; // the host game is really gone
    latest().close();
    await settle();
    expect(notice().exists()).toBe(false);

    // 1s → 2s → 4s: three failed attempts, ~7s of trying — which escalates the PHASE to `lost`.
    for (const step of [1000, 2000, 4000]) {
      vi.advanceTimersByTime(step);
      await settle();
    }
    // THE CHANGE: an escalated phase says nothing extra. It used to paint "the host must reload the saved run",
    // which was usually a lie — the ladder below recovers on its own, with no host action at all.
    expect(notice().exists()).toBe(false);
    expect(heading()).toBe("Reconnecting…"); // still trying, and still saying only that
    expect(spinner().exists()).toBe(true);

    // The host comes back and reloads the run: the seat is offered again and the guidance must come down.
    MockWebSocket.autoOpen = true;
    vi.advanceTimersByTime(8000);
    await settle();
    latest().emit(sessionMessage());
    await settle();
    latest().emit(sessionMessage({ headlessMirrorPort: 14002 }));
    await settle();
    expect(heading()).toBe("Loading…");
    expect(notice().exists()).toBe(false);
  });

  it("says nothing extra when the reconnect works but the seat is refused — the ROW carries the localized known status", async () => {
    await joinASeat();

    latest().close();
    await settle();
    vi.advanceTimersByTime(RECONNECT_BASE_DELAY_MS);
    await settle();
    latest().emit(sessionMessage({}, "offline")); // host is up; the run has not been reloaded
    await settle();

    // No app-authored notice (rule b escalates the phase, but the phase renders no copy). The socket is healthy
    // and there's a roster to look at, so the screen goes back to the steady picker — no lifecycle heading, no
    // spinner…
    expect(notice().exists()).toBe(false);
    expect(app!.find("h1").exists()).toBe(false);
    expect(spinner().exists()).toBe(false);
    // …and the explanation that survives is the SERVER-authored one on the seat's own disabled row, which is
    // authoritative about that seat in a way a blanket connection message never was.
    const reason = app!.find('[data-testid="seat-status-reason"]');
    expect(reason.exists()).toBe(true);
    expect(reason.text()).toBe("This player is offline and cannot be joined right now.");
  });
});
