// R-WPC: opt-in `performance.mark`/`measure` spans around the socket→parse→apply→notify pipeline
// (mirrorClient.ts's message listener) and the static-background wire scan (StaticBackground.vue's
// `wireFallback`) — named spans a live DevTools or CDP trace capture can show, so a phone-vs-desktop attribution
// pass doesn't have to guess which stage of one WS message dominated a task.
//
// Gated on the EXISTING warmAckTrace harness-presence hook (see mirrorClient.ts's other uses of
// `warmAckTraceEnabled`) rather than a new flag: any bench that installs `__benchWarmAckTrace` already wants
// this client under observation, the gate is a single `typeof` check either way, and reusing it adds no new
// wiring. Zero cost when nothing is watching — the check happens before any `performance.mark` call, not after.
import { warmAckTraceEnabled } from "@/mirror/warmAckTrace";

// Every mark and measure is cleared from the performance timeline once its measure has been taken, so a long
// session does not grow the timeline without bound. A trace capture records each entry when it is created, so
// clearing afterwards changes nothing it shows. A start or sync-end mark stays held while any span that may still
// name it is open (a nested or overlapping span of the same name), so a later `measure` never loses its mark and
// still resolves the name to the most recent one, exactly as before.
const heldMarks = new Map<string, number>();

function holdMark(name: string): void {
  heldMarks.set(name, (heldMarks.get(name) ?? 0) + 1);
}

function releaseMark(name: string): void {
  const held = (heldMarks.get(name) ?? 1) - 1;
  if (held > 0) {
    heldMarks.set(name, held);
    return;
  }
  heldMarks.delete(name);
  performance.clearMarks(name);
}

function measureAndClear(measureName: string, startMark: string, endMark: string): void {
  performance.measure(measureName, startMark, endMark);
  performance.clearMeasures(measureName);
}

/** Wrap a synchronous operation in a named mark/measure pair. A no-op wrapper (still calls `fn`) when no bench
 * is observing — callers do not need their own `if (enabled)` guard. */
export function wirePhase<T>(name: string, fn: () => T): T {
  if (!warmAckTraceEnabled()) {
    return fn();
  }
  const startMark = `mirror-wire:${name}:start`;
  const endMark = `mirror-wire:${name}:end`;
  holdMark(startMark);
  performance.mark(startMark);
  try {
    return fn();
  } finally {
    performance.mark(endMark);
    measureAndClear(`mirror-wire:${name}`, startMark, endMark);
    performance.clearMarks(endMark);
    releaseMark(startMark);
  }
}

/** Like {@link wirePhase}, but additionally marks the tail of whatever reactive flush `fn` triggers
 * SYNCHRONOUSLY — e.g. notify() calling MirrorApp's onChange, which bumps a Vue ref and so queues Vue's own
 * flush job via a settled promise before `fn` returns. A microtask queued here lands AFTER that job (same
 * microtask queue, FIFO), so the gap between `fn` returning and this microtask running approximates the Vue
 * template re-render cost — without reaching into Vue's internals. Approximate: a THIRD microtask queued by
 * someone else between the two would be counted too. */
export function wirePhaseFlushTail(name: string, fn: () => void): void {
  if (!warmAckTraceEnabled()) {
    fn();
    return;
  }
  const startMark = `mirror-wire:${name}:start`;
  const syncEndMark = `mirror-wire:${name}:sync-end`;
  holdMark(startMark);
  performance.mark(startMark);
  try {
    fn();
  } catch (error) {
    // No span is measured for a throw, as before; the start mark is still let go.
    releaseMark(startMark);
    throw error;
  }
  performance.mark(syncEndMark);
  measureAndClear(`mirror-wire:${name}:sync`, startMark, syncEndMark);
  releaseMark(startMark);
  holdMark(syncEndMark);
  queueMicrotask(() => {
    const flushEndMark = `mirror-wire:${name}:flush-end`;
    performance.mark(flushEndMark);
    measureAndClear(`mirror-wire:${name}:flush-tail`, syncEndMark, flushEndMark);
    performance.clearMarks(flushEndMark);
    releaseMark(syncEndMark);
  });
}
