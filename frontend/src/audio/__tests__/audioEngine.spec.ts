import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { createAudioEngine } from "../audioEngine";
import { createMainAudioEngine, type AudioEngineHandle } from "../mainEngine";
import type { AudioContextLike } from "../audioUnlock";
import { FakeContext, FakeSocket } from "./fakes";
import * as keepAlive from "../keepAlive";

function takeFrame(): ArrayBuffer {
  const bytes = new Uint8Array(36 + 8), d = new DataView(bytes.buffer);
  d.setUint32(0, 0x55414343, true); d.setUint8(4, 1); d.setUint8(5, 1); d.setUint8(6, 3); d.setUint8(7, 0);
  d.setUint32(8, 7, true); d.setUint32(12, 0, true); d.setUint16(16, 2, true);
  d.setBigUint64(20, 1_000_000n, true); d.setBigUint64(28, 1_001_000n, true);
  d.setInt16(36, 1000, true); d.setInt16(38, -1000, true); d.setInt16(40, 2000, true); d.setInt16(42, -2000, true);
  return bytes.buffer;
}

function laneFrame(blockIndex = 0, dueUs = 1_000_000n): ArrayBuffer {
  const bytes = new Uint8Array(36 + 512 * 4), d = new DataView(bytes.buffer);
  d.setUint32(0, 0x55414343, true); d.setUint8(4, 1); d.setUint8(5, 2); d.setUint8(7, 1);
  d.setUint32(12, blockIndex, true); d.setUint16(16, 512, true); d.setBigUint64(20, dueUs, true);
  return bytes.buffer;
}

