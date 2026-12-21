import type { MirrorNode, MirrorRect, MirrorShaderParam } from "@/mirror/sceneTree";

export const CRYSTAL_SPHERE_COVER_COLOR = { r: 138 / 255, g: 141 / 255, b: 250 / 255, a: 1, html: "#8a8dfa" };

const GRID_SIZE = 11;
const FULL_COVER: readonly MirrorRect[] = [{ x: 0, y: 0, width: 1, height: 1 }];

interface CrystalSphereCover {
  readonly rects: readonly MirrorRect[];
  readonly shaderReady: boolean;
  readonly settledTime?: number;
}

const covers = new WeakMap<MirrorNode, CrystalSphereCover>();

export function isCrystalSphereCover(node: MirrorNode): boolean {
  return node.nodeType === "NCrystalSphereMask" || node.nodeType.endsWith(".NCrystalSphereMask");
}

export function isCrystalSphereShader(shaderId: string | null): boolean {
  return shaderId === "res://shaders/scry_reveal.gdshader";
}

// The cover is placed in the same UV box as the shader. Its openings come only from the current node
// snapshot. An omitted grid, including on a fresh keyframe, must never inherit another board's holes.
export function crystalSphereCover(node: MirrorNode): CrystalSphereCover | null {
  if (!isCrystalSphereCover(node)) return null;
  const cached = covers.get(node);
  if (cached) return cached;
  const cover = readCover(node);
  covers.set(node, cover);
  return cover;
}

function uniqueParam(params: MirrorShaderParam[] | null, name: string): MirrorShaderParam | undefined {
  const matches = params?.filter(param => param.name === name);
  return matches?.length === 1 ? matches[0] : undefined;
}

function readCover(node: MirrorNode): CrystalSphereCover {
  const marginParam = uniqueParam(node.shaderParams, "uvMargin");
  const margin = marginParam?.number;
  if (!isCrystalSphereShader(node.shaderId) || marginParam?.kind !== "number" ||
      margin == null || !Number.isFinite(margin) || margin < 0 || margin >= 1) {
    // Without a trustworthy inset, only the entire surface is safe to show.
    return { rects: FULL_COVER, shaderReady: false };
  }

  const gridParam = uniqueParam(node.shaderParams, "gridFadeParams");
  const timeParam = uniqueParam(node.shaderParams, "time");
  const time = timeParam?.kind === "number" ? timeParam.number : null;
  const grid = gridParam?.kind === "vector3Array" ? gridParam.numberArray : null;
  const shaderReady = validGrid(grid, time);

  // Convert cell edges to UV coordinates, including the inset and offset of the streamed margin.
  const cellSize = 1 / (GRID_SIZE * (1 + 2 * margin));
  const inset = (GRID_SIZE + 1) * margin * cellSize;
  const rects: MirrorRect[] = [];
  let latestChange = 0;
  for (let y = 0; y < GRID_SIZE; y++) {
    // The four clipped corners sit outside the playable board.
    const insetCells = Math.max(0, 3 - Math.min(y, GRID_SIZE - 1 - y));
    const end = GRID_SIZE - insetCells;
    let start = insetCells;
    for (let x = start; x <= end; x++) {
      const i = (y * GRID_SIZE + x) * 3;
      if (x < end && shaderReady) latestChange = Math.max(latestChange, grid[i + 2]);
      const revealed = x < end && shaderReady && grid[i + 1] === 0 && grid[i + 2] > 0;
      if (x !== end && !revealed) continue;
      if (start < x) rects.push({
        x: inset + start * cellSize,
        y: inset + y * cellSize,
        width: (x - start) * cellSize,
        height: cellSize
      });
      start = x + 1;
    }
  }
  // A static frame must be past every reveal fade, including after reconnect.
  return { rects, shaderReady, settledTime: shaderReady ? latestChange + 1 : undefined };
}

function validGrid(grid: number[] | null | undefined, time: number | null): grid is number[] {
  if (grid?.length !== GRID_SIZE * GRID_SIZE * 3) return false;
  const snapshotTime = time != null && Number.isFinite(time) && time >= 0 ? time : 0;
  for (let i = 0; i < grid.length; i += 3) {
    const from = grid[i];
    const to = grid[i + 1];
    const since = grid[i + 2];
    if (!Number.isFinite(from) || from < 0 || from > 1 || !Number.isFinite(to) || to < 0 || to > 1 ||
        !Number.isFinite(since) || since < 0 || since > snapshotTime) return false;
  }
  return true;
}
