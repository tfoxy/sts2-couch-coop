import { expect, it } from "vitest";

import { createRenderStreamWorkerClient } from "@scenewire/render-stream-client/worker";
import { startRenderStreamWorker } from "@scenewire/render-stream-client/worker-entry";

it("resolves Scenewire's worker client and worker entry subpaths", () => {
  expect(createRenderStreamWorkerClient).toBeTypeOf("function");
  expect(startRenderStreamWorker).toBeTypeOf("function");
});