describe("audio engine cold take playback", () => {
  it.each([false, true])("suspends a deferred unlock after hide (visible before resolve: %s)", async (showBeforeResolve) => {
    const context = new FakeContext(), sockets: FakeSocket[] = [];
    const priorVisibility = Object.getOwnPropertyDescriptor(document, "visibilityState");
    let visibility = "visible";
    Object.defineProperty(document, "visibilityState", { configurable: true, get: () => visibility });
    let finishPrelude!: () => void;
    const prelude = new Promise<void>(resolve => { finishPrelude = resolve; });
    const Ctor = class extends FakeSocket { constructor(url: string) { super(url); sockets.push(this); } } as unknown as typeof WebSocket;
    const fetcher = vi.fn(async () => new Response(JSON.stringify({ schema: 1, bankset: "b", keys: [] })));
    const engine = createAudioEngine({ seatUrl: "ws://host/ws?seat=R&lane=audio", renderUrl: "ws://host/audio", indexUrl: "/audio/takes", WebSocketCtor: Ctor, fetcher,
      audioEnv: { createPrelude: () => ({ play: () => prelude, pause() {}, removeAttribute() {} } as unknown as HTMLAudioElement), createContext: () => context as unknown as AudioContextLike }
    });
    try {
      const unlocking = engine.unlock();
      visibility = "hidden";
      engine.stop();
      if (showBeforeResolve) visibility = "visible";
      finishPrelude();
      expect(await unlocking).toBe(true);
      expect(context.state).toBe("suspended");
      engine.start();
      expect(sockets).toHaveLength(0);
      expect(fetcher).not.toHaveBeenCalled();
      visibility = "visible";
      expect(await engine.unlock()).toBe(true);
      expect(context.state).toBe("running");
      engine.start();
      expect(sockets).toHaveLength(2);
    } finally {
      engine.dispose();
      if (priorVisibility) Object.defineProperty(document, "visibilityState", priorVisibility);
      else Reflect.deleteProperty(document, "visibilityState");
    }
  });

  it("plays incoming PCM at event pitch and gain, then one cached follow-up on ready", async () => {
    const priorUrl = location.href;
    history.replaceState({}, "", "?audioDiag=1");
    const context = new FakeContext(), sockets: FakeSocket[] = [];
    const Ctor = class extends FakeSocket { constructor(url: string) { super(url); sockets.push(this); } } as unknown as typeof WebSocket;
    const fetcher = vi.fn(async (_input: RequestInfo | URL, _init?: RequestInit) => new Response(JSON.stringify({ schema: 1, bankset: "b", takes: {} }), { status: 200 }));
    const engine = createAudioEngine({ seatUrl: "ws://host/ws?seat=R&lane=audio", renderUrl: "ws://host/audio", indexUrl: "http://host/audio/takes", WebSocketCtor: Ctor, fetcher,
      audioEnv: { createPrelude: () => ({ play: async () => {}, pause() {}, removeAttribute() {} } as unknown as HTMLAudioElement), createContext: () => context as unknown as AudioContextLike }
    });
    expect(await engine.unlock()).toBe(true); engine.start();
    const [seat, render] = sockets; seat.emit("open"); render.emit("open");
    seat.emit("message", JSON.stringify({ kind: "volumes", snapshot: true, master: 1, sfx: 1, bgm: 0, ambience: 0, godotMasterDb: 0, godotSfxDb: 0 }));
    const lane = render.sent.map(s => JSON.parse(s)).filter(m => m.kind === "lanes").at(-1);
    expect(lane).toEqual({ kind: "lanes", music: false, ambience: false, loops: true, credit: true });
    seat.emit("message", JSON.stringify({ kind: "sfx", keyId: "ac148f6ddbd27aba877991055c5a5431", key: "event:/sfx/ui/clicks/ui_hover", t: 4_000_000_000_000, pitch: 1.5, volume: .5 }));
    seat.emit("message", JSON.stringify({ kind: "sfx", keyId: "ac148f6ddbd27aba877991055c5a5431", key: "event:/sfx/ui/clicks/ui_hover", t: 4_000_000_000_001, pitch: 1.5, volume: .5 }));
    await new Promise(resolve => setTimeout(resolve, 0));
    const play = render.sent.map(s => JSON.parse(s)).reverse().find(m => m.kind === "play");
    expect(play).toEqual({ kind: "play", keyId: "ac148f6ddbd27aba877991055c5a5431", key: "event:/sfx/ui/clicks/ui_hover" });
    if (!play) throw new Error("missing play request");
    render.emit("message", JSON.stringify({ kind: "take-start", keyId: play.keyId, streamId: 7 }));
    render.emit("message", takeFrame());
    expect(context.sources).toHaveLength(1);
    expect(context.sources[0].playbackRate.value).toBe(1.5);
    expect(context.gains.some(g => g.gain.value === .5)).toBe(true);
    render.emit("message", JSON.stringify({ kind: "take-ready", keyId: play.keyId, streamId: 7, url: "/audio/takes/0123456789abcdef0123456789abcdef.wav" }));
    await new Promise(resolve => setTimeout(resolve, 0));
    expect(context.sources).toHaveLength(2);
    expect(fetcher.mock.calls.some(([url, init]) => String(url).includes("0123456789abcdef0123456789abcdef.wav") && init?.cache === "force-cache")).toBe(true);
    const diagnostic = window.__couchCoopAudioDiag?.();
    const rows = diagnostic?.events as Array<Record<string, unknown>>;
    expect(rows.find(row => row.type === "source-scheduled" && row.lane === "take")).toMatchObject({
      sourcePath: "first-sight-stream", seatTUs: 4_000_000_000_000, keyId: play.keyId, requestOrder: 1
    });
    const first = rows.find(row => row.type === "seat-parse-complete" && row.seatTUs === 4_000_000_000_000)!;
    const event = rows.find(row => row.type === "seat-event-received" && row.seatTUs === first.seatTUs)!;
    expect(first.connectionId).toBe(event.connectionId);
    expect(first.callbackOrder).toBe(event.callbackOrder);
    expect(first.seq as number).toBeLessThan(event.seq as number);
    expect(rows.filter(row => row.type === "play-request-enqueued").map(row => row.requestOrder)).toEqual([1]);
    expect(rows.filter(row => row.type === "play-request-sent").map(row => row.seatTUs)).toEqual([4_000_000_000_000]);
    const decoded = rows.find(row => row.type === "render-frame-decoded" && row.streamId === 7)!;
    const received = rows.find(row => row.type === "pcm-frame-received" && row.streamId === 7)!;
    expect(decoded.callbackOrder).toBe(received.callbackOrder);
    expect(decoded.seq as number).toBeLessThan(received.seq as number);
    expect(diagnostic?.firstSeq).toBe(1);
    expect(diagnostic?.lostEvents).toBe(0);
    expect(rows.every(row => typeof row.seq === "number")).toBe(true);
    expect(diagnostic?.performanceTimeOriginMs).toBeTypeOf("number");
    expect(window.__couchCoopAudioDiagProbe?.()).toBe(true);
    expect(render.sent.map(s => JSON.parse(s)).some(message => message.kind === "clock")).toBe(true);
    engine.setSeatUrl("ws://host/ws?seat=S&lane=audio");
    expect(context.sources[0].stopped).toBe(true);
    expect(sockets[2].url).toBe("ws://host/ws?seat=S&lane=audio");
    expect(sockets[3].url).toBe("ws://host/audio");
    sockets[2].emit("open"); sockets[3].emit("open");
    sockets[2].emit("message", JSON.stringify({ kind: "volumes", snapshot: true, master: 1, sfx: 1, bgm: 0, ambience: 0, godotMasterDb: 0, godotSfxDb: 0 }));
    const reconnected = window.__couchCoopAudioDiag?.().events as Array<Record<string, unknown>>;
    const newSeat = reconnected.filter(row => row.type === "seat-parse-complete").at(-1)!;
    expect(newSeat.connectionId).not.toBe(first.connectionId);
    seat.emit("message", JSON.stringify({ kind: "sfx", keyId: play.keyId, key: play.key, t: 1, pitch: 1, volume: 1 }));
    render.emit("message", laneFrame());
    await Promise.resolve();
    expect(sockets[3].sent.map(s => JSON.parse(s)).some(message => message.kind === "play")).toBe(false);
    expect(context.sources).toHaveLength(2);
    engine.stop();
    expect(await engine.unlock()).toBe(true);
    engine.start();
    expect(sockets[4].url).toBe("ws://host/ws?seat=S&lane=audio");
    for (let i = 0; i < 1030; i++) sockets[5].emit("message", JSON.stringify({ kind: "clock", hostUs: i, sentUs: i }));
    const bounded = window.__couchCoopAudioDiag?.();
    expect((bounded?.events as unknown[]).length).toBe(1024);
    expect(bounded?.firstSeq).toBe((bounded?.lastSeq as number) - 1023);
    expect(bounded?.lostEvents).toBe((bounded?.firstSeq as number) - 1);
    engine.dispose();
    history.replaceState({}, "", priorUrl);
  });

  it("schedules a first-sight stream before its deferred WAV fetch and cancels the fetch on stop", async () => {
    const context = new FakeContext(), sockets: FakeSocket[] = [];
    const keyId = "ac148f6ddbd27aba877991055c5a5431";
    const Ctor = class extends FakeSocket { constructor(url: string) { super(url); sockets.push(this); } } as unknown as typeof WebSocket;
    const fetcher = vi.fn(async (input: RequestInfo | URL) => String(input) === "/audio/takes"
      ? new Response(JSON.stringify({ schema: 1, bankset: "b", keys: [] }))
      : new Response(new Uint8Array([1, 2, 3])));
    const engine = createAudioEngine({ seatUrl: "ws://host/ws?seat=R&lane=audio", renderUrl: "ws://host/audio", indexUrl: "/audio/takes", WebSocketCtor: Ctor, fetcher,
      audioEnv: { createPrelude: () => ({ play: async () => {}, pause() {}, removeAttribute() {} } as unknown as HTMLAudioElement), createContext: () => context as unknown as AudioContextLike }
    });
    await engine.unlock(); engine.start();
    const [seat, render] = sockets; seat.emit("open"); render.emit("open");
    seat.emit("message", JSON.stringify({ kind: "volumes", snapshot: true, master: 1, sfx: 1, bgm: 0, ambience: 0, godotMasterDb: 0, godotSfxDb: 0 }));
    seat.emit("message", JSON.stringify({ kind: "sfx", keyId, key: "event:/sfx/ui/clicks/ui_hover", t: 1, pitch: 1, volume: 1 }));
    await new Promise(resolve => setTimeout(resolve, 0));
    render.emit("message", JSON.stringify({ kind: "take-start", keyId, streamId: 7 }));
    render.emit("message", takeFrame());
    render.emit("message", JSON.stringify({ kind: "take-ready", keyId, streamId: 7, url: `/audio/take/1/b/${keyId}.wav` }));
    expect(context.sources).toHaveLength(1);
    expect(fetcher.mock.calls.map(([url]) => String(url))).not.toContain(`/audio/take/1/b/${keyId}.wav`);
    engine.stop();
    await new Promise(resolve => setTimeout(resolve, 0));
    expect(fetcher.mock.calls.map(([url]) => String(url))).not.toContain(`/audio/take/1/b/${keyId}.wav`);
    engine.dispose();
  });

  it("fetches and plays a ready-only take when the host already has its WAV", async () => {
    const context = new FakeContext(), sockets: FakeSocket[] = [];
    const keyId = "ac148f6ddbd27aba877991055c5a5431";
    const url = `/audio/take/1/b/${keyId}.wav`;
    const Ctor = class extends FakeSocket { constructor(socketUrl: string) { super(socketUrl); sockets.push(this); } } as unknown as typeof WebSocket;
    const fetcher = vi.fn(async (input: RequestInfo | URL) => String(input) === "/audio/takes"
      ? new Response(JSON.stringify({ schema: 1, bankset: "b", keys: [] }))
      : new Response(new Uint8Array([1, 2, 3])));
    const engine = createAudioEngine({ seatUrl: "ws://host/ws?seat=R&lane=audio", renderUrl: "ws://host/audio", indexUrl: "/audio/takes", WebSocketCtor: Ctor, fetcher,
      audioEnv: { createPrelude: () => ({ play: async () => {}, pause() {}, removeAttribute() {} } as unknown as HTMLAudioElement), createContext: () => context as unknown as AudioContextLike }
    });
    await engine.unlock(); engine.start();
    const [seat, render] = sockets; seat.emit("open"); render.emit("open");
    seat.emit("message", JSON.stringify({ kind: "volumes", snapshot: true, master: 1, sfx: 1, bgm: 0, ambience: 0, godotMasterDb: 0, godotSfxDb: 0 }));
    seat.emit("message", JSON.stringify({ kind: "sfx", keyId, key: "event:/sfx/ui/clicks/ui_hover", t: 1, pitch: .75, volume: .5 }));
    await new Promise(resolve => setTimeout(resolve, 0));
    expect(render.sent.map(value => JSON.parse(value)).some(message => message.kind === "play" && message.keyId === keyId)).toBe(true);
    render.emit("message", JSON.stringify({ kind: "take-ready", keyId, streamId: 7, url }));
    await new Promise(resolve => setTimeout(resolve, 0));
    expect(fetcher.mock.calls.map(([input]) => String(input))).toContain(url);
    expect(context.sources).toHaveLength(1);
    expect(context.sources[0].playbackRate.value).toBe(.75);
    engine.dispose();
  });

  it("plays a ready-only take after reload with a receiver-sensitive browser fetch", async () => {
    const originalFetch = globalThis.fetch;
    const context = new FakeContext(), sockets: FakeSocket[] = [];
    const keyId = "ac148f6ddbd27aba877991055c5a5431";
    const url = `/audio/take/1/b/${keyId}.wav`;
    const fetcher = vi.fn(async function (this: unknown, input: RequestInfo | URL, _init?: RequestInit) {
      if (this !== globalThis) throw new TypeError("Illegal invocation");
      return String(input) === "/audio/takes"
        ? new Response(JSON.stringify({ schema: 1, bankset: "b", keys: [] }))
        : new Response(new Uint8Array([1, 2, 3]));
    });
    globalThis.fetch = fetcher as typeof fetch;
    const Ctor = class extends FakeSocket { constructor(socketUrl: string) { super(socketUrl); sockets.push(this); } } as unknown as typeof WebSocket;
    const engine = createAudioEngine({ seatUrl: "ws://host/ws?seat=R&lane=audio", renderUrl: "ws://host/audio", indexUrl: "/audio/takes", WebSocketCtor: Ctor,
      audioEnv: { createPrelude: () => ({ play: async () => {}, pause() {}, removeAttribute() {} } as unknown as HTMLAudioElement), createContext: () => context as unknown as AudioContextLike }
    });
    try {
      await engine.unlock(); engine.start();
      const [seat, render] = sockets; seat.emit("open"); render.emit("open");
      seat.emit("message", JSON.stringify({ kind: "volumes", snapshot: true, master: 1, sfx: 1, bgm: 0, ambience: 0, godotMasterDb: 0, godotSfxDb: 0 }));
      seat.emit("message", JSON.stringify({ kind: "sfx", keyId, key: "event:/sfx/ui/clicks/ui_hover", t: 1, pitch: 1, volume: 1 }));
      await new Promise(resolve => setTimeout(resolve, 0));
      expect(render.sent.map(value => JSON.parse(value)).some(message => message.kind === "play" && message.keyId === keyId)).toBe(true);
      render.emit("message", JSON.stringify({ kind: "take-ready", keyId, streamId: 7, url }));
      await new Promise(resolve => setTimeout(resolve, 0));
      expect(fetcher.mock.calls.map(([input]) => String(input))).toContain("/audio/takes");
      expect(fetcher.mock.calls.map(([input]) => String(input))).toContain(url);
      expect(context.sources).toHaveLength(1);
    } finally {
      engine.dispose();
      globalThis.fetch = originalFetch;
    }
  });

  it("records why a matching ready-only take cannot decode", async () => {
    const priorUrl = location.href;
    history.replaceState({}, "", "?audioDiag=1");
    const context = new FakeContext(), sockets: FakeSocket[] = [];
    context.decodeAudioData = vi.fn(async () => { throw new Error("invalid WAV"); });
    const keyId = "ac148f6ddbd27aba877991055c5a5431";
    const Ctor = class extends FakeSocket { constructor(socketUrl: string) { super(socketUrl); sockets.push(this); } } as unknown as typeof WebSocket;
    const fetcher = vi.fn(async (input: RequestInfo | URL) => String(input) === "/audio/takes"
      ? new Response(JSON.stringify({ schema: 1, bankset: "b", keys: [keyId] }))
      : new Response(new Uint8Array([1, 2, 3])));
    const engine = createAudioEngine({ seatUrl: "ws://host/ws?seat=R&lane=audio", renderUrl: "ws://host/audio", indexUrl: "/audio/takes", WebSocketCtor: Ctor, fetcher,
      audioEnv: { createPrelude: () => ({ play: async () => {}, pause() {}, removeAttribute() {} } as unknown as HTMLAudioElement), createContext: () => context as unknown as AudioContextLike }
    });
    await engine.unlock(); engine.start();
    const [seat, render] = sockets; seat.emit("open"); render.emit("open");
    seat.emit("message", JSON.stringify({ kind: "volumes", snapshot: true, master: 1, sfx: 1, bgm: 0, ambience: 0, godotMasterDb: 0, godotSfxDb: 0 }));
    seat.emit("message", JSON.stringify({ kind: "sfx", keyId, key: "event:/sfx/ui/clicks/ui_hover", t: 1, pitch: 1, volume: 1 }));
    await new Promise(resolve => setTimeout(resolve, 0));
    expect(render.sent.map(value => JSON.parse(value)).some(message => message.kind === "play" && message.keyId === keyId)).toBe(true);
    render.emit("message", JSON.stringify({ kind: "take-ready", keyId, streamId: 7, url: `/audio/take/1/b/${keyId}.wav` }));
    await new Promise(resolve => setTimeout(resolve, 0));
    const events = window.__couchCoopAudioDiag?.().events as Array<Record<string, unknown>>;
    expect(events.find(event => event.type === "take-ready-received")).toMatchObject({ streamTracked: false, pendingCount: 1 });
    expect(events.find(event => event.type === "take-get-failed" && event.reason === "take-ready")).toMatchObject({ stage: "decode", error: "invalid WAV" });
    expect(events.find(event => event.type === "take-ready-get-result")).toMatchObject({ decoded: false, running: true });
    expect(context.sources).toHaveLength(0);
    engine.dispose();
    history.replaceState({}, "", priorUrl);
  });

  it("uses a warmed index take after reload without requesting a host render", async () => {
    const context = new FakeContext(), sockets: FakeSocket[] = [];
    const keyId = "ac148f6ddbd27aba877991055c5a5431";
    const Ctor = class extends FakeSocket { constructor(url: string) { super(url); sockets.push(this); } } as unknown as typeof WebSocket;
    const fetcher = vi.fn(async (input: RequestInfo | URL) => String(input) === "/audio/takes"
      ? new Response(JSON.stringify({ schema: 1, bankset: "warm-bank", keys: [keyId] }))
      : new Response(new Uint8Array([1, 2, 3])));
    const engine = createAudioEngine({ seatUrl: "ws://host/ws?seat=R&lane=audio", renderUrl: "ws://host/audio", indexUrl: "/audio/takes", WebSocketCtor: Ctor, fetcher,
      audioEnv: { createPrelude: () => ({ play: async () => {}, pause() {}, removeAttribute() {} } as unknown as HTMLAudioElement), createContext: () => context as unknown as AudioContextLike }
    });
    await engine.unlock(); engine.start();
    const [seat, render] = sockets; seat.emit("open"); render.emit("open");
    seat.emit("message", JSON.stringify({ kind: "volumes", snapshot: true, master: 1, sfx: 1, bgm: 1, ambience: 1, godotMasterDb: 0, godotSfxDb: 0 }));
    seat.emit("message", JSON.stringify({ kind: "sfx", keyId, key: "event:/sfx/ui/clicks/ui_hover", t: Date.now(), pitch: .8, volume: .5 }));
    await new Promise(resolve => setTimeout(resolve, 0));
    expect(context.sources).toHaveLength(1);
    expect(context.sources[0].playbackRate.value).toBe(.8);
    expect(render.sent.map(s => JSON.parse(s)).some(message => message.kind === "play")).toBe(false);
    expect(fetcher.mock.calls.map(([url]) => String(url))).toContain(`/audio/take/1/warm-bank/${keyId}.wav`);
    engine.dispose();
  });

  it("fetches TmpSfx through the relative path and session-versioned host route", async () => {
    const context = new FakeContext(), sockets: FakeSocket[] = [];
    const Ctor = class extends FakeSocket { constructor(url: string) { super(url); sockets.push(this); } } as unknown as typeof WebSocket;
    const fetcher = vi.fn(async (input: RequestInfo | URL) => String(input) === "/audio/takes"
      ? new Response(JSON.stringify({ schema: 1, bankset: "b", keys: [] }))
      : new Response(new Uint8Array([1, 2, 3])));
    const { publishAssetVersion, __resetAssetVersionForTest } = await import("@/join/assetVersion");
    publishAssetVersion("tmp-build-9");
    const engine = createAudioEngine({ seatUrl: "ws://host/ws?seat=R&lane=audio", renderUrl: "ws://host/audio", indexUrl: "/audio/takes", WebSocketCtor: Ctor, fetcher,
      audioEnv: { createPrelude: () => ({ play: async () => {}, pause() {}, removeAttribute() {} } as unknown as HTMLAudioElement), createContext: () => context as unknown as AudioContextLike }
    });
    await engine.unlock(); engine.start();
    const [seat] = sockets; seat.emit("open");
    seat.emit("message", JSON.stringify({ kind: "volumes", snapshot: true, master: 0, sfx: 0, bgm: 0, ambience: 0, godotMasterDb: -6, godotSfxDb: -12 }));
    seat.emit("message", JSON.stringify({ kind: "tmpsfx", resPath: "res://debug_audio/card_deal.mp3", t: Date.now(), pitch: 1.2, volume: .5 }));
    await new Promise(resolve => setTimeout(resolve, 0));
    expect(fetcher.mock.calls.map(([url]) => String(url))).not.toContain("/audio/tmpsfx/debug_audio%2Fcard_deal.mp3?b=tmp-build-9");
    expect(context.sources).toHaveLength(0);
    seat.emit("message", JSON.stringify({ kind: "volumes", snapshot: false, master: 1, sfx: 1 }));
    seat.emit("message", JSON.stringify({ kind: "tmpsfx", resPath: "res://debug_audio/card_deal.mp3", t: Date.now(), pitch: 1.2, volume: .5 }));
    await new Promise(resolve => setTimeout(resolve, 0));
    expect(fetcher.mock.calls.map(([url]) => String(url))).toContain("/audio/tmpsfx/debug_audio%2Fcard_deal.mp3?b=tmp-build-9");
    expect(context.sources).toHaveLength(1);
    expect(context.gains.some(g => Math.abs(g.gain.value - 10 ** (-18 / 20) * .5) < 1e-8)).toBe(true);
    engine.dispose(); __resetAssetVersionForTest();
  });

  it("drops an old-seat TmpSfx fetch that resolves after a seat switch", async () => {
    const context = new FakeContext(), sockets: FakeSocket[] = [];
    let resolveFetch!: (response: Response) => void;
    const Ctor = class extends FakeSocket { constructor(url: string) { super(url); sockets.push(this); } } as unknown as typeof WebSocket;
    const fetcher = vi.fn(async (input: RequestInfo | URL) => String(input) === "/audio/takes"
      ? new Response(JSON.stringify({ schema: 1, bankset: "b", keys: [] }))
      : await new Promise<Response>(resolve => { resolveFetch = resolve; }));
    const engine = createAudioEngine({ seatUrl: "ws://host/ws?seat=R&lane=audio", renderUrl: "ws://host/audio", indexUrl: "/audio/takes", WebSocketCtor: Ctor, fetcher,
      audioEnv: { createPrelude: () => ({ play: async () => {}, pause() {}, removeAttribute() {} } as unknown as HTMLAudioElement), createContext: () => context as unknown as AudioContextLike }
    });
    await engine.unlock(); engine.start();
    const [seat] = sockets; seat.emit("open");
    seat.emit("message", JSON.stringify({ kind: "volumes", snapshot: true, master: 1, sfx: 1, bgm: 1, ambience: 1, godotMasterDb: 0, godotSfxDb: 0 }));
    seat.emit("message", JSON.stringify({ kind: "tmpsfx", resPath: "res://debug_audio/card_deal.mp3", t: 1, pitch: 1, volume: 1 }));
    await Promise.resolve();
    engine.setSeatUrl("ws://host/ws?seat=S&lane=audio");
    resolveFetch(new Response(new Uint8Array([1, 2, 3])));
    await new Promise(resolve => setTimeout(resolve, 0));
    expect(context.sources).toHaveLength(0);
    engine.dispose();
  });
});

