import { execFileSync } from "node:child_process";
import { resolve } from "node:path";
import { mount } from "@vue/test-utils";
import { describe, expect, it, vi } from "vitest";

import { en } from "@/i18n/messages";
import { emptyMirrorLatency } from "@/mirror/mirrorClient";
import {
  createMirrorSettings,
  DEFAULT_REFRESH_RATE,
  EFFECT_MODES,
  mirrorSettings,
  PERSISTED_SETTING_KEYS,
  QUALITY_CHOICES,
  readStoredMirrorSettings,
  REFRESH_RATE_MAX,
  REFRESH_RATE_MIN,
  REFRESH_RATE_STEP,
  SERVER_SETTING_KEYS,
  STREAM_PACING_MODES,
  STREAM_PARTICLE_MODES,
  STREAM_SHADER_MODES,
  TEXT_METHODS,
  type MirrorSettings,
  type MirrorSettingsStorage
} from "@/mirror/mirrorSettings";
import SettingsPanel from "@/mirror/SettingsPanel.vue";
import manifest from "../../../../src/CouchCoop.Mod/Shared/seatSettings.json";
import { SEAT_SETTING_FIELDS } from "@/mirror/seatSettings";
import { resolveRenderQuality } from "@/render/quality";

const definitions = manifest.settings;
const plainQuality = resolveRenderQuality({
  search: "?quality=high",
  gpu: { renderer: "NVIDIA GeForce RTX", software: false, unavailable: false }
});

function storedField(field: string, value: unknown): MirrorSettingsStorage {
  return {
    getItem: () => JSON.stringify({ [field]: value }),
    setItem: () => {}
  };
}

