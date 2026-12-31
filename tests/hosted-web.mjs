// Exercise the real static routes, session control and stream relay with both installed pages.
import assert from "node:assert/strict";
import { createHash, X509Certificate } from "node:crypto";
import { copyFileSync, cpSync, readFileSync, writeFileSync } from "node:fs";
import { createRequire } from "node:module";
import { hasMirrorMarker, localProxy } from "./browser-page.mjs";

const [payload, out, client, rs, display, ...engines] = process.argv.slice(2);
const fixture = client + "/web/tests/session-fixture.mjs";
const { launch, startHub, stopFixtures } = await import(fixture);
const { chromium, expect, firefox, webkit } = createRequire(fixture)("@playwright/test");
const assembly = "tests/CouchCoop.Mod.Tests/bin/Debug/net9.0/CouchCoop.Mod.Tests.dll";
const key = new X509Certificate(readFileSync(out + "/cert.pem")).publicKey.export({ type: "spki", format: "der" });
const pin = createHash("sha256").update(key).digest("base64");

async function installPreviousWorker(context, origin, site) {
  // Hold a controlled tab open through the upgrade, including the old shell cache.
  writeFileSync(site + "/index.html", "<!doctype html><title>Previous version</title>");
  copyFileSync(out + "/old-sw.js", site + "/sw.js");
  copyFileSync(out + "/old-offline.html", site + "/offline.html");
  const old = await context.newPage();
  await old.goto(origin);
  await old.evaluate(async () => {
    function nextController() {
      return new Promise(resolve => {
        const timeout = setTimeout(() => resolve(false), 15000);
        navigator.serviceWorker.addEventListener("controllerchange", () => {
          // skipWaiting can change the controller before activation finishes deleting caches.
          const worker = navigator.serviceWorker.controller;
          function activated() {
            if (worker.state !== "activated") return;
            clearTimeout(timeout);
            resolve(true);
          }
          worker.addEventListener("statechange", activated);
          activated();
        }, { once: true });
      });
    }
    const installed = nextController();
    await navigator.serviceWorker.register("/sw.js", { updateViaCache: "none" });
    if (!await installed) throw new Error("v0.7.4 worker did not take control");
    window.replaced = nextController();
  });
  assert.ok((await old.evaluate(() => caches.keys())).includes("couchcoop-shell-v1"));
  for (const file of ["index.html", "sw.js", "offline.html"])
    copyFileSync(payload + "/frontend/" + file, site + "/" + file);
  return old;
}

async function useProfile(page, control) {
  await page.locator(".shell .settings-button").click();
  await page.getByRole("tab", { name: "Session" }).click();
  const confirm = page.locator("[data-action-id=confirm]");
  // A newer grant can supersede the action between the click and receipt at the host.
  for (let attempt = 1; attempt <= 3; attempt++) {
    await expect(confirm).toBeEnabled();
    await control.waitForEvent("framereceived", { predicate: ({ payload }) => {
      const message = JSON.parse(payload);
      return message.type === "choices" && message.actions.includes("confirm");
    } });
    let id;
    const result = control.waitForEvent("framereceived", { predicate: ({ payload }) => {
      const message = JSON.parse(payload);
      return id !== undefined && message.type === "result" && message.requestId === id;
    } });
    const action = control.waitForEvent("framesent", { predicate: ({ payload }) => {
      const message = JSON.parse(payload);
      if (message.action?.id !== "confirm") return false;
      id = message.requestId;
      return true;
    } });
    const [reply] = await Promise.all([result, action, confirm.click()]);
    const { outcome } = JSON.parse(reply.payload);
    if (outcome === "refused" && attempt < 3) continue;
    assert.equal(outcome, "ok");
    return;
  }
}

