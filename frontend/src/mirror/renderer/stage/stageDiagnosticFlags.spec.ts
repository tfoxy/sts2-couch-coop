import { afterEach, describe, expect, it, vi } from "vitest";
import { createStageMirrorRenderer } from "./createStageMirrorRenderer";
import { readCanvasProfileRunId, readContentTrace, readFrameLifecycle, readPaintDump, readRustDebug, readStageDiagnosticFlags } from "./stageDiagnosticFlags";

describe("readStageDiagnosticFlags", () => {
  const disabled = {
    spreadAuditEnabled: false, fastVerify: false, rustDiagnosticMode: false, rustPhaseTimingMode: false,
    producerReasonMode: false, hiddenWalkMode: false, rustExecutionPhaseMode: false, rustStaticAdmissionPhaseMode: false,
  };

  it("defaults all attribution flags to off", () => {
    expect(readStageDiagnosticFlags("")).toEqual(disabled);
  });

  it.each([
    ["spreadAudit", "spreadAuditEnabled"],
    ["rustFastVerify", "fastVerify"],
    ["rustDiagnostics", "rustDiagnosticMode"],
    ["rustPhaseTiming", "rustPhaseTimingMode"],
    ["rustProducerReasons", "producerReasonMode"],
    ["rustHiddenWalk", "hiddenWalkMode"],
    ["rustExecutionPhases", "rustExecutionPhaseMode"],
    ["rustStaticAdmissionPhase", "rustStaticAdmissionPhaseMode"],
  ])("enables %s only when its first value is 1", (key, field) => {
    expect(readStageDiagnosticFlags(`?${key}=1&${key}=0`)).toEqual({ ...disabled, [field]: true });
    expect(readStageDiagnosticFlags(`?${key}=0&${key}=1`)).toEqual(disabled);
    expect(readStageDiagnosticFlags(`?${key}`)).toEqual(disabled);
  });

  it.each([["frameLifecycle", readFrameLifecycle], ["paintDump", readPaintDump]])("reads %s by presence", (key, read) => {
    expect(read("")).toBe(false);
    expect(read(`?${key}`)).toBe(true);
    expect(read(`?${key}=0`)).toBe(true);
  });

  it.each([["contentTrace", readContentTrace], ["rustDebug", readRustDebug]])("reads %s by value", (key, read) => {
    expect(read("")).toBe(false);
    expect(read(`?${key}`)).toBe(false);
    expect(read(`?${key}=1`)).toBe(true);
    expect(read(`?${key}=0&${key}=1`)).toBe(false);
  });

  it("reads the first decoded profile run ID", () => {
    expect(readCanvasProfileRunId("")).toBeNull();
    expect(readCanvasProfileRunId("?canvasProfileRun=")).toBe("");
    expect(readCanvasProfileRunId("?canvasProfileRun=first%20run&canvasProfileRun=second")).toBe("first run");
  });
});

describe("stage diagnostic validation", () => {
  afterEach(() => {
    vi.restoreAllMocks();
    vi.unstubAllGlobals();
    window.history.replaceState(null, "", "/");
    delete (window as unknown as Record<string, unknown>).__mirrorCanvasProfile;
  });

  it.each([
    ["rustHiddenWalk=1&canvasProfileRun=run&rustExecutionPhases=1&rustStaticAdmissionPhase=1",
      "rustHiddenWalk requires rustProducerReasons=1 for build outcomes"],
    ["canvasProfileRun=run&rustExecutionPhases=1&rustStaticAdmissionPhase=1",
      "canvasProfileRun and rustExecutionPhases use incompatible operation ID schemas"],
    ["rustExecutionPhases=1&rustStaticAdmissionPhase=1",
      "Rust execution phases require rustProducerReasons=1 and console.timeStamp"],
    ["rustProducerReasons=1&rustExecutionPhases=1&rustStaticAdmissionPhase=1",
      "Rust execution phases require rustProducerReasons=1 and console.timeStamp"],
    ["rustStaticAdmissionPhase=1", "Rust static admission phase requires console.timeStamp"],
  ])("validates ?%s after font-cache setup", (search, message) => {
    window.history.replaceState(null, "", `/?${search}`);
    vi.stubGlobal("console", { ...console, timeStamp: undefined });
    vi.spyOn(HTMLCanvasElement.prototype, "getContext").mockReturnValue(null);
    const doc = document.implementation.createHTMLDocument();
    const addEventListener = vi.fn();
    Object.defineProperty(doc, "fonts", { value: { addEventListener } });
    const stage = doc.createElement("div");
    const defs = doc.createElementNS("http://www.w3.org/2000/svg", "defs");

    expect(() => createStageMirrorRenderer(stage, defs, null, undefined, { createExecutor: vi.fn() }))
      .toThrow(new Error(message));
    expect(addEventListener).toHaveBeenCalledWith("loadingerror", expect.any(Function));
  });
});
