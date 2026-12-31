#!/usr/bin/env node
//
// Live probe for the pause menu's "Couch Co-Op QR Code" row -- the mid-run twin of the lobby QR button.
//
// The row opens one of two dialogs, by COUCHCOOP_HOST_DIALOG: the original, or the shared one ("new").
// Start the host and the probe with the same value.
//
// WHY IT EXISTS. The lobby button is gone the moment a run embarks, so a device that joined and then lost
// its browser (locked phone, closed tab, dropped Wi-Fi) had no way back to the join URL. The row is that way
// back, and every claim below is one the unit suites cannot make: the unit suites own the GATE, this owns
// the fact that a game-owned container actually laid our row out where we said it would.
//
// What it proves, in order:
//   1. it is safe to drive the live game at all                        [advisory live-session lock]
//   2. a HOSTED run can be reached from the host-lobby fixture         [one real seat joins, then all ready]
//   3. the pause menu carries the row, with the contract label
//   4. the row sits IMMEDIATELY ABOVE GiveUp in the game's own ButtonContainer
//   5. the CONTAINER laid it out -- its x/width match a game-owned sibling row's, and it is
//      vertically between its neighbours. Nothing in the mod positions it.
//   6. hovering + clicking it opens the dialog                         [NClickableControl is focus-gated]
//   7. with the dialog open, nothing of it reaches a passive client
//   8. the dialog closes by its Close button
//   9. in a SINGLEPLAYER run the row is shown and opens the dialog's solo form   [the gate, live]
//  10. every claim above has a screenshot under .sts2/artifacts/pause-menu-qr/
//
// The hosted legs run BEFORE the single player one on purpose: leg 2 is the only expensive, flaky-by-nature
// step here (it drives a real embark), so the evidence a reviewer actually wants is captured before
// anything can time out.
//
// Run standalone (a game must already be up):
//   node scripts/probe-pause-menu-qr.mjs
// or through the scenario, which also deploys + restarts the game:
//   sts2 --json test run tests/scenarios/pause-menu-qr.sts2.yaml

import { mkdir, writeFile } from "node:fs/promises";
import { fileURLToPath } from "node:url";
import {
  NAMES, HOST_DIALOG, DIALOG_PARTS, DIALOG_TITLE_TEXT, BUTTON_TEXT, SOLO_BUTTON_TEXT, SOLO_DIALOG_TITLE_TEXT,
  SCREEN_START_RUN_LOBBY, FIXTURE_HOST_LOBBY, FIXTURE_MAIN_MENU,
  ProbeError, assert, sleep, sts2,
  acquireLiveLock, releaseLiveLock,
  sceneTree, nodesNamed, findNodePath, nodeDetails,
  globalRect, isVisible, isEffectivelyVisible, textOf,
  hoverAndClick, openDialogPath, openDialogLeakPatterns,
  loadFixture, state, waitFor, lobbyNetGameType,
  screenshot, scanMirrorForQrNodes
} from "./probe-lib-lobby-qr.mjs";
import { joinSeats, closeBrowsers, actForPlayer } from "./probe-five-player-run.mjs";

const artifactDir = new URL("../.sts2/artifacts/pause-menu-qr/", import.meta.url);
const artifactDirPath = fileURLToPath(artifactDir);
const relArtifact = name => `.sts2/artifacts/pause-menu-qr/${name}`;

/** The node contract this probe asserts. Mirrors CouchCoopPauseMenuQrEntry's constants. */
const ROW_NAME = "CouchCoopPauseMenuQrButton";
const ENTRY_NAME = "CouchCoopPauseMenuQrEntry";
/** The game's own nodes the row is measured against. */
const GIVE_UP_NAME = "GiveUp";
const PAUSE_BUTTON_NAME = "PauseButton";
const RESUME_NAME = "Resume";
/** The parts of whichever dialog the host was started with, below the open dialog's path. */
const PARTS = DIALOG_PARTS[HOST_DIALOG];
/** The original dialog's single player panel. */
const COUCH_PLAY_NAME = "CouchCoopCouchPlayPanel";
/** A run fixture is ALWAYS the singleplayer SetUpNewSingleplayer path. */
const FIXTURE_SINGLEPLAYER_RUN = "tests/fixtures/act1-last-boss.sts2.fixture.yaml";

