// The parts of an earlier version (docs/spec/13-admin.md#saving): a version holds one part, and an entry in a language is two, the
// language's text and the shared fields. entries.versions with `together` names the versions that are the entry as it was then
// (`whole`), so the history shows one row and brings back both. Holds no rule: which version each part had is the core's answer.
import type { FormModel } from "../../model/form.js";
import { topField } from "../../model/diff.js";
import { fieldNameOf } from "../../components/FieldDiff.js";
import type { I18n } from "../../i18n/i18n.js";
import type { Version } from "./versionPage.js";

export type VersionPart = NonNullable<Version["whole"]>[number];

/** The versions a moment is made of, the one it is listed as first. */
export function partsOf(version: Version): readonly VersionPart[] {
  return version.whole ?? [{ id: version.id, number: version.number, locale: version.locale, current: version.current, made: true, first: false, changedFields: [] }];
}

/** Whether it is the entry as it is on the site now. */
export function isLive(version: Version): boolean {
  return version.kind === "published" && partsOf(version).every((p) => p.current);
}

/** A field name takes this many places in a row before the rest are counted. */
const NAMED = 3;

/** What was changed when it was saved or published, in words; null where the host didn't say. */
export function changedText(version: Version, model: FormModel, type: string, { t, list }: Pick<I18n, "t" | "list">): string | null {
  if (!version.whole) return null;
  const made = version.whole.filter((p) => p.made);
  if (made.every((p) => p.first) && version.whole.length === made.length) return t("history.first");
  const names = [...new Set(made.flatMap((p) => p.changedFields.map(topField)))].map((f) => fieldNameOf(model, type, f, t));
  if (names.length === 0) return t("history.unchanged");
  const fields = names.length > NAMED + 1 ? [...names.slice(0, NAMED), t("history.moreFields", { count: names.length - NAMED })] : names;
  return t("history.changed", { fields: list(fields) });
}
