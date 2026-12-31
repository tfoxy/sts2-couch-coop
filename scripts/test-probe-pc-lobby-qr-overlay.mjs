import assert from "node:assert/strict";
import { appendFile, mkdir, mkdtemp, readFile, rm, symlink, writeFile } from "node:fs/promises";
import { tmpdir } from "node:os";
import { join } from "node:path";
import { test } from "node:test";
import { DIALOG_PARTS, NAMES, assertNoFallback, dialogCandidates, openDialogLeakPatterns } from "./probe-lib-lobby-qr.mjs";
import { verifyQrPrefs } from "./probe-pc-lobby-qr-overlay.mjs";

const bridgePid = 101;
const bridgeInode = 1001;
const ownerError = /must have one identifiable local socket owner/;
const envError = /Start the game and probe with the same absolute scratch path/;

async function fixture(t) {
  const dir = await mkdtemp(join(tmpdir(), "qr-overlay-"));
  t.after(() => rm(dir, { recursive: true, force: true }));
  const procRoot = join(dir, "proc");
  const qrPrefsPath = join(dir, "qr-prefs.json");
  const socketPath = join(dir, "isolated host", "bridge.sock");
  const socketTable = join(procRoot, "net", "unix");
  await mkdir(join(procRoot, "net"), { recursive: true });
  await writeFile(socketTable, "Num RefCount Protocol Flags Type St Inode Path\n");

  const health = {
    connection: { status: "reachable" },
    liveBridge: { transportKind: "ipc" },
    endpoint: { kind: "unix-socket", socketPath, staleEndpointEvidence: { matchingPids: [] } }
  };
  return {
    qrPrefsPath,
    socketPath,
    addSocket({ inode = bridgeInode, path = socketPath, flags = "00010000", state = "01" } = {}) {
      return appendFile(socketTable, `0000000000000000: 00000002 00000000 ${flags} 0001 ${state} ${inode} ${path}\n`);
    },
    async addOwner(pid, inodes, prefsPath = qrPrefsPath) {
      const pidDir = join(procRoot, String(pid));
      await mkdir(join(pidDir, "fd"), { recursive: true });
      await writeFile(join(pidDir, "stat"), `${pid} (test bridge) S ${"0 ".repeat(20)}0\n`);
      const environ = prefsPath === null ? "OTHER=1\0" : `COUCHCOOP_QR_PREFS=${prefsPath}\0`;
      await writeFile(join(pidDir, "environ"), environ);
      for (const [fd, inode] of inodes.entries()) {
        await symlink(`socket:[${inode}]`, join(pidDir, "fd", String(fd)));
      }
    },
    verify() {
      return verifyQrPrefs({ qrPrefsPath, platform: "linux", procRoot, fetchBridgeHealth: async () => health });
    }
  };
}

test("returns the bridge PID for a listening socket path with spaces", async t => {
  const proc = await fixture(t);
  await proc.addSocket();
  await proc.addOwner(bridgePid, [bridgeInode]);
  assert.deepEqual(await proc.verify(), { path: proc.qrPrefsPath, bridgePid });
});

test("accepts multiple listening inodes held by the same PID", async t => {
  const proc = await fixture(t);
  await proc.addSocket();
  await proc.addSocket({ inode: bridgeInode + 1 });
  await proc.addOwner(bridgePid, [bridgeInode, bridgeInode + 1]);
  assert.equal((await proc.verify()).bridgePid, bridgePid);
});

test("rejects an absent socket even when a different path shares its prefix", async t => {
  const proc = await fixture(t);
  await proc.addSocket({ path: `${proc.socketPath} backup` });
  await proc.addOwner(bridgePid, [bridgeInode]);
  await assert.rejects(proc.verify(), ownerError);
});

for (const [reason, socket] of [
  ["without the listening flag", { flags: "00000000" }],
  ["in a connected state", { state: "03" }]
]) {
  test(`rejects a socket ${reason}`, async t => {
    const proc = await fixture(t);
    await proc.addSocket(socket);
    await proc.addOwner(bridgePid, [bridgeInode]);
    await assert.rejects(proc.verify(), ownerError);
  });
}

test("rejects a listening inode without an owner even if another inode has one", async t => {
  const proc = await fixture(t);
  await proc.addSocket();
  await proc.addSocket({ inode: bridgeInode + 1 });
  await proc.addOwner(bridgePid, [bridgeInode]);
  await assert.rejects(proc.verify(), ownerError);
});

test("rejects a listening inode held by two PIDs", async t => {
  const proc = await fixture(t);
  await proc.addSocket();
  await proc.addOwner(bridgePid, [bridgeInode]);
  await proc.addOwner(bridgePid + 1, [bridgeInode]);
  await assert.rejects(proc.verify(), ownerError);
});

