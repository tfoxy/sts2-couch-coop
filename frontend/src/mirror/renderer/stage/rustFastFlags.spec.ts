import { describe, expect, it } from "vitest";
import { resolveRustPresentMode } from "./rustFastFlags";

const presentMode = (query: string, seedDesync?: boolean) =>
  resolveRustPresentMode(new URLSearchParams(query), seedDesync);

describe("resolveRustPresentMode", () => {
  it("defaults to preserved-desync", () => {
    expect(presentMode("")).toBe("preserved-desync");
  });

  it.each(["", "rustPresent=bogus"])("uses the device default with query %j", (query) => {
    expect(presentMode(query, true)).toBe("preserved-desync");
    expect(presentMode(query, false)).toBe("preserved");
  });

  it("resolves each recognized mode for the Rust backend", () => {
    for (const mode of ["surface", "direct", "preserved", "preserved-desync"]) {
      expect(presentMode(`rustPresent=${mode}`, true)).toBe(mode);
      expect(presentMode(`rustPresent=${mode}`, false)).toBe(mode);
    }
  });
});
