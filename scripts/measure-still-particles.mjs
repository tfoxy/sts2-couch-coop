#!/usr/bin/env node
// Compare CPU time in one already-running, isolated game instance. Use a development build
// launched with COUCHCOOP_PARTICLE_DIAG=1 (inherited by seats). The log must be that game's
// own godot.log, and the player ID must come from the allocating host's players.json.
import { watch } from "node:fs";
import { parseArgs } from "node:util";
import { setTimeout as delay } from "node:timers/promises";
import { LogTail } from "./lib/peer-logs.mjs";

const usage = `Usage: node scripts/measure-still-particles.mjs --port PORT --player-id ID --pid PID --log GAME_LOG
       [--shader-mode host|parametersOnly] [--seconds 12] [--settle-seconds 2]
Measures four alternating on/off legs, then restores the original setting. Use an isolated, settled scene.
Keep a stream viewer connected to the measured screen throughout the run.`;
const timeoutMs = 15_000;
const generation = 1;
const measurement = /\[stream-particles\] measurement pid=(\d+) still=([01]) armed=([01]) active=(\d+) held=(\d+) cpuTicks=(\d+) monotonicMs=(\d+)\s*$/;

function require(condition, message) {
  if (!condition) throw new Error(message);
}

function readMeasurement(line, pid, still) {
  const match = measurement.exec(line);
  if (!match) return null;
  const [reportedPid, setting, armed, active, held, cpuTicks, monotonicMs] = match.slice(1).map(Number);
  require(reportedPid === pid, `wrong process in diagnostic: expected ${pid}, got ${reportedPid}`);
  require(Boolean(setting) === still, "the process reported a different particle setting");
  require([active, held, cpuTicks, monotonicMs].every(Number.isSafeInteger) && held <= active,
    "invalid particle measurement");
  return { still, armed: Boolean(armed), active, held, cpuTicks, monotonicMs };
}

class Control {
  constructor(socket, playerId) {
    this.socket = socket;
    this.selected = false;
    socket.addEventListener("message", ({ data }) => {
      try {
        const message = JSON.parse(data);
        if (message.type === "seat") {
          this.selected = message.playerId === playerId;
          require(this.selected, "the session selected a different player");
        }
        if (message.type === "denied" || (message.type === "access" && !message.allowed))
          throw new Error(`session refused: ${message.text ?? message.message ?? message.code ?? message.type}`);
        if (message.type === "settings" && message.viewGeneration === generation
            && typeof message.values?.still_particles === "boolean")
          this.still = message.values.still_particles;
      } catch (error) {
        this.failure = error;
      }
    });
  }

  // One request at a time. Install the listener before sending, and reject a lost view immediately.
  async exchange(request) {
    require(this.socket.readyState === WebSocket.OPEN, "session control closed");
    if (this.failure) throw this.failure;
    let cleanup;
    try {
      return await new Promise((resolve, reject) => {
        const message = ({ data }) => {
          if (this.failure) return reject(this.failure);
          const record = JSON.parse(data);
          if (record.type === "settings" && record.viewGeneration === generation
              && typeof record.values?.still_particles === "boolean") resolve(record.values.still_particles);
        };
        const lost = () => reject(new Error("session control closed"));
        const timer = setTimeout(() => reject(new Error("timed out waiting for session settings")), timeoutMs);
        cleanup = () => {
          clearTimeout(timer);
          this.socket.removeEventListener("message", message);
          this.socket.removeEventListener("close", lost);
          this.socket.removeEventListener("error", lost);
        };
        this.socket.addEventListener("message", message);
        this.socket.addEventListener("close", lost);
        this.socket.addEventListener("error", lost);
        this.socket.send(JSON.stringify(request));
      });
    } finally {
      cleanup?.();
    }
  }

  async ask(still) {
    require(this.selected, "the selected screen was not confirmed");
    const actual = await this.exchange({ type: "settings", viewGeneration: generation, values: { still_particles: still } });
    require(actual === still, "session refused the particle setting");
  }
}

async function joinControl(port, player, shaderMode) {
  const socket = new WebSocket(`ws://127.0.0.1:${port}/client/session/control`);
  const control = new Control(socket, player.id);
  let timer;
  try {
    await new Promise((resolve, reject) => {
      timer = setTimeout(() => reject(new Error("timed out opening session control")), timeoutMs);
      socket.addEventListener("open", resolve, { once: true });
      socket.addEventListener("error", () => reject(new Error("cannot open session control")), { once: true });
    });
    clearTimeout(timer);
    await control.exchange({ type: "join", name: player.name, playerId: player.id, minor: 1, layer: "B",
      viewGeneration: generation, sessionVersion: 1, streamVersion: 24, shaderMode });
    require(control.selected, "the selected screen was not confirmed");
    return control;
  } catch (error) {
    socket.close();
    throw error;
  } finally {
    clearTimeout(timer);
  }
}

