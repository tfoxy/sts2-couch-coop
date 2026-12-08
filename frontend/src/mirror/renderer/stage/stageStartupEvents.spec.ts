import { afterEach, describe, expect, it, vi } from "vitest";
import { createStageStartupEvents } from "./stageStartupEvents";

afterEach(() => { vi.unstubAllGlobals(); });

describe("createStageStartupEvents", () => {
  it("uses the current event recorder when recording was enabled at creation", () => {
    const initial = vi.fn();
    vi.stubGlobal("__benchBusyStartupEvent", undefined);
    const disabled = createStageStartupEvents(1);
    vi.stubGlobal("__benchBusyStartupEvent", initial);
    const enabled = createStageStartupEvents(2);
    const recorder = vi.fn();
    vi.stubGlobal("__benchBusyStartupEvent", recorder);

    disabled.startupEvent("renderer.create");
    enabled.startupEvent("renderer.resize", { backingWidth: 1920 });
    expect(initial).not.toHaveBeenCalled();
    expect(recorder.mock.calls).toEqual([["renderer.resize", { instance: 2, backingWidth: 1920 }]]);
  });

  it("reports committed presentations through the captured hooks and nonce", () => {
    const complete = vi.fn();
    const commit = vi.fn();
    vi.stubGlobal("__benchStartupPresentationComplete", complete);
    vi.stubGlobal("__benchStartupCommittedPresentation", commit);
    vi.stubGlobal("__benchDocumentNonce", "initial");
    const { startupCompletionHook, noteStartupCommit } = createStageStartupEvents(7);
    vi.stubGlobal("__benchStartupPresentationComplete", undefined);
    vi.stubGlobal("__benchStartupCommittedPresentation", undefined);
    vi.stubGlobal("__benchDocumentNonce", "later");

    const identity = { revision: 9, presentEpoch: 1 };
    noteStartupCommit(9, true, identity);
    noteStartupCommit(9, { presented: false }, identity);
    noteStartupCommit(9, { presented: true, revision: 8, completedFrames: 1 }, identity);
    startupCompletionHook?.();

    expect(commit.mock.calls).toEqual([[{ documentNonce: "initial", rendererInstance: 7,
      sceneRevision: 9, backendRevision: 8, completedFrames: 1, frameIdentity: identity, presented: true }]]);
    expect(complete).toHaveBeenCalledOnce();
  });
});
