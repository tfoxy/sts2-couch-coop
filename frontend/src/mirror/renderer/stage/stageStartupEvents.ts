import { emitBusyStartupEvent } from "./busyStartupEvent";

export function createStageStartupEvents(instance: number) {
  const startupEnabled = typeof (window as unknown as {
    __benchBusyStartupEvent?: unknown }).__benchBusyStartupEvent === "function";
  const completionCandidate = (window as unknown as { __benchStartupPresentationComplete?: unknown }).__benchStartupPresentationComplete;
  const startupCompletionHook = typeof completionCandidate === "function"
    ? completionCandidate as () => void : null;
  const commitCandidate = (window as unknown as { __benchStartupCommittedPresentation?: unknown }).__benchStartupCommittedPresentation;
  const startupCommitHook = typeof commitCandidate === "function"
    ? commitCandidate as (detail: Record<string, unknown>) => void : null;
  const startupDocumentNonce = startupCommitHook
    ? (window as unknown as { __benchDocumentNonce?: string }).__benchDocumentNonce ?? null : null;
  const noteStartupCommit = (sceneRevision: number,
    result: { presented: boolean; revision?: number; completedFrames?: number } | boolean | undefined,
    identity: Record<string, unknown>) => {
    if (!startupCommitHook || !result || typeof result !== "object" || result.presented !== true) return;
    startupCommitHook({ documentNonce: startupDocumentNonce, rendererInstance: instance,
      sceneRevision, backendRevision: result.revision ?? null,
      completedFrames: result.completedFrames ?? null, frameIdentity: identity, presented: true });
  };
  const startupEvent = (name: string, detail: Record<string, unknown> = {}) => {
    if (startupEnabled) emitBusyStartupEvent(name, { instance, ...detail });
  };
  return { startupEnabled, startupCompletionHook, startupCommitHook, noteStartupCommit, startupEvent };
}
