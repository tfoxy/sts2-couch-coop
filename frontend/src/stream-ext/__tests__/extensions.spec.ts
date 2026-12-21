import { describe, expect, it, vi } from "vitest";

import { invertAffine, mulAffine, type Affine2D, type ExtensionFrame, type ExtensionSession, type ItemMeta, type ItemQuery, type OverrideTable, type OverrideValues, type Point } from "@scenewire/render-stream-client";
import { ExtensionHost } from "@render-stream-test/extensions";
import type { SplitExtension } from "@scenewire/render-stream-client/worker-entry";

import { createClientCardsAck } from "@/mirror/clientCardsAck";
import { createMirrorSettings } from "@/mirror/mirrorSettings";
import type { MirrorInputMessage } from "@/mirror/mirrorClient";
import { HAND_RAISE_PX, HELD_CARD_DRAG_LIFT_PX } from "@/mirror/raise/constants";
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
    transform: vi.fn((id) => [1, 0, 0, 1, 0, id === 1 ? 0 : id === 3 ? 941 : 1000] as Affine2D),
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

const HAND_HOLDER = 3, HAND_CARD = 4;
const FAN_HOLDERS = [HAND_HOLDER, 7, 9, 11, 13];
const hitboxOf = (holder: number) => holder + 100;
const indexOf = (holder: number) => holder + 200;

function pointAt([a, b, c, d, x, y]: Affine2D, point: Point): Point {
  return { x: a * point.x + c * point.y + x, y: b * point.x + d * point.y + y };
}

function raisedFanFixture(clientCards: boolean) {
  const neighbours = FAN_HOLDERS.slice(1);
  const rows = [...baseRows];
  const parents: Record<number, number> = {};
  const positions = new Map<number, Affine2D>();
  const tweens = new Map<number, Affine2D>();
  const container: Affine2D = [1, 0, 0, 1, 0, 1080];
  positions.set(1, [1, 0, 0, 1, 0, 0]);
  positions.set(2, container);
  positions.set(HAND_HOLDER, [0.8, 0, 0, 0.8, 1000, 1090]);
  neighbours.forEach((id, i) => {
    rows.push({ ...baseRows[2], id }, { ...baseRows[3], id: id + 1 });
    parents[id] = 2;
    parents[id + 1] = id;
    positions.set(id, [0.8, 0, 0, 0.8, 800 + 100 * i + (i >= 2 ? 100 : 0), 1090]);
  });
  for (const id of FAN_HOLDERS) {
    rows.push({ ...baseRows[3], id: hitboxOf(id), path: "Holder/Hitbox", mouseFilter: "stop" },
      { ...baseRows[3], id: indexOf(id), path: "HandIndex" });
    parents[hitboxOf(id)] = parents[indexOf(id)] = id;
  }
  const f = fixture(clientCards ? seq => seq : undefined, rows, parents);
  f.settings.raiseHandCards = true;
  const childPose = (id: number, holder: Affine2D) => id === hitboxOf(f.parents[id])
    ? mulAffine(holder, [1, 0, 0, 1, 0, -20]) : id === indexOf(f.parents[id])
      ? mulAffine(holder, [1, 0, 0, 1, 5, -85]) : holder;
  const transform = (id: number) => positions.get(id) ?? childPose(id, positions.get(f.parents[id]) ?? container);
  f.query.transform = vi.fn(transform);
  f.query.displayedTransform = id => {
    const parentTween = tweens.get(f.parents[id]);
    return tweens.get(id) ?? (parentTween ? childPose(id, parentTween) : transform(id));
  };

  // Use the receiver's real override table and round through its wire format for input geometry.
  const host = new ExtensionHost([]);
  const packedHost = new ExtensionHost([]);
  const core = {
    queryItem: (id: number) => [f.query.parent(id) ?? -1],
    itemMetaJson: () => "", setLogRemoved: vi.fn(), takeRemoved: () => new Uint32Array(),
    refreshOverrides: () => 0, querySubtreeRect: () => [], queryControlRect: () => [],
    queryChildren: () => new Uint32Array(), hitTest: () => null,
    setHitFilters: vi.fn(), setPickOrder: vi.fn(),
    itemVisible: () => false, queryItems: vi.fn(), itemsVisible: vi.fn(), queryEpoch: () => 0
  };
  packedHost.bind({ ...core, setOverrides: vi.fn() });
  host.bind({
    ...core,
    setOverrides(ids, values) {
      packedHost.overrides.clearAll();
      ids.forEach((id, i) => {
        const [a, b, c, d, x, y] = values.subarray(i * 16, i * 16 + 6);
        packedHost.overrides.set(id, { transform: [a, b, c, d, x, y] });
      });
    }
  });
  const { overrides } = host;
  const draw = (seq: number | null, now: number) => {
    f.built.extensions.forEach(e => e.beforeDraw?.({ ...f.frame, overrides, seq, now }));
    host.beforeDraw(seq, now);
  };
  const shown = (id: number) => mulAffine(overrides.effective(id), f.query.displayedTransform!(id)!);
  const mapPoint = (point: Point) => {
    // The fixture has one pickable Control per holder. Pick at the displayed rect then
    // map the same sample through the picked item's effective override, as the receiver does.
    for (const holder of FAN_HOLDERS) {
      const hitbox = hitboxOf(holder);
      const effective = packedHost.overrides.effective(hitbox);
      const local = pointAt(invertAffine(mulAffine(effective, f.query.displayedTransform!(hitbox)!)), point);
      if (Math.abs(local.x) <= 45 && Math.abs(local.y) <= 60) return { hitbox, game: pointAt(invertAffine(effective), point) };
    }
    return { hitbox: null, game: point };
  };
  const dispose = () => { f.dispose(); host.dispose(); packedHost.dispose(); };
  return { ...f, overrides, draw, shown, neighbours, positions, tweens, mapPoint, dispose };
}

