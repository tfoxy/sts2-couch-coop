// Run from frontend: npx tsx src/audio/__tests__/benchLanePush.ts
// Measures socket dispatch, decode, lane scheduling and source retirement with WebAudio fakes.
import { strict as assert } from "node:assert";
import { performance } from "node:perf_hooks";
import { createMainAudioEngine } from "../mainEngine";
import type { AudioContextLike } from "../audioUnlock";
import { FakeContext, FakeSocket, Gain } from "./fakes";

const blocks = 20_000, samples = 9, blockSeconds = 512 / 48_000;
class Context extends FakeContext {
  gainCount = 0;
  override createGain(): Gain { this.gainCount++; return new Gain(); }
}

for (const diagnostics of [false, true]) {
  const context = new Context(), sockets: FakeSocket[] = [];
  context.state = "running";
  const Ctor = class extends FakeSocket {
    constructor(url: string) { super(url); sockets.push(this); }
  } as unknown as typeof WebSocket;
  const engine = createMainAudioEngine({ context: context as unknown as AudioContextLike,
    seatUrl: "ws://host/ws?seat=R&lane=audio", renderUrl: "ws://host/audio", indexUrl: "/audio/takes",
    WebSocketCtor: Ctor, fetcher: () => new Promise<Response>(() => {}),
    onDiagnostic: diagnostics ? () => {} : undefined });
  engine.start();
  for (const socket of sockets) socket.emit("open");
  sockets[0].emit("message", JSON.stringify({ kind: "volumes", snapshot: true, master: 1,
    sfx: 1, bgm: 1, ambience: 1, godotMasterDb: 0, godotSfxDb: 0 }));
  const frame = new ArrayBuffer(36 + 512 * 4), header = new DataView(frame);
  header.setUint32(0, 0x55414343, true); header.setUint8(4, 1); header.setUint8(5, 2);
  header.setUint8(7, 1); header.setUint16(16, 512, true);
  for (let i = 0; i < 1024; i++) header.setInt16(36 + i * 2, i % 2 ? -16384 : 16384, true);
  let index = 0, checksum = 0;
  const run = (): number => {
    const start = performance.now();
    for (let i = 0; i < blocks; i++, index++) {
      context.currentTime = 12 + index * blockSeconds;
      header.setUint32(12, index, true);
      header.setBigUint64(20, BigInt(Math.round(index * blockSeconds * 1e6)), true);
      sockets[1].emit("message", frame);
      const source = context.sources.at(-1)!;
      assert.equal(source.buffer?.length, 512);
      checksum += source.buffer!.getChannelData(0)[0];
      if (context.sources.length > 7) context.sources.shift()!.onended?.();
    }
    return (performance.now() - start) * 1000 / blocks;
  };
  for (let i = 0; i < 5; i++) run();
  const gainStart = context.gainCount;
  const us = Array.from({ length: samples }, run).sort((a, b) => a - b);
  assert.equal(checksum, blocks * (5 + samples) * .5);
  console.log(JSON.stringify({ diagnostics, blocksPerSample: blocks, samples,
    medianUsPerBlock: us[Math.floor(samples / 2)], minUsPerBlock: us[0], maxUsPerBlock: us.at(-1),
    gainsPerBlock: (context.gainCount - gainStart) / (blocks * samples), checksum }));
  engine.dispose();
}
