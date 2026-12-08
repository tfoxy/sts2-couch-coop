import { describe, expect, it } from "vitest";
import { resolveRustPresentMode } from "./rustFastFlags";

const presentMode = (query: string) => resolveRustPresentMode(new URLSearchParams(query));

describe("resolveRustPresentMode", () => {
  it("defaults to preserved-desync", () => {
    expect(presentMode("")).toBe("preserved-desync");
  });

  it("resolves each recognized mode for the Rust backend", () => {
    for (const mode of ["surface", "direct", "preserved", "preserved-desync"]) expect(presentMode(`rustPresent=${mode}`)).toBe(mode);
  });

  it("falls back to preserved-desync on an unrecognized value", () => {
    expect(presentMode("rustPresent=bogus")).toBe("preserved-desync");
  });
});
