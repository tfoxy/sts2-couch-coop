// Types for h15-plan.mjs, so TypeScript callers (the frontend spec) can import it checked.

export interface H15Point {
  cx: number;
  cy: number;
}

export interface H15FifthPlay {
  from: H15Point;
  to: H15Point;
  overSlop: H15Point;
}

export function planH15FifthPlay(from: H15Point, to: H15Point, overSlopCssPx?: number): H15FifthPlay | null;

export interface H15CoordinateVerdict {
  deltas: Array<{ dx: number; dy: number }>;
  raw: boolean;
  corrected: boolean;
}

export function h15CoordinateVerdict(
  inputs: ReadonlyArray<{ coordX: number; coordY: number }>,
  point: { gx: number; gy: number }
): H15CoordinateVerdict;

export interface H15FocusedGrabEvidence {
  pointerKind: string;
  dead: { raw: boolean; corrected: boolean };
  upperCoordinates: { corrected: boolean };
  positive: { focused: boolean; raiseSettled: boolean; contactHeld?: boolean };
  focusedGrab: {
    startInsideNativeHitbox?: boolean;
    nativePress: { focusedAtNativeY: boolean };
    pressedInput: unknown;
    pressedInsideNativeHitbox?: boolean;
    pressedResolvesToTarget?: boolean;
    leftFan: boolean;
    restored: boolean;
  };
}

/** The first failed strict focused-grab assertion as a sentence, or null when the evidence is complete. */
export function h15FocusedGrabFailure(evidence: H15FocusedGrabEvidence): string | null;
