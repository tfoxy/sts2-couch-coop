// The render-stream POINTER channel uses Scenewire's pointer capture. Mouse, pen,
// touch and wheel over the stream canvas reach the seat as the SAME coordinate-only `MirrorInputMessage`s the old
// mirror's inputCapture emits, so nothing host-side changed:
//   * hover           {kind:"hover", coordX, coordY}                                  (one per animation frame)
//   * press/release   {kind:"click", button, pressed:true|false, coordX, coordY}      (edges: a mouse button, a drag)
//   * full click      {kind:"click", button, coordX, coordY}                          (a tap, a confirm commit)
//   * wheel tick      {kind:"click", button:"wheel-up"|"wheel-down", coordX, coordY}
//
// THE CAPTURE IS SCENEWIRE'S: `@scenewire/input/pointer` in `mode: "mouse"` owns reading the pointer —
// button edges from the `buttons` diff (chords included), the one-mouse state, hover-first presses, the touch slop,
// tap / drag / two-finger wheel, and every release guarantee (a press that went out is released on pointerup off the
// picture at the last mapped point, on pointercancel, lost capture, blur, a hidden tab, pagehide and dispose).
// A tap still maps through the item's override inverse and a letterbox bar maps to nothing. A hand-card drag
// focuses at the mapped point, then presses and follows the pointer at the drawn point. This module is couch's
// adapter around the capture:
//
//   * THE SINK turns GSW's records into couch messages: `mouse_motion` → hover; a `mouse_button` LEFT/RIGHT/MIDDLE
//     edge → a press/release; a press+release pair GSW makes for a tap (or for couch's own `click()`) → ONE full
//     click; a wheel step → one `wheel-up`/`wheel-down` (its factor is dropped: one tick per wheel event, as before);
//     horizontal wheel and X1/X2 have no couch token and are dropped.
//   * THE STAGE GSW listens on is a thin proxy over the canvas that repairs `buttons` on script-made events (a
//     pointerdown always holds its own button, a pointerup never does, an untrusted move that reports no buttons
//     keeps the held ones), which a trusted event already satisfies. GSW buffers ordinary moves and
//     calls `map` once per motion record at its motion flush (Scenewire docs/input.md "When `map` is called"),
//     so `clientToGame` (a hit test) runs once per flush, and an edge still maps at its
//     own event. The flush is the next animation frame (`moveFlush: "frame"`) or the end of the input event
//     (`"event"`, which the stream stage uses by default).
//   * CLIENT CARDS see each touch sample in presentation space. After pickup, their drags send that same point.
//     A requested acknowledgement flushes that sample immediately.
//   * COUCH'S STS2 GESTURES are GSW `intercept` hooks (docs/input.md "Mouse mode" recipes in ../godot-scenewire):
//       - TAP TO FOCUS (`tapToFocus`, live): a tap on a hover-first widget not yet armed only hovers it; a re-tap
//         of the armed item past TAP_ARM_DEBOUNCE_MS commits (a sooner one is a finger bounce, swallowed); a tap on
//         clear colour commits at once.
//       - HELD-CARD LIFT (`raiseHeldCard` + `unfocusOnRelease`, live): a still hold on a hand card for PEEK_MS is a
//         "peek" (the long-press is swallowed, so the finger stays a potential tap or drag): focus + lift, never a
//         play. The tap that ends a peek is swallowed and, with `unfocusOnRelease`, re-hovers the seat centre so the
//         game drops the focus. A touch drag on a hand card lifts it above the fingertip.
//       - CONFIRM TAP (`confirmTap`): a tap on a confirm-eligible widget only focuses it and raises the button;
//         `commitConfirm` clicks through GSW's `click()` at the focus point. Any later press on the canvas (a finger
//         down, or a mouse press: mouse presses make no gestures, so the sink sees them) dismisses it.
//     Releases (`drag-end`) and `touch-end` are observe-only (GSW decision D6): no hook can keep a press held.
//   * RIGHT CLICK: the mouse's right button is an edge pair like any other. A `contextmenu` that no pointer made
//     (the keyboard's menu key) stays what it was before: one full right click at the mapped point.
//   * POINTER TARGETS: GSW's capture runs `targets: "all"` with `resolveTarget`, resolving the node under each
//     press, release, wheel event and coalesced motion frame (stream-ext/pointerTargets.ts: couch's identity climb
//     over Scenewire's render-stream resolver). The sink keeps GSW's `target` declarations (handle → scene +
//     path) and stamps the named node and the point in it (`targetScene`, `targetPath`, `localX`, `localY`) on the
//     hover/click it sends; the seat keeps the coordinate when it still lands on that node and otherwise moves the
//     event onto it. A full click carries its press's target. No resolver, or no node: the message is unchanged.
//
// Self-contained per the mirror decoupling rule: `@/mirror/*`, `@/stream-ext/*` and the GSW input package.

import { MouseButton, type InputRecord, type InputSink, type InputVec2 } from "@scenewire/input";
import {
  createPointerCapture,
  type PointerCapture,
  type PointerEventLike,
  type PointerGesture,
  type PointerGestureDecision,
  type PointerStageLike
} from "@scenewire/input/pointer";

import type { RenderStreamClient } from "@scenewire/render-stream-client";
import { latInput, LatPointerSamples, type LatStreamProbe } from "@/mirror/latProbe";
import type { ClientCardsAck, ClientCardsAckKind } from "@/mirror/clientCardsAck";
import type { MirrorClient, MirrorInputMessage } from "@/mirror/mirrorClient";
import type { StreamInputReader } from "@/mirror/streamInputReader";
import type { BrowserInputResultEnvelope } from "@/protocol/browserEnvelope";
import type { ClientCardsController, ClientCardsEdge } from "@/stream-ext/clientCards";
import { createDragReturnCheck } from "@/stream-ext/dragReturn";
import { lastPressModality, onPressModalityChange } from "@/inputModality";
import { createRewardFocusCoordinator } from "@/mirror/rewardFocusCoordinator";
import { nowMs } from "@/mirror/pureHelpers";

