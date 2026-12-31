#!/usr/bin/env node
//
// Live probe for the lobby QR host panel: the game-styled "Couch Co-Op QR Code" button and
// the host-select dialog it opens, which together REPLACED the always-on QR overlay.
//
// The button opens one of two dialogs, by COUCHCOOP_HOST_DIALOG: the original, or the shared one
// ("new"). Start the host and the probe with the same value.
//
// What it proves, in order:
//   1. it is safe to drive the live game at all (advisory live-session lock)
//   2. the button is absent on a non-host screen              [negative gate]
//   3. the button sits at the contract rect 226,732 352x136 on the START-RUN host lobby
//   4. hovering + clicking it opens the dialog                [NClickableControl is focus-gated]
//   5. the default option is a plain interface IPv4 (never a link, never .local), and the
//      expanded list is the adapter x method cross product with the mDNS name LAST
//   6. picking a different option re-renders BOTH the URL label and the QR pixels
//      (proved with an ROI screenshot-diff over the QR's own rect, not by trusting a property);
//      hovering a row shows its hover-tip pair, whose TEXT never reaches a mirror client
//   7. while the dialog is open, a real click on a lobby control changes nothing;
//      the same click works once the dialog is closed         [asserted on the INPUT path]
//   8. the dialog closes by its Close button AND by an outside click
//   9. the SAME button sits at the SAME rect on the LOAD-RUN host lobby
//  10. with the dialog open, nothing of it reaches a passive client
//  11. every claim above has a screenshot under .sts2/artifacts/pc-lobby-qr-overlay/
//
// See --help for running with an isolated preference file.

import * as nodeFs from "node:fs";
import { mkdir, writeFile, rm } from "node:fs/promises";
import { isAbsolute, join, resolve } from "node:path";
import { fileURLToPath, pathToFileURL } from "node:url";
import { readEnviron } from "./lib/process-sampler.mjs";
import { socketOwners } from "./lib/session-rig.mjs";
import {
  NAMES, HOST_DIALOG, DIALOG_PARTS, BUTTON_RECT, BUTTON_TEXT, CLOSE_BUTTON_TEXT, DIALOG_TITLE_TEXT,
  SCREEN_START_RUN_LOBBY, SCREEN_LOAD_RUN_LOBBY,
  FIXTURE_HOST_LOBBY, FIXTURE_LOAD_RUN_HOST_LOBBY, FIXTURE_MAIN_MENU,
  ProbeError, assert, sleep, sts2Tolerant,
  acquireLiveLock, releaseLiveLock,
  sceneTree, sceneTreeWithProperties, nodesNamed, findNodePath, nodeDetails,
  globalRect, isVisible, textOf, rowLabelText,
  hoverAndClick, hoverNode, clickAt, bareScrimPoint, holdViewer,
  openDialogPath, openDialogLeakPatterns,
  loadFixture, waitFor, selectedCharacterButtonId, lobbyNetGameType,
  screenshot, designRectToPixels, roiDiffRatio, scanMirrorForQrNodes
} from "./probe-lib-lobby-qr.mjs";

const artifactDir = new URL("../.sts2/artifacts/pc-lobby-qr-overlay/", import.meta.url);
const artifactDirPath = fileURLToPath(artifactDir);
const relArtifact = name => `.sts2/artifacts/pc-lobby-qr-overlay/${name}`;

const evidence = { steps: [] };
const screenshots = [];
/** Rect equality tolerance in design units -- layout is integral, so this only absorbs float noise. */
const RECT_EPSILON = 0.5;

function record(step, detail) {
  evidence.steps.push({ step, ...detail });
}

async function shot(name, note) {
  const path = relArtifact(name);
  const taken = await screenshot(path);
  screenshots.push({ name, path: `${artifactDirPath}${name}`, note, appliedViewport: taken.appliedViewport });
  return taken;
}

// NOTE: `computedTransform.globalRect.size` is a Vector2 -- its components are `x`/`y`, NOT
// `width`/`height`. Reading `.width` here silently yields undefined.
function assertRect(actual, expected, what) {
  assert(actual?.position && actual?.size, `${what}: no computed rect`);
  const pairs = [
    ["x", actual.position.x, expected.x],
    ["y", actual.position.y, expected.y],
    ["width", actual.size.x, expected.width],
    ["height", actual.size.y, expected.height]
  ];
  for (const [label, got, want] of pairs) {
    assert(
      Number.isFinite(got) && Math.abs(got - want) <= RECT_EPSILON,
      `${what}: expected ${label}=${want} in design space, got ${got}`
    );
  }
}

/**
 * Loads a lobby fixture and only returns once the lobby has PROVEN STABLE.
 *
 * A freshly restarted game is still finishing its own boot flow (logo / FTUE / leaderboard), and that
 * flow pushes the main menu onto the submenu stack a few seconds in -- popping a lobby the fixture
 * loader had just created. Observed directly: fixture lobby at 11:23:02, back on the main menu at
 * 11:23:04. Everything downstream then fails with an opaque "node path not found", because the whole
 * screen (and with it the injected panel) is gone.
 *
 * So: load, wait for the panel, then confirm it is STILL there after a settle window, and reload the
 * fixture if the boot flow stole the screen.
 */
async function loadLobbyFixtureStable(fixturePath, expectedScreenId, { attempts = 4, settleMs = 3000 } = {}) {
  let lastSeen = null;
  for (let attempt = 1; attempt <= attempts; attempt += 1) {
    await loadFixture(fixturePath);
    const { panelPath } = await waitForPanel(expectedScreenId);
    await sleep(settleMs);

    const after = await sceneTree();
    const stillThere = after?.screen?.id === expectedScreenId && nodesNamed(after, NAMES.panel).length === 1;
    if (stillThere) {
      if (attempt > 1) {
        record("lobby-restabilised", { fixturePath, expectedScreenId, attempt });
      }
      return findNodePath(after, NAMES.panel);
    }

    lastSeen = after?.screen?.id;
    record("lobby-collapsed-after-load", {
      fixturePath, expectedScreenId, attempt, screenAfterSettle: lastSeen,
      note: "the freshly restarted game's boot flow popped the fixture lobby; reloading"
    });
    await sleep(2000);
  }
  throw new ProbeError(
    `${fixturePath} could not hold ${expectedScreenId} for ${settleMs}ms across ${attempts} attempts ` +
    `(last screen: ${lastSeen}). The game keeps returning to the main menu -- let it finish booting first.`
  );
}

/** Resolves the injected panel on whichever lobby screen is live, waiting for the 0.25s scan tick. */
async function waitForPanel(expectedScreenId) {
  const tree = await waitFor(
    () => sceneTree(),
    value => value?.screen?.id === expectedScreenId && nodesNamed(value, NAMES.panel).length > 0,
    { attempts: 40, intervalMs: 250, what: `${NAMES.panel} on ${expectedScreenId}` }
  );
  const panelPath = findNodePath(tree, NAMES.panel);
  const panels = nodesNamed(tree, NAMES.panel);
  assert(panels.length === 1, `expected exactly one ${NAMES.panel}, found ${panels.length}`);
  return { tree, panelPath };
}

