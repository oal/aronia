// The typed query builder's types and its wire forms (docs/spec/07-frontend.md#the-client-and-the-typed-query-builder,
// docs/spec/06-api.md#paging-selection-filtering). Everything here is typed by the generated `Schema`: `select`
// narrows the result, `where` takes only `[Filterable]` fields with their kind's operators, and `sort` only
// `[Sortable]` and system fields.

import type { RichText } from "@aronia-cms/richtext";
import type { JsonValue } from "./errors.js";
import type { AssetStub, Component, Entry, EntryStub, GeoPoint, Keyed, Link, LocaleOf, SchemaInfo, SchemaShape, WithLocale } from "./types.js";

// ---------------------------------------------------------------------------------------------------------------
// Schema lookups (tolerant of modules generated before a member existed)
// ---------------------------------------------------------------------------------------------------------------

/** The type keys of a schema. */
export type TypeKeyOf<S extends SchemaShape> = keyof S["types"] & string;

/** The fields of a type key's entries (a union of keys gives the union of their fields). */
export type FieldsOf<S extends SchemaShape, K> = K extends keyof S["types"] ? S["types"][K]["fields"] : never;

/** The `[Filterable]` fields of a type, with the field kind that decides their operators. */
export type FiltersOf<S extends SchemaShape, K> = S extends { filters: infer F } ? (K extends keyof F ? F[K] : Record<never, never>) : Record<never, never>;

/** The `[Sortable]` fields of a type. */
export type SortsOf<S extends SchemaShape, K> = S extends { sorts: infer F } ? (K extends keyof F ? F[K] & string : never) : never;

/** The image presets the model declares. */
export type PresetOf<S extends SchemaShape> = S extends { presets: infer P extends string } ? P : never;

/** The singleton types, each mapped to whether it is keyed (a menu takes `key`). */
export type SingletonsOf<S extends SchemaShape> = S extends { singletons: infer T } ? T : Record<never, never>;

// ---------------------------------------------------------------------------------------------------------------
// where
// ---------------------------------------------------------------------------------------------------------------

/** Comparisons for ordered kinds: numbers, dates, times, instants, enums. */
export interface OrderedFilter<T> {
  eq?: T;
  ne?: T;
  in?: readonly T[];
  nin?: readonly T[];
  gt?: T;
  gte?: T;
  lt?: T;
  lte?: T;
  exists?: boolean;
}

/** Text and slugs: the comparisons, a prefix, a part of the text, and full-text `match` (web-search syntax). */
export interface TextFilter<T> extends OrderedFilter<T> {
  /** Matches the start of the text, ignoring case and Unicode normalization (not accents). */
  startsWith?: string;
  /** Matches any part of the text, ignoring case and Unicode normalization (not accents); 1 to 256 characters. */
  containsText?: string;
  match?: string;
}

/** Equality only: decimals, booleans, references and assets (by id). */
export interface EqualityFilter<T> {
  eq?: T;
  ne?: T;
  in?: readonly T[];
  nin?: readonly T[];
  exists?: boolean;
}

/** Lists and reference lists: `contains` every value given. */
export interface ListFilter<T> {
  contains?: T | readonly T[];
  exists?: boolean;
}

/** The value a filter compares: an id for references, an item for lists, the field's own type otherwise. */
type FilterValue<Kind, V> = Kind extends "ref" | "refs" | "asset" ? string : V extends readonly (infer U)[] ? U : NonNullable<V>;

/** What a `[Filterable]` field of a kind takes: a value (equality) or its kind's operators. */
export type FieldFilter<Kind, T> = Kind extends "text" | "slug"
  ? T | TextFilter<T>
  : Kind extends "number" | "date" | "time" | "instant" | "enum"
    ? T | OrderedFilter<T>
    : Kind extends "decimal" | "boolean" | "ref" | "asset"
      ? T | EqualityFilter<T>
      : Kind extends "refs" | "list"
        ? ListFilter<T>
        : never;

/** An instant as `where` takes it: an ISO 8601 date or date-time. */
type InstantFilter = string | { eq?: string; ne?: string; gt?: string; gte?: string; lt?: string; lte?: string };

