// ---- Orb spin (energy counter + star counter) -----------------------------------------------------------------
// Both counters spin the CHILDREN of their `%RotationLayers` container, each layer turning faster than the one
// before it in proportion to its child INDEX: the i-th child completes a turn in BASE/(i+1) ms, so the stack reads
// as concentric rings at staggered speeds. The two counter families NAME those children differently,
// which makes the leaf number alone ambiguous:
//   * energy counters (ironclad/silent/defect/regent/necrobinder): `Layers/RotationLayers/{Layer2[,Layer3]}`
//   * star counter (star_counter.tscn):                            `Icon/RotationLayers/{Layer1,Layer2}`
// `Layer2` is child index 0 in an energy counter but index 1 in the star counter — a plain
// `endsWith("RotationLayers/Layer2")` rule therefore spun the star counter's SECOND layer at the FIRST layer's
// rate and left its `Layer1` unanimated entirely. Key off the container that OWNS RotationLayers instead.
// NOTE: necrobinder's `Layers/Layer3` is a plain sibling of RotationLayers (not a child of it) and correctly
// matches nothing — that counter has a single spinning layer.
const SPIN_BASE_TURN_MS = 12566;
// Leaf number of the FIRST (`i == 0`) RotationLayers child, per owning container.
const SPIN_FIRST_LAYER_NUMBER: Record<string, number> = { Layers: 2, Icon: 1 };
const SPIN_PATH_RE = /(?:^|\/)([^/]+)\/RotationLayers\/Layer(\d+)$/;

export function spinDurationMs(sceneRelPath: string): number | null {
  const match = SPIN_PATH_RE.exec(sceneRelPath);
  if (!match) return null;
  const firstLayerNumber = SPIN_FIRST_LAYER_NUMBER[match[1]];
  if (firstLayerNumber === undefined) return null;
  const ordinal = Number(match[2]) - firstLayerNumber + 1; // 1-based child index (i + 1)
  return ordinal >= 1 ? SPIN_BASE_TURN_MS / ordinal : null;
}

// Tezcatara candle fire: each `NRestSiteFireVfx` root (frozen game-side by the suspender's decorative freeze)
// paints three stacked Sprite2D QUAD leaves carrying the stepped-fire shader. The loop is keyed on the QUADS
// themselves: each quad's visible paint may live on its own gsw shader canvas (a DIRECT child of the quad's
// element — see mirrorRenderer's shaderSelf), so the scaleY+skew must be applied per quad, at the quad's own
// bottom-centre origin. (An older comment justified this with "the web DOM is FLAT"; it isn't — the mirror DOM has
// been NESTED since the nested-DOM round, and the intent bob now uses that. Per-quad stays because of the
// per-quad shader canvas + origin, not because of the DOM shape.)
// Matched by the leaf's LAST path segment (not a substring) so `SteppedFireAdd` never swallows `SteppedFireAdd1`.
const FLAME_QUAD_LEAVES = new Set(["SteppedFireMix", "SteppedFireAdd", "SteppedFireAdd1"]);
// The larger of the two loop periods (skew, 2600ms — see presentation flameFlicker). The per-flame phase seed
// lives in [0, this) and is applied as a NEGATIVE animation-delay to both the scaleY and skew tracks.
const FLAME_PHASE_MOD_MS = 2600;

// Stable 32-bit FNV-1a string hash → a per-flame phase seed (ms). Deterministic across reloads so a flame's phase
// never jumps, and shared by a flame's three quads (same PARENT path) so they stay mutually layered while the 79
// flames desync. Byte-for-byte twin of native CosmeticAnimator.FlamePhaseMs.
export function flamePhaseMs(parentPath: string): number {
  let h = 0x811c9dc5;
  for (let i = 0; i < parentPath.length; i++) {
    h ^= parentPath.charCodeAt(i);
    h = Math.imul(h, 0x01000193);
  }
  return (h >>> 0) % FLAME_PHASE_MOD_MS;
}

/** Two browser flame tracks, shared by stream replay without changing the mirror's CSS animation. */
export function flameFlickerPose(elapsedMs: number, phaseMs: number): { scaleY: number; skew: number } {
  return {
    scaleY: 1 + 0.08 * Math.sin(2 * Math.PI * (elapsedMs + phaseMs) / 1700),
    skew: 0.1 * Math.sin(2 * Math.PI * (elapsedMs + phaseMs) / FLAME_PHASE_MOD_MS)
  };
}

export function flameParentPath(sceneRelPath: string): string | null {
  const lastSlash = sceneRelPath.lastIndexOf("/");
  const leaf = sceneRelPath.slice(lastSlash + 1);
  return FLAME_QUAD_LEAVES.has(leaf) ? (lastSlash < 0 ? "" : sceneRelPath.slice(0, lastSlash)) : null;
}
