#!/usr/bin/env node

import assert from "node:assert/strict";
import { spawn, spawnSync } from "node:child_process";
import { once } from "node:events";
import { chmodSync, existsSync, mkdirSync, mkdtempSync, readFileSync, readdirSync, rmSync, watch, writeFileSync } from "node:fs";
import { join } from "node:path";
import { test } from "node:test";
import { fileURLToPath } from "node:url";
import { acquireLease, assertLease, assertLiveLease, listLeases, releaseLease } from "./live-qa-lock.mjs";

const CLI = fileURLToPath(new URL("./live-qa-lock.mjs", import.meta.url));
const RIG = process.env.RIG_BIN ?? "rig";
const PHONE = "exclusive:android:FAKE0001";
const INSTALL = "shared:install";
const PHONE2 = "exclusive:android:FAKE0002";
const resourceArgs = resources => resources.flatMap(resource => ["--resource", resource]);

function fixture(t) {
  const scratch = fileURLToPath(new URL("../.local/", import.meta.url));
  mkdirSync(scratch, { recursive: true });
  const root = mkdtempSync(join(scratch, "live-lock-rig-"));
  const state = join(root, "state"), config = join(root, "config"), ledger = join(root, "ledger.jsonl");
  mkdirSync(state, { mode: 0o700 });
  mkdirSync(config);
  writeFileSync(join(config, "devices.toml"), '[devices.p1]\nserial = "FAKE0001"\n[devices.p2]\nserial = "FAKE0002"\n');
  writeFileSync(ledger, "");
  const forbidden = join(root, "forbidden");
  writeFileSync(forbidden, '#!/bin/sh\necho "unexpected rig or adb invocation" >&2\nexit 99\n');
  chmodSync(forbidden, 0o755);
  const env = { ...process.env, RIG_BIN: RIG, RIG_STATE_DIR: state, RIG_CONFIG_DIR: config, RIG_LEDGER: ledger,
    RIG_ADB: forbidden, COUCHCOOP_LIVEQA_NO_RIG: "0", COUCHCOOP_LIVEQA_LEASE_ROOT: join(root, "leases"),
    COUCHCOOP_LIVEQA_REGISTRY_GUARD: join(root, "guard") };
  delete env.RIG_HOLD_ID;
  delete env.RIG_HOLD_PID;
  const children = [], groups = [];
  t.after(async () => {
    for (const pid of groups) {
      try { process.kill(-pid, "SIGKILL"); } catch (error) { if (error.code !== "ESRCH") throw error; }
    }
    for (const child of children) {
      if (child.exitCode === null && child.signalCode === null) {
        const closed = once(child, "close");
        child.kill("SIGKILL");
        await closed;
      }
    }
    rmSync(root, { recursive: true, force: true });
  });
  const rig = args => spawnSync(RIG, args, { encoding: "utf8", env });
  const cli = (args, overrides = {}) => spawnSync(process.execPath, [CLI, ...args], { encoding: "utf8", env: { ...env, ...overrides }, timeout: 15000 });
  const ok = result => { assert.equal(result.status, 0, result.stderr); return result; };
  const status = () => JSON.parse(ok(rig(["status", "--json"])).stdout);
  const files = () => existsSync(env.COUCHCOOP_LIVEQA_LEASE_ROOT)
    ? readdirSync(env.COUCHCOOP_LIVEQA_LEASE_ROOT).filter(file => file.endsWith(".json")).map(file => JSON.parse(readFileSync(join(env.COUCHCOOP_LIVEQA_LEASE_ROOT, file), "utf8"))) : [];
  const owner = () => {
    const child = spawn(process.execPath, ["-e", "setInterval(() => {}, 1000)"], { stdio: "ignore" });
    children.push(child);
    return child;
  };
  const acquire = (name, pid, resources = [PHONE, INSTALL], extra = []) => cli(["acquire", "--owner", name, "--pid", String(pid), ...resourceArgs(resources), ...extra]);
  const release = (name, pid) => ok(cli(["release", "--owner", name, "--pid", String(pid)]));
  const start = (args, overrides = {}) => {
    const child = spawn(process.execPath, [CLI, ...args], { env: { ...env, ...overrides }, detached: true, stdio: ["ignore", "pipe", "pipe"] });
    children.push(child);
    groups.push(child.pid);
    let stdout = "", stderr = "";
    child.stdout.on("data", chunk => { stdout += chunk; });
    child.stderr.on("data", chunk => { stderr += chunk; });
    const done = new Promise(resolve => child.once("close", (status, signal) => resolve({ status, signal, stdout, stderr })));
    return { child, done, get stdout() { return stdout; } };
  };
  const events = () => readFileSync(ledger, "utf8").trim().split("\n").filter(Boolean).map(line => JSON.parse(line));
  const queued = name => new Promise((resolve, reject) => {
    const watcher = watch(ledger, check);
    const timeout = setTimeout(() => finish(new Error(`no queued request for ${name}`)), 10000);
    function finish(error) {
      clearTimeout(timeout);
      watcher.close();
      if (error) reject(error); else resolve();
    }
    function check() {
      if (events().some(event => event.event === "queue-join" && event.owner === name)) finish();
    }
    check();
  });
  const wrapper = (before = "", after = "") => {
    const path = join(root, "rig-wrapper");
    writeFileSync(path, `#!/usr/bin/env node
import { spawnSync } from 'node:child_process';
import { existsSync, mkdirSync, writeFileSync, watch } from 'node:fs';
const args = process.argv.slice(2);
if (args[0] === 'acquire') { ${before} }
const result = spawnSync(${JSON.stringify(RIG)}, args, { encoding: 'utf8' });
if (args[0] === 'acquire') { ${after} }
process.stdout.write(result.stdout ?? '');
process.stderr.write(result.stderr ?? '');
process.exit(result.status ?? 1);
`);
    chmodSync(path, 0o755);
    return { RIG_BIN: path };
  };
  return { root, env, forbidden, cli, rig, ok, status, files, owner, acquire, release, start, events, queued, wrapper };
}

