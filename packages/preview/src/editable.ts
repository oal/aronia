// Visual-editing attributes (docs/spec/07-frontend.md#visual-editing): `data-aronia="entryId:locale:path"`, with
// component paths keyed by component key (`sections[k:7Hq2].headline`), so they survive reordering. They render only
// in preview; outside it the functions return an empty object, which costs nothing.

/** What `editable` needs of an entry: its id, locale and fields. */
export interface EditableEntry {
  id: string;
  locale: string;
  fields: object;
}

/**
 * A component as it appears in an entry's fields. A shared one (`sys.ref`, a standalone component's own entry) carries
 * the locale of the document read in `sys.locale`.
 */
export interface EditableComponent {
  key: string;
  type: string;
  sys?: { ref: string | null; locale?: string };
  fields: object;
}

/** The fields of `T` (a typo is a compile error). */
export type FieldPath<T extends { fields: object }> = keyof T["fields"] & string;

/** The fields of an entry that hold components (a component list, or a single component). */
export type ComponentField<E extends EditableEntry> = {
  [K in keyof E["fields"] & string]: NonNullable<E["fields"][K]> extends readonly EditableComponent[] | EditableComponent ? K : never;
}[keyof E["fields"] & string];

/** The component type a component field holds. */
export type ComponentIn<E extends EditableEntry, F extends ComponentField<E>> =
  NonNullable<E["fields"][F]> extends readonly (infer C)[] ? C : NonNullable<E["fields"][F]>;

/** The attributes an editable region carries: `data-aronia` in preview, nothing outside it. */
export type EditableAttributes = { "data-aronia"?: string };

/** Formats the attribute's value. */
export function editableRef(entryId: string, locale: string, path: string): string {
  return `${entryId}:${locale}:${path}`;
}

/** Reads an attribute's value back: `{ entry, locale, path }`, or null when it isn't one. */
export function parseEditableRef(value: string | null | undefined): { entry: string; locale: string; path: string } | null {
  if (!value) return null;
  const first = value.indexOf(":");
  const second = first < 0 ? -1 : value.indexOf(":", first + 1);
  if (first <= 0 || second <= first + 1 || second === value.length - 1) return null;
  return { entry: value.slice(0, first), locale: value.slice(first + 1, second), path: value.slice(second + 1) };
}

/** The attributes for a field of an entry (`editable(entry, "heading")`), when `active`. */
export function editableAttributes<E extends EditableEntry>(entry: E, path: FieldPath<E>, active: boolean): EditableAttributes {
  return active ? { "data-aronia": editableRef(entry.id, entry.locale, path) } : {};
}

/**
 * The attributes for a field of a component in an entry (`sections[k:7Hq2].headline`), when `active`. A shared
 * component's fields are its own entry's: they are addressed there, from its root (`{ref}:{locale}:headline`), in the
 * locale its document was read in (the entry's when the read doesn't say).
 */
export function editableComponentAttributes<E extends EditableEntry, F extends ComponentField<E>, C extends ComponentIn<E, F> & EditableComponent>(
  entry: E,
  field: F,
  component: C,
  path: FieldPath<C>,
  active: boolean,
): EditableAttributes {
  if (!active) return {};
  const shared = component.sys?.ref;
  if (shared) return { "data-aronia": editableRef(shared, component.sys?.locale ?? entry.locale, path) };
  return { "data-aronia": editableRef(entry.id, entry.locale, `${field}[k:${component.key}].${path}`) };
}
