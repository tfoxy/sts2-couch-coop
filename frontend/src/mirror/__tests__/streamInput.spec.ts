import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";

import type { MirrorInputMessage } from "@/mirror/mirrorClient";
import { createClientCardsAck } from "@/mirror/clientCardsAck";
import {
  createStreamInput,
  PEEK_MS,
  type StreamInput,
  type StreamInputClient,
  type StreamInputOptions,
  type StreamGamePoint
} from "@/mirror/streamInput";
import { createClientStreamInputReader, createDirectStreamInputReader, type StreamInputReader } from "@/mirror/streamInputReader";
import { createRenderStreamClient, type RenderStreamClient, type RenderStreamClientOptions } from "@render-stream-test/client";
import { POINTER_TARGET_SOURCE, type PointerTargetSourceHolder } from "@render-stream-test/pointer-targets";
import { createRenderStreamWorkerClient } from "@scenewire/render-stream-client/worker";
import type { RenderStreamWorkerSetup, SplitExtension } from "@scenewire/render-stream-client/worker-entry";
import { createClientCardsExtension, type ClientCardsController } from "@/stream-ext/clientCards";
import { createDragReturnExtension, type DragReturnPicture } from "@/stream-ext/dragReturn";
import { createConfirmTapExtension, type ConfirmTapControl, type ConfirmTapController, type ConfirmTapPublication } from "@/stream-ext/confirmTap";
import { createHeldCardExtension, type HeldCardControl, type HeldCardController } from "@/stream-ext/heldCard";
import type { ExtensionFrame, ItemMeta, ItemQuery, OverrideTable } from "@scenewire/render-stream-client";
import { createPointerTargetModule, type PointerTargetModule } from "@/stream-ext/pointerTargets";
import { RECEIVER_SETTINGS_ID, setup, type ReceiverInit } from "@/stream-ext/receiverSetup";
import {
  RS_GROUP_CARD_REWARD_CARD, RS_GROUP_HAND_CONTAINER, RS_GROUP_HAND_HOLDER, RS_GROUP_HAND_ROOT,
  RS_GROUP_SHOP_ITEM, RS_GROUP_TARGETING_ARROW
} from "@/stream-ext/groups";
import { MULTIPLAYER_PLAYER_STATE_SCENE_FILE } from "@/mirror/renderer/interactionPolicy";

vi.mock("@render-stream-test/client", { spy: true });

const modality = vi.hoisted(() => ({
  current: "unknown" as "unknown" | "touch" | "pointer",
  listeners: new Set<(next: "unknown" | "touch" | "pointer") => void>()
}));
vi.mock("@/inputModality", () => ({
  lastPressModality: () => modality.current,
  onPressModalityChange: (listener: (next: "unknown" | "touch" | "pointer") => void) => {
    modality.listeners.add(listener);
    return () => modality.listeners.delete(listener);
  }
}));

// Every pointer event goes through `clientToGame`, so a tap reaches a raised card's game centre and a tap on
// a letterbox bar maps to nothing. The channel sends the same coordinate-only MirrorInputMessage as the old
// mirror's inputCapture. The stub supplies the mapped point to verify that the channel uses it.

let stage: HTMLElement;
let sent: MirrorInputMessage[];
let capture: StreamInput;
let frames: FrameRequestCallback[];
let receiver: "direct" | "client";
let disposeReader: (() => void) | undefined;

// The pointer fixtures supply geometry, and the real split adapter supplies publications, controls, and hit reads.
function fallbackClient<I>(query: ItemQuery, configure: RenderStreamWorkerSetup<I>, init: I) {
  let pacing: RenderStreamClientOptions["pacingObserver"];
  let seq = 0;
  const identity = [1, 0, 0, 1, 0, 0] as const;
  vi.mocked(createRenderStreamClient).mockImplementationOnce((options) => {
    pacing = options.pacingObserver;
    const fixture: Pick<RenderStreamClient, "dispose"> & Required<PointerTargetSourceHolder> = {
      dispose() {},
      [POINTER_TARGET_SOURCE]: () => ({
        cssToPresentation: (x: number, y: number) => ({ x, y }),
        query: () => query,
        effective: () => identity,
        drawnSeq: () => seq
      })
    };
    return fixture as unknown as RenderStreamClient;
  });
  const client = createRenderStreamWorkerClient({
    canvas: document.createElement("canvas"),
    core: { glueUrl: "/glue.js", wasmUrl: "/core.wasm", buildUrl: "/build.json" },
    endpoint: { url: "/stream", resourceBase: "/assets", token: null, protocol: 24 },
    worker: () => { throw new Error("jsdom must select the fallback"); },
    setup: configure,
    init
  });
  expect(client.receiverThread()).toBe("main");
  expect(client.fallbackReason()).toBe("no-offscreen");
  return {
    client,
    present(nextSeq = seq) {
      seq = nextSeq;
      pacing?.onPresent?.({ newestSeq: seq, tMs: performance.now() } as never);
    }
  };
}

function makeReader(policy: PointerTargetModule, query: ItemQuery, heldCard?: HeldCardController, confirmTap?: ConfirmTapController) {
  if (receiver === "direct") {
    return { reader: createDirectStreamInputReader({ pointerTargets: policy, heldCard, confirmTap }, null), present: (_seq: number) => {} };
  }
  let confirm: Omit<ConfirmTapPublication, "eligible"> = { targetId: null, kind: null, rect: null, belowOverlay: false };
  const extensions: SplitExtension[] = [policy.extension];
  if (heldCard) extensions.push({
    id: "couchcoop.heldCard",
    annotateHit: (item) => heldCard.handCardFor(item),
    onControl(message) {
      const { item, gameY, mode, pressGameY } = message as HeldCardControl;
      if (pressGameY === undefined) heldCard.setHeld(item, gameY, mode);
      else heldCard.setHeld(item, gameY, mode, pressGameY);
    }
  });
  if (confirmTap) extensions.push({
    id: "couchcoop.confirmTap",
    annotateHit: (item) => confirmTap.classify(item),
    publish: () => ({
      ...confirm,
      eligible: confirm.targetId !== null && confirmTap.classify(confirm.targetId)?.id === confirm.targetId
    }),
    onControl(message) {
      const control = message as ConfirmTapControl;
      if (control.op === "show") {
        confirmTap.show(control.id, control.kind);
        confirm = { ...confirm, targetId: control.id, kind: control.kind };
      } else {
        if (control.op === "commit") confirmTap.commit();
        else confirmTap.hide();
        confirm = { ...confirm, targetId: null, kind: null };
      }
      present();
    }
  });
  const { client, present } = fallbackClient(query, () => ({ extensions, pointerTargets: { climb: policy.climb } }), null);
  const reader = createClientStreamInputReader(client);
  disposeReader = () => { reader.dispose(); client.dispose(); };
  // Missing test controllers suppress those features in the same fixtures on both paths.
  return { reader: { ...reader, heldCard: heldCard && reader.heldCard, confirmTap: confirmTap && reader.confirmTap }, present };
}

function flushFrames(): void {
  const pending = frames.splice(0);
  for (const cb of pending) cb(0);
}

function pointerEvent(
  type: string,
  init: { clientX: number; clientY: number; button?: number; buttons?: number; pointerId?: number; pointerType?: string }
): Event {
  const event = new MouseEvent(type, {
    bubbles: true,
    cancelable: true,
    clientX: init.clientX,
    clientY: init.clientY,
    button: init.button ?? 0,
    buttons: init.buttons ?? 0
  }) as Event;
  Object.defineProperty(event, "pointerType", { value: init.pointerType ?? "mouse" });
  Object.defineProperty(event, "pointerId", { value: init.pointerId ?? 1 });
  return event;
}

const touch = (type: string, init: { clientX: number; clientY: number; pointerId?: number }) =>
  pointerEvent(type, { ...init, pointerType: "touch" });

/** A mapping that refuses everything outside the 0..1000 square (the letterbox / off-canvas region). */
const inside = (x: number, y: number) => x >= 0 && y >= 0 && x <= 1000 && y <= 1000;

type StubMap = (clientX: number, clientY: number) => { x: number; y: number; item: number | null; drawn?: StreamGamePoint["drawn"] } | null;

/**
 * A client whose mapping is an explicit, non-identity function, so a test can tell mapped from raw coordinates. A
 * null answer is a point the mapping refuses (a letterbox bar, off the canvas).
 */
function stubClient(map: StubMap): StreamInputClient {
  return {
    clientToGame: (clientX, clientY): StreamGamePoint | null => {
      const p = map(clientX, clientY);
      return p === null ? null : { point: { x: p.x, y: p.y }, item: p.item, drawn: p.drawn ?? { x: clientX, y: clientY } };
    }
  };
}

function makeInput(options: {
  map?: StubMap;
  nextTapEcho?: StreamInputClient["nextTapEcho"];
  dragReturn?: StreamInputReader["dragReturn"];
  frameOfSeq?: StreamInputOptions["frameOfSeq"];
  items?: Record<number, Partial<ItemMeta>>;
  parents?: Record<number, number>;
  tapToFocus?: () => boolean;
  clock?: () => number;
  heldCard?: HeldCardController;
  raiseHeldCard?: () => boolean;
  raiseHandCards?: () => boolean;
  unfocusOnRelease?: () => boolean;
  confirmTap?: ConfirmTapController;
  confirmTapEnabled?: () => boolean;
  confirmButtonReady?: () => boolean;
  resolveTarget?: StreamInputReader["resolveTarget"];
  moveFlush?: StreamInputOptions["moveFlush"];
  clientCardsAck?: StreamInputOptions["clientCardsAck"];
  clientCards?: ClientCardsController;
  send?: StreamInputOptions["send"];
} = {}) {
  const map = options.map ?? ((x, y) => ({ x, y, item: null }));
  let client: StreamInputClient | null = stubClient(map);
  if (options.nextTapEcho) client.nextTapEcho = options.nextTapEcho;
  const policy = createPointerTargetModule();
  const query = {
    meta: (id: number) => options.items?.[id] ? { id, node: true, groups: [], meta: {}, ...options.items[id] } : null,
    parent: (id: number) => options.parents?.[id] ?? null,
    hitTest: (x: number, y: number) => map(x, y)?.item ?? null,
    children: (id: number) => Uint32Array.from(
      Object.entries(options.parents ?? {}).filter(([, parent]) => parent === id).map(([child]) => Number(child))
    )
  } as ItemQuery;
  policy.extension.beforeDraw?.({ query } as never);
  const { reader, present } = makeReader(policy, query, options.heldCard, options.confirmTap);
  capture = createStreamInput({
    stage,
    getClient: () => client,
    send: options.send ?? ((m) => `input:${sent.push(m)}`),
    clientCardsAck: options.clientCardsAck,
    clientCards: options.clientCards,
    tapToFocus: options.tapToFocus,
    reader: { ...reader, dragReturn: options.dragReturn ?? reader.dragReturn, resolveTarget: options.resolveTarget },
    frameOfSeq: options.frameOfSeq,
    now: options.clock,
    raiseHeldCard: options.raiseHeldCard,
    raiseHandCards: options.raiseHandCards,
    unfocusOnRelease: options.unfocusOnRelease,
    confirmTapEnabled: options.confirmTapEnabled,
    confirmButtonReady: options.confirmButtonReady,
    ...(options.moveFlush ? { moveFlush: options.moveFlush } : {})
  });
  return present;
}

/** A fake held-card controller: `handCardFor` answers with the same item id when `isHand` says so. */
function heldController(isHand: (item: number | null) => boolean): { controller: HeldCardController; setHeld: ReturnType<typeof vi.fn> } {
  const setHeld = vi.fn();
  return {
    controller: {
      handCardFor: (item) => (isHand(item) ? item : null),
      setHeld,
      dispose: vi.fn()
    } as HeldCardController,
    setHeld
  };
}

/** A fake confirm-tap controller that classifies `item` as `hit`, and records show/hide. */
function confirmController(hit: { id: number; kind: "shop"; retapActivates?: boolean } | null): { controller: ConfirmTapController; show: ReturnType<typeof vi.fn>; hide: ReturnType<typeof vi.fn> } {
  const show = vi.fn();
  const hide = vi.fn();
  return {
    controller: {
      classify: () => hit,
      show,
      hide,
      dispose: vi.fn(),
      commit: () => { hide(); return true; },
      state: { targetId: null, kind: null, rect: null, belowOverlay: false }
    } as ConfirmTapController,
    show,
    hide
  };
}

beforeEach(() => {
  document.body.innerHTML = "";
  frames = [];
  vi.stubGlobal("requestAnimationFrame", (cb: FrameRequestCallback) => frames.push(cb));
  vi.stubGlobal("cancelAnimationFrame", () => {});
  stage = document.createElement("div");
  document.body.appendChild(stage);
  sent = [];
  modality.current = "unknown";
  modality.listeners.clear();
});

afterEach(() => {
  capture?.dispose();
  disposeReader?.();
  disposeReader = undefined;
  vi.unstubAllGlobals();
});

it("uses the receiver setup's climb and live settings on the Scenewire fallback", () => {
  const scene = "res://scenes/shop.tscn";
  const items: ItemMeta[] = [
    { id: 1, node: true, groups: [RS_GROUP_SHOP_ITEM], meta: {}, scene, path: "Shelf" },
    { id: 2, node: true, groups: [], meta: {}, scene, path: "Shelf/Price" }
  ];
  const query: ItemQuery = {
    meta: (id) => items.find((item) => item.id === id) ?? null,
    parent: (id) => id === 2 ? 1 : null,
    children: (id) => Uint32Array.from(id === 1 ? [2] : []),
    transform: () => [1, 0, 0, 1, 10, 20],
    rect: () => null,
    controlRect: () => null,
    subtreeRect: () => null,
    visible: () => true,
    hitTest: () => 2
  };
  const init: ReceiverInit = {
    settings: {
      raiseHandCards: false, uiScaling: false, raiseHeldCard: false, confirmTap: false,
      streamClientDecor: false, streamDecorFrozen: false, streamIntentsFrozen: false,
      streamStaticBg: false, streamStaticBgMode: "host"
    },
    designWidth: 1920, interactive: true, latProbe: false
  };
  const { client, present } = fallbackClient(query, setup, structuredClone(init));
  const reader = createClientStreamInputReader(client);
  disposeReader = () => { reader.dispose(); client.dispose(); };
  present(7);

  expect(reader.resolveTarget?.(30, 40)).toEqual({
    key: 1, identity: { item: 1, scene, path: "Shelf" }, local: { x: 20, y: 20 }, frame: 7
  });
  expect(reader.confirmTap?.classify(2)).toBeNull();
  client.control(RECEIVER_SETTINGS_ID, { confirmTap: true });
  expect(reader.confirmTap?.classify(2)).toEqual({ id: 1, kind: "shop" });
  client.control(RECEIVER_SETTINGS_ID, { confirmTap: false });
  expect(reader.confirmTap?.classify(2)).toBeNull();
});