async function sample(control, tail, pid, still) {
  require(control.socket.readyState === WebSocket.OPEN, "session control closed");
  // Ignore previous requests, then watch for the fresh, process-local diagnostic. No periodic tree or log reads.
  tail.poll();
  let watcher, timer, rejectSnapshot;
  try {
    const snapshot = new Promise((resolve, reject) => {
      rejectSnapshot = reject;
      watcher = watch(tail.file, () => {
        try {
          for (const row of tail.poll()) {
            const result = readMeasurement(row.text, pid, still);
            if (result) return resolve(result);
          }
        } catch (error) { reject(error); }
      });
      watcher.on("error", reject);
      timer = setTimeout(() => reject(new Error("no particle diagnostic; check the log and COUCHCOOP_PARTICLE_DIAG=1")), timeoutMs);
    });
    // Drain the control reply even on a diagnostic failure, so restoration cannot race the setting request.
    // If control closes, the diagnostic may never arrive and restoration can proceed immediately.
    const [result, answer] = await Promise.allSettled([snapshot, control.ask(still).catch(error => {
      rejectSnapshot(error);
      throw error;
    })]);
    if (answer.status === "rejected") throw answer.reason;
    if (result.status === "rejected") throw result.reason;
    return result.value;
  } finally {
    watcher?.close();
    clearTimeout(timer);
  }
}

function validateSample(sample) {
  require(sample.armed, "capture is not armed");
  require(sample.active > 0, "no active CPU emitters; refusing to compare");
  require(sample.still ? sample.held > 0 : sample.held === 0,
    "CPU emitters did not reach the requested held/released state");
}

async function restoreSetting(control, original, reconnect) {
  try {
    try { await control.ask(original); }
    catch (error) {
      if (control.socket.readyState === WebSocket.OPEN && error.message !== "session control closed") throw error;
      const replacement = await reconnect();
      try { await replacement.ask(original); }
      finally { replacement.socket.close(); }
    }
  } catch (error) {
    throw new Error(`could not restore Still particles to ${original}: ${error.message}`);
  }
}

async function measure(control, tail, pid, original, seconds, settleSeconds, signal, reconnect) {
  await delay(settleSeconds * 1000, null, { signal });
  require(control.still === original, "the screen setting changed before measurement");
  const initial = await sample(control, tail, pid, original);
  console.error(`Process ${pid}: ${initial.active} active CPU emitters, ${initial.held} held`);
  validateSample(initial);
  const legs = [];
  let changed = false;
  try {
    for (const still of [true, false, true, false]) {
      signal.throwIfAborted();
      changed ||= still !== original;
      await sample(control, tail, pid, still); // switch, then let the warm/hold or release finish
      await delay(settleSeconds * 1000, null, { signal });
      const start = await sample(control, tail, pid, still);
      validateSample(start);
      await delay(seconds * 1000, null, { signal });
      require(control.still === still, "another viewer changed the screen setting during measurement");
      const end = await sample(control, tail, pid, still);
      validateSample(end);
      const cpuMs = (end.cpuTicks - start.cpuTicks) / 10_000; // .NET TimeSpan ticks (100 ns)
      const elapsedMs = end.monotonicMs - start.monotonicMs;
      require(cpuMs >= 0 && elapsedMs > 0, "process CPU clock or monotonic clock went backwards");
      legs.push({ still, start, end, cpuMs, elapsedMs, cpuPct: 100 * cpuMs / elapsedMs });
    }
  } finally {
    if (changed) await restoreSetting(control, original, reconnect);
  }
  const totals = still => {
    const matching = legs.filter(leg => leg.still === still);
    const cpuMs = matching.reduce((total, leg) => total + leg.cpuMs, 0);
    const elapsedMs = matching.reduce((total, leg) => total + leg.elapsedMs, 0);
    return { cpuMs, elapsedMs, cpuPct: 100 * cpuMs / elapsedMs };
  };
  return { pid, initial, legs, on: totals(true), off: totals(false) };
}

async function main() {
  const { values } = parseArgs({ options: {
    port: { type: "string" }, "player-id": { type: "string" }, pid: { type: "string" }, log: { type: "string" },
    "shader-mode": { type: "string", default: "host" }, seconds: { type: "string", default: "12" },
    "settle-seconds": { type: "string", default: "2" }, help: { type: "boolean" }
  } });
  if (values.help) return console.log(usage);
  const port = Number(values.port), pid = Number(values.pid), seconds = Number(values.seconds);
  const settle = Number(values["settle-seconds"]), playerId = values["player-id"], shaderMode = values["shader-mode"];
  require(Number.isInteger(port) && port > 0 && port <= 65535 && Number.isSafeInteger(pid) && pid > 0
    && playerId && values.log && ["parametersOnly", "host"].includes(shaderMode)
    && Number.isFinite(seconds) && seconds > 0 && Number.isFinite(settle) && settle >= 0, usage);
  const tail = new LogTail(values.log);
  const response = await fetch(`http://127.0.0.1:${port}/client/session/players.json`, {
    redirect: "error", signal: AbortSignal.timeout(timeoutMs)
  });
  require(response.ok, `player list returned ${response.status}`);
  const player = (await response.json()).players.find(row => row.id === playerId);
  require(player?.joinable, "the requested player is not available on this host");
  const reconnect = () => joinControl(port, player, shaderMode);
  const interrupted = new AbortController();
  const interrupt = () => interrupted.abort();
  process.on("SIGINT", interrupt);
  process.on("SIGTERM", interrupt);
  let control;
  try {
    control = await reconnect();
    const report = await measure(control, tail, pid, control.still, seconds, settle, interrupted.signal, reconnect);
    console.log(JSON.stringify({ playerId, ...report }, null, 2));
  } finally {
    control?.socket.close();
    process.off("SIGINT", interrupt);
    process.off("SIGTERM", interrupt);
  }
}

main().catch(error => {
  console.error(error.message);
  process.exitCode = 1;
});
