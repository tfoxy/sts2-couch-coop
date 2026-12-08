// CROPPING AN OVERLAY RECORD TO ITS ENCLOSING CLIP CHAIN.
//
// A canvas command lands inside whatever clip scopes the walk had open at its node; an overlay record is placed on
// its own, outside all of them. So the walk carries each record's enclosing clip chain on the record as a crop.
//
// THE ONE THING THESE TESTS EXIST TO STOP is the opposite failure: a crop that is too TIGHT loses text the game is
// showing, which is strictly worse than no crop. Hence the shape of every assertion below — the x rule is cited
// from `hitTest.insideClipChain` rather than restated, the radius is dropped rather than approximated the moment
// two scopes are involved, and an already-contained box gets NO crop at all.

import { describe, expect, it } from "vitest";

import { createDrawList } from "@godot-scene-web/canvas";

import { buildDrawList } from "@/mirror/canvas/buildDrawList";
import { intersectOverlayClip, type ClipSpec, type OverlayClip } from "@/mirror/canvas/paintSpec";
import { createMirrorState, type MirrorNode } from "@/mirror/sceneTree";

function scope(over: Partial<ClipSpec> = {}): { spec: ClipSpec } {
  return { spec: { x: 0, y: 0, w: 100, h: 100, cornerRadius: 0, outsetX: 0, ...over } };
}

function clipOf(
  chain: Array<{ spec: ClipSpec }>,
  m: readonly number[] = [1, 0, 0, 1, 0, 0],
  w = 20,
  h = 20
): OverlayClip | null {
  return intersectOverlayClip(chain, m as [number, number, number, number, number, number], w, h);
}

describe("the enclosing chain, intersected", () => {
  it("takes the tightest edge of every scope", () => {
    // Two nested scrollers: the crop is the overlap, and the surface (at 0,0) pokes out of it on both axes.
    const clip = clipOf([scope({ x: 0, y: 0, w: 100, h: 100 }), scope({ x: 10, y: 20, w: 100, h: 60 })], undefined, 200, 200);
    expect(clip).toEqual({ x: 10, y: 20, w: 90, h: 60, cornerRadius: 0 });
  });

  it("widens BOTH x edges by outsetX and leaves y exact — hitTest.insideClipChain's rule verbatim", () => {
    const clip = clipOf([scope({ x: 100, y: 40, w: 50, h: 50, outsetX: 12 })], [1, 0, 0, 1, 0, 0], 400, 400);
    // x: [100-12, 150+12]; y: [40, 90] untouched.
    expect(clip).toEqual({ x: 88, y: 40, w: 74, h: 50, cornerRadius: 0 });
  });

  it("carries the corner radius of a lone scope", () => {
    expect(clipOf([scope({ w: 40, h: 40, cornerRadius: 9 })], [1, 0, 0, 1, 0, 0], 200, 200)?.cornerRadius).toBe(9);
  });

  it("DROPS the radius as soon as two scopes intersect — under-clipping is the safe direction", () => {
    // Two rounded rects do not intersect into a rounded rect. Radius 0 leaves the corner pixels a rounded clipper
    // would have cut; the alternative (keeping one of the two) can cut pixels the game is showing.
    const clip = clipOf(
      [scope({ w: 40, h: 40, cornerRadius: 9 }), scope({ x: 5, y: 5, w: 40, h: 40, cornerRadius: 4 })],
      [1, 0, 0, 1, 0, 0],
      200,
      200
    );
    expect(clip?.cornerRadius).toBe(0);
  });

  it("answers null when the chain already CONTAINS the placed box", () => {
    // The common case: a label well inside its container needs no crop, so no rect is carried and the overlay
    // writes no style at all.
    expect(clipOf([scope({ x: 0, y: 0, w: 500, h: 500 })], [1, 0, 0, 1, 100, 100], 50, 50)).toBeNull();
  });

  it("measures containment through the record's own MATRIX, not its box", () => {
    // Same 50x50 box, placed at 480 with a 2x scale: it reaches 580 and pokes out of a 500-wide scope.
    expect(clipOf([scope({ x: 0, y: 0, w: 500, h: 500 })], [2, 0, 0, 2, 480, 10], 50, 50)).not.toBeNull();
  });

  it("answers an EMPTY rect (not null) for disjoint scopes — the scrolled-out-of-view case", () => {
    const clip = clipOf([scope({ x: 0, y: 0, w: 50, h: 50 }), scope({ x: 200, y: 0, w: 50, h: 50 })], undefined, 400, 400);
    expect(clip!.w).toBeLessThanOrEqual(0);
  });

  it("answers null for no chain at all", () => {
    expect(clipOf([])).toBeNull();
    expect(intersectOverlayClip(null, [1, 0, 0, 1, 0, 0], 10, 10)).toBeNull();
  });
});

