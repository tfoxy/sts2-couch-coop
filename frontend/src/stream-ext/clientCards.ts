import {
  invertAffine, mulAffine, queryEpoch, type Affine2D, type ExtensionFrame, type ExtensionSession, type ItemQuery, type Point,
  type Rect, type RenderStreamExtension
} from "@scenewire/render-stream-client";
import { playZoneThreshold } from "@spirectl/presentation/render";

import { pageLatProbe } from "@/mirror/latProbe";
import { decideHeldLift, heldLiftPx, type HeldMode } from "@/mirror/raise/heldLift";
import { MIRROR_DESIGN_HEIGHT, MIRROR_DESIGN_WIDTH } from "@/mirror/sceneIdentity";
import type { BrowserInputResultEnvelope } from "@/protocol/browserEnvelope";
import { cardInHolder, hostAtFocusHeight, hostFocused, predictFocus } from "@/stream-ext/clientCards/focus";
import { handIsDisabled, handRootFor } from "@/stream-ext/clientCards/handAvailability";
import { createHandReflow, type DragWatermark, type RaisedHandPickup } from "@/stream-ext/clientCards/handReflow";
import {
  advanceBlend, changedRoot, clearPose, drawHandover, hostCardPose, interpolate, itemRoot, startBlend, translatePose,
  writePose, type Blend, type CardPose, type Handover, type HolderOwnership
} from "@/stream-ext/clientCards/pose";
import { approachTarget, targetingHolderPose } from "@/stream-ext/clientCards/targetPose";
import {
  createDragReturnEvidence, handHolderPosition, handHolderUnderHit, HOST_SETTLE_FRAMES, type DragReturnSource, type HolderPosition
} from "@/stream-ext/dragReturn";
import {
  RS_GROUP_CREATURE_RETICLE, RS_GROUP_HAND_CONTAINER, RS_GROUP_HAND_HOLDER, RS_GROUP_HAND_ROOT, RS_GROUP_TARGETING_ARROW
} from "@/stream-ext/groups";
import type { HandTargets } from "@/stream-ext/handTargets";
import type { GateSource } from "@/stream-ext/settingGated";

export const RESUME_MS = 60;

const DRAG_THRESHOLD_PX = 8;
const MAX_PENDING_PICTURES = 64;
const TARGET_HANDOVER_PX = 4;
const TARGET_HANDOVER_SCALE = 0.01;
const GROUPS = [
  RS_GROUP_HAND_HOLDER, RS_GROUP_HAND_CONTAINER, RS_GROUP_HAND_ROOT, RS_GROUP_TARGETING_ARROW, RS_GROUP_CREATURE_RETICLE
] as const;

export type ClientCardsEdge = "focus" | "press" | "drag" | "crossing" | "release";

/** Uses drawn coordinates for motion and game Y for the play line. The caller reports which edges were sent. */
export interface ClientCardsController {
  handCardFor(hitItem: number): number | null;
  activeCard(): number | null;
  wantsFocusAck(): boolean;
  setHeld(hitItem: number | null, gameY: number, mode: HeldMode): void;
  down(hitItem: number | null, gx: number, gy: number, t: number, pressGameY?: number): void;
  move(gx: number, gy: number, t: number, gameY?: number): { ack: boolean };
  up(gx: number, gy: number, t: number): void;
  cancel(): void;
  sent(requestId: string, kind: ClientCardsEdge): void;
  unsent(kind: ClientCardsEdge): void;
  inputResult(reply: Pick<BrowserInputResultEnvelope, "requestId" | "success" | "frame">): void;
}

interface ClientCardsOptions {
  frameOfSeq(seq: number): number | undefined;
  hostSettleFrames?: number;
  handTargets?: HandTargets;
  ownership?: HolderOwnership;
  raisedHand?: RaisedHandPickup;
  raiseHeldCard?: GateSource["get"];
  subscribeRaiseHeldCard?: GateSource["subscribe"];
}

