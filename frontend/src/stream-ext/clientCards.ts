import {
  queryEpoch, type Affine2D, type ExtensionFrame, type ExtensionSession, type ItemQuery, type Point,
  type Rect, type RenderStreamExtension
} from "@scenewire/render-stream-client";
import { playZoneThreshold } from "@spirectl/presentation/render";

import { pageLatProbe } from "@/mirror/latProbe";
import { HELD_LIFT_HYSTERESIS_PX } from "@/mirror/raise/constants";
import { decideHeldLift, heldLiftPx, type HeldLiftState, type HeldMode } from "@/mirror/raise/heldLift";
import { MIRROR_DESIGN_HEIGHT } from "@/mirror/sceneTree";
import type { BrowserInputResultEnvelope } from "@/protocol/browserEnvelope";
import { cardInHolder, hostAtFocusHeight, hostFocused, predictFocus } from "@/stream-ext/clientCards/focus";
import { createHandReflow, type DragWatermark, type RaisedHandPickup } from "@/stream-ext/clientCards/handReflow";
import {
  advanceBlend, changedRoot, clearPose, drawHandover, hostPose, interpolate, itemRoot, startBlend, translatePose, writePose,
  type Blend, type CardPose, type Handover
} from "@/stream-ext/clientCards/pose";
import {
  createDragReturnEvidence, handHolderPosition, handHolderUnderHit, HOST_SETTLE_FRAMES, type DragReturnSource, type HolderPosition
} from "@/stream-ext/dragReturn";
import {
  RS_GROUP_CREATURE_RETICLE, RS_GROUP_HAND_CONTAINER, RS_GROUP_HAND_HOLDER, RS_GROUP_HAND_ROOT, RS_GROUP_TARGETING_ARROW
} from "@/stream-ext/groups";
import type { GateSource } from "@/stream-ext/settingGated";

export const RESUME_MS = 60;

const DRAG_THRESHOLD_PX = 8;
const MAX_PENDING_PICTURES = 64;
const PICTURE_EDGES = ["press", "drag", "release"] as const;
const GROUPS = [
  RS_GROUP_HAND_HOLDER, RS_GROUP_HAND_CONTAINER, RS_GROUP_HAND_ROOT, RS_GROUP_TARGETING_ARROW, RS_GROUP_CREATURE_RETICLE
] as const;

export type ClientCardsEdge = "focus" | "press" | "drag" | "crossing" | "release";

/** Uses presentation-space pointer samples. The input caller reports whether each edge was sent. */
export interface ClientCardsController {
  handCardFor(hitItem: number): number | null;
  activeCard(): number | null;
  wantsFocusAck(): boolean;
  setHeld(hitItem: number | null, gameY: number, mode: HeldMode): void;
  down(hitItem: number | null, gx: number, gy: number, t: number): void;
  move(gx: number, gy: number, t: number): { ack: boolean };
  up(gx: number, gy: number, t: number): void;
  cancel(): void;
  sent(requestId: string, kind: ClientCardsEdge): void;
  unsent(kind: ClientCardsEdge): void;
  inputResult(reply: Pick<BrowserInputResultEnvelope, "requestId" | "success" | "frame">): void;
}

interface ClientCardsOptions {
  frameOfSeq(seq: number): number | undefined;
  hostSettleFrames?: number;
  holderLift?(holder: number): number | undefined;
  raisedHand?: RaisedHandPickup;
  raiseHeldCard?: GateSource["get"];
  subscribeRaiseHeldCard?: GateSource["subscribe"];
}

type Exit = "idle" | "confirmed" | "refused" | "blocked";
type Phase = "focused" | "dragging" | "overPlay" | "targeting" | "released" | "hostHeld" | "hostTargeting" | Exit;

interface Ack extends DragWatermark {
  id?: string;
  pictures?: Evidence[];
}

interface Evidence {
  frame: number | undefined;
  holder: HolderPosition;
  arrow: boolean;
}

interface DragGeometry {
  query: ItemQuery;
  epoch: number;
  arrow?: boolean;
  reticles?: Rect[];
}

interface HeldLift extends HeldLiftState {
  mode: HeldMode;
  fingerY: number;
  dragStartY: number;
  dirty: boolean;
}

interface FocusPrediction {
  pose: Affine2D;
  hostFocused?: boolean;
  accepted?: boolean;
}

