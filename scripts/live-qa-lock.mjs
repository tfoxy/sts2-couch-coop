#!/usr/bin/env node

// Resource-scoped live-QA leases. android:* resources, in either mode, go through
// rig; install, game:*, port:*, browser:*, bench:* and other resources keep their
// local file leases. The CLI and exported lease helpers use the same split.
//
// acquire and with accept --wait [--timeout <duration>] for the Android part only.
// Waiting queues through rig and takes the file part after the Android grant, so
// queued work holds no file resources. Without --wait, the file part is taken
// first and rolled back if rig cannot grant the Android part.
//
// RIG_BIN selects the rig executable (default: rig on PATH). Android requests fail
// with installation guidance if it is missing; they never fall back to files.
// rig's RIG_STATE_DIR, RIG_CONFIG_DIR and RIG_LEDGER environment overrides apply.
//
// Internal migration adapter only: COUCHCOOP_LIVEQA_NO_RIG=1 keeps the original
// file-only behavior, including Android resources. An adapter taking the legacy
// Couch lease on rig's behalf sets it to prevent recursion.

import { existsSync, mkdirSync, readdirSync, readFileSync, renameSync, rmSync, writeFileSync } from "node:fs";
import { join } from "node:path";
import { homedir, constants } from "node:os";
import { spawn, spawnSync } from "node:child_process";
import { pathToFileURL } from "node:url";

const DEFAULTS = Object.freeze({
  leaseRoot: process.env.COUCHCOOP_LIVEQA_LEASE_ROOT ?? "/tmp/couchcoop-liveqa.leases",
  guardDir: process.env.COUCHCOOP_LIVEQA_REGISTRY_GUARD ?? "/tmp/couchcoop-liveqa.registry.lock.d"
});

function fail(message, code = 2) {
  const error = new Error(message);
  error.exitCode = code;
  throw error;
}

function safePart(value) {
  return encodeURIComponent(value).replaceAll("%", "_");
}

function leasePath(config, owner, pid) {
  return join(config.leaseRoot, `${safePart(owner)}-${pid}.json`);
}

function alive(pid) {
  try { process.kill(Number(pid), 0); return true; } catch { return false; }
}

function processIdentity(pid) {
  try {
    const stat = readFileSync(`/proc/${Number(pid)}/stat`, "utf8");
    const close = stat.lastIndexOf(")");
    if (close < 0 || Number(stat.slice(0, stat.indexOf(" "))) !== Number(pid)) return null;
    const fields = stat.slice(close + 2).trim().split(/\s+/);
    const state = fields[0], startIdentity = fields[19];
    return /^[A-Za-z]$/.test(state ?? "") && /^\d+$/.test(startIdentity ?? "")
      ? { state, startIdentity } : null;
  } catch { return null; }
}

function sleep(ms) {
  Atomics.wait(new Int32Array(new SharedArrayBuffer(4)), 0, 0, ms);
}

function withGuard(config, action) {
  const deadline = Date.now() + 3000;
  while (true) {
    try { mkdirSync(config.guardDir); break; }
    catch (error) {
      if (error?.code !== "EEXIST" || Date.now() >= deadline) fail(`live-QA registry is busy: ${config.guardDir}`);
      sleep(20);
    }
  }
  try { return action(); }
  finally { rmSync(config.guardDir, { recursive: true, force: true }); }
}

// Acquires for one identity are refused while another is in flight. Release
// stamps the marker without waiting for a phone grant or holding this guard.
function inflightPath({ config, owner, pid }) {
  return join(config.leaseRoot, ".inflight", `${safePart(owner)}-${pid}.json`);
}

function beginAcquire(request) {
  if (!rigEnabled()) return;
  return withGuard(request.config, () => {
    const file = inflightPath(request);
    mkdirSync(join(request.config.leaseRoot, ".inflight"), { recursive: true });
    if (existsSync(file)) {
      const holder = JSON.parse(readFileSync(file, "utf8"));
      const current = processIdentity(holder.pid);
      if (current && current.startIdentity === holder.startIdentity && !["Z", "X"].includes(current.state)) {
        fail(`another acquire for ${request.owner}/${request.pid} is in flight`);
      }
      rmSync(file);
    }
    writeFileSync(file, JSON.stringify({ pid: process.pid, ...processIdentity(process.pid), android: !!request.android.length }), { flag: "wx" });
    return file;
  });
}