/** The channel uses the render-stream client's `clientToGame` to resolve pointer coordinates. */
export interface StreamInputClient extends Pick<RenderStreamClient, "nextTapEcho"> {
  clientToGame(clientX: number, clientY: number): StreamGamePoint | null;
}

/** A point in the game's input space plus the topmost drawn item there. */
export interface StreamGamePoint {
  readonly point: { readonly x: number; readonly y: number };
  /** The topmost drawn item at the point (a card's child, say); null on bare clear colour. */
  readonly item: number | null;
  /** The presentation point before applying the inverse of the hit item's override. */
  readonly drawn: { readonly x: number; readonly y: number };
}

export interface StreamInputOptions {
  /** The element pointer events are captured on (the stream <canvas>). */
  stage: HTMLElement;
  /** The live client (recreated on reconnect); null before it is mounted or after dispose. */
  getClient: () => StreamInputClient | null;
  send: MirrorClient["sendInput"];
  latProbe?: LatStreamProbe;
  clientCardsAck?: Pick<ClientCardsAck, "sent" | "wantsHoverAck">;
  clientCards?: ClientCardsController;
  frameOfSeq?: ClientCardsAck["frameOfSeq"];
  /** TAP TO FOCUS (read live, so a settings flip takes effect mid-session): two-step play on touch. */
  tapToFocus?: () => boolean;
  /** Geometry and gesture state from the mounted receiver. */
  reader?: StreamInputReader;
  /** Injectable clock for the tap-arm debounce (specs drive it); defaults to `performance.now`. */
  now?: () => number;
  /** HELD-CARD LIFT master switch (read live). */
  raiseHeldCard?: () => boolean;
  /** RAISE HAND switch (read live): a hand-card grab follows the drawn point even on the focused, unlifted card. */
  raiseHandCards?: () => boolean;
  /** Peek-release un-focus (read live). */
  unfocusOnRelease?: () => boolean;
  /** CONFIRM TAP switch (read live). */
  confirmTapEnabled?: () => boolean;
  /** Missing button art falls back to the ordinary two-step tap, as in the node mirror. */
  confirmButtonReady?: () => boolean;
  /**
   * When pointer motion (hover and drag samples) leaves for the seat. "frame" (default) batches it to the next
   * animation frame, as Scenewire's capture does. "event" sends the newest sample at the end of the input event
   * that produced it (a microtask), so a move does not wait for the page's next frame.
   */
  moveFlush?: "frame" | "event";
}

/** A capture scheduler that runs its callback at the end of the current task instead of the next frame. */
export function endOfEventScheduler(clock: () => number): {
  requestAnimationFrame: (callback: (time: number) => void) => number;
  cancelAnimationFrame: (handle: number) => void;
} {
  let next = 0;
  const live = new Set<number>();
  return {
    requestAnimationFrame(callback) {
      const handle = ++next;
      live.add(handle);
      queueMicrotask(() => {
        if (live.delete(handle)) callback(clock());
      });
      return handle;
    },
    cancelAnimationFrame(handle) {
      live.delete(handle);
    }
  };
}

export interface StreamInput {
  dispose(): void;
  /** Drop tap focus, card gestures and release evidence when the stream session is lost. */
  resetCardInput(): void;
  inputResult(reply: BrowserInputResultEnvelope): void;
  streamTransaction(): void;
  /** CONFIRM TAP: commit the focused widget (a left click at the focus coordinate). No-op with no button up. */
  commitConfirm(event?: PointerEvent): void;
}

/** A re-tap of the armed item within this long is a finger-bounce, swallowed (the old mirror's debounce). */
export const TAP_ARM_DEBOUNCE_MS = 200;
/** Touch travel (CSS px) past which a single-finger gesture is a DRAG, not a tap. */
const TOUCH_SLOP_PX = 8;
/** A lone finger held still on a HAND card this long becomes a peek (the old mirror's PEEK_MS). */
export const PEEK_MS = 100;
/** CSS px either finger travels before a two-finger drift scrolls (GSW's default scroll slop). */
const TWO_FINGER_SCROLL_PX = 16;
/**
 * Vertical two-finger centroid travel (presentation px, which are the seat's host px) per wheel tick — the old
 * mirror's WHEEL_STEP_DESIGN. Deliberately chunky: clicks are never coalesced, so a per-pixel tick would flood the wire.
 */
const TWO_FINGER_WHEEL_STEP_PX = 56;

type CouchButton = NonNullable<MirrorInputMessage["button"]>;

/** GSW button index → couch's token; X1/X2 and horizontal wheel have none. */
function couchButton(button: number): CouchButton | null {
  switch (button) {
    case MouseButton.LEFT:
      return "left";
    case MouseButton.RIGHT:
      return "right";
    case MouseButton.MIDDLE:
      return "middle";
    case MouseButton.WHEEL_UP:
      return "wheel-up";
    case MouseButton.WHEEL_DOWN:
      return "wheel-down";
    default:
      return null;
  }
}

/** DOM `button` 0..5 → its `buttons` bit (left, middle, right, back, forward, pen eraser). */
const DOM_BUTTON_BIT: readonly number[] = [1, 4, 2, 8, 16, 32];

type Listener = (event: { type: string }) => void;

interface HandPress {
  readonly card: number | null;
  /** The mapped hover point for a raised grab. */
  readonly focusPoint: StreamGamePoint["point"] | null;
}

