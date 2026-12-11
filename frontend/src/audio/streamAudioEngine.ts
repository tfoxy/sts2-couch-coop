import { openAudioTrack, type AudioTrack, type OpenAudioTrackOptions } from "@scenewire/render-stream-client/audio";
import workerUrl from "@scenewire/render-stream-client/audio/runtime/transport.worker.ts?worker&url";
import workletUrl from "@scenewire/render-stream-client/audio/runtime/mixer.worklet.ts?worker&url";
import { hostWebSocketCtor } from "@/tunnel/hostTunnel";
import { createTunnelRenderStreamTransport } from "@/tunnel/renderStreamTransport";
import { browserAudioEnv, createAudioUnlock, type AudioContextLike, type AudioUnlockEnv } from "./audioUnlock";
import { AudioDiagRing } from "./audioDiagRing";
import { resolveAudioCredit } from "./audioPath";
import { createMainAudioEngine, type AudioEngineHandle } from "./mainEngine";

declare global { interface Window {
  __couchCoopStreamAudioDiag?: () => Record<string, unknown>;
} }

export interface StreamAudioEndpoint {
  url: string;
  resourceBase: string;
  viewToken: string | null;
  token: string;
  webTransport?: { url: string; certificateHashes?: string[] };
}
interface StreamAudioOptions {
  endpoint: StreamAudioEndpoint;
  demandUrl: string;
  seatUrl: string;
  audioDiag?: boolean;
  search?: string;
  onUnavailable?: () => void;
  onGestureRequired?: () => void;
  audioEnv?: AudioUnlockEnv;
  WebSocketCtor?: typeof WebSocket;
  openTrack?: typeof openAudioTrack;
  fetcher?: typeof fetch;
}

function sampleCodecs(): OpenAudioTrackOptions["codecs"] {
  if (typeof document === "undefined") return undefined;
  const audio = document.createElement("audio");
  const codecs: ("ogg-vorbis" | "mp3")[] = [];
  if (audio.canPlayType('audio/ogg; codecs="vorbis"')) codecs.push("ogg-vorbis");
  if (audio.canPlayType("audio/mpeg")) codecs.push("mp3");
  return codecs.length ? codecs : undefined;
}