function expectRaisedFanHandover(f: ReturnType<typeof raisedFanFixture>, now: number, previous: Affine2D[]): number {
  const cards = f.neighbours.map(id => id + 1);
  const poses = () => cards.map(f.shown);
  const retained = () => f.neighbours.filter(id => f.overrides.get(id) !== null);
  f.draw(2, now);
  expect(poses()).toEqual(previous);
  expect(retained()).toEqual(f.neighbours);
  for (let i = 0; i < 30 && retained().length; i++) {
    const before = poses();
    f.draw(null, now += 16);
    const after = poses();
    if (i === 0) expect(after.every((pose, j) => pose[5] > before[j][5])).toBe(true);
    after.forEach((pose, j) => {
      expect(Math.hypot(pose[4] - before[j][4], pose[5] - before[j][5])).toBeLessThanOrEqual(8.000001);
    });
    if (retained().length) expect(retained()).toEqual(f.neighbours);
  }
  expect(retained()).toEqual([]);
  expect(f.neighbours.every(id => f.overrides.get(hitboxOf(id)) === null)).toBe(true);
  expect(poses()).toEqual(cards.map(id => f.query.displayedTransform!(id)));
  return now;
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
        "couchcoop.textScale", "couchcoop.decor", "couchcoop.staticBackground", "couchcoop.confirmTap", "couchcoop.pointerTargets", "couchcoop.opaqueCover"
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
        "couchcoop.textScale", "couchcoop.decor", "couchcoop.staticBackground", "couchcoop.confirmTap", "couchcoop.pointerTargets", "couchcoop.opaqueCover"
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
    const f = raisedFanFixture(true);
    const edge: Affine2D = [0.79, -0.12, 0.12, 0.79, 775.65, 1090];
    f.positions.set(HAND_HOLDER, edge);
    try {
      f.overrides.translate(2, 18, 0);
      f.draw(1, 0);
      expect(f.overrides.get(HAND_HOLDER)?.transform[5]).toBe(-HAND_RAISE_PX);
      f.built.clientCards!.down(hitboxOf(HAND_HOLDER), edge[4], 1000, 1);
      f.draw(null, 1);
      const predicted = f.shown(HAND_CARD);
      expect(predicted[5] - predicted[3] * 162.5).toBeCloseTo(708.5);
      expect(f.overrides.get(HAND_HOLDER)?.raise).toBe(true);
      expect(f.overrides.get(HAND_CARD)).toBeNull();

      f.positions.set(HAND_HOLDER, [1, 0, 0, 1, 775.65, 871]);
      f.draw(2, 16);
      f.shown(HAND_CARD).forEach((value, i) => expect(predicted[i]).toBeCloseTo(value, 8));
    } finally {
      f.dispose();
    }
  });

  it.each([true, false])("keeps Hitbox picks and game points through focus, drag and reflow with Raise Hand=%s", raised => {
    const f = raisedFanFixture(true);
    const baseline = raisedFanFixture(false);
    const card = f.built.clientCards!;
    const edge: Affine2D = [0.79, -0.12, 0.12, 0.79, 1000, 1090];
    const ancestor: Affine2D = [1.08, 0.03, -0.06, 1.08, 31, -80];
    for (const seat of [f, baseline]) {
      seat.settings.raiseHandCards = raised;
      seat.positions.set(HAND_HOLDER, edge);
      seat.overrides.set(2, { transform: ancestor });
      seat.draw(1, 0);
    }

    const compareInput = () => {
      for (const holder of FAN_HOLDERS) {
        for (const local of [{ x: 0, y: 0 }, { x: 40, y: 50 }, { x: -50, y: 0 }]) {
          const point = pointAt(baseline.shown(hitboxOf(holder)), local);
          const expected = baseline.mapPoint(point);
          const actual = f.mapPoint(point);
          expect(expected.hitbox).toBe(local.x === -50 ? null : hitboxOf(holder));
          expect(actual.hitbox).toBe(expected.hitbox);
          expect(Math.hypot(actual.game.x - expected.game.x, actual.game.y - expected.game.y)).toBeLessThan(0.01);
        }
      }
    };
    const touch = pointAt(baseline.shown(hitboxOf(HAND_HOLDER)), { x: 0, y: 0 });
    try {
      compareInput();
      card.down(f.mapPoint(touch).hitbox, touch.x, touch.y, 1);
      card.sent("focus", "focus");
      f.draw(null, 1);
      expect(f.overrides.get(HAND_HOLDER)?.raise).toBe(true);
      expect(f.overrides.get(HAND_CARD)).toBeNull();
      compareInput();

      card.sent("press", "press");
      expect(card.move(touch.x + 20, touch.y, 10)).toEqual({ ack: true });
      card.sent("drag", "drag");
      compareInput();
      // A local pickup already lowers the raised fan in the previous client-card path.
      baseline.settings.raiseHandCards = false;
      baseline.draw(null, 10);
      f.draw(null, 10);
      compareInput();
      const neighbour = f.neighbours[0];
      const labelBeforeShift = f.shown(indexOf(neighbour));
      for (const [now, dx] of [[30, 25], [60, 40], [90, 60]]) {
        card.move(touch.x + dx, touch.y - 10, now);
        f.draw(null, now);
        compareInput();
        expect(f.overrides.get(HAND_HOLDER)?.raise).toBe(true);
        expect(f.overrides.get(HAND_CARD)).toBeNull();
        expect(f.overrides.get(neighbour)).not.toBeNull();
        expect(f.overrides.get(neighbour + 1)).toBeNull();
      }
      expect(f.shown(indexOf(neighbour))[4]).toBeGreaterThan(labelBeforeShift[4]);
    } finally {
      f.dispose();
      baseline.dispose();
    }
  });

  it("toggles Raise Hand during focus and handover without clearing the claimed holder", () => {
    const f = raisedFanFixture(true);
    const cards = f.built.clientCards!;
    const hitbox = hitboxOf(HAND_HOLDER);
    const clear = vi.spyOn(f.overrides, "clear");
    try {
      f.draw(1, 0);
      cards.down(hitbox, 1000, 980, 1);
      cards.sent("focus", "focus");
      f.draw(null, 1);
      const focused = f.shown(HAND_CARD);
      function toggle(raised: boolean, now: number) {
        clear.mockClear();
        const cardBefore = f.shown(HAND_CARD);
        f.settings.raiseHandCards = raised;
        f.draw(null, now);
        expect(clear).not.toHaveBeenCalledWith(HAND_HOLDER);
        expect(f.overrides.get(HAND_HOLDER)?.raise).toBe(true);
        expect(f.overrides.get(HAND_CARD)).toBeNull();
        f.shown(HAND_CARD).forEach((n, i) => expect(n).toBeCloseTo(cardBefore[i], 8));
        const point = { x: 1000, y: 1074 - (raised ? HAND_RAISE_PX : 0) };
        const mapped = f.mapPoint(point);
        expect(mapped.hitbox).toBe(hitbox);
        expect(Math.abs(mapped.game.x - 1000)).toBeLessThan(0.01);
        expect(Math.abs(mapped.game.y - 1074)).toBeLessThan(0.01);
      }
      toggle(false, 1);
      toggle(true, 1);
      cards.cancel();
      f.draw(null, 10);
      f.draw(null, 26);
      expect(f.shown(HAND_CARD)[5]).toBeGreaterThan(focused[5]);
      toggle(false, 26);
      toggle(true, 26);

      let now = 42;
      for (; now < 300 && f.overrides.get(hitbox); now += 16) {
        const lastY = f.shown(HAND_CARD)[5];
        f.draw(null, now);
        expect(Math.abs(f.shown(HAND_CARD)[5] - lastY)).toBeLessThanOrEqual(30.01);
      }
      expect(f.overrides.get(hitbox)).toBeNull();
      expect(f.overrides.get(HAND_HOLDER)?.transform).toEqual([1, 0, 0, 1, 0, -HAND_RAISE_PX]);
      expect(f.shown(HAND_CARD)[5]).toBe(1090 - HAND_RAISE_PX);
      f.settings.raiseHandCards = false;
      f.draw(null, now);
      expect(f.overrides.get(HAND_HOLDER)).toBeNull();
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

      const previous = cardIds.map(f.shown);
      f.parents[3] = 1;
      // The neighbours reach different points in their host tween on the pickup frame.
      const hostHeights = [1114, 1104, 1105, 1113];
      f.neighbours.forEach((id, i) => f.tweens.set(id, [0.8, 0, 0, 0.8, 840 + 100 * i, hostHeights[i]]));
      let now = 60;
      if (enabled) now = expectRaisedFanHandover(f, now, previous);
      else {
        f.draw(2, now);
        expect(heights()).toEqual(hostHeights);
        expect(f.neighbours.every(id => f.overrides.get(id) === null)).toBe(true);
      }

      f.parents[3] = 2;
      f.draw(3, now + 15);
      expect(heights().every((y, i) => y < hostHeights[i])).toBe(true);
    } finally {
      f.dispose();
    }
  });

  it("restores the lift immediately when the picked holder returns during the fan handover", () => {
    const f = raisedFanFixture(true);
    const cards = f.built.clientCards!;
    const cardIds = f.neighbours.map(id => id + 1);
    const retained = () => f.neighbours.filter(id => f.overrides.get(hitboxOf(id)) !== null);
    const raisedHost = cardIds.map((_, i): Affine2D => [0.8, 0, 0, 0.8, 840 + 100 * i, 1110 - HAND_RAISE_PX]);
    const expectStep = (previous: Affine2D[], liftDelta: number) => {
      cardIds.forEach((id, i) => {
        const [a, b, c, d, x, y] = f.shown(id);
        const [prevA, prevB, prevC, prevD, prevX, prevY] = previous[i];
        expect([a, b, c, d]).toEqual([prevA, prevB, prevC, prevD]);
        // With the basis unchanged, every corner moves by this translation.
        expect(Math.hypot(x - prevX, y - prevY - liftDelta)).toBeLessThanOrEqual(8.000001);
      });
    };
    try {
      f.draw(1, 0);
      cards.down(4, 1000, 980, 1);
      cards.sent("press", "press");
      cards.move(1000, 960, 16);
      cards.sent("drag", "drag");
      f.draw(null, 16);
      cards.up(1000, 960, 40);
      cards.sent("release", "release");
      f.draw(null, 46);

      f.parents[HAND_HOLDER] = 1;
      f.neighbours.forEach((id, i) => f.tweens.set(id, [0.8, 0, 0, 0.8, 840 + 100 * i, 1110]));
      f.draw(2, 60);
      f.draw(null, 93);
      f.draw(null, 126);
      const beforeReturn = cardIds.map(f.shown);
      expect(retained()).toEqual(f.neighbours);
      beforeReturn.forEach((pose, i) => {
        expect(Math.hypot(pose[4] - raisedHost[i][4], pose[5] - HAND_RAISE_PX - raisedHost[i][5])).toBeGreaterThan(8);
      });

      f.parents[HAND_HOLDER] = 2;
      f.draw(3, 159);
      expectStep(beforeReturn, -HAND_RAISE_PX);
      expect(retained()).toEqual(f.neighbours);
      for (let now = 192; now <= 819 && retained().length; now += 33) {
        const previous = cardIds.map(f.shown);
        f.draw(null, now);
        expectStep(previous, 0);
        if (retained().length) expect(retained()).toEqual(f.neighbours);
      }
      expect(retained()).toEqual([]);
      expect(cardIds.map(f.shown)).toEqual(raisedHost);
      for (const id of f.neighbours) {
        expect(f.overrides.get(id)?.transform).toEqual([1, 0, 0, 1, 0, -HAND_RAISE_PX]);
        expect(f.overrides.get(hitboxOf(id))).toBeNull();
      }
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
      for (let now = 34; now <= 498 && f.neighbours.some(id => f.overrides.get(hitboxOf(id))); now += 16) {
        f.draw(null, now);
      }
      expect(f.neighbours.map(id => f.shown(id + 1)[5])).toEqual([971, 971, 971, 971]);
      expect(f.neighbours.every(id => f.overrides.get(id)?.transform[5] === -HAND_RAISE_PX)).toBe(true);
      expect(f.neighbours.every(id => f.overrides.get(hitboxOf(id)) === null)).toBe(true);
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
      expect(f.neighbours.every(id => f.overrides.get(id) !== null)).toBe(true);
      expect(cardIds.every(id => f.overrides.get(id) === null)).toBe(true);

      const previous = cardIds.map(f.shown);
      f.parents[3] = 1;
      const hostHeights = [1114, 1104, 1105, 1113];
      f.neighbours.forEach((id, i) => f.tweens.set(id, [0.8, 0, 0, 0.8, 840 + 100 * i, hostHeights[i]]));
      expectRaisedFanHandover(f, 20, previous);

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
      const lastPose = () => mulAffine(f.values.get(HAND_HOLDER)!.transform!, f.query.displayedTransform!(HAND_CARD)!);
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
