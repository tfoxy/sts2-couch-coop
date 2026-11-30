import { afterEach, describe, expect, it, vi } from "vitest";
import type { AudioTrack, OpenAudioTrackOptions } from "@godot-scene-web/render-stream-client/audio";
import { createStreamAudioEngine } from "../streamAudioEngine";
import type { AudioContextLike } from "../audioUnlock";
import { FakeContext, FakeSocket } from "./fakes";

function rig(audioDiag = false, search?: string) {
  const context = new FakeContext();
  const sockets: FakeSocket[] = [];
  const Ctor = class extends FakeSocket { constructor(url: string) { super(url); sockets.push(this); } } as unknown as typeof WebSocket;
  const close = vi.fn();
  const store = {} as AudioTrack["store"];
  const openTrack = vi.fn((options: OpenAudioTrackOptions) => ({ store: options.store ?? store,
    close() { close(); options.onClose?.(trackClosed()); }
  } as unknown as AudioTrack));
  const fetcher = vi.fn(async () => new Response(new Uint8Array([1, 2])));
  const onUnavailable = vi.fn();
  const onGestureRequired = vi.fn();
  const createContext = vi.fn(() => context as unknown as AudioContextLike);
  const audioEnv = { createContext, createPrelude: () => ({ play: async () => {}, pause() {}, removeAttribute() {} } as unknown as HTMLAudioElement) };
  const engine = createStreamAudioEngine({
    endpoint: { url: "ws://host/render-stream/R/ws", resourceBase: "http://host/render-stream/R",
      token: "a".repeat(64), viewToken: "b".repeat(64) },
    demandUrl: "ws://host/ws?seat=R&lane=stream-audio", seatUrl: "ws://host/ws?seat=R&lane=audio", WebSocketCtor: Ctor, audioEnv, openTrack,
    fetcher: fetcher as unknown as typeof fetch, onUnavailable, onGestureRequired, audioDiag,
    ...(search === undefined ? {} : { search })
  });
  return { engine, context, sockets, openTrack, close, store, fetcher, onUnavailable, onGestureRequired, audioEnv, createContext };
}
afterEach(() => { vi.restoreAllMocks(); vi.unstubAllGlobals(); delete window.__couchCoopStreamAudioDiag; });

describe("GSW stream audio negotiation", () => {
  it("advertises supported native sample codecs", async () => {
    const canPlayType = vi.spyOn(HTMLMediaElement.prototype, "canPlayType").mockReturnValue("probably");
    const r = await openedRig();
    expect(r.trackOptions.codecs).toEqual(["ogg-vorbis", "mp3"]);
    expect(canPlayType).toHaveBeenCalledWith('audio/ogg; codecs="vorbis"');
    expect(canPlayType).toHaveBeenCalledWith("audio/mpeg");
    r.engine.dispose();
  });

  it("omits codecs when neither native sample codec is supported", async () => {
    const canPlayType = vi.spyOn(HTMLMediaElement.prototype, "canPlayType").mockReturnValue("");
    const r = await openedRig();
    expect(r.trackOptions).not.toHaveProperty("codecs");
    expect(canPlayType).toHaveBeenCalledWith('audio/ogg; codecs="vorbis"');
    expect(canPlayType).toHaveBeenCalledWith("audio/mpeg");
    r.engine.dispose();
  });

  it.each([
    ['audio/ogg; codecs="vorbis"', "ogg-vorbis"], ["audio/mpeg", "mp3"]
  ])("advertises only the supported codec for %s", async (mime, codec) => {
    vi.spyOn(HTMLMediaElement.prototype, "canPlayType").mockImplementation(type => type === mime ? "maybe" : "");
    const r = await openedRig();
    expect(r.trackOptions.codecs).toEqual([codec]);
    r.engine.dispose();
  });

  it.each([[undefined, true], ["?audioCredit=0", false]] as const)(
    "resolves search %s to take credit %s", async (search, credit) => {
      const r = await openedRig(false, search);
      expect(r.trackOptions.credit).toBe(credit);
      r.engine.dispose();
    });

  it("reads the credit opt-out from the page when search is not injected", async () => {
    vi.stubGlobal("location", { search: "?audioCredit=0" });
    const r = await openedRig();
    expect(r.trackOptions.credit).toBe(false);
    r.engine.dispose();
  });

  it("omits codecs outside a DOM environment", async () => {
    vi.stubGlobal("document", undefined);
    const r = await openedRig();
    expect(r.trackOptions).not.toHaveProperty("codecs");
    r.engine.dispose();
  });

  it("retains credit and codecs across a render-ahead rebuild without probing again", async () => {
    const canPlayType = vi.spyOn(HTMLMediaElement.prototype, "canPlayType").mockReturnValue("probably");
    const r = await openedRig(false, "?audioCredit=0");
    r.createContext.mockReturnValueOnce(new FakeContext() as unknown as AudioContextLike);
    r.trackOptions.onRenderAheadStep!(renderAheadStep);
    await flush();
    expect(r.openTrack).toHaveBeenCalledTimes(2);
    for (const [options] of r.openTrack.mock.calls) {
      expect(options).toMatchObject({ credit: false, codecs: ["ogg-vorbis", "mp3"] });
    }
    expect(canPlayType).toHaveBeenCalledTimes(2);
    r.engine.dispose();
  });
});

