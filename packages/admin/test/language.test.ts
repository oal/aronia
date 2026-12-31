// The shared UI-language cases (tests/fixtures/languages), also run by the core's tests (LanguageFixtureTests): the
// admin's pickLanguage gives what UiLanguages.Negotiate gives.
import { readFileSync } from "node:fs";
import { dirname, join } from "node:path";
import { fileURLToPath } from "node:url";
import { describe, expect, it } from "vitest";
import { BUNDLED_LANGUAGES } from "../src/i18n/i18n.js";
import { pickLanguage } from "../src/i18n/language.js";

const file = join(dirname(fileURLToPath(import.meta.url)), "../../../tests/fixtures/languages/cases.json");
const fixtures = JSON.parse(readFileSync(file, "utf8")) as {
  cases: { preference: string | null; browser: string[]; acceptLanguage: string; language: string }[];
};

describe("the UI language, as the host negotiates it", () => {
  it.each(fixtures.cases.map((c) => [c.preference, c.browser, c.language] as const))("%j with %j is %j", (preference, browser, language) => {
    expect(pickLanguage(preference, browser, BUNDLED_LANGUAGES)).toBe(language);
  });
});
