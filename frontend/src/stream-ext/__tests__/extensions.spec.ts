import { describe, expect, it, vi } from "vitest";

import { invertAffine, mulAffine, type Affine2D, type ExtensionFrame, type ExtensionSession, type ItemMeta, type ItemQuery, type OverrideTable, type OverrideValues } from "@scenewire/render-stream-client";
import type { SplitExtension } from "@scenewire/render-stream-client/worker-entry";

import { createClientCardsAck } from "@/mirror/clientCardsAck";
import { createMirrorSettings } from "@/mirror/mirrorSettings";
import type { MirrorInputMessage } from "@/mirror/mirrorClient";
import { HELD_CARD_DRAG_LIFT_PX } from "@/mirror/raise/constants";
import { createStreamInput } from "@/mirror/streamInput";
import { createDirectStreamInputReader } from "@/mirror/streamInputReader";
import { buildStreamExtensions } from "@/stream-ext/extensions";
import { RS_GROUP_HAND_CONTAINER, RS_GROUP_HAND_HOLDER, RS_GROUP_HAND_ROOT, RS_GROUP_SHOP_ITEM } from "@/stream-ext/groups";
import { settingGated } from "@/stream-ext/settingGated";

const baseRows: ItemMeta[] = [
  { id: 1, groups: [RS_GROUP_HAND_ROOT], path: "Hand" },
  { id: 2, groups: [RS_GROUP_HAND_CONTAINER], path: "Container" },
  { id: 3, groups: [RS_GROUP_HAND_HOLDER], path: "Holder" },
  { id: 4, groups: [], path: "." },
  { id: 5, groups: [RS_GROUP_SHOP_ITEM], path: "Item" },
  { id: 6, groups: [], path: ".", scene: "res://scenes/combat/draw_pile.tscn" }
].map((row) => ({ node: true, meta: {}, ...row }));

function fixture(
  frameOfSeq?: (seq: number) => number | undefined, rows = baseRows, extraParents: Record<number, number> = {}, lift = false
) {
  const settings = createMirrorSettings(undefined, "", { storage: null });
  settings.raiseHandCards = settings.uiScaling = settings.confirmTap = false;
  settings.raiseHeldCard = lift;
  const built = buildStreamExtensions({ settings, presentationWidth: 1920, interactive: true, frameOfSeq });
  const parents: Record<number, number> = { 2: 1, 3: 2, 4: 3, ...extraParents };
  const parent = (id: number) => parents[id] ?? null;
  const query: ItemQuery = {
    parent: vi.fn(parent),
    children: vi.fn((id) => Uint32Array.from(rows.filter((row) => parent(row.id) === id).map((row) => row.id))),
    transform: vi.fn((id) => [1, 0, 0, 1, 0, id === 3 ? 941 : 1000] as Affine2D),
    rect: vi.fn(() => ({ x: 80, y: 900, w: 80, h: 80 })),
    controlRect: vi.fn(() => null),
    subtreeRect: vi.fn(() => ({ x: 80, y: 900, w: 80, h: 80 })),
    visible: vi.fn(() => true),
    meta: vi.fn((id) => rows.find((row) => row.id === id) ?? null),
    hitTest: vi.fn(() => null)
  };
  const values = new Map<number, OverrideValues>();
  const overrides: OverrideTable = {
    set: (id, value) => { values.set(id, value); },
    translate: (id, x, y) => { values.set(id, { transform: [1, 0, 0, 1, x, y] }); },
    scaleAbout: vi.fn(), setGlobal: vi.fn(), freeze: vi.fn(), cache: vi.fn(), invalidateStatic: vi.fn(() => false),
    clear: vi.fn((id) => { values.delete(id); }),
    clearAll: vi.fn(() => values.clear()),
    get: vi.fn(() => null),
    effective: () => [1, 0, 0, 1, 0, 0],
    get size() { return values.size; }
  };
  const requestRedraw = vi.fn();
  const session: ExtensionSession = {
    sessionId: "s", streamId: "s", presentation: null, itemMeta: null, requestRedraw,
    mouseFilter: vi.fn(), pickOrder: vi.fn()
  };
  for (const extension of built.extensions) {
    extension.onSession?.(session);
    extension.onItemMeta?.({ form: "full", items: rows });
  }
  const frame: ExtensionFrame = { seq: 1, now: 0, query, overrides, requestRedraw };
  const dispose = () => built.extensions.forEach((extension) => extension.dispose?.());
  return { settings, built, parents, query, overrides, values, requestRedraw, session, frame, dispose };
}