describe("main audio request dedupe and render reconnect", () => {
  const keyId = "ac148f6ddbd27aba877991055c5a5431";
  let engine: AudioEngineHandle;
  beforeEach(() => vi.useFakeTimers({ toFake: ["setTimeout", "clearTimeout", "performance"] }));
  afterEach(() => { engine?.dispose(); vi.useRealTimers(); });

  async function setup(onDiagnostic?: (type: string, fields: Record<string, unknown>) => void) {
    const context = new FakeContext(), sockets: FakeSocket[] = [], unavailable = vi.fn();
    context.state = "running";
    const Ctor = class extends FakeSocket { constructor(url: string) { super(url); sockets.push(this); } } as unknown as typeof WebSocket;
    const fetcher = vi.fn(async (input: RequestInfo | URL) => String(input) === "/audio/takes"
      ? new Response(JSON.stringify({ schema: 1, bankset: "b", keys: [] }))
      : new Response(new Uint8Array([1, 2, 3])));
    engine = createMainAudioEngine({ seatUrl: "ws://host/ws?seat=R&lane=audio", renderUrl: "ws://host/audio", indexUrl: "/audio/takes",
      context: context as unknown as AudioContextLike, WebSocketCtor: Ctor, fetcher, onUnavailable: unavailable, onDiagnostic });
    engine.start();
    const [seat, render] = sockets; seat.emit("open"); render.emit("open");
    seat.emit("message", JSON.stringify({ kind: "volumes", snapshot: true, master: 1, sfx: 1, bgm: 1, ambience: 1, godotMasterDb: 0, godotSfxDb: 0 }));
    await vi.advanceTimersByTimeAsync(0);
    const cue = (pitch = 1) => seat.emit("message", JSON.stringify({ kind: "sfx", keyId, key: "event:/sfx/ui/clicks/ui_hover", t: 1, pitch, volume: 1 }));
    const plays = (socket = render) => socket.sent.map(value => JSON.parse(value)).filter(message => message.kind === "play");
    const ready = (socket = render) => socket.emit("message", JSON.stringify({ kind: "take-ready", keyId, streamId: 7, url: `/audio/take/1/b/${keyId}.wav` }));
    return { context, sockets, seat, render, unavailable, fetcher, cue, plays, ready };
  }

  it("updates keep-alive only on lane activity transitions and preserves PCM and lane stop", async () => {
    const update = vi.fn();
    const keepAliveSpy = vi.spyOn(keepAlive, "createKeepAlive").mockReturnValue({ update, dispose() {} });
    try {
      const { context, render } = await setup();
      update.mockClear();
      const block = laneFrame(), data = new DataView(block);
      const samples = [-32768, 32767, -1, 1, 0, 12345, -23456];
      for (let i = 0; i < 1024; i++) data.setInt16(36 + i * 2, samples[i % samples.length], true);
      render.emit("message", block);
      const buffer = context.sources[0].buffer!;
      for (let channel = 0; channel < 2; channel++) expect(buffer.getChannelData(channel)).toEqual(
        Float32Array.from({ length: 512 }, (_, i) => samples[(i * 2 + channel) % samples.length] / 32768));
      context.currentTime += 512 / 48_000;
      render.emit("message", laneFrame(1, 1_010_667n));
      expect(update).toHaveBeenCalledTimes(1);
      context.sources[0].onended?.(); expect(update).toHaveBeenCalledTimes(1);
      context.sources[1].onended?.(); expect(update).toHaveBeenCalledTimes(2);
      render.emit("message", laneFrame(2, 1_021_333n));
      expect(update).toHaveBeenCalledTimes(3);
      const stop = laneFrame(3); new DataView(stop).setUint8(6, 4);
      render.emit("message", stop);
      expect(context.sources[2].stopped).toBe(true); expect(context.sources).toHaveLength(3);
      expect(update).toHaveBeenCalledTimes(4);
      render.emit("message", stop); expect(update).toHaveBeenCalledTimes(4);
    } finally { engine?.dispose(); keepAliveSpy.mockRestore(); }
  });

  it.each([false, true])("drops stale live blocks and resets the baseline on reconnect (diag: %s)", async diagnostics => {
    const mark = vi.fn();
    const { context, render, sockets } = await setup(diagnostics ? mark : undefined);
    render.emit("message", laneFrame(0));
    render.emit("message", laneFrame(1, 800_000n));
    expect(context.sources).toHaveLength(1);
    render.emit("message", laneFrame(2));
    expect(context.sources).toHaveLength(2);
    if (diagnostics) expect(mark.mock.calls.filter(([type]) => type === "lane-stale-drop")).toEqual([
      ["lane-stale-drop", expect.objectContaining({ lane: 1, block: 2, count: 1, maxLateMs: 200 })]
    ]);
    render.emit("close", { code: 1006 }); await vi.advanceTimersByTimeAsync(250);
    sockets[2].emit("open"); sockets[2].emit("message", laneFrame(0, 800_000n));
    expect(context.sources).toHaveLength(3);
    expect(context.sources.slice(0, 2).every(source => source.stopped)).toBe(true);
  });

  it.each([false, true])("sends one play for ten cold cues and plays only the newest follow-up (stream: %s)", async stream => {
    const { context, render, cue, plays, ready } = await setup();
    cue(.5); await vi.advanceTimersByTimeAsync(0);
    if (stream) {
      render.emit("message", JSON.stringify({ kind: "take-start", keyId, streamId: 7 }));
    }
    for (let i = 1; i < 10; i++) cue(.5 + i / 10);
    await vi.advanceTimersByTimeAsync(0);
    expect(plays()).toHaveLength(1);
    if (stream) render.emit("message", takeFrame());
    ready(); await vi.advanceTimersByTimeAsync(0);
    expect(context.sources).toHaveLength(2);
    expect(context.sources[0].playbackRate.value).toBe(.5);
    expect(context.sources[1].playbackRate.value).toBe(1.4);
  });

  it.each([false, true])("discards a follow-up older than 250 ms (stream: %s)", async stream => {
    const { context, render, cue, ready } = await setup();
    cue(); cue(1.5); await vi.advanceTimersByTimeAsync(0);
    if (stream) { render.emit("message", JSON.stringify({ kind: "take-start", keyId, streamId: 7 })); render.emit("message", takeFrame()); }
    await vi.advanceTimersByTimeAsync(251); ready(); await vi.advanceTimersByTimeAsync(0);
    expect(context.sources).toHaveLength(1);
  });

  it("keeps the newest fresh follow-up when an earlier follow-up has expired", async () => {
    const { context, cue, ready } = await setup();
    cue(.5); cue(.8); await vi.advanceTimersByTimeAsync(200);
    cue(1.7); await vi.advanceTimersByTimeAsync(100);
    ready(); await vi.advanceTimersByTimeAsync(0);
    expect(context.sources).toHaveLength(2);
    expect(context.sources.map(source => source.playbackRate.value)).toEqual([.5, 1.7]);
  });

  it("allows a refused key to request another play", async () => {
    const { render, cue, plays } = await setup();
    cue(); await vi.advanceTimersByTimeAsync(0);
    render.emit("message", JSON.stringify({ kind: "unavailable", keyId, reason: "audio-play-capacity" }));
    cue(); await vi.advanceTimersByTimeAsync(0);
    expect(plays()).toHaveLength(2);
  });

  it("reopens after 1006 while preserving the seat, cached voices, volumes and store", async () => {
    const { context, sockets, seat, render, unavailable, cue, ready, plays } = await setup();
    render.emit("message", JSON.stringify({ kind: "hello", schema: 1, bankset: "b" }));
    await vi.advanceTimersByTimeAsync(0);
    cue(); await vi.advanceTimersByTimeAsync(0); ready(); await vi.advanceTimersByTimeAsync(0);
    render.emit("message", laneFrame());
    const cached = context.sources[0], lane = context.sources[1];
    render.emit("close", { code: 1006 });
    await vi.advanceTimersByTimeAsync(249); expect(sockets).toHaveLength(2);
    await vi.advanceTimersByTimeAsync(1); expect(sockets).toHaveLength(3);
    expect(seat.readyState).toBe(FakeSocket.OPEN); expect(unavailable).not.toHaveBeenCalled();
    expect(cached.stopped).toBe(false); expect(lane.stopped).toBe(true);
    const reopened = sockets[2]; reopened.emit("open");
    reopened.emit("message", JSON.stringify({ kind: "hello", schema: 1, bankset: "b" }));
    expect(JSON.parse(reopened.sent[0])).toMatchObject({ kind: "lanes", music: true, ambience: true, loops: true });
    cue(); await vi.advanceTimersByTimeAsync(0);
    expect(context.sources).toHaveLength(3); expect(plays(reopened)).toHaveLength(0);
    render.emit("message", laneFrame()); expect(context.sources).toHaveLength(3);
  });

  it("clears pending requests and stops take streams before reopening", async () => {
    const { context, sockets, render, cue, plays, unavailable } = await setup();
    cue(); cue(1.5); await vi.advanceTimersByTimeAsync(0);
    render.emit("message", JSON.stringify({ kind: "take-start", keyId, streamId: 7 }));
    const partial = takeFrame(); new DataView(partial).setUint8(6, 1);
    render.emit("message", partial);
    const disconnect = vi.spyOn(context.gains.at(-2)!, "disconnect");
    render.emit("close", { code: 1006 }); await vi.advanceTimersByTimeAsync(250);
    expect(context.sources[0].stopped).toBe(true); expect(disconnect).toHaveBeenCalled();
    const reopened = sockets[2]; reopened.emit("open");
    cue(); await vi.advanceTimersByTimeAsync(0); expect(plays(reopened)).toHaveLength(1);
    reopened.emit("message", JSON.stringify({ kind: "take-ready", keyId, streamId: 7, url: `/audio/take/1/b/${keyId}.wav` }));
    await vi.advanceTimersByTimeAsync(0); expect(context.sources).toHaveLength(2);
    expect(context.sources[1].playbackRate.value).toBe(1);
    expect(unavailable).not.toHaveBeenCalled();
  });

  it("fetches the take index once when the first lane reports its bankset", async () => {
    const { render, fetcher } = await setup();
    const indexFetches = () => fetcher.mock.calls.filter(([input]) => input === "/audio/takes").length;
    expect(indexFetches()).toBe(1);
    render.emit("message", JSON.stringify({ kind: "hello", schema: 1, bankset: "b" }));
    await vi.advanceTimersByTimeAsync(0);
    expect(indexFetches()).toBe(1);
  });

  it("forgets the previous bankset on restart without rebuilding for the first hello", async () => {
    const { sockets, render, fetcher } = await setup();
    render.emit("message", JSON.stringify({ kind: "hello", schema: 1, bankset: "b" }));
    await vi.advanceTimersByTimeAsync(0);
    engine.stop(); engine.start();
    const restarted = sockets[3]; restarted.emit("open");
    const indexFetches = () => fetcher.mock.calls.filter(([input]) => input === "/audio/takes").length;
    const before = indexFetches();
    restarted.emit("message", JSON.stringify({ kind: "hello", schema: 1, bankset: "c" }));
    await vi.advanceTimersByTimeAsync(0);
    expect(indexFetches()).toBe(before);
  });

  it("rebuilds the take store when a reopened lane reports a changed bankset", async () => {
    const { context, sockets, render, cue, ready, plays, fetcher } = await setup();
    render.emit("message", JSON.stringify({ kind: "hello", schema: 1, bankset: "b" }));
    await vi.advanceTimersByTimeAsync(0);
    cue(); await vi.advanceTimersByTimeAsync(0); ready(); await vi.advanceTimersByTimeAsync(0);
    const cached = context.sources[0];
    render.emit("close", { code: 1006 }); await vi.advanceTimersByTimeAsync(250);
    const reopened = sockets[2]; reopened.emit("open");
    const indexFetches = () => fetcher.mock.calls.filter(([input]) => input === "/audio/takes").length;
    const before = indexFetches();
    reopened.emit("message", JSON.stringify({ kind: "hello", schema: 1, bankset: "c" }));
    await vi.advanceTimersByTimeAsync(0); expect(indexFetches()).toBe(before + 1);
    cue(); await vi.advanceTimersByTimeAsync(0);
    expect(plays(reopened)).toHaveLength(1); expect(context.sources).toHaveLength(1); expect(cached.stopped).toBe(false);
  });

  it.each([1003, 1007, 1008, 1009])("reports fatal close %s once without a retry", async code => {
    const { sockets, render, unavailable } = await setup();
    render.emit("error"); expect(unavailable).not.toHaveBeenCalled();
    render.emit("close", { code }); render.emit("close", { code });
    await vi.advanceTimersByTimeAsync(5000);
    expect(unavailable).toHaveBeenCalledOnce(); expect(sockets).toHaveLength(2);
  });

  it("reports failure after three failed reopen attempts", async () => {
    const { sockets, unavailable } = await setup();
    for (const delay of [250, 1000, 4000]) {
      sockets.at(-1)!.emit("close", { code: 1006 });
      expect(unavailable).not.toHaveBeenCalled();
      await vi.advanceTimersByTimeAsync(delay - 1);
      const count = sockets.length;
      await vi.advanceTimersByTimeAsync(1); expect(sockets).toHaveLength(count + 1);
    }
    sockets.at(-1)!.emit("close", { code: 1006 });
    expect(unavailable).toHaveBeenCalledOnce(); expect(sockets).toHaveLength(5);
  });

  it.each(["ready", "frames"])("resets the retry budget after recovery through %s", async recovery => {
    const { sockets, render, ready, unavailable } = await setup();
    render.emit("close", { code: 1006 }); await vi.advanceTimersByTimeAsync(250);
    const reopened = sockets[2]; reopened.emit("open");
    if (recovery === "ready") ready(reopened);
    else for (let i = 0; i < 256; i++) reopened.emit("message", laneFrame());
    reopened.emit("close", { code: 1006 }); await vi.advanceTimersByTimeAsync(250);
    expect(sockets).toHaveLength(4); expect(unavailable).not.toHaveBeenCalled();
  });

  it("does not reset the retry budget before the 256th binary frame", async () => {
    const { sockets, render } = await setup();
    render.emit("close", { code: 1006 }); await vi.advanceTimersByTimeAsync(250);
    const reopened = sockets[2]; reopened.emit("open");
    for (let i = 0; i < 255; i++) reopened.emit("message", laneFrame());
    reopened.emit("close", { code: 1006 }); await vi.advanceTimersByTimeAsync(999);
    expect(sockets).toHaveLength(3);
    await vi.advanceTimersByTimeAsync(1); expect(sockets).toHaveLength(4);
  });

  it.each(["stop", "dispose", "start", "seat"])("clears a pending retry on %s", async action => {
    const { sockets, render, unavailable } = await setup();
    render.emit("close", { code: 1006 });
    if (action === "seat") engine.setSeatUrl("ws://host/ws?seat=S&lane=audio");
    else if (action === "start") engine.start();
    else if (action === "dispose") engine.dispose();
    else engine.stop();
    const count = sockets.length;
    await vi.advanceTimersByTimeAsync(5000);
    expect(sockets).toHaveLength(count); expect(unavailable).not.toHaveBeenCalled();
  });

  it("does not reopen while the page is hidden", async () => {
    const { sockets, render } = await setup();
    const visibility = Object.getOwnPropertyDescriptor(document, "visibilityState");
    render.emit("close", { code: 1006 });
    Object.defineProperty(document, "visibilityState", { configurable: true, value: "hidden" });
    try { await vi.advanceTimersByTimeAsync(250); expect(sockets).toHaveLength(2); }
    finally { if (visibility) Object.defineProperty(document, "visibilityState", visibility); else Reflect.deleteProperty(document, "visibilityState"); }
  });
});