/** Rect tolerance in design units -- layout is integral, so this only absorbs float noise. */
const RECT_EPSILON = 0.5;

/** The host's compiled-in browser port, and the seat the embark needs. */
const DEFAULT_HOST_PORT = 13337;
const SEATS_FOR_EMBARK = 1;

/** How many times to press pause before calling it stuck -- a fresh run opens on Neow's intro. */
const PAUSE_OPEN_ATTEMPTS = 6;
/** How long the menu must stay open before it counts. */
const PAUSE_SETTLE_MS = 4000;

/**
 * What `joinSeats()` needs to put ONE real co-op seat in this host's lobby.
 *
 * Everything machine-specific is read from the environment, never written down here. `COUCHCOOP_GAME_ORIGIN`
 * is the same variable the mirror helpers in `probe-lib-lobby-qr.mjs` already read, so a probe run is
 * pointed at one host by one variable.
 *
 * IT MUST NOT BE LOOPBACK ON AN ISOLATED INSTANCE. The mod's browser server confines its viewer-facing
 * routes to the LAN boundary, so `127.0.0.1` closes the connection while the host's LAN address answers
 * 200 -- the join would fail in a way that reads like a broken host. Pass the address the QR dialog itself
 * shows (or the one in that instance's `couch-coop/browser-port` file).
 *
 * `COUCHCOOP_PROBE_USER_DIR` is where the seat's own godot.log is looked for, which is how `joinSeats`
 * proves the ENet handshake actually happened rather than trusting a rendered browser frame. An isolated
 * instance keeps its own; the default is the operator's.
 */
function seatTargets() {
  const origin = (process.env.COUCHCOOP_GAME_ORIGIN ?? `http://127.0.0.1:${DEFAULT_HOST_PORT}`)
    .replace(/^ws/, "http")
    .replace(/\/$/, "");
  const browserPort = Number.parseInt(new URL(origin).port, 10) || DEFAULT_HOST_PORT;
  return {
    seats: SEATS_FOR_EMBARK,
    seatConcurrency: 1,
    baseUrl: origin,
    browserPort,
    portBases: [...new Set([browserPort, DEFAULT_HOST_PORT])],
    userDir: process.env.COUCHCOOP_PROBE_USER_DIR
      ?? `${process.env.HOME ?? ""}/.local/share`,
    seatTimeoutMs: 120_000,
    outDir: artifactDirPath
  };
}

const evidence = { steps: [] };
const screenshots = [];

function record(step, detail) {
  evidence.steps.push({ step, ...detail });
}

async function shot(name, note) {
  const path = relArtifact(name);
  const taken = await screenshot(path);
  screenshots.push({ name, path: `${artifactDirPath}${name}`, note, appliedViewport: taken.appliedViewport });
  return taken;
}

// ---------------------------------------------------------------------------------------------
// getting into a hosted run
// ---------------------------------------------------------------------------------------------

/**
 * Loads the host-lobby fixture and only returns once the lobby has PROVEN STABLE.
 *
 * Same hazard the lobby probe documents: a freshly restarted game keeps finishing its boot flow for
 * several seconds and that flow pushes the main menu, POPPING a lobby the fixture just created.
 */
async function loadHostLobbyStable({ attempts = 5, settleMs = 3000 } = {}) {
  let lastSeen = null;
  for (let attempt = 1; attempt <= attempts; attempt += 1) {
    try {
      await loadFixture(FIXTURE_HOST_LOBBY);
      await waitFor(
        () => sceneTree().then(tree => tree?.screen?.id ?? null),
        id => id === SCREEN_START_RUN_LOBBY,
        { what: `the ${SCREEN_START_RUN_LOBBY} lobby` }
      );
    } catch (error) {
      // A THROW IS A RETRY HERE, not a failure. A game still finishing its boot flow blocks its own main
      // thread on asset preloads ('Common' is ~700 assets), and a bridge request that lands in that window
      // comes back "failed to fill whole buffer" -- a transport read timeout, not a broken fixture.
      lastSeen = `error: ${error.message.slice(0, 160)}`;
      record("lobby-load-failed", { attempt, detail: lastSeen, note: "the bridge did not answer; retrying" });
      await sleep(5000);
      continue;
    }

    await sleep(settleMs);

    const tree = await sceneTree().catch(() => null);
    if (tree?.screen?.id === SCREEN_START_RUN_LOBBY && (await lobbyNetGameType().catch(() => null)) === "host") {
      record("host-lobby-ready", { attempt, netGameType: "host" });
      return;
    }

    lastSeen = tree?.screen?.id ?? "unreadable";
    record("lobby-collapsed-after-load", {
      attempt, screenAfterSettle: lastSeen,
      note: "the freshly restarted game's boot flow popped the fixture lobby; reloading"
    });
    await sleep(2000);
  }
  throw new ProbeError(
    `${FIXTURE_HOST_LOBBY} could not hold a host lobby across ${attempts} attempts (last screen: ${lastSeen}).`
  );
}