function raisedFanFixture(clientCards: boolean) {
  const neighbours = [7, 9, 11, 13];
  const rows = [...baseRows];
  const parents: Record<number, number> = {};
  const positions = new Map<number, Affine2D>();
  const tweens = new Map<number, Affine2D>();
  const identity: Affine2D = [1, 0, 0, 1, 0, 0];
  const container: Affine2D = [1, 0, 0, 1, 0, 1080];
  positions.set(3, [0.8, 0, 0, 0.8, 1000, 1090]);
  neighbours.forEach((id, i) => {
    rows.push({ ...baseRows[2], id }, { ...baseRows[3], id: id + 1 });
    parents[id] = 2;
    parents[id + 1] = id;
    positions.set(id, [0.8, 0, 0, 0.8, 800 + 100 * i + (i >= 2 ? 100 : 0), 1090]);
  });
  const f = fixture(clientCards ? seq => seq : undefined, rows, parents);
  f.settings.raiseHandCards = true;
  const transform = (id: number) => positions.get(id) ?? positions.get(f.parents[id]) ?? container;
  f.query.transform = vi.fn(transform);
  f.query.displayedTransform = id => tweens.get(f.parents[id]) ?? transform(id);
  vi.mocked(f.overrides.get).mockImplementation(id => {
    const value = f.values.get(id);
    if (!value) return null;
    return { transform: identity, modulate: [1, 1, 1, 1], visible: true, frozen: false, raise: false, clipOutset: [0, 0, 0, 0], ...value };
  });
  f.overrides.effective = id => {
    const own = f.values.get(id)?.transform ?? identity;
    const parent = f.query.parent(id);
    return parent === null ? own : mulAffine(own, f.overrides.effective(parent));
  };
  f.overrides.setGlobal = (id, pose) => {
    const base = mulAffine(f.overrides.effective(f.parents[id]), f.query.displayedTransform!(id)!);
    f.values.set(id, { ...f.values.get(id), transform: mulAffine(pose, invertAffine(base)) });
  };
  const draw = (seq: number | null, now: number) => f.built.extensions.forEach(e => e.beforeDraw?.({ ...f.frame, seq, now }));
  const shown = (id: number) => mulAffine(f.overrides.effective(id), f.query.displayedTransform!(id)!);
  return { ...f, draw, shown, neighbours, tweens };
}

