#!/usr/bin/env node
// Retention for a finished test instance: removes its copied profile and its caches, for the host and for every
// seat, and keeps the evidence (logs, probe recordings, stream evidence, settings.save with the mod list). The
// launchers call it at teardown; the next launch under the same name seeds a fresh profile.
//
//   node scripts/lib/trim-instance.mjs <user dir>     the instance's XDG_DATA_HOME, which holds SlayTheSpire2/
//
// Exit 0 with one JSON line, 1 when it refused. It refuses the player's own data and an instance that is still
// in use. Links are removed, never followed.
import nodeFs from "node:fs";
import os from "node:os";
import path from "node:path";
import { fileURLToPath } from "node:url";

const GAME_DIR = "SlayTheSpire2";
const SEED_SENTINEL = ".spirectl-seeded";
const PROFILE_DIRS = ["steam", "default", "mod_data", "mod_configs", "vulkan", "shader_cache"];
const COUCH_DIRS = ["couch-coop/cache", "couch-coop/save-backups"];
const KEEP_FILE = "settings.save";

/** Removes a tree except files called settings.save. Returns the bytes freed. */
function removeTree(target, fs) {
  const stat = fs.lstatSync(target, { throwIfNoEntry: false });
  if (!stat) return 0;
  if (!stat.isDirectory()) {
    if (path.basename(target) === KEEP_FILE && stat.isFile()) return 0;
    fs.unlinkSync(target);
    return stat.nlink > 1 ? 0 : stat.blocks * 512;
  }
  let freed = 0;
  for (const name of fs.readdirSync(target)) freed += removeTree(path.join(target, name), fs);
  if (fs.readdirSync(target).length === 0) fs.rmdirSync(target);
  return freed;
}

/** The pids whose environment or command line names this user dir. */
export function processesUsing(userDir, { fs = nodeFs, procRoot = "/proc" } = {}) {
  const pids = [];
  for (const pid of fs.readdirSync(procRoot)) {
    if (!/^\d+$/.test(pid) || Number(pid) === process.pid) continue;
    let environment = "";
    let cmdline = "";
    try { environment = fs.readFileSync(path.join(procRoot, pid, "environ"), "latin1"); } catch { /* not ours, or gone */ }
    try { cmdline = fs.readFileSync(path.join(procRoot, pid, "cmdline"), "latin1"); } catch { /* gone */ }
    const dataHome = environment.split("\0").find(entry => entry.startsWith("XDG_DATA_HOME="))?.slice("XDG_DATA_HOME=".length);
    if (dataHome === userDir || dataHome?.startsWith(`${userDir}/`) || cmdline.split("\0").includes(userDir)) pids.push(Number(pid));
  }
  return pids;
}

export function trimInstance(userDir, { fs = nodeFs, home = os.homedir(), env = process.env, procRoot = "/proc" } = {}) {
  const refuse = reason => ({ trimmed: false, reason });
  const game = path.join(path.resolve(userDir), GAME_DIR);
  const stat = fs.lstatSync(game, { throwIfNoEntry: false });
  if (!stat) return refuse(`no ${GAME_DIR}/ in ${userDir}`);
  if (!stat.isDirectory()) return refuse(`${game} is a link`);
  const real = fs.realpathSync(game);
  const own = [path.join(home, ".local/share"), env.XDG_DATA_HOME]
    .filter(Boolean)
    .map(root => path.join(root, GAME_DIR))
    .filter(root => fs.existsSync(root))
    .map(root => fs.realpathSync(root));
  if (own.some(root => real === root || real.startsWith(`${root}/`))) return refuse(`${game} is the player's own data`);
  const pids = processesUsing(path.dirname(real), { fs, procRoot });
  if (pids.length > 0) return refuse(`still in use by pid ${pids.join(", ")}`);

  // First, so an interrupted trim is seeded again instead of launching a partial profile.
  fs.rmSync(path.join(real, SEED_SENTINEL), { force: true });
  const profiles = [real];
  const slots = path.join(real, "couch-coop/headless-slots");
  if (fs.lstatSync(slots, { throwIfNoEntry: false })?.isDirectory()) {
    for (const slot of fs.readdirSync(slots)) {
      const profile = path.join(slots, slot, GAME_DIR);
      if (fs.lstatSync(path.join(slots, slot)).isDirectory() && fs.lstatSync(profile, { throwIfNoEntry: false })?.isDirectory()) profiles.push(profile);
    }
  }
  let freedBytes = 0;
  for (const profile of profiles) {
    const couch = fs.lstatSync(path.join(profile, "couch-coop"), { throwIfNoEntry: false });
    for (const rel of couch?.isDirectory() ? [...PROFILE_DIRS, ...COUCH_DIRS] : PROFILE_DIRS) freedBytes += removeTree(path.join(profile, rel), fs);
  }
  return { trimmed: true, profiles: profiles.length, freedBytes };
}

if (process.argv[1] && isSameFile(process.argv[1], fileURLToPath(import.meta.url))) {
  if (process.argv.length !== 3) {
    console.error("usage: node scripts/lib/trim-instance.mjs <user dir>");
    process.exit(2);
  }
  const result = trimInstance(process.argv[2]);
  console.log(JSON.stringify(result));
  process.exit(result.trimmed ? 0 : 1);
}

function isSameFile(a, b) {
  return nodeFs.realpathSync(a) === nodeFs.realpathSync(b);
}
