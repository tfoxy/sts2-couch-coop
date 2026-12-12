import { computed, isReactive } from "vue";
import { describe, expect, it } from "vitest";

import { IMPLEMENTED_RUST_TEXT_METHODS } from "@/mirror/renderer/stage/textMethods";

import type { GpuInfo } from "@godot-scene-web/html";

import { resolveRenderQuality, type RenderQuality, type RenderQualityTier } from "@/render/quality";
import {
  clearStoredMirrorSettings,
  createMirrorSettings,
  DEFAULT_PARTICLE_MODE,
  DEFAULT_QUALITY_CHOICE,
  DEFAULT_REFRESH_RATE,
  DEFAULT_SHADER_MODE,
  effectiveMirrorRenderSettings,
  hasStoredMirrorSetting,
  MIRROR_SETTINGS_STORAGE_KEY,
  NEVER_PERSISTED_SETTING_KEYS,
  persistMirrorSetting,
  PERSISTED_SETTING_KEYS,
  readStoredMirrorSettings,
  REFRESH_RATE_MAX,
  REFRESH_RATE_MIN,
  SERVER_SETTING_KEYS,
  STREAM_SHADER_MODES,
  STREAM_PACING_MODES,
  serverSettingsPayload,
  staticBgWireValue,
  TEXT_METHODS,
  parseTextMethod,
  type MirrorSettings,
  type MirrorSettingsStorage
} from "@/mirror/mirrorSettings";

// A full RenderQuality fixture — only the tier + the two enable flags matter now (the tier's ONLY contribution to
// the seed is the hard-off floor; everything else is a shared product default), the rest is filler.
function quality(overrides: Partial<RenderQuality> = {}): RenderQuality {
  const tier: RenderQualityTier = "high";
  return {
    tier,
    shadersEnabled: true,
    shadersStatic: false,
    particlesEnabled: true,
    spineClipsEnabled: true,
    spineClipFps: 0,
    renderScale: 1,
    shaderFps: 30,
    particleFps: 30,
    maxTextureDim: 4096,
    maxTrailPoints: 0,
    staticShaderScale: 1,
    staticParticleScale: 1,
    ios: false,
    source: "default",
    ...overrides
  };
}

// A RAM-backed MirrorSettingsStorage (the injectable seam) — these tests never touch the real localStorage, so a
// suite that runs in any order can't leak a saved preference into an unrelated spec.
function fakeStorage(seed?: Record<string, unknown>): MirrorSettingsStorage & { raw(): string | null } {
  let value: string | null = seed === undefined ? null : JSON.stringify(seed);
  return {
    getItem: (key) => (key === MIRROR_SETTINGS_STORAGE_KEY ? value : null),
    setItem: (key, next) => {
      if (key === MIRROR_SETTINGS_STORAGE_KEY) {
        value = next;
      }
    },
    removeItem: (key) => {
      if (key === MIRROR_SETTINGS_STORAGE_KEY) {
        value = null;
      }
    },
    raw: () => value
  };
}

// `storage: null` = the RAM-only behavior of a browser with no usable web storage (also the default here, so a
// case that doesn't mention storage is testing the URL/tier layers alone).
function build(
  q: RenderQuality = quality(),
  search = "",
  storage: MirrorSettingsStorage | null = null
): MirrorSettings {
  return createMirrorSettings(q, search, { storage });
}

describe("createMirrorSettings — unified effect defaults (mobile == desktop)", () => {
  it("defaults BOTH families to Static on a full-fidelity desktop tier", () => {
    const s = build();
    expect(s.shaderMode).toBe("static");
    expect(s.particleMode).toBe("static");
    expect(s.shaderMode).toBe(DEFAULT_SHADER_MODE);
    expect(s.particleMode).toBe(DEFAULT_PARTICLE_MODE);
    // Nothing is pinned until the viewer changes a mode in the panel.
    expect(s.effectModePinned).toBe(false);
  });

  it("gives every LIVE tier the same two defaults — the tier no longer seeds a mode", () => {
    // Including the tiers a phone auto-resolves to: `static` (weak mobile GPU) seeds particlesEnabled FALSE and
    // `low` seeds a 0.125 renderScale, and neither may leak into what the panel offers this viewer.
    const tiers: Partial<RenderQuality>[] = [
      { tier: "high", renderScale: 1 },
      { tier: "medium", renderScale: 0.5 },
      { tier: "low", renderScale: 0.125 },
      { tier: "very-low", shadersStatic: true, particlesEnabled: false, renderScale: 0.25 }
    ];
    for (const overrides of tiers) {
      const s = build(quality(overrides));
      expect([overrides.tier, s.shaderMode, s.particleMode]).toEqual([overrides.tier, "static", "static"]);
    }
  });

  it("agrees with the REAL resolver for a mobile phone and a desktop (same two modes)", () => {
    const phone = resolveRenderQuality({
      search: "",
      gpu: { renderer: "Mali-G57 MC2", software: false, unavailable: false } as GpuInfo,
      mobile: true,
      hardwareConcurrency: 8,
      deviceMemory: 8
    });
    const desktop = resolveRenderQuality({
      search: "",
      gpu: { renderer: "NVIDIA GeForce RTX 4080", software: false, unavailable: false } as GpuInfo,
      hardwareConcurrency: 16,
      deviceMemory: 16
    });
    expect(phone.tier).toBe("very-low"); // the mobile tier whose particles used to be unreachable
    expect(desktop.tier).toBe("high");
    for (const q of [phone, desktop]) {
      const s = build(q);
      expect(s.shaderMode).toBe("static");
      expect(s.particleMode).toBe("static");
    }
  });

  // THE ONE EXCEPTION, and the reason it does not contradict the describe above: iOS gets a SEED, in the slot the
  // constant occupied, not a different meaning for a mode. WebKit there is being jetsam-killed on this page and
  // the measured population is particle surfaces (quality.ts carries the numbers and what they do not prove), so
  // an untouched iPhone starts with both families off — and can leave that state from the panel, permanently.
  it("seeds BOTH families off on iOS, and only there", () => {
    const iphone = build(quality({ ios: true }));
    expect([iphone.shaderMode, iphone.particleMode]).toEqual(["off", "off"]);
    // The same tier on any other engine is untouched, and the product defaults themselves have not moved.
    const other = build(quality());
    expect([other.shaderMode, other.particleMode]).toEqual(["static", "static"]);
    expect([DEFAULT_SHADER_MODE, DEFAULT_PARTICLE_MODE]).toEqual(["static", "static"]);
    // A seed is not a pin — the adaptive controller must still see an untouched viewer.
    expect(iphone.effectModePinned).toBe(false);
  });

  it("seeds off on every tier an iPhone can resolve to (the seed is not a tier)", () => {
    for (const tier of ["high", "medium", "low", "very-low"] as const) {
      const s = build(quality({ tier, ios: true }));
      expect([tier, s.shaderMode, s.particleMode]).toEqual([tier, "off", "off"]);
    }
  });

  // THE SEED IS NOT A FLOOR. This is the case that distinguishes the two, and the reason `off` was chosen over the
  // `minimum` tier's hard-off lane: a viewer who disagrees sets the row in the panel, and the saved value wins on
  // that load and on every later one. Ship the wrong thing here and an iPhone can never have effects again.
  it("loses to this viewer's SAVED choice, on iOS, for both families", () => {
    const saved = build(quality({ ios: true }), "", fakeStorage({ shaderMode: "static", particleMode: "dynamic" }));
    expect([saved.shaderMode, saved.particleMode]).toEqual(["static", "dynamic"]);
    // …and per family: an iPhone that turned only shaders back on keeps the seed for particles.
    const partial = build(quality({ ios: true }), "", fakeStorage({ shaderMode: "dynamic-quarter" }));
    expect([partial.shaderMode, partial.particleMode]).toEqual(["dynamic-quarter", "off"]);
  });

  it("loses to `?shaders=` / `?particles=` as well — a QA link still describes the page it opens", () => {
    const url = build(quality({ ios: true }), "?shaders=dynamic&particles=static");
    expect([url.shaderMode, url.particleMode]).toEqual(["dynamic", "static"]);
    // The URL outranks the saved value too, exactly as it does on every other device.
    const both = build(quality({ ios: true }), "?shaders=dynamic", fakeStorage({ shaderMode: "off" }));
    expect(both.shaderMode).toBe("dynamic");
  });

  it("still loses to the hard-off lane on an iOS device that has no GPU path", () => {
    // Both answer "off" here; what matters is which one is in charge, so ask for the effects by name. The lane
    // holds (the panel must not offer a mode that cannot run), where the seed would have yielded.
    const floored = quality({ tier: "minimum", shadersEnabled: false, particlesEnabled: false, ios: true });
    const s = build(floored, "?shaders=dynamic&particles=dynamic");
    expect([s.shaderMode, s.particleMode]).toEqual(["off", "off"]);
  });

  it("floors BOTH modes to off in the hard-off lane (?debug / ?quality=minimum), saved value or not", () => {
    const off = quality({ tier: "minimum", shadersEnabled: false, particlesEnabled: false });
    const s = build(off);
    expect(s.shaderMode).toBe("off");
    expect(s.particleMode).toBe("off");
    // The floor outranks a saved preference too — the panel must not offer a mode that physically cannot run.
    const saved = build(off, "", fakeStorage({ shaderMode: "dynamic", particleMode: "dynamic" }));
    expect(saved.shaderMode).toBe("off");
    expect(saved.particleMode).toBe("off");
  });
});

