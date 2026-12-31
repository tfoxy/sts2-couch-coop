#!/usr/bin/env node
import assert from "node:assert/strict";
import { execFile, spawn } from "node:child_process";
import { once } from "node:events";
import { appendFileSync, mkdtempSync, readFileSync, rmSync, writeFileSync } from "node:fs";
import { tmpdir } from "node:os";
import { join } from "node:path";
import { createInterface } from "node:readline";
import { test } from "node:test";
import { fileURLToPath } from "node:url";
import { promisify } from "node:util";
import { makeTransport } from "./replay-ws-server.mjs";

const tool = fileURLToPath(new URL("./measure-still-particles.mjs", import.meta.url));
const self = fileURLToPath(import.meta.url);
const run = promisify(execFile);
const player = { id: "existing-player", name: "Seat", devices: 1, joinable: true };

// A separate process holding the screen settings and writing its own cumulative CPU time to its log.
// It uses the same session requests and diagnostic format as the mod, with no game or user data.
async function stub(log, trace, mode) {
  let still = mode !== "windowed";
  let closed = false;
  const { httpServer } = makeTransport(connection => {
    assert.equal(connection.url, "/client/session/control");
    const send = record => connection.send(JSON.stringify({ viewGeneration: 1, ...record }));
    connection.on("message", text => {
      const request = JSON.parse(text);
      if (request.type === "join") {
        assert.deepEqual(request, { type: "join", name: player.name, playerId: player.id, minor: 1,
          layer: "B", viewGeneration: 1, sessionVersion: 1, streamVersion: 24, shaderMode: "host" });
        send({ type: "seat", playerId: player.id });
      } else {
        assert.equal(request.type, "settings");
        assert.equal(request.viewGeneration, 1);
        assert.deepEqual(Object.keys(request.values), ["still_particles"]);
        assert.equal(typeof request.values.still_particles, "boolean");
        still = request.values.still_particles;
        appendFileSync(trace, JSON.stringify(still) + "\n");
        if (mode === "closed-control-no-log" && !still && !closed) {
          closed = true;
          connection.close();
          return;
        }
        const active = mode === "empty" || (mode === "lost-emitters" && !still) ? 0 : 3;
        const held = still || mode === "stuck-held" ? active : 0;
        const cpu = process.cpuUsage(); // microseconds, converted to .NET TimeSpan ticks
        const cpuTicks = (cpu.user + cpu.system) * 10;
        const monotonicMs = Number(process.hrtime.bigint() / 1_000_000n);
        const pid = process.pid + (mode === "wrong-pid" ? 1 : 0);
        appendFileSync(log, `[stream-particles] measurement pid=${pid} still=${Number(still)} armed=1 `
          + `active=${active} held=${held} cpuTicks=${cpuTicks} monotonicMs=${monotonicMs}\n`);
        if (mode === "closed-control" && !still && !closed) {
          closed = true;
          connection.close();
          return;
        }
      }
      send({ type: "settings", values: { still_particles: still } });
    });
  });
  httpServer.removeAllListeners("request");
  httpServer.on("request", (request, response) => {
    assert.equal(request.url, "/client/session/players.json");
    response.end(JSON.stringify({ players: [player] }));
  });
  httpServer.listen(0, "127.0.0.1");
  await once(httpServer, "listening");
  console.log(httpServer.address().port);
}

