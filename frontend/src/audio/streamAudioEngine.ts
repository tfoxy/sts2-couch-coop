import { openAudioTrack, type AudioTrack, type OpenAudioTrackOptions } from "@godot-scene-web/render-stream-client/audio";
import workerUrl from "@godot-scene-web/render-stream-client/audio/runtime/transport.worker.ts?worker&url";
import workletUrl from "@godot-scene-web/render-stream-client/audio/runtime/mixer.worklet.ts?worker&url";
import { hostWebSocketCtor } from "@/tunnel/hostTunnel";
import { createTunnelRenderStreamTransport } from "@/tunnel/renderStreamTransport";
import { browserAudioEnv, createAudioUnlock, type AudioUnlockEnv } from "./audioUnlock";
import { AudioDiagRing } from "./audioDiagRing";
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
  onUnavailable?: () => void;
  audioEnv?: AudioUnlockEnv;
  WebSocketCtor?: typeof WebSocket;
  openTrack?: typeof openAudioTrack;
  fetcher?: typeof fetch;
}

/** GSW plays captured audio; a seat-only TmpSfx engine covers refused Godot capture. */
export function createStreamAudioEngine(options: StreamAudioOptions): AudioEngineHandle {
  const unlocker = createAudioUnlock(options.audioEnv ?? browserAudioEnv());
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
        socket.addEventListener("close", () => unavailable(generation));
        socket.addEventListener("error", () => unavailable(generation));
        socket.addEventListener("message", event => {
          if (disposed || generation !== epoch || track || hidden()) return;
          if (event.data !== '{"kind":"ready"}') { unavailable(generation); return; }
          const endpoint = options.endpoint;
          const tunnel = globalThis.__couchCoopTunnel;
          const fetcher = options.fetcher ?? tunnel?.fetch ?? fetch;
          // Replace the global getter on each track open, including after seat changes or stops.
          const ring = options.audioDiag ? new AudioDiagRing(true) : null;
          if (ring && typeof window !== "undefined") window.__couchCoopStreamAudioDiag = () => ({
            events: ring.events.slice(), firstSeq: ring.firstSeq, lastSeq: ring.lastSeq, lostEvents: ring.lostEvents
          });
          const onStage: OpenAudioTrackOptions["onStage"] = ring ? row => {
            if (disposed || generation !== epoch) return;
            // GSW session/path already align handledMs to the page's performance.now() clock.
            ring.push(row.type, row.handledMs, { ...row });
          } : undefined;
          const audio: OpenAudioTrackOptions = {
            url: endpoint.url, credential: endpoint.token, context: context as AudioContext,
            ...(endpoint.webTransport ? { webTransport: { ...endpoint.webTransport, features: 2 } } : {}),
            ...(tunnel ? { transport: createTunnelRenderStreamTransport(tunnel) } : {}),
            workerUrl, workletUrl,
            ...(onStage ? { onStage } : {}),
            onOpen: ready => {
              if (disposed || generation !== epoch || hidden()) return;
              if (ready.godot !== false) { stopFallback(); return; }
              if (fallback) return;
              // The gesture already unlocked this context; only the stream engine owns its lifecycle.
              fallback = createMainAudioEngine({ mode: "tmpsfx-only", seatUrl: options.seatUrl,
                context, fetcher, WebSocketCtor: options.WebSocketCtor,
                ...(ring ? { onDiagnostic: (type, fields) => {
                  if (disposed || generation !== epoch) return;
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
              if (disposed || generation !== epoch) return;
              stopFallback();
              if (!info.willReconnect) unavailable(generation);
            }
          };
          try { track = (options.openTrack ?? openAudioTrack)(audio); }
          catch { unavailable(generation); }
        });
      } catch { unavailable(generation); }
    },
    // The app recreates this handle when the seat or its audio credential changes.
    setSeatUrl() { stop(); },
    stop,
    dispose() { if (disposed) return; disposed = true; stop(); unlocker.dispose(); }
  };
}