it("arms the picked Crystal Sphere cell and routes only the retap to that instance", () => {
  const scene = "res://scenes/events/custom/crystal_sphere/crystal_sphere_cell.tscn";
  const items = new Map<number, ItemMeta>([
    [10, { id: 10, node: true, groups: [], meta: {}, scene, path: ".", instanceId: "100",
      script: "res://events/NCrystalSphereCell.cs", mouseFilter: "stop" }],
    [20, { id: 20, node: true, groups: [], meta: {}, scene, path: ".", instanceId: "200",
      script: "res://events/NCrystalSphereCell.cs", mouseFilter: "stop" }],
    [21, { id: 21, node: true, groups: [], meta: {}, scene, path: "HoveredFg", mouseFilter: "ignore" }],
    [30, { id: 30, node: true, groups: [], meta: {}, instanceId: "300",
      script: "res://events/NDivinationButton.cs", mouseFilter: "stop" }],
    [40, { id: 40, node: true, groups: [], meta: {}, instanceId: "400",
      script: "res://ui/NBackButton.cs", mouseFilter: "stop" }]
  ]);
  const boxes = new Map([
    [10, { x: 100, y: 100, w: 57, h: 57 }],
    [20, { x: 157, y: 100, w: 57, h: 57 }],
    [21, { x: 146, y: 88, w: 79, h: 80 }],
    [30, { x: 400, y: 100, w: 395, h: 128 }],
    [40, { x: 100, y: 100, w: 114, h: 57 }]
  ]);
  const identity = [1, 0, 0, 1, 0, 0] as const;
  let overlay = false;
  let active = true;
  const visible = (id: number) => id === 40 ? overlay : active && items.has(id);
  const hitTest = (x: number, y: number) => [...boxes].reverse().find(([id, box]) =>
    visible(id) && items.get(id)?.mouseFilter === "stop" &&
    x >= box.x && x < box.x + box.w && y >= box.y && y < box.y + box.h
  )?.[0] ?? null;
  const query: ItemQuery = {
    meta: (id) => items.get(id) ?? null,
    parent: (id) => id === 21 ? 20 : null,
    children: (id) => id === 20 ? Uint32Array.of(21) : new Uint32Array(),
    transform: () => identity,
    rect: (id) => id === 21 ? boxes.get(id)! : null,
    controlRect: (id) => boxes.get(id) ?? null,
    subtreeRect: () => null,
    visible,
    hitTest
  };
  const policy = createPointerTargetModule();
  const confirm = createConfirmTapExtension();
  const { client, present } = fallbackClient(query, () => ({
    extensions: [policy.extension, confirm.extension],
    pointerTargets: { climb: policy.climb }
  }), null);
  const reader = createClientStreamInputReader(client);
  disposeReader = () => { reader.dispose(); client.dispose(); };
  let seq = 0;
  function draw() {
    const frame = { seq: ++seq, now: 0, query, overrides: { effective: () => identity } } as unknown as ExtensionFrame;
    policy.extension.beforeDraw?.(frame);
    confirm.extension.beforeDraw?.(frame);
    present(seq);
  }
  draw();
  let clock = 0;
  let enabled = true;
  const inputClient = stubClient((x, y) => ({ x, y, item: query.hitTest(x, y) }));
  capture = createStreamInput({
    stage, getClient: () => inputClient, send: (message) => { sent.push(message); return null; },
    reader, tapToFocus: () => enabled, now: () => clock, confirmTapEnabled: () => true
  });

  function tap(x: number, pointerType = "touch") {
    clock += 250;
    sent.length = 0;
    for (const type of ["pointerdown", "pointerup"]) {
      stage.dispatchEvent(pointerEvent(type, { clientX: x, clientY: 125, pointerType }));
    }
    return sent.filter((message) => message.kind === "click");
  }
  const click = (x: number, targetInstance?: string) => expect.objectContaining({
    kind: "click", button: "left", coordX: x, coordY: 125,
    ...(targetInstance ? { targetInstance } : {})
  });

  expect(reader.resolveTarget?.(156, 125)?.identity.instanceId).toBe("100");
  expect(reader.resolveTarget?.(158, 125)?.identity.instanceId).toBe("200");
  stage.dispatchEvent(pointerEvent("pointermove", { clientX: 156, clientY: 125 }));
  flushFrames();
  expect(tap(156)).toEqual([]);
  expect(sent).toEqual([expect.objectContaining({ kind: "hover", targetInstance: "100" })]);
  expect(tap(158)).toEqual([]);
  expect(reader.confirmTap?.state.targetId).toBeNull();
  expect(tap(158)).toEqual([click(158, "200")]);

  expect(tap(410)).toEqual([click(410, "300")]);
  expect(tap(158)).toEqual([]);
  expect(tap(410, "mouse")).toEqual([
    expect.objectContaining({ pressed: true, targetInstance: "300" }),
    expect.objectContaining({ pressed: false, targetInstance: "300" })
  ]);
  expect(tap(158)).toEqual([]);
  overlay = true;
  draw();
  expect(tap(158)).toEqual([click(158, "400")]);
  overlay = false;
  draw();
  expect(tap(158)).toEqual([]);

  items.set(20, { ...items.get(20)!, mouseFilter: "ignore" });
  draw();
  expect(reader.resolveTarget?.(158, 125)).toBeNull();
  expect(tap(158)).toEqual([{ kind: "click", button: "left", coordX: 158, coordY: 125 }]);
  expect(tap(156)).toEqual([]);
  active = false;
  draw();
  capture.resetCardInput();
  active = true;
  draw();
  expect(tap(156)).toEqual([]);
  enabled = false;
  expect(tap(156)).toEqual([click(156, "100")]);
});

it("restores the confirm button when a shop item is hidden and shown again before the next draw", () => {
  const item: ItemMeta = { id: 7, node: true, groups: [RS_GROUP_SHOP_ITEM], meta: {} };
  const rect = { x: 10, y: 20, w: 30, h: 40 };
  const identity = [1, 0, 0, 1, 0, 0] as const;
  const query: ItemQuery = {
    meta: (id) => id === item.id ? item : null,
    parent: () => null,
    children: () => new Uint32Array(),
    transform: () => identity,
    rect: (id) => id === item.id ? rect : null,
    controlRect: () => null,
    subtreeRect: () => null,
    visible: () => true,
    hitTest: () => item.id
  };
  const { extension } = createConfirmTapExtension();
  const { client, present } = fallbackClient(query, () => ({ extensions: [extension] }), null);
  const reader = createClientStreamInputReader(client);
  disposeReader = () => { reader.dispose(); client.dispose(); };
  const confirm = reader.confirmTap!;
  const overrides = { effective: () => identity } as unknown as OverrideTable;
  const draw = (seq: number) => {
    extension.beforeDraw!({ seq, now: 0, query, overrides, requestRedraw: () => {} });
    present(seq);
  };
  draw(1);
  confirm.show(7, "shop");
  draw(2);
  expect(confirm.state.targetId).toBe(7);

  confirm.hide();
  confirm.show(7, "shop");
  expect(confirm.state.targetId).toBeNull();
  draw(3);
  expect(confirm.state.targetId).toBe(7);
  expect(confirm.commit()).toBe(true);
});