/** The touch gesture couch is tracking (from GSW's `touch-down` to its `touch-end`). */
interface TouchState {
  readonly hand: HandPress | null;
  returnHolder: number | null;
  /** The Y coordinate the capture will send as the drag press. */
  readonly pressGameY: number;
  /** The long-press peek has focused + lifted the card (its release is then never a tap). */
  peeking: boolean;
  /** A previous hover/peek already readied this widget before the finger landed. */
  readonly focusedTargetAtDown: number | null;
}

export function createStreamInput(options: StreamInputOptions): StreamInput {
  const { stage, getClient, send: upstream, tapToFocus, latProbe, clientCardsAck, clientCards } = options;
  const { heldCard, confirmTap, touchPolicy, resolveTarget, dragReturn: returnSource } = options.reader ?? {};
  const held = heldCard ?? clientCards;
  const clock = options.now ?? nowMs;
  const samples = latProbe && new LatPointerSamples();
  let confirmItem: number | null = null;
  const sendWithProbe = latProbe && samples ? (message: MirrorInputMessage) => {
    const gameX = message.coordX!;
    const gameY = message.coordY!;
    const mapped = samples.at(gameX, gameY);
    const kind = message.kind === "hover" ? "hover"
      : message.button === "wheel-up" || message.button === "wheel-down" ? "wheel"
      : message.pressed === true ? "press" : message.pressed === false ? "release" : "click";
    message[latInput] = {
      stream: latProbe, kind, gameX, gameY,
      sample: kind === "hover" ? samples.hoverSample(mapped) : samples.current ?? mapped?.sample ?? null,
      item: kind === "hover" ? mapped?.item ?? null : confirmItem ?? mapped?.item ?? null
    };
    if (message.button === "left" && message.pressed !== undefined) samples.leftButtonHeld = message.pressed;
    return upstream(message);
  } : upstream;
  const send: (message: MirrorInputMessage, kind?: ClientCardsAckKind, edge?: ClientCardsEdge, sampleMs?: number) => string | null =
    clientCardsAck ? (message, kind, edge, sampleMs) => {
      if (kind === undefined) return sendWithProbe(message);
      const sentMs = sampleMs ?? clock();
      message.ack = true;
      const requestId = sendWithProbe(message);
      if (typeof requestId === "string") {
        if (edge !== undefined) clientCards?.sent(requestId, edge);
        clientCardsAck.sent(requestId, kind, sentMs);
      } else if (edge !== undefined) clientCards?.unsent(edge);
      return requestId;
    } : sendWithProbe;
  const raiseHeldCard = options.raiseHeldCard ?? (() => true);
  const raiseHandCards = options.raiseHandCards ?? (() => false);
  const unfocusOnRelease = options.unfocusOnRelease ?? (() => true);
  const confirmTapEnabled = options.confirmTapEnabled ?? (() => false);

  // TAP TO FOCUS: the item armed by the first tap (and when), so a re-tap commits and a different item re-arms.
  let armedItem: number | null = null;
  let armedAtMs = 0;
  let mappedItem: number | null = null;
  // Each viewer owns its seat's cursor, so this channel's last hover approximates the game's focused widget.
  let focusedItem: number | null = null;
  let programmaticFocusedItem: number | null = null;
  // CONFIRM TAP: the game coordinate the focus hover went to (and the client point it came from), replayed by the
  // commit.
  let confirmCoord: InputVec2 | null = null;
  let confirmClient: InputVec2 | null = null;
  let removalArm: { id: number; at: number } | null = null;
  let touch: TouchState | null = null;
  let disposed = false;
  let cardTouch: { pointerId: number; pressed: boolean; dragAcked: boolean } | null = null;
  let startingDrag: number | null = null;
  let skipDragStartHover = false;
  let raisedHandDrag = false;
  let cardHover: { clientX: number; clientY: number; edge: "drag" | "crossing"; time: number; ready: boolean } | null = null;
  let focusHover = false;

  // ── mapping ──────────────────────────────────────────────────────────────────────────────────────────────────
  // Inside one stage event (a press, a release, a touch's down or up, a commit) GSW maps the event's point and a
  // gesture hook then asks for the item under that same point: the answer is remembered for the rest of that event,
  // so the hook costs no second hit test. Nothing is remembered across events or at GSW's motion flush (a flush maps
  // each point once), so no answer outlives the picture it was read from.
  let turnDepth = 0;
  let eventMs: number | undefined;
  let memo: { client: StreamInputClient | null; x: number; y: number; game: StreamGamePoint | null } | null = null;
  let handDown: { event: PointerEventLike; hand: HandPress; chordHover: boolean } | null = null;

  function lookup(clientX: number, clientY: number): StreamGamePoint | null {
    const client = getClient();
    if (turnDepth !== 0 && memo !== null && memo.client === client && memo.x === clientX && memo.y === clientY) return memo.game;
    const game = client?.clientToGame(clientX, clientY) ?? null;
    if (samples && game) samples.map(clientX, clientY, game.point.x, game.point.y, game.item);
    if (turnDepth !== 0) memo = { client, x: clientX, y: clientY, game };
    return game;
  }

  /** Run one event's work with the mapping memo scoped to it. */
  function turn(work: () => void, timeStamp?: number): void {
    const previous = eventMs;
    eventMs = timeStamp;
    if (turnDepth === 0) memo = null;
    turnDepth += 1;
    try {
      work();
    } finally {
      turnDepth -= 1;
      eventMs = previous;
      if (turnDepth === 0) memo = null;
    }
  }

  function itemAt(clientX: number, clientY: number): number | null {
    return lookup(clientX, clientY)?.item ?? null;
  }

  function drawnDragPoint(game: StreamGamePoint, clientX: number, clientY: number): StreamGamePoint["drawn"] {
    const { x, y } = game.drawn;
    if (samples && (x !== game.point.x || y !== game.point.y)) samples.map(clientX, clientY, x, y, game.item);
    return game.drawn;
  }

  function moveClientCards(clientX: number, clientY: number): void {
    if (!clientCards || !cardTouch) return;
    const game = lookup(clientX, clientY);
    if (game === null) return;
    const { x, y } = game.drawn;
    const time = clock();
    if (!clientCards.move(x, y, time, y).ack) return;
    const edge = cardTouch.dragAcked ? "crossing" : "drag";
    cardTouch.dragAcked = true;
    cardHover = { clientX, clientY, edge, time, ready: false };
    try {
      // Flush earlier motion before acknowledging this sample, using the capture's target stamp.
      capture.flush();
      if (cardHover !== null) {
        // Earlier samples and deduplicated final points need an explicit hover.
        cardHover.ready = true;
        mappedItem = game.item;
        drawnDragPoint(game, clientX, clientY);
        capture.hover([x, y], [clientX, clientY]);
      }
    } finally {
      cardHover = null;
    }
  }

  function endClientCards(at: InputVec2 | null): void {
    if (cardTouch === null) return;
    cardTouch = null;
    if (at === null) clientCards?.cancel();
    else clientCards?.up(at[0], at[1], clock());
  }

  // ── the sink: GSW records → couch messages ──────────────────────────────────────────────────────────────────
  // Inside a click scope (GSW's default tap records, couch's own `click()` calls) a press and the release that
  // follows it are ONE full click; everywhere else a press and a release are separate edges.
  let clickScope = 0;
  let returningDrag = false;
  let scopedPress: { button: CouchButton; at: InputVec2; target: TargetStamp | null } | null = null;

  function coord(position: InputVec2): { coordX: number; coordY: number } {
    return { coordX: position[0], coordY: position[1] };
  }

  function tapEcho(canceled: boolean | undefined) {
    if (canceled || returningDrag) return null;
    const sendMs = clock();
    // Older browsers may report epoch time instead of a timestamp on the performance clock.
    const tapMs = eventMs !== undefined && eventMs >= 0 && eventMs <= sendMs ? eventMs : sendMs;
    const inputEcho = getClient()?.nextTapEcho?.(tapMs, sendMs);
    return inputEcho ? { inputEcho } : null;
  }

  // POINTER TARGETS: GSW's declarations (handle → node identity), and the stamp a targeted record carries.
  type TargetIdentity = { targetScene?: string; targetPath?: string; targetInstance?: string };
  type TargetStamp = TargetIdentity & { localX: number; localY: number };
  const declared = new Map<number, TargetIdentity | null>();

  function stampOf(record: { target?: number; local?: InputVec2 }): TargetStamp | null {
    const handle = record.target;
    if (handle === undefined || handle === 0 || record.local === undefined) return null;
    const node = declared.get(handle);
    if (!node) return null;
    return { ...node, localX: record.local[0], localY: record.local[1] };
  }

  function sendHover(position: InputVec2, target: TargetStamp | null): void {
    const hover = cardHover?.ready ? cardHover : null;
    if (hover !== null) cardHover = null;
    const edge = focusHover ? "focus" : hover?.edge;
    focusHover = false;
    const mark = edge !== undefined || clientCardsAck?.wantsHoverAck();
    send({ kind: "hover", ...coord(position), ...target }, mark ? "hover" : undefined, edge, hover?.time);
    focusedItem = mappedItem === null ? null : touchPolicy?.touchTargetFor(mappedItem) ?? null;
  }

  const sink: InputSink = {
    push(record: InputRecord): void {
      if (record.event === "target") {
        // An instance id is sufficient; legacy targets need both scene and path.
        declared.set(
          record.handle,
          record.instance_id !== undefined || (record.scene !== undefined && record.path !== undefined)
            ? {
                ...(record.scene !== undefined ? { targetScene: record.scene } : {}),
                ...(record.path !== undefined ? { targetPath: record.path } : {}),
                ...(record.instance_id !== undefined ? { targetInstance: record.instance_id } : {})
              }
            : null
        );
        return;
      }
      if (record.event === "mouse_motion") {
        if (skipDragStartHover) {
          skipDragStartHover = false;
          return;
        }
        sendHover(record.position, stampOf(record));
        return;
      }
      if (record.event !== "mouse_button") return;
      const target = stampOf(record);
      const button = record.button_index;
      const name = couchButton(button);
      if (button >= MouseButton.WHEEL_UP && button <= MouseButton.WHEEL_RIGHT) {
        // A wheel step is a press+release pair; couch's tick is one message, on the press.
        if (record.pressed && name !== null) {
          send({ kind: "click", button: name, ...coord(record.position), ...target });
        }
        return;
      }
      if (record.pressed) {
        if (clickScope > 0) {
          flushScopedPress();
          if (name !== null) scopedPress = { button: name, at: record.position, target };
          return;
        }
        // Any real press on the picture dismisses a confirm button an earlier tap raised.
        dismissConfirm();
        if (name !== null) {
          clearArmed();
          const touchDrag = startingDrag !== null && button === MouseButton.LEFT;
          const cardPress = touchDrag && startingDrag === cardTouch?.pointerId ? cardTouch : null;
          if (button === MouseButton.LEFT) {
            const hand = touchDrag ? touch?.hand : handDown?.hand;
            const focus = hand?.focusPoint;
            // With Raise Hand on, the grabbed card may be the focused one (no lift) while its neighbours stay
            // raised: the drag still follows the drawn point until the host shows the card held.
            raisedHandDrag = focus != null || (hand != null && raiseHandCards());
            if (!touchDrag && focus != null) {
              // Focus only after the capture accepts the press. Its target came from the same client point.
              // Send directly so the capture keeps the drawn press as its fallback for a cancelled drag.
              sendHover([Math.round(focus.x * 100) / 100, Math.round(focus.y * 100) / 100], target);
            }
          }
          if (cardPress) cardPress.pressed = true;
          const requestId = send({ kind: "click", button: name, pressed: true, ...coord(record.position), ...target }, "press",
            cardPress ? "press" : undefined);
          if (requestId !== null && touchDrag && touchesDown.size === 1 && touch?.returnHolder != null) {
            dragReturn?.start(touch.returnHolder);
          }
        }
        return;
      }
      if (name === null) return;
      if (scopedPress !== null && scopedPress.button === name) {
        // One full click: the press's point and target (the seat presses and releases there).
        const press = scopedPress;
        scopedPress = null;
        send({ kind: "click", button: name, ...coord(record.position), ...press.target, ...tapEcho(record.canceled) });
        return;
      }
      const cardRelease = button === MouseButton.LEFT && cardTouch?.pressed === true;
      const returnRelease = button === MouseButton.LEFT && dragReturn?.pressed() === true;
      if (button === MouseButton.LEFT) raisedHandDrag = false;
      // The capture observes drag-end after sending the release. Give the controller its lift first.
      if (cardRelease) endClientCards(record.canceled ? null : record.position);
      const checkReturn = returnRelease && !record.canceled && touchesDown.size === 0;
      const requestId = send({ kind: "click", button: name, pressed: false, ...coord(record.position), ...target,
        ...(checkReturn ? { ack: true } : {}), ...tapEcho(record.canceled) }, "release",
        cardRelease && !record.canceled ? "release" : undefined);
      if (returnRelease) dragReturn.released(record.position, checkReturn ? requestId : null);
    }
  };

  /** A scoped press whose release never came: it did go out, so it goes out as the edge it is. */
  function flushScopedPress(): void {
    const press = scopedPress;
    scopedPress = null;
    if (press !== null) {
      send({ kind: "click", button: press.button, pressed: true, ...coord(press.at), ...press.target }, "press");
    }
  }

  function inClickScope(work: () => void): void {
    clickScope += 1;
    try {
      work();
    } finally {
      clickScope -= 1;
      if (clickScope === 0) flushScopedPress();
    }
  }

  // ── the stage proxy: `buttons` repair ───────────────────────────────────────────────────────────────────────

  /** Each pointer's `buttons` as last delivered (mouse/pen), for the untrusted-move repair. */
  const deliveredButtons = new Map<number, number>();
  /** Touch pointers down on the stage (a contextmenu while one is down is the browser's long-press menu). */
  const touchesDown = new Set<number>();

  function repairedButtons(event: PointerEvent): number {
    let buttons = typeof event.buttons === "number" ? event.buttons : 0;
    if (event.pointerType === "touch") return buttons;
    const bit = DOM_BUTTON_BIT[event.button] ?? 0;
    if (event.type === "pointerdown") buttons |= bit;
    else if (event.type === "pointerup") buttons &= ~bit;
    else if (event.type === "pointermove" && !event.isTrusted && buttons === 0) {
      buttons = deliveredButtons.get(event.pointerId) ?? 0;
    }
    return buttons;
  }

  function view(event: PointerEvent): PointerEventLike {
    const buttons = repairedButtons(event);
    return {
      type: event.type,
      pointerId: event.pointerId,
      pointerType: event.pointerType,
      button: event.button,
      buttons,
      clientX: event.clientX,
      clientY: event.clientY,
      detail: event.detail,
      movementX: event.movementX,
      movementY: event.movementY,
      pressure: event.pressure,
      tiltX: event.tiltX,
      tiltY: event.tiltY,
      shiftKey: event.shiftKey,
      ctrlKey: event.ctrlKey,
      altKey: event.altKey,
      metaKey: event.metaKey,
      preventDefault: () => event.preventDefault()
    };
  }

  function noteDelivered(event: PointerEventLike): void {
    if (event.pointerType === "touch") {
      if (event.type === "pointerdown") {
        dragReturn?.cancel();
        touchesDown.add(event.pointerId);
      }
      else if (event.type !== "pointermove") touchesDown.delete(event.pointerId);
      return;
    }
    if (event.buttons === 0 || event.type === "pointercancel") deliveredButtons.delete(event.pointerId);
    else deliveredButtons.set(event.pointerId, event.buttons);
  }

  function handDownFor(event: PointerEventLike): typeof handDown {
    if (!held && !returnSource) return null;
    const isTouch = event.pointerType === "touch";
    const chordHover = !isTouch && event.type === "pointermove";
    if (isTouch) {
      if (event.type !== "pointerdown" || touchesDown.size !== 0) return null;
    } else {
      const previous = deliveredButtons.get(event.pointerId) ?? 0;
      const newLeft = (event.buttons & 1) !== 0 && (previous & 1) === 0;
      if (!newLeft || (event.type !== "pointerdown" && !(chordHover && previous !== 0))) return null;
    }
    const game = lookup(event.clientX, event.clientY);
    if (!game || game.item === null) return null;
    const card = held?.handCardFor(game.item) ?? null;
    // The return reader also knows the hand holders when the receiver has its cosmetic held-card lift off.
    if (card === null && returnSource?.holderFor(game.item) == null) return null;
    // The mapped point goes through float32 in the renderer. Ignore round-trip noise on an unraised card.
    const raised = Math.abs(game.point.x - game.drawn.x) > 0.5 || Math.abs(game.point.y - game.drawn.y) > 0.5;
    const focusPoint = raised ? game.point : null;
    // Drain earlier mouse motion while it still maps through the hitbox.
    if (!isTouch && focusPoint !== null) capture.flush();
    return { event, hand: { card, focusPoint }, chordHover };
  }

  function wrap(type: string, listener: Listener): Listener {
    const pointer = type.startsWith("pointer") || type === "lostpointercapture";
    const handle: Listener = pointer
      ? (raw) => {
          if (disposed) return;
          const event = view(raw as PointerEvent);
          turn(() => {
            const previous = handDown;
            handDown = handDownFor(event);
            noteDelivered(event);
            try {
              if (cardTouch === null || event.type !== "pointermove" || event.pointerType !== "touch"
                  || event.pointerId !== cardTouch.pointerId) {
                listener(event);
                return;
              }
              // Capture checks touch slop at the event's final point. Process that point in capture first so
              // the controller has the press request if it starts a drag.
              const coalesced = (raw as PointerEvent).getCoalescedEvents?.() ?? [];
              for (const [index, { clientX, clientY }] of coalesced.entries()) {
                if (index === coalesced.length - 1 && clientX === event.clientX && clientY === event.clientY) break;
                moveClientCards(clientX, clientY);
              }
              listener(event);
              moveClientCards(event.clientX, event.clientY);
            } finally {
              handDown = previous;
            }
          }, (raw as PointerEvent).timeStamp);
        }
      : (raw) => {
          if (disposed) return;
          turn(() => listener(raw));
        };
    if (!samples || (!pointer && type !== "wheel")) return handle;
    return (raw) => {
      const previous = samples.enter(raw as PointerEvent);
      try { handle(raw); }
      finally { samples.current = previous; }
    };
  }

  const stageWrapped = new Map<string, Map<Listener, Listener>>();
  const stageProxy: PointerStageLike = {
    addEventListener(type, listener, opts) {
      const wrapped = wrap(type, listener);
      let byType = stageWrapped.get(type);
      if (byType === undefined) stageWrapped.set(type, (byType = new Map()));
      byType.set(listener, wrapped);
      stage.addEventListener(type, wrapped as EventListener, opts);
    },
    removeEventListener(type, listener) {
      const wrapped = stageWrapped.get(type)?.get(listener);
      if (wrapped === undefined) return;
      stageWrapped.get(type)?.delete(listener);
      stage.removeEventListener(type, wrapped as EventListener);
    },
    setPointerCapture: (pointerId) => stage.setPointerCapture(pointerId),
    focus: (focusOptions) => stage.focus(focusOptions),
    getAttribute: (name) => stage.getAttribute(name),
    setAttribute: (name, value) => stage.setAttribute(name, value),
    removeAttribute: (name) => stage.removeAttribute(name),
    style: stage.style
  };

  // ── gestures ─────────────────────────────────────────────────────────────────────────────────────────────────

  function clearArmed(): void {
    armedItem = null;
    armedAtMs = 0;
  }

  function dismissConfirm(): void {
    if (confirmCoord !== null) {
      confirmCoord = null;
      confirmClient = null;
      confirmTap?.hide();
    }
  }

  /** Drop the lift and the button, so neither outlives the gesture that raised it. */
  function clearOverlayState(): void {
    held?.setHeld(null, 0, "drag");
    removalArm = null;
    dismissConfirm();
  }

  function hover(position: InputVec2, clientX: number, clientY: number): void {
    mappedItem = itemAt(clientX, clientY);
    capture.hover(position, [clientX, clientY]);
  }

  /** Park without a target stamp: this hover should leave the widget, never retarget back onto it. */
  function parkCursor(): void {
    const r = stage.getBoundingClientRect();
    const centre = lookup(r.left + r.width / 2, r.top + r.height / 2);
    focusedItem = null;
    mappedItem = null;
    if (centre !== null) capture.hover([centre.point.x, centre.point.y]);
  }

  /** A peek is lifting: clear the lift (never a play), and optionally hover the seat centre to drop the focus. */
  function endPeek(state: TouchState, gameY: number): void {
    state.peeking = false;
    held?.setHeld(null, gameY, "drag");
    clearArmed();
    if (unfocusOnRelease() === false) return;
    parkCursor();
  }

  function interceptTap(gesture: PointerGesture, at: InputVec2): PointerGestureDecision {
    const state = touch;
    if (state?.peeking === true) {
      endPeek(state, at[1]);
      return "swallow";
    }
    const item = itemAt(gesture.clientX, gesture.clientY);
    // CONFIRM TAP first: on a confirm-eligible widget the tap only focuses, and the button commits — a bare tap can
    // never spend a reward there.
    if (confirmTapEnabled() === true && confirmTap !== undefined) {
      const hit = confirmTap.classify(item ?? -1);
      const staleRemoval = removalArm;
      if (staleRemoval !== null && hit?.id !== staleRemoval.id) {
        removalArm = null;
        if (hit === null && item !== null && touchPolicy?.touchTargetFor(item) === staleRemoval.id) {
          clearArmed();
          hover(at, gesture.clientX, gesture.clientY);
          return "swallow";
        }
      }
      if (hit?.retapActivates === true && tapToFocus?.() === true) {
        if (removalArm?.id === hit.id) {
          if (clock() - removalArm.at < TAP_ARM_DEBOUNCE_MS) return "swallow";
          removalArm = null;
          clearArmed();
          return "send";
        }
        removalArm = { id: hit.id, at: clock() };
      } else {
        removalArm = null;
      }
      if (hit !== null && options.confirmButtonReady?.() !== false) {
        confirmCoord = [at[0], at[1]];
        confirmClient = [gesture.clientX, gesture.clientY];
        confirmTap.show(hit.id, hit.kind);
        hover(at, gesture.clientX, gesture.clientY);
        clearArmed();
        return "swallow";
      }
    }
    const target = item === null ? null : touchPolicy?.touchTargetFor(item) ?? null;
    if (target === null || tapToFocus?.() !== true) {
      clearArmed();
      return "send";
    }
    if (state?.focusedTargetAtDown === target) return "send";
    if (armedItem === target) {
      if (clock() - armedAtMs < TAP_ARM_DEBOUNCE_MS) return "swallow"; // finger bounce
      return "send";
    }
    armedItem = target;
    armedAtMs = clock();
    hover(at, gesture.clientX, gesture.clientY);
    // An arm-only hover retains the bounce guard until a deliberate re-tap; a mouse hover or peek is ready now.
    focusedItem = null;
    return "swallow";
  }

  function intercept(gesture: PointerGesture): PointerGestureDecision {
    const at = gesture.position;
    if (at === null) return "send";
    switch (gesture.kind) {
      case "touch-down": {
        // A new finger on the picture dismisses a confirm button an earlier tap raised (a tap on the same widget
        // raises it again). The button itself is outside the canvas, so its own presses never get here.
        dismissConfirm();
        const game = lookup(gesture.clientX, gesture.clientY);
        const item = game?.item ?? null;
        if (clientCards && game) {
          cardTouch = { pointerId: gesture.pointerId, pressed: false, dragAcked: false };
          // The capture caches this same quantized Y for the press it will send at slop crossing.
          clientCards.down(item, game.drawn.x, game.drawn.y, clock(), at[1]);
        }
        const target = item === null ? null : touchPolicy?.touchTargetFor(item) ?? null;
        // Latch before the focus hover so it cannot ready its own first tap.
        // A cell's preview only becomes a commit on a second touch, even if a mouse hover reached it earlier.
        const ready = item !== null && !touchPolicy?.isCrystalSphereCell(item) &&
          (target === focusedItem || target === programmaticFocusedItem);
        touch = { hand: handDown?.hand ?? null, returnHolder: null, pressGameY: at[1],
          peeking: false, focusedTargetAtDown: ready ? target : null };
        rewardFocusCoordinator.noteTouchTarget(target === null ? null : String(target));
        return "send";
      }
      case "long-press": {
        // Never GSW's default long-press right click. On a hand card (lift on) it is the peek; the finger stays a
        // potential tap or drag either way.
        const state = touch;
        if (state?.hand?.card != null && !state.peeking && raiseHeldCard() !== false) {
          state.peeking = true;
          const focus = state.hand.focusPoint;
          held?.setHeld(state.hand.card, focus?.y ?? at[1], "peek");
          hover(focus ? [focus.x, focus.y] : at, gesture.clientX, gesture.clientY);
        }
        return "swallow";
      }
      case "tap": {
        if (!touch?.peeking && cardTouch?.pointerId === gesture.pointerId && clientCards?.wantsFocusAck()) {
          // Only the tap's own hover can confirm focus. Flush any earlier motion first.
          capture.flush();
          focusHover = true;
        }
        const decision = interceptTap(gesture, at);
        // GSW's default tap records (motion, LEFT press + release) are couch's hover + ONE full click.
        if (decision === "send") clickScope += 1;
        return decision;
      }
      case "drag-start":
        // A peek that travels is a drag from here on: its release is the drag's, never a peek release.
        if (touch !== null) {
          touch.peeking = false;
          if (returnSource) {
            // Resolve on the same picture and client point as the press stamp.
            const item = itemAt(gesture.clientX, gesture.clientY);
            touch.returnHolder = item === null ? null : returnSource.holderFor(item);
          }
        }
        dismissConfirm();
        if (touch?.hand?.focusPoint) {
          // The capture caches the drawn down point for drag deduplication and release fallback. Focus the
          // card at the mapped point before that press so the host's hitbox covers the drawn grab.
          const { x, y } = touch.hand.focusPoint;
          hover([x, y], gesture.clientX, gesture.clientY);
          skipDragStartHover = true;
        }
        startingDrag = gesture.pointerId;
        return "send";
      case "drag-move": {
        if (cardHover?.clientX === gesture.clientX && cardHover.clientY === gesture.clientY) cardHover.ready = true;
        // HELD-CARD LIFT: a dragged hand card follows the finger above the fingertip. GSW asks once per coalesced
        // motion record (its motion flush), with that record's newest point: the lift needs no earlier one.
        const state = touch;
        if (state !== null && raiseHeldCard() !== false) {
          const activeCard = heldCard === undefined && cardTouch?.pointerId === gesture.pointerId
            ? clientCards?.activeCard() ?? null : null;
          const card = state.hand?.card ?? activeCard;
          if (card !== null) held?.setHeld(card, at[1], "drag", state.pressGameY);
        }
        return "send";
      }
      default:
        return "send";
    }
  }

  function onGesture(gesture: PointerGesture, decision: PointerGestureDecision): void {
    switch (gesture.kind) {
      case "drag-start":
        startingDrag = null;
        skipDragStartHover = false;
        return;
      case "tap":
        focusHover = false;
        if (decision === "send") {
          clickScope -= 1;
          if (clickScope === 0) flushScopedPress();
          const item = itemAt(gesture.clientX, gesture.clientY);
          if (item !== null && touchPolicy?.isEndTurn(item)) parkCursor();
        }
        return;
      case "scroll-start": {
        endClientCards(null);
        // A second finger turned the gesture into a scroll: a peek it interrupted drops its lift.
        const state = touch;
        if (state?.peeking === true) {
          state.peeking = false;
          held?.setHeld(null, state.hand?.focusPoint?.y ?? state.pressGameY, "drag");
        }
        clearArmed();
        return;
      }
      case "drag-end":
        clearOverlayState();
        return;
      case "touch-end": {
        if (cardTouch?.pointerId === gesture.pointerId) {
          const at = gesture.canceled || gesture.position === null ? null : lookup(gesture.clientX, gesture.clientY)?.drawn;
          endClientCards(at ? [at.x, at.y] : null);
        }
        const state = touch;
        touch = null;
        if (gesture.canceled === true) {
          clearOverlayState();
          return;
        }
        // A peek lifted off the picture (no tap came): clear it all the same.
        if (state?.peeking === true) {
          endPeek(state, gesture.position?.[1] ?? state.hand?.focusPoint?.y ?? state.pressGameY);
          return;
        }
        // A tap lifted off the picture: nothing was pressed, so nothing is owed — just drop any overlay.
        if (gesture.position === null) clearOverlayState();
        return;
      }
      default:
        return;
    }
  }

  // ── the capture ──────────────────────────────────────────────────────────────────────────────────────────────

  const capture: PointerCapture = createPointerCapture({
    stage: stageProxy,
    mode: "mouse",
    map: (clientX, clientY) => {
      const game = lookup(clientX, clientY);
      mappedItem = game?.item ?? null;
      if (game === null) return null;
      if (handDown?.hand.focusPoint && handDown.event.clientX === clientX && handDown.event.clientY === clientY) {
        if (!handDown.chordHover) return drawnDragPoint(game, clientX, clientY);
        handDown.chordHover = false;
      }
      return raisedHandDrag || cardTouch?.dragAcked ? drawnDragPoint(game, clientX, clientY) : game.point;
    },
    sink,
    ...(resolveTarget !== undefined
      ? { targets: "all" as const, resolveTarget }
      : {}),
    gestures: {
      touchSlop: TOUCH_SLOP_PX,
      longPressMs: heldCard !== undefined || clientCards !== undefined ? PEEK_MS : 0,
      scrollSlop: TWO_FINGER_SCROLL_PX,
      wheelStep: TWO_FINGER_WHEEL_STEP_PX,
      intercept,
      onGesture
    },
    ...(options.moveFlush === "event" ? endOfEventScheduler(clock) : {}),
    now: clock
  });
  const dragReturn = returnSource && options.frameOfSeq && createDragReturnCheck(returnSource, options.frameOfSeq, (at) => {
    if (disposed || touchesDown.size !== 0) return;
    // An untargeted edge pair uses the raw release point after the seat has cleared the left press's binding.
    returningDrag = true;
    try {
      capture.click(MouseButton.RIGHT, at);
    } finally {
      returningDrag = false;
    }
  });

  const rewardFocusCoordinator = createRewardFocusCoordinator({
    modality: lastPressModality,
    canControl: () => !disposed && getClient() !== null,
    input: {
      focusTarget(id, gameX, gameY, markReady = true) {
        programmaticFocusedItem = markReady ? Number(id) : null;
        capture.hover([gameX, gameY]);
        // The stream has no native focused flag; use the same last-hover approximation as mouse input.
        focusedItem = Number(id);
      },
      clearProgrammaticFocus() { programmaticFocusedItem = null; }
    }
  });
  let rewardIds = new Set<number>();
  const unsubscribeRewardFocus = touchPolicy?.subscribeRewardFocus((snapshot) => {
    const nextIds = new Set(snapshot.rows.map((row) => Number(row.id)));
    if (focusedItem !== null && rewardIds.has(focusedItem) && !nextIds.has(focusedItem)) focusedItem = null;
    if (armedItem !== null && rewardIds.has(armedItem) && !nextIds.has(armedItem)) clearArmed();
    rewardIds = nextIds;
    rewardFocusCoordinator.afterReconcile(snapshot);
  });
  const unsubscribePressModality = onPressModalityChange((modality) => {
    if (modality === "pointer") rewardFocusCoordinator.releaseReady();
  });

  // RIGHT CLICK from a `contextmenu` no pointer made (the keyboard's menu key). A mouse right button already went
  // out as its edges (its contextmenu reports button 2), and a touch long-press menu is not a click.
  function onContextMenu(event: MouseEvent): void {
    if (disposed) return;
    event.preventDefault();
    const pointerType = (event as Partial<PointerEvent>).pointerType;
    if (event.button === 2 || pointerType === "touch" || pointerType === "pen" || touchesDown.size > 0) return;
    const previous = samples?.enter(event) ?? null;
    try {
      turn(() => {
        const game = lookup(event.clientX, event.clientY);
        if (game === null) return;
        const at: InputVec2 = [game.point.x, game.point.y];
        inClickScope(() => capture.click(MouseButton.RIGHT, at, [event.clientX, event.clientY]));
      }, event.timeStamp);
    } finally {
      if (samples) samples.current = previous;
    }
  }
  stage.addEventListener("contextmenu", onContextMenu);

  function commitConfirm(event?: PointerEvent): void {
    const at = confirmCoord;
    const client = confirmClient;
    if (at === null || disposed) return;
    confirmCoord = null;
    confirmClient = null;
    removalArm = null;
    const item = samples ? confirmTap?.state.targetId ?? null : null;
    if (confirmTap?.commit() === false) return;
    // The client point names the widget the focus tap was on, so the commit reaches it even if it moved since.
    const previous = event ? samples?.enter(event) ?? null : null;
    confirmItem = item;
    try {
      turn(() =>
        inClickScope(() =>
          client === null ? capture.click(MouseButton.LEFT, at) : capture.click(MouseButton.LEFT, at, client)
        ), event?.timeStamp
      );
    } finally {
      confirmItem = null;
      if (samples && event) samples.current = previous;
    }
  }

  return {
    dispose(): void {
      if (disposed) return;
      unsubscribeRewardFocus?.();
      unsubscribePressModality();
      rewardFocusCoordinator.dispose();
      // GSW releases whatever is held (at the last point, `canceled`) before it lets go of the listeners: the seat
      // outlives this channel and would otherwise keep the button down.
      capture.dispose();
      dragReturn?.cancel();
      endClientCards(null);
      disposed = true;
      stage.removeEventListener("contextmenu", onContextMenu);
      memo = null;
      touch = null;
      clearArmed();
      clearOverlayState();
    },
    resetCardInput() {
      clearArmed();
      focusedItem = null;
      endClientCards(null);
      dragReturn?.cancel();
    },
    inputResult(reply) { dragReturn?.inputResult(reply); },
    streamTransaction() { dragReturn?.mapped(); },
    commitConfirm
  };
}