async function fixture(mode, check) {
  const scratch = mkdtempSync(join(tmpdir(), "cc-particle-measure-"));
  const log = join(scratch, "game.log"), trace = join(scratch, "requests.jsonl");
  writeFileSync(log, "[stream-particles] measurement pid=0 still=0 armed=0 active=0 held=0 cpuTicks=0 monotonicMs=0\n");
  writeFileSync(trace, "");
  const child = spawn(process.execPath, [self, "--stub", log, trace, mode], { stdio: ["ignore", "pipe", "inherit"] });
  const exited = once(child, "exit");
  const lines = createInterface({ input: child.stdout });
  try {
    const [port] = await once(lines, "line", { signal: AbortSignal.timeout(5000) });
    const result = await run(process.execPath, [tool, "--port", port, "--player-id", player.id,
      "--pid", String(child.pid), "--log", log, "--seconds", "0.05", "--settle-seconds", "0.02"],
    { timeout: 5000 }).then(result => ({ ...result, code: 0 }), error => error);
    const requests = readFileSync(trace, "utf8").trim().split("\n").filter(Boolean).map(JSON.parse);
    check(result, requests);
  } finally {
    lines.close();
    child.kill();
    await exited;
    rmSync(scratch, { recursive: true, force: true });
  }
}

if (process.argv[2] === "--stub") {
  await stub(...process.argv.slice(3));
} else {
  for (const mode of ["headless", "windowed"]) {
    test(`four alternating CPU-time legs and restoration (${mode})`, async () => {
      await fixture(mode, (result, requests) => {
        assert.equal(result.code, 0, result.stderr);
        const report = JSON.parse(result.stdout);
        const original = mode === "headless";
        assert.equal(report.initial.still, original);
        assert.equal(report.initial.active, 3);
        assert.deepEqual(report.legs.map(leg => leg.still), [true, false, true, false]);
        for (const leg of report.legs) {
          assert.equal(leg.start.held, leg.still ? 3 : 0);
          assert.equal(leg.end.held, leg.start.held);
          assert.ok(leg.cpuMs >= 0);
          assert.equal(leg.cpuMs, (leg.end.cpuTicks - leg.start.cpuTicks) / 10_000);
          assert.equal(leg.cpuPct, 100 * leg.cpuMs / leg.elapsedMs);
        }
        assert.equal(report.on.cpuMs, report.legs[0].cpuMs + report.legs[2].cpuMs);
        assert.equal(report.off.cpuMs, report.legs[1].cpuMs + report.legs[3].cpuMs);
        assert.deepEqual(requests, [original, true, true, true, false, false, false, true, true, true,
          false, false, false, original]);
      });
    });
  }
  test("no active emitters refuses before switching", async () => {
    await fixture("empty", (result, requests) => {
      assert.equal(result.code, 1);
      assert.match(result.stderr, /no active CPU emitters/);
      assert.deepEqual(requests, [true]);
      assert.equal(result.stdout, "");
    });
  });
  test("a different process refuses before switching", async () => {
    await fixture("wrong-pid", (result, requests) => {
      assert.equal(result.code, 1);
      assert.match(result.stderr, /wrong process in diagnostic/);
      assert.deepEqual(requests, [true]);
    });
  });
  test("a failed release invalidates the run and restores the setting", async () => {
    await fixture("stuck-held", (result, requests) => {
      assert.equal(result.code, 1);
      assert.match(result.stderr, /did not reach the requested held\/released state/);
      assert.deepEqual(requests, [true, true, true, true, false, false, true]);
      assert.equal(result.stdout, "");
    });
  });
  test("emitters disappearing during the run invalidates the comparison", async () => {
    await fixture("lost-emitters", (result, requests) => {
      assert.equal(result.code, 1);
      assert.match(result.stderr, /no active CPU emitters/);
      assert.deepEqual(requests, [true, true, true, true, false, false, true]);
      assert.equal(result.stdout, "");
    });
  });
  for (const mode of ["closed-control", "closed-control-no-log"]) {
    test(`losing control after a switch reconnects to restore the original setting (${mode})`, async () => {
      await fixture(mode, (result, requests) => {
        assert.equal(result.code, 1, result.stderr);
        assert.match(result.stderr, /session control closed/);
        assert.doesNotMatch(result.stderr, /could not restore/);
        assert.deepEqual(requests, [true, true, true, true, false, true]);
        assert.equal(result.stdout, "");
      });
    });
  }
}
