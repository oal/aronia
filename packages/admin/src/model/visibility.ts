// Who may read an entry, a field or a file, in the admin's words (docs/spec/13-admin.md#visibility-m20, M20-D). The
// core decides and enforces visibility (docs/spec/09-security.md#visibility-m20); this only names it: an entry's own
// visibility (`["public"]`, `["signedIn"]` or group keys, one of which admits a reader), an effective visibility as
// requirements that must all hold (each a list of names), and the groups by their labels from the manifest.
import type { I18n } from "../i18n/i18n.js";
import type { FormModel } from "./form.js";

export const PUBLIC = "public";
export const SIGNED_IN = "signedIn";
/** A field's visibility for authoring only: no Query API reader gets it. */
export const NOBODY = "nobody";

/** Requirements that must all hold, each a list of names one of which admits a reader; empty for public. */
export type Requirements = readonly (readonly string[])[];

/** The choice an editor makes: everyone, signed-in visitors, or some of the model's groups. */
export type VisibilityChoice = { kind: "public" } | { kind: "signedIn" } | { kind: "groups"; groups: readonly string[] };

/** Whether an own visibility (a list of names, or null) is public. */
export function isPublic(names: readonly string[] | null | undefined): boolean {
  return names == null || names.length === 0 || (names.length === 1 && names[0] === PUBLIC);
}

/** The choice an own visibility is. */
export function choiceOf(names: readonly string[] | null | undefined): VisibilityChoice {
  if (isPublic(names)) return { kind: "public" };
  if (names!.includes(SIGNED_IN)) return { kind: "signedIn" };
  return { kind: "groups", groups: names!.filter((n) => n !== PUBLIC) };
}

/** What entries.setVisibility takes for a choice. */
export function namesOf(choice: VisibilityChoice): string[] {
  switch (choice.kind) {
    case "public":
      return [PUBLIC];
    case "signedIn":
      return [SIGNED_IN];
    case "groups":
      return [...choice.groups];
  }
}

/** Whether two own visibilities are the same (order and duplicates aside). */
export function sameNames(a: readonly string[] | null | undefined, b: readonly string[] | null | undefined): boolean {
  const left = new Set(isPublic(a) ? [PUBLIC] : a);
  const right = new Set(isPublic(b) ? [PUBLIC] : b);
  return left.size === right.size && [...left].every((n) => right.has(n));
}

/** A group's label from the manifest (its translation, else its [VisibilityGroup] label, else its key). */
export function groupLabel(model: FormModel | undefined, key: string): string {
  return model?.groups?.find((g) => g.key === key)?.label ?? key;
}

/** One name in words: a group by its label, signed-in visitors, everyone, or nobody (not published). */
function nameLabel(name: string, model: FormModel | undefined, i18n: Pick<I18n, "t">): string {
  switch (name) {
    case PUBLIC:
      return i18n.t("visibility.everyone");
    case SIGNED_IN:
      return i18n.t("visibility.signedIn");
    case NOBODY:
      return i18n.t("visibility.nobody");
    default:
      return groupLabel(model, name);
  }
}

/** An own visibility in words: "Everyone", "Signed-in visitors", "Members or Staff". */
export function namesLabel(names: readonly string[] | null | undefined, model: FormModel | undefined, i18n: Pick<I18n, "t" | "listOr">): string {
  if (isPublic(names)) return i18n.t("visibility.everyone");
  return i18n.listOr(names!.map((n) => nameLabel(n, model, i18n)));
}

/** Requirements in words: "Everyone", or each requirement's alternatives, all of which must hold ("Members and Staff"). */
export function requirementsLabel(requirements: Requirements | null | undefined, model: FormModel | undefined, i18n: Pick<I18n, "t" | "list" | "listOr">): string {
  if (!requirements || requirements.length === 0) return i18n.t("visibility.everyone");
  return i18n.list(requirements.map((r) => namesLabel(r, model, i18n)));
}

/** Who a choice or requirements admit, inside a sentence ("readable by {who}"): everyone, signed-in visitors, Members. */
export function whoLabel(requirements: Requirements | null | undefined, model: FormModel | undefined, i18n: Pick<I18n, "t" | "list" | "listOr">): string {
  if (!requirements || requirements.length === 0) return i18n.t("visibility.who.everyone");
  if (requirements.length === 1 && requirements[0]!.length === 1 && requirements[0]![0] === SIGNED_IN) return i18n.t("visibility.who.signedIn");
  return requirementsLabel(requirements, model, i18n);
}

/** Requirements for an own visibility (a single requirement, or none for public). */
export function requirementsOf(names: readonly string[] | null | undefined): Requirements {
  return isPublic(names) ? [] : [names!];
}

/** Whether requirements restrict readers (anything but public). */
export function restricted(requirements: Requirements | null | undefined): boolean {
  return (requirements?.length ?? 0) > 0;
}

/** A field's visibility in words for its marker: "Members", "Signed-in visitors", or "Not published" for nobody. */
export function fieldVisibilityLabel(names: readonly string[], model: FormModel | undefined, i18n: Pick<I18n, "t" | "listOr">): string {
  if (names.includes(NOBODY)) return i18n.t("visibility.field.nobody");
  return i18n.t("visibility.field.only", { who: namesLabel(names, model, i18n) });
}

/** An entry that isn't a tree page (an asset, a type list's entry) by its own visibility and its type's minimum. */
export function ownRequirements(names: readonly string[] | null | undefined, type: string, model: FormModel | undefined): Requirements {
  const minimum = model?.types.get(type)?.visibility;
  return [...requirementsOf(names), ...requirementsOf(minimum)];
}