/**
 * Embarks the fixture lobby as a HOSTED run.
 *
 * READYING IS NOT ENOUGH ON ITS OWN, and that was measured here rather than assumed. The host lobby
 * fixture leaves p:1 as the only seat; readying it turns the confirm button into "Waiting for other
 * players..." and the run never begins, because a multiplayer host will not embark with nobody to host.
 * Adding a SYNTHETIC seat (`act join-lobby-player`) does not help either: that seat reports
 * `isConnected: false` and the same barrier holds with both checkmarks green -- the shape
 * `synthetic-seat-game-barriers` warns about. And a `run:` fixture can never stand in, because the
 * fixture loader always takes the no-ENet singleplayer path, which gets the dialog's solo form.
 *
 * So the embark needs one genuinely CONNECTED peer, which means a real browser seat: a page joins the
 * host's browser server, the host spawns that seat's headless game, and it joins over ENet like any
 * player's phone. That is `joinSeats()` from `probe-five-player-run.mjs`, imported rather than
 * reimplemented -- a second copy of the seat join would be a second thing to be wrong, and this one
 * carries its own per-seat ENet handshake evidence.
 *
 * Readying every player is then the actual embark trigger; there is no `start-run` verb. Those `act`
 * calls are a QA DRIVER, not the product's commit path -- the same standing `probe-five-player-run.mjs`
 * and `probe-lobby-actions-remain-available.mjs` already have. Nothing the mod ships calls one.
 */
async function embarkHostedRun() {
  const seats = await joinSeats(seatTargets(), { screenshots: [] });
  const joined = seats.filter(seat => seat.ok);
  record("seat-joined", {
    requested: seats.length,
    ok: joined.length,
    detail: seats.map(seat => ({ name: seat.name, ok: seat.ok, slot: seat.slot, port: seat.port, detail: seat.detail }))
  });
  assert(
    joined.length === seats.length,
    `the co-op seat could not join, so no HOSTED run can be embarked: ` +
    seats.filter(seat => !seat.ok).map(seat => `${seat.name}: ${seat.detail}`).join("; ")
  );

  // Every player, not just p:1 -- the seat that just joined is a player too, and the barrier is "all of
  // them", which is exactly why readying p:1 alone left the lobby waiting.
  const lobby = await waitFor(
    () => state().then(snapshot => snapshot?.characterSelect?.lobby ?? null),
    value => (value?.players?.length ?? 0) > 1,
    { attempts: 60, intervalMs: 500, what: "the joined seat to appear in the lobby roster" }
  );

  // EACH PLAYER READIES THROUGH ITS OWN BRIDGE. The host's bridge refuses an action for a remote client
  // outright (`wrong_player`, `local-only-degraded`) -- it executes local-player actions only, and the
  // joined seat is a genuinely independent process. `actForPlayer` tries the host bridge and falls back
  // to that seat's own socket, which is exactly the routing the five-player probe proved.
  const seatsByPlayerId = new Map(joined.filter(seat => seat.playerId).map(seat => [seat.playerId, seat]));
  for (const player of lobby.players) {
    if (player.isReady) continue;
    const outcome = await actForPlayer(player.id, ["ready"], seatsByPlayerId);
    assert(outcome.accepted === true,
      `readying ${player.id} was refused on every bridge: ${JSON.stringify(outcome.attempts)?.slice(0, 400)}`);
    record("player-readied", { playerId: player.id, via: outcome.via });
  }

  const run = await waitFor(
    () => state().then(snapshot => snapshot?.run ?? null),
    value => value !== null,
    { attempts: 120, intervalMs: 500, what: "the run to begin" }
  );

  // THE LEG THE WHOLE PROBE HANGS ON. These legs need a HOSTED run; a `run:` fixture would have been the
  // easy way here and is always the singleplayer path, so it could never have exercised them.
  assert(
    run.netGameType === "host",
    `the run embarked as netGameType=${run.netGameType}, not host -- this probe cannot prove the hosted ` +
    `row against it (a run: fixture is always the singleplayer path; only the lobby fixture hosts)`
  );
  record("run-embarked", { netGameType: run.netGameType, actFloor: run.actFloor ?? null });
  return run;
}