interface BoundaryHold {
  ack: Ack;
  pose?: Affine2D;
}

interface Gesture {
  pose: CardPose;
  holder: number;
  phase: Phase;
  aimed: boolean;
  arrowSeen: boolean;
  down: Point;
  finger: Point;
  focus: FocusPrediction | null;
  grabOffset: Point | null;
  dragPose: Affine2D | null;
  dragPosePainted: boolean;
  edges: Partial<Record<ClientCardsEdge, Ack>>;
  heldDrag?: DragWatermark;
  boundaryHold: BoundaryHold | null;
  releasePin?: Affine2D;
  resume: Blend | null;
  handover: Handover | null;
  heldLift: HeldLift | null;
  returnPending: boolean;
  firstLocalMs?: number;
}

function cardUnderHit(hit: number, query: ItemQuery, holders: ReadonlySet<number>): { card: number; holder: number } | null {
  let child = hit;
  for (let depth = 0; depth < 16; depth++) {
    const parent = query.parent(child);
    if (parent === null) break;
    if (holders.has(parent)) {
      if (query.meta(child)?.path === ".") return { card: child, holder: parent };
      for (const card of query.children(parent)) {
        if (query.meta(card)?.path === ".") return { card, holder: parent };
      }
      break;
    }
    child = parent;
  }
  return null;
}

function isFollowing(gesture: Gesture): boolean {
  return gesture.phase === "dragging" || gesture.phase === "overPlay";
}

function crossedReticle(rects: Iterable<Rect>, from: Point, to: Point): boolean {
  for (const r of rects) {
    const contains = ({ x, y }: Point) => x >= r.x && x <= r.x + r.w && y >= r.y && y <= r.y + r.h;
    if (contains(from) !== contains(to)) return true;
  }
  return false;
}

function reached(ack: Ack | undefined, frame: number | undefined): boolean {
  return ack?.afterFrame !== undefined && frame !== undefined && frame >= ack.afterFrame;
}

