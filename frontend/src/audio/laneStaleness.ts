export const LANE_STALE_MS = 150;
export const LANE_CLOCK_DRIFT_ALLOWANCE = 1e-4;

/** Arrival delay relative to the best sample, allowing for clock drift between the host and page. */
export class LaneStaleness {
  private best = Number.POSITIVE_INFINITY;
  private bestAt = 0;

  lateness(recvMs: number, dueUs: bigint): number {
    const sample = recvMs - Number(dueUs) / 1000;
    const aged = this.best + (recvMs - this.bestAt) * LANE_CLOCK_DRIFT_ALLOWANCE;
    if (sample <= aged) {
      this.best = sample; this.bestAt = recvMs;
      return 0;
    }
    return sample - aged;
  }
}
