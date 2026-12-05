import { displaySpaceLayout } from "@/mirror/stageFit";
import { uiScalingEnabled } from "@/mirror/uiScaling";

import {
  createTextScaleRules, resolveTextScaleDecls as resolveDecls,
  ruleSpecificity, TEXT_SCALE_BASE_RESET, TEXT_SCALE_CLASS_PREFIX
} from "@/mirror/textScaleRules";
export * from "@/mirror/textScaleRules";

/**
 * LAYOUT SPACE for the GENERATED SHEET (stageFit.ts) — and the one place that cannot use `pxCss`.
 *
 * This sheet is built ONCE at install and never rebuilt, so it cannot bake a factor that changes on every resize.
 * Its absolute px therefore go through a CSS variable instead: `MirrorView` publishes `--mirror-layout-scale` on
 * `.mirror-stage` (the ancestor of every element this sheet matches) on the display arm, and the browser re-resolves
 * the `calc()` for free when it moves.
 *
 * On the DEFAULT arm this returns the bare literal, so the generated sheet is byte-for-byte what it has always been.
 *
 * Only the few genuinely ABSOLUTE lengths need it. Everything else in the table is `em`, a ratio or a unitless
 * `scale()`, all of which follow the already-converted `font-size` on their own.
 */
function layoutPx(value: number): string {
  return displaySpaceLayout() ? `calc(${value}px * var(--mirror-layout-scale, 1))` : `${value}px`;
}

export const TEXT_SCALE_RULES = createTextScaleRules(layoutPx);

export function resolveTextScaleDecls(sceneFile: string | null, nodePath: string | null) {
  return resolveDecls(sceneFile, nodePath, TEXT_SCALE_RULES);
}

function declBlock(decls: Record<string, string>): string {
  return Object.entries(decls)
    .map(([prop, value]) => `${prop}: ${value};`)
    .join(" ");
}

/**
 * The class-keyed stylesheet, generated from the table. Rules are emitted in (specificity ASC, table order ASC)
 * order: every generated selector is a single class (0,1,0), so "later wins" reproduces exactly what the attribute
 * sheet's higher-specificity overrides did. The `> .mirror-text` companions are emitted alongside their owner (they
 * only ever compete with each other, so the same ordering holds for them).
 */
export function buildTextScaleClassCss(): string {
  const ordered = TEXT_SCALE_RULES.map((rule, index) => ({ rule, index })).sort(
    (a, b) => ruleSpecificity(a.rule) - ruleSpecificity(b.rule) || a.index - b.index
  );
  const lines: string[] = [TEXT_SCALE_BASE_RESET];
  for (const { rule } of ordered) {
    const sel = `.${TEXT_SCALE_CLASS_PREFIX}${rule.key}`;
    if (rule.self) {
      lines.push(`${sel} { ${declBlock(rule.self)} }`);
    }
    if (rule.text) {
      lines.push(`${sel} > .mirror-text { ${declBlock(rule.text)} }`);
    }
  }
  return lines.join("\n");
}

export const TEXT_SCALE_STYLE_ID = "mirror-text-scale";

// THE TEXT HALF OF THE READABILITY-SCALING MASTER SWITCH (`mirrorSettings.uiScaling` / `?uiScale=off`). Two
// consumers use the same product setting because the two backends deliver this table differently:
//
//   * DOM — the generated sheet is ONE `<style id=mirror-text-scale>`, so the switch simply `disabled`s it. That
//     is why the `mirror-ts-*` classes stay stamped on the elements: with no rules to match they are inert, and
//     re-enabling is instant and total (no re-walk, no re-stamp — an element's classes are resolved once at
//     createEl and could not be revisited cheaply anyway).
//   * CANVAS — a rasterizer has no stylesheet, so its `resolveTextScaleDecls` consumer asks `textScaleEnabled()`
//     and lays the label out at the game's own px. It needs a rebuild to be seen, which MirrorView forces.
//
/** Is the per-label text-scale table in force? */
export function textScaleEnabled(): boolean {
  return uiScalingEnabled();
}

/**
 * Point the installed sheet at the current answer — the DOM half of the switch, called by the renderer's
 * `setUiScaling` right after it moves the master flag. No-op before installation.
 */
export function syncTextScaleSheet(): void {
  if (typeof document === "undefined") {
    return;
  }
  const style = document.getElementById(TEXT_SCALE_STYLE_ID);
  if (style instanceof HTMLStyleElement) {
    style.disabled = !textScaleEnabled();
  }
}

let installed = false;

/**
 * Install the generated class-keyed text-scale sheet. Idempotent.
 */
export function installTextScaleSheet(): void {
  if (installed || typeof document === "undefined") {
    return;
  }
  installed = true;
  const style = document.createElement("style");
  style.id = TEXT_SCALE_STYLE_ID;
  style.textContent = buildTextScaleClassCss();
  // Installed either way, `disabled` when the switch is off: the sheet is what the switch flips, so it has to
  // exist before the first flip (and a page that loads with the switch off must not paint one scaled frame).
  style.disabled = !textScaleEnabled();
  document.head.appendChild(style);
}

export function __resetTextScaleSheetForTest(): void {
  installed = false;
  document.getElementById(TEXT_SCALE_STYLE_ID)?.remove();
}
