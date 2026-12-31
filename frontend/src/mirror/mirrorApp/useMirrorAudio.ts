import { computed, ref, watch, type Ref } from "vue";

import { createAudioEngine, type AudioEngineHandle } from "@/audio/audioEngine";
import { audioTakeIndexUrl, buildAudioHostWebSocketUrl, buildAudioRenderWebSocketUrl, buildAudioSeatWebSocketUrl } from "@/mirror/mirrorClient";
import { mirrorSettings } from "@/mirror/mirrorSettings";
import type { BrowserHostAccess } from "@/protocol/browserEnvelope";

export type AudioRoute = { kind: "seat"; route: string | number } | { kind: "host" } | null;

export function useMirrorAudio({
  joined, directView, audioRoute, hostAccess
}: {
  joined: Readonly<Ref<boolean>>;
  directView: Readonly<Ref<boolean>>;
  audioRoute: Readonly<Ref<AudioRoute>>;
  hostAccess: Readonly<Ref<BrowserHostAccess | undefined>>;
}) {
  const audioUnavailable = ref(false);
  let audioEngine: AudioEngineHandle | null = null;
  let audioEngineIdentity: string | null = null;
  let audioGestureListener: (() => void) | null = null;
  let audioUnlockingEngine: AudioEngineHandle | null = null;
  let audioVisibilityGeneration = 0;
  let hostLaneGeneration: number | null = null;
  const hasView = computed(() => joined.value || directView.value);

  function stopAudioEngine(): void {
    hostLaneGeneration = null;
    audioEngine?.dispose(); audioEngine = null;
    audioEngineIdentity = null;
    audioUnlockingEngine = null;
    if (audioGestureListener) document.removeEventListener("pointerdown", audioGestureListener, true);
    audioGestureListener = null;
  }

  function armAudioGesture(): void {
    if (audioGestureListener || typeof document === "undefined") return;
    const unlockFromGesture = unlockAudioFromGesture;
    audioGestureListener = unlockFromGesture;
    document.addEventListener("pointerdown", unlockFromGesture, true);
  }

  function reopenHostAudioLane(): void {
    const access = hostAccess.value;
    if (hostLaneGeneration === null || !access?.allowed || access.generation <= hostLaneGeneration) return;
    // The grant and the close arrive on different sockets. Record the grant only once a lane starts.
    if (audioEngine?.reopenSeatLane()) hostLaneGeneration = access.generation;
  }
  watch(hostAccess, reopenHostAudioLane, { flush: "sync" });

  watch([() => mirrorSettings.audio, hasView, audioRoute], ([enabled, viewing, target]) => {
    audioUnavailable.value = false;
    if (!enabled || !viewing || target === null || typeof document === "undefined") { stopAudioEngine(); return; }
    if (target.kind === "seat" && typeof target.route !== "string") {
      stopAudioEngine(); audioUnavailable.value = true; return;
    }
    const seatUrl = target.kind === "host" ? buildAudioHostWebSocketUrl() : buildAudioSeatWebSocketUrl(target.route);
    const identity = target.kind === "host" ? "host" : "seat";
    if (audioEngine && audioEngineIdentity === identity) {
      if (identity === "seat") audioEngine.setSeatUrl(seatUrl);
      return;
    }
    stopAudioEngine();
    audioEngineIdentity = identity;
    audioEngine = createAudioEngine({
      seatUrl, renderUrl: buildAudioRenderWebSocketUrl(), indexUrl: audioTakeIndexUrl(),
      onUnavailable: () => { audioUnavailable.value = true; },
      onSeatLaneClosed: target.kind === "host" ? reopenHostAudioLane : undefined
    });
    // Capture phase only starts WebAudio; it does not prevent or rewrite the viewer's gameplay gesture.
    armAudioGesture();
  }, { flush: "sync" });

  function unlockAudioFromGesture(): void {
    const engine = audioEngine;
    if (!engine || audioUnlockingEngine === engine || document.visibilityState !== "visible") return;
    const visibilityGeneration = audioVisibilityGeneration;
    audioUnlockingEngine = engine;
    audioUnavailable.value = false;
    void (async () => {
      try {
        const ok = await engine.unlock();
        if (audioEngine !== engine) return;
        if (ok) {
          if (document.visibilityState !== "visible" || visibilityGeneration !== audioVisibilityGeneration) return;
          if (audioRoute.value?.kind === "host") hostLaneGeneration = hostAccess.value?.generation ?? -1;
          engine.start();
          if (audioGestureListener) document.removeEventListener("pointerdown", audioGestureListener, true);
          audioGestureListener = null;
        } else audioUnavailable.value = true;
      } catch {
        if (audioEngine === engine) audioUnavailable.value = true;
      } finally {
        if (audioUnlockingEngine === engine) audioUnlockingEngine = null;
      }
    })();
  }

  function onAudioVisibilityChange(): void {
    if (document.visibilityState !== "visible") {
      audioVisibilityGeneration++;
      hostLaneGeneration = null;
      audioEngine?.stop();
    }
    // A hidden-tab resume requires another user gesture to satisfy mobile autoplay policy.
    else if (mirrorSettings.audio && hasView.value && audioRoute.value !== null) armAudioGesture();
  }
  if (typeof document !== "undefined") document.addEventListener("visibilitychange", onAudioVisibilityChange);

  return { audioUnavailable, stopAudioEngine, unlockAudioFromGesture, onAudioVisibilityChange };
}
