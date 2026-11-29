import { describe, expect, it, vi } from "vitest";
import { LANE_ACK_EVERY_FRAMES, openRenderLane } from "../renderLane";
import { decodeAudioFrame } from "../audioWire";
import { LANE_STALE_MS } from "../laneStaleness";

class FakeSocket {
  static CONNECTING = 0; static OPEN = 1;
  readyState = FakeSocket.CONNECTING; binaryType = "";
  sent: string[] = [];
  private listeners = new Map<string, Array<(event: MessageEvent) => void>>();
  constructor(readonly url: string) {}
  addEventListener(type: string, listener: (event: MessageEvent) => void): void { this.listeners.set(type, [...(this.listeners.get(type) ?? []), listener]); }
  send(data: string): void { this.sent.push(data); }
  close(): void { this.readyState = 3; }
  emit(type: string, code = 1006, reason = ""): void { if (type === "open") this.readyState = FakeSocket.OPEN; for (const fn of this.listeners.get(type) ?? []) fn({ code, reason } as unknown as MessageEvent); }
  receive(data: unknown): void { for (const fn of this.listeners.get("message") ?? []) fn({ data } as MessageEvent); }
}

function audioFrame(blockIndex: number, dueUs: bigint, kind = 2, flags = 0): ArrayBuffer {
  const frames = kind === 2 ? 512 : 2;
  const bytes = new ArrayBuffer(36 + frames * 4), header = new DataView(bytes);
  header.setUint32(0, 0x55414343, true); header.setUint8(4, 1); header.setUint8(5, kind);
  header.setUint8(6, flags); header.setUint8(7, kind === 2 ? 1 : 0);
  header.setUint32(12, blockIndex, true); header.setUint16(16, frames, true);
  header.setBigUint64(20, dueUs, true);
  return bytes;
}

describe("render lane stale blocks", () => {
  function setup(staleLaneMs: number | undefined = LANE_STALE_MS, diagnostics = true) {
    const sockets: FakeSocket[] = [], onFrame = vi.fn(), mark = vi.fn(), decode = vi.fn(decodeAudioFrame);
    const Ctor = class extends FakeSocket { constructor(url: string) { super(url); sockets.push(this); } } as unknown as typeof WebSocket;
    let recvMs = 1000;
    const handle = openRenderLane("ws://host/audio", onFrame, () => {}, Ctor, undefined,
      diagnostics ? mark : undefined, undefined, { decode, staleLaneMs, now: () => recvMs });
    return { socket: sockets[0], onFrame, mark, decode, handle, now: (ms: number) => { recvMs = ms; } };
  }

  it("drops a run 200 ms behind the best before decoding and reports it on recovery", () => {
    const r = setup();
    r.socket.receive(audioFrame(0, 10_000_000n));
    r.now(1010); r.socket.receive(audioFrame(1, 9_810_000n));
    r.now(1020); r.socket.receive(audioFrame(2, 9_820_000n));
    expect(r.onFrame).toHaveBeenCalledOnce(); expect(r.decode).toHaveBeenCalledOnce();
    expect(r.mark.mock.calls.filter(([type]) => type === "lane-stale-drop")).toHaveLength(0);
    r.now(1030); r.socket.receive(audioFrame(3, 10_030_000n));
    expect(r.onFrame).toHaveBeenCalledTimes(2); expect(r.decode).toHaveBeenCalledTimes(2);
    const rows = r.mark.mock.calls.filter(([type]) => type === "lane-stale-drop");
    expect(rows).toHaveLength(1);
    expect(rows[0][1]).toMatchObject({ lane: 1, block: 3, count: 2, kept: 2, dropped: 2 });
    expect(rows[0][1].maxLateMs).toBeCloseTo(200, 2);
    r.now(1040); r.socket.receive(audioFrame(4, 9_740_000n));
    r.now(1050); r.socket.receive(audioFrame(5, 10_050_000n));
    const next = r.mark.mock.calls.filter(([type]) => type === "lane-stale-drop")[1][1];
    expect(next).toMatchObject({ lane: 1, block: 5, count: 1, kept: 3, dropped: 3 });
    expect(next.maxLateMs).toBeCloseTo(300, 2);
    r.handle.close();
  });

  it("keeps fresh blocks without diagnostics or clock messages", () => {
    const r = setup(LANE_STALE_MS, false);
    r.socket.receive(audioFrame(0, 10_000_000n));
    r.now(1010); r.socket.receive(audioFrame(1, 10_010_000n));
    r.now(1020); r.socket.receive(audioFrame(2, 9_820_000n));
    r.now(1030); r.socket.receive(audioFrame(3, 10_030_000n));
    expect(r.onFrame.mock.calls.map(([frame]) => frame.blockIndex)).toEqual([0, 1, 3]);
    expect(r.mark).not.toHaveBeenCalled(); r.handle.close();
  });

  it("never drops takes or lane stop frames, or uses them to change the baseline", () => {
    const r = setup();
    r.socket.receive(audioFrame(0, 10_000_000n));
    r.socket.receive(audioFrame(1, 0n, 1));
    r.socket.receive(audioFrame(2, 0n, 2, 4));
    r.socket.receive(audioFrame(3, 9_800_000n));
    r.socket.receive(audioFrame(4, 10_000_000n));
    expect(r.onFrame.mock.calls.map(([frame]) => frame.blockIndex)).toEqual([0, 1, 2, 4]);
    expect(r.decode).toHaveBeenCalledTimes(4); r.handle.close();
  });

  it("uses the configured threshold and keeps blocks exactly at the limit", () => {
    const r = setup(200);
    r.socket.receive(audioFrame(0, 10_000_000n));
    r.socket.receive(audioFrame(1, 9_800_000n));
    r.socket.receive(audioFrame(2, 9_799_000n));
    expect(r.onFrame.mock.calls.map(([frame]) => frame.blockIndex)).toEqual([0, 1]);
    r.handle.close();
  });

  it("leaves decoding unchanged when the owner does not opt in", () => {
    const sockets: FakeSocket[] = [], onFrame = vi.fn();
    const Ctor = class extends FakeSocket { constructor(url: string) { super(url); sockets.push(this); } } as unknown as typeof WebSocket;
    const handle = openRenderLane("ws://host/audio", onFrame, () => {}, Ctor);
    sockets[0].receive(audioFrame(0, 10_000_000n)); sockets[0].receive(audioFrame(1, 0n));
    expect(onFrame).toHaveBeenCalledTimes(2); handle.close();
  });

  it("ignores a short malformed header and resets the baseline on reopening", () => {
    const first = setup();
    first.socket.receive(new ArrayBuffer(27)); expect(first.onFrame).not.toHaveBeenCalled();
    first.socket.receive(audioFrame(0, 10_000_000n)); first.socket.receive(audioFrame(1, 9_800_000n));
    expect(first.onFrame).toHaveBeenCalledOnce(); first.handle.close();
    const reopened = setup();
    reopened.socket.receive(audioFrame(0, 9_800_000n));
    expect(reopened.onFrame).toHaveBeenCalledOnce(); reopened.handle.close();
  });
});

