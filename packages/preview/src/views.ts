// What a front end's component list gives each component's view (docs/spec/07-frontend.md#component-views): its fields, its
// key, and `edit`, which already knows where the component is addressed. The React and Astro adapters render with these.
import { componentScope, editableRef, entryScope, type EditableAttributes, type EditableEntry, type EditableScope, type FieldHintMap } from "./editable.js";

/** Values that have no fields of their own to open: they are edited whole. */
type Whole = string | number | boolean | readonly unknown[] | { sys: unknown } | { type: "doc" } | { kind: "internal" | "external" } | { sha256: string } | { lat: number; lng: number };

type PathIn<F, Depth extends unknown[]> = {
  [K in keyof F & string]: K | (Depth extends [unknown, ...infer Rest] ? (NonNullable<F[K]> extends Whole ? never : NonNullable<F[K]> extends object ? `${K}.${PathIn<NonNullable<F[K]>, Rest>}` : never) : never);
}[keyof F & string];

/** The paths of `F`'s fields, plain objects' own included (`"headline"`, `"source.name"`): a typo is a compile error. */
export type EditPath<F> = 0 extends 1 & F ? string : PathIn<F, [1, 1, 1]>;

/**
 * The attributes that make a field of a component an editable region, to spread on its element: `<h2 {...edit("headline")}>`.
 * Nothing outside preview. Give it to a list inside the component as its `of`. It is a function, so it can't be a prop of an
 * Astro component that hydrates (`client:*`): pass what it returns there.
 */
export interface Edit<F = any> {
  (path: EditPath<F>): EditableAttributes;
  /** Where the fields are addressed; null where they have no address (a text rendered without saying which field it is in). */
  readonly scope: EditableScope | null;
  /** Whether the page is in preview. */
  readonly active: boolean;
  /** The page's hints (`sys.hints`), for `FieldHint` of this edit's field paths. */
  readonly hints: FieldHintMap | null;
}

/** What a component's view gets, from a component list and from rich text alike. */
export interface ComponentViewProps<C extends { fields: object }> {
  fields: C["fields"];
  /** The component's key, the same across reorders (for an element's `id`, say). */
  componentKey: string;
  edit: Edit<C["fields"]>;
}

/** The fields of `O`: an entry's, or those a parent's `edit` addresses. */
type FieldsOf<O> = O extends Edit<infer F> ? F : O extends EditableEntry ? O["fields"] : never;

/** A field path of an entry or an `edit` (`"headline"`, `"source.name"`), as `FieldHint` takes it. */
export type HintPath<O> = O extends Edit<infer F> ? EditPath<F> : O extends EditableEntry ? EditPath<O["fields"]> : never;

/** What `FieldHint` takes: the entry or `edit` the field is in, and its typed path. */
export interface FieldHintProps<O extends EditableEntry | Edit> {
  of: O;
  field: HintPath<O>;
}

/** The fields of `O` (an entry, or a parent component's `edit`) that hold a `V`. */
export type FieldHolding<O, V> = 0 extends 1 & FieldsOf<O>
  ? string
  : { [K in keyof FieldsOf<O> & string]: [NonNullable<FieldsOf<O>[K]>] extends [V] ? K : never }[keyof FieldsOf<O> & string];

function editIn(scope: EditableScope | null, active: boolean, hints: FieldHintMap | null): Edit {
  const edit = (path: string): EditableAttributes => (active && scope ? { "data-aronia": editableRef(scope.entry, scope.locale, scope.prefix + path) } : {});
  return Object.assign(edit, { scope, active, hints });
}

/**
 * The `edit` of a component in `field` of `of`: an entry (`active` says whether the page is in preview), or the `edit` of the
 * component it is in. `key` is null for a field's only component. Without `of` and `field` only a shared component is
 * addressed, in its own entry.
 */
export function componentEdit(
  of: EditableEntry | Edit | null | undefined,
  field: string | undefined,
  key: string | null,
  sys: { ref: string | null; locale?: string } | undefined,
  active: boolean,
): Edit {
  const parent = typeof of === "function" ? of.scope : of ? entryScope(of) : null;
  const on = typeof of === "function" ? of.active : active;
  const hints = typeof of === "function" ? of.hints : (of as { sys?: { hints?: FieldHintMap | null } } | null | undefined)?.sys?.hints ?? null;
  if (sys?.ref) {
    const locale = sys.locale ?? parent?.locale;
    return editIn(locale === undefined ? null : { entry: sys.ref, locale, prefix: "" }, on, hints);
  }
  return editIn(parent && field !== undefined ? componentScope(parent, field, key) : null, on, hints);
}

const warned = new Set<string>();

/**
 * The view for a component type in a `components` map. One that isn't there is left out of the page, with a warning once per
 * type (the types make it an error, but content can be newer than the site); null says the type needs none.
 */
export function viewFor<V>(components: Readonly<Record<string, V | null | undefined>>, type: string): V | null {
  const view = Object.hasOwn(components, type) ? components[type] : undefined;
  if (view === undefined && !warned.has(type)) {
    warned.add(type);
    console.warn(`Aronia: no view renders the component type "${type}", so the page leaves it out. Add one to components, or null to leave it out on purpose.`);
  }
  return view ?? null;
}