describe("main audio lane credit", () => {
  it.each(["", "?audioCredit=0"])("negotiates and acknowledges only when enabled (%s)", search => {
    const priorUrl = location.href;
    history.replaceState({}, "", search || location.pathname);
    const context = new FakeContext(), sockets: FakeSocket[] = [];
    context.state = "running";
    const Ctor = class extends FakeSocket { constructor(url: string) { super(url); sockets.push(this); } } as unknown as typeof WebSocket;
    const engine = createMainAudioEngine({ seatUrl: "ws://host/ws?seat=R&lane=audio", renderUrl: "ws://host/audio",
      indexUrl: "/audio/takes", WebSocketCtor: Ctor, context: context as unknown as AudioContextLike,
      fetcher: vi.fn(async () => new Response(JSON.stringify({ schema: 1, bankset: "b", keys: [] }))) });
    try {
      engine.start();
      const [seat, render] = sockets; seat.emit("open"); render.emit("open");
      const lastLanes = (socket: FakeSocket) => socket.sent.map(value => JSON.parse(value)).filter(message => message.kind === "lanes").at(-1);
      expect(lastLanes(render)).toEqual({ kind: "lanes", music: false, ambience: false, loops: false });
      seat.emit("message", JSON.stringify({ kind: "volumes", snapshot: true, master: 1, sfx: 1, bgm: 1, ambience: 1 }));
      expect(lastLanes(render)).toEqual({ kind: "lanes", music: true, ambience: true, loops: true,
        ...(search ? {} : { credit: true }) });
      for (let i = 0; i < 16; i++) render.emit("message", laneFrame(i));
      expect(render.sent.map(value => JSON.parse(value)).filter(message => message.kind === "lane-ack"))
        .toEqual(search ? [] : [{ kind: "lane-ack", frames: 16 }]);
      engine.stop(); engine.start(); sockets[2].emit("open"); sockets[3].emit("open");
      expect(lastLanes(sockets[3])).toEqual({ kind: "lanes", music: true, ambience: true, loops: true,
        ...(search ? {} : { credit: true }) });
      for (let i = 0; i < 16; i++) sockets[3].emit("message", laneFrame(i));
      expect(sockets[3].sent.map(value => JSON.parse(value)).filter(message => message.kind === "lane-ack"))
        .toEqual(search ? [] : [{ kind: "lane-ack", frames: 16 }]);
      sockets[2].emit("message", JSON.stringify({ kind: "volumes", snapshot: true, master: 0, sfx: 1, bgm: 1, ambience: 1 }));
      expect(lastLanes(sockets[3])).toEqual({ kind: "lanes", music: false, ambience: false, loops: false });
    } finally { engine.dispose(); history.replaceState({}, "", priorUrl); }
  });
});
