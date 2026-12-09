import type { EagerScroll } from "@/mirror/eagerScroll";
import {
  isSqueezeAffine,
  mapPointerToGame,
  nearMissApplies,
  pushOutOfNearMiss,
  pushOutOfSqueezeMiss,
  resetNearMissMemory,
  type FieldAffine
} from "@/mirror/pointerMap";
import { clamp01, nowMs } from "@/mirror/pureHelpers";
import {
  deferRaisePoint,
  pointInPlacedRect,
  settleDeferredRaisePoint,
  type RaiseInputStamp,
  type RaisedHandVisualClaim,
} from "@/mirror/raiseInverse";
import type { InteractiveRect, MirrorRenderer } from "@/mirror/renderer/contracts";
import { MIRROR_DESIGN_HEIGHT, MIRROR_DESIGN_WIDTH } from "@/mirror/sceneTree";
import { claimViewScaleStamp, remapViewScaleInverse, type ViewScaleInputStamp } from "@/mirror/viewScaleInverse";

// Touch movement (in DESIGN px) past which a single-finger gesture becomes a DRAG (the deferred press fires and
// the move stream replays as drag-motion, so card drag-and-drop is preserved). Below it, a down→up is a TAP.
const DRAG_THRESHOLD_DESIGN = 8;
// …but a finger's accidental travel is a PHYSICAL quantity, and 8 design px is ~1.6 CSS px on a portrait phone
// (the stage paints 1920 design px across ~390 CSS px): most border taps and fast double-taps rolled past it and
// were reclassified as drags — a press+release pair at the press point, i.e. a full commit that bypassed every
// tap-side guard (confirm tap included). The TOUCH classifier therefore floors the threshold at this much REAL
// on-screen travel (≈ Android's 8dp touch slop), converted through the stage scale per gesture; on a desktop-sized
// stage the design constant still governs (10 CSS px ≈ 11 design px there). Mouse paths keep the design constant
// (a cursor has no contact patch).
const TOUCH_TAP_SLOP_CSS_PX = 10;

// A WIDENED-stage hover flush within this many viewport px (euclidean) AND this many ms of the last FRESH
// elementsFromPoint probe replays that probe's field affine with pure math instead of re-probing — see
// hoverCoord. Measured live: 341ms of elementsFromPoint over an 18.9s combat trace, driven by hover flushes at up
// to one per rAF (~60/s) while the mouse moves on a widened (>16:9) stage — 16:9 already probes zero times
// (mapPointerToGame's own short-circuit), so this bound never engages there. A milder, self-correcting version of
// the existing gesture freeze (frozenAffine), which holds a SINGLE probe for an entire held drag; this holds one
// for at most HOVER_REPROBE_MS / HOVER_REPROBE_PX of plain mouse travel, so a hover can't drift far from what a
// fresh probe would say before the next flush (or any press/release/wheel/tap/peek, which all resolve fresh and
// refresh the memo for free — see resolveSent) corrects it.
// WIDENED (24/120 → 64/250). A phone trace
// of a map scroll showed `elementsFromPoint` from plain hover flushes alone costing tens of ms. The memo only ever
// covers a PLAIN MOVE: every press / release / wheel / tap / peek resolves FRESH (see resolveSent) and refreshes
// the memo, so a widened bound can never carry a stale field into a gesture — the worst case is a hover that keeps
// the previous painter's field for another 40px of drift, which is a HIGHLIGHT landing on the neighbouring rect
// for a frame, not a mis-sent click. 16:9 never probes at all (mapPointerToGame short-circuits).
const HOVER_REPROBE_PX = 64;
const HOVER_REPROBE_MS = 250;

