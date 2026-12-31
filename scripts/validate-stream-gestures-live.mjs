#!/usr/bin/env node

import assert from "node:assert/strict";
import { execFile, spawnSync } from "node:child_process";
import { EventEmitter } from "node:events";
import { existsSync } from "node:fs";
import { mkdir, readFile, writeFile } from "node:fs/promises";
import { createRequire } from "node:module";
import { dirname, resolve } from "node:path";
import { setTimeout as delay } from "node:timers/promises";
import { fileURLToPath } from "node:url";
import { parseArgs, promisify } from "node:util";
import { legacyPageUrl } from "./lib/legacy-page-url.mjs";
import { acquireLease, releaseLease } from "./live-qa-lock.mjs";

const STAGE = '[data-testid="render-stream-stage"]';
const CANVAS = '[data-testid="render-stream-canvas"]';
const CONFIRM = '[data-testid="render-stream-confirm-stage"] [data-testid="mirror-confirm-button"]';
const HAND = '[data-testid="render-stream-hand-raise-stage"]';
const STREAMING = `${STAGE}[data-stream-phase="streaming"]:visible`;
const CHECKS = ["tap-to-focus", "confirm-tap", "held-card-lift", "pointer-targets", "reward-focus"];
const TIMEOUT = 10_000;
// A retap sooner than streamInput's TAP_ARM_DEBOUNCE_MS (200 ms) after the arming tap is swallowed as a
// finger bounce, so every retap waits past it.
const RETAP_AFTER_MS = 400;
const MATCH_TIMEOUT = 3_000;
const TEXTURE_TIMEOUT = 15_000;
const TEXTURE_QUIET_MS = 750;
const SAMPLE_INTERVAL_MS = 100;
const VIEWPORT = { width: 914, height: 411 };
const OPTIONS = {
  "self-test": { type: "boolean" },
  help: { type: "boolean", short: "h" },
  capture: { type: "boolean" },
  descriptor: { type: "string" },
  origin: { type: "string" },
  "seat-url": { type: "string" },
  "join-name": { type: "string" },
  "receiver-worker": { type: "string" },
  chromium: { type: "string" },
  out: { type: "string" },
};

const USAGE = `Run one gesture against a prepared browser seat. Start and stage the game separately.
  node scripts/validate-stream-gestures-live.mjs --descriptor fixture.json --out DIR
    [--seat-url URL | --origin URL] [--receiver-worker 0|1] [--join-name NAME] [--chromium PATH]
  node scripts/validate-stream-gestures-live.mjs --capture --seat-url URL --out DIR
  node scripts/validate-stream-gestures-live.mjs --self-test

--capture saves the current screen without sending a gameplay gesture. Use it to locate
targets at 914x411 CSS pixels. Use a browser seat URL or supply --join-name to join through the
lobby form or the name URL parameter. Chromium defaults to the frontend's Playwright browser.
The descriptor selects one of ${CHECKS.join(", ")}. Example for confirm-tap:
  {
    "seatUrl": "http://127.0.0.1:8080/legacy/?seat=2",
    "receiverWorker": 1,
    "check": "confirm-tap",
    "point": [710, 220],
    "targetInstance": "12345",
    "before": { "image": "removal-slot.png", "clip": [676, 189, 58, 54] },
    "after": { "image": "removal-open.png", "clip": [373, 81, 166, 58] }
  }
Use a hover-first widget for tap-to-focus and pointer-targets, with an "after" crop of its
focused state after the first tap. Use a card removal slot
for the confirm retap. Use a fresh, unfocused claimable reward
row with a remaining successor for reward-focus, and set "nextReward" to the successor's
center in game pixels as [x,y]. Use a non-targeting hand card and a blank board lane for
held-card-lift, set "dragTo" in CSS pixels, and supply an "after" crop of the distinctive
card face above that point. Use "after" for the outcome of every check.
Target instance IDs are decimal strings from the current fixture. Image paths resolve
from the descriptor and refer to PNG crops at CSS scale. The installed sts2 CLI compares
the crops offline. Use a separate DIR for each leg's verdict.json, screenshots and latency rows.
The verdict records the texture settle time and the elapsed wait for each outcome crop in ms.`;