const at = (panelPath, suffix) => (suffix ? `${panelPath}/${suffix}` : panelPath);
const DIALOG = NAMES.dialog;
const DIALOG_PANEL = `${NAMES.dialog}/${NAMES.dialogPanel}`;
/** The parts of whichever dialog the host was started with, below the open dialog's path. */
const PARTS = DIALOG_PARTS[HOST_DIALOG];

async function dialogVisible(panelPath) {
  return (await openDialogPath(panelPath)) !== null;
}

/** Clicks the lobby button and returns the path of the dialog it opened. */
async function openDialog(panelPath, why) {
  const click = await hoverAndClick(at(panelPath, NAMES.button));
  await sleep(600);
  const dialogPath = await openDialogPath(panelPath);
  assert(dialogPath, `${why}: clicking the QR button must open the ${HOST_DIALOG} dialog`);
  return { click, dialogPath };
}

async function closeByButton(panelPath, why) {
  const dialogPath = await openDialogPath(panelPath);
  assert(dialogPath, `${why}: there is no open dialog to close`);
  await hoverAndClick(`${dialogPath}/${PARTS.close}`);
  await sleep(500);
  assert(!(await dialogVisible(panelPath)), `${why}: the close button must close the dialog`);
}

async function textAt(path) {
  return textOf(await nodeDetails(path, { transform: false }));
}

/**
 * What a mirror scan saw, for an assertion message. A bare "never saw a full keyframe" is the least
 * actionable failure this probe can produce -- it reads as a broken product and is usually a scan
 * pointed at the wrong host, so the url and the traffic counters go in the message itself.
 */
function describeScan(scan) {
  return `url=${scan.url} messages=${scan.messages} bytes=${scan.bytes}` +
    `${scan.socketError ? ` socketError=${scan.socketError}` : ""}`;
}

/**
 * Which mirror the stream scans belong to.
 *
 * 13337 is only the host's FIRST choice of port; it walks when that is taken, which it is whenever a
 * second instance is running. The scan helper's hard-coded default therefore connects to whatever game
 * owns 13337 — a real one, so the socket opens and no error is reported, and the leg fails minutes
 * later with "never saw a full keyframe" while the host under test was streaming perfectly on another
 * port. The dialog displays this host's own base URL, so the port is taken from there as soon as it is
 * read. An explicit COUCHCOOP_GAME_ORIGIN still wins: scanning from another machine is a real use.
 */
let mirrorOrigin = process.env.COUCHCOOP_GAME_ORIGIN ?? null;
function learnMirrorOrigin(displayedUrl) {
  if (process.env.COUCHCOOP_GAME_ORIGIN || !displayedUrl) return;
  try {
    const port = new URL(displayedUrl).port;
    if (port) mirrorOrigin = `ws://127.0.0.1:${port}`;
  } catch {
    // Not a URL we can parse — leave the helper on its own default rather than guessing.
  }
}
const mirrorScanOptions = () => (mirrorOrigin ? { origin: mirrorOrigin } : {});

/**
 * The controller re-scans every 0.25s and will QueueFree + re-add the panel whenever its gate
 * momentarily reads false (which happens in practice shortly after a game restart, when the state
 * capability is still settling). A re-add produces a NEW panel node -- and therefore a NEW, CLOSED
 * dialog -- so a node path captured earlier goes stale and every subsequent query fails with an
 * opaque `invalid_query_filter`.
 *
 * Rather than paper over that, each dialog interaction re-resolves the panel first and any reinstall
 * is RECORDED, so the behaviour stays visible in the evidence instead of turning into a flaky probe.
 */
let panelReinstalls = 0;
async function resolvePanelPath(expectedScreenId) {
  const { panelPath } = await waitForPanel(expectedScreenId);
  return panelPath;
}

/** Re-resolves the panel and guarantees the dialog is open, reopening it if a reinstall closed it. */
async function ensureDialogOpen(panelPath, expectedScreenId, why) {
  const fresh = await resolvePanelPath(expectedScreenId);
  if (fresh !== panelPath) {
    panelReinstalls += 1;
    record("panel-reinstalled", { why, previousPath: panelPath, newPath: fresh });
  }
  if (!(await dialogVisible(fresh))) {
    if (fresh === panelPath) {
      panelReinstalls += 1;
      record("dialog-closed-unexpectedly", { why, panelPath: fresh });
    }
    await openDialog(fresh, why);
  }
  return fresh;
}

// =================================================================================================
// Step 2 -- negative gate: a non-host screen must carry NO panel
// =================================================================================================
async function assertNegativeGate() {
  await loadFixture(FIXTURE_MAIN_MENU);
  // The main menu reports two different screen ids depending on how it was reached: the fixture
  // recipe id `main-menu` when the loader materialized it, and the game-derived
  // `Screens.MainMenu.NMainMenu` when the process simply booted there. Either is a valid non-host
  // screen -- what this leg actually asserts is the ABSENCE of the panel, not the id.
  const isMainMenu = id => typeof id === "string" && /main-?menu/i.test(id);
  const tree = await waitFor(
    () => sceneTree(),
    value => isMainMenu(value?.screen?.id),
    { what: "a main-menu screen (main-menu or Screens.MainMenu.NMainMenu)" }
  );
  const found = nodesNamed(tree, NAMES.panel);
  const anyQr = (tree.nodes ?? []).filter(node => node.name.startsWith("CouchCoopQr") || node.name === "HostDialog");
  assert(found.length === 0, `${NAMES.panel} must not exist on the main menu, found ${found.length}`);
  assert(anyQr.length === 0, `no CouchCoopQr* node may exist off a host lobby, found ${anyQr.map(n => n.name).join(", ")}`);

  await shot("08-negative-gate-non-host-screen.png", "main menu: the QR button is absent because the gate requires a host lobby");
  record("negative-gate", {
    screen: tree.screen?.id,
    couchCoopQrNodes: anyQr.length,
    note:
      "The singleplayer-lobby branch of CouchCoopLobbyHostGate is covered by the unit suite " +
      "(tests/CouchCoop.Mod.Tests/CouchCoopLobbyHostGateTests.cs asserts netGameType 'singleplayer' and " +
      "'client' are both refused). It is NOT reachable live: every characterSelect fixture recipe starts a " +
      "real ENet host, so the fixture loader cannot produce a singleplayer lobby at all."
  });
}

