import { describe, expect, it, vi } from "vitest";
import type { AudioContextLike } from "../audioUnlock";
import type { AudioFrame } from "../audioWire";
import { StreamVoice } from "../streamVoice";
import { FakeContext } from "./fakes";

function frame(blockIndex: number): AudioFrame {
  const dueUs = 1_000_000n + BigInt(Math.round(blockIndex * 512 / 48_000 * 1e6));
  return { kind: 2, lane: 1, streamId: 1, blockIndex, dueUs, sentUs: dueUs,
    flags: 0, frames: 512, pcm: new Int16Array(1024) };
}

describe("stream voice fades", () => {
  it("fades in for 5 ms after a missing block even when jitter does not reanchor", () => {
    const context = new FakeContext(), scheduled = vi.fn();
    const voice = new StreamVoice(context as unknown as AudioContextLike, context.createGain() as unknown as GainNode,
      undefined, scheduled);
    voice.push(frame(0));
    context.currentTime += 2 * 512 / 48_000;
    const gain = context.createGain();
    vi.spyOn(context, "createGain").mockReturnValueOnce(gain);
    const set = vi.spyOn(gain.gain, "setValueAtTime"), ramp = vi.spyOn(gain.gain, "linearRampToValueAtTime");
    voice.push(frame(2));
    const [, decision, start] = scheduled.mock.calls[1];
    expect(decision).toMatchObject({ dropped: 0, reanchored: false });
    expect(set).toHaveBeenCalledExactlyOnceWith(0, start);
    expect(ramp).toHaveBeenCalledExactlyOnceWith(1, start + 0.005);
    voice.stop();
  });

  it("does not fade the first block, contiguous blocks, or the first block after stop", () => {
    const context = new FakeContext();
    const voice = new StreamVoice(context as unknown as AudioContextLike, context.createGain() as unknown as GainNode);
    const gains = [context.createGain(), context.createGain(), context.createGain()];
    const ramps = gains.map(gain => vi.spyOn(gain.gain, "linearRampToValueAtTime"));
    const createGain = vi.spyOn(context, "createGain");
    for (const gain of gains) createGain.mockReturnValueOnce(gain);
    voice.push(frame(4));
    context.currentTime += 512 / 48_000;
    voice.push(frame(5));
    voice.stop();
    voice.push(frame(20));
    for (const ramp of ramps) expect(ramp).not.toHaveBeenCalled();
    expect(createGain).not.toHaveBeenCalled();
    voice.stop();
  });

  it("reports activity only when the first source starts or the last source ends", () => {
    const context = new FakeContext(), activity = vi.fn();
    const voice = new StreamVoice(context as unknown as AudioContextLike, context.createGain() as unknown as GainNode, activity);
    voice.push(frame(0));
    context.currentTime += 512 / 48_000; voice.push(frame(1));
    expect(activity).toHaveBeenCalledTimes(1);
    context.sources[0].onended?.();
    expect(activity).toHaveBeenCalledTimes(1);
    context.sources[1].onended?.();
    expect(activity).toHaveBeenCalledTimes(2);
    context.sources[1].onended?.(); voice.stop();
    expect(activity).toHaveBeenCalledTimes(2);
    voice.push(frame(2));
    expect(activity).toHaveBeenCalledTimes(3);
    voice.stop(); voice.stop();
    expect(activity).toHaveBeenCalledTimes(4);
  });

  it("reports stop once even when source end events arrive later", () => {
    const context = new FakeContext(), activity = vi.fn();
    const voice = new StreamVoice(context as unknown as AudioContextLike, context.createGain() as unknown as GainNode, activity);
    voice.push(frame(0));
    context.currentTime += 512 / 48_000; voice.push(frame(1));
    for (const source of context.sources) vi.spyOn(source, "stop").mockImplementation(() => {});
    voice.stop();
    expect(voice.activeCount()).toBe(0); expect(activity).toHaveBeenCalledTimes(2);
    for (const source of context.sources) source.onended?.();
    expect(activity).toHaveBeenCalledTimes(2);
  });
});
