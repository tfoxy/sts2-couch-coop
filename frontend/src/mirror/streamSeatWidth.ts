import { watch, type Ref } from "vue";
import type { MirrorSettings } from "./mirrorSettings";

export function streamSeatWidth(aspect: number | undefined): number {
  if (aspect === undefined || !Number.isFinite(aspect) || aspect < 0.25 || aspect > 5) return 1920;
  let width = Math.max(1920, Math.round(aspect * 1080));
  width -= width % 2;
  // Match the seat's float32 expand-stretch check. Its configured cap is host-side.
  while (width > 1920 && Math.floor(Math.fround(1080 * Math.fround(width / 1080))) !== width) width -= 2;
  return width;
}

/** Track only the current connected request and send one update when resizing settles. */
export function useStreamSeatWidth(options: {
  request: () => { lastSentWidth: number } | null;
  surface: Ref<HTMLElement | null>;
  settings: Pick<MirrorSettings, "stretchEnabled" | "safeAreaPaddingEnabled">;
  aspect: () => number | undefined;
  send: (aspect: number | undefined) => void;
}): void {
  watch([options.request, options.surface], ([request, surface], _, onCleanup) => {
    if (!request || !surface) return;
    let timer: ReturnType<typeof setTimeout> | null = null;
    const cancel = () => {
      if (timer !== null) clearTimeout(timer);
      timer = null;
    };
    const update = () => {
      cancel();
      if (options.request() !== request) return;
      const aspect = options.aspect();
      const width = streamSeatWidth(aspect);
      if (width === request.lastSentWidth) return;
      request.lastSentWidth = width;
      options.send(aspect);
    };
    const stopSettings = watch(
      [() => options.settings.stretchEnabled, () => options.settings.safeAreaPaddingEnabled],
      update, { flush: "sync" }
    );
    const observer = typeof ResizeObserver === "undefined" ? null : new ResizeObserver(() => {
      cancel();
      timer = setTimeout(update, 400);
    });
    observer?.observe(surface);
    onCleanup(() => {
      stopSettings();
      observer?.disconnect();
      cancel();
    });
  }, { immediate: true, flush: "post" });
}
