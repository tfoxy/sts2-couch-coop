import { afterEach, describe, expect, it } from "vitest";

import { __resetComposerForTest, createBrowserI18n, installLocaleSync, plainTranslate, translate } from "@/i18n";
import { en, messages } from "@/i18n/messages";
import { negotiateLocale, localeOverride, selectLocale, supportedLocaleFor } from "@/i18n/locale";

const rawCatalogs = import.meta.glob<Record<string, string>>("../catalogs/*.json", { eager: true, import: "default" });

describe("browser locale negotiation", () => {
  it("uses navigator.languages in order before navigator.language", () => {
    expect(negotiateLocale({ languages: ["fr-FR", "zh_SG"], language: "en-US" })).toBe("fr");
    expect(negotiateLocale({ languages: ["zh-TW", "en-GB"], language: "zh-CN" })).toBe("en");
    expect(negotiateLocale({ languages: ["fr", "zh-CN", "en"] })).toBe("fr");
    expect(negotiateLocale({ languages: ["fr", "en", "zh-CN"] })).toBe("fr");
  });

  it("accepts Simplified aliases and never maps Traditional Chinese to Simplified", () => {
    for (const tag of ["zh", "ZH_cn", "zh-SG", "zh-Hans"]) expect(supportedLocaleFor(tag)).toBe("zh-Hans");
    for (const tag of ["zh-TW", "zh-HK", "zh-MO", "zh-Hant"]) expect(supportedLocaleFor(tag)).toBeNull();
  });

  it("falls back to English with absent globals and accepts only the QA override", () => {
    expect(negotiateLocale()).toBe("en");
    expect(localeOverride("?lang=zh-Hans")).toBe("zh-Hans");
    expect(localeOverride("?lang=zh-cn")).toBeNull();
    expect(localeOverride("?lang=es-419")).toBe("es-419");
    expect(selectLocale("?lang=en", { languages: ["zh-CN"] })).toBe("en");
    expect(selectLocale("?lang=fr", { languages: ["zh-CN"] })).toBe("fr");
    expect(supportedLocaleFor("es-MX")).toBe("es-419");
    expect(supportedLocaleFor("es-ES")).toBe("es-ES");
    expect(supportedLocaleFor("pt-PT")).toBeNull();
  });

  it("updates Vue and the html language on languagechange", () => {
    const listeners = new Map<string, () => void>();
    const win = {
      location: { search: "" },
      navigator: { languages: ["en"] },
      addEventListener: (name: string, callback: () => void) => listeners.set(name, callback),
      removeEventListener: (name: string) => listeners.delete(name)
    };
    const attrs = new Map<string, string>();
    const manifest = { href: "" };
    const i18n = { global: { locale: { value: "en" } } };
    const dispose = installLocaleSync(i18n as never, win as never, {
      documentElement: { setAttribute: (n: string, v: string) => attrs.set(n, v) },
      querySelector: () => manifest
    } as never);
    win.navigator.languages = ["zh-CN"];
    listeners.get("languagechange")?.();
    expect(i18n.global.locale.value).toBe("zh-Hans");
    expect(attrs.get("lang")).toBe("zh-Hans");
    expect(manifest.href).toBe("/manifest.zh-Hans.webmanifest");
    dispose();
  });
});

