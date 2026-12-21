import type { RenderStreamWorkerSetup, SplitExtension } from "@scenewire/render-stream-client/worker-entry";

import { RS_GROUP_OPAQUE_SHADER_FALLBACK } from "@/stream-ext/groups";
import { createLatProbeExtension } from "@/stream-ext/latProbeExtension";
import { createConfirmTapExtension, type ConfirmTapController, type StreamConfirmState } from "@/stream-ext/confirmTap";
import { createHeldCardExtension, type HeldCardController } from "@/stream-ext/heldCard";
import { createDragReturnExtension, type DragReturnSource } from "@/stream-ext/dragReturn";
import { climbToTarget, createPointerTargetModule, type PointerTargetModule } from "@/stream-ext/pointerTargets";
import { createHandPresenceExtension, createRaisedHandExtension } from "@/stream-ext/raisedHand";
import { createHoverTipsModule } from "@/stream-ext/hoverTips";
import { createClipAxisExtension } from "@/stream-ext/clipAxis";
import { createViewScaleExtension } from "@/stream-ext/viewScale";
import { createStaticBackgroundExtension } from "@/stream-ext/staticBackground";
import { createDecorExtension, createIntentBobExtension } from "@/stream-ext/decor";
import { createTextScaleExtension, type TextScaleDebug } from "@/stream-ext/textScale";
import { settingGated, type GateSource } from "@/stream-ext/settingGated";

export interface ReceiverSettings {
  raiseHandCards: boolean;
  uiScaling: boolean;
  raiseHeldCard: boolean;
  confirmTap: boolean;
  streamClientDecor: boolean;
  streamDecorFrozen: boolean;
  streamIntentsFrozen: boolean;
  streamStaticBg: boolean;
  streamStaticBgMode: "host" | "client";
}

interface ReceiverExtensionsOptions {
  readonly settings: ReceiverSettings;
  readonly designWidth: number;
  readonly interactive?: boolean;
  readonly clientFlipbooks?: boolean;
  readonly gate: (get: () => boolean) => GateSource;
  readonly raiseHandCards?: () => boolean;
  readonly onHandPresent?: (present: boolean, covered: boolean) => void;
  readonly publishHandPresence?: boolean;
  readonly wrapConfirmState?: (state: StreamConfirmState) => StreamConfirmState;
  readonly installTextScaleDebug?: (debug: TextScaleDebug) => () => void;
  /** A replacement for held-card lift that draws after raised hand and before view scaling. */
  readonly replaceHeldCard?: SplitExtension;
  readonly raisedHand?: ReturnType<typeof createRaisedHandExtension>;
  readonly claimedHolders?: ReadonlySet<number>;
}

/** The extension list plus the input-side controllers of the modules the input channel drives. */
export interface StreamExtensions {
  readonly extensions: readonly SplitExtension[];
  readonly heldCard: HeldCardController | null;
  readonly confirmTap: ConfirmTapController | null;
  /** The pointer-target module (interactive pages only). */
  readonly pointerTargets: PointerTargetModule | null;
  readonly dragReturn: DragReturnSource | null;
}