function changed(directory, predicate) {
  return new Promise((resolve, reject) => {
    const watcher = watch(directory, check);
    const timeout = setTimeout(() => finish(new Error("filesystem change timed out")), 10000);
    function finish(error) {
      clearTimeout(timeout);
      watcher.close();
      if (error) reject(error); else resolve();
    }
    function check(event, filename) { if (predicate(filename)) finish(); }
    check();
  });
}

function pauseRig(f, afterGrant = false) {
  const entered = join(f.root, "entered"), resume = join(f.root, "resume");
  const pause = `writeFileSync(${JSON.stringify(entered)}, '');
    await new Promise(resolve => {
      const watcher = watch(${JSON.stringify(f.root)}, () => {
        if (existsSync(${JSON.stringify(resume)})) { watcher.close(); resolve(); }
      });
      if (existsSync(${JSON.stringify(resume)})) { watcher.close(); resolve(); }
    });`;
  return { env: f.wrapper(afterGrant ? "" : pause, afterGrant ? pause : ""),
    entered: () => changed(f.root, () => existsSync(entered)),
    resume: () => writeFileSync(resume, "") };
}

async function ready(running) {
  if (running.stdout.includes("ready")) return;
  await new Promise((resolve, reject) => {
    const timeout = setTimeout(() => finish(new Error("child did not become ready")), 10000);
    const data = () => { if (running.stdout.includes("ready")) finish(); };
    const closed = () => finish(new Error("shim exited before child became ready"));
    function finish(error) {
      clearTimeout(timeout);
      running.child.stdout.off("data", data);
      running.child.off("close", closed);
      if (error) reject(error); else resolve();
    }
    running.child.stdout.on("data", data);
    running.child.once("close", closed);
    data();
  });
}

function exportEnv(t, env) {
  const prior = { ...process.env };
  Object.assign(process.env, env);
  delete process.env.RIG_HOLD_ID;
  delete process.env.RIG_HOLD_PID;
  t.after(() => {
    for (const key of Object.keys(process.env)) if (!(key in prior)) delete process.env[key];
    Object.assign(process.env, prior);
  });
}

test("android conflict rolls back the file part and reports the rig holder", t => {
  const f = fixture(t), holder = f.owner(), contender = f.owner();
  f.ok(f.rig(["acquire", "exclusive:android:p1", "--owner", "gsw-holder", "--pid", String(holder.pid)]));
  const result = f.acquire("contender", contender.pid);
  assert.equal(result.status, 2, result.stderr);
  assert.match(result.stderr, /\[live-qa-lock\].* conflicts with gsw-holder/);
  assert.deepEqual(f.files(), []);
  assert.deepEqual(f.status().holders.map(hold => hold.pid), [holder.pid]);
});

test("file conflict never acquires android", t => {
  const f = fixture(t), holder = f.owner(), contender = f.owner();
  f.ok(f.acquire("file-holder", holder.pid, ["exclusive:install"]));
  const result = f.acquire("contender", contender.pid);
  assert.equal(result.status, 2, result.stderr);
  assert.match(result.stderr, /conflicts with file-holder/);
  assert.deepEqual(f.status().holders, []);
  assert.deepEqual(f.events(), [], "a file-part refusal never calls rig");
});

test("android conflict restores a previously held file lease", t => {
  const f = fixture(t), holder = f.owner(), contender = f.owner();
  f.ok(f.acquire("holder", holder.pid, [PHONE]));
  f.ok(f.acquire("contender", contender.pid, ["exclusive:game:existing"]));
  const prior = f.files().find(lease => lease.owner === "contender");
  assert.equal(f.acquire("contender", contender.pid).status, 2);
  assert.deepEqual(f.files().find(lease => lease.owner === "contender"), prior);
  assert.deepEqual(f.status().holders.map(hold => hold.pid), [holder.pid]);
});

test("with returns the child status, inherits the lease and releases both parts", async t => {
  const f = fixture(t);
  const running = f.start(["with", "--owner", "wrapped", ...resourceArgs([PHONE, INSTALL]), "--", process.execPath, "-e",
    `const { spawnSync } = require('node:child_process');
     if (Number(process.env.COUCHCOOP_LIVEQA_PID) !== process.ppid) process.exit(9);
     const result = spawnSync(process.execPath, [${JSON.stringify(CLI)}, 'assert', '--resource', '${PHONE}', '--resource', '${INSTALL}']);
     process.exit(result.status === 0 ? 7 : 8);`]);
  const result = await running.done;
  assert.equal(result.status, 7, result.stderr);
  assert.deepEqual(f.files(), []);
  assert.deepEqual(f.status().holders, []);
});

for (const signal of ["SIGTERM", "SIGINT"]) {
  test(`with forwards ${signal} and releases both parts`, async t => {
    const f = fixture(t), marker = join(f.root, "forwarded");
    const running = f.start(["with", "--owner", "signalled", ...resourceArgs([PHONE, INSTALL]), "--", process.execPath, "-e",
      `process.on('${signal}', () => { require('node:fs').writeFileSync(${JSON.stringify(marker)}, '${signal}'); process.exit(0); });
       console.log('ready'); setInterval(() => {}, 1000);`]);
    await ready(running);
    assert.equal(f.files().length, 1);
    assert.equal(f.status().holders[0].pid, running.child.pid);
    running.child.kill(signal);
    const result = await running.done;
    assert.equal(result.status, signal === "SIGTERM" ? 143 : 130, result.stderr);
    assert.equal(readFileSync(marker, "utf8"), signal);
    assert.deepEqual(f.files(), []);
    assert.deepEqual(f.status().holders, []);
  });
}

