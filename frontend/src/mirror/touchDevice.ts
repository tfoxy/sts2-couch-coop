import { coarseOnlyPointer } from "@/browserCursor";
import { readMobileSignal } from "@/render/quality";

export function isTouchDevice({ coarseOnly, mobile }: { coarseOnly: boolean; mobile: boolean }): boolean {
  return coarseOnly || mobile;
}

export function isBrowserTouchDevice(): boolean {
  return isTouchDevice({
    coarseOnly: typeof window !== "undefined" && coarseOnlyPointer(),
    mobile: readMobileSignal()
  });
}
