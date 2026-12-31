// Runs the trace recorder with the frontend's Vitest. The controller it records is a copy of the
// one the web page drew its stream with, so it still reads Scenewire's receiver types and math.
import { resolve } from "node:path";
import { fileURLToPath } from "node:url";

import { rendererSourceRoots } from "../../scripts/lib/renderer-source-roots.mjs";

const here = (path) => fileURLToPath(new URL(path, import.meta.url));
const { spirectlRoot, scenewireRoot } = rendererSourceRoots(here("../.."));
const scenewire = (path) => resolve(scenewireRoot, "packages", path);

export default {
  root: here("."),
  resolve: {
    alias: {
      "@": here("../../frontend/src"),
      "@spirectl/presentation/render/play-zone": resolve(spirectlRoot, "presentation/web/src/render/playZone.ts"),
      "@spirectl/presentation/render": resolve(spirectlRoot, "presentation/web/src/render/index.ts"),
      "@scenewire/render-stream-client": scenewire("render-stream-client/src/index.ts"),
      "@scenewire/direct-peer": scenewire("direct-peer/src/index.ts")
    }
  },
  test: { include: ["*.spec.ts"], globals: true, environment: "node" }
};