test("with releases both parts after a failed child spawn", async t => {
  const f = fixture(t);
  const result = await f.start(["with", "--owner", "bad-child", ...resourceArgs([PHONE, INSTALL]), "--", join(f.root, "missing")]).done;
  assert.equal(result.status, 1, result.stderr);
  assert.deepEqual(f.files(), []);
  assert.deepEqual(f.status().holders, []);
});

test("rig reaps a SIGKILLed android owner", async t => {
  const f = fixture(t), holder = f.owner(), successor = f.owner();
  f.ok(f.acquire("dead", holder.pid, [PHONE]));
  const closed = once(holder, "close");
  holder.kill("SIGKILL");
  await closed;
  f.ok(f.acquire("successor", successor.pid, [PHONE]));
  assert.deepEqual(f.status().holders.map(hold => hold.pid), [successor.pid]);
  assert.ok(f.events().some(event => event.event === "dead-holder-reaped"));
  f.release("successor", successor.pid);
  f.release("dead", holder.pid);
});

test("acquire --wait queues without taking the file part, then grants on release", async t => {
  const f = fixture(t), holder = f.owner(), waiter = f.owner();
  f.ok(f.acquire("holder", holder.pid, [PHONE]));
  const running = f.start(["acquire", "--owner", "waiter", "--pid", String(waiter.pid),
    ...resourceArgs([PHONE, INSTALL]), "--wait", "--timeout", "10s"]);
  await f.queued("waiter");
  assert.equal(f.files().some(lease => lease.owner === "waiter"), false);
  assert.equal(f.status().requests[0].owner, "waiter");
  f.release("holder", holder.pid);
  const result = await running.done;
  assert.equal(result.status, 0, result.stderr);
  assert.deepEqual(f.status().holders.map(hold => hold.pid), [waiter.pid]);
  assert.deepEqual(f.files()[0].resources, [{ mode: "shared", name: "install" }]);
  f.release("waiter", waiter.pid);
});

test("a wait timeout holds nothing and exits as a conflict", async t => {
  const f = fixture(t), holder = f.owner(), waiter = f.owner();
  f.ok(f.acquire("holder", holder.pid, [PHONE]));
  const result = await f.start(["acquire", "--owner", "timeout", "--pid", String(waiter.pid),
    ...resourceArgs([PHONE, INSTALL]), "--wait", "--timeout", "100ms"]).done;
  assert.equal(result.status, 2, result.stderr);
  assert.match(result.stderr, /conflicts with holder/);
  assert.equal(f.files().some(lease => lease.owner === "timeout"), false);
  assert.deepEqual(f.status().holders.map(hold => hold.pid), [holder.pid]);
  assert.deepEqual(f.status().requests, []);
});

test("a file conflict after waiting rolls back the new rig grant", async t => {
  const f = fixture(t), holder = f.owner(), waiter = f.owner();
  f.ok(f.acquire("holder", holder.pid, ["exclusive:install"]));
  const result = await f.start(["acquire", "--owner", "waiter", "--pid", String(waiter.pid),
    ...resourceArgs([PHONE, INSTALL]), "--wait", "--timeout", "1s"]).done;
  assert.equal(result.status, 2, result.stderr);
  assert.match(result.stderr, /conflicts with holder/);
  assert.deepEqual(f.status().holders, []);
  assert.equal(f.files().some(lease => lease.owner === "waiter"), false);
});

test("with --wait queues and releases both parts after its child", async t => {
  const f = fixture(t), holder = f.owner();
  f.ok(f.acquire("holder", holder.pid, [PHONE]));
  const running = f.start(["with", "--owner", "wrapped-waiter", ...resourceArgs([PHONE, INSTALL]), "--wait", "--timeout", "10s",
    "--", process.execPath, "-e", "console.log('ready')"]);
  await f.queued("wrapped-waiter");
  assert.equal(f.files().some(lease => lease.owner === "wrapped-waiter"), false);
  f.release("holder", holder.pid);
  const result = await running.done;
  assert.equal(result.status, 0, result.stderr);
  assert.match(result.stdout, /ready/);
  assert.deepEqual(f.status().holders, []);
  assert.deepEqual(f.files(), []);
});

for (const signal of ["SIGTERM", "SIGINT"]) {
  test(`${signal} cancels a queued with without taking either part`, async t => {
    const f = fixture(t), holder = f.owner();
    f.ok(f.acquire("holder", holder.pid, [PHONE]));
    const running = f.start(["with", "--owner", "cancelled", ...resourceArgs([PHONE, INSTALL]), "--wait", "--timeout", "10s",
      "--", process.execPath, "-e", "console.log('unexpected child')"]);
    await f.queued("cancelled");
    running.child.kill(signal);
    const result = await running.done;
    assert.equal(result.status, signal === "SIGTERM" ? 143 : 130, result.stderr);
    assert.doesNotMatch(result.stdout, /unexpected child/);
    assert.equal(f.files().some(lease => lease.owner === "cancelled"), false);
    assert.deepEqual(f.status().requests, []);
    assert.deepEqual(f.status().holders.map(hold => hold.pid), [holder.pid]);
    assert.deepEqual(readdirSync(join(f.env.COUCHCOOP_LIVEQA_LEASE_ROOT, ".inflight")), []);
  });
}

test("assert uses rig identity and modes, and list shows rig holds from other consumers", t => {
  const f = fixture(t), holder = f.owner(), stranger = f.owner();
  f.ok(f.rig(["acquire", "exclusive:android:p1", "--owner", "external", "--pid", String(holder.pid)]));
  f.ok(f.cli(["assert", "--owner", "external", "--pid", String(holder.pid), ...resourceArgs([PHONE])]));
  const wrong = f.cli(["assert", "--owner", "external", "--pid", String(stranger.pid), ...resourceArgs([PHONE])]);
  assert.equal(wrong.status, 2, wrong.stderr);
  const listed = f.ok(f.cli(["list"]));
  assert.match(listed.stdout, new RegExp(`external ${holder.pid} alive exclusive:android:p1`));
});

