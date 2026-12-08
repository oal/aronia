// Where a problem the core reports belongs in the form: its JSON pointer (`/fields/sections/0/fields/headline`, index
// based, as validation writes it) read against the values the form shows and the model, as the form's own path
// (`sections[k:7Hq2].headline`), so the problem shows on its field. A pointer into rich text, a link or any value the
// form edits whole stops at that field. Nothing here judges a value; it only places what the core said.
import type { JsonValue } from "@aronia-cms/client";
import { isObject, type JsonObject } from "./diff.js";
import type { FieldDef, FormModel } from "./form.js";
import { childPath, itemPath } from "./patch.js";

function unescape(segment: string): string {
  return segment.replace(/~1/g, "/").replace(/~0/g, "~");
}

/**
 * The form path a pointer names, or null when it names no field (`/locale`, a pointer outside `/fields`). `fields` is
 * the type's field list, `values` the entry's fields as the form shows them.
 */
export function pointerToPath(model: FormModel, fields: readonly FieldDef[], values: JsonObject, pointer: string | null | undefined): string | null {
  if (!pointer) return null;
  const parts = pointer.split("/").slice(1).map(unescape);
  if (parts[0] !== "fields" || parts.length < 2) return null;
  let defs: readonly FieldDef[] = fields;
  let holder: JsonValue | undefined = values;
  let path = "";
  let i = 1;
  while (i < parts.length) {
    const name = parts[i]!;
    const def = defs.find((f) => f.key === name);
    if (!def) return path.length > 0 ? path : name;
    path = childPath(path, name);
    i++;
    const value: JsonValue | undefined = isObject(holder) ? holder[name] : undefined;
    if (i >= parts.length) break;
    if (def.kind === "object" && def.object) {
      defs = model.objects.get(def.object)?.fields ?? [];
      holder = value;
      continue;
    }
    if (def.kind === "component" && isObject(value)) {
      // A single component's fields are under its `fields`, and its path goes straight on (`factBox.title`).
      if (parts[i] !== "fields") break;
      i++;
      defs = model.types.get(typeof value["type"] === "string" ? value["type"] : "")?.fields ?? [];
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
      defs = def.kind === "objects" ? (model.objects.get(def.object ?? "")?.fields ?? []) : (model.types.get(typeof item["type"] === "string" ? item["type"] : "")?.fields ?? []);
      holder = item["fields"];
      continue;
    }
    break;
  }
  return path.length > 0 ? path : null;
}
