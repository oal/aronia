// Write mode's layout (docs/spec/13-admin.md#write-mode): an entry of a `[WriteMode]` type laid out as one document,
// straight from its fields' order and groups, with no main field. Every field in no group is a place in the flow, in the
// form's order; the first, when it is a text field, is the title, and a text field right after it the subtitle. Every
// field in a group is a chip under them, gathered by group in the form's group order; so are the fields the form shows
// but nobody writes in the flow (the slug, computed and retired fields). Pure: the document renders what this says.
import { fieldShown, ordered, type FieldDef, type FieldView, type FormModel, type TypeDef } from "./form.js";

/** How a place is written: the title, the subtitle, text, a component list, one component, a picture, or a field's own editor. */
export type PlaceRole = "title" | "lede" | "text" | "list" | "component" | "asset" | "field";

export interface Place {
  field: FieldDef;
  role: PlaceRole;
  /**
   * Whether it shows a (quiet) label: every place after the first long one (text or a component list), and a field
   * with its own editor anywhere; the title, the subtitle, a picture and the first long place say what they are.
   */
  labelled: boolean;
}

/** The chips of a group (null: the entry's own fields the flow leaves out, first). */
export interface ChipGroup {
  group: string | null;
  fields: FieldDef[];
}

export interface WriteLayout {
  places: Place[];
  chips: ChipGroup[];
}

/** Whether a type opens in write mode at all. */
export function opensInWriteMode(type: TypeDef): boolean {
  return type.writeMode === true && type.assetKind === null;
}

const isText = (f: FieldDef) => f.kind === "text" && f.format === null;

function roleOf(field: FieldDef): PlaceRole {
  switch (field.kind) {
    case "richText":
      return "text";
    case "components":
      return "list";
    case "component":
      return "component";
    case "asset":
      return "asset";
    default:
      return "field";
  }
}

/** A chip rather than a place: grouped, or a field the flow has nothing to write in. */
function isChip(field: FieldDef): boolean {
  return field.group !== null || field.builtIn || field.computed || field.retired;
}

export function writeLayout(type: TypeDef, view?: FieldView): WriteLayout {
  const shown = ordered(type.fields).filter((f) => fieldShown(f, f.key, view));
  const places: Place[] = [];
  let long = false;
  for (const field of shown) {
    if (isChip(field)) continue;
    const role: PlaceRole = places.length === 0 && isText(field) ? "title" : places.length === 1 && places[0]!.role === "title" && isText(field) ? "lede" : roleOf(field);
    const labelled = role === "field" || (long && role !== "title" && role !== "lede");
    places.push({ field, role, labelled });
    if (role === "text" || role === "list") long = true;
  }
  const chips: ChipGroup[] = [];
  const own: FieldDef[] = [];
  const byGroup = new Map<string, ChipGroup>();
  for (const field of shown) {
    if (!isChip(field)) continue;
    if (field.group === null) {
      own.push(field);
      continue;
    }
    let group = byGroup.get(field.group);
    if (!group) {
      group = { group: field.group, fields: [] };
      byGroup.set(field.group, group);
      chips.push(group);
    }
    group.fields.push(field);
  }
  return { places, chips: own.length > 0 ? [{ group: null, fields: own }, ...chips] : chips };
}

/**
 * A component type whose only visible field is rich text or multi-line text: what typing on a component list's last
 * line makes. Returns that field, or null.
 */
export function textLikeField(model: FormModel, type: string, view?: FieldView): FieldDef | null {
  const def = model.types.get(type);
  if (!def || def.kind !== "component") return null;
  const shown = def.fields.filter((f) => fieldShown(f, f.key, view) && !f.computed && !f.retired);
  if (shown.length !== 1) return null;
  const only = shown[0]!;
  return only.kind === "richText" || (isText(only) && only.multiLine) ? only : null;
}

/** The one text-like type among a component list's allowed types (null for none, or more than one). */
export function textLikeType(model: FormModel, allowed: readonly string[], view?: FieldView): { type: string; field: FieldDef } | null {
  const found = allowed.flatMap((type) => {
    const field = textLikeField(model, type, view);
    return field ? [{ type, field }] : [];
  });
  return found.length === 1 ? found[0]! : null;
}

/** The types a component list allows: its own list, else every component type of the model. */
export function allowedComponents(model: FormModel, field: FieldDef): string[] {
  return field.components.length > 0 ? [...field.components] : [...model.types.values()].filter((t) => t.kind === "component").map((t) => t.key);
}