function wasReleased(request) {
  return request.inflight && JSON.parse(readFileSync(request.inflight, "utf8")).released;
}

function checkReleased(request) {
  if (wasReleased(request)) fail("released while queued");
}

function parseResource(text) {
  const split = text.indexOf(":");
  const mode = split < 0 ? "exclusive" : text.slice(0, split);
  const name = split < 0 ? text : text.slice(split + 1);
  if ((mode !== "shared" && mode !== "exclusive") || !name || /\s/.test(name)) {
    fail(`invalid resource '${text}'; expected shared:<name> or exclusive:<name>`);
  }
  if (name === "global") {
    fail("global is not a live-QA resource; acquire the named resources the operation touches");
  }
  return { name, mode };
}

function canonicalResources(values) {
  const byName = new Map();
  for (const value of values) {
    const resource = typeof value === "string" ? parseResource(value) : value;
    const prior = byName.get(resource.name);
    if (!prior || resource.mode === "exclusive") byName.set(resource.name, resource);
  }
  return [...byName.values()].sort((a, b) => a.name.localeCompare(b.name));
}

function readLeases(config) {
  if (!existsSync(config.leaseRoot)) return [];
  const leases = [];
  for (const file of readdirSync(config.leaseRoot).filter((name) => name.endsWith(".json")).sort()) {
    try {
      const data = JSON.parse(readFileSync(join(config.leaseRoot, file), "utf8"));
      if (data && typeof data.owner === "string" && Number.isInteger(data.pid) && Array.isArray(data.resources)) {
        leases.push({ ...data, file: join(config.leaseRoot, file), alive: alive(data.pid) });
      }
    } catch (error) {
      fail(`invalid live-QA lease ${file}: ${error.message}`);
    }
  }
  return leases;
}

function resourcesConflict(a, b) {
  return a.name === b.name && (a.mode === "exclusive" || b.mode === "exclusive");
}

function writeLease(target, lease) {
  const temp = `${target}.${process.pid}.${Date.now()}.tmp`;
  writeFileSync(temp, `${JSON.stringify(lease, null, 2)}\n`, { flag: "wx" });
  renameSync(temp, target);
}

function acquireFileLease(request) {
  const { owner, pid, resources: wanted, config, androidResources } = request;
  return withGuard(config, () => {
    checkReleased(request);
    mkdirSync(config.leaseRoot, { recursive: true });
    const target = leasePath(config, owner, Number(pid));
    const others = readLeases(config).filter((lease) => lease.file !== target);
    for (const lease of others) {
      for (const have of lease.resources) {
        for (const want of wanted) {
          if (resourcesConflict(have, want)) {
            fail(`${want.mode}:${want.name} conflicts with ${lease.owner} (${lease.pid}) holding ${have.mode}:${have.name}`);
          }
        }
      }
    }
    const prior = existsSync(target) ? JSON.parse(readFileSync(target, "utf8")) : null;
    if (prior && (prior.owner !== owner || prior.pid !== Number(pid))) {
      fail(`live-QA lease ownership mismatch at ${target}`);
    }
    const merged = canonicalResources([...(prior?.resources ?? []), ...wanted]);
    const lease = {
      version: 1,
      owner,
      pid: Number(pid),
      processStartIdentity: prior ? prior.processStartIdentity ?? null : processIdentity(pid)?.startIdentity ?? null,
      acquiredAt: prior?.acquiredAt ?? new Date().toISOString(),
      updatedAt: new Date().toISOString(),
      resources: merged,
      ...((androidResources || prior?.androidResources) ? {
        androidResources: canonicalResources([...(prior?.androidResources ?? []), ...(androidResources ?? [])])
      } : {})
    };
    writeLease(target, lease);
    return { lease, prior };
  });
}

function rigEnabled() {
  return process.env.COUCHCOOP_LIVEQA_NO_RIG !== "1";
}

