import { hostWebSocketCtor } from "@/tunnel/hostTunnel";
import { AUDIO_HEADER_BYTES, decodeAudioFrame, type AudioFrame, type RenderInbound, type RenderOutbound } from "./audioWire";
import type { AudioLaneMark } from "./seatAudioLane";
import { LaneStaleness } from "./laneStaleness";

export const LANE_ACK_EVERY_FRAMES = 16;

export interface PlayRequestMark { seatTUs: number; requestOrder: number; }
export interface RenderLaneHandle { request(message: RenderInbound, correlation?: PlayRequestMark): void; probeClock(): void; close(): void; }
/**
 * Transport seams for a lane owner off the main thread: a zero-copy frame decoder (`decodeAudioFrameView`)
 * and a clock aligned to the page's `performance.now()` (a Worker's own clock has a different origin, and
 * `clientPerfMs` on a clock probe must be comparable with main-thread marks). Absent, both are today's.
 */
export interface RenderLaneOptions<F extends AudioFrame> {
  decode?: (data: ArrayBuffer) => F;
  now?: () => number;
  onClose?: (code: number, reason: string) => void;
  staleLaneMs?: number;
  laneCredit?: boolean;
}
export function openRenderLane<F extends AudioFrame = AudioFrame>(url: string, onFrame: (frame: F, callbackOrder?: number) => void,
  onMessage: (message: RenderOutbound, callbackOrder?: number) => void, WebSocketCtor: typeof WebSocket = hostWebSocketCtor(),
  onUnavailable?: () => void, mark?: AudioLaneMark, connectionId?: number, laneOptions: RenderLaneOptions<F> = {}): RenderLaneHandle {
  const decode = laneOptions.decode ?? (decodeAudioFrame as unknown as (data: ArrayBuffer) => F);
  const now = laneOptions.now ?? (() => performance.now());
  const socket = new WebSocketCtor(url); socket.binaryType = "arraybuffer";
  const queue: RenderInbound[] = [];
  const correlations = mark ? new WeakMap<RenderInbound, PlayRequestMark>() : null;
  let closed = false;
  let clockSeq = 0;
  let callbackOrder = 0;
  const staleness = new LaneStaleness();
  let kept = 0, dropped = 0, dropRun = 0, maxLateMs = 0;
  let laneFrames = 0;
  const flush = (): void => {
    if (closed || socket.readyState !== WebSocketCtor.OPEN) return;
    for (const message of queue.splice(0)) {
      if (mark && message.kind === "play") mark("play-request-send-start", { connectionId, keyId: message.keyId,
        ...correlations?.get(message) });
      socket.send(JSON.stringify(message));
      if (mark && message.kind === "play") mark("play-request-sent", { connectionId, keyId: message.keyId,
        ...correlations?.get(message) });
    }
  };
  const probeClock = (): void => {
    if (!closed) request({ kind: "clock", seq: ++clockSeq, clientPerfMs: now() });
  };
  socket.addEventListener("open", () => {
    flush();
    for (let i = 0; i < 8; i++) probeClock();
  });
  socket.addEventListener("error", () => { if (!closed && !laneOptions.onClose) onUnavailable?.(); });
  socket.addEventListener("close", event => {
    if (closed) return;
    if (laneOptions.onClose) { closed = true; queue.length = 0; laneOptions.onClose(event.code, event.reason); }
    else onUnavailable?.();
  });
  socket.addEventListener("message", event => {
    if (closed) return;
    const entryMs = mark || laneOptions.staleLaneMs !== undefined ? now() : 0;
    const order = mark ? ++callbackOrder : 0;
    const binary = event.data instanceof ArrayBuffer;
    const sampled = !mark || !binary || event.data.byteLength < 16 || (() => {
      const header = new DataView(event.data as ArrayBuffer);
      return header.getUint8(5) !== 2 || header.getUint32(12, true) % 16 === 0;
    })();
    if (mark && sampled) mark("render-callback-entry", { connectionId, callbackOrder: order, performanceMs: entryMs,
      payloadKind: binary ? "frame" : "control" });
    if (binary) {
      const creditFrame = laneOptions.laneCredit && event.data.byteLength >= AUDIO_HEADER_BYTES &&
        new DataView(event.data as ArrayBuffer).getUint8(5) === 2;
      if (creditFrame) laneFrames++;
      try {
        if ((laneOptions.staleLaneMs !== undefined || laneOptions.laneCredit) && event.data.byteLength >= AUDIO_HEADER_BYTES) {
          const header = new DataView(event.data as ArrayBuffer);
          if (header.getUint8(5) === 2) {
            const lateMs = laneOptions.staleLaneMs === undefined || header.getUint8(6) & 4
              ? 0 : staleness.lateness(entryMs, header.getBigUint64(20, true));
            if (laneOptions.staleLaneMs !== undefined && lateMs > laneOptions.staleLaneMs) {
              dropped++; dropRun++; maxLateMs = Math.max(maxLateMs, lateMs);
              return;
            }
            kept++;
            if (dropRun > 0) {
              mark?.("lane-stale-drop", { lane: header.getUint8(7), block: header.getUint32(12, true),
                count: dropRun, maxLateMs, kept, dropped });
              dropRun = 0; maxLateMs = 0;
            }
          }
        }
        const frame = decode(event.data);
        if (mark && sampled)
          mark("render-frame-decoded", { connectionId, callbackOrder: order, kind: frame.kind,
            lane: frame.lane, streamId: frame.streamId, blockIndex: frame.blockIndex,
            dueUs: frame.dueUs.toString(), sentUs: frame.sentUs.toString() });
        onFrame(frame, order || undefined);
      } catch { /* malformed frame */ }
      finally {
        // Count receipt, including stale or ignored blocks, so a full window can always advance.
        if (creditFrame && laneFrames % LANE_ACK_EVERY_FRAMES === 0 && socket.readyState === WebSocketCtor.OPEN) {
          socket.send(JSON.stringify({ kind: "lane-ack", frames: laneFrames }));
          if (mark) mark("lane-ack", { frames: laneFrames, kept, dropped });
        }
      }
      return;
    }
    if (typeof event.data === "string" && event.data.length <= 4096) {
      try {
        const message = JSON.parse(event.data) as RenderOutbound;
        if (mark) mark("render-control-parsed", { connectionId, callbackOrder: order, kind: message.kind,
          ...( "keyId" in message ? { keyId: message.keyId } : {}),
          ...( "streamId" in message ? { streamId: message.streamId } : {}) });
        onMessage(message, order || undefined);
      } catch { /* malformed control message */ }
    }
  });
  const request = (message: RenderInbound, correlation?: PlayRequestMark): void => {
      if (closed) return;
      if (mark && message.kind === "play") {
        if (correlation) correlations?.set(message, correlation);
        mark("play-request-enqueued", { connectionId, keyId: message.keyId, ...correlation });
      }
      if (message.kind === "lanes") {
        const index = queue.findIndex(item => item.kind === "lanes");
        if (index >= 0) queue[index] = message;
        else queue.unshift(message);
      } else {
        queue.push(message);
        if (queue.length > 128) {
          let index = queue.findIndex(item => item.kind === "play");
          if (index < 0) index = queue.findIndex(item => item.kind === "clock");
          queue.splice(index < 0 ? queue.length - 1 : index, 1);
        }
      }
      flush();
  };
  return {
    request,
    probeClock,
    close() { closed = true; queue.length = 0; try { socket.close(); } catch { /* noop */ } }
  };
}
