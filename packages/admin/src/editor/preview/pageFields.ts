// The open form's fields the preview's page may edit in place (M17-C, docs/spec/13-admin.md#on-the-page): those whose
// editor the registry marks `onPage` (plain text) and that the form would let the person write, at the paths the form
// gives them (`heading`, `seo.title`, `sections[k:7Hq2].headline`), walking objects and components by key. Holds no
// rule: what is written is still the core's to accept.
import type { JsonValue } from "@aronia-cms/client";
import { isObject, type JsonObject } from "../../model/diff.js";
import { ordered, type FieldDef, type FieldOwner, type FormModel, type TypeDef } from "../../model/form.js";
import { childPath, itemPath, topOf } from "../../model/patch.js";
import type { EditorRegistry } from "../registry.js";

/** A field the page may edit, with what the form needs to set it. */
export interface OnPageField {
  path: string;
  label: string;
  multiLine: boolean;
  field: FieldDef;
}

export interface OnPageOptions {
  /** Nothing can be written (someone else's lease, no permission): no field. */
  readOnly: boolean;
  /** But for this one: someone else took over while the person was writing in it. */
  goesOn?: string | null;
  /** Top fields whose permission the person lacks. */
  readOnlyFields: ReadonlySet<string>;
  /** Top fields someone else has claimed: only the one that goes on. */
  claims?: { has: (field: string) => boolean };
  /** A field's label in the admin's language. */
  label: (owner: FieldOwner, field: FieldDef) => string;
}

function objectOwner(owner: FieldOwner, field: FieldDef): FieldOwner {
  const usedIn = "type" in owner ? `${owner.type}.${field.key}` : owner.usedIn ? `${owner.usedIn}.${field.key}` : null;
  return { object: field.object ?? "", usedIn };
}

/** A shared component (`sys.ref` its component entry, or `ref` as the form writes it): its fields are that entry's. */
function shared(value: JsonObject): boolean {
  const sys = value["sys"];
  return typeof value["ref"] === "string" || (isObject(sys) && typeof sys["ref"] === "string");
}

/** A list's items with their own fields (shared components left out: the page edits them in their own entry's form). */
function items(value: JsonValue | undefined): { key: string; type: string | null; fields: JsonObject }[] {
  if (!Array.isArray(value)) return [];
  return value.flatMap((v) =>
    isObject(v) && typeof v["key"] === "string" && !shared(v) ? [{ key: v["key"], type: typeof v["type"] === "string" ? v["type"] : null, fields: isObject(v["fields"]) ? v["fields"] : {} }] : [],
  );
}

/** The fields of an open form the page may edit in place. */
export function onPageFields(model: FormModel, type: TypeDef, values: JsonObject, registry: EditorRegistry, options: OnPageOptions): OnPageField[] {
  const out: OnPageField[] = [];
  const { goesOn = null } = options;
  if (options.readOnly && goesOn === null) return out;
  const walk = (fields: readonly FieldDef[], owner: FieldOwner, at: JsonObject, prefix: string, depth: number) => {
    for (const field of ordered(fields)) {
      if (field.hidden || field.readOnly || field.retired || field.computed) continue;
      if (depth === 0 && options.readOnlyFields.has(field.key)) continue;
      const path = childPath(prefix, field.key);
      // A field with its own editor is never edited in place, nor anything inside it.
      if (field.editor !== null) continue;
      const value = at[field.key];
      if (registry.find(field)?.onPage && !field.format) {
        out.push({ path, label: options.label(owner, field), multiLine: field.multiLine, field });
      } else if (field.kind === "object" && isObject(value)) {
        walk(model.objects.get(field.object ?? "")?.fields ?? [], objectOwner(owner, field), value, path, depth + 1);
      } else if (field.kind === "objects") {
        const objectFields = model.objects.get(field.object ?? "")?.fields ?? [];
        for (const item of items(value)) walk(objectFields, objectOwner(owner, field), item.fields, itemPath(path, item.key), depth + 1);
      } else if (field.kind === "component" && isObject(value) && !shared(value) && typeof value["type"] === "string" && isObject(value["fields"])) {
        const def = model.types.get(value["type"]);
        if (def) walk(def.fields, { type: def.key }, value["fields"], path, depth + 1);
      } else if (field.kind === "components") {
        for (const item of items(value)) {
          const def = item.type ? model.types.get(item.type) : undefined;
          if (def) walk(def.fields, { type: def.key }, item.fields, itemPath(path, item.key), depth + 1);
        }
      }
    }
  };
  walk(type.fields, { type: type.key }, values, "", 0);
  return out.filter((f) => f.path === goesOn || !(options.readOnly || options.claims?.has(topOf(f.path))));
}
