#!/usr/bin/env node
// The shipped host library through a hosted harness: it loads, lists an address, answers discovery
// with that address and an identifier, and a browser joins. Removing the library leaves browser joins
// available and discovery silent.
//
//   node scripts/check-couch-host.mjs --harness BUILD_DIR --library FILE [--change-one-address]
//
// BUILD_DIR is a built tests/CouchCoop.HostedServerHarness output folder. The check runs a copy of it with FILE
// where a payload carries the library (couch-host/<system>/). --change-one-address alters the reported first
// address to demonstrate that a mismatch with the discovery reply fails the check. Needs Node 22 or later.

import { spawn } from "node:child_process";
import { createSocket } from "node:dgram";
import { once } from "node:events";
import { copyFileSync, cpSync, existsSync, mkdirSync, mkdtempSync, rmSync, writeFileSync } from "node:fs";
import { createServer } from "node:net";
import { tmpdir } from "node:os";
import { join, resolve } from "node:path";
import { createInterface } from "node:readline";
import { parseArgs } from "node:util";

const TIMEOUT_MS = 60_000;
const PROBE = '{"t":"couchcoop-discover","v":1}';
// The browser client's selectors, as frontend/e2e/ports.ts writes them for a direct observer.
const WS_QUERY = "watch=0&staticBg=0&cardFlight=1&handTween=1&trailDrive=0";

const { values } = parseArgs({
  options: {
    harness: { type: "string" },
    library: { type: "string" },
    "change-one-address": { type: "boolean", default: false }
  }
});

class CheckFailed extends Error {}

function expect(condition, message) {
  if (!condition) throw new CheckFailed(message);
}

// The harness targets .NET 9; a machine with only a newer runtime runs it too.
const environment = { DOTNET_ROLL_FORWARD: "Major", ...process.env };

function within(promise, what) {
  let timer;
  const late = new Promise((_, reject) => {
    timer = setTimeout(() => reject(new CheckFailed(`timed out: ${what}`)), TIMEOUT_MS);
  });
  return Promise.race([promise, late]).finally(() => clearTimeout(timer));
}

async function freePort() {
  const server = createServer().listen(0, "127.0.0.1");
  await once(server, "listening");
  const { port } = server.address();
  server.close();
  await once(server, "close");
  return port;
}

async function probe(port, absent) {
  const socket = createSocket("udp4");
  try {
    const timeout = AbortSignal.timeout(absent ? 1_000 : TIMEOUT_MS);
    const answered = once(socket, "message", { signal: timeout });
    socket.send(PROBE, port, "127.0.0.1");
    try {
      const [reply] = await answered;
      return reply.toString("utf8");
    } catch (error) {
      if (error.name === "AbortError" && absent) return null;
      throw error;
    }
  } finally {
    socket.close();
  }
}

async function joinAsBrowser(port) {
  const socket = new WebSocket(`ws://127.0.0.1:${port}/ws?${WS_QUERY}`);
  try {
    const joined = new Promise((resolveJoin, reject) => {
      let asked = false;
      socket.addEventListener("error", () => reject(new CheckFailed("the browser socket failed")));
      socket.addEventListener("close", () => reject(new CheckFailed("the browser socket closed before the join")));
      socket.addEventListener("message", (event) => {
        if (typeof event.data !== "string") return;
        const message = JSON.parse(event.data);
        if (message.type !== "session") return;
        if (!asked) {
          asked = true;
          socket.send(JSON.stringify({ type: "join", requestId: "couch-host-check", name: "Host" }));
        } else if (message.session?.joined === true) {
          resolveJoin();
        }
      });
    });
    await within(joined, "the browser client did not join");
  } finally {
    socket.close();
  }
}

