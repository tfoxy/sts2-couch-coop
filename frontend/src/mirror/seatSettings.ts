import manifest from "../../../src/CouchCoop.Mod/Shared/seatSettings.json";
import type { MessageKey } from "@/i18n";
import type { MirrorSettings } from "@/mirror/mirrorSettings";

const definitions = manifest.settings;

export const SEAT_SETTING_FIELDS = {
  refresh_rate: { field: "refreshRate", labelKey: "settings.refreshRate" },
  renderer: { field: "renderer", labelKey: "settings.newRenderer" },
  quality: { field: "quality", labelKey: "settings.quality" },
  shaders: { field: "shaderMode", labelKey: "settings.shaders" },
  stream_shaders: { field: "streamShaderMode", labelKey: "settings.shaders" },
  particles: { field: "particleMode", labelKey: "settings.particles" },
  stream_particles: { field: "streamParticleMode", labelKey: "settings.particles" },
  stream_pacing: { field: "streamPacing", labelKey: "settings.streamPacing" },
  static_bg: { field: "staticBgEnabled", labelKey: "settings.staticBg" },
  stream_static_bg: { field: "streamStaticBg", labelKey: "settings.staticBg" },
  freeze_particles: { field: "freezeParticles", labelKey: "settings.freezeParticles" },
  freeze_spines: { field: "freezeSpines", labelKey: "settings.freezeSpines" },
  stream_freeze_spines: { field: "streamFreezeSpines", labelKey: "settings.freezeSpines" },
  freeze_decor: { field: "freezeDecor", labelKey: "settings.freezeDecor" },
  stream_freeze_decor: { field: "streamClientDecor", labelKey: "settings.streamClientDecor" },
  stretch: { field: "stretchEnabled", labelKey: "settings.stretch" },
  ui_scaling: { field: "uiScaling", labelKey: "settings.uiScaling" },
  safe_area_padding: { field: "safeAreaPaddingEnabled", labelKey: "settings.safeAreaPadding" },
  latency_overlay: { field: "latencyOverlay", labelKey: "settings.latencyOverlay" },
  confirm_tap: { field: "confirmTap", labelKey: "settings.confirmTap" },
  tap_to_focus: { field: "tapToFocus", labelKey: "settings.tapFocus" },
  raise_held_card: { field: "raiseHeldCard", labelKey: "settings.raiseCard" },
  unfocus_on_release: { field: "unfocusOnRelease", labelKey: "settings.unfocus" },
  raise_hand_cards: { field: "raiseHandCards", labelKey: "settings.raiseHand" },
  audio: { field: "audio", labelKey: "settings.audio" },
  stage: { field: "stage", labelKey: "settings.stage" },
  text_method: { field: "textMethod", labelKey: "settings.textMethod" },
  stream_compressed_textures: { field: "streamCompressedTextures", labelKey: "settings.streamCompressedTextures" },
  stream_static_bg_mode: { field: "streamStaticBgMode", labelKey: "settings.streamStaticBgMode" },
  stream_receiver_worker: { field: "streamReceiverWorker", labelKey: "settings.streamReceiverWorker" },
  stream_low_latency_canvas: { field: "streamLowLatencyCanvas", labelKey: "settings.streamLowLatencyCanvas" },
  stream_low_latency_float_buffer: { field: "streamLowLatencyFloatBuffer", labelKey: "settings.streamLowLatencyFloatBuffer" },
  tween_replay: { field: "tweenReplay", labelKey: "settings.tweenReplay" },
  stream_tween_replay: { field: "streamClientTweens", labelKey: "settings.streamClientTweens" },
  backstop_occlusion: { field: "backstopOcclusion", labelKey: "settings.backstop" }
} as const satisfies Record<string, { field: keyof MirrorSettings; labelKey: MessageKey }>;

// The shared settings manifest is the source of the plain web defaults and slider bounds.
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

export function seatEnumSetting<const T extends string>(key: keyof typeof SEAT_SETTING_FIELDS, choices: readonly T[]): T {
  const setting = definitions.find(item => item.key === key);
  const value = choices.find(choice => choice === setting?.default);
  if (setting?.type !== "enum" || value === undefined) {
    throw new Error(`Missing enum seat setting: ${key}`);
  }
  return value;
}
