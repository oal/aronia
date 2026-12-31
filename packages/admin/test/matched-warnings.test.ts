// The core's matched-list warnings about other languages, in plain words with the languages' names.
import { describe, expect, it } from "vitest";
import { createI18n } from "../src/i18n/i18n.js";
import { matchedWarningTexts } from "../src/editor/matchedWarnings.js";

describe("matched-list warnings", () => {
  it("names the languages that came along and the ones whose texts were replaced, in English", () => {
    const i18n = createI18n("en");
    expect(matchedWarningTexts([{ code: "languagesEntered", path: null, message: "The shared drafts of 'nb' entered the changeset", locales: ["nb"] }], i18n)).toEqual([
      "Drafts in Norwegian Bokmål will also move into this request. All drafted languages of an entry move together.",
    ]);
    expect(matchedWarningTexts([{ code: "textsLost", path: "/fields/items", message: "texts lost", locales: ["sv"] }], i18n)).toEqual([
      "Some content in Swedish is replaced or removed. Previous content is preserved in History or the published version.",
    ]);
  });

  it("uses Norwegian names and leaves other warnings alone", () => {
    const i18n = createI18n("nb");
    expect(matchedWarningTexts([{ code: "languagesEntered", path: null, message: "x", locales: ["nb"] }], i18n)).toEqual([
      "Utkast på Norsk bokmål flyttes også til forespørselen. Alle utkast-språk for en oppføring flyttes samlet.",
    ]);
    expect(matchedWarningTexts([{ code: "textsKept", path: "/fields/items", message: "kept", locales: ["nb"] }], i18n)).toEqual([
      "Endringer gjort senere på Norsk bokmål ble beholdt.",
    ]);
    expect(matchedWarningTexts([{ code: "textsNotRestored", path: "/fields/items", message: "gone", locales: ["nb"] }], i18n)).toEqual([
      "Versjonen for Norsk bokmål er borte, så de gjenopprettede elementene har ingen tekst.",
    ]);
    expect(matchedWarningTexts([{ code: "leasedBy", path: null, message: "Nora is editing.", locales: null }], i18n)).toEqual([]);
    expect(i18n.t("matched.undoNotRestored", { languages: i18n.languageName("nb") })).toBe(
      "Gjenopprettet uten tekst på Norsk bokmål. Den versjonen er borte, så teksten kan ikke hentes tilbake.",
    );
  });

  it("says in English when a language changed since and when its texts couldn't be brought back", () => {
    const i18n = createI18n("en");
    expect(matchedWarningTexts([{ code: "textsKept", path: "/fields/items", message: "kept", locales: ["nb"] }], i18n)).toEqual([
      "Changes made later in Norwegian Bokmål were kept.",
    ]);
    expect(matchedWarningTexts([{ code: "textsNotRestored", path: "/fields/items", message: "gone", locales: ["nb"] }], i18n)).toEqual([
      "The version for Norwegian Bokmål is gone, so the restored items have no text.",
    ]);
  });
});
