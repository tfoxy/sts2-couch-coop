import { expect, it } from "vitest";
import type { Affine2D, ItemQuery } from "@scenewire/render-stream-client";

import { createLatProbeExtension } from "@/stream-ext/latProbeExtension";

const controlRect = { x: 10, y: 20, w: 30, h: 40 };
const subtreeRect = { x: 50, y: 60, w: 70, h: 80 };

const query: ItemQuery = {
  parent: () => null,
  children: () => new Uint32Array(),
  transform: () => null,
  rect: () => null,
  controlRect: (id) => id === 7 ? controlRect : null,
  subtreeRect: (id) => id === 8 ? subtreeRect : null,
  visible: () => true,
  meta: () => null,
  hitTest: () => null
};
const frame = { seq: 1, now: 0, query, effective: (): Affine2D => [1, 0, 0, 1, 0, 0] };

it("annotates probe candidates with their cloneable presentation bounds", () => {
  const extension = createLatProbeExtension();
  expect(structuredClone(extension.annotateHit!(7, query, frame))).toEqual(controlRect);
  expect(structuredClone(extension.annotateHit!(8, query, frame))).toEqual(subtreeRect);
  expect(extension.annotateHit!(9, query, frame)).toBeNull();
});

it("takes a cloneable list of pending item ids as control", () => {
  const extension = createLatProbeExtension();
  expect(extension.publish!(frame)).toBeUndefined();
  extension.onControl!(structuredClone([7]));
  expect(structuredClone(extension.publish!(frame))).toEqual({ 7: controlRect });
});

it("publishes bounds for tracked items and clears the publication when none remain", () => {
  const extension = createLatProbeExtension();
  extension.onControl!([7, 9]);
  expect(structuredClone(extension.publish!(frame))).toEqual({ 7: controlRect, 9: null });
  extension.onControl!([]);
  expect(structuredClone(extension.publish!(frame))).toEqual({});
  expect(extension.publish!(frame)).toBeUndefined();
});