/**
 * Opens the pause menu by hovering and clicking the game's own top-bar pause control.
 *
 * Hover-then-click on a RESOLVED node path, never a blind coordinate: `NClickableControl` gates activation
 * on `IsFocused`, and scripted blind input against a live game is how the Stampede incident happened.
 */
async function openPauseMenu() {
  // THE CLICK IS RETRIED, and that is not belt-and-braces. A fresh run opens on Neow, whose intro plays
  // over the top bar for several seconds and eats the press -- measured here: the same probe, the same
  // build, opened the menu on one attempt and landed in Neow's dialogue on the next. So: press, look,
  // press again. The button is RE-RESOLVED every attempt, not resolved once: the singleplayer leg loads a
  // fixture first, and a path read before that swap names a node the game has already freed, which the
  // bridge refuses as `invalid_query_filter` rather than simply missing.
  for (let attempt = 1; attempt <= PAUSE_OPEN_ATTEMPTS; attempt += 1) {
    const tree = await waitFor(
      () => sceneTree(),
      value => findNodePath(value, PAUSE_BUTTON_NAME) !== null,
      { attempts: 120, intervalMs: 500, what: `the top bar's ${PAUSE_BUTTON_NAME}` }
    );

    // Re-hover each time too: NClickableControl only activates what it thinks is focused, and the intro
    // may have taken focus away in between.
    const landed = await hoverAndClick(findNodePath(tree, PAUSE_BUTTON_NAME)).catch(() => null);
    if (landed !== null) {
      // A new run opens its map a few seconds in, which closes a menu that is already open.
      const opened = await pauseMenuOnScreen() && (await sleep(PAUSE_SETTLE_MS), await pauseMenuOnScreen({ attempts: 1 }));
      if (opened) {
        record("pause-menu-opened", { attempt });
        return opened;
      }
    }
    await sleep(1500);
  }

  throw new ProbeError(
    `the pause menu did not open after ${PAUSE_OPEN_ATTEMPTS} presses of ${PAUSE_BUTTON_NAME} -- ` +
    `something in the run is swallowing the press`
  );
}

/**
 * The scene tree once the pause menu is ON SCREEN, or null while it is not.
 *
 * KEYED ON THE GAME'S OWN `Resume` ROW, deliberately, and never on ours. Visibility rather than presence
 * is the right question -- the entry is mounted for the whole run, so "the node exists" is true long
 * before the menu is drawn, and a screenshot taken on that signal catches the run behind it instead --
 * but asking it of `CouchCoopPauseMenuQrButton` would mix two questions: where the gate hides our row, the
 * probe would report "the menu never opened" for a menu that opened perfectly. `Resume` is in the menu on
 * every net type and is never gated.
 *
 * `effectiveVisible`, not `visible`: a row's own flag stays true while the MENU above it is hidden, which
 * is exactly the state being waited out. `properties` must stay ON, since that is where both flags live.
 */
async function pauseMenuOnScreen({ attempts = 10, intervalMs = 300 } = {}) {
  for (let attempt = 1; attempt <= attempts; attempt += 1) {
    const value = await sceneTree().catch(() => null);
    const path = value === null ? null : findNodePath(value, RESUME_NAME);
    if (path !== null) {
      const resume = await nodeDetails(path, { transform: false }).catch(() => null);
      if (isEffectivelyVisible(resume)) return value;
    }
    await sleep(intervalMs);
  }
  return null;
}

