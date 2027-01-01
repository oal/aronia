// The wire shapes of the Query API, typed by the module `aronia codegen` writes (aronia.gen.ts).
// See docs/spec/06-api.md and docs/spec/07-frontend.md.

import type { JsonValue } from "./errors.js";

/** A date, `YYYY-MM-DD`. A plain string at runtime; the brand only keeps dates, times and instants apart. */
export type IsoDate = string & { readonly __aronia?: "IsoDate" };

/** A time of day, `HH:mm:ss` (fractions only when present). */
export type IsoTime = string & { readonly __aronia?: "IsoTime" };

/** An instant in UTC, `2027-03-01T09:30:00Z`. */
export type IsoInstant = string & { readonly __aronia?: "IsoInstant" };

/** A point on the earth, in degrees: a `GeoPoint` field's value. */
export interface GeoPoint {
  lat: number;
  lng: number;
}

/** Where an image's subject is, as fractions of its width and height from the top left (0 to 1). */
export interface FocalPoint {
  x: number;
  y: number;
}

/**
 * An asset's `blob` field: the uploaded bytes by their SHA-256, the file name its URL uses, the focal point, what the
 * server read from the bytes (media type, size, dimensions and duration) and when the file was uploaded (`createdAt`).
 * `url` is the file's URL when the asset is read from the Query API.
 */
export interface AssetBlob {
  sha256: string;
  name: string | null;
  focalPoint: FocalPoint | null;
  mediaType: string;
  size: number;
  width: number | null;
  height: number | null;
  duration: number | null;
  createdAt: IsoInstant | null;
  url?: string | null;
}

/** An entry's `sys.alternates`: the paths of its other locales, keyed by locale. With a schema's locales it takes only those; without one, any string. */
export type Alternates<TLocale extends string = string> = string extends TLocale ? Record<string, string> : { [K in TLocale]?: string };

/** System fields of a published document. */
export interface PublishedSys<TLocale extends string = string> {
  site: string | null;
  version: string;
  status: "published";
  title: string | null;
  url: string | null;
  alternates: Alternates<TLocale>;
  createdAt: IsoInstant;
  updatedAt: IsoInstant;
  publishedAt: IsoInstant;
  firstPublishedAt: IsoInstant;
  parent: string | null;
  requestedLocale: TLocale;
  /**
   * On a site with a host per locale, the locale `url` is in (the origin to put it on: `urlOf`): a page served from its
   * fallback's content has the reading locale's URL, and its own among `alternates`. Absent on other sites, where it
   * is the entry's `locale`.
   */
  locale?: TLocale | null;
}

/**
 * A published entry: content in `fields`, system data in `sys`. `type` is the discriminant, so a union of entry
 * types narrows on it.
 *
 * `locale` is the locale the entry is served in, typed from the schema's locales. At run time a locale the host serves
 * but the generated types don't know yet still arrives: it is then a string outside the union.
 */
export interface Entry<TType extends string, TFields extends object, TLocale extends string = string> {
  id: string;
  type: TType;
  /** The locale the entry is served in. A locale the host serves but the generated types don't know yet still arrives at run time. */
  locale: TLocale;
  sys: PublishedSys<TLocale>;
  fields: TFields;
}

/** The system fields of any entry, whatever its locale type. */
type AnyPublishedSys = Omit<PublishedSys<string>, "alternates"> & { alternates: { [K in string]?: string } };

/** An entry type in general, for constraints. Its system fields take any entry's locale-typed `alternates`. */
export type AnyEntry = Omit<Entry<string, object, string>, "locale" | "sys"> & { locale: string; sys: AnyPublishedSys };

/**
 * A reference that isn't selected: enough to render a link. `sys.locale` is the locale `sys.url` is in (null without a
 * URL): with a host per locale, the origin to put it on (`urlOf`), which is the reading locale's own for a page served
 * there from its fallback's content. A locale the host serves but the generated types don't know yet still arrives at
 * run time.
 */
export interface EntryStub<TType extends string = string, TLocale extends string = string> {
  id: string;
  type: TType;
  sys: { title: string | null; url: string | null; locale?: TLocale | null };
}

/**
 * A reference field's value when it isn't selected: a stub of an entry of one of the types it may point to. Selecting
 * the field (with `select`, later) returns the entry itself, typed as `Schema["types"][TType]`.
 */
export type RefStub<TType extends string = string, TLocale extends string = string> = EntryStub<TType, TLocale>;

