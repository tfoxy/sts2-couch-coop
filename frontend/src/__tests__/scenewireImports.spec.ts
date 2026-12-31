// @vitest-environment node
import { readdirSync, readFileSync } from "node:fs";
import { join, relative, sep } from "node:path";

import { describe, expect, it } from "vitest";

// The page draws with its own renderer. It takes input capture and the Website's tunnel from Scenewire, and
// nothing that draws or receives Scenewire's stream, so no change in that renderer can reach the page.
// This is the one list of what it may import; a new entry needs a reason that is not drawing.
const ALLOWED: Record<string, readonly string[]> = {
  "src/boot/websiteBoot.ts": ["@scenewire/direct-peer"],
  "src/tunnel/peerSession.ts": ["@scenewire/direct-peer"],
  "src/mirror/keyPadInput.ts": ["@scenewire/input", "@scenewire/input/gamepad", "@scenewire/input/keyboard"]
};
const allowedSpecifiers = new Set(Object.values(ALLOWED).flat());

const root = process.cwd();
const skipped = new Set(["node_modules", "dist", "test-results", "playwright-report"]);
const isTest = (file: string) => file.includes("__tests__/") || /\.(spec|test)\.[a-z]+$/.test(file);

function sources(directory: string): string[] {
  return readdirSync(directory, { withFileTypes: true }).flatMap((entry) => {
    if (skipped.has(entry.name) || entry.name.startsWith(".")) return [];
    const path = join(directory, entry.name);
    if (entry.isDirectory()) return sources(path);
    return /\.(ts|mts|tsx|js|mjs|vue)$/.test(entry.name) ? [relative(root, path).split(sep).join("/")] : [];
  });
}

const IMPORT = /(?:\bfrom|\bimport|\brequire\(|\bimport\(|\bvi\.\w+(?:<[^(]*>)?\(|new URL\()\s*["'`]([^"'`\n]*scenewire[^"'`\n]*)["'`]/g;
const imported = (file: string) => [...readFileSync(join(root, file), "utf8").matchAll(IMPORT)].map((match) => match[1]!);

describe("what the page imports from Scenewire", () => {
  const files = sources(root);

  it("is exactly the listed input and connection modules", () => {
    const found: Record<string, string[]> = {};
    for (const file of files.filter((name) => !isTest(name))) {
      const specifiers = [...new Set(imported(file))].sort();
      if (specifiers.length) found[file] = specifiers;
    }
    expect(found).toEqual(ALLOWED);
  });

  it("is no wider in the tests", () => {
    const others = files.filter(isTest).flatMap((file) => imported(file)
      .filter((specifier) => !allowedSpecifiers.has(specifier))
      .map((specifier) => `${file}: ${specifier}`));
    expect(others).toEqual([]);
  });

  it("has no build or type alias for anything else", () => {
    const aliases = ["vite.config.ts", "vite.pages.config.ts", "vitest.config.ts", "tsconfig.json"].flatMap((file) =>
      [...readFileSync(join(root, file), "utf8").matchAll(/["'](@scenewire\/[^"']+)["']\s*:/g)].map((match) => match[1]!));
    expect(aliases.length).toBeGreaterThan(0);
    expect(aliases.filter((specifier) => !allowedSpecifiers.has(specifier))).toEqual([]);
  });
});