describe("catalogue integrity", () => {
  it("translates stream settings help in every locale", () => {
    for (const [locale, catalog] of Object.entries(messages)) {
      for (const key of ["settings.help.streamFreezeSpines", "settings.help.streamShaders", "settings.help.streamParticles",
        "settings.help.streamStaticBg", "settings.streamStaticBgMode", "settings.streamStaticBgClient",
        "settings.help.streamStaticBgMode", "settings.hostStream", "settings.streamClientDecor", "settings.streamClientTweens",
        "settings.help.streamClientDecor", "settings.help.streamClientTweens"] as const) {
        expect(catalog[key].trim(), `${locale}: ${key}`).not.toBe("");
        if (locale !== "en") expect(catalog[key], `${locale}: ${key}`).not.toBe(en[key]);
      }
    }
  });

  it("ships the screen restriction in every raw stream spine stills help string", () => {
    const restrictions = {
      en: "This setting is unavailable when the game you're watching is shown on a TV or monitor.",
      "zh-Hans": "如果你正在观看的游戏显示在电视或显示器上，此设置不可用。",
      de: "Diese Einstellung ist nicht verfügbar, wenn das Spiel, das du gerade ansiehst, auf einem Fernseher oder Monitor angezeigt wird.",
      "es-419": "Esta opción no está disponible si el juego que estás viendo se muestra en un televisor o monitor.",
      "es-ES": "Esta opción no está disponible si el juego que estás viendo se muestra en un televisor o monitor.",
      fr: "Ce réglage est indisponible lorsque le jeu que vous regardez est affiché sur un téléviseur ou un moniteur.",
      it: "Questa impostazione non è disponibile quando il gioco che stai guardando è visualizzato su un televisore o un monitor.",
      ja: "視聴中のゲームがテレビやモニターに表示されている場合、この設定は利用できません。",
      ko: "보고 있는 게임이 TV나 모니터에 표시되는 경우 이 설정을 사용할 수 없습니다.",
      pl: "To ustawienie jest niedostępne, gdy oglądana gra jest wyświetlana na telewizorze lub monitorze.",
      "pt-BR": "Esta opção não está disponível quando o jogo que você está vendo é exibido em uma TV ou monitor.",
      ru: "Эта настройка недоступна, если игра, которую вы смотрите, отображается на телевизоре или мониторе.",
      th: "ใช้การตั้งค่านี้ไม่ได้หากเกมที่คุณกำลังดูแสดงอยู่บนทีวีหรือจอภาพ",
      tr: "İzlediğiniz oyun bir televizyonda veya monitörde gösteriliyorsa bu ayar kullanılamaz."
    } satisfies Record<keyof typeof messages, string>;
    for (const [locale, restriction] of Object.entries(restrictions)) {
      const catalog = locale === "en" ? en : locale === "zh-Hans" ? messages["zh-Hans"] : rawCatalogs[`../catalogs/${locale}.json`];
      expect(catalog["settings.help.streamFreezeSpines"], locale).toContain(restriction);
    }
  });

  it("has exact nonblank key and placeholder parity", () => {
    expect(Object.keys(messages)).toHaveLength(14);
    for (const catalog of Object.values(messages)) {
      expect(Object.keys(catalog).sort()).toEqual(Object.keys(en).sort());
      for (const key of Object.keys(en) as Array<keyof typeof en>) {
        expect(en[key].trim(), key).not.toBe("");
        expect(catalog[key].trim(), key).not.toBe("");
        expect([...en[key].matchAll(/\{(\w+)\}/g)].map((match) => match[1]).sort())
          .toEqual([...catalog[key].matchAll(/\{(\w+)\}/g)].map((match) => match[1]).sort());
      }
    }
  });

  // The parity above reads `messages`, i.e. AFTER preservePlaceholders, which drops an unknown token and appends
  // the English one — and whose ASCII `\w` never even sees `{値}`, so that token rendered literally. Every
  // catalogue once shipped translated token names past it ({Wert}, {rótulo}, {ラベル}). Assert on what ships.
  it("ships every placeholder under its English name, in any alphabet", () => {
    expect(Object.keys(rawCatalogs)).toHaveLength(12);
    const tokens = (text: string) => [...new Set([...text.matchAll(/\{([^\s{}]+)\}/g)].map((match) => match[1]))].sort();
    for (const [file, catalog] of Object.entries({ ...rawCatalogs, zhHans: messages["zh-Hans"] })) {
      for (const key of Object.keys(en) as Array<keyof typeof en>) {
        expect(tokens(catalog[key] ?? ""), `${file} ${key}`).toEqual(tokens(en[key]));
      }
    }
  });

  it("translates host-access notices while preserving the Couch feature names", () => {
    for (const [locale, catalog] of Object.entries(messages)) {
      expect(catalog["hostAccess.couchPlayOff"], locale).toContain("Couch play");
      expect(catalog["hostAccess.couchPlayOff"], locale).toContain("Couch QR Code");
      if (locale !== "en") {
        expect(catalog["hostAccess.couchPlayOff"], locale).not.toBe(en["hostAccess.couchPlayOff"]);
        expect(catalog["hostAccess.wait"], locale).not.toBe(en["hostAccess.wait"]);
      }
    }
  });

  it("interpolates plain bootstrap strings without Vue", () => {
    expect(plainTranslate("zh-Hans", "picker.joinAs", { name: "Ada" })).toContain("Ada");
    expect(messages.en["picker.controllers"]).toContain("{count}");
  });

  it("uses vue-i18n composition interpolation and plural rules in the SPA", () => {
    const i18n = createBrowserI18n("?lang=zh-Hans", { languages: ["en"] });
    expect(translate("picker.controllers", { count: 1 }, 1)).toBe("1 个控制器");
    (i18n.global.locale as { value: string }).value = "en";
    expect(translate("picker.controllers", { count: 2 }, 2)).toBe("2 controllers");
  });
});
afterEach(() => {
  __resetComposerForTest();
});