function isAndroid(resource) {
  return resource.name.startsWith("android:");
}

function rigCommand(args) {
  return spawnSync(process.env.RIG_BIN ?? "rig", args, { encoding: "utf8" });
}

function rigResult(result, { optional = false } = {}) {
  if (result.error?.code === "ENOENT") {
    if (optional) return null;
    fail(`install rig: ${join(homedir(), "repo", "rig-lease", "scripts", "install.sh")}`);
  }
  if (result.error) fail(`rig: ${result.error.message}`);
  if (result.status !== 0) fail(`rig: ${result.stderr?.trim() || `exited ${result.status ?? result.signal}`}`);
  return result.stdout.trim() ? JSON.parse(result.stdout) : null;
}

function rigHolds(resources = [], optional = false) {
  const status = rigResult(rigCommand(["status", ...resources.map(resourceText), "--json"]), { optional });
  return (status?.holders ?? []).filter(hold => hold.resources.some(isAndroid));
}

function resourceText(resource) {
  return `${resource.mode}:${resource.name}`;
}

function publicLease(lease) {
  return { ...lease, resources: canonicalResources([...lease.resources, ...(lease.androidResources ?? [])]) };
}

function prepareAcquire({ owner, pid = process.pid, resources, config = DEFAULTS, wait = false, timeout }) {
  if (!owner || /\s/.test(owner)) fail("--owner is required and may not contain whitespace");
  if (!Number.isInteger(Number(pid)) || Number(pid) <= 0) fail("--pid must be a positive integer");
  const wanted = canonicalResources(resources ?? []);
  if (wanted.length === 0) fail("at least one --resource is required");
  if (timeout !== undefined && !wait) fail("--timeout requires --wait");
  return { owner, pid: Number(pid), config, wait, timeout,
    resources: wanted.filter(resource => !rigEnabled() || !isAndroid(resource)),
    android: wanted.filter(resource => rigEnabled() && isAndroid(resource)) };
}

function rigAcquireArgs(request) {
  return ["acquire", ...(request.pendingAndroid ?? request.android).map(resourceText), "--owner", request.owner, "--pid", String(request.pid),
    "--json", ...(request.wait ? ["--wait"] : []), ...(request.timeout !== undefined ? ["--timeout", request.timeout] : [])];
}

function rigGrant(result, request) {
  if (result.status === 75) {
    const wanted = request.pendingAndroid ?? request.android;
    for (const want of wanted) {
      // Filtered status resolves serials to aliases. A compatible shared holder
      // cannot explain a refusal caused by an exclusive holder or the queue.
      const holder = rigHolds([want]).find(hold => {
        if (want.mode === "exclusive") return true;
        if (!hold.resources.some(have => isAndroid(have) && have.mode === "exclusive")) return false;
        const result = rigCommand(["assert", `exclusive:${want.name}`, "--pid", String(hold.pid), "--json"]);
        return result.status === 0 && rigResult(result).hold === hold.id;
      });
      if (holder) fail(`${resourceText(want)} conflicts with ${holder.owner} (${holder.pid}) holding ${holder.resources.filter(isAndroid).map(resourceText).join(" ")}`);
    }
    fail(`${resourceText(wanted[0])} conflicts with rig queue or adapter (busy or timed out)`);
  }
  return rigResult(result);
}

function releaseGrant(grant) {
  if (grant && !grant.nested) rigResult(rigCommand(["release", "--hold", grant.hold.id]));
}

function restoreFileLease(request, prior) {
  withGuard(request.config, () => {
    if (wasReleased(request)) return;
    const file = leasePath(request.config, request.owner, request.pid);
    if (prior) writeLease(file, prior);
    else rmSync(file, { force: true });
  });
}