/**
 * An asset reference's value: a stub with what rendering a file needs. The URL, media type, dimensions, duration,
 * upload time and focal point come from the asset's published blob, so they are `null` until it has one; `duration` is
 * in seconds; `placeholder` (a ThumbHash) is v1.
 * `decorative` marks a picture that is only decoration: front ends render it with `alt=""`.
 * Presets requested in `select` (`hero:card`) add `presets: { card: url }`.
 */
export interface AssetStub<TType extends string = string, TLocale extends string = string> extends EntryStub<TType, TLocale> {
  url: string | null;
  mediaType: string | null;
  width: number | null;
  height: number | null;
  duration: number | null;
  createdAt: IsoInstant | null;
  alt: string | null;
  decorative: boolean;
  focalPoint: FocalPoint | null;
  placeholder: string | null;
}

/** An internal link: a reference to an entry, resolved to its current URL (`null` when the target has none here). */
export interface InternalLink<TLocale extends string = string> {
  kind: "internal";
  ref: EntryStub<string, TLocale>;
  anchor: string | null;
  query: string | null;
  url: string | null;
  /** The locale `url` is in (with a host per locale, the origin to put it on: `urlOf`); null without a URL. */
  locale?: TLocale | null;
}

/** An external link: a URL with a safe scheme, or a relative path. */
export interface ExternalLink {
  kind: "external";
  href: string;
  url: string;
}

/** A `Link` field's value. Narrow on `kind`; both carry the `url` to render. */
export type Link<TLocale extends string = string> = InternalLink<TLocale> | ExternalLink;

/** An item of a list of plain objects: its fields, and a key that stays the same across reorders. */
export interface Keyed<T> {
  key: string;
  fields: T;
}

/**
 * A component: embedded in an entry's fields, with a key that stays the same across reorders and versions. A shared
 * component (a standalone component's own entry) carries that entry's id in `sys.ref` and comes back resolved, with
 * the locale of the document read in `sys.locale` (the reading locale, or one from its reading chain), so its fields
 * can be addressed in its own entry. Component lists are discriminated unions on `type`.
 */
export interface Component<TType extends string, TFields extends object, TLocale extends string = string> {
  key: string;
  type: TType;
  sys: { ref: string | null; locale?: TLocale };
  fields: TFields;
}

/** Where a resolved path lives. */
export interface ResolvedRoute<TLocale extends string = string> {
  site: string;
  /** The path's locale. A locale the host serves but the generated types don't know yet still arrives at run time. */
  locale: TLocale;
  path: string;
  /** With canonical fallback routing: the URL of the locale whose content is served at this path. */
  canonical?: string;
  /** The locale `canonical` is in (with a host per locale, it says which origin the canonical URL is on). */
  canonicalLocale?: TLocale;
}

/** `resolve` found a page. */
export interface ResolvedEntry<E extends AnyEntry, TLocale extends string = E["locale"]> {
  kind: "entry";
  entry: E;
  route: ResolvedRoute<TLocale>;
  /** The ancestors, root first. */
  breadcrumbs: EntryStub<string, TLocale>[];
}

/** `resolve` found a redirect. Redirects are returned, not followed: the front end owns the response. */
export interface ResolvedRedirect<TLocale extends string = string> {
  kind: "redirect";
  /** A path on the site, or an absolute URL (an external target, or an alias redirected to its origin). */
  location: string;
  status: 301 | 302 | 303 | 307 | 308;
  /**
   * The locale a path `location` is in: with a host per locale it says which origin the path is on (`redirectUrl`
   * makes it absolute when that isn't the request's). Absent for an absolute `location`. A locale the host serves but
   * the generated types don't know yet still arrives at run time.
   */
  locale?: TLocale;
}

/**
 * `resolve` found a path a manual redirect declares gone for good (410). It is not a missing route and not a redirect:
 * the front end answers HTTP 410 with its not-found page.
 */
export interface ResolvedGone<TLocale extends string = string> {
  kind: "gone";
  /** The locale of the path. A locale the host serves but the generated types don't know yet still arrives at run time. */
  locale: TLocale;
}

/**
 * The shape of the generated `Schema` interface: the entry types by key, the keys of the page types, and the sites
 * with their locales.
 */
export interface SchemaShape {
  types: Record<string, AnyEntry>;
  pageTypes: string;
  sites: Record<string, { locales: string }>;
}