describe("GSW stream audio lifecycle", () => {
  it("captures page-aligned stage rows in the legacy diagnostic snapshot shape when enabled", async () => {
    const r = rig(true);
    await r.engine.unlock(); r.engine.start();
    r.sockets[0].emit("message", '{"kind":"ready"}');
    const { onStage } = r.openTrack.mock.calls[0][0];
    expect(onStage).toEqual(expect.any(Function));
    const empty = window.__couchCoopStreamAudioDiag!();
    expect(empty).toEqual({ events: [], firstSeq: 1, lastSeq: 0, lostEvents: 0 });
    const stage = { type: "lane-output", handledMs: 123.5, t: 1, s: 2, made_us: 3, due_us: 4,
      sent_us: 5, contextTime: 6, voice: 7, lane: 8, stream: 9, block: 10 };
    onStage!(stage);
    onStage!({ type: "sample-start", handledMs: 124 });
    expect(window.__couchCoopStreamAudioDiag!()).toEqual({
      events: [{ seq: 1, performanceMs: 123.5, ...stage },
        { seq: 2, type: "sample-start", performanceMs: 124, handledMs: 124 }],
      firstSeq: 1, lastSeq: 2, lostEvents: 0
    });
    expect(empty.events).toEqual([]);
    r.engine.dispose();
  });

  it("omits onStage and the diagnostic global when disabled", async () => {
    const r = rig();
    await r.engine.unlock(); r.engine.start();
    r.sockets[0].emit("message", '{"kind":"ready"}');
    expect(r.openTrack.mock.calls[0][0]).not.toHaveProperty("onStage");
    expect(window.__couchCoopStreamAudioDiag).toBeUndefined();
    r.engine.dispose();
  });

  it("replaces the global ring on track opens across stops, seat changes and engine recreation", async () => {
    const r = rig(true);
    for (const stop of [r.engine.stop, () => r.engine.setSeatUrl("ws://other-seat"), r.engine.dispose]) {
      await r.engine.unlock(); r.engine.start();
      r.sockets.at(-1)!.emit("message", '{"kind":"ready"}');
      const onStage = r.openTrack.mock.calls.at(-1)![0].onStage!;
      const snapshot = window.__couchCoopStreamAudioDiag!;
      expect(snapshot()).toEqual({ events: [], firstSeq: 1, lastSeq: 0, lostEvents: 0 });
      onStage({ type: "cue", handledMs: 42 });
      stop();
      onStage({ type: "stale", handledMs: 43 });
      expect(snapshot().lastSeq).toBe(1);
    }
    const oldSnapshot = window.__couchCoopStreamAudioDiag;
    const replacement = rig(true);
    await replacement.engine.unlock(); replacement.engine.start();
    replacement.sockets[0].emit("message", '{"kind":"ready"}');
    expect(window.__couchCoopStreamAudioDiag).not.toBe(oldSnapshot);
    expect(window.__couchCoopStreamAudioDiag!()).toEqual({ events: [], firstSeq: 1, lastSeq: 0, lostEvents: 0 });
    replacement.engine.dispose();
  });

  it("waits for gesture and the host link before opening the separately credentialed track", async () => {
    const r = rig();
    r.engine.start();
    expect(r.createContext).not.toHaveBeenCalled();
    expect(r.sockets).toHaveLength(0);
    expect(await r.engine.unlock()).toBe(true);
    expect(r.sockets).toHaveLength(0);
    r.engine.start(); r.engine.start();
    expect(r.sockets.map(s => s.url)).toEqual(["ws://host/ws?seat=R&lane=stream-audio"]);
    expect(r.openTrack).not.toHaveBeenCalled();
    r.sockets[0].emit("message", '{"kind":"ready"}');
    r.sockets[0].emit("message", '{"kind":"ready"}');
    expect(r.openTrack).toHaveBeenCalledTimes(1);
    expect(r.openTrack.mock.calls[0][0]).toMatchObject({ credential: "a".repeat(64), context: r.context,
      url: "ws://host/render-stream/R/ws", workerUrl: expect.any(String), workletUrl: expect.any(String) });
    expect(r.fetcher).not.toHaveBeenCalled();
    r.engine.dispose();
  });

  it("closes both paths on hide and requires a new gesture before restarting", async () => {
    const r = rig();
    await r.engine.unlock(); r.engine.start();
    r.sockets[0].emit("message", '{"kind":"ready"}');
    vi.spyOn(document, "visibilityState", "get").mockReturnValue("hidden");
    r.engine.stop();
    expect(r.close).toHaveBeenCalledTimes(1);
    expect(r.sockets[0].readyState).toBe(3);
    expect(r.context.state).toBe("suspended");
    expect(await r.engine.unlock()).toBe(false);
    vi.restoreAllMocks();
    r.engine.start();
    expect(r.sockets).toHaveLength(1);
    await r.engine.unlock(); r.engine.start();
    expect(r.sockets).toHaveLength(2);
    r.engine.dispose(); r.engine.dispose();
    expect(r.sockets[1].readyState).toBe(3);
    expect(r.context.state).toBe("closed");
  });

  it("does not resurrect a track after toggle-off while waiting for readiness", async () => {
    const r = rig();
    await r.engine.unlock(); r.engine.start();
    r.engine.dispose();
    r.sockets[0].emit("message", '{"kind":"ready"}');
    r.sockets[0].emit("close");
    expect(r.openTrack).not.toHaveBeenCalled();
    expect(r.onUnavailable).not.toHaveBeenCalled();
    expect(await r.engine.unlock()).toBe(false);
  });

  it("fences an unlock that finishes after the viewer hides", async () => {
    const r = rig();
    let finish!: () => void;
    r.audioEnv.createPrelude = () => ({ play: () => new Promise<void>(resolve => { finish = resolve; }), pause() {}, removeAttribute() {} } as unknown as HTMLAudioElement);
    const unlocking = r.engine.unlock();
    r.engine.stop(); finish();
    await unlocking;
    r.engine.start();
    expect(r.sockets).toHaveLength(0);
    expect(r.context.state).toBe("suspended");
    r.engine.dispose();
  });

  it.each(["close", "error"])("releases the track when the demand socket emits %s", async (event) => {
    const r = rig();
    await r.engine.unlock(); r.engine.start();
    r.sockets[0].emit("message", '{"kind":"ready"}');
    r.sockets[0].emit(event); r.sockets[0].emit(event);
    expect(r.close).toHaveBeenCalledTimes(1);
    expect(r.onUnavailable).toHaveBeenCalledTimes(1);
    expect(r.context.state).toBe("suspended");
    r.engine.dispose();
  });

  it("fetches sample resources under view auth and honors no-store", async () => {
    const r = rig();
    await r.engine.unlock(); r.engine.start();
    r.sockets[0].emit("message", '{"kind":"ready"}');
    const options = r.openTrack.mock.calls[0][0];
    const hash = "c".repeat(64);
    await options.fetchAsset!(hash, { store: false, cache: "no-store" });
    expect(r.fetcher).toHaveBeenCalledWith(`http://host/render-stream/R/resources/sha256/${hash}`, {
      cache: "no-store", credentials: "omit", headers: { Authorization: `Bearer ${"b".repeat(64)}` }
    });
    await expect(options.fetchAsset!("../bank", { store: true, cache: "default" })).rejects.toThrow("Invalid audio asset hash");
    expect(r.fetcher).toHaveBeenCalledTimes(1);
    options.onClose?.({ code: 1000, reason: "closed", detail: null, by: "transport", opened: true, willReconnect: false, reconnectInMs: null });
    expect(r.close).toHaveBeenCalledTimes(1);
    r.engine.dispose();
  });
});