/** Interactive pages install live gates; receive-only pages install their initial selection. */
export function buildReceiverExtensions(options: ReceiverExtensionsOptions): StreamExtensions {
  const extensions: SplitExtension[] = [];
  let heldCard: HeldCardController | null = null;
  let confirmTap: ConfirmTapController | null = null;
  const enabled = (key: "raiseHandCards" | "uiScaling" | "raiseHeldCard" | "confirmTap") => key === "raiseHandCards" && options.raiseHandCards
    ? options.raiseHandCards : () => options.settings[key];
  const install = (key: "raiseHandCards" | "uiScaling" | "raiseHeldCard" | "confirmTap") =>
    options.interactive === true || options.settings[key];
  const viewScale = install("uiScaling") ? createViewScaleExtension({ designWidth: options.designWidth }) : null;
  const hoverTips = viewScale ? createHoverTipsModule({ designWidth: options.designWidth }) : null;
  const raise = install("raiseHandCards") ? settingGated(
    options.raisedHand ?? createRaisedHandExtension(), options.gate(enabled("raiseHandCards")), undefined,
    id => options.claimedHolders?.has(id) === true
  ) : null;
  const cards = options.replaceHeldCard;
  if (raise && cards && options.claimedHolders) {
    extensions.push({ ...raise, beforeDraw: undefined }, {
      ...cards,
      beforeDraw(frame) {
        // Both modules take turns writing the holder. The receiver sees a single writer.
        raise.beforeDraw?.(frame);
        cards.beforeDraw?.(frame);
      }
    });
  } else {
    if (raise) extensions.push(raise);
    if (cards) extensions.push(cards);
  }
  if (viewScale) {
    extensions.push(settingGated(viewScale, options.gate(enabled("uiScaling"))));
    extensions.push(settingGated(createClipAxisExtension(), options.gate(enabled("uiScaling"))));
  }
  if (!options.replaceHeldCard && install("raiseHeldCard")) {
    const held = createHeldCardExtension();
    extensions.push(settingGated(held.extension, options.gate(enabled("raiseHeldCard")), () => held.controller.setHeld(null, 0, "drag")));
    heldCard = held.controller;
  }
  const dragReturn = options.interactive && !options.replaceHeldCard ? createDragReturnExtension() : null;
  if (dragReturn) extensions.push(dragReturn.extension);
  if (options.clientFlipbooks) {
    extensions.push(settingGated(createIntentBobExtension(),
      options.gate(() => options.settings.streamClientDecor && options.settings.streamIntentsFrozen)));
  }
  // Measure owners after every module that can move them on this frame.
  if (hoverTips) {
    extensions.push(settingGated(hoverTips.extension, options.gate(enabled("uiScaling"))));
    // Label anchors must see every ancestor's override for this frame.
    extensions.push(settingGated(createTextScaleExtension(options.installTextScaleDebug), options.gate(enabled("uiScaling"))));
  }
  if (options.interactive === true || options.settings.streamClientDecor) {
    const decor = createDecorExtension();
    extensions.push(settingGated(decor,
      options.gate(() => options.settings.streamClientDecor && options.settings.streamDecorFrozen),
      () => decor.resetClocks()));
  }
  const clientStaticBg = () => options.settings.streamStaticBg && options.settings.streamStaticBgMode === "client";
  if (options.interactive === true || clientStaticBg()) {
    extensions.push(settingGated(createStaticBackgroundExtension(), options.gate(clientStaticBg)));
  }
  if (install("confirmTap")) {
    const confirm = createConfirmTapExtension(options.wrapConfirmState);
    extensions.push(settingGated(confirm.extension, options.gate(enabled("confirmTap")), () => confirm.controller.hide()));
    confirmTap = confirm.controller;
  }
  let pointerTargets: PointerTargetModule | null = null;
  if (options.interactive === true) {
    pointerTargets = createPointerTargetModule();
    extensions.push(pointerTargets.extension);
    if (options.onHandPresent || options.publishHandPresence) extensions.push(createHandPresenceExtension(options.onHandPresent));
  }
  // Request the renderer's cover policy for spectators too, independently of input and cosmetic settings.
  extensions.push({ id: "couchcoop.opaqueCover", wants: { groups: [RS_GROUP_OPAQUE_SHADER_FALLBACK] } });
  return { extensions, heldCard, confirmTap, pointerTargets, dragReturn: dragReturn?.source ?? null };
}

export const RECEIVER_SETTINGS_ID = "couchcoop.settings";

export interface ReceiverInit {
  readonly settings: ReceiverSettings;
  readonly designWidth: number;
  readonly interactive: boolean;
  readonly clientFlipbooks?: boolean;
  readonly latProbe: boolean;
}

export const setup: RenderStreamWorkerSetup<ReceiverInit> = (init) => {
  const settings = { ...init.settings };
  const listeners = new Set<() => void>();
  const gate = (get: () => boolean): GateSource => ({
    get,
    subscribe(callback) {
      let previous = get();
      const update = () => {
        const enabled = get();
        if (enabled === previous) return;
        previous = enabled;
        callback(enabled);
      };
      listeners.add(update);
      return () => { listeners.delete(update); };
    }
  });
  const { extensions } = buildReceiverExtensions({ ...init, settings, gate, publishHandPresence: true });
  return {
    extensions: [
      ...extensions,
      {
        id: RECEIVER_SETTINGS_ID,
        onControl(patch) {
          Object.assign(settings, patch as Partial<ReceiverSettings>);
          for (const update of listeners) update();
        }
      },
      ...(init.latProbe ? [createLatProbeExtension()] : [])
    ],
    ...(init.interactive ? { pointerTargets: { climb: climbToTarget } } : {})
  };
};