/** GSW plays captured audio; a seat-only TmpSfx engine covers refused Godot capture. */
export function createStreamAudioEngine(options: StreamAudioOptions): AudioEngineHandle {
  const unlocker = createAudioUnlock(options.audioEnv ?? browserAudioEnv());
  const search = options.search ?? globalThis.location?.search ?? "";
  const codecs = sampleCodecs();
  let track: AudioTrack | null = null;
  let demand: WebSocket | null = null;
  let fallback: AudioEngineHandle | null = null;
  const stopFallback = (): void => {
    fallback?.dispose(); fallback = null;
  };
  let disposed = false, unlocked = false, epoch = 0;
  const hidden = (): boolean => typeof document !== "undefined" && document.visibilityState !== "visible";
  const stop = (): void => {
    epoch++;
    unlocked = false;
    stopFallback();
    track?.close(); track = null;
    const socket = demand; demand = null;
    socket?.close();
    if (unlocker.context?.state === "running") void unlocker.context.suspend().catch(() => {});
  };
  const unavailable = (generation: number): void => {
    if (disposed || generation !== epoch) return;
    stop(); options.onUnavailable?.();
  };
  return {
    async unlock() {
      if (disposed || hidden()) return false;
      const generation = epoch;
      const context = await unlocker.unlock();
      if (!context || disposed) return false;
      if (generation !== epoch || hidden()) {
        if (context.state === "running") await context.suspend().catch(() => {});
        return true;
      }
      unlocked = true;
      return true;
    },
    start() {
      const context = unlocker.context;
      if (disposed || hidden() || !unlocked || !context || context.state !== "running" || demand) return;
      const generation = ++epoch;
      try {
        const socket = demand = new (options.WebSocketCtor ?? hostWebSocketCtor())(options.demandUrl);
        let ready = false;
        socket.addEventListener("close", () => unavailable(generation));
        socket.addEventListener("error", () => unavailable(generation));
        socket.addEventListener("message", event => {
          if (disposed || generation !== epoch || ready || track || hidden()) return;
          if (event.data !== '{"kind":"ready"}') { unavailable(generation); return; }
          ready = true;
          const endpoint = options.endpoint;
          const tunnel = globalThis.__couchCoopTunnel;
          const fetcher = options.fetcher ?? tunnel?.fetch ?? fetch;
          // Replace the global getter on each track open, including after seat changes or stops.
          const ring = options.audioDiag ? new AudioDiagRing(true) : null;
          if (ring && typeof window !== "undefined") window.__couchCoopStreamAudioDiag = () => ({
            events: ring.events.slice(), firstSeq: ring.firstSeq, lastSeq: ring.lastSeq, lostEvents: ring.lostEvents
          });
          let audioEpoch = 0, rebuilding = false;
          const buildAudio = (context: AudioContextLike, store?: AudioTrack["store"]): OpenAudioTrackOptions => {
            const audioGeneration = ++audioEpoch;
            const current = (): boolean => !disposed && generation === epoch && audioGeneration === audioEpoch;
            const onStage: OpenAudioTrackOptions["onStage"] = ring ? row => {
              if (!current()) return;
              // GSW session/path already align handledMs to the page's performance.now() clock.
              ring.push(row.type, row.handledMs, { ...row });
            } : undefined;
            return {
              url: endpoint.url, credential: endpoint.token, context: context as AudioContext,
              ...(endpoint.webTransport ? { webTransport: { ...endpoint.webTransport, features: 2 } } : {}),
              ...(tunnel ? { transport: createTunnelRenderStreamTransport(tunnel) } : {}),
              workerUrl, workletUrl,
              credit: resolveAudioCredit(search),
              ...(codecs ? { codecs } : {}),
              ...(store ? { store } : {}),
              ...(onStage ? { onStage } : {}),
              onRenderAheadStep: async ({ stepMs }) => {
                if (!current() || rebuilding || !track) return;
                rebuilding = true;
                let ok = false, reopened = false;
                try {
                  const store = track.store;
                  const previous = track; track = null;
                  // Retire callbacks before close, which can synchronously report onClose.
                  audioEpoch++;
                  previous.close();
                  stopFallback();
                  const next = await unlocker.rebuild();
                  ok = next !== null;
                  // Release demand so the next gesture can run unlock() + start() again.
                  if (!next && !disposed && generation === epoch) {
                    stop(); options.onGestureRequired?.();
                  }
                  if (disposed || generation !== epoch || hidden() || !next) {
                    if (next && !disposed) void next.suspend().catch(() => {});
                    return;
                  }
                  track = (options.openTrack ?? openAudioTrack)(buildAudio(next, store));
                  reopened = true;
                } catch { unavailable(generation); }
                finally {
                  rebuilding = false;
                  ring?.push("render-ahead-rebuild", performance.now(), { stepMs, ok, reopened });
                }
              },
              onOpen: ready => {
                if (!current() || hidden()) return;
                if (ready.godot !== false) { stopFallback(); return; }
                if (fallback) return;
                // The gesture already unlocked this context; only the stream engine owns its lifecycle.
                fallback = createMainAudioEngine({ mode: "tmpsfx-only", seatUrl: options.seatUrl,
                  context, fetcher, WebSocketCtor: options.WebSocketCtor,
                  ...(ring ? { onDiagnostic: (type, fields) => {
                    if (!current()) return;
                    const { performanceMs, ...rest } = fields;
                    ring.push(`tmpsfx-fallback-${type}`, performanceMs as number, rest);
                  } } : {})
                });
                fallback.start();
              },
              fetchAsset: async (hash, policy) => {
                if (!/^[0-9a-f]{64}$/.test(hash)) throw new Error("Invalid audio asset hash");
                const response = await fetcher(`${endpoint.resourceBase}/resources/sha256/${hash}`, {
                  cache: policy.cache, credentials: "omit",
                  headers: endpoint.viewToken ? { Authorization: `Bearer ${endpoint.viewToken}` } : {}
                });
                if (!response.ok) throw new Error("Audio asset unavailable");
                return response.arrayBuffer();
              },
              onClose: info => {
                if (!current()) return;
                stopFallback();
                if (!info.willReconnect) unavailable(generation);
              }
            };
          };
          try { track = (options.openTrack ?? openAudioTrack)(buildAudio(context)); }
          catch { unavailable(generation); }
        });
      } catch { unavailable(generation); }
    },
    // The app recreates this handle when the seat or its audio credential changes.
    setSeatUrl() { stop(); },
    reopenSeatLane() { return false; },
    stop,
    dispose() { if (disposed) return; disposed = true; stop(); unlocker.dispose(); }
  };
}
