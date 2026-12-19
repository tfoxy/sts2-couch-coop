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
        "settings.help.streamClientDecor", "settings.help.streamClientTweens", "settings.streamReceiverWorker",
        "settings.help.streamReceiverWorker", "settings.streamLowLatencyCanvas", "settings.help.streamLowLatencyCanvas",
        "settings.streamLowLatencyFloatBuffer", "settings.help.streamLowLatencyFloatBuffer",
        "settings.streamCompressedTextures", "settings.help.streamCompressedTextures"] as const) {
        expect(catalog[key].trim(), `${locale}: ${key}`).not.toBe("");
        if (locale !== "en") expect(catalog[key], `${locale}: ${key}`).not.toBe(en[key]);
      }
    }
  });

  it("explains the default and the effect on the game screen in every raw stream spine stills help string", () => {
    const screenHelp = {
      en: "This setting is off by default. If the game you're watching is also shown on a TV or monitor, turning it on freezes character animations on that screen too.",
      "zh-Hans": "此设置默认关闭。如果你正在观看的游戏也显示在电视或显示器上，开启后，那个屏幕上的角色动画也会定格。",
      de: "Diese Einstellung ist standardmäßig aus. Wenn das Spiel auch auf einem Fernseher oder Monitor angezeigt wird, werden die Charakteranimationen beim Einschalten auch auf diesem Bildschirm eingefroren.",
      "es-419": "Esta opción está desactivada de forma predeterminada. Si el juego que estás viendo también se muestra en un televisor o monitor, al activarla las animaciones de los personajes también se congelan en esa pantalla.",
      "es-ES": "Esta opción está desactivada de forma predeterminada. Si el juego que estás viendo también se muestra en un televisor o monitor, al activarla las animaciones de los personajes también se congelan en esa pantalla.",
      fr: "Ce réglage est désactivé par défaut. Si le jeu que vous regardez est aussi affiché sur un téléviseur ou un moniteur, l’activer fige aussi les animations des personnages sur cet écran.",
      it: "Questa impostazione è disattivata per impostazione predefinita. Se il gioco che stai guardando è visualizzato anche su un televisore o un monitor, attivandola le animazioni dei personaggi si bloccano anche su quello schermo.",
      ja: "この設定はデフォルトでオフです。視聴中のゲームがテレビやモニターにも表示されている場合、オンにすると、その画面でもキャラクターのアニメーションが静止します。",
      ko: "이 설정은 기본적으로 꺼져 있습니다. 보고 있는 게임이 TV나 모니터에도 표시되는 경우, 켜면 해당 화면에서도 캐릭터 애니메이션이 멈춥니다.",
      pl: "To ustawienie jest domyślnie wyłączone. Jeśli oglądana gra jest też wyświetlana na telewizorze lub monitorze, po włączeniu animacje postaci zatrzymają się również na tym ekranie.",
      "pt-BR": "Esta opção vem desativada por padrão. Se o jogo que você está vendo também for exibido em uma TV ou monitor, ao ativá-la as animações dos personagens também ficam congeladas nessa tela.",
      ru: "Эта настройка по умолчанию выключена. Если игра, которую вы смотрите, также отображается на телевизоре или мониторе, при включении анимации персонажей на этом экране тоже замрут.",
      th: "การตั้งค่านี้ปิดไว้ตามค่าเริ่มต้น หากเกมที่คุณกำลังดูแสดงบนทีวีหรือจอภาพด้วย การเปิดใช้งานจะทำให้แอนิเมชันของตัวละครบนหน้าจอนั้นหยุดนิ่งด้วย",
      tr: "Bu ayar varsayılan olarak kapalıdır. İzlediğiniz oyun bir televizyonda veya monitörde de gösteriliyorsa, ayarı açarsanız karakter animasyonları o ekranda da donar."
    } satisfies Record<keyof typeof messages, string>;
    for (const [locale, help] of Object.entries(screenHelp)) {
      const catalog = locale === "en" ? en : locale === "zh-Hans" ? messages["zh-Hans"] : rawCatalogs[`../catalogs/${locale}.json`];
      expect(catalog["settings.help.streamFreezeSpines"], locale).toContain(help);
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

  it("ships localized run-complete copy in every raw catalogue", () => {
    for (const [locale, catalog] of Object.entries({ ...rawCatalogs, zhHans: messages["zh-Hans"] })) {
      expect(catalog["seat.finished"]?.trim(), locale).toBeTruthy();
      expect(catalog["seat.finished"], locale).not.toBe(en["seat.finished"]);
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
