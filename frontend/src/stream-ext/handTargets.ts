import type { BrowserHandTarget } from "@/protocol/browserEnvelope";

export interface HandTargets {
  isSingleTarget(instanceId: string): boolean | undefined;
  onChange(listener: () => void): () => void;
}

export function createHandTargets(): HandTargets & { replace(holders: readonly BrowserHandTarget[]): void } {
  let targets = new Map<string, boolean>();
  const listeners = new Set<() => void>();
  return {
    isSingleTarget: (instanceId) => targets.get(instanceId),
    onChange(listener) {
      listeners.add(listener);
      return () => { listeners.delete(listener); };
    },
    replace(holders) {
      if (holders.length === targets.size && holders.every(({ instanceId, single }) => targets.get(instanceId) === single)) return;
      targets = new Map(holders.map(({ instanceId, single }) => [instanceId, single]));
      for (const listener of listeners) listener();
    }
  };
}
