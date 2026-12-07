// Types for handLandingScore.mjs, so TypeScript callers (the frontend spec) can import it checked. The
// shapes are what the scorer reads and returns; fields it carries through unread are left open.

export const CORRECTION_PX: number;
export const STILL_PX: number;
export const SETTLE_DEADLINE_MS: number;

/** One holder's sample on one trace frame. */
export interface HandLandingHolderSample {
  id: string;
  [field: string]: unknown;
}

/** One frame of a hand landing trace: every sampled holder at time `t`. */
export interface HandLandingFrame {
  t: number;
  f?: number;
  stage?: string | null;
  presentEpoch?: number | null;
  h: ReadonlyArray<HandLandingHolderSample>;
}

/** One closed row of the page's landing log. */
export interface HandLandingLogRow {
  id: string;
  [field: string]: unknown;
}

/** One holder's rows in time order, as `findRest` walks them. */
export interface HandLandingRestRow {
  t: number;
  dx: number;
  dy: number;
  live: boolean;
  stage?: string | null;
  presentEpoch?: number | null;
  [field: string]: unknown;
}

export interface HandLandingCorrection {
  id: string;
  name: string;
  atMs: number;
  settledAfterMs: number;
  residualPx: number;
  d: [number, number];
  overruled: boolean;
  [field: string]: unknown;
}

export interface HandLandingCancellation {
  id: string;
  atMs: number;
  samples: Array<{ t: number; presentEpoch: number | null | undefined; errorPx: number }>;
  worstPx: number;
  basisDelta: number;
  pose: unknown;
  restMissing: boolean;
}

export interface HandLandingFrameIdentityError {
  frame: number;
  t: number;
  presentEpoch: unknown;
  previousEpoch?: number;
  reason: string;
}

/** The corrections worst-residual-first, with the counters `scoreCorrections` reports beside them. */
export type HandLandingCorrections = HandLandingCorrection[] & {
  confirmed: number;
  unpredicted: number;
  unsettled: number;
  outOfFan: number;
  superseded: number;
  focusCatchups: number;
  cancellationEvidence: HandLandingCancellation[];
  invalidCancellations: HandLandingCancellation[];
  distinctCanvasRestPairs: number;
  canvasRestPairEvidence: Array<Record<string, unknown>>;
  invalidFrameIdentity: HandLandingFrameIdentityError[];
};

export function predictedDrawn(
  landing: { fm?: number; ex: number; ey: number; sd: number },
  settled: { rd: number },
  spreadFactor: number
): { x: number; y: number };

export function findRest(rows: ReadonlyArray<HandLandingRestRow>, from: number, landingAtMs: number): number;

export function scoreCorrections(
  trace: ReadonlyArray<HandLandingFrame>,
  landingRows?: ReadonlyArray<HandLandingLogRow>
): HandLandingCorrections;

export function freshLandingRows<T extends { seq?: unknown; armAt?: unknown; id?: unknown }>(
  before: ReadonlyArray<T>,
  after: ReadonlyArray<T>
): T[];
