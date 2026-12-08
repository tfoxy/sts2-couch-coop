// `localStorage` where it exists, or null. ACCESS itself can throw (private-mode Safari, a sandboxed frame, some
// embedded webviews, a partitioned or blocked context), not just a later write, so every caller that wants the
// real storage goes through this one guarded read.
export function safeLocalStorage(): Storage | null {
  try {
    return typeof localStorage === "undefined" ? null : localStorage;
  } catch {
    return null;
  }
}
