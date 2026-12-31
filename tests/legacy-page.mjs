// The old renderer's page against this host and the C# session host's scripted game. No page gets a stream.
import assert from "node:assert/strict";
import { createHash, X509Certificate } from "node:crypto";
import { once } from "node:events";
import { cpSync, readFileSync, writeFileSync } from "node:fs";
import { createServer } from "node:https";
import { createRequire } from "node:module";
import { extname } from "node:path";
import { hasMirrorMarker, localProxy } from "./browser-page.mjs";

const [payload, out, old, client, display, ...engines] = process.argv.slice(2);
const fixture = client + "/web/tests/session-fixture.mjs";
const { launch, stopFixtures } = await import(fixture);
const { chromium, expect, firefox, webkit } = createRequire(fixture)("@playwright/test");
const assembly = "tests/CouchCoop.Mod.Tests/bin/Debug/net9.0/CouchCoop.Mod.Tests.dll";
const key = new X509Certificate(readFileSync(out + "/cert.pem")).publicKey.export({ type: "spki", format: "der" });
const pin = createHash("sha256").update(key).digest("base64");
const website = "https://sts2-couch.pages.dev";
// A page that asked for a stream would load one of these.
const receiver = /\/render-stream|\/receiver\/|streamWorker|rs_gsw/;

// Both pages are staged as build-local-mod.sh stages them. A tab of v0.7.4 still holds the page that release
// served at the root, so that case has it there.
function stage(name, root) {
  cpSync(root, `${out}/${name}/frontend`, { recursive: true });
  cpSync(payload + "/frontend-legacy", `${out}/${name}/frontend-legacy`, { recursive: true });
  return `${out}/${name}/frontend`;
}

// The v0.7.4 build of the public Website, at its own name through the test proxy.
async function serveWebsite() {
  const tls = { cert: readFileSync(out + "/cert.pem"), key: readFileSync(out + "/key.pem") };
  const types = { ".html": "text/html", ".js": "text/javascript", ".css": "text/css" };
  const server = createServer(tls, (req, res) => {
    const { pathname } = new URL(req.url, website);
    const file = pathname === "/" ? "/index.html" : pathname;
    try {
      const body = readFileSync(old + "/website" + file);
      res.writeHead(200, { "content-type": types[extname(file)] ?? "application/octet-stream" }).end(body);
    } catch {
      res.writeHead(404).end();
    }
  });
  server.listen(0, "127.0.0.1");
  await once(server, "listening");
  return server;
}

async function exercise(context, url, { old: previous, seat, website: public_ }, shot) {
  const page = await context.newPage();
  const sent = [], sessions = [], requests = [], errors = [];
  let acknowledged;
  const drawn = new Promise(resolve => acknowledged = resolve);
  context.on("request", request => requests.push(request.url()));
  page.on("pageerror", error => errors.push(error.message));
  page.on("websocket", socket => {
    requests.push(socket.url());
    socket.on("framesent", ({ payload }) => {
      if (typeof payload !== "string") return;
      sent.push(JSON.parse(payload));
      if (payload === '{"type":"scene-ack"}') acknowledged();
    });
    socket.on("framereceived", ({ payload }) => {
      if (typeof payload !== "string") return;
      const message = JSON.parse(payload);
      if (message.type === "session") sessions.push(message);
    });
  });
  try {
    const started = Date.now();
    await page.goto(url);
    // The Website asks before it reaches a game on the local network.
    if (public_) await page.getByRole("button", { name: "Connect to the game" }).click();
    // A page that waited for a stream would never acknowledge a scene, or would do so far too late.
    await Promise.race([drawn, new Promise((_, reject) => setTimeout(() => reject(new Error("no scene-ack")), 20000))]);
    await expect.poll(() => hasMirrorMarker(page, shot + ".png"), { timeout: 10000 }).toBe(true);
    const took = Date.now() - started;
    assert.ok(took < 20000, `stalled for ${took} ms`);
    if (seat) assert.ok(sent.some(message => message.type === "join"), "a seat is joined");
    if (public_) assert.ok(requests.some(u => u.endsWith("/app-boot.json"))
      && requests.some(u => new URL(u).pathname.startsWith("/legacy/app/")), "the Website loads this host's page");

    for (const session of sessions)
      for (const offer of ["renderStream", "renderStreamLan", "renderStreamUnavailableReason"])
        assert.ok(!(offer in session), "the host offers no stream: " + offer);
    const asked = sent.findIndex(message => message.type === "renderer" && message.renderer === "stream");
    if (asked >= 0) {
      assert.ok(previous, "today's page asks for no stream");
      assert.ok(sessions.some(s => s.rendererState?.state === "failed" && s.rendererState.reason === "no-capture"),
        "the request is refused");
      assert.ok(sent.slice(asked).some(m => m.type === "renderer" && m.renderer === "mirror"),
        "the page asks for its own renderer");
    }
    assert.deepEqual(requests.filter(u => receiver.test(new URL(u).pathname)), [], "no stream is loaded");
    assert.deepEqual(errors, []);
    // Only a tab of v0.7.4 still has a renderer row: the Website runs this host's page. That tab keeps the stored
    // choice ticked under a note of its own, but never reports a stream that stopped.
    const settings = await choice(page, shot + "-settings.png");
    assert.equal(settings.row, Boolean(previous && !public_), "who has a renderer choice");
    assert.ok(!settings.stopped, "settings report no stopped stream");
    // Its own note names the offer as the one thing missing: the receiver and WebGL2 are there, so it could ask.
    if (previous && !public_ && seat) assert.match(settings.reason, /Update the host mod/);
    return { took, asked: asked >= 0, sent: sent.filter(m => "renderer" in m).map(m => `${m.type}:${m.renderer}`), settings };
  } catch (error) {
    await page.screenshot({ path: shot + "-failed.png" }).catch(() => {});
    console.error({ sent: sent.slice(0, 20), sessions: sessions.slice(-2), errors,
      text: (await page.locator("body").innerText()).slice(0, 500) });
    throw error;
  }
}

