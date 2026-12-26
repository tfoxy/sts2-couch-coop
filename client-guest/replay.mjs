// The trace comes from the real browser controller, including its host-frame
// mapping, draw timestamps, hidden reticles and final presentation transforms.
import assert from "node:assert/strict";
import { createHash } from "node:crypto";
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
  const layout = draw.layout ?? 1;
  row([1, 1, layout, call, seq, frame, now, 1920, 1080, 27, objects.length, events.length, replies.length, pictures.length, 0, 0]);
  const bindings = objects.map(({ id, bits, bounds, pose, lift = 0, generation = 1, flags = 15 }) => {
    const reticle = !!(bits & 32);
    row([id, generation, 0, id, reticle ? 0 : 1, id, reticle ? 0 : flags, bits, ...bounds, ...pose, ...pose, 0, 0, 0, lift], 8);
    return { handle: id, generation, parent: 0, root: id, instanceId: String(9007199254740993n + BigInt(id)),
      visual: String(id), itemGeneration: 1, ops: reticle ? 0 : 11 };
  });
  for (const event of events) row(event, 7, 11);
  for (const reply of replies) row(reply);
  for (const picture of pictures) row(picture);
  const current = { viewGeneration: 1, layout, call, sequence: seq, frame, bindings };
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

// One instance, checked like the shell checks it.
function guest() {
  const { memory, step } = new WebAssembly.Instance(module, {}).exports;
  return (draw, call, mutate = () => {}) => {
    const { input, current, bindings } = encode(draw, call);
    mutate(input, current, bindings);
    const args = { input: input.toString("hex"), bindings };
    assert.deepEqual(validate("guest_snapshot", args), { ok: true });
    new Uint8Array(memory.buffer).set(input);
    const length = step(input.length);
    assert.ok(length >= 32 && length <= 8192);
    const output = Buffer.from(memory.buffer, 32768, length).toString("hex");
    const result = validate("guest_batch", { ...args, current, output });
    assert.equal(result.ok, true);
    return { result, output };
  };
}

