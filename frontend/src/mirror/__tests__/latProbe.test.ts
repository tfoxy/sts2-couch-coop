import { afterEach, describe, expect, it, vi } from "vitest";
import type { ExtensionFrame, ItemQuery, Rect } from "@scenewire/render-stream-client";
import type { createLatProbe } from "@/mirror/latProbe";
import type { LatProbeRects } from "@/stream-ext/latProbeExtension";
// Warm-up: `setup()` re-imports these per test after `vi.resetModules()`, because the probe reads
// `?latProbe=` at module load. Importing them once here moves the one-time transform of their
// large import graph (~2 s alone, several times that under a parallel suite) into file
// collection, so it no longer lands inside the first test's timeout. Re-imports reuse it.
import "@/mirror/latProbe";
import "@/mirror/mirrorClient";
import "@/mirror/streamInput";

type Probe = NonNullable<ReturnType<typeof createLatProbe>>;
type ProbeWindow = Window & {
  __couchLatProbe?: Probe["take"] & { requestClockSamples(n: number): number };
};
const probeWindow = window as ProbeWindow;

class TestSocket extends EventTarget {
  static OPEN = 1;
  static instance: TestSocket;
  readyState = TestSocket.OPEN;
  sent: Array<Record<string, unknown>> = [];

  constructor() {
    super();
    TestSocket.instance = this;
  }

  send(data: string): void {
    this.sent.push(JSON.parse(data));
  }

  receive(data: unknown): void {
    this.dispatchEvent(new MessageEvent("message", { data: JSON.stringify(data) }));
  }

  close(): void {}
}

const cleanups: Array<() => void> = [];

async function setup(search: string) {
  window.history.replaceState(null, "", `/${search}`);
  vi.resetModules();
  const { pageLatProbe } = await import("@/mirror/latProbe");
  const { connectMirrorClient } = await import("@/mirror/mirrorClient");
  const { createStreamInput } = await import("@/mirror/streamInput");
  function makeClient() {
    const client = connectMirrorClient({ WebSocketCtor: TestSocket as unknown as typeof WebSocket });
    const socket = TestSocket.instance;
    cleanups.push(() => client.close());
    socket.receive({ type: "host-access", hostAccess: { allowed: true, reason: "allowed", generation: 0 } });
    return { client, socket };
  }
  const { client, socket } = makeClient();
  const stage = document.createElement("canvas");
  const stream = pageLatProbe?.stream();
  const input = createStreamInput({
    stage,
    getClient: () => ({
      clientToGame: (x, y) => ({ point: { x: x * 2, y: y * 2 }, item: 7, drawn: { x, y } })
    }),
    latProbe: stream,
    // The two stage/app spreads preserve the local symbol stamp.
    send: (message) => client.sendInput({ ...{ ...message } })
  });
  cleanups.push(() => input.dispose());
  return { pageLatProbe, client, socket, stage, stream, makeClient };
}

function pointer(type: string, cssX: number, cssY: number, timeStamp: number, pointerType = "mouse"): Event {
  const event = new MouseEvent(type, { clientX: cssX, clientY: cssY, bubbles: true, cancelable: true });
  Object.defineProperties(event, {
    timeStamp: { value: timeStamp },
    pointerType: { value: pointerType },
    pointerId: { value: 1 }
  });
  return event;
}

afterEach(() => {
  while (cleanups.length) cleanups.pop()!();
  delete probeWindow.__couchLatProbe;
  window.history.replaceState(null, "", "/");
  vi.unstubAllGlobals();
});