// =================================================================================================
// Steps 3-8 -- the start-run host lobby: rect, open, options, QR change, blocking, close
// =================================================================================================
async function assertStartRunLobby() {
  let panelPath = await loadLobbyFixtureStable(FIXTURE_HOST_LOBBY, SCREEN_START_RUN_LOBBY);

  const netGameType = await lobbyNetGameType();
  assert(netGameType === "host", `fixture must produce a HOST lobby, got netGameType=${netGameType}`);

  // --- 3. button rect -------------------------------------------------------------------------
  const button = await nodeDetails(at(panelPath, NAMES.button));
  assertRect(globalRect(button), BUTTON_RECT, "start-run lobby QR button");
  assert(isVisible(button), "the QR button must be visible on a host lobby");

  const buttonTree = await sceneTreeWithProperties(at(panelPath, NAMES.button));
  const label = (buttonTree.nodes ?? []).map(textOf).find(Boolean);
  assert(label === BUTTON_TEXT, `button label must read ${JSON.stringify(BUTTON_TEXT)}, got ${JSON.stringify(label)}`);

  await shot("01-host-lobby-button.png", `start-run host lobby: button at ${BUTTON_RECT.x},${BUTTON_RECT.y} ${BUTTON_RECT.width}x${BUTTON_RECT.height}`);
  record("button-rect-start-run", { screen: SCREEN_START_RUN_LOBBY, rect: globalRect(button), label, netGameType });

  // --- 4. open the dialog ---------------------------------------------------------------------
  assert(!(await dialogVisible(panelPath)), "the dialog must start hidden");
  const opened = await openDialog(panelPath, "start-run lobby");

  // --- 5. and 6. what the open dialog shows, and a switch of address ----------------------------
  const inspect = HOST_DIALOG === "new" ? assertSharedDialogContent : assertOriginalDialogContent;
  const content = await inspect(panelPath, opened);
  panelPath = content.panelPath;
  const { defaultOption, defaultUrl } = content;

  await assertCloseAndInputBlocking(panelPath);
  return { panelPath, defaultOption, defaultUrl };
}

