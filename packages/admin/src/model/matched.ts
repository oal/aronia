// Matched lists as the admin sees them (docs/spec/03-content-model.md#components): one list of items in every
// language, each language keeping its own texts. The admin holds no rule here; it reads the model's marks to know
// which lists and fields are matched, and compares what other languages hold to ask or hint before a write.
import type { JsonValue } from "@aronia-cms/client";
import { isObject, isRichText, type JsonObject } from "./diff.js";
import type { FieldDef, FormModel, TypeDef } from "./form.js";
import { parsePath } from "./patch.js";

/** The one empty map for forms without another language to read. */
export const EMPTY_OTHER_VALUES: ReadonlyMap<string, JsonObject> = new Map();

/** Whether a type has a top-level matched list. */
export function hasMatchedList(type: TypeDef | undefined): boolean {
  return type !== undefined && type.fields.some((f) => f.matched);
}

/** Whether a rich text holds no words: its blocks are empty paragraphs only. */
function richTextIsEmpty(value: JsonObject & { content: JsonValue[] }): boolean {
  const hasContent = (nodes: JsonValue | undefined): boolean => {
    if (!Array.isArray(nodes)) return false;
    return nodes.some((node) => {
      if (!isObject(node)) return false;
      if (node["type"] === "text") return typeof node["text"] === "string" && node["text"].trim().length > 0;
      return hasContent(node["content"]);
    });
  };
  return value.content.every((block) => isObject(block) && block["type"] === "paragraph" && !hasContent(block["content"]));
}

/** Whether a value is empty, for the hint beside an empty field and the question before a removal. */
export function isEmptyValue(value: JsonValue | undefined): boolean {
  if (value === null || value === undefined) return true;
  if (typeof value === "string") return value.trim().length === 0;
  if (Array.isArray(value)) return value.length === 0;
  if (isRichText(value)) return richTextIsEmpty(value);
  return false;
}

/**
 * Whether a field path is inside a matched item's invariant value: the field at the end, or any field on the way
 * (an `[Invariant]` object, single component or nested list, whose contents are all invariant too).
 */
export function isInvariantPath(model: FormModel, type: TypeDef | undefined, values: JsonObject, path: string): boolean {
  if (type === undefined) return false;
  let fields: readonly FieldDef[] = type.fields;
  let current: JsonValue | undefined = values;
  let wrapped = false;
  let list: FieldDef | null = null;
  for (const segment of parsePath(path)) {
    if ("key" in segment) {
      if (!Array.isArray(current)) return false;
      const item: JsonValue | undefined = current.find((i) => isObject(i) && i["key"] === segment.key);
      if (!isObject(item)) return false;
      fields =
        list?.kind === "objects"
          ? (model.objects.get(list.object ?? "")?.fields ?? [])
          : typeof item["type"] === "string"
            ? (model.types.get(item["type"])?.fields ?? [])
            : [];
      wrapped = true;
      current = item;
      list = null;
      continue;
    }
    if (!isObject(current)) return false;
    const holder: JsonValue | undefined = wrapped ? current["fields"] : current;
    if (!isObject(holder)) return false;
    const field = fields.find((f) => f.key === segment.field);
    if (!field) return false;
    if (field.matchedInvariant) return true;
    const value: JsonValue | undefined = holder[field.key];
    if (field.kind === "components" || field.kind === "objects") {
      list = field;
      wrapped = false;
      current = value;
    } else if (field.kind === "component") {
      fields = isObject(value) && typeof value["type"] === "string" ? (model.types.get(value["type"])?.fields ?? []) : [];
      wrapped = true;
      current = value;
    } else if (field.kind === "object") {
      fields = field.object ? (model.objects.get(field.object)?.fields ?? []) : [];
      wrapped = false;
      current = value;
    } else {
      fields = [];
      wrapped = false;
      current = value;
    }
  }
  return false;
}

function fieldsOf(model: FormModel, owner: { type: string } | { object: string }): readonly FieldDef[] {
  return "type" in owner ? (model.types.get(owner.type)?.fields ?? []) : (model.objects.get(owner.object)?.fields ?? []);
}

/** Whether a component value is a shared reference (its fields belong to another entry). */
function isSharedReference(value: JsonValue | undefined): boolean {
  if (!isObject(value)) return false;
  const sys = value["sys"];
  return typeof value["ref"] === "string" || (isObject(sys) && typeof sys["ref"] === "string");
}

/** The fields of a component value, or null for a shared reference, a non-object or an unknown type. */
function componentFields(value: JsonValue | undefined): { type: string; fields: JsonObject } | null {
  if (!isObject(value) || isSharedReference(value)) return null;
  const type = typeof value["type"] === "string" ? value["type"] : null;
  return type === null ? null : { type, fields: isObject(value["fields"]) ? value["fields"] : {} };
}

/**
 * Whether these fields hold a value of their own (per-language) rather than only item structure or invariant values.
 * It walks the model's field definitions, so nested matched lists and single components and plain objects inside a
 * matched item are read too, while an invariant value (whole) is skipped.
 */
function fieldsHaveOwnTexts(model: FormModel, owner: { type: string } | { object: string }, values: JsonObject): boolean {
  for (const field of fieldsOf(model, owner)) {
    if (field.hidden || field.computed || field.matchedInvariant) continue;
    const value = values[field.key];
    if (isEmptyValue(value)) continue;
    if (field.kind === "components") {
      for (const item of Array.isArray(value) ? value : []) {
        const component = componentFields(item);
        if (component !== null && fieldsHaveOwnTexts(model, { type: component.type }, component.fields)) return true;
      }
      continue;
    }
    if (field.kind === "objects") {
      const object = field.object ?? "";
      for (const item of Array.isArray(value) ? value : []) {
        if (isObject(item) && fieldsHaveOwnTexts(model, { object }, isObject(item["fields"]) ? item["fields"] : {})) return true;
      }
      continue;
    }
    if (field.kind === "component") {
      const component = componentFields(value);
      if (component !== null && fieldsHaveOwnTexts(model, { type: component.type }, component.fields)) return true;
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

/** Whether one component-list item or single component holds texts of its own. */
function componentHasOwnTexts(model: FormModel, item: JsonValue): boolean {
  const component = componentFields(item);
  return component !== null && fieldsHaveOwnTexts(model, { type: component.type }, component.fields);
}

/** Whether one plain-object-list item holds texts of its own. */
function objectItemHasOwnTexts(model: FormModel, object: string, item: JsonValue): boolean {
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
    const has = kind === "components" ? componentHasOwnTexts(model, item) : objectItemHasOwnTexts(model, object ?? "", item);
    if (has) out.push(locale);
  }
  return out;
}

/** The languages to ask about before an item goes: those with texts of their own in it, and those that couldn't be read. */
export function languagesToAskAbout(...args: Parameters<typeof languagesWithItemTexts>): string[] {
  const [, , , , others, order] = args;
  const known = languagesWithItemTexts(...args);
  return order.filter((locale) => known.includes(locale) || !others.has(locale));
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
