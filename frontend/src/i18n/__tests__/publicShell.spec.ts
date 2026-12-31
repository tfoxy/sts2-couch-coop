// @vitest-environment node
import { readFileSync } from "node:fs";
import { join } from "node:path";
import vm from "node:vm";

import { describe, expect, it } from "vitest";

import { bootLocale, bootText } from "@/boot/localize";

const root = process.cwd();
const read = (path: string): string => readFileSync(join(root, path), "utf8");

function selectInlineManifest(path: string, search: string, languages: string[]): { lang: string; href: string } {
  const script = read(path).match(/<script>\s*([\s\S]*?)<\/script>/)?.[1];
  if (!script) throw new Error(`missing inline locale selector in ${path}`);
  const documentElement = { lang: "en" };
  const manifest = { href: "/manifest.webmanifest" };
  vm.runInNewContext(script, {
    URLSearchParams,
    location: { search },
    navigator: { languages, language: languages[0] ?? "" },
    document: { documentElement, getElementById: () => manifest }
  });
  return { lang: documentElement.lang, href: manifest.href };
}

describe("public-origin localization shell", () => {
  it("uses the Vue-free bootstrap catalog for its immediately visible labels", () => {
    expect(bootLocale("", { languages: ["fr", "zh-CN", "en"] } as unknown as Navigator)).toBe("fr");
    expect(bootText("zh-Hans", "boot.starting")).toBe("正在启动…");
    expect(bootText("zh-Hans", "boot.connect")).toBe("连接游戏");
    expect(bootText("zh-Hans", "boot.gameAddress")).toBe("游戏地址");
  });

  it("leaves installation and manifest selection to the Website", () => {
    const legacy = read("index.html");
    expect(legacy).toContain('<base href="/legacy/"');
    expect(legacy).not.toMatch(/manifest|apple-mobile-web-app|apple-touch-icon/);
    expect(read("src/main.ts")).not.toContain("installServiceWorker");
    expect(read("pages/index.html")).toContain('id="couchcoop-manifest"');
    expect(selectInlineManifest("pages/index.html", "?lang=fr", ["zh-CN", "en"]))
      .toEqual({ lang: "fr", href: "/manifest.fr.webmanifest" });
    expect(selectInlineManifest("pages/index.html", "?lang=en", ["zh-CN"]))
      .toEqual({ lang: "en", href: "/manifest.webmanifest" });
    expect(selectInlineManifest("pages/index.html", "?lang=invalid", ["zh-TW", "en", "fr"]).lang).toBe("en");
    expect(selectInlineManifest("pages/index.html", "", ["zh-CN"]).lang).toBe("zh-Hans");
  });

  it("keeps the Website's localized install manifest and worker", () => {
    const manifest = JSON.parse(read("pages/public/manifest.zh-Hans.webmanifest")) as Record<string, string>;
    expect(manifest.start_url).toBe("/");
    expect(manifest.id).toBe("/");
    expect(manifest.description).toContain("《杀戮尖塔2》");
    expect(read("pages/public/sw.js")).toContain('"/manifest.zh-Hans.webmanifest"');
  });
});
