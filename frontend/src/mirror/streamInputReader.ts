import { reactive } from "vue";

import { pointerTargetResolver, type RenderStreamClient, type RenderStreamPointerTargetResolver } from "@scenewire/render-stream-client";
import type { WorkerRenderStreamClient } from "@scenewire/render-stream-client/worker";

import type { RewardFocusSnapshot } from "@/mirror/renderer/contracts";
import type { ConfirmTapControl, ConfirmTapController, ConfirmTapHit, ConfirmTapPublication, StreamConfirmState } from "@/stream-ext/confirmTap";
import type { HeldCardControl, HeldCardController } from "@/stream-ext/heldCard";
import { DRAG_RETURN_ID, type DragReturnPicture, type DragReturnSource } from "@/stream-ext/dragReturn";
import { POINTER_TARGETS_ID, type PointerTargetHit, type PointerTargetModule } from "@/stream-ext/pointerTargets";

const CONFIRM_TAP_ID = "couchcoop.confirmTap";
const HELD_CARD_ID = "couchcoop.heldCard";

type TouchPolicy = Pick<PointerTargetModule, "touchTargetFor" | "isCrystalSphereCell" | "isEndTurn" | "subscribeRewardFocus">;

export interface StreamInputReader {
  readonly heldCard?: Pick<HeldCardController, "handCardFor" | "setHeld">;
  readonly confirmTap?: Pick<ConfirmTapController, "classify" | "show" | "hide" | "commit" | "state">;
  readonly touchPolicy?: TouchPolicy;
  readonly resolveTarget?: RenderStreamPointerTargetResolver;
  readonly dragReturn?: DragReturnSource;
}

type DirectModules = {
  readonly heldCard?: HeldCardController | null;
  readonly confirmTap?: ConfirmTapController | null;
  readonly pointerTargets?: TouchPolicy & Pick<PointerTargetModule, "climb"> | null;
  readonly dragReturn?: DragReturnSource | null;
};

export function createDirectStreamInputReader(modules: DirectModules, client: RenderStreamClient | null): StreamInputReader {
  let resolve: RenderStreamPointerTargetResolver | null = null;
  if (client && modules.pointerTargets) {
    try {
      resolve = pointerTargetResolver(client, { climb: modules.pointerTargets.climb });
    } catch {
      // A client without the Scenewire resolver can still send coordinates.
    }
  }
  return {
    heldCard: modules.heldCard ?? undefined,
    confirmTap: modules.confirmTap ?? undefined,
    touchPolicy: modules.pointerTargets ?? undefined,
    resolveTarget: modules.pointerTargets ? resolve ?? (() => null) : undefined,
    dragReturn: modules.dragReturn ?? undefined
  };
}

export function createClientStreamInputReader(client: WorkerRenderStreamClient): StreamInputReader & { dispose(): void } {
  const state = reactive<StreamConfirmState>({ targetId: null, kind: null, rect: null, belowOverlay: false });
  const emptyState = { ...state };
  let requested: { id: number; kind: StreamConfirmState["kind"] } | null = null;
  let confirmedRelic: number | null = null;
  let resolve: RenderStreamPointerTargetResolver | undefined;

  const confirmControl = (message: ConfirmTapControl) => client.control(CONFIRM_TAP_ID, message);
  function clearConfirm(): void {
    requested = null;
    Object.assign(state, emptyState);
  }
  function hide(): void {
    if (requested === null) return;
    clearConfirm();
    confirmControl({ op: "hide" });
  }
  const stopConfirm = client.onPublished((id) => {
    if (id !== CONFIRM_TAP_ID || requested === null) return;
    const published = client.published<ConfirmTapPublication>(id);
    if (published?.targetId === requested.id && published.kind === requested.kind) {
      state.targetId = published.targetId;
      state.kind = published.kind;
      state.rect = published.rect;
      state.belowOverlay = published.belowOverlay;
    } else {
      Object.assign(state, emptyState);
    }
  });

  return {
    dragReturn: {
      holderFor: (item) => client.hitAnnotation<number>(DRAG_RETURN_ID, item),
      watch(holder, observe) {
        const stop = client.onPublished((id) => {
          if (id !== DRAG_RETURN_ID) return;
          const picture = client.published<DragReturnPicture | null>(id);
          if (picture !== undefined) observe(picture);
        });
        client.control(DRAG_RETURN_ID, holder);
        return () => {
          stop();
          client.control(DRAG_RETURN_ID, null);
        };
      }
    },
    heldCard: {
      handCardFor: (item) => client.hitAnnotation<number>(HELD_CARD_ID, item),
      setHeld(item, gameY, mode, pressGameY) {
        client.control(HELD_CARD_ID, { op: "setHeld", item, gameY, mode, pressGameY } satisfies HeldCardControl);
      }
    },
    confirmTap: {
      state,
      classify: (item) => client.hitAnnotation<ConfirmTapHit>(CONFIRM_TAP_ID, item),
      show(id, kind) {
        if (kind === "relic" && id === confirmedRelic) { hide(); return; }
        if (requested?.id !== id || requested.kind !== kind) Object.assign(state, emptyState);
        requested = { id, kind };
        confirmControl({ op: "show", id, kind });
      },
      hide,
      commit() {
        const id = state.targetId;
        const published = client.published<ConfirmTapPublication>(CONFIRM_TAP_ID);
        if (id === null || published?.targetId !== id || !published.eligible || state.belowOverlay) {
          hide();
          return false;
        }
        if (state.kind === "relic") confirmedRelic = id;
        clearConfirm();
        confirmControl({ op: "commit", id });
        return true;
      }
    },
    touchPolicy: {
      touchTargetFor: (item) => client.hitAnnotation<PointerTargetHit>(POINTER_TARGETS_ID, item)?.touchTarget ?? null,
      isCrystalSphereCell: (item) => client.hitAnnotation<PointerTargetHit>(POINTER_TARGETS_ID, item)?.crystalSphereCell === true,
      isEndTurn: (item) => client.hitAnnotation<PointerTargetHit>(POINTER_TARGETS_ID, item)?.endTurn ?? false,
      subscribeRewardFocus(listener) {
        const update = () => listener(client.published<RewardFocusSnapshot>(POINTER_TARGETS_ID) ?? { screenId: null, rows: [] });
        update();
        return client.onPublished((id) => { if (id === POINTER_TARGETS_ID) update(); });
      }
    },
    resolveTarget(x, y) {
      // The worker announces its setup's pointer targets after it adopts the canvas.
      if (!resolve) {
        try { resolve = pointerTargetResolver(client); } catch { return null; }
      }
      return resolve(x, y);
    },
    dispose: stopConfirm
  };
}