describe("stream extension live settings", () => {
  it("reacts synchronously to a plain settings control and clears only its own overrides on draw", () => {
    const f = fixture();
    const settings = { enabled: true };
    const listeners = new Set<(enabled: boolean) => void>();
    const control: SplitExtension = {
      id: "couchcoop.settings",
      onControl(patch) {
        const { enabled } = patch as typeof settings;
        if (enabled === settings.enabled) return;
        settings.enabled = enabled;
        for (const listener of listeners) listener(enabled);
      }
    };
    const deactivate = vi.fn();
    const onItemMeta = vi.fn();
    const extension = settingGated({
      id: "gated",
      onItemMeta,
      beforeDraw: ({ overrides }) => overrides.translate(5, 0, -10)
    }, {
      get: () => settings.enabled,
      subscribe(cb) {
        listeners.add(cb);
        return () => { listeners.delete(cb); };
      }
    }, deactivate);
    try {
      extension.onSession?.(f.session);
      f.values.set(999, { visible: false });
      extension.beforeDraw?.(f.frame);
      expect(f.values.get(5)?.transform).toEqual([1, 0, 0, 1, 0, -10]);

      control.onControl?.({ enabled: false });
      expect(deactivate).toHaveBeenCalledTimes(1);
      expect(f.requestRedraw).toHaveBeenCalledTimes(1);
      expect(f.values.has(5)).toBe(true);
      extension.beforeDraw?.(f.frame);
      expect([...f.values.keys()]).toEqual([999]);

      control.onControl?.({ enabled: true });
      expect(onItemMeta).toHaveBeenCalledWith({ form: "delta", items: [] });
      expect(f.requestRedraw).toHaveBeenCalledTimes(2);
      extension.beforeDraw?.(f.frame);
      expect(f.values.has(5)).toBe(true);
    } finally {
      extension.dispose?.();
      f.dispose();
    }
    expect(listeners.size).toBe(0);
  });

  it("keeps the default extension order with client cards off", () => {
    const f = fixture();
    try {
      expect(f.built.extensions.map((extension) => extension.id)).toEqual([
        "couchcoop.raisedHand", "couchcoop.viewScale", "couchcoop.clipAxis", "couchcoop.heldCard", "couchcoop.dragReturn", "couchcoop.hoverTips",
        "couchcoop.textScale", "couchcoop.decor", "couchcoop.staticBackground", "couchcoop.confirmTap", "couchcoop.pointerTargets"
      ]);
      expect(f.built.heldCard).not.toBeNull();
      expect(f.built.clientCards).toBeNull();
    } finally {
      f.dispose();
    }
  });

  it("installs client cards after raised hand and stands down held card", () => {
    const f = fixture((seq) => seq);
    try {
      f.settings.raiseHeldCard = true;
      expect(f.built.extensions.map((extension) => extension.id)).toEqual([
        "couchcoop.raisedHand", "couch.clientCards", "couchcoop.viewScale", "couchcoop.clipAxis", "couchcoop.hoverTips",
        "couchcoop.textScale", "couchcoop.decor", "couchcoop.staticBackground", "couchcoop.confirmTap", "couchcoop.pointerTargets"
      ]);
      expect(f.built.clientCards).not.toBeNull();
      expect(f.built.heldCard).toBeNull();
    } finally {
      f.dispose();
    }
  });

  it("also stands down held card on a receive-only stage when client cards are on", () => {
    const settings = createMirrorSettings(undefined, "", { storage: null });
    settings.raiseHandCards = settings.raiseHeldCard = true;
    const built = buildStreamExtensions({ settings, presentationWidth: 1920, frameOfSeq: (seq) => seq });
    try {
      const ids = built.extensions.map((extension) => extension.id);
      expect(ids.slice(0, 2)).toEqual(["couchcoop.raisedHand", "couch.clientCards"]);
      expect(ids).not.toContain("couchcoop.heldCard");
      expect(built.heldCard).toBeNull();
    } finally {
      for (const extension of built.extensions) extension.dispose?.();
    }
  });

  it("predicts the host focus pose for an edge card when Raise Hand is on", () => {
    const neighbours = [7, 8, 9, 10];
    const rows = [...baseRows, ...neighbours.map(id => ({ ...baseRows[2], id }))];
    const f = fixture(seq => seq, rows, { 7: 2, 8: 2, 9: 2, 10: 2 });
    const hand = f.built.extensions.filter(e => e.id === "couchcoop.raisedHand" || e.id === "couch.clientCards");
    const identity: Affine2D = [1, 0, 0, 1, 0, 0];
    const container: Affine2D = [1, 0, 0, 1, 0, 1080];
    let edge: Affine2D = [0.79, -0.12, 0.12, 0.79, 775.65, 1090];
    f.query.transform = (id) => id === 3 || id === 4 ? edge : container;
    f.query.displayedTransform = f.query.transform;
    f.overrides.get = (id) => {
      const transform = f.values.get(id)?.transform;
      return transform ? { transform, modulate: [1, 1, 1, 1], visible: true, frozen: false, raise: false, clipOutset: [0, 0, 0, 0] } : null;
    };
    f.overrides.effective = (id) => {
      const own = f.values.get(id)?.transform ?? identity;
      const parent = f.query.parent(id);
      return parent === null ? own : mulAffine(own, f.overrides.effective(parent));
    };

    try {
      const draw = (seq: number | null, now: number) => hand.forEach(e => e.beforeDraw!({ ...f.frame, seq, now }));
      f.values.set(2, { transform: [1, 0, 0, 1, 18, 0] });
      f.settings.raiseHandCards = true;
      draw(1, 0);
      expect(f.values.get(3)?.transform?.[5]).toBe(-119);
      f.built.clientCards!.down(4, edge[4], 1000, 1);
      draw(null, 1);
      const predicted = vi.mocked(f.overrides.setGlobal).mock.lastCall![1];
      expect(predicted[5] - predicted[3] * 162.5).toBeCloseTo(708.5);

      edge = [1, 0, 0, 1, 775.65, 871];
      draw(2, 16);
      mulAffine(f.overrides.effective(3), edge).forEach((value, i) => expect(predicted[i]).toBeCloseTo(value, 8));
    } finally {
      f.dispose();
    }
  });

  it.each([true, false])("drops the raised fan together with client cards enabled=%s", enabled => {
    const f = raisedFanFixture(enabled);
    const cards = f.built.clientCards;
    const cardIds = f.neighbours.map(id => id + 1);
    try {
      f.draw(1, 0);
      const heights = () => cardIds.map(id => f.shown(id)[5]);
      const raised = heights();
      expect(raised).toEqual([971, 971, 971, 971]);
      cards?.down(4, 1000, 980, 1);
      cards?.sent("press", "press");
      f.draw(null, 1);
      expect(heights()).toEqual(raised);
      cards?.move(1000, 960, 16);
      cards?.sent("drag", "drag");
      f.draw(null, 16);
      expect(heights()).toEqual(enabled ? [1090, 1090, 1090, 1090] : raised);
      vi.mocked(f.query.transform).mockClear();
      cards?.up(1000, 960, 40);
      cards?.sent("release", "release");
      f.draw(null, 46);
      expect(f.query.transform).not.toHaveBeenCalledWith(2);
      expect(heights()).toEqual(enabled ? [1090, 1090, 1090, 1090] : raised);
      expect(cardIds.map(id => f.shown(id)[4])).toEqual(enabled ? [812.5, 912.5, 1087.5, 1187.5] : [800, 900, 1100, 1200]);

      f.parents[3] = 1;
      // The neighbours reach different points in their host tween on the pickup frame.
      const hostHeights = [1114, 1104, 1105, 1113];
      f.neighbours.forEach((id, i) => f.tweens.set(id, [0.8, 0, 0, 0.8, 840 + 100 * i, hostHeights[i]]));
      f.draw(2, 60);
      expect(heights()).toEqual(hostHeights);
      expect(cardIds.every(id => !f.values.has(id))).toBe(true);

      f.parents[3] = 2;
      f.draw(3, 75);
      expect(heights().every((y, i) => y < hostHeights[i])).toBe(true);
    } finally {
      f.dispose();
    }
  });

  it.each(["cancelled", "refused"])("restores the raised fan after a %s pickup", outcome => {
    const f = raisedFanFixture(true);
    const cards = f.built.clientCards!;
    try {
      f.draw(1, 0);
      cards.down(4, 1000, 980, 1);
      cards.sent("press", "press");
      cards.move(1000, 960, 2);
      cards.sent("drag", "drag");
      f.draw(null, 2);
      expect(f.neighbours.map(id => f.shown(id + 1)[5])).toEqual([1090, 1090, 1090, 1090]);
      if (outcome === "cancelled") cards.cancel();
      else {
        cards.inputResult({ requestId: "drag", success: true, frame: 1 });
        f.draw(2, 18);
      }
      for (let now = 34; now <= 146; now += 16) f.draw(null, now);
      expect(f.neighbours.map(id => f.shown(id + 1)[5])).toEqual([971, 971, 971, 971]);
      expect(f.neighbours.every(id => !f.values.has(id + 1))).toBe(true);
    } finally {
      f.dispose();
    }
  });

  it("drops a tapped card with the raised fan when another card is picked up before its focus watermark", () => {
    const f = raisedFanFixture(true);
    const cards = f.built.clientCards!;
    const cardIds = f.neighbours.map(id => id + 1);
    const heights = () => cardIds.map(id => f.shown(id)[5]);
    try {
      f.draw(1, 0);
      cards.down(cardIds[0], 800, 980, 1);
      cards.sent("focus", "focus");
      f.draw(null, 1);
      cards.up(800, 980, 2);
      expect(heights()).toEqual([871, 971, 971, 971]);

      cards.down(4, 1000, 980, 3);
      cards.sent("press", "press");
      cards.move(1000, 960, 4);
      cards.sent("drag", "drag");
      f.draw(null, 4);
      expect(heights()).toEqual([1090, 1090, 1090, 1090]);
      expect(cardIds.every(id => f.values.has(id))).toBe(true);

      f.parents[3] = 1;
      const hostHeights = [1114, 1104, 1105, 1113];
      f.neighbours.forEach((id, i) => f.tweens.set(id, [0.8, 0, 0, 0.8, 840 + 100 * i, hostHeights[i]]));
      f.draw(2, 20);
      expect(heights()).toEqual(hostHeights);
      expect(cardIds.every(id => !f.values.has(id))).toBe(true);

      f.requestRedraw.mockClear();
      cards.inputResult({ requestId: "focus", success: true, frame: 3 });
      expect(f.requestRedraw).not.toHaveBeenCalled();
    } finally {
      f.dispose();
    }
  });

  it("redraws and drops the client drag lift when the setting is switched off", () => {
    const f = fixture(seq => seq);
    const extension = f.built.extensions.find(e => e.id === "couch.clientCards")!;
    const cards = f.built.clientCards!;
    f.query.displayedTransform = vi.fn(f.query.transform);
    try {
      const draw = () => extension.beforeDraw!({ ...f.frame, seq: null });
      const lastPose = () => vi.mocked(f.overrides.setGlobal).mock.lastCall?.[1];
      f.settings.raiseHeldCard = true;
      draw();
      cards.down(4, 100, 1000, 0);
      cards.sent("press", "press");
      cards.move(120, 1000, 10);
      cards.setHeld(4, 1000, "drag");
      draw();
      const unlifted: Affine2D = [1, 0, 0, 1, 120, 1059];
      expect(lastPose()).toEqual([1, 0, 0, 1, unlifted[4], unlifted[5] - HELD_CARD_DRAG_LIFT_PX]);

      f.requestRedraw.mockClear();
      f.settings.raiseHeldCard = false;
      expect(f.requestRedraw).toHaveBeenCalledOnce();
      draw();
      expect(lastPose()).toEqual(unlifted);
      f.settings.raiseHeldCard = true;
      draw();
      expect(lastPose()).toEqual(unlifted);
    } finally {
      f.dispose();
    }
    f.requestRedraw.mockClear();
    f.settings.raiseHeldCard = false;
    expect(f.requestRedraw).not.toHaveBeenCalled();
  });

  it.each([
    ["raiseHandCards", "couchcoop.raisedHand", 3],
    ["uiScaling", "couchcoop.viewScale", 6],
    ["raiseHeldCard", "couchcoop.heldCard", 4],
    ["confirmTap", "couchcoop.confirmTap", null]
  ] as const)("clears %s on disable, skips scene queries while off, and enables without a transaction", (key, id, target) => {
    const f = fixture();
    try {
      const extension = f.built.extensions.find((e) => e.id === id)!;
      extension.beforeDraw!(f.frame);
      for (const fn of Object.values(f.query)) expect(fn).not.toHaveBeenCalled();
      f.settings[key] = true;
      expect(f.requestRedraw).toHaveBeenCalled();
      extension.beforeDraw!(f.frame);
      if (key === "raiseHeldCard") {
        f.built.heldCard!.setHeld(4, 1000, "peek");
        extension.beforeDraw!(f.frame);
      } else if (key === "confirmTap") {
        f.built.confirmTap!.show(5, "shop");
        expect(f.built.confirmTap!.state.targetId).toBe(5);
      }
      if (target !== null) expect(f.values.has(target)).toBe(true);
      if (key === "raiseHandCards") expect(f.values.get(3)?.transform).toEqual([1, 0, 0, 1, 0, -119]);
      // Other modules' entries survive. clearAll() would erase these too.
      f.values.set(999, { visible: false });
      f.settings[key] = false;
      if (key === "confirmTap") expect(f.built.confirmTap!.state.targetId).toBeNull();
      for (const fn of Object.values(f.query)) vi.mocked(fn).mockClear();
      extension.beforeDraw!(f.frame);
      extension.beforeDraw!({ ...f.frame, seq: 2 });
      expect([...f.values.keys()]).toEqual([999]);
      for (const fn of Object.values(f.query)) expect(fn).not.toHaveBeenCalled();
      expect(f.overrides.clearAll).not.toHaveBeenCalled();
      f.settings[key] = true;
      extension.beforeDraw!(f.frame); // same seq as before disable; must invalidate the cached plan
      if (key === "raiseHandCards" || key === "uiScaling") expect(f.values.has(target!)).toBe(true);
      if (key === "raiseHeldCard") expect(f.values.has(4)).toBe(false); // a retired hold never returns
      if (key === "confirmTap") expect(f.built.confirmTap!.state.targetId).toBeNull();
    } finally {
      f.dispose();
    }
    f.requestRedraw.mockClear();
    f.settings[key] = !f.settings[key];
    expect(f.requestRedraw).not.toHaveBeenCalled();
  });
});