/** The system fields every listing filters on. */
export interface SystemWhere<S extends SchemaShape, K, TLocale extends string = LocaleOf<S>> {
  /** The entry's own id: `{ in: ids }` reads a set of entries (at most 100). */
  id?: string | { eq?: string; ne?: string; in?: readonly string[]; nin?: readonly string[] };
  type?: K | { eq?: K; ne?: K; in?: readonly K[]; nin?: readonly K[] };
  /** The locale an entry is served in: the listing's own keeps out what its fallback chain fills in. */
  locale?: TLocale | { eq?: TLocale; ne?: TLocale; in?: readonly TLocale[]; nin?: readonly TLocale[] };
  /** The tree parent's entry id. */
  parent?: string | EqualityFilter<string>;
  /** An ancestor's entry id (anywhere above, through the tree). */
  ancestor?: string | { eq: string };
  publishedAt?: InstantFilter;
  updatedAt?: InstantFilter;
  createdAt?: InstantFilter;
  firstPublishedAt?: InstantFilter;
}

/** The kind every one of a set of type keys filters a field as (never when two differ). */
type FilterKindOfEvery<S extends SchemaShape, K, F> =
  (K extends unknown ? (kind: FiltersOf<S, K>[F & keyof FiltersOf<S, K>]) => void : never) extends (kind: infer I) => void ? I : never;

/**
 * The `[Filterable]` fields every one of a set of type keys has with the same kind (a listing of several filters only on
 * those), with that kind. For one type, its own.
 */
export type FiltersOfEvery<S extends SchemaShape, K> = {
  [F in keyof FiltersOf<S, K> as [FilterKindOfEvery<S, K, F>] extends [never] ? never : F]: FilterKindOfEvery<S, K, F>;
};

/** `where` for a type (or several): its `[Filterable]` fields, the system fields, and `and`/`or`/`not`. */
export type Where<S extends SchemaShape, K, TLocale extends string = LocaleOf<S>> = {
  [F in keyof FiltersOfEvery<S, K> & keyof FieldsOf<S, K>]?: FieldFilter<FiltersOfEvery<S, K>[F], FilterValue<FiltersOfEvery<S, K>[F], FieldsOf<S, K>[F]>>;
} & SystemWhere<S, K, TLocale> & {
    and?: readonly Where<S, K, TLocale>[];
    or?: readonly Where<S, K, TLocale>[];
    not?: Where<S, K, TLocale>;
  };

// ---------------------------------------------------------------------------------------------------------------
// counts
// ---------------------------------------------------------------------------------------------------------------

/** The fields entries can be counted by: the `[Filterable]` references, reference lists, lists, enums and booleans every type has. */
export type CountableOf<S extends SchemaShape, K> = {
  [F in keyof FiltersOfEvery<S, K>]: FiltersOfEvery<S, K>[F] extends "ref" | "refs" | "list" | "enum" | "boolean" ? F : never;
}[keyof FiltersOfEvery<S, K>] &
  string;

/** A value a count goes by: a reference's stub, a list's item, or the field's own value. */
export type CountedValue<S extends SchemaShape, K, F> = K extends unknown
  ? F extends keyof FieldsOf<S, K>
    ? FieldsOf<S, K>[F] extends readonly (infer U)[]
      ? U
      : NonNullable<FieldsOf<S, K>[F]>
    : never
  : never;

// ---------------------------------------------------------------------------------------------------------------
// sort
// ---------------------------------------------------------------------------------------------------------------

/** The system fields every listing sorts on. */
export type SystemSortField = "publishedAt" | "updatedAt" | "createdAt" | "firstPublishedAt" | "title";

/** The `[Sortable]` fields every one of a set of type keys has (a listing of several sorts only on those). */
type SortsOfEvery<S extends SchemaShape, K> = (K extends unknown ? (sorts: SortsOf<S, K>) => void : never) extends (sorts: infer F) => void ? F & string : never;

/** A sort key: a `[Sortable]` field (of every listed type) or a system field, `-` first for descending. */
export type SortKey<S extends SchemaShape, K> = SortsOfEvery<S, K> | SystemSortField extends infer F extends string ? F | `-${F}` : never;

// ---------------------------------------------------------------------------------------------------------------
// select
// ---------------------------------------------------------------------------------------------------------------

