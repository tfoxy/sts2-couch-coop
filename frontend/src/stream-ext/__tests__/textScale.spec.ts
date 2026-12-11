import { afterEach, describe, expect, it, vi } from "vitest";

import type { Affine2D, ExtensionFrame, ExtensionSession, ItemMeta, ItemQuery, OverrideTable, OverrideValues, Rect } from "@scenewire/render-stream-client";
import { BATCH_QUERY, ExtensionHost, queryItemRows, type BatchItemQuery } from "@render-stream-test/extensions";

import { createMirrorSettings } from "@/mirror/mirrorSettings";
import {
  EMPTY_TEXT_SCALE_DECLS, OLD_TEXT_BASE, resolveTextScaleClasses, resolveTextScaleDecls,
  STREAM_TEXT_FACTOR_OVERRIDES, streamTextScaleOf, TEXT_SCALE_CLASS_PREFIX, TEXT_SCALE_RULES
} from "@/mirror/textScaleClasses";
import { buildStreamExtensions } from "@/stream-ext/extensions";
import { RS_GROUP_CARD_REWARD_CARD, RS_GROUP_HOVER_TIP } from "@/stream-ext/groups";
import { installTextScaleDebug } from "@/stream-ext/extensions";
import { createTextScaleExtension, resolveStreamTextScale, streamTextPivot, type ScaledTextLabel, type StreamTextScale } from "@/stream-ext/textScale";
import { resolveStreamViewScale } from "@/stream-ext/viewScale";

// Scene/path examples are independent of the matcher table: changing a matcher must break its case.
const cases: readonly [key: string, scene: string, path: string, oldFactor: number][] = [
  ["hovertip-title", "ui/hover_tip", "TextContainer/VBoxContainer/HBoxContainer/Title", 1.08],
  ["hovertip-description", "ui/hover_tip", "TextContainer/VBoxContainer/Description", 1.08],
  ["card-description", "cards/card", "CardContainer/DescriptionLabel", 1.24],
  ["card-title", "cards/card", "CardContainer/TitleLabel", 1.14],
  ["card-type", "cards/card", "CardContainer/TypePlaque/TypeLabel", 1.24],
  ["card-energy", "cards/card", "CardContainer/EnergyIcon/EnergyLabel", 1.24],
  ["card-star", "cards/card", "CardContainer/StarIcon/StarLabel", 1.24],
  ["card-enchantment", "cards/card", "CardContainer/Enchantment/Label", 1.24],
  ["topbar-hp", "ui/top_bar", "LeftAlignedStuff/TopBarHp/HpLabel", 1.20],
  ["topbar-gold", "ui/top_bar", "LeftAlignedStuff/TopBarGold/GoldLabel", 1.20],
  ["topbar-floor", "ui/top_bar", "LeftAlignedStuff/RoomIcons/FloorIcon/FloorNumLabel", 1.12],
  ["topbar-timer", "ui/top_bar", "RightAlignedStuff/TimerContainer/TimerLabel", 1.08],
  ["topbar-deck-count", "ui/top_bar/top_bar_deck_button", "DeckCardCount", 1.24],
  ["energy-counter", "combat/energy_counters/ironclad_energy_counter", "Label", 1.24],
  ["end-turn", "combat/end_turn_button", "Visuals/Label", 1.54],
  ["star-counter", "combat/energy_counters/star_counter", "MarginContainer/CountLabel", 1.24],
  ["draw-pile", "combat/draw_pile", "CountContainer/Count", 1.16],
  ["discard-pile", "combat/discard_pile", "CountContainer/Count", 1.16],
  ["exhaust-pile", "combat/exhaust_pile", "CountContainer/Count", 1.16],
  ["intent-value", "combat/intent", "IntentHolder/Value", 1.32],
  ["healthbar-hp", "combat/health_bar", "HpBarContainer/HpLabel", 1.42],
  ["healthbar-block", "combat/health_bar", "BlockContainer/BlockLabel", 1.42],
  ["power-amount", "combat/power", "AmountLabel", 1.48],
  ["relic-amount", "relics/relic", "AmountLabel", 1.48],
  ["orb-passive-amount", "orbs/orb", "LabelContainer/PassiveAmount", 1.48],
  ["orb-evoke-amount", "orbs/orb", "LabelContainer/EvokeAmount", 1.48],
  ["mp-run-nameplate", "run", "Hud/MultiplayerPlayerContainer/P2/TopInfoContainer/NameplateLabel", 1.08],
  ["mp-run-energy", "run", "Hud/MultiplayerPlayerContainer/P2/TopInfoContainer/EnergyCountContainer/EnergyCount", 1.40],
  ["mp-run-star", "run", "Hud/MultiplayerPlayerContainer/P2/TopInfoContainer/StarCountContainer/StarCount", 1.40],
  ["mp-run-card", "run", "Hud/MultiplayerPlayerContainer/P2/TopInfoContainer/CardCountContainer/CardCount", 1.40],
  ["mp-run-hp", "run", "Hud/MultiplayerPlayerContainer/P2/HealthBar/HpBarContainer/HpLabel", 1.32],
  ["mp-run-block", "run", "Hud/MultiplayerPlayerContainer/P2/HealthBar/BlockContainer/BlockLabel", 1.40],
  ["mp-state-nameplate", "ui/multiplayer_player_state", "TopInfoContainer/NameplateLabel", 1.08],
  ["mp-state-energy", "ui/multiplayer_player_state", "TopInfoContainer/EnergyCountContainer/EnergyCount", 1.40],
  ["mp-state-star", "ui/multiplayer_player_state", "TopInfoContainer/StarCountContainer/StarCount", 1.40],
  ["mp-state-card", "ui/multiplayer_player_state", "TopInfoContainer/CardCountContainer/CardCount", 1.40],
  ["event-ancient-option", "events/ancient_event_layout", "OptionsContainer/Option/Text", 1.12],
  ["event-default-option", "events/default_event_layout", "OptionsContainer/Option/Text", 1.12],
  ["event-ancient-option-scene", "events/ancient_event_option_button", "HBoxContainer/Text", 1.12],
  ["event-option-scene", "events/event_option_button", "Text", 1.12],
  ["rest-choice", "rooms/rest_site_room", "ChoicesScreen/ChoicesContainer/Choice/Label", 1.16],
  ["rest-choice-scene", "rest_site/rest_site_button", "Label", 1.16],
  ["rest-description", "rooms/rest_site_room", "ChoicesScreen/Description", 1.20],
  ["proceed-label", "ui/proceed_button", "Image/Label", 1.08],
  ["merchant-inventory-cost", "merchant/merchant_inventory", "SlotsContainer/Slot/Cost/CostLabel", 1.20],
  ["merchant-card-cost", "merchant/merchant_card", "Cost/CostLabel", 1.20],
  ["merchant-potion-cost", "merchant/merchant_potion", "Cost/CostLabel", 1.20],
  ["merchant-relic-cost", "merchant/merchant_relic", "Cost/CostLabel", 1.20],
  ["merchant-removal-cost", "merchant/merchant_card_removal", "Cost/CostLabel", 1.20],
  ["rewards-screen-label", "screens/rewards_screen", "Rewards/Row/LabelContainer/Label", 1.32],
  ["reward-button-label", "rewards/reward_button", "LabelContainer/Label", 1.32]
];

