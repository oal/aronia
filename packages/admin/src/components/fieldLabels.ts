import type { I18n } from "../i18n/i18n.js";
import { FILE_FIELD } from "../model/form.js";

/** The UI's own labels for fields the model doesn't label: the built-in slug, and a file field ("File"). */
export function builtInLabel(t: I18n["t"]): (key: string) => string | null {
  return (key) => (key === "slug" ? t("field.slug") : key === FILE_FIELD ? t("field.file") : null);
}