type KeysOfUnion<U> = U extends unknown ? keyof U : never;
type ValueOfUnion<U, P extends PropertyKey> = U extends unknown ? (P extends keyof U ? U[P] : never) : never;

/** One element of a field's value: list items, without `null`. */
type Element<V> = NonNullable<V> extends readonly (infer U)[] ? NonNullable<U> : NonNullable<V>;

/** Whether a value type is the JSON kind (anything goes, so it can only be selected whole). */
type IsJson<V> = [JsonValue] extends [V] ? true : false;

/** The fields of a set of type keys, keyed by every key any of them has. */
type UnionFields<S extends SchemaShape, T> = { [P in KeysOfUnion<FieldsOf<S, T>> & string]: ValueOfUnion<FieldsOf<S, T>, P> };

/** The selection of fields of a fields object: each field `true` or what to select inside it; `"*"` keeps the rest. */
export type FieldsSelect<S extends SchemaShape, F> = { [P in keyof F & string]?: FieldSelect<S, F[P]> } & { "*"?: true };

/** The selection of a referenced entry (it then comes back whole instead of as a stub): its fields, `"*"`, `sys`. */
export type EntrySelect<S extends SchemaShape, T> = FieldsSelect<S, UnionFields<S, T>> & { sys?: true };

/**
 * The selection inside a component field, or the components rich text embeds: per component type, `true` or its
 * fields. Unnamed types come back empty, or whole with `"*"`.
 */
export type ComponentSelect<S extends SchemaShape, C> = {
  [T in C extends Component<infer K, object> ? K : never]?: true | FieldsSelect<S, C extends Component<T, infer F> ? F : never>;
} & { "*"?: true };


/** What a field's selection can be, by the field's value type. */
export type FieldSelect<S extends SchemaShape, V> =
  IsJson<V> extends true
    ? true
    : Element<V> extends AssetStub<infer T>
      ? true | ({ preset?: readonly PresetOf<S>[] } & EntrySelect<S, T>)
      : Element<V> extends EntryStub<infer T>
        ? true | EntrySelect<S, T>
        : Element<V> extends Component<string, object>
          ? true | ComponentSelect<S, Element<V>>
          : Element<V> extends RichText<infer C, infer _B>
            ? [C] extends [never]
              ? true
              : true | ComponentSelect<S, C>
            : Element<V> extends Keyed<infer O>
            ? true | FieldsSelect<S, O>
            : Element<V> extends Link | GeoPoint | { readonly type: "doc" } | string | number | boolean
              ? true
              : Element<V> extends object
                ? true | FieldsSelect<S, Element<V>>
                : true;

/**
 * Per entry type, what else to select for entries of that type (REST's `...post{authors{name}}` at an entry's level):
 * merged into the shared selection for those entries. For a query over several types (`resolve`, a search).
 */
export type TypeFragments<S extends SchemaShape, K> = { [T in K & string as `...${T}`]?: EntrySelect<S, T> };

/** A typed `select` for a type key's entries, with per-type fragments (`"...post": { … }`) where it may return several. */
export type Select<S extends SchemaShape, K> = EntrySelect<S, K> & TypeFragments<S, K>;

/** The shared part of a selection: everything but its per-type fragments. */
type SharedSelect<X> = { [P in keyof X as P extends `...${string}` ? never : P]: X[P] };

/** The fragment a selection has for a type, or nothing. */
type FragmentFor<X, K extends string> = `...${K}` extends keyof X ? (NonNullable<X[`...${K}` & keyof X]> extends infer F extends object ? F : Empty) : Empty;

type Empty = Record<never, never>;

/** The fields a selection returns. */
export type SelectedFields<S extends SchemaShape, F, X, TLocale extends string = LocaleOf<S>> = X extends { "*": true }
  ? { [P in keyof F]: P extends keyof X ? SelectedValue<S, F[P], X[P], TLocale> : F[P] }
  : { [P in keyof F as P extends keyof X ? (X[P] extends undefined ? never : P) : never]: SelectedValue<S, F[P], X[P & keyof X], TLocale> };

/** An expanded reference: the entry, its fields as selected (`null` when the reader can't see it, or it isn't live). */
export type SelectedEntry<S extends SchemaShape, T, X, TLocale extends string = LocaleOf<S>> = T extends string
  ? Entry<T, SelectedFields<S, FieldsOf<S, T>, X, TLocale>, TLocale>
  : never;