test("rejects distinct listening inodes held by different PIDs", async t => {
  const proc = await fixture(t);
  await proc.addSocket();
  await proc.addSocket({ inode: bridgeInode + 1 });
  await proc.addOwner(bridgePid, [bridgeInode]);
  await proc.addOwner(bridgePid + 1, [bridgeInode + 1]);
  await assert.rejects(proc.verify(), ownerError);
});

for (const [reason, getPrefsPath] of [
  ["missing", () => null],
  ["different", path => `${path}.other`]
]) {
  test(`rejects a ${reason} host preference override`, async t => {
    const proc = await fixture(t);
    await proc.addSocket();
    await proc.addOwner(bridgePid, [bridgeInode], getPrefsPath(proc.qrPrefsPath));
    await assert.rejects(proc.verify(), envError);
  });
}

test("rejects a pre-existing scratch preference file and leaves it intact", async t => {
  const proc = await fixture(t);
  await proc.addSocket();
  await proc.addOwner(bridgePid, [bridgeInode]);
  await writeFile(proc.qrPrefsPath, "{}\n");
  await assert.rejects(proc.verify(), /requires a fresh COUCHCOOP_QR_PREFS file/);
  assert.equal(await readFile(proc.qrPrefsPath, "utf8"), "{}\n");
});

const mount = "/root/Lobby/CouchCoopQrHostPanel";
const child = (parent, name) => ({ name, parentNodePath: parent, nodePath: `${parent}/${name}` });
/** A dialog called `name` under the mount, with the direct children given. */
function dialog(name, ...parts) {
  const root = child(mount, name);
  return [root, ...parts.map(part => child(root.nodePath, part))];
}

test("finds the original dialog by its name, and only directly under the mount", () => {
  const nodes = [...dialog(NAMES.dialog, NAMES.scrim), ...dialog("HostDialog", "Cover", "Join", "Panel"),
    child(`${mount}/Other`, NAMES.dialog)];
  assert.deepEqual(dialogCandidates({ nodes }, mount, "old"), [`${mount}/${NAMES.dialog}`]);
});

test("finds the shared dialog by its parts, whatever the engine called it", () => {
  const nodes = [...dialog("@Control@41", "Cover", "Join", "Panel"), ...dialog("HostDialog", "Cover", "Join", "Panel"),
    ...dialog(NAMES.dialog, NAMES.scrim, NAMES.dialogPanel), ...dialog("Guide", "Panel"), child(mount, NAMES.button)];
  assert.deepEqual(dialogCandidates({ nodes }, mount, "new"), [`${mount}/@Control@41`, `${mount}/HostDialog`]);
});

test("says that the host fell back when a shared-dialog probe finds the original one", () => {
  const original = { nodes: dialog(NAMES.dialog, NAMES.scrim) };
  assert.throws(() => assertNoFallback(original, mount, "new"),
    /Looked for the shared dialog, but the host put the original one.*Shared host dialog unavailable/);
  assert.doesNotThrow(() => assertNoFallback(original, mount, "old"));
  assert.doesNotThrow(() => assertNoFallback({ nodes: dialog("HostDialog", "Cover", "Join", "Panel") }, mount, "new"));
  assert.doesNotThrow(() => assertNoFallback({ nodes: [] }, mount, "new"));
});

test("names every part a probe touches for both dialogs", () => {
  for (const part of ["cover", "close", "url", "qr", "copy"]) {
    assert.ok(DIALOG_PARTS.old[part], `original: ${part}`);
    assert.ok(DIALOG_PARTS.new[part], `shared: ${part}`);
  }
});

test("only the exact value old selects the original dialog, as in the mod", async t => {
  const before = process.env.COUCHCOOP_HOST_DIALOG;
  t.after(() => {
    if (before === undefined) delete process.env.COUCHCOOP_HOST_DIALOG;
    else process.env.COUCHCOOP_HOST_DIALOG = before;
  });
  for (const [index, [value, expected]] of [[undefined, "new"], ["old", "old"], ["Old", "new"], ["new", "new"]].entries()) {
    if (value === undefined) delete process.env.COUCHCOOP_HOST_DIALOG;
    else process.env.COUCHCOOP_HOST_DIALOG = value;
    const { HOST_DIALOG } = await import(`./probe-lib-lobby-qr.mjs?switch=${index}`);
    assert.equal(HOST_DIALOG, expected, `COUCHCOOP_HOST_DIALOG=${value}`);
  }
});

test("looks for the shared dialog's name and the shown address, literally", () => {
  const stream = url => openDialogLeakPatterns(url).flatMap(pattern => [..."HostDialog2 http://10.0.0.5:13337/".matchAll(pattern)])
    .map(match => match[0]);
  assert.deepEqual(stream("http://10.0.0.5:13337/"), ["HostDialog2", "http://10.0.0.5:13337/"]);
  assert.deepEqual(stream("http://10.0.0.5:13337/?"), ["HostDialog2"]);
  assert.deepEqual(stream(null), ["HostDialog2"]);
});