describe("safe-area padding preference", () => {
  const iphone = "Mozilla/5.0 (iPhone; CPU iPhone OS 18_0 like Mac OS X) AppleWebKit/605.1.15";
  const android = "Mozilla/5.0 (Linux; Android 14; Pixel 7) AppleWebKit/537.36 Chrome/126.0.0.0";
  const browsers = [
    { name: "iPhone", userAgent: iphone, maxTouchPoints: 5, expected: true },
    { name: "Android", userAgent: android, maxTouchPoints: 5, expected: false },
    { name: "iPad", userAgent: "Mozilla/5.0 (iPad; CPU OS 18_0 like Mac OS X)", maxTouchPoints: 5, expected: false },
    { name: "desktop-style iPad", userAgent: "Mozilla/5.0 (Macintosh; Intel Mac OS X 10_15_7)", maxTouchPoints: 5, expected: false },
    { name: "desktop", userAgent: "Mozilla/5.0 (Windows NT 10.0; Win64; x64)", maxTouchPoints: 0, expected: false },
    { name: "unknown", userAgent: null, maxTouchPoints: 0, expected: false }
  ];

  it.each(browsers)("defaults correctly for $name without persisting a device guess", (browser) => {
    const storage = fakeStorage({ stretchEnabled: false });
    const settings = createMirrorSettings(quality(), "", { ...browser, storage });
    expect(settings.safeAreaPaddingEnabled).toBe(browser.expected);
    expect(storage.raw()).toBe(JSON.stringify({ stretchEnabled: false }));
  });

  it.each(browsers)("honors either saved boolean on $name", (browser) => {
    for (const saved of [true, false]) {
      const settings = createMirrorSettings(quality(), "", {
        ...browser, storage: fakeStorage({ safeAreaPaddingEnabled: saved })
      });
      expect(settings.safeAreaPaddingEnabled).toBe(saved);
    }
  });

  it.each(browsers)("uses the $name default when the stored value is invalid", (browser) => {
    for (const invalid of ["true", "false", "on", 0, 1, null, [], {}]) {
      const storage = fakeStorage({ safeAreaPaddingEnabled: invalid, stretchEnabled: false });
      const settings = createMirrorSettings(quality(), "", { ...browser, storage });
      expect(settings.safeAreaPaddingEnabled).toBe(browser.expected);
      expect(settings.stretchEnabled).toBe(false);
      expect(readStoredMirrorSettings(storage)).toEqual({ stretchEnabled: false });
    }
  });

  it("persists only explicit changes under the current key and preserves unrelated choices", () => {
    const storage = fakeStorage({ audio: false, stretchEnabled: true });
    for (const choice of [true, false]) {
      persistMirrorSetting("safeAreaPaddingEnabled", choice, storage);
      expect(JSON.parse(storage.raw()!)).toEqual({ audio: false, stretchEnabled: true, safeAreaPaddingEnabled: choice });
      const reloaded = createMirrorSettings(quality(), "", { userAgent: iphone, storage });
      expect(reloaded.safeAreaPaddingEnabled).toBe(choice);
    }
    persistMirrorSetting("stretchEnabled", false, storage);
    expect(readStoredMirrorSettings(storage)).toEqual({ audio: false, stretchEnabled: false, safeAreaPaddingEnabled: false });
  });

  it("stays browser-only when toggled", () => {
    const settings = createMirrorSettings(quality(), "", { userAgent: iphone, storage: null });
    const before = serverSettingsPayload(settings);
    settings.safeAreaPaddingEnabled = false;
    expect(serverSettingsPayload(settings)).toEqual(before);
    expect(before).not.toHaveProperty("safeAreaPaddingEnabled");
  });
});