/** The union of a schema's page types, its locale typed from the schema (or `TLocale`). */
export type PageEntry<S extends SchemaShape, TLocale extends string = LocaleOf<S>> = WithLocale<S["types"][S["pageTypes"] & keyof S["types"]], TLocale>;

/** The entry type for a type key, its locale typed from the schema (or `TLocale`). */
export type EntryOf<S extends SchemaShape, K extends keyof S["types"], TLocale extends string = LocaleOf<S>> = WithLocale<S["types"][K], TLocale>;

/** The schema's site ids. */
export type SiteOf<S extends SchemaShape> = keyof S["sites"] & string;

/** The locales of one of a schema's sites. */
export type SiteLocaleOf<S extends SchemaShape, K extends SiteOf<S>> = S["sites"][K]["locales"] & string;

/** The schema's locales: the union of its sites' locales (any string for a schema without sites). */
export type LocaleOf<S extends SchemaShape> = [SiteOf<S>] extends [never] ? string : SiteLocaleOf<S, SiteOf<S>>;

/** An entry type with its locale typed as `TLocale`. */
export type WithLocale<E, TLocale extends string> =
  E extends { type: infer TType extends string; fields: infer TFields extends object } ? Entry<TType, TFields, TLocale> : never;

/** The result of `resolve`: a page of one of the schema's page types, a redirect, or gone for good (410). A missing route throws. */
export type ResolveResult<S extends SchemaShape, TLocale extends string = LocaleOf<S>> = ResolvedEntry<PageEntry<S, TLocale>, TLocale> | ResolvedRedirect<TLocale> | ResolvedGone<TLocale>;

/** A field in the runtime `schema`: its kind and what it points to (what compiling a typed `select` needs). */
export interface SchemaFieldInfo {
  readonly kind: string;
  readonly targets?: readonly string[];
  readonly components?: readonly string[];
  readonly object?: string;
}

/** The runtime part of the generated module (`schema`), as the client reads it. */
export interface SchemaInfo {
  readonly hash: string;
  readonly sites: {
    readonly [id: string]: { readonly locales: readonly string[]; readonly defaultLocale: string; readonly urlStrategy?: string };
  };
  readonly types?: { readonly [key: string]: { readonly kind: string; readonly fields: { readonly [field: string]: SchemaFieldInfo } } };
  readonly objects?: { readonly [name: string]: { readonly fields: { readonly [field: string]: SchemaFieldInfo } } };
  readonly presets?: {
    readonly [name: string]: { readonly width: number | null; readonly height: number | null; readonly fit?: string; readonly formats?: readonly string[] };
  };
}

/**
 * A page of a tree walk, as the Query API returns it: the entry with `depth` (levels below the walk's root, which is 0)
 * and `hasChildren` (whether it has a child live in the locale that the reader sees, at the depth limit too). Its parent
 * is `sys.parent`.
 */
export type TreeItem<E> = E & { depth: number; hasChildren: boolean };

/**
 * `q.tree`: one page of a tree walk (docs/spec/06-api.md#trees), its pages in depth-first pre-order (each after its
 * parent, siblings in sort order). A page can hold fewer items than `limit`, none even (the host's work budget ran out
 * over pages hidden from the reader): only `next: null` ends the walk. `meta.treeVersion` changes when the locale's tree
 * may have changed; a walk whose version changes between pages may have skipped or repeated pages.
 */
export interface TreePage<E> {
  items: TreeItem<E>[];
  next: string | null;
  meta: { treeVersion: string };
}

/** A tree page with its children in sort order (`nestTree`, `cms.tree`). Below the depth asked for, `children` is empty and `hasChildren` still says whether there are any. */
export type TreeNode<E> = TreeItem<E> & { children: TreeNode<E>[] };

/**
 * `cms.tree`: the walk paged through and nested. `truncated` is true when it stopped at `maxNodes` before the end (the
 * last pages' `children` are then incomplete).
 */
export interface Tree<E> {
  root: TreeNode<E>;
  truncated: boolean;
}

/**
 * A served site as `GET /sites` returns it: its locales, URL strategy and, from the host's configuration in this
 * environment (`Aronia:Sites:{site}`), where it is public and whether search engines may index it. Build absolute URLs
 * from `origins[locale]` (each locale's origin: the site's `origin` for every locale, or each locale's own with a host
 * per locale), or pass the site to the SEO helpers.
 */
