import type { ExtensionSession, OverrideTable } from "@scenewire/render-stream-client";
import type { SplitExtension } from "@scenewire/render-stream-client/worker-entry";

export interface GateSource {
  get(): boolean;
  subscribe(cb: (enabled: boolean) => void): () => void;
}

/** Keep identity current while off, but do no scene queries or tree walks on disabled frames. */
export function settingGated(
  extension: SplitExtension,
  gate: GateSource,
  deactivate?: () => void,
  keepsOverride?: (id: number) => boolean
): SplitExtension {
  const written = new Set<number>();
  const cached = new Set<number>();
  let session: ExtensionSession | null = null;
  let overrides: OverrideTable | null = null;
  let needsClear = false;
  const stop = gate.subscribe((on) => {
    if (!on) {
      deactivate?.();
      needsClear = true;
    } else {
      // Invalidate the module's cached plan without losing the identity accumulated while disabled.
      extension.onItemMeta?.({ form: "delta", items: [] });
    }
    session?.requestRedraw();
  });

  // The client shares one override table across modules. Track this module's writes so disabling it cannot clear
  // another module's transforms. Cache-only writes release their hold instead of removing the entry.
  // The adapter is allocated once per session, never per idle frame.
  function track(table: OverrideTable): OverrideTable {
    return {
      set(id, value) { written.add(id); table.set(id, value); },
      translate(id, x, y) { written.add(id); table.translate(id, x, y); },
      scaleAbout(id, sx, sy, x, y) { written.add(id); table.scaleAbout(id, sx, sy, x, y); },
      setGlobal(id, transform) { written.add(id); table.setGlobal(id, transform); },
      freeze(id, on) { written.add(id); table.freeze(id, on); },
      cache(id, on) { if (on) cached.add(id); else cached.delete(id); table.cache(id, on); },
      invalidateStatic: (id) => table.invalidateStatic(id),
      clear(id) { written.delete(id); cached.delete(id); table.clear(id); },
      clearAll() {
        for (const id of cached) table.cache(id, false);
        for (const id of written) table.clear(id);
        cached.clear(); written.clear();
      },
      get: (id) => table.get(id),
      effective: (id) => table.effective(id),
      get size() { return table.size; }
    };
  }

  return {
    ...extension,
    annotateHit: extension.annotateHit && ((...args) => gate.get() ? extension.annotateHit!(...args) : null),
    onControl: extension.onControl && ((message) => { if (gate.get()) extension.onControl!(message); }),
    onSession(s) {
      session = s;
      overrides = null;
      written.clear(); cached.clear();
      needsClear = false;
      extension.onSession?.(s);
    },
    onItemsRemoved(ids) {
      for (const id of ids) { written.delete(id); cached.delete(id); }
      extension.onItemsRemoved?.(ids);
    },
    beforeDraw(frame) {
      if (needsClear) {
        for (const id of cached) if (frame.overrides.get(id)) frame.overrides.cache(id, false);
        cached.clear();
        for (const id of written) {
          if (!keepsOverride?.(id)) frame.overrides.clear(id);
        }
        written.clear();
        needsClear = false;
      }
      if (!gate.get()) return;
      overrides ??= track(frame.overrides);
      extension.beforeDraw?.({ ...frame, overrides });
    },
    dispose() {
      stop();
      session = null;
      overrides = null;
      written.clear(); cached.clear();
      extension.dispose?.();
    }
  };
}