function makeConfig(input, base) {
  assert(!(input.origin && input.seatUrl), "Specify either origin or seat URL");
  assert(input.origin || input.seatUrl, "Supply a browser URL with --origin, --seat-url or the descriptor");
  const url = new URL(legacyPageUrl(input.seatUrl ?? input.origin));
  assert(["http:", "https:"].includes(url.protocol), "Use a browser HTTP(S) URL");
  const receiverWorker = String(input.receiverWorker ?? "1");
  assert(["0", "1"].includes(receiverWorker), "receiverWorker must be 0 or 1");
  for (const [key, value] of Object.entries({
    renderer: "stream", receiverWorker, latProbe: "1",
    tapFocus: "on", confirmTap: "on", raiseCard: "on", raiseHand: "off"
  })) url.searchParams.set(key, value);
  url.searchParams.delete("rsRecord");
  assert(input.out, "--out is required");
  const config = { ...input, url, out: resolve(input.out), thread: receiverWorker === "1" ? "worker" : "main" };
  if (input.capture) return config;

  assert(CHECKS.includes(input.check), "Select a gesture check in the descriptor");
  const inside = (point) => Array.isArray(point) && point.length === 2
    && point.every((v, i) => Number.isFinite(v) && v >= 0 && v < [VIEWPORT.width, VIEWPORT.height][i]);
  assert(inside(input.point), "point must be inside the CSS viewport");
  assert(typeof input.targetInstance === "string" && /^[1-9]\d*$/.test(input.targetInstance),
    "targetInstance must be a nonzero decimal string");
  if (input.check === "held-card-lift") {
    assert(inside(input.dragTo) && input.dragTo[1] < input.point[1] - 16, "dragTo must be above the hand");
  }
  if (input.check === "reward-focus") {
    assert(Array.isArray(input.nextReward) && input.nextReward.length === 2 && input.nextReward.every(Number.isFinite),
      "nextReward must give the successor center in game pixels");
  }
  function proof(value, name) {
    assert(typeof value?.image === "string" && value.image, `${name}.image must name a PNG crop`);
    const { clip } = value;
    assert(Array.isArray(clip) && clip.length === 4 && clip.every(Number.isInteger), `${name}.clip must be [x,y,w,h]`);
    const [x, y, width, height] = clip;
    assert(inside([x, y]) && width > 0 && height > 0 && x + width <= VIEWPORT.width && y + height <= VIEWPORT.height,
      `${name}.clip must be inside the viewport`);
    return { image: resolve(base, value.image), clip: { x, y, width, height } };
  }
  config.before = proof(input.before, "before");
  const { x, y, width, height } = config.before.clip;
  assert(input.point[0] >= x && input.point[0] < x + width && input.point[1] >= y && input.point[1] < y + height,
    "The before crop must include the touch point");
  config.after = proof(input.after, "after");
  if (input.check === "held-card-lift") {
    assert(config.after.clip.y + config.after.clip.height < input.dragTo[1], "The held card crop must be above the finger");
  }
  return config;
}

function pointerFrame(payload) {
  if (typeof payload !== "string") return null;
  let row;
  try { row = JSON.parse(payload); } catch { return null; }
  if (row?.type !== "input" || !["hover", "click"].includes(row.kind) || typeof row.requestId !== "string") return null;
  const { requestId, kind, pressed, button, targetInstance, targetScene, targetPath, localX, localY, coordX, coordY } = row;
  return { requestId, kind, pressed, button, targetInstance, targetScene, targetPath, localX, localY, coordX, coordY };
}

class Inputs extends EventEmitter {
  rows = [];

  record(payload) {
    const row = pointerFrame(payload);
    if (!row) return;
    this.rows.push(row);
    this.emit("input", row);
  }

  async wait(since, matches, label) {
    const seen = this.rows.slice(since).find(matches);
    if (seen) return seen;
    return new Promise((resolve, reject) => {
      const timer = setTimeout(() => {
        this.off("input", listener);
        reject(new Error(`No ${label} input within ${TIMEOUT}ms`));
      }, TIMEOUT);
      const listener = (row) => {
        if (!matches(row)) return;
        clearTimeout(timer);
        this.off("input", listener);
        resolve(row);
      };
      this.on("input", listener);
    });
  }
}

