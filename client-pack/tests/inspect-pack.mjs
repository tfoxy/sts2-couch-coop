import assert from "node:assert/strict";
import fs from "node:fs";
import path from "node:path";
import { pathToFileURL } from "node:url";

// The PCK directory reader ships with the Couch Client checkout, beside the signing tool.
const helper = path.resolve(process.argv[3], "scripts/lib/godot-pck.ts");
const { listPck, pckEntryBytes } = await import(pathToFileURL(helper).href);
const bytes = fs.readFileSync(process.argv[2]);
const listing = listPck(bytes);
const prefix = "packs/couch-seat/";
const classCache = ".godot/global_script_class_cache.cfg";
const metadata = new Set(["project.binary", classCache, ".godot/uid_cache.bin"]);
for (const entry of listing.files) {
  const name = entry.path.replace(/^res:\/\//, "");
  assert(!name.includes("\\") && name.split("/").every(segment => segment && segment !== "." && segment !== ".."), name);
  assert(name.startsWith(prefix) || name.startsWith(".godot/exported/") ||
    /^\.godot\/imported\/[^/]+$/.test(name) || metadata.has(name), name);
  assert(!name.split("/").includes("receiver"), name);
  assert(!/\.(so|dll|dylib|wasm|dex|jar|apk|aar|gdextension)$/i.test(name), name);
  assert(!/(^|\/)extension_list\.cfg$/i.test(name), name);
  const content = Buffer.from(pckEntryBytes(bytes, listing, entry));
  const magic = content.subarray(0, 4);
  assert(!["7f454c46", "0061736d"].includes(magic.toString("hex")), entry.path);
  assert(!magic.subarray(0, 2).equals(Buffer.from("MZ")), entry.path);
  if (name.endsWith(".gd")) {
    assert(!/^\s*class_name\b/m.test(content.toString("utf8")), name);
  } else if (name === classCache) {
    assert(!content.includes("res://packs/"), name);
  }
}
assert(listing.files.some(file => file.path === prefix + "entry.tscn.remap"));
assert(listing.files.some(file => file.path === prefix + "entry.gd"));
assert(listing.files.some(file => file.path === prefix + "control_client.gd"));
assert(listing.files.some(file => file.path === prefix + "seatSettings.json"));
console.log(JSON.stringify(listing, null, 2));