function findPendingAndroid(request) {
  const pending = [], covered = [];
  for (const want of request.android) {
    const own = rigHolds([want]).filter(hold => hold.pid === request.pid && hold.owner === request.owner);
    // Filtered status resolves aliases and reaps dead identities. Either mode
    // covers shared access, even if assert would choose another shared holder.
    if (own.length && want.mode === "shared") {
      covered.push(...own[0].resources.filter(isAndroid));
      continue;
    }
    if (own.length) {
      const result = rigCommand(["assert", resourceText(want), "--pid", String(request.pid), "--json"]);
      if (result.status === 0) {
        const asserted = rigResult(result);
        const hold = own.find(hold => hold.id === asserted.hold);
        if (hold) {
          covered.push(...hold.resources.filter(isAndroid));
          continue;
        }
      } else if (want.mode === "exclusive") {
        fail(`rig cannot upgrade an existing shared hold to ${resourceText(want)}; release it before acquiring exclusive access`);
      } else rigResult(result);
    }
    pending.push(want);
  }
  return { ...request, pendingAndroid: pending, coveredAndroid: covered };
}

function assertAndroid(resources, pid) {
  for (const resource of resources) rigResult(rigCommand(["assert", resourceText(resource), "--pid", String(pid)]));
}

// One transaction body serves the synchronous export and the asynchronous CLI.
// Only the rig acquire yields; the registry guard never spans a rig invocation.
function* acquireTransaction(args, signalled = () => 0) {
  const request = prepareAcquire(args);
  request.inflight = beginAcquire(request);
  let prior, fileTaken = false, prepared, grant;
  try {
    if (!request.wait || !request.android.length) {
      const taken = acquireFileLease(request);
      prior = taken.prior;
      fileTaken = true;
      if (!request.android.length) return publicLease(taken.lease);
    }
    prepared = findPendingAndroid(request);
    const previousHolds = new Set(rigHolds(request.android).filter(hold =>
      hold.pid === request.pid && hold.owner === request.owner).map(hold => hold.id));
    if (prepared.pendingAndroid.length) {
      const result = yield rigAcquireArgs(prepared);
      if (signalled()) {
        // A wrapper may have received the grant without forwarding its stdout.
        // Same-identity acquires are refused until this cleanup has finished.
        for (const hold of rigHolds(prepared.pendingAndroid)) {
          if (hold.pid === request.pid && hold.owner === request.owner && !previousHolds.has(hold.id)) {
            releaseGrant({ hold });
          }
        }
        fail("acquire interrupted", signalled());
      }
      grant = rigGrant(result, prepared);
    }
    checkReleased(request);
    if (request.wait) assertAndroid(request.android, request.pid);
    return publicLease(acquireFileLease({ ...request, resources: request.wait ? request.resources : [],
      androidResources: [...prepared.coveredAndroid, ...(grant?.hold.resources.filter(isAndroid) ?? [])] }).lease);
  } catch (error) {
    // Return the new phone even if the file registry cannot be restored.
    try { releaseGrant(grant); } catch { /* Preserve the acquire failure. */ }
    if (fileTaken) {
      try { restoreFileLease(request, prior); } catch { /* Preserve the acquire failure. */ }
    }
    throw error;
  } finally {
    if (request.inflight) {
      try { withGuard(request.config, () => rmSync(request.inflight, { force: true })); }
      catch { rmSync(request.inflight, { force: true }); }
    }
  }
}

export function acquireLease(args) {
  const transaction = acquireTransaction(args);
  let step = transaction.next();
  while (!step.done) step = transaction.next(rigCommand(step.value));
  return step.value;
}

export function assertLease({ owner, pid = process.pid, resources, config = DEFAULTS }) {
  const wanted = canonicalResources(resources ?? []);
  const android = wanted.filter(resource => rigEnabled() && isAndroid(resource));
  const fileWanted = wanted.filter(resource => !android.includes(resource));
  let lease;
  if (fileWanted.length || !android.length) {
    const file = leasePath(config, owner, Number(pid));
    if (!existsSync(file)) fail(`no live-QA lease for ${owner} (${pid})`);
    lease = JSON.parse(readFileSync(file, "utf8"));
    if (lease.owner !== owner || lease.pid !== Number(pid)) fail("live-QA lease ownership mismatch");
    for (const want of fileWanted) {
      const have = lease.resources.find((resource) => resource.name === want.name);
      if (!have || (want.mode === "exclusive" && have.mode !== "exclusive")) {
        fail(`lease ${owner} (${pid}) does not hold ${want.mode}:${want.name}`);
      }
    }
  }
  assertAndroid(android, pid);
  return publicLease(lease ?? { version: 1, owner, pid: Number(pid),
    processStartIdentity: processIdentity(pid)?.startIdentity ?? null, resources: android });
}

