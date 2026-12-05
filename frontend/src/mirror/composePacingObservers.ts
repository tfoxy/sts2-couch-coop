import type { RenderStreamClientOptions } from "@scenewire/render-stream-client";

type PacingObserver = NonNullable<RenderStreamClientOptions["pacingObserver"]>;

export function composePacingObservers(...observers: (PacingObserver | undefined)[]): PacingObserver | undefined {
  const active = observers.filter(observer => observer !== undefined);
  if (active.length === 0) return undefined;

  function notify(call: (observer: PacingObserver) => void): void {
    for (const observer of active) {
      try {
        call(observer);
      } catch {
        // A diagnostic listener must leave the other observers and playback running.
      }
    }
  }

  return {
    onTransaction: info => notify(observer => observer.onTransaction?.(info)),
    onPresent: info => notify(observer => observer.onPresent?.(info)),
    onSlot: info => notify(observer => observer.onSlot?.(info))
  };
}