// One harness with or without the library, using a loopback browser connection in both cases.
async function serve(harness, staticRoot, port, off) {
  const name = off ? "library missing" : "library";
  const child = spawn("dotnet", [harness, "--mode", "host-library-check", "--static-root", staticRoot, "--port", String(port)], {
    env: environment,
    stdio: ["pipe", "pipe", "pipe"]
  });
  const exited = once(child, "exit");
  let errors = "";
  child.stderr.on("data", (chunk) => (errors += chunk));
  const lines = createInterface({ input: child.stdout });
  try {
    const ready = new Promise((resolveReady, reject) => {
      lines.on("line", (line) => {
        if (line.startsWith("{")) resolveReady(JSON.parse(line));
      });
      child.on("exit", (status) => reject(new CheckFailed(`the harness (${name}) exited with ${status}\n${errors}`)));
    });
    const { baseUrl, libraryAvailable, addresses } = await within(ready, `the harness (${name}) did not start`);
    expect(Number(new URL(baseUrl).port) === port, `the harness (${name}) did not get port ${port}`);
    expect(libraryAvailable === !off, `the harness (${name}) reported unexpected library availability`);
    const reply = await probe(port, off);
    const expected = off ? "host-library off reason=missing" : "host-library loaded";
    expect(errors.includes(expected), `the harness (${name}) did not log "${expected}"
${errors}`);
    if (off) {
      expect(reply === null, "discovery answered without the library");
      console.log("discovery (library missing): no reply");
    } else {
      expect(addresses.length > 0, "the library has no address to advertise");
      const first = addresses[0];
      const listed = values["change-one-address"]
        ? first.replace(/(\d+\.\d+\.\d+\.)(\d+)/, (_, net, last) => `${net}${(Number(last) + 1) % 256}`)
        : first;
      const decoded = JSON.parse(reply);
      expect(decoded.host === listed, `discovery address mismatch: reply host=${decoded.host}, first listed address=${listed}`);
      expect(decoded.t === "couchcoop-host" && decoded.v === 1 && decoded.port === port, "the discovery reply has the wrong type, version or port");
      expect(typeof decoded.id === "string" && decoded.id.length > 0, "the discovery reply has no identifier");
      console.log(`library: loaded, ${addresses.length} address(es), first ${listed}`);
      console.log(`discovery (library): ${reply}`);
    }
    await joinAsBrowser(port);
    console.log(`browser join (${name}): joined`);
  } finally {
    lines.close();
    child.kill();
    await within(exited, `the harness (${name}) did not stop`);
  }
}

async function main() {
  expect(values.harness && values.library,
    "usage: check-couch-host.mjs --harness BUILD_DIR --library FILE [--change-one-address]");
  const built = resolve(values.harness);
  expect(existsSync(join(built, "CouchCoop.HostedServerHarness.dll")), `no built harness in ${built}`);
  const [system, file] = {
    linux: ["linux", "libcouch_host.so"],
    darwin: ["macos", "libcouch_host.dylib"],
    win32: ["windows", "couch_host.dll"]
  }[process.platform];

  const scratch = mkdtempSync(join(tmpdir(), "couch-host-check-"));
  try {
    const stage = join(scratch, "harness");
    cpSync(built, stage, { recursive: true });
    rmSync(join(stage, "couch-host"), { recursive: true, force: true });
    if (existsSync(values.library)) {
      mkdirSync(join(stage, "couch-host", system), { recursive: true });
      copyFileSync(values.library, join(stage, "couch-host", system, file));
    }
    const staticRoot = join(scratch, "static");
    mkdirSync(staticRoot);
    writeFileSync(join(staticRoot, "index.html"), "<!doctype html><title>harness</title>\n");
    const harness = join(stage, "CouchCoop.HostedServerHarness.dll");

    const port = await freePort();
    await serve(harness, staticRoot, port, false);
    rmSync(join(stage, "couch-host"), { recursive: true });
    await serve(harness, staticRoot, port, true);
    console.log("check-couch-host: ok");
  } finally {
    rmSync(scratch, { recursive: true, force: true });
  }
}

main().catch((error) => {
  console.error(`check-couch-host: FAILED: ${error instanceof CheckFailed ? error.message : error.stack}`);
  process.exitCode = 1;
});
