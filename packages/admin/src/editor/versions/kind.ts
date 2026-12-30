// What a version is, in words. Holds no rule.
import type { I18n } from "../../i18n/i18n.js";
import type { PlainKey } from "../../i18n/types.js";
import type { Version } from "./versionPage.js";

const REASONS: { readonly [reason: string]: PlainKey } = {
  save: "history.reason.save",
  autosave: "history.reason.autosave",
  review: "history.reason.review",
  discard: "history.reason.discard",
};

/** "Published", "Saved version", "Autosave", … */
export function versionKind(v: Pick<Version, "kind" | "reason">, { t }: Pick<I18n, "t">): string {
  if (v.kind === "published") return t("history.kind.published");
  const key = v.reason ? REASONS[v.reason] : undefined;
  return key ? t(key) : t("history.kind.checkpoint");
}
