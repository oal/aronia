// Visual-editing attributes (docs/spec/07-frontend.md#visual-editing): `data-aronia="entryId:locale:path"`, with
// the components of a list by their key (`sections[k:7Hq2].headline`), so they survive reordering. They render only
// in preview; outside it the functions return an empty object, which costs nothing.

import type { Edit } from "./views.js";

/** The kind of a field's hint: a plain text, rich-text, asset or component field. */
export type FieldHintKind = "text" | "richText" | "asset" | "components";

/** A hint on an empty field in preview (`sys.hints`): its label and placeholder in preview's language, and its kind. */
export interface FieldHint {
  label: string;
  placeholder: string;
  kind: FieldHintKind;
}

/** A preview read's hints, keyed by `{entryId}:{path}` (docs/spec/06-api.md#field-hints). */
export type FieldHintMap = Readonly<Record<string, FieldHint>>;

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

/** Where a field's hint of an editable entry or component edit is, or null when the read has none for it. */
export function hintFor(of: EditableEntry | Edit, path: string): { scope: EditableScope; hint: FieldHint } | null {
  const scope = typeof of === "function" ? of.scope : entryScope(of);
  if (scope === null) return null;
  const hints = typeof of === "function" ? of.hints : (of as { sys?: { hints?: FieldHintMap | null } }).sys?.hints;
  const hint = hints?.[`${scope.entry}:${scope.prefix}${path}`];
  return hint !== undefined && hint.placeholder.length > 0 ? { scope, hint } : null;
}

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

const UUID = /^[0-9a-f]{8}(-[0-9a-f]{4}){3}-[0-9a-f]{12}$/i;
const LOCALE = /^[a-z]{2,3}(-[A-Za-z0-9]{2,8})*$/;
const PATH = /^[a-z][A-Za-z0-9]*(\.[a-z][A-Za-z0-9]*|\[k:[A-Za-z0-9][A-Za-z0-9_-]{0,15}\])*$/;

/**
 * The command that reads a field (`aronia get <id> --locale <locale> --path <path>`), for a person to paste into a terminal;
 * null unless each part is what the CMS makes: an entry's id, a locale and a field's path. An address comes from the page.
 */
export function getCommand(ref: { entry: string; locale: string; path: string }): string | null {
  return UUID.test(ref.entry) && LOCALE.test(ref.locale) && PATH.test(ref.path) ? `aronia get ${ref.entry} --locale ${ref.locale} --path ${ref.path}` : null;
}

/** The attributes for a field of an entry (`editable(entry, "heading")`), when `active`. */
export function editableAttributes<E extends EditableEntry>(entry: E, path: FieldPath<E>, active: boolean): EditableAttributes {
  return active ? { "data-aronia": editableRef(entry.id, entry.locale, path) } : {};
}

/**
 * Where fields are addressed: an entry, the locale it was read in, and what their paths start with there (`""` at its root,
 * `sections[k:7Hq2].` in an embedded component).
 */
export interface EditableScope {
  entry: string;
  locale: string;
  prefix: string;
}

/** The scope of an entry's own fields. */
export function entryScope(entry: { id: string; locale: string }): EditableScope {
  return { entry: entry.id, locale: entry.locale, prefix: "" };
}

/**
 * The scope of the fields of a component in `field` of what `scope` addresses, by the rule Aronia.Razor (`ViewOf.ScopeOf`)
 * and the engine's marks follow (tests/fixtures/addresses). An embedded component is addressed at its place: with its
 * `key` in a list or in rich text (`sections[k:7Hq2].`), without one (`null`) when it is the only one the field holds
 * (`factBox.`). A shared one (`sys.ref`) is addressed in its own entry, from its root, in the locale its document was
 * read in (the scope's when the read doesn't say).
 */
export function componentScope(scope: EditableScope, field: string, key: string | null, sys?: { ref: string | null; locale?: string }): EditableScope {
  if (sys?.ref) return { entry: sys.ref, locale: sys.locale ?? scope.locale, prefix: "" };
  return { ...scope, prefix: `${scope.prefix}${field}${key === null ? "" : `[k:${key}]`}.` };
}

/**
 * The attributes for a field of a component in an entry, when `active`: `sections[k:7Hq2].headline` in a list,
 * `factBox.title` in a field that holds one component, and a shared component's in its own entry (`componentScope`).
 */
export function editableComponentAttributes<E extends EditableEntry, F extends ComponentField<E>, C extends ComponentIn<E, F> & EditableComponent>(
  entry: E,
  field: F,
  component: C,
  path: FieldPath<C>,
  active: boolean,
): EditableAttributes {
  if (!active) return {};
  const inList = Array.isArray((entry.fields as Record<string, unknown>)[field]);
  const scope = componentScope(entryScope(entry), field, inList ? component.key : null, component.sys);
  return { "data-aronia": editableRef(scope.entry, scope.locale, scope.prefix + path) };
}
