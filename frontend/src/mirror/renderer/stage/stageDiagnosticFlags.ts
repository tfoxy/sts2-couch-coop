export function readStageDiagnosticFlags(search: string) {
  const query = new URLSearchParams(search);
  return {
    spreadAuditEnabled: query.get("spreadAudit") === "1",
    // Shadow-check reused or patched answers against a from-scratch recompute (tests, dev).
    fastVerify: query.get("rustFastVerify") === "1",
    rustDiagnosticMode: query.get("rustDiagnostics") === "1",
    rustPhaseTimingMode: query.get("rustPhaseTiming") === "1",
    producerReasonMode: query.get("rustProducerReasons") === "1",
    hiddenWalkMode: query.get("rustHiddenWalk") === "1",
    rustExecutionPhaseMode: query.get("rustExecutionPhases") === "1",
    rustStaticAdmissionPhaseMode: query.get("rustStaticAdmissionPhase") === "1",
  } as const;
}

export function readCanvasProfileRunId(search: string): string | null {
  return new URLSearchParams(search).get("canvasProfileRun");
}

export function readContentTrace(search: string): boolean {
  return new URLSearchParams(search).get("contentTrace") === "1";
}

export function readFrameLifecycle(search: string): boolean {
  return new URLSearchParams(search).has("frameLifecycle");
}

export function readPaintDump(search: string): boolean {
  return new URLSearchParams(search).has("paintDump");
}

export function readRustDebug(search: string): boolean {
  return new URLSearchParams(search).get("rustDebug") === "1";
}
