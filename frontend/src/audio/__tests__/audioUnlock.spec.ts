import { describe, expect, it, vi } from "vitest";
import { createAudioUnlock, type AudioContextLike } from "../audioUnlock";
import { FakeContext } from "./fakes";

function rig() {
  const contexts: FakeContext[] = [];
  const createContext = vi.fn(() => {
    const context = new FakeContext();
    contexts.push(context);
    return context as unknown as AudioContextLike;
  });
  const createPrelude = vi.fn(() => ({ play: async () => {}, pause() {}, removeAttribute() {} } as unknown as HTMLAudioElement));
  const unlocker = createAudioUnlock({ createContext, createPrelude });
  return { unlocker, contexts, createContext, createPrelude };
}

describe("audio context rebuild", () => {
  it("requires a successful gesture unlock before rebuilding", async () => {
    const r = rig();
    expect(await r.unlocker.rebuild()).toBeNull();
    expect(r.createContext).not.toHaveBeenCalled();
    r.unlocker.dispose();
  });

  it("closes the old context and resumes a fresh one without a media prelude", async () => {
    const r = rig();
    const old = await r.unlocker.unlock();
    const next = await r.unlocker.rebuild();
    expect(old!.state).toBe("closed");
    expect(next).toBe(r.contexts[1]);
    expect(next!.state).toBe("running");
    expect(r.unlocker.context).toBe(next);
    expect(await r.unlocker.unlock()).toBe(next);
    expect(r.createPrelude).toHaveBeenCalledTimes(1);
    r.unlocker.dispose();
    expect(next!.state).toBe("closed");
  });

  it.each(["throws", "suspended"])("closes a replacement whose resume %s and recovers on a gesture", async failure => {
    const r = rig();
    await r.unlocker.unlock();
    const next = new FakeContext();
    vi.spyOn(next, "resume").mockImplementation(async () => {
      if (failure === "throws") throw new Error("resume denied");
    });
    r.createContext.mockReturnValueOnce(next as unknown as AudioContextLike);
    expect(await r.unlocker.rebuild()).toBeNull();
    expect(next.state).toBe("closed");
    expect(r.unlocker.context).toBeNull();
    expect(await r.unlocker.rebuild()).toBeNull();
    const recovered = await r.unlocker.unlock();
    expect(recovered!.state).toBe("running");
    expect(recovered).not.toBe(next);
    expect(r.createPrelude).toHaveBeenCalledTimes(2);
    r.unlocker.dispose();
  });

  it("returns null after disposal without creating a context", async () => {
    const r = rig();
    await r.unlocker.unlock();
    r.unlocker.dispose();
    expect(await r.unlocker.rebuild()).toBeNull();
    expect(r.createContext).toHaveBeenCalledTimes(1);
  });

  it("shares a pending rebuild with concurrent unlock and rebuild calls", async () => {
    const r = rig();
    await r.unlocker.unlock();
    const next = new FakeContext();
    let finish!: () => void;
    vi.spyOn(next, "resume").mockImplementation(() => new Promise<void>(resolve => {
      finish = () => { next.state = "running"; resolve(); };
    }));
    r.createContext.mockReturnValueOnce(next as unknown as AudioContextLike);
    const rebuilding = r.unlocker.rebuild();
    await Promise.resolve();
    const unlocking = r.unlocker.unlock();
    const duplicate = r.unlocker.rebuild();
    finish();
    expect(await Promise.all([rebuilding, unlocking, duplicate])).toEqual([next, next, next]);
    expect(r.createContext).toHaveBeenCalledTimes(2);
    expect(r.createPrelude).toHaveBeenCalledTimes(1);
    r.unlocker.dispose();
  });

  it("closes a replacement disposed while resume is pending", async () => {
    const r = rig();
    await r.unlocker.unlock();
    const next = new FakeContext();
    let finish!: () => void;
    vi.spyOn(next, "resume").mockImplementation(() => new Promise<void>(resolve => {
      finish = () => { next.state = "running"; resolve(); };
    }));
    r.createContext.mockReturnValueOnce(next as unknown as AudioContextLike);
    const rebuilding = r.unlocker.rebuild();
    await Promise.resolve();
    r.unlocker.dispose(); finish();
    expect(await rebuilding).toBeNull();
    expect(next.state).toBe("closed");
    expect(r.unlocker.context).toBeNull();
  });

  it("does not create a replacement if disposed while the old context closes", async () => {
    const r = rig();
    await r.unlocker.unlock();
    let finish!: () => void;
    vi.spyOn(r.contexts[0], "close").mockImplementation(() => new Promise<void>(resolve => { finish = resolve; }));
    const rebuilding = r.unlocker.rebuild();
    r.unlocker.dispose(); finish();
    expect(await rebuilding).toBeNull();
    expect(r.createContext).toHaveBeenCalledTimes(1);
    expect(r.unlocker.context).toBeNull();
  });

  it("coalesces concurrent initial gesture unlocks", async () => {
    const r = rig();
    const [first, second] = await Promise.all([r.unlocker.unlock(), r.unlocker.unlock()]);
    expect(first).toBe(second);
    expect(first!.state).toBe("running");
    expect(r.createContext).toHaveBeenCalledTimes(1);
    expect(r.createPrelude).toHaveBeenCalledTimes(1);
    r.unlocker.dispose();
  });

  it("rebuilds after an overlapping unlock instead of returning its old context", async () => {
    const r = rig();
    const old = await r.unlocker.unlock();
    const [resumed, first, second] = await Promise.all([
      r.unlocker.unlock(), r.unlocker.rebuild(), r.unlocker.rebuild()
    ]);
    expect(resumed).toBe(old);
    expect(first).not.toBe(old);
    expect(first).toBe(second);
    expect(first!.state).toBe("running");
    expect(old!.state).toBe("closed");
    expect(r.createContext).toHaveBeenCalledTimes(2);
    r.unlocker.dispose();
  });
});
