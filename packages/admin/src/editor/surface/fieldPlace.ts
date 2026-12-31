// What to edit for a region's path on the page (M23, docs/spec/13-admin.md#on-the-page): one field, or
// every field of the list item it names, with the form's own labels, and the list or object it sits in, to widen to.
// Null where this entry's form has no field there: a hidden or unknown field, an item that is gone, or a shared
// component, whose fields are its own entry's.
import type { JsonValue } from "@aronia-cms/client";
import { summaryOf, objectOwner, visible } from "../lists.js";
import { isObject } from "../../model/diff.js";
import { builtInLabel } from "../../components/fieldLabels.js";
import type { I18n } from "../../i18n/i18n.js";
import { fieldLabel, fieldShown, typeLabel, type FieldDef, type FieldOwner, type FieldView, type FormModel, type TypeDef } from "../../model/form.js";
import { childPath, itemPath, parsePath } from "../../model/patch.js";

/** A field's row, as the form draws it. */
export interface PlacedRow {
  field: FieldDef;
  owner: FieldOwner;
  path: string;
  depth: number;
}

export interface PlacedField {
  path: string;
  /** The field's label, or an item's type with its summary (`Banner: Spring sale`). */
  label: string;
  /** One field, or an item's. */
  rows: PlacedRow[];
  /** The path names a list item, whose fields these are. */
  item: boolean;
  /** The list, object or component around it. */
  around: { path: string; label: string } | null;
  /** The fields around it, outermost first: nothing in one that can't be written can be either. */
  inside: PlacedRow[];
}

export interface FieldWords {
  label: (owner: FieldOwner, field: FieldDef) => string;
  /** An item without a type of its own (`Item 2`). */
  item: (position: number) => string;
}

/** The names the admin's form has for them. */
export function fieldWords(model: FormModel, t: I18n["t"]): FieldWords {
  return { label: (owner, field) => fieldLabel(model, owner, field, builtInLabel(t)), item: (position) => t("editor.item.numbered", { position }) };
}

function isShared(value: JsonValue | undefined): boolean {
  if (!isObject(value)) return false;
  const sys = value["sys"];
  return typeof value["ref"] === "string" || (isObject(sys) && typeof sys["ref"] === "string");
}

export function placeField(model: FormModel, type: TypeDef, view: FieldView, path: string, words: FieldWords): PlacedField | null {
  let fields: readonly FieldDef[] = type.fields;
  let owner: FieldOwner = { type: type.key };
  let at = "";
  let depth = 0;
  let last: PlacedRow | null = null;
  let around: PlacedField["around"] = null;
  let item: { label: string } | null = null;
  const inside: PlacedRow[] = [];
  const enterType = (value: JsonValue | undefined): string | null => {
    const key = isObject(value) && typeof value["type"] === "string" ? value["type"] : null;
    fields = key ? (model.types.get(key)?.fields ?? []) : [];
    owner = { type: key ?? "" };
    return key;
  };
  for (const segment of parsePath(path)) {
    if ("key" in segment) {
      if (last === null || (last.field.kind !== "components" && last.field.kind !== "objects")) return null;
      const list = view.valueAt(last.path);
      at = itemPath(at, segment.key);
      const value = view.valueAt(at);
      if (!Array.isArray(list) || !isObject(value) || isShared(value)) return null;
      around = { path: last.path, label: words.label(last.owner, last.field) };
      inside.push(last);
      depth++;
      const values = isObject(value["fields"]) ? value["fields"] : {};
      let name: string;
      let titleField: string | null = null;
      if (last.field.kind === "components") {
        const key = enterType(value);
        if (key === null || !model.types.has(key)) return null;
        name = typeLabel(model, key);
        titleField = model.types.get(key)?.titleField ?? null;
      } else {
        fields = model.objects.get(last.field.object ?? "")?.fields ?? [];
        owner = objectOwner(last.owner, last.field);
        name = words.item(list.findIndex((i) => isObject(i) && i["key"] === segment.key) + 1);
      }
      const summary = summaryOf(fields, values, titleField);
      item = { label: summary ? `${name}: ${summary}` : name };
      last = null;
      continue;
    }
    // A step into a single object or component.
    if (last !== null) {
      const value = view.valueAt(last.path);
      around = { path: last.path, label: words.label(last.owner, last.field) };
      inside.push(last);
      if (last.field.kind === "object") {
        owner = objectOwner(last.owner, last.field);
        fields = model.objects.get(last.field.object ?? "")?.fields ?? [];
      } else if (last.field.kind === "component" && isObject(value) && !isShared(value)) enterType(value);
      else return null;
      depth++;
    }
    const field = fields.find((f) => f.key === segment.field);
    const fieldPath = childPath(at, field?.key ?? "");
    if (!field || !fieldShown(field, fieldPath, view)) return null;
    at = fieldPath;
    item = null;
    last = { field, owner, path: at, depth };
  }
  if (last !== null) return { path, label: words.label(last.owner, last.field), rows: [last], item: false, around, inside };
  if (item === null) return null;
  const rows = visible(fields, at, view).map((field) => ({ field, owner, path: childPath(at, field.key), depth }));
  return rows.length === 0 ? null : { path, label: item.label, rows, item: true, around, inside };
}
