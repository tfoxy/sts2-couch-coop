import { expect, it } from "vitest";
import { EMPTY_HAND_RAISE_PLAN } from "@/mirror/canvas/handRaise";
import type { DrawnSceneSnapshot } from "@/mirror/renderer/canvas/drawnSceneSnapshot";
import type { MirrorNode, MirrorState } from "@/mirror/sceneTree";
import { foldWireOffsets, movedOverrideRoots, type OffsetTranslation } from "./retainedTransformPlan";

it("finds moved roots in sample order while requiring the same override keys and shapes", () => {
  const committed = new Map([["a", [0]], ["b", [1]], ["c", [2]]]);
  const current = new Map([["c", [3]], ["b", [1]], ["a", [-0]]]);
  expect(movedOverrideRoots(current, committed)).toEqual(["c", "a"]);
  expect(movedOverrideRoots(new Map([["c", [3]], ["b", [1]], ["d", [0]]]), committed)).toBeNull();
  current.set("a", [0, 1]);
  expect(movedOverrideRoots(current, committed)).toBeNull();
});

it("folds only the uniformly offset vertical wire span and leaves its captures for wire replay", () => {
  const nodes = new Map([
    ["scroll", { id: "scroll", parentId: null, transform: [1, 0, 0, 1, 0, 0] } as MirrorNode],
    ["other", { id: "other", parentId: null, transform: [1, 0, 0, 1, 0, 0] } as MirrorNode],
  ]);
  const drawn = {
    scene: { nodes },
    paintOrder: {
      ids: ["scroll", "child", "other"],
      entries: new Map([
        ["scroll", { spanStart: 0, spanEnd: 2 }],
        ["other", { spanStart: 2, spanEnd: 3 }],
      ]),
    },
  } as unknown as DrawnSceneSnapshot;
  const next = {
    changedIds: new Set(["scroll", "other"]),
    nodes: new Map([
      ["scroll", { ...nodes.get("scroll")!, transform: [1, 0, 0, 1, 0, 20] }],
      ["other", { ...nodes.get("other")!, transform: [1, 0, 0, 1, 5, 0] }],
    ]),
  } as MirrorState;
  const plan: OffsetTranslation = {
    deltas: new Map([["scroll", [0, -20]], ["child", [0, -20]], ["other", [-5, 0]]]),
    captures: new Map([["child", {
      g: [1, 0, 0, 1, 0, 20], drawn: [1, 0, 0, 1, 0, 0], parentTy: 0, modulate: [1, 1, 1, 1],
    }]]),
    frame: { cosmeticOffsets: new Map(), raisePlan: EMPTY_HAND_RAISE_PLAN },
    rootShifts: new Map(),
    moved: new Set(["scroll", "child", "other"]),
  };

  expect(foldWireOffsets(next, plan, drawn)).toEqual(new Map([["scroll", [0, -20]]]));
  expect(plan.deltas).toEqual(new Map([["other", [-5, 0]]]));
  expect(plan.moved).toEqual(new Set(["other"]));
  expect(plan.captures.has("child")).toBe(true);
});
