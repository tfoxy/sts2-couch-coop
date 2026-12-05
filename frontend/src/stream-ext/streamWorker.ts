import { startRenderStreamWorker } from "@scenewire/render-stream-client/worker-entry";
import { setup } from "@/stream-ext/receiverSetup";

startRenderStreamWorker(setup);