export interface Site {
  id: string;
  locales: string[];
  defaultLocale: string;
  urlStrategy: "localePrefix" | "localePrefixExceptDefault" | "singleLocale" | "hostPerLocale";
  /**
   * The site's origin (`https://www.example.com`, no trailing slash), or null when the host has none configured. With
   * a host per locale, the default locale's.
   */
  origin: string | null;
  /** The origin per locale (a locale without one is left out); empty when the site has no origin. */
  origins: Record<string, string>;
  /** Whether search engines may index the site (by default only in a production environment). */
  indexable: boolean;
}

/** `sites`: the served sites the request may read (a private site only with a token for it). */
export interface SiteList {
  items: Site[];
}

/** A canonical route, for sitemaps and static builds. */
export interface RouteItem {
  path: string;
  locale: string;
  id: string;
  type: string;
  lastModified: IsoInstant;
  /** The page's paths in its other locales. */
  alternates: Record<string, string>;
}

/** `routes`: every canonical route, by locale and then entry id (a stable order for paging, not a display order). */
export interface RouteList {
  items: RouteItem[];
  next: string | null;
}

/** A change in the feed: an entry live in a locale (`upsert`) or not any more (`remove`). */
export interface FeedItem {
  kind: "upsert" | "remove";
  id: string;
  type: string;
  locale: string;
  at: IsoInstant;
}

/**
 * `feed`: the changes since a cursor, naming at most `limit` entries (one change naming more, such as a moved parent's
 * descendants, continues in the next response). Poll again with `next`; `more` says there is more already.
 */
export interface Feed {
  items: FeedItem[];
  next: string;
  more: boolean;
}

// Authoring shapes. Drafts may be incomplete, so their fields are nullable.

/** System fields of an authoring read. */
export interface AuthoringSys {
  site: string | null;
  version: string | null;
  revision: number;
  status: "unpublished" | "published" | "changed";
  title: string | null;
  url: string | null;
  /** Where a preview of the layer read has the page, published or not; null when it has none there. An older host leaves it out. */
  address?: string | null;
  alternates: Record<string, string>;
  /** The locales the entry has variants in. */
  locales: string[];
  createdAt: IsoInstant;
  updatedAt: IsoInstant;
  publishedAt: IsoInstant | null;
  firstPublishedAt: IsoInstant | null;
  parent: string | null;
  /** Who is editing the entry now: its live edit leases (M11-D; on `entries.get`, not on write results). */
  leases?: EditLease[];
  /** The conflict markers a publish left on the drafts this read shows (M12-B; on `entries.get`, empty when there are none). */
  conflicts?: ConflictMarker[];
  /**
   * Who may read the entry on the Query API, as this read's layer has it (M20-A): `["public"]`, `["signedIn"]` or
   * visibility groups (a reader in one of them may read it).
   */
  visibility?: string[];
  /** What the published documents carry: its own, its type's minimum and its ancestors', each a list of names one of which a reader must hold; empty for public. */
  effectiveVisibility?: string[][];
  /** When the entry, as read in its locale, stops being published (issue 828): the earlier of its own time and the locale's. */
  publishUntil?: IsoInstant | null;
  /** The entry's own end time (its invariant part's), as the layer has it. */
  publishUntilEntry?: IsoInstant | null;
  /** The locale's own end time (its variant part's), as the layer has it; null for an entry without variants or a locale without one. */
  publishUntilLocale?: IsoInstant | null;
  /** The problem that stopped the worker taking the entry down at its end time, while the time stands. */
  publishUntilFailed?: { [key: string]: JsonValue } | null;
  /** True when the read's changeset records an end-time change for the part read. */
  publishUntilChanged?: boolean | null;
  /** True when this read's changeset records a change of the entry's own visibility (M20-D), as it records a move. */
  visibilityChanged?: boolean;
}

/** A live edit lease: the variant (null for an entry without variants), the layer (null for the shared draft, else a changeset's id), the holder, since when and until when unless renewed. */
export interface EditLease {
  locale: string | null;
  layer: string | null;
  actor: { kind: "user" | "service" | "system"; id: string; client: string | null };
  name: string | null;
  since: IsoInstant;
  expiresAt: IsoInstant;
}

/**
 * A conflict marker (docs/spec/03-content-model.md#three-kinds-of-state-per-part): the field changed on both sides, the published version
 * the draft's value was based on (`base`) and the one that changed it (`published`), the published value now (`theirs`)
 * and the draft's (`mine`). Resolved per field with `drafts.resolveConflicts`.
 */