// --- the builder's half ------------------------------------------------------------------------------------------

function mkNode(id: string, parentId: string | null, over: Partial<MirrorNode> = {}): MirrorNode {
  return {
    id,
    parentId,
    name: id,
    nodeType: "Godot.Control",
    showBehindParent: false,
    clipChildren: 0,
    clipContents: false,
    ninePatchMargins: null,
    font: null,
    richBoldFont: null,
    richItalicFont: null,
    richBoldItalicFont: null,
    richBoldFontSizePx: null,
    richItalicFontSizePx: null,
    richBoldItalicFontSizePx: null,
    richBoldFontSpacingPx: null,
    richItalicFontSpacingPx: null,
    richBoldItalicFontSpacingPx: null,
    textWrap: null,
    shadow: null,
    richText: false,
    shaderId: null,
    materialRef: null,
    shaderParams: null,
    textureStretchMode: null,
    textureFlipH: false,
    textureFlipV: false,
    particleSpec: null,
    particleEmitting: false,
    particleRestartEpoch: 0,
    spineSceneResPath: null,
    spineNodePath: null,
    spineAnimations: null,
    spineSkelResPath: null,
    sceneFilePath: null,
    mouseFilter: null,
    anchorLeft: null,
    anchorRight: null,
    anchorOwnerId: null,
    containerLayout: null,
    contentKey: null,
    spineCurrentAnim: null,
    spineSkin: null,
    spineMat: null,
    spinePaused: false,
    spineTrackTime: 0,
    spineLooping: true,
    pinnedLoopAnim: null,
    outline: null,
    transform: [1, 0, 0, 1, 0, 0],
    localRect: { x: 0, y: 0, width: 100, height: 100 },
    visible: true,
    focused: false,
    opacity: 1,
    rotation: 0,
    scaleX: 1,
    scaleY: 1,
    pivotX: 0,
    pivotY: 0,
    zIndex: null,
    textureUrl: null,
    textureRegion: null,
    textureMargin: null,
    ninePatch: false,
    modulate: null,
    selfModulate: null,
    fillColor: null,
    range: null,
    text: null,
    intentFrames: null,
    linePoints: null,
    lineWidth: null,
    lineColor: null,
    ...over
  };
}

/** A clipper with a label inside it, the label placed at `labelY` in the clipper's own space. */
function scrolledLabel(labelY: number, options: Parameters<typeof buildDrawList>[2] = {}) {
  const clipper = mkNode("Scroll", null, {
    clipContents: true,
    localRect: { x: 0, y: 0, width: 300, height: 200 }
  });
  const label = mkNode("Label", "Scroll", {
    nodeType: "Godot.Label",
    text: { text: "hi", sizePx: 20, color: null, align: null, valign: null, autowrap: false, lines: 1 } as never,
    transform: [1, 0, 0, 1, 0, labelY],
    localRect: { x: 0, y: 0, width: 100, height: 30 }
  });
  const state = createMirrorState();
  state.nodes.set(clipper.id, clipper);
  state.nodes.set(label.id, label);
  state.orderedIds = ["Scroll", "Label"];
  state.revision = 1;
  const build = buildDrawList(state, createDrawList<string>(), options);
  return build.overlayRecords.find((r) => r.id === "Label")!;
}

describe("the builder's overlay clipping", () => {
  it("crops a label that has scrolled past its clipper's bottom edge", () => {
    const clip = scrolledLabel(190).clip;
    // The clipper is 200 tall; the label runs 190..220, so the crop is real and its bottom edge is the clipper's.
    expect(clip).not.toBeNull();
    expect(clip!.y + clip!.h).toBe(200);
  });

  it("leaves a label WELL INSIDE its clipper uncropped", () => {
    expect(scrolledLabel(20).clip).toBeNull();
  });

  it("crops a label that has scrolled entirely outside down to nothing", () => {
    const clip = scrolledLabel(400).clip;
    // Still a rect — the record stays and is merely cropped — rather than one a consumer has to drop. The band ends
    // ABOVE the label's own box (which starts at 400), so nothing of it paints.
    expect(clip).not.toBeNull();
    expect(clip!.y + clip!.h).toBeLessThanOrEqual(400);
  });
});