const audioReady = (godot: boolean) => ({ godot } as Parameters<NonNullable<OpenAudioTrackOptions["onOpen"]>>[0]);
const trackClosed = (willReconnect = false) => ({ code: 1000, reason: "closed", detail: null,
  by: "transport" as const, opened: true, willReconnect, reconnectInMs: willReconnect ? 100 : null });
const flush = () => new Promise(resolve => setTimeout(resolve, 0));

async function openedRig(audioDiag = false, search?: string) {
  const r = rig(audioDiag, search);
  await r.engine.unlock(); r.engine.start();
  r.sockets[0].emit("message", '{"kind":"ready"}');
  return { ...r, trackOptions: r.openTrack.mock.calls[0][0] };
}

const renderAheadStep = { renderAheadMs: 120, baseMs: 20, stepMs: 100 };

function pendingRebuild(r: Awaited<ReturnType<typeof openedRig>>) {
  const next = new FakeContext();
  let finish!: () => void;
  const resume = vi.spyOn(next, "resume").mockImplementation(() => new Promise<void>(resolve => {
    finish = () => { next.state = "running"; resolve(); };
  }));
  r.createContext.mockReturnValueOnce(next as unknown as AudioContextLike);
  r.trackOptions.onRenderAheadStep!(renderAheadStep);
  return { next, resume, finish: () => finish() };
}

