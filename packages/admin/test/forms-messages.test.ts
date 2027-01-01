// The Forms section's own texts: every key and placeholder in all six languages, its plurals match each language's
// rules, the generic copies keep the admin's words, and the admin's catalogs keep only the section's name for Forms.
import { describe, expect, it } from "vitest";
import { formsMessages } from "../src/pages/forms/messages.js";
import { catalogs } from "../src/i18n/i18n.js";
import { formsText } from "./formsText.js";

type FormMessage = string | Readonly<Record<string, string>>;

const placeholders = (message: FormMessage): string[] => {
  const texts = typeof message === "string" ? [message] : Object.values(message);
  return [...new Set(texts.flatMap((text) => [...text.matchAll(/\{(\w+)\}/g)].map((m) => m[1]!)))].sort();
};

const languages = ["en", "nb", "da", "sv", "de", "fr"] as const;

describe("the Forms section's texts", () => {
  const english = formsMessages.en as unknown as Readonly<Record<string, FormMessage>>;

  it("has all six languages, with the same keys as English", () => {
    expect(Object.keys(formsMessages)).toEqual([...languages]);
    for (const language of languages) {
      const catalog = formsMessages[language] as unknown as Readonly<Record<string, FormMessage>>;
      expect(Object.keys(catalog).filter((key) => !(key in english)), language).toEqual([]);
      expect(Object.keys(english).filter((key) => !(key in catalog)), language).toEqual([]);
    }
  });

  it("has every placeholder and kind in every language, with no empty text", () => {
    for (const language of languages) {
      if (language === "en") continue;
      const catalog = formsMessages[language] as unknown as Readonly<Record<string, FormMessage>>;
      const wrong: string[] = [];
      for (const [key, message] of Object.entries(english)) {
        const theirs = catalog[key];
        if (theirs === undefined) {
          wrong.push(`${key}: missing`);
          continue;
        }
        if (typeof theirs !== typeof message) wrong.push(`${key}: plural in one language only`);
        else if (placeholders(theirs).join() !== placeholders(message).join()) wrong.push(`${key}: {${placeholders(theirs).join("}{")}} vs {${placeholders(message).join("}{")}}`);
        const texts = typeof theirs === "string" ? [theirs] : Object.values(theirs);
        if (texts.some((text) => typeof text !== "string" || text.trim() === "")) wrong.push(`${key}: empty`);
      }
      expect(wrong, language).toEqual([]);
    }
  });

  it("has every plural form each language's rules use", () => {
    const missing: string[] = [];
    for (const language of languages) {
      const catalog = formsMessages[language] as unknown as Readonly<Record<string, FormMessage>>;
      const categories = new Intl.PluralRules(language).resolvedOptions().pluralCategories;
      for (const [key, message] of Object.entries(catalog)) {
        if (typeof message === "string") continue;
        for (const category of categories) if (!(category in message)) missing.push(`${language}: ${key}.${category}`);
      }
    }
    expect(missing).toEqual([]);
  });

  it("keeps the admin's words for the section's title and the generic words it copies", () => {
    for (const language of languages) {
      const admin = catalogs[language];
      const catalog = formsMessages[language] as unknown as Readonly<Record<string, FormMessage>>;
      expect(catalog["forms.title"], language).toBe(admin["nav.forms"]);
      expect(catalog["forms.common.cancel"], language).toBe(admin["common.cancel"]);
      expect(catalog["forms.common.loading"], language).toBe(admin["common.loading"]);
      expect(catalog["forms.common.untitled"], language).toBe(admin["entry.untitled"]);
    }
  });

  it("takes every forms text out of the admin's catalogs, leaving the panel's name", () => {
    for (const language of languages) {
      const admin = catalogs[language];
      expect(Object.keys(admin).filter((key) => key.startsWith("forms.")), language).toEqual([]);
      expect(admin["nav.forms"].length, language).toBeGreaterThan(0);
    }
  });

  it("has no text left for the note on deleting a form", () => {
    for (const language of languages) {
      const catalog = formsMessages[language] as unknown as Readonly<Record<string, FormMessage>>;
      expect(Object.keys(catalog).filter((key) => key.startsWith("forms.deleteForm.")), language).toEqual([]);
    }
  });

  it("translates with the language's plural rules and numbers", () => {
    expect(formsText("en")("forms.unhandledLabel", { count: 1 })).toBe("unhandled");
    expect(formsText("nb")("forms.unhandledLabel", { count: 1 })).toBe("ubehandlet");
    expect(formsText("nb")("forms.unhandledLabel", { count: 26 })).toBe("ubehandlede");
    expect(formsText("en")("forms.deletedNote")).toContain("removed after the last one");
  });
});
