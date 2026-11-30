import { mount, type VueWrapper } from "@vue/test-utils";
import { nextTick } from "vue";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";

import MirrorView from "@/mirror/MirrorView.vue";
import { __resetConfirmTapForTest } from "@/mirror/confirmTap";
import { mirrorSettings } from "@/mirror/mirrorSettings";
import { __setStageBackendForTest, requestedStageBackend, type StageBackend } from "@/mirror/rendererFactory";
import { createMirrorState } from "@/mirror/sceneTree";

let wrapper: VueWrapper | null = null;
let fetchScene: ReturnType<typeof vi.fn>;
let previousBackend: StageBackend;
let previousSettings: Pick<typeof mirrorSettings, "confirmTap" | "shaderMode" | "particleMode" | "keyboard">;

beforeEach(() => {
  __resetConfirmTapForTest();
  previousBackend = requestedStageBackend();
  previousSettings = { confirmTap: mirrorSettings.confirmTap, shaderMode: mirrorSettings.shaderMode,
    particleMode: mirrorSettings.particleMode, keyboard: mirrorSettings.keyboard };
  __setStageBackendForTest("dom");
  Object.assign(mirrorSettings, { confirmTap: true, shaderMode: "off", particleMode: "off", keyboard: true });
  vi.stubGlobal("ResizeObserver", class {
    observe(): void {} unobserve(): void {} disconnect(): void {}
  });
  vi.stubGlobal("requestAnimationFrame", vi.fn(() => 1));
  vi.stubGlobal("cancelAnimationFrame", vi.fn());
  // Leave art pending so the test only observes when the scene request starts.
  fetchScene = vi.fn(() => new Promise<Response>(() => {}));
  vi.stubGlobal("fetch", fetchScene);
});

afterEach(() => {
  wrapper?.unmount();
  wrapper = null;
  __resetConfirmTapForTest();
  __setStageBackendForTest(previousBackend);
  Object.assign(mirrorSettings, previousSettings);
  vi.unstubAllGlobals();
});

function mountView(props: Record<string, unknown> = {}): void {
  wrapper = mount(MirrorView, { props: { state: createMirrorState(), revision: 1, sendInput: vi.fn(), ...props } });
}

function expectConfirmFetch(): void {
  expect(fetchScene).toHaveBeenCalledTimes(1);
  expect(decodeURIComponent(String(fetchScene.mock.calls[0]?.[0])))
    .toContain("/res/scenes/ui/confirm_button.tscn");
}

describe("MirrorView confirm art priming", () => {
  it("primes at input attachment in node-geometry-only mode", () => {
    const sendInput = vi.fn();
    mountView({ sendInput });
    expectConfirmFetch();
    window.dispatchEvent(new KeyboardEvent("keydown", { code: "KeyM" }));
    expect(sendInput).toHaveBeenCalled();
  });

  it("primes when confirm tap is enabled later in node-geometry-only mode", async () => {
    mirrorSettings.confirmTap = false;
    mountView();
    expect(fetchScene).not.toHaveBeenCalled();
    mirrorSettings.confirmTap = true;
    await nextTick();
    expectConfirmFetch();
  });

  it("defers both prime paths for a stream and primes when returning to the mirror", async () => {
    const sendInput = vi.fn();
    mountView({ deferConfirmSprites: true, sendInput });
    expect(fetchScene).not.toHaveBeenCalled();
    window.dispatchEvent(new KeyboardEvent("keydown", { code: "KeyM" }));
    expect(sendInput).toHaveBeenCalled();
    mirrorSettings.confirmTap = false;
    await nextTick();
    mirrorSettings.confirmTap = true;
    await nextTick();
    expect(fetchScene).not.toHaveBeenCalled();
    await wrapper!.setProps({ deferConfirmSprites: false });
    expectConfirmFetch();
  });

  it("does not prime for a receive-only mirror when deferral ends", async () => {
    mountView({ sendInput: undefined, deferConfirmSprites: true });
    await wrapper!.setProps({ deferConfirmSprites: false });
    mirrorSettings.confirmTap = false;
    await nextTick();
    mirrorSettings.confirmTap = true;
    await nextTick();
    expect(fetchScene).not.toHaveBeenCalled();
  });
});
