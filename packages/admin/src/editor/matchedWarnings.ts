// The core's matched-list warnings about other languages, in plain words with the languages' names: when a
// language enters a changeset together with the entry's others (`languagesEntered`), or texts were replaced while
// keeping the languages alike (`textsLost`).
import type { I18n } from "../i18n/i18n.js";

export interface MatchedWarning {
  code: string;
  path?: string | null | undefined;
  message: string;
  locales?: readonly string[] | null | undefined;
}

/** The warnings about other languages as sentences in the UI language; warnings it doesn't know are left to their caller. */
export function matchedWarningTexts(warnings: readonly MatchedWarning[] | null | undefined, i18n: Pick<I18n, "t" | "list" | "languageName">): string[] {
  const out: string[] = [];
  const texts = {
    languagesEntered: "changeset.warning.languagesEntered",
    textsLost: "changeset.warning.textsLost",
    textsKept: "changeset.warning.textsKept",
    textsNotRestored: "changeset.warning.textsNotRestored",
  } as const;
  for (const warning of warnings ?? []) {
    if (!(warning.code in texts)) continue;
    const key = texts[warning.code as keyof typeof texts];
    const locales = (warning.locales ?? []).filter((locale): locale is string => typeof locale === "string" && locale.length > 0);
    if (locales.length === 0) {
      out.push(warning.message);
      continue;
    }
    const languages = i18n.list(locales.map((locale) => i18n.languageName(locale)));
    out.push(i18n.t(key, { languages }));
  }
  return [...new Set(out)];
}