type PresetsOf<X> = X extends { preset: readonly (infer P extends string)[] } ? { presets: { [N in P]: string | null } } : unknown;

type AssetSelected<S extends SchemaShape, T, V, X, TLocale extends string> =
  (keyof Omit<X, "preset"> extends never ? V : SelectedEntry<S, T, Omit<X, "preset">, TLocale>) & PresetsOf<X>;

/** A component's fields as a component selection returns them: its own selection's, whole with `"*"`, else none. */
type SelectedComponentFields<S extends SchemaShape, T, F, X, TLocale extends string> = T extends keyof X
  ? X[T] extends true
    ? F
    : SelectedFields<S, F, X[T], TLocale>
  : X extends { "*": true }
    ? F
    : Empty;

type SelectedComponent<S extends SchemaShape, C, X, TLocale extends string> =
  C extends Component<infer T, infer F, infer TComponentLocale>
    ? Component<T, SelectedComponentFields<S, T, F, X, TLocale>, TComponentLocale>
    : never;


/** What a field returns for its selection. */
export type SelectedValue<S extends SchemaShape, V, X, TLocale extends string = LocaleOf<S>> = X extends true
  ? V
  : null extends V
    ? SelectedValue<S, NonNullable<V>, X, TLocale> | null
    : V extends readonly (infer U)[]
      ? SelectedValue<S, U, X, TLocale>[]
      : V extends AssetStub<infer T, infer _TLocale>
        ? AssetSelected<S, T, V, X, TLocale>
        : V extends EntryStub<infer T, infer _TLocale>
          ? SelectedEntry<S, T, X, TLocale> | null
          : V extends Component<string, object, infer _TLocale>
            ? SelectedComponent<S, V, X, TLocale>
            : V extends RichText<infer C, infer B>
              ? RichText<SelectedComponent<S, C, X, TLocale>, B>
              : V extends Keyed<infer O>
              ? Keyed<SelectedFields<S, O, X, TLocale>>
              : V extends object
                ? SelectedFields<S, V, X, TLocale>
                : V;

/** An entry of a type key as a selection returns it (the full entry without one). */
export type Selected<S extends SchemaShape, K, X, TLocale extends string = LocaleOf<S>> = [X] extends [undefined]
  ? K extends keyof S["types"]
    ? WithLocale<S["types"][K], TLocale>
    : never
  : K extends string
    ? Entry<K, SelectedFields<S, FieldsOf<S, K>, SharedSelect<X> & FragmentFor<X, K>, TLocale>, TLocale>
    : never;

// ---------------------------------------------------------------------------------------------------------------
// Wire forms
// ---------------------------------------------------------------------------------------------------------------

/** A selection as the client receives it at runtime (the typed forms above are its compile-time view). */
export interface SelectInput {
  readonly [field: string]: true | false | undefined | readonly string[] | SelectInput;
}

interface RuntimeField {
  readonly kind: string;
  readonly targets?: readonly string[];
  readonly components?: readonly string[];
  readonly object?: string;
}

/**
 * A typed `select` in the compact wire syntax (`heading,author{name},hero:card,sections{...hero{headline}}`), with
 * keys sorted so equal selections give equal URLs (one CDN entry). Field kinds come from the generated `schema`.
 */