export interface ConflictMarker {
  field: string;
  base: string | null;
  published: string | null;
  theirs: JsonValue;
  mine: JsonValue;
  at: IsoInstant | null;
  locale: string | null;
}

/**
 * A value as a draft may hold it: drafts can be incomplete at any depth. A required field inside a plain object or an
 * embedded component may still be `null`, and a shared component whose entry isn't published comes back with
 * `fields: null`. Lists stay lists (never `null`), with their items drafted. Values the server always returns whole
 * stay as they are: strings, numbers and booleans, rich-text documents, reference stubs, links, geo points and JSON.
 */
export type DraftValue<T> = T extends readonly (infer U)[]
  ? DraftValue<U>[]
  : T extends string | number | boolean | null
    ? T
    : T extends { readonly type: "doc" }
      ? T
      : T extends EntryStub
        ? T
        : T extends Link | GeoPoint
          ? T
          : T extends Component<infer K extends string, infer F extends object>
            ? { key: string; type: K; sys: { ref: string | null; locale?: string }; fields: DraftFields<F> | null }
            : T extends object
              ? DraftFields<T>
              : T;

/** A field of a draft: lists are never `null`; any other value may still be empty. */
export type DraftField<T> = T extends readonly (infer U)[] ? DraftValue<U>[] : DraftValue<T> | null;

/** Fields as a draft holds them: any of them may still be empty, at any depth. */
export type DraftFields<F extends object> = { [K in keyof F]: DraftField<F[K]> };

/** An entry as the Authoring API returns it (the shared draft over the published version). */
export interface Draft<E extends AnyEntry> {
  id: string;
  type: E["type"];
  locale: E["locale"] | null;
  sys: AuthoringSys;
  fields: DraftFields<E["fields"]>;
}

/**
 * The body of `PATCH /api/authoring/v1/entries/{id}`. `set` takes top-level fields here; nested paths
 * (`seo.title`, `sections[k:7Hq2].headline`) are accepted by the API too. `locale` picks the variant localized fields
 * go to.
 */
export interface FieldPatch<E extends AnyEntry> {
  locale?: E["locale"];
  set?: Partial<DraftFields<E["fields"]>>;
  unset?: (keyof E["fields"] & string)[];
  baseRevision?: number;
}

/** A page of a listing (docs/spec/06-api.md#shape): `next` is the cursor of the next page, null on the last one. */
export interface EntryList<E> {
  items: E[];
  next: string | null;
  /** Only with `count=exact`. */
  total?: number;
}

/**
 * `counts`: how many entries have each value of a field, the largest counts first. `more` says that values were left out
 * at the limit.
 */
export interface ValueCounts<V> {
  items: { value: V; count: number }[];
  more: boolean;
}

/** A search result page: entries, best match first, each with `meta.snippet` when the search asked for snippets. */
export interface SearchList<E> {
  items: SearchHit<E>[];
  next: string | null;
  /** Only with `count=exact`: how many hits a reader can page through. */
  total?: number;
  /** Only with `count=exact`: `exact`, `moreThan` (there are more matches than `total`, the full-text ranked cap) or `ranked` (semantic and hybrid search: how many documents were ranked). */
  totalKind?: "exact" | "moreThan" | "ranked";
}

/** A search result: the entry, and with `snippet: true` what matched in it. */
export type SearchHit<E> = E & { meta?: { snippet: SearchSnippet | null } };

/** An excerpt of an entry's searchable text; `matches` are UTF-16 offsets into `text` (`text.slice(start, end)`). */
export interface SearchSnippet {
  text: string;
  matches: { start: number; end: number }[];
  /** The heading above the first match, when it is in a rich text field below a heading: where on the page to link to. */
  section?: SnippetSection;
}

/** Where a snippet's first match is: under a heading of a rich text field. */
export interface SnippetSection {
  /** The rich text field's key. */
  field: string;
  /** The heading's position among the field's top-level headings, 0 first. */
  index: number;
  heading: string;
  level: number;
  /** The heading's own anchor (`attrs.id`), when it names one; a renderer uses it before one made from the text. */
  id?: string;
}

/** A scalar a `where` compares with. */
export type WhereScalar = string | number | boolean;

/** The wire form of `where`: a field to a value (equality) or to operators; `or`/`and` take lists. */
export interface WhereInput {
  [field: string]: WhereScalar | readonly WhereScalar[] | WhereInput | readonly WhereInput[] | undefined;
}