describe("shared seat settings", () => {
  it("validates the complete, unfiltered manifest with the native format 3 schema", () => {
    const root = resolve(process.cwd(), "..");
    const clientRoot = execFileSync("bash", ["-c",
      'source "$1/scripts/lib/renderer-source-roots.sh"; couchcoop_couch_client_root "$1"',
      "seat-settings", root], { encoding: "utf8" }).trim();
    execFileSync("python3", ["-B", "-c", `
import json, sys
from pathlib import Path
sys.path.insert(0, str(Path(sys.argv[1]) / "tools"))
from settings_schema import valid_settings, valid_presets
manifest = json.loads(Path(sys.argv[2]).read_text())
assert valid_settings(manifest["settings"], 3), "invalid format 3 settings"
assert valid_presets(manifest["presets"], manifest["settings"]), "invalid format 3 presets"
`, clientRoot, resolve(root, "src/CouchCoop.Mod/Shared/seatSettings.json")]);
    expect(definitions.filter(item => item.platforms.includes("native")).map(item => item.key))
      .toEqual(["refresh_rate", "stretch"]);
  });

  it("maps every player-visible setting to one web field and English label, and vice versa", () => {
    expect(definitions.map(item => item.key)).toEqual(Object.keys(SEAT_SETTING_FIELDS));
    expect([...new Set(definitions.map(item => item.group))]).toEqual([
      "performance", "display", "controls", "sound", "advanced"
    ]);
    const omitted = ["reproRecorder", "streamStillsPreference", "trailDriveCapable"];
    const panelFields = new Set([...PERSISTED_SETTING_KEYS, ...SERVER_SETTING_KEYS, "streamFreezeSpines"]
      .filter(field => !omitted.includes(field)));
    expect(Object.values(SEAT_SETTING_FIELDS).map(item => item.field).sort()).toEqual([...panelFields].sort());
    for (const definition of definitions) {
      const mapping = SEAT_SETTING_FIELDS[definition.key as keyof typeof SEAT_SETTING_FIELDS];
      expect(definition.label).toBe(en[mapping.labelKey]);
    }
  });

  it("gates paired renderer choices and their dependent settings", () => {
    for (const key of ["shaders", "particles", "static_bg", "freeze_spines", "freeze_decor", "tween_replay"]) {
      expect(definitions.find(item => item.key === key)?.visibleWhen).toEqual({ key: "renderer", equals: "mirror" });
      expect(definitions.find(item => item.key === `stream_${key}`)?.visibleWhen).toEqual({ key: "renderer", equals: "stream" });
    }
    expect(definitions.find(item => item.key === "text_method")?.visibleWhen)
      .toEqual({ key: "stage", equals: "canvas" });
    expect(definitions.find(item => item.key === "stream_static_bg_mode")?.visibleWhen)
      .toEqual({ key: "stream_static_bg", equals: true });
    expect(definitions.find(item => item.key === "stream_low_latency_float_buffer")?.visibleWhen)
      .toEqual({ key: "stream_low_latency_canvas", equals: true });
    expect(definitions.find(item => item.key === "stream_low_latency_canvas")?.visibleWhen)
      .toEqual({ key: "renderer", equals: "stream" });
  });

  it("agrees with the plain web defaults, before device-specific overrides", () => {
    vi.stubGlobal("navigator", { userAgent: "Chrome/131.0", maxTouchPoints: 0 });
    vi.stubGlobal("matchMedia", () => ({ matches: false }));
    try {
      const web = createMirrorSettings(plainQuality, "", { storage: null });
      for (const definition of definitions) {
        const { field } = SEAT_SETTING_FIELDS[definition.key as keyof typeof SEAT_SETTING_FIELDS];
        expect(web[field], definition.key).toBe(definition.default);
      }
    } finally {
      vi.unstubAllGlobals();
    }
  });

  it("preserves the named device overrides over the manifest defaults", () => {
    vi.stubGlobal("navigator", { userAgent: "Mozilla/5.0 (iPhone; CPU iPhone OS 18_0 like Mac OS X)", maxTouchPoints: 5 });
    vi.stubGlobal("matchMedia", () => ({ matches: false }));
    try {
      const web = createMirrorSettings({
        ...plainQuality,
        ios: true,
        lowLatencyCanvasSeedOff: true,
        lowLatencyFloatBufferSeedOn: true
      }, "", { storage: null });
      const overrides: Partial<MirrorSettings> = {
        stage: "canvas",
        shaderMode: "off",
        particleMode: "off",
        streamCompressedTextures: true,
        streamStaticBg: true,
        streamLowLatencyCanvas: false,
        streamLowLatencyFloatBuffer: true,
        safeAreaPaddingEnabled: true
      };
      for (const definition of definitions) {
        const { field } = SEAT_SETTING_FIELDS[definition.key as keyof typeof SEAT_SETTING_FIELDS];
        expect(web[field], definition.key).toBe(overrides[field] ?? definition.default);
      }
    } finally {
      vi.unstubAllGlobals();
    }
  });

  it("agrees with the web enum vocabulary and stored-value validators", () => {
    const options = {
      renderer: ["mirror", "stream"],
      quality: QUALITY_CHOICES,
      shaders: EFFECT_MODES,
      stream_shaders: STREAM_SHADER_MODES,
      particles: EFFECT_MODES,
      stream_particles: STREAM_PARTICLE_MODES,
      stream_pacing: STREAM_PACING_MODES,
      stage: ["dom", "canvas"],
      text_method: TEXT_METHODS.map(method => method.id),
      stream_static_bg_mode: ["client", "host"]
    };
    const enums = definitions.filter(item => item.type === "enum");
    expect(enums.map(item => item.key).sort()).toEqual(Object.keys(options).sort());
    const candidates = new Set([...Object.values(options).flat(), "invalid"]);
    for (const definition of enums) {
      const key = definition.key as keyof typeof options;
      const { field } = SEAT_SETTING_FIELDS[key];
      const values = definition.options!.map(option => option.value);
      expect(values, key).toEqual(options[key]);
      for (const value of candidates) {
        expect(readStoredMirrorSettings(storedField(field, value))[field], `${key}: ${value}`)
          .toBe(values.includes(value) ? value : undefined);
      }
    }
  });

  it("uses the pack's range for the web slider and keeps each web preset within it", () => {
    const range = definitions.find(item => item.key === "refresh_rate")!;
    expect(range).toMatchObject({
      type: "range",
      default: DEFAULT_REFRESH_RATE,
      min: REFRESH_RATE_MIN,
      max: REFRESH_RATE_MAX,
      step: REFRESH_RATE_STEP
    });
    expect(definitions.filter(item => item.type === "range").map(item => item.key)).toEqual(["refresh_rate"]);
    for (const value of [range.min!, range.max!]) {
      expect(readStoredMirrorSettings(storedField("refreshRate", value)).refreshRate).toBe(value);
    }
    for (const value of [range.min! - range.step!, range.max! + range.step!]) {
      expect(readStoredMirrorSettings(storedField("refreshRate", value)).refreshRate).toBeUndefined();
    }
    expect(definitions.find(item => item.key === "stretch")).toMatchObject({ type: "bool" });

    mirrorSettings.panelOpen = true;
    const wrapper = mount(SettingsPanel, { props: { latency: emptyMirrorLatency() } });
    try {
      const slider = wrapper.get('[data-testid="mirror-refresh-rate"]');
      expect(slider.attributes("min")).toBe(String(range.min));
      expect(slider.attributes("max")).toBe(String(range.max));
      expect(slider.attributes("step")).toBe(String(range.step));
      const presets = wrapper.findAll(".settings-preset");
      expect(presets.length).toBeGreaterThan(0);
      for (const preset of presets) {
        const value = Number(preset.text());
        expect(value).toBeGreaterThanOrEqual(range.min!);
        expect(value).toBeLessThanOrEqual(range.max!);
        expect((value - range.min!) % range.step!).toBe(0);
      }
    } finally {
      wrapper.unmount();
      mirrorSettings.panelOpen = false;
    }
  });
});
