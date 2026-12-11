import assert from "node:assert/strict";
import { appendFile, mkdir, mkdtemp, readFile, rm, symlink, writeFile } from "node:fs/promises";
import { tmpdir } from "node:os";
import { join } from "node:path";
import { test } from "node:test";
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
