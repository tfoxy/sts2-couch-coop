import type { BrowserInputResultEnvelope } from "@/protocol/browserEnvelope";

/** Client cards are on unless the page URL turns them off with `?clientCards=0`. */
export function clientCardsFromSearch(search: string): boolean {
  return new URLSearchParams(search).get("clientCards") !== "0";
}

export type ClientCardsAckKind = "press" | "hover" | "release";

interface PendingAck {
  requestId: string;
  kind: ClientCardsAckKind;
  sentMs: number;
}

interface InputAck extends PendingAck {
  success: boolean;
  frame?: number;
}

interface SeqFrame {
  seq: number;
  frame: number;
  arrivalMs: number;
}

const CAPACITY = 512;

function remember<Key, Row>(rows: Map<Key, Row>, key: Key, row: Row): void {
  rows.delete(key);
  rows.set(key, row);
  if (rows.size > CAPACITY) rows.delete(rows.keys().next().value!);
}

// Correlate marked sends with seat replies and map received transactions to seat frames.
// Callers use the applied transaction sequence when deciding which host state is visible.
export function createClientCardsAck() {
  const pending = new Map<string, PendingAck>();
  const acks = new Map<string, InputAck>();
  const frames = new Map<number, SeqFrame>();
  let nextHover = false;

  return {
    debug: {
      acks: () => Array.from(acks.values(), row => ({ ...row })),
      seqFrames: () => Array.from(frames.values(), row => ({ ...row })),
      ackNextHover: () => { nextHover = true; }
    },
    observer: {
      onTransaction({ seq, frame, arrivalMs }: SeqFrame): void {
        remember(frames, seq, { seq, frame, arrivalMs });
      }
    },
    frameOfSeq: (seq: number) => frames.get(seq)?.frame,
    wantsHoverAck: () => nextHover,
    sent(requestId: string, kind: ClientCardsAckKind, sentMs: number): void {
      remember(pending, requestId, { requestId, kind, sentMs });
      if (kind === "hover") nextHover = false;
    },
    receive({ requestId, success, frame }: BrowserInputResultEnvelope): void {
      if (requestId === undefined) return;
      const input = pending.get(requestId);
      if (input === undefined) return;
      pending.delete(requestId);
      remember(acks, requestId, { ...input, success: success === true, ...(frame === undefined ? {} : { frame }) });
    },
    resetPending: () => pending.clear(),
    resetFrames: () => frames.clear()
  };
}

export type ClientCardsAck = ReturnType<typeof createClientCardsAck>;

declare global {
  interface Window {
    __couchClientCards?: ClientCardsAck["debug"];
  }
}

export const clientCardsAck = typeof window !== "undefined" && clientCardsFromSearch(window.location.search)
  ? createClientCardsAck()
  : undefined;
if (clientCardsAck) window.__couchClientCards = clientCardsAck.debug;

export function frameOfSeq(seq: number): number | undefined {
  return clientCardsAck?.frameOfSeq(seq);
}
