// The core's matched-list warnings about other languages, in plain words with the languages' names.
import { describe, expect, it } from "vitest";
import { createI18n } from "../src/i18n/i18n.js";
import { matchedWarningTexts } from "../src/editor/matchedWarnings.js";

describe("matched-list warnings", () => {
  it("names the languages that came along and the ones whose texts were replaced, in English", () => {
    const i18n = createI18n("en");
    expect(matchedWarningTexts([{ code: "languagesEntered", path: null, message: "The shared drafts of 'nb' entered the changeset", locales: ["nb"] }], i18n)).toEqual([
      "Norwegian Bokmål came along into the request too, because an entry with a matched list keeps its languages together.",
    ]);
    expect(matchedWarningTexts([{ code: "textsLost", path: "/fields/items", message: "texts lost", locales: ["sv"] }], i18n)).toEqual([
      "Texts in Swedish were replaced or removed. The version before is kept in History.",
    ]);
  });

  it("uses Norwegian names and leaves other warnings alone", () => {
    const i18n = createI18n("nb");
    expect(matchedWarningTexts([{ code: "languagesEntered", path: null, message: "x", locales: ["nb"] }], i18n)).toEqual([
      "Norsk bokmål ble med i forespørselen også, fordi en oppføring med en maktet liste holder språkene sammen.",
    ]);
    expect(matchedWarningTexts([{ code: "leasedBy", path: null, message: "Nora is editing.", locales: null }], i18n)).toEqual([]);
  });
});
