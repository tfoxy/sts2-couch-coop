// @vitest-environment node
import ts from "typescript";
import { expect, it } from "vitest";

import tsconfig from "../../tsconfig.json";

const frontendRoot = "/sources/sts2-couch-coop/frontend";
const { options } = ts.convertCompilerOptionsFromJson(tsconfig.compilerOptions, frontendRoot);

it.each([
  ["separate Scenewire checkout", ["godot-scenewire", "godot-scene-web"], "godot-scenewire"],
  ["scene-only checkout", ["godot-scene-web"], undefined],
] as const)("resolves stream aliases with a %s", (_layout, checkouts, expectedCheckout) => {
  const aliases = [
    ["@scenewire/direct-peer", "packages/direct-peer/src/index.ts"],
    ["@render-stream-test/loop", "packages/render-stream-client/src/loop.ts"],
  ];

  for (const [specifier, target] of aliases) {
    const sources = new Set(checkouts.map((checkout) => `/sources/${checkout}/${target}`));
    const resolved = ts.resolveModuleName(specifier, `${frontendRoot}/src/entry.ts`, options, {
      fileExists: (file) => sources.has(file),
      readFile: () => undefined,
    });
    const expectedPath = expectedCheckout ? `/sources/${expectedCheckout}/${target}` : undefined;
    expect(resolved.resolvedModule?.resolvedFileName).toBe(expectedPath);
  }
});