const calibrated: Record<string, number> = {
  "healthbar-hp": 1.40, "power-amount": 1.46, "intent-value": 1.30,
  "topbar-deck-count": 1.171, "topbar-hp": 1.157, "topbar-gold": 1.157,
  "merchant-inventory-cost": 1.15, "merchant-card-cost": 1.15, "merchant-potion-cost": 1.15,
  "merchant-relic-cost": 1.15, "merchant-removal-cost": 1.15,
  "draw-pile": 1.10, "discard-pile": 1.10, "exhaust-pile": 1.10, "end-turn": 1.06,
  "relic-amount": 1.28, "orb-passive-amount": 1.46, "orb-evoke-amount": 1.46,
  "star-counter": 1.24 / 1.08
};

function meta(key = "card-title", id = 1): ItemMeta {
  const [, scene, path] = cases.find((c) => c[0] === key)!;
  return { id, node: true, scene: `res://scenes/${scene}.tscn`, path, groups: [], meta: {} };
}

type DebugWindow = { __renderStreamTextScale?: () => readonly ScaledTextLabel[] };
const debugWindow = window as unknown as DebugWindow;
const disposals: (() => void)[] = [];
afterEach(() => { disposals.splice(0).forEach((dispose) => dispose()); });

function composedOverrides(parent: ItemQuery["parent"] = (id) => id === 1 ? 2 : id === 2 ? 3 : null) {
  const host = new ExtensionHost([]);
  host.bind({
    queryItem: (id) => [parent(id) ?? -1],
    itemMetaJson: () => "", setLogRemoved: vi.fn(), takeRemoved: () => new Uint32Array(),
    setOverrides: vi.fn(), refreshOverrides: () => 0, querySubtreeRect: () => [], queryControlRect: () => [],
    queryChildren: () => new Uint32Array(), hitTest: () => null,
    setHitFilters: vi.fn(), setPickOrder: vi.fn(),
    itemVisible: () => false, queryItems: vi.fn(), itemsVisible: vi.fn(), queryEpoch: () => 0
  });
  disposals.push(() => host.dispose());
  return host.overrides;
}

function fakeOverrides() {
  const values = new Map<number, Required<OverrideValues>>();
  const overrides: OverrideTable = {
    set: vi.fn((id, value) => {
      values.set(id, { transform: [1, 0, 0, 1, 0, 0], modulate: [1, 1, 1, 1], visible: true, frozen: false, raise: false, clipOutset: [0, 0, 0, 0], ...value });
    }),
    translate: vi.fn(), setGlobal: vi.fn(), freeze: vi.fn(), cache: vi.fn(), invalidateStatic: vi.fn(() => false), clearAll: vi.fn(),
    scaleAbout: vi.fn((id, sx, sy, x, y) => {
      values.set(id, { transform: [sx, 0, 0, sy, x - sx * x, y - sy * y], modulate: [1, 1, 1, 1], visible: true, frozen: false, raise: false, clipOutset: [0, 0, 0, 0] });
    }),
    clear: vi.fn((id) => { values.delete(id); }),
    get: vi.fn((id) => values.get(id) ?? null),
    effective: vi.fn((): Affine2D => [1, 0, 0, 1, 0, 0]),
    get size() { return values.size; }
  };
  return { overrides, values };
}

function fixture(withEpoch = true) {
  const { overrides, values } = fakeOverrides();
  const epoch = vi.fn(() => 0);
  const query: ItemQuery & BatchItemQuery = {
    parent: vi.fn(() => null), children: vi.fn(() => new Uint32Array()),
    rect: vi.fn(() => ({ x: 100, y: 200, w: 80, h: 20 })),
    controlRect: vi.fn(() => null),
    subtreeRect: vi.fn(() => null), transform: vi.fn((): Affine2D => [1, 0, 0, 1, 0, 0]),
    visible: vi.fn(() => true), meta: vi.fn(() => null), hitTest: vi.fn(() => null),
    ...(withEpoch ? { [BATCH_QUERY]: {
      epoch, visibleMany: vi.fn(),
      rows: vi.fn((ids, out) => { queryItemRows({ ...query, [BATCH_QUERY]: undefined } as ItemQuery, ids, out); })
    } } : {})
  };
  const frame: ExtensionFrame = { seq: 1, now: 0, query, overrides, requestRedraw: vi.fn() };
  const session: ExtensionSession = {
    sessionId: "s", streamId: "s", presentation: null, itemMeta: null, requestRedraw: frame.requestRedraw,
    mouseFilter: vi.fn(), pickOrder: vi.fn()
  };
  const extension = createTextScaleExtension(installTextScaleDebug);
  extension.onSession!(session);
  disposals.push(() => extension.dispose!());
  extension.onItemMeta!({ form: "full", items: [meta()] });
  return { frame, session, extension, query, overrides, values, epoch };
}