// Transport variations use the same browser evidence. The crossing outcome
// may already be known on the previous call, before the samples are consumed.
function probe(draws, mutate = () => {}) {
  const run = guest();
  return draws.map((draw, index) => run(draw, index + 1, (...args) => mutate(index, ...args)).result);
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

// A client that does not follow the host's gestures passes the row's own lift through.
// The digest is of the raw output bytes, in trace order, of the predictor before it knew the
// drag lift (3070b124) over these traces with that lift. It changes only with the recorded
// traces, or when the output for such a client is meant to change.
const olderOutputs = createHash("sha256");
for (const [name, draws] of Object.entries(records)) {
  const bytesOf = rows => {
    const run = guest();
    return rows.map((draw, index) => run(draw, index + 1).output);
  };
  const older = draws.map(draw => ({ ...draw, objects: draw.objects.map(o => o.bits & 32 ? o : { ...o, lift: -119 }) }));
  const outputs = bytesOf(older);
  assert.deepEqual(outputs, bytesOf(draws), "the row's own lift is no drag lift: " + name);
  for (const output of outputs) olderOutputs.update(Buffer.from(output, "hex"));
}
assert.equal(olderOutputs.digest("hex"), "4bd9183132dc83e8f50d1817164b3695b2630445257f8cb17bde53ef527f3136",
  "output for a client without the lift changed");

// The drag lift. The recorded traces come from a controller without one, so
// these drive one card by hand. The play line of a press at y 1000 is 900.
const SINGLE = 1, FAN = 2, ROOT = 4, ARROW = 8;
function drag({ lift = -300, bits = ROOT, mouse = false } = {}) {
  const run = guest();
  const card = { id: 1, bits, bounds: [0, 0, 120, 180], pose: [1, 0, 0, 1, 200, 1000], lift };
  let call = 0, now = 0, seq = 1, frame = 1, layout = 1, gesture = 0, request = 0, x = 200, y = 1000, dragging = false;
  let events = [], replies = [], grab = [x, y];
  function edge(kind, flags = dragging ? 8 : 0) {
    const sent = { kind, request: kind === 1 ? 0 : ++request };
    // A down keeps the place of the grab as its mapped point; a drag maps to the finger.
    const [mappedX, mappedY] = kind === 1 ? grab : [x, y];
    events.push([gesture, 1, kind, sent.request, card.id, card.generation ?? 1, now, x, y, mappedX, mappedY,
      flags | +mouse]);
    return sent;
  }
  const move = (px, py) => {
    x = px; y = py;
    const kind = dragging ? 5 : 4;
    dragging = true;
    return edge(kind);
  };
  return {
    card, move,
    press(px = 200, py = 1000) {
      x = px; y = py; grab = [x, y]; gesture++; dragging = false;
      edge(1);
      edge(3);
    },
    release: () => edge(6),
    cancel: () => edge(7),
    reply(sent, outcome = 1) { replies.push([gesture, sent.request, sent.kind, outcome, frame, now]); },
    // A new layout under the same gesture, mostly because the host took the card. What was
    // queued is lost. The client sends a dragging down at its last point, then a new start.
    rebind(px, py, { sameRow = false } = {}) {
      layout++; events = []; replies = [];
      if (!sameRow) { card.generation = 2; card.flags = 1; }
      dragging = true; edge(1);
      dragging = false; move(px, py);
    },
    draw(ms = 16, picture) {
      now += ms;
      const pictures = [];
      if (picture !== undefined) {
        card.bits = picture;
        pictures.push([++seq, ++frame, card.id, card.generation ?? 1, 0, picture]);
      }
      const { result } = run({
        layout, seq, frame, now, objects: [card], events: events.splice(0), replies: replies.splice(0), pictures
      }, ++call);
      const command = result.commands.find(c => c.handle === card.id);
      return { pose: command ? command.pose.slice(4) : null, redraw: result.redraw, ops: command?.ops };
    }
  };
}
function at(shown, x, y, label) {
  assert.ok(shown.pose, label + ": no pose");
  assert.ok(Math.abs(shown.pose[0] - x) <= 1 / 64 && Math.abs(shown.pose[1] - y) <= 1 / 64,
    label + ": " + shown.pose + " vs " + [x, y]);
}
// Wait for the host, then blend: the picture stays put until both.
function settle(t, sent, from, to, label) {
  at(t.draw(), ...from, label + " holds for the host");
  t.reply(sent);
  at(t.draw(16, t.card.bits), ...from, label + " starts where it was");
  at(t.draw(30), (from[0] + to[0]) / 2, (from[1] + to[1]) / 2, label + " blends");
  const last = t.draw(30);
  at(last, ...to, label + " arrives");
  assert.equal(last.redraw, false, label + " comes to rest");
}
// A card that goes home gets steadily nearer and then belongs to the host.
function goesHome(t, shown, label, picture) {
  const [homeX, homeY] = t.card.pose.slice(4);
  let gap = Math.hypot(shown.pose[0] - homeX, shown.pose[1] - homeY);
  let next = t.draw(16, picture);
  for (let i = 0; next.pose && i < 60; i++, next = t.draw()) {
    const left = Math.hypot(next.pose[0] - homeX, next.pose[1] - homeY);
    assert.ok(left <= gap + 1 / 64, label + ": " + next.pose);
    gap = left;
  }
  assert.equal(next.pose, null, label + " ends with the host");
}

{ // An untargeted card: lifted from the start, and after the line only above it.
  const t = drag();
  t.press();
  t.move(220, 1000);
  at(t.draw(), 220, 700, "lifted from the start");
  t.move(230, 950);
  at(t.draw(), 230, 650, "lifted below a line not yet crossed");
  settle(t, t.move(240, 850), [230, 650], [240, 550], "first crossing up");
  settle(t, t.move(250, 960), [240, 550], [250, 960], "down across the line");
  t.move(255, 970);
  at(t.draw(), 255, 970, "no lift below a crossed line");
  t.card.lift = -200;
  const unchanged = t.draw();
  at(unchanged, 255, 970, "a new lift does not move a dropped card");
  assert.equal(unchanged.redraw, false);
  t.card.lift = -300;
  settle(t, t.move(260, 850), [255, 970], [260, 550], "up across the line again");
}
{ // Both crossings can come before the first draw.
  const t = drag();
  t.press();
  t.move(220, 850);
  t.move(230, 950);
  at(t.draw(), 230, 950, "a crossing before the first draw is remembered");
}
{ // A targeted card aims from its lifted place, and has no lift while it aims.
  const t = drag({ bits: SINGLE | ROOT });
  t.press();
  t.move(220, 1000);
  at(t.draw(), 220, 700, "a targeted card is lifted from the start");
  t.move(230, 850);
  at(t.draw(0), 220, 700, "aiming starts where the card was");
  const part = 1 - Math.exp(-1);
  at(t.draw(134), 220 + (960 - 220) * part, 700 + (921.75 - 700) * part, "aiming");
  t.move(240, 950);
  t.draw(16);
  t.draw(30);
  at(t.draw(30), 240, 950, "back below the line without the lift");
  t.move(240, 850);
  at(t.draw(0), 240, 950, "aiming again");
  // The arrow is up: going low again neither follows nor lifts.
  t.draw(16, SINGLE | ROOT | ARROW);
  const before = t.draw().pose;
  t.move(250, 990);
  const after = t.draw().pose;
  assert.ok(after[0] > before[0] && after[1] < before[1] && after[1] > 921.75, "the arrow keeps the card aiming: " + after);
}
{ // An arrow before the line: the card goes home, and the finger cannot lift it again.
  const t = drag({ bits: SINGLE | ROOT });
  t.press();
  t.move(220, 1000);
  at(t.draw(), 220, 700, "lifted until the arrow");
  const shown = t.draw(16, SINGLE | ROOT | ARROW);
  at(shown, 220, 700, "the arrow does not make the card jump");
  t.move(220, 950);
  goesHome(t, shown, "arrow shown");
}
{ // Dropped low: pinned without the lift, then home.
  const t = drag();
  t.press();
  t.move(220, 1000);
  t.draw();
  settle(t, t.move(240, 850), [220, 700], [240, 550], "drop, up");
  settle(t, t.move(260, 960), [240, 550], [260, 960], "drop, down");
  const release = t.release();
  const pinned = t.draw();
  at(pinned, 260, 960, "low release");
  t.reply(release);
  goesHome(t, pinned, "return of a low drop", FAN);
}
{ // A refused release returns from the lifted place; nothing on the way lifts again.
  const t = drag();
  t.press();
  t.move(220, 1000);
  t.draw();
  const release = t.release();
  const pinned = t.draw();
  at(pinned, 220, 700, "lifted release");
  t.card.lift = -500;
  at(t.draw(), 220, 700, "a new lift does not move a released card");
  t.reply(release, 2);
  goesHome(t, pinned, "return of a refused release");
}
{
  const t = drag();
  t.press();
  t.move(220, 1000);
  at(t.draw(), 220, 700, "lifted before the cancel");
  t.cancel();
  assert.equal(t.draw().pose, null, "cancel");
}
{ // Grabbed again before it returned: the card keeps its place under the finger.
  const t = drag();
  t.press();
  t.move(220, 1000);
  t.draw();
  t.release();
  at(t.draw(), 220, 700, "released");
  t.press(230, 1000);
  t.move(250, 990);
  at(t.draw(), 240, 690, "a re-grab adds no lift");
}
// The host lifts only for touch, and only for a client that follows its gestures.
for (const [name, options] of [["mouse", { mouse: true }], ["no lift", { lift: 0 }], ["older client", { lift: -119 }]]) {
  const t = drag(options);
  t.press();
  t.move(220, 1000);
  at(t.draw(), 220, 1000, name);
  settle(t, t.move(240, 850), [220, 1000], [240, 850], name);
}
{ // The lift can change between two gestures.
  const t = drag();
  t.press();
  t.move(220, 1000);
  at(t.draw(), 220, 700, "first gesture");
  t.cancel();
  t.draw();
  t.card.lift = -200;
  t.press();
  t.move(220, 1000);
  const shown = t.draw();
  at(shown, 220, 800, "second gesture");
  assert.equal(shown.redraw, false, "a new gesture has nothing to blend");
}
{ // The lift changes while the finger rests: no reply to wait for.
  const t = drag();
  t.press();
  t.move(220, 1000);
  at(t.draw(), 220, 700, "before the change");
  t.card.lift = -120;
  const first = t.draw();
  at(first, 220, 700, "no jump");
  assert.equal(first.redraw, true);
  at(t.draw(30), 220, 790, "blends at once");
  t.card.lift = -300;
  at(t.draw(), 220, 790, "no jump in a blend");
  t.draw(30);
  const last = t.draw(30);
  at(last, 220, 700, "arrives");
  assert.equal(last.redraw, false, "no endless hold");
  t.card.lift = 0;
  t.draw();
  t.draw(30);
  at(t.draw(30), 220, 1000, "the lift can go away");
}
{ // The lift changes along with a move: wait for the host, as for a crossing.
  const t = drag();
  t.press();
  t.move(220, 1000);
  t.draw();
  t.card.lift = -120;
  settle(t, t.move(230, 990), [220, 700], [230, 870], "new lift with a move");
}
{ // The host took the card: its held row keeps the lift.
  const t = drag();
  t.press();
  t.move(220, 1000);
  t.draw();
  t.rebind(230, 990);
  at(t.draw(), 230, 690, "held row");
  t.move(240, 980);
  at(t.draw(), 240, 680, "held row follows");
}
// A new layout does not undo what the gesture already did. No reply is sent.
for (const [name, fingers, sameRow] of [
  ["a crossing before the handoff", [850], false],
  ["across the line and back before the handoff", [850, 950], false],
  ["a handoff of the same row", [850, 950], true]
]) {
  const t = drag();
  t.press();
  t.move(220, 1000);
  t.draw();
  for (const y of fingers) { t.move(230, y); t.draw(); }
  t.rebind(240, 960, { sameRow });
  at(t.draw(), 240, 960, name);
  t.move(250, 970);
  at(t.draw(), 250, 970, name + ", next move");
}
{ // The crossing sample was sent and then discarded: only the dragging down shows it.
  const t = drag();
  t.press();
  t.move(220, 1000);
  t.draw();
  t.move(230, 850);
  t.rebind(240, 960);
  at(t.draw(), 240, 960, "a discarded crossing");
  t.move(250, 970);
  at(t.draw(), 250, 970, "a discarded crossing, next move");
}
{ // Never across the line: the new layout keeps the lift.
  const t = drag();
  t.press();
  t.move(220, 1000);
  t.draw();
  t.move(230, 980);
  t.draw();
  t.rebind(240, 970);
  at(t.draw(), 240, 670, "handoff without a crossing");
  t.move(250, 960);
  at(t.draw(), 250, 660, "handoff without a crossing, next move");
}
{ // The next gesture starts with nothing crossed.
  const t = drag();
  t.press();
  t.move(220, 1000);
  t.draw();
  t.move(230, 850);
  t.draw();
  t.cancel();
  t.draw();
  t.press(200, 1000);
  t.move(220, 960);
  at(t.draw(), 220, 660, "a fresh gesture is lifted again");
}
// An arrow on the held row is the only evidence while the client records no picture.
for (const lift of [-300, -119]) {
  const t = drag({ lift, bits: SINGLE | ROOT });
  t.press();
  t.move(220, 1000);
  t.draw();
  t.move(230, 850);
  t.draw();
  t.card.bits = SINGLE | ROOT | ARROW;
  t.rebind(240, 840);
  const first = t.draw();
  at(first, 240, 840, "arrow on the held row, lift " + lift);
  t.move(250, 830);
  const next = t.draw();
  at(next, 250, 830, "arrow on the held row, next move, lift " + lift);
  // The row's arrow only ends the lift: the card stays raised until a picture reports it.
  assert.deepEqual([first.ops, next.ops], [3, 3]);
  assert.equal(t.draw(16, SINGLE | ROOT | ARROW).ops, 1, "the reported arrow, lift " + lift);
}
{ // An arrow seen once stays seen, also when it left the row before the new layout.
  const t = drag({ bits: SINGLE | ROOT });
  t.press();
  t.move(220, 1000);
  t.draw();
  t.draw(16, SINGLE | ROOT | ARROW);
  t.card.bits = SINGLE | ROOT;
  t.rebind(230, 960);
  at(t.draw(), 230, 960, "arrow seen before the handoff");
  t.move(240, 970);
  at(t.draw(), 240, 970, "arrow seen before the handoff, next move");
}
{ // The row's arrow comes under a lifted card with no move: blend, do not jump.
  const t = drag();
  t.press();
  t.move(220, 1000);
  at(t.draw(), 220, 700, "lifted before the row's arrow");
  t.card.bits = ROOT | ARROW;
  at(t.draw(), 220, 700, "the row's arrow does not make the card jump");
  t.draw(30);
  at(t.draw(30), 220, 1000, "the row's arrow ends the lift");
}
{ // A row that shows an arrow before any drag does not count.
  const t = drag({ bits: SINGLE | ROOT | ARROW });
  t.press();
  t.draw();
  t.draw();
  t.card.bits = SINGLE | ROOT;
  t.move(220, 1000);
  at(t.draw(), 220, 700, "an arrow before the drag");
}
{ // A re-grab has no lift in a new layout either.
  const t = drag();
  t.press();
  t.move(220, 1000);
  t.draw();
  t.release();
  t.draw();
  t.press(230, 1000);
  t.move(250, 990);
  at(t.draw(), 240, 690, "re-grabbed");
  t.rebind(260, 985, { sameRow: true });
  at(t.draw(), 260, 985, "a re-grab after a new layout");
  t.move(270, 980);
  at(t.draw(), 270, 980, "a re-grab after a new layout, next move");
}
console.log("Drag lift checks passed");