test("exported functions delegate android assertions and preserve mixed lease return values", t => {
  const f = fixture(t), holder = f.owner();
  exportEnv(t, f.env);
  const config = { leaseRoot: f.env.COUCHCOOP_LIVEQA_LEASE_ROOT, guardDir: f.env.COUCHCOOP_LIVEQA_REGISTRY_GUARD };
  const args = { owner: "exports", pid: holder.pid, resources: [PHONE, INSTALL], config };
  const lease = acquireLease(args);
  assert.deepEqual(lease.resources, [{ mode: "exclusive", name: "android:p1" }, { mode: "shared", name: "install" }]);
  assert.deepEqual(assertLease(args).resources, lease.resources);
  assert.deepEqual(assertLiveLease(args).resources, lease.resources);
  assert.equal(listLeases(config).leases.length, 2);
  f.ok(f.rig(["release", "--pid", String(holder.pid)]));
  assert.throws(() => assertLease(args), /rig:/);
  assert.throws(() => assertLiveLease(args), /rig:/);
  releaseLease({ ...args, resources: undefined });
  assert.deepEqual(f.files(), []);
});

test("shared android grants coexist and reject an exclusive assertion", t => {
  const f = fixture(t), first = f.owner(), second = f.owner();
  f.ok(f.acquire("first", first.pid, ["shared:android:p1"]));
  f.ok(f.acquire("second", second.pid, ["shared:android:FAKE0001"]));
  f.ok(f.cli(["assert", "--owner", "first", "--pid", String(first.pid), ...resourceArgs(["shared:android:FAKE0001"])]));
  assert.equal(f.cli(["assert", "--owner", "first", "--pid", String(first.pid), ...resourceArgs([PHONE])]).status, 2);
  assert.equal(f.status().holders.length, 2);
  f.release("first", first.pid);
  f.release("second", second.pid);
});

test("NO_RIG preserves the android file lease and never calls rig", t => {
  const f = fixture(t), holder = f.owner();
  const env = { COUCHCOOP_LIVEQA_NO_RIG: "1", RIG_BIN: f.forbidden };
  f.ok(f.cli(["acquire", "--owner", "adapter", "--pid", String(holder.pid), ...resourceArgs([PHONE, INSTALL])], env));
  assert.ok(f.files()[0].resources.some(resource => resource.name === "android:FAKE0001"));
  f.ok(f.cli(["assert", "--owner", "adapter", "--pid", String(holder.pid), ...resourceArgs([PHONE])], env));
  assert.match(f.ok(f.cli(["list"], env)).stdout, /exclusive:android:FAKE0001/);
  f.ok(f.cli(["release", "--owner", "adapter", "--pid", String(holder.pid)], env));
  assert.deepEqual(f.files(), []);
  assert.deepEqual(f.events(), []);
});

test("file-only acquire, assert, and release never call rig", t => {
  const f = fixture(t), holder = f.owner();
  for (const RIG_BIN of [join(f.root, "missing"), f.forbidden]) {
    const env = { RIG_BIN };
    f.ok(f.cli(["acquire", "--owner", "file", "--pid", String(holder.pid), ...resourceArgs([INSTALL])], env));
    f.ok(f.cli(["assert", "--owner", "file", "--pid", String(holder.pid), ...resourceArgs([INSTALL])], env));
    f.ok(f.cli(["release", "--owner", "file", "--pid", String(holder.pid)], env));
  }
});

test("missing rig rejects android with install guidance and rolls back file resources", t => {
  const f = fixture(t), holder = f.owner();
  const result = f.cli(["acquire", "--owner", "missing", "--pid", String(holder.pid), ...resourceArgs([PHONE, INSTALL])],
    { RIG_BIN: join(f.root, "missing") });
  assert.equal(result.status, 2, result.stderr);
  assert.match(result.stderr, /install rig: .*\/rig-lease\/scripts\/install\.sh/);
  assert.deepEqual(f.files(), []);
  assert.deepEqual(f.status().holders, []);
});

for (const prior of [false, true]) {
  test(`concurrent same-identity file acquire is refused (prior=${prior})`, async t => {
    const f = fixture(t), holder = f.owner(), contender = f.owner();
    f.ok(f.acquire("holder", holder.pid, [PHONE]));
    if (prior) f.ok(f.acquire("same", contender.pid, ["exclusive:game:existing"]));
    const previous = f.files().find(lease => lease.owner === "same");
    const pause = pauseRig(f);
    const first = f.start(["acquire", "--owner", "same", "--pid", String(contender.pid),
      ...resourceArgs([PHONE, INSTALL])], pause.env);
    await pause.entered();
    const result = f.acquire("same", contender.pid, [INSTALL, "exclusive:game:successful"]);
    assert.equal(result.status, 2, result.stderr);
    assert.match(result.stderr, /another acquire for same\/\d+ is in flight/);
    pause.resume();
    assert.equal((await first.done).status, 2);
    assert.deepEqual(f.files().find(lease => lease.owner === "same"), previous);
    assert.deepEqual(f.status().holders.map(hold => hold.pid), [holder.pid]);
  });
}

