// Choosing the UI language (docs/spec/13-admin.md#choosing-the-language): the person's preference
// (users.setPreferences, as access.mine reports it), else the browser's languages among the shipped ones, else English.

/** Languages a browser may ask for that read as a shipped one: Norwegian without a written standard, and Nynorsk, read Bokmål. */
const ALIASES: { readonly [primary: string]: string } = { no: "nb", nn: "nb" };

/**
 * The language to show, from the person's preference, the browser's languages in their order (`navigator.languages`),
 * and the shipped languages (the host's list in `aronia-config`). A browser tag counts by its primary subtag
 * (`nb-NO` is `nb`); an exact match anywhere in the browser's list wins over an alias.
 */
export function pickLanguage(preference: string | null | undefined, browser: readonly string[], shipped: readonly string[]): string {
  const fallback = shipped.includes("en") ? "en" : (shipped[0] ?? "en");
  if (preference && shipped.includes(preference)) return preference;
  const primaries = browser.map((tag) => tag.toLowerCase().split(/[-_]/)[0] ?? "");
  for (const primary of primaries) if (shipped.includes(primary)) return primary;
  for (const primary of primaries) {
    const alias = ALIASES[primary];
    if (alias !== undefined && shipped.includes(alias)) return alias;
  }
  return fallback;
}