const stamped = (row, instance) => row.targetInstance === instance
  && Number.isFinite(row.localX) && Number.isFinite(row.localY);
const isClick = (row) => row.kind === "click" && row.button === "left";
const fullClick = (row) => isClick(row) && row.pressed === undefined;
const retargeted = (row, [x, y]) => row.kind === "hover"
  && row.targetInstance === undefined && row.targetPath === undefined
  && Math.hypot(row.coordX - x, row.coordY - y) <= 20;

function verifyReceiver(receiver, thread) {
  assert.equal(receiver.phase, "streaming", "The stage left streaming");
  assert.equal(receiver.thread, thread, `Unexpected receiver thread (fallback: ${receiver.reason})`);
  assert.equal(receiver.stageThread, thread, "Stage thread and stats diverged");
  assert.equal(receiver.reason, null, "The receiver fell back");
  assert(receiver.hasProbe, "Latency probe is missing");
}

async function waitForCondition(probe, timeoutMs, now = () => performance.now(), pause = delay) {
  const start = now();
  const stop = new AbortController();
  const elapsed = () => now() - start;
  async function sample() {
    let remainingMs = timeoutMs;
    while (!stop.signal.aborted && remainingMs > 0) {
      const matched = await probe(Math.ceil(remainingMs), timeoutMs - remainingMs);
      remainingMs = timeoutMs - elapsed();
      if (stop.signal.aborted || remainingMs <= 0) return false;
      if (matched) return true;
      await pause(Math.min(SAMPLE_INTERVAL_MS, remainingMs), undefined, { signal: stop.signal });
      remainingMs = timeoutMs - elapsed();
    }
    return false;
  }
  try {
    const matched = await Promise.race([delay(timeoutMs, false, { signal: stop.signal }), sample()]);
    return { matched, elapsedMs: Math.round(elapsed()) };
  } finally {
    stop.abort();
  }
}

function texturesSettled() {
  let quietSince;
  let lastMisses;
  return ({ draws, deferredPayloads, missedPayloads }, elapsedMs) => {
    // Worker stats arrive in batches. Give new payloads time to show up in the counters.
    if (draws > 0 && deferredPayloads === 0 && Number.isFinite(missedPayloads)) {
      if (quietSince === undefined || missedPayloads !== lastMisses) quietSince = elapsedMs;
      lastMisses = missedPayloads;
      return elapsedMs - quietSince >= TEXTURE_QUIET_MS;
    }
    quietSince = undefined;
    return false;
  };
}

async function launchChromium(chromium, options, executablePath) {
  if (executablePath) return chromium.launch({ ...options, executablePath });
  if (existsSync(chromium.executablePath())) return chromium.launch({ ...options, channel: "chromium" });
  try {
    // Playwright's default headless launch also works with a shell-only installation.
    return await chromium.launch(options);
  } catch (error) {
    if (!error.message.includes("Executable doesn't exist at")) throw error;
    throw new Error("Chromium is missing for the frontend's Playwright version. Run "
      + "`cd frontend && npx playwright install chromium` or supply --chromium PATH.", { cause: error });
  }
}

async function openSeat(page, { url, joinName }) {
  const namedUrl = new URL(url);
  if (joinName) namedUrl.searchParams.set("name", joinName);
  const open = (target) => page.goto(target.href, { waitUntil: "domcontentloaded" });
  if (!joinName || url.searchParams.has("name")) {
    await open(namedUrl);
    return;
  }
  await open(url);
  const form = page.getByTestId("join-form");
  const picker = page.getByTestId("mirror-join-picker-view");
  await picker.or(page.locator(STREAMING)).first().waitFor({ state: "visible" });
  if (await form.isVisible()) {
    await page.getByTestId("join-name-input").fill(joinName);
    await page.getByTestId("join-submit").tap();
  } else {
    await open(namedUrl);
  }
}