// Strict capture gate. Legacy file leases without a recorded start identity cannot prove liveness.
export function assertLiveLease(args) {
  const lease = assertLease(args);
  const current = processIdentity(lease.pid);
  if (!lease.processStartIdentity || !current ||
      current.startIdentity !== lease.processStartIdentity || !['R', 'S', 'D', 'I'].includes(current.state)) {
    fail(`live-QA lease ${lease.owner} (${lease.pid}) has missing, dead, reused, or non-running process identity`);
  }
  return lease;
}

export function releaseLease({ owner, pid = process.pid, config = DEFAULTS }) {
  const request = { owner, pid: Number(pid), config };
  const lease = withGuard(config, () => {
    const file = leasePath(config, owner, Number(pid));
    const marker = rigEnabled() && inflightPath(request);
    const inflight = marker && existsSync(marker) ? JSON.parse(readFileSync(marker, "utf8")) : null;
    if (!existsSync(file) && !inflight) fail(`no live-QA lease for ${owner} (${pid})`);
    const current = existsSync(file) ? JSON.parse(readFileSync(file, "utf8")) : { owner, pid: Number(pid), resources: [] };
    if (current.owner !== owner || current.pid !== Number(pid)) fail("live-QA lease ownership mismatch");
    if (inflight) writeLease(marker, { ...inflight, released: true });
    rmSync(file, { force: true });
    if (existsSync(config.leaseRoot) && readdirSync(config.leaseRoot).length === 0) {
      rmSync(config.leaseRoot, { recursive: true });
    }
    return { ...current, releaseAndroid: !!inflight?.android || !!current.androidResources?.length };
  });
  if (rigEnabled() && lease.releaseAndroid && rigHolds().some(hold => hold.pid === Number(pid))) {
    const result = rigCommand(["release", "--pid", String(pid)]);
    // The holder may die and be reaped between status and release.
    if (result.status === 0 || rigHolds().some(hold => hold.pid === Number(pid))) rigResult(result);
  }
  const { releaseAndroid, ...released } = lease;
  return publicLease(released);
}

export function listLeases(config = DEFAULTS) {
  const leases = readLeases(config);
  if (rigEnabled()) {
    const holds = rigHolds([], !leases.some(lease => lease.androidResources?.length));
    leases.push(...holds.map(hold => ({ version: 1, owner: hold.owner, pid: hold.pid, alive: hold.alive,
      acquiredAt: hold.granted_at, resources: hold.resources.filter(isAndroid) })));
  }
  return { leases: leases.filter(lease => lease.resources.length) };
}

function parseArgs(argv) {
  const result = { resources: [] };
  for (let i = 0; i < argv.length; i++) {
    const arg = argv[i];
    if (arg === "--") { result.command = argv.slice(i + 1); break; }
    if (!arg.startsWith("--")) fail(`unexpected argument ${arg}`);
    const key = arg.slice(2).replace(/-([a-z])/g, (_, c) => c.toUpperCase());
    if (key === "wait") { result.wait = true; continue; }
    const value = argv[++i];
    if (value === undefined) fail(`${arg} needs a value`);
    if (key === "resource") result.resources.push(value);
    else result[key] = value;
  }
  return result;
}

function configFrom(args) {
  return {
    leaseRoot: args.leaseRoot ?? DEFAULTS.leaseRoot,
    guardDir: args.guardDir ?? DEFAULTS.guardDir
  };
}