describe("render audio lane admission", () => {
  it("queues desired lanes and bounded cold plays until the socket opens", () => {
    const sockets: FakeSocket[] = [];
    const Ctor = class extends FakeSocket { constructor(url: string) { super(url); sockets.push(this); } } as unknown as typeof WebSocket;
    const handle = openRenderLane("ws://host/audio", () => {}, () => {}, Ctor);
    handle.request({ kind: "lanes", music: true, ambience: true, loops: true });
    handle.request({ kind: "lanes", music: false, ambience: false, loops: false });
    for (let i = 0; i < 140; i++) handle.request({ kind: "play", keyId: String(i).padStart(32, "0"), key: "key" });
    sockets[0].emit("open");
    const sent = sockets[0].sent.map(value => JSON.parse(value));
    expect(sent[0]).toEqual({ kind: "lanes", music: false, ambience: false, loops: false });
    expect(sent.filter(message => message.kind !== "clock")).toHaveLength(128);
    expect(sent.filter(message => message.kind === "clock")).toHaveLength(8);
    expect(sent[127]).toEqual({ kind: "play", keyId: "00000000000000000000000000000139", key: "key" });
    handle.probeClock();
    expect(JSON.parse(sockets[0].sent.at(-1)!)).toMatchObject({ kind: "clock", seq: 9 });
    handle.close();
  });

  it("reports a host audio route failure once so the engine can stop dormant work", () => {
    const sockets: FakeSocket[] = [], unavailable = vi.fn();
    const Ctor = class extends FakeSocket { constructor(url: string) { super(url); sockets.push(this); } } as unknown as typeof WebSocket;
    const handle = openRenderLane("ws://host/audio", () => {}, () => {}, Ctor, unavailable);
    sockets[0].emit("error");
    expect(unavailable).toHaveBeenCalledOnce();
    handle.close();
  });

  it("hands close details to a reconnecting owner and ignores the preceding error", () => {
    const sockets: FakeSocket[] = [], unavailable = vi.fn(), onClose = vi.fn();
    const Ctor = class extends FakeSocket { constructor(url: string) { super(url); sockets.push(this); } } as unknown as typeof WebSocket;
    const handle = openRenderLane("ws://host/audio", () => {}, () => {}, Ctor, unavailable, undefined, undefined, { onClose });
    sockets[0].emit("error");
    expect(unavailable).not.toHaveBeenCalled(); expect(onClose).not.toHaveBeenCalled();
    sockets[0].emit("close", 1006, "lost");
    sockets[0].emit("close", 1006, "duplicate");
    expect(onClose).toHaveBeenCalledExactlyOnceWith(1006, "lost");
    expect(unavailable).not.toHaveBeenCalled();
    handle.close();
  });

  it("does not report an owner's deliberate close", () => {
    const sockets: FakeSocket[] = [], onClose = vi.fn();
    const Ctor = class extends FakeSocket { constructor(url: string) { super(url); sockets.push(this); } } as unknown as typeof WebSocket;
    const handle = openRenderLane("ws://host/audio", () => {}, () => {}, Ctor, undefined, undefined, undefined, { onClose });
    handle.close(); sockets[0].emit("close");
    expect(onClose).not.toHaveBeenCalled();
  });
});