function batchedFixture() {
  const f = fixture();
  const boxes = new Map([1, 2, 3].map((id) => [id, { x: 100, y: id * 100, w: 80, h: 20 }]));
  const facts: ItemQuery = {
    ...f.query,
    parent: (id) => id === 3 ? 5 : 4,
    visible: () => true,
    transform: () => [1, 0, 0, 1, 0, 0],
    rect: (id) => boxes.get(id) ?? null
  };
  const scalarQuery = { ...facts, [BATCH_QUERY]: undefined };
  vi.mocked(f.query.parent).mockImplementation(facts.parent);
  vi.mocked(f.query.rect).mockImplementation(facts.rect);
  const rows = vi.mocked(f.query[BATCH_QUERY]!.rows);
  rows.mockImplementation((ids, out) => { queryItemRows(scalarQuery, ids, out); });
  f.extension.onItemMeta!({ form: "full", items: [meta(), meta("topbar-hp", 2), meta("relic-amount", 3)] });
  return { ...f, boxes, rows };
}

function expectFresh(f: ReturnType<typeof fixture>, items: readonly ItemMeta[]) {
  const fresh = createTextScaleExtension();
  const { overrides, values } = fakeOverrides();
  vi.mocked(overrides.effective).mockImplementation(f.overrides.effective);
  fresh.onSession!(f.session);
  fresh.onItemMeta!({ form: "full", items });
  fresh.beforeDraw!({ ...f.frame, overrides });
  expect(f.values).toEqual(values);
}

describe("stream text scale — table", () => {
  it("covers every old rule with an independent scene/path fixture", () => {
    expect(cases.map((c) => c[0]).sort()).toEqual(TEXT_SCALE_RULES.map((r) => r.key).sort());
    expect(OLD_TEXT_BASE).toBe(1.08);
    expect(STREAM_TEXT_FACTOR_OVERRIDES).toEqual(calibrated);
  });

  it.each(cases)("resolves %s at the old displayed size, without claiming its ancestor's id", (key, _scene, _path, old) => {
    const item = meta(key);
    expect(resolveTextScaleClasses(item.scene!, item.path!)).toContain(TEXT_SCALE_CLASS_PREFIX + key);
    const scale = resolveStreamTextScale(item);
    expect(scale?.key).toBe(key);
    expect(scale?.factor).toBeCloseTo(calibrated[key] ?? Math.max(1, old / 1.08));
    expect(resolveStreamViewScale(item)).toBeNull();
  });

  it.each([
    "rewards-screen-label", "reward-button-label", "hovertip-description", "event-ancient-option",
    "event-default-option", "event-ancient-option-scene", "event-option-scene", "rest-description", "end-turn"
  ])("includes re-wrap class %s", (key) => {
    expect(resolveStreamTextScale(meta(key))?.key).toBe(key);
  });

  it("uses rigid factors, handles neutral declarations and never shrinks by default", () => {
    expect(streamTextScaleOf({ self: {}, text: { transform: "scale(1.24)" } })).toBeCloseTo(1.24 / 1.08);
    expect(streamTextScaleOf({ self: { "--godot-text-scale": "1.32" }, text: { transform: "scale(1.24)" } })).toBeCloseTo(1.32 / 1.08);
    expect(streamTextScaleOf(EMPTY_TEXT_SCALE_DECLS)).toBe(1);
    expect(streamTextScaleOf({ self: { "--godot-text-scale": "0.9" }, text: {} })).toBe(1);
    expect(streamTextScaleOf({ self: { "--godot-text-scale": "invalid" }, text: {} })).toBe(1);
    const endTurn = meta("end-turn");
    expect(resolveTextScaleDecls(endTurn.scene!, endTurn.path!).text["font-size"]).toContain("min(");
    expect(streamTextScaleOf(resolveTextScaleDecls(endTurn.scene!, endTurn.path!))).toBeCloseTo(1.54 / 1.08);
    expect(resolveStreamTextScale(endTurn)?.factor).toBe(1.06);
  });

  it("allows a calibrated per-class override to shrink below game size", () => {
    const overrides = STREAM_TEXT_FACTOR_OVERRIDES as Record<string, number>;
    overrides["card-title"] = 0.95;
    try { expect(resolveStreamTextScale(meta())?.factor).toBe(0.95); }
    finally { delete overrides["card-title"]; }
  });

  it("does not invent missing identities or scale roots owned by other modules", () => {
    expect(resolveStreamTextScale({ ...meta(), scene: null, path: null })).toBeNull();
    expect(resolveStreamTextScale({ ...meta(), node: false })).toBeNull();
    expect(resolveStreamTextScale({ ...meta(), groups: [RS_GROUP_HOVER_TIP] })).toBeNull();
    expect(resolveStreamTextScale({ ...meta(), groups: [RS_GROUP_CARD_REWARD_CARD] })).toBeNull();
    expect(resolveStreamTextScale({ ...meta(), scene: "res://scenes/combat/draw_pile.tscn", path: "." })).toBeNull();
  });
});

function previousRewardTextArea(key: string, id: number, parent: number | null, query: ItemQuery): Rect | null {
  if (parent === null || (key !== "rewards-screen-label" && key !== "reward-button-label")) return null;
  const xf = query.transform(parent);
  if (!xf || xf[0] <= 0 || xf[3] <= 0 || Math.abs(xf[1]) > 1e-6 || Math.abs(xf[2]) > 1e-6) return null;
  const control = query.controlRect(id);
  let area = control && control.w > 0 && control.h > 0 ? control : query.rect(parent);
  if (!area) {
    const row = query.parent(parent);
    const rowBox = row === null ? null : query.rect(row) ?? query.subtreeRect(row);
    if (rowBox) {
      const x = Math.max(rowBox.x, xf[4]);
      area = { ...rowBox, x, w: rowBox.x + rowBox.w - x };
    }
  }
  if (!area || area.w <= 0 || area.h <= 0) return null;
  const padding = TEXT_SCALE_RULES.find((rule) => rule.key === key)!.self!["padding-right"];
  return { ...area, w: area.w * (1 - Number.parseFloat(padding) / 100) };
}

