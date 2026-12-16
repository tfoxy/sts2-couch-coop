// Interactive stages keep their extension list while Vue settings change their work live.
import { reactive, watch } from "vue";

import type { MirrorSettings } from "@/mirror/mirrorSettings";
import { createClientCardsExtension, type ClientCardsController } from "@/stream-ext/clientCards";
import type { HandTargets } from "@/stream-ext/handTargets";
import { createRaisedHandExtension } from "@/stream-ext/raisedHand";
import { buildReceiverExtensions, type StreamExtensions as ReceiverExtensions } from "@/stream-ext/receiverSetup";
import type { GateSource } from "@/stream-ext/settingGated";
import type { TextScaleDebug } from "@/stream-ext/textScale";

function vueGate(get: () => boolean): GateSource {
  return { get, subscribe: (cb) => watch(get, cb, { flush: "sync" }) };
}

export function installTextScaleDebug(debug: TextScaleDebug): () => void {
  if (typeof window === "undefined") return () => {};
  const page = window as typeof window & { __renderStreamTextScale?: TextScaleDebug };
  page.__renderStreamTextScale = debug;
  return () => {
    if (page.__renderStreamTextScale === debug) delete page.__renderStreamTextScale;
  };
}

export interface StreamExtensionsOptions {
  readonly settings: MirrorSettings;
  /** The seat's presentation width (the view-scale clamp's design width). */
  readonly presentationWidth: number;
  /** The page sends input: install all live modules and the pointer-target module. */
  readonly interactive?: boolean;
  readonly clientFlipbooks?: boolean;
  /** Frame lookup supplied by the page when client cards are enabled. */
  readonly frameOfSeq?: (seq: number) => number | undefined;
  readonly handTargets?: HandTargets;
  /** Includes the button's momentary press override, when mounted by an interactive stage. */
  readonly raiseHandCards?: () => boolean;
  readonly onHandPresent?: (present: boolean, covered: boolean) => void;
}

export interface StreamExtensions extends ReceiverExtensions {
  readonly clientCards: ClientCardsController | null;
}

export function buildStreamExtensions(options: StreamExtensionsOptions): StreamExtensions {
  const raiseHeldCard = vueGate(() => options.settings.raiseHeldCard);
  const raiseHandCards = options.raiseHandCards ?? (() => options.settings.raiseHandCards);
  const claimed = new Set<number>();
  const raisedHand = options.frameOfSeq ? createRaisedHandExtension(claimed) : undefined;
  const cardOptions = options.frameOfSeq && {
    frameOfSeq: options.frameOfSeq,
    handTargets: options.handTargets,
    ownership: raisedHand && {
      claimed,
      lift: (id: number) => raiseHandCards() ? raisedHand.holderLift(id) : undefined,
      restore(id: number) {
        if (raiseHandCards()) raisedHand.restoreHolder(id);
      }
    },
    raisedHand: raisedHand && {
      enabled: raiseHandCards,
      setLocalDragging: raisedHand.setLocalDragging
    },
    raiseHeldCard: raiseHeldCard.get,
    subscribeRaiseHeldCard: raiseHeldCard.subscribe
  };
  const cards = cardOptions ? createClientCardsExtension(cardOptions) : null;
  const built = buildReceiverExtensions({
    ...options,
    designWidth: options.presentationWidth,
    gate: vueGate,
    wrapConfirmState: reactive,
    installTextScaleDebug,
    raiseHandCards,
    raisedHand,
    claimedHolders: raisedHand && claimed,
    replaceHeldCard: cards?.extension
  });
  return { ...built, clientCards: cards?.controller ?? null, dragReturn: cards?.dragReturn ?? built.dragReturn };
}