describe.each([
  { prediction: true, lift: true }, { prediction: true, lift: false },
  { prediction: false, lift: true }, { prediction: false, lift: false }
])("built stream extensions with prediction $prediction and lift $lift", ({ prediction, lift }) => {
  it("return a short drag using the applied host pictures", async () => {
    const acks = createClientCardsAck();
    const f = fixture(prediction ? acks.frameOfSeq : undefined, baseRows, {}, lift);
    f.query.displayedTransform = id => f.query.transform(id);
    const stage = document.createElement("canvas");
    document.body.appendChild(stage);
    const sent: MirrorInputMessage[] = [];
    const input = createStreamInput({
      stage, reader: createDirectStreamInputReader(f.built, null),
      getClient: () => ({
        clientToGame: (x, y) => ({ point: { x, y }, drawn: { x, y }, item: 4 })
      }),
      send: message => `input:${sent.push(message)}`,
      frameOfSeq: acks.frameOfSeq,
      ...(f.built.clientCards ? { clientCards: f.built.clientCards, clientCardsAck: acks } : {}),
      raiseHeldCard: () => f.settings.raiseHeldCard,
      unfocusOnRelease: () => false,
      moveFlush: "event"
    });
    try {
      const draw = (seq: number) => {
        acks.observer.onTransaction({ seq, frame: 40 + seq, arrivalMs: seq });
        for (const extension of f.built.extensions) extension.beforeDraw?.({ ...f.frame, seq, now: seq * 20 });
      };
      draw(1);
      expect(f.built.clientCards !== null).toBe(prediction);
      for (const [type, y] of [["pointerdown", 960], ["pointermove", 930], ["pointerup", 920]] as const) {
        const event = new MouseEvent(type, { clientX: 100, clientY: y });
        Object.defineProperties(event, { pointerType: { value: "touch" }, pointerId: { value: 1 } });
        stage.dispatchEvent(event);
      }
      const release = sent.findIndex(message => message.button === "left" && message.pressed === false);
      expect(sent[release]).toMatchObject({ ack: true });
      const reply = { type: "input-result", requestId: `input:${release + 1}`, success: true, frame: 41 } as const;
      acks.receive(reply);
      f.built.clientCards?.inputResult(reply);
      input.inputResult(reply);

      f.parents[3] = 1;
      draw(2);
      draw(3);
      await Promise.resolve();
      expect(sent.slice(release + 1)).toEqual([true, false].map(pressed => ({
        kind: "click", button: "right", pressed, coordX: 100, coordY: 920, ...(prediction ? { ack: true } : {})
      })));
    } finally {
      input.dispose();
      stage.remove();
      f.dispose();
    }
  });
});