describe("createMirrorSettings — the quality row", () => {
  it("defaults to `auto`: an untouched device is the one auto-detection decides", () => {
    expect(build().quality).toBe("auto");
    expect(DEFAULT_QUALITY_CHOICE).toBe("auto");
  });

  it("reads a saved rung back", () => {
    expect(build(quality(), "", fakeStorage({ quality: "medium" })).quality).toBe("medium");
    expect(build(quality(), "", fakeStorage({ quality: "auto" })).quality).toBe("auto");
  });

  it("drops a rung saved under a retired name (min/static/off) to the default", () => {
    for (const retired of ["min", "static", "off"]) {
      expect(build(quality(), "", fakeStorage({ quality: retired })).quality).toBe("auto");
    }
  });

  it("drops a value this panel could never have produced", () => {
    for (const bogus of ["minimal", "very low", 3, null, {}]) {
      expect(build(quality(), "", fakeStorage({ quality: bogus })).quality).toBe("auto");
    }
  });

  it("is seeded by `?quality=` for the session, so the row tells the truth about the tier in force", () => {
    // quality.ts resolved the page's tier from this same param; the row would otherwise claim `auto` while the
    // page ran something else. A retired name is unknown here too: the saved choice or the default applies.
    expect(build(quality(), "?quality=low").quality).toBe("low");
    expect(build(quality(), "?quality=off").quality).toBe("auto");
    expect(build(quality(), "?quality=static", fakeStorage({ quality: "medium" })).quality).toBe("medium");
    // URL beats a saved rung (for the session) and never writes back — see the storage spec.
    expect(build(quality(), "?quality=high", fakeStorage({ quality: "minimum" })).quality).toBe("high");
  });

  it("does NOT let `?quality=` apply the preset rows", () => {
    // `?quality=high` has always meant "tier high, rows as configured", and bench cells pair it with
    // `?shaders=`/`?particles=`. Only operating the panel control writes rows (qualityPreset.spec.ts).
    const s = build(quality(), "?quality=high");
    expect([s.shaderMode, s.particleMode, s.staticBgEnabled]).toEqual([
      DEFAULT_SHADER_MODE,
      DEFAULT_PARTICLE_MODE,
      true
    ]);
  });
});

