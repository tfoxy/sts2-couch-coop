import definitions from "./seatSettings.json";

export const SEAT_SETTING_FIELDS = {
  refresh_rate: { field: "refreshRate", labelKey: "settings.refreshRate" },
  stretch: { field: "stretchEnabled", labelKey: "settings.stretch" }
} as const;

// The native pack's manifest schema is also the source of the web defaults and slider bounds.
export function seatRangeSetting(key: keyof typeof SEAT_SETTING_FIELDS) {
  const setting = definitions.find(item => item.key === key);
  if (setting?.type !== "range" || typeof setting.default !== "number" ||
    typeof setting.min !== "number" || typeof setting.max !== "number" || typeof setting.step !== "number") {
    throw new Error(`Missing range seat setting: ${key}`);
  }
  return { default: setting.default, min: setting.min, max: setting.max, step: setting.step };
}

export function seatBoolSetting(key: keyof typeof SEAT_SETTING_FIELDS): boolean {
  const setting = definitions.find(item => item.key === key);
  if (setting?.type !== "bool" || typeof setting.default !== "boolean") {
    throw new Error(`Missing bool seat setting: ${key}`);
  }
  return setting.default;
}
