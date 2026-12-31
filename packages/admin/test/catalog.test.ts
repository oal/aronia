import { describe, expect, it } from "vitest";
import { catalogs, createI18n } from "../src/i18n/i18n.js";
import { pickLanguage } from "../src/i18n/language.js";
import type { Message } from "../src/i18n/types.js";

const placeholders = (message: Message): string[] => {
  const texts = typeof message === "string" ? [message] : Object.values(message).filter((v): v is string => typeof v === "string");
  return [...new Set(texts.flatMap((text) => [...text.matchAll(/\{(\w+)\}/g)].map((m) => m[1]!)))].sort();
};

describe("the message catalog", () => {
  const english: { readonly [key: string]: Message } = catalogs.en;
  for (const [language, catalog] of Object.entries(catalogs) as [string, { readonly [key: string]: Message }][]) {
    if (language === "en") continue;

    it(`${language} gives every English key, and no other`, () => {
      expect(Object.keys(catalog).filter((k) => !(k in english))).toEqual([]);
      expect(Object.keys(english).filter((k) => !(k in catalog))).toEqual([]);
    });

    it(`${language} keeps each message's placeholders and kind, with no empty text`, () => {
      const wrong: string[] = [];
      for (const [key, message] of Object.entries(english)) {
        const theirs = catalog[key]!;
        if (typeof theirs !== typeof message) wrong.push(`${key}: plural in one language only`);
        else if (placeholders(theirs).join() !== placeholders(message).join()) wrong.push(`${key}: {${placeholders(theirs).join("}{")}} vs {${placeholders(message).join("}{")}}`);
        const texts = typeof theirs === "string" ? [theirs] : Object.values(theirs);
        if (texts.some((t) => typeof t !== "string" || t.trim() === "")) wrong.push(`${key}: empty`);
      }
      expect(wrong).toEqual([]);
    });

    it(`${language} gives every plural form its language's rules use`, () => {
      const categories = new Intl.PluralRules(language).resolvedOptions().pluralCategories;
      const missing = Object.entries(catalog)
        .filter((e): e is [string, Exclude<Message, string>] => typeof e[1] !== "string")
        .flatMap(([key, forms]) => categories.filter((c) => !(c in forms)).map((c) => `${key}.${c}`));
      expect(missing).toEqual([]);
    });
  }

  it("English gives the plural forms English uses", () => {
    const categories = new Intl.PluralRules("en").resolvedOptions().pluralCategories;
    const missing = Object.entries(english)
      .filter((e): e is [string, Exclude<Message, string>] => typeof e[1] !== "string")
      .flatMap(([key, forms]) => categories.filter((c) => !(c in forms)).map((c) => `${key}.${c}`));
    expect(missing).toEqual([]);
  });
});

describe("t", () => {
  it("fills placeholders, picks plural forms and formats numbers in the language", () => {
    const en = createI18n("en");
    const nb = createI18n("nb");
    const da = createI18n("da");
    const sv = createI18n("sv");
    const de = createI18n("de");
    const fr = createI18n("fr");
    expect(en.t("review.count", { count: 1 })).toBe("1 entry.");
    expect(en.t("review.count", { count: 1200 })).toBe("1,200 entries.");
    expect(nb.t("review.count", { count: 1 })).toBe("1 oppføring.");
    expect(nb.t("review.count", { count: 3 })).toBe("3 oppføringer.");
    expect(nb.t("passkeys.added", { name: "Telefon" })).toBe("La til Telefon.");
    expect(da.t("review.count", { count: 1 })).toBe("1 post.");
    expect(da.t("review.count", { count: 3 })).toBe("3 poster.");
    expect(sv.t("review.count", { count: 1 })).toBe("1 post.");
    expect(sv.t("review.count", { count: 3 })).toBe("3 poster.");
    expect(de.t("review.count", { count: 1 })).toBe("1 Eintrag.");
    expect(de.t("review.count", { count: 3 })).toBe("3 Einträge.");
    expect(fr.t("review.count", { count: 1 })).toBe("1 entrée.");
    expect(fr.t("review.count", { count: 3 })).toBe("3 entrées.");
    expect(fr.t("review.count", { count: 1_000_000 })).toContain("entrées.");
  });

  it("formats relative times and lists in the language", () => {
    const now = Date.parse("2026-12-05T12:00:00Z");
    expect(createI18n("en").relative("2026-12-05T11:57:00Z", now)).toBe("3 minutes ago");
    expect(createI18n("nb").relative("2026-12-05T11:57:00Z", now)).toBe("for 3 minutter siden");
    expect(createI18n("en").relative("2026-12-07T12:00:00Z", now)).toBe("in 2 days");
    expect(createI18n("nb").list(["a", "b", "c"])).toBe("a, b og c");
  });
});

