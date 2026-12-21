// The trace comes from the real browser controller, including its host-frame
// mapping, draw timestamps, hidden reticles and final presentation transforms.
import assert from "node:assert/strict";
import { readFileSync, writeFileSync } from "node:fs";
import { dirname, resolve } from "node:path";
import { pathToFileURL } from "node:url";

const [binary, trace] = process.argv.slice(2);
const pkg = resolve(process.env.COUCHCLIENT_ROOT, "web/core/pkg");
const validator = await import(pathToFileURL(resolve(pkg, "guest_validator.js")));
await validator.default({ module_or_path: readFileSync(resolve(pkg, "guest_validator_bg.wasm")) });
const validate = (name, args) => JSON.parse(validator.call(name, JSON.stringify(args)));
const bytes = readFileSync(binary);
assert.deepEqual(validate("guest_preflight", { module: bytes.toString("hex") }), { ok: true });
const module = await WebAssembly.compile(bytes);
const records = JSON.parse(readFileSync(trace, "utf8"));
assert.ok(Object.keys(records).length >= 11);
for (const name of ["failed drag restores only the fan", "failed play line keeps aiming",
  "failed boundary resumes following", "failed crossing after release"]) {
  assert.ok(records[name]?.length, "missing oracle trace: " + name);
}
const replay = [];
let count = 0, poses = 0;

function encode(draw, call) {
  const { seq, frame, now, objects, events, replies, pictures } = draw;
  const input = Buffer.alloc(32768);
  let offset = 0;
  function row(values, floatStart = Infinity, floatEnd = Infinity) {
    for (const [index, x] of values.entries()) {
      assert.ok(Number.isFinite(x));
      if (index >= floatStart && index < floatEnd) input.writeFloatLE(x, offset);
      else input.writeUInt32LE(x, offset);
      offset += 4;
    }
  }
  row([1, 1, 1, call, seq, frame, now, 1920, 1080, 27, objects.length, events.length, replies.length, pictures.length, 0, 0]);
  const bindings = objects.map(({ id, bits, bounds, pose }) => {
    const reticle = !!(bits & 32);
    row([id, 1, 0, id, reticle ? 0 : 1, id, reticle ? 0 : 15, bits, ...bounds, ...pose, ...pose, 0, 0, 0, 0], 8);
    return { handle: id, generation: 1, parent: 0, root: id, instanceId: String(9007199254740993n + BigInt(id)),
      visual: String(id), itemGeneration: 1, ops: reticle ? 0 : 11 };
  });
  for (const event of events) row(event, 7, 11);
  for (const reply of replies) row(reply);
  for (const picture of pictures) row(picture);
  const current = { viewGeneration: 1, layout: 1, call, sequence: seq, frame, bindings };
  return { input: input.subarray(0, offset), current, bindings };
}

for (const [name, draws] of Object.entries(records)) {
  assert.ok(draws.length);
  const { memory, step } = (await WebAssembly.instantiate(module, {})).exports;
  let call = 0;
  for (const draw of draws) {
    const label = name + " at " + draw.now + " ms";
    const { input, current, bindings } = encode(draw, ++call);
    const args = { input: input.toString("hex"), bindings };
    assert.deepEqual(validate("guest_snapshot", args), { ok: true }, label);
    new Uint8Array(memory.buffer).set(input);
    const length = step(input.length);
    assert.ok(length >= 32 && length <= 8192, label);
    const output = Buffer.from(memory.buffer, 32768, length).toString("hex");
    const result = validate("guest_batch", { ...args, current, output });
    assert.equal(result.ok, true, label + ": " + JSON.stringify(result));
    assert.equal(result.commands.length, draw.expected.length, label + " commands");
    for (const { id, pose, raise } of draw.expected) {
      const command = result.commands.find(c => c.handle === id);
      assert.equal(command?.ops, raise ? 3 : 1, label + " operations " + id);
      // Binary32 affine budget, matching receiver pose admission.
      for (const [i, expected] of pose.entries()) {
        const tolerance = i < 4 ? 0.0001 : 1/64;
        const actual = command.pose[i];
        assert.ok(Math.abs(actual - expected) <= tolerance, label + " holder " + id + " component " + i + ": " + actual + " vs " + expected);
      }
      poses++;
    }
    assert.equal(result.redraw, draw.redraw, label + " redraw");
    replay.push({ name, call, ...args, current, output });
    count++;
  }
  console.log(name, draws.length, "draws");
}
writeFileSync(resolve(dirname(trace), "replay.json"), JSON.stringify(replay));
console.log("Predictor replay:", Object.keys(records).length, "scenarios,", count, "draws,", poses, "poses");

// Transport variations use the same browser evidence. The crossing outcome
// may already be known on the previous call, before the samples are consumed.
function probe(draws, mutate = () => {}) {
  const { memory, step } = new WebAssembly.Instance(module, {}).exports;
  return draws.map((draw, index) => {
    const { input, current, bindings } = encode(draw, index + 1);
    mutate(index, input, current, bindings);
    const args = { input: input.toString("hex"), bindings };
    assert.deepEqual(validate("guest_snapshot", args), { ok: true });
    new Uint8Array(memory.buffer).set(input);
    const length = step(input.length);
    assert.ok(length >= 32 && length <= 8192);
    const output = Buffer.from(memory.buffer, 32768, length).toString("hex");
    const result = validate("guest_batch", { ...args, current, output });
    assert.equal(result.ok, true);
    return result;
  });
}
const held = records["ordered reticle samples held"];
const before = structuredClone(held);
const [last] = before[2].replies.splice(0);
last[5] = before[0].now;
before[0].replies.push(last, [last[0], last[1] + 64, last[2], 2, last[4], last[5]]);
assert.deepEqual(probe(before), probe(held), "an early outcome cannot be lost to a sparse ID collision");

const cancel = structuredClone(held);
cancel[2].events.push([1, 1, 7, 0, 10, 1, 18, 440, 1000, 440, 1000, 0]);
const empty = { ok: true, commands: [], redraw: false };
for (const result of probe(cancel).slice(2)) assert.deepEqual(result, empty, "balanced cancel");
for (const result of probe(held, (i, input, current, bindings) => {
  if (!i) return;
  input.writeUInt32LE(2, 64 + 4);
  bindings[0].generation = 2;
}).slice(1)) assert.deepEqual(result, empty, "generation cannot inherit old movement");
for (const result of probe(held, (i, input, current) => {
  if (!i) return;
  input.writeUInt32LE(2, 8);
  current.layout = 2;
}).slice(1)) assert.deepEqual(result, empty, "layout invalidates old movement");
console.log("Early outcome, cancel, generation and layout checks passed");
