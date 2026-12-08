import { landingDrift, type HandPoseReport, type HandPoseSample } from "@/mirror/handPoseProbe";
import { classifyLanding, endpointFieldResidual, LANDING_EPS_BASIS, type LandingRow } from "@/mirror/landingLog";

/** Sort a report's holders by drawn x, so two arms' rows line up regardless of node id or walk order. */
function byDrawnX(holders: readonly HandPoseSample[]): HandPoseSample[] {
  return [...holders].sort((a, b) => a.mDrawn[4] - b.mDrawn[4]);
}

/** A one-line row per holder, for a harness log or a failure message. */
export function formatHandPoseReport(report: HandPoseReport): string {
  const rows = byDrawnX(report.holders).map((h) => {
    const d = landingDrift(h, report.spreadFactor);
    return [
      `${h.name}`,
      `game=(${h.mGame[4].toFixed(1)},${h.mGame[5].toFixed(1)})`,
      `drawn=(${h.mDrawn[4].toFixed(1)},${h.mDrawn[5].toFixed(1)})`,
      `spreadDx=${h.spreadDx.toFixed(1)}`,
      `mode=${h.fieldMode}`,
      `raiseDy=${h.raiseDy}`,
      h.channelLive ? "LIVE" : "settled",
      h.inFan ? "" : "OUT-OF-FAN",
      `drift=(${d.dx.toFixed(2)},${d.dy.toFixed(2)})`
    ]
      .filter(Boolean)
      .join(" ");
  });
  return `[${report.stage}] F=${report.spreadFactor.toFixed(4)} t=${report.atMs.toFixed(0)}\n  ${rows.join("\n  ")}`;
}

/** One line per row, for a harness log or a failure message. */
export function formatLandingLog(rows: readonly LandingRow[], spreadFactor = 1): string {
  return rows
    .map((r) => {
      const residual = endpointFieldResidual(r, spreadFactor);
      return [
        `#${r.seq}`,
        r.name,
        `${classifyLanding(r, spreadFactor)}`,
        `want=(${r.endpointDrawn[4].toFixed(1)},${r.endpointDrawn[5].toFixed(1)})`,
        `got=(${r.settledDrawn[4].toFixed(1)},${r.settledDrawn[5].toFixed(1)})`,
        `d=(${r.dx.toFixed(2)},${r.dy.toFixed(2)})`,
        `dist=${r.distPx.toFixed(2)}`,
        r.basisDelta > LANDING_EPS_BASIS ? `basis=${r.basisDelta.toFixed(4)}` : "",
        r.settleJumpPx === null ? "" : `jump=${r.settleJumpPx.toFixed(2)}`,
        `screen=${r.screenDistPx.toFixed(2)}`,
        `raise=${r.raiseDyAtArm.toFixed(0)}→${r.raiseDyAtSettle.toFixed(0)}`,
        `mode=${r.fieldMode}`,
        `dx=${r.spreadDxApplied.toFixed(1)}`,
        r.gameMovedPx === null ? "" : `gameMoved=${r.gameMovedPx.toFixed(2)}`,
        residual === null ? "" : `fieldResidual=${residual.toFixed(2)}`,
        r.supersededBy === null ? `closed=${r.closedBy}` : `superseded-by=#${r.supersededBy}@${(r.supersededAfterMs ?? 0).toFixed(0)}ms`
      ]
        .filter(Boolean)
        .join(" ");
    })
    .join("\n");
}