/** Steps 5 and 6 on the original dialog. */
async function assertOriginalDialogContent(panelPath, { click: openClick }) {
  const dialogTree = await sceneTreeWithProperties(at(panelPath, DIALOG));
  const title = (dialogTree.nodes ?? []).find(n => n.name === NAMES.title);
  assert(textOf(title) === DIALOG_TITLE_TEXT, `dialog title must read ${JSON.stringify(DIALOG_TITLE_TEXT)}`);
  const closeLabel = rowLabelText(dialogTree, NAMES.closeButton);
  assert(closeLabel === CLOSE_BUTTON_TEXT, `close button must read ${JSON.stringify(CLOSE_BUTTON_TEXT)}, got ${JSON.stringify(closeLabel)}`);

  // Steam-offline notice: hidden unless the host fell back to ENet.
  const notice = (dialogTree.nodes ?? []).find(n => n.name === NAMES.noticeLabel);
  record("dialog-open", { openClick, title: textOf(title), closeLabel, noticeVisible: notice?.properties?.visible === true });

  // --- 5. default option is a plain interface IPv4 ----------------------------------------------
  // The single-select redesign: the default is the best adapter's PLAIN address (the only method that
  // needs no internet), never a link row and never the .local name — mDNS is the least reliable
  // method and is pinned to the LAST row instead.
  const defaultUrl = textOf((dialogTree.nodes ?? []).find(n => n.name === NAMES.urlLabel));
  const defaultOption = rowLabelText(dialogTree, NAMES.hostSelectCurrent);
  assert(/^\d+\.\d+\.\d+\.\d+:\d+$/.test(defaultOption ?? ""), `default option must be a plain interface IPv4 with a port, got ${JSON.stringify(defaultOption)}`);
  assert(defaultUrl === `http://${defaultOption}/`, `default URL must be the plain address URL, got ${JSON.stringify(defaultUrl)}`);
  // The host names its own port here; every later mirror scan uses it. See learnMirrorOrigin.
  learnMirrorOrigin(defaultUrl);

  const qrNode = await nodeDetails(at(panelPath, `${DIALOG_PANEL}/${NAMES.qrTexture}`));
  assert(isVisible(qrNode), "the QR texture must be visible once an address is selected");
  const qrRect = globalRect(qrNode);
  assert(qrRect?.size?.x >= 200, `the QR must be large enough to scan across a room, got ${qrRect?.size?.x}`);

  await shot("02-dialog-open-default-ipv4.png", `dialog open, default option ${defaultOption}`);
  record("default-option", { defaultOption, defaultUrl, qrRect });

  // --- QR sizing contract (ASSERTED) ------------------------------------------------------------
  // `HostLobbyQrOverlayLayout.QrDisplayExtent` is a CONSTANT: every payload renders at exactly
  // `qrDialogExtent` design units, whatever module count it encodes. The whole-number rule that keeps
  // module edges hard (a fractional scale merges/splits modules and can make the code unscannable at the
  // exact moment someone points a phone at it) lives in the RASTER now -- `QrRasterPlan` gives every
  // module an identical whole number of source pixels and pads the leftover with white quiet zone.
  //
  // The check works without knowing the module count, because LayoutBody derives three independent
  // things from the same `extent`: the QR's Position (centred: (PanelWidth - extent) / 2), the URL
  // label's top (QrTop + extent + UrlGap), and the QR's Size. If Size disagrees with the other two, the
  // box was clamped after the fact -- which is exactly the regression this guards
  // (`CustomMinimumSize` must be assigned BEFORE `Size`, see CouchCoopQrDialog.LayoutBody).
  const urlNode = await nodeDetails(at(panelPath, `${DIALOG_PANEL}/${NAMES.urlLabel}`));
  const urlRect = globalRect(urlNode);
  const PANEL_WIDTH = 1000, QR_TOP = 152, URL_GAP = 6;
  const QR_DISPLAY_EXTENT = 592; // HostLobbyQrOverlayLayout.Default.QrDialogExtent -- the exact size, not a budget
  const dialogPanelRect = globalRect(await nodeDetails(at(panelPath, DIALOG_PANEL), { properties: false }));
  const extentFromPosition = PANEL_WIDTH - 2 * (qrRect.position.x - dialogPanelRect.position.x);
  const extentFromUrlTop = (urlRect.position.y - dialogPanelRect.position.y) - QR_TOP - URL_GAP;
  const reportedExtent = qrRect.size.x;
  const qrBottom = qrRect.position.y + qrRect.size.y;

  const clampDiagnosis =
    "The rendered QR box disagrees with the extent LayoutContent computed. That is the "
    + "`CustomMinimumSize` clamp regression: Godot clamps Size against the CURRENT minimum, so assigning "
    + "Size while the previous pass's larger minimum is still set keeps the stale extent, and "
    + "`CustomMinimumSize = _qr.Size` then latches it. Assign the minimum FIRST.";

  assert(qrRect.size.x === qrRect.size.y, `the QR box must be square, got ${qrRect.size.x}x${qrRect.size.y}`);
  assert(
    reportedExtent === extentFromPosition,
    `QR box ${reportedExtent} != the ${extentFromPosition} its own centred Position implies. ${clampDiagnosis}`
  );
  assert(
    reportedExtent === extentFromUrlTop,
    `QR box ${reportedExtent} != the ${extentFromUrlTop} the URL label's top implies. ${clampDiagnosis}`
  );
  // The load-bearing one: the box is the SAME for every payload. Picking a secure or web row swaps a
  // 37-module code for a denser one, and the whole point of the constant extent is that the player
  // cannot see that happen.
  assert(
    reportedExtent === QR_DISPLAY_EXTENT,
    `QR extent ${reportedExtent} is not the constant ${QR_DISPLAY_EXTENT}: the box is tracking the payload again`
  );
  // The URL is the typeable fallback; drawn over the QR's white quiet zone it is unreadable.
  assert(
    urlRect.position.y >= qrBottom,
    `the URL label (top ${urlRect.position.y}) must sit BELOW the QR box (bottom ${qrBottom}); it currently ` +
    `overlaps the quiet zone by ${qrBottom - urlRect.position.y}px`
  );

  record("qr-sizing-contract", {
    status: "ok",
    extentImpliedByQrPosition: extentFromPosition,
    extentImpliedByUrlTop: extentFromUrlTop,
    extentReportedBySize: reportedExtent,
    qrBottom,
    urlTop: urlRect.position.y,
    gapBelowQr: urlRect.position.y - qrBottom,
    constantExtent: QR_DISPLAY_EXTENT
  });

  // --- copy affordance: inside the URL row, to the RIGHT of the address ------------------------
  // It is deliberately faint, which means a placement bug is nearly invisible in a screenshot: an icon
  // that drifted onto the address, or below the row into the notice line, still LOOKS like a dim smudge
  // in the right general area. The geometry is the only thing that can say which.
  const copyNode = await nodeDetails(at(panelPath, `${DIALOG_PANEL}/${NAMES.copyButton}`));
  assert(isVisible(copyNode), "the copy button must be visible once an address is selected");
  const copyRect = globalRect(copyNode);
  assert(
    copyRect.position.y >= urlRect.position.y &&
    copyRect.position.y + copyRect.size.y <= urlRect.position.y + urlRect.size.y,
    `the copy button (y ${copyRect.position.y}..${copyRect.position.y + copyRect.size.y}) must ride inside the URL ` +
    `row (y ${urlRect.position.y}..${urlRect.position.y + urlRect.size.y}); outside it, it is eating the notice row's budget`
  );
  // The label is centred in the column, so the address ends at its midpoint plus half the rendered text.
  // Without the text width to hand, the weaker-but-sufficient claim is that the icon starts past centre.
  const urlCentre = urlRect.position.x + (urlRect.size.x / 2);
  assert(
    copyRect.position.x > urlCentre,
    `the copy button (x ${copyRect.position.x}) must sit to the RIGHT of the centred address (centre ${urlCentre})`
  );
  assert(
    copyRect.position.x + copyRect.size.x <= urlRect.position.x + urlRect.size.x + 1,
    `the copy button (right ${copyRect.position.x + copyRect.size.x}) must stay inside the text column ` +
    `(right ${urlRect.position.x + urlRect.size.x})`
  );
  record("copy-affordance", { copyRect, urlRect, urlCentre });

  // --- 6. list shape (methods per adapter, mdns last), hover tips, switch -> URL + QR change ----
  const qrBefore = await shot("03a-qr-before-switch.png", "QR for the plain-address default, baseline for the ROI diff");

  // Re-resolve first: shortly after a game restart the controller has been observed tearing the panel
  // down and re-adding it between steps, which silently invalidates every captured node path.
  panelPath = await ensureDialogOpen(panelPath, SCREEN_START_RUN_LOBBY, "host-select interaction");

  await hoverAndClick(at(panelPath, `${DIALOG_PANEL}/${NAMES.hostSelect}/${NAMES.hostSelectCurrent}`));
  await sleep(500);
  const listNode = await nodeDetails(at(panelPath, `${DIALOG_PANEL}/${NAMES.hostSelect}/${NAMES.hostSelectList}`), { transform: false });
  assert(isVisible(listNode), "clicking the current row must expand the option list");
  await shot("03-host-select-open.png", "option list expanded: adapter x method rows, mdns last");

  const openListTree = await sceneTreeWithProperties(at(panelPath, `${DIALOG_PANEL}/${NAMES.hostSelect}`));
  const optionNames = (openListTree.nodes ?? [])
    .filter(node => node.name.startsWith(NAMES.optionPrefix) && /^\d+$/.test(node.name.slice(NAMES.optionPrefix.length)))
    .map(node => node.name)
    .sort((a, b) => Number(a.slice(NAMES.optionPrefix.length)) - Number(b.slice(NAMES.optionPrefix.length)));
  assert(optionNames.length >= 4, `an adapter triple plus the mdns row is the minimum list, found ${optionNames.length}`);

  const labelOf = name => rowLabelText(openListTree, name);
  // Cross-product shape: option0 is the default's plain address, option1 the same adapter's web
  // link (the public origin's host), and the LAST row is the .local name — always, that is the rule.
  assert(labelOf(`${NAMES.optionPrefix}0`) === defaultOption,
    `option 0 should be the default plain address, got ${JSON.stringify(labelOf(`${NAMES.optionPrefix}0`))}`);
  const webLabel = labelOf(`${NAMES.optionPrefix}1`);
  assert(/pages\.dev|^[a-z0-9.-]+$/i.test(webLabel ?? "") && !/^\d+\.\d+\.\d+\.\d+:/.test(webLabel ?? ""),
    `option 1 should be the web-link row (a domain, not an ip:port), got ${JSON.stringify(webLabel)}`);
  const lastOption = optionNames[optionNames.length - 1];
  const mdnsLabel = labelOf(lastOption);
  assert(/\.local:\d+$/.test(mdnsLabel ?? ""), `the LAST option must be the .local name, got ${JSON.stringify(mdnsLabel)}`);
  record("list-shape", { optionNames, labels: optionNames.map(labelOf), mdnsLast: mdnsLabel });

  // --- 6b. hovering a row shows its tip pair, and the tip text never reaches a mirror ------------
  // The tips are GAME nodes (the set parents under the game's own tips container, outside the stamped
  // CouchCoop subtree) — which is exactly why their text is scanned on the mirror stream here, while
  // the hover is held open: an unstamped set would leak join URLs to every phone.
  await hoverNode(at(panelPath, `${DIALOG_PANEL}/${NAMES.hostSelect}/${NAMES.hostSelectList}/${NAMES.optionPrefix}1`));
  await sleep(400);
  const treeWithTips = await sceneTree();
  const tipNodes = (treeWithTips.nodes ?? []).filter(node =>
    /hover_?tip/i.test(node.name) || /NHoverTipSet/.test(node.nodeType ?? ""));
  assert(tipNodes.length >= 1, "hovering an option row must show the game-native hover-tip set");
  await shot("03b-row-hover-tips.png", `hover-tip pair for the web-link row (${webLabel})`);

  const tipScan = await scanTipLeak();
  record("hover-tips", { tipNodes: tipNodes.map(node => node.name), tipScanMessages: tipScan.messages, tipScanMatches: tipScan.matches });

  // --- 6c. switch to the LAST (mdns) option -> URL + QR both change ------------------------------
  await hoverAndClick(at(panelPath, `${DIALOG_PANEL}/${NAMES.hostSelect}/${NAMES.hostSelectList}/${lastOption}`));
  await sleep(700);

  const switchedUrl = textOf(await nodeDetails(at(panelPath, `${DIALOG_PANEL}/${NAMES.urlLabel}`), { transform: false }));
  assert(switchedUrl !== defaultUrl, "picking a different option must change the URL label");
  assert(switchedUrl === `http://${mdnsLabel}/`, `URL must follow the picked option, expected http://${mdnsLabel}/ got ${switchedUrl}`);

  const qrAfter = await shot("04-dialog-switched-to-mdns.png", `option switched to ${mdnsLabel}; QR re-rendered`);

  await assertQrPixelsChanged(qrRect, qrBefore, qrAfter,
    { optionNames, switchedOption: lastOption, switchedLabel: mdnsLabel, switchedUrl });

  return { panelPath, defaultOption, defaultUrl };
}