export function createPointerCoordinates({
  stage,
  designWidth,
  interactiveRects,
  probes,
  viewScaleInputStamps,
  eagerScroll,
  raiseInputStamps
}: {
  stage: Pick<HTMLElement, "getBoundingClientRect">;
  designWidth: () => number;
  interactiveRects?: () => InteractiveRect[];
  probes: Pick<MirrorRenderer, "spreadPainterAt" | "raisedHandVisualClaimAt">;
  viewScaleInputStamps?: () => ViewScaleInputStamp[];
  eagerScroll?: Pick<EagerScroll, "compensate">;
  raiseInputStamps?: () => RaiseInputStamp[];
}) {
  // While a gesture (a held mouse button / a classified touch drag) is underway, the field AFFINE is FROZEN to the
  // value resolved at the press: drag-motion hovers then replay `a·designX + b` with pure math so a drag never
  // re-probes the DOM and the dragged content can't drag the cursor's own map away. Null = no gesture.
  let frozenAffine: FieldAffine | null = null;
  // Was the press point SQUEEZE-resolved? Frozen alongside the affine because the affine alone cannot say:
  // a drag begun on a proportional CARD deliberately freezes the whole-world squeeze field too (so the world spreads
  // under the finger), and there the squeeze IS the right answer — the pointer is on real content. Only a press the
  // map could not anchor to a specific painter (dead stage space, or the oversized parallax backdrop) is
  // "unanchored", and only that one needs the rendered-box gate on its replayed frames.
  let frozenSqueezed = false;
  // The OTHER half of the same freeze. The field affine alone did NOT freeze the whole mapping: every
  // drag-motion frame still re-tested the LIVE view-scale registry (applyViewScaleInverse), so a stamp whose
  // ScaledBox the drag crossed took over mid-gesture and stepped the sent X by (1−1/k)·(distance from the stamp's
  // pivot) in ONE frame — a jump of tens of design px while dragging across a combat
  // board. The claim is now decided ONCE, at the press, and replayed:
  //   null            no gesture is frozen (fresh resolves consult the live registry, as always)
  //   []              the press was claimed by NO stamp ⇒ this gesture never remaps — the case that covers every
  //                   targeting drag (a hand card is never view-scaled), and the one that kills the jump
  //   [stamp]         the press landed on ONE enlarged item ⇒ that stamp alone may claim points for the rest of the
  //                   gesture. It is a normal stamp, so remapViewScaleInverse still applies its OWN renderedBox
  //                   guard + neighbour exemption: dragging OFF the item leaves the map as identity rather than
  //                   dragging the item's contraction across the whole stage (a map-point press → quill stroke).
  // The RELEASE resolves FRESH (designCoord), so a drop still hits an enlarged item's true box exactly.
  let frozenViewScaleStamps: readonly ViewScaleInputStamp[] | null = null;
  const NO_VIEW_SCALE_STAMPS: readonly ViewScaleInputStamp[] = [];
  // The SAME freeze for readable-hand mode, but as a CONSTANT OFFSET, not a frozen stamp. A press on a raised
  // card measures how far the raise inverse moved its point (the lift, plus any clamp slide) and every drag-motion
  // frame applies exactly that. The earlier design froze the claimed STAMP and re-tested its drawn box per frame
  // (claimRaiseStamp → identity the moment the finger left the box) — which stepped the sent Y by the whole lift
  // mid-drag, and that step flipped the play-zone card lift at frame rate: the reported "grabbed card flickers /
  // disappears". A constant offset keeps the sent point an affine function of the finger for the entire gesture —
  // continuous by construction. Null = the press was not on a raised surface (identity; the common case).
  let frozenRaiseOffset: { x: number; y: number } | null = null;
  // Where the finger was when that offset was frozen, in the same (post-field, post-eager) space every drag-motion
  // frame measures. Null whenever `frozenRaiseOffset` is.
  let frozenRaisePress: { x: number; y: number } | null = null;
  // The deepest Y the offset path may send — the same floor the fresh inverse clamps to (raiseInverse's MAX_GAME_Y):
  // the game's hit test reads the viewport's last rows as nothing, and a drag deep into the revealed band would
  // otherwise carry the +lift offset past them.
  const RAISE_DRAG_MAX_Y = MIRROR_DESIGN_HEIGHT - 2;

  // RAISE-FADE (F-arrow). How far the finger may travel from the press before the frozen raise correction has
  // faded to nothing, in design px.
  //
  // THE BUG IT FIXES. The correction above is a CONSTANT for the whole gesture, and that was deliberate — a
  // per-frame containment re-test stepped the sent Y by a whole lift mid-drag and flickered the held card. But a
  // constant is only right where it was measured. Press an UNFOCUSED (therefore raised) hand card and drag it up to
  // target: the game reparents the card and lowers the hand, so after the first few frames there is no raise
  // anywhere on screen — yet every frame keeps going out 119px BELOW the finger, for the length of the drag. The
  // game draws the targeting arrow at the coordinate it is sent, so the arrow trails the finger by a constant
  // 119px. That is the reported "the arrow doesn't follow my finger".
  //
  // Observed live, pressing the middle card with no prior
  // hover: stamps [-119 x 9], pointer design y 361, sent y 480 — err +119 held flat over ten drag samples out to
  // 700px of travel. The SAME gesture after a 700ms hover (which focuses the card, so the game has already pulled
  // it up and its stamp dy is 0) sent y 361 — err 0. A mouse user usually hovers before pressing, which is why this
  // is easy to miss; a finger never does.
  //
  // WHY A TRAVEL RAMP AND NOT "zero it when the hand lowers". Zeroing on the lift is the more direct truth, but the
  // lift is a LOGICAL flag that flips in one frame while the cards slide down over ~140ms — so keying on it
  // reintroduces exactly the one-frame step the constant offset was introduced to remove. Travel is continuous by
  // construction, needs nothing from the renderer, and is correct in both directions: at the press point the
  // correction is still exact (so a tap, which travels ~0, is byte-identical to before this existed), and once the
  // finger is clearly off the hand there is no raised surface under it to correct for anyway.
  //
  // 200px is about two thirds of a raised card's height: a real drag leaves the hand well before then, and a jitter
  // or a short reposition inside the fan keeps essentially the full correction.
  const RAISE_DRAG_FADE_PX = 200;

  /**
   * How much of the frozen raise correction still applies, given how far the finger has travelled from the press.
   * 1 at the press, 0 at RAISE_DRAG_FADE_PX and beyond, linear in between — continuous everywhere, which is the
   * property that matters (see RAISE_DRAG_FADE_PX).
   */
  function raiseFadeWeight(x: number, y: number): number {
    if (frozenRaisePress === null) {
      return 1;
    }
    const travel = Math.hypot(x - frozenRaisePress.x, y - frozenRaisePress.y);
    const w = 1 - travel / RAISE_DRAG_FADE_PX;
    return w < 0 ? 0 : w > 1 ? 1 : w;
  }

  // The last FRESH widened-stage probe (see HOVER_REPROBE_PX/MS): a later PLAIN hover within bounds of it replays
  // its field affine with pure math (memoizedHoverCoord) instead of re-probing. `designWidth` is the design width
  // the probe was taken under — re-checked live so a design-box change WITHOUT a window resize event (the
  // stretch-toggle / frame-only ResizeObserver — see MirrorView's `design` computed) can't apply a stale-width
  // affine. Cleared alongside the cached stage rect (see invalidateRect) and updated by every FRESH resolve
  // (hover, press, release, wheel, tap, peek — see resolveSent), not just a hover's own. Null = no probe yet, or
  // invalidated. Distinct from frozenAffine: that one is exact/unbounded for an entire held gesture; this is an
  // opportunistic, short staleness bound for plain (non-gesture) hover only.
  let hoverProbe: { clientX: number; clientY: number; at: number; affine: FieldAffine; designWidth: number } | null =
    null;

  // The stage's rendered (scaled) rect, CACHED. getBoundingClientRect forces a synchronous layout; during a
  // drag/scroll the reconciler dirties layout every frame, so reading it per hover frame caused a forced
  // re-layout each frame. The rect only changes on window resize / page scroll / fullscreen (all of which the
  // ResizeObserver-driven scale also follows), so we cache it and invalidate on those events instead.
  let cachedRect: DOMRect | null = null;
  // The design width the cached rect was measured under. A stretch toggle changes the design box AND the
  // letterbox scale with no window event at all, so the cache SELF-HEALS on that change even if a caller forgets the
  // explicit seam below (the same self-invalidation the hover-probe memo already carries).
  let cachedRectDesignWidth = 0;
  const stageRect = (): DOMRect => {
    const dw = designWidth();
    if (cachedRect === null || cachedRectDesignWidth !== dw) {
      cachedRect = stage.getBoundingClientRect();
      cachedRectDesignWidth = dw;
    }
    return cachedRect;
  };
  const invalidateRect = (): void => {
    cachedRect = null;
    hoverProbe = null; // the rect it was taken against is gone — the next hover must re-probe
  };

  // Un-map a RESOLVED game point off an enlarged view-scale item's halo onto its true hit box — the web
  // twin of native's InputRouter.ToDesign → ViewScaler.InverseRemap, applied ONCE per resolved point (hover/press/
  // drag/release) so every downstream stage (the send + the gesture state) sees the corrected point. Only points
  // inside a stamp's ScaledBox change; outside every ScaledBox (or with the feature off / no view-scale screen up)
  // it is identity — byte-identical to before. The registry is read FRESH each call (a live read of the renderer's
  // per-drain cache), so it always reflects the latest drain.
  //
  // `rawDesignX` is the pointer's WIDENED-DESIGN x (pre-map, pre-near-miss). Handed to the false-halo guard so a
  // stamp can only claim the point when the pointer really was over its ON-STAGE box (see viewScaleInverse). The raw
  // Y is simply the incoming `coordY`: Y is never spread (design Y === game Y at every stage width) and the near-miss
  // pass only ever moves X, so the pre-inverse coordY IS the raw design Y. Omitted (or the gate off) ⇒ no guard ⇒
  // byte-identical to the pre-guard path.
  // `frozen` replaces the LIVE registry with the gesture's frozen claim (see frozenViewScaleStamps): a held
  // drag never re-tests stamps it did not press on.
  function applyViewScaleInverse(
    coordX: number,
    coordY: number,
    rawDesignX?: number,
    frozen?: readonly ViewScaleInputStamp[] | null
  ): { coordX: number; coordY: number } {
    if (!viewScaleInputStamps) {
      return { coordX, coordY };
    }
    const stamps = frozen ?? viewScaleInputStamps();
    if (stamps.length === 0) {
      return { coordX, coordY };
    }
    const raw = rawDesignX !== undefined ? { x: rawDesignX, y: coordY } : undefined;
    const r = remapViewScaleInverse(coordX, coordY, stamps, true, raw);
    return { coordX: r.x, coordY: r.y };
  }

  // READABLE-HAND MODE inverse: map a point that landed on a cosmetically RAISED surface back down to the
  // coordinate the game actually has there. Applied AFTER the view-scale inverse (the two never overlap — one is a
  // combat hand / creature-HUD shift, the other a reward/shop enlargement — but this stays the last word on Y,
  // matching where the visual offset itself is applied). `frozen` replaces the live list with the gesture's claim.
  function applyRaiseInverse(
    coordX: number,
    coordY: number,
    rawDesignX?: number,
    frozen?: readonly RaiseInputStamp[] | null,
    visualClaim?: RaisedHandVisualClaim | null,
  ): {
    coordX: number;
    coordY: number;
    deferred: ReturnType<typeof deferRaisePoint> | null;
    stamps: readonly RaiseInputStamp[];
  } {
    if (!raiseInputStamps) {
      return { coordX, coordY, deferred: null, stamps: [] };
    }
    const stamps = frozen ?? raiseInputStamps();
    if (stamps.length === 0) {
      return { coordX, coordY, deferred: null, stamps };
    }
    // Y is never spread, so the pre-inverse coordY IS the raw design Y (same argument as applyViewScaleInverse).
    // The per-pixel inverse maps the drawn surface back to its game-space placement; the same path serves hand
    // cards and creature HUDs.
    const raw = rawDesignX !== undefined ? { x: rawDesignX, y: coordY } : undefined;
    const r = deferRaisePoint(coordX, coordY, stamps, raw, visualClaim);
    return {
      coordX: r.x,
      coordY: r.y,
      deferred: r,
      stamps,
    };
  }

  function settleRaiseAfterCanonicalX(
    coordX: number,
    raised: ReturnType<typeof applyRaiseInverse>,
    visualClaim?: RaisedHandVisualClaim | null,
  ): { coordX: number; coordY: number } {
    if (raised.deferred === null) return { coordX, coordY: raised.coordY };
    const settled = settleDeferredRaisePoint(coordX, raised.coordY, raised.deferred, raised.stamps, visualClaim);
    return { coordX: settled.x, coordY: settled.y };
  }

  // Which stamp (if any) owns a freshly-resolved point — the claim a press FREEZES for its whole gesture.
  // Same registry, same false-halo guard the remap itself applies, so freezing the claim can never select a stamp the
  // live path would have refused. Returns null when the feature/registry is off ⇒ the frozen list is empty ⇒ identity.
  function claimViewScaleAt(coordX: number, coordY: number, rawDesignX: number): ViewScaleInputStamp | null {
    if (!viewScaleInputStamps) {
      return null;
    }
    const stamps = viewScaleInputStamps();
    if (stamps.length === 0) {
      return null;
    }
    const raw = { x: rawDesignX, y: coordY };
    return claimViewScaleStamp(coordX, coordY, stamps, raw);
  }

  // EAGER-SCROLL Y COMPENSATION, applied to a freshly mapped point BEFORE the near-miss and the
  // view-scale inverse. The visual-anchor map answers "what is painted here", and while a scrollable is running
  // AHEAD of the host what is painted here is not what the GAME has here: the container carries a cosmetic
  // `translate` of (eager − streamed), so a point inside it must be reported `delta` px back up the content to reach
  // the game's own coordinate. Doing it FIRST is what keeps every downstream stage honest — the near-miss pass and
  // the view-scale registry both test GAME-space rects, so handing them an un-compensated (screen) Y would have them
  // vetting a point against boxes it isn't really over. Identity when nothing is scrolled eagerly or the engine is
  // absent.
  function eagerCompensate(coordX: number, coordY: number): { coordX: number; coordY: number } {
    return eagerScroll ? eagerScroll.compensate(coordX, coordY) : { coordX, coordY };
  }

  // The squeeze rendered-box gate, applied to a resolved coordinate the near-miss pass DID NOT vet. It runs
  // in exactly the complement of `nearMissApplies(squeezed)`: a squeezed coordinate, and never twice. Same rect
  // provider, same read-only cached array, no DOM probe — so a held drag can afford it per motion frame too.
  function squeezeGate(
    coordX: number,
    coordY: number,
    designX: number,
    squeezed: boolean,
    designY: number = coordY
  ): number {
    if (!interactiveRects || nearMissApplies(squeezed)) {
      return coordX;
    }
    const rects = interactiveRects();
    return rects.length > 0 ? pushOutOfSqueezeMiss(coordX, coordY, designX, rects, designY) : coordX;
  }

  // Resolve a viewport pixel to a GAME coordinate through the visual-anchor map for a SENT event (hover/press/
  // release), applying the hit-consistency near-miss pass. On a widened stage this probes the DOM once
  // (elementsFromPoint) to find the painting element, then walks the retained interactive rects (no DOM layout) to
  // push the point out of any button it near-missed; on 16:9 it's pure fraction math (no probe, no rects).
  function resolveSent(
    clientX: number,
    clientY: number,
    touchClaim?: RaisedHandVisualClaim | null,
  ): {
    coordX: number;
    coordY: number;
    affine: FieldAffine;
    preCoordX: number;
    preRaiseX: number;
    preRaiseY: number;
    preCoordY: number;
    raiseOffsetX: number;
    raiseOffsetY: number;
    designX: number;
    squeezed: boolean;
  } {
    const dw = designWidth();
    // The anchor map's one DOM-shaped question — "which painter anchors this pixel" — goes through the renderer
    // seam. On 16:9 it is never asked at all (mapPointerToGame short-circuits before probing).
    const m = mapPointerToGame(clientX, clientY, stageRect(), dw, probes.spreadPainterAt);
    const compensated = eagerCompensate(m.coordX, m.coordY);
    // READABLE-HAND MODE: un-map the cosmetic raise HERE, before the hit-consistency pass — the same reasoning (and
    // the same place in the pipeline) as eagerCompensate above. The pass tests GAME-space rects, so a Y still
    // carrying the raise has it vetting the point against boxes it is not really over: observed live on a widened
    // stage, a hover in the revealed band of a raised hand card made THAT CARD'S OWN hitbox read as a near-miss
    // offender (its game box contains the design Y, its rendered box does not) and pushed the sent X clear across
    // the hand — design (1091, 1010) went out as game (280, 1010), so the game focused nothing. `compensated.coordY`
    // stays the pointer's own design Y and is handed to the pass separately for its RENDERED test.
    const visualClaim = touchClaim ?? probes.raisedHandVisualClaimAt?.(clientX, clientY) ?? null;
    // A touch owner captured on its down edge can outlive a reflow; only a fresh pixel proof may replace
    // the source painter. Captured touch claims still participate in the existing post-canonical settlement.
    const handStamps = touchClaim == null && visualClaim && raiseInputStamps ? raiseInputStamps() : null;
    const handOwner = handStamps?.find((stamp) => stamp.ownerId === visualClaim?.ownerId);
    if (handOwner && pointInPlacedRect(handOwner.transform, handOwner.localRect,
      m.designX, compensated.coordY, handOwner.spreadDx, handOwner.dy)) {
      // A generic painter can have a different field from the hand card independently proved at this pixel.
      // When that owner's exact rendered hitbox agrees, its translation is the source map. Keep the repair
      // before raise-offset measurement so it cannot become a spurious horizontal offset during a held drag.
      // Reflow/art-overhang pixels outside the retained box keep the existing post-canonical arbitration.
      compensated.coordX = Math.min(Math.max(m.designX - handOwner.spreadDx, 0), MIRROR_DESIGN_WIDTH);
      m.affine = { a: MIRROR_DESIGN_WIDTH / dw, b: 0 };
      m.squeezed = false;
    }
    const raised = applyRaiseInverse(compensated.coordX, compensated.coordY, m.designX, handStamps, visualClaim);
    const designY = compensated.coordY;
    let coordX = raised.coordX;
    // The near-miss pass vets EVERY fresh resolve — exact painter hits included. That's safe for the painter's own
    // frame: with `coordX = designX − painterDx`, any rect sharing the painter's dx contains the coord iff its
    // rendered rect contains the pointer (the SAME point is tested), so same-frame overlaps (the deck under its
    // icon, a hitbox under its spine, card parts) are self-exempt. What it catches is a coord landing in a
    // DIFFERENT-frame rect — a big painter's box extending transparently over other-dx content (the map parchment's
    // torn-edge box covers the whole TopBar band: its exact inverse hovered Floor/Deck/Back from empty space).
    // It only matters on a widened stage (no shift ⇒ rendered rect === game rect), so 16:9 stays strictly zero-cost.
    // SQUEEZE GATE: a point the anchor map resolved through the UNIFORM SQUEEZE (no
    // specific painter, or the oversized parallax backdrop) carries no per-painter dx for the pass to undo — see
    // nearMissApplies. Skipping it is what makes a wide-stage hover sweep single-valued.
    if (dw > MIRROR_DESIGN_WIDTH) {
      if (interactiveRects && nearMissApplies(m.squeezed)) {
        const rects = interactiveRects();
        if (rects.length > 0) {
          coordX = pushOutOfNearMiss(raised.coordX, raised.coordY, m.designX, rects, designY);
        }
      } else {
        // The pass was suppressed for a squeezed coordinate — the rendered-box gate still holds it to the
        // ONE invariant the suppression threw away (see squeezeGate / pushOutOfSqueezeMiss).
        coordX = squeezeGate(raised.coordX, raised.coordY, m.designX, m.squeezed, designY);
      }
    }
    if (dw > MIRROR_DESIGN_WIDTH) {
      // This IS the DOM probe (mapPointerToGame's elementsFromPoint walk) — memoize its field affine so the next
      // PLAIN hover flush within HOVER_REPROBE_PX/MS can replay it with pure math instead of paying another one
      // (see hoverCoord). Every fresh resolve reaches here — hover, press, release, wheel, tap, peek — so any of
      // them refreshes the memo, not just a hover's own.
      hoverProbe = { clientX, clientY, at: nowMs(), affine: m.affine, designWidth: dw };
    }
    // FIX 3: apply the view-scale inverse LAST (after the near-miss), leaving the field affine untouched — the affine
    // drives the spread-field freeze/replay, which the view-scale inverse composes ON TOP of (never replaces).
    // A hand card's visual owner may differ from its retained hitbox's single spreadDx while the 5→4 fan is
    // reflowing.  The renderer proved the raw pixel first; only then may the shared resolver settle the already
    // canonicalized X back onto that same card.  Empty/dead pixels carry no proof and retain the normal raw guard.
    const settledRaise = settleRaiseAfterCanonicalX(coordX, raised, visualClaim);
    const scaled = applyViewScaleInverse(settledRaise.coordX, settledRaise.coordY, m.designX);
    // `preCoordX`/`designX` are the inputs the view-scale claim is decided from; `raiseOffset*` is what the raise
    // inverse DID to this resolve's point (raised − pre-raise, i.e. lift plus any clamp slide; 0,0 off the hand).
    // Returned (not re-derived) so freezeAt can freeze the SAME decisions this resolve made without paying a
    // second registry scan.
    return {
      coordX: scaled.coordX,
      coordY: scaled.coordY,
      affine: m.affine,
      preCoordX: coordX,
      preCoordY: settledRaise.coordY,
      // The point BEFORE the raise inverse touched it — i.e. where the finger itself is, in the same space every
      // drag-motion frame measures (post-field, post-eager-compensation). The raise-fade ramp needs a press anchor
      // in exactly that space; deriving it from preCoord − raiseOffset would be right for Y and only accidentally
      // right for X (the near-miss pass sits in between, and never fires on a raised hand rect).
      preRaiseX: compensated.coordX,
      preRaiseY: compensated.coordY,
      raiseOffsetX: settledRaise.coordX - compensated.coordX,
      raiseOffsetY: settledRaise.coordY - compensated.coordY,
      designX: m.designX,
      squeezed: m.squeezed,
    };
  }

  // The upstream `{coordX, coordY}` payload for a plain (non-frozen) resolve — a fresh anchor-map probe + near-miss.
  // Used by every EXACT caller (press/release/wheel/tap/peek) and by hoverCoord's own fresh-probe fallback.
  function designCoord(clientX: number, clientY: number, touchClaim?: RaisedHandVisualClaim | null): { coordX: number; coordY: number } {
    const { coordX, coordY } = resolveSent(clientX, clientY, touchClaim);
    return { coordX, coordY };
  }

  // The same fresh resolve, plus the RAW widened-design X it was resolved FROM (`resolveSent` already computes it).
  // Only the scrollbar claim needs it — see eagerScroll.beginBarPan's rendered-box gate — and it must never leak into
  // a `send` payload, which is why `designCoord` above still returns the two-field upstream shape verbatim.
  function designCoordRaw(clientX: number, clientY: number, touchClaim?: RaisedHandVisualClaim | null): { coordX: number; coordY: number; designX: number } {
    const { coordX, coordY, designX } = resolveSent(clientX, clientY, touchClaim);
    return { coordX, coordY, designX };
  }

  // The shared PURE-MATH resolve behind both the gesture freeze and the hover-probe memo: replay a given field
  // affine — coordX = a·designX + b — against the current pointer, with NO DOM probe. Y is always plain
  // 1920-space. Also returns designX (1920-widened-space, pre-affine) so a caller can run the near-miss pass
  // without re-deriving it.
  function fieldAffineCoord(
    clientX: number,
    clientY: number,
    affine: FieldAffine
  ): { coordX: number; coordY: number; designX: number } {
    const rect = stageRect();
    if (rect.width <= 0 || rect.height <= 0) {
      return { coordX: 0, coordY: 0, designX: 0 };
    }
    const coordY = clamp01((clientY - rect.top) / rect.height) * MIRROR_DESIGN_HEIGHT;
    const designX = clamp01((clientX - rect.left) / rect.width) * designWidth();
    const coordX = Math.min(Math.max(affine.a * designX + affine.b, 0), MIRROR_DESIGN_WIDTH);
    return { coordX, coordY, designX };
  }

  // A FROZEN resolve (during a held gesture): replay the press-time field affine so drag-motion never re-probes
  // the DOM or the interactive rects.
  function frozenCoord(clientX: number, clientY: number): { coordX: number; coordY: number } {
    const raw = fieldAffineCoord(clientX, clientY, frozenAffine ?? { a: 1, b: 0 });
    // A held drag inside an eagerly-scrolled container still reports GAME coordinates (see
    // eagerCompensate). The engine exempts the scrollable the drag is PANNING — that gesture's whole point is that
    // the host consumes relative motion, and compensating by an offset that grows with the drag would subtract the
    // scroll from the very deltas producing it.
    const { coordX: compX, coordY: designY } = eagerCompensate(raw.coordX, raw.coordY);
    // Same pipeline position as the fresh resolve: the raise is un-mapped BEFORE the rendered-box gate, so the gate
    // vets a genuine game-space point (see resolveSent). Through the gesture's frozen CONSTANT offset — a drag that
    // pressed on a raised card keeps translating by exactly what the press was translated by, for its whole length
    // (see frozenRaiseOffset for why this must never be a containment re-test).
    let raisedX: number;
    let coordY: number;
    if (frozenRaiseOffset === null) {
      raisedX = compX;
      coordY = designY;
    } else {
      const w = raiseFadeWeight(compX, designY);
      raisedX = Math.min(Math.max(compX + frozenRaiseOffset.x * w, 0), MIRROR_DESIGN_WIDTH);
      coordY = Math.min(Math.max(designY + frozenRaiseOffset.y * w, 0), RAISE_DRAG_MAX_Y);
    }
    // The frozen replay never ran ANY hit-consistency pass, so a drag whose press the map could not anchor
    // (dead wide-stage space) replayed straight into a differently-shifted widget's game rect for its whole length
    // — the reported bug (dragging right of the map legend dragged the legend). The gate holds the replay to the
    // same invariant a fresh resolve now gets. Keyed on the press's FROZEN squeezed flag, not on the affine: a drag
    // begun on a CARD freezes the same squeeze affine on purpose and must keep replaying it untouched (and pay no
    // rect read per motion frame). Costs one read of the cached rect array, no DOM probe.
    let coordX = squeezeGate(raisedX, coordY, raw.designX, frozenSqueezed, designY);
    // FIX 3: drag-motion also un-maps off a view-scale halo (native applies InverseRemap on every event, drags too).
    // Through the gesture's FROZEN claim, not the live registry (see frozenViewScaleStamps) — so a stamp the
    // drag merely crosses cannot take the coordinate over mid-gesture.
    return applyViewScaleInverse(coordX, coordY, raw.designX, frozenViewScaleStamps);
  }

  // A MEMOIZED hover resolve (see hoverCoord): replay the last probe's field affine with pure math, then push it
  // out of any near-miss over the CURRENT retained interactive rects — no DOM probe either way (the rects are
  // read fresh each call; only the elementsFromPoint z-stack walk is skipped), matching what resolveSent would do
  // on a fresh probe at this same point.
  function memoizedHoverCoord(clientX: number, clientY: number, affine: FieldAffine): { coordX: number; coordY: number } {
    const replayed = fieldAffineCoord(clientX, clientY, affine);
    const designX = replayed.designX;
    // Same eager-scroll compensation, at the same place in the pipeline as the fresh resolve — a memoized
    // hover must report the same GAME point a fresh probe at that pixel would.
    const { coordX: rawX, coordY: designY } = eagerCompensate(replayed.coordX, replayed.coordY);
    // …and the raise inverse in the same place as the fresh resolve, for the same reason it has to be BOTH: the memo
    // replays within 24px/120ms of a fresh probe, so a wide-stage hover sweep interleaves the two and any ordering
    // difference between them shows up as a bistable sent coordinate.
    const raised = applyRaiseInverse(rawX, designY, designX);
    let coordX = raised.coordX;
    // Same SQUEEZE GATE as the fresh resolve, asked of the replayed FIELD: replaying the squeeze affine yields a
    // squeeze coordinate whatever painter the memo was taken over, so the pass has nothing to undo here either.
    if (interactiveRects && nearMissApplies(isSqueezeAffine(affine))) {
      const rects = interactiveRects();
      if (rects.length > 0) {
        coordX = pushOutOfNearMiss(raised.coordX, raised.coordY, designX, rects, designY);
      }
    } else {
      // And the same rendered-box gate in the suppressed case, for the same reason it is in resolveSent.
      coordX = squeezeGate(raised.coordX, raised.coordY, designX, isSqueezeAffine(affine), designY);
    }
    const settledRaise = settleRaiseAfterCanonicalX(coordX, raised);
    // FIX 3: apply the view-scale inverse LAST (after the near-miss), matching resolveSent's fresh-probe ordering.
    return applyViewScaleInverse(settledRaise.coordX, settledRaise.coordY, designX);
  }

  // The upstream `{coordX, coordY}` for a PLAIN (non-frozen) HOVER flush specifically — see designCoord for the
  // always-fresh resolve every OTHER kind (press/release/wheel/tap/peek) uses. On a widened stage within
  // HOVER_REPROBE_PX/MS of the last fresh probe (and taken under the SAME design width — see hoverProbe), replays
  // its field affine (memoizedHoverCoord) instead of paying another elementsFromPoint walk; otherwise resolves
  // FRESH via designCoord, which refreshes the memo for the next flush (see resolveSent). On 16:9 this always
  // takes the fresh branch, but that's already zero-probe (mapPointerToGame's short-circuit) — byte-identical to
  // before this memo existed.
  function hoverCoord(clientX: number, clientY: number): { coordX: number; coordY: number } {
    const dw = designWidth();
    if (dw > MIRROR_DESIGN_WIDTH && hoverProbe && hoverProbe.designWidth === dw) {
      const dx = clientX - hoverProbe.clientX;
      const dy = clientY - hoverProbe.clientY;
      if (Math.hypot(dx, dy) <= HOVER_REPROBE_PX && nowMs() - hoverProbe.at <= HOVER_REPROBE_MS) {
        return memoizedHoverCoord(clientX, clientY, hoverProbe.affine);
      }
    }
    return designCoord(clientX, clientY);
  }

  // The stage's top edge in viewport px (its cached rect origin) — the clamp ceiling for a peek's un-focus hover.
  // Begin a gesture freeze: resolve FRESH at the press point (the returned coord is sent as the press) and remember
  // its field affine so drag-motion replays it with pure math.
  // `designX` (the RAW widened-design X this resolve started from) rides along for the scrollbar claim's rendered-box
  // gate — see eagerScroll.beginBarPan. Callers that only send the coordinate ignore it.
  function freezeAt(
    clientX: number,
    clientY: number,
    touchClaim?: RaisedHandVisualClaim | null,
  ): { coordX: number; coordY: number; designX: number; preRaiseX: number; preRaiseY: number } {
    const {
      coordX,
      coordY,
      affine,
      preCoordX,
      preCoordY,
      preRaiseX,
      preRaiseY,
      raiseOffsetX,
      raiseOffsetY,
      designX,
      squeezed
    } = resolveSent(clientX, clientY, touchClaim);
    frozenAffine = affine;
    frozenSqueezed = squeezed; // the press decided "unanchored", and every replayed frame inherits it
    resetNearMissMemory(); // a press starts a fresh band walk (the hover that preceded it doesn't govern it)
    // Freeze the view-scale question too — the claim (or its absence) decided HERE governs every drag-motion
    // frame of this gesture. Decided from the same pre-inverse point the resolve above used, so the freeze and the
    // press event can never disagree.
    const claim = claimViewScaleAt(preCoordX, preCoordY, designX);
    frozenViewScaleStamps = claim === null ? NO_VIEW_SCALE_STAMPS : [claim];
    // …and the raise as the CONSTANT offset this very resolve applied (0,0 off the hand ⇒ null ⇒ identity replay).
    // The freeze and the press event can never disagree: the offset IS what the press was moved by.
    frozenRaiseOffset = raiseOffsetX === 0 && raiseOffsetY === 0 ? null : { x: raiseOffsetX, y: raiseOffsetY };
    // …and WHERE it was measured, so the fade ramp has an anchor. Frozen together with the offset and cleared
    // together with it, so the two can never describe different presses.
    frozenRaisePress = frozenRaiseOffset === null ? null : { x: preRaiseX, y: preRaiseY };
    // `preRaise*` is the press point BEFORE the raise inverse touched it — the space the drawn boxes are tested in
    // (see pressedRaisedHandCard). Returned rather than re-resolved, for the same reason resolveSent returns it.
    return { coordX, coordY, designX, preRaiseX, preRaiseY };
  }

  // End a gesture freeze (a release resolves FRESH via designCoord for exact drop targeting, so this only clears).
  function clearFreeze(): void {
    frozenAffine = null;
    frozenSqueezed = false;
    frozenViewScaleStamps = null;
    frozenRaiseOffset = null;
    frozenRaisePress = null;
    resetNearMissMemory(); // ditto on release — the post-gesture hover decides its own direction
  }

  // Has the mouse travelled past the TAP slop since its press? Measured in DESIGN px against the same
  // DRAG_THRESHOLD_DESIGN the touch path classifies a drag with, so the same physical travel means the same thing on
  // a phone and on a desktop. A degenerate stage rect reads as "no travel" (there is nothing to scale by).
  function movedPastTapSlop(from: { x: number; y: number }, clientX: number, clientY: number): boolean {
    const rect = stageRect();
    if (rect.width <= 0 || rect.height <= 0) {
      return false;
    }
    const dx = ((clientX - from.x) / rect.width) * designWidth();
    const dy = ((clientY - from.y) / rect.height) * MIRROR_DESIGN_HEIGHT;
    return Math.hypot(dx, dy) >= DRAG_THRESHOLD_DESIGN;
  }

  // The TOUCH drag threshold for the current stage scale (see TOUCH_TAP_SLOP_CSS_PX): the design constant, floored
  // at the CSS-px slop converted through the stage's uniform letterbox scale. Cheap (the cached rect), re-read per
  // move so a stretch/resize mid-gesture can't wedge a stale scale.
  function dragThresholdDesign(): number {
    return Math.max(DRAG_THRESHOLD_DESIGN, TOUCH_TAP_SLOP_CSS_PX * designPerClientPx());
  }

  // Design px per CSS px on the current stage — the trackpad's 1:1 conversion (see wheelEventToGamePx). Derived from
  // the CACHED stage rect, so it costs no layout; falls back to 1 on a degenerate rect.
  function designPerClientPx(): number {
    const rect = stageRect();
    return rect.height > 0 ? MIRROR_DESIGN_HEIGHT / rect.height : 1;
  }

  return {
    stageRect,
    invalidateRect,
    designCoord,
    designCoordRaw,
    hoverCoord,
    frozenCoord,
    hasFrozenCoord: () => frozenAffine !== null,
    freezeAt,
    clearFreeze,
    movedPastTapSlop,
    dragThresholdDesign,
    designPerClientPx
  };
}
