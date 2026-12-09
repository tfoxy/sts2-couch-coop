import { expect, it } from "vitest";
import type { MirrorNode } from "@/mirror/sceneTree";
import { captureHeldInputs } from "./heldPatchVerification";

it("keeps the planned verification sample when live animation and offsets change before publication", () => {
  const pose = [1, 0, 0, 1, 10, 20];
  const pre = [1, 0, 0, 1, 0, 2];
  const post = [1, 0, 0, 1, 3, 0];
  const alpha = { mod: 0.5, self: 0.75 };
  const offset = { dx: 2, dy: 4 };
  const substitute = { id: "card" } as MirrorNode;
  const visual = {
    transformOverrides: new Map([["card", pose]]),
    localAnims: new Map([["card", { pre, post }]]),
    alphaOverrides: new Map([["card", alpha]]),
    frameSubstitutes: new Map([["card", substitute]]),
  };
  const interaction = { cosmeticOffsets: new Map([["card", offset]]) };
  const sample = captureHeldInputs(visual, interaction);

  pose[4] = 100;
  pre[5] = 200;
  post[4] = 300;
  alpha.self = 0;
  offset.dy = 400;
  visual.frameSubstitutes.clear();

  expect(sample.overrides.get("card")).toEqual([1, 0, 0, 1, 10, 20]);
  expect(sample.anims.get("card")).toEqual({ pre: [1, 0, 0, 1, 0, 2], post: [1, 0, 0, 1, 3, 0] });
  expect(sample.alphas.get("card")).toEqual({ mod: 0.5, self: 0.75 });
  expect(sample.offsets.get("card")).toEqual({ dx: 2, dy: 4 });
  expect(sample.substitutes.get("card")).toBe(substitute);
});