/** Closes the pause menu again, so a later fixture load is not racing an open submenu. */
async function closePauseMenu(tree) {
  const resumePath = findNodePath(tree, RESUME_NAME);
  if (resumePath === null) {
    return;
  }
  await hoverAndClick(resumePath);
  await sleep(600);
}

// ---------------------------------------------------------------------------------------------
// the assertions
// ---------------------------------------------------------------------------------------------

/**
 * The row exists once, is visible, and says what the lobby button says (its own wording in single player).
 *
 * The wording is asserted LITERALLY because it is a QA contract shared with the lobby probe: both entry
 * points resolve the same `couchcoop_qr_button` key, and a change that split them would be invisible
 * anywhere else.
 */
async function assertRowPresent(tree, expectedText = BUTTON_TEXT) {
  const rows = nodesNamed(tree, ROW_NAME);
  assert(rows.length === 1, `expected exactly one ${ROW_NAME}, found ${rows.length}`);

  const entries = nodesNamed(tree, ENTRY_NAME);
  assert(entries.length === 1, `expected exactly one ${ENTRY_NAME} (the dialog host), found ${entries.length}`);

  const rowPath = findNodePath(tree, ROW_NAME);
  const row = await nodeDetails(rowPath);
  assert(isVisible(row), `${ROW_NAME} is hidden -- the gate should be showing it in this run`);

  // The row node itself carries no text; the wording lives on its MegaLabel child. Read through
  // `nodeDetails`, NOT `rowLabelText(tree, …)`: a `dev scene tree` dump carries no `properties`, so the
  // helper would answer `null` for a label that reads perfectly well — a false failure that looks exactly
  // like a genuinely blank row. The lobby probe gets away with it because it passes a properties-bearing
  // tree; this one holds the whole run's tree and does not.
  const { label, labelNode } = await readRowLabel(rowPath);
  assert(
    label === expectedText,
    `${ROW_NAME} reads "${label}", not the contract wording "${expectedText}"`
  );

  assertLabelFitsThePlate(labelNode);

  record("row-present", { path: rowPath, label });
  return { rowPath, row };
}

/** The row's MegaLabel, fetched once with properties, and the string it actually renders. */
async function readRowLabel(rowPath) {
  const labelNode = await nodeDetails(`${rowPath}/Label`);
  return { label: textOf(labelNode), labelNode };
}

/**
 * The label was set through the game's AUTO-SIZING path, and the result actually fits.
 *
 * `SetTextAutoSize` is the difference between a row whose text fits and one whose text runs off the plate:
 * assigning `Label.Text` directly skips `AdjustFontSize` entirely. English is the easy case at 19
 * characters; the longer translations of this same key are what make it load-bearing, so the assertion is
 * on the RENDERED width against the label's own box rather than on the string.
 */
function assertLabelFitsThePlate(label) {
  const text = label?.properties?.text ?? {};
  const box = globalRect(label);
  const rendered = text?.renderedMetrics?.paragraphSizeWidthPx ?? null;

  assert(
    text?.recipe?.autoSizeEnabled === true,
    `${ROW_NAME}'s label is not auto-sizing -- it was written with Label.Text instead of SetTextAutoSize`
  );
  assert(
    Number.isFinite(rendered) && Number.isFinite(box?.size?.x) && rendered <= box.size.x + RECT_EPSILON,
    `${ROW_NAME}'s label renders ${rendered}px wide inside a ${box?.size?.x}px box -- it overflows the plate`
  );

  record("label-fits", {
    renderedWidthPx: rendered, boxWidthPx: box?.size?.x ?? null,
    appliedFontSize: text?.appliedFontSize ?? null, maxFontSize: text?.recipe?.maxFontSizePx ?? null
  });
}

/** The direct children of `containerPath`, in scene order (`dev scene tree` dumps a pre-order DFS). */
async function childOrder(containerPath) {
  const subtree = await sceneTree(containerPath);
  return (subtree?.nodes ?? [])
    .filter(node => node.parentNodePath === containerPath)
    .map(node => node.name);
}

