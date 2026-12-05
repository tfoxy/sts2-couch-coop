/*
 * ?latProbe=1 enables window.__couchLatProbe(), which drains the page's row buffers.
 * Page times are milliseconds on the performance.now() timeline.
 * - inputs {id, kind, eventMs, handlerMs, sendMs, cssX, cssY, gameX, gameY, item}
 *   uses the DOM event time, capture handler entry and WebSocket send time. CSS
 *   coordinates are viewport pixels. Game coordinates are sent game-space pixels.
 *   DOM fields and the render-stream item id can be null when unavailable.
 * - transactions {seq, frame, arrivalMs} carries the raw seat capture frame.
 * - presents {seqs, newestSeq, tMs} marks browser draw submission.
 * - effects {id, seq, frame, tMs} records the first submitted draw within 1500 ms
 *   that covers the host transaction where the hit item's presentation rect
 *   differs from its rect at send. The rect can come from its own drawing,
 *   Control bounds or subtree bounds.
 * - locals {id, tMs} records the first local card reaction draw for a press id.
 * - clock {t_send, t_recv, seatMonoUs} pairs page ping times with a seat Stopwatch
 *   reading in microseconds. Request a burst with __couchLatProbe.requestClockSamples(n).
 * Trace marks are lp:send:<id>, lp:fx:<id>:<seq>, lp:local:<id> and lp:present:<comma-separated seqs>.
 *
 * COUCHCOOP_LAT_PROBE=1 writes user://couch-coop/lat-probe/<slot or host>-<pid>.jsonl.
 * Rows have a stage and stopwatchUs (seat monotonic microseconds). Join input
 * stages ws_recv, enqueued, coalesced_into, drain_start, main_start, godot_input
 * and exec_done by id (requestId in the form input:<random socket tag>:<sequence>).
 * main_start, godot_input, exec_done and process_frame carry frame (raw Godot
 * process frame). godot_input includes eventType and godotTicksUs (Godot's own
 * microsecond clock), plus pressed and button where applicable. calibration
 * pairs stopwatchUs with godotTicksUs. coalescedInto names the surviving id.
 * A {stage: "dropped", count} row reports writer overflow.
 */
import type { ItemQuery, Rect, RenderStreamClientOptions, RenderStreamExtension } from "@scenewire/render-stream-client";

const CAPACITY = 8192;
const EFFECT_WINDOW_MS = 1500;

export const latInput = Symbol("latProbeInput");

interface PointerSample {
  eventMs: number;
  handlerMs: number;
  cssX: number;
  cssY: number;
}

export interface LatInput {
  stream: LatStreamProbe;
  sample: PointerSample | null;
  item: number | null;
  gameX: number;
  gameY: number;
  kind: "hover" | "press" | "release" | "click" | "wheel";
}

type InputRow = Omit<LatInput, "stream" | "sample"> & { id: string; sendMs: number } & {
  [K in keyof PointerSample]: PointerSample[K] | null;
};
type Observer = NonNullable<RenderStreamClientOptions["pacingObserver"]>;
type TransactionRow = Parameters<NonNullable<Observer["onTransaction"]>>[0];
type PresentRow = Parameters<NonNullable<Observer["onPresent"]>>[0];
type EffectRow = { id: string; seq: number; frame: number; tMs: number };
type LocalRow = { id: string; tMs: number };
type ClockRow = { t_send: number; t_recv: number; seatMonoUs: number };

class Ring<T> {
  private rows: T[] = [];
  private next = 0;

  push(row: T): void {
    this.rows[this.next] = row;
    this.next = (this.next + 1) % CAPACITY;
  }

  take(): T[] {
    const rows = this.next === this.rows.length
      ? this.rows : [...this.rows.slice(this.next), ...this.rows.slice(0, this.next)];
    this.rows = [];
    this.next = 0;
    return rows;
  }
}

export interface LatStreamProbe {
  observer: Observer;
  extension: RenderStreamExtension;
  sent(id: string, input: LatInput, sendMs: number): void;
}

function sameRect(a: Rect, b: Rect | null): boolean {
  return b !== null && a.x === b.x && a.y === b.y && a.w === b.w && a.h === b.h;
}

function itemRect(query: ItemQuery, id: number): Rect | null {
  return query.rect(id) ?? query.controlRect(id) ?? query.subtreeRect(id);
}

