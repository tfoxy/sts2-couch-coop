#!/usr/bin/env node
// The shared host library against the mod's own code, on this machine, through the hosted harness:
//   - the library loads;
//   - both give the same address list;
//   - both answer a discovery probe over UDP with the same reply, the library's plus `id`;
//   - a browser client joins the harness with each.
//
//   node scripts/check-couch-host.mjs --harness BUILD_DIR --library FILE [--change-one-address]
//
// BUILD_DIR is a built tests/CouchCoop.HostedServerHarness output folder. The check runs a copy of it with FILE
// where a payload carries the library (couch-host/<system>/). --change-one-address alters one address of the
// library's list, to show that a difference fails the check. Needs Node 22 or later.

import { spawn, spawnSync } from "node:child_process";
import { createSocket } from "node:dgram";
import { once } from "node:events";
import { copyFileSync, cpSync, existsSync, mkdirSync, mkdtempSync, rmSync, writeFileSync } from "node:fs";
import { createServer } from "node:net";
import { tmpdir } from "node:os";
import { join, resolve } from "node:path";
import { createInterface } from "node:readline";
import { parseArgs } from "node:util";

const TIMEOUT_MS = 60_000;
const SWITCH = "COUCHCOOP_HOST_LIBRARY";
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

// The environment of a harness run: the library on, or switched off.
function environment(off) {
  // The harness targets .NET 9; a machine with only a newer runtime runs it too.
  const env = { DOTNET_ROLL_FORWARD: "Major", ...process.env };
  delete env[SWITCH];
  if (off) env[SWITCH] = "off";
  return env;
}

function within(promise, what) {
  let timer;
  const late = new Promise((_, reject) => {
    timer = setTimeout(() => reject(new CheckFailed(`timed out: ${what}`)), TIMEOUT_MS);
  });
  return Promise.race([promise, late]).finally(() => clearTimeout(timer));
}

function compareAddresses(harness) {
  const run = spawnSync("dotnet", [harness, "--mode", "host-addresses"], {
    env: environment(false),
    encoding: "utf8",
    timeout: TIMEOUT_MS
  });
  expect(run.status === 0, `the harness could not list addresses (status ${run.status})\n${run.stderr}`);
  const lines = run.stdout.split(/\r?\n/);
  expect(lines.includes("library loaded"), `the library did not load\n${run.stderr}`);
  console.log("library: loaded");

  const listed = (prefix) => lines.filter((line) => line.startsWith(prefix)).map((line) => line.slice(prefix.length));
  const old = listed("old ");
  const updated = listed("new ");
  if (values["change-one-address"] && updated.length > 0) {
    updated[0] = updated[0].replace(/(\d+\.\d+\.\d+\.)(\d+)/, (_, net, last) => `${net}${(Number(last) + 1) % 256}`);
  }
  for (let index = 0; index < Math.max(old.length, updated.length); index++) {
    console.log(`${old[index] === updated[index] ? "same  " : "DIFFER"} rank=${index}`);
    console.log(`  old ${old[index] ?? "(none)"}`);
    console.log(`  new ${updated[index] ?? "(none)"}`);
  }
  expect(old.length > 0, "this machine has no address to compare");
  expect(old.join("\n") === updated.join("\n"), "the two address lists differ");
  console.log(`addresses: equal (${old.length})`);
}

async function freePort() {
  const server = createServer().listen(0, "127.0.0.1");
  await once(server, "listening");
  const { port } = server.address();
  server.close();
  await once(server, "close");
  return port;
}

async function probe(port) {
  const socket = createSocket("udp4");
  try {
    const answered = once(socket, "message");
    socket.send(PROBE, port, "127.0.0.1");
    const [reply] = await within(answered, "no discovery reply");
    return reply.toString("utf8");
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

// One harness with the library on or off: its discovery reply, after a browser client has joined it.
async function serve(harness, staticRoot, port, off) {
  const name = off ? "own code" : "library";
  const child = spawn("dotnet", [harness, "--mode", "lobby", "--static-root", staticRoot, "--port", String(port)], {
    env: environment(off),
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
    const { baseUrl } = await within(ready, `the harness (${name}) did not start`);
    expect(Number(new URL(baseUrl).port) === port, `the harness (${name}) did not get port ${port}`);
    const reply = await probe(port);
    // The switch is decided at the first use, which the probe is: the log says which code answered it.
    const expected = off ? `host-library off reason=${SWITCH}=off` : "host-library loaded";
    expect(errors.includes(expected), `the harness (${name}) did not log "${expected}"\n${errors}`);
    console.log(`discovery (${name}): ${reply}`);
    await joinAsBrowser(port);
    console.log(`browser join (${name}): joined`);
    return reply;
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

    compareAddresses(harness);
    // One port for both, one run after the other: the reply names it.
    const port = await freePort();
    const withLibrary = await serve(harness, staticRoot, port, false);
    const withOwnCode = await serve(harness, staticRoot, port, true);
    const added = withLibrary.startsWith(withOwnCode.slice(0, -1))
      ? withLibrary.slice(withOwnCode.length - 1)
      : "";
    expect(/^,"id":"[^"]+"\}$/.test(added), "the library's reply is not the mod's own reply plus `id`");
    console.log("discovery: the same reply, plus id");
    console.log("check-couch-host: ok");
  } finally {
    rmSync(scratch, { recursive: true, force: true });
  }
}

main().catch((error) => {
  console.error(`check-couch-host: FAILED: ${error instanceof CheckFailed ? error.message : error.stack}`);
  process.exitCode = 1;
});