describe("GSW render-ahead rebuild", () => {
  it("reopens with the same take store and a fresh context on the existing demand socket", async () => {
    const r = await openedRig(true);
    const next = new FakeContext();
    r.createContext.mockReturnValueOnce(next as unknown as AudioContextLike);
    r.trackOptions.onRenderAheadStep!(renderAheadStep);
    await flush();
    expect(r.context.state).toBe("closed");
    expect(r.createContext).toHaveBeenCalledTimes(2);
    expect(r.close).toHaveBeenCalledTimes(1);
    expect(r.openTrack).toHaveBeenCalledTimes(2);
    expect(r.openTrack.mock.calls[1][0]).toMatchObject({ context: next, store: r.store });
    expect(r.openTrack.mock.calls[1][0].store).toBe(r.store);
    expect(r.sockets).toHaveLength(1);
    expect(r.sockets[0].readyState).not.toBe(3);
    expect(r.fetcher).not.toHaveBeenCalled();
    expect(r.onUnavailable).not.toHaveBeenCalled();
    expect(window.__couchCoopStreamAudioDiag!().events).toContainEqual(expect.objectContaining({
      type: "render-ahead-rebuild", stepMs: 100, ok: true, reopened: true
    }));
    r.engine.stop();
    await r.engine.unlock(); r.engine.start();
    r.sockets[1].emit("message", '{"kind":"ready"}');
    expect(r.openTrack.mock.calls[2][0].context).toBe(next);
    r.engine.dispose();
    expect(next.state).toBe("closed");
  });

  it("coalesces callbacks while rebuilding and ignores repeated demand readiness", async () => {
    const r = await openedRig();
    const pending = pendingRebuild(r);
    r.trackOptions.onRenderAheadStep!(renderAheadStep);
    r.sockets[0].emit("message", '{"kind":"ready"}');
    await flush();
    expect(pending.resume).toHaveBeenCalledTimes(1);
    expect(r.createContext).toHaveBeenCalledTimes(2);
    expect(r.openTrack).toHaveBeenCalledTimes(1);
    pending.finish(); await flush();
    expect(r.openTrack).toHaveBeenCalledTimes(2);
    expect(r.onUnavailable).not.toHaveBeenCalled();
    r.engine.dispose();
  });

  it.each(["stop", "dispose", "seat", "hidden"])("does not reopen if %s invalidates a pending rebuild", async action => {
    const r = await openedRig(true);
    const pending = pendingRebuild(r);
    await flush();
    if (action === "stop") r.engine.stop();
    else if (action === "dispose") r.engine.dispose();
    else if (action === "seat") r.engine.setSeatUrl("ws://other-seat");
    else vi.spyOn(document, "visibilityState", "get").mockReturnValue("hidden");
    pending.finish(); await flush();
    if (action === "stop" || action === "hidden") expect(pending.next.state).not.toBe("running");
    expect(r.openTrack).toHaveBeenCalledTimes(1);
    expect(r.onUnavailable).not.toHaveBeenCalled();
    expect(window.__couchCoopStreamAudioDiag!().events).toContainEqual(expect.objectContaining({
      type: "render-ahead-rebuild", ok: action !== "dispose", reopened: false
    }));
    r.engine.dispose();
    expect(pending.next.state).toBe("closed");
  });

  it("waits for a new gesture after a failed rebuild without reporting unavailability", async () => {
    const r = await openedRig(true);
    const next = new FakeContext();
    vi.spyOn(next, "resume").mockRejectedValue(new Error("resume denied"));
    r.createContext.mockReturnValueOnce(next as unknown as AudioContextLike);
    r.trackOptions.onRenderAheadStep!(renderAheadStep);
    await flush();
    expect(r.openTrack).toHaveBeenCalledTimes(1);
    expect(next.state).toBe("closed");
    expect(r.onUnavailable).not.toHaveBeenCalled();
    expect(r.onGestureRequired).toHaveBeenCalledTimes(1);
    expect(window.__couchCoopStreamAudioDiag!().events).toContainEqual(expect.objectContaining({
      type: "render-ahead-rebuild", ok: false, reopened: false
    }));
    const recovered = new FakeContext();
    r.createContext.mockReturnValueOnce(recovered as unknown as AudioContextLike);
    r.engine.start();
    expect(r.createContext).toHaveBeenCalledTimes(2);
    expect(await r.engine.unlock()).toBe(true);
    r.engine.start();
    r.sockets.at(-1)!.emit("message", '{"kind":"ready"}');
    expect(r.openTrack).toHaveBeenCalledTimes(2);
    expect(r.openTrack.mock.calls[1][0].context).toBe(recovered);
    r.engine.dispose();
  });

  it.each(["stop", "dispose"])("does not request a gesture when %s invalidates a failed rebuild", async action => {
    const r = await openedRig();
    const next = new FakeContext();
    let fail!: () => void;
    vi.spyOn(next, "resume").mockImplementation(() => new Promise<void>((_resolve, reject) => {
      fail = () => reject(new Error("resume denied"));
    }));
    r.createContext.mockReturnValueOnce(next as unknown as AudioContextLike);
    r.trackOptions.onRenderAheadStep!(renderAheadStep);
    await flush();
    if (action === "stop") r.engine.stop();
    else r.engine.dispose();
    fail(); await flush();
    expect(r.onGestureRequired).not.toHaveBeenCalled();
    expect(r.onUnavailable).not.toHaveBeenCalled();
    expect(r.openTrack).toHaveBeenCalledTimes(1);
    r.engine.dispose();
  });

  it("ignores render-ahead callbacks from a generation preceding stop and start", async () => {
    const r = await openedRig();
    r.engine.stop();
    await r.engine.unlock(); r.engine.start();
    r.sockets[1].emit("message", '{"kind":"ready"}');
    r.trackOptions.onRenderAheadStep!(renderAheadStep);
    await flush();
    expect(r.createContext).toHaveBeenCalledTimes(1);
    expect(r.openTrack).toHaveBeenCalledTimes(2);
    expect(r.close).toHaveBeenCalledTimes(1);
    r.engine.dispose();
  });

  it("fences the replaced track's callbacks and allows another step on the new track", async () => {
    const r = await openedRig();
    r.trackOptions.onOpen!(audioReady(false));
    const next = new FakeContext();
    r.createContext.mockReturnValueOnce(next as unknown as AudioContextLike);
    r.trackOptions.onRenderAheadStep!(renderAheadStep);
    expect(r.sockets[1].readyState).toBe(3);
    await flush();
    const replacement = r.openTrack.mock.calls[1][0];
    replacement.onOpen!(audioReady(false));
    expect(r.sockets[2].readyState).not.toBe(3);
    r.trackOptions.onClose!(trackClosed());
    r.trackOptions.onOpen!(audioReady(true));
    r.trackOptions.onRenderAheadStep!(renderAheadStep);
    await flush();
    expect(r.sockets[2].readyState).not.toBe(3);
    expect(r.createContext).toHaveBeenCalledTimes(2);
    expect(r.onUnavailable).not.toHaveBeenCalled();
    const third = new FakeContext();
    r.createContext.mockReturnValueOnce(third as unknown as AudioContextLike);
    replacement.onRenderAheadStep!(renderAheadStep);
    await flush();
    expect(r.openTrack).toHaveBeenCalledTimes(3);
    expect(r.openTrack.mock.calls[2][0].context).toBe(third);
    expect(r.openTrack.mock.calls[2][0].store).toBe(r.store);
    expect(next.state).toBe("closed");
    r.engine.dispose();
  });
});

