// Where the caret goes when someone goes on writing, and in a page just made (docs/spec/13-admin.md#write-mode), and whether a
// type has rich text at all. Pure: it reads the model and the values, and names a field by its path.
import type { JsonValue } from "@aronia-cms/client";
import { isObject, isRichText, type JsonObject } from "./diff.js";
import { emptyValue, ordered, type FieldDef, type FormModel, type TypeDef } from "./form.js";
import { itemPath } from "./patch.js";
import { writeLayout, type Place } from "./writeMode.js";

export interface WritingPlace {
  path: string;
  at: "start" | "end";
  rich: boolean;
}

const isText = (f: FieldDef) => f.kind === "text" && f.format === null;

/** Whether nothing is written in a value: rich text of blank paragraphs is as empty as none. */
export function isBlank(value: JsonValue | undefined): boolean {
  if (value === undefined || value === null) return true;
  if (typeof value === "string") return value.trim() === "";
  if (Array.isArray(value)) return value.length === 0;
  return isRichText(value) && value.content.every((n) => isObject(n) && n["type"] === "paragraph" && blankInline(n["content"]));
}

function blankInline(content: JsonValue | undefined): boolean {
  return !Array.isArray(content) || content.every((n) => isObject(n) && typeof n["text"] === "string" && n["text"].trim() === "");
}

/** The fields a person writes in: not hidden, computed, retired or read-only, nor what `locked` says they may not write. */
const writes = (field: FieldDef, locked: ReadonlySet<string>) => !(field.hidden || field.computed || field.retired || field.readOnly || field.builtIn || locked.has(field.key));

/** The texts with something in them, in the form's order, those inside its components and objects too. */
function written(model: FormModel, fields: readonly FieldDef[], values: JsonObject, prefix: string): { path: string; rich: boolean }[] {
  const none: ReadonlySet<string> = new Set();
  const inside = (type: string | null, value: JsonValue, path: string) => {
    const def = type === null ? undefined : (model.types.get(type) ?? model.objects.get(type));
    if (!def || !isObject(value)) return [];
    return written(model, def.fields, isObject(value["fields"]) ? value["fields"] : value, `${path}.`);
  };
  const typeOf = (value: JsonValue) => (isObject(value) && typeof value["type"] === "string" ? value["type"] : null);
  // A shared component's words are another entry's.
  const shared = (value: JsonValue) => isObject(value) && (typeof value["ref"] === "string" || (isObject(value["sys"]) && typeof value["sys"]["ref"] === "string"));
  return ordered(fields).flatMap((field) => {
    if (!writes(field, none)) return [];
    const path = `${prefix}${field.key}`;
    const value = values[field.key] ?? null;
    if (field.kind === "richText" || isText(field)) return isBlank(value) ? [] : [{ path, rich: field.kind === "richText" }];
    if (field.kind === "object") return inside(field.object, value, path);
    if (field.kind === "component") return shared(value) ? [] : inside(typeOf(value), value, path);
    if ((field.kind === "components" || field.kind === "objects") && Array.isArray(value)) {
      return value.flatMap((item) => (isObject(item) && typeof item["key"] === "string" && !shared(item) ? inside(typeOf(item) ?? field.object, item, itemPath(path, item["key"])) : []));
    }
    return [];
  });
}

/** The first empty place someone writes in (a picture is chosen, not written), else the first place. */
function firstEmpty(places: readonly Place[], values: JsonObject): WritingPlace | null {
  const written = places.filter((p) => p.role !== "asset" && (p.role !== "field" || isText(p.field)));
  const place = written.find((p) => isBlank(values[p.field.key] ?? emptyValue(p.field))) ?? written[0];
  return place ? { path: place.field.key, at: "start", rich: place.role === "text" } : null;
}

/**
 * Where the caret goes. `end`: the end of the entry's long text, else of the last text with something in it. `empty`: the
 * first empty place.
 */
export function placeToWrite(model: FormModel, type: TypeDef, values: JsonObject, where: "end" | "empty", locked: ReadonlySet<string> = new Set()): WritingPlace | null {
  const open = type.fields.filter((f) => writes(f, locked));
  const places = writeLayout({ ...type, fields: open }, { valueAt: (path) => values[path] }).places;
  if (where === "empty") return firstEmpty(places, values);
  // The long text is among the fields of no group, unless every one has a group.
  const rich = (places.length > 0 ? places.map((p) => p.field) : ordered(open)).filter((f) => f.kind === "richText");
  const long = rich.filter((f) => !isBlank(values[f.key])).at(-1) ?? rich[0];
  if (long) return { path: long.key, at: "end", rich: true };
  const texts = [places.map((p) => p.field), open].map((fields) => written(model, fields, values, "").at(-1)).find((last) => last !== undefined);
  return texts ? { ...texts, at: "end" } : firstEmpty(places, values);
}

/** Whether rich text is written anywhere in an entry of this type, in its components and objects too. */
export function hasRichText(model: FormModel, type: TypeDef): boolean {
  const seen = new Set<string>();
  const any = (fields: readonly FieldDef[]): boolean =>
    fields.some((f) => {
      if (f.hidden || f.retired || f.computed) return false;
      if (f.kind === "richText") return true;
      if (f.kind === "component" || f.kind === "components") return (f.components.length > 0 ? f.components : [...model.types.values()].filter((t) => t.kind === "component").map((t) => t.key)).some(within);
      return f.object !== null && within(f.object);
    });
  const within = (key: string): boolean => {
    if (seen.has(key)) return false;
    seen.add(key);
    return any(model.types.get(key)?.fields ?? model.objects.get(key)?.fields ?? []);
  };
  return any(type.fields);
}