/**
 * The row sits IMMEDIATELY ABOVE GiveUp, in GiveUp's own parent.
 *
 * Asserted on the sibling INDEX rather than on a y coordinate: the index is what "above Give Up" actually
 * means to the container, and a y comparison alone would still pass if the row had been re-parented
 * somewhere that happens to draw higher.
 */
async function assertRowIsAboveGiveUp(rowPath) {
  const giveUpPath = rowPath.replace(new RegExp(`${ROW_NAME}$`), GIVE_UP_NAME);
  const giveUp = await nodeDetails(giveUpPath).catch(() => null);
  assert(
    giveUp !== null,
    `${GIVE_UP_NAME} is not a sibling of ${ROW_NAME} -- the row is not in the menu's button column ` +
    `(looked for ${giveUpPath})`
  );

  const containerPath = rowPath.slice(0, rowPath.lastIndexOf("/"));
  const order = await childOrder(containerPath);
  const rowIndex = order.indexOf(ROW_NAME);
  const giveUpIndex = order.indexOf(GIVE_UP_NAME);

  assert(rowIndex >= 0 && giveUpIndex >= 0, `could not read the sibling order under ${containerPath}: ${order}`);
  assert(
    rowIndex === giveUpIndex - 1,
    `${ROW_NAME} is at index ${rowIndex} and ${GIVE_UP_NAME} at ${giveUpIndex} -- it must sit directly ` +
    `above Give Up. Order: ${order.join(" > ")}`
  );

  record("row-above-give-up", { containerPath, order, rowIndex, giveUpIndex });
  return { containerPath, giveUp, order };
}

/**
 * The CONTAINER laid the row out, not the mod.
 *
 * This is the "inserted naturally" requirement, made falsifiable: the row's x and width must equal a
 * GAME-OWNED sibling's to the pixel (same shrink-center sizing, same plate width), and it must sit
 * vertically between the row above it and Give Up with no overlap. A row the mod had positioned itself
 * would be free to match none of that.
 */
async function assertContainerLaidItOut(rowPath, containerPath, order) {
  const rowRect = globalRect(await nodeDetails(rowPath));
  const rowIndex = order.indexOf(ROW_NAME);
  const aboveName = order[rowIndex - 1] ?? null;
  assert(aboveName !== null, `${ROW_NAME} has no sibling above it to measure against`);

  const aboveRect = globalRect(await nodeDetails(`${containerPath}/${aboveName}`));
  const giveUpRect = globalRect(await nodeDetails(`${containerPath}/${GIVE_UP_NAME}`));

  assert(
    Math.abs(rowRect.position.x - aboveRect.position.x) <= RECT_EPSILON,
    `${ROW_NAME} x=${rowRect.position.x} but ${aboveName} x=${aboveRect.position.x} -- the column did not ` +
    `place it`
  );
  assert(
    Math.abs(rowRect.size.x - aboveRect.size.x) <= RECT_EPSILON,
    `${ROW_NAME} width=${rowRect.size.x} but ${aboveName} width=${aboveRect.size.x} -- it is not wearing ` +
    `the same plate as its neighbours`
  );
  assert(
    rowRect.position.y >= aboveRect.position.y + aboveRect.size.y - RECT_EPSILON,
    `${ROW_NAME} overlaps ${aboveName} vertically`
  );
  assert(
    rowRect.position.y + rowRect.size.y <= giveUpRect.position.y + RECT_EPSILON,
    `${ROW_NAME} overlaps ${GIVE_UP_NAME} vertically`
  );

  record("container-laid-it-out", {
    row: rowRect, above: { name: aboveName, rect: aboveRect }, giveUp: giveUpRect
  });
}

/** Hover + click the row, and assert the dialog came up in the form this kind of run calls for. */
async function assertRowOpensTheDialog(rowPath, { solo = false } = {}) {
  const entryPath = findNodePath(await sceneTree(), ENTRY_NAME);
  assert(entryPath !== null, `${ENTRY_NAME} is not in the tree -- there is nothing for the dialog to open under`);
  assert((await openDialogPath(entryPath)) === null, "the dialog must start closed");

  await hoverAndClick(rowPath);
  await sleep(600);

  const dialogPath = await waitFor(
    () => openDialogPath(entryPath),
    value => value !== null,
    { attempts: 20, intervalMs: 300, what: `the ${HOST_DIALOG} dialog to open` }
  );

  const form = HOST_DIALOG === "new"
    ? await assertSharedDialogForm(dialogPath, solo)
    : await assertOriginalDialogForm(dialogPath, solo);
  const shownUrl = textOf(await nodeDetails(`${dialogPath}/${PARTS.url}`, { transform: false }).catch(() => null));

  record("dialog-open", { dialog: HOST_DIALOG, solo, dialogPath, shownUrl, ...form });
  return { entryPath, dialogPath, shownUrl };
}

