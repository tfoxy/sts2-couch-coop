import { computed, defineAsyncComponent, ref, shallowRef, watch, type Component, type Ref } from "vue";

import { shouldUseFixedChrome, usePortraitViewport } from "@/composables/usePortraitViewport";
import { translate as t } from "@/i18n";
import { isHostOnlyMirrorMode, shouldWatchHostStream, type JoinInfo } from "@/join/joinModel";
import { staticBackgroundIdentity } from "@/mirror/hostStaticBackground";
import type { MirrorClient, MirrorClientStatus } from "@/mirror/mirrorClient";
import { mirrorSettings } from "@/mirror/mirrorSettings";
import type MirrorView from "@/mirror/MirrorView.vue";
import {
  currentSeatRendererRequestFor,
  RENDER_STREAM_STAGE_LOAD_TIMEOUT_MS,
  streamSeatAspect,
  parseLanOffer,
  renderStreamAvailability,
  renderStreamConnectionKey,
  renderStreamContext,
  sessionRenderStreamEndpoint,
  stopRenderStream,
  syncRuntimeRenderer
} from "@/mirror/renderStreamAvailability";
import { renderStreamCoreConfig } from "@/mirror/renderStreamCore";
import { importRenderStreamStage } from "@/mirror/renderStreamStageLoader";
import { sceneAblation } from "@/mirror/sceneAblation";
import type { MirrorState } from "@/mirror/sceneTree";
import { streamSeatWidth, useStreamSeatWidth } from "@/mirror/streamSeatWidth";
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
  onFirstSceneFramePresented: (attemptId: string) => void;
  pushServerSettings: (client: MirrorClient) => boolean;
}) {
  const {
    joined, directView, runFinished, status, revision, joinSession, hostSession, joinInfo, mirrorScreen, pendingName, urlSeatIntent,
    mirrorState, presentationTarget, onFirstSceneFramePresented, pushServerSettings
  } = options;

  const hasScene = () => mirrorState.value.orderedIds.length > 0;

  // ---- "Use new renderer (Beta)" -------------------------------------------------------------------------------
  //
  // Retain compatible mirror geometry while the stream warms up, with admission and input closed before the
  // request. The seat socket keeps carrying session, settings, input and audio throughout the handover.
  const streamRendererOn = computed(() => mirrorSettings.runtimeRenderer === "stream");
  const mirrorRequestPending = ref(false);
  const mirrorView = shallowRef<InstanceType<typeof MirrorView> | null>(null);
  const holdMirrorForStream = ref(false);
  const seatRendererDemand = ref<"stream" | "mirror">("mirror");
  watch(streamRendererOn, (on) => {
    holdMirrorForStream.value = on && mirrorView.value !== null;
    renderStreamContext.firstFrame = false;
  }, { flush: "sync" });
  // Loaded on first use: a viewer who never switches the beta on never downloads the client. A chunk that fails or
  // stalls (a flaky phone on the LAN) would leave nothing drawn and no `failed` ever emitted, so the load falls back
  // like a failed stream: `stopRenderStream("stage-load-failed: …")`, MirrorView mounts and completes the join. Vue's
  // own `timeout` / `onError` cannot do this (its timeout never reaches `onError`, and `fail()` rethrows through the
  // app error handler), so the loader settles itself with an inert component and reports through the stop reason.
  // RENDER_STREAM_STAGE_LOAD_TIMEOUT_MS is sized for one chunk over a slow phone link.
  function loadRenderStreamStage(attempt: number): Promise<Component> {
    return new Promise<Component>((resolve) => {
      let settled = false;
      const stop = (detail: string): void => {
        if (settled) return;
        settled = true;
        clearTimeout(timer);
        // Only this attempt's own failure counts: a stopped stream (any reason) or a newer attempt owns the state.
        if (!options.unmounted && attempt === stageAttempt.value && renderStreamContext.stopped === null) {
          onRenderStreamFailed(`stage-load-failed: ${detail}`, attempt);
        }
        resolve(inertStage);
      };
      const timer = setTimeout(
        () => stop(`timed out after ${RENDER_STREAM_STAGE_LOAD_TIMEOUT_MS / 1000}s`),
        RENDER_STREAM_STAGE_LOAD_TIMEOUT_MS
      );
      importRenderStreamStage().then(
        (module) => {
          if (settled) return;
          settled = true;
          clearTimeout(timer);
          resolve(module.default);
        },
        (error: unknown) => stop(error instanceof Error ? error.message : String(error))
      );
    });
  }
  const inertStage: Component = { render: () => null };
  // Vue caches a loader's result for the life of the wrapper, a failed one included, so every attempt gets a wrapper
  // of its own: "Try again" (`stopped` back to null) bumps this and the next mount imports afresh.
  const stageAttempt = ref(0);
  const streamStageReady = ref(false);
  // Keep the capability on the socket that owns the accepted stream so its retraction follows the same route.
  let streamFlipbookClient: MirrorClient | null = null;
  function setStreamFlipbookClient(next: MirrorClient | null): void {
    if (streamFlipbookClient === next) return;
    streamFlipbookClient?.sendSettings({ streamClientFlipbooks: false });
    streamFlipbookClient = next;
    next?.sendSettings({ streamClientFlipbooks: true });
  }
  watch(stageAttempt, () => {
    streamStageReady.value = false;
    setStreamFlipbookClient(null);
  }, { flush: "sync" });
  const streamCallbacks = computed(() => {
    const attempt = stageAttempt.value;
    return {
      failed: (reason: string) => onRenderStreamStageFailed(reason, attempt),
      ended: () => onRenderStreamEnded(attempt),
      flipbooksReady: (ready: boolean) => {
        if (!options.unmounted && attempt === stageAttempt.value) setStreamFlipbookClient(ready ? options.activeClient : null);
      },
      frameReset: () => { if (!options.unmounted && attempt === stageAttempt.value) onStreamFrameReset(); },
      firstFrame: () => { if (attempt === stageAttempt.value) onStreamFirstFrame(); }
    };
  });
  const RenderStreamStage = computed(() => {
    const attempt = stageAttempt.value;
    return defineAsyncComponent(() => loadRenderStreamStage(attempt));
  });
  watch(() => renderStreamContext.stopped, (stopped) => { if (stopped === null) stageAttempt.value += 1; });
  // The stream's endpoint and core, while it is available. `core` is the served wasm (renderStreamCore.ts).
  const { core: renderStreamCore, textureTranscoder } = renderStreamCoreConfig();
  const renderStreamEndpoint = computed(() => {
    const availability = renderStreamAvailability.value;
    return availability.available ? availability.endpoint : null;
  });
  // Only the displayed endpoint owns first-frame history; a QA override ignores session descriptor changes.
  watch(() => renderStreamConnectionKey(renderStreamEndpoint.value), () => {
    renderStreamContext.firstFrame = false;
    if (renderStreamEndpoint.value !== null) holdMirrorForStream.value = hasScene();
  }, { flush: "sync" });
  const rendererRequests = new WeakMap<MirrorClient, {
    renderer: "stream" | "mirror"; retry: number; descriptorReceived: boolean; lastSentWidth: number;
  }>();
  const rendererRequestRevision = ref(0);
  // An end and rendererState arrive on independent sockets. Keep demand until a current presentation or the
  // explicitly requested session settles it; an unsolicited, queued session cannot declare this end terminal.
  const streamEndPending = shallowRef<{
    client: MirrorClient; request: object; requestId: string; endpoint: string; epoch: number | undefined; reason: string;
  } | null>(null);
  let streamEndSequence = 0;
  function cancelStaleStreamEnd(): void {
    const pending = streamEndPending.value;
    if (pending && (pending.client !== options.activeClient || options.activeClient.status !== "connected"
      || mirrorSettings.renderer !== "stream" || rendererRequests.get(options.activeClient) !== pending.request)) {
      streamEndPending.value = null;
    }
  }
  watch([status, () => mirrorSettings.renderer, rendererRequestRevision], cancelStaleStreamEnd, { flush: "sync" });
  const mirrorSurface = shallowRef<HTMLElement | null>(null);
  // A host's renderer state advertises its own capture; the seat LAN offer still describes seats only.
  const hostSelfStream = computed(() => hostSession.value?.rendererState !== undefined);
  const selfStreamingView = computed(() => directView.value && hostSelfStream.value);
  const rendererSession = computed(() => selfStreamingView.value ? hostSession.value : joined.value ? joinSession.value : null);
  const streamStaticBgSourceFor = computed(() => staticBackgroundIdentity(rendererSession.value?.staticBackground));
  const viewRendererState = computed(() => (selfStreamingView.value ? hostSession.value : joinSession.value)?.rendererState);
  watch([directView, hostSelfStream], ([direct, selfStream]) => {
    renderStreamContext.directView = direct;
    renderStreamContext.hostSelfStream = selfStream;
  }, { immediate: true });
  function rendererIsTransitioning(state: typeof renderStreamContext.rendererState): boolean {
    return state?.state === "arming" || (state?.presentationReady === false
      && ["arming", "disarming", "mirror", "armed"].includes(state.state));
  }
  watch(
    rendererSession,
    (session) => {
      if (session !== null) mirrorRequestPending.value = false;
      const next = sessionRenderStreamEndpoint(session?.renderStream);
      const state = session?.rendererState ?? null;
      // Layout can settle before capture publishes its descriptor, while the host is still arming.
      const transitioning = rendererIsTransitioning(state);
      const request = rendererRequests.get(options.activeClient);
      cancelStaleStreamEnd();
      const pending = streamEndPending.value;
      if (pending && session !== null) {
        const replaced = next !== null && (JSON.stringify(next) !== pending.endpoint
          || state?.presentationEpoch !== pending.epoch);
        if (transitioning || replaced) streamEndPending.value = null;
        else if (session.requestId === pending.requestId) {
          streamEndPending.value = null;
          onRenderStreamFailed(state?.state === "failed" ? state.reason ?? t("settings.newRendererFailed") : pending.reason);
        }
      }
      if (next !== null && request?.renderer === "stream") {
        request.descriptorReceived = true;
      }
      if (state?.state === "failed" && mirrorSettings.renderer === "stream") {
        onRenderStreamFailed(state.reason ?? t("settings.newRendererFailed"));
      } else if (next === null && (joined.value || selfStreamingView.value) && seatRendererDemand.value === "stream"
        && mirrorSettings.renderStreamUrl === null
        && request?.renderer === "stream" && request.descriptorReceived
        && !transitioning) {
        onRenderStreamFailed("descriptor gone");
      }
      if (session === null || (state?.state === "mirror" && next === null)) {
        renderStreamContext.returningToMirror = false;
      }
      const previousEpoch = renderStreamContext.rendererState?.presentationEpoch;
      if (previousEpoch !== state?.presentationEpoch) {
        renderStreamContext.firstFrame = false;
        if (renderStreamEndpoint.value !== null) holdMirrorForStream.value = hasScene();
      }
      renderStreamContext.rendererState = state;
      renderStreamContext.sessionEndpoint = next;
    },
    { immediate: true }
  );
  // A self-streaming direct view follows the host capture through the same stage as a joined seat.
  watch(
    () => (joined.value && !directView.value) || selfStreamingView.value,
    (on) => { renderStreamContext.seatJoined = on; },
    { immediate: true }
  );
  // The host's LAN offer appears on every host session while it has a capture (absent means none). Read before a join
  // too: it decides whether the checkbox can be switched on and whether the seat is asked for the stream.
  watch(
    hostSession,
    (session) => {
      if (session === null) return;
      renderStreamContext.lanOffer = parseLanOffer(session.renderStreamLan);
      renderStreamContext.hostUnavailableReason = session.renderStreamUnavailableReason ?? null;
    },
    { immediate: true }
  );
  // The stage's one ask after `unauthorized`: this seat's current descriptor, in a fresh `session`.
  function onRenderStreamRefresh(): void {
    options.activeClient.requestSession();
  }

  // A renderer request can only be answered by the socket that sent it.
  function clearPendingMirrorRequest(): void {
    mirrorRequestPending.value = false;
  }

  function requestSeatRenderer(client: MirrorClient, renderer: "stream" | "mirror"): void {
    const selfView = client === options.hostClient && selfStreamingView.value;
    if ((!selfView && (client === options.hostClient || !joined.value || directView.value)) || client.status !== "connected" || !client.session
      || mirrorSettings.renderStreamUrl !== null) return;
    if (renderer === "stream" && (renderStreamContext.stopped !== null
      || currentSeatRendererRequestFor("stream", mirrorSettings) !== "stream")) return;
    const previous = rendererRequests.get(client);
    // Denied choices are not delivered: keep the previous request so a grant retries the current choice.
    if (!client.hostAccess.allowed) return;
    const retry = renderStreamContext.retryRequest;
    if (previous?.renderer === renderer && (renderer === "mirror" || previous.retry === retry)) return;
    // A ready shared seat may still be awaiting this page's opt-in. Only a descriptor acknowledged on this
    // connection and request can later be withdrawn. An initial descriptor may already acknowledge the page;
    // subsequent attempts must receive a new session rather than inherit their predecessor's descriptor.
    const aspect = renderer === "stream" ? streamSeatAspect(mirrorSettings) : undefined;
    rendererRequests.set(client, { renderer, retry, lastSentWidth: streamSeatWidth(aspect),
      descriptorReceived: renderer === "stream" && previous === undefined
        && sessionRenderStreamEndpoint(client.session.renderStream) !== null });
    rendererRequestRevision.value++;
    // Close admission synchronously, before the request can resize the shared seat.
    client.setSceneAdmission(false);
    seatRendererDemand.value = renderer;
    if (renderer === "stream") {
      holdMirrorForStream.value = mirrorView.value !== null;
      renderStreamContext.firstFrame = false;
    } else if (previous?.renderer === "stream") {
      mirrorRequestPending.value = true;
    }
    renderStreamContext.returningToMirror = renderer === "mirror";
    syncRuntimeRenderer(mirrorSettings);
    client.sendRenderer(renderer, aspect);
    if (renderer === "mirror" && mirrorReturnRestored.value) client.setSceneAdmission(true);
  }

  useStreamSeatWidth({
    request: () => {
      void rendererRequestRevision.value;
      const request = rendererRequests.get(options.activeClient);
      return status.value === "connected" && options.activeClient.status === "connected" && request?.renderer === "stream"
        ? request : null;
    },
    surface: mirrorSurface,
    settings: mirrorSettings,
    aspect: () => streamSeatAspect(mirrorSettings),
    send: (aspect) => { options.activeClient.sendRenderer("stream", aspect); }
  });

  // Capability can arrive after the first connected session. Only an admitted, changed request spends a slot.
  watch(
    [joined, directView, status, joinSession, hostSession, () => mirrorSettings.renderer,
      () => currentSeatRendererRequestFor("stream", mirrorSettings), () => renderStreamContext.retryRequest,
      () => renderStreamContext.stopped],
    () => requestSeatRenderer(options.activeClient, mirrorSettings.renderer === "stream"
      && renderStreamContext.stopped === null && currentSeatRendererRequestFor("stream", mirrorSettings) === "stream"
      ? "stream" : "mirror")
  );

  // Host-only screens request a watch without choosing a seat. Authorization remains server-owned.
  // Multiplayer pickers and pending joins stay coordination-only. Watch intent registers mirror demand even
  // while presentation readiness holds scene admission; retaining old visuals for a stream never adds demand.
  const wantsHostStream = computed(() =>
    !runFinished.value && sceneAblation.streamsScene && shouldWatchHostStream(
      joinInfo.value, pendingName.value, mirrorScreen.value, joined.value, directView.value, urlSeatIntent.value
    ) && (joined.value || directView.value || isHostOnlyMirrorMode(mirrorScreen.value))
      // Host access is tied to watch intent; scene admission alone closes while its capture streams.
      && (directView.value || (mirrorSettings.renderStreamUrl !== null
        ? !streamRendererOn.value || holdMirrorForStream.value
        // A host-only viewer needs a watch to obtain its grant, even after a host stream disconnects.
        : !joined.value || seatRendererDemand.value === "mirror"))
  );
  // Confirm Tap art waits for the stream's first frame only where a stream can still arrive: a joined seat or a
  // self-streaming direct view. A stale request from a dropped connection must not hold back the mirror's art.
  const confirmSpritesDeferred = computed(() => streamRendererOn.value
    || (seatRendererDemand.value === "stream" && ((joined.value && !directView.value) || selfStreamingView.value)));
  // The stream shows where the scene would: on a granted view, once it has somewhere to connect.
  const showStream = computed(() =>
    streamRendererOn.value && (joined.value || directView.value) && renderStreamEndpoint.value !== null
    && renderStreamCore !== null && streamEndPending.value === null
  );
  // Retire a pending chunk load as soon as its stage is no longer wanted. A late rejection or timeout must not
  // turn an intentional switch back into a sticky failure.
  watch(showStream, (on) => { if (!on) stageAttempt.value += 1; }, { flush: "sync" });
  const hostAccess = computed(() => joinSession.value?.hostAccess);
  const hostAccessBlocked = computed(() => !hostAccess.value?.allowed);
  // Watch intent can request restoration while scene admission waits for a settled mirror presentation.
  const mirrorReturnRestored = computed(() => {
    if (mirrorRequestPending.value) return false;
    const state = viewRendererState.value;
    if (state?.presentationEpoch !== undefined) return state.presentationReady === true
      && state.presentationWidth === 1920 && state.presentationHeight === 1080;
    return mirrorSettings.renderStreamUrl !== null || directView.value
      || state?.restoreComplete !== false;
  });
  // Without host capture, the watch grant can deliver a keyframe before the direct-view join reply.
  const mirrorAdmissionAllowed = computed(() => mirrorReturnRestored.value
    && (mirrorSettings.renderStreamUrl !== null ? !streamRendererOn.value
      : (!joined.value && !hostSelfStream.value) || seatRendererDemand.value === "mirror"));
  watch([mirrorAdmissionAllowed, joinSession, hostSession], ([on]) => options.activeClient.setSceneAdmission(on), { flush: "sync" });
  const mirrorSceneReady = computed(() => {
    void revision.value;
    const epoch = viewRendererState.value?.presentationEpoch;
    return mirrorAdmissionAllowed.value && !hostAccessBlocked.value
      && options.activeClient.sceneGeneration === hostAccess.value?.generation
      && (epoch === undefined || options.activeClient.scenePresentationEpoch === epoch);
  });
  const mountMirrorScene = computed(() =>
    sceneAblation.rendersScene && revision.value >= 0 && hasScene()
    && (joined.value || directView.value || wantsHostStream.value)
  );
  const showScene = computed(() => mountMirrorScene.value && (!showStream.value || !renderStreamContext.firstFrame));

  // DROP THE SURFACE GRADIENT WHILE IT IS COVERED (see `.game-surface.surface-covered` in @/styles.css for the
  // mechanism and the measurement). `showScene` is the whole condition on purpose: it is the SAME expression that
  // shows MirrorView, whose root `.mirror-frame` is the opaque `#000` full-bleed fill doing the covering, so the
  // class and the cover it depends on can never be one render apart. Nothing here is backend-specific — the DOM arm
  // is covered by that same frame.
  //
  const surfaceCovered = computed(() => showScene.value || showStream.value);

  // ---- WHERE THE BROWSER CHROME LIVES ----------------------------------------------------------------
  //
  // Two placements for the SAME pair of controls (settings gear + fullscreen):
  //   * FIXED browser-space chrome — 44px, `position: fixed`, top centre. Never moves, never scales.
  //   * IN-PICTURE — 80x80 design/presentation px inside the mirror stage or over the stream canvas, so it sits
  //     in the game's own TopBar and scales with it.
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
  // Keep the fixed pair until the stream stage can place its own, including while its chunk is loading.
  // The truth table itself is `shouldUseFixedChrome`, so it can be tested without mounting a whole scene.
  const showFixedChrome = computed(() =>
    shouldUseFixedChrome(showScene.value || (showStream.value && streamStageReady.value), isPortraitViewport.value)
  );
  // The in-picture pair is the complement. During handover the visible mirror owns it; after the swap the stream
  // owns it, so there is only one gear anchoring the panel.
  const showStageChrome = computed(() => showScene.value && !showFixedChrome.value);
  const showStreamChrome = computed(() =>
    showStream.value && streamStageReady.value && !showScene.value && !showFixedChrome.value
  );

  // Push the stream's server settings before the stage connects. The mirror keeps its watch until the first
  // stream frame; returning to it restores its saved settings before the watch gate opens again.
  watch(
    () => mirrorSettings.runtimeRenderer,
    () => { if (joined.value || directView.value) pushServerSettings(options.activeClient); },
    { flush: "sync" }
  );
  // What renders follows the saved choice, availability and this session's stop (renderStreamAvailability.ts).
  watch(
    [() => mirrorSettings.renderer, renderStreamAvailability, () => renderStreamContext.stopped,
      () => renderStreamContext.returningToMirror, () => mirrorSettings.streamClientTweens],
    () => syncRuntimeRenderer(mirrorSettings),
    { immediate: true }
  );
  // A shared-view re-arm can retire a connecting socket before its rendererState arrives. The stage has
  // disposed that receiver; settle its failure like an end with one authoritative session refresh.
  function onRenderStreamStageFailed(reason: string, attempt: number): void {
    if (reason.startsWith("live-connect-failed: ") && reason !== "live-connect-failed: unauthorized") {
      onRenderStreamEnded(attempt, reason);
    } else onRenderStreamFailed(reason, attempt);
  }

  // A negotiated end may precede the host's re-arm notification; ask once before withdrawing stream demand.
  function onRenderStreamEnded(attempt: number, reason = "ended"): void {
    if (options.unmounted || attempt !== stageAttempt.value || renderStreamContext.stopped !== null) return;
    const request = rendererRequests.get(options.activeClient);
    if (mirrorSettings.renderStreamUrl !== null || request?.renderer !== "stream"
      || options.activeClient.status !== "connected" || renderStreamEndpoint.value === null) {
      onRenderStreamFailed(reason, attempt);
      return;
    }
    if (streamEndPending.value !== null) return;
    const requestId = `stream-end:${++streamEndSequence}`;
    streamEndPending.value = { client: options.activeClient, request, requestId,
      endpoint: JSON.stringify(renderStreamEndpoint.value), epoch: viewRendererState.value?.presentationEpoch, reason };
    options.activeClient.requestSession(requestId);
  }

  // A stopped stream falls back for the session; the saved renderer choice stays.
  function onRenderStreamFailed(reason: string, attempt = stageAttempt.value): void {
    if (options.unmounted || attempt !== stageAttempt.value || renderStreamContext.stopped !== null) return;
    stopRenderStream(reason, mirrorSettings);
    requestSeatRenderer(options.activeClient, "mirror");
  }

  // Watch intent is independent of whether a compatible scene can be admitted yet. Apply it to replacement
  // connections too: a fresh seat socket can start watching even when the previous socket's intent was false.
  // Renderer state is withheld before watch admission. Speculate from local capabilities; unsupported hosts
  // ignore the hint, and the admitted session reconciles it with an explicit renderer request.
  watch([wantsHostStream, joinSession], ([on]) => options.activeClient.sendWatch(on,
    options.activeClient === options.hostClient && mirrorSettings.renderer === "stream"
      && hostSession.value?.rendererState?.state !== "failed"
      && renderStreamContext.stopped === null && currentSeatRendererRequestFor("stream", mirrorSettings, true) === "stream"
      ? "stream" : undefined), { immediate: true });

  function onStreamFrameReset(): void {
    if (!showStream.value) return;
    renderStreamContext.firstFrame = false;
    holdMirrorForStream.value = hasScene();
  }
  // The new renderer's first drawn frame completes the join exactly as MirrorView's does: "the browser displays the
  // game" (the host's LoadingView step waits for it), credited to the attempt this view was bound for.
  function onStreamFirstFrame(): void {
    if (!showStream.value) return;
    renderStreamContext.firstFrame = true;
    holdMirrorForStream.value = false;
    const target = presentationTarget.value;
    if (target) onFirstSceneFramePresented(target.attemptId);
  }
  function onSceneRenderError(attemptId: string, error: unknown): void {
    const target = presentationTarget.value;
    if (target?.attemptId === attemptId && target.view === options.activeClient) {
      target.source.sendClientViewError(attemptId, error);
    }
  }

  return {
    RenderStreamStage, renderStreamCore, renderStreamEndpoint, textureTranscoder, rendererSession, viewRendererState,
    mirrorView, mirrorSurface, streamRendererOn, seatRendererDemand, holdMirrorForStream, streamCallbacks,
    streamStageReady, streamStaticBgSourceFor, mountMirrorScene, mirrorSceneReady, showScene, showStream, surfaceCovered,
    wantsHostStream, hostAccess, hostAccessBlocked, showFixedChrome, showStageChrome, showStreamChrome,
    onRenderStreamRefresh, setStreamFlipbookClient, onSceneRenderError, clearPendingMirrorRequest, confirmSpritesDeferred
  };
}
