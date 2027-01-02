// The Forms section's own texts: every key and placeholder in all six languages, its plurals match each language's
// rules, the section's titles match the host's declaration, and the note on deleting a form is gone.
import { describe, expect, it } from "vitest";
import { formsMessages } from "../src/messages.js";
import { formsText } from "./formsText.js";

type FormMessage = string | Readonly<Record<string, string>>;

const placeholders = (message: FormMessage): string[] => {
  const texts = typeof message === "string" ? [message] : Object.values(message);
  return [...new Set(texts.flatMap((text) => [...text.matchAll(/\{(\w+)\}/g)].map((m) => m[1]!)))].sort();
};

const languages = ["en", "nb", "da", "sv", "de", "fr"] as const;

/** The section's title in each UI language, as Aronia.Forms's AddForms declares it. */
const titles: Readonly<Record<string, string>> = {
  en: "Forms",
  nb: "Skjema",
  da: "Formularer",
  sv: "Formulär",
  de: "Formulare",
  fr: "Formulaires",
};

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

  it("names the section with the host's title in every UI language", () => {
    for (const language of languages) {
      const catalog = formsMessages[language] as unknown as Readonly<Record<string, FormMessage>>;
      expect(catalog["forms.title"], language).toBe(titles[language]);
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