type Exit = "idle" | "confirmed" | "refused" | "blocked";
type PickupPhase = "dragging" | "overPlay" | "targeting";
type Phase = "focused" | PickupPhase | "released" | "hostHeld" | "hostTargeting" | Exit;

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

interface HeldLift {
  mode: HeldMode;
  lifted: boolean;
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

interface PlayLine {
  ack: Ack;
  noArrowFrame?: number;
  rejected?: boolean;
}

interface TargetGeometry {
  target: Affine2D;
  cardLocal: Affine2D;
  holderFromCard: Affine2D;
}

interface TargetPrediction extends TargetGeometry {
  from: Affine2D;
  startedAt: number;
  drawnHolder?: Affine2D;
  handedOver?: boolean;
  noArrowReleaseFrame?: number;
}

interface Gesture {
  pose: CardPose;
  holder: number;
  handRoot: number | null;
  phase: Phase;
  // The same input edges are sent even when the browser only draws focus.
  focusOnly: { inputPhase: "focused" | PickupPhase | "blocked" } | null;
  aimed: boolean;
  arrowSeen: boolean;
  down: Point;
  pressGameY: number;
  enteredPlayZone: boolean;
  finger: Point;
  fingerGameY: number;
  focus: FocusPrediction | null;
  grabOffset: Point | null;
  dragPose: Affine2D | null;
  dragPosePainted: boolean;
  edges: Partial<Record<ClientCardsEdge, Ack>>;
  heldDrag?: DragWatermark;
  boundaryHold: BoundaryHold | null;
  releasePin?: Affine2D;
  playLine?: PlayLine;
  targetPrediction?: TargetPrediction;
  releasedTarget?: TargetGeometry;
  targetReportChanged?: boolean;
  resume: (Blend & { fromPrediction?: boolean }) | null;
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

function isFollowing(phase: Phase): boolean {
  return phase === "dragging" || phase === "overPlay";
}

function pendingFocus(gesture: Gesture): FocusPrediction | null {
  return gesture.phase === "focused" || (gesture.phase === "released" && gesture.focusOnly) ? gesture.focus : null;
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

function targetingPosesClose(a: Affine2D, b: Affine2D): boolean {
  return Math.hypot(a[4] - b[4], a[5] - b[5]) <= TARGET_HANDOVER_PX &&
    Math.hypot(a[0] - b[0], a[1] - b[1]) <= TARGET_HANDOVER_SCALE &&
    Math.hypot(a[2] - b[2], a[3] - b[3]) <= TARGET_HANDOVER_SCALE;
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
  const { raisedHand, ownership } = opts;
  const reflow = createHandReflow(raisedHand && {
    enabled: raisedHand.enabled,
    setLocalDragging(dragging) {
      raisedHand.setLocalDragging(dragging);
      session?.requestRedraw();
    }
  }, ownership);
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
  const stopHandTargets = opts.handTargets?.onChange(() => {
    if (active?.phase !== "overPlay" || active.targetPrediction || active.playLine?.rejected || active.arrowSeen || !lastDraw) return;
    if (!hasSingleTarget(active, lastDraw.query)) return;
    active.targetReportChanged = true;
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

  function forgetAck(ack: Ack): void {
    if (ack.id !== undefined) requests.delete(ack.id);
    delete ack.pictures;
  }

  function forgetEdge(gesture: Gesture, kind: ClientCardsEdge): void {
    const ack = gesture.edges[kind];
    // Reticle samples replace the crossing edge while the play-line reply can still be pending.
    if (ack && ack !== gesture.playLine?.ack) forgetAck(ack);
    delete gesture.edges[kind];
  }

  function forgetPlayLine(gesture: Gesture): void {
    const ack = gesture.playLine?.ack;
    if (ack && ack !== gesture.edges.drag && ack !== gesture.edges.crossing) forgetAck(ack);
    delete gesture.playLine;
  }

  function forgetRequests(gesture: Gesture): void {
    forgetPlayLine(gesture);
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

  function returnToHost(gesture: Gesture, phase: Exit): void {
    gesture.phase = phase;
    gesture.returnPending = true;
    delete gesture.targetPrediction;
    delete gesture.releasedTarget;
    gesture.boundaryHold = null;
    gesture.resume = null;
    if (phase !== "confirmed" && gesture.edges.drag) reflow.returnToHand(gesture.edges.drag);
  }

  function finish(gesture: Gesture, phase: Exit): void {
    if (phase === "blocked" && gesture.focusOnly) gesture.focusOnly.inputPhase = "blocked";
    returnToHost(gesture, phase);
    forgetRequests(gesture);
  }

  function limitToFocus(gesture: Gesture, query: ItemQuery): void {
    if (!handIsDisabled(gesture.handRoot, query)) {
      if (gesture.focusOnly?.inputPhase === "focused") gesture.focusOnly = null;
      return;
    }
    if (gesture.focusOnly) return;
    if (gesture.heldDrag) {
      reflow.returnToHand(gesture.heldDrag);
      gesture.heldDrag = undefined;
    }
    const { phase } = gesture;
    if (phase === "focused") {
      gesture.focusOnly = { inputPhase: phase };
    } else if (phase === "dragging" || phase === "overPlay" || phase === "targeting") {
      gesture.focusOnly = { inputPhase: phase };
      gesture.focus = null;
      returnToHost(gesture, "blocked");
    } else if (phase === "released" || phase === "hostHeld" || phase === "hostTargeting") {
      finish(gesture, "refused");
    }
  }

  function failEdge(gesture: Gesture, kind: ClientCardsEdge, ack: Ack): void {
    if (kind === "press" || kind === "release") finish(gesture, gesture === active ? "blocked" : "refused");
    else ack.failed = true;
  }

  function startHandover(gesture: Gesture, now: number): void {
    gesture.handover = { lastDrawAt: now };
  }

  function settleFocus(gesture: Gesture, frame: ExtensionFrame, base: Affine2D): void {
    const focus = pendingFocus(gesture);
    if (!focus) return;
    if (gesture.focusOnly && gesture.handRoot !== null && frame.query.parent(gesture.holder) === gesture.handRoot) {
      // If the host picks up during the enable ease, let its pose follow the finger.
      gesture.focus = null;
      gesture.resume = null;
      forgetEdge(gesture, "focus");
      clearPose(gesture.pose, frame.overrides);
      return;
    }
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
    if (active !== gesture && gesture.phase === "focused") finish(gesture, "idle");
    else {
      forgetEdge(gesture, "focus");
      gesture.resume = null;
      if (gesture.pose.base) startHandover(gesture, drawNow);
    }
  }

  function hasSingleTarget(gesture: Gesture, query: ItemQuery): boolean {
    const instanceId = query.meta(gesture.holder)?.instanceId;
    return instanceId != null && opts.handTargets?.isSingleTarget(instanceId) === true;
  }

  function predictTarget(gesture: Gesture, query: ItemQuery, from: Affine2D, now: number): void {
    if (gesture.phase !== "overPlay" || !gesture.playLine || gesture.playLine.rejected ||
        gesture.targetPrediction || gesture.arrowSeen || !hasSingleTarget(gesture, query)) return;
    const cardLocal = cardInHolder(gesture.pose.id, gesture.holder, query);
    if (!cardLocal) return;

    const holderFromCard = invertAffine(cardLocal);
    const size = session?.presentation ?? [MIRROR_DESIGN_WIDTH, MIRROR_DESIGN_HEIGHT];
    gesture.targetPrediction = {
      from: mulAffine(from, holderFromCard), target: targetingHolderPose(size), cardLocal, holderFromCard, startedAt: now
    };
    gesture.boundaryHold = null;
    gesture.resume = null;
  }

  function resumeDrag(gesture: Gesture, now: number): void {
    delete gesture.targetPrediction;
    const { last, lift } = gesture.pose;
    gesture.resume = { ...startBlend(translatePose(last, 0, -lift), now), fromPrediction: true };
  }

  function observePlayLine(gesture: Gesture, { frame, holder, arrow }: Evidence): void {
    const line = gesture.playLine;
    if (!line || line.rejected || gesture.phase !== "overPlay" || gesture.arrowSeen ||
        holder !== "root" || arrow || frame === undefined || !reached(line.ack, frame)) return;
    if (line.noArrowFrame === undefined) line.noArrowFrame = frame;
    else if (frame > line.noArrowFrame) {
      line.rejected = true;
      if (gesture.targetPrediction) resumeDrag(gesture, drawNow);
    }
  }

  function observe(gesture: Gesture, evidence: Evidence, now: number): void {
    const aiming = evidence.holder === "root" && evidence.arrow;
    const { focusOnly } = gesture;
    const releaseSettled = reached(gesture.edges.release, evidence.frame);
    if (aiming && (isFollowing(gesture.phase) || gesture.phase === "released")) gesture.aimed = true;
    // A re-grab can still carry the prior release's evidence. Refusal at the line uses the current drag.
    if (gesture.targetPrediction && evidence.holder === "hand" && reached(gesture.edges.drag, evidence.frame)) {
      if (gesture.heldDrag) reflow.returnToHand(gesture.heldDrag);
      gesture.heldDrag = undefined;
      finish(gesture, gesture === active ? "blocked" : "refused");
      return;
    }
    if (gesture.heldDrag && (evidence.holder === "gone" ||
        evidence.holder === "hand" && (!gesture.targetPrediction || releaseSettled))) {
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
    if (focusOnly && (gesture.phase === "focused" || gesture.phase === "blocked")) {
      if (isFollowing(focusOnly.inputPhase) || focusOnly.inputPhase === "targeting") {
        if (evidence.holder === "hand" && reached(gesture.edges.drag, evidence.frame)) {
          focusOnly.inputPhase = "blocked";
          if (gesture.focus) gesture.focus.accepted = true;
          forgetRequests(gesture);
        } else if (aiming) {
          gesture.aimed = true;
          focusOnly.inputPhase = "targeting";
        }
      }
      return;
    }
    if (isFollowing(gesture.phase) || gesture.phase === "targeting") {
      if (evidence.holder === "hand" && reached(gesture.edges.drag, evidence.frame)) {
        finish(gesture, "blocked");
      } else if (isFollowing(gesture.phase) && aiming) {
        gesture.phase = "targeting";
        if (!gesture.targetPrediction) startHandover(gesture, now);
      }
    } else if (gesture.phase === "hostHeld" || gesture.phase === "hostTargeting" ||
        (gesture.phase === "released" && releaseSettled)) {
      if (gesture.targetPrediction && !releaseSettled) return;
      if (evidence.holder === "gone") finish(gesture, "confirmed");
      else if (evidence.holder === "hand") finish(gesture, "refused");
      else if (evidence.holder === "root") {
        if (evidence.arrow || gesture.aimed && !gesture.targetPrediction) {
          const releasedTarget = gesture.releasedTarget;
          if (evidence.arrow && releasedTarget) {
            gesture.targetPrediction = {
              ...releasedTarget, from: mulAffine(gesture.pose.last, releasedTarget.holderFromCard), startedAt: now
            };
            delete gesture.releasedTarget;
          }
          gesture.phase = "hostTargeting";
          gesture.handover = null;
        } else if (gesture.phase === "released" || (gesture.phase === "hostHeld" && gesture.targetPrediction)) {
          gesture.phase = "hostHeld";
          const prediction = gesture.targetPrediction;
          if (prediction) {
            // Keep easing through the first settled picture in case the arrow is still on its way.
            const { frame } = evidence;
            if (frame === undefined) return;
            if (prediction.noArrowReleaseFrame === undefined) {
              prediction.noArrowReleaseFrame = frame;
              return;
            }
            if (frame <= prediction.noArrowReleaseFrame) return;
            const { target, cardLocal, holderFromCard } = prediction;
            // An arrow can still arrive while the host is taking over the held card.
            gesture.releasedTarget = { target, cardLocal, holderFromCard };
            delete gesture.targetPrediction;
            gesture.aimed = false;
          }
          if (!focusOnly) startHandover(gesture, now);
        }
      }
    }
  }

  function liftFor(gesture: Gesture, enabled: boolean, targeting: boolean, applied: boolean): number | undefined {
    if (!enabled || gesture.phase === "idle" || gesture.phase === "targeting" || gesture.phase === "hostTargeting") return 0;
    if (active !== gesture) {
      const waitingForHost = gesture.phase === "released" || gesture.phase === "hostHeld";
      return gesture.targetPrediction || targeting && waitingForHost ? 0 : undefined;
    }
    const held = gesture.heldLift;
    if (!held) return 0;
    if (held.dirty || applied) {
      held.lifted = decideHeldLift({
        ...held, targeting, fingerY: gesture.fingerGameY,
        dragStartY: gesture.pressGameY, enteredPlayZone: gesture.enteredPlayZone
      }, 0).lifted;
      held.dirty = false;
    }
    const applies = held.mode === "peek" ? gesture.phase === "focused" : isFollowing(gesture.phase);
    return gesture.targetPrediction ? 0 : heldLiftPx(applies, held.mode, held.lifted);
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
      if (!gesture.focusOnly || pose.entry) startHandover(gesture, drawNow);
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
    const focus = pendingFocus(gesture);
    if (gesture.focusOnly && gesture.phase !== "focused" && !focus) {
      // A pickup during the enable ease still has release evidence. Use the host pose while it settles.
      clearPose(pose, frame.overrides);
      pose.last = base;
      return;
    }
    if (gesture.phase === "focused" && gesture.focus === null) {
      if (lift && frame.query.visible(pose.id)) writePose(pose, frame, base, base, false, lift);
      else if (pose.lift) clearPose(pose, frame.overrides);
      pose.last = base;
      return;
    }
    const prediction = gesture.targetPrediction;
    let next: Affine2D;
    let paintsDrag: boolean;
    let drawnHolder: Affine2D | undefined;
    if (prediction) {
      if (prediction.handedOver) {
        pose.last = base;
        return;
      }
      const holder = approachTarget(prediction.from, prediction.target, drawNow - prediction.startedAt);
      if (gesture.phase === "targeting" || gesture.phase === "hostTargeting") {
        // The first arrow picture can still have the host holder well short of the centre.
        const host = mulAffine(base, prediction.holderFromCard);
        if (prediction.drawnHolder && targetingPosesClose(host, prediction.drawnHolder) ||
            targetingPosesClose(host, holder) ||
            targetingPosesClose(host, prediction.target) && targetingPosesClose(holder, prediction.target)) {
          clearPose(pose, frame.overrides);
          pose.last = base;
          prediction.handedOver = true;
          return;
        }
      }
      next = mulAffine(holder, prediction.cardLocal);
      drawnHolder = holder;
      paintsDrag = true;
      frame.requestRedraw();
    } else {
      if (gesture.phase === "hostHeld" || gesture.phase === "targeting") {
        pose.last = base;
        return;
      }
      const dragPose = isFollowing(gesture.phase) && !gesture.boundaryHold ? gesture.dragPose : null;
      const pin = gesture.releasePin ?? gesture.boundaryHold?.pose;
      next = focus?.pose ?? pin ?? pose.last;
      if (dragPose) next = translatePose(dragPose, gesture.finger.x, gesture.finger.y);
      if (gesture.resume && (dragPose || gesture.phase === "focused")) {
        const progress = advanceBlend(gesture.resume, drawNow, RESUME_MS);
        const from = gesture.resume.fromPrediction ? translatePose(gesture.resume.from, 0, lift ?? 0) : gesture.resume.from;
        next = interpolate(from, next, progress);
        if (progress < 1) frame.requestRedraw();
        else gesture.resume = null;
      }
      paintsDrag = !!(dragPose || gesture.boundaryHold?.pose);
    }
    if (!frame.query.visible(pose.id)) return;
    if (prediction && drawnHolder) prediction.drawnHolder = drawnHolder;
    if (!writePose(pose, frame, base, next, !gesture.arrowSeen, lift ?? pose.lift)) return;
    if (paintsDrag) gesture.dragPosePainted = true;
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
      return active !== null && (active.focusOnly?.inputPhase ?? active.phase) === "focused" && active.focus !== null;
    },
    setHeld(hitItem, _gameY, mode) {
      if (!active) return;
      if (hitItem === null) {
        if (!active.heldLift) return;
        active.heldLift = null;
      } else {
        if (!opts.raiseHeldCard?.()) return;
        const held = active.heldLift ??= {
          mode, lifted: false, dirty: true
        };
        held.mode = mode;
        held.dirty = true;
      }
      session?.requestRedraw();
    },
    down(hitItem, gx, gy, t, pressGameY = gy) {
      if (active || !lastDraw || hitItem === null) return;
      const { query } = lastDraw;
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
      const base = hostCardPose(hit.card, hit.holder, lastDraw, ownership);
      if (base === null) return;
      const handRoot = handRootFor(hit.holder, query, roots) ?? returning?.handRoot ?? null;
      const disabled = handIsDisabled(handRoot, query);
      if (returning) forgetEdge(returning, "focus");
      const point = { x: gx, y: gy };
      const prior = returning?.pose ?? reflow.take(hit.card);
      const heldDrag = returning?.heldDrag ?? (returning?.phase === "hostHeld" ? returning.edges.drag : undefined);
      if (heldDrag && disabled) reflow.returnToHand(heldDrag);
      const dragPose = heldDrag ? null : cardInHolder(hit.card, hit.holder, query);
      let focus = returning?.phase === "focused" ? returning.focus : null;
      if (!focus && dragPose) {
        const handDrop = disabled && handRoot !== null ? query.displayedTransform?.(handRoot)?.[5] ?? 0 : 0;
        const predicted = predictFocus(hit.holder, dragPose, lastDraw, handDrop);
        if (predicted) focus = { pose: predicted };
      }
      const grabOrigin = prior?.last ?? base;
      active = {
        pose: prior ?? {
          id: hit.card, holder: hit.holder, root: itemRoot(hit.card, query),
          last: base, lift: 0, base: null, raised: false, ownership
        },
        holder: hit.holder, handRoot, phase: "focused", focusOnly: disabled ? { inputPhase: "focused" } : null,
        aimed: false, arrowSeen: false, down: point, finger: point,
        pressGameY, enteredPlayZone: false, fingerGameY: pressGameY,
        focus, dragPose, dragPosePainted: false,
        grabOffset: heldDrag ? { x: grabOrigin[4] - gx, y: grabOrigin[5] - gy } : null,
        edges: { press: {}, ...(focus && { focus: {} }) }, heldDrag,
        boundaryHold: null, handover: null, heldLift: null,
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
    move(gx, gy, t, gameY = gy) {
      const gesture = active;
      if (!gesture || !lastDraw) return { ack: false };
      const { focusOnly } = gesture;
      const inputPhase = focusOnly?.inputPhase ?? gesture.phase;
      if (inputPhase === "blocked") return { ack: false };
      const { query } = lastDraw;
      const point = { x: gx, y: gy };
      const previous = gesture.finger;
      gesture.finger = point;
      gesture.fingerGameY = gameY;
      const starting = inputPhase === "focused";
      if (starting) {
        // The touch capture sends the press after its own slop. An earlier hover cannot start the host drag.
        if (gesture.edges.press?.id === undefined || (!gesture.dragPose && !gesture.grabOffset)) return { ack: false };
        if (Math.hypot(gx - gesture.down.x, gy - gesture.down.y) < DRAG_THRESHOLD_PX) return { ack: false };
        const drag: Ack = {};
        gesture.edges.drag = drag;
        if (focusOnly) {
          focusOnly.inputPhase = "dragging";
        } else {
          gesture.phase = "dragging";
          gesture.handover = null;
          gesture.returnPending = false;
          gesture.resume = null;
          forgetEdge(gesture, "focus");
          if (gesture.grabOffset) {
            const [a, b, c, d] = gesture.pose.last;
            gesture.dragPose = [a, b, c, d, gesture.grabOffset.x, gesture.grabOffset.y];
          }
          const container = query.parent(gesture.holder);
          if (container !== null && containers.has(container)) {
            // Let the fan shift own cards whose tap focus is still pending.
            for (const other of cards.values()) {
              if (other !== gesture && other.phase === "focused" && query.parent(other.holder) === container) drop(other);
            }
            reflow.start(lastDraw, container, gesture.holder, holders, drag, cards);
          }
        }
      }
      const geometry = geometryFor(query);
      let playCrossing = false;
      if (starting || isFollowing(inputPhase)) {
        const inside = gameY < playZoneThreshold(MIRROR_DESIGN_HEIGHT, gesture.pressGameY);
        gesture.enteredPlayZone ||= inside;
        if (gesture.heldLift) gesture.heldLift.dirty = true;
        if (!arrowVisible(query, geometry)) {
          playCrossing = (inputPhase === "overPlay") !== inside;
          const next = inside ? "overPlay" : "dragging";
          if (focusOnly) focusOnly.inputPhase = next;
          else gesture.phase = next;
        }
      }
      const crossing = playCrossing || crossedReticle(reticleRects(query, geometry), previous, point);
      if (crossing) {
        forgetEdge(gesture, "crossing");
        const ack = starting ? gesture.edges.drag! : {};
        if (!starting) gesture.edges.crossing = ack;
        if (focusOnly) return { ack: true };
        const pose = !gesture.dragPosePainted && !gesture.grabOffset && gesture.dragPose
          ? translatePose(gesture.dragPose, point.x, point.y) : gesture.boundaryHold?.pose;
        if (opts.handTargets && playCrossing && gesture.phase === "overPlay") {
          gesture.playLine = { ack };
          predictTarget(gesture, query, pose ?? gesture.pose.last, Math.max(drawNow, t));
        } else if (playCrossing) {
          forgetPlayLine(gesture);
        }
        if (playCrossing && gesture.phase === "dragging" && gesture.targetPrediction && !gesture.arrowSeen) {
          resumeDrag(gesture, Math.max(drawNow, t));
        } else if (!gesture.targetPrediction) {
          gesture.boundaryHold = { ack, pose };
          gesture.resume = null;
        }
      }
      if (isFollowing(gesture.phase)) session?.requestRedraw();
      return { ack: starting || crossing };
    },
    up() {
      const gesture = active;
      if (!gesture) return;
      active = null;
      const inputPhase = gesture.focusOnly?.inputPhase ?? gesture.phase;
      if (inputPhase === "blocked" || inputPhase === "focused") {
        const hover = gesture.edges.focus;
        if (gesture.phase === "focused" && (hover?.id === undefined || hover.failed)) finish(gesture, "idle");
      } else {
        if (!gesture.focusOnly && !gesture.heldDrag && !gesture.dragPosePainted && gesture.dragPose) {
          // A release can arrive before the first draw at the finger.
          gesture.releasePin = gesture.boundaryHold?.pose ?? translatePose(gesture.dragPose, gesture.finger.x, gesture.finger.y);
        }
        gesture.phase = "released";
        if (!gesture.focusOnly) gesture.handover = null;
        gesture.resume = null;
        gesture.boundaryHold = null;
        forgetPlayLine(gesture);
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
      if (kind !== "focus" && (kind !== "crossing" || ack === gesture.playLine?.ack)) ack.pictures = [];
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
      const redraw = kind !== "crossing" || gesture.edges.crossing === ack;
      const prediction = gesture.targetPrediction;
      const pictures = ack.pictures;
      delete ack.pictures;
      if (success === true && (kind !== "focus" || frame !== undefined)) {
        if (frame !== undefined) {
          ack.afterFrame = frame + settleFrames;
          const inputPhase = gesture.focusOnly?.inputPhase ?? gesture.phase;
          const classifies = kind === "drag" && (isFollowing(inputPhase) || inputPhase === "targeting") ||
            kind === "release" && gesture.phase === "released";
          const predictsDrag = kind === "drag" && gesture.targetPrediction !== undefined;
          const playLine = ack === gesture.playLine?.ack;
          if ((classifies || predictsDrag || playLine) && pictures && lastDraw) {
            for (const picture of pictures) {
              if ((classifies || predictsDrag && picture.holder === "hand") && reached(ack, picture.frame)) {
                observe(gesture, picture, drawNow);
              }
              if (playLine) observePlayLine(gesture, picture);
            }
          }
        }
      } else failEdge(gesture, kind, ack);
      if (redraw || prediction !== gesture.targetPrediction) session?.requestRedraw();
    }
  };

  const extension: RenderStreamExtension = {
    id: "couch.clientCards",
    wants: { fields: ["path", "instance_id"], groups: GROUPS },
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
      const arrow = cards.size > 0 && (applied || !active?.focusOnly && active?.heldLift?.dirty === true) &&
        arrowVisible(frame.query, geometryFor(frame.query));
      dragReturn.beforeDraw(frame);
      for (const gesture of cards.values()) {
        const { pose, holder } = gesture;
        const base = hostCardPose(pose.id, holder, frame, ownership);
        if (base === null || changedRoot(pose, frame)) {
          if (applied) drop(gesture);
          continue;
        }
        limitToFocus(gesture, frame.query);
        // Keep the card in host draw order through release and return once aiming appears.
        gesture.arrowSeen ||= arrow;
        // Queries can see one newer accepted transaction. At the applied watermark we use
        // that picture as evidence, so an outcome can start its blend one draw early.
        if (applied) {
          const picture = { frame: highestAppliedFrame, holder: handHolderPosition(gesture.holder, frame.query, containers, roots), arrow };
          const { press, drag, release } = gesture.edges;
          const playLine = gesture.playLine?.ack;
          for (const ack of [press, drag, release, playLine === drag ? undefined : playLine]) {
            const pictures = ack?.pictures;
            if (!pictures) continue;
            pictures.push(picture);
            if (pictures.length > MAX_PENDING_PICTURES) pictures.shift();
          }
          observe(gesture, picture, drawNow);
          observePlayLine(gesture, picture);
        }
        if (gesture.targetReportChanged) {
          gesture.targetReportChanged = false;
          predictTarget(gesture, frame.query, gesture.pose.last, drawNow);
        }
        const detachedPin = pose.entry?.id === holder && frame.query.parent(pose.id) !== holder ? pose.last : null;
        settleFocus(gesture, frame, base);
        draw(gesture, frame, base, liftFor(gesture, liftEnabled && !gesture.focusOnly, arrow, applied));
        // A play can remove the holder while the gesture is retaining its last pose.
        if (detachedPin && pose.entry?.id === holder) {
          writePose(pose, frame, base, detachedPin, pose.raised, pose.lift);
        }
      }
      reflow.beforeDraw(frame, highestAppliedFrame, drawNow, holders, cards);
      for (const { gesture, kind, ack } of requests.values()) {
        if (kind === "drag" && cards.get(gesture.pose.id) !== gesture && !reflow.needsAck(ack)) forgetEdge(gesture, kind);
      }
    },
    dispose() {
      stopRaiseHeldCard?.();
      stopHandTargets?.();
      reset();
      session = null;
    }
  };

  return { extension, controller, dragReturn: dragReturn.source };
}
