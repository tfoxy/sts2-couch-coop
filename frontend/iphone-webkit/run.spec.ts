import { spawnSync } from "node:child_process";
import { mkdtempSync, rmSync, writeFileSync } from "node:fs";
import { tmpdir } from "node:os";
import { delimiter, join } from "node:path";

import { expect, it } from "vitest";

it.skipIf(process.platform === "win32")("runs field-repro after a baseline failure and still exits unsuccessfully", () => {
  const bin = mkdtempSync(join(tmpdir(), "iphone-webkit-run-test-"));
  try {
    writeFileSync(join(bin, "playwright"), `#!/bin/sh
printf '%s\n' "$COUCHCOOP_IPHONE_PROFILE"
test "$COUCHCOOP_IPHONE_PROFILE" != baseline
`, { mode: 0o700 });
    const result = spawnSync(process.execPath, ["iphone-webkit/run.mjs"], {
      encoding: "utf8",
      env: {
        ...process.env,
        PATH: `${bin}${delimiter}${process.env.PATH}`,
        COUCHCOOP_E2E_REAL_URL: "",
        COUCHCOOP_ALLOW_REAL_GAME: "",
        COUCHCOOP_IPHONE_ARTIFACT_DIR: ""
      }
    });
    expect(result.stdout.trim().split("\n")).toEqual(["baseline", "field-repro"]);
    expect(result.status).toBe(1);
    expect(result.stderr).toContain("baseline: playwright exited 1");
  } finally {
    rmSync(bin, { recursive: true, force: true });
  }
});
