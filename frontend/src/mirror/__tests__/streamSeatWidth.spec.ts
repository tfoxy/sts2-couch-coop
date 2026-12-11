import { expect, it } from "vitest";

import { streamSeatWidth } from "@/mirror/streamSeatWidth";

it("matches the seat's floor and even presentation widths", () => {
  expect(streamSeatWidth(undefined)).toBe(1920);
  expect(streamSeatWidth(4 / 3)).toBe(1920);
  expect(streamSeatWidth(9 / 16)).toBe(1920);
  expect(streamSeatWidth(2341 / 1080)).toBe(2340);
  expect(streamSeatWidth(1940 / 1080)).toBe(1938);
  expect(streamSeatWidth(6)).toBe(1920);
});