async function checkGesture(config, desk) {
  const { check, point, targetInstance } = config;
  const { inputs } = desk;
  const evidence = { input: [] };
  await desk.proof("before", config.before);
  await desk.onCanvas(point);
  await desk.confirm(false);
  await desk.proof("before-outcome", config.after, false);
  if (check === "held-card-lift") {
    await desk.hand();
    await desk.onCanvas(config.dragTo);
    const pressAt = inputs.rows.length;
    await desk.drag(point, config.dragTo, async () => {
      evidence.input.push(await inputs.wait(pressAt,
        (row) => isClick(row) && row.pressed === true && stamped(row, targetInstance), "targeted drag press"));
      await desk.waitForProof("held", config.after);
      assert(!inputs.rows.slice(pressAt).some((row) => isClick(row) && row.pressed === false),
        "The drag released before the held screenshot");
    });
    evidence.input.push(await inputs.wait(pressAt,
      (row) => isClick(row) && row.pressed === false, "drag release"));
    return evidence;
  }

  const firstAt = inputs.rows.length;
  await desk.tap(point);
  evidence.input.push(await inputs.wait(firstAt, (row) => row.kind === "hover" && stamped(row, targetInstance), "targeted hover"));
  if (check === "confirm-tap") {
    await desk.confirm(true);
    await desk.shot("confirm-visible");
  }
  if (check === "tap-to-focus" || check === "pointer-targets") {
    await desk.waitForProof("focused", config.after);
  }
  assert(!inputs.rows.slice(firstAt).some(isClick), "The first tap sent a left click");
  if (check === "pointer-targets") return evidence;
  await desk.onCanvas(point);
  await delay(RETAP_AFTER_MS);
  const secondAt = inputs.rows.length;
  await desk.tap(point);
  const click = await inputs.wait(secondAt, (row) => fullClick(row) && stamped(row, targetInstance), "targeted retap click");
  evidence.input.push(click);
  if (check === "confirm-tap") await desk.confirm(false);
  if (check === "reward-focus") {
    const afterClick = inputs.rows.indexOf(click) + 1;
    evidence.input.push(await inputs.wait(afterClick, (row) => retargeted(row, config.nextReward), "successor reward hover"));
  }
  if (check !== "tap-to-focus") await desk.waitForProof("after", config.after);
  return evidence;
}