export function createClientCardsExtension(opts: ClientCardsOptions): {
  extension: RenderStreamExtension;
  controller: ClientCardsController;
  dragReturn: DragReturnSource;
} {
  const settleFrames = opts.hostSettleFrames ?? HOST_SETTLE_FRAMES;
  const groups = new Map(GROUPS.map(group => [group, new Set<number>()]));
  const holders = groups.get(RS_GROUP_HAND_HOLDER)!;
  const containers = groups.get(RS_GROUP_HAND_CONTAINER)!;
  const roots = groups.get(RS_GROUP_HAND_ROOT)!;
  const arrows = groups.get(RS_GROUP_TARGETING_ARROW)!;
  const reticles = groups.get(RS_GROUP_CREATURE_RETICLE)!;
  const cards = new Map<number, Gesture>();
  const requests = new Map<string, { gesture: Gesture; kind: ClientCardsEdge; ack: Ack }>();
  let session: ExtensionSession | null = null;
  const { raisedHand } = opts;
  const reflow = createHandReflow(raisedHand && {
    enabled: raisedHand.enabled,
    setLocalDragging(dragging) {
      raisedHand.setLocalDragging(dragging);
      session?.requestRedraw();
    }
  });
  let lastDraw: ExtensionFrame | null = null;
  let drawNow = -Infinity;
  let highestAppliedFrame: number | undefined;
  let active: Gesture | null = null;
  let releaseToSend: Gesture | null = null;
  let cachedGeometry: DragGeometry | null = null;
  const stopRaiseHeldCard = opts.subscribeRaiseHeldCard?.(enabled => {
    if (!enabled && active) active.heldLift = null;
    session?.requestRedraw();
  });
  const dragReturn = createDragReturnEvidence(
    (item) => lastDraw && handHolderUnderHit(item, lastDraw.query, holders),
    (holder, query) => handHolderPosition(holder, query, containers, roots),
    (query) => arrowVisible(query, geometryFor(query))
  );

  function geometryFor(query: ItemQuery): DragGeometry | null {
    // The query can advance as soon as a transaction is accepted, even before it draws.
    const epoch = queryEpoch(query);
    if (epoch === null) {
      cachedGeometry = null;
      return null;
    }
    if (cachedGeometry?.query !== query || cachedGeometry.epoch !== epoch) cachedGeometry = { query, epoch };
    return cachedGeometry;
  }

  function arrowVisible(query: ItemQuery, geometry: DragGeometry | null): boolean {
    if (geometry?.arrow !== undefined) return geometry.arrow;
    let visible = false;
    for (const id of arrows) {
      if (query.visible(id)) {
        visible = true;
        break;
      }
    }
    if (geometry) geometry.arrow = visible;
    return visible;
  }

  function* readReticles(query: ItemQuery): Iterable<Rect> {
    for (const id of reticles) {
      const rect = query.subtreeRect(id);
      if (rect) yield rect;
    }
  }

  function reticleRects(query: ItemQuery, geometry: DragGeometry | null): Iterable<Rect> {
    if (!geometry) return readReticles(query);
    return geometry.reticles ??= [...readReticles(query)];
  }

  function forgetEdge(gesture: Gesture, kind: ClientCardsEdge): void {
    const ack = gesture.edges[kind];
    if (ack?.id !== undefined) requests.delete(ack.id);
    if (ack) delete ack.pictures;
    delete gesture.edges[kind];
  }

  function forgetRequests(gesture: Gesture): void {
    const drag = gesture.edges.drag;
    for (const kind of ["focus", "press", "drag", "crossing", "release"] as const) {
      if (kind !== "drag" || !drag || !reflow.needsAck(drag)) forgetEdge(gesture, kind);
    }
    if (releaseToSend === gesture) releaseToSend = null;
  }

  function drop(gesture: Gesture): void {
    if (lastDraw) clearPose(gesture.pose, lastDraw.overrides);
    cards.delete(gesture.pose.id);
    if (active === gesture && gesture.edges.drag) reflow.returnToHand(gesture.edges.drag);
    forgetRequests(gesture);
    if (active === gesture) active = null;
  }

  function reset(): void {
    dragReturn.reset();
    for (const gesture of cards.values()) drop(gesture);
    if (lastDraw) reflow.reset(lastDraw.overrides);
    requests.clear();
    for (const ids of groups.values()) ids.clear();
    lastDraw = null;
    drawNow = -Infinity;
    highestAppliedFrame = undefined;
    active = null;
    releaseToSend = null;
    cachedGeometry = null;
  }

  function finish(gesture: Gesture, phase: Exit): void {
    gesture.phase = phase;
    gesture.returnPending = true;
    gesture.boundaryHold = null;
    gesture.resume = null;
    if (phase !== "confirmed" && gesture.edges.drag) reflow.returnToHand(gesture.edges.drag);
    forgetRequests(gesture);
  }

  function failEdge(gesture: Gesture, kind: ClientCardsEdge, ack: Ack): void {
    if (kind === "press" || kind === "release") finish(gesture, gesture === active ? "blocked" : "refused");
    else ack.failed = true;
  }

  function startHandover(gesture: Gesture, now: number): void {
    gesture.handover = { lastDrawAt: now };
  }

  function settleFocus(gesture: Gesture, frame: ExtensionFrame, base: Affine2D): void {
    const { focus } = gesture;
    if (gesture.phase !== "focused" || !focus) return;
    const hover = gesture.edges.focus;
    if (frame.seq !== null) focus.hostFocused = hostFocused(gesture.holder, frame.query);
    if (!hover?.failed) {
      // A late reply can resolve focus against the last applied picture.
      const ready = hover?.id === undefined ? focus.hostFocused || focus.accepted : reached(hover, highestAppliedFrame);
      if (focus.hostFocused === undefined || !ready) return;
      if (focus.hostFocused && !hostAtFocusHeight(base, focus.pose)) {
        // The displayed card can reach its focus height on a tween redraw.
        focus.accepted = true;
        return;
      }
    }

    gesture.focus = null;
    if (active !== gesture) finish(gesture, "idle");
    else {
      forgetEdge(gesture, "focus");
      gesture.resume = null;
      if (gesture.pose.base) startHandover(gesture, drawNow);
    }
  }

  function observe(gesture: Gesture, evidence: Evidence, now: number): void {
    const aiming = evidence.holder === "root" && evidence.arrow;
    if (aiming && (isFollowing(gesture) || gesture.phase === "released")) gesture.aimed = true;
    if (gesture.heldDrag && (evidence.holder === "gone" || evidence.holder === "hand")) {
      // A second touch can end before the host resolves the first drag's release.
      const refused = evidence.holder === "hand";
      if (refused) reflow.returnToHand(gesture.heldDrag);
      gesture.heldDrag = undefined;
      if (active === gesture) active = null;
      finish(gesture, refused ? "refused" : "confirmed");
      return;
    }
    if (gesture.heldDrag && aiming && (gesture.phase === "focused" || gesture.phase === "idle")) {
      // The first release can start targeting while the second touch is still a tap.
      gesture.phase = "hostTargeting";
      gesture.handover = null;
      gesture.returnPending = false;
      if (active === gesture) active = null;
      forgetRequests(gesture);
      return;
    }
    if (isFollowing(gesture) || gesture.phase === "targeting") {
      if (evidence.holder === "hand" && reached(gesture.edges.drag, evidence.frame)) {
        finish(gesture, "blocked");
      } else if (isFollowing(gesture) && aiming) {
        gesture.phase = "targeting";
        startHandover(gesture, now);
      }
    } else if (gesture.phase === "hostHeld" || gesture.phase === "hostTargeting" ||
        (gesture.phase === "released" && reached(gesture.edges.release, evidence.frame))) {
      if (evidence.holder === "gone") finish(gesture, "confirmed");
      else if (evidence.holder === "hand") finish(gesture, "refused");
      else if (evidence.holder === "root") {
        if (evidence.arrow || gesture.aimed) {
          gesture.phase = "hostTargeting";
          gesture.handover = null;
        } else if (gesture.phase === "released") {
          gesture.phase = "hostHeld";
          startHandover(gesture, now);
        }
      }
    }
  }

  function liftFor(gesture: Gesture, enabled: boolean, targeting: boolean, applied: boolean): number | undefined {
    if (!enabled || gesture.phase === "idle" || gesture.phase === "targeting" || gesture.phase === "hostTargeting") return 0;
    if (active !== gesture) {
      const waitingForHost = gesture.phase === "released" || gesture.phase === "hostHeld";
      return targeting && waitingForHost ? 0 : undefined;
    }
    const held = gesture.heldLift;
    if (!held) return 0;
    if (held.dirty || applied) {
      Object.assign(held, decideHeldLift({ ...held, targeting }));
      held.dirty = false;
    }
    const applies = held.mode === "peek" ? gesture.phase === "focused" : isFollowing(gesture);
    return heldLiftPx(applies, held.mode, held.lifted);
  }

  function draw(gesture: Gesture, frame: ExtensionFrame, base: Affine2D, lift: number | undefined): void {
    const { pose } = gesture;
    const hold = gesture.boundaryHold;
    if (hold && (hold.ack.failed || reached(hold.ack, highestAppliedFrame))) {
      gesture.boundaryHold = null;
      gesture.resume = startBlend(hold.pose ?? pose.last, drawNow);
      forgetEdge(gesture, "crossing");
    }
    if (gesture.returnPending) {
      startHandover(gesture, drawNow);
      gesture.returnPending = false;
    }
    if (gesture.handover) {
      if (drawHandover(pose, frame, base, gesture.handover, drawNow, lift, pose.raised && !gesture.arrowSeen)) return;
      gesture.handover = null;
    }
    if (gesture.phase === "idle" || gesture.phase === "confirmed" || gesture.phase === "refused" || gesture.phase === "blocked") {
      if (gesture.heldDrag) pose.last = base;
      else if (active !== gesture) drop(gesture);
      return;
    }
    if (gesture.phase === "focused" && gesture.focus === null) {
      if (lift && frame.query.visible(pose.id)) writePose(pose, frame, base, base, false, lift);
      else if (pose.lift) clearPose(pose, frame.overrides);
      pose.last = base;
      return;
    }
    if (gesture.phase === "hostHeld" || gesture.phase === "targeting") {
      pose.last = base;
      return;
    }
    const dragPose = isFollowing(gesture) && !gesture.boundaryHold ? gesture.dragPose : null;
    const pin = gesture.releasePin ?? gesture.boundaryHold?.pose;
    let next = (gesture.phase === "focused" ? gesture.focus?.pose : pin) ?? pose.last;
    if (dragPose) {
      next = translatePose(dragPose, gesture.finger.x, gesture.finger.y);
    }
    if (gesture.resume && (dragPose || gesture.phase === "focused")) {
      const progress = advanceBlend(gesture.resume, drawNow, RESUME_MS);
      next = interpolate(gesture.resume.from, next, progress);
      if (progress < 1) frame.requestRedraw();
      else gesture.resume = null;
    }
    if (!frame.query.visible(pose.id) || !writePose(pose, frame, base, next, !gesture.arrowSeen, lift ?? pose.lift)) return;
    if (dragPose || gesture.boundaryHold?.pose) gesture.dragPosePainted = true;
    if (pageLatProbe && gesture.firstLocalMs === undefined) {
      gesture.firstLocalMs = frame.now;
      const pressId = gesture.edges.press?.id;
      if (pressId !== undefined) pageLatProbe.localReaction(pressId, frame.now);
    }
  }

  const controller: ClientCardsController = {
    handCardFor(hitItem) {
      return lastDraw ? cardUnderHit(hitItem, lastDraw.query, holders)?.card ?? null : null;
    },
    activeCard() {
      return active?.pose.id ?? null;
    },
    wantsFocusAck() {
      return active?.phase === "focused" && active.focus !== null;
    },
    setHeld(hitItem, gameY, mode) {
      if (!active) return;
      if (hitItem === null) {
        if (!active.heldLift) return;
        active.heldLift = null;
      } else {
        if (!opts.raiseHeldCard?.()) return;
        const held = active.heldLift ??= {
          mode, fingerY: gameY, dragStartY: gameY, lifted: false, enteredPlayZone: false, dirty: true
        };
        held.mode = mode;
        held.fingerY = gameY;
        held.dirty = true;
      }
      session?.requestRedraw();
    },
    down(hitItem, gx, gy, t) {
      if (active || !lastDraw || hitItem === null) return;
      const { query, overrides } = lastDraw;
      let hit = cardUnderHit(hitItem, query, holders);
      if (!hit) {
        // The game's full-screen input item can cover the held card.
        for (const gesture of cards.values()) {
          if (gesture.phase !== "hostHeld") continue;
          if (hit) return;
          hit = { card: gesture.pose.id, holder: gesture.holder };
        }
      }
      if (!hit || !query.visible(hit.card)) return;
      const returning = cards.get(hit.card);
      if (returning) {
        if (returning.phase !== "idle" && returning.phase !== "focused" && returning.phase !== "refused" && returning.phase !== "blocked" &&
            returning.phase !== "hostHeld") return;
        if (Object.entries(returning.edges).some(([kind, ack]) =>
          kind !== "focus" && ack.id !== undefined && requests.has(ack.id))) return;
      }
      const base = hostPose(hit.card, query, overrides);
      if (base === null) return;
      if (returning) forgetEdge(returning, "focus");
      const point = { x: gx, y: gy };
      const prior = returning?.pose ?? reflow.take(hit.card);
      const heldDrag = returning?.heldDrag ?? (returning?.phase === "hostHeld" ? returning.edges.drag : undefined);
      const dragPose = heldDrag ? null : cardInHolder(hit.card, hit.holder, query);
      let focus = returning?.phase === "focused" ? returning.focus : null;
      if (!focus && dragPose) {
        const predicted = predictFocus(hit.holder, dragPose, lastDraw, opts.holderLift?.(hit.holder));
        if (predicted) focus = { pose: predicted };
      }
      const grabOrigin = prior?.last ?? base;
      active = {
        pose: prior ?? { id: hit.card, root: itemRoot(hit.card, query), last: base, lift: 0, base: null, raised: false },
        holder: hit.holder, phase: "focused", aimed: false, arrowSeen: false, down: point, finger: point,
        focus, dragPose, dragPosePainted: false,
        grabOffset: heldDrag ? { x: grabOrigin[4] - gx, y: grabOrigin[5] - gy } : null,
        edges: { press: {}, ...(focus && { focus: {} }) }, heldDrag, boundaryHold: null, handover: null, heldLift: null,
        resume: returning && focus ? startBlend(returning.pose.last, Math.max(drawNow, t)) : null,
        returnPending: prior !== undefined && focus === null
      };
      cards.set(hit.card, active);
      const geometry = geometryFor(query);
      if (geometry) {
        arrowVisible(query, geometry);
        reticleRects(query, geometry);
      }
      session?.requestRedraw();
    },
    move(gx, gy) {
      const gesture = active;
      if (!gesture || !lastDraw || gesture.phase === "blocked") return { ack: false };
      const { query } = lastDraw;
      const point = { x: gx, y: gy };
      const previous = gesture.finger;
      gesture.finger = point;
      const starting = gesture.phase === "focused";
      if (starting) {
        // The touch capture sends the press after its own slop. An earlier hover cannot start the host drag.
        if (gesture.edges.press?.id === undefined || (!gesture.dragPose && !gesture.grabOffset)) return { ack: false };
        if (Math.hypot(gx - gesture.down.x, gy - gesture.down.y) < DRAG_THRESHOLD_PX) return { ack: false };
        gesture.phase = "dragging";
        gesture.handover = null;
        gesture.returnPending = false;
        gesture.resume = null;
        forgetEdge(gesture, "focus");
        if (gesture.grabOffset) {
          const [a, b, c, d] = gesture.pose.last;
          gesture.dragPose = [a, b, c, d, gesture.grabOffset.x, gesture.grabOffset.y];
        }
        const drag: Ack = {};
        gesture.edges.drag = drag;
        const container = query.parent(gesture.holder);
        if (container !== null && containers.has(container)) {
          // Let the fan shift own cards whose tap focus is still pending.
          for (const other of cards.values()) {
            if (other !== gesture && other.phase === "focused" && query.parent(other.holder) === container) drop(other);
          }
          reflow.start(lastDraw, container, gesture.holder, holders, drag, cards);
        }
      }
      const geometry = geometryFor(query);
      let playCrossing = false;
      if (isFollowing(gesture) && !arrowVisible(query, geometry)) {
        const overPlay = gesture.phase === "overPlay";
        const threshold = playZoneThreshold(MIRROR_DESIGN_HEIGHT, gesture.down.y);
        const inside = gy < threshold + (overPlay ? HELD_LIFT_HYSTERESIS_PX : 0);
        playCrossing = overPlay !== inside;
        gesture.phase = inside ? "overPlay" : "dragging";
      }
      const crossing = playCrossing || crossedReticle(reticleRects(query, geometry), previous, point);
      if (crossing) {
        forgetEdge(gesture, "crossing");
        const ack = starting ? gesture.edges.drag! : {};
        const pose = !gesture.dragPosePainted && !gesture.grabOffset && gesture.dragPose
          ? translatePose(gesture.dragPose, point.x, point.y) : gesture.boundaryHold?.pose;
        gesture.boundaryHold = { ack, pose };
        if (!starting) gesture.edges.crossing = ack;
        gesture.resume = null;
      }
      if (isFollowing(gesture)) session?.requestRedraw();
      return { ack: starting || crossing };
    },
    up() {
      const gesture = active;
      if (!gesture) return;
      active = null;
      if (gesture.phase === "blocked" || gesture.phase === "focused") {
        const hover = gesture.edges.focus;
        if (gesture.phase === "focused" && (hover?.id === undefined || hover.failed)) finish(gesture, "idle");
      } else {
        if (!gesture.heldDrag && !gesture.dragPosePainted && gesture.dragPose) {
          // A release can arrive before the first draw at the finger.
          gesture.releasePin = gesture.boundaryHold?.pose ?? translatePose(gesture.dragPose, gesture.finger.x, gesture.finger.y);
        }
        gesture.phase = "released";
        gesture.handover = null;
        gesture.resume = null;
        gesture.boundaryHold = null;
        forgetEdge(gesture, "crossing");
        gesture.edges.release = {};
        releaseToSend = gesture;
      }
      session?.requestRedraw();
    },
    cancel() {
      if (!active) return;
      if (active.phase !== "blocked") finish(active, "idle");
      active = null;
      session?.requestRedraw();
    },
    sent(requestId, kind) {
      const gesture = kind === "release" ? releaseToSend : active;
      const ack = gesture?.edges[kind];
      if (!gesture || !ack || ack.id !== undefined) return;
      ack.id = requestId;
      if (kind !== "crossing" && kind !== "focus") ack.pictures = [];
      requests.set(requestId, { gesture, kind, ack });
      if (kind === "press" && gesture.firstLocalMs !== undefined) pageLatProbe?.localReaction(requestId, gesture.firstLocalMs);
      if (kind === "release") releaseToSend = null;
    },
    unsent(kind) {
      const gesture = kind === "release" ? releaseToSend : active;
      const ack = gesture?.edges[kind];
      if (!gesture || !ack || ack.id !== undefined) return;
      failEdge(gesture, kind, ack);
      session?.requestRedraw();
    },
    inputResult({ requestId, success, frame }) {
      if (requestId === undefined) return;
      const request = requests.get(requestId);
      if (!request) return;
      requests.delete(requestId);
      const { gesture, kind, ack } = request;
      const pictures = ack.pictures;
      delete ack.pictures;
      if (success === true && (kind !== "focus" || frame !== undefined)) {
        if (frame !== undefined) {
          ack.afterFrame = frame + settleFrames;
          const classifies = kind === "drag" && (isFollowing(gesture) || gesture.phase === "targeting") ||
            kind === "release" && gesture.phase === "released";
          if (classifies && pictures && lastDraw) {
            for (const picture of pictures) {
              if (reached(ack, picture.frame)) observe(gesture, picture, drawNow);
            }
          }
        }
      } else failEdge(gesture, kind, ack);
      session?.requestRedraw();
    }
  };

  const extension: RenderStreamExtension = {
    id: "couch.clientCards",
    wants: { fields: ["path"], groups: GROUPS },
    onSession(s) {
      reset();
      session = s;
    },
    onItemMeta(batch) {
      if (batch.form === "full") {
        cachedGeometry = null;
        for (const ids of groups.values()) ids.clear();
      }
      for (const item of batch.items) {
        for (const [group, ids] of groups) {
          const member = item.groups.includes(group);
          if ((ids === arrows || ids === reticles) && ids.has(item.id) !== member) cachedGeometry = null;
          if (member) ids.add(item.id);
          else ids.delete(item.id);
        }
      }
    },
    onItemsRemoved(ids) {
      for (const id of ids) {
        if (arrows.has(id) || reticles.has(id)) cachedGeometry = null;
        for (const entries of groups.values()) entries.delete(id);
        const gesture = cards.get(id);
        if (gesture) drop(gesture);
        if (lastDraw) reflow.remove(id, lastDraw.overrides);
      }
    },
    beforeDraw(frame) {
      lastDraw = frame;
      drawNow = Math.max(drawNow, frame.now);
      const applied = frame.seq !== null;
      const hostFrame = frame.seq === null ? undefined : opts.frameOfSeq(frame.seq);
      // Later applied sequences inherit the watermark even if their mapping is missing.
      if (hostFrame !== undefined) highestAppliedFrame = Math.max(highestAppliedFrame ?? hostFrame, hostFrame);
      const liftEnabled = opts.raiseHeldCard?.() === true;
      if (!liftEnabled && active) active.heldLift = null;
      const arrow = cards.size > 0 && (applied || active?.heldLift?.dirty === true) &&
        arrowVisible(frame.query, geometryFor(frame.query));
      dragReturn.beforeDraw(frame);
      for (const gesture of cards.values()) {
        const base = hostPose(gesture.pose.id, frame.query, frame.overrides);
        if (base === null || changedRoot(gesture.pose, frame)) {
          if (applied) drop(gesture);
          continue;
        }
        // Keep the card in host draw order through release and return once aiming appears.
        gesture.arrowSeen ||= arrow;
        // Queries can see one newer accepted transaction. At the applied watermark we use
        // that picture as evidence, so an outcome can start its blend one draw early.
        if (applied) {
          const picture = { frame: highestAppliedFrame, holder: handHolderPosition(gesture.holder, frame.query, containers, roots), arrow };
          for (const kind of PICTURE_EDGES) {
            const pictures = gesture.edges[kind]?.pictures;
            if (!pictures) continue;
            pictures.push(picture);
            if (pictures.length > MAX_PENDING_PICTURES) pictures.shift();
          }
          observe(gesture, picture, drawNow);
        }
        settleFocus(gesture, frame, base);
        draw(gesture, frame, base, liftFor(gesture, liftEnabled, arrow, applied));
      }
      reflow.beforeDraw(frame, highestAppliedFrame, drawNow, holders, cards);
      for (const { gesture, kind, ack } of requests.values()) {
        if (kind === "drag" && cards.get(gesture.pose.id) !== gesture && !reflow.needsAck(ack)) forgetEdge(gesture, kind);
      }
    },
    dispose() {
      stopRaiseHeldCard?.();
      reset();
      session = null;
    }
  };

  return { extension, controller, dragReturn: dragReturn.source };
}
