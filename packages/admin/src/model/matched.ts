// Matched lists as the admin sees them (docs/spec/03-content-model.md#components): one list of items in every
// language, each language keeping its own texts. The admin holds no rule here; it reads the model's marks to know
// which lists and fields are matched, and compares what other languages hold to ask or hint before a write.
import type { JsonValue } from "@aronia-cms/client";
import { isObject, type JsonObject } from "./diff.js";
import type { FieldDef, FormModel, TypeDef } from "./form.js";

/** Whether a type has a top-level matched list. */
export function hasMatchedList(type: TypeDef | undefined): boolean {
  return type !== undefined && type.fields.some((f) => f.matched);
}

/** Whether a top-level field is a matched list. */
export function isMatchedField(field: FieldDef | undefined): boolean {
  return field?.matched === true;
}

/** Whether a value is empty (nothing an editor would translate). */
export function isEmptyValue(value: JsonValue | undefined): boolean {
  if (value === null || value === undefined) return true;
  if (typeof value === "string") return value.trim().length === 0;
  if (Array.isArray(value)) return value.length === 0;
  if (isObject(value) && value["type"] === "doc" && Array.isArray(value["content"])) return value["content"].length === 0;
  return false;
}

function fieldsOf(model: FormModel, owner: { type: string } | { object: string }): readonly FieldDef[] {
  return "type" in owner ? (model.types.get(owner.type)?.fields ?? []) : (model.objects.get(owner.object)?.fields ?? []);
}

/**
 * Whether these fields hold a value of their own (per-language) rather than only item structure or invariant values.
 * It walks the model's field definitions, so nested matched lists and single components and plain objects inside a
 * matched item are read too, while an invariant value (whole) is skipped.
 */
export function fieldsHaveOwnTexts(model: FormModel, owner: { type: string } | { object: string }, values: JsonObject): boolean {
  for (const field of fieldsOf(model, owner)) {
    if (field.hidden || field.computed || field.matchedInvariant) continue;
    const value = values[field.key];
    if (isEmptyValue(value)) continue;
    if (field.kind === "components") {
      for (const item of Array.isArray(value) ? value : []) {
        if (!isObject(item)) continue;
        const sys = item["sys"];
        if (typeof item["ref"] === "string" || (isObject(sys) && typeof sys["ref"] === "string")) continue;
        const type = typeof item["type"] === "string" ? item["type"] : null;
        const fields = isObject(item["fields"]) ? item["fields"] : {};
        if (type !== null && fieldsHaveOwnTexts(model, { type }, fields)) return true;
      }
      continue;
    }
    if (field.kind === "objects") {
      const object = field.object ?? "";
      for (const item of Array.isArray(value) ? value : []) {
        if (!isObject(item)) continue;
        const fields = isObject(item["fields"]) ? item["fields"] : {};
        if (fieldsHaveOwnTexts(model, { object }, fields)) return true;
      }
      continue;
    }
    if (field.kind === "component") {
      if (!isObject(value)) continue;
      const sys = value["sys"];
      if (typeof value["ref"] === "string" || (isObject(sys) && sys["ref"] === "string")) continue;
      const type = typeof value["type"] === "string" ? value["type"] : null;
      const fields = isObject(value["fields"]) ? value["fields"] : {};
      if (type !== null && fieldsHaveOwnTexts(model, { type }, fields)) return true;
      continue;
    }
    if (field.kind === "object") {
      if (isObject(value) && field.object && fieldsHaveOwnTexts(model, { object: field.object }, value)) return true;
      continue;
    }
    if (field.kind === "boolean") {
      if (value === true) return true;
      continue;
    }
    if (typeof value === "number") {
      if (value !== 0) return true;
      continue;
    }
    return true;
  }
  return false;
}

/** Whether one component-list item holds texts of its own. */
export function componentItemHasOwnTexts(model: FormModel, item: JsonValue): boolean {
  if (!isObject(item)) return false;
  const sys = item["sys"];
  if (typeof item["ref"] === "string" || (isObject(sys) && typeof sys["ref"] === "string")) return false;
  const type = typeof item["type"] === "string" ? item["type"] : null;
  return type !== null && fieldsHaveOwnTexts(model, { type }, isObject(item["fields"]) ? item["fields"] : {});
}

/** Whether one plain-object-list item holds texts of its own. */
export function objectItemHasOwnTexts(model: FormModel, object: string, item: JsonValue): boolean {
  return isObject(item) && fieldsHaveOwnTexts(model, { object }, isObject(item["fields"]) ? item["fields"] : {});
}

/**
 * The languages among `others` whose item at `itemPath` holds texts of its own, in the order given. `kind` says which
 * list it is in: a component list reads the item's type, an object list the field's object.
 */
export function languagesWithItemTexts(
  model: FormModel,
  kind: "components" | "objects",
  object: string | null,
  itemPath: string,
  others: ReadonlyMap<string, JsonObject>,
  order: readonly string[],
  get: (fields: JsonObject, path: string) => JsonValue | undefined,
): string[] {
  const out: string[] = [];
  for (const locale of order) {
    const fields = others.get(locale);
    if (fields === undefined) continue;
    const item = get(fields, itemPath);
    if (item === undefined || item === null) continue;
    const has = kind === "components" ? componentItemHasOwnTexts(model, item) : objectItemHasOwnTexts(model, object ?? "", item);
    if (has) out.push(locale);
  }
  return out;
}

/** A language's item at a path as another language has it, for the hint beside an empty field. */
export function otherValueFor(fields: ReadonlyMap<string, JsonObject>, order: readonly string[], path: string, get: (fields: JsonObject, path: string) => JsonValue | undefined): { locale: string; value: JsonValue } | null {
  for (const locale of order) {
    const values = fields.get(locale);
    if (values === undefined) continue;
    const value = get(values, path);
    if (!isEmptyValue(value)) return { locale, value: value ?? null };
  }
  return null;
}

/** Missing texts per language, from the core's validation errors (only its `requiredMissing` in a variant). */
export function missingLocalesOf(errors: readonly { readonly code: string; readonly locale?: string | null }[]): Map<string, number> {
  const out = new Map<string, number>();
  for (const error of errors) {
    if (error.code !== "requiredMissing" || typeof error.locale !== "string" || error.locale.length === 0) continue;
    out.set(error.locale, (out.get(error.locale) ?? 0) + 1);
  }
  return out;
}
