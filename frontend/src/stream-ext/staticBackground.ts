import type { ItemMeta, RenderStreamExtension } from "@godot-scene-web/render-stream-client";

import { isStaticBackgroundIdentityRoot, staticBgCoversScenePath, type StaticBackgroundIdentity } from "@/mirror/renderer/staticBackgroundPolicy";

function identity(item: ItemMeta | undefined): StaticBackgroundIdentity | undefined {
  if (!item?.node || item.path == null) return undefined;
  // Metadata carries the owning scene on every item; only its self-path denotes a scene root.
  return {
    name: item.path.split("/").at(-1),
    sceneFilePath: item.path === "." || item.path === "" ? item.scene : null
  };
}

/** Select the same background roots as the mirror; GSW decides whether each can be baked exactly. */
export function createStaticBackgroundExtension(): RenderStreamExtension {
  const identities = new Map<number, StaticBackgroundIdentity>();
  const candidates = new Map<number, StaticBackgroundIdentity>();
  const roots = new Set<number>();
  const applied = new Set<number>();
  let dirty = true;
  let lastSeq: number | null = null;

  return {
    id: "couchcoop.staticBackground",
    wants: { fields: ["scene", "path"] },
    onSession() {
      identities.clear(); candidates.clear(); roots.clear(); applied.clear(); dirty = true; lastSeq = null;
    },
    onItemMeta(batch) {
      if (batch.form === "full") { identities.clear(); candidates.clear(); }
      for (const item of batch.items) {
        const node = identity(item);
        if (node) identities.set(item.id, node);
        else identities.delete(item.id);
        if (node && (node.name === "BgContainer" ||
          (node.sceneFilePath != null && staticBgCoversScenePath(node.sceneFilePath)))) candidates.set(item.id, node);
        else candidates.delete(item.id);
      }
      dirty = true;
    },
    onItemsRemoved(ids) {
      for (const id of ids) { identities.delete(id); candidates.delete(id); }
      dirty = true;
    },
    beforeDraw(frame) {
      if (dirty || frame.seq !== lastSeq) {
        dirty = false;
        lastSeq = frame.seq;
        roots.clear();
        for (const [id, node] of candidates) {
          const parentId = frame.query.parent(id);
          const parent = parentId === null ? undefined : identities.get(parentId);
          const grandparentId = parentId === null ? null : frame.query.parent(parentId);
          const grandparent = grandparentId === null ? undefined : identities.get(grandparentId);
          if (isStaticBackgroundIdentityRoot(node, parent, grandparent)) roots.add(id);
        }
      }
      for (const id of applied) {
        if (!roots.has(id)) {
          if (frame.overrides.get(id)) frame.overrides.cache(id, false);
          applied.delete(id);
        }
      }
      // Transform modules run first and may replace the entry. Cache preserves their values.
      for (const id of roots) {
        frame.overrides.cache(id, true);
        applied.add(id);
      }
    },
    dispose() { identities.clear(); candidates.clear(); roots.clear(); applied.clear(); }
  };
}