describe("createMirrorSettings — URL overrides", () => {
  it("keeps seat audio opt-in saved and ignores audio URL parameters", () => {
    expect(build(quality(), "?audio=on", fakeStorage()).audio).toBe(false);
    const storage = fakeStorage({ audio: true });
    expect(build(quality(), "?audio=off", storage).audio).toBe(true);
    persistMirrorSetting("audio", false, storage);
    expect(readStoredMirrorSettings(storage).audio).toBe(false);
  });

  it("accepts only canonical ?shaders= modes", () => {
    expect(build(quality(), "?shaders=dynamic").shaderMode).toBe("dynamic");
    expect(build(quality(), "?shaders=dynamic-half").shaderMode).toBe("dynamic-half");
    expect(build(quality(), "?shaders=off").shaderMode).toBe("off");
    // An unrecognized or retired alias is no override at all → the default stands.
    expect(build(quality(), "?shaders=1").shaderMode).toBe("static");
    expect(build(quality(), "?shaders=half").shaderMode).toBe("static");
    expect(build(quality(), "?shaders=sideways").shaderMode).toBe("static");
  });

  it("accepts only canonical ?particles= modes", () => {
    expect(build(quality(), "?particles=dynamic").particleMode).toBe("dynamic");
    expect(build(quality(), "?particles=static").particleMode).toBe("static");
    expect(build(quality(), "?particles=off").particleMode).toBe("off");
    expect(build(quality(), "?particles=dynamic-quarter").particleMode).toBe("dynamic-quarter");
    expect(build(quality(), "?particles=quarter").particleMode).toBe("static");
    expect(build(quality(), "?particles=sideways").particleMode).toBe("static");
  });

  it("seeds the widescreen stretch ON unless the URL says ?stretch=off", () => {
    expect(build(quality(), "").stretchEnabled).toBe(true);
    expect(build(quality(), "").stretchEnabled).toBe(true);
    expect(build(quality(), "?stretch=off").stretchEnabled).toBe(false);
    // Only the strict "off" disables.
    expect(build(quality(), "?stretch=on").stretchEnabled).toBe(true);
  });

  it("seeds the readability scaling ON unless the URL says ?uiScale=off", () => {
    expect(build(quality(), "").uiScaling).toBe(true);
    expect(build(quality(), "?uiScale=on").uiScaling).toBe(true);
    expect(build(quality(), "?uiScale=off").uiScaling).toBe(false);
  });

  it("remembers the readability scaling, and the URL still wins for the session", () => {
    // The parity/escape-hatch switch is the viewer's, so a saved OFF has to survive a reload — and a shared
    // `?uiScale=off` debug link must not overwrite the phone's saved choice (the store-wide layering rule).
    expect(build(quality(), "", fakeStorage({ uiScaling: false })).uiScaling).toBe(false);
    expect(build(quality(), "?uiScale=on", fakeStorage({ uiScaling: false })).uiScaling).toBe(true);
  });

  it("seeds the held-card raise ON unless the URL says ?raiseCard=off", () => {
    expect(build(quality(), "").raiseHeldCard).toBe(true);
    expect(build(quality(), "?raiseCard=on").raiseHeldCard).toBe(true);
    expect(build(quality(), "?raiseCard=off").raiseHeldCard).toBe(false);
  });

  it("seeds the peek un-focus-on-release ON unless the URL says ?unfocus=off", () => {
    expect(build(quality(), "").unfocusOnRelease).toBe(true);
    expect(build(quality(), "?unfocus=on").unfocusOnRelease).toBe(true);
    expect(build(quality(), "?unfocus=off").unfocusOnRelease).toBe(false);
  });

  it("seeds the two-step tap-to-focus ON unless the URL says ?tapFocus=off", () => {
    expect(build(quality(), "").tapToFocus).toBe(true);
    expect(build(quality(), "?tapFocus=on").tapToFocus).toBe(true);
    expect(build(quality(), "?tapFocus=off").tapToFocus).toBe(false);
  });

  it("seeds Confirm tap ON unless the URL says ?confirmTap=off", () => {
    // Default ON alongside tap-to-focus: on the screens a tap cannot take back, the confirm button is the guard.
    expect(build(quality(), "").confirmTap).toBe(true);
    expect(build(quality(), "?confirmTap=on").confirmTap).toBe(true);
    expect(build(quality(), "?confirmTap=off").confirmTap).toBe(false);
  });

  it("seeds raise-hand cards OFF on every device, with saved and URL opt-ins preserved", () => {
    expect(build(quality(), "").raiseHandCards).toBe(false);
    expect(build(quality(), "?raiseHand=on").raiseHandCards).toBe(true);
    expect(build(quality(), "", fakeStorage({ raiseHandCards: true })).raiseHandCards).toBe(true);
    expect(build(quality(), "?raiseHand=off", fakeStorage({ raiseHandCards: true })).raiseHandCards).toBe(false);
  });

  it("honors the saved receiver preference and lets the URL override it for the session", () => {
    const storage = fakeStorage({ streamReceiverWorker: false });
    expect(build(quality(), "", storage).streamReceiverWorker).toBe(false);
    expect(build(quality(), "?receiverWorker=1", storage).streamReceiverWorker).toBe(true);
    expect(readStoredMirrorSettings(storage)).toEqual({ streamReceiverWorker: false });
    persistMirrorSetting("streamReceiverWorker", true, storage);
    expect(build(quality(), "", storage).streamReceiverWorker).toBe(true);
    expect(build(quality(), "?receiverWorker=0", storage).streamReceiverWorker).toBe(false);
    expect(readStoredMirrorSettings(storage)).toEqual({ streamReceiverWorker: true });
    const invalidStorage = fakeStorage({ streamReceiverWorker: "true" });
    expect(readStoredMirrorSettings(invalidStorage)).toEqual({});
    expect(build(quality(), "", invalidStorage).streamReceiverWorker).toBe(build().streamReceiverWorker);
  });

  it("uses the low-latency drawing default without saving it on an unrelated settings change", () => {
    const storage = fakeStorage();
    const affected = quality({ lowLatencyCanvasSeedOff: true });
    expect(build(affected, "", storage).streamLowLatencyCanvas).toBe(false);
    expect(build(quality({ lowLatencyCanvasSeedOff: false }), "", storage).streamLowLatencyCanvas).toBe(true);
    expect(build().streamLowLatencyCanvas).toBe(true);
    expect(storage.raw()).toBeNull();
    persistMirrorSetting("streamReceiverWorker", true, storage);
    expect(readStoredMirrorSettings(storage)).toEqual({ streamReceiverWorker: true });
    expect(build(affected, "", storage).streamLowLatencyCanvas).toBe(false);
  });

  it("honors a saved low-latency drawing choice over either device default", () => {
    for (const saved of [true, false]) {
      const storage = fakeStorage({ streamLowLatencyCanvas: saved });
      expect(build(quality({ lowLatencyCanvasSeedOff: saved }), "", storage).streamLowLatencyCanvas).toBe(saved);
    }
    expect(build(quality(), "", fakeStorage({ streamLowLatencyCanvas: "false" })).streamLowLatencyCanvas).toBe(true);
  });

  it("seeds the low-latency float buffer from the device and keeps a saved choice", () => {
    const storage = fakeStorage();
    expect(build(quality({ lowLatencyFloatBufferSeedOn: true }), "", storage).streamLowLatencyFloatBuffer).toBe(true);
    expect(build(quality(), "", storage).streamLowLatencyFloatBuffer).toBe(false);
    expect(storage.raw()).toBeNull();
    for (const saved of [true, false]) {
      const stored = fakeStorage({ streamLowLatencyFloatBuffer: saved });
      expect(build(quality({ lowLatencyFloatBufferSeedOn: !saved }), "", stored).streamLowLatencyFloatBuffer).toBe(saved);
    }
  });

  it.each([
    ["1", true], ["0", false], ["on", true], ["off", false]
  ] as const)("applies ?lowLatencyCanvas=%s over the device default and storage without saving", (value, enabled) => {
    const search = `?lowLatencyCanvas=${value}`;
    const oppositeDefault = quality({ lowLatencyCanvasSeedOff: enabled });
    const empty = fakeStorage();
    expect(build(oppositeDefault, search, empty).streamLowLatencyCanvas).toBe(enabled);
    expect(empty.raw()).toBeNull();
    for (const saved of [true, false]) {
      const storage = fakeStorage({ streamLowLatencyCanvas: saved });
      expect(build(oppositeDefault, search, storage).streamLowLatencyCanvas).toBe(enabled);
      expect(storage.raw()).toBe(JSON.stringify({ streamLowLatencyCanvas: saved }));
    }
  });

  it("seeds the static background ON unless the URL says ?staticBg=off", () => {
    expect(build(quality(), "").staticBgEnabled).toBe(true);
    expect(build(quality(), "?staticBg=on").staticBgEnabled).toBe(true);
    expect(build(quality(), "?staticBg=off").staticBgEnabled).toBe(false);
  });

  // A CAPABILITY, not a preference: the current browser drives the card-flight trail root from the flight hint.
  it("declares the current browser trail-drive capability", () => {
    expect(build(quality(), "").trailDriveCapable).toBe(true);
  });

  it("seeds the SERVER fields to the game's headless defaults", () => {
    const s = build();
    expect(s.refreshRate).toBe(DEFAULT_REFRESH_RATE);
    expect(s.freezeParticles).toBe(true);
    expect(s.freezeSpines).toBe(true);
    expect(s.freezeDecor).toBe(true);
    expect(s.tweenReplay).toBe(true);
    expect(s.panelOpen).toBe(false);
  });

  it("seeds the spine mode to STATIC (server-baked stills for every viewer)", () => {
    expect(build(quality(), "").spineMode).toBe("static");
  });

  // BROWSER GAMEPAD: on by default everywhere — a pad the browser can see is a pad the player meant to use, and
  // on the plain-HTTP LAN origin there is no pad to see at all (the API is secure-context only). `?gamepad=off`
  // is the one lever, and nothing is saved (see the denylist).
  it("seeds the gamepad capture ON, with `?gamepad=off` the only way to hold it off", () => {
    expect(build(quality(), "").gamepad).toBe(true);
    expect(build(quality(), "?gamepad=off").gamepad).toBe(false);
    expect(build(quality(), "?gamepad=on").gamepad).toBe(true);
    expect(build(quality(), "?gamepad").gamepad).toBe(true);
    expect(NEVER_PERSISTED_SETTING_KEYS as readonly string[]).toContain("gamepad");
    expect(PERSISTED_SETTING_KEYS as readonly string[]).not.toContain("gamepad");
  });

  // BROWSER KEYBOARD: the gamepad's twin, on the same terms — a key pressed over a game this viewer is driving
  // means the game, and a device with no keyboard sends nothing to forward.
  it("seeds the keyboard capture ON, with `?keyboard=off` the only way to hold it off", () => {
    expect(build(quality(), "").keyboard).toBe(true);
    expect(build(quality(), "?keyboard=off").keyboard).toBe(false);
    expect(build(quality(), "?keyboard=on").keyboard).toBe(true);
    expect(build(quality(), "?keyboard").keyboard).toBe(true);
    expect(NEVER_PERSISTED_SETTING_KEYS as readonly string[]).toContain("keyboard");
    expect(PERSISTED_SETTING_KEYS as readonly string[]).not.toContain("keyboard");
  });

  it("returns a reactive store whose mutations propagate to derived state", () => {
    const s = build();
    expect(isReactive(s)).toBe(true);

    const derived = computed(() => s.refreshRate);
    expect(derived.value).toBe(DEFAULT_REFRESH_RATE);
    s.refreshRate = 8;
    expect(derived.value).toBe(8);

    const shaders = computed(() => s.shaderMode);
    s.shaderMode = "off";
    expect(shaders.value).toBe("off");
  });
});

