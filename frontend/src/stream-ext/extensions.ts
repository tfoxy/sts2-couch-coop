// The interactive stage installs each setting-gated module once. Settings change their work live, so toggles
// need no new hello, canvas or connection. Receive-only probes keep their initially selected extension list.

import { watch } from "vue";

import type { ExtensionSession, OverrideTable, RenderStreamExtension } from "@scenewire/render-stream-client";

import type { MirrorSettings } from "@/mirror/mirrorSettings";
import { createClientCardsExtension, type ClientCardsController } from "@/stream-ext/clientCards";
import { createConfirmTapExtension, type ConfirmTapController } from "@/stream-ext/confirmTap";
import { createHeldCardExtension, type HeldCardController } from "@/stream-ext/heldCard";
import { createPointerTargetModule, type PointerTargetModule } from "@/stream-ext/pointerTargets";
import { createHandPresenceExtension, createRaisedHandExtension } from "@/stream-ext/raisedHand";
import { createHoverTipsModule } from "@/stream-ext/hoverTips";
import { createClipAxisExtension } from "@/stream-ext/clipAxis";
import { createViewScaleExtension } from "@/stream-ext/viewScale";
import { createStaticBackgroundExtension } from "@/stream-ext/staticBackground";
import { createDecorExtension } from "@/stream-ext/decor";
import { createTextScaleExtension } from "@/stream-ext/textScale";

export interface StreamExtensionsOptions {
  readonly settings: MirrorSettings;
  /** The seat's presentation width (the view-scale clamp's design width). */
  readonly presentationWidth: number;
  /** The page sends input: install all live modules and the pointer-target module. */
  readonly interactive?: boolean;
  /** Frame lookup supplied by the page when client cards are enabled. */
  readonly frameOfSeq?: (seq: number) => number | undefined;
  /** Includes the button's momentary press override, when mounted by an interactive stage. */
  readonly raiseHandCards?: () => boolean;
  readonly onHandPresent?: (present: boolean, covered: boolean) => void;
}

/** The extension list plus the input-side controllers of the modules the input channel drives. */
export interface StreamExtensions {
  readonly extensions: readonly RenderStreamExtension[];
  readonly heldCard: HeldCardController | null;
  readonly clientCards: ClientCardsController | null;
  readonly confirmTap: ConfirmTapController | null;
  /** The pointer-target module (interactive pages only). */
  readonly pointerTargets: PointerTargetModule | null;
}

/** Interactive pages install live gates; receive-only pages install their initial selection. */
export function buildStreamExtensions(options: StreamExtensionsOptions): StreamExtensions {
  const extensions: RenderStreamExtension[] = [];
  let heldCard: HeldCardController | null = null;
  let clientCards: ClientCardsController | null = null;
  let confirmTap: ConfirmTapController | null = null;
  const enabled = (key: "raiseHandCards" | "uiScaling" | "raiseHeldCard" | "confirmTap") => key === "raiseHandCards" && options.raiseHandCards
    ? options.raiseHandCards : () => options.settings[key];
  const install = (key: "raiseHandCards" | "uiScaling" | "raiseHeldCard" | "confirmTap") =>
    options.interactive === true || options.settings[key];
  if (install("raiseHandCards")) extensions.push(settingGated(createRaisedHandExtension(), enabled("raiseHandCards")));
  if (options.frameOfSeq) {
    const cards = createClientCardsExtension({ frameOfSeq: options.frameOfSeq });
    extensions.push(cards.extension);
    clientCards = cards.controller;
  }
  if (install("uiScaling")) {
    extensions.push(settingGated(createViewScaleExtension({ designWidth: options.presentationWidth }), enabled("uiScaling")));
    extensions.push(settingGated(createClipAxisExtension(), enabled("uiScaling")));
  }
  if (clientCards === null && install("raiseHeldCard")) {
    const held = createHeldCardExtension();
    extensions.push(settingGated(held.extension, enabled("raiseHeldCard"), () => held.controller.setHeld(null, 0, "drag")));
    heldCard = held.controller;
  }
  // Measure owners after every module that can move them on this frame.
  if (install("uiScaling")) {
    extensions.push(settingGated(createHoverTipsModule({ designWidth: options.presentationWidth }).extension, enabled("uiScaling")));
    // Label anchors must see every ancestor's override for this frame.
    extensions.push(settingGated(createTextScaleExtension(), enabled("uiScaling")));
  }
  if (options.interactive === true || options.settings.streamClientDecor) {
    const decor = createDecorExtension();
    extensions.push(settingGated(decor,
      () => options.settings.streamClientDecor && options.settings.streamDecorFrozen,
      () => decor.resetClocks()));
  }
  const clientStaticBg = () => options.settings.streamStaticBg && options.settings.streamStaticBgMode === "client";
  if (options.interactive === true || clientStaticBg()) {
    extensions.push(settingGated(createStaticBackgroundExtension(), clientStaticBg));
  }
  if (install("confirmTap")) {
    const confirm = createConfirmTapExtension();
    extensions.push(settingGated(confirm.extension, enabled("confirmTap"), () => confirm.controller.hide()));
    confirmTap = confirm.controller;
  }
  let pointerTargets: PointerTargetModule | null = null;
  if (options.interactive === true) {
    pointerTargets = createPointerTargetModule();
    extensions.push(pointerTargets.extension);
    if (options.onHandPresent) extensions.push(createHandPresenceExtension(options.onHandPresent));
  }
  return { extensions, heldCard, clientCards, confirmTap, pointerTargets };
}

/** Keep identity current while off, but do no scene queries or tree walks on disabled frames. */
function settingGated(
  extension: RenderStreamExtension,
  enabled: () => boolean,
  deactivate?: () => void
): RenderStreamExtension {
  const written = new Set<number>();
  const cached = new Set<number>();
  let session: ExtensionSession | null = null;
  let overrides: OverrideTable | null = null;
  let needsClear = false;
  const stop = watch(enabled, (on) => {
    if (!on) {
      deactivate?.();
      needsClear = true;
    } else {
      // Invalidate the module's cached plan without losing the identity accumulated while disabled.
      extension.onItemMeta?.({ form: "delta", items: [] });
    }
    session?.requestRedraw();
  }, { flush: "sync" });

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
        for (const id of written) frame.overrides.clear(id);
        written.clear();
        needsClear = false;
      }
      if (!enabled()) return;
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
