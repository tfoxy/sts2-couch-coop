import { fileURLToPath } from "node:url";
import { resolve } from "node:path";
import { mergeConfig, defineConfig } from "vitest/config";

import { rendererSourceRoots } from "../scripts/lib/renderer-source-roots.mjs";
import viteConfig from "./vite.config";

const { scenewireRoot } = rendererSourceRoots(fileURLToPath(new URL("..", import.meta.url)));
const streamClientTestSource = (path: string) => resolve(scenewireRoot, "packages/render-stream-client", path);

export default mergeConfig(
  viteConfig,
  defineConfig({
    resolve: {
      alias: {
        "@render-stream-test/client": streamClientTestSource("src/client.ts"),
        "@render-stream-test/pointer-targets": streamClientTestSource("src/pointer-targets.ts"),
        "@render-stream-test/extensions": streamClientTestSource("src/extensions.ts"),
        "@render-stream-test/loop": streamClientTestSource("src/loop.ts"),
        "@render-stream-test/fakes": streamClientTestSource("test/fakes.ts")
      }
    },
    test: {
      exclude: ["e2e/**", "iphone-webkit/**/*.e2e.spec.ts", "node_modules/**", "dist/**"],
      environment: "jsdom",
      globals: true
    }
  })
);