// The previous per-label computation serves as the reference even when the epoch holds.
function previousUpdateLabel(frame: ExtensionFrame, id: number, scale: StreamTextScale, applied: Set<number>): void {
  const box = frame.query.rect(id);
  if (!frame.query.visible(id) || !box || box.w <= 0 || box.h <= 0) {
    if (applied.delete(id)) frame.overrides.clear(id);
    return;
  }
  const labelXf = frame.query.transform(id);
  const unrotated = labelXf !== null && labelXf[0] > 0 && labelXf[3] > 0 &&
    Math.abs(labelXf[1]) < 1e-6 && Math.abs(labelXf[2]) < 1e-6;
  const pivot = {
    x: !unrotated || scale.pivot === "center" ? box.x + box.w / 2 : scale.pivot === "left" ? box.x : box.x + box.w,
    y: box.y + box.h / 2
  };
  const parent = frame.query.parent(id);
  const area = previousRewardTextArea(scale.key, id, parent, frame.query);
  const s = area ? Math.min(scale.factor, Math.max(1, area.w / box.w)) : scale.factor;
  const offset = { x: area ? area.x + Math.max(area.w, s * box.w) / 2 - pivot.x : 0, y: 0 };
  const xf = parent === null ? null : frame.overrides.effective(parent);
  if (xf !== null) {
    const { x, y } = pivot;
    pivot.x = xf[0] * x + xf[2] * y + xf[4];
    pivot.y = xf[1] * x + xf[3] * y + xf[5];
    offset.y = xf[1] * offset.x;
    offset.x *= xf[0];
  }
  const transform: Affine2D = [s, 0, 0, s, pivot.x - s * pivot.x + offset.x, pivot.y - s * pivot.y + offset.y];
  const current = frame.overrides.get(id)?.transform;
  if (!current || transform.some((value, index) => value !== current[index])) {
    if (area) frame.overrides.set(id, { transform });
    else frame.overrides.scaleAbout(id, s, s, pivot.x, pivot.y);
  }
  applied.add(id);
}

it("matches the previous override table on every one of 200 seeded frames", () => {
  let seed = 0xac1702b5;
  const random = (limit: number): number => {
    seed = (Math.imul(seed, 1664525) + 1013904223) >>> 0;
    return (seed >>> 8) % limit;
  };
  const box = (width: number): Rect => ({ x: random(400) / 4, y: random(600) / 4, w: width, h: random(80) / 4 });
  const poses: readonly (Affine2D | null)[] = [
    [1, 0, 0, 1, 0, 0], [2, 0, 0, 0.5, 20, -40], [0, 1, -1, 0, 20, 0],
    [1, 1e-6, 0, 1, 56, 0], [1, 0.2, 0.15, 1, 64, 0], [-1, 0, 0, 1, 40, 0], null
  ];
  const candidateItems = ["card-title", "topbar-hp", "relic-amount", "reward-button-label", "rewards-screen-label"]
    .map((key, i) => meta(key, i + 1));
  const ancestors = [10, 11, 12, 20, 21];
  const allIds = [...candidateItems.map((m) => m.id), ...ancestors];
  interface ItemFacts {
    parent: number | null;
    visible: boolean;
    rect: Rect | null;
    control: Rect | null;
    transform: Affine2D | null;
  }
  const facts = new Map<number, ItemFacts>(allIds.map((id) => [id, {
    parent: id < 10 ? 10 + id % 3 : id < 20 ? 20 + id % 2 : null,
    visible: true,
    rect: box(id < 10 ? 80 : 260),
    control: null,
    transform: poses[0]
  }]));
  const parent: ItemQuery["parent"] = (id) => facts.get(id)?.parent ?? null;
  const previous = composedOverrides(parent);
  const current = composedOverrides(parent);
  const f = fixture();
  vi.mocked(f.query.parent).mockImplementation(parent);
  vi.mocked(f.query.visible).mockImplementation((id) => facts.get(id)?.visible ?? false);
  vi.mocked(f.query.rect).mockImplementation((id) => facts.get(id)?.rect ?? null);
  vi.mocked(f.query.controlRect).mockImplementation((id) => facts.get(id)?.control ?? null);
  vi.mocked(f.query.transform).mockImplementation((id) => facts.get(id)?.transform ?? null);
  vi.mocked(f.query.subtreeRect).mockReturnValue({ x: 20, y: 40, w: 380, h: 70 });

  let epoch = 0;
  let items = candidateItems;
  const previousApplied = new Set<number>();
  for (let n = 0; n < 200; n++) {
    const advances = n === 0 || random(3) !== 0;
    if (advances) {
      f.epoch.mockReturnValue(++epoch);
      for (const item of candidateItems) {
        const label = facts.get(item.id)!;
        if (random(5) === 0) label.parent = [10, 11, 12, null][random(4)];
        if (random(6) === 0) label.visible = !label.visible;
        if (random(4) === 0) label.rect = random(5) === 0 ? null : box(random(340));
        if (random(4) === 0) label.control = random(3) === 0 ? null : box(random(500));
        if (random(4) === 0) label.transform = poses[random(poses.length)];
      }
      for (const id of ancestors) {
        const item = facts.get(id)!;
        if (id < 20 && random(5) === 0) item.parent = [20, 21, null][random(3)];
        if (random(4) === 0) item.rect = random(4) === 0 ? null : box(random(480));
        if (random(4) === 0) item.transform = poses[random(poses.length)];
      }
    }
    if (n % 13 === 0) {
      items = candidateItems.filter(() => random(5) !== 0);
      if (n % 2 === 0) items.reverse();
      f.extension.onItemMeta!({ form: "full", items });
    }
    for (const id of ancestors) {
      if (random(3) !== 0) continue;
      const transform: Affine2D = [0.6 + random(9) / 10, random(5) / 10, random(5) / 10, 1, random(90), -random(60)];
      if (random(4) === 0) {
        previous.clear(id);
        current.clear(id);
      } else {
        previous.set(id, { transform });
        current.set(id, { transform });
      }
    }

    const frame = { ...f.frame, seq: advances ? epoch : null, now: n * 16 };
    for (const id of previousApplied) {
      if (items.some((item) => item.id === id)) continue;
      previous.clear(id);
      previousApplied.delete(id);
    }
    for (const item of items) {
      previousUpdateLabel({ ...frame, overrides: previous }, item.id, resolveStreamTextScale(item)!, previousApplied);
    }
    f.extension.beforeDraw!({ ...frame, overrides: current });

    expect(current.size, `frame ${n}`).toBe(previous.size);
    for (const id of allIds) expect(current.get(id), `frame ${n}, item ${id}`).toEqual(previous.get(id));
  }
});

