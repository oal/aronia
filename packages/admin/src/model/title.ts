// An entry's title (`sys.title`), as the form shows it while typing (docs/spec/03-content-model.md). The rule is the
// core's (`EntryLoader.Title`): this is a copy so the editor's heading and breadcrumb follow the fields on every
// keystroke without a round trip, and tests/fixtures/titles/cases.json, which both test suites run, keeps the two the
// same. A change to one is a change to both and to the fixtures. (An asset with no title goes by its file's name: the
// core adds that, and the editor takes it from the entry's `sys.title`.)

import type { JsonObject } from "./diff.js";

/** The parts of a type the title rule reads. */
export interface TitleType {
  titleField: string | null;
  /** An asset type's kind: an asset without a title goes by its file's name, never by another field. */
  assetKind: string | null;
  fields: readonly { key: string; kind: string; retired: boolean; requiresPermission: string | null; visibility?: readonly string[] | null; computed?: boolean }[];
}

/** Blank as the core trims it: nothing but spaces, tabs and line breaks. */
const isBlank = (text: string) => text.replace(/[ \t\n\r]/g, "").length === 0;

/**
 * The fields a type's title is read from, in order: the `[Title]` field alone, else every text field that isn't retired,
 * isn't a computed value and that every reader gets (no visibility, no required permission), in the type's order; none for an asset type.
 */
export function titleFields(type: TitleType): string[] {
  if (type.titleField !== null) return [type.titleField];
  if (type.assetKind !== null) return [];
  return type.fields
    .filter((f) => f.kind === "text" && !f.retired && f.computed !== true && f.requiresPermission === null && (f.visibility === undefined || f.visibility === null || f.visibility.length === 0))
    .map((f) => f.key);
}

/** The title fields give: the `[Title]` field's text as it is when it isn't blank, else null; without one, the first other text field that isn't blank, else null. */
export function titleOf(type: TitleType, fields: JsonObject): string | null {
  if (type.titleField !== null) {
    const value = fields[type.titleField];
    return typeof value === "string" && !isBlank(value) ? value : null;
  }
  for (const key of titleFields(type)) {
    const value = fields[key];
    if (typeof value === "string" && !isBlank(value)) return value;
  }
  return null;
}