describe.each(["direct", "client"] as const)("%s reader", (mode) => {
  beforeEach(() => { receiver = mode; });
function clientCardsController() {
  return {
    handCardFor: vi.fn<ClientCardsController["handCardFor"]>(() => null),
    activeCard: vi.fn<ClientCardsController["activeCard"]>(() => null),
    wantsFocusAck: vi.fn(() => false),
    setHeld: vi.fn<ClientCardsController["setHeld"]>(),
    down: vi.fn<ClientCardsController["down"]>(),
    move: vi.fn<ClientCardsController["move"]>(() => ({ ack: false })),
    up: vi.fn<ClientCardsController["up"]>(),
    cancel: vi.fn<ClientCardsController["cancel"]>(),
    sent: vi.fn<ClientCardsController["sent"]>(),
    unsent: vi.fn<ClientCardsController["unsent"]>(),
    inputResult: vi.fn<ClientCardsController["inputResult"]>()
  };
}

describe("createStreamInput — client card acknowledgements", () => {
  const controller = clientCardsController;

  it.each([false, true])("uses the final touch point for tap slop with a hand card: %s", (handCard) => {
    const cards = controller();
    if (handCard) {
      cards.handCardFor.mockReturnValue(7);
      cards.move.mockImplementation((x) => ({
        ack: x === 110 && cards.sent.mock.calls.some(([, edge]) => edge === "press")
      }));
    }
    const run = (enabled: boolean) => {
      makeInput({
        map: (x, y) => ({ x, y, item: 7 }),
        items: { 7: { class: handCard ? "NCard" : "NRewardButton" } },
        tapToFocus: () => !handCard, clock: () => 50,
        ...(enabled ? { clientCardsAck: createClientCardsAck(), clientCards: cards } : {})
      });
      const move = touch("pointermove", { clientX: 103, clientY: 100 });
      Object.defineProperty(move, "getCoalescedEvents", {
        value: () => [110, 103].map((clientX) => ({ clientX, clientY: 100 }))
      });
      stage.dispatchEvent(touch("pointerdown", { clientX: 100, clientY: 100 }));
      stage.dispatchEvent(move);
      stage.dispatchEvent(touch("pointerup", { clientX: 103, clientY: 100 }));
      capture.dispose();
      return sent.splice(0);
    };

    const flagOff = run(false);
    expect(flagOff).toEqual([
      { kind: "hover", coordX: 103, coordY: 100 },
      ...(handCard ? [{ kind: "click", button: "left", coordX: 103, coordY: 100 }] : [])
    ]);
    expect(run(true)).toEqual(flagOff);
    expect(cards.move.mock.calls).toEqual([[110, 100, 50, 100], [103, 100, 50, 100]]);
    expect(cards.sent).not.toHaveBeenCalled();
  });

  it.each(["mouse", "pen"])("marks %s button edges without involving the touch controller", (pointerType) => {
    const acks = createClientCardsAck();
    const cards = controller();
    const map = (x: number, y: number) => ({ x: x * 2, y: y * 2, item: null });
    makeInput({ map, clientCardsAck: acks, clientCards: cards });
    const emit = (type: string, clientX: number) => {
      stage.dispatchEvent(pointerEvent(type, { clientX, clientY: 100, pointerType }));
      flushFrames();
    };
    emit("pointerdown", 100);
    emit("pointermove", 105);
    emit("pointermove", 108);
    emit("pointermove", 155);
    emit("pointerup", 155);
    expect(sent.filter(m => m.ack)).toEqual([
      { kind: "click", button: "left", pressed: true, coordX: 200, coordY: 200, ack: true },
      { kind: "click", button: "left", pressed: false, coordX: 310, coordY: 200, ack: true }
    ]);
    expect(cards.down).not.toHaveBeenCalled();
    expect(cards.move).not.toHaveBeenCalled();
    expect(cards.sent).not.toHaveBeenCalled();
  });

  it.each(["frame", "event"] as const)("sends each requested touch sample before the %s batch and binds one drag ack per gesture", async (moveFlush) => {
    const acks = createClientCardsAck();
    const cards = controller();
    cards.move.mockImplementation((x) => ({ ack: [222, 262, 280].includes(x) }));
    let now = 50;
    makeInput({
      map: (x, y) => ({ x: x * 2, y: y * 3, item: 7, drawn: { x: x * 2, y: y * 3 } }),
      clientCardsAck: acks, clientCards: cards, clock: () => now, moveFlush,
      resolveTarget: (x) => x === 131 ? { key: 8, identity: { item: 8, instanceId: "123" }, local: { x: 1, y: 2 } } : null
    });
    const emit = (type: string, clientX: number) => stage.dispatchEvent(touch(type, { clientX, clientY: 100 }));
    emit("pointerdown", 100);
    emit("pointermove", 104);
    emit("pointermove", 111);
    emit("pointermove", 125);
    for (const type of ["pointerdown", "pointermove", "pointerup"]) {
      stage.dispatchEvent(touch(type, { clientX: 131, clientY: 100, pointerId: 2 }));
    }
    expect(cards.down).toHaveBeenCalledExactlyOnceWith(7, 200, 300, 50, 300);
    expect(sent).toEqual([
      { kind: "hover", coordX: 200, coordY: 300 },
      { kind: "click", button: "left", pressed: true, coordX: 200, coordY: 300, ack: true },
      { kind: "hover", coordX: 222, coordY: 300, ack: true }
    ]);

    now = 60;
    const event = touch("pointermove", { clientX: 150, clientY: 100 });
    Object.defineProperty(event, "getCoalescedEvents", {
      value: () => [131, 140, 150].map((clientX) => ({ clientX, clientY: 100 }))
    });
    stage.dispatchEvent(event);
    expect(cards.move.mock.calls).toEqual([208, 222, 250, 262, 280, 300].map((x, i) => [x, 300, i < 3 ? 50 : 60, 300]));
    expect(sent.slice(3)).toEqual([
      { kind: "hover", coordX: 250, coordY: 300 },
      { kind: "hover", coordX: 262, coordY: 300, targetInstance: "123", localX: 1, localY: 2, ack: true },
      { kind: "hover", coordX: 280, coordY: 300, ack: true }
    ]);

    emit("pointermove", 160);
    if (moveFlush === "frame") flushFrames();
    else await Promise.resolve();
    emit("pointerup", 165);
    expect(sent.slice(6)).toEqual([
      { kind: "hover", coordX: 320, coordY: 300 },
      { kind: "click", button: "left", pressed: false, coordX: 330, coordY: 300, ack: true }
    ]);
    expect(cards.up).toHaveBeenCalledExactlyOnceWith(330, 300, 60);
    expect(cards.sent.mock.calls).toEqual([
      ["input:2", "press"], ["input:3", "drag"], ["input:5", "crossing"], ["input:6", "crossing"], ["input:8", "release"]
    ]);
    expect(cards.up.mock.invocationCallOrder[0]).toBeLessThan(cards.sent.mock.invocationCallOrder[4]!);
    acks.receive({ type: "input-result", requestId: "input:5", success: true, frame: 12 });
    expect(acks.debug.acks()).toEqual([{ requestId: "input:5", kind: "hover", sentMs: 60, success: true, frame: 12 }]);

    emit("pointerdown", 100);
    emit("pointermove", 111);
    expect(cards.sent).toHaveBeenLastCalledWith("input:11", "drag");
  });

  it("passes the mapped press and uses the drag send point for the zone", () => {
    const cards = controller();
    cards.move.mockReturnValueOnce({ ack: true });
    makeInput({
      clientCardsAck: createClientCardsAck(), clientCards: cards, clock: () => 50,
      map: (x, y) => ({ x: x * 2 - 50, y: y * 3 - 25, item: 7, drawn: { x: x * 2, y: y * 3 } })
    });
    const emit = (type: string, clientX: number) => stage.dispatchEvent(touch(type, { clientX, clientY: 100 }));
    emit("pointerdown", 100);
    emit("pointermove", 110);
    emit("pointermove", 125);
    flushFrames();
    emit("pointerup", 130);
    expect(cards.down).toHaveBeenCalledExactlyOnceWith(7, 200, 300, 50, 275);
    expect(cards.move.mock.calls).toEqual([[220, 300, 50, 300], [250, 300, 50, 300]]);
    expect(cards.up).toHaveBeenCalledExactlyOnceWith(260, 300, 50);
    expect(sent).toEqual([
      { kind: "hover", coordX: 150, coordY: 275 },
      { kind: "click", button: "left", pressed: true, coordX: 150, coordY: 275, ack: true },
      { kind: "hover", coordX: 220, coordY: 300, ack: true },
      { kind: "hover", coordX: 250, coordY: 300 },
      { kind: "click", button: "left", pressed: false, coordX: 260, coordY: 300, ack: true }
    ]);
    sent.length = 0;
    emit("pointerdown", 130);
    emit("pointerup", 130);
    expect(sent).toEqual([
      { kind: "hover", coordX: 210, coordY: 275 },
      { kind: "click", button: "left", coordX: 210, coordY: 275 }
    ]);
  });

  it.each([false, true])("keeps the focus hover and park for a still hold with client cards %s", (enabled) => {
    vi.useFakeTimers();
    try {
      const cards = controller();
      cards.handCardFor.mockReturnValue(7);
      makeInput({
        map: (x, y) => ({ x, y, item: 7 }), tapToFocus: () => false, clock: () => 50,
        ...(enabled ? { clientCardsAck: createClientCardsAck(), clientCards: cards }
          : { heldCard: heldController((item) => item === 7).controller })
      });
      stage.dispatchEvent(touch("pointerdown", { clientX: 640, clientY: 900 }));
      vi.advanceTimersByTime(PEEK_MS - 1);
      expect(sent).toEqual([]);
      vi.advanceTimersByTime(1);
      expect(sent).toEqual([{ kind: "hover", coordX: 640, coordY: 900 }]);
      stage.dispatchEvent(touch("pointerup", { clientX: 640, clientY: 900 }));
      expect(sent).toEqual([{ kind: "hover", coordX: 640, coordY: 900 }, { kind: "hover", coordX: 0, coordY: 0 }]);
      if (enabled) {
        expect(cards.down).toHaveBeenCalledExactlyOnceWith(7, 640, 900, 50, 900);
        expect(cards.setHeld.mock.calls).toEqual([[7, 900, "peek"], [null, 900, "drag"]]);
        expect(cards.up).toHaveBeenCalledExactlyOnceWith(640, 900, 50);
      }
    } finally {
      vi.useRealTimers();
    }
  });

  it.each(["hand card", "non-card re-grab"])("keeps the same drag input with lift on for a %s", hit => {
    const run = (enabled: boolean) => {
      const cards = controller();
      cards.activeCard.mockReturnValue(7);
      cards.handCardFor.mockReturnValue(hit === "hand card" ? 7 : null);
      cards.move.mockReturnValueOnce({ ack: true });
      let lift = 0;
      cards.setHeld.mockImplementation((item, _y, mode) => {
        lift = item !== null && mode === "drag" ? 300 : 0;
      });
      makeInput({
        map: (x, y) => ({ x, y: y + lift, item: hit === "hand card" ? 7 : 8 }),
        clientCardsAck: createClientCardsAck(), clientCards: cards, raiseHeldCard: () => enabled
      });
      stage.dispatchEvent(touch("pointerdown", { clientX: 100, clientY: 900 }));
      stage.dispatchEvent(touch("pointermove", { clientX: 110, clientY: 800 }));
      stage.dispatchEvent(touch("pointermove", { clientX: 130, clientY: 700 }));
      flushFrames();
      stage.dispatchEvent(touch("pointerup", { clientX: 140, clientY: 600 }));
      if (enabled) expect(cards.setHeld.mock.calls).toEqual([[7, 800, "drag", 900], [7, 700, "drag", 900], [null, 0, "drag"]]);
      else expect(cards.setHeld.mock.calls).toEqual([[null, 0, "drag"]]);
      capture.dispose();
      return sent.splice(0);
    };
    const plain = run(false);
    expect(plain).toContainEqual({ kind: "click", button: "left", pressed: false, coordX: 140, coordY: 600, ack: true });
    expect(run(true)).toEqual(plain);
  });

  it("sends the same stationary non-card re-grab messages with lift on and off", () => {
    vi.useFakeTimers();
    try {
      const run = (enabled: boolean) => {
        const cards = controller();
        cards.activeCard.mockReturnValue(7);
        makeInput({
          map: (x, y) => ({ x, y, item: 8 }), tapToFocus: () => false,
          clientCardsAck: createClientCardsAck(), clientCards: cards, raiseHeldCard: () => enabled
        });
        stage.dispatchEvent(touch("pointerdown", { clientX: 640, clientY: 900 }));
        vi.advanceTimersByTime(PEEK_MS);
        stage.dispatchEvent(touch("pointerup", { clientX: 640, clientY: 900 }));
        expect(cards.up).toHaveBeenCalledOnce();
        expect(cards.setHeld).not.toHaveBeenCalled();
        capture.dispose();
        return sent.splice(0);
      };
      const plain = run(false);
      expect(plain).toContainEqual({ kind: "click", button: "left", coordX: 640, coordY: 900 });
      expect(run(true)).toEqual(plain);
    } finally {
      vi.useRealTimers();
    }
  });

  it("reports an unsent release after the controller receives the lift", () => {
    const cards = controller();
    cards.move.mockReturnValueOnce({ ack: true });
    makeInput({
      clientCardsAck: createClientCardsAck(), clientCards: cards,
      send: (message) => message.pressed === false ? null : `input:${sent.push(message)}`
    });
    stage.dispatchEvent(touch("pointerdown", { clientX: 100, clientY: 100 }));
    stage.dispatchEvent(touch("pointermove", { clientX: 110, clientY: 100 }));
    stage.dispatchEvent(touch("pointerup", { clientX: 120, clientY: 100 }));
    expect(cards.unsent).toHaveBeenCalledExactlyOnceWith("release");
    expect(cards.up.mock.invocationCallOrder[0]).toBeLessThan(cards.unsent.mock.invocationCallOrder[0]!);
    expect(cards.sent.mock.calls).toEqual([["input:2", "press"], ["input:3", "drag"]]);
  });

  it("leaves ordinary touch motion unmarked when the controller asks for no acknowledgement", () => {
    const cards = controller();
    makeInput({ clientCardsAck: createClientCardsAck(), clientCards: cards });
    stage.dispatchEvent(touch("pointerdown", { clientX: 100, clientY: 100 }));
    stage.dispatchEvent(touch("pointermove", { clientX: 110, clientY: 100 }));
    stage.dispatchEvent(touch("pointermove", { clientX: 120, clientY: 100 }));
    flushFrames();
    expect(sent.at(-1)).toEqual({ kind: "hover", coordX: 120, coordY: 100 });
    expect(cards.sent.mock.calls).toEqual([["input:2", "press"]]);
  });

  it.each(["cancel", "scroll", "dispose"])("cancels the controller on %s without reporting a lift", (end) => {
    const cards = controller();
    makeInput({ clientCardsAck: createClientCardsAck(), clientCards: cards });
    stage.dispatchEvent(touch("pointerdown", { clientX: 100, clientY: 100 }));
    if (end === "cancel") {
      stage.dispatchEvent(touch("pointermove", { clientX: 120, clientY: 100 }));
      stage.dispatchEvent(touch("pointercancel", { clientX: 120, clientY: 100 }));
      expect(sent.at(-1)).toMatchObject({ kind: "click", pressed: false, ack: true });
    } else if (end === "scroll") {
      stage.dispatchEvent(touch("pointerdown", { clientX: 120, clientY: 100, pointerId: 2 }));
      stage.dispatchEvent(touch("pointermove", { clientX: 120, clientY: 130, pointerId: 2 }));
      stage.dispatchEvent(touch("pointerup", { clientX: 120, clientY: 130, pointerId: 2 }));
      stage.dispatchEvent(touch("pointerup", { clientX: 100, clientY: 100 }));
      expect(cards.down).toHaveBeenCalledTimes(1);
      expect(cards.move).not.toHaveBeenCalled();
    } else capture.dispose();
    expect(cards.cancel).toHaveBeenCalledTimes(1);
    expect(cards.up).not.toHaveBeenCalled();
  });

  it("reports a touch lift even when the capture commits a single tap", () => {
    const cards = controller();
    makeInput({ clientCardsAck: createClientCardsAck(), clientCards: cards, clock: () => 50 });
    stage.dispatchEvent(touch("pointerdown", { clientX: 100, clientY: 100 }));
    stage.dispatchEvent(touch("pointerup", { clientX: 102, clientY: 101 }));
    expect(cards.up).toHaveBeenCalledExactlyOnceWith(102, 101, 50);
    expect(cards.sent).not.toHaveBeenCalled();
  });

  it.each([true, false])("acknowledges the card tap hover before reporting the lift (sent: %s)", succeeds => {
    const acks = createClientCardsAck();
    const cards = controller();
    cards.wantsFocusAck.mockReturnValue(true);
    makeInput({
      map: (x, y) => ({ x, y, item: 7 }),
      clientCardsAck: acks, clientCards: cards,
      send: message => {
        const id = `input:${sent.push(message)}`;
        return message.ack && !succeeds ? null : id;
      }
    });
    stage.dispatchEvent(touch("pointerdown", { clientX: 100, clientY: 100 }));
    stage.dispatchEvent(touch("pointerup", { clientX: 102, clientY: 101 }));
    expect(sent).toEqual([
      { kind: "hover", coordX: 102, coordY: 101, ack: true },
      { kind: "click", button: "left", coordX: 102, coordY: 101 }
    ]);
    const edge = succeeds ? cards.sent : cards.unsent;
    expect(edge.mock.calls).toEqual(succeeds ? [["input:1", "focus"]] : [["focus"]]);
    expect(edge.mock.invocationCallOrder[0]).toBeLessThan(cards.up.mock.invocationCallOrder[0]!);
    if (succeeds) {
      acks.receive({ type: "input-result", requestId: "input:1", success: true, frame: 42 });
      expect(acks.debug.acks()).toEqual([expect.objectContaining({ requestId: "input:1", kind: "hover", frame: 42 })]);
    }
  });

  it("marks exactly one outgoing hover when requested", () => {
    const acks = createClientCardsAck();
    const cards = controller();
    makeInput({ clientCardsAck: acks, clientCards: cards });
    const move = (clientX: number) => {
      stage.dispatchEvent(pointerEvent("pointermove", { clientX, clientY: 50 }));
      flushFrames();
    };
    move(10);
    acks.debug.ackNextHover();
    stage.dispatchEvent(pointerEvent("pointerdown", { clientX: 10, clientY: 50 }));
    stage.dispatchEvent(pointerEvent("pointerup", { clientX: 10, clientY: 50 }));
    move(20);
    move(30);
    expect(sent.filter(m => m.kind === "hover")).toEqual([
      { kind: "hover", coordX: 10, coordY: 50 },
      { kind: "hover", coordX: 20, coordY: 50, ack: true },
      { kind: "hover", coordX: 30, coordY: 50 }
    ]);
    expect(cards.sent).not.toHaveBeenCalled();
  });
});

describe("createStreamInput — Raise Hand drag coordinates", () => {
  const lift = 119;
  const x = 500;
  const hit = 7;
  const hover = (y: number) => ({ kind: "hover", coordX: x, coordY: y });
  const left = (y: number, pressed: boolean) => ({ kind: "click", button: "left", pressed, coordX: x, coordY: y });
  const target = (y: number, raise = lift) => ({ targetInstance: "123", localX: 50, localY: y - (860 - raise) });

  function fixture({ raise = lift, prediction = false, pointerType = "mouse",
    map = (x, y) => y < 0 || y > 1080 ? null : { x, y: y + raise, item: hit }
  }: { raise?: number; prediction?: boolean; pointerType?: string; map?: StubMap } = {}) {
    const held = heldController((item) => item === hit);
    const cards = clientCardsController();
    cards.handCardFor.mockReturnValue(hit);
    makeInput({
      map,
      heldCard: prediction ? undefined : held.controller,
      resolveTarget: (x, y) => map(x, y)?.item === hit ? { key: hit, identity: { item: hit, instanceId: "123" },
        local: { x: 50, y: y - (860 - raise) } } : null,
      ...(prediction ? { clientCards: cards } : {})
    });
    const finger = (type: string, y: number) => stage.dispatchEvent(touch(type, { clientX: x, clientY: y }));
    const mouse = (type: string, y: number, buttons = 0, button = 0) => stage.dispatchEvent(pointerEvent(type, {
      clientX: x, clientY: y, button, buttons, pointerType
    }));
    return { finger, mouse };
  }

  it.each([
    { grab: 930, peek: false }, { grab: 930, peek: true }, { grab: 800, peek: false }
  ])("focuses at the mapped point and presses at the drawn point for grab $grab, peek $peek", ({ grab, peek }) => {
    vi.useFakeTimers();
    try {
      const { finger } = fixture();
      finger("pointerdown", grab);
      if (peek) vi.advanceTimersByTime(PEEK_MS);
      finger("pointermove", grab - 20);
      const focus = { ...hover(grab + lift), ...target(grab) };
      expect(sent).toEqual([
        ...(peek ? [focus] : []), focus,
        { ...left(grab, true), ...target(grab) }
      ]);
    } finally {
      vi.useRealTimers();
    }
  });

  it.each([
    { pointer: "touch", prediction: false }, { pointer: "touch", prediction: true },
    { pointer: "mouse", prediction: false }, { pointer: "mouse", prediction: true }
  ])("sends drawn moves and release for $pointer with prediction $prediction", ({ pointer, prediction }) => {
    const { finger, mouse } = fixture({ prediction });
    if (pointer === "touch") {
      finger("pointerdown", 930);
      finger("pointermove", 910);
    } else {
      mouse("pointermove", 940); // Still buffered when the mouse press arrives.
      mouse("pointerdown", 930, 1);
      mouse("pointermove", 910, 1);
    }
    flushFrames();
    if (pointer === "touch") finger("pointerup", 900);
    else mouse("pointerup", 900);
    expect(sent).toEqual([
      ...(pointer === "mouse" ? [{ ...hover(1059), ...target(940) }] : []),
      { ...hover(1049), ...target(930) },
      { ...left(930, true), ...target(930) },
      { ...hover(910), ...target(910) },
      { ...left(900, false), ...target(900) }
    ]);
  });

  it.each([
    { pointerType: "mouse", buffered: false }, { pointerType: "pen", buffered: false },
    { pointerType: "mouse", buffered: true }, { pointerType: "pen", buffered: true }
  ])("focuses a raised top-strip grab for $pointerType with buffered off-card hover $buffered", ({ pointerType, buffered }) => {
    const { mouse } = fixture({ pointerType, map: (x, y) => y === 690 ? { x, y, item: null } : { x, y: y + lift, item: hit } });
    if (buffered) mouse("pointermove", 690);
    mouse("pointerdown", 800, 1);
    expect(sent).toEqual([
      ...(buffered ? [hover(690)] : []),
      { ...hover(919), ...target(800) },
      { ...left(800, true), ...target(800) }
    ]);
  });

  it.each(["off-picture", "cancel", "matches old press"])("keeps the drawn touch position when the first move is %s", (path) => {
    const { finger } = fixture();
    finger("pointerdown", 930);
    const move = path === "matches old press" ? 1049 : -10;
    finger("pointermove", move);
    flushFrames();
    finger(path === "cancel" ? "pointercancel" : "pointerup", -10);
    expect(sent).toEqual([
      { ...hover(1049), ...target(930) },
      { ...left(930, true), ...target(930) },
      ...(move < 0 ? [] : [{ ...hover(move), ...target(move) }]),
      { ...left(move < 0 ? 930 : move, false), ...(path === "cancel" ? {} : target(move < 0 ? 930 : move)) }
    ]);
  });

  it.each(["pointercancel", "pointerup"])("releases at the drawn mouse press on %s before a mapped move", (end) => {
    const { mouse } = fixture();
    mouse("pointerdown", 930, 1);
    mouse(end, -10);
    expect(sent).toEqual([
      { ...hover(1049), ...target(930) }, { ...left(930, true), ...target(930) }, left(930, false)
    ]);
  });

  it.each([
    { pointer: "touch", prediction: false }, { pointer: "touch", prediction: true },
    { pointer: "mouse", prediction: false }, { pointer: "mouse", prediction: true }
  ])("keeps a focused-card grab on the drawn point over raised neighbours for $pointer, prediction $prediction",
    ({ pointer, prediction }) => {
      // The grabbed card is the focused one (no lift); the neighbour above it is still drawn 119 px higher.
      const neighbour = 8;
      const map: StubMap = (x, y) => y >= 920 ? { x, y, item: hit } : { x, y: y + lift, item: neighbour };
      const held = heldController((item) => item === hit);
      const cards = clientCardsController();
      cards.handCardFor.mockReturnValue(hit);
      makeInput({
        map,
        raiseHandCards: () => true,
        heldCard: prediction ? undefined : held.controller,
        resolveTarget: (x, y) => map(x, y)?.item === hit
          ? { key: hit, identity: { item: hit, instanceId: "123" }, local: { x: 50, y: y - 860 } } : null,
        ...(prediction ? { clientCards: cards } : {})
      });
      const press = { targetInstance: "123", localX: 50, localY: 70 };
      if (pointer === "touch") {
        stage.dispatchEvent(touch("pointerdown", { clientX: x, clientY: 930 }));
        stage.dispatchEvent(touch("pointermove", { clientX: x, clientY: 900 }));
        flushFrames();
        stage.dispatchEvent(touch("pointerup", { clientX: x, clientY: 890 }));
      } else {
        const mouse = (type: string, y: number, buttons: number) =>
          stage.dispatchEvent(pointerEvent(type, { clientX: x, clientY: y, button: 0, buttons, pointerType: "mouse" }));
        mouse("pointerdown", 930, 1);
        mouse("pointermove", 900, 1);
        flushFrames();
        mouse("pointerup", 890, 0);
      }
      const edges = sent.filter((m) => m.kind === "click" || (m.kind === "hover" && m.coordY !== 930));
      expect(edges).toEqual([
        { ...left(930, true), ...press },
        hover(900),
        left(890, false)
      ]);
    });

  it("uses the drawn point when left joins a held mouse button", () => {
    const { mouse } = fixture();
    mouse("pointerdown", 940, 2, 2);
    mouse("pointermove", 930, 3);
    mouse("pointerup", 900, 2);
    expect(sent).toEqual([
      { ...left(1059, true), button: "right", ...target(940) },
      { ...hover(1049), ...target(930) },
      { ...hover(1049), ...target(930) },
      { ...left(930, true), ...target(930) },
      { ...left(900, false), ...target(900) }
    ]);
  });

  it.each([930, 800])("focuses a raised card when left joins Back without motion at %s", (grab) => {
    const { mouse } = fixture();
    mouse("pointerdown", grab, 8, 3);
    mouse("pointermove", grab, 9);
    expect(sent).toEqual([
      { ...hover(grab + lift), ...target(grab) },
      { ...left(grab, true), ...target(grab) }
    ]);
  });

  it("keeps the drawn mouse cancel point when a second pointer's press is rejected", () => {
    const other = 8;
    const itemAt = (y: number) => y < 860 ? other : hit;
    makeInput({
      map: (x, y) => ({ x, y: y + lift, item: itemAt(y) }),
      heldCard: heldController(item => item === hit || item === other).controller,
      resolveTarget: (_x, y) => {
        const item = itemAt(y);
        return { key: item, identity: { item, instanceId: item === hit ? "123" : "124" },
          local: { x: 50, y: y - (860 - lift) } };
      }
    });
    stage.dispatchEvent(pointerEvent("pointerdown", { clientX: x, clientY: 930, buttons: 1 }));
    stage.dispatchEvent(pointerEvent("pointerdown", { clientX: x, clientY: 800, buttons: 1, pointerType: "pen", pointerId: 2 }));
    stage.dispatchEvent(pointerEvent("pointercancel", { clientX: x, clientY: 930 }));
    expect(sent).toEqual([
      { ...hover(1049), ...target(930) }, { ...left(930, true), ...target(930) }, left(930, false)
    ]);
  });

  it("keeps every coordinate for an unraised hand", () => {
    const { finger, mouse } = fixture({ raise: 0 });
    finger("pointerdown", 960);
    finger("pointermove", 940);
    finger("pointerup", 930);
    mouse("pointermove", 950);
    flushFrames();
    mouse("pointerdown", 950, 1);
    mouse("pointermove", 980, 1);
    mouse("pointerup", 990);
    expect(sent).toEqual([
      { ...hover(960), ...target(960, 0) }, { ...left(960, true), ...target(960, 0) },
      { ...hover(940), ...target(940, 0) }, { ...left(930, false), ...target(930, 0) },
      { ...hover(950), ...target(950, 0) }, { ...left(950, true), ...target(950, 0) },
      { ...hover(980), ...target(980, 0) }, { ...left(990, false), ...target(990, 0) }
    ]);
  });

  it.each(["mouse", "touch"])("keeps unraised %s coordinates through float32 rounding", (pointer) => {
    const { finger, mouse } = fixture({ raise: 0, map: (x, y) => {
      const drawn = { x, y: y - 988 + 988.5049833887043 };
      return { x, y: Math.fround(drawn.y), item: hit, drawn };
    } });
    if (pointer === "mouse") {
      mouse("pointermove", 988);
      mouse("pointerdown", 988, 1);
      mouse("pointerup", 988);
    } else {
      finger("pointerdown", 988);
      finger("pointermove", 968);
      finger("pointerup", 988);
    }
    expect(sent.map(({ kind, pressed, coordY }) => ({ kind, pressed, coordY }))).toEqual([
      { kind: "hover", pressed: undefined, coordY: 988.51 },
      { kind: "click", pressed: true, coordY: 988.51 },
      ...(pointer === "touch" ? [{ kind: "hover", pressed: undefined, coordY: 968.51 }] : []),
      { kind: "click", pressed: false, coordY: 988.51 }
    ]);
  });

  it("keeps unraised touch coordinates over another mapped item without client cards", () => {
    const { finger } = fixture({ raise: 0, map: (x, y) => y >= 900 ? { x, y, item: hit } : { x, y: y + 50, item: 8 } });
    finger("pointerdown", 960);
    finger("pointermove", 800);
    finger("pointerup", 780);
    expect(sent).toEqual([
      { ...hover(960), ...target(960, 0) }, { ...left(960, true), ...target(960, 0) },
      hover(850), left(830, false)
    ]);
  });
});

describe.each([
  { prediction: true, lift: true }, { prediction: true, lift: false },
  { prediction: false, lift: true }, { prediction: false, lift: false }
])("short card drag with prediction $prediction and lift $lift", ({ prediction, lift }) => {
  const W = 100;
  const rows = new Map<number, ItemMeta>([
    [1, { id: 1, node: true, groups: [RS_GROUP_HAND_ROOT], meta: {} }],
    [2, { id: 2, node: true, groups: [RS_GROUP_HAND_CONTAINER], meta: {} }],
    [3, { id: 3, node: true, groups: [RS_GROUP_HAND_HOLDER], meta: {} }],
    [4, { id: 4, node: true, groups: [], meta: {}, path: "." }],
    [5, { id: 5, node: true, groups: [RS_GROUP_TARGETING_ARROW], meta: {} }],
    [6, { id: 6, node: true, groups: [RS_GROUP_HAND_HOLDER], meta: {} }],
    [7, { id: 7, node: true, groups: [], meta: {}, path: "." }]
  ]);

  function fixture(options: { skip?: "press" | "release"; map?: StubMap; unfocus?: boolean; handDrop?: number } = {}) {
    const acks = createClientCardsAck();
    const cards = prediction ? createClientCardsExtension({ frameOfSeq: acks.frameOfSeq, raiseHeldCard: () => lift }) : null;
    const off = cards === null ? createDragReturnExtension() : null;
    const held = cards === null && lift ? createHeldCardExtension() : null;
    const extensions = cards ? [cards.extension] : [off!.extension, ...(held ? [held.extension] : [])];
    const parents: Record<number, number> = { 2: 1, 3: 2, 4: 3, 6: 2, 7: 6 };
    const identity = [1, 0, 0, 1, 0, 0] as const;
    let handDrop = options.handDrop ?? 0;
    let arrow = false;
    let gone = false;
    const exists = (id: number) => rows.has(id) && !(gone && (id === 3 || id === 4));
    const parent = (id: number) => exists(id) ? parents[id] ?? null : null;
    const transform: ItemQuery["transform"] = id => !exists(id) ? null
      : id === 1 ? [1, 0, 0, 1, 0, handDrop] : identity;
    const query: ItemQuery = {
      meta: id => exists(id) ? rows.get(id)! : null,
      parent,
      children: id => Uint32Array.from([...rows.keys()].filter(child => parent(child) === id)),
      transform,
      displayedTransform: transform,
      rect: () => null,
      controlRect: () => null,
      subtreeRect: () => null,
      visible: id => exists(id) && (id !== 5 || arrow),
      hitTest: () => 4
    };
    const overrides = {
      effective: () => identity, get: () => null, set: vi.fn(), clear: vi.fn(), setGlobal: vi.fn(), translate: vi.fn()
    } as unknown as OverrideTable;
    for (const extension of extensions) extension.onItemMeta?.({ form: "full", items: [...rows.values()] });
    disposeReader = () => extensions.forEach(e => e.dispose?.());
    function draw(frame: number, pose: "hand" | "held" | "arrow" | "gone" = "held", seq: number | null = frame) {
      arrow = pose === "arrow";
      gone = pose === "gone";
      parents[3] = pose === "hand" ? 2 : 1;
      if (seq !== null) acks.observer.onTransaction({ seq, frame, arrivalMs: frame });
      for (const extension of extensions) extension.beforeDraw?.({ seq, now: frame, query, overrides, requestRedraw() {} });
    }
    draw(W - 4, "hand");
    const map: StubMap = options.map ?? ((x, y) => ({ x: x + 10, y: y + 20, item: y > 800 ? 4 : null }));
    const client = stubClient(map);
    const send = (message: MirrorInputMessage) => {
      if (message.button === "left" && message.pressed !== undefined &&
          options.skip === (message.pressed ? "press" : "release")) return null;
      return `input:${sent.push(message)}`;
    };
    capture = createStreamInput({
      stage, getClient: () => client, send, frameOfSeq: acks.frameOfSeq,
      ...(cards ? { clientCards: cards.controller, clientCardsAck: acks } : {}),
      raiseHeldCard: () => lift,
      unfocusOnRelease: () => options.unfocus ?? true,
      reader: {
        heldCard: held?.controller,
        dragReturn: cards?.dragReturn ?? off!.source,
        resolveTarget: (x, y) => {
          const holder = map(x, y)?.item === 7 ? 6 : 3;
          return { key: holder, identity: { item: holder, instanceId: holder === 6 ? "124" : "123" }, local: { x: 3, y: 4 } };
        }
      }
    });
    const emit = (type: string, y: number, pointerId = 1) =>
      stage.dispatchEvent(touch(type, { clientX: 100, clientY: y, pointerId }));
    const down = () => emit("pointerdown", 960);
    const move = (y = 920) => { emit("pointermove", y); flushFrames(); };
    const up = (y = 914) => emit("pointerup", y);
    const drag = () => { down(); move(); up(); };
    const reply = (success = true, requestId = `input:${sent.findIndex(
      m => m.button === "left" && m.pressed === false
    ) + 1}`) => {
      const result = { type: "input-result", success, requestId, frame: W } as const;
      acks.receive(result);
      cards?.controller.inputResult(result);
      capture.inputResult(result);
    };
    const setHandDrop = (drop: number) => { handDrop = drop; };
    return { down, move, up, drag, reply, draw, emit, cards, parents, overrides, setHandDrop };
  }

  if (prediction && lift) {
    it.each([0, 100])("sends the same drawn press and drag with a hand drop of %s px", handDrop => {
      const f = fixture({ handDrop, map: (x, y) => ({ x: x - 50, y: y - 25, item: 4 }) });
      const sentEdge = vi.spyOn(f.cards!.controller, "sent");
      f.down();
      f.move(930);
      f.draw(W - 4, "hand", null);
      f.move(830);
      f.up(820);
      expect(sent).toEqual([
        { kind: "hover", coordX: 50, coordY: 935, targetInstance: "123", localX: 3, localY: 4 },
        { kind: "click", button: "left", pressed: true, coordX: 100, coordY: 960, targetInstance: "123", localX: 3, localY: 4, ack: true },
        { kind: "hover", coordX: 100, coordY: 930, targetInstance: "123", localX: 3, localY: 4, ack: true },
        { kind: "hover", coordX: 100, coordY: 830, targetInstance: "123", localX: 3, localY: 4, ack: true },
        { kind: "click", button: "left", pressed: false, coordX: 100, coordY: 820, targetInstance: "123", localX: 3, localY: 4, ack: true }
      ]);
      expect(sentEdge.mock.calls.map(([, kind]) => kind)).toEqual(["press", "drag", "crossing", "release"]);
      expect(vi.mocked(f.overrides.set).mock.calls.some(([id]) => id === 3)).toBe(handDrop === 0);
    });

    it.each([0, 40])("sends the same non-card re-grab after a host pickup with a hand drop of %s px", handDrop => {
      let hit = 4;
      const f = fixture({ handDrop, map: (x, y) => ({ x: x - 50, y: y - 25, item: hit }) });
      f.down();
      f.move(930);
      f.draw(W - 3);
      f.setHandDrop(0);
      f.draw(W - 2);
      f.reply(true, "input:2");
      f.reply(true, "input:3");
      f.up(920);
      f.reply();
      f.draw(W + 1);

      const beforeRegrab = sent.length;
      hit = 999;
      f.down();
      f.move(930);
      f.up(920);
      expect(sent.slice(beforeRegrab)).toEqual([
        { kind: "hover", coordX: 50, coordY: 935, targetInstance: "123", localX: 3, localY: 4 },
        { kind: "click", button: "left", pressed: true, coordX: 50, coordY: 935, targetInstance: "123", localX: 3, localY: 4, ack: true },
        { kind: "hover", coordX: 100, coordY: 930, targetInstance: "123", localX: 3, localY: 4, ack: true },
        { kind: "click", button: "left", pressed: false, coordX: 100, coordY: 920, targetInstance: "123", localX: 3, localY: 4, ack: true }
      ]);
    });

    it.each([0, 100])("sends the same second drag after refusal with a hand drop of %s px and an outstanding crossing reply", handDrop => {
      const f = fixture({ map: (x, y) => ({ x: x - 50, y: y - 25, item: 4 }) });
      f.down();
      f.move(930);
      f.draw(W - 4, "hand", null);
      f.move(800);
      expect(sent.at(-1)).toMatchObject({ kind: "hover", coordY: 800, ack: true });
      f.draw(W - 3, "hand");
      f.setHandDrop(handDrop);
      f.draw(W, "hand");
      f.reply(true, "input:2");
      f.reply(true, "input:3");
      f.draw(W + 1, "hand");
      f.up(820);
      f.draw(W + 1, "hand", null);

      const beforeSecondDrag = sent.length;
      f.down();
      f.move(930);
      f.up(920);
      expect(sent.slice(beforeSecondDrag)).toEqual([
        { kind: "hover", coordX: 50, coordY: 935, targetInstance: "123", localX: 3, localY: 4 },
        { kind: "click", button: "left", pressed: true, coordX: 100, coordY: 960, targetInstance: "123", localX: 3, localY: 4, ack: true },
        { kind: "hover", coordX: 100, coordY: 930, targetInstance: "123", localX: 3, localY: 4, ack: true },
        { kind: "click", button: "left", pressed: false, coordX: 100, coordY: 920, targetInstance: "123", localX: 3, localY: 4, ack: true }
      ]);
    });
  }

  if (!lift) {
    it("sends the drawn press and release even with held-card lift off", () => {
      const f = fixture({ map: (x, y) => ({ x, y: y + 119, item: 4 }) });
      f.drag();
      expect(sent.slice(0, 3).map(({ coordY }) => coordY)).toEqual([1079, 960, 920]);
      expect(sent.at(-1)).toMatchObject({ button: "left", pressed: false, coordY: 914 });
    });
  }

  if (lift) {
    it.each([{ grab: 990, below: 930, above: 850 }, { grab: 800, below: 775, above: 730 }])(
      "uses the drawn press at $grab for the play line and held-card lift", ({ grab, below, above }) => {
        const f = fixture({ map: (x, y) => ({ x, y: y === grab ? y + 119 : y, item: 4 }) });
        f.emit("pointerdown", grab);
        f.move(below);
        f.draw(W - 4, "hand", null);
        f.move(above);
        f.draw(W - 4, "hand", null);
        const liftCalls = vi.mocked(f.overrides.translate).mock.calls.length;
        f.move(below);
        f.draw(W - 4, "hand", null);
        if (prediction) {
          expect(sent.filter((m) => m.kind === "hover" && m.ack).map((m) => m.coordY)).toEqual([below, above, below]);
        } else {
          expect(liftCalls).toBe(2);
          expect(f.overrides.translate).toHaveBeenCalledTimes(liftCalls);
          expect(f.overrides.clear).toHaveBeenCalledWith(4);
        }
      }
    );
  }

  const right = () => sent.filter(message => message.button === "right");
  function expectReturn(): void {
    const release = sent.findIndex(m => m.button === "left" && m.pressed === false);
    expect(release).toBeGreaterThan(-1);
    expect(sent[release]).toMatchObject({ ack: true, targetInstance: "123" });
    const { coordX, coordY } = sent[release]!;
    const at = { kind: "click", button: "right", coordX, coordY, ...(prediction ? { ack: true } : {}) };
    expect(right()).toEqual([{ ...at, pressed: true }, { ...at, pressed: false }]);
    expect(sent.indexOf(right()[0]!)).toBeGreaterThan(release);
    expect(sent.at(-1)).toBe(right()[1]);
  }

  it.each([true, false])("returns the card exactly once after two held frames with unfocusOnRelease %s", async unfocus => {
    const f = fixture({ unfocus });
    f.drag();
    f.reply();
    f.draw(W + 1);
    await Promise.resolve();
    expect(right()).toEqual([]);
    f.draw(W + 2);
    await Promise.resolve();
    expectReturn();
    for (let n = 3; n < 12; n++) f.draw(W + n);
    await Promise.resolve();
    expectReturn();
  });

  it("watches the pressed holder when the hand reflows before drag-start", async () => {
    let downHit = 4;
    const f = fixture({ map: (x, y) => ({ x: x + 10, y: y + 20, item: y === 960 ? downHit : 4 }) });
    f.down();
    downHit = 7;
    f.draw(W - 3, "hand");
    f.move();
    expect(sent.find(m => m.button === "left" && m.pressed === true)).toMatchObject({ targetInstance: "124" });
    f.up();
    f.reply();

    f.parents[6] = 1;
    f.draw(W + 1, "hand");
    await Promise.resolve();
    expect(right()).toEqual([]);
    f.draw(W + 2, "hand");
    await Promise.resolve();
    expectReturn();
  });

  it.each(["hand", "arrow"] as const)("handles %s evidence at the release frame before settling", async pose => {
    const f = fixture();
    f.drag();
    f.reply();
    f.draw(W, pose);
    f.draw(W + 1);
    await Promise.resolve();
    expect(right()).toEqual([]);
    f.draw(W + 2);
    await Promise.resolve();
    if (pose === "hand") expectReturn();
    else expect(right()).toEqual([]);
  });

  it.each(["hand", "arrow", "gone"] as const)("drops the check when a held frame is followed by %s", async pose => {
    const f = fixture();
    f.drag();
    f.reply();
    f.draw(W + 1);
    await Promise.resolve();
    f.draw(W + 2, pose);
    f.draw(W + 3, pose);
    await Promise.resolve();
    expect(right()).toEqual([]);
  });

  it.each(["hand", "arrow"] as const)("reads past two buffered held frames to a later %s", async pose => {
    const f = fixture();
    f.drag();
    f.draw(W + 1);
    f.draw(W + 2);
    f.draw(W + 3, pose);
    await Promise.resolve();
    expect(right()).toEqual([]);
    f.reply();
    await Promise.resolve();
    expect(right()).toEqual([]);
  });

  it("uses buffered held frames when the release reply arrives late", async () => {
    const f = fixture();
    f.drag();
    f.draw(W + 1);
    f.draw(W + 2);
    await Promise.resolve();
    expect(right()).toEqual([]);
    f.reply();
    await Promise.resolve();
    expectReturn();
  });

  it("waits through texture delay and returns a still held card on fresh empty patches", async () => {
    const f = fixture();
    f.drag();
    f.reply();
    f.draw(W - 2, "held", 200);
    f.draw(W, "held", 201);
    await Promise.resolve();
    expect(right()).toEqual([]);
    // The same picture is no longer retransmitted under capture frame numbering.
    f.draw(W + 1, "held", 202);
    f.draw(W + 1, "held", null);
    await Promise.resolve();
    expect(right()).toEqual([]);
    // A new snapshot of the still scene is sufficient, even with no changed items.
    f.draw(W + 2, "held", 203);
    await Promise.resolve();
    expectReturn();
  });

  it("uses only distinct applied frames after the release has settled", async () => {
    const f = fixture();
    f.drag();
    f.reply();
    f.draw(W - 2);
    f.draw(W - 1);
    f.draw(W);
    f.draw(W + 1, "held", W + 100);
    f.draw(W + 1, "held", W + 101);
    f.draw(W + 2, "held", null);
    await Promise.resolve();
    expect(right()).toEqual([]);
    f.draw(W + 2, "held", W + 102);
    await Promise.resolve();
    expectReturn();
  });

  it("lets the next finger use the stage normally", async () => {
    const f = fixture();
    f.drag();
    f.reply();
    f.draw(W + 1);
    f.emit("pointerdown", 350, 2);
    f.draw(W + 2);
    f.emit("pointerup", 350, 2);
    f.draw(W + 3);
    await Promise.resolve();
    expect(right()).toEqual([]);
    expect(sent).toContainEqual(expect.objectContaining({ kind: "click", button: "left", coordY: 370 }));
  });

  it.each(["press", "release", undefined] as const)("requires a sent press and a successful release (unsent %s)", async skip => {
    const f = fixture({ skip });
    f.drag();
    f.reply(skip !== undefined);
    f.draw(W + 1);
    f.draw(W + 2);
    await Promise.resolve();
    expect(right()).toEqual([]);
    if (skip === "press") {
      expect(sent.find(m => m.button === "left" && m.pressed === false)?.ack).toBe(prediction ? true : undefined);
    }
  });

  it("drops the pending release across a stream reset", async () => {
    const f = fixture();
    f.drag();
    f.draw(W + 1);
    capture.resetCardInput();
    f.reply();
    f.draw(W + 2);
    f.draw(W + 3);
    await Promise.resolve();
    expect(right()).toEqual([]);
  });

  it.each(["tap", "peek", "cancel", "scroll", "extra finger", "mouse"] as const)("never returns a card for %s", async gesture => {
    vi.useFakeTimers();
    try {
      const f = fixture();
      if (gesture === "mouse") {
        for (const [type, clientY] of [["pointerdown", 960], ["pointermove", 920], ["pointerup", 914]] as const) {
          stage.dispatchEvent(pointerEvent(type, { clientX: 100, clientY }));
          flushFrames();
        }
      } else {
        f.down();
        if (gesture === "peek") vi.advanceTimersByTime(PEEK_MS);
        if (gesture === "cancel" || gesture === "extra finger") f.move();
        if (gesture === "scroll" || gesture === "extra finger") {
          f.emit("pointerdown", 950, 2);
          f.emit("pointermove", 919, 2);
          f.emit("pointerup", 919, 2);
        }
        if (gesture === "cancel") f.emit("pointercancel", 914);
        else f.up(gesture === "tap" || gesture === "peek" ? 960 : 914);
      }
      f.reply();
      f.draw(W + 1);
      f.draw(W + 2);
      await Promise.resolve();
      expect(right()).toEqual([]);
    } finally {
      vi.useRealTimers();
    }
  });

  it.each(["scale", "off picture"] as const)("uses the sent drag even when prediction misses the %s move", async reason => {
    const f = fixture({
      map: (x, y) => reason === "off picture" && y === 920 ? null :
        ({ x: x + 10, y: y + 20, item: 4, drawn: { x, y: y / 10 } })
    });
    const sentEdge = f.cards && vi.spyOn(f.cards.controller, "sent");
    f.drag();
    if (sentEdge) {
      expect(sentEdge.mock.calls.map(([, kind]) => kind)).toEqual(["press", "release"]);
    }
    f.reply();
    f.draw(W + 1);
    f.draw(W + 2);
    await Promise.resolve();
    expectReturn();
  });
});

describe("createStreamInput — mapping + send path", () => {
  it("maps a hover through clientToGame and sends the GAME-space coordinate (never the raw client point)", () => {
    // 2x scale proves the channel sends what clientToGame returned, not the event's clientX/clientY.
    makeInput({ map: (x, y) => ({ x: x * 2, y: y * 2, item: null }) });
    stage.dispatchEvent(pointerEvent("pointermove", { clientX: 480, clientY: 270 }));
    flushFrames();
    expect(sent).toEqual([{ kind: "hover", coordX: 960, coordY: 540 }]);
  });

  it("coalesces hover to one send per animation frame", () => {
    makeInput({ map: (x, y) => ({ x, y, item: null }) });
    stage.dispatchEvent(pointerEvent("pointermove", { clientX: 10, clientY: 10 }));
    stage.dispatchEvent(pointerEvent("pointermove", { clientX: 20, clientY: 20 }));
    stage.dispatchEvent(pointerEvent("pointermove", { clientX: 30, clientY: 30 }));
    expect(sent).toEqual([]);
    flushFrames();
    expect(sent).toEqual([{ kind: "hover", coordX: 30, coordY: 30 }]);
  });

  it("a mouse press+release sends the press edge then the release edge at mapped coordinates", () => {
    makeInput({ map: (x, y) => ({ x: x * 2, y: y * 2, item: null }) });
    stage.dispatchEvent(pointerEvent("pointerdown", { clientX: 100, clientY: 50 }));
    stage.dispatchEvent(pointerEvent("pointerup", { clientX: 100, clientY: 50 }));
    expect(sent).toEqual([
      { kind: "click", button: "left", pressed: true, coordX: 200, coordY: 100 },
      { kind: "click", button: "left", pressed: false, coordX: 200, coordY: 100 }
    ]);
  });

  it("flushes a pending move hover BEFORE the press edge (a fast move→down in one frame)", () => {
    makeInput({ map: (x, y) => ({ x: x * 2, y: y * 2, item: null }) });
    stage.dispatchEvent(pointerEvent("pointermove", { clientX: 100, clientY: 50 })); // hover pending on rAF
    stage.dispatchEvent(pointerEvent("pointerdown", { clientX: 100, clientY: 50 })); // flush + press
    stage.dispatchEvent(pointerEvent("pointerup", { clientX: 100, clientY: 50 }));
    expect(sent).toEqual([
      { kind: "hover", coordX: 200, coordY: 100 },
      { kind: "click", button: "left", pressed: true, coordX: 200, coordY: 100 },
      { kind: "click", button: "left", pressed: false, coordX: 200, coordY: 100 }
    ]);
  });

  it("a mouse drag sends press, the coalesced hover stream, then release", () => {
    makeInput({ map: (x, y) => ({ x: x * 2, y: y * 2, item: null }) });
    stage.dispatchEvent(pointerEvent("pointerdown", { clientX: 0, clientY: 0 }));
    stage.dispatchEvent(pointerEvent("pointermove", { clientX: 50, clientY: 50 }));
    flushFrames();
    stage.dispatchEvent(pointerEvent("pointermove", { clientX: 80, clientY: 80 }));
    flushFrames();
    stage.dispatchEvent(pointerEvent("pointerup", { clientX: 80, clientY: 80 }));
    expect(sent).toEqual([
      { kind: "click", button: "left", pressed: true, coordX: 0, coordY: 0 },
      { kind: "hover", coordX: 100, coordY: 100 },
      { kind: "hover", coordX: 160, coordY: 160 },
      { kind: "click", button: "left", pressed: false, coordX: 160, coordY: 160 }
    ]);
  });

  it("a touch tap hovers the point, then sends a single full click when tapToFocus is off", () => {
    // The hover first: a hover-first widget (character select) ignores a press the cursor never reached, and a
    // finger, unlike a mouse, never travelled there.
    makeInput({ map: (x, y) => ({ x, y, item: 7 }), tapToFocus: () => false });
    stage.dispatchEvent(touch("pointerdown", { clientX: 640, clientY: 360 }));
    stage.dispatchEvent(touch("pointerup", { clientX: 640, clientY: 360 }));
    expect(sent).toEqual([
      { kind: "hover", coordX: 640, coordY: 360 },
      { kind: "click", button: "left", coordX: 640, coordY: 360 }
    ]);
  });

  it("with tapToFocus on, a touch tap arms the hit item (hover) and a later re-tap of it commits", () => {
    let clock = 0;
    makeInput({ map: (x, y) => ({ x, y, item: 7 }), items: { 7: { class: "NCard" } }, tapToFocus: () => true, clock: () => clock });
    stage.dispatchEvent(touch("pointerdown", { clientX: 640, clientY: 360 }));
    stage.dispatchEvent(touch("pointerup", { clientX: 640, clientY: 360 }));
    expect(sent).toEqual([{ kind: "hover", coordX: 640, coordY: 360 }]);

    clock = 250; // past TAP_ARM_DEBOUNCE_MS: this is a deliberate re-tap, not a finger bounce
    stage.dispatchEvent(touch("pointerdown", { clientX: 640, clientY: 360 }));
    stage.dispatchEvent(touch("pointerup", { clientX: 640, clientY: 360 }));
    expect(sent).toEqual([
      { kind: "hover", coordX: 640, coordY: 360 },
      { kind: "hover", coordX: 640, coordY: 360 },
      { kind: "click", button: "left", coordX: 640, coordY: 360 }
    ]);
  });

  it("with tapToFocus on, a re-tap of the armed item inside the debounce window is swallowed", () => {
    let clock = 0;
    makeInput({ map: (x, y) => ({ x, y, item: 7 }), items: { 7: { class: "NCard" } }, tapToFocus: () => true, clock: () => clock });
    stage.dispatchEvent(touch("pointerdown", { clientX: 640, clientY: 360 }));
    stage.dispatchEvent(touch("pointerup", { clientX: 640, clientY: 360 }));
    clock = 50; // still inside the 200ms debounce
    stage.dispatchEvent(touch("pointerdown", { clientX: 640, clientY: 360 }));
    stage.dispatchEvent(touch("pointerup", { clientX: 640, clientY: 360 }));
    expect(sent).toEqual([{ kind: "hover", coordX: 640, coordY: 360 }]);
  });

  it("with moveFlush 'event', sends each move's hover at the end of its event without waiting for a frame", async () => {
    makeInput({ map: (x, y) => ({ x, y, item: null }), moveFlush: "event" });
    stage.dispatchEvent(pointerEvent("pointermove", { clientX: 10, clientY: 10 }));
    stage.dispatchEvent(pointerEvent("pointermove", { clientX: 20, clientY: 20 }));
    expect(sent).toEqual([]);
    await Promise.resolve();
    expect(sent).toEqual([{ kind: "hover", coordX: 20, coordY: 20 }]);
    stage.dispatchEvent(pointerEvent("pointermove", { clientX: 30, clientY: 30 }));
    await Promise.resolve();
    expect(sent.at(-1)).toEqual({ kind: "hover", coordX: 30, coordY: 30 });
    expect(frames).toEqual([]);
  });

  it("with moveFlush 'event', a touch drag sends press then each move without a frame, and releases last", async () => {
    makeInput({ map: (x, y) => ({ x, y, item: 7 }), moveFlush: "event" });
    stage.dispatchEvent(touch("pointerdown", { clientX: 100, clientY: 100 }));
    stage.dispatchEvent(touch("pointermove", { clientX: 200, clientY: 100 }));
    await Promise.resolve();
    expect(sent.slice(0, 3)).toEqual([
      { kind: "hover", coordX: 100, coordY: 100 },
      { kind: "click", button: "left", pressed: true, coordX: 100, coordY: 100 },
      { kind: "hover", coordX: 200, coordY: 100 }
    ]);
    stage.dispatchEvent(touch("pointermove", { clientX: 240, clientY: 100 }));
    stage.dispatchEvent(touch("pointerup", { clientX: 240, clientY: 100 }));
    await Promise.resolve();
    expect(sent.slice(3)).toEqual([
      { kind: "hover", coordX: 240, coordY: 100 },
      { kind: "click", button: "left", pressed: false, coordX: 240, coordY: 100 }
    ]);
    expect(frames).toEqual([]);
  });

  it("a touch drag past the slop sends hover + press at the start, the hover stream, then release", () => {
    makeInput({ map: (x, y) => ({ x, y, item: 7 }) });
    stage.dispatchEvent(touch("pointerdown", { clientX: 100, clientY: 100 }));
    stage.dispatchEvent(touch("pointermove", { clientX: 200, clientY: 100 })); // past 8px slop → press
    flushFrames();
    expect(sent.slice(0, 3)).toEqual([
      { kind: "hover", coordX: 100, coordY: 100 },
      { kind: "click", button: "left", pressed: true, coordX: 100, coordY: 100 },
      { kind: "hover", coordX: 200, coordY: 100 }
    ]);
    stage.dispatchEvent(touch("pointerup", { clientX: 200, clientY: 100 }));
    expect(sent.at(-1)).toEqual({ kind: "click", button: "left", pressed: false, coordX: 200, coordY: 100 });
  });

  it("right-click (contextmenu) is a full right click at the mapped point, and the browser menu is suppressed", () => {
    makeInput({ map: (x, y) => ({ x: x * 2, y, item: null }) });
    const event = new MouseEvent("contextmenu", { bubbles: true, cancelable: true, clientX: 400, clientY: 200 });
    stage.dispatchEvent(event);
    expect(sent).toEqual([{ kind: "click", button: "right", coordX: 800, coordY: 200 }]);
    expect(event.defaultPrevented).toBe(true);
  });

  it("a wheel tick is a full wheel click at the mapped point", () => {
    makeInput({ map: (x, y) => ({ x, y, item: null }) });
    stage.dispatchEvent(new WheelEvent("wheel", { bubbles: true, cancelable: true, clientX: 100, clientY: 100, deltaY: -120 }));
    expect(sent).toEqual([{ kind: "click", button: "wheel-up", coordX: 100, coordY: 100 }]);
    stage.dispatchEvent(new WheelEvent("wheel", { bubbles: true, cancelable: true, clientX: 100, clientY: 100, deltaY: 120 }));
    expect(sent.at(-1)).toEqual({ kind: "click", button: "wheel-down", coordX: 100, coordY: 100 });
  });
});

describe("createStreamInput — mapping cannot be skipped", () => {
  it("sends the OVERRIDE-inverted game point for a tap on a raised item", () => {
    // A raised card: the drawn centre is (960, 540), but the game has it 119px lower — clientToGame inverts the
    // hit item's override. The channel must send the INVERTED point; sending the raw client point is the sabotage.
    makeInput({ map: (x, y) => ({ x, y: y + 119, item: 7 }), tapToFocus: () => false });
    stage.dispatchEvent(touch("pointerdown", { clientX: 960, clientY: 540 }));
    stage.dispatchEvent(touch("pointerup", { clientX: 960, clientY: 540 }));
    expect(sent).toEqual([
      { kind: "hover", coordX: 960, coordY: 659 },
      { kind: "click", button: "left", coordX: 960, coordY: 659 }
    ]);
    expect(sent[1].coordY).not.toBe(540);
  });

  it("sends nothing for a point the mapping refuses (a letterbox bar)", () => {
    const client = {
      clientToGame: () => null
    };
    capture = createStreamInput({
      stage,
      getClient: () => client,
      send: (m) => { sent.push(m); return null; }
    });
    stage.dispatchEvent(pointerEvent("pointermove", { clientX: 5, clientY: 5 }));
    stage.dispatchEvent(pointerEvent("pointerdown", { clientX: 5, clientY: 5 }));
    stage.dispatchEvent(pointerEvent("pointerup", { clientX: 5, clientY: 5 }));
    flushFrames();
    expect(sent).toEqual([]);
  });

  it("sends nothing while no client is mounted (a view-only stage)", () => {
    capture = createStreamInput({
      stage,
      getClient: () => null,
      send: (m) => { sent.push(m); return null; }
    });
    stage.dispatchEvent(pointerEvent("pointermove", { clientX: 480, clientY: 270 }));
    stage.dispatchEvent(pointerEvent("pointerdown", { clientX: 480, clientY: 270 }));
    stage.dispatchEvent(pointerEvent("pointerup", { clientX: 480, clientY: 270 }));
    flushFrames();
    expect(sent).toEqual([]);
  });
});

describe("createStreamInput — touch target parity", () => {
  function tap(x = 640, y = 360): void {
    stage.dispatchEvent(touch("pointerdown", { clientX: x, clientY: y }));
    stage.dispatchEvent(touch("pointerup", { clientX: x, clientY: y }));
  }

  it.each([
    ["card", { script: "res://ui/cards/NCard.cs" }],
    ["reward row", { class: "MegaCrit.Sts2.Core.Nodes.Rewards.NRewardButton" }],
    ["reward card", { groups: [RS_GROUP_CARD_REWARD_CARD] }],
    ["hand holder", { groups: [RS_GROUP_HAND_HOLDER] }]
  ] satisfies [string, Partial<ItemMeta>][])("focuses a %s first, then clicks its owning widget across child hits", (_name, meta) => {
    let clock = 0;
    makeInput({
      map: (x, y) => ({ x, y, item: x < 650 ? 8 : 9 }),
      items: { 7: meta, 8: { class: "Control" }, 9: { class: "Label" } },
      parents: { 8: 7, 9: 7 }, tapToFocus: () => true, clock: () => clock
    });
    tap();
    expect(sent).toEqual([{ kind: "hover", coordX: 640, coordY: 360 }]);
    clock = 250;
    tap(660);
    expect(sent.slice(1)).toEqual([
      { kind: "hover", coordX: 660, coordY: 360 },
      { kind: "click", button: "left", coordX: 660, coordY: 360 }
    ]);
  });

  it.each([
    ["Proceed", { class: "NProceedButton", scene: "res://scenes/ui/proceed_button.tscn" }],
    ["event Proceed", { class: "NEventOptionButton", scene: "res://scenes/ui/proceed_button.tscn" }],
    ["relic", { script: "res://ui/NRelic.cs" }],
    ["potion", { class: "NPotionHolder" }],
    ["map button", { class: "NMapButton" }],
    ["deck back button", { class: "NBackButton" }],
    ["map node", { class: "NMapPoint" }],
    ["treasure chest", { class: "NTreasureRoomChest" }],
    ["unclassified item", {}]
  ] satisfies [string, Partial<ItemMeta>][])("clicks %s on the first tap with focus-first enabled", (_name, meta) => {
    makeInput({ map: (x, y) => ({ x, y, item: 8 }), items: { 7: meta }, parents: { 8: 7 }, tapToFocus: () => true });
    tap();
    expect(sent).toEqual([
      { kind: "hover", coordX: 640, coordY: 360 },
      { kind: "click", button: "left", coordX: 640, coordY: 360 }
    ]);
  });

  it("focuses a remote player's HP label first and clicks on a re-tap after debounce", () => {
    let clock = 0;
    const scene = MULTIPLAYER_PLAYER_STATE_SCENE_FILE;
    makeInput({
      map: (x, y) => ({ x, y, item: 8 }),
      items: { 7: { class: "Control", scene, path: "." }, 8: { class: "Label", scene, path: "HP/Label" } },
      parents: { 8: 7 }, tapToFocus: () => true, clock: () => clock
    });
    tap();
    expect(sent).toEqual([{ kind: "hover", coordX: 640, coordY: 360 }]);
    clock = 250;
    tap();
    expect(sent.slice(1)).toEqual([
      { kind: "hover", coordX: 640, coordY: 360 },
      { kind: "click", button: "left", coordX: 640, coordY: 360 }
    ]);
  });

  it("focuses the reward card beside its holder's Hitbox before clicking", () => {
    let clock = 0;
    makeInput({
      map: (x, y) => ({ x, y, item: 8 }),
      items: { 7: { groups: [RS_GROUP_CARD_REWARD_CARD] }, 8: { class: "NClickableControl" } },
      parents: { 7: 6, 8: 6 }, tapToFocus: () => true, clock: () => clock
    });
    tap();
    expect(sent).toEqual([{ kind: "hover", coordX: 640, coordY: 360 }]);
    clock = 250;
    tap();
    expect(sent.filter((m) => m.kind === "click")).toHaveLength(1);
  });

  it("clicks End Turn first and then parks at the mapped stage centre without a target stamp", () => {
    vi.spyOn(stage, "getBoundingClientRect").mockReturnValue({ left: 20, top: 10, width: 1000, height: 500 } as DOMRect);
    makeInput({
      map: (x, y) => ({ x: x * 2, y: y * 2, item: 8 }),
      items: { 7: { scene: "res://scenes/combat/end_turn_button.tscn" } }, parents: { 8: 7 },
      tapToFocus: () => true,
      resolveTarget: () => ({ key: 8, identity: { item: 8, instanceId: "123" }, local: { x: 1, y: 2 } })
    });
    tap();
    expect(sent).toEqual([
      { kind: "hover", coordX: 1280, coordY: 720, targetInstance: "123", localX: 1, localY: 2 },
      { kind: "click", button: "left", coordX: 1280, coordY: 720, targetInstance: "123", localX: 1, localY: 2 },
      { kind: "hover", coordX: 1040, coordY: 520 }
    ]);
  });

  it("clicks an already-hovered card immediately, bypassing the arm and debounce", () => {
    makeInput({ map: (x, y) => ({ x, y, item: 7 }), items: { 7: { class: "NCard" } }, tapToFocus: () => true, clock: () => 0 });
    stage.dispatchEvent(pointerEvent("pointermove", { clientX: 640, clientY: 360 }));
    flushFrames();
    sent.length = 0;
    tap();
    expect(sent).toEqual([
      { kind: "hover", coordX: 640, coordY: 360 },
      { kind: "click", button: "left", coordX: 640, coordY: 360 }
    ]);
  });

  it("keeps a committed card ready for the next tap without another arm", () => {
    let clock = 0;
    makeInput({ map: (x, y) => ({ x, y, item: 7 }), items: { 7: { class: "NCard" } }, tapToFocus: () => true, clock: () => clock });
    tap();
    clock = 250;
    tap();
    sent.length = 0;
    tap();
    expect(sent).toEqual([
      { kind: "hover", coordX: 640, coordY: 360 },
      { kind: "click", button: "left", coordX: 640, coordY: 360 }
    ]);
  });
});

describe("createStreamInput — reward-list auto-focus", () => {
  beforeEach(() => vi.useFakeTimers());
  afterEach(() => vi.useRealTimers());

  function rewards() {
    const policy = createPointerTargetModule();
    let rows = [20, 30];
    let visible = true;
    let seq = 0;
    const items: ItemMeta[] = [
      { id: 10, node: true, class: "NRewardsScreen", groups: [], meta: {} },
      ...rows.flatMap((id) => [
        { id, node: true, class: "NRewardButton", groups: [], meta: {} },
        { id: id + 1, node: true, class: "Control", path: "Hitbox", groups: [], meta: {} }
      ])
    ];
    const rect = (id: number) => {
      const index = rows.indexOf(id - 1);
      return index < 0 ? null : { x: 100, y: 200 + index * 100, w: 200, h: 40 };
    };
    const hitTest = (x: number, y: number) => rows.map((id) => id + 1).find((id) => {
      const r = rect(id)!;
      return visible && x >= r.x && x <= r.x + r.w && y >= r.y && y <= r.y + r.h;
    }) ?? null;
    const query: ItemQuery = {
      meta: (id) => items.find((item) => item.id === id) ?? null,
      parent: (id) => id === 10 ? null : id % 10 === 0 ? 10 : id - 1,
      children: (id) => Uint32Array.from(id === 10 ? rows : rows.includes(id) ? [id + 1] : []),
      rect, controlRect: () => null, subtreeRect: () => null, visible: () => visible,
      transform: () => [1, 0, 0, 1, 0, 0], hitTest
    };
    policy.extension.onItemMeta!({ form: "full", items });
    const { reader, present } = makeReader(policy, query);
    capture = createStreamInput({
      stage,
      getClient: () => stubClient((x, y) => ({ x: x / 2, y: y / 2, item: hitTest(x / 2, y / 2) })),
      send: (message) => { sent.push(message); return null; },
      tapToFocus: () => true, reader: { ...reader, resolveTarget: undefined }, now: () => Date.now()
    });
    const draw = (nextRows = rows, nextVisible = visible) => {
      rows = nextRows;
      visible = nextVisible;
      policy.extension.beforeDraw!({ seq: ++seq, query, overrides: { effective: () => [1, 0, 0, 1, 0, 0] } } as unknown as ExtensionFrame);
      present(seq);
    };
    return { draw };
  }

  function tap(y = 440): void {
    stage.dispatchEvent(touch("pointerdown", { clientX: 400, clientY: y }));
    stage.dispatchEvent(touch("pointerup", { clientX: 400, clientY: y }));
  }

  it("readies the first row on entry and the replacement after a claim for one-tap real clicks", () => {
    modality.current = "touch";
    const list = rewards();
    list.draw();
    expect(sent).toEqual([{ kind: "hover", coordX: 200, coordY: 220 }]);
    tap();
    expect(sent.at(-1)).toEqual({ kind: "click", button: "left", coordX: 200, coordY: 220 });
    sent.length = 0;
    list.draw([30]);
    expect(sent).toEqual([{ kind: "hover", coordX: 200, coordY: 220 }]);
    tap();
    expect(sent.at(-1)).toEqual({ kind: "click", button: "left", coordX: 200, coordY: 220 });
    expect(sent.filter((message) => message.kind === "click")).toHaveLength(1);
  });

  it("retains focus-first and debounce for an unfocused row, canceling the pending correction", () => {
    modality.current = "touch";
    const list = rewards();
    list.draw();
    sent.length = 0;
    tap(640);
    expect(sent).toEqual([{ kind: "hover", coordX: 200, coordY: 320 }]);
    vi.advanceTimersByTime(800);
    expect(sent).toHaveLength(1); // the coordinator must not steal focus back
    tap(640);
    expect(sent.at(-1)).toEqual({ kind: "click", button: "left", coordX: 200, coordY: 320 });
  });

  it("does not auto-focus merely because pointer mode becomes touch on an unchanged list", () => {
    modality.current = "pointer";
    const list = rewards();
    list.draw();
    modality.current = "touch";
    list.draw();
    expect(sent).toEqual([]);
    tap();
    expect(sent).toEqual([{ kind: "hover", coordX: 200, coordY: 220 }]);
  });

  it("keeps a stationary hovered row ready after the bounded settle checks finish", () => {
    modality.current = "touch";
    const list = rewards();
    list.draw();
    vi.advanceTimersByTime(5000);
    sent.length = 0;
    tap();
    expect(sent.at(-1)).toEqual({ kind: "click", button: "left", coordX: 200, coordY: 220 });
  });

  it("drops readiness on a pointer transition and focus elsewhere", () => {
    modality.current = "touch";
    const list = rewards();
    list.draw();
    modality.current = "pointer";
    for (const listener of modality.listeners) listener("pointer");
    stage.dispatchEvent(pointerEvent("pointermove", { clientX: 900, clientY: 900 }));
    stage.dispatchEvent(pointerEvent("pointerdown", { clientX: 900, clientY: 900 }));
    stage.dispatchEvent(pointerEvent("pointerup", { clientX: 900, clientY: 900 }));
    sent.length = 0;
    modality.current = "touch";
    tap();
    expect(sent).toEqual([{ kind: "hover", coordX: 200, coordY: 220 }]);
  });

  it("retires readiness when the reward screen closes", () => {
    modality.current = "touch";
    const list = rewards();
    list.draw();
    list.draw([], false);
    modality.current = "pointer";
    list.draw([20, 30], true);
    modality.current = "touch";
    sent.length = 0;
    tap();
    expect(sent).toEqual([{ kind: "hover", coordX: 200, coordY: 220 }]);
  });

  it("unsubscribes snapshots and modality changes and cancels settle work on disposal", () => {
    modality.current = "touch";
    const list = rewards();
    list.draw();
    capture.dispose();
    expect(modality.listeners.size).toBe(0);
    sent.length = 0;
    list.draw([30]);
    vi.advanceTimersByTime(5000);
    expect(sent).toEqual([]);
  });
});

describe("createStreamInput — held-card lift (raiseHeldCard / unfocusOnRelease)", () => {
  it("a still hold on a hand card becomes a peek: focus + lift, no play on release", () => {
    vi.useFakeTimers();
    try {
      const held = heldController((item) => item === 7);
      makeInput({ map: (x, y) => ({ x, y, item: 7 }), heldCard: held.controller });
      stage.dispatchEvent(touch("pointerdown", { clientX: 640, clientY: 900 }));
      expect(held.setHeld).not.toHaveBeenCalled(); // still below PEEK_MS

      vi.advanceTimersByTime(100);
      expect(held.setHeld).toHaveBeenCalledWith(7, 900, "peek");
      expect(sent).toContainEqual({ kind: "hover", coordX: 640, coordY: 900 });

      stage.dispatchEvent(touch("pointerup", { clientX: 640, clientY: 900 }));
      expect(held.setHeld).toHaveBeenLastCalledWith(null, 900, "drag"); // lift cleared
      expect(sent.filter((m) => m.kind === "click")).toEqual([]); // a peek never plays the card
    } finally {
      vi.useRealTimers();
    }
  });

  it("a peek release un-focuses by re-hovering the seat centre only when unfocusOnRelease is on", () => {
    vi.useFakeTimers();
    try {
      const held = heldController((item) => item === 7);
      makeInput({
        map: (x, y) => ({ x, y, item: 7 }),
        heldCard: held.controller,
        unfocusOnRelease: () => false
      });
      stage.dispatchEvent(touch("pointerdown", { clientX: 640, clientY: 900 }));
      vi.advanceTimersByTime(100);
      const before = sent.length;
      stage.dispatchEvent(touch("pointerup", { clientX: 640, clientY: 900 }));
      // No extra hover beyond the peek's own focus hover (off ⇒ no un-focus).
      expect(sent.length).toBe(before);
    } finally {
      vi.useRealTimers();
    }
  });

  it("does not peek a hand card while raiseHeldCard is off", () => {
    vi.useFakeTimers();
    try {
      const held = heldController((item) => item === 7);
      makeInput({ map: (x, y) => ({ x, y, item: 7 }), heldCard: held.controller, raiseHeldCard: () => false });
      stage.dispatchEvent(touch("pointerdown", { clientX: 640, clientY: 900 }));
      vi.advanceTimersByTime(100);
      expect(held.setHeld).not.toHaveBeenCalled();
      stage.dispatchEvent(touch("pointerup", { clientX: 640, clientY: 900 }));
    } finally {
      vi.useRealTimers();
    }
  });

  it("passes the drawn press and move to the lift, then clears on release", () => {
    const held = heldController((item) => item === 7);
    makeInput({ map: (x, y) => ({ x, y: y + 25, item: 7, drawn: { x, y } }), heldCard: held.controller });
    stage.dispatchEvent(touch("pointerdown", { clientX: 100, clientY: 900 }));
    stage.dispatchEvent(touch("pointermove", { clientX: 200, clientY: 300 })); // past the slop → drag
    flushFrames();
    expect(held.setHeld).toHaveBeenCalledWith(7, 300, "drag", 900);
    stage.dispatchEvent(touch("pointerup", { clientX: 200, clientY: 300 }));
    expect(held.setHeld).toHaveBeenLastCalledWith(null, 0, "drag");
    expect(sent).toEqual([
      { kind: "hover", coordX: 100, coordY: 925 },
      { kind: "click", button: "left", pressed: true, coordX: 100, coordY: 900 },
      { kind: "hover", coordX: 200, coordY: 300 },
      { kind: "click", button: "left", pressed: false, coordX: 200, coordY: 300 }
    ]);
  });

  it("does not lift a touch drag on a non-hand card", () => {
    const held = heldController(() => false);
    makeInput({ map: (x, y) => ({ x, y, item: 7 }), heldCard: held.controller });
    stage.dispatchEvent(touch("pointerdown", { clientX: 100, clientY: 900 }));
    stage.dispatchEvent(touch("pointermove", { clientX: 200, clientY: 300 }));
    flushFrames();
    expect(held.setHeld).not.toHaveBeenCalled();
    stage.dispatchEvent(touch("pointerup", { clientX: 200, clientY: 300 }));
  });
});

describe("createStreamInput — input echo", () => {
  const tag = { stream_id: "0123456789abcdef0123456789abcdef", run: 3, seq: 7 };
  const point = { clientX: 100, clientY: 200 };

  it("pulls one tag at touch release and leaves untagged clicks unchanged", () => {
    const nextTapEcho = vi.fn().mockReturnValueOnce(tag).mockReturnValue(null);
    makeInput({ nextTapEcho, clock: () => 47 });
    for (let i = 0; i < 2; i++) {
      stage.dispatchEvent(touch("pointerdown", point));
      const release = touch("pointerup", point);
      Object.defineProperty(release, "timeStamp", { value: 42 });
      stage.dispatchEvent(release);
    }
    expect(nextTapEcho.mock.calls).toEqual([[42, 47], [42, 47]]);
    const hover = { kind: "hover", coordX: 100, coordY: 200 };
    const click = { ...hover, kind: "click", button: "left" };
    expect(sent).toStrictEqual([hover, { ...click, inputEcho: tag }, hover, click]);
  });

  it("pulls on the mouse release only", () => {
    const nextTapEcho = vi.fn(() => tag);
    makeInput({ nextTapEcho });
    stage.dispatchEvent(pointerEvent("pointerdown", point));
    expect(nextTapEcho).not.toHaveBeenCalled();
    stage.dispatchEvent(pointerEvent("pointerup", point));
    expect(nextTapEcho).toHaveBeenCalledTimes(1);
    expect(sent.filter(m => m.kind === "click")).toStrictEqual([
      { kind: "click", button: "left", coordX: 100, coordY: 200, pressed: true },
      { kind: "click", button: "left", coordX: 100, coordY: 200, pressed: false, inputEcho: tag }
    ]);
  });

  it("tags the player's drag release but leaves the automatic return click untagged", async () => {
    const nextTapEcho = vi.fn(() => tag);
    let observe!: (picture: DragReturnPicture) => void;
    makeInput({
      nextTapEcho, map: (x, y) => ({ x, y, item: 4 }), frameOfSeq: seq => seq,
      dragReturn: {
        holderFor: () => 3,
        watch(_holder, callback) { observe = callback; return () => {}; }
      }
    });
    stage.dispatchEvent(touch("pointerdown", point));
    stage.dispatchEvent(touch("pointermove", { ...point, clientY: 160 }));
    flushFrames();
    stage.dispatchEvent(touch("pointerup", { ...point, clientY: 150 }));
    capture.inputResult({ type: "input-result", success: true, requestId: `input:${sent.length}`, frame: 10 });
    observe({ seq: 11, holder: "root", arrow: false });
    observe({ seq: 12, holder: "root", arrow: false });
    await Promise.resolve();
    expect(sent.filter(m => m.pressed === false)).toStrictEqual([
      { kind: "click", button: "left", pressed: false, coordX: 100, coordY: 150, ack: true, inputEcho: tag },
      { kind: "click", button: "right", pressed: false, coordX: 100, coordY: 150 }
    ]);
    expect(nextTapEcho).toHaveBeenCalledTimes(1);
  });

  it("releases a held mouse button on blur without pulling a tag", () => {
    const nextTapEcho = vi.fn(() => tag);
    makeInput({ nextTapEcho });
    stage.dispatchEvent(pointerEvent("pointerdown", { ...point, buttons: 1 }));
    window.dispatchEvent(new Event("blur"));
    expect(sent.at(-1)).toStrictEqual({ kind: "click", button: "left", pressed: false, coordX: 100, coordY: 200 });
    expect(nextTapEcho).not.toHaveBeenCalled();
  });

  it("tags the confirm commit using the confirm event's timestamp", () => {
    const nextTapEcho = vi.fn(() => tag);
    makeInput({ map: (x, y) => ({ x, y, item: 8 }), clock: () => 50, nextTapEcho,
      confirmTap: confirmController({ id: 8, kind: "shop" }).controller, confirmTapEnabled: () => true });
    stage.dispatchEvent(touch("pointerdown", point));
    stage.dispatchEvent(touch("pointerup", point));
    expect(nextTapEcho).not.toHaveBeenCalled();
    capture.commitConfirm({ timeStamp: 45 } as PointerEvent);
    expect(nextTapEcho.mock.calls).toEqual([[45, 50]]);
    expect(sent.at(-1)).toStrictEqual({ kind: "click", button: "left", coordX: 100, coordY: 200, inputEcho: tag });
  });
});

describe("createStreamInput — confirm tap", () => {
  it("a tap on a confirm-eligible widget focuses + shows the button, and commit re-sends the click", () => {
    const confirm = confirmController({ id: 8, kind: "shop" });
    makeInput({
      map: (x, y) => ({ x, y, item: 8 }),
      confirmTap: confirm.controller,
      confirmTapEnabled: () => true,
      tapToFocus: () => true
    });
    stage.dispatchEvent(touch("pointerdown", { clientX: 640, clientY: 360 }));
    stage.dispatchEvent(touch("pointerup", { clientX: 640, clientY: 360 }));
    expect(sent).toEqual([{ kind: "hover", coordX: 640, coordY: 360 }]); // focus only — no bare tap
    expect(confirm.show).toHaveBeenCalledWith(8, "shop");

    capture.commitConfirm();
    expect(sent.at(-1)).toEqual({ kind: "click", button: "left", coordX: 640, coordY: 360 });
    expect(confirm.hide).toHaveBeenCalled();
  });

  it("a tap outside a confirm-eligible widget is a normal tap even with confirmTap on", () => {
    const confirm = confirmController(null);
    makeInput({
      map: (x, y) => ({ x, y, item: 5 }),
      confirmTap: confirm.controller,
      confirmTapEnabled: () => true,
      tapToFocus: () => false
    });
    stage.dispatchEvent(touch("pointerdown", { clientX: 640, clientY: 360 }));
    stage.dispatchEvent(touch("pointerup", { clientX: 640, clientY: 360 }));
    expect(sent).toEqual([
      { kind: "hover", coordX: 640, coordY: 360 },
      { kind: "click", button: "left", coordX: 640, coordY: 360 }
    ]);
    expect(confirm.show).not.toHaveBeenCalled();
  });

  it("a confirm-eligible tap is a normal tap when confirmTap is off", () => {
    const confirm = confirmController({ id: 8, kind: "shop" });
    makeInput({
      map: (x, y) => ({ x, y, item: 8 }),
      confirmTap: confirm.controller,
      confirmTapEnabled: () => false,
      tapToFocus: () => false
    });
    stage.dispatchEvent(touch("pointerdown", { clientX: 640, clientY: 360 }));
    stage.dispatchEvent(touch("pointerup", { clientX: 640, clientY: 360 }));
    expect(sent).toEqual([
      { kind: "hover", coordX: 640, coordY: 360 },
      { kind: "click", button: "left", coordX: 640, coordY: 360 }
    ]);
    expect(confirm.show).not.toHaveBeenCalled();
  });

  it("commitConfirm with no button up sends nothing", () => {
    makeInput({ map: (x, y) => ({ x, y, item: null }) });
    capture.commitConfirm();
    expect(sent).toEqual([]);
  });
});

describe("createStreamInput — a press that went out is always released", () => {
  it("a mouse press inside released outside the picture sends the release at the last mapped point", () => {
    makeInput({ map: (x, y) => (inside(x, y) ? { x: x * 2, y: y * 2, item: null } : null) });
    stage.dispatchEvent(pointerEvent("pointerdown", { clientX: 100, clientY: 100 }));
    stage.dispatchEvent(pointerEvent("pointermove", { clientX: 400, clientY: 300 }));
    flushFrames();
    stage.dispatchEvent(pointerEvent("pointermove", { clientX: 1200, clientY: 300 })); // off the picture
    flushFrames();
    stage.dispatchEvent(pointerEvent("pointerup", { clientX: 1300, clientY: 300 })); // capture still delivers it
    expect(sent).toEqual([
      { kind: "click", button: "left", pressed: true, coordX: 200, coordY: 200 },
      { kind: "hover", coordX: 800, coordY: 600 },
      { kind: "click", button: "left", pressed: false, coordX: 800, coordY: 600 }
    ]);
  });

  it("a mouse press released outside with no motion releases at the press point", () => {
    makeInput({ map: (x, y) => (inside(x, y) ? { x, y, item: null } : null) });
    stage.dispatchEvent(pointerEvent("pointerdown", { clientX: 100, clientY: 100 }));
    stage.dispatchEvent(pointerEvent("pointerup", { clientX: -50, clientY: 100 }));
    expect(sent.at(-1)).toEqual({ kind: "click", button: "left", pressed: false, coordX: 100, coordY: 100 });
  });

  it("a touch drag that slides off the picture stays a drag and releases at the last mapped point", () => {
    const held = heldController((item) => item === 7);
    makeInput({ map: (x, y) => (inside(x, y) ? { x, y, item: 7 } : null), heldCard: held.controller });
    stage.dispatchEvent(touch("pointerdown", { clientX: 990, clientY: 500 }));
    stage.dispatchEvent(touch("pointermove", { clientX: 995, clientY: 500 })); // inside, below the slop
    stage.dispatchEvent(touch("pointermove", { clientX: 1100, clientY: 480 })); // past the slop, already off
    flushFrames();
    // The slop is measured on the raw travel, so the press goes out (at the start) though the move maps nowhere.
    expect(sent).toEqual([
      { kind: "hover", coordX: 990, coordY: 500 },
      { kind: "click", button: "left", pressed: true, coordX: 990, coordY: 500 }
    ]);
    stage.dispatchEvent(touch("pointermove", { clientX: 900, clientY: 450 })); // back on
    flushFrames();
    expect(held.setHeld).toHaveBeenLastCalledWith(7, 450, "drag", 500);
    stage.dispatchEvent(touch("pointermove", { clientX: 1100, clientY: 400 })); // off again
    flushFrames();
    stage.dispatchEvent(touch("pointerup", { clientX: 1100, clientY: 400 }));
    expect(sent.at(-1)).toEqual({ kind: "click", button: "left", pressed: false, coordX: 900, coordY: 450 });
    expect(held.setHeld).toHaveBeenLastCalledWith(null, 0, "drag");
  });

  it("dispose releases a held mouse press", () => {
    makeInput({ map: (x, y) => ({ x, y, item: null }) });
    stage.dispatchEvent(pointerEvent("pointerdown", { clientX: 100, clientY: 100 }));
    stage.dispatchEvent(pointerEvent("pointermove", { clientX: 150, clientY: 120 }));
    flushFrames();
    capture.dispose();
    expect(sent.at(-1)).toEqual({ kind: "click", button: "left", pressed: false, coordX: 150, coordY: 120 });
    const count = sent.length;
    capture.dispose(); // idempotent: nothing held any more
    expect(sent).toHaveLength(count);
  });

  it("dispose releases a held touch drag, but owes nothing for a touch that never pressed", () => {
    makeInput({ map: (x, y) => ({ x, y, item: 7 }) });
    stage.dispatchEvent(touch("pointerdown", { clientX: 100, clientY: 100 }));
    stage.dispatchEvent(touch("pointermove", { clientX: 200, clientY: 100 }));
    flushFrames();
    capture.dispose();
    expect(sent.at(-1)).toEqual({ kind: "click", button: "left", pressed: false, coordX: 200, coordY: 100 });

    sent = [];
    makeInput({ map: (x, y) => ({ x, y, item: 7 }) });
    stage.dispatchEvent(touch("pointerdown", { clientX: 100, clientY: 100 })); // a potential tap: nothing sent
    capture.dispose();
    expect(sent).toEqual([]);
  });

  it("a pointercancel after motion releases at the last mapped point when its own point maps nowhere", () => {
    makeInput({ map: (x, y) => (inside(x, y) ? { x, y, item: null } : null) });
    stage.dispatchEvent(pointerEvent("pointerdown", { clientX: 100, clientY: 100 }));
    stage.dispatchEvent(pointerEvent("pointermove", { clientX: 300, clientY: 100 }));
    flushFrames();
    stage.dispatchEvent(pointerEvent("pointercancel", { clientX: 5000, clientY: 100 }));
    expect(sent.at(-1)).toEqual({ kind: "click", button: "left", pressed: false, coordX: 300, coordY: 100 });
  });
});

describe("createStreamInput — moves are mapped once per frame", () => {
  it("maps only the newest move of a frame (no per-event clientToGame)", () => {
    const calls: Array<[number, number]> = [];
    makeInput({
      map: (x, y) => {
        calls.push([x, y]);
        return { x, y, item: null };
      }
    });
    // GSW maps at its own flush. The capture's FIRST frame also maps its first sample once
    // (the first `relative` needs a base: docs/input.md "When `map` is called"). Every later frame maps one point.
    stage.dispatchEvent(pointerEvent("pointermove", { clientX: 0, clientY: 10 }));
    flushFrames();
    calls.length = 0;
    sent.length = 0;
    for (let i = 1; i <= 5; i++) stage.dispatchEvent(pointerEvent("pointermove", { clientX: i * 10, clientY: 10 }));
    expect(calls).toEqual([]);
    flushFrames();
    expect(calls).toEqual([[50, 10]]);
    expect(sent).toEqual([{ kind: "hover", coordX: 50, coordY: 10 }]);
  });

  it("a gesture hook reads the item GSW just mapped at an edge: one clientToGame per touch-down", () => {
    const calls: Array<[number, number]> = [];
    const held = heldController((item) => item === 7);
    makeInput({
      map: (x, y) => {
        calls.push([x, y]);
        return { x, y, item: 7 };
      },
      heldCard: held.controller
    });
    stage.dispatchEvent(touch("pointerdown", { clientX: 300, clientY: 900 }));
    expect(calls).toEqual([[300, 900]]); // GSW's own map of the down point; the touch-down hook reused it
  });

  it("no mapped answer outlives its event: a later press at the same point reads the picture again", () => {
    let item: number | null = 7;
    const items: Array<number | null> = [];
    const confirm = confirmController(null);
    const classify = vi.fn((hit: number) => {
      items.push(hit);
      return null;
    });
    makeInput({
      map: (x, y) => ({ x, y, item }),
      tapToFocus: () => false,
      confirmTap: { ...confirm.controller, classify },
      confirmTapEnabled: () => true
    });
    stage.dispatchEvent(touch("pointerdown", { clientX: 300, clientY: 300 }));
    stage.dispatchEvent(touch("pointerup", { clientX: 300, clientY: 300 }));
    item = 8; // the picture changed under a still finger
    stage.dispatchEvent(touch("pointerdown", { clientX: 300, clientY: 300 }));
    stage.dispatchEvent(touch("pointerup", { clientX: 300, clientY: 300 }));
    expect(items).toEqual([7, 8]);
  });

  it("a touch drag's lift hook runs once per frame with the frame's newest point", () => {
    const held = heldController((item) => item === 7);
    makeInput({ map: (x, y) => ({ x, y, item: 7 }), heldCard: held.controller });
    stage.dispatchEvent(touch("pointerdown", { clientX: 640, clientY: 900 }));
    stage.dispatchEvent(touch("pointermove", { clientX: 640, clientY: 880 })); // past the slop: the drag starts
    flushFrames();
    held.setHeld.mockClear();
    for (const y of [860, 840, 820]) stage.dispatchEvent(touch("pointermove", { clientX: 640, clientY: y }));
    flushFrames();
    expect(held.setHeld.mock.calls).toEqual([[7, 820, "drag", 900]]);
  });

  it("a stray finger's motion during a drag never moves the cursor", () => {
    makeInput({ map: (x, y) => ({ x, y, item: 7 }) });
    stage.dispatchEvent(touch("pointerdown", { clientX: 100, clientY: 100, pointerId: 1 }));
    stage.dispatchEvent(touch("pointermove", { clientX: 200, clientY: 100, pointerId: 1 })); // drag
    flushFrames();
    const before = sent.length;
    stage.dispatchEvent(touch("pointerdown", { clientX: 600, clientY: 600, pointerId: 2 })); // stray: a drag is on
    stage.dispatchEvent(touch("pointermove", { clientX: 650, clientY: 650, pointerId: 2 }));
    flushFrames();
    expect(sent).toHaveLength(before);
  });
});

describe("createStreamInput — two-finger scroll", () => {
  it("vertical two-finger drift becomes wheel ticks at the latch centroid (natural direction), never a click", () => {
    makeInput({ map: (x, y) => ({ x: x * 2, y: y * 2, item: 7 }), tapToFocus: () => false });
    // A 540-px-tall stage: 2 presentation px per client px, so the 56-px wheel step is 28 client px.
    stage.getBoundingClientRect = () => ({ left: 0, top: 0, width: 960, height: 540, right: 960, bottom: 540, x: 0, y: 0, toJSON: () => ({}) });
    stage.dispatchEvent(touch("pointerdown", { clientX: 100, clientY: 200, pointerId: 1 }));
    stage.dispatchEvent(touch("pointerdown", { clientX: 200, clientY: 200, pointerId: 2 }));
    // Fingers DOWN 30 client px each: 60 presentation px of centroid drift ⇒ one wheel-up, 4 px carried.
    stage.dispatchEvent(touch("pointermove", { clientX: 100, clientY: 230, pointerId: 1 }));
    stage.dispatchEvent(touch("pointermove", { clientX: 200, clientY: 230, pointerId: 2 }));
    flushFrames();
    expect(sent).toEqual([{ kind: "click", button: "wheel-up", coordX: 300, coordY: 400 }]);
    // Fingers UP 60 client px (120 presentation px from 4 carried): two wheel-downs.
    stage.dispatchEvent(touch("pointermove", { clientX: 100, clientY: 170, pointerId: 1 }));
    stage.dispatchEvent(touch("pointermove", { clientX: 200, clientY: 170, pointerId: 2 }));
    flushFrames();
    expect(sent.slice(1)).toEqual([
      { kind: "click", button: "wheel-down", coordX: 300, coordY: 400 },
      { kind: "click", button: "wheel-down", coordX: 300, coordY: 400 }
    ]);
    stage.dispatchEvent(touch("pointerup", { clientX: 100, clientY: 170, pointerId: 1 }));
    stage.dispatchEvent(touch("pointermove", { clientX: 200, clientY: 400, pointerId: 2 })); // one finger left: inert
    stage.dispatchEvent(touch("pointerup", { clientX: 200, clientY: 400, pointerId: 2 }));
    flushFrames();
    expect(sent).toHaveLength(3);
    expect(sent.every((m) => m.kind === "click" && (m.button === "wheel-up" || m.button === "wheel-down"))).toBe(true);
  });

  it("a still two-finger touch sends nothing (the first finger's tap is cancelled)", () => {
    makeInput({ map: (x, y) => ({ x, y, item: 7 }), tapToFocus: () => false });
    stage.dispatchEvent(touch("pointerdown", { clientX: 100, clientY: 200, pointerId: 1 }));
    stage.dispatchEvent(touch("pointerdown", { clientX: 200, clientY: 200, pointerId: 2 }));
    stage.dispatchEvent(touch("pointerup", { clientX: 100, clientY: 200, pointerId: 1 }));
    stage.dispatchEvent(touch("pointerup", { clientX: 200, clientY: 200, pointerId: 2 }));
    flushFrames();
    expect(sent).toEqual([]);
    // And the channel is free again: a following tap is a normal tap.
    stage.dispatchEvent(touch("pointerdown", { clientX: 300, clientY: 300, pointerId: 3 }));
    stage.dispatchEvent(touch("pointerup", { clientX: 300, clientY: 300, pointerId: 3 }));
    expect(sent.at(-1)).toEqual({ kind: "click", button: "left", coordX: 300, coordY: 300 });
  });

  it("small two-finger jitter below the scroll threshold sends no tick", () => {
    makeInput({ map: (x, y) => ({ x, y, item: 7 }) });
    stage.dispatchEvent(touch("pointerdown", { clientX: 100, clientY: 200, pointerId: 1 }));
    stage.dispatchEvent(touch("pointerdown", { clientX: 200, clientY: 200, pointerId: 2 }));
    stage.dispatchEvent(touch("pointermove", { clientX: 100, clientY: 210, pointerId: 1 }));
    stage.dispatchEvent(touch("pointermove", { clientX: 200, clientY: 210, pointerId: 2 }));
    expect(sent).toEqual([]);
  });
});

describe("createStreamInput — touch hovers before every press edge", () => {
  it("a tap on clear colour with tapToFocus on hovers, then commits", () => {
    makeInput({ map: (x, y) => ({ x, y, item: null }), tapToFocus: () => true });
    stage.dispatchEvent(touch("pointerdown", { clientX: 10, clientY: 20 }));
    stage.dispatchEvent(touch("pointerup", { clientX: 10, clientY: 20 }));
    expect(sent).toEqual([
      { kind: "hover", coordX: 10, coordY: 20 },
      { kind: "click", button: "left", coordX: 10, coordY: 20 }
    ]);
  });
});

describe("createStreamInput — confirm button dismissal", () => {
  it("a later tap elsewhere hides the confirm button (and is a normal tap)", () => {
    let hit: { id: number; kind: "shop" } | null = { id: 8, kind: "shop" };
    const confirm = confirmController(null);
    confirm.controller.classify = () => hit;
    makeInput({
      map: (x, y) => ({ x, y, item: 8 }),
      confirmTap: confirm.controller,
      confirmTapEnabled: () => true,
      tapToFocus: () => false
    });
    stage.dispatchEvent(touch("pointerdown", { clientX: 640, clientY: 360 }));
    stage.dispatchEvent(touch("pointerup", { clientX: 640, clientY: 360 }));
    expect(confirm.show).toHaveBeenCalledWith(8, "shop");
    expect(confirm.hide).not.toHaveBeenCalled();

    hit = null; // the next tap lands on an ordinary widget
    stage.dispatchEvent(touch("pointerdown", { clientX: 100, clientY: 100 }));
    stage.dispatchEvent(touch("pointerup", { clientX: 100, clientY: 100 }));
    expect(confirm.hide).toHaveBeenCalledTimes(1);
    expect(sent.at(-1)).toEqual({ kind: "click", button: "left", coordX: 100, coordY: 100 });
    // The commit no longer fires: the button it belonged to is gone.
    const count = sent.length;
    capture.commitConfirm();
    expect(sent).toHaveLength(count);
  });

  it("a mouse click elsewhere hides the confirm button", () => {
    const confirm = confirmController({ id: 8, kind: "shop" });
    makeInput({ map: (x, y) => ({ x, y, item: 8 }), confirmTap: confirm.controller, confirmTapEnabled: () => true });
    stage.dispatchEvent(touch("pointerdown", { clientX: 640, clientY: 360 }));
    stage.dispatchEvent(touch("pointerup", { clientX: 640, clientY: 360 }));
    expect(confirm.show).toHaveBeenCalled();
    stage.dispatchEvent(pointerEvent("pointerdown", { clientX: 10, clientY: 10 }));
    expect(confirm.hide).toHaveBeenCalledTimes(1);
    stage.dispatchEvent(pointerEvent("pointerup", { clientX: 10, clientY: 10 }));
  });

  it("re-tapping the same confirm widget keeps the button up for it", () => {
    const confirm = confirmController({ id: 8, kind: "shop" });
    makeInput({ map: (x, y) => ({ x, y, item: 8 }), confirmTap: confirm.controller, confirmTapEnabled: () => true });
    for (let i = 0; i < 2; i++) {
      stage.dispatchEvent(touch("pointerdown", { clientX: 640, clientY: 360 }));
      stage.dispatchEvent(touch("pointerup", { clientX: 640, clientY: 360 }));
    }
    expect(confirm.show).toHaveBeenCalledTimes(2);
    expect(confirm.show).toHaveBeenLastCalledWith(8, "shop");
    capture.commitConfirm();
    expect(sent.at(-1)).toEqual({ kind: "click", button: "left", coordX: 640, coordY: 360 });
  });
});

describe("createStreamInput — held-card lift follows raiseHeldCard live", () => {
  it("a touch drag on a hand card does not lift while raiseHeldCard is off", () => {
    const held = heldController((item) => item === 7);
    makeInput({ map: (x, y) => ({ x, y, item: 7 }), heldCard: held.controller, raiseHeldCard: () => false });
    stage.dispatchEvent(touch("pointerdown", { clientX: 100, clientY: 900 }));
    stage.dispatchEvent(touch("pointermove", { clientX: 200, clientY: 300 }));
    flushFrames();
    expect(held.setHeld).not.toHaveBeenCalledWith(7, expect.anything(), "drag", expect.anything());
    stage.dispatchEvent(touch("pointerup", { clientX: 200, clientY: 300 }));
  });
});

// The channel runs on godot-scene-web's pointer capture (mode "mouse"). These cases cover chords as edges,
// buttons and wheel axes couch has no token for, the browser's own menu events, the capture's release-on-blur,
// and couch never sending GSW's default long-press right click.
describe("createStreamInput — on the GSW pointer capture", () => {
  const mouse = (type: string, x: number, y: number, button: number, buttons: number) => {
    const event = new MouseEvent(type, { bubbles: true, cancelable: true, clientX: x, clientY: y, button, buttons });
    Object.defineProperty(event, "pointerType", { value: "mouse" });
    Object.defineProperty(event, "pointerId", { value: 1 });
    return event;
  };

  it("a second button during a hold is its own press and release edge (a chord arrives as a move)", () => {
    makeInput({ map: (x, y) => ({ x, y, item: null }) });
    stage.dispatchEvent(mouse("pointerdown", 10, 10, 0, 1));
    stage.dispatchEvent(mouse("pointermove", 10, 10, 2, 3)); // right joins the held left
    stage.dispatchEvent(mouse("pointermove", 10, 10, 2, 1)); // right lets go
    stage.dispatchEvent(mouse("pointerup", 10, 10, 0, 0));
    expect(sent).toEqual([
      { kind: "click", button: "left", pressed: true, coordX: 10, coordY: 10 },
      { kind: "click", button: "right", pressed: true, coordX: 10, coordY: 10 },
      { kind: "click", button: "right", pressed: false, coordX: 10, coordY: 10 },
      { kind: "click", button: "left", pressed: false, coordX: 10, coordY: 10 }
    ]);
  });

  it("a mouse right click is its edge pair only: its contextmenu (button 2) is no second click", () => {
    makeInput({ map: (x, y) => ({ x, y, item: null }) });
    stage.dispatchEvent(mouse("pointerdown", 40, 50, 2, 2));
    const menu = new MouseEvent("contextmenu", { bubbles: true, cancelable: true, clientX: 40, clientY: 50, button: 2 });
    stage.dispatchEvent(menu);
    stage.dispatchEvent(mouse("pointerup", 40, 50, 2, 0));
    expect(menu.defaultPrevented).toBe(true);
    expect(sent).toEqual([
      { kind: "click", button: "right", pressed: true, coordX: 40, coordY: 50 },
      { kind: "click", button: "right", pressed: false, coordX: 40, coordY: 50 }
    ]);
  });

  it("back/forward buttons and a horizontal wheel have no couch token and send nothing", () => {
    makeInput({ map: (x, y) => ({ x, y, item: null }) });
    const up = mouse("pointerup", 10, 10, 3, 0);
    stage.dispatchEvent(mouse("pointerdown", 10, 10, 3, 8));
    stage.dispatchEvent(up);
    expect(up.defaultPrevented).toBe(true); // no history navigation either
    stage.dispatchEvent(new WheelEvent("wheel", { bubbles: true, cancelable: true, clientX: 10, clientY: 10, deltaX: 120 }));
    expect(sent).toEqual([]);
  });

  it("a window blur releases a held mouse press at its last point", () => {
    makeInput({ map: (x, y) => ({ x: x * 2, y: y * 2, item: null }) });
    stage.dispatchEvent(mouse("pointerdown", 10, 10, 0, 1));
    window.dispatchEvent(new Event("blur"));
    expect(sent).toEqual([
      { kind: "click", button: "left", pressed: true, coordX: 20, coordY: 20 },
      { kind: "click", button: "left", pressed: false, coordX: 20, coordY: 20 }
    ]);
    stage.dispatchEvent(mouse("pointerup", 10, 10, 0, 0)); // nothing left to release
    expect(sent).toHaveLength(2);
  });

  it("a long hold on a card that is not in the hand is still a tap on lift, never a right click", () => {
    vi.useFakeTimers();
    try {
      const held = heldController(() => false);
      makeInput({ map: (x, y) => ({ x, y, item: 7 }), heldCard: held.controller, tapToFocus: () => false });
      stage.dispatchEvent(touch("pointerdown", { clientX: 640, clientY: 360 }));
      vi.advanceTimersByTime(1000);
      expect(sent).toEqual([]);
      stage.dispatchEvent(touch("pointerup", { clientX: 640, clientY: 360 }));
      expect(sent).toEqual([
        { kind: "hover", coordX: 640, coordY: 360 },
        { kind: "click", button: "left", coordX: 640, coordY: 360 }
      ]);
      expect(held.setHeld).not.toHaveBeenCalledWith(7, expect.anything(), "peek");
    } finally {
      vi.useRealTimers();
    }
  });

  it("a peek that then travels is a drag that lifts the card, and its release clears the lift", () => {
    vi.useFakeTimers();
    try {
      const held = heldController((item) => item === 7);
      makeInput({ map: (x, y) => ({ x, y, item: 7 }), heldCard: held.controller });
      stage.dispatchEvent(touch("pointerdown", { clientX: 640, clientY: 900 }));
      vi.advanceTimersByTime(100);
      expect(held.setHeld).toHaveBeenLastCalledWith(7, 900, "peek");
      stage.dispatchEvent(touch("pointermove", { clientX: 640, clientY: 500 }));
      vi.advanceTimersToNextFrame(); // fake timers own requestAnimationFrame here
      expect(held.setHeld).toHaveBeenLastCalledWith(7, 500, "drag", 900);
      stage.dispatchEvent(touch("pointerup", { clientX: 640, clientY: 500 }));
      expect(sent.filter((m) => m.kind === "click")).toEqual([
        { kind: "click", button: "left", pressed: true, coordX: 640, coordY: 900 },
        { kind: "click", button: "left", pressed: false, coordX: 640, coordY: 500 }
      ]);
      expect(held.setHeld).toHaveBeenLastCalledWith(null, 0, "drag");
    } finally {
      vi.useRealTimers();
    }
  });
});

describe("createStreamInput — pointer targets", () => {
  const SCENE = "res://scenes/event.tscn";
  /** Option buttons 100 px wide side by side at x 0..99 (item 1), 100..199 (item 2); nothing past 200. */
  const resolveTarget: NonNullable<StreamInputReader["resolveTarget"]> = (clientX, clientY) => {
    if (clientX >= 200) return null;
    const item = clientX < 100 ? 1 : 2;
    return {
      key: item,
      identity: { item, scene: SCENE, path: `Options/Option${item}` },
      local: { x: clientX - (item - 1) * 100, y: clientY },
      frame: 9
    };
  };
  const mouse = (type: string, x: number, y: number, buttons: number) => {
    const event = new MouseEvent(type, { bubbles: true, cancelable: true, clientX: x, clientY: y, button: 0, buttons });
    Object.defineProperty(event, "pointerType", { value: "mouse" });
    Object.defineProperty(event, "pointerId", { value: 1 });
    return event;
  };
  const target = (n: number, x: number, y: number) => ({
    targetScene: SCENE,
    targetPath: `Options/Option${n}`,
    localX: x,
    localY: y
  });

  it("a hover and a mouse click carry the node they were on and the point in it", () => {
    makeInput({ map: (x, y) => ({ x: x * 2, y: y * 2, item: null }), resolveTarget });
    stage.dispatchEvent(mouse("pointermove", 150, 30, 0));
    flushFrames();
    stage.dispatchEvent(mouse("pointerdown", 150, 30, 1));
    stage.dispatchEvent(mouse("pointerup", 40, 30, 0));
    expect(sent).toEqual([
      { kind: "hover", coordX: 300, coordY: 60, ...target(2, 50, 30) },
      { kind: "click", button: "left", pressed: true, coordX: 300, coordY: 60, ...target(2, 50, 30) },
      { kind: "click", button: "left", pressed: false, coordX: 80, coordY: 60, ...target(1, 40, 30) }
    ]);
  });

  it("preserves the instance id on hover and click as a decimal string", () => {
    const instanceId = "18446744073709551615";
    makeInput({ map: (x, y) => ({ x, y, item: 2 }), resolveTarget: (x, y) => {
      const hit = resolveTarget(x, y)!;
      return { ...hit, identity: { ...hit.identity, instanceId } };
    } });
    stage.dispatchEvent(mouse("pointermove", 150, 30, 0));
    flushFrames();
    stage.dispatchEvent(mouse("pointerdown", 150, 30, 1));
    stage.dispatchEvent(mouse("pointerup", 150, 30, 0));
    expect(sent).toEqual([
      { kind: "hover", coordX: 150, coordY: 30, ...target(2, 50, 30), targetInstance: instanceId },
      { kind: "click", button: "left", pressed: true, coordX: 150, coordY: 30, ...target(2, 50, 30), targetInstance: instanceId },
      { kind: "click", button: "left", pressed: false, coordX: 150, coordY: 30, ...target(2, 50, 30), targetInstance: instanceId }
    ]);
  });

  it("stamps an instance-only target without requiring scene or path", () => {
    makeInput({ map: (x, y) => ({ x, y, item: 5 }), resolveTarget: () => ({
      key: 5, identity: { item: 5, instanceId: "123" }, local: { x: 1, y: 2 }
    }) });
    stage.dispatchEvent(mouse("pointermove", 10, 10, 0));
    flushFrames();
    expect(sent).toEqual([{ kind: "hover", coordX: 10, coordY: 10, targetInstance: "123", localX: 1, localY: 2 }]);
  });

  it("over no node the message is coordinate-only, byte-identical to before", () => {
    makeInput({ map: (x, y) => ({ x, y, item: null }), resolveTarget });
    stage.dispatchEvent(mouse("pointermove", 500, 30, 0));
    flushFrames();
    expect(sent).toEqual([{ kind: "hover", coordX: 500, coordY: 30 }]);
  });

  it("a node the seat cannot find (no scene or path) is no target", () => {
    makeInput({
      map: (x, y) => ({ x, y, item: null }),
      resolveTarget: () => ({ key: 5, identity: { item: 5 }, local: { x: 1, y: 2 } })
    });
    stage.dispatchEvent(mouse("pointermove", 10, 10, 0));
    flushFrames();
    expect(sent).toEqual([{ kind: "hover", coordX: 10, coordY: 10 }]);
  });

  it("a touch tap's one full click carries the node the finger went down on", () => {
    makeInput({ map: (x, y) => ({ x, y, item: 7 }), tapToFocus: () => false, resolveTarget });
    stage.dispatchEvent(touch("pointerdown", { clientX: 60, clientY: 20 }));
    stage.dispatchEvent(touch("pointerup", { clientX: 60, clientY: 20 }));
    expect(sent).toEqual([
      { kind: "hover", coordX: 60, coordY: 20, ...target(1, 60, 20) },
      { kind: "click", button: "left", coordX: 60, coordY: 20, ...target(1, 60, 20) }
    ]);
  });

  it("a wheel tick carries the node under the wheel", () => {
    makeInput({ map: (x, y) => ({ x, y, item: null }), resolveTarget });
    const wheel = new WheelEvent("wheel", { bubbles: true, cancelable: true, clientX: 120, clientY: 10, deltaY: -100 });
    stage.dispatchEvent(wheel);
    expect(sent).toEqual([{ kind: "click", button: "wheel-up", coordX: 120, coordY: 10, ...target(2, 20, 10) }]);
  });

  it("the confirm commit carries the widget the focus tap was on", () => {
    const confirm = confirmController({ id: 2, kind: "shop" });
    makeInput({
      map: (x, y) => ({ x, y, item: 2 }),
      confirmTap: confirm.controller,
      confirmTapEnabled: () => true,
      resolveTarget
    });
    stage.dispatchEvent(touch("pointerdown", { clientX: 150, clientY: 40 }));
    stage.dispatchEvent(touch("pointerup", { clientX: 150, clientY: 40 }));
    sent.length = 0;
    capture.commitConfirm();
    expect(sent).toEqual([{ kind: "click", button: "left", coordX: 150, coordY: 40, ...target(2, 50, 40) }]);
  });
});

describe("createStreamInput — removal re-tap", () => {
  it("focuses removal once, swallows bounce, then activates the same service", () => {
    let now = 0;
    const confirm = confirmController({ id: 8, kind: "shop", retapActivates: true });
    makeInput({ map: (x, y) => ({ x, y, item: 8 }), confirmTap: confirm.controller, confirmTapEnabled: () => true,
      tapToFocus: () => true, clock: () => now });
    const tap = () => {
      stage.dispatchEvent(touch("pointerdown", { clientX: 640, clientY: 360 }));
      stage.dispatchEvent(touch("pointerup", { clientX: 640, clientY: 360 }));
    };
    tap();
    expect(sent).toEqual([{ kind: "hover", coordX: 640, coordY: 360 }]);
    now = 100;
    tap();
    expect(sent.filter((m) => m.kind === "click")).toHaveLength(0);
    now = 250;
    tap();
    expect(sent.at(-1)).toEqual({ kind: "click", button: "left", coordX: 640, coordY: 360 });
  });

  it("consumes a stale removal re-tap after the service is spent", () => {
    const confirm = confirmController({ id: 8, kind: "shop", retapActivates: true });
    makeInput({ map: (x, y) => ({ x, y, item: 8 }), items: { 8: { class: "NMerchantCardRemoval" } },
      confirmTap: confirm.controller, confirmTapEnabled: () => true, tapToFocus: () => true });
    const tap = () => {
      stage.dispatchEvent(touch("pointerdown", { clientX: 640, clientY: 360 }));
      stage.dispatchEvent(touch("pointerup", { clientX: 640, clientY: 360 }));
    };
    tap();
    confirm.controller.classify = () => null;
    tap();
    expect(sent.filter((m) => m.kind === "click")).toHaveLength(0);
  });

  it("does not click a confirm target invalidated after focus", () => {
    const confirm = confirmController({ id: 8, kind: "shop" });
    const present = makeInput({ map: (x, y) => ({ x, y, item: 8 }), confirmTap: confirm.controller, confirmTapEnabled: () => true });
    stage.dispatchEvent(touch("pointerdown", { clientX: 640, clientY: 360 }));
    stage.dispatchEvent(touch("pointerup", { clientX: 640, clientY: 360 }));
    expect(confirm.show).toHaveBeenCalledWith(8, "shop");
    confirm.controller.commit = () => false;
    confirm.controller.classify = () => null;
    present(1);
    capture.commitConfirm();
    expect(sent.filter((m) => m.kind === "click")).toHaveLength(0);
  });
});


describe("createStreamInput — confirm art readiness", () => {
  it("falls back to focus then click when the shared button art is unavailable", () => {
    let now = 0;
    const confirm = confirmController({ id: 8, kind: "shop" });
    makeInput({ map: (x, y) => ({ x, y, item: 8 }), items: { 8: { class: "NMerchantCard" } },
      confirmTap: confirm.controller, confirmTapEnabled: () => true, confirmButtonReady: () => false,
      tapToFocus: () => true, clock: () => now });
    const tap = () => {
      stage.dispatchEvent(touch("pointerdown", { clientX: 640, clientY: 360 }));
      stage.dispatchEvent(touch("pointerup", { clientX: 640, clientY: 360 }));
    };
    tap();
    expect(confirm.show).not.toHaveBeenCalled();
    expect(sent.filter((m) => m.kind === "click")).toHaveLength(0);
    now = 250;
    tap();
    expect(sent.at(-1)).toEqual({ kind: "click", button: "left", coordX: 640, coordY: 360 });
  });
});

});
