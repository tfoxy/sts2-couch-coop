#!/usr/bin/env node

import { spawnSync } from "node:child_process";
import { mkdirSync, mkdtempSync, readFileSync, rmSync, writeFileSync } from "node:fs";
import { join, resolve } from "node:path";
import { parseArgs } from "node:util";

const help = `Usage: node scripts/render-stream-dump.mjs --rec <file> --out <dir>
       [--seqs a,b|all] [--rs-core-check <bin>]

Writes item-meta.json and seq-<n>.json into <dir>. Use a fresh directory for each dump.
--seqs defaults to all transactions. Live snapshots may omit the end record.
--rs-core-check defaults to RS_CORE_CHECK or rs-core-check on PATH.
Use a decoder built for the recording's protocol version.
A recording that restarts at a later full transaction after a resync needs a
client-snapshot decoder mode, which is unavailable. Reload the page before recording.`;

function run(bin, args) {
  const result = spawnSync(bin, args, { encoding: "utf8" });
  if (result.error) throw new Error(`Could not run ${bin}: ${result.error.message}`);
  return result;
}

function requireSuccess(result, command) {
  if (result.status === 0) return;
  const detail = result.stderr.trim() || result.stdout.trim() || result.signal || `exit ${result.status}`;
  throw new Error(`rs-core-check ${command}: ${detail}`);
}

function allSequences(bin, rec, out) {
  const temp = mkdtempSync(join(out, ".sequences-"));
  try {
    const inputs = join(temp, "inputs.json");
    writeFileSync(inputs, JSON.stringify({
      schema: "render-stream-gate7-bench-inputs/1",
      inputs: [{ name: "recording", recording: rec }]
    }));
    // The decoder's record index lists the actual sequence numbers for state-dump.
    const result = run(bin, ["diff", "--inputs", inputs, "--out", temp]);
    if (result.stderr || (result.status !== 0 && result.status !== 1)) requireSuccess(result, "diff");
    const records = readFileSync(join(temp, "recording.jsonl"), "utf8").trim().split("\n").map((line) => JSON.parse(line));
    const last = records.at(-1);
    if (result.status !== 1 || !last?.error?.startsWith("recording-incomplete:")) requireSuccess(result, "diff");
    return records.filter((record) => record.type === "transaction").map((record) => String(record.seq));
  } finally {
    rmSync(temp, { recursive: true, force: true });
  }
}

function main() {
  const { values } = parseArgs({
    options: {
      help: { type: "boolean", short: "h" },
      rec: { type: "string" },
      out: { type: "string" },
      seqs: { type: "string", default: "all" },
      "rs-core-check": { type: "string" }
    }
  });
  if (values.help) {
    console.log(help);
    return;
  }
  if (!values.rec || !values.out) throw new Error("Pass --rec and --out, or use --help.");
  const requested = values.seqs === "all" ? null : [...new Set(values.seqs.split(",").map((seq) => seq.trim()))];
  if (requested?.some((seq) => !/^[1-9]\d*$/.test(seq) || !Number.isSafeInteger(Number(seq)))) {
    throw new Error("--seqs must be all or a comma-separated list of positive transaction numbers.");
  }
  const bin = values["rs-core-check"] ?? (process.env.RS_CORE_CHECK || "rs-core-check");
  const rec = resolve(values.rec);
  const out = resolve(values.out);
  mkdirSync(out, { recursive: true });

  const metaFile = join(out, "item-meta.json");
  const result = run(bin, ["validate", rec, "--item-meta-dump", metaFile]);
  const verdictPrefix = `${rec}\t`;
  const validationError = result.status === 1 && result.stderr === "" && result.stdout.startsWith(verdictPrefix)
    ? result.stdout.slice(verdictPrefix.length) : "";
  if (/^seq-gap\t[^\n]*\bseq (?:[2-9]|[1-9]\d+), expected 1\s*$/.test(validationError)) {
    throw new Error("The recording restarts at a later full transaction after a resync. The decoder has no client-snapshot mode yet. Reload the page before recording.");
  }
  const liveSnapshot = validationError.startsWith("recording-incomplete\t");
  if (!liveSnapshot) requireSuccess(result, "validate");
  const meta = JSON.parse(readFileSync(metaFile, "utf8"));
  const seqs = requested ?? allSequences(bin, rec, out);

  let states = 0;
  // Bound the size of the single comma-separated argument passed to the decoder.
  const batchSize = 4096;
  for (let start = 0; start < seqs.length; start += batchSize) {
    const batch = seqs.slice(start, start + batchSize);
    const result = run(bin, ["state-dump", rec, "--seqs", batch.join(","), "--out", out]);
    requireSuccess(result, "state-dump");
    const match = /^state-dump: (\d+) states\s*$/.exec(result.stdout);
    if (!match) throw new Error("rs-core-check state-dump did not report a state count.");
    states += Number(match[1]);
  }
  if (requested && states !== requested.length) {
    const available = new Set(allSequences(bin, rec, out));
    const missing = requested.filter((seq) => !available.has(seq));
    if (missing.length) throw new Error(`Missing state for requested sequences ${missing.join(", ")}.`);
    throw new Error(`The decoder wrote ${states} states for ${requested.length} requested sequences.`);
  }
  if (liveSnapshot) console.log("Live snapshot without an end record.");
  console.log(`Item metadata: ${Object.keys(meta.rows).length} current rows, ${Object.keys(meta.seen).length} seen rows, ${meta.full_records} full and ${meta.delta_records} delta records.`);
  console.log(`States: ${states} written for ${seqs.length} requested sequences in ${out}`);
}

try {
  main();
} catch (error) {
  console.error(`render-stream-dump: ${error.message}`);
  process.exitCode = 1;
}