export function compileSelect(schema: SchemaInfo | undefined, types: readonly string[], select: SelectInput): string {
  if (!schema?.types) {
    throw new TypeError("A typed select needs the generated schema: pass `schema` to createClient.");
  }
  const info = schema;
  const fieldsOf = (keys: readonly string[]): Record<string, RuntimeField> => {
    const merged: Record<string, RuntimeField> = {};
    for (const key of keys) {
      const fields = (info.types?.[key]?.fields ?? info.objects?.[key]?.fields) as Record<string, RuntimeField> | undefined;
      if (!fields) throw new TypeError(`The schema has no type or object '${key}'.`);
      Object.assign(merged, fields);
    }
    return merged;
  };
  const compile = (owners: readonly string[], selection: SelectInput): string => {
    const fields = fieldsOf(owners);
    const parts: string[] = [];
    if (selection["*"] === true) parts.push("*");
    if (selection["sys"] === true && !("sys" in fields)) parts.push("sys");
    for (const key of Object.keys(selection).sort()) {
      const value = selection[key];
      if (key === "*" || (key === "sys" && !("sys" in fields)) || value === undefined || value === false) continue;
      if (key.startsWith("...")) {
        // A per-type fragment at an entry's level: what else to select for entries of that type.
        const type = key.slice(3);
        if (!owners.includes(type)) throw new TypeError(`'${key}': ${type} isn't one of ${owners.join(", ")}.`);
        if (value === true || Array.isArray(value)) throw new TypeError(`'${key}' takes a selection.`);
        parts.push(`...${type}{${compile([type], value as SelectInput)}}`);
        continue;
      }
      const field = fields[key];
      if (!field) throw new TypeError(`'${key}' isn't a field of ${owners.join(" or ")}.`);
      if (value === true) {
        parts.push(key);
        continue;
      }
      if (Array.isArray(value)) throw new TypeError(`'${key}' takes true or a selection, not a list.`);
      const inner = value as SelectInput;
      switch (field.kind) {
        case "asset": {
          const presets = Array.isArray(inner["preset"]) ? [...(inner["preset"] as readonly string[])].sort() : [];
          const rest = Object.fromEntries(Object.entries(inner).filter(([k]) => k !== "preset")) as SelectInput;
          const targets = field.targets ?? [];
          if (targets.length === 0 && Object.keys(rest).some((k) => rest[k] !== undefined && rest[k] !== false)) {
            throw new TypeError(`'${key}' has no target types, so nothing in it can be selected`);
          }
          const sub = Object.keys(rest).length > 0 ? `{${targets.length === 0 ? "" : compile(targets, rest)}}` : "";
          parts.push(key + presets.map((p) => `:${p}`).join("") + sub);
          break;
        }
        case "ref":
        case "refs": {
          const targets = field.targets ?? [];
          if (targets.length === 0) {
            if (Object.keys(inner).some((k) => inner[k] !== undefined && inner[k] !== false)) {
              throw new TypeError(`'${key}' has no target types, so nothing in it can be selected`);
            }
            parts.push(`${key}{}`);
            break;
          }
          parts.push(`${key}{${compile(targets, inner)}}`);
          break;
        }
        case "component":
        case "components":
        case "richText": {
          // Per component type, `true` or its fields; `"*"` keeps the types not named whole.
          const allowed = field.components ?? [];
          if (field.kind === "richText" && allowed.length === 0) {
            throw new TypeError(`'${key}' embeds no components, so it can only be selected whole: use true.`);
          }
          const fragments = Object.keys(inner)
            .sort()
            .filter((type) => type !== "*" && inner[type] !== undefined && inner[type] !== false)
            .map((type) => {
              if (allowed.length > 0 && !allowed.includes(type)) throw new TypeError(`'${key}': ${type} isn't a component type it allows (${allowed.join(", ")}).`);
              const sub = inner[type];
              if (Array.isArray(sub)) throw new TypeError(`'${key}': ${type} takes true or a selection, not a list.`);
              return `...${type}{${sub === true ? "*" : compile([type], sub as SelectInput)}}`;
            });
          parts.push(`${key}{${[...(inner["*"] === true ? ["*"] : []), ...fragments].join(",")}}`);
          break;
        }
        case "object":
        case "objects":
          parts.push(`${key}{${compile([field.object ?? ""], inner)}}`);
          break;
        default:
          throw new TypeError(`'${key}' (${field.kind}) can only be selected whole: use true.`);
      }
    }
    return parts.join(",");
  };
  return compile(types, select);
}

/** A batch in its canonical form: JSON with object keys sorted and no insignificant whitespace (equal batches, one URL). */
export function canonicalJson(value: unknown): string {
  if (Array.isArray(value)) return `[${value.map(canonicalJson).join(",")}]`;
  if (value !== null && typeof value === "object") {
    const entries = Object.entries(value as Record<string, unknown>)
      .filter(([, v]) => v !== undefined)
      .sort(([a], [b]) => (a < b ? -1 : a > b ? 1 : 0));
    return `{${entries.map(([k, v]) => `${JSON.stringify(k)}:${canonicalJson(v)}`).join(",")}}`;
  }
  return JSON.stringify(value);
}