for (const busy of [false, true]) {
  test(`release concurrent with android extension is not undone (busy=${busy})`, async t => {
    const f = fixture(t), holder = f.owner(), contender = f.owner();
    if (busy) f.ok(f.acquire("holder", holder.pid, [PHONE]));
    f.ok(f.acquire("same", contender.pid, [INSTALL]));
    const pause = pauseRig(f);
    const extension = f.start(["acquire", "--owner", "same", "--pid", String(contender.pid), ...resourceArgs([PHONE, INSTALL])], pause.env);
    await pause.entered();
    f.release("same", contender.pid);
    pause.resume();
    const extended = await extension.done;
    assert.equal(extended.status, 2, extended.stderr);
    assert.match(extended.stderr, busy ? /conflicts with holder/ : /released while queued/);
    assert.equal(f.files().some(lease => lease.owner === "same"), false);
    assert.equal(f.status().holders.some(hold => hold.pid === contender.pid), false);
  });
}

for (const signal of ["SIGTERM", "SIGINT"]) {
  test(`plain acquire --wait forwards ${signal} and leaves no orphan waiter`, async t => {
    const f = fixture(t), holder = f.owner(), waiter = f.owner();
    f.ok(f.acquire("holder", holder.pid, [PHONE]));
    const running = f.start(["acquire", "--owner", "cancelled", "--pid", String(waiter.pid),
      ...resourceArgs([PHONE, INSTALL]), "--wait", "--timeout", "10s"]);
    await f.queued("cancelled");
    running.child.kill(signal);
    const result = await running.done;
    assert.equal(result.status, signal === "SIGTERM" ? 143 : 130, result.stderr);
    assert.deepEqual(f.status().requests, []);
    f.release("holder", holder.pid);
    assert.deepEqual(f.status().holders, []);
    assert.deepEqual(f.files(), []);
  });
}

for (const wait of [false, true]) {
  test(`reacquire reuses serial/alias holds and extends with files and another phone (wait=${wait})`, async t => {
    const f = fixture(t), holder = f.owner();
    const extra = wait ? ["--wait", "--timeout", "1s"] : [];
    f.ok(f.acquire("same", holder.pid, [PHONE]));
    const original = f.status().holders[0].id;
    f.ok(f.acquire("same", holder.pid, [PHONE], extra));
    f.ok(f.acquire("same", holder.pid, ["exclusive:android:p1"], extra));
    f.ok(f.acquire("same", holder.pid, [PHONE, INSTALL], extra));
    assert.deepEqual(f.status().holders.map(hold => hold.id), [original]);
    assert.equal(f.events().some(event => event.event === "queue-join"), false);
    f.ok(f.acquire("same", holder.pid, [PHONE, PHONE2, INSTALL], extra));
    assert.equal(f.status().holders.length, 2);
    f.ok(f.cli(["assert", "--owner", "same", "--pid", String(holder.pid), ...resourceArgs([PHONE, PHONE2, INSTALL])]));
    f.release("same", holder.pid);
    assert.deepEqual(f.status().holders, []);
  });

  test(`failed android extension preserves its original hold and lease (wait=${wait})`, t => {
    const f = fixture(t), holder = f.owner(), blocker = f.owner();
    f.ok(f.acquire("same", holder.pid, [PHONE, "exclusive:game:existing"]));
    f.ok(f.acquire("blocker", blocker.pid, [PHONE2]));
    const original = f.status().holders.find(hold => hold.pid === holder.pid).id;
    const prior = f.files().find(lease => lease.owner === "same");
    const result = f.acquire("same", holder.pid, [PHONE, PHONE2, INSTALL], wait ? ["--wait", "--timeout", "100ms"] : []);
    assert.equal(result.status, 2, result.stderr);
    assert.match(result.stderr, /conflicts with blocker/);
    assert.deepEqual(f.files().find(lease => lease.owner === "same"), prior);
    assert.equal(f.status().holders.find(hold => hold.pid === holder.pid).id, original);
    assert.deepEqual(f.status().requests, []);
  });

  test(`own shared-to-exclusive upgrade fails without queueing (wait=${wait})`, t => {
    const f = fixture(t), holder = f.owner();
    f.ok(f.acquire("same", holder.pid, ["shared:android:p1"]));
    const prior = f.files()[0], original = f.status().holders[0].id;
    const result = f.acquire("same", holder.pid, [PHONE, INSTALL], wait ? ["--wait", "--timeout", "100ms"] : []);
    assert.equal(result.status, 2, result.stderr);
    assert.match(result.stderr, /rig cannot upgrade.*shared hold/);
    assert.deepEqual(f.files()[0], prior);
    assert.equal(f.status().holders[0].id, original);
    assert.equal(f.events().some(event => event.event === "queue-join"), false);
  });
}

test("assert helpers and CLI accept a union of separate android holds", t => {
  const f = fixture(t), holder = f.owner();
  exportEnv(t, f.env);
  const config = { leaseRoot: f.env.COUCHCOOP_LIVEQA_LEASE_ROOT, guardDir: f.env.COUCHCOOP_LIVEQA_REGISTRY_GUARD };
  const args = { owner: "same", pid: holder.pid, resources: [PHONE, PHONE2], config };
  f.ok(f.acquire("same", holder.pid, [PHONE]));
  f.ok(f.acquire("same", holder.pid, ["shared:android:p2"]));
  for (const check of [assertLease, assertLiveLease]) assert.throws(() => check(args), /rig:/);
  assert.equal(f.cli(["assert", "--owner", "same", "--pid", String(holder.pid), ...resourceArgs(args.resources)]).status, 2);
  args.resources = [PHONE, "shared:android:FAKE0002"];
  assertLease(args);
  assertLiveLease(args);
  f.ok(f.cli(["assert", "--owner", "same", "--pid", String(holder.pid), ...resourceArgs(args.resources)]));
  const second = f.status().holders.find(hold => hold.resources.some(resource => resource.name === "android:p2"));
  f.ok(f.rig(["release", "--hold", second.id]));
  for (const check of [assertLease, assertLiveLease]) assert.throws(() => check(args), /rig:/);
  assert.equal(f.cli(["assert", "--owner", "same", "--pid", String(holder.pid), ...resourceArgs(args.resources)]).status, 2);
});