/** The rows of the shared dialog's open drop-down list, in order, with what each one says. */
async function listRows(dialogPath) {
  const tree = await sceneTreeWithProperties(`${dialogPath}/${PARTS.list}`);
  const nodes = tree.nodes ?? [];
  const text = path => textOf(nodes.find(node => node.nodePath === path));
  return nodes
    .filter(node => /^Entry\d+$/.test(node.name))
    .sort((a, b) => Number(a.name.slice(5)) - Number(b.name.slice(5)))
    .map(node => ({ path: node.nodePath, title: text(`${node.nodePath}/Title`), line: text(`${node.nodePath}/Line`) }));
}

async function openList(dialogPath, selector) {
  await hoverAndClick(`${dialogPath}/${selector}`);
  await sleep(500);
  const list = await nodeDetails(`${dialogPath}/${PARTS.list}`, { transform: false });
  assert(isVisible(list), `clicking ${selector} must open its list`);
  return await listRows(dialogPath);
}

/**
 * Steps 5 and 6 on the shared dialog: the network and the way are separate selectors, and its own layout
 * contract belongs to the client repository, so only what the host supplies is checked here.
 */
async function assertSharedDialogContent(panelPath, { click: openClick, dialogPath }) {
  const rail = (await sceneTree(`${dialogPath}/${PARTS.rail}`)).nodes ?? [];
  const pages = ["couch_play", "players", "textures", "mods"].filter(id => rail.some(node => node.name === id));
  assert(pages.includes("players") && !pages.includes("couch_play"),
    `a hosted lobby shows the players page and no couch play page, got ${JSON.stringify(pages)}`);
  const close = await nodeDetails(`${dialogPath}/${PARTS.close}`, { transform: false });
  assert(isVisible(close), "the dialog must show its close button");
  record("dialog-open", { openClick, pages, heading: await textAt(`${dialogPath}/${PARTS.heading}`) });

  // --- 5. default is the best adapter's plain address -------------------------------------------
  const defaultUrl = await textAt(`${dialogPath}/${PARTS.url}`);
  const address = /^http:\/\/(\d+\.\d+\.\d+\.\d+):(\d+)\/$/.exec(defaultUrl ?? "");
  assert(address, `the default address must be a plain interface IPv4 with a port, got ${JSON.stringify(defaultUrl)}`);
  const defaultOption = `${address[1]}:${address[2]}`;
  const networkLine = await textAt(`${dialogPath}/${PARTS.network}/Line`);
  assert(networkLine === address[1], `the network selector must show ${address[1]}, got ${JSON.stringify(networkLine)}`);
  const wayLine = await textAt(`${dialogPath}/${PARTS.way}/Line`);
  assert(wayLine === defaultUrl, `the way selector must show ${defaultUrl}, got ${JSON.stringify(wayLine)}`);
  learnMirrorOrigin(defaultUrl);

  const qrRect = globalRect(await nodeDetails(`${dialogPath}/${PARTS.qr}`));
  const urlRect = globalRect(await nodeDetails(`${dialogPath}/${PARTS.url}`));
  assert(isVisible(await nodeDetails(`${dialogPath}/${PARTS.qr}`, { transform: false })),
    "the QR must be visible once an address is selected");
  assert(Math.abs(qrRect.size.x - qrRect.size.y) <= RECT_EPSILON, `the QR box must be square, got ${qrRect.size.x}x${qrRect.size.y}`);
  assert(qrRect.size.x >= 200, `the QR must be large enough to scan across a room, got ${qrRect.size.x}`);
  assert(urlRect.position.y >= qrRect.position.y + qrRect.size.y - RECT_EPSILON,
    "the address must sit below the QR box, not over its border");
  const copy = await nodeDetails(`${dialogPath}/${PARTS.copy}`, { transform: false });
  assert(isVisible(copy), "the copy button must be visible once an address is selected");

  await shot("02-dialog-open-default-ipv4.png", `dialog open, default address ${defaultOption}`);
  record("default-option", { defaultOption, defaultUrl, qrRect });

  // --- 6. the ways, a row's hover tip, which never reaches a mirror ------------------------------
  const ways = await openList(dialogPath, PARTS.way);
  assert(ways.length === 4, `the way list must offer all four ways, got ${ways.length}`);
  await shot("03-host-select-open.png", "way list open");

  await hoverNode(ways[1].path);
  await sleep(400);
  const tipNodes = ((await sceneTree()).nodes ?? []).filter(node =>
    /hover_?tip/i.test(node.name) || /NHoverTipSet/.test(node.nodeType ?? ""));
  assert(tipNodes.length >= 1, "hovering a way row must show the game-native hover-tip set");
  await shot("03b-row-hover-tips.png", `hover tip for the way row ${ways[1].title}`);
  const tipScan = await scanTipLeak();
  record("hover-tips", { tipNodes: tipNodes.map(node => node.name), tipScanMessages: tipScan.messages, tipScanMatches: tipScan.matches });

  // Choosing the chosen row closes the list without changing anything.
  await hoverAndClick(ways[0].path);
  await sleep(500);

  // --- 6c. switch to the last network (the .local name) -> address + QR both change --------------
  const qrBefore = await shot("03a-qr-before-switch.png", "QR for the default address, baseline for the ROI diff");
  const networks = await openList(dialogPath, PARTS.network);
  const mdns = networks[networks.length - 1];
  const mdnsHost = /[A-Za-z0-9._-]+\.local/.exec(mdns?.line ?? "")?.[0];
  assert(mdnsHost, `the LAST network must be the .local name, got ${JSON.stringify(mdns?.line)}`);
  record("list-shape", { ways: ways.map(row => row.title), networks: networks.map(row => row.line), mdnsLast: mdns.line });
  await hoverAndClick(mdns.path);
  await sleep(700);

  const switchedUrl = await textAt(`${dialogPath}/${PARTS.url}`);
  assert(switchedUrl === `http://${mdnsHost}:${address[2]}/`,
    `the address must follow the picked network, expected http://${mdnsHost}:${address[2]}/ got ${switchedUrl}`);
  const qrAfter = await shot("04-dialog-switched-to-mdns.png", `network switched to ${mdnsHost}; QR re-rendered`);
  await assertQrPixelsChanged(qrRect, qrBefore, qrAfter, { switchedLabel: mdns.line, switchedUrl });

  return { panelPath, defaultOption, defaultUrl };
}