// The layering the whole persistence feature is: built-in defaults < device tier seed < localStorage < URL query.
describe("createMirrorSettings — persistence layering", () => {
  it("a SAVED value beats the built-in default", () => {
    const storage = fakeStorage({
      shaderMode: "dynamic",
      particleMode: "off",
      stretchEnabled: false,
      raiseHeldCard: false,
      unfocusOnRelease: false,
      tapToFocus: false,
      confirmTap: false,
      backstopOcclusion: false,
      staticBgEnabled: false,
      latencyOverlay: true,
      audio: true,
      refreshRate: 40,
      tweenReplay: false
    });
    const s = build(quality(), "", storage);
    expect(s.shaderMode).toBe("dynamic");
    expect(s.particleMode).toBe("off");
    expect(s.stretchEnabled).toBe(false);
    expect(s.raiseHeldCard).toBe(false);
    expect(s.unfocusOnRelease).toBe(false);
    expect(s.tapToFocus).toBe(false);
    expect(s.confirmTap).toBe(false);
    expect(s.backstopOcclusion).toBe(false);
    expect(s.staticBgEnabled).toBe(false);
    expect(s.latencyOverlay).toBe(true);
    expect(s.audio).toBe(true);
    expect(s.refreshRate).toBe(40);
    expect(s.tweenReplay).toBe(false);
  });

  it("the static background layers URL > saved > default (and a saved OFF persists)", () => {
    const storage = fakeStorage({ staticBgEnabled: false });
    expect(build(quality(), "", storage).staticBgEnabled).toBe(false);
    // A URL that says nothing must NOT overwrite the saved choice…
    expect(build(quality(), "", storage).staticBgEnabled).toBe(false);
    // …while an explicit flag wins for the session either way.
    expect(build(quality(), "?staticBg=on", storage).staticBgEnabled).toBe(true);
    expect(build(quality(), "?staticBg=off", fakeStorage({ staticBgEnabled: true })).staticBgEnabled).toBe(false);
    // The panel's own change is what persists (per-field write).
    persistMirrorSetting("staticBgEnabled", true, storage);
    expect(readStoredMirrorSettings(storage).staticBgEnabled).toBe(true);
  });

  it("a URL override beats the SAVED value — for this session only", () => {
    const storage = fakeStorage({ shaderMode: "off", particleMode: "off", stretchEnabled: true });
    const s = build(quality(), "?shaders=dynamic&particles=static&stretch=off", storage);
    expect(s.shaderMode).toBe("dynamic");
    expect(s.particleMode).toBe("static");
    expect(s.stretchEnabled).toBe(false);
    // …and nothing was written back: the saved preferences are exactly as they were. (Changing a setting in the
    // panel afterwards is what saves — see the SettingsPanel persistence spec.)
    expect(JSON.parse(storage.raw()!)).toEqual({ shaderMode: "off", particleMode: "off", stretchEnabled: true });
  });

  it("the tier floor beats both (hard-off lane), while a LIVE tier defers to them entirely", () => {
    const storage = fakeStorage({ shaderMode: "dynamic" });
    const offTier = quality({ tier: "minimum", shadersEnabled: false, particlesEnabled: false });
    expect(build(offTier, "?shaders=dynamic", storage).shaderMode).toBe("off");
    // The `very-low` tier is NOT a floor — a saved Dynamic survives it (this is the mobile clamp that was lifted).
    const staticTier = quality({ tier: "very-low", shadersStatic: true, particlesEnabled: false });
    expect(build(staticTier, "", fakeStorage({ particleMode: "dynamic" })).particleMode).toBe("dynamic");
  });

  it("a viewer with no saved settings (and no storage at all) gets the plain defaults", () => {
    for (const storage of [null, fakeStorage()]) {
      const s = build(quality(), "", storage);
      expect(s.shaderMode).toBe("static");
      expect(s.particleMode).toBe("static");
      expect(s.refreshRate).toBe(DEFAULT_REFRESH_RATE);
      expect(s.tweenReplay).toBe(true);
    }
  });

  it("uses the saved latency overlay setting and ignores the retired query flag", () => {
    expect(build(quality(), "", null).latencyOverlay).toBe(false);
    expect(build(quality(), "", fakeStorage({ latencyOverlay: true })).latencyOverlay).toBe(true);
    expect(build(quality(), "", fakeStorage({ latencyOverlay: false })).latencyOverlay).toBe(false);
    expect(build(quality(), "?latency", fakeStorage({ latencyOverlay: false })).latencyOverlay).toBe(false);
  });
});

describe("createMirrorSettings — the repro recorder (and the build that excludes it)", () => {
  // `reproUiEnabled` is buildFlags' `REPRO_UI_ENABLED`, injected here so both builds can be exercised from one
  // bundle. See the field in mirrorSettings.ts for why an excluded build must ignore a SAVED value.
  const shipped = (search = "", storage: MirrorSettingsStorage | null = null): MirrorSettings =>
    createMirrorSettings(quality(), search, { storage, reproUiEnabled: true });
  const excluded = (search = "", storage: MirrorSettingsStorage | null = null): MirrorSettings =>
    createMirrorSettings(quality(), search, { storage, reproUiEnabled: false });

  it("is OFF by default — a diagnostic nobody asked for costs a ring buffer and input listeners", () => {
    expect(shipped().reproRecorder).toBe(false);
  });

  it("reads `?repro` as a TRI-state, so a URL that says nothing cannot overwrite a saved choice", () => {
    expect(shipped("?repro=on").reproRecorder).toBe(true);
    expect(shipped("?repro").reproRecorder).toBe(true);
    expect(shipped("?repro=1").reproRecorder).toBe(true);
    expect(shipped("?repro=off").reproRecorder).toBe(false);
    // Absent: the saved value decides, either way.
    expect(shipped("", fakeStorage({ reproRecorder: true })).reproRecorder).toBe(true);
    expect(shipped("", fakeStorage({ reproRecorder: false })).reproRecorder).toBe(false);
    // Present: the URL wins for the session, over either saved value.
    expect(shipped("?repro=off", fakeStorage({ reproRecorder: true })).reproRecorder).toBe(false);
    expect(shipped("?repro=on", fakeStorage({ reproRecorder: false })).reproRecorder).toBe(true);
  });

  it("is SAVED, because reproducing a bug spans reloads", () => {
    expect(PERSISTED_SETTING_KEYS as readonly string[]).toContain("reproRecorder");
    const storage = fakeStorage();
    persistMirrorSetting("reproRecorder", true, storage);
    expect(readStoredMirrorSettings(storage)).toEqual({ reproRecorder: true });
    expect(hasStoredMirrorSetting("reproRecorder", storage)).toBe(true);
  });

  it("rejects a non-boolean stored value rather than coercing it", () => {
    expect(readStoredMirrorSettings(fakeStorage({ reproRecorder: "yes" }))).toEqual({});
    expect(shipped("", fakeStorage({ reproRecorder: "yes" })).reproRecorder).toBe(false);
  });

  it("IGNORES a stale saved `true` in a build that excluded the recorder's UI", () => {
    // The switch is not in that build's settings panel, so a viewer left recording by a value they set on a
    // previous build would have no way to see it, let alone stop it.
    expect(excluded("", fakeStorage({ reproRecorder: true })).reproRecorder).toBe(false);
    expect(excluded().reproRecorder).toBe(false);
  });

  it("still honours `?repro=on` in an excluded build — the support escape hatch", () => {
    expect(excluded("?repro=on", fakeStorage({ reproRecorder: false })).reproRecorder).toBe(true);
    expect(excluded("?repro=off", fakeStorage({ reproRecorder: true })).reproRecorder).toBe(false);
  });
});