test("a failing file restore still returns a new rig grant", async t => {
  const f = fixture(t), holder = f.owner();
  const env = f.wrapper("", "if (result.status === 0) mkdirSync(process.env.COUCHCOOP_LIVEQA_REGISTRY_GUARD);");
  const result = await f.start(["acquire", "--owner", "same", "--pid", String(holder.pid), ...resourceArgs([PHONE, INSTALL])], env).done;
  assert.equal(result.status, 2, result.stderr);
  assert.match(result.stderr, /registry is busy/);
  assert.deepEqual(f.status().holders, []);
  rmSync(f.env.COUCHCOOP_LIVEQA_REGISTRY_GUARD, { recursive: true });
  f.release("same", holder.pid);
  assert.deepEqual(f.files(), []);
});

test("concurrent file-only releases return success and a normal missing-lease error", async t => {
  const f = fixture(t), holder = f.owner();
  f.ok(f.acquire("same", holder.pid, [INSTALL]));
  mkdirSync(f.env.COUCHCOOP_LIVEQA_REGISTRY_GUARD);
  const preload = join(f.root, "observe-guard.mjs");
  writeFileSync(preload, `import fs from 'node:fs';
    import { syncBuiltinESMExports } from 'node:module';
    const mkdir = fs.mkdirSync;
    fs.mkdirSync = (path, ...args) => {
      if (path === process.env.COUCHCOOP_LIVEQA_REGISTRY_GUARD) fs.writeFileSync(process.env.ATTEMPT, '');
      return mkdir(path, ...args);
    };
    syncBuiltinESMExports();`);
  const markers = [join(f.root, "first-attempt"), join(f.root, "second-attempt")];
  const release = marker => f.start(["release", "--owner", "same", "--pid", String(holder.pid)],
    { NODE_OPTIONS: `--import=${preload}`, ATTEMPT: marker });
  const first = release(markers[0]), second = release(markers[1]);
  await changed(f.root, () => markers.every(existsSync));
  rmSync(f.env.COUCHCOOP_LIVEQA_REGISTRY_GUARD, { recursive: true });
  const results = await Promise.all([first.done, second.done]);
  assert.deepEqual(results.map(result => result.status).sort(), [0, 2]);
  assert.match(results.find(result => result.status === 2).stderr, /no live-QA lease for same/);
  assert.deepEqual(f.files(), []);
});

for (const exitsNormally of [false, true]) {
  test(`cancelled acquire --wait returns a raced grant (normal exit=${exitsNormally})`, async t => {
    const f = fixture(t), holder = f.owner();
    const granted = join(f.root, "granted");
    const env = f.wrapper(exitsNormally ? "process.on('SIGTERM', () => {});" : "", `
      process.stdout.write(result.stdout);
      result.stdout = '';
      writeFileSync(${JSON.stringify(granted)}, '');
      ${exitsNormally ? "const keepAlive = setInterval(() => {}, 1000); await new Promise(resolve => process.once('SIGTERM', resolve)); clearInterval(keepAlive);" : "setInterval(() => {}, 1000); await new Promise(() => {});"}`);
    const running = f.start(["acquire", "--owner", "cancelled", "--pid", String(holder.pid),
      ...resourceArgs([PHONE, INSTALL]), "--wait", "--timeout", "10s"], env);
    await changed(f.root, () => existsSync(granted));
    assert.equal(f.status().holders.length, 1);
    running.child.kill("SIGTERM");
    const result = await running.done;
    assert.equal(result.status, 143, result.stderr);
    assert.deepEqual(f.status().requests, []);
    assert.deepEqual(f.status().holders, []);
    assert.deepEqual(f.files(), []);
  });
}

for (const wait of [false, true]) {
  test(`file-conflicting extension preserves reused phones (wait=${wait})`, t => {
    const f = fixture(t), holder = f.owner(), blocker = f.owner();
    f.ok(f.acquire("same", holder.pid, [PHONE]));
    f.ok(f.acquire("blocker", blocker.pid, ["exclusive:install"]));
    const prior = f.files().find(lease => lease.owner === "same"), original = f.status().holders[0].id;
    const result = f.acquire("same", holder.pid, [PHONE, PHONE2, INSTALL], wait ? ["--wait", "--timeout", "1s"] : []);
    assert.equal(result.status, 2, result.stderr);
    assert.match(result.stderr, /conflicts with blocker/);
    assert.deepEqual(f.files().find(lease => lease.owner === "same"), prior);
    assert.deepEqual(f.status().holders.map(hold => hold.id), [original]);
  });
}

test("queued extension allows release and returns only its new grant if a reused phone was released", async t => {
  const f = fixture(t), holder = f.owner(), blocker = f.owner();
  f.ok(f.acquire("same", holder.pid, [PHONE, INSTALL]));
  f.ok(f.acquire("blocker", blocker.pid, [PHONE2]));
  const running = f.start(["acquire", "--owner", "same", "--pid", String(holder.pid),
    ...resourceArgs([PHONE, PHONE2, INSTALL]), "--wait", "--timeout", "10s"]);
  await f.queued("same");
  f.release("same", holder.pid);
  f.release("blocker", blocker.pid);
  const result = await running.done;
  assert.equal(result.status, 2, result.stderr);
  assert.deepEqual(f.status().holders, []);
  assert.deepEqual(f.files(), []);
});