/** Scans the old page's scene stream while a row's hover tip is up. */
async function scanTipLeak() {
  const tipScan = await scanMirrorForQrNodes({
    ...mirrorScanOptions(),
    durationMs: 6000,
    extraPatterns: [/sts2-couch\.pages\.dev/g, /local-ip\.co/g, /Wired \(Ethernet\)/g, /Plain address/g]
  });
  assert(!tipScan.socketError, `tip-leak mirror scan could not connect: ${tipScan.socketError}`);
  assert(tipScan.sawFullKeyframe,
    `tip-leak mirror scan never saw a full keyframe to scan (${describeScan(tipScan)})`);
  assert(tipScan.matches.length === 0,
    `hover-tip content leaked to a mirror client: ${tipScan.matches.join(", ")} — the created NHoverTipSet must be stream-skip stamped`);
  return tipScan;
}

/** Proves the QR PIXELS changed, over the QR's own rect only. */
async function assertQrPixelsChanged(qrRect, qrBefore, qrAfter, detail) {
  const roiPixels = designRectToPixels(
    { x: qrRect.position.x, y: qrRect.position.y, width: qrRect.size.x, height: qrRect.size.y },
    qrAfter
  );
  const regionsPath = relArtifact("qr-roi.json");
  await writeFile(new URL("qr-roi.json", artifactDir), `${JSON.stringify({ regions: [{ id: "qr", ...roiPixels }] }, null, 2)}\n`);
  const roi = await roiDiffRatio(qrBefore.path, qrAfter.path, regionsPath);
  assert(roi.diffRatio > 0.05, `the QR region should visibly re-render on a switch; ROI diff ratio was only ${roi.diffRatio}`);

  record("option-switch", {
    ...detail,
    qrRoiPixels: roiPixels,
    qrRoiDiffRatio: roi.diffRatio,
    qrRoiDiffPixels: roi.diffPixels,
    baseline: qrBefore.path,
    actual: qrAfter.path
  });
}

/** Steps 7 and 8, the same for both dialogs: the close button, input blocking, the outside click. */
async function assertCloseAndInputBlocking(panelPath) {
  // --- 7. close via the Close BUTTON -----------------------------------------------------------
  panelPath = await ensureDialogOpen(panelPath, SCREEN_START_RUN_LOBBY, "close by the button");
  await closeByButton(panelPath, "start-run lobby");
  await shot("05-dialog-closed-via-button.png", "dialog closed by its close button");
  record("close-via-button", { closed: true });

  // --- 8. input blocking, asserted on the INPUT path -------------------------------------------
  // A lobby control that is cheap to observe and reversible: the character buttons drive
  // characterSelect.view.selectedCharacterButtonId.
  const lobbyTree = await sceneTree();
  const characterButtons = (lobbyTree.nodes ?? []).filter(node => /_button$/.test(node.name) && node.nodeType.endsWith("NCharacterSelectButton"));
  assert(characterButtons.length >= 2, `need >=2 character buttons for the input-blocking leg, found ${characterButtons.length}`);

  const selectedBefore = await selectedCharacterButtonId();
  const target = characterButtons.find(node => node.name !== `${selectedBefore}_button`);
  assert(target, `could not find a character button other than the selected ${selectedBefore}`);
  const targetCharacter = target.name.replace(/_button$/, "");

  // (a) with the dialog CLOSED the control works -> the click coords are known-good
  const targetClick = await hoverAndClick(target.nodePath);
  await sleep(600);
  const afterUnblocked = await selectedCharacterButtonId();
  assert(afterUnblocked === targetCharacter, `baseline: clicking ${targetCharacter} should select it, got ${afterUnblocked}`);

  // (b) reopen the dialog and click the SAME coords -> nothing may change
  const { dialogPath } = await openDialog(panelPath, "the blocking leg");
  await shot("07-dialog-blocks-lobby-input.png", `dialog open over the lobby; a click on the ${selectedBefore} character button must not register`);

  const blockedTargetNode = characterButtons.find(node => node.name === `${selectedBefore}_button`) ?? characterButtons[0];
  const blockedRect = globalRect(await nodeDetails(blockedTargetNode.nodePath, { properties: false }));
  const blockedX = blockedRect.position.x + blockedRect.size.x / 2;
  const blockedY = blockedRect.position.y + blockedRect.size.y / 2;
  const blockedCharacter = blockedTargetNode.name.replace(/_button$/, "");

  const beforeBlockedClick = await selectedCharacterButtonId();
  await clickAt(blockedX, blockedY);
  await sleep(700);
  const afterBlockedClick = await selectedCharacterButtonId();
  assert(
    afterBlockedClick === beforeBlockedClick,
    `while the dialog is open a lobby click must change nothing, but selection went ${beforeBlockedClick} -> ${afterBlockedClick}`
  );

  // The character buttons sit UNDER the card (the 936-tall card spans y 72..1008; the button row is
  // centred near y 948), so the blocked click above proves blocking but is NOT an outside click. The
  // pre-redesign card let card-surface clicks fall through to the scrim — which is why one click used
  // to prove both — but the single-select card consumes them (clicking blank card space must not
  // dismiss the dialog under a player's finger). The outside-click close needs its own point.
  assert(await dialogVisible(panelPath), "a blocked lobby click on the card surface must NOT close the dialog");
  const { point: outside, surfaces: dialogSurfaces } = await bareScrimPoint(dialogPath, { scrimName: PARTS.cover });
  await clickAt(outside.x, outside.y);
  await sleep(500);
  assert(!(await dialogVisible(panelPath)), "a click outside the dialog card must close the dialog");
  record("close-via-outside-click", {
    closed: true,
    clickedAt: outside,
    from: outside.from,
    dialogSurfaces,
    blockedCardSurfaceClick: { x: blockedX, y: blockedY, note: "consumed by the card, dialog stayed open" }
  });

  // (c) the identical click now works -> the block was the dialog, not a broken control
  await clickAt(blockedX, blockedY);
  await sleep(700);
  const afterReenabled = await selectedCharacterButtonId();
  assert(
    afterReenabled === blockedCharacter,
    `once the dialog is closed the same click must work again; expected ${blockedCharacter}, got ${afterReenabled}`
  );

  record("input-blocking", {
    baselineClick: { node: target.nodePath, at: targetClick, selected: afterUnblocked },
    blockedClick: { at: { x: blockedX, y: blockedY }, before: beforeBlockedClick, after: afterBlockedClick },
    afterClose: { expected: blockedCharacter, actual: afterReenabled }
  });
}