async function assertOriginalDialogForm(dialogPath, solo) {
  const tree = await sceneTree(dialogPath);
  const title = textOf(await nodeDetails(findNodePath(tree, NAMES.title)));
  const expected = solo ? SOLO_DIALOG_TITLE_TEXT : DIALOG_TITLE_TEXT;
  assert(title === expected, `dialog title reads "${title}", not "${expected}"`);
  if (solo) {
    const panel = findNodePath(tree, COUCH_PLAY_NAME);
    assert(panel !== null && isVisible(await nodeDetails(panel, { transform: false })),
      `the single player dialog must show ${COUCH_PLAY_NAME}`);
  }
  return { title };
}

/** The shared dialog has no visible title; its rail says which run it was opened from. */
async function assertSharedDialogForm(dialogPath, solo) {
  const rail = (await sceneTree(`${dialogPath}/${PARTS.rail}`)).nodes ?? [];
  const pages = ["couch_play", "players", "textures", "mods"].filter(id => rail.some(node => node.name === id));
  assert(pages.includes("players"), `the dialog has no players page: ${JSON.stringify(pages)}`);
  assert(pages.includes("couch_play") === solo,
    `the couch play page belongs to single player only, got ${JSON.stringify(pages)} (solo=${solo})`);
  assert(!solo || !pages.includes("mods"), `a single player dialog has no mods page: ${JSON.stringify(pages)}`);
  return { pages };
}

async function assertDialogClosesByItsButton({ entryPath, dialogPath }) {
  await hoverAndClick(`${dialogPath}/${PARTS.close}`);
  await sleep(600);

  assert((await openDialogPath(entryPath)) === null, "the dialog is still open after its close button was clicked");
  record("dialog-closed", { via: PARTS.close });
}

/**
 * With the dialog OPEN, nothing of it reaches a passive mirror client.
 *
 * Load-bearing, not tidiness: a viewer who picked "watch the host" mirrors THIS tree and drives it with
 * real injected input, so a row that reached a phone could be pressed onto the host's television.
 */
async function assertNothingLeaksToAMirror({ entryPath, shownUrl }) {
  const scan = await scanMirrorForQrNodes({
    extraPatterns: [new RegExp(ROW_NAME, "g"), new RegExp(ENTRY_NAME, "g"), ...openDialogLeakPatterns(shownUrl)]
  });
  assert(
    scan.sawFullKeyframe,
    `the mirror scan never saw a full keyframe (${scan.socketError ?? "no socket error"}), so it proves nothing`
  );
  assert(
    scan.matches.length === 0,
    `host-only content reached a passive client: ${scan.matches.join(", ")}`
  );
  assert((await openDialogPath(entryPath)) !== null, "the dialog closed during the scan, so it did not scan an open dialog");
  record("mirror-clean", {
    url: scan.url, messages: scan.messages, bytes: scan.bytes, fullKeyframeBytes: scan.fullKeyframeBytes,
    dialogOpenDuringScan: HOST_DIALOG, addressScannedFor: shownUrl ?? null
  });
}