describe("GSW TmpSfx fallback", () => {
  it("opens the seat-only lane once when ready refuses Godot and reuses the gesture context", async () => {
    const r = await openedRig();
    expect(r.sockets).toHaveLength(1);
    r.trackOptions.onOpen!(audioReady(false));
    r.trackOptions.onOpen!(audioReady(false));
    expect(r.sockets.map(s => s.url)).toEqual([
      "ws://host/ws?seat=R&lane=stream-audio", "ws://host/ws?seat=R&lane=audio"
    ]);
    expect(r.createContext).toHaveBeenCalledTimes(1);
    expect(r.fetcher).not.toHaveBeenCalled();
    expect(r.context.state).toBe("running");
    r.engine.dispose();
  });

  it("opens no fallback when Godot capture is available", async () => {
    const r = await openedRig();
    r.trackOptions.onOpen!(audioReady(true));
    expect(r.sockets).toHaveLength(1);
    expect(r.fetcher).not.toHaveBeenCalled();
    r.engine.dispose();
  });

  it("opens no fallback before the track's onOpen signal", async () => {
    const r = await openedRig();
    expect(r.sockets).toHaveLength(1);
    expect(r.fetcher).not.toHaveBeenCalled();
    r.engine.dispose();
    r.trackOptions.onOpen!(audioReady(false));
    expect(r.sockets).toHaveLength(1);
  });

  it("re-evaluates every reopen and stops the fallback without suspending GSW", async () => {
    const r = await openedRig();
    r.trackOptions.onOpen!(audioReady(false));
    const fallback = r.sockets[1];
    r.trackOptions.onOpen!(audioReady(true));
    expect(fallback.readyState).toBe(3);
    expect(r.context.state).toBe("running");
    r.trackOptions.onOpen!(audioReady(false));
    expect(r.sockets).toHaveLength(3);
    r.trackOptions.onClose!(trackClosed(true));
    expect(r.sockets[2].readyState).toBe(3);
    expect(r.context.state).toBe("running");
    expect(r.onUnavailable).not.toHaveBeenCalled();
    r.trackOptions.onOpen!(audioReady(true));
    expect(r.sockets).toHaveLength(3);
    r.trackOptions.onOpen!(audioReady(false));
    expect(r.sockets).toHaveLength(4);
    r.engine.dispose();
  });

  it.each(["stop", "seat", "dispose", "demand-close", "demand-error", "track-close"])(
    "tears down fallback playback on %s and fences stale callbacks", async action => {
      const r = await openedRig();
      r.trackOptions.onOpen!(audioReady(false));
      const seat = r.sockets[1];
      seat.emit("message", JSON.stringify({ kind: "volumes", snapshot: true, master: 1, sfx: 1 }));
      seat.emit("message", JSON.stringify({ kind: "tmpsfx", resPath: "res://debug_audio/test.mp3", t: 1, pitch: 1, volume: 1 }));
      await flush();
      expect(r.context.sources).toHaveLength(1);
      if (action === "stop") r.engine.stop();
      else if (action === "seat") r.engine.setSeatUrl("ws://other-seat");
      else if (action === "dispose") r.engine.dispose();
      else if (action === "track-close") r.trackOptions.onClose!(trackClosed());
      else r.sockets[0].emit(action === "demand-close" ? "close" : "error");
      expect(seat.readyState).toBe(3);
      expect(r.context.sources[0].stopped).toBe(true);
      r.trackOptions.onOpen!(audioReady(false));
      r.trackOptions.onClose!(trackClosed());
      expect(r.sockets).toHaveLength(2);
      r.engine.dispose();
    });

  it("fences an in-flight TmpSfx when a reopen restores Godot capture", async () => {
    const r = await openedRig();
    let finish!: (response: Response) => void;
    r.fetcher.mockImplementationOnce(() => new Promise<Response>(resolve => { finish = resolve; }));
    r.trackOptions.onOpen!(audioReady(false));
    const seat = r.sockets[1];
    seat.emit("message", JSON.stringify({ kind: "volumes", snapshot: true, master: 1, sfx: 1 }));
    seat.emit("message", JSON.stringify({ kind: "tmpsfx", resPath: "res://debug_audio/test.mp3", t: 1, pitch: 1, volume: 1 }));
    r.trackOptions.onOpen!(audioReady(true));
    finish(new Response(new Uint8Array([1, 2]))); await flush();
    expect(r.context.sources).toHaveLength(0);
    expect(r.context.state).toBe("running");
    r.engine.dispose();
  });

  it("ignores an old track's close after a new track starts its fallback", async () => {
    const r = await openedRig();
    r.engine.stop();
    await r.engine.unlock(); r.engine.start();
    r.sockets[1].emit("message", '{"kind":"ready"}');
    r.openTrack.mock.calls[1][0].onOpen!(audioReady(false));
    r.trackOptions.onClose!(trackClosed());
    r.trackOptions.onOpen!(audioReady(true));
    expect(r.sockets[2].readyState).not.toBe(3);
    expect(r.onUnavailable).not.toHaveBeenCalled();
    r.engine.dispose();
  });

  it("records TmpSfx receipt and play in the stream diagnostic ring and never plays FMOD", async () => {
    const r = await openedRig(true);
    r.trackOptions.onOpen!(audioReady(false));
    const seat = r.sockets[1];
    seat.emit("message", JSON.stringify({ kind: "volumes", snapshot: true, master: 1, sfx: 1 }));
    seat.emit("message", JSON.stringify({ kind: "sfx", keyId: "test", key: "event:/test", t: 1, pitch: 1, volume: 1 }));
    seat.emit("message", JSON.stringify({ kind: "loop", t: 1 }));
    seat.emit("message", JSON.stringify({ kind: "tmpsfx", resPath: "res://debug_audio/test.mp3", t: 2, pitch: 1, volume: .5 }));
    await flush();
    const rows = window.__couchCoopStreamAudioDiag!().events as Array<Record<string, unknown>>;
    expect(rows).toContainEqual(expect.objectContaining({ type: "tmpsfx-fallback-seat-event-received",
      seq: expect.any(Number), performanceMs: expect.any(Number), kind: "tmpsfx", resPath: "res://debug_audio/test.mp3" }));
    expect(rows).toContainEqual(expect.objectContaining({ type: "tmpsfx-fallback-source-scheduled",
      seq: expect.any(Number), performanceMs: expect.any(Number), resPath: "res://debug_audio/test.mp3", sourcePath: "http-tmpsfx" }));
    expect(rows.map(row => row.seq)).toEqual(rows.map((_, i) => i + 1));
    expect(r.fetcher).toHaveBeenCalledTimes(1);
    expect(r.fetcher).toHaveBeenCalledWith("/audio/tmpsfx/debug_audio%2Ftest.mp3", { signal: expect.any(AbortSignal) });
    expect(r.context.sources).toHaveLength(1);
    expect(seat.sent).toEqual([]);
    r.engine.dispose();
  });
});
