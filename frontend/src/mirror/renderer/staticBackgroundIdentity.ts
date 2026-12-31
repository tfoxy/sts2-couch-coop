// STAGE-A "Static background": the COMBAT background scene-root convention —
// `res://scenes/backgrounds/<name>/<name>_background.tscn` (the directory name IS the file stem; the same grammar
// the server's CouchCoopStaticBackgroundProvider.TryParseBackgroundId parses, and deliberately DISJOINT from the
// event `events/background_scenes/` patterns below). The `\1` back-reference is what keeps the per-layer
// sub-scenes (`<name>_bg_NN_*.tscn` / `<name>_fg_*.tscn`, mounted one directory deeper) from matching.
const COMBAT_BG_SCENE_RE = /^res:\/\/scenes\/backgrounds\/([a-z0-9_]+)\/\1_background\.tscn$/;

// Path-only combat-convention test (no parent-chain check), also used by the descriptor family filter when the
// corresponding node is no longer in the retained map.
export function isCombatBackgroundScenePath(path: string): boolean {
  return COMBAT_BG_SCENE_RE.test(path);
}

// The STRICT event-backdrop convention — `res://scenes/events/background_scenes/<id>.tscn`, the twin of the
// server's BackgroundSceneFamilies.TryParseEventBackgroundId and exactly what the `/bg/events/<id>` grammar can
// serve. Deliberately NARROWER than EVENT_BG_SCENE_PATTERNS: the loose substring family drives spread
// re-centering (where a nested sub-scene must ride along), while the still replaces exactly ONE published scene
// root, so only the parseable root may be suppressed/held. Exported for StaticBackground.vue's wire fallback.
const EVENT_BG_SCENE_STRICT_RE = /^res:\/\/scenes\/events\/background_scenes\/([a-z0-9_]+)\.tscn$/;
export function tryParseEventBackgroundSceneId(path: string | null | undefined): string | null {
  if (!path) {
    return null;
  }
  const match = EVENT_BG_SCENE_STRICT_RE.exec(path);
  return match ? match[1] : null;
}

// Char-select stills are stream-only: old-renderer viewers keep their live background.
const CHARACTER_SELECT_BG_SCENE_RE = /^res:\/\/scenes\/screens\/char_select\/char_select_bg_([a-z_]+)\.tscn$/;
export function tryParseCharacterSelectBackgroundSceneId(path: string | null | undefined): string | null {
  return path ? CHARACTER_SELECT_BG_SCENE_RE.exec(path)?.[1] ?? null : null;
}

// The ROOMS family: screens whose backdrop is an INLINE subtree of the room
// scene rather than a mounted scene — the merchant shop's SceneContainer/BgContainer (spine + fire shader
// sprites + particles), with the interactive button/inventory OUTSIDE it. Twin of the committed C# table
// (BackgroundSceneFamilies.RoomBackgroundSubtrees); the two must not drift.

const ROOM_BG_SUBTREES: Record<string, string> = {
  "res://scenes/rooms/merchant_room.tscn": "SceneContainer/BgContainer",
  // The shop's scene name since game v0.114; same backdrop subtree.
  "res://scenes/rooms/standard_merchant_room.tscn": "SceneContainer/BgContainer"
};

export function tryParseRoomBackgroundSceneId(path: string | null | undefined): string | null {
  if (!path || ROOM_BG_SUBTREES[path] === undefined) {
    return null;
  }
  const match = /^res:\/\/scenes\/rooms\/([a-z0-9_]+)\.tscn$/.exec(path);
  return match ? match[1] : null;
}

/** The minimal identity of a mirrored node that the static background matching reads. */
export interface StaticBackgroundIdentity {
  readonly name?: string | null;
  /** Only populated on the scene root, not on every item owned by that scene. */
  readonly sceneFilePath?: string | null;
}

export function combatBackgroundIdentityMatches(
  node: StaticBackgroundIdentity,
  parent?: StaticBackgroundIdentity,
  grandparent?: StaticBackgroundIdentity
): boolean {
  return node.sceneFilePath != null && COMBAT_BG_SCENE_RE.test(node.sceneFilePath) &&
    parent?.name === "BgContainer" && grandparent?.name === "CombatSceneContainer";
}

export function roomBackgroundIdentityPath(
  node: StaticBackgroundIdentity,
  parent?: StaticBackgroundIdentity,
  grandparent?: StaticBackgroundIdentity
): string | null {
  if (node.name !== "BgContainer" || parent?.name !== "SceneContainer") return null;
  const path = grandparent?.sceneFilePath;
  return path != null && ROOM_BG_SUBTREES[path] !== undefined ? path : null;
}

/** Stream caching includes char-select; the old mirror's suppression keeps its existing families. */
export function isStaticBackgroundIdentityRoot(
  node: StaticBackgroundIdentity,
  parent?: StaticBackgroundIdentity,
  grandparent?: StaticBackgroundIdentity
): boolean {
  return combatBackgroundIdentityMatches(node, parent, grandparent) ||
    tryParseEventBackgroundSceneId(node.sceneFilePath) !== null ||
    roomBackgroundIdentityPath(node, parent, grandparent) !== null ||
    tryParseCharacterSelectBackgroundSceneId(node.sceneFilePath) !== null;
}

// Whether the static-background feature covers a scene PATH — what StaticBackground.vue asks about a
// DESCRIPTOR, whose node may not be on the wire at all (the Stage-B steady state streams no bg root). Without
// this predicate includes every supported still family, including descriptors whose root is absent from the wire.
export function staticBgCoversScenePath(path: string): boolean {
  return (
    isCombatBackgroundScenePath(path) ||
    tryParseEventBackgroundSceneId(path) !== null ||
    tryParseRoomBackgroundSceneId(path) !== null ||
    tryParseCharacterSelectBackgroundSceneId(path) !== null
  );
}