describe("stream text scale — pivots and lifecycle", () => {
  it.each(["rewards-screen-label", "reward-button-label"])("fits %s uniformly without shrinking or overlapping the icon", (key) => {
    for (const [width, factor] of [[100, 1.32 / 1.08], [340, 360 / 340], [400, 1]]) {
      const f = fixture();
      const overrides = composedOverrides();
      const writes = vi.spyOn(overrides, "set");
      const box = { x: 120, y: 220, w: width, h: 20 };
      const area = { x: 120, y: 210, w: 400, h: 50 };
      const icon = { x: 60, y: 220, w: 48, h: 20 };
      vi.mocked(f.query.parent).mockImplementation((id) => id === 1 ? 2 : id === 2 ? 3 : null);
      vi.mocked(f.query.rect).mockImplementation((id) => id === 1 ? box : id === 2 ? area : null);
      f.extension.onItemMeta!({ form: "full", items: [meta(key)] });
      overrides.set(3, { transform: [1.2, 0, 0, 1.2, 30, -50] });
      overrides.translate(2, 10, 2);
      writes.mockClear();
      const frame = { ...f.frame, overrides };
      const expectPlacement = () => {
        const drawn = overrides.effective(1);
        const parent = overrides.effective(2);
        const row = overrides.effective(3);
        const left = drawn[0] * box.x + drawn[4];
        const right = drawn[0] * (box.x + box.w) + drawn[4];
        const transform = overrides.get(1)!.transform;
        expect(transform[0]).toBe(transform[3]);
        expect(transform[0]).toBeCloseTo(factor);
        expect(transform[0]).toBeGreaterThanOrEqual(1);
        expect(transform[0]).toBeLessThanOrEqual(1.32 / 1.08);
        if (width <= 360) {
          expect((left + right) / 2).toBeCloseTo(parent[0] * 300 + parent[4], 6);
          expect(right).toBeLessThanOrEqual(parent[0] * 480 + parent[4] + 1e-6);
        } else {
          expect(left).toBeCloseTo(parent[0] * area.x + parent[4], 6);
        }
        expect(drawn[3] * 230 + drawn[5]).toBeCloseTo(parent[3] * 230 + parent[5], 6);
        expect(left).toBeGreaterThanOrEqual(parent[0] * area.x + parent[4] - 1e-6);
        expect(left).toBeGreaterThan(row[0] * (icon.x + icon.w) + row[4]);
      };
      f.extension.beforeDraw!(frame);
      expectPlacement();
      expect(writes).toHaveBeenCalledTimes(1);
      f.extension.beforeDraw!({ ...frame, seq: null });
      expect(writes).toHaveBeenCalledTimes(1);
      overrides.translate(3, 400, -100);
      f.extension.beforeDraw!({ ...frame, seq: null });
      expectPlacement();
      // At game size the zero-offset identity already follows its ancestors.
      expect(writes).toHaveBeenCalledTimes(factor === 1 ? 1 : 2);
    }
  });

  it.each(["rewards-screen-label", "reward-button-label"])("centres %s inside its Control box despite overhanging row art", (key) => {
    for (const inkWidth of [100, 270]) {
      const f = fixture();
      const overrides = composedOverrides();
      const box = { x: 200, y: 220, w: inkWidth, h: 20 };
      const control = { x: 182, y: 210, w: 316, h: 50 };
      vi.mocked(f.query.parent).mockImplementation((id) => id === 1 ? 2 : id === 2 ? 3 : null);
      vi.mocked(f.query.transform).mockImplementation((id) => [1, 0, 0, 1, id === 2 ? 178 : 0, 0]);
      vi.mocked(f.query.rect).mockImplementation((id) => id === 1 ? box : null);
      vi.mocked(f.query.controlRect).mockImplementation((id) => id === 1 ? control : null);
      // Reticle corners extend past both ends of the row's 402px Control box.
      vi.mocked(f.query.subtreeRect).mockImplementation((id) => id === 3 ? { x: 70, y: 200, w: 462, h: 100 } : null);
      f.extension.onItemMeta!({ form: "full", items: [meta(key)] });
      overrides.set(3, { transform: [1.2, 0, 0, 1.2, 30, -50] });
      overrides.translate(2, 10, 2);
      f.extension.beforeDraw!({ ...f.frame, overrides });
      const drawn = overrides.effective(1);
      const parent = overrides.effective(2);
      const label = overrides.get(1)!.transform;
      const areaWidth = 0.9 * control.w;
      expect(label[0]).toBeCloseTo(Math.min(1.32 / 1.08, areaWidth / inkWidth));
      expect(label[3]).toBe(label[0]);
      expect(drawn[0] * (box.x + inkWidth / 2) + drawn[4]).toBeCloseTo(
        parent[0] * (control.x + areaWidth / 2) + parent[4], 6);
      expect(f.query.controlRect).toHaveBeenCalledWith(1);
      expect(f.query.subtreeRect).not.toHaveBeenCalled();
    }
  });

  it.each([
    ["no", null],
    ["a zero-sized", { x: 150, y: 230, w: 0, h: 0 }]
  ])("falls back to the container origin and row bounds when the label has %s Control box", (_, control) => {
    const f = fixture();
    const overrides = composedOverrides();
    vi.mocked(f.query.parent).mockImplementation((id) => id === 1 ? 2 : id === 2 ? 3 : null);
    vi.mocked(f.query.transform).mockImplementation((id) => [1, 0, 0, 1, id === 2 ? 120 : 0, 0]);
    vi.mocked(f.query.rect).mockImplementation((id) => id === 1 ? { x: 120, y: 220, w: 100, h: 20 } : null);
    vi.mocked(f.query.controlRect).mockImplementation((id) => id === 1 ? control : null);
    vi.mocked(f.query.subtreeRect).mockImplementation((id) => id === 3 ? { x: 40, y: 210, w: 480, h: 50 } : null);
    f.extension.onItemMeta!({ form: "full", items: [meta("reward-button-label")] });
    f.extension.beforeDraw!({ ...f.frame, overrides });
    const drawn = overrides.effective(1);
    expect(drawn[0] * 170 + drawn[4]).toBeCloseTo(300, 6);
  });

  it("leaves labels at the calibrated neutral factor without an override", () => {
    const f = fixture();
    f.extension.onItemMeta!({ form: "full", items: [meta("hovertip-description")] });
    f.extension.beforeDraw!(f.frame);
    expect(f.overrides.scaleAbout).not.toHaveBeenCalled();
    expect(debugWindow.__renderStreamTextScale!()).toEqual([]);
  });

  it.each(["left", "center", "right"] as const)("keeps the %s anchor fixed", (pivot) => {
    const box = { x: 100, y: 200, w: 80, h: 20 };
    const expectedX = pivot === "left" ? 100 : pivot === "right" ? 180 : 140;
    expect(streamTextPivot(box, pivot, [1, 0, 0, 1, 0, 0])).toEqual({ x: expectedX, y: 210 });
    const f = fixture();
    const item = meta(pivot === "left" ? "topbar-hp" : pivot === "right" ? "relic-amount" : "card-title");
    f.extension.onItemMeta!({ form: "full", items: [item] });
    f.extension.beforeDraw!(f.frame);
    const s = resolveStreamTextScale(item)!.factor;
    expect(f.overrides.scaleAbout).toHaveBeenCalledWith(1, s, s, expectedX, 210);
    const xf = f.values.get(1)!.transform;
    expect(xf[0] * expectedX + xf[4]).toBeCloseTo(expectedX);
    expect(xf[3] * 210 + xf[5]).toBeCloseTo(210);
  });

  it("falls back to centre for rotated, skewed, mirrored or missing transforms", () => {
    for (const xf of [[0, 1, -1, 0, 0, 0], [1, 0.1, 0, 1, 0, 0], [-1, 0, 0, 1, 0, 0], null] as const) {
      expect(streamTextPivot({ x: 100, y: 200, w: 80, h: 20 }, "right", xf)).toEqual({ x: 140, y: 210 });
    }
  });

  it.each([
    ["card-description", 800],
    ["topbar-hp", 750],
    ["relic-amount", 850]
  ] as const)("keeps the %s anchor fixed under composed ancestor overrides and redraws", (key, x) => {
    const f = fixture();
    const overrides = composedOverrides();
    const writes = vi.spyOn(overrides, "scaleAbout");
    vi.mocked(f.query.parent).mockReturnValue(2);
    vi.mocked(f.query.rect).mockReturnValue({ x: 750, y: 250, w: 100, h: 20 });
    f.extension.onItemMeta!({ form: "full", items: [meta(key)] });
    const frame = { ...f.frame, overrides };
    const anchor = { x, y: 260 };
    const map = (xf: Affine2D) => ({
      x: xf[0] * anchor.x + xf[2] * anchor.y + xf[4],
      y: xf[1] * anchor.x + xf[3] * anchor.y + xf[5]
    });
    const expectFixed = () => {
      const expected = map(overrides.effective(2));
      const actual = map(overrides.effective(1));
      expect(actual.x).toBeCloseTo(expected.x, 6);
      expect(actual.y).toBeCloseTo(expected.y, 6);
    };
    overrides.set(2, { transform: [1.2, 0, 0, 1.2, -190, -100] });
    f.extension.beforeDraw!(frame);
    expectFixed();
    if (key === "card-description") {
      const centre = map(overrides.effective(1));
      expect(centre.x).toBeCloseTo(770, 6);
      expect(centre.y).toBeCloseTo(212, 6);
    }
    expect(writes).toHaveBeenCalledTimes(1);

    // A held/raised ancestor can move repeatedly without another stream transaction.
    overrides.translate(3, 400, -100);
    f.extension.beforeDraw!({ ...frame, seq: null });
    expectFixed();
    expect(writes).toHaveBeenCalledTimes(2);
    overrides.translate(3, 450, -120);
    f.extension.beforeDraw!({ ...frame, seq: null });
    expectFixed();
    expect(writes).toHaveBeenCalledTimes(3);
    f.extension.beforeDraw!({ ...frame, seq: null });
    expect(writes).toHaveBeenCalledTimes(3);
  });

  it("writes only a changed transform and exposes scaled labels", () => {
    const f = fixture();
    f.extension.beforeDraw!(f.frame);
    const factor = 1.14 / 1.08;
    expect(debugWindow.__renderStreamTextScale!()).toEqual([{ id: 1, key: "card-title", factor, pivot: "center" }]);
    f.extension.beforeDraw!(f.frame);
    f.extension.beforeDraw!({ ...f.frame, seq: null });
    expect(f.query.rect).toHaveBeenCalledExactlyOnceWith(1);
    f.extension.onItemMeta!({ form: "delta", items: [meta()] });
    f.extension.beforeDraw!({ ...f.frame, seq: 2 });
    expect(f.query.rect).toHaveBeenCalledTimes(2);
    expect(f.overrides.scaleAbout).toHaveBeenCalledTimes(1);
    vi.mocked(f.query.rect).mockReturnValue({ x: 120, y: 200, w: 80, h: 20 });
    f.epoch.mockReturnValue(1);
    f.extension.beforeDraw!({ ...f.frame, seq: 3 });
    expect(f.overrides.scaleAbout).toHaveBeenCalledTimes(2);
    expect(f.overrides.scaleAbout).toHaveBeenLastCalledWith(1, factor, factor, 160, 210);
  });

  it("skips label queries and writes when only the sequence changes", () => {
    const f = fixture();
    vi.mocked(f.query.parent).mockImplementation((id) => id === 1 ? 3 : null);
    f.extension.onItemMeta!({ form: "delta", items: [meta("topbar-hp", 2)] });
    f.extension.beforeDraw!(f.frame);
    const values = new Map(f.values);
    vi.mocked(f.query.rect).mockClear();

    f.extension.beforeDraw!({ ...f.frame, seq: 2 });
    expect(f.query.rect).not.toHaveBeenCalled();
    expect(f.overrides.scaleAbout).toHaveBeenCalledTimes(2);
    expect(f.values).toEqual(values);
  });

  it("uses new label bounds when the epoch advances at the same sequence", () => {
    const f = fixture();
    f.extension.beforeDraw!(f.frame);
    vi.mocked(f.query.rect).mockReturnValue({ x: 120, y: 200, w: 80, h: 20 });
    f.epoch.mockReturnValue(1);

    f.extension.beforeDraw!(f.frame);
    expect(f.query.rect).toHaveBeenCalledTimes(2);
    expectFresh(f, [meta()]);
  });

  it("batches unchanged rows into the same buffers on a new epoch without per-id queries or writes", () => {
    const f = batchedFixture();
    f.extension.beforeDraw!(f.frame);
    vi.mocked(f.overrides.scaleAbout).mockClear();
    f.epoch.mockReturnValue(1);

    f.extension.beforeDraw!(f.frame);

    expect(f.rows).toHaveBeenCalledTimes(2);
    const [ids, out] = f.rows.mock.calls[0];
    expect(Array.from(ids)).toEqual([1, 2, 3]);
    expect(f.rows.mock.calls[1][0]).toBe(ids);
    expect(f.rows.mock.calls[1][1]).toBe(out);
    for (const fn of Object.values(f.query)) expect(fn).not.toHaveBeenCalled();
    expect(f.overrides.set).not.toHaveBeenCalled();
    expect(f.overrides.scaleAbout).not.toHaveBeenCalled();
    expect(f.overrides.clear).not.toHaveBeenCalled();
  });

  it("recomputes only the label whose batched rect changes", () => {
    const f = batchedFixture();
    f.extension.beforeDraw!(f.frame);
    vi.mocked(f.overrides.get).mockClear();
    vi.mocked(f.overrides.scaleAbout).mockClear();
    f.boxes.get(2)!.x = 130;
    f.epoch.mockReturnValue(1);

    f.extension.beforeDraw!(f.frame);

    expect(f.overrides.get).not.toHaveBeenCalledWith(1);
    expect(f.overrides.get).not.toHaveBeenCalledWith(3);
    const factor = resolveStreamTextScale(meta("topbar-hp"))!.factor;
    expect(f.overrides.scaleAbout).toHaveBeenCalledExactlyOnceWith(2, factor, factor, 130, 210);
  });

  it.each(["moving", "held"])("checks effective once per parent and recomputes its labels at a %s epoch", (epoch) => {
    const f = batchedFixture();
    const moving = [1, 0, 0, 1, 0, 0] satisfies Affine2D;
    vi.mocked(f.overrides.effective).mockImplementation((id) => id === 4 ? moving : [1, 0, 0, 1, 0, 0]);
    f.extension.beforeDraw!(f.frame);
    vi.mocked(f.overrides.get).mockClear();
    vi.mocked(f.overrides.scaleAbout).mockClear();
    vi.mocked(f.overrides.effective).mockClear();
    moving[4] = 40;
    if (epoch === "moving") f.epoch.mockReturnValue(1);

    f.extension.beforeDraw!(f.frame);

    expect(vi.mocked(f.overrides.effective).mock.calls).toEqual([[4], [5]]);
    expect(f.overrides.get).not.toHaveBeenCalledWith(3);
    expect(vi.mocked(f.overrides.scaleAbout).mock.calls.map(([id]) => id)).toEqual([1, 2]);
  });

  it.each(["rewards-screen-label", "reward-button-label"])("rechecks %s area on every epoch move", (key) => {
    const f = batchedFixture();
    f.extension.onItemMeta!({ form: "full", items: [meta(key)] });
    const control = { x: 120, y: 90, w: 400, h: 50 };
    vi.mocked(f.query.controlRect).mockReturnValue(control);
    f.extension.beforeDraw!(f.frame);
    control.x += 40;
    f.epoch.mockReturnValue(1);
    f.extension.beforeDraw!(f.frame);
    f.epoch.mockReturnValue(2);
    f.extension.beforeDraw!(f.frame);

    expect(f.rows).toHaveBeenCalledTimes(3);
    expect(vi.mocked(f.query.controlRect).mock.calls).toEqual([[1], [1], [1]]);
    expect(f.overrides.set).toHaveBeenCalledTimes(2);
    const writes = vi.mocked(f.overrides.set).mock.calls;
    expect(writes[1][1].transform![4] - writes[0][1].transform![4]).toBeCloseTo(40);
  });

  it("uses new label metadata at a held epoch", () => {
    const f = fixture();
    f.extension.beforeDraw!(f.frame);
    const item = meta("topbar-hp");
    f.extension.onItemMeta!({ form: "delta", items: [item] });

    f.extension.beforeDraw!(f.frame);
    expect(f.query.rect).toHaveBeenCalledTimes(2);
    expectFresh(f, [item]);
  });

  it("clears removed overrides and walks surviving labels at a held epoch", () => {
    const f = fixture();
    const survivor = meta("topbar-hp", 2);
    f.extension.onItemMeta!({ form: "delta", items: [survivor] });
    f.extension.beforeDraw!(f.frame);
    vi.mocked(f.query.rect).mockClear();
    f.extension.onItemsRemoved!(new Uint32Array([1]));

    f.extension.beforeDraw!(f.frame);
    expect(f.overrides.clear).toHaveBeenCalledExactlyOnceWith(1);
    expect(f.query.rect).toHaveBeenCalledExactlyOnceWith(2);
    expectFresh(f, [survivor]);
  });

  it("recomputes reused ids in a new session at the same epoch", () => {
    const f = fixture();
    f.extension.beforeDraw!(f.frame);
    f.values.clear(); // The host resets the override table on a session change.
    f.extension.onSession!({ ...f.session, sessionId: "next" });
    f.extension.beforeDraw!(f.frame);
    expect(f.query.rect).toHaveBeenCalledExactlyOnceWith(1);

    f.extension.onItemMeta!({ form: "full", items: [meta()] });
    f.extension.beforeDraw!(f.frame);
    expect(f.query.rect).toHaveBeenCalledTimes(2);
    expectFresh(f, [meta()]);
  });

  it("only recomputes labels whose ancestor transform changed on a redraw", () => {
    const f = fixture();
    const moving = [1, 0, 0, 1, 0, 0] satisfies Affine2D;
    vi.mocked(f.query.parent).mockImplementation((id) => id + 2);
    vi.mocked(f.overrides.effective).mockImplementation((id) => id === 3 ? moving : [1, 0, 0, 1, 0, 0]);
    const items = [meta(), meta("topbar-hp", 2)];
    f.extension.onItemMeta!({ form: "full", items });
    f.extension.beforeDraw!(f.frame);
    vi.mocked(f.query.rect).mockClear();
    moving[4] = 40; // The cached transform must survive a reused array being mutated.

    f.extension.beforeDraw!({ ...f.frame, seq: null });
    expect(f.query.rect).toHaveBeenCalledExactlyOnceWith(1);
    expectFresh(f, items);
  });

  it("queries each draw when there is no batch epoch", () => {
    const f = fixture(false);
    f.extension.beforeDraw!(f.frame);
    f.extension.beforeDraw!(f.frame);
    vi.mocked(f.query.rect).mockReturnValue({ x: 120, y: 200, w: 80, h: 20 });
    f.extension.beforeDraw!({ ...f.frame, seq: null });

    expect(f.query.rect).toHaveBeenCalledTimes(3);
    expect(f.overrides.scaleAbout).toHaveBeenCalledTimes(2);
    expectFresh(f, [meta()]);
  });

  it.each(["full", "delta", "removed"] as const)("clears retired label ids after %s exactly once", (form) => {
    const f = fixture();
    f.extension.beforeDraw!(f.frame);
    if (form === "removed") f.extension.onItemsRemoved!(new Uint32Array([1]));
    else f.extension.onItemMeta!({ form, items: form === "full" ? [] : [{ ...meta(), path: "Unknown" }] });
    f.extension.beforeDraw!(f.frame);
    f.extension.beforeDraw!(f.frame);
    expect(f.overrides.clear).toHaveBeenCalledExactlyOnceWith(1);
    expect(debugWindow.__renderStreamTextScale!()).toEqual([]);
  });

  it("clears hidden/missing bounds and re-applies when visible again", () => {
    const f = fixture();
    vi.mocked(f.query.parent).mockReturnValue(2);
    f.extension.beforeDraw!(f.frame);
    vi.mocked(f.query.visible).mockReturnValue(false);
    f.epoch.mockReturnValue(1);
    f.extension.beforeDraw!({ ...f.frame, seq: 2 });
    expect(f.overrides.clear).toHaveBeenCalledExactlyOnceWith(1);
    vi.mocked(f.query.visible).mockReturnValue(true);
    vi.mocked(f.query.rect).mockReturnValue(null);
    f.epoch.mockReturnValue(2);
    f.extension.beforeDraw!({ ...f.frame, seq: 3 });
    expect(f.overrides.clear).toHaveBeenCalledTimes(1);
    vi.mocked(f.overrides.effective).mockReturnValue([1, 0, 0, 1, 40, 0]);
    f.extension.beforeDraw!({ ...f.frame, seq: null });
    expect(f.query.rect).toHaveBeenCalledTimes(3);
    expect(f.values.size).toBe(0);
    vi.mocked(f.query.rect).mockReturnValue({ x: 100, y: 200, w: 80, h: 20 });
    f.epoch.mockReturnValue(3);
    f.extension.beforeDraw!({ ...f.frame, seq: 4 });
    expect(f.overrides.scaleAbout).toHaveBeenCalledTimes(2);
  });

  it("does nothing while off, clears only owned ids, and restores on enable without a transaction", () => {
    const f = fixture();
    const settings = createMirrorSettings(undefined, "", { storage: null });
    settings.uiScaling = false;
    const built = buildStreamExtensions({ settings, presentationWidth: 1920, interactive: true });
    disposals.push(() => built.extensions.forEach((e) => e.dispose?.()));
    const extension = built.extensions.find((e) => e.id === "couchcoop.textScale")!;
    extension.onSession!(f.session);
    extension.onItemMeta!({ form: "full", items: [meta()] });
    extension.beforeDraw!(f.frame);
    expect(f.overrides.scaleAbout).not.toHaveBeenCalled();
    for (const fn of Object.values(f.query)) expect(fn).not.toHaveBeenCalled();
    settings.uiScaling = true;
    extension.beforeDraw!(f.frame);
    expect(f.values.has(1)).toBe(true);
    f.values.set(999, { transform: [1, 0, 0, 1, 0, 0], visible: false, modulate: [1, 1, 1, 1], frozen: false, raise: false, clipOutset: [0, 0, 0, 0] });
    settings.uiScaling = false;
    Object.values(f.query).forEach((fn) => vi.mocked(fn).mockClear());
    extension.beforeDraw!(f.frame);
    extension.beforeDraw!({ ...f.frame, seq: 2 });
    expect([...f.values.keys()]).toEqual([999]);
    expect(debugWindow.__renderStreamTextScale!()).toEqual([]);
    for (const fn of Object.values(f.query)) expect(fn).not.toHaveBeenCalled();
    expect(f.overrides.clearAll).not.toHaveBeenCalled();
    settings.uiScaling = true;
    extension.beforeDraw!(f.frame);
    expect(f.overrides.scaleAbout).toHaveBeenCalledTimes(2);
  });

  it("removes only its own debug seam on dispose and resets cached labels on a new session", () => {
    const f = fixture();
    f.extension.beforeDraw!(f.frame);
    f.extension.onSession!(f.session);
    expect(debugWindow.__renderStreamTextScale!()).toEqual([]);
    const other = createTextScaleExtension(installTextScaleDebug);
    other.onSession!(f.session);
    const seam = debugWindow.__renderStreamTextScale;
    f.extension.dispose!();
    expect(debugWindow.__renderStreamTextScale).toBe(seam);
    other.dispose!();
    expect(debugWindow.__renderStreamTextScale).toBeUndefined();
  });
});