describe("stream pacing preference", () => {
  it("defaults to fidelity with no connection fallback", () => {
    expect(STREAM_PACING_MODES).toEqual(["fidelity", "balanced"]);
    expect(build()).toMatchObject({ streamPacing: "fidelity", streamPacingFallback: false });
  });

  it.each(STREAM_PACING_MODES)("persists and reloads %s", (mode) => {
    const storage = fakeStorage();
    expect(PERSISTED_SETTING_KEYS).toContain("streamPacing");
    persistMirrorSetting("streamPacing", mode, storage);
    expect(readStoredMirrorSettings(storage)).toEqual({ streamPacing: mode });
    expect(build(quality(), "", storage).streamPacing).toBe(mode);
  });

  it.each(["auto", "invalid", true, 1, null])("drops invalid stored pacing %s", (streamPacing) => {
    const storage = fakeStorage({ streamPacing });
    expect(readStoredMirrorSettings(storage)).toEqual({});
    expect(build(quality(), "", storage).streamPacing).toBe("fidelity");
  });

  it.each(STREAM_PACING_MODES)("seeds ?pacing=%s for the session without writing storage", (mode) => {
    const saved = mode === "balanced" ? "fidelity" : "balanced";
    const storage = fakeStorage({ streamPacing: saved });
    expect(build(quality(), `?pacing=${mode}`, storage).streamPacing).toBe(mode);
    expect(readStoredMirrorSettings(storage)).toEqual({ streamPacing: saved });
    expect(build(quality(), "", storage).streamPacing).toBe(saved);
    expect(build(quality(), "?pacing=invalid", storage).streamPacing).toBe(saved);
  });

  it("keeps fallback session-only and both pacing fields off the host payload", () => {
    const storage = fakeStorage({ streamPacingFallback: true });
    const settings = build(quality(), "", storage);
    expect(settings.streamPacingFallback).toBe(false);
    expect(readStoredMirrorSettings(storage)).toEqual({});
    expect(NEVER_PERSISTED_SETTING_KEYS).toContain("streamPacingFallback");
    for (const renderer of ["mirror", "stream"] as const) {
      settings.runtimeRenderer = renderer;
      const before = serverSettingsPayload(settings);
      settings.streamPacing = "balanced";
      settings.streamPacingFallback = true;
      expect(serverSettingsPayload(settings)).toEqual(before);
      for (const key of ["streamPacing", "streamPacingFallback"]) {
        expect(before).not.toHaveProperty(key);
        expect(SERVER_SETTING_KEYS as readonly string[]).not.toContain(key);
      }
    }
  });
});

describe("stream shader preference", () => {
  it("defaults to dynamic independently of old shader settings and URL overrides", () => {
    expect(STREAM_SHADER_MODES).toEqual(["dynamic", "static"]);
    const settings = build(quality(), "?shaders=off", fakeStorage({ shaderMode: "static" }));
    expect(settings.streamShaderMode).toBe("dynamic");
    expect(settings.shaderMode).toBe("off");
  });

  it.each(STREAM_SHADER_MODES)("persists and reloads %s without changing the old shader preference", (mode) => {
    const storage = fakeStorage({ shaderMode: "off" });
    expect(PERSISTED_SETTING_KEYS).toContain("streamShaderMode");
    persistMirrorSetting("streamShaderMode", mode, storage);
    expect(readStoredMirrorSettings(storage)).toEqual({ shaderMode: "off", streamShaderMode: mode });
    expect(build(quality(), "", storage)).toMatchObject({ shaderMode: "off", streamShaderMode: mode });
  });

  it.each(["off", "dynamic-half", "dynamic-quarter", "invalid", true, 1, null])(
    "drops invalid stored stream shader mode %s", (streamShaderMode) => {
      const storage = fakeStorage({ streamShaderMode });
      expect(readStoredMirrorSettings(storage)).toEqual({});
      expect(build(quality(), "", storage).streamShaderMode).toBe("dynamic");
    }
  );
});

describe("the persisted key set", () => {
  it("covers every field of the store exactly once, split between saved and never-saved", () => {
    const all = Object.keys(build()).sort();
    const covered = [...PERSISTED_SETTING_KEYS, ...NEVER_PERSISTED_SETTING_KEYS].sort();
    expect(covered).toEqual(all);
  });

  it("never saves host truth or momentary UI", () => {
    // The three freezes are re-seeded per connection from the instance that actually serves this viewer; the
    // panel anchor is a measured pixel of a layout that no longer exists; `spineMode` has no panel control.
    for (const key of [
      "freezeParticles",
      "freezeSpines",
      "freezeDecor",
      "panelOpen",
      "panelAnchorTop",
      "effectModePinned",
      "spineMode"
    ]) {
      expect(NEVER_PERSISTED_SETTING_KEYS as readonly string[]).toContain(key);
      expect(PERSISTED_SETTING_KEYS as readonly string[]).not.toContain(key);
    }
  });

  it("DOES save the two server-tied preferences (refresh rate + tween replay)", () => {
    // They ride the `settings` channel like the freezes, but they are the viewer's preference about their own
    // stream rather than a truth about the instance — MirrorApp pushes them AFTER the session seed.
    expect(PERSISTED_SETTING_KEYS as readonly string[]).toContain("refreshRate");
    expect(PERSISTED_SETTING_KEYS as readonly string[]).toContain("tweenReplay");
  });
});

