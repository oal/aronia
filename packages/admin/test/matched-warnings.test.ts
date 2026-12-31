// The core's matched-list warnings about other languages, in plain words with the languages' names.
import { describe, expect, it } from "vitest";
import { createI18n } from "../src/i18n/i18n.js";
import { matchedWarningTexts } from "../src/editor/matchedWarnings.js";

describe("matched-list warnings", () => {
  it("names the languages that came along and the ones whose texts were replaced, in English", () => {
    const i18n = createI18n("en");
    expect(matchedWarningTexts([{ code: "languagesEntered", path: null, message: "The shared drafts of 'nb' entered the changeset", locales: ["nb"] }], i18n)).toEqual([
      "The request also gets the drafts in Norwegian Bokmål. When this entry goes into a request, all its languages with a draft go in together.",
    ]);
    expect(matchedWarningTexts([{ code: "textsLost", path: "/fields/items", message: "texts lost", locales: ["sv"] }], i18n)).toEqual([
      "Some of the content in Swedish is replaced or removed. What was there is in History or in the published version.",
    ]);
  });

  it("uses Norwegian names and leaves other warnings alone", () => {
    const i18n = createI18n("nb");
    expect(matchedWarningTexts([{ code: "languagesEntered", path: null, message: "x", locales: ["nb"] }], i18n)).toEqual([
      "Forespørselen får også med utkastene på Norsk bokmål. Når denne oppføringen legges i en forespørsel, blir alle språk med et utkast med samtidig.",
    ]);
    expect(matchedWarningTexts([{ code: "leasedBy", path: null, message: "Nora is editing.", locales: null }], i18n)).toEqual([]);
  });
});
