// Where a problem the core reports belongs in the form: its JSON pointer (`/fields/sections/0/fields/headline`, index
// based, as validation writes it) read against the values the form shows and the model, as the form's own path
// (`sections[k:7Hq2].headline`), so the problem shows on its field. A pointer into rich text, a link or any value the
// form edits whole stops at that field. Nothing here judges a value; it only places what the core said.
import type { JsonValue } from "@aronia-cms/client";
import { isObject, type JsonObject } from "./diff.js";
import { fieldLabel, type FieldDef, type FieldOwner, type FormModel } from "./form.js";
import { childPath, itemPath } from "./patch.js";

function unescape(segment: string): string {
  return segment.replace(/~1/g, "/").replace(/~0/g, "~");
}

/** A field's key, as the core writes it in its messages, and its label. */
export interface FieldName {
  key: string;
  label: string;
}

/**
 * The form path a pointer names, or null when it names no field (`/locale`, a pointer outside `/fields`). `fields` is
 * the type's field list, `values` the entry's fields as the form shows them.
 */
export function pointerToPath(model: FormModel, fields: readonly FieldDef[], values: JsonObject, pointer: string | null | undefined): string | null {
  return follow(model, fields, null, values, pointer)?.path ?? null;
}

/**
 * The label of the field a pointer names, for what the core says with the field's key: null when the pointer names none, or when
 * `values` don't say which type the item it goes through has.
 */
export function pointerLabel(model: FormModel, type: { readonly key: string; readonly fields: readonly FieldDef[] }, values: JsonObject, pointer: string | null | undefined, builtIn: (key: string) => string | null): FieldName | null {
  const at = follow(model, type.fields, { type: type.key }, values, pointer);
  return at?.def && at.owner ? { key: at.def.key, label: fieldLabel(model, at.owner, at.def, builtIn) } : null;
}

/** A pointer read against the values: the form path it comes to, and the field there. */
function follow(model: FormModel, fields: readonly FieldDef[], type: FieldOwner | null, values: JsonObject, pointer: string | null | undefined): { path: string; def: FieldDef | null; owner: FieldOwner | null } | null {
  if (!pointer) return null;
  const parts = pointer.split("/").slice(1).map(unescape);
  if (parts[0] !== "fields" || parts.length < 2) return null;
  let defs: readonly FieldDef[] = fields;
  let holder: JsonValue | undefined = values;
  let path = "";
  let owner = type;
  let named: FieldDef | null = null;
  let i = 1;
  while (i < parts.length) {
    const name = parts[i]!;
    const def = defs.find((f) => f.key === name);
    if (!def) return { path: path.length > 0 ? path : name, def: null, owner: null };
    path = childPath(path, name);
    named = def;
    i++;
    const value: JsonValue | undefined = isObject(holder) ? holder[name] : undefined;
    if (i >= parts.length) break;
    const usedIn = owner === null ? null : "type" in owner ? `${owner.type}.${name}` : owner.usedIn ? `${owner.usedIn}.${name}` : null;
    if (def.kind === "object" && def.object) {
      owner = { object: def.object, usedIn };
      defs = model.objects.get(def.object)?.fields ?? [];
      holder = value;
      continue;
    }
    if (def.kind === "component" && isObject(value)) {
      // A single component's fields are under its `fields`, and its path goes straight on (`factBox.title`).
      if (parts[i] !== "fields") break;
      i++;
      owner = { type: typeof value["type"] === "string" ? value["type"] : "" };
      defs = model.types.get(owner.type)?.fields ?? [];
      holder = value["fields"];
      continue;
    }
    if ((def.kind === "objects" || def.kind === "components") && Array.isArray(value)) {
      const item = value[Number(parts[i])];
      const key = isObject(item) && typeof item["key"] === "string" ? item["key"] : null;
      if (key === null || !isObject(item)) break;
      path = itemPath(path, key);
      i++;
      if (parts[i] !== "fields") break;
      i++;
      owner = def.kind === "objects" ? { object: def.object ?? "", usedIn } : { type: typeof item["type"] === "string" ? item["type"] : "" };
      defs = def.kind === "objects" ? (model.objects.get(def.object ?? "")?.fields ?? []) : (model.types.get(typeof item["type"] === "string" ? item["type"] : "")?.fields ?? []);
      holder = item["fields"];
      continue;
    }
    break;
  }
  return path.length > 0 ? { path, def: named, owner } : null;
}