test("rig's migration adapter can use the file registry during acquire and release", t => {
  const f = fixture(t), holder = f.owner(), adapter = join(f.root, "adapter");
  writeFileSync(adapter, `#!/usr/bin/env node
    import { spawnSync } from 'node:child_process';
    const [command, mode, ...args] = process.argv.slice(2);
    const pid = command === 'release' ? mode : args[args.indexOf('--owner') + 1];
    if (command === 'watch') process.exit(0);
    if (command === 'want' || command === 'unwant') process.exit(64);
    const result = spawnSync(process.execPath, [${JSON.stringify(CLI)}, command === 'try' ? 'acquire' : 'release',
      '--owner', 'adapter', '--pid', pid, ...(command === 'try' ? ['--resource', mode + ':android:FAKE0001'] : [])],
      { encoding: 'utf8', env: { ...process.env, COUCHCOOP_LIVEQA_NO_RIG: '1' } });
    if (result.status) { process.stderr.write(result.stderr); process.exit(75); }
    if (command === 'try') console.log(pid);
  `);
  chmodSync(adapter, 0o755);
  writeFileSync(join(f.env.RIG_CONFIG_DIR, "devices.toml"), '[devices.p1]\nserial = "FAKE0001"\nlegacy = ["migration"]\n');
  writeFileSync(join(f.env.RIG_CONFIG_DIR, "adapters.toml"), `[adapters.migration]\nkind = "command"\ncommand = ${JSON.stringify(adapter)}\n`);
  f.ok(f.acquire("same", holder.pid));
  assert.equal(f.files().length, 2);
  assert.equal(f.status().holders.length, 1);
  f.release("same", holder.pid);
  assert.deepEqual(f.status().holders, []);
  assert.deepEqual(f.files(), []);
});

for (const wait of [false, true]) {
  test(`shared reacquire reuses its owner hold when another owner shares the pid (wait=${wait})`, t => {
    const f = fixture(t), holder = f.owner();
    f.ok(f.acquire("other", holder.pid, ["shared:android:p1"]));
    f.ok(f.acquire("same", holder.pid, ["shared:android:FAKE0001"]));
    const original = f.status().holders.map(hold => hold.id);
    f.ok(f.acquire("same", holder.pid, ["shared:android:p1", INSTALL], wait ? ["--wait", "--timeout", "1s"] : []));
    assert.deepEqual(f.status().holders.map(hold => hold.id), original);
    assert.equal(f.events().some(event => event.event === "queue-join"), false);
  });
}

for (const cancel of [false, true]) {
  test(`a granted waiter refuses same-identity adoption before rollback (cancel=${cancel})`, async t => {
    const f = fixture(t), holder = f.owner(), blocker = f.owner(), stranger = f.owner();
    f.ok(f.acquire("blocker", blocker.pid, ["exclusive:install"]));
    const pause = pauseRig(f, true);
    const first = f.start(["acquire", "--owner", "same", "--pid", String(holder.pid),
      ...resourceArgs([PHONE, INSTALL]), "--wait"], pause.env);
    await pause.entered();
    assert.equal(f.status().holders.length, 1);
    const second = f.acquire("same", holder.pid, [PHONE]);
    assert.equal(second.status, 2, second.stderr);
    assert.match(second.stderr, /another acquire for same\/\d+ is in flight/);
    if (cancel) first.child.kill("SIGTERM"); else pause.resume();
    const result = await first.done;
    assert.equal(result.status, cancel ? 143 : 2, result.stderr);
    if (!cancel) assert.match(result.stderr, /conflicts with blocker/);
    assert.deepEqual(f.status().holders, []);
    assert.equal(f.files().some(lease => lease.owner === "same"), false);
    // Refused calls can retry after rollback; cleanup cannot drop the retry.
    f.ok(f.acquire("same", holder.pid, [PHONE]));
    f.ok(f.cli(["assert", "--owner", "same", "--pid", String(holder.pid), ...resourceArgs([PHONE])]));
    assert.equal(f.acquire("stranger", stranger.pid, [PHONE]).status, 2);
    f.release("same", holder.pid);
    assert.deepEqual(f.status().holders, []);
    assert.equal(f.files().some(lease => lease.owner === "same"), false);
  });
}

for (const timeout of [false, true]) {
  test(`a second same-identity waiter is refused immediately (timeout=${timeout})`, async t => {
    const f = fixture(t), blocker = f.owner(), holder = f.owner();
    f.ok(f.acquire("blocker", blocker.pid, [PHONE]));
    const args = ["acquire", "--owner", "same", "--pid", String(holder.pid), ...resourceArgs([PHONE, INSTALL]),
      "--wait", ...(timeout ? ["--timeout", "6s"] : [])];
    const first = f.start(args);
    await f.queued("same");
    const second = f.cli(args);
    assert.equal(second.status, 2, second.stderr);
    assert.match(second.stderr, /another acquire for same\/\d+ is in flight/);
    assert.equal(f.status().requests.length, 1);
    f.release("blocker", blocker.pid);
    f.ok(await first.done);
    assert.equal(f.status().holders.length, 1);
    assert.deepEqual(f.status().requests, []);
    f.release("same", holder.pid);
    assert.deepEqual(f.status().holders, []);
    assert.deepEqual(f.files(), []);
  });
}

for (const signal of ["SIGTERM", "SIGINT"]) {
  test(`cancelling the first waiter with ${signal} permits a refused caller to retry`, async t => {
    const f = fixture(t), blocker = f.owner(), holder = f.owner();
    f.ok(f.acquire("blocker", blocker.pid, [PHONE]));
    const args = ["acquire", "--owner", "same", "--pid", String(holder.pid), ...resourceArgs([PHONE]), "--wait"];
    const first = f.start(args);
    await f.queued("same");
    assert.equal(f.cli(args).status, 2);
    first.child.kill(signal);
    assert.equal((await first.done).status, signal === "SIGTERM" ? 143 : 130);
    assert.deepEqual(f.status().requests, []);
    f.release("blocker", blocker.pid);
    f.ok(f.cli(args));
    f.release("same", holder.pid);
    assert.deepEqual(f.status().holders, []);
    assert.deepEqual(f.files(), []);
  });
}

