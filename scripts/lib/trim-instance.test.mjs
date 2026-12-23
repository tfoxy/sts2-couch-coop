import assert from "node:assert/strict";
import { existsSync, lstatSync, mkdirSync, mkdtempSync, readFileSync, rmSync, symlinkSync, writeFileSync } from "node:fs";
import os from "node:os";
import path from "node:path";
import { test } from "node:test";
import { trimInstance } from "./trim-instance.mjs";

function fixture(t) {
  const root = mkdtempSync(path.join(os.tmpdir(), "trim-instance-"));
  t.after(() => rmSync(root, { recursive: true, force: true }));
  const put = rel => {
    mkdirSync(path.dirname(path.join(root, rel)), { recursive: true });
    writeFileSync(path.join(root, rel), rel);
  };
  mkdirSync(path.join(root, "proc"));
  return { root, put, has: rel => existsSync(path.join(root, rel)), deps: { home: path.join(root, "home"), env: {}, procRoot: path.join(root, "proc") } };
}

const game = "user/SlayTheSpire2";
const seat = `${game}/couch-coop/headless-slots/slot-2/SlayTheSpire2`;
const gone = [
  `${game}/steam/1/modded/profile1/saves/progress.save`, `${game}/vulkan/a.cache`, `${game}/couch-coop/cache/v1/a.bin`,
  `${game}/couch-coop/save-backups/20260101T000000Z/steam/1/x.save`, `${game}/.spirectl-seeded`,
  `${seat}/steam/1/saves/history/1.run`, `${seat}/default/1/prefs.save`
];
const kept = [
  `${game}/steam/1/settings.save`, `${game}/logs/godot.log`, `${game}/couch-coop/lat-probe/host.jsonl`,
  `${game}/couch-coop/render-stream/slot-2/perf.jsonl`, `${seat}/logs/godot.log`
];

test("removes profiles and caches of the host and its seats, keeps the evidence", t => {
  const { root, put, has, deps } = fixture(t);
  [...gone, ...kept, "store/shared.ktx2"].forEach(put);
  mkdirSync(path.join(root, seat, "couch-coop"), { recursive: true });
  symlinkSync(path.join(root, "store"), path.join(root, seat, "couch-coop/cache"));
  symlinkSync(path.join(root, "store"), path.join(root, game, "steam/linked"));
  const result = trimInstance(path.join(root, "user"), deps);
  assert.equal(result.trimmed, true);
  assert.equal(result.profiles, 2);
  assert.ok(result.freedBytes > 0);
  for (const rel of gone) assert.ok(!has(rel), `${rel} is removed`);
  for (const rel of kept) assert.equal(readFileSync(path.join(root, rel), "utf8"), rel);
  assert.ok(has("store/shared.ktx2"), "a linked store is not followed");
  assert.equal(lstatSync(path.join(root, seat, "couch-coop/cache"), { throwIfNoEntry: false }), undefined);
  assert.equal(trimInstance(path.join(root, "user"), deps).trimmed, true, "a second pass is fine");
});

test("refuses the player's own data, however it is reached", t => {
  const { root, put, has, deps } = fixture(t);
  const save = "home/.local/share/SlayTheSpire2/steam/1/progress.save";
  put(save);
  symlinkSync(path.join(root, "home/.local/share"), path.join(root, "alias"));
  mkdirSync(path.join(root, "linked"));
  symlinkSync(path.join(root, "home/.local/share/SlayTheSpire2"), path.join(root, "linked/SlayTheSpire2"));
  for (const dir of ["home/.local/share", "alias", "linked"]) assert.equal(trimInstance(path.join(root, dir), deps).trimmed, false, dir);
  put("xdg/SlayTheSpire2/steam/1/progress.save");
  assert.equal(trimInstance(path.join(root, "xdg"), { ...deps, env: { XDG_DATA_HOME: path.join(root, "xdg") } }).trimmed, false);
  assert.ok(has(save) && has("xdg/SlayTheSpire2/steam/1/progress.save"));
});

test("refuses an instance a process still uses", t => {
  const { root, put, has, deps } = fixture(t);
  gone.forEach(put);
  for (const [file, text] of [["environ", `A=1\0XDG_DATA_HOME=${path.join(root, seat, "..")}\0`], ["cmdline", `game\0--user-dir\0${path.join(root, "user")}\0`]]) {
    mkdirSync(path.join(root, "proc/4242"), { recursive: true });
    writeFileSync(path.join(root, "proc/4242", file), text);
    const result = trimInstance(path.join(root, "user"), deps);
    assert.match(result.reason, /4242/);
    rmSync(path.join(root, "proc/4242"), { recursive: true });
  }
  for (const rel of gone) assert.ok(has(rel));
});

test("refuses a folder that holds no game data", t => {
  const { root, deps } = fixture(t);
  assert.equal(trimInstance(root, deps).trimmed, false);
});