async function runLive(config) {
  const out = config.out;
  await mkdir(out, { recursive: true });
  const report = {
    check: config.check ?? "capture", expectedThread: config.thread, status: "fail",
    screenshots: [], timeToMatchMs: {}
  };
  const owner = "stream-gestures";
  let leased = false;
  let browser;
  let page;
  let shot;
  let interrupted = false;
  const stop = () => {
    interrupted = true;
    void browser?.close().catch(() => {});
  };
  const inputs = new Inputs();
  try {
    acquireLease({ owner, resources: [`exclusive:browser:stream-gestures:${config.url.host}`] });
    leased = true;
    process.on("SIGINT", stop);
    process.on("SIGTERM", stop);
    const require = createRequire(new URL("../frontend/package.json", import.meta.url));
    const { chromium } = require("@playwright/test");
    browser = await launchChromium(chromium, {
      headless: true,
      handleSIGINT: false, handleSIGTERM: false,
      env: Object.fromEntries(Object.entries(process.env).filter(([name]) =>
        !["DISPLAY", "WAYLAND_DISPLAY", "GAMESCOPE_WAYLAND_DISPLAY"].includes(name))),
      args: ["--force-color-profile=srgb", "--disable-background-timer-throttling", "--disable-renderer-backgrounding"]
    }, config.chromium);
    assert(!interrupted, "Gesture validation interrupted");
    const context = await browser.newContext({ viewport: VIEWPORT, hasTouch: true, deviceScaleFactor: 1 });
    page = await context.newPage();
    page.setDefaultTimeout(TIMEOUT);
    page.on("websocket", (socket) => socket.on("framesent", ({ payload }) => inputs.record(payload)));
    const cdp = await context.newCDPSession(page);
    const touch = (type, point) => cdp.send("Input.dispatchTouchEvent", {
      type, touchPoints: point ? [{ x: point[0], y: point[1] }] : []
    });
    shot = async (name, clip, timeout = TIMEOUT) => {
      const path = resolve(out, `${name}.png`);
      await page.screenshot({ path, clip, timeout, scale: "css", animations: "disabled" });
      if (!report.screenshots.includes(path)) report.screenshots.push(path);
      return path;
    };
    await openSeat(page, config);
    await page.locator(STREAMING).waitFor({ timeout: 30_000 });
    const receiver = () => page.evaluate((stage) => ({
      thread: window.__renderStreamStats?.().receiverThread,
      reason: window.__renderStreamStats?.().fallbackReason,
      stageThread: document.querySelector(stage)?.dataset.receiverThread,
      phase: document.querySelector(stage)?.dataset.streamPhase,
      hasProbe: typeof window.__couchLatProbe === "function"
    }), STAGE);
    const checkReceiver = async () => {
      report.receiver = await receiver();
      verifyReceiver(report.receiver, config.thread);
    };
    await checkReceiver();
    const settled = texturesSettled();
    const settleResult = await waitForCondition(async (_remainingMs, elapsedMs) => {
      const stats = await page.evaluate(() => {
        const { draws, deferredPayloads, missedPayloads } = window.__renderStreamStats?.() ?? {};
        return { draws, deferredPayloads, missedPayloads };
      });
      return settled(stats, elapsedMs);
    }, TEXTURE_TIMEOUT);
    report.textureSettleMs = settleResult.elapsedMs;
    assert(settleResult.matched, `Stream textures did not settle within ${TEXTURE_TIMEOUT}ms`);
    await shot("before");
    if (!config.capture) {
      async function captureMatches(name, spec, timeout = TIMEOUT) {
        const deadline = performance.now() + timeout;
        const path = await shot(`${name}-crop`, spec.clip, timeout);
        const remainingMs = Math.ceil(deadline - performance.now());
        if (remainingMs <= 0) return false;
        const maxDiffPixels = Math.floor(spec.clip.width * spec.clip.height * 0.04);
        const { stdout } = await promisify(execFile)("sts2", [
          "--json", "dev", "screenshot-diff", "--baseline", spec.image, "--actual", path,
          "--max-diff-pixels", String(maxDiffPixels), "--max-diff-ratio", "0.04",
          "--pixel-tolerance", "8", "--bundle-dir", resolve(out, `${name}-diff`)
        ], { timeout: remainingMs }).catch((error) => {
          // The CLI returns a structured comparison on both pass and mismatch.
          if (!error.stdout) throw error;
          return error;
        });
        const diff = JSON.parse(stdout);
        const matched = diff.error?.code === "visual_mismatch" ? diff.error.comparison?.matched : diff.matched;
        assert.equal(typeof matched, "boolean", "Screenshot diff did not return a comparison");
        return matched;
      }
      const evidence = await checkGesture(config, {
        inputs,
        shot,
        async proof(name, spec, expected = true) {
          assert.equal(await captureMatches(name, spec), expected, `${name} image comparison failed`);
        },
        async waitForProof(name, spec) {
          report.timeToMatchMs[name] = null;
          const result = await waitForCondition((remainingMs) => captureMatches(name, spec, remainingMs), MATCH_TIMEOUT);
          assert(result.matched, `${name} image did not match within ${MATCH_TIMEOUT}ms`);
          report.timeToMatchMs[name] = result.elapsedMs;
        },
        async onCanvas(point) {
          const selector = `${STAGE}[data-stream-phase="streaming"] ${CANVAS}`;
          const visible = await page.evaluate(({ point, selector }) =>
            document.elementFromPoint(...point)?.matches(selector), { point, selector });
          assert(visible, `Touch point ${point.join(",")} is outside the visible stream canvas`);
        },
        confirm: (shown) => page.locator(CONFIRM).waitFor({ state: shown ? "visible" : "hidden" }),
        hand: () => page.locator(HAND).waitFor({ state: "visible" }),
        tap: ([x, y]) => page.touchscreen.tap(x, y),
        async drag(from, to, whileHeld) {
          await touch("touchStart", from);
          try {
            for (let i = 1; i <= 8; i++) {
              await touch("touchMove", from.map((value, axis) => value + (to[axis] - value) * i / 8));
            }
            await whileHeld();
          } finally {
            // Drop back on the hand so checking the lift does not play the card.
            try { await touch("touchMove", from); }
            finally { await touch("touchEnd"); }
          }
        }
      });
      await checkReceiver();
      report.input = evidence.input;
      const probe = await page.evaluate(() => window.__couchLatProbe());
      await writeFile(resolve(out, "latency.json"), JSON.stringify(probe));
      const probeIds = new Set(probe.inputs.map((row) => row.id));
      assert(evidence.input.every((row) => probeIds.has(row.requestId)), "Gesture input is missing from the latency probe");
      await shot("after");
    }
    report.status = "pass";
  } catch (error) {
    report.error = interrupted ? "Gesture validation interrupted" : error.message;
    if (shot) await shot("failure").catch(() => {});
    if (page) {
      const probe = await page.evaluate(() => window.__couchLatProbe?.()).catch(() => undefined);
      if (probe) await writeFile(resolve(out, "failure-latency.json"), JSON.stringify(probe));
    }
  } finally {
    try { await browser?.close(); }
    finally {
      if (leased) releaseLease({ owner });
      process.off("SIGINT", stop);
      process.off("SIGTERM", stop);
    }
  }
  await writeFile(resolve(out, "verdict.json"), JSON.stringify(report, null, 2) + "\n");
  console.log(JSON.stringify(report));
  return report.status === "pass" ? 0 : 1;
}