for (const prior of [false, true]) {
  test(`release stamps a queued first acquisition (prior=${prior})`, async t => {
    const f = fixture(t), blocker = f.owner(), holder = f.owner();
    f.ok(f.acquire("blocker", blocker.pid, [PHONE]));
    if (prior) f.ok(f.acquire("same", holder.pid, ["exclusive:game:existing"]));
    const running = f.start(["acquire", "--owner", "same", "--pid", String(holder.pid),
      ...resourceArgs([PHONE, INSTALL]), "--wait"]);
    await f.queued("same");
    f.release("same", holder.pid);
    f.release("blocker", blocker.pid);
    const result = await running.done;
    assert.equal(result.status, 2, result.stderr);
    assert.match(result.stderr, /released while queued/);
    assert.deepEqual(f.status().holders, []);
    assert.deepEqual(f.status().requests, []);
    assert.deepEqual(f.files(), []);
  });
}

for (const signal of ["SIGTERM", "SIGINT"]) {
  for (const prior of [false, true]) {
    for (const afterGrant of [false, true]) {
      test(`plain acquire handles ${signal} (prior=${prior}, after grant=${afterGrant})`, async t => {
        const f = fixture(t), holder = f.owner();
        if (prior) f.ok(f.acquire("same", holder.pid, ["exclusive:game:existing"]));
        const previous = f.files();
        const pause = pauseRig(f, afterGrant);
        const running = f.start(["acquire", "--owner", "same", "--pid", String(holder.pid),
          ...resourceArgs([PHONE, INSTALL])], pause.env);
        await pause.entered();
        running.child.kill(signal);
        const result = await running.done;
        assert.equal(result.status, signal === "SIGTERM" ? 143 : 130, result.stderr);
        assert.deepEqual(f.status().holders, []);
        assert.deepEqual(f.status().requests, []);
        assert.deepEqual(f.files(), previous);
        assert.deepEqual(readdirSync(join(f.env.COUCHCOOP_LIVEQA_LEASE_ROOT, ".inflight")), []);
        if (prior) f.release("same", holder.pid);
      });
    }
  }
}

for (const mixed of [false, true]) {
  test(`multi-phone conflict identifies the requested phone and conflicting holder (mixed=${mixed})`, t => {
    const f = fixture(t), blocker = f.owner(), compatible = f.owner(), contender = f.owner();
    f.ok(f.acquire("actualblocker", blocker.pid, [PHONE2]));
    if (mixed) f.ok(f.acquire("compatible", compatible.pid, ["shared:android:p1"]));
    for (let attempt = 0; attempt < 4; attempt++) {
      const result = f.acquire("contender", contender.pid, [mixed ? "shared:android:FAKE0001" : PHONE, PHONE2]);
      assert.equal(result.status, 2, result.stderr);
      assert.match(result.stderr, /exclusive:android:FAKE0002 conflicts with actualblocker .*holding exclusive:android:p2/);
      assert.doesNotMatch(result.stderr, /FAKE0001|compatible/);
    }
    assert.equal(f.files().some(lease => lease.owner === "contender"), false);
  });
}

for (const multi of [false, true]) {
  test(`a queue-only conflict never blames a compatible shared hold (multi=${multi})`, async t => {
    const f = fixture(t), compatible = f.owner(), waiter = f.owner(), contender = f.owner();
    f.ok(f.acquire("compatible", compatible.pid, ["shared:android:p1", ...(multi ? [PHONE2] : [])]));
    const queued = f.start(["acquire", "--owner", "waiter", "--pid", String(waiter.pid), ...resourceArgs([PHONE]), "--wait"]);
    await f.queued("waiter");
    const result = f.acquire("contender", contender.pid, ["shared:android:FAKE0001"]);
    assert.equal(result.status, 2, result.stderr);
    assert.match(result.stderr, /conflicts with rig queue or adapter/);
    assert.doesNotMatch(result.stderr, /compatible/);
    queued.child.kill("SIGTERM");
    assert.equal((await queued.done).status, 143);
    assert.deepEqual(f.status().requests, []);
    f.release("compatible", compatible.pid);
    assert.deepEqual(f.status().holders, []);
  });
}

test("a SIGKILLed caller's in-flight marker is reclaimed for its still-live owner", async t => {
  const f = fixture(t), holder = f.owner();
  const pause = pauseRig(f);
  const running = f.start(["acquire", "--owner", "same", "--pid", String(holder.pid), ...resourceArgs([PHONE])], pause.env);
  await pause.entered();
  process.kill(-running.child.pid, "SIGKILL");
  await running.done;
  f.ok(f.acquire("same", holder.pid, [PHONE, INSTALL]));
  f.release("same", holder.pid);
  assert.deepEqual(f.status().holders, []);
  assert.deepEqual(f.files(), []);
});

for (const signal of ["SIGTERM", "SIGINT"]) {
  test(`plain with returns an uncommitted grant on ${signal}`, async t => {
    const f = fixture(t), pause = pauseRig(f, true);
    const running = f.start(["with", "--owner", "wrapped", ...resourceArgs([PHONE, INSTALL]),
      "--", process.execPath, "-e", "console.log('unexpected child')"], pause.env);
    await pause.entered();
    running.child.kill(signal);
    const result = await running.done;
    assert.equal(result.status, signal === "SIGTERM" ? 143 : 130, result.stderr);
    assert.doesNotMatch(result.stdout, /unexpected child/);
    assert.deepEqual(f.status().holders, []);
    assert.deepEqual(f.status().requests, []);
    assert.deepEqual(f.files(), []);
    assert.deepEqual(readdirSync(join(f.env.COUCHCOOP_LIVEQA_LEASE_ROOT, ".inflight")), []);
  });
}