describe("page latency probe", () => {
  it("correlates receiver annotations at send with published rectangles at present", async () => {
    vi.stubGlobal("performance", { now: () => 100, mark: vi.fn() });
    const { pageLatProbe } = await setup("?latProbe=1");
    const control = vi.fn();
    const hitRect: Rect = { x: 10, y: 20, w: 30, h: 40 };
    let rects: LatProbeRects | undefined;
    const hitAnnotation = vi.fn((_id: string, _item: number) => hitRect);
    const stream = pageLatProbe!.stream(() => ({
      control,
      hitAnnotation: <T,>(id: string, item: number) => hitAnnotation(id, item) as T,
      published: <T,>() => rects as T | undefined
    }));
    stream.sent("1", { stream, sample: null, item: 7, gameX: 10, gameY: 20, kind: "click" }, 101);
    expect(hitAnnotation).toHaveBeenCalledWith("couch-lat-probe", 7);
    expect(control.mock.calls).toEqual([["couch-lat-probe", [7]]]);

    const changed = { 7: { ...hitRect, x: 15 } };
    rects = changed;
    stream.observer.onTransaction!({ seq: 1, frame: 37, arrivalMs: 95 });
    stream.observer.onPresent!({ seqs: [1], newestSeq: 1, tMs: 100 });
    expect(pageLatProbe!.take().effects).toEqual([]);

    rects = undefined;
    stream.observer.onTransaction!({ seq: 2, frame: 38, arrivalMs: 110 });
    stream.observer.onPresent!({ seqs: [2], newestSeq: 2, tMs: 111 });
    expect(pageLatProbe!.take().effects).toEqual([]);

    rects = changed;
    stream.observer.onTransaction!({ seq: 3, frame: 39, arrivalMs: 120 });
    stream.observer.onPresent!({ seqs: [3], newestSeq: 3, tMs: 121 });
    expect(pageLatProbe!.take().effects).toEqual([{ id: "1", seq: 3, frame: 39, tMs: 121 }]);
    expect(control.mock.calls).toEqual([["couch-lat-probe", [7]], ["couch-lat-probe", []]]);
  });

  it("tracks the same item again after a client-backed probe's receiver session resets", async () => {
    vi.stubGlobal("performance", { now: () => 100, mark: vi.fn() });
    const { pageLatProbe } = await setup("?latProbe=1");
    const control = vi.fn();
    const hitRect: Rect = { x: 10, y: 20, w: 30, h: 40 };
    let rects: LatProbeRects | undefined;
    const stream = pageLatProbe!.stream(() => ({
      control,
      hitAnnotation: <T,>() => hitRect as T,
      published: <T,>() => rects as T | undefined
    }));
    const input = { stream, sample: null, item: 7, gameX: 10, gameY: 20, kind: "click" } as const;
    stream.observer.onTransaction!({ seq: 42, frame: 100, arrivalMs: 100 });
    stream.sent("before", input, 101);
    expect(control.mock.calls).toEqual([["couch-lat-probe", [7]]]);

    stream.reset();
    stream.sent("after", input, 110);
    expect(control.mock.calls).toEqual([["couch-lat-probe", [7]], ["couch-lat-probe", [7]]]);
    rects = { 7: { ...hitRect, x: 15 } };
    stream.observer.onTransaction!({ seq: 1, frame: 1, arrivalMs: 120 });
    stream.observer.onPresent!({ seqs: [1], newestSeq: 1, tMs: 121 });
    expect(pageLatProbe!.take().effects).toEqual([{ id: "after", seq: 1, frame: 1, tMs: 121 }]);
  });

  it("leaves the stream observer, measurement rows and clock pings absent when off", async () => {
    const mark = vi.fn();
    vi.stubGlobal("performance", { now: () => 100, mark });
    const { stream, client, socket, stage } = await setup("?latProbe=0");
    expect(stream?.observer).toBeUndefined();
    stage.dispatchEvent(pointer("pointerdown", 3, 5, 99));
    expect(socket.sent.filter(({ type }) => type === "input")).toContainEqual(
      { type: "input", requestId: "input:1", kind: "click", button: "left", pressed: true, coordX: 6, coordY: 10 }
    );
    expect(probeWindow.__couchLatProbe).toBeUndefined();
    expect(client.requestClockSamples).toBeUndefined();
    expect(mark).not.toHaveBeenCalled();
  });

  it("joins a sent pointer input to the first present with a changed item rect", async () => {
    const mark = vi.fn();
    vi.stubGlobal("performance", { now: () => 100, mark });
    const { socket, stage, stream } = await setup("?latProbe=1");
    let rect = { x: 10, y: 20, w: 50, h: 60 };
    const query = { rect: (id: number) => id === 7 ? rect : null } as ItemQuery;
    stream!.extension.beforeDraw!({ query } as ExtensionFrame);
    stage.dispatchEvent(pointer("pointerdown", 3, 5, 94));

    const input = socket.sent.find(({ type }) => type === "input")!;
    expect(input).toEqual(
      { type: "input", requestId: expect.any(String), kind: "click", button: "left", pressed: true, coordX: 6, coordY: 10 }
    );
    const original = { seq: 2, frame: 38, arrivalMs: 110 };
    const changed = { seq: 3, frame: 39, arrivalMs: 120 };
    stream!.observer.onTransaction!(original);
    stream!.observer.onPresent!({ seqs: [2], newestSeq: 2, tMs: 111 });
    rect = { ...rect, x: 12 };
    stream!.observer.onTransaction!(changed);
    stream!.observer.onPresent!({ seqs: [3], newestSeq: 3, tMs: 121 });
    rect = { ...rect, x: 14 };
    stream!.observer.onTransaction!({ seq: 4, frame: 40, arrivalMs: 130 });
    stream!.observer.onPresent!({ seqs: [4], newestSeq: 4, tMs: 131 });

    const result = probeWindow.__couchLatProbe!();
    expect(result.inputs).toEqual([{
      id: input.requestId, kind: "press", eventMs: 94, handlerMs: 100, sendMs: 100,
      cssX: 3, cssY: 5, gameX: 6, gameY: 10, item: 7
    }]);
    expect(result.transactions).toHaveLength(3);
    expect(result.transactions[1]).toEqual(changed);
    expect(result.presents).toHaveLength(3);
    expect(result.effects).toEqual([{ id: input.requestId, seq: 3, frame: 39, tMs: 121 }]);
    expect(mark).toHaveBeenCalledWith(`lp:send:${input.requestId}`, { startTime: 100 });
    expect(mark).toHaveBeenCalledWith(`lp:fx:${input.requestId}:3`, { startTime: 121 });
    expect(mark).toHaveBeenCalledWith("lp:present:3", { startTime: 121 });
    expect(probeWindow.__couchLatProbe!()).toEqual({ inputs: [], transactions: [], presents: [], effects: [], locals: [], clock: [] });
  });

  it("drains local reaction rows and marks the first local draw time", async () => {
    const mark = vi.fn();
    vi.stubGlobal("performance", { now: () => 120, mark });
    const { pageLatProbe } = await setup("?latProbe=1");
    pageLatProbe!.localReaction("input:seat:1", 105);
    expect(probeWindow.__couchLatProbe!().locals).toEqual([{ id: "input:seat:1", tMs: 105 }]);
    expect(mark).toHaveBeenCalledExactlyOnceWith("lp:local:input:seat:1", { startTime: 105 });
    expect(probeWindow.__couchLatProbe!().locals).toEqual([]);
  });

  it("waits for the present that covers the transaction behind the queried change", async () => {
    vi.stubGlobal("performance", { now: () => 100, mark: vi.fn() });
    const { socket, stage, stream } = await setup("?latProbe=1");
    let rect = { x: 10, y: 20, w: 50, h: 60 };
    const query: Pick<ItemQuery, "rect"> = { rect: () => rect };
    stream!.extension.beforeDraw!({ query } as ExtensionFrame);
    stage.dispatchEvent(pointer("pointerdown", 3, 5, 94));
    const id = socket.sent.find(({ type }) => type === "input")!.requestId;

    stream!.observer.onTransaction!({ seq: 2, frame: 38, arrivalMs: 110 });
    stream!.observer.onTransaction!({ seq: 3, frame: 39, arrivalMs: 120 });
    rect = { ...rect, x: 12 };
    stream!.observer.onPresent!({ seqs: [2], newestSeq: 2, tMs: 121 });
    expect(probeWindow.__couchLatProbe!().effects).toEqual([]);

    stream!.observer.onPresent!({ seqs: [3], newestSeq: 3, tMs: 135 });
    expect(probeWindow.__couchLatProbe!().effects).toEqual([{ id, seq: 3, frame: 39, tMs: 135 }]);
  });

  it.each(["controlRect", "subtreeRect"] as const)("tracks %s when the picked item draws nothing", async (bounds) => {
    vi.stubGlobal("performance", { now: () => 100, mark: vi.fn() });
    const { socket, stage, stream } = await setup("?latProbe=1");
    let rect = { x: 20, y: 20, w: 50, h: 60 };
    const query: Pick<ItemQuery, "rect" | "controlRect" | "subtreeRect"> = {
      rect: () => null, controlRect: () => null, subtreeRect: () => null,
      [bounds]: (id: number) => id === 7 ? rect : null
    };
    stream!.extension.beforeDraw!({ query } as ExtensionFrame);
    stage.dispatchEvent(pointer("pointerdown", 3, 5, 94));
    const id = socket.sent.find(({ type }) => type === "input")!.requestId;

    stream!.observer.onTransaction!({ seq: 2, frame: 38, arrivalMs: 110 });
    stream!.observer.onPresent!({ seqs: [2], newestSeq: 2, tMs: 111 });
    expect(probeWindow.__couchLatProbe!().effects).toEqual([]);

    rect = { ...rect, x: 50 };
    stream!.observer.onTransaction!({ seq: 3, frame: 39, arrivalMs: 120 });
    stream!.observer.onPresent!({ seqs: [3], newestSeq: 3, tMs: 121 });
    expect(probeWindow.__couchLatProbe!().effects).toEqual([{ id, seq: 3, frame: 39, tMs: 121 }]);
  });

  it("uses distinct request ids for the first input on each probe connection", async () => {
    const first = await setup("?latProbe=1");
    const second = first.makeClient();
    for (const { client } of [first, second]) client.sendInput({ kind: "hover", coordX: 6, coordY: 10 });

    const firstId = first.socket.sent.find(({ type }) => type === "input")!.requestId;
    const secondId = second.socket.sent.find(({ type }) => type === "input")!.requestId;
    expect(firstId).not.toBe(secondId);
    expect(firstId).toMatch(/^input:[^:]+:1$/);
    expect(secondId).toMatch(/^input:[^:]+:1$/);
  });

  it("pairs back-to-back pongs with their send times even on a quantized page clock", async () => {
    let now = 100;
    vi.stubGlobal("performance", { now: () => now, mark: vi.fn() });
    const { pageLatProbe, client, socket } = await setup("?latProbe=1");
    pageLatProbe!.sendClockSamples = (n) => client.requestClockSamples!(n);

    expect(probeWindow.__couchLatProbe!.requestClockSamples(2)).toBe(2);
    const [first, second] = socket.sent.filter(({ type }) => type === "ping");
    expect(first.t0).not.toBe(second.t0);
    now = 103;
    socket.receive({ type: "pong", t0: first.t0, seatMonoUs: 1000 });
    now = 108;
    socket.receive({ type: "pong", t0: second.t0, seatMonoUs: 1004 });
    expect(probeWindow.__couchLatProbe!().clock).toEqual([
      { t_send: 100, t_recv: 103, seatMonoUs: 1000 },
      { t_send: 100, t_recv: 108, seatMonoUs: 1004 }
    ]);
  });

  it("keeps the pending move timestamp when a release at the same point flushes it", async () => {
    let now = 100;
    vi.stubGlobal("performance", { now: () => now, mark: vi.fn() });
    const { stage } = await setup("?latProbe=1");
    stage.dispatchEvent(pointer("pointerdown", 3, 5, 94));
    now = 110;
    stage.dispatchEvent(pointer("pointermove", 4, 6, 105));
    now = 120;
    stage.dispatchEvent(pointer("pointerup", 4, 6, 115));

    expect(probeWindow.__couchLatProbe!().inputs).toMatchObject([
      { kind: "press", eventMs: 94, handlerMs: 100, sendMs: 100 },
      { kind: "hover", eventMs: 105, handlerMs: 110, sendMs: 120 },
      { kind: "release", eventMs: 115, handlerMs: 120, sendMs: 120 }
    ]);
  });

  it("stamps a touch tap's hover with the lift after a below-slop move", async () => {
    let now = 100;
    vi.stubGlobal("performance", { now: () => now, mark: vi.fn() });
    const { stage } = await setup("?latProbe=1");
    stage.dispatchEvent(pointer("pointerdown", 3, 5, 94, "touch"));
    now = 110;
    stage.dispatchEvent(pointer("pointermove", 4, 6, 105, "touch"));
    now = 120;
    stage.dispatchEvent(pointer("pointerup", 4, 6, 115, "touch"));

    expect(probeWindow.__couchLatProbe!().inputs.filter(({ kind }) => kind === "hover")).toMatchObject([
      { eventMs: 115, handlerMs: 120, sendMs: 120 }
    ]);
  });

  it.each(["touch", "pen"])("keeps the final %s drag move's timestamp when the lift flushes it", async (pointerType) => {
    let now = 110;
    vi.stubGlobal("performance", { now: () => now, mark: vi.fn() });
    vi.stubGlobal("requestAnimationFrame", () => 1);
    vi.stubGlobal("cancelAnimationFrame", () => {});
    const { stage } = await setup("?latProbe=1");
    stage.dispatchEvent(pointer("pointerdown", 3, 5, 100, pointerType));
    now = 210;
    stage.dispatchEvent(pointer("pointermove", 30, 5, 200, pointerType));
    now = 310;
    stage.dispatchEvent(pointer("pointermove", 50, 5, 300, pointerType));
    now = 410;
    stage.dispatchEvent(pointer("pointerup", 50, 5, 400, pointerType));

    expect(probeWindow.__couchLatProbe!().inputs.slice(-2)).toMatchObject([
      { kind: "hover", eventMs: 300, handlerMs: 310, sendMs: 410 },
      { kind: "release", eventMs: 400, handlerMs: 410, sendMs: 410 }
    ]);
  });
});