export function createLatProbe(search: string) {
  if (!search.includes("latProbe=1") || new URLSearchParams(search).get("latProbe") !== "1") return undefined;
  const inputs = new Ring<InputRow>();
  const transactions = new Ring<TransactionRow>();
  const presents = new Ring<PresentRow>();
  const effects = new Ring<EffectRow>();
  const locals = new Ring<LocalRow>();
  const clock = new Ring<ClockRow>();

  return {
    take: () => ({
      inputs: inputs.take(), transactions: transactions.take(), presents: presents.take(),
      effects: effects.take(), locals: locals.take(), clock: clock.take()
    }),
    localReaction(id: string, tMs: number): void {
      locals.push({ id, tMs });
      performance.mark(`lp:local:${id}`, { startTime: tMs });
    },
    sendClockSamples: undefined as ((n: number) => number) | undefined,
    recordClock(row: ClockRow): void { clock.push(row); },
    stream(): LatStreamProbe {
      let query: ItemQuery | undefined;
      let newestReceivedSeq = -1;
      const frames = new Map<number, number>();
      const pending = new Map<string, { item: number; rect: Rect; until: number }>();

      function reset(): void {
        query = undefined;
        newestReceivedSeq = -1;
        frames.clear();
        pending.clear();
      }

      return {
        extension: {
          id: "couch-lat-probe",
          beforeDraw: (frame) => { query = frame.query; },
          onSession: reset,
          dispose: reset
        },
        observer: {
          onTransaction(row) {
            transactions.push(row);
            newestReceivedSeq = Math.max(newestReceivedSeq, row.seq);
            frames.set(row.seq, row.frame);
            if (frames.size > CAPACITY) frames.delete(frames.keys().next().value!);
          },
          onPresent(row) {
            presents.push(row);
            performance.mark(`lp:present:${row.seqs.join(",")}`, { startTime: row.tMs });
            const seq = row.newestSeq;
            const frame = frames.get(seq);
            // Host geometry can already include a transaction still waiting for its payloads.
            const coversQuery = seq >= newestReceivedSeq;
            for (const [id, sample] of pending) {
              if (row.tMs >= sample.until) {
                pending.delete(id);
              } else if (coversQuery && frame !== undefined && query && !sameRect(sample.rect, itemRect(query, sample.item))) {
                pending.delete(id);
                effects.push({ id, seq, frame, tMs: row.tMs });
                performance.mark(`lp:fx:${id}:${seq}`, { startTime: row.tMs });
              }
            }
          }
        },
        sent(id, { kind, sample, item, gameX, gameY }, sendMs) {
          inputs.push({
            id, kind, item, gameX, gameY, sendMs,
            eventMs: sample?.eventMs ?? null,
            handlerMs: sample?.handlerMs ?? null,
            cssX: sample?.cssX ?? null,
            cssY: sample?.cssY ?? null
          });
          performance.mark(`lp:send:${id}`, { startTime: sendMs });
          const rect = item !== null && query ? itemRect(query, item) : null;
          if (item !== null && rect) {
            pending.set(id, { item, rect: { ...rect }, until: sendMs + EFFECT_WINDOW_MS });
            if (pending.size > CAPACITY) pending.delete(pending.keys().next().value!);
          }
        }
      };
    }
  };
}

export const pageLatProbe = typeof window === "undefined" ? undefined : createLatProbe(window.location.search);
if (pageLatProbe) {
  const probe = pageLatProbe;
  Object.assign(window, {
    __couchLatProbe: Object.assign(probe.take, { requestClockSamples: (n: number) => probe.sendClockSamples?.(n) ?? 0 })
  });
}

type PointerSource = Pick<MouseEvent, "type" | "timeStamp" | "clientX" | "clientY"> & { pointerType?: string };
type ActivePointerSample = PointerSample & { isTouchOrPenRelease: boolean };
type MappedSample = {
  cssX: number; cssY: number; gameX: number; gameY: number; item: number | null; sample: PointerSample | null;
};

// Match buffered capture motion by its mapped point so a release that flushes it
// preserves the move's DOM event and handler times.
export class LatPointerSamples {
  current: ActivePointerSample | null = null;
  leftButtonHeld = false;
  private readonly moves: PointerSample[] = [];
  private readonly mapped: MappedSample[] = [];

  enter(event: PointerSource): ActivePointerSample | null {
    const previous = this.current;
    this.current = {
      eventMs: event.timeStamp, handlerMs: performance.now(), cssX: event.clientX, cssY: event.clientY,
      isTouchOrPenRelease: event.type === "pointerup" && (event.pointerType === "touch" || event.pointerType === "pen")
    };
    if (event.type === "pointermove") {
      this.moves.push(this.current);
      if (this.moves.length > 64) this.moves.shift();
    }
    return previous;
  }

  map(cssX: number, cssY: number, gameX: number, gameY: number, item: number | null): void {
    const here = this.current?.cssX === cssX && this.current.cssY === cssY ? this.current : null;
    this.mapped.push({ cssX, cssY, gameX, gameY, item, sample: here });
    if (this.mapped.length > 32) this.mapped.shift();
  }

  hoverSample(mapped: MappedSample | undefined): PointerSample | null {
    // A tap hovers before its press. A drag flushes its motion while the press is still held.
    if (this.current?.isTouchOrPenRelease && !this.leftButtonHeld) return this.current;
    if (mapped) {
      for (let i = this.moves.length - 1; i >= 0; i--) {
        const move = this.moves[i];
        if (move.cssX === mapped.cssX && move.cssY === mapped.cssY) {
          this.moves.splice(0, i + 1);
          return move;
        }
      }
    }
    return mapped?.sample ?? this.current;
  }

  at(x: number, y: number): MappedSample | undefined {
    // Capture quantizes game coordinates to hundredths of a pixel before sending.
    for (let i = this.mapped.length - 1; i >= 0; i--) {
      const entry = this.mapped[i];
      if (Math.abs(entry.gameX - x) <= 0.005001 && Math.abs(entry.gameY - y) <= 0.005001) return entry;
    }
    return undefined;
  }
}
