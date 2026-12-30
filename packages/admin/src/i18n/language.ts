// Choosing the UI language (docs/spec/13-admin.md#choosing-the-language): the person's preference
// (users.setPreferences, as access.mine reports it), else the browser's languages in their order among the shipped
// ones, with no and nn counted as nb, else English.

/** Languages a browser may ask for that read as a shipped one: Norwegian without a written standard, and Nynorsk, read Bokmål. */
const ALIASES: { readonly [primary: string]: string } = { no: "nb", nn: "nb" };

/**
 * The language to show, from the person's preference, the browser's languages in their order (`navigator.languages`),
 * and the shipped languages (the host's list in `aronia-config`). A browser tag counts by its primary subtag
 * (`nb-NO` is `nb`), and `no` and `nn` count as `nb` in the browser's order. The core's `UiLanguages.Negotiate` reads
 * Accept-Language the same way; tests/fixtures/languages/cases.json, which both test suites run, keeps the two the same.
 */
export function pickLanguage(preference: string | null | undefined, browser: readonly string[], shipped: readonly string[]): string {
  const fallback = shipped.includes("en") ? "en" : (shipped[0] ?? "en");
  if (preference && shipped.includes(preference)) return preference;
  for (const tag of browser) {
    const primary = tag.trim().toLowerCase().split(/[-_]/)[0] ?? "";
    const language = ALIASES[primary] ?? primary;
    if (shipped.includes(language)) return language;
  }
  return fallback;
}
