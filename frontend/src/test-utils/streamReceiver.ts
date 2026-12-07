import { createMirrorSettings, mirrorSettings } from "@/mirror/mirrorSettings";

export function pinMainThreadReceiver(): void {
  // The mounted components use the shared store. Apply the URL override without changing the test's URL or storage.
  mirrorSettings.streamReceiverWorker = createMirrorSettings(undefined, "?receiverWorker=0", { storage: null }).streamReceiverWorker;
}
