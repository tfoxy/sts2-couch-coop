// @vitest-environment node
import { resolve } from "node:path";

import { afterEach, expect, it, vi } from "vitest";

const { spawnSync, readFileSync } = vi.hoisted(() => ({ spawnSync: vi.fn(), readFileSync: vi.fn() }));
vi.mock("node:child_process", () => ({ spawnSync }));
vi.mock("node:fs", () => ({
  mkdirSync: vi.fn(),
  mkdtempSync: () => resolve("dump/.sequences-test"),
  readFileSync,
  rmSync: vi.fn(),
  writeFileSync: vi.fn()
}));

const rec = resolve("capture.rs19");
const originalArgv = process.argv;
const originalExitCode = process.exitCode;

async function dump(...args) {
  process.argv = ["node", "render-stream-dump.mjs", "--rec", rec, "--out", "dump", ...args];
  const stderr = vi.spyOn(console, "error").mockImplementation(() => {});
  vi.spyOn(console, "log").mockImplementation(() => {});
  await import("../../../../scripts/render-stream-dump.mjs");
  return { exitCode: process.exitCode, stderr };
}

afterEach(() => {
  process.argv = originalArgv;
  process.exitCode = originalExitCode;
  vi.restoreAllMocks();
  vi.resetAllMocks();
  vi.resetModules();
});

it("reports how to recover when the recording starts at a later full transaction", async () => {
  spawnSync.mockReturnValue({ status: 1, stderr: "", stdout: `${rec}\tseq-gap\trecord at offset 5465: seq 5, expected 1\n` });

  const { exitCode, stderr } = await dump();

  expect(exitCode).toBe(1);
  expect(stderr).toHaveBeenCalledWith(expect.stringContaining("later full transaction after a resync"));
  expect(stderr).toHaveBeenCalledWith(expect.stringContaining("no client-snapshot mode"));
  expect(stderr).toHaveBeenCalledWith(expect.stringContaining("Reload the page before recording"));
});

it("rejects a request that contains both available and missing sequences", async () => {
  spawnSync
    .mockReturnValueOnce({ status: 0, stderr: "", stdout: `${rec}\tok\t\n` })
    .mockReturnValueOnce({ status: 0, stderr: "", stdout: "state-dump: 1 states\n" })
    .mockReturnValueOnce({ status: 0, stderr: "", stdout: "" });
  readFileSync
    .mockReturnValueOnce('{"rows":{},"seen":{},"full_records":0,"delta_records":0}')
    .mockReturnValueOnce('{"type":"transaction","seq":1}\n');

  const { exitCode, stderr } = await dump("--seqs", "1,99999,100000");

  expect(exitCode).toBe(1);
  expect(stderr).toHaveBeenCalledWith(expect.stringContaining("Missing state for requested sequences 99999, 100000"));
});