describe("device-local Rust text method", () => {
  it("defaults to Bitmap and derives valid ids from the registry", () => {
    expect(build().textMethod).toBe("bitmap");
    expect(TEXT_METHODS.map((method) => method.id)).toEqual(["bitmap", "msdf"]);
    expect(TEXT_METHODS.filter((method) => method.available({ implemented: IMPLEMENTED_RUST_TEXT_METHODS })).map((method) => method.id)).toEqual(["bitmap", "msdf"]);
    for (const method of TEXT_METHODS) expect(parseTextMethod(method.id)).toBe(method.id);
    expect(parseTextMethod("slug")).toBeUndefined();
  });

  it("layers a valid URL choice over storage and falls back from unknown values", () => {
    expect(build(quality(), "", fakeStorage({ textMethod: "msdf" })).textMethod).toBe("msdf");
    expect(build(quality(), "?textMethod=bitmap", fakeStorage({ textMethod: "msdf" })).textMethod).toBe("bitmap");
    expect(build(quality(), "?textMethod=msdf", fakeStorage({ textMethod: "bitmap" })).textMethod).toBe("msdf");
    expect(build(quality(), "?textMethod=slug", fakeStorage({ textMethod: "bitmap" })).textMethod).toBe("bitmap");
    expect(build(quality(), "", fakeStorage({ textMethod: "slug" })).textMethod).toBe("bitmap");
    expect(readStoredMirrorSettings(fakeStorage({ textMethod: "slug" }))).toEqual({});
    const storage = fakeStorage();
    persistMirrorSetting("textMethod", "msdf", storage);
    expect(readStoredMirrorSettings(storage)).toEqual({ textMethod: "msdf" });
  });

  it("does not send text choice to the host or override it with Canvas quality", () => {
    const settings = build(quality(), "?textMethod=msdf");
    settings.runtimeStage = "canvas";
    effectiveMirrorRenderSettings(settings);
    expect(settings.textMethod).toBe("msdf");
    expect(serverSettingsPayload(settings)).not.toHaveProperty("textMethod");
    expect(SERVER_SETTING_KEYS as readonly string[]).not.toContain("textMethod");
  });
});

describe("public renderer stage preference", () => {
  it("layers stage URL and storage over the browser-engine default", () => {
    expect(build().stage).toBe("dom");
    const safari = { storage: fakeStorage(), userAgent:
      "Mozilla/5.0 (Macintosh; Intel Mac OS X 10_15_7) AppleWebKit/605.1.15 (KHTML, like Gecko) Version/17.5 Safari/605.1.15" };
    expect(createMirrorSettings(quality(), "", safari).stage).toBe("canvas");
    expect(createMirrorSettings(quality(), "?stage=dom", safari).stage).toBe("dom");
    expect(createMirrorSettings(quality(), "", { ...safari, storage: fakeStorage({ stage: "dom" }) }).stage).toBe("dom");
    expect(createMirrorSettings(quality(), "", { storage: fakeStorage(), userAgent:
      "Mozilla/5.0 (iPhone; CPU iPhone OS 17_5 like Mac OS X) AppleWebKit/605.1.15 CriOS/126.0 Mobile Safari/604.1" }).stage).toBe("canvas");
    expect(createMirrorSettings(quality(), "", { ...safari, userAgent:
      "Mozilla/5.0 (Macintosh; Intel Mac OS X 10_15_7) AppleWebKit/537.36 Chrome/126.0 Safari/537.36", maxTouchPoints: 5 }).stage).toBe("canvas");
    expect(build(quality(), "", fakeStorage({ stage: "canvas" })).stage).toBe("canvas");
    expect(build(quality(), "?stage=dom", fakeStorage({ stage: "canvas" })).stage).toBe("dom");
    expect(build(quality(), "?stage=canvas", fakeStorage({ stage: "dom" })).stage).toBe("canvas");
    expect(build(quality(), "?stage=rust", fakeStorage({ stage: "canvas" })).stage).toBe("canvas");
  });

  it("forces Rust canvas render values without changing saved DOM settings or host payload", () => {
    const settings = build(quality(), "", fakeStorage({ stage: "canvas", quality: "high",
      shaderMode: "dynamic", particleMode: "dynamic-half", staticBgEnabled: false }));
    settings.runtimeStage = "canvas";
    expect(effectiveMirrorRenderSettings(settings)).toMatchObject({
      quality: "very-low", shaderMode: "off", particleMode: "off", staticBgEnabled: true
    });
    // The host still gets staticBg ON while Rust is displaying a static backdrop.
    expect(serverSettingsPayload(settings).staticBg).toBe(true);

    settings.runtimeStage = "dom";
    expect(effectiveMirrorRenderSettings(settings)).toMatchObject({
      quality: "high", shaderMode: "dynamic", particleMode: "dynamic-half", staticBgEnabled: false
    });
    expect(serverSettingsPayload(settings).staticBg).toBe(false);
  });
});