async function main() {
  const { values } = parseArgs({ options: OPTIONS });
  if (values.help) { console.log(USAGE); return 0; }
  if (values["self-test"]) {
    assert.equal(Object.keys(values).length, 1, "--self-test runs alone");
    await selfTest();
    return 0;
  }
  assert(process.env.CODEX_ORCH_WORKER !== "1", "Run live gestures from the orchestrator");
  const descriptor = values.descriptor && resolve(values.descriptor);
  const raw = descriptor ? JSON.parse(await readFile(descriptor, "utf8")) : {};
  const config = makeConfig({
    ...raw,
    ...(values.origin ? { origin: values.origin, seatUrl: undefined } : {}),
    ...(values["seat-url"] ? { seatUrl: values["seat-url"], origin: undefined } : {}),
    ...(values["receiver-worker"] ? { receiverWorker: values["receiver-worker"] } : {}),
    ...(values["join-name"] ? { joinName: values["join-name"] } : {}),
    chromium: values.chromium ?? raw.chromium, capture: values.capture, out: values.out ?? raw.out
  }, descriptor ? dirname(descriptor) : process.cwd());
  assert(!(values.origin && values["seat-url"]), "Specify only one URL override");
  return runLive(config);
}

async function selfTest() {
  const instance = "18446744073709551615";
  const fixture = {
    seatUrl: "http://localhost:8080/?seat=2&renderer=dom&rsRecord=1",
    out: ".local/gestures", point: [170, 220], targetInstance: instance,
    before: { image: "before.png", clip: [160, 210, 20, 20] },
    after: { image: "after.png", clip: [160, 30, 20, 20] },
    dragTo: [170, 110], nextReward: [300, 450]
  };
  const config = (check) => makeConfig({ ...fixture, check }, "/fixture");
  const main = makeConfig({ ...fixture, capture: true, receiverWorker: 0 }, "/fixture");
  const origin = "http://localhost:8080";
  const captureUrl = (address) => makeConfig({ ...address, out: fixture.out, capture: true }, "/fixture").url;
  assert.equal(captureUrl({ origin }).pathname, "/legacy/");
  const seat = captureUrl({ seatUrl: origin + "/?seat=2" });
  assert.equal(seat.pathname, "/legacy/");
  assert.equal(seat.searchParams.get("seat"), "2");
  assert.equal(captureUrl({ seatUrl: origin + "/custom/" }).pathname, "/custom/");
  assert.equal(main.thread, "main");
  assert.equal(main.url.searchParams.get("receiverWorker"), "0");
  assert.equal(main.url.searchParams.get("seat"), "2");
  assert.equal(main.url.searchParams.get("renderer"), "stream");
  assert.equal(main.url.searchParams.get("latProbe"), "1");
  assert(!main.url.searchParams.has("rsRecord"));
  assert.equal(config("tap-to-focus").thread, "worker");
  assert.equal(config("tap-to-focus").before.image, "/fixture/before.png");
  assert.throws(() => makeConfig({ ...fixture, check: "pointer-targets", after: undefined }, "/fixture"), /after.image/);
  const receiver = { phase: "streaming", thread: "main", stageThread: "main", reason: null, hasProbe: true };
  verifyReceiver(receiver, "main");
  verifyReceiver({ ...receiver, thread: "worker", stageThread: "worker" }, "worker");
  assert.throws(() => verifyReceiver({ ...receiver, reason: "no-offscreen" }, "worker"), /fallback: no-offscreen/);
  assert.throws(() => verifyReceiver({ ...receiver, stageThread: "worker" }, "main"), /Stage thread and stats diverged/);

  function waitForCaptures(captures) {
    let elapsedMs = 0;
    return waitForCondition(captures, 250, () => elapsedMs, async (ms) => { elapsedMs += ms; });
  }
  let captures = 0;
  assert.deepEqual(await waitForCaptures(async () => ++captures === 3), { matched: true, elapsedMs: 200 });
  assert.equal(captures, 3);
  captures = 0;
  assert.deepEqual(await waitForCaptures(async () => { captures++; return false; }), { matched: false, elapsedMs: 250 });
  assert.equal(captures, 3);
  assert.equal((await waitForCondition(() => new Promise(() => {}), 20)).matched, false);

  const settled = texturesSettled();
  const stats = { draws: 1, deferredPayloads: 0, missedPayloads: 1 };
  assert(!settled({ ...stats, draws: 0 }, 0));
  assert(!settled(stats, 100));
  assert(!settled({ ...stats, deferredPayloads: 2 }, 700));
  assert(!settled(stats, 7_000));
  assert(!settled({ ...stats, missedPayloads: 3 }, 7_100));
  assert(!settled({ ...stats, missedPayloads: 3 }, 7_849));
  assert(settled({ ...stats, missedPayloads: 3 }, 7_850));

  const launchOptions = { headless: true };
  const fakeChromium = {
    // The script exists, so it can stand in for the full pinned browser.
    executablePath: () => fileURLToPath(import.meta.url),
    launch: async (options) => options
  };
  assert.deepEqual(await launchChromium(fakeChromium, launchOptions), { ...launchOptions, channel: "chromium" });
  assert.deepEqual(await launchChromium(fakeChromium, launchOptions, "/browser"), { ...launchOptions, executablePath: "/browser" });
  const shellOnly = { ...fakeChromium, executablePath: () => "" };
  assert.deepEqual(await launchChromium(shellOnly, launchOptions), launchOptions);
  await assert.rejects(launchChromium({
    ...shellOnly, async launch() { throw new Error("Executable doesn't exist at its pinned path"); }
  }, launchOptions), /Chromium is missing for the frontend's Playwright version/);

  for (const showForm of [true, false]) {
    const actions = [];
    const ready = { or: () => ready, first: () => ready, async waitFor() {} };
    const url = new URL("http://localhost:8080/?renderer=stream");
    await openSeat({
      async goto(href) { actions.push(new URL(href).searchParams.get("name")); },
      locator: () => ready,
      getByTestId: (id) => ({
        ...ready, async isVisible() { return showForm && id === "join-form"; },
        async fill(value) { actions.push([id, value]); },
        async tap() { actions.push(id); }
      })
    }, { url, joinName: "Ann Lee" });
    assert.deepEqual(actions, showForm ? [null, ["join-name-input", "Ann Lee"], "join-submit"] : [null, "Ann Lee"]);
    assert.equal(url.searchParams.get("renderer"), "stream");
    assert(!url.searchParams.has("name"));
  }

  function fakeDesk(fault = {}) {
    const inputs = new Inputs();
    const trace = [];
    const stamp = { targetInstance: instance, localX: 10, localY: 20 };
    const record = (data) => inputs.record(JSON.stringify({ type: "input", requestId: String(inputs.rows.length), ...data }));
    let taps = 0;
    let held = false;
    return {
      inputs,
      trace,
      async proof(name, _spec, expected = true) {
        if (name === "before" && fault.wrongScene) assert.fail("before image comparison failed");
        trace.push([name, expected]);
      },
      async waitForProof(name) {
        if (name === "held") assert(held, "The screenshot must verify the held card");
        trace.push(name);
      },
      async onCanvas() {},
      async confirm(shown) { trace.push(shown ? "visible" : "hidden"); },
      async hand() { trace.push("hand"); },
      async shot(name) { trace.push(name); },
      async drag(_from, _to, whileHeld) {
        held = true;
        record({ kind: "click", button: "left", pressed: true, ...stamp });
        try { await whileHeld(); }
        finally {
          held = false;
          record({ kind: "click", button: "left", pressed: false });
        }
      },
      async tap() {
        taps++;
        record({ kind: "hover", ...stamp });
        if (taps === 2 || fault.earlyClick) record({ kind: "click", button: "left", ...stamp });
        if (taps === 2) record({ kind: "hover", coordX: 300, coordY: 450 });
      }
    };
  }

  for (const [check, expectedKinds] of [
    ["tap-to-focus", ["hover", "click"]],
    ["pointer-targets", ["hover"]],
    ["confirm-tap", ["hover", "click"]],
    ["held-card-lift", ["click", "click"]],
    ["reward-focus", ["hover", "click", "hover"]]
  ]) {
    const desk = fakeDesk();
    const { input } = await checkGesture(config(check), desk);
    assert.deepEqual(input.map((row) => row.kind), expectedKinds);
    assert(desk.trace.includes({
      "tap-to-focus": "focused", "pointer-targets": "focused", "confirm-tap": "after",
      "held-card-lift": "held", "reward-focus": "after"
    }[check]));
    if (check === "confirm-tap") {
      assert.deepEqual(desk.trace, [
        ["before", true], "hidden", ["before-outcome", false], "visible", "confirm-visible", "hidden", "after"
      ]);
    }
    if (check === "held-card-lift") {
      assert.deepEqual(desk.trace, [["before", true], "hidden", ["before-outcome", false], "hand", "held"]);
      assert.deepEqual(input.map((row) => row.pressed), [true, false]);
    }
  }

  const wrongScene = fakeDesk({ wrongScene: true });
  await assert.rejects(checkGesture(config("tap-to-focus"), wrongScene), /before image comparison/);
  assert.equal(wrongScene.inputs.rows.length, 0);
  await assert.rejects(checkGesture(config("confirm-tap"), fakeDesk({ earlyClick: true })), /first tap sent a left click/);
  assert.throws(() => makeConfig({ ...fixture, check: "tap-to-focus", targetInstance: Number(instance) }, "/fixture"), /decimal string/);
  assert(!retargeted({ kind: "hover", coordX: 100, coordY: 100 }, fixture.nextReward));
  assert(!retargeted({ kind: "hover", coordX: 300, coordY: 450, targetInstance: instance }, fixture.nextReward));

  const guard = fileURLToPath(new URL("./claude-guard-bash.sh", import.meta.url));
  for (const [command, worker, denied] of [
    ["node scripts/validate-stream-gestures-live.mjs --descriptor seat.json", "1", true],
    ["cd scripts && ./validate-stream-gestures-live.mjs --capture", "1", true],
    ['node "scripts/validate-stream-gestures-live.mjs" --self-test', "1", false],
    ["git add scripts/validate-stream-gestures-live.mjs", "1", false],
    ["node scripts/validate-stream-gestures-live.mjs --descriptor seat.json", "0", false]
  ]) {
    const result = spawnSync("bash", [guard], {
      input: JSON.stringify({ cwd: process.cwd(), tool_input: { command } }), encoding: "utf8",
      env: { ...process.env, CODEX_ORCH_WORKER: worker }
    });
    assert.equal(result.status, 0, result.stderr);
    const decision = result.stdout ? JSON.parse(result.stdout).hookSpecificOutput.permissionDecision : undefined;
    assert.equal(decision === "deny", denied, command);
  }
  console.log("stream gesture self-test passed (5 gesture paths, 2 failure paths, 3 condition waits, "
    + "texture readiness, 4 browser paths, 2 join paths, config and 5 guard cases)");
}

try {
  process.exitCode = await main();
} catch (error) {
  console.error(error.message);
  process.exitCode = error.exitCode ?? 1;
}