/** THE GATE, LIVE. A single player run shows the row too, and it opens the dialog's solo form. */
async function assertOpensInASingleplayerRun() {
  // VIA THE MAIN MENU, and not as tidiness. Dropping a singleplayer `run:` fixture straight onto a live
  // HOSTED run does create the run -- and then the hosted session's own teardown lands, pops everything
  // and leaves the game on the main menu, taking the fresh run with it. The probe then hunts a top bar
  // that no longer exists. Ending the hosted run first, and only then loading, is stable: measured here
  // across eight consecutive polls, `rootScene=run netGameType=singleplayer` every time.
  await loadFixture(FIXTURE_MAIN_MENU);
  await waitFor(
    () => state().then(snapshot => snapshot?.run ?? null),
    value => value === null,
    { attempts: 60, intervalMs: 500, what: "the hosted run to be torn down" }
  );
  await sleep(2000);

  await loadFixture(FIXTURE_SINGLEPLAYER_RUN);
  const run = await waitFor(
    () => state().then(snapshot => snapshot?.run ?? null),
    value => value !== null && value.netGameType === "singleplayer",
    { attempts: 60, intervalMs: 500, what: "a singleplayer run" }
  );
  // It has to HOLD, not merely appear -- the same "did the boot/teardown flow pop it?" hazard
  // `loadHostLobbyStable` guards against at the other end of the probe.
  await sleep(3000);
  const held = await state().then(snapshot => snapshot?.run ?? null).catch(() => null);
  assert(
    held?.netGameType === "singleplayer",
    `the singleplayer run did not hold (now: ${held?.netGameType ?? "no run"}) -- the gate cannot be ` +
    `judged against a run that is being torn down`
  );

  const tree = await openPauseMenu();
  const { rowPath } = await assertRowPresent(tree, SOLO_BUTTON_TEXT);
  const opened = await assertRowOpensTheDialog(rowPath, { solo: true });
  await shot("04-singleplayer-dialog.png", "single player run: the dialog open over the pause menu");
  await assertDialogClosesByItsButton(opened);

  record("singleplayer-gate", { netGameType: run.netGameType, rowVisible: true });
  return tree;
}

// ---------------------------------------------------------------------------------------------

async function main() {
  await mkdir(artifactDir, { recursive: true });
  const lock = await acquireLiveLock("pause-menu-qr-probe");
  let failure = null;
  record("host-dialog", { dialog: HOST_DIALOG });

  try {
    await loadHostLobbyStable();
    await embarkHostedRun();

    let tree = await openPauseMenu();
    await shot("01-pause-menu-row.png", "hosted run, pause menu: the Couch Co-Op QR Code row above Give Up");

    const { rowPath } = await assertRowPresent(tree);
    const { containerPath, order } = await assertRowIsAboveGiveUp(rowPath);
    await assertContainerLaidItOut(rowPath, containerPath, order);

    const opened = await assertRowOpensTheDialog(rowPath);
    await shot("02-dialog-over-paused-run.png", "the dialog open over the paused run");
    await assertNothingLeaksToAMirror(opened);
    await assertDialogClosesByItsButton(opened);
    await shot("03-dialog-closed.png", "dialog closed by its close button; the row is back");

    tree = await sceneTree();
    await closePauseMenu(tree);

    const singleplayer = await assertOpensInASingleplayerRun();
    await closePauseMenu(singleplayer);

    // Leave the game where the next probe expects to find it.
    await loadFixture(FIXTURE_MAIN_MENU);
  } catch (error) {
    failure = error;
    try {
      await shot("99-failure.png", `state when the probe failed: ${error.message}`.slice(0, 240));
    } catch {
      // A screenshot of a broken game is a nice-to-have; the error below is the finding.
    }
  } finally {
    // The seat's browser context first: it holds a live WebSocket to the host, and leaving it open keeps
    // that seat's headless game alive past the probe.
    await closeBrowsers().catch(() => {});
    await releaseLiveLock(lock);
  }

  const result = {
    ok: failure === null,
    hostDialog: HOST_DIALOG,
    error: failure === null ? null : `${failure.name}: ${failure.message}`,
    screenshots: screenshots.map(entry => entry.path)
  };
  await writeFile(
    `${artifactDirPath}result.json`,
    `${JSON.stringify({ result, screenshots, evidence }, null, 2)}\n`
  );

  // The scenario runner accepts only `path` and `kind` per artifact entry; any extra key fails the hook.
  console.log(JSON.stringify({
    ok: result.ok,
    error: result.error,
    artifacts: [
      { path: relArtifact("result.json"), kind: "json" },
      ...screenshots.map(entry => ({ path: relArtifact(entry.name), kind: "image" }))
    ]
  }));

  if (failure !== null) {
    process.exitCode = 1;
  }
}

await main();