describe("persistMirrorSetting / readStoredMirrorSettings", () => {
  it("writes ONE field at a time and merges with what is already saved", () => {
    const storage = fakeStorage();
    persistMirrorSetting("shaderMode", "dynamic", storage);
    persistMirrorSetting("refreshRate", 40, storage);
    expect(readStoredMirrorSettings(storage)).toEqual({ shaderMode: "dynamic", refreshRate: 40 });
    persistMirrorSetting("shaderMode", "off", storage);
    expect(readStoredMirrorSettings(storage)).toEqual({ shaderMode: "off", refreshRate: 40 });
  });

  it("prunes unknown and invalid values on every read and write", () => {
    const storage = fakeStorage({
      shaderMode: "sideways", // not an EffectMode
      particleMode: "static", // valid
      refreshRate: 9000, // outside the slider's range
      stretchEnabled: "yes", // not a boolean
      somethingElse: 1 // not ours at all
    });
    expect(readStoredMirrorSettings(storage)).toEqual({ particleMode: "static" });
    persistMirrorSetting("tweenReplay", false, storage);
    expect(JSON.parse(storage.raw()!)).toEqual({ particleMode: "static", tweenReplay: false });
  });

  it("accepts a refresh rate at the slider's edges and rejects anything beyond them", () => {
    const storage = fakeStorage();
    persistMirrorSetting("refreshRate", REFRESH_RATE_MIN, storage);
    expect(readStoredMirrorSettings(storage).refreshRate).toBe(REFRESH_RATE_MIN);
    persistMirrorSetting("refreshRate", REFRESH_RATE_MAX, storage);
    expect(readStoredMirrorSettings(storage).refreshRate).toBe(REFRESH_RATE_MAX);
    expect(readStoredMirrorSettings(fakeStorage({ refreshRate: 0 })).refreshRate).toBeUndefined();
    expect(readStoredMirrorSettings(fakeStorage({ refreshRate: 120 })).refreshRate).toBeUndefined();
  });

  it("survives junk, a non-object blob and a storage that throws", () => {
    const junk: MirrorSettingsStorage = { getItem: () => "not json at all", setItem: () => {} };
    expect(readStoredMirrorSettings(junk)).toEqual({});
    const array: MirrorSettingsStorage = { getItem: () => "[1,2,3]", setItem: () => {} };
    expect(readStoredMirrorSettings(array)).toEqual({});
    const hostile: MirrorSettingsStorage = {
      getItem: () => {
        throw new Error("SecurityError");
      },
      setItem: () => {
        throw new Error("QuotaExceededError");
      }
    };
    expect(readStoredMirrorSettings(hostile)).toEqual({});
    expect(() => persistMirrorSetting("tweenReplay", false, hostile)).not.toThrow();
    // A build with no storage at all is simply RAM-only, as this store used to be.
    expect(readStoredMirrorSettings(null)).toEqual({});
    expect(() => persistMirrorSetting("tweenReplay", false, null)).not.toThrow();
  });

  it("hasStoredMirrorSetting answers per field (MirrorApp's refresh-rate seed rule depends on it)", () => {
    const storage = fakeStorage();
    expect(hasStoredMirrorSetting("refreshRate", storage)).toBe(false);
    persistMirrorSetting("refreshRate", 30, storage);
    expect(hasStoredMirrorSetting("refreshRate", storage)).toBe(true);
    expect(hasStoredMirrorSetting("tweenReplay", storage)).toBe(false);
    expect(hasStoredMirrorSetting("refreshRate", null)).toBe(false);
  });

  it("clearStoredMirrorSettings forgets everything", () => {
    const storage = fakeStorage({ shaderMode: "dynamic", refreshRate: 40 });
    clearStoredMirrorSettings(storage);
    expect(readStoredMirrorSettings(storage)).toEqual({});
  });

  it("uses a VERSIONED storage key so a future schema change can reset cleanly", () => {
    expect(MIRROR_SETTINGS_STORAGE_KEY).toBe("couchcoop.mirrorSettings.v1");
    expect(MIRROR_SETTINGS_STORAGE_KEY).toMatch(/\.v\d+$/);
  });
});

describe("serverSettingsPayload", () => {
  it.each(["mirror", "stream"] as const)("sends static particle demand only under stream + static (%s)", (renderer) => {
    const s = build(quality({}));
    s.runtimeRenderer = renderer;
    for (const mode of ["dynamic", "static"] as const) {
      s.streamParticleMode = mode;
      const payload = serverSettingsPayload(s);
      if (renderer === "stream" && mode === "static") expect(payload.streamStaticParticles).toBe(true);
      else expect(payload).not.toHaveProperty("streamStaticParticles");
    }
  });

  it("extracts ONLY the server-side fields (no client render modes / UI state)", () => {
    const s = build(quality({ shadersEnabled: false }));
    s.refreshRate = 30;
    s.freezeParticles = false;
    s.panelOpen = true;

    const payload = serverSettingsPayload(s);
    expect(payload).toEqual({
      refreshRate: 30,
      freezeParticles: false,
      freezeSpines: true,
      freezeDecor: true,
      tweenReplay: true,
      staticBg: true,
      trailDrive: true
    });
    // Lockstep with the watch list: every payload key is fed by SERVER_SETTING_KEYS entries. The two documented
    // name differences are staticBgEnabled → staticBg and trailDriveCapable → trailDrive.
    const expectedPayloadKeys = SERVER_SETTING_KEYS.filter((key) => !["streamClientDecor", "streamClientTweens"].includes(key)).map((key) => {
      if (key === "staticBgEnabled") return "staticBg";
      if (key === "trailDriveCapable") return "trailDrive";
      return key;
    });
    expect(Object.keys(payload).sort()).toEqual([...new Set(expectedPayloadKeys)].sort());
    expect(payload).not.toHaveProperty("shaderMode");
    expect(payload).not.toHaveProperty("particleMode");
    expect(payload).not.toHaveProperty("effectModePinned");
    expect(payload).not.toHaveProperty("panelOpen");
    // The manual spine override + the latency-overlay toggle are CLIENT-only — they must never
    // reach the game's `settings` channel (nor trip the SERVER_SETTING_KEYS watch that sends it).
    expect(payload).not.toHaveProperty("spineMode");
    expect(payload).not.toHaveProperty("latencyOverlay");
    expect(SERVER_SETTING_KEYS as readonly string[]).not.toContain("spineMode");
    expect(SERVER_SETTING_KEYS as readonly string[]).not.toContain("latencyOverlay");
  });

  it("carries staticBg exactly from the setting", () => {
    const s = build();
    expect(staticBgWireValue(s)).toBe(true);
    expect(serverSettingsPayload(s).staticBg).toBe(true);

    s.staticBgEnabled = false;
    expect(staticBgWireValue(s)).toBe(false);
    expect(serverSettingsPayload(s).staticBg).toBe(false);
  });

  it("has no image-failure setting or watch key", () => {
    expect(SERVER_SETTING_KEYS as readonly string[]).toContain("staticBgEnabled");
    expect(SERVER_SETTING_KEYS as readonly string[]).not.toContain("staticBgFailedOpen");
    expect(NEVER_PERSISTED_SETTING_KEYS as readonly string[]).not.toContain("staticBgFailedOpen");
    expect(PERSISTED_SETTING_KEYS as readonly string[]).not.toContain("staticBgFailedOpen");
    expect(build()).not.toHaveProperty("staticBgFailedOpen");
  });

  // The capability rides the same `settings` channel under the host's name and is NEVER saved: it describes the
  // build that is running, not a choice the viewer made.
  it("carries trailDrive from trailDriveCapable, on the watch list and off the saved set", () => {
    const s = build();
    expect(serverSettingsPayload(s).trailDrive).toBe(true);

    expect(SERVER_SETTING_KEYS as readonly string[]).toContain("trailDriveCapable");
    expect(NEVER_PERSISTED_SETTING_KEYS as readonly string[]).toContain("trailDriveCapable");
    expect(PERSISTED_SETTING_KEYS as readonly string[]).not.toContain("trailDriveCapable");

    // A stale stored value cannot hold the current build's capability off.
    const storage = fakeStorage({ trailDriveCapable: false });
    expect(build(quality(), "", storage).trailDriveCapable).toBe(true);
    // (Cast because the stored type does not even admit the key — the runtime prune is asserted here so a future
    // widening of PERSISTED_SETTING_KEYS cannot quietly start honouring it.)
    expect((readStoredMirrorSettings(storage) as Record<string, unknown>).trailDriveCapable).toBeUndefined();
  });
});
