import { computed, shallowRef, watch, type Ref } from "vue";

import { shouldUseFixedChrome, usePortraitViewport } from "@/composables/usePortraitViewport";
import { translate as t } from "@/i18n";
import { isHostOnlyMirrorMode, shouldWatchHostStream, type JoinInfo } from "@/join/joinModel";
import type { MirrorClient, MirrorClientStatus } from "@/mirror/mirrorClient";
import type MirrorView from "@/mirror/MirrorView.vue";
import { sceneAblation } from "@/mirror/sceneAblation";
import type { MirrorState } from "@/mirror/sceneTree";
import type { BrowserSessionEnvelope, MirrorScreenKind } from "@/protocol/browserEnvelope";

export function useMirrorRenderer(options: {
  readonly activeClient: MirrorClient;
  readonly hostClient: MirrorClient;
  readonly unmounted: boolean;
  joined: Readonly<Ref<boolean>>;
  directView: Readonly<Ref<boolean>>;
  runFinished: Readonly<Ref<boolean>>;
  status: Readonly<Ref<MirrorClientStatus>>;
  revision: Readonly<Ref<number>>;
  joinSession: Readonly<Ref<BrowserSessionEnvelope | null>>;
  hostSession: Readonly<Ref<BrowserSessionEnvelope | null>>;
  joinInfo: Readonly<Ref<JoinInfo>>;
  mirrorScreen: Readonly<Ref<MirrorScreenKind | null>>;
  pendingName: Readonly<Ref<string | null>>;
  urlSeatIntent: Readonly<Ref<boolean>>;
  mirrorState: Readonly<Ref<MirrorState>>;
  presentationTarget: Readonly<Ref<{ source: MirrorClient; view: MirrorClient; attemptId: string } | null>>;
}) {
  const {
    joined, directView, runFinished, status, revision, joinSession, hostSession, joinInfo, mirrorScreen, pendingName, urlSeatIntent,
    mirrorState, presentationTarget
  } = options;

  const hasScene = () => mirrorState.value.orderedIds.length > 0;

  const mirrorView = shallowRef<InstanceType<typeof MirrorView> | null>(null);
  const mirrorSurface = shallowRef<HTMLElement | null>(null);
  const viewRendererState = computed(() => joinSession.value?.rendererState);

  // Tell the host once per connection that this viewer draws the game itself: it then keeps the screen at 16:9
  // for as long as the viewer stays. Only a renderer request's own socket can answer it.
  const registered = new WeakSet<MirrorClient>();
  function registerViewer(client: MirrorClient): void {
    if (client === options.hostClient || !joined.value || directView.value || client.status !== "connected"
      || !client.session) return;
    // A denied request is not delivered, so a later grant sends it.
    if (!client.hostAccess.allowed || registered.has(client)) return;
    registered.add(client);
    // Close admission synchronously, before the request can resize the shared seat.
    client.setSceneAdmission(false);
    client.sendRenderer("mirror");
    if (mirrorReturnRestored.value) client.setSceneAdmission(true);
  }

  // Capability can arrive after the first connected session. Only an admitted request spends the slot.
  watch(
    [joined, directView, status, joinSession, hostSession],
    () => registerViewer(options.activeClient)
  );

  // Host-only screens request a watch without choosing a seat. Authorization remains server-owned.
  // Multiplayer pickers and pending joins stay coordination-only. Watch intent registers mirror demand even
  // while presentation readiness holds scene admission.
  const wantsHostStream = computed(() =>
    !runFinished.value && sceneAblation.streamsScene && shouldWatchHostStream(
      joinInfo.value, pendingName.value, mirrorScreen.value, joined.value, directView.value, urlSeatIntent.value
    ) && (joined.value || directView.value || isHostOnlyMirrorMode(mirrorScreen.value))
  );
  const hostAccess = computed(() => joinSession.value?.hostAccess);
  const hostAccessBlocked = computed(() => !hostAccess.value?.allowed);
  // Watch intent can request restoration while scene admission waits for a settled mirror presentation.
  const mirrorReturnRestored = computed(() => {
    const state = viewRendererState.value;
    if (state?.presentationEpoch !== undefined) return state.presentationReady === true
      && state.presentationWidth === 1920 && state.presentationHeight === 1080;
    return directView.value || state?.restoreComplete !== false;
  });
  // Without host capture, the watch grant can deliver a keyframe before the direct-view join reply.
  watch([mirrorReturnRestored, joinSession, hostSession], ([on]) => options.activeClient.setSceneAdmission(on), { flush: "sync" });
  const mirrorSceneReady = computed(() => {
    void revision.value;
    const epoch = viewRendererState.value?.presentationEpoch;
    return mirrorReturnRestored.value && !hostAccessBlocked.value
      && options.activeClient.sceneGeneration === hostAccess.value?.generation
      && (epoch === undefined || options.activeClient.scenePresentationEpoch === epoch);
  });
  const showScene = computed(() =>
    sceneAblation.rendersScene && revision.value >= 0 && hasScene()
    && (joined.value || directView.value || wantsHostStream.value)
  );

  // DROP THE SURFACE GRADIENT WHILE IT IS COVERED (see `.game-surface.surface-covered` in @/styles.css for the
  // mechanism and the measurement). `showScene` is the whole condition on purpose: it is the SAME expression that
  // shows MirrorView, whose root `.mirror-frame` is the opaque `#000` full-bleed fill doing the covering, so the
  // class and the cover it depends on can never be one render apart. Nothing here is backend-specific — the DOM arm
  // is covered by that same frame.
  //
  const surfaceCovered = showScene;

  // ---- WHERE THE BROWSER CHROME LIVES ----------------------------------------------------------------
  //
  // Two placements for the SAME pair of controls (settings gear + fullscreen):
  //   * FIXED browser-space chrome — 44px, `position: fixed`, top centre. Never moves, never scales.
  //   * IN-PICTURE — 80x80 design px inside the mirror stage, so it sits in the game's own TopBar and scales with it.
  //
  // In LANDSCAPE the in-stage placement is right: the stage fills the screen, the buttons land beside the game's
  // own top-bar icons and read as part of the UI. In PORTRAIT it is wrong twice over — the stage is letterboxed to
  // a strip, so an 80px design button shrinks to a fraction of a finger and MOVES with the letterbox every time the
  // viewport changes. The fullscreen button is the worst case, because pressing it is also what rotates the phone:
  // the control that gets you out of portrait must not itself be hard to hit in portrait.
  //
  // So in portrait the pair keeps EXACTLY the pre-game screen's placement — same fixed 44px chrome, same spot —
  // and a player who joins from the picker watches nothing move.
  const { isPortrait: isPortraitViewport } = usePortraitViewport();
  // The truth table itself is `shouldUseFixedChrome`, so it can be tested without mounting a whole scene.
  const showFixedChrome = computed(() => shouldUseFixedChrome(showScene.value, isPortraitViewport.value));
  // The in-picture pair is the complement.
  const showStageChrome = computed(() => showScene.value && !showFixedChrome.value);

  // Watch intent is independent of whether a compatible scene can be admitted yet. Apply it to replacement
  // connections too: a fresh seat socket can start watching even when the previous socket's intent was false.
  watch([wantsHostStream, joinSession], ([on]) => options.activeClient.sendWatch(on), { immediate: true });

  function onSceneRenderError(attemptId: string, error: unknown): void {
    const target = presentationTarget.value;
    if (target?.attemptId === attemptId && target.view === options.activeClient) {
      target.source.sendClientViewError(attemptId, error);
    }
  }

  return {
    mirrorView, mirrorSurface, showScene, mirrorSceneReady, surfaceCovered, wantsHostStream, hostAccess,
    hostAccessBlocked, showFixedChrome, showStageChrome, onSceneRenderError, viewRendererState
  };
}