describe("tunnel audio lanes", () => {
  it("defaults both lane sockets to the window tunnel constructor", async () => {
    const { openSeatAudioLane } = await import("../seatAudioLane");
    const urls: string[] = [];
    const Socket = class extends FakeSocket {
      constructor(url: string) { super(url); urls.push(url); }
    } as unknown as typeof WebSocket;
    globalThis.__couchCoopTunnel = { WebSocket: Socket, fetch, closed: new Promise(() => {}) };
    try {
      const seat = openSeatAudioLane("wss://pages/~h/tab/ws?seat=route&lane=audio", () => {});
      const render = openRenderLane("wss://pages/~h/tab/audio", () => {}, () => {});
      expect(urls).toEqual(["wss://pages/~h/tab/ws?seat=route&lane=audio", "wss://pages/~h/tab/audio"]);
      seat.close(); render.close();
    } finally { delete globalThis.__couchCoopTunnel; }
  });
});


describe("render lane frame credit", () => {
  function setup(laneCredit?: boolean, diagnostics = false) {
    const sockets: FakeSocket[] = [], onFrame = vi.fn(), mark = vi.fn();
    const Ctor = class extends FakeSocket { constructor(url: string) { super(url); sockets.push(this); } } as unknown as typeof WebSocket;
    const handle = openRenderLane("ws://host/audio", onFrame, () => {}, Ctor, undefined,
      diagnostics ? mark : undefined, undefined, { laneCredit, staleLaneMs: LANE_STALE_MS, now: () => 1000 });
    const socket = sockets[0];
    const acks = () => socket.sent.map(value => JSON.parse(value)).filter(message => message.kind === "lane-ack");
    return { socket, handle, onFrame, mark, acks };
  }

  it("acknowledges 48 lane frames cumulatively at 16, 32 and 48", () => {
    const r = setup(true, true); r.socket.emit("open");
    expect(LANE_ACK_EVERY_FRAMES).toBe(16);
    for (let i = 0; i < 48; i++) r.socket.receive(audioFrame(i, 10_000_000n));
    expect(r.acks()).toEqual([16, 32, 48].map(frames => ({ kind: "lane-ack", frames })));
    expect(r.mark.mock.calls.filter(([type]) => type === "lane-ack").map(([, fields]) => fields))
      .toEqual([16, 32, 48].map(frames => ({ frames, kept: frames, dropped: 0 })));
    r.handle.close();
  });

  it("counts stale-dropped frames and lane stops, and excludes takes", () => {
    const r = setup(true, true); r.socket.emit("open");
    r.socket.receive(audioFrame(0, 10_000_000n));
    for (let i = 1; i < 15; i++) {
      r.socket.receive(audioFrame(i, 0n, 1));
      r.socket.receive(audioFrame(i, 9_800_000n));
    }
    expect(r.acks()).toEqual([]);
    r.socket.receive(audioFrame(15, 0n, 2, 4));
    expect(r.acks()).toEqual([{ kind: "lane-ack", frames: 16 }]);
    expect(r.mark).toHaveBeenCalledWith("lane-ack", { frames: 16, kept: 2, dropped: 14 });
    r.handle.close();
  });

  it.each([undefined, false])("sends no acknowledgements without credit (%s)", laneCredit => {
    const r = setup(laneCredit); r.socket.emit("open");
    for (let i = 0; i < 48; i++) r.socket.receive(audioFrame(i, 10_000_000n));
    expect(r.acks()).toEqual([]); expect(r.onFrame).toHaveBeenCalledTimes(48);
    r.handle.close();
  });

  it("sends acknowledgements only on an open socket without queuing them", () => {
    const r = setup(true);
    for (let i = 0; i < 16; i++) r.socket.receive(audioFrame(i, 10_000_000n));
    expect(r.acks()).toEqual([]);
    r.socket.emit("open");
    expect(r.acks()).toEqual([]);
    for (let i = 16; i < 32; i++) r.socket.receive(audioFrame(i, 10_000_000n));
    expect(r.acks()).toEqual([{ kind: "lane-ack", frames: 32 }]);
    r.socket.readyState = 2;
    for (let i = 32; i < 48; i++) r.socket.receive(audioFrame(i, 10_000_000n));
    expect(r.acks()).toHaveLength(1);
    r.handle.close();
    r.socket.receive(audioFrame(48, 10_000_000n));
    expect(r.acks()).toHaveLength(1);
  });

  it("counts ignored lane headers of at least 36 bytes before decoding", () => {
    const r = setup(true); r.socket.emit("open");
    const ignored = new ArrayBuffer(36); new DataView(ignored).setUint8(5, 2);
    const short = new ArrayBuffer(35); new DataView(short).setUint8(5, 2);
    for (let i = 0; i < 16; i++) { r.socket.receive(short); r.socket.receive(ignored); }
    expect(r.onFrame).not.toHaveBeenCalled();
    expect(r.acks()).toEqual([{ kind: "lane-ack", frames: 16 }]);
    r.handle.close();
  });
});