describe("pickLanguage", () => {
  const shipped = ["en", "nb", "da", "sv", "de", "fr"];
  it("takes the person's preference first", () => {
    expect(pickLanguage("nb", ["en-US"], shipped)).toBe("nb");
    expect(pickLanguage("da", ["en-US"], shipped)).toBe("da");
    expect(pickLanguage("sv", ["en-US"], shipped)).toBe("sv");
    expect(pickLanguage("de", ["en-US"], shipped)).toBe("de");
    expect(pickLanguage("fr", ["en-US"], shipped)).toBe("fr");
    expect(pickLanguage("en", ["nb-NO"], shipped)).toBe("en");
  });
  it("else the browser's languages in order, by their primary subtag", () => {
    expect(pickLanguage(null, ["nb-NO", "en"], shipped)).toBe("nb");
    expect(pickLanguage(null, ["da-DK", "en"], shipped)).toBe("da");
    expect(pickLanguage(null, ["sv-SE", "en"], shipped)).toBe("sv");
    expect(pickLanguage(null, ["de-AT", "en"], shipped)).toBe("de");
    expect(pickLanguage(null, ["fr-CA", "en"], shipped)).toBe("fr");
    expect(pickLanguage(null, ["es-ES", "nb", "en"], shipped)).toBe("nb");
    expect(pickLanguage(null, ["en-GB", "nb"], shipped)).toBe("en");
  });
  it("reads Norwegian without a written standard, and Nynorsk, as Bokmål in the browser's order", () => {
    expect(pickLanguage(null, ["no"], shipped)).toBe("nb");
    expect(pickLanguage(null, ["nn-NO", "es"], shipped)).toBe("nb");
    expect(pickLanguage(null, ["nn", "en"], shipped)).toBe("nb");
    expect(pickLanguage(null, ["en", "nn"], shipped)).toBe("en");
  });
  it("else English, and never a language the host doesn't ship", () => {
    expect(pickLanguage(null, ["es-ES", "ja"], shipped)).toBe("en");
    expect(pickLanguage("nb", ["nb-NO"], ["en"])).toBe("en");
    expect(pickLanguage("xx", [], shipped)).toBe("en");
  });
});

describe("messages that come from elsewhere", () => {
  it("say a browser that made no passkey in the UI language, and call passkeys passnøkler in nb", async () => {
    const { NoPasskeyError, ceremonyMessage } = await import("../src/webauthn.js");
    expect(ceremonyMessage(new NoPasskeyError(), createI18n("en"))).toBe("No passkey was created. Try again.");
    expect(ceremonyMessage(new NoPasskeyError(), createI18n("nb"))).toBe("Ingen passnøkkel ble opprettet. Prøv igjen.");
    const nb = Object.values(catalogs.nb).flatMap((m) => (typeof m === "string" ? [m] : Object.values(m)));
    expect(nb.filter((text) => typeof text === "string" && /tilgangsnøk/i.test(text))).toEqual([]);
  });

  it("formats scheduled times and weekdays in every shipped UI language", async () => {
    const { formatInZone, weekdayOf } = await import("../src/pages/changeset/zones.js");
    expect(weekdayOf("2026-12-08", "en")).toBe("Tuesday");
    expect(weekdayOf("2026-12-08", "nb")).toBe("tirsdag");
    expect(weekdayOf("2026-12-08", "da")).toBe("tirsdag");
    expect(weekdayOf("2026-12-08", "sv")).toBe("tisdag");
    expect(weekdayOf("2026-12-08", "de")).toBe("Dienstag");
    expect(weekdayOf("2026-12-08", "fr")).toBe("mardi");
    expect(formatInZone("2026-12-08T08:00:00Z", "Europe/Berlin", "de")).toContain("Dienstag");
    expect(formatInZone("2026-12-08T08:00:00Z", "Europe/Paris", "fr")).toContain("mardi");
    expect(formatInZone("2026-12-08T08:00:00Z", "Europe/Copenhagen", "da")).toContain("tirsdag");
    expect(formatInZone("2026-12-08T08:00:00Z", "Europe/Stockholm", "sv")).toContain("tisdag");
  });
});