// =================================================================================================
// Step 9 -- the load-run host lobby carries the SAME button at the SAME rect
// =================================================================================================
async function assertLoadRunLobby() {
  const panelPath = await loadLobbyFixtureStable(FIXTURE_LOAD_RUN_HOST_LOBBY, SCREEN_LOAD_RUN_LOBBY);

  const button = await nodeDetails(at(panelPath, NAMES.button));
  assertRect(globalRect(button), BUTTON_RECT, "load-run lobby QR button");
  assert(isVisible(button), "the QR button must be visible on the load-run host lobby");

  // The whole point of the load screen leg: same rect, different screen origin.
  await shot("06-load-run-lobby-button.png", `load-run host lobby: button at the SAME ${BUTTON_RECT.x},${BUTTON_RECT.y}`);
  record("button-rect-load-run", { screen: SCREEN_LOAD_RUN_LOBBY, rect: globalRect(button), panelPath });

  // It must still open here -- the dialog is per-panel, and there are two panels this session.
  const { click: openClick } = await openDialog(panelPath, "load-run lobby");
  await closeByButton(panelPath, "load-run lobby");
  record("load-run-dialog", { openClick, openedAndClosed: true });
}

// =================================================================================================
// Step 10 -- with the dialog open, nothing of it may reach a mirror client
// =================================================================================================
/**
 * A viewer held open for the mirror-exclusion scan, so the connections panel is actually POPULATED while the
 * stream is being watched. Named distinctively only so it is recognisable in a capture.
 */
const SCAN_WITNESS_VIEWER = "ZzWitnessViewer";

async function assertMirrorExclusion() {
  // Run it on a host lobby, where the panel definitely exists in the game tree.
  const panelPath = await loadLobbyFixtureStable(FIXTURE_HOST_LOBBY, SCREEN_START_RUN_LOBBY);
  const tree = await sceneTree();
  const inGameTree = (tree.nodes ?? []).filter(node => node.name.startsWith("CouchCoopQr")).map(node => node.name);
  // The panel and its button at least; the original dialog is built with the panel and adds its own.
  assert(inGameTree.length >= (HOST_DIALOG === "old" ? 5 : 2),
    `the panel subtree should be visible to dev inspection, found ${inGameTree.length}`);

  // The scan runs with the dialog OPEN: that is when a leak would show what a phone could press.
  const { dialogPath } = await openDialog(panelPath, "mirror exclusion");
  const shownUrl = await textAt(`${dialogPath}/${PARTS.url}`);
  assert(shownUrl, "the open dialog shows no join address, so the scan could not look for it");

  // A SECOND viewer, held open for the scan, and it is the point of this leg rather than decoration: a live
  // row is what puts the connections panel on screen with a player's NAME in it. That panel is a sibling of
  // the QR card inside the same stamped subtree, so the only thing keeping one player's name off every other
  // player's phone is the stream-skip stamp. This leg inherited that duty from the retired activity-log
  // probe, whose panel the connections panel replaced.
  const witness = await holdViewer(SCAN_WITNESS_VIEWER, mirrorOrigin);
  let scan;
  try {
    scan = await scanMirrorForQrNodes({
      ...mirrorScanOptions(),
      durationMs: 8000,
      // `CouchCoopConnection*` is NOT covered by the CouchCoopQr* default -- the two families share a stamped
      // root and nothing else, so the older pattern would have watched a leak of the whole roster go past.
      extraPatterns: [/CouchCoopConnection[A-Za-z0-9_]*/g, ...openDialogLeakPatterns(shownUrl)]
    });
    assert(await dialogVisible(panelPath), "the dialog closed during the scan, so it did not scan an open dialog");
  } finally {
    witness.close();
  }
  await closeByButton(panelPath, "mirror exclusion");

  assert(!scan.socketError, `mirror scan could not connect: ${scan.socketError}`);
  assert(scan.messages > 0, "mirror scan received no messages -- is the browser server up?");
  assert(scan.sawFullKeyframe,
    `mirror scan never saw a full keyframe ("full":true) to scan (${describeScan(scan)})`);
  assert(
    scan.matches.length === 0,
    `host-only content leaked to a mirror client: ${scan.matches.join(", ")}. ` +
    "A phone that can see the button can PRESS it (mirror input is injected into the host), and a phone " +
    "that can see the connections panel can read every other player's name."
  );

  record("mirror-exclusion", {
    url: scan.url,
    messages: scan.messages,
    bytes: scan.bytes,
    fullKeyframeBytes: scan.fullKeyframeBytes,
    couchCoopQrNamesInGameTree: inGameTree.length,
    dialogOpenDuringScan: HOST_DIALOG,
    hostOnlyMatchesOnMirror: scan.matches.length,
    witnessViewer: { name: SCAN_WITNESS_VIEWER, sawSession: witness.sawSession },
    scannedFamilies: ["CouchCoopQr*", "CouchCoopConnection*", "HostDialog*", "the shown join address"],
    whyTheNameIsNotAsserted:
      "The retired activity-log probe also asserted that the viewer's NAME never appeared. That cannot be " +
      "carried over honestly, and both halves were measured here. While the viewer is LIVE its name is on " +
      "the wire legitimately -- the game's own lobby NameplateLabel, which every player is meant to see. " +
      "Once it disconnects, the host holds the name NOWHERE (the connections panel keeps only its title), " +
      "so asserting absence then passes whatever the stamp does. The node-family check above is the part " +
      "that still bites: a leaked connections row arrives under CouchCoopConnectionPanel.",
    positiveControl:
      "Scan sensitivity was verified out-of-band by relaunching with " +
      "SPIRECTL_SCENE_WATCH_HONOR_STREAM_SKIP=0, which makes the CouchCoopQr*/CouchCoopConnection* names " +
      "and the canary viewer's name all appear on this same stream -- so a zero here is an exclusion, " +
      "not a blind spot.",
    panelPath
  });
}

// =================================================================================================
// The default-row check requires a fresh preference file. Verify the launch override on the process
// serving this probe's bridge before opening the dialog, so its row switches use the scratch file.
// =================================================================================================
const QR_PREFS_ENV = "COUCHCOOP_QR_PREFS";