export function runCli(argv = process.argv.slice(2)) {
  const command = argv[0];
  const args = parseArgs(argv.slice(1));
  const config = configFrom(args);
  const owner = args.owner ?? process.env.COUCHCOOP_LIVEQA_OWNER;
  const pid = Number(args.pid ?? process.env.COUCHCOOP_LIVEQA_PID ?? process.pid);
  if (command === "list") {
    const current = listLeases(config);
    for (const lease of current.leases) {
      console.log(`${lease.owner} ${lease.pid} ${lease.alive ? "alive" : "dead"} ${lease.resources.map((r) => `${r.mode}:${r.name}`).join(" ")}`);
    }
    return 0;
  }
  if (command === "acquire") {
    const request = { owner, pid, resources: args.resources, config, wait: args.wait, timeout: args.timeout };
    if (rigEnabled() && args.resources.some(resource => isAndroid(parseResource(resource)))) {
      return acquireAndroidCli(request);
    }
    const lease = acquireLease(request);
    console.log(`${lease.owner} ${lease.pid} ${lease.resources.map((r) => `${r.mode}:${r.name}`).join(" ")}`);
    return 0;
  }
  if (command === "assert") {
    assertLease({ owner, pid, resources: args.resources, config });
    return 0;
  }
  if (command === "release") {
    releaseLease({ owner, pid, config });
    return 0;
  }
  if (command === "with") {
    if (!args.command?.length) fail("with requires -- <command> [args...]");
    return withLease({ owner, resources: args.resources, config, wait: args.wait, timeout: args.timeout }, args.command);
  }
  fail("usage: live-qa-lock.mjs acquire|assert|list|release|with [options]");
}

async function withSignals(action) {
  let child, signal;
  const forward = name => { signal = name; child?.kill(name); };
  const interrupt = () => forward("SIGINT"), terminate = () => forward("SIGTERM");
  process.on("SIGINT", interrupt);
  process.on("SIGTERM", terminate);
  const run = (executable, argv, options) => new Promise(resolve => {
    let stdout = "", stderr = "";
    child = spawn(executable, argv, options);
    child.stdout?.on("data", chunk => { stdout += chunk; });
    child.stderr?.on("data", chunk => { stderr += chunk; });
    child.once("error", error => resolve({ error, stdout, stderr }));
    child.once("close", (status, endedBy) => { child = undefined; resolve({ status, signal: endedBy, stdout, stderr }); });
    if (signal) child.kill(signal);
  });
  try { return await action({ run, signalled: () => signal ? 128 + constants.signals[signal] : 0 }); }
  finally {
    process.off("SIGINT", interrupt);
    process.off("SIGTERM", terminate);
  }
}

async function acquireAndroid(args, { run, signalled }) {
  const transaction = acquireTransaction(args, signalled);
  let step = transaction.next();
  while (!step.done) {
    const result = await run(process.env.RIG_BIN ?? "rig", step.value, { stdio: ["ignore", "pipe", "pipe"] });
    step = transaction.next(result);
  }
  return step.value;
}

async function acquireAndroidCli(args) {
  return withSignals(async context => {
    try {
      const lease = await acquireAndroid(args, context);
      console.log(`${lease.owner} ${lease.pid} ${lease.resources.map(resourceText).join(" ")}`);
      return 0;
    } catch (error) {
      if (context.signalled()) return context.signalled();
      throw error;
    }
  });
}

async function withLease(args, command) {
  return withSignals(async context => {
    let acquired = false;
    try {
      const lease = await acquireAndroid({ ...args, pid: process.pid }, context);
      acquired = !!lease;
      if (context.signalled()) return context.signalled();
      const result = await context.run(command[0], command.slice(1), { stdio: "inherit",
        env: { ...process.env, COUCHCOOP_LIVEQA_OWNER: args.owner, COUCHCOOP_LIVEQA_PID: String(process.pid) } });
      if (result.error) throw result.error;
      return context.signalled() || (result.status ?? (128 + (constants.signals[result.signal] ?? 0)));
    } catch (error) {
      if (context.signalled()) return context.signalled();
      throw error;
    } finally {
      if (acquired) releaseLease({ owner: args.owner, pid: process.pid, config: args.config });
    }
  });
}

if (process.argv[1] && import.meta.url === pathToFileURL(process.argv[1]).href) {
  try { process.exitCode = await runCli(); }
  catch (error) {
    console.error(`[live-qa-lock] ${error.message}`);
    process.exitCode = error.exitCode ?? 1;
  }
}