// What the settings panel says about a renderer choice. Only v0.7.4 has the row.
async function choice(page, shot) {
  await page.getByTestId("mirror-settings-toggle").click();
  await expect(page.getByTestId("mirror-settings-panel")).toBeVisible();
  const row = page.getByTestId("mirror-renderer"), reason = page.getByTestId("mirror-renderer-reason");
  const present = await row.count() > 0;
  if (present) await page.getByTestId("mirror-settings-panel").screenshot({ path: shot });
  return {
    row: present,
    checked: present && await row.isChecked(),
    disabled: present && await row.isDisabled(),
    reason: await reason.count() ? await reason.innerText() : null,
    stopped: await page.getByTestId("mirror-renderer-stopped").count() > 0,
  };
}

async function verify(engine, browser, proxies, test) {
  const name = `${engine} ${test.name}`;
  const token = out + "/" + name.replaceAll(" ", "-");
  writeFileSync(token + ".view", "a".repeat(64));
  writeFileSync(token + ".audio", "b".repeat(64));
  const args = [assembly, "session-host", out + "/cert.pem", out + "/key.pem", "1", token + ".view", 1920, 1080,
    "hosted", test.old && !test.website ? sites.old : sites.today];
  if (test.seat) args.push("seat", "Alex", "2", token + ".view", token + ".audio");
  const host = launch("dotnet", args, { env: { ...process.env, COUCHCOOP_SESSION_B: "1", COUCHCOOP_SESSION_A: "0",
    COUCHCOOP_LEGACY_PAGE: "1", COUCHCOOP_SESSION_HOST_BIND: "127.0.0.1", COUCHCOOP_CLIENT_ORIGIN: "",
    COUCHCOOP_SAVE_BACKUPS: "off" } });
  let context, proxy;
  try {
    const port = Number((await host.wait(/^session ready (\d+)$/))[1]);
    proxy = await localProxy(port, { [new URL(website).host + ":443"]: pages.address().port });
    proxies.add(proxy);
    host.command("scene");
    await host.wait(/^session scene /);
    context = await browser.newContext({ ignoreHTTPSErrors: true, serviceWorkers: "block",
      proxy: { server: "http://127.0.0.1:" + proxy.address().port } });
    context.setDefaultTimeout(15000);
    // The stored choice of v0.7.4's new renderer.
    await context.addInitScript(() => localStorage.setItem("couchcoop.mirrorSettings.v1", '{"renderer":"stream"}'));
    const player = test.seat ? "Alex" : "";
    let url = `https://game.local:${port}${test.old ? "/" : "/legacy/"}?name=${player}`;
    // A join link names the game without a scheme, which the Website reads as plain HTTP. Safari lets no HTTPS
    // page load that, whatever the host, so WebKit gets the HTTPS address.
    const gameAddress = (engine === "webkit" ? "https://" : "") + "game.local:" + port;
    if (test.website) url = `${website}/?h=${gameAddress}&name=${player}`;
    const shot = ".local/legacy-page-" + name.replace(/[^a-z0-9.]+/gi, "-");
    const result = await exercise(context, url, test, shot);
    await context.close();
    // The host reports its end only if it lived through the case.
    const stopped = host.wait(/^session pack requests /);
    host.command("stop");
    await stopped;
    console.log("PASS", name, JSON.stringify(result));
  } catch (error) {
    console.error("FAIL", name, error.message);
    process.exitCode = 1;
    host.command("stop");
  } finally {
    await context?.close();
    proxy?.close();
    proxies.delete(proxy);
  }
}

const sites = { today: "", old: "" };
let pages;
const tests = [false, true].flatMap(seat => {
  const screen = seat ? "a seat" : "the host";
  return [
    { name: "today's page, " + screen, seat },
    { name: "v0.7.4 page, " + screen, seat, old: true },
    { name: "v0.7.4 Website, " + screen, seat, old: true, website: true },
  ];
});
const launchers = {
  chrome: () => chromium.launch({ channel: "chromium",
    args: ["--enable-unsafe-swiftshader", "--ignore-certificate-errors-spki-list=" + pin] }),
  webkit: () => webkit.launch(),
  firefox: () => firefox.launch({ headless: false,
    env: { ...process.env, DISPLAY: display, GDK_BACKEND: "x11" },
    firefoxUserPrefs: { "webgl.force-enabled": true, "gfx.webrender.software": true } }),
};

try {
  sites.today = stage("today", payload + "/frontend");
  sites.old = stage("old", old + "/page");
  pages = await serveWebsite();
  for (const engine of engines) {
    assert.ok(launchers[engine] && (engine !== "firefox" || display), "unknown engine " + engine);
    const browser = await launchers[engine]();
    const proxies = new Set();
    try {
      // Independent hosts and contexts: three at a time.
      const queue = [...tests];
      await Promise.all(Array.from({ length: 3 }, async () => {
        for (let test; (test = queue.shift());) await verify(engine, browser, proxies, test);
      }));
    } finally {
      await browser.close();
      for (const proxy of proxies) proxy.close();
    }
  }
} finally {
  pages?.close();
  pages?.closeAllConnections();
  stopFixtures();
}