async function readBridgeHealth() {
  const { value } = await sts2Tolerant(["game", "bridge-health", "--verbose"], { mode: "normal" });
  return value?.health ?? value;
}

export async function verifyQrPrefs({
  qrPrefsPath = process.env[QR_PREFS_ENV]?.trim() ?? "",
  platform = process.platform,
  procRoot = "/proc",
  fs = nodeFs,
  fetchBridgeHealth = readBridgeHealth
} = {}) {
  const refusal = `Cannot switch QR rows without verifying the host's ${QR_PREFS_ENV}.`;
  assert(isAbsolute(qrPrefsPath), `${refusal} Set ${QR_PREFS_ENV} to an absolute path for a fresh scratch file.`);
  assert(platform === "linux", `${refusal} This probe requires a local Linux bridge.`);

  const health = await fetchBridgeHealth();
  const endpoint = health?.endpoint;
  const socketPath = endpoint?.socketPath ?? "";
  const ownerError = `${refusal} The configured bridge must have one identifiable local socket owner.`;
  assert(health?.connection?.status === "reachable" && health.liveBridge?.transportKind === "ipc"
    && endpoint?.kind === "unix-socket" && isAbsolute(socketPath), ownerError);

  let socketTable;
  try {
    socketTable = fs.readFileSync(join(procRoot, "net", "unix"), "utf8");
  } catch {
    throw new ProbeError(`${refusal} Could not read the local Unix socket table.`);
  }
  const inodes = [];
  for (const line of socketTable.split("\n")) {
    // The socket path follows the seven fixed columns and can contain spaces.
    const match = /^\s*\S+\s+\S+\s+\S+\s+([0-9a-f]+)\s+\S+\s+01\s+(\d+) ([^\n]*)$/i.exec(line);
    if (!match) continue;
    const [, flags, inodeText, path] = match;
    const inode = Number(inodeText);
    if ((Number.parseInt(flags, 16) & 0x10000) !== 0 && path === socketPath && inode > 0) inodes.push(inode);
  }

  const owners = [...socketOwners(inodes, { procRoot, fs }).values()];
  const pids = new Set(owners.flatMap(rows => rows.map(row => row.pid)));
  assert(owners.length > 0 && owners.every(rows => rows.length > 0) && pids.size === 1, ownerError);
  const [pid] = pids;
  assert(readEnviron(procRoot, pid, fs)?.get(QR_PREFS_ENV)?.trim() === qrPrefsPath,
    `${refusal} Start the game and probe with the same absolute scratch path.`);

  const existing = await fs.promises.lstat(qrPrefsPath).catch(error => {
    if (error.code !== "ENOENT") throw error;
    return null;
  });
  assert(!existing, `The QR probe requires a fresh ${QR_PREFS_ENV} file. Choose an unused scratch path.`);
  return { path: qrPrefsPath, bridgePid: pid };
}

// =================================================================================================
// main
// =================================================================================================
async function main() {
  if (process.argv.includes("--help")) {
    console.log(`Usage: node scripts/probe-pc-lobby-qr-overlay.mjs

Set the same absolute ${QR_PREFS_ENV} scratch path when starting the local Linux host and the probe.
The scenario deploys and restarts the host with the override from its environment.
COUCHCOOP_HOST_DIALOG=new probes the shared dialog; it goes to the host and the probe the same way.

  mkdir -p .sts2/artifacts/pc-lobby-qr-overlay
  qr_dir=$(mktemp -d "$PWD/.sts2/artifacts/pc-lobby-qr-overlay/prefs.XXXXXXXX")
  ${QR_PREFS_ENV}="$qr_dir/qr-prefs.json" sts2 --json test run tests/scenarios/pc-lobby-qr-overlay.sts2.yaml`);
    return;
  }

  let lock = null;
  let qrPrefs = null;
  try {
    await mkdir(artifactDir, { recursive: true });
    // A failure.json left by an earlier run would otherwise be mistaken for this run's outcome.
    await rm(new URL("failure.json", artifactDir), { force: true });
    lock = await acquireLiveLock("pc-lobby-qr-probe");
    record("live-lock", lock);
    record("host-dialog", { dialog: HOST_DIALOG });
    qrPrefs = await verifyQrPrefs();
    record("qr-prefs-verified", qrPrefs);

    await assertNegativeGate();
    const startRun = await assertStartRunLobby();
    await assertLoadRunLobby();
    await assertMirrorExclusion();

    const result = {
      ok: true,
      hostDialog: HOST_DIALOG,
      defaultHostOption: startRun.defaultOption,
      defaultJoinUrl: startRun.defaultUrl,
      assertions: {
        liveLock: "ok",
        negativeGateNonHostScreen: "ok",
        buttonRectStartRunLobby: "ok",
        buttonRectLoadRunLobby: "ok",
        dialogOpensOnClick: "ok",
        defaultOptionIsPlainIpv4: "ok",
        mdnsRowIsLast: "ok",
        hoverTipPairShown: "ok",
        hoverTipTextMirrorExclusion: "ok",
        optionSwitchChangesUrlAndQr: "ok",
        dialogBlocksLobbyInput: "ok",
        closeViaButton: "ok",
        closeViaOutsideClick: "ok",
        mirrorExclusion: "ok"
      },
      // Non-fatal, but tracked: >0 means the controller rebuilt the panel mid-session, which for a real
      // player would close the dialog under their hands. See the "panel-reinstalled" evidence entries.
      panelReinstallsObserved: panelReinstalls,
      screenshots: screenshots.map(entry => entry.path)
    };

    const artifactPath = new URL("result.json", artifactDir);
    await writeFile(artifactPath, `${JSON.stringify({ result, screenshots, evidence }, null, 2)}\n`);
    console.log(JSON.stringify({
      output: result,
      artifacts: [
        { path: fileURLToPath(artifactPath), kind: "json" },
        ...screenshots.map(entry => ({ path: entry.path, kind: "screenshot" }))
      ]
    }));
  } catch (error) {
    const failure = {
      ok: false,
      message: error instanceof ProbeError ? error.message : `${error?.name}: ${error?.message}`,
      stack: error instanceof ProbeError ? undefined : error?.stack,
      screenshots: screenshots.map(entry => entry.path),
      evidence
    };
    try {
      await writeFile(new URL("failure.json", artifactDir), `${JSON.stringify(failure, null, 2)}\n`);
    } catch { /* artifact dir may not exist yet */ }
    console.error(JSON.stringify(failure, null, 2));
    process.exitCode = 1;
  } finally {
    if (qrPrefs) {
      try {
        await rm(qrPrefs.path, { force: true });
      } catch (error) {
        console.error(`could not remove the QR probe preference file: ${error?.message}`);
      }
    }
    await releaseLiveLock(lock);
  }
}

if (process.argv[1] && import.meta.url === pathToFileURL(resolve(process.argv[1])).href) await main();
