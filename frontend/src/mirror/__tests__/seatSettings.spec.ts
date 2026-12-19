import { mount } from "@vue/test-utils";
import { describe, expect, it } from "vitest";

import { en } from "@/i18n/messages";
import { emptyMirrorLatency } from "@/mirror/mirrorClient";
import {
  createMirrorSettings,
  DEFAULT_REFRESH_RATE,
  mirrorSettings,
  REFRESH_RATE_MAX,
  REFRESH_RATE_MIN,
  REFRESH_RATE_STEP
} from "@/mirror/mirrorSettings";
import SettingsPanel from "@/mirror/SettingsPanel.vue";
import definitions from "@/mirror/seatSettings.json";
import { SEAT_SETTING_FIELDS } from "@/mirror/seatSettings";

describe("shared seat settings", () => {
  it("maps every pack setting to one web field and English label, and vice versa", () => {
    expect(definitions.map(item => item.key).sort()).toEqual(Object.keys(SEAT_SETTING_FIELDS).sort());
    expect(Object.values(SEAT_SETTING_FIELDS).map(item => item.field).sort()).toEqual([
      "refreshRate", "stretchEnabled"
    ]);
    const web = createMirrorSettings(undefined, "", { storage: null });
    for (const definition of definitions) {
      const mapping = SEAT_SETTING_FIELDS[definition.key as keyof typeof SEAT_SETTING_FIELDS];
      expect(definition.label).toBe(en[mapping.labelKey]);
      expect(web[mapping.field]).toBe(definition.default);
      expect(typeof web[mapping.field]).toBe(definition.type === "range" ? "number" : "boolean");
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
