import type { RecorderOptions, Recording } from "@scenewire/render-stream-client";

const MiB = 1024 * 1024;
const DEFAULT_BYTES = 64 * MiB;

declare global {
  interface Window {
    __couchRsRecording?: () => Recording | null;
    __couchRsRecordingBase64?: () => string | null;
  }
}

export function renderStreamRecorderOptions(search: string): RecorderOptions | undefined {
  if (!search.includes("rsRecord=1")) return undefined;
  const params = new URLSearchParams(search);
  if (params.get("rsRecord") !== "1") return undefined;
  const mib = Number(params.get("rsRecordMiB"));
  const bytes = mib * MiB;
  const cap = Number.isInteger(mib) && mib > 0 && Number.isSafeInteger(bytes) ? bytes : DEFAULT_BYTES;
  return { maxBytes: cap, maxResourceBytes: cap };
}

export function installRenderStreamRecordingHooks(readRecording: () => Recording | null): () => void {
  const readBase64 = () => {
    const bytes = readRecording()?.bytes;
    if (!bytes) return null;
    // Whole base64 blocks keep large exports within the browser's argument limit.
    const chunkSize = 3 * 8192;
    const chunks: string[] = [];
    for (let at = 0; at < bytes.length; at += chunkSize) {
      chunks.push(btoa(String.fromCharCode(...bytes.subarray(at, at + chunkSize))));
    }
    return chunks.join("");
  };
  window.__couchRsRecording = readRecording;
  window.__couchRsRecordingBase64 = readBase64;
  return () => {
    if (window.__couchRsRecording === readRecording) delete window.__couchRsRecording;
    if (window.__couchRsRecordingBase64 === readBase64) delete window.__couchRsRecordingBase64;
  };
}