async function exercise(context, origin, host, site, secure, engine) {
  const old = secure && await installPreviousWorker(context, origin, site);
  const page = await context.newPage();
  const errors = [], layers = [];
  let control, stream;
  context.on("weberror", error => errors.push(error.error().message));
  page.on("websocket", socket => {
    if (socket.url().includes("/render-stream/")) stream = socket;
    if (!socket.url().endsWith("/client/session/control")) return;
    control = socket;
    socket.on("framesent", ({ payload }) => {
      const message = JSON.parse(payload);
      if (message.type === "join" || message.type === "fallback") layers.push(message.layer);
    });
  });
  try {
    await page.goto(origin + "/?name=Alex&seat=old");
    assert.equal(await page.evaluate(() => isSecureContext), secure);
    await expect(page.getByLabel("Player name")).toHaveValue("Alex");
    if (old) {
      assert.ok(await old.evaluate(() => window.replaced), "hosted worker did not replace v0.7.4");
      assert.deepEqual(await old.evaluate(() => caches.keys()), ["hosted-client-offline"]);
    } else await expect(page.getByText("Unencrypted local connection")).toBeVisible();
    await Promise.all([host.wait(/^session receipt 1$/), page.getByRole("button", { name: "Join", exact: true }).click()]);
    await expect(page.locator("canvas.stream")).toBeVisible();
    assert.deepEqual(layers, ["B"]);
    if (secure) {
      const mirror = await context.newPage();
      const [socket] = await Promise.all([
        mirror.waitForEvent("websocket", ws => new URL(ws.url()).pathname === "/ws"),
        host.wait(/^session shared mirror$/),
        mirror.goto(origin + "/legacy/?name=&renderer=mirror"),
      ]);
      const prefix = `.local/hosted-web-${engine}`;
      assert.equal(await hasMirrorMarker(mirror, prefix + "-empty.png"), false, "marker before scene");
      const rendered = socket.waitForEvent("framesent", ({ payload }) => payload === '{"type":"scene-ack"}');
      host.command("mirror");
      await rendered;
      await expect(mirror.getByTestId("mirror-frame")).toBeVisible();
      assert.ok(await hasMirrorMarker(mirror, prefix + "-mirror.png"), "legacy scene marker missing");
      await expect(mirror.getByTestId("player-picker")).toHaveCount(0);
      await expect(mirror.getByTestId("join-form")).toHaveCount(0);
      await page.bringToFront();
      await stream.waitForEvent("framesent", ({ payload }) => {
        if (typeof payload !== "string") return false;
        const message = JSON.parse(payload);
        return message.type === "ack" && message.stage === "submitted";
      });
      await expect(page.locator("canvas.stream")).toBeVisible();
      console.log("Legacy marker absent before scene, drawn after scene, next stream frame submitted");
    }
    await useProfile(page, control);
    assert.deepEqual(layers, ["B"]);
    assert.deepEqual(errors, []);
  } catch (error) {
    console.error({ layers, errors, text: (await page.locator("body").innerText()).slice(0, 500) });
    throw error;
  }
}

async function verify(engine, secure, hub) {
  const site = out + "/frontend";
  const host = launch("dotnet", [assembly, "session-host", out + "/cert.pem", out + "/key.pem",
    hub, out + "/evidence/live-token", 1920, 1080, "hosted", site], { env: { ...process.env,
    COUCHCOOP_SESSION_B: "1", COUCHCOOP_SESSION_A: "0", COUCHCOOP_LEGACY_PAGE: "1",
    COUCHCOOP_SESSION_HOST_BIND: "127.0.0.1", COUCHCOOP_CLIENT_ORIGIN: "",
    GRC_LIVE_ALLOWED_ORIGINS: "http://127.0.0.1:" + hub } });
  const port = Number((await host.wait(/^session ready (\d+)$/))[1]);
  const origin = (secure ? "https" : "http") + "://game.local:" + port;
  const proxy = await localProxy(port);
  let browser;
  try {
    const options = { proxy: { server: "http://127.0.0.1:" + proxy.address().port } };
    if (engine === "chrome") browser = await chromium.launch({ ...options, channel: "chromium",
      args: ["--enable-unsafe-swiftshader", "--ignore-certificate-errors-spki-list=" + pin] });
    else if (engine === "webkit") browser = await webkit.launch(options);
    else {
      assert.ok(engine === "firefox" && display);
      browser = await firefox.launch({ ...options, headless: false,
        env: { ...process.env, DISPLAY: display, GDK_BACKEND: "x11" },
        firefoxUserPrefs: { "webgl.force-enabled": true, "gfx.webrender.software": true } });
    }
    const context = await browser.newContext({ ignoreHTTPSErrors: true });
    context.setDefaultTimeout(15000);
    await exercise(context, origin, host, site, secure, engine);
    console.log("PASS", engine, origin, "picture and B control", secure ? "v0.7.4 upgrade and shared mirror" : "insecure context");
  } finally {
    await browser?.close();
    proxy.close();
    host.command("stop");
  }
}

try {
  for (const folder of ["frontend", "frontend-legacy"]) cpSync(payload + "/" + folder, out + "/" + folder, { recursive: true });
  const hub = await startHub(out, rs, { GRC_LIVE_MAX_CONNECTIONS: "2",
    GRC_ITEM_META: "instance_id,mouse_filter", GRC_HC_FORMATION: "inline" });
  for (const engine of engines) for (const secure of [false, true]) await verify(engine, secure, hub);
} finally {
  stopFixtures();
}
