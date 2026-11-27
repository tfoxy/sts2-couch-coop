import { describe, expect, it, vi } from "vitest";
import { createAudioEngine } from "../audioEngine";
import { createMainAudioEngine } from "../mainEngine";
import type { AudioContextLike } from "../audioUnlock";
import { FakeContext, FakeSocket } from "./fakes";

const seatUrl = "ws://host/ws?seat=R&lane=audio";
const cue = { kind: "tmpsfx", resPath: "res://debug_audio/test.mp3", t: 123, volume: .5, pitch: 1.5 };
const volumes = { kind: "volumes", snapshot: true, master: 1, sfx: 1, godotMasterDb: -6, godotSfxDb: -6 };
const flush = () => new Promise(resolve => setTimeout(resolve, 0));

function rig() {
  const context = new FakeContext(), sockets: FakeSocket[] = [];
  const decode = vi.spyOn(context, "decodeAudioData");
  const fetcher = vi.fn(async () => new Response(new Uint8Array([1, 2])));
  const createWorker = vi.fn(() => { throw new Error("TmpSfx does not need a worker"); });
  const WebSocketCtor = class extends FakeSocket { constructor(url: string) { super(url); sockets.push(this); } } as unknown as typeof WebSocket;
  const engine = createAudioEngine({ mode: "tmpsfx-only", seatUrl, WebSocketCtor, fetcher,
    createWorker, pathEnv: { search: "?audioPath=worklet", isSecureContext: true, hasWorker: true, hasWorklet: true, remoteHosted: false },
    audioEnv: { createContext: () => context as unknown as AudioContextLike,
      createPrelude: () => ({ play: async () => {}, pause() {}, removeAttribute() {} } as unknown as HTMLAudioElement) }
  });
  return { engine, context, sockets, fetcher, decode, createWorker };
}

describe("TmpSfx-only legacy audio", () => {
  it("opens only the seat lane, with no worker, warm fetch or lane requests", async () => {
    const r = rig();
    r.engine.start();
    expect(r.sockets).toHaveLength(0);
    await r.engine.unlock();
    expect(r.sockets).toHaveLength(0);
    r.engine.start();
    expect(r.sockets.map(s => s.url)).toEqual([seatUrl]);
    r.sockets[0].emit("open");
    expect(r.sockets[0].sent).toEqual([]);
    expect(r.fetcher).not.toHaveBeenCalled();
    expect(r.createWorker).not.toHaveBeenCalled();
    r.engine.dispose();
  });

  it("drops FMOD sfx and loops before fetching, decoding or playing", async () => {
    const r = rig();
    await r.engine.unlock(); r.engine.start();
    const seat = r.sockets[0];
    seat.emit("message", JSON.stringify(volumes));
    seat.emit("message", JSON.stringify({ kind: "sfx", keyId: "test", key: "event:/test", t: 1, pitch: 1, volume: 1 }));
    seat.emit("message", JSON.stringify({ kind: "loop", t: 2 }));
    await flush();
    expect(r.fetcher).not.toHaveBeenCalled();
    expect(r.decode).not.toHaveBeenCalled();
    expect(r.context.sources).toHaveLength(0);
    expect(seat.sent).toEqual([]);
    r.engine.dispose();
  });

  it("fetches and plays TmpSfx with Godot volumes, pitch and mute applied", async () => {
    const r = rig();
    await r.engine.unlock(); r.engine.start();
    const seat = r.sockets[0];
    seat.emit("message", JSON.stringify(cue));
    expect(r.fetcher).not.toHaveBeenCalled();
    seat.emit("message", JSON.stringify(volumes));
    seat.emit("message", JSON.stringify(cue));
    await flush();
    expect(r.fetcher).toHaveBeenCalledExactlyOnceWith("/audio/tmpsfx/debug_audio%2Ftest.mp3", { signal: expect.any(AbortSignal) });
    expect(r.decode).toHaveBeenCalledTimes(1);
    expect(r.context.sources).toHaveLength(1);
    expect(r.context.sources[0].starts).toEqual([0]);
    expect(r.context.sources[0].playbackRate.value).toBe(1.5);
    expect(r.context.gains.some(g => Math.abs(g.gain.value - .5 * 10 ** (-12 / 20)) < 1e-10)).toBe(true);
    seat.emit("message", JSON.stringify({ kind: "volumes", snapshot: false, sfx: 0 }));
    seat.emit("message", JSON.stringify(cue));
    await flush();
    expect(r.context.sources).toHaveLength(1);
    expect(r.fetcher).toHaveBeenCalledTimes(1);
    r.engine.dispose();
  });

  it("fences pending TmpSfx on stop without suspending or closing a borrowed context", async () => {
    const context = new FakeContext(); await context.resume();
    const sockets: FakeSocket[] = [];
    let finish!: (response: Response) => void;
    let signal: AbortSignal | null | undefined;
    const fetcher = vi.fn((_url: RequestInfo | URL, init?: RequestInit) => {
      signal = init?.signal;
      return new Promise<Response>(resolve => { finish = resolve; });
    });
    const engine = createMainAudioEngine({ mode: "tmpsfx-only", seatUrl, context: context as unknown as AudioContextLike,
      fetcher, WebSocketCtor: class extends FakeSocket { constructor(url: string) { super(url); sockets.push(this); } } as unknown as typeof WebSocket });
    engine.start();
    sockets[0].emit("message", JSON.stringify(volumes));
    sockets[0].emit("message", JSON.stringify(cue));
    engine.stop();
    expect(signal?.aborted).toBe(true);
    finish(new Response(new Uint8Array([1, 2]))); await flush();
    expect(context.sources).toHaveLength(0);
    expect(sockets[0].readyState).toBe(3);
    expect(context.state).toBe("running");
    engine.dispose();
    expect(context.state).toBe("running");
  });
});
