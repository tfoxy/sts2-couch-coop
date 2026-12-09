import { computed, ref, watch, type Ref } from "vue";

import { createAudioEngine, type AudioEngineHandle } from "@/audio/audioEngine";
import { createStreamAudioEngine } from "@/audio/streamAudioEngine";
import { audioTakeIndexUrl, buildAudioRenderWebSocketUrl, buildAudioSeatWebSocketUrl } from "@/mirror/mirrorClient";
import { mirrorSettings } from "@/mirror/mirrorSettings";
import { sessionStreamAudioEndpoint } from "@/mirror/renderStreamAvailability";
import type { BrowserSessionEnvelope } from "@/protocol/browserEnvelope";

export function useMirrorAudio({
  joined, directView, audioRoute, rendererSession, reproParams
}: {
  joined: Readonly<Ref<boolean>>;
  directView: Readonly<Ref<boolean>>;
  audioRoute: Readonly<Ref<string | number | null>>;
  rendererSession: Readonly<Ref<BrowserSessionEnvelope | null>>;
  reproParams: URLSearchParams | null;
}) {
  const audioUnavailable = ref(false);
  let audioEngine: AudioEngineHandle | null = null;
  let audioEngineIdentity: string | null = null;
  let audioGestureListener: (() => void) | null = null;
  let audioUnlockingEngine: AudioEngineHandle | null = null;
  let audioVisibilityGeneration = 0;

  function stopAudioEngine(): void {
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

  const streamAudioEndpoint = computed(() => sessionStreamAudioEndpoint(
    mirrorSettings.runtimeRenderer, rendererSession.value?.renderStream));
  watch([() => mirrorSettings.audio, joined, audioRoute, () => JSON.stringify(streamAudioEndpoint.value)], ([enabled, isJoined, target]) => {
    audioUnavailable.value = false;
    if (!enabled || !isJoined || target === null || directView.value || typeof document === "undefined") { stopAudioEngine(); return; }
    if (typeof target !== "string") { stopAudioEngine(); audioUnavailable.value = true; return; }
    const seatUrl = buildAudioSeatWebSocketUrl(target);
    const stream = streamAudioEndpoint.value;
    const identity = stream ? JSON.stringify([target, stream]) : "legacy";
    if (audioEngine && audioEngineIdentity === identity) { if (!stream) audioEngine.setSeatUrl(seatUrl); return; }
    stopAudioEngine();
    audioEngineIdentity = identity;
    if (stream) {
      const demand = new URL(seatUrl);
      demand.searchParams.set("lane", "stream-audio");
      audioEngine = createStreamAudioEngine({ endpoint: stream, demandUrl: demand.href, seatUrl,
        audioDiag: reproParams?.get("audioDiag") === "1",
        onGestureRequired: armAudioGesture,
        onUnavailable: () => { audioUnavailable.value = true; } });
    } else audioEngine = createAudioEngine({
      seatUrl, renderUrl: buildAudioRenderWebSocketUrl(), indexUrl: audioTakeIndexUrl(),
      onUnavailable: () => { audioUnavailable.value = true; }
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
    if (document.visibilityState !== "visible") { audioVisibilityGeneration++; audioEngine?.stop(); }
    // A hidden-tab resume requires another user gesture to satisfy mobile autoplay policy.
    else if (mirrorSettings.audio && joined.value && audioRoute.value !== null) armAudioGesture();
  }
  if (typeof document !== "undefined") document.addEventListener("visibilitychange", onAudioVisibilityChange);

  return { audioUnavailable, stopAudioEngine, unlockAudioFromGesture, onAudioVisibilityChange };
}
