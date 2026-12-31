// How the times an entry comes off the site are written, the same wherever the editor says them.
import type { I18n } from "../../i18n/i18n.js";
import type { EndTime } from "../../model/publishUntil.js";
import { formatHere } from "../../pages/changeset/zones.js";

/** One time, with its language where it is one's alone. */
export function endText({ locale, at }: { locale: string | null; at: string }, { t, lang, languageName }: Pick<I18n, "t" | "lang" | "languageName">): string {
  const when = formatHere(at, lang);
  return locale === null ? when : t("publishUntil.locale", { language: languageName(locale), when });
}

export function endsText(ends: readonly { locale: string | null; at: string | null }[], i18n: Pick<I18n, "t" | "lang" | "languageName" | "list">): string {
  return i18n.list(ends.filter((e): e is EndTime => e.at !== null).map((e) => endText(e, i18n)));
}
