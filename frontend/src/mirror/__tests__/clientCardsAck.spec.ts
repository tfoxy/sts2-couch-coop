import { afterEach, describe, expect, it, vi } from "vitest";

import { clientCardsFromSearch, createClientCardsAck } from "@/mirror/clientCardsAck";

afterEach(() => {
  window.history.replaceState(null, "", "/");
  delete window.__couchClientCards;
});

describe("client card acknowledgements", () => {
  it("is on unless the page opts out", async () => {
    expect(clientCardsFromSearch("")).toBe(true);
    expect(clientCardsFromSearch("?another=clientCards=0")).toBe(true);
    expect(clientCardsFromSearch("?latProbe=1&clientCards=1")).toBe(true);
    expect(clientCardsFromSearch("?clientCards=0")).toBe(false);
    expect(clientCardsFromSearch("?latProbe=1&clientCards=0")).toBe(false);
    expect(clientCardsFromSearch("?clientCards=0&clientCards=1")).toBe(false);

    window.history.replaceState(null, "", "?clientCards=0");
    delete window.__couchClientCards;
    vi.resetModules();
    expect((await import("@/mirror/clientCardsAck")).clientCardsAck).toBeUndefined();
    expect(window.__couchClientCards).toBeUndefined();

    window.history.replaceState(null, "", "/");
    vi.resetModules();
    const { clientCardsAck, frameOfSeq } = await import("@/mirror/clientCardsAck");
    expect(window.__couchClientCards).toBe(clientCardsAck!.debug);
    clientCardsAck!.observer.onTransaction({ seq: 3, frame: 42, arrivalMs: 15 });
    expect(frameOfSeq(3)).toBe(42);
  });

  it("matches out-of-order replies by request id and records failed injections", () => {
    const acks = createClientCardsAck();
    acks.sent("input:1", "press", 10);
    acks.sent("input:2", "hover", 20);
    acks.receive({ type: "input-result", requestId: "input:3", success: true, frame: 42 });
    acks.receive({ type: "input-result", requestId: "input:2", success: true, frame: 41 });
    acks.receive({ type: "input-result", requestId: "input:1", code: "host-access-denied" });
    acks.receive({ type: "input-result", requestId: "input:2", success: true, frame: 45 });
    expect(acks.debug.acks()).toEqual([
      { requestId: "input:2", kind: "hover", sentMs: 20, success: true, frame: 41 },
      { requestId: "input:1", kind: "press", sentMs: 10, success: false }
    ]);
  });

  it("bounds pending sends, completed acknowledgements and transaction frames", () => {
    const acks = createClientCardsAck();
    for (let seq = 1; seq <= 513; seq++) {
      acks.sent(`input:${seq}`, "hover", seq);
      acks.observer.onTransaction({ seq, frame: seq * 2, arrivalMs: seq * 3 });
    }
    for (let seq = 1; seq <= 513; seq++) {
      acks.receive({ type: "input-result", requestId: `input:${seq}`, success: true, frame: seq * 2 });
    }
    expect(acks.debug.acks()).toHaveLength(512);
    expect(acks.debug.acks()[0]?.requestId).toBe("input:2");
    acks.sent("input:514", "release", 514);
    acks.receive({ type: "input-result", requestId: "input:514", success: true, frame: 1028 });
    expect(acks.debug.acks()).toHaveLength(512);
    expect(acks.debug.acks()[0]?.requestId).toBe("input:3");
    expect(acks.debug.seqFrames()).toHaveLength(512);
    expect(acks.debug.seqFrames()[0]).toEqual({ seq: 2, frame: 4, arrivalMs: 6 });
    expect(acks.frameOfSeq(1)).toBeUndefined();
    expect(acks.frameOfSeq(513)).toBe(1026);
  });
});
