import { withoutMarks } from "./marks.js";
import { AroniaError, DeadlineError, problemError, toProblem, type ProblemDetails } from "./errors.js";
import { ARONIA_URL_MISSING } from "./cms-url.js";
import { isProduction } from "./env.js";
import { nestTree } from "./navigation.js";
import {
  documentId,
  declaresVariable,
  graphqlProblem,
  resolveDocument,
  type GraphQLDocument,
  type GraphQLError,
  type GraphQLResult,
  type TrustedDocuments,
  type VariablesArgument,
} from "./graphql.js";
import {
  canonicalJson,
  compileSelect,
  type CountableOf,
  type CountedValue,
  type Select,
  type Selected,
  type SelectInput,
  type SingletonsOf,
  type SortKey,
  type TypeKeyOf,
  type Where,
} from "./query.js";
import type {
  EntryList,
  Feed,
  LocaleOf,
  ResolvedEntry,
  ResolvedGone,
  ResolvedRedirect,
  RouteList,
  SchemaInfo,
  SchemaShape,
  SearchList,
  Site,
  SiteList,
  SiteLocaleOf,
  SiteOf,
  Tree,
  TreePage,
  ValueCounts,
  WhereInput,
} from "./types.js";

/** The Query API's base path on an Aronia host. */
export const QUERY_API_PATH = "/api/query/v1";

/** The most sub-queries a batch holds (docs/spec/06-api.md#batch). */
export const MAX_BATCH = 10;

/** The most pages `cms.tree` collects unless told otherwise (`maxNodes`). */
export const DEFAULT_TREE_NODES = 10_000;

/** The largest page the Query API returns (`limit`, docs/spec/06-api.md). */
const MAX_PAGE = 500;

/**
 * The arguments of each query kind, in the shape `batch` sends them (docs/spec/06-api.md#batch:
 * `{ "page": { "resolve": { "site": "main", "path": "/hello" } } }`): `where` as JSON, `sort` as a list, `select` in
 * the compact syntax. The typed builder (`client.q`) produces them; nothing parses URLs.
 */
export interface QueryArgs {
  /** `locale` names the locale the path is in; a site with a host per locale needs it (its paths have no locale prefix). */
  resolve: { site: string; path: string; locale?: string; select?: string };
  /** A full URL, its site picked by the host (`GET /resolve?url=`; the host's configured host names). */
  resolveUrl: { url: string; select?: string };
  entries: {
    site: string;
    type?: string;
    locale?: string;
    where?: WhereInput;
    sort?: readonly string[];
    limit?: number;
    offset?: number;
    cursor?: string;
    select?: string;
    count?: "exact";
  };
  counts: { site: string; type: string; by: string; locale?: string; where?: WhereInput; limit?: number };
  entry: { site: string; id: string; locale?: string; select?: string };
  tree: { site: string; root?: string; depth?: number; locale?: string; select?: string; limit?: number; cursor?: string };
  singleton: { site: string; type: string; key?: string; locale?: string; select?: string };
  routes: { site: string; locale?: string; limit?: number; cursor?: string };
  search: {
    site: string;
    q: string;
    type?: string;
    locale?: string;
    where?: WhereInput;
    mode?: "fts";
    select?: string;
    limit?: number;
    offset?: number;
    cursor?: string;
    count?: "exact";
    snippet?: boolean;
    prefix?: boolean;
  };
  feed: { site: string; since?: string; limit?: number };
  /** One served site: its locales, URL strategy, origin and whether it may be indexed. */
  site: { site: string };
  /** The served sites the request may read. */
  sites: Record<never, never>;
  /** Sub-queries by name, each `{ kind: args }`. */
  batch: { queries: { readonly [name: string]: BatchEntry } };
}

export type QueryKind = keyof QueryArgs;

/** The kinds a batch can hold (the feed moves on by itself, so it isn't one; sites are configuration). */
export type BatchableKind = Exclude<QueryKind, "feed" | "batch" | "site" | "sites">;

/** One sub-query of a batch on the wire: `{ "resolve": { "site": …, "path": … } }`. */
export type BatchEntry = { [K in BatchableKind]?: QueryArgs[K] };

/**
 * A query, described but not yet sent: what to read, not how to fetch it. `client.q` builds them and `client.run`
 * sends them. A batch is a record of these. `buildRequest` is the one place that turns a query into a request.
 */
export type Query<TResult, K extends QueryKind = QueryKind> = {
  [P in K]: {
    readonly kind: P;
    readonly args: Readonly<QueryArgs[P]>;
    /** Carries the result type; never set at runtime. */
    readonly __result?: TResult;
  };
}[K];

/** A query as one entry of a batch: `{ "resolve": { "site": …, "path": … } }`. */
export function toBatchEntry(query: Query<unknown>): BatchEntry {
  if (!isBatchable(query)) {
    throw new TypeError(`A batch can't hold a ${query.kind} query.`);
  }
  return { [query.kind]: { ...query.args } } as BatchEntry;
}

/** Whether a batch can hold the query (`BatchableKind`). */
function isBatchable(query: Query<unknown>): query is Query<unknown, BatchableKind> {
  return query.kind !== "feed" && query.kind !== "batch" && query.kind !== "site" && query.kind !== "sites";
}

/** The name a query too long for a URL takes in the one-item batch it is posted as. */
const LONG_QUERY = "query";

function set(params: Record<string, string>, name: string, value: string | number | undefined): void {
  if (value !== undefined) params[name] = String(value);
}

const enc = encodeURIComponent;

/** The HTTP request for a query: the path below the Query API's base path and its query-string parameters. */
export function buildRequest(query: Query<unknown>): { path: string; params: Record<string, string> } {
  const params: Record<string, string> = {};
  switch (query.kind) {
    case "resolve": {
      const { site, path, locale, select } = query.args;
      set(params, "path", path);
      set(params, "locale", locale);
      set(params, "select", select);
      return { path: `/sites/${enc(site)}/resolve`, params };
    }
    case "resolveUrl": {
      const { url, select } = query.args;
      set(params, "url", url);
      set(params, "select", select);
      return { path: "/resolve", params };
    }
    case "entries": {
      const { site, type, locale, where, sort, limit, offset, cursor, select, count } = query.args;
      set(params, "site", site);
      set(params, "type", type);
      set(params, "locale", locale);
      if (sort !== undefined && sort.length > 0) params["sort"] = sort.join(",");
      set(params, "limit", limit);
      set(params, "offset", offset);
      set(params, "cursor", cursor);
      set(params, "select", select);
      set(params, "count", count);
      if (where !== undefined) flattenWhere(where, "where", params);
      return { path: "/entries", params };
    }
    case "counts": {
      const { site, type, by, locale, where, limit } = query.args;
      set(params, "site", site);
      set(params, "type", type);
      set(params, "by", by);
      set(params, "locale", locale);
      set(params, "limit", limit);
      if (where !== undefined) flattenWhere(where, "where", params);
      return { path: "/entries/counts", params };
    }
    case "entry": {
      const { site, id, locale, select } = query.args;
      set(params, "site", site);
      set(params, "locale", locale);
      set(params, "select", select);
      return { path: `/entries/${enc(id)}`, params };
    }
    case "tree": {
      const { site, root, depth, locale, select, limit, cursor } = query.args;
      set(params, "root", root);
      set(params, "depth", depth);
      set(params, "locale", locale);
      set(params, "select", select);
      set(params, "limit", limit);
      set(params, "cursor", cursor);
      return { path: `/sites/${enc(site)}/tree`, params };
    }
    case "singleton": {
      const { site, type, key, locale, select } = query.args;
      set(params, "key", key);
      set(params, "locale", locale);
      set(params, "select", select);
      return { path: `/sites/${enc(site)}/singletons/${enc(type)}`, params };
    }
    case "routes": {
      const { site, locale, limit, cursor } = query.args;
      set(params, "locale", locale);
      set(params, "limit", limit);
      set(params, "cursor", cursor);
      return { path: `/sites/${enc(site)}/routes`, params };
    }
    case "search": {
      const { site, q, type, locale, where, mode, select, limit, offset, cursor, count, snippet, prefix } = query.args;
      set(params, "site", site);
      set(params, "q", q);
      set(params, "type", type);
      set(params, "locale", locale);
      set(params, "mode", mode);
      set(params, "select", select);
      set(params, "limit", limit);
      set(params, "offset", offset);
      set(params, "cursor", cursor);
      set(params, "count", count);
      if (where !== undefined) flattenWhere(where, "where", params);
      set(params, "snippet", snippet === true ? "true" : undefined);
      set(params, "prefix", prefix === true ? "true" : undefined);
      return { path: "/search", params };
    }
    case "feed": {
      const { site, since, limit } = query.args;
      set(params, "site", site);
      set(params, "since", since);
      set(params, "limit", limit);
      return { path: "/feed", params };
    }
    case "site":
      return { path: `/sites/${enc(query.args.site)}`, params };
    case "sites":
      return { path: "/sites", params };
    case "batch":
      return { path: "/batch", params: { q: canonicalJson(query.args.queries) } };
  }
}

/**
 * `where` in the Query API's bracket syntax (docs/spec/06-api.md#paging-selection-filtering):
 * `{ publishedOn: { gte: "2027-01-01" } }` becomes `where[publishedOn][gte]=2027-01-01`, a list of values is sent
 * comma-separated, and `or`/`and` lists get indices.
 */
function flattenWhere(value: unknown, prefix: string, params: Record<string, string>): void {
  if (Array.isArray(value)) {
    if (value.every((v) => v !== null && typeof v === "object")) {
      value.forEach((v, i) => flattenWhere(v, `${prefix}[${i}]`, params));
    } else {
      params[prefix] = value.map(String).join(",");
    }
  } else if (value !== null && typeof value === "object") {
    for (const [key, inner] of Object.entries(value)) {
      if (inner !== undefined) flattenWhere(inner, `${prefix}[${key}]`, params);
    }
  } else if (value !== undefined) {
    params[prefix] = String(value);
  }
}

/** The request URL for a query: base URL, Query API path, and the parameters sorted by name. */
export function buildUrl(baseUrl: string, query: Query<unknown>): string {
  const { path, params } = buildRequest(query);
  const search = new URLSearchParams();
  for (const key of Object.keys(params).sort()) {
    search.append(key, params[key]!);
  }
  const qs = search.toString();
  return `${baseUrl.replace(/\/+$/, "")}${QUERY_API_PATH}${path}${qs ? `?${qs}` : ""}`;
}

/** Receives the cache tags of every response, so a page can tag itself (`Cache-Tag`, `Surrogate-Key`). */
export interface TagCollector {
  add(tags: readonly string[]): void;
}

/** A tag collector that keeps the tags it receives, de-duplicated in arrival order. */
export function createTagCollector(): TagCollector & { readonly tags: readonly string[] } {
  const seen = new Set<string>();
  return {
    add(tags) {
      for (const tag of tags) seen.add(tag);
    },
    get tags() {
      return [...seen];
    },
  };
}

export interface ClientOptions<S extends SchemaShape, TSite extends SiteOf<S> = SiteOf<S>> {
  /** The host's base URL, such as `https://cms.example.com`. Server-side code usually reads it from `ARONIA_URL`. */
  baseUrl: string;
  /** The site queries use unless they name one. Defaults to the schema's only site, when it has exactly one. */
  site?: TSite;
  /** A read token (`arr_…`). Optional for public sites. Server-only: never ship it to a browser. */
  token?: string;
  /**
   * The visitor a request reads for (docs/spec/07-frontend.md#members-only-content), sent as `Aronia-Visitor-Groups`:
   * a signed-in visitor's visibility groups (a subset of the read token's), or `null` for a visitor who isn't signed in
   * (public content only). Without it the token reads with all its groups. Usually given per request (or with
   * `withVisitor`), from the front end's own sign-in.
   */
  visitor?: Visitor | null;
  /** The generated `schema` constant. A typed `select` needs it (field kinds decide the wire syntax). */
  schema?: SchemaInfo;
  /** A fetch implementation. Defaults to the global `fetch`. */
  fetch?: typeof fetch;
  /** Per-attempt timeout in milliseconds. Default 10 000. */
  timeoutMs?: number;
  /** How often a GET is retried after a network failure or a 502, 503 or 504. Default 1. */
  retries?: number;
  /**
   * The most a read may take in all, in milliseconds, from when it is sent to its answer: every attempt and every retry,
   * and a slow body too. Default: none (only `timeoutMs` per attempt); `0` means no limit too. The framework adapters
   * give every page view one limit (10 000 by default) shared by all of its reads, through `withDeadline`; a client of
   * its own can take one here too. Values too large for a timer are capped to about 24.8 days. When it runs out the read
   * throws a `DeadlineError` (code `unavailable`, reason `deadline`).
   */
  deadlineMs?: number;
  /** Extra request headers. A token given here as `Authorization` reads for the visitor as `token` does, which takes its place. */
  headers?: Record<string, string>;
  /** The response header that carries cache tags, as the host is configured (`Cache-Tag` or `Surrogate-Key`). */
  cacheTagHeader?: string;
  /**
   * The longest URL sent as a GET (cacheable). A longer batch is a POST, and so is any other query a batch can hold, as a
   * batch of one (never stored by shared caches, and not retried). Default 4000.
   */
  batchGetLimit?: number;
  /**
   * The trusted documents `aronia codegen --graphql-documents` writes (`documents` from `aronia.documents.gen.ts`): how
   * `graphql` finds an operation's id and text by its name.
   */
  documents?: TrustedDocuments;
  /**
   * Whether `graphql` sends trusted documents by id (`GET /graphql?id=`, CDN-cacheable; the host runs only registered
   * documents outside development) or as text (ad hoc, which a development host runs). Default: by id when `NODE_ENV` is
   * `production`.
   */
  trustedDocuments?: boolean;
}

export interface RequestOptions {
  signal?: AbortSignal;
  /** A token for this request only, such as a preview token (`arp_…`). Overrides the client's token. */
  token?: string;
  /** The visitor this request reads for (their groups, or `null`: not signed in); overrides the client's. Needs a read token. */
  visitor?: Visitor | null;
  /**
   * The most this read may take, in milliseconds from now. The earliest of this, the client's `deadlineMs` and
   * `withDeadline`'s deadline applies; `0` means no limit for this call. Change feeds (`feed`) aren't limited by the
   * client's deadline unless this is given.
   */
  deadlineMs?: number;
}

/** A signed-in visitor: the visibility groups they are in (none: signed in, in no group). */
export interface Visitor {
  groups: readonly string[];
}

/** What separates names (in a stored visibility and in the header), whitespace and control characters: never in a group's name. */
const NOT_IN_GROUP = /[|&,\p{Cc}\p{Z}]/u;

/** A group's name is ASCII only: no letter outside it can be sent in the header. */
const ASCII_GROUP = /^[\x21-\x7e]+$/;

/**
 * Whether a visibility group can be called this: what a read token can be given (`CreateToken.Validate`;
 * tests/fixtures/visibility/groups.json holds both to it). A model that declares its groups is stricter.
 */
function isGroupName(name: unknown): name is string {
  return typeof name === "string" && name.length > 0 && name.length <= 64 && name !== "public" && name !== "signedIn" && ASCII_GROUP.test(name) && !NOT_IN_GROUP.test(name);
}

/**
 * The `Aronia-Visitor-Groups` value for a visitor: their groups, `signedIn` for one in no group (an empty header may not
 * be sent), or `public` for a visitor who isn't signed in (`null`). The header lists names with commas, so a name no
 * read token can hold (a sign-in provider's own, passed on as it is) throws a TypeError that says which.
 */
export function visitorHeader(visitor: Visitor | null): string {
  if (visitor === null) return "public";
  for (const group of visitor.groups) {
    if (!isGroupName(group)) {
      throw new TypeError(
        `${JSON.stringify(group)} can't be a visibility group's name: one has 1 to 64 ASCII characters, without spaces, '|', '&' or ',' (public and signedIn are implied). ` +
          "Map the sign-in's groups to the ones the read token holds; a signed-in visitor in none of them is { groups: [] }.",
      );
    }
  }
  return visitor.groups.length === 0 ? "signedIn" : visitor.groups.join(", ");
}

/** A client's visitor as its reads send it: the header (null: none), or why it can't be sent, which each read throws. */
type VisitorScope = string | null | { readonly error: unknown };

/** The visitor as given now, whatever the caller does with the object later. A name that can't be sent fails the reads, not a page that reads nothing. */
function visitorScope(visitor: Visitor | null | undefined): VisitorScope {
  if (visitor === undefined) return null;
  try {
    return visitorHeader(visitor);
  } catch (error) {
    return { error };
  }
}

/** `graphql`'s options: a request's, and whether to send this document by id (default: the client's `trustedDocuments`). */
export interface GraphQLRequestOptions extends RequestOptions {
  trusted?: boolean;
}

/** The keys of a schema's page types. */
export type PageKeyOf<S extends SchemaShape> = S["pageTypes"] & TypeKeyOf<S>;

/** The singleton types (every type when the generated module doesn't list them). */
export type SingletonKeyOf<S extends SchemaShape> = [keyof SingletonsOf<S>] extends [never] ? TypeKeyOf<S> : keyof SingletonsOf<S> & TypeKeyOf<S>;

/** What `resolve` returns for a selection: the page as selected, a redirect, or gone for good (410). A missing route throws. */
export type ResolveResultOf<S extends SchemaShape, X, TLocale extends string = LocaleOf<S>> =
  | ResolvedEntry<Selected<S, PageKeyOf<S>, X, TLocale>, TLocale>
  | ResolvedRedirect<TLocale>
  | ResolvedGone<TLocale>;

/** Options every query takes. */
interface SiteOption<S extends SchemaShape> {
  site?: SiteOf<S> | undefined;
}

export interface ResolveQueryOptions<S extends SchemaShape, X, TLocale extends string = LocaleOf<S>> extends SiteOption<S> {
  /**
   * The locale the path is in. Required on a site with a host per locale (`hostPerLocale`: no locale in its paths, so
   * "/" is every locale's root); elsewhere the path's prefix says it. The adapters pass the request host's locale.
   */
  locale?: TLocale;
  /** What to return of the page (any page type's fields: those its own type lacks are left out); references expanded when selected. Default: every field. */
  select?: X;
}

export interface ResolveUrlOptions<X> {
  /** What to return of the page (any page type's fields: those its own type lacks are left out); references expanded when selected. Default: every field. */
  select?: X;
}

export interface EntriesOptions<S extends SchemaShape, K, X, TLocale extends string = LocaleOf<S>> extends SiteOption<S> {
  /**
   * The locale to list in (the site's default without one). With a fallback chain the list also has entries that only a
   * locale later in the chain has, each served in that locale (its `locale` says which); add `where: { locale }` to
   * keep only entries with content in this one.
   */
  locale?: TLocale;
  /** Filters on `[Filterable]` and system fields: `{ publishedOn: { gte: "2027-01-01" } }`. */
  where?: Where<S, K, TLocale>;
  /** Up to four sort keys, `-` for descending: `["-publishedOn", "title"]`. */
  sort?: readonly SortKey<S, K>[];
  /** Page size, 1 to 500 (default 50). */
  limit?: number;
  /** Entries to skip before the page, 0 to 10 000 (default 0); not with `cursor`. */
  offset?: number;
  /** The `next` of the previous page. */
  cursor?: string;
  select?: X;
  /** Adds `total` (one more query). */
  count?: "exact";
}

export interface CountsOptions<S extends SchemaShape, K, TLocale extends string = LocaleOf<S>> extends SiteOption<S> {
  /** The locale to count in, as a listing reads it: with a fallback chain, entries only a later locale has count too. */
  locale?: TLocale;
  /** Which entries count: a listing's `where`. */
  where?: Where<S, K, TLocale>;
  /** The most values, 1 to 500 (default 50). */
  limit?: number;
}

export interface EntryOptions<S extends SchemaShape, K, X, TLocale extends string = LocaleOf<S>> extends SiteOption<S> {
  /** The entry's type, when known: it types the result and the selection. */
  type?: K;
  locale?: TLocale;
  select?: X;
}

export interface TreeOptions<S extends SchemaShape, X, TLocale extends string = LocaleOf<S>> extends SiteOption<S> {
  /** The page to start from (default: the site's root page). */
  root?: string;
  /** Levels below the root, 0 to 64 (default: every level). `depth: 1` with a `root` is a page's children, for a menu that opens on click. */
  depth?: number;
  locale?: TLocale;
  select?: X;
  /** Page size, 1 to 500 (default 50); a page can hold fewer. */
  limit?: number;
  /** The `next` of the previous page. */
  cursor?: string;
}

/** `cms.tree`'s options: the tree's, how many pages to collect at most, and how many to ask for at a time. */
export interface TreeWalkOptions<S extends SchemaShape, X, TLocale extends string = LocaleOf<S>> extends Omit<TreeOptions<S, X, TLocale>, "limit" | "cursor"> {
  /** The most pages to collect (default 10 000): the walk stops there and the result says `truncated`. */
  maxNodes?: number;
  /** The most pages one request asks for, 1 to 500 (default 500): fewer for a `select` the host refuses as `tooComplex` at this many. */
  pageSize?: number;
}

export interface SingletonOptions<S extends SchemaShape, X, TLocale extends string = LocaleOf<S>> extends SiteOption<S> {
  /** A keyed singleton's key (a menu's). */
  key?: string;
  locale?: TLocale;
  select?: X;
}

export interface RoutesOptions<S extends SchemaShape, TLocale extends string = LocaleOf<S>> extends SiteOption<S> {
  locale?: TLocale;
  limit?: number;
  cursor?: string;
}

export interface SearchOptions<S extends SchemaShape, K, X, TLocale extends string = LocaleOf<S>> extends SiteOption<S> {
  /** Only these types. */
  type?: K | readonly K[];
  locale?: TLocale;
  /** Filters on `[Filterable]` and system fields, as a listing's `where`: applied before candidates are ranked. */
  where?: Where<S, K>;
  select?: X;
  limit?: number;
  /** Ranked hits to skip before the page, 0 to 10 000 (default 0); not with `cursor`. */
  offset?: number;
  cursor?: string;
  /** Adds `total` and `totalKind` (one more query for full text). */
  count?: "exact";
  /**
   * Each item carries `meta.snippet`: an excerpt of its searchable text with the matches marked (see `snippetParts`), and
   * the heading above the first match (`section`).
   */
  snippet?: boolean;
  /** Search as you type: the last word of `q`, when `q` doesn't end in a space, also finds the words it begins. */
  prefix?: boolean;
}

export interface FeedOptions<S extends SchemaShape> extends SiteOption<S> {
  /**
   * The `next` of the previous call (left out: from the start), or `"latest"` to start at the end of the log now: the
   * response has empty `items` and `more` false, and its `next` is the cursor from then on.
   */
  since?: string;
  limit?: number;
}

/** A sub-query that failed in a batch: its problem (without a trace id), in place of its result. */
export type BatchProblem = ProblemDetails;

/** A batch's response: each name holds its query's result or its problem (undefined when the entry was), and `meta` the merged cache tags. */
export type BatchResult<Q> = {
  [N in keyof Q]: NonNullable<Q[N]> extends Query<infer R> ? R | BatchProblem | (undefined extends Q[N] ? undefined : never) : never;
} & { meta: { cacheTags: string[] } };

/** Whether a batch result is a problem (a failed sub-query) rather than the query's result. */
export function isProblem(value: unknown): value is BatchProblem {
  return (
    typeof value === "object" &&
    value !== null &&
    typeof (value as { code?: unknown }).code === "string" &&
    typeof (value as { status?: unknown }).status === "number" &&
    typeof (value as { title?: unknown }).title === "string"
  );
}

/** A batch result's value, or the AroniaError its problem describes. */
export function unwrap<T>(value: T | BatchProblem): T {
  if (isProblem(value)) throw problemError(value);
  return value;
}

/** The locale a call uses: the named site's when it names one, else the client's. */
export type LocaleForSite<S extends SchemaShape, TLocale extends string, TSite extends SiteOf<S> | undefined> =
  [TSite] extends [undefined] ? TLocale : TSite extends SiteOf<S> ? SiteLocaleOf<S, TSite> : TLocale;

/** Options that may name a site, typed so the site is inferred from what the caller passes. */
type WithSite<O, TSite> = Omit<O, "site"> & { site?: TSite };

/** Builds query descriptors, typed by the schema and the client's locale type. */
export interface QueryBuilder<S extends SchemaShape, TLocale extends string = LocaleOf<S>> {
  /** The catch-all route: what is published at `path`. Naming another site takes that site's locales. */
  resolve<const X extends Select<S, PageKeyOf<S>> | undefined = undefined, const TSite extends SiteOf<S> | undefined = undefined>(
    path: string,
    options?: WithSite<ResolveQueryOptions<S, X, LocaleOf<S>>, TSite>,
  ): Query<ResolveResultOf<S, X, LocaleForSite<S, TLocale, TSite>>, "resolve">;
  /** What is published at a full URL, its site picked by the URL's host: any of the schema's locales. */
  resolveUrl<const X extends Select<S, PageKeyOf<S>> | undefined = undefined>(
    url: string,
    options?: ResolveUrlOptions<X>,
  ): Query<ResolveResultOf<S, X, LocaleOf<S>>, "resolveUrl">;
  /**
   * A listing of one type's entries, or of several types' in one sort and one cursor (`["article", "news"]`; `where`
   * and `sort` then take the fields every one of them can filter and sort on, and `"...article": { … }` selects per type).
   */
  entries<K extends TypeKeyOf<S>, const X extends Select<S, K> | undefined = undefined, const TSite extends SiteOf<S> | undefined = undefined>(
    type: K | readonly K[],
    options?: WithSite<EntriesOptions<S, NoInfer<K>, X, LocaleOf<S>>, TSite>,
  ): Query<EntryList<Selected<S, K, X, LocaleForSite<S, TLocale, TSite>>>, "entries">;
  /** How many entries have each value of one `[Filterable]` field, the largest counts first (a tag cloud, a menu with numbers). */
  counts<K extends TypeKeyOf<S>, F extends CountableOf<S, NoInfer<K>>, const TSite extends SiteOf<S> | undefined = undefined>(
    type: K | readonly K[],
    by: F,
    options?: WithSite<CountsOptions<S, NoInfer<K>, LocaleOf<S>>, TSite>,
  ): Query<ValueCounts<CountedValue<S, K, F>>, "counts">;
  /** One entry by id, in the locale (or the first of its fallback chain where it is live). */
  entry<K extends TypeKeyOf<S> = TypeKeyOf<S>, const X extends Select<S, K> | undefined = undefined, const TSite extends SiteOf<S> | undefined = undefined>(
    id: string,
    options?: WithSite<EntryOptions<S, K, X, LocaleOf<S>>, TSite>,
  ): Query<Selected<S, K, X, LocaleForSite<S, TLocale, TSite>>, "entry">;
  /**
   * One page of a tree walk: a page and its descendants in depth-first pre-order with `depth` and `hasChildren` (see
   * `TreePage`). Follow `next` (or use `pages`), or let `cms.tree` page through and nest them.
   */
  tree<const X extends Select<S, PageKeyOf<S>> | undefined = undefined, const TSite extends SiteOf<S> | undefined = undefined>(
    options?: WithSite<TreeOptions<S, X, LocaleOf<S>>, TSite>,
  ): Query<TreePage<Selected<S, PageKeyOf<S>, X, LocaleForSite<S, TLocale, TSite>>>, "tree">;
  /** The site's singleton of a type (settings, a footer; a menu with `key`). */
  singleton<K extends SingletonKeyOf<S>, const X extends Select<S, K> | undefined = undefined, const TSite extends SiteOf<S> | undefined = undefined>(
    type: K,
    options?: WithSite<SingletonOptions<S, X, LocaleOf<S>>, TSite>,
  ): Query<Selected<S, K, X, LocaleForSite<S, TLocale, TSite>>, "singleton">;
  /** Every canonical route with its alternates and last change, for sitemaps and static builds, by locale and then entry id. */
  routes<const TSite extends SiteOf<S> | undefined = undefined>(options?: WithSite<RoutesOptions<S, LocaleOf<S>>, TSite>): Query<RouteList, "routes">;
  /** Full-text search in a locale, best match first. `q` takes web-search syntax. */
  search<K extends TypeKeyOf<S> = TypeKeyOf<S>, const X extends Select<S, K> | undefined = undefined, const TSite extends SiteOf<S> | undefined = undefined>(
    q: string,
    options?: WithSite<SearchOptions<S, K, X, LocaleOf<S>>, TSite>,
  ): Query<SearchList<Selected<S, K, X, LocaleForSite<S, TLocale, TSite>>>, "search">;
  /** The change feed since a cursor (not batchable; never cached). */
  feed(options?: FeedOptions<S>): Query<Feed, "feed">;
  /** A served site: its locales, URL strategy, origin and whether it may be indexed (not batchable). Default: the client's site. */
  site(id?: SiteOf<S>): Query<Site, "site">;
  /** The served sites the request may read (not batchable). */
  sites(): Query<SiteList, "sites">;
  /** Several queries in one round trip (up to 10, named; not `meta`). */
  batch<const Q extends Record<string, Query<unknown, BatchableKind>>>(queries: Q & { meta?: never }): Query<BatchResult<Q>, "batch">;
}

/** The query kinds that page with `next`. */
export type PagedKind = "entries" | "search" | "routes" | "tree";

export interface AroniaClient<S extends SchemaShape, TLocale extends string = LocaleOf<S>> {
  readonly q: QueryBuilder<S, TLocale>;
  /**
   * The site queries use unless they name one: `site` from `createClient` or `forSite`, else the schema's only site;
   * null on a schema with several sites (queries then name theirs, or go through `forSite`).
   */
  readonly siteId: SiteOf<S> | null;
  /** The host's base URL, as given to `createClient` (without a slash at its end). */
  readonly baseUrl: string;
  /** The hash of the generated `schema` given to `createClient`, or null when none was given. */
  readonly schemaHash: string | null;
  /** Sends a query. */
  run<T>(query: Query<T>, options?: RequestOptions): Promise<T>;
  /**
   * What is published at `path`: `{ kind: "entry" }` with the typed entry, `{ kind: "redirect" }`, or `{ kind: "gone" }`
   * for a path gone for good (410). Nothing at that path throws an AroniaError with code `not_found`. Naming another
   * site takes that site's locales.
   */
  resolve<const X extends Select<S, PageKeyOf<S>> | undefined = undefined, const TSite extends SiteOf<S> | undefined = undefined>(
    path: string,
    options?: WithSite<ResolveQueryOptions<S, X, LocaleOf<S>>, TSite> & RequestOptions,
  ): Promise<ResolveResultOf<S, X, LocaleForSite<S, TLocale, TSite>>>;
  /**
   * What is published at a full URL (`https://www.example.com/en/hello`), its site picked by the host from the host
   * names it has configured: the same result as `resolve`, typed with all of the schema's locales. An unknown host
   * throws an AroniaError with code `not_found` and reason `host`.
   */
  resolveUrl<const X extends Select<S, PageKeyOf<S>> | undefined = undefined>(
    url: string,
    options?: ResolveUrlOptions<X> & RequestOptions,
  ): Promise<ResolveResultOf<S, X, LocaleOf<S>>>;
  /**
   * A page of one type's entries, or several types' (`["article", "news"]`): `{ items, next }`. Send `next` back as
   * `cursor` for the next page, or use `pages`.
   */
  entries<K extends TypeKeyOf<S>, const X extends Select<S, K> | undefined = undefined, const TSite extends SiteOf<S> | undefined = undefined>(
    type: K | readonly K[],
    options?: WithSite<EntriesOptions<S, NoInfer<K>, X, LocaleOf<S>>, TSite> & RequestOptions,
  ): Promise<EntryList<Selected<S, K, X, LocaleForSite<S, TLocale, TSite>>>>;
  /**
   * How many entries have each value of one `[Filterable]` reference, list, enum or boolean field, the largest counts
   * first: `cms.counts("article", "tags")`. A reference's value is a stub with the target's title and URL, so a tag cloud
   * needs no other read; targets that aren't live in the locale, or that the reader can't see, are left out.
   */
  counts<K extends TypeKeyOf<S>, F extends CountableOf<S, NoInfer<K>>, const TSite extends SiteOf<S> | undefined = undefined>(
    type: K | readonly K[],
    by: F,
    options?: WithSite<CountsOptions<S, NoInfer<K>, LocaleOf<S>>, TSite> & RequestOptions,
  ): Promise<ValueCounts<CountedValue<S, K, F>>>;
  entry<K extends TypeKeyOf<S> = TypeKeyOf<S>, const X extends Select<S, K> | undefined = undefined, const TSite extends SiteOf<S> | undefined = undefined>(
    id: string,
    options?: WithSite<EntryOptions<S, K, X, LocaleOf<S>>, TSite> & RequestOptions,
  ): Promise<Selected<S, K, X, LocaleForSite<S, TLocale, TSite>>>;
  /**
   * The navigation tree from a root page (default: the site's root), down to `depth` levels (default: every level),
   * paged through and nested: `{ root, truncated }`, each node with `depth`, `hasChildren` and `children` in sort order.
   * It stops at `maxNodes` pages (default 10 000; `truncated` then). If the tree changes while it pages (the page's
   * `treeVersion` changes), it starts over once; if it changes again, it finishes the walk, keeping the first copy of a
   * page seen twice and leaving out pages whose parent it hasn't seen.
   */
  tree<const X extends Select<S, PageKeyOf<S>> | undefined = undefined, const TSite extends SiteOf<S> | undefined = undefined>(
    options?: WithSite<TreeWalkOptions<S, X, LocaleOf<S>>, TSite> & RequestOptions,
  ): Promise<Tree<Selected<S, PageKeyOf<S>, X, LocaleForSite<S, TLocale, TSite>>>>;
  singleton<K extends SingletonKeyOf<S>, const X extends Select<S, K> | undefined = undefined, const TSite extends SiteOf<S> | undefined = undefined>(
    type: K,
    options?: WithSite<SingletonOptions<S, X, LocaleOf<S>>, TSite> & RequestOptions,
  ): Promise<Selected<S, K, X, LocaleForSite<S, TLocale, TSite>>>;
  routes<const TSite extends SiteOf<S> | undefined = undefined>(
    options?: WithSite<RoutesOptions<S, LocaleOf<S>>, TSite> & RequestOptions,
  ): Promise<RouteList>;
  search<K extends TypeKeyOf<S> = TypeKeyOf<S>, const X extends Select<S, K> | undefined = undefined, const TSite extends SiteOf<S> | undefined = undefined>(
    q: string,
    options?: WithSite<SearchOptions<S, K, X, LocaleOf<S>>, TSite> & RequestOptions,
  ): Promise<SearchList<Selected<S, K, X, LocaleForSite<S, TLocale, TSite>>>>;
  feed(options?: FeedOptions<S> & RequestOptions): Promise<Feed>;
  /**
   * A served site as the host is configured in this environment (`GET /sites/{site}`; default: the client's site): its
   * locales, URL strategy, `origin` (and `origins` per locale) and whether search engines may `indexable` it. Pass it
   * to the SEO helpers (`sitemap`, `canonicalUrl`, `alternateLinks`, `robots`) for absolute URLs without hard-coding a
   * domain. It changes only when the host restarts, so the answer is kept for 60 seconds (`SITE_CACHE_MS`, the
   * response's `s-maxage`) per client, site and token. A failed read isn't kept; when a refresh fails for a reason that
   * passes (the host unreachable, a 5xx, a 429), the last answer is used instead for up to `SITE_STALE_MS`, so a blip
   * neither renders pages `noindex` nor leaves a site with a host per locale without its locales.
   */
  site(id?: SiteOf<S>, options?: RequestOptions): Promise<Site>;
  /** The served sites the request may read (`GET /sites`; a private site only with a token for it), kept as `site()` is. */
  sites(options?: RequestOptions): Promise<SiteList>;
  /**
   * Several queries in one round trip: `GET /batch` with the canonical encoding (CDN-cacheable), or a POST when the
   * URL would be longer than `batchGetLimit`. Each name holds its query's result or its problem (`isProblem`,
   * `unwrap`); the cache tags of all of them reach the tag collector.
   */
  batch<const Q extends Record<string, Query<unknown, BatchableKind>>>(queries: Q & { meta?: never }, options?: RequestOptions): Promise<BatchResult<Q>>;
  /**
   * Runs a GraphQL document (docs/spec/06-api.md#graphql) on the same engine as the REST queries, typed by the document
   * (gql.tada's `graphql()`, GraphQL Codegen's typed documents): in production by its trusted-document id
   * (`GET /graphql?id=`, found in `documents` by operation name, or carried by the document), in development as text.
   * `data` comes back typed, a root field's problem in `errors` (its field null), and the cache tags reach the tag
   * collector as a REST response's do. An id the host doesn't know is sent again as text, once (a development host runs
   * it; a production host refuses ad-hoc documents). A request that runs nothing (an invalid document, a refused token,
   * an ad-hoc document a production host refuses) throws an AroniaError. A client bound to a site (`forSite`, or
   * `createClient`'s `site`) fills in a `$site` the operation declares and the variables don't give.
   */
  graphql<TResult, TVariables>(
    document: GraphQLDocument<TResult, TVariables>,
    ...args: [...VariablesArgument<TVariables>, options?: GraphQLRequestOptions]
  ): Promise<GraphQLResult<TResult>>;
  /** Every page of a paged query (a listing, search, routes or a tree walk), following `next` until the last one. */
  pages<T extends { next: string | null }>(query: Query<T, PagedKind>, options?: RequestOptions): AsyncIterable<T>;
  /** A client that reports every response's cache tags to `collector`, failed responses included. */
  withTags(collector: TagCollector): AroniaClient<S, TLocale>;
  /** A client that sends `token` instead of the configured one, such as the preview token of the current request. */
  withToken(token: string | undefined): AroniaClient<S, TLocale>;
  /**
   * A client that asks for stega marks (`Aronia-Stega: 1`, docs/spec/07-frontend.md#stega) when `on`: the host marks a
   * preview read's text with its fields' addresses, for the admin's preview pane. The preview adapters turn it on while
   * the session has a confirmed admin origin; a published read ignores it.
   */
  withStega(on: boolean): AroniaClient<S, TLocale>;
  /**
   * A client that asks for field hints (`Aronia-Hints: 1`, docs/spec/06-api.md#field-hints) when `on`: a preview read's
   * documents carry `sys.hints` (the names and placeholders of their empty fields) for the admin's preview pane. The
   * preview adapters turn it on in preview; a published read ignores it.
   */
  withHints(on: boolean): AroniaClient<S, TLocale>;
  /**
   * A client that reads for a visitor (sent as `Aronia-Visitor-Groups`): a signed-in one's groups, `null` for one who
   * isn't signed in (public content only), or `undefined` for nobody in particular (the token reads with all its groups).
   * The engine filters what the read token's groups unlock down to the visitor's. A group that can't be one
   * (`visitorHeader`) fails the client's reads.
   */
  withVisitor(visitor: Visitor | null | undefined): AroniaClient<S, TLocale>;
  /**
   * A client whose reads all share one deadline (`Date.now() + ms`), such as a page view's time limit: every read
   * through it, and through every client made from it (`withTags`, `withToken`, `withVisitor`, `forSite`, …), must
   * finish by it. A read that would start after it fails at once with `unavailable`/`deadline` instead of starting,
   * and a read already waiting stops waiting at it; new callers no longer join a read or a kept `site()` answer that a
   * caller gave up on, while callers already waiting keep it. `null` (or `0`) removes it; values too large for a timer
   * are capped to about 24.8 days. Change feeds (`feed`) aren't limited by it.
   */
  withDeadline(deadline: number | null): AroniaClient<S, TLocale>;
  /**
   * A client whose queries go to `site` unless they name one (docs/spec/07-frontend.md#which-site-and-locale): what a
   * front end serving several sites reads a request with, once it knows the request's site. The framework adapters
   * do it per request (the explicit `site`, the preview token's site, or the request's host name), so a page's own
   * reads (menus, singletons, listings) go to its site. It keeps the token, visitor, stega and tag collector.
   */
  forSite<K extends SiteOf<S>>(site: K): AroniaClient<S, SiteLocaleOf<S, K>>;
  /**
   * Forgets the GETs this client has in flight and makes its kept `site()`/`sites()` answers stale, so callers after
   * this start new reads instead of joining old ones. The last good site answer stays as the fallback for a refresh that
   * fails or runs out of time. Callers already waiting still get their answers. Call it with a purge of the page cache
   * (the framework adapters do, in their revalidate endpoint).
   */
  forgetReads(): void;
}

/**
 * Creates a Query API client. It has no dependencies and runs wherever `fetch` does: Node, Bun, Deno, workers and
 * edge runtimes.
 *
 * ```ts
 * import { createClient } from "@aronia-cms/client";
 * import { schema, type Schema } from "./aronia.gen";
 *
 * export const cms = createClient<Schema>({ baseUrl: process.env.ARONIA_URL!, schema });
 * const page = await cms.resolve("/hello-world");
 * ```
 */
export function createClient<S extends SchemaShape, const TSite extends SiteOf<S> = SiteOf<S>>(
  options: ClientOptions<S, TSite>,
): AroniaClient<S, [TSite] extends [never] ? string : SiteLocaleOf<S, TSite>> {
  const reads = createReads();
  registerReads(reads.forget);
  return makeClient<S, [TSite] extends [never] ? string : SiteLocaleOf<S, TSite>>(normalize(options), reads, { collector: null, token: options.token ?? null, stega: false, hints: false, visitor: visitorScope(options.visitor), deadline: null });
}

/**
 * What the framework adapters give a page view when their `deadlineMs` option isn't set: the most a page's reads may
 * take in all, in milliseconds.
 */
export const DEFAULT_DEADLINE_MS = 10_000;

/**
 * The longest a JavaScript timer (and so a deadline's wait) can be set for: 2^31 - 1 milliseconds, about 24.8 days.
 * Larger limits are capped to it.
 */
const MAX_TIMER_MS = 2_147_483_647;

/**
 * How long `site()` and `sites()` keep an answer, per client (and the clients made from it), URL and token: the
 * response's own `s-maxage`. Sites come from the host's configuration and change only when it restarts, and the
 * adapters read the site for every page's head.
 */
export const SITE_CACHE_MS = 60_000;

/**
 * How long `site()` and `sites()` fall back on their last answer while refreshing it fails for a reason that passes (the
 * host unreachable or timing out, a 5xx, a 429). Sites change only when the host restarts, so the last answer is
 * almost always still right; a 4xx other than 429 (a site no longer served, a token refused) is never covered.
 */
export const SITE_STALE_MS = 24 * 60 * 60_000;

/**
 * The most kept `site()`/`sites()` answers a client holds across sites, URLs and tokens. Inserting prunes expired
 * entries first, then evicts the oldest entries when the limit is reached; the entry being kept is never evicted.
 */
export const SITE_CACHE_MAX_ENTRIES = 100;

/**
 * A kept `site()`/`sites()` answer: until when it is fresh, and the last answer that succeeded (when it came), which a
 * refresh that fails for a passing reason falls back on. A failed read with nothing to fall back on is never kept.
 */
interface KeptSite {
  expires: number;
  value: Promise<unknown>;
  /** The newest answer there is, when it came, and which read gave it (reads are numbered in the order they started). */
  good: { value: unknown; at: number; read: number } | null;
  /** Stops new callers joining the in-flight read this kept answer came from, once a caller gives up on it. */
  leave?: () => void;
  /** The number of the read this entry was made for. */
  read: number;
}

/** Numbers the reads of kept answers in the order they start, so a late answer never replaces a newer one. */
let siteReads = 0;

/** What the registry calls on a client from any copy of this package. */
interface Forgettable {
  forget(): void;
}

/** A root client's maps of reads in flight and kept site answers, shared by every client made from it. */
interface ClientReads {
  inFlight: Map<string, Promise<Fetched>>;
  sitesKept: Map<string, KeptSite>;
  /**
   * The last read of a kept answer that had started at the latest `forgetReads`: it and those before it never count as
   * fresh. Kept here rather than on the entries, since a read goes on after its entry has left `sitesKept`.
   */
  forgottenAt: number;
  /** Held here so the registered object stays alive as long as the client does. */
  readonly forget: Forgettable;
}

interface ReadsRegistry {
  clients: Set<WeakRef<Forgettable>>;
  collected: FinalizationRegistry<WeakRef<Forgettable>>;
}

/** The registry is on globalThis so two copies of this package in one process forget the same clients. */
const READS_KEY = Symbol.for("@aronia-cms/client/reads");

function readsRegistry(): ReadsRegistry | null {
  const scope = globalThis as unknown as Record<symbol, unknown>;
  let registry = scope[READS_KEY] as ReadsRegistry | undefined;
  if (registry !== undefined) return registry;
  if (typeof WeakRef !== "function" || typeof FinalizationRegistry !== "function") return null;
  const clients = new Set<WeakRef<Forgettable>>();
  registry = {
    clients,
    collected: new FinalizationRegistry<WeakRef<Forgettable>>((ref) => {
      clients.delete(ref);
    }),
  };
  scope[READS_KEY] = registry;
  return registry;
}

/** Makes a client's reads under way stale without losing its last good site answers. */
function forgetClient(reads: ClientReads): void {
  reads.inFlight.clear();
  reads.forgottenAt = siteReads;
  for (const kept of reads.sitesKept.values()) kept.expires = -1;
}

function createReads(): ClientReads {
  const reads: ClientReads = { inFlight: new Map(), sitesKept: new Map(), forgottenAt: 0, forget: { forget: () => forgetClient(reads) } };
  return reads;
}

function registerReads(forget: Forgettable): void {
  if (typeof WeakRef !== "function" || typeof FinalizationRegistry !== "function") return;
  const registry = readsRegistry();
  if (registry === null) return;
  const ref = new WeakRef(forget);
  registry.clients.add(ref);
  registry.collected.register(forget, ref);
}

/**
 * Forgets every GET in flight and makes every kept `site()`/`sites()` answer stale for every client made by
 * `createClient`, including clients made separately or with `withTags`, `withVisitor`, `forSite` and the rest. Callers
 * already waiting still get their answers; callers after this start new reads. The last good site answers stay as the
 * fallback for a refresh that fails or runs out of time. Call it before purging the page cache on a publish. A runtime
 * without `WeakRef` or `FinalizationRegistry` registers no clients, so each client's own `forgetReads()` is the way there.
 */
export function forgetReads(): void {
  const registry = readsRegistry();
  if (registry === null) return;
  for (const ref of registry.clients) {
    const forgettable = ref.deref();
    if (forgettable === undefined) {
      registry.clients.delete(ref);
      continue;
    }
    try {
      forgettable.forget();
    } catch {
      // A throwing client (for example another copy of this package) must not stop the rest or the page purge.
    }
  }
}

/** Whether a failed read may pass: the host unreachable or timing out (status 0), a 5xx or a 429. */
function passing(error: unknown): boolean {
  return error instanceof AroniaError && (error.status === 0 || error.status === 429 || error.status >= 500);
}

interface Config {
  documents: TrustedDocuments | undefined;
  trustedDocuments: boolean;
  baseUrl: string;
  site: string | null;
  schema: SchemaInfo | undefined;
  fetch: typeof fetch;
  timeoutMs: number;
  retries: number;
  /** The most a read may take in all, or null for none beyond `timeoutMs` per attempt. */
  deadlineMs: number | null;
  headers: Record<string, string>;
  cacheTagHeader: string;
  batchGetLimit: number;
}

interface Scope {
  collector: TagCollector | null;
  token: string | null;
  /** Whether requests ask for stega marks. */
  stega: boolean;
  /** Whether requests ask for field hints. */
  hints: boolean;
  /** The visitor requests read for. */
  visitor: VisitorScope;
  /** The absolute time (epoch ms) every read of this request must finish by, or null. */
  deadline: number | null;
}

/** A finished response, read once and shared by every caller of a de-duplicated request. */
interface Fetched {
  status: number;
  ok: boolean;
  tags: string[];
  body: unknown;
  /** Set when the body wasn't JSON or didn't finish. */
  parseError: unknown;
  /** Set when reading the body ran out of time: an attempt's `timeoutMs`, or the read's deadline. */
  timedOut: "timeout" | "deadline" | null;
}

function normalize<S extends SchemaShape>(options: ClientOptions<S, SiteOf<S>>): Config {
  if (!options.baseUrl) {
    // On a server it is nearly always the variable that is missing, so that is said as the adapters say it.
    const { process } = globalThis as { process?: { env?: Record<string, string | undefined> } };
    if (process?.env && !process.env["ARONIA_URL"]) throw new TypeError(ARONIA_URL_MISSING);
    throw new TypeError("createClient needs a baseUrl (for example from ARONIA_URL).");
  }
  const fetchImpl = options.fetch ?? globalThis.fetch;
  if (typeof fetchImpl !== "function") {
    throw new TypeError("No fetch implementation: pass one as `fetch`.");
  }
  const sites = options.schema ? Object.keys(options.schema.sites) : [];
  if (options.deadlineMs !== undefined && !(Number.isFinite(options.deadlineMs) && options.deadlineMs >= 0)) {
    throw new TypeError(`deadlineMs must be a number of milliseconds, 0 or more; it is ${String(options.deadlineMs)}.`);
  }
  return {
    documents: options.documents,
    trustedDocuments: options.trustedDocuments ?? isProduction(),
    baseUrl: options.baseUrl.replace(/\/+$/, ""),
    site: options.site ?? (sites.length === 1 ? sites[0]! : null),
    schema: options.schema,
    fetch: fetchImpl,
    timeoutMs: Math.min(options.timeoutMs ?? 10_000, MAX_TIMER_MS),
    retries: Math.max(0, options.retries ?? 1),
    deadlineMs: options.deadlineMs === undefined || options.deadlineMs === 0 ? null : Math.min(options.deadlineMs, MAX_TIMER_MS),
    headers: options.headers ?? {},
    cacheTagHeader: options.cacheTagHeader ?? "Cache-Tag",
    batchGetLimit: options.batchGetLimit ?? 4000,
  };
}

const BATCH_NAME = /^[A-Za-z][A-Za-z0-9_-]*$/;

/**
 * A query's arguments: the defined members of `base`, then those of an options object, leaving out request options,
 * `site` and the members named in `omit` (which `base` already carries in their wire form).
 */
function args<T extends object>(base: Record<string, unknown>, options?: object, omit: readonly string[] = []): T {
  const out: Record<string, unknown> = {};
  for (const [key, value] of Object.entries(base)) {
    if (value !== undefined) out[key] = value;
  }
  for (const [key, value] of Object.entries(options ?? {})) {
    if (value !== undefined && key !== "signal" && key !== "token" && key !== "visitor" && key !== "site" && key !== "deadlineMs" && !omit.includes(key)) out[key] = value;
  }
  return out as T;
}

/** The stale trusted-document entries already reported, per documents module (once per operation, not per call). */
const staleReported = new WeakMap<TrustedDocuments, Set<string>>();

function makeClient<S extends SchemaShape, TLocale extends string = LocaleOf<S>>(
  config: Config,
  reads: ClientReads,
  scope: Scope,
): AroniaClient<S, TLocale> {
  const { inFlight, sitesKept } = reads;
  const visitorOf = (options: RequestOptions | undefined): string | null => {
    if (options?.visitor !== undefined) return visitorHeader(options.visitor);
    if (scope.visitor !== null && typeof scope.visitor === "object") throw scope.visitor.error;
    return scope.visitor;
  };
  const siteFor = (site: string | undefined): string => {
    const id = site ?? config.site;
    if (!id) {
      throw new TypeError(
        config.schema !== undefined && Object.keys(config.schema.sites).length > 1
          ? "No site: the schema has several sites. Read through `cms.forSite(site)` (the framework adapters bind each request's client to its site), or pass `site` to createClient or to the query."
          : "No site: pass `site` to createClient or to the query, or pass the generated schema.",
      );
    }
    return id;
  };
  // The schema is fixed for the client's life: its type lists are read once per client.
  const allTypes: string[] = Object.keys(config.schema?.types ?? {});
  const pageTypes: string[] = allTypes.filter((k) => config.schema?.types?.[k]?.kind === "page");
  const select = (types: readonly string[], value: unknown): string | undefined =>
    value === undefined ? undefined : compileSelect(config.schema, types, value as SelectInput);

  const q: QueryBuilder<S, TLocale> = {
    resolve(path, options) {
      return { kind: "resolve", args: args<QueryArgs["resolve"]>({ site: siteFor(options?.site), path: withoutMarks(path), locale: options?.locale, select: select(pageTypes, options?.select) }) };
    },
    resolveUrl(url, options) {
      return { kind: "resolveUrl", args: args<QueryArgs["resolveUrl"]>({ url: withoutMarks(url), select: select(pageTypes, options?.select) }) };
    },
    entries(type, options) {
      const types: string[] = typeof type === "string" ? [type] : [...(type as readonly string[])];
      if (types.length === 0) throw new TypeError("entries needs at least one type.");
      return {
        kind: "entries",
        args: args<QueryArgs["entries"]>({ site: siteFor(options?.site), type: types.join(","), select: select(types, options?.select) }, options, ["select"]),
      };
    },
    counts(type, by, options) {
      const types: string[] = typeof type === "string" ? [type] : [...(type as readonly string[])];
      if (types.length === 0) throw new TypeError("counts needs at least one type.");
      return { kind: "counts", args: args<QueryArgs["counts"]>({ site: siteFor(options?.site), type: types.join(","), by }, options) };
    },
    entry(id, options) {
      const types = options?.type !== undefined ? [options.type] : allTypes;
      return { kind: "entry", args: args<QueryArgs["entry"]>({ site: siteFor(options?.site), id, select: select(types, options?.select) }, options, ["select", "type"]) };
    },
    tree(options) {
      return { kind: "tree", args: args<QueryArgs["tree"]>({ site: siteFor(options?.site), select: select(pageTypes, options?.select) }, options, ["select", "maxNodes", "pageSize"]) };
    },
    singleton(type, options) {
      return {
        kind: "singleton",
        args: args<QueryArgs["singleton"]>({ site: siteFor(options?.site), type, select: select([type], options?.select) }, options, ["select"]),
      };
    },
    routes(options) {
      return { kind: "routes", args: args<QueryArgs["routes"]>({ site: siteFor(options?.site) }, options) };
    },
    search(text, options) {
      const types: string[] = options?.type === undefined ? allTypes : typeof options.type === "string" ? [options.type] : [...(options.type as readonly string[])];
      return {
        kind: "search",
        args: args<QueryArgs["search"]>(
          {
            site: siteFor(options?.site),
            q: text,
            type: options?.type === undefined ? undefined : types.join(","),
            select: select(types, options?.select),
          },
          options,
          ["select", "type"],
        ),
      };
    },
    feed(options) {
      return { kind: "feed", args: args<QueryArgs["feed"]>({ site: siteFor(options?.site) }, options) };
    },
    site(id) {
      return { kind: "site", args: { site: siteFor(id) } };
    },
    sites() {
      return { kind: "sites", args: {} };
    },
    batch(queries) {
      const names = Object.keys(queries);
      if (names.length === 0 || names.length > MAX_BATCH) {
        throw new TypeError(`A batch holds 1 to ${MAX_BATCH} queries; this one has ${names.length}.`);
      }
      const wire: Record<string, BatchEntry> = {};
      for (const name of names) {
        if (!BATCH_NAME.test(name) || name === "meta") {
          throw new TypeError(`'${name}' can't name a batch query: use letters, digits, - and _ (starting with a letter), and not 'meta'.`);
        }
        wire[name] = toBatchEntry((queries as Record<string, Query<unknown>>)[name]!);
      }
      return { kind: "batch", args: { queries: wire } };
    },
  };

  /**
   * When a read through this client must finish, in epoch milliseconds, or null: the earliest of the request's
   * deadline (`withDeadline`), the call's own `deadlineMs`, and the client's `deadlineMs` measured from now. A change
   * feed (`feed`) is not a page view: neither the request's deadline nor the client's applies to it unless the call
   * asks for one.
   */
  const deadlineFor = (isFeed: boolean, options: RequestOptions | undefined): number | null => {
    const asked = options?.deadlineMs;
    if (asked !== undefined && !(Number.isFinite(asked) && asked >= 0)) {
      throw new TypeError(`deadlineMs must be a number of milliseconds, 0 or more; it is ${String(asked)}.`);
    }
    // A change feed is not a page view: only a deadline it asks for itself applies to it.
    const exempt = isFeed;
    let deadline = exempt ? null : scope.deadline;
    const take = (value: number | null) => {
      if (value !== null && (deadline === null || value < deadline)) deadline = value;
    };
    if (asked !== undefined && asked > 0) take(Date.now() + Math.min(asked, MAX_TIMER_MS));
    if (!exempt && config.deadlineMs !== null) take(Date.now() + config.deadlineMs);
    return deadline;
  };

  /** The last answer a kept site or sites entry had, if its day hasn't passed: what a blip or a spent limit answers with. */
  const goodOf = <V>(entry: KeptSite | undefined): { value: V; at: number; read: number } | null =>
    entry?.good != null && Date.now() - entry.good.at < SITE_STALE_MS ? { ...entry.good, value: entry.good.value as V } : null;

  /**
   * What a caller does when its deadline runs out while it waits for a kept site or sites answer. With a good answer
   * within its day, that answer is returned and, unless the entry was forgotten by a purge, made fresh for a minute
   * (then the host is asked again); the in-flight refresh is no longer joined by new callers, but a late answer still
   * fills the entry unless a newer read has answered. With no good answer, the entry is dropped and new callers start a
   * fresh read.
   */
  const giveUpOn = <V>(key: string, entry: KeptSite): (() => { value: V } | null) => () => {
    const good = goodOf<V>(entry);
    if (sitesKept.get(key) === entry && entry.read > reads.forgottenAt) {
      if (good !== null) {
        entry.expires = Date.now() + SITE_CACHE_MS;
        entry.value = Promise.resolve(good.value);
        entry.leave?.();
      } else {
        sitesKept.delete(key);
        entry.leave?.();
      }
    }
    return good;
  };

  /**
   * Prunes expired kept answers that have no last good answer left to fall back on, then evicts the oldest beyond the
   * limit; the key being kept stays. A stale entry within `SITE_STALE_MS` is kept so a blip still answers with it.
   */
  const keepSite = (key: string, entry: KeptSite): void => {
    const now = Date.now();
    // Refreshing an entry makes it the newest, as touching it does.
    sitesKept.delete(key);
    for (const [keptKey, kept] of sitesKept) {
      if (kept.expires <= now && (kept.good === null || now - kept.good.at >= SITE_STALE_MS)) sitesKept.delete(keptKey);
    }
    for (const keptKey of sitesKept.keys()) {
      if (sitesKept.size < SITE_CACHE_MAX_ENTRIES) break;
      sitesKept.delete(keptKey);
    }
    sitesKept.set(key, entry);
  };

  /** Marks a fresh kept answer as the most recently used, so the oldest-unused are evicted first. */
  const touchSite = (key: string, entry: KeptSite): void => {
    if (sitesKept.get(key) === entry) {
      sitesKept.delete(key);
      sitesKept.set(key, entry);
    }
  };

  async function run<T>(query: Query<T>, options?: RequestOptions): Promise<T> {
    const deadline = deadlineFor(query.kind === "feed", options);
    const url = buildUrl(config.baseUrl, query);
    const method = query.kind === "batch" ? "POST" : "GET";
    if (deadline !== null && Date.now() >= deadline) throw deadlineError(method, url);
    if (query.kind === "site" || query.kind === "sites") {
      // Before the answer is kept: it is shared, and a visitor that can't be sent fails their own read only.
      visitorOf(options);
      const token = options?.token ?? scope.token ?? "";
      const now = Date.now();
      const late = () => deadlineError("GET", url);
      let listedGood: { value: T; at: number; read: number } | null = null;
      if (query.kind === "site") {
        // A kept sites() answer already holds this site: answer from it rather than asking for the same item again.
        // While the list refreshes, wait for that answer; a failed refresh falls through to the site endpoint.
        const listKey = `${config.baseUrl}${QUERY_API_PATH}/sites\n${token}`;
        const keptSites = sitesKept.get(listKey);
        if (keptSites !== undefined && keptSites.expires > now) {
          touchSite(listKey, keptSites);
          let listed: SiteList | undefined;
          try {
            listed = await beforeDeadline(keptSites.value as Promise<SiteList>, deadline, late, giveUpOn<SiteList>(listKey, keptSites));
          } catch {
            listed = undefined;
          }
          const site = listed?.items.find((item) => item.id === query.args.site);
          if (site !== undefined) return site as T;
        } else {
          // An expired list is still the site's last good answer while it is within the stale limit.
          const goodList = goodOf<SiteList>(keptSites);
          const site = goodList?.value.items.find((item) => item.id === query.args.site);
          if (goodList !== null && site !== undefined) listedGood = { value: site as T, at: goodList.at, read: goodList.read };
        }
      }
      const key = `${url}\n${token}`;
      const kept = sitesKept.get(key);
      if (kept !== undefined && kept.expires > now) {
        touchSite(key, kept);
        return await beforeDeadline(kept.value as Promise<T>, deadline, late, giveUpOn<T>(key, kept));
      }
      const ownGood = goodOf<T>(kept);
      const good = ownGood === null ? listedGood : listedGood === null || ownGood.read >= listedGood.read ? ownGood : listedGood;
      if (deadline !== null && Date.now() >= deadline) {
        // The wait for the list took the whole limit: the site's own last good answer still stands.
        if (good !== null) return good.value;
        throw late();
      }
      const read = ++siteReads;
      const entry: KeptSite = { expires: now + SITE_CACHE_MS, value: Promise.resolve(), good, read };
      // The answer is kept for every visitor: its own request is not limited by this caller's deadline.
      const sharedDeadline = config.deadlineMs === null ? null : Date.now() + config.deadlineMs;
      const value = send_(query, options, sharedDeadline, url, (leave) => {
        entry.leave = leave;
      }).then(
        (answer) => {
          const kept = sitesKept.get(key);
          const current = kept ?? entry;
          if (read <= reads.forgottenAt) {
            // A read from before a purge answers its own callers and stays an expired fallback: it never counts as
            // fresh, and never replaces a newer good answer.
            if (current.good === null || current.good.read <= read) current.good = { value: answer, at: Date.now(), read };
            if (kept === undefined) {
              entry.expires = -1;
              keepSite(key, entry);
            }
            return answer;
          }
          // A late answer fills the entry unless a newer read has answered: one that is still waiting is no answer.
          if (current.good === null || current.good.read <= read) {
            current.good = { value: answer, at: Date.now(), read };
            current.expires = Date.now() + SITE_CACHE_MS;
            current.value = Promise.resolve(answer);
            keepSite(key, current);
          }
          return answer;
        },
        (error: unknown) => {
          // A blip: the last answer stands (the entry stays, so the host is asked again a minute later, not per request).
          const last = goodOf<T>(entry);
          if (last !== null && passing(error)) return last.value;
          if (read > reads.forgottenAt && sitesKept.get(key) === entry) sitesKept.delete(key);
          throw error;
        },
      );
      entry.value = value;
      keepSite(key, entry);
      return await beforeDeadline(value, deadline, late, giveUpOn<T>(key, entry));
    }
    return send_(query, options, deadline, url);
  }

  async function send_<T>(query: Query<T>, options: RequestOptions | undefined, deadline: number | null, initialUrl: string, onShared?: (leave: () => void) => void): Promise<T> {
    let url = initialUrl;
    let body: string | undefined;
    // Too long for a URL (a long select, a large where): the same JSON as a POST body (never stored by shared caches).
    // A batch posts itself; any other query a batch can hold goes as a batch of one, and its answer is unwrapped below.
    const wrapped = url.length > config.batchGetLimit && query.kind !== "batch" && isBatchable(query);
    if (url.length > config.batchGetLimit && (query.kind === "batch" || wrapped)) {
      url = `${config.baseUrl}${QUERY_API_PATH}/batch`;
      body = canonicalJson(query.kind === "batch" ? query.args.queries : { [LONG_QUERY]: toBatchEntry(query) });
    }
    const method = body === undefined ? "GET" : "POST";
    if (deadline !== null && Date.now() >= deadline) throw deadlineError(method, url);
    const token = options?.token ?? scope.token;
    const fetched = await send(config, inFlight, url, body, token, options?.signal, deadline, "application/json", scope.stega, scope.hints, visitorOf(options), onShared);
    if (scope.collector && fetched.tags.length > 0) scope.collector.add(fetched.tags);

    if (!fetched.ok) {
      throw problemError(toProblem(fetched.status, fetched.body), { cacheTags: fetched.tags });
    }
    if (fetched.timedOut === "deadline") {
      throw deadlineError(method, url, fetched.parseError);
    }
    if (fetched.timedOut === "timeout") {
      throw timeoutError(method, url, config.timeoutMs, fetched.parseError);
    }
    if (fetched.parseError !== null) {
      throw new AroniaError(
        {
          title: "The Aronia host sent a response that isn't JSON",
          status: fetched.status,
          code: "internal",
          reason: "badResponse",
          detail: `${body === undefined ? "GET" : "POST"} ${url} returned HTTP ${fetched.status} with a body that isn't valid JSON.`,
          hint: "Check that ARONIA_URL points at an Aronia host, not at a proxy or another site.",
          fix: null,
          errors: [],
        },
        { cause: fetched.parseError, cacheTags: fetched.tags },
      );
    }
    if (wrapped) {
      // What the query's own GET would have answered: its body (with its own meta), or its problem thrown as that GET's.
      const item = (fetched.body as Record<string, unknown> | null)?.[LONG_QUERY];
      if (item === undefined || item === null || typeof item !== "object") {
        throw new AroniaError(
          {
            title: "The Aronia host sent a batch without the query",
            status: fetched.status,
            code: "internal",
            reason: "badResponse",
            detail: `POST ${url} returned a batch without '${LONG_QUERY}', the query sent in it.`,
            hint: "Check that ARONIA_URL points at an Aronia host, not at a proxy or another site.",
            fix: null,
            errors: [],
          },
          { cacheTags: fetched.tags },
        );
      }
      if (isProblem(item)) throw problemError(toProblem(item.status, item), { cacheTags: fetched.tags });
      return item as T;
    }
    return fetched.body as T;
  }

  async function tree<X>(options?: TreeWalkOptions<S, X, string> & RequestOptions): Promise<Tree<unknown>> {
    const max = options?.maxNodes ?? DEFAULT_TREE_NODES;
    if (!Number.isInteger(max) || max < 1) throw new TypeError(`maxNodes must be a whole number of at least 1; it is ${String(max)}.`);
    const pageSize = options?.pageSize ?? MAX_PAGE;
    if (!Number.isInteger(pageSize) || pageSize < 1 || pageSize > MAX_PAGE) {
      throw new TypeError(`pageSize must be a whole number from 1 to ${MAX_PAGE}; it is ${String(pageSize)}.`);
    }
    const base = q.tree(options as never);
    type Page = { id: string; sys: { parent: string | null } };
    for (let attempt = 0; ; attempt++) {
      const items: TreePage<Page>["items"] = [];
      let version: string | undefined;
      let cursor: string | undefined;
      let truncated = false;
      let restart = false;
      for (;;) {
        const page = await run<TreePage<Page>>(
          { ...base, args: { ...base.args, limit: Math.min(pageSize, max - items.length), ...(cursor === undefined ? {} : { cursor }) } } as unknown as Query<TreePage<Page>, "tree">,
          options,
        );
        if (version !== undefined && page.meta.treeVersion !== version && attempt === 0) {
          // The tree changed under the walk: pages may have been skipped or repeated. Start over, once.
          restart = true;
          break;
        }
        version = page.meta.treeVersion;
        items.push(...page.items);
        if (page.next === null) break;
        if (items.length >= max) {
          truncated = true;
          break;
        }
        cursor = page.next;
      }
      if (restart) continue;
      const root = nestTree(items);
      if (root === null) {
        // A walk resumed after its root went away ends without it.
        throw new AroniaError({
          title: "The tree's root isn't there",
          status: 404,
          code: "not_found",
          reason: "entry",
          detail: "The tree's root page stopped being live while the tree was read.",
          hint: "Read the tree again.",
          fix: null,
          errors: [],
        });
      }
      return { root, truncated };
    }
  }

  async function graphql<TResult, TVariables>(
    document: GraphQLDocument<TResult, TVariables>,
    ...args: [...VariablesArgument<TVariables>, options?: GraphQLRequestOptions]
  ): Promise<GraphQLResult<TResult>> {
    const [given, options] = args as unknown as [TVariables | undefined, GraphQLRequestOptions | undefined];
    const resolved = resolveDocument(document as GraphQLDocument<unknown, unknown>, config.documents);
    // A client bound to a site (forSite, or createClient's site) gives it to a document that declares `$site` and wasn't given one.
    const variables =
      config.site !== null && config.site !== undefined && (given as { site?: unknown } | undefined)?.site === undefined && declaresVariable(document as GraphQLDocument<unknown, unknown>, resolved, "site")
        ? ({ ...(given ?? {}), site: config.site } as TVariables)
        : given;
    const trusted = options?.trusted ?? config.trustedDocuments;
    if (resolved.stale) {
      const message = `The trusted documents are stale for the GraphQL operation ${resolved.operationName}: its text there differs from the document's. Rerun aronia codegen (and aronia graphql register where documents are registered).`;
      // By id, the stale entry would run another document than the one the result is typed by: refuse. As text (in
      // development), the document's own text runs, and the stale module is reported once per operation.
      if (trusted) throw new TypeError(message);
      const reported = staleReported.get(config.documents!) ?? new Set<string>();
      staleReported.set(config.documents!, reported);
      if (!reported.has(resolved.operationName!)) {
        reported.add(resolved.operationName!);
        (globalThis as { console?: { warn(message: string): void } }).console?.warn(message);
      }
    }
    let id = resolved.id;
    if (trusted && id === null && resolved.query !== null) id = await documentId(resolved.query);
    const byId = trusted ? id : resolved.query === null ? id : null;
    if (byId === null && resolved.query === null) {
      throw new TypeError(
        `The GraphQL operation ${resolved.operationName ?? "(unnamed)"} isn't among the trusted documents: run aronia codegen with --graphql-documents (or codegen.graphql) and pass its documents to createClient.`,
      );
    }
    const endpoint = `${config.baseUrl}${QUERY_API_PATH}/graphql`;
    const params: Record<string, string> = {};
    if (byId !== null) params["id"] = byId;
    else params["query"] = resolved.query!;
    if (resolved.operationName !== null) params["operationName"] = resolved.operationName;
    if (variables !== undefined && Object.keys(variables as object).length > 0) params["variables"] = canonicalJson(variables);
    const search = new URLSearchParams();
    for (const key of Object.keys(params).sort()) search.append(key, params[key]!);
    let url = `${endpoint}?${search.toString()}`;
    let body: string | undefined;
    if (url.length > config.batchGetLimit) {
      // Too long for a URL: the same request as a POST (never stored by shared caches).
      url = endpoint;
      body = JSON.stringify({
        ...(byId !== null ? { documentId: `sha256:${byId}` } : { query: resolved.query }),
        ...(resolved.operationName !== null ? { operationName: resolved.operationName } : {}),
        ...(variables !== undefined ? { variables } : {}),
      });
    }
    const token = options?.token ?? scope.token;
    const deadline = deadlineFor(false, options);
    if (deadline !== null && Date.now() >= deadline) throw deadlineError(body === undefined ? "GET" : "POST", url);
    let fetched = await send(config, inFlight, url, body, token, options?.signal, deadline, GRAPHQL_ACCEPT, scope.stega, scope.hints, visitorOf(options));
    if (fetched.timedOut !== null) throw fetched.timedOut === "deadline" ? deadlineError(body === undefined ? "GET" : "POST", url) : timeoutError(body === undefined ? "GET" : "POST", url, config.timeoutMs, fetched.parseError);
    if (fetched.status === 404 && byId !== null && resolved.query !== null && isUnknownDocument(fetched.body)) {
      // The host doesn't know the id (the documents weren't registered with it): send the text once instead, as automatic
      // persisted queries do. A development host runs it; elsewhere the host refuses ad-hoc documents, and that is the error.
      const retry = new URLSearchParams();
      for (const key of Object.keys(params).sort()) if (key !== "id") retry.append(key, params[key]!);
      retry.append("query", resolved.query);
      const retryUrl = `${endpoint}?${retry.toString()}`;
      const method = retryUrl.length > config.batchGetLimit ? "POST" : "GET";
      if (deadline !== null && Date.now() >= deadline) throw deadlineError(method, retryUrl);
      fetched =
        retryUrl.length > config.batchGetLimit
          ? await send(config, inFlight, endpoint, JSON.stringify({ query: resolved.query, operationName: resolved.operationName, variables }), token, options?.signal, deadline, GRAPHQL_ACCEPT, scope.stega, scope.hints, visitorOf(options))
          : await send(config, inFlight, retryUrl, undefined, token, options?.signal, deadline, GRAPHQL_ACCEPT, scope.stega, scope.hints, visitorOf(options));
      if (fetched.timedOut !== null) throw fetched.timedOut === "deadline" ? deadlineError(method, retryUrl) : timeoutError(method, retryUrl, config.timeoutMs, fetched.parseError);
    }
    if (scope.collector && fetched.tags.length > 0) scope.collector.add(fetched.tags);
    if (!fetched.ok || fetched.parseError !== null || typeof fetched.body !== "object" || fetched.body === null) {
      throw graphqlProblem(fetched.ok ? 200 : fetched.status, fetched.parseError !== null ? null : fetched.body, fetched.tags);
    }
    const response = fetched.body as { data?: TResult | null; errors?: readonly GraphQLError[] };
    if (response.data === undefined || response.data === null) {
      // Nothing ran (application/json answers that with 200 too).
      throw graphqlProblem(fetched.status === 200 ? 400 : fetched.status, response, fetched.tags);
    }
    // A restricted read (a page the visitor isn't admitted to) throws, as REST's does, so a front end can ask them to sign in.
    const restricted = response.errors?.find((e) => e.extensions?.code === "restricted");
    if (restricted !== undefined) throw graphqlProblem(fetched.status, { errors: [restricted] }, fetched.tags);
    return { data: response.data, errors: response.errors ?? [], cacheTags: fetched.tags };
  }

  async function* pages<T extends { next: string | null }>(query: Query<T, PagedKind>, options?: RequestOptions): AsyncIterable<T> {
    let current: Query<T, PagedKind> = query;
    for (;;) {
      const page = await run<T>(current, options);
      yield page;
      if (page.next === null) return;
      const args: Record<string, unknown> = { ...current.args, cursor: page.next };
      delete args.offset;
      current = { ...current, args } as Query<T, PagedKind>;
    }
  }

  const client: AroniaClient<S, TLocale> = {
    q,
    run,
    resolve(path, options) {
      return run(q.resolve(path, options), options);
    },
    resolveUrl(url, options) {
      return run(q.resolveUrl(url, options), options);
    },
    entries(type, options) {
      return run(q.entries(type, options), options);
    },
    counts(type, by, options) {
      return run(q.counts(type, by, options), options);
    },
    entry(id, options) {
      return run(q.entry(id, options), options);
    },
    tree(options) {
      return tree(options) as never;
    },
    singleton(type, options) {
      return run(q.singleton(type, options), options);
    },
    routes(options) {
      return run(q.routes(options), options);
    },
    search(text, options) {
      return run(q.search(text, options), options);
    },
    feed(options) {
      return run(q.feed(options), options);
    },
    site(id, options) {
      return run(q.site(id), options);
    },
    sites(options) {
      return run(q.sites(), options);
    },
    batch(queries, options) {
      return run(q.batch(queries), options);
    },
    graphql,
    pages,
    withTags(collector) {
      return makeClient<S, TLocale>(config, reads, { ...scope, collector });
    },
    withToken(token) {
      return makeClient<S, TLocale>(config, reads, { ...scope, token: token ?? null });
    },
    withStega(on) {
      return makeClient<S, TLocale>(config, reads, { ...scope, stega: on });
    },
    withHints(on) {
      return makeClient<S, TLocale>(config, reads, { ...scope, hints: on });
    },
    withVisitor(visitor) {
      return makeClient<S, TLocale>(config, reads, { ...scope, visitor: visitorScope(visitor) });
    },
    withDeadline(deadline) {
      if (deadline !== null && !Number.isFinite(deadline)) {
        throw new TypeError(`withDeadline needs a time in milliseconds (Date.now() + ms), or null; it is ${String(deadline)}.`);
      }
      // 0 means no limit, as every deadlineMs option does; a far-off deadline is capped for the timer.
      const capped = deadline === null || deadline === 0 ? null : Math.min(deadline, Date.now() + MAX_TIMER_MS);
      return makeClient<S, TLocale>(config, reads, { ...scope, deadline: capped });
    },
    siteId: config.site as SiteOf<S> | null,
    baseUrl: config.baseUrl,
    schemaHash: config.schema?.hash ?? null,
    forSite<K extends SiteOf<S>>(site: K): AroniaClient<S, SiteLocaleOf<S, K>> {
      if (typeof site !== "string" || site.length === 0) throw new TypeError("forSite needs a site id.");
      if (config.schema !== undefined && !Object.hasOwn(config.schema.sites, site)) {
        throw new TypeError(`No site '${site}' in the schema: its sites are ${Object.keys(config.schema.sites).join(", ")}.`);
      }
      if (site === config.site) return client as unknown as AroniaClient<S, SiteLocaleOf<S, K>>;
      return makeClient<S, SiteLocaleOf<S, K>>({ ...config, site }, reads, scope);
    },
    forgetReads() {
      reads.forget.forget();
    },
  };
  return client;
}

/** Whether a GraphQL error response says the trusted document's id isn't registered. */
function isUnknownDocument(body: unknown): boolean {
  const errors = typeof body === "object" && body !== null ? (body as { errors?: unknown }).errors : undefined;
  return Array.isArray(errors) && (errors[0] as GraphQLError | undefined)?.extensions?.reason === "trustedDocument";
}

/** What `graphql` accepts: GraphQL over HTTP's media type, then plain JSON. */
const GRAPHQL_ACCEPT = "application/graphql-response+json, application/json;q=0.9";

/** What one answered attempt leaves for its body to be read with: its response, and the signal that limits the read. */
interface Attempt {
  response: Response;
  timeout: AbortSignal;
  deadline: number | null;
}

/**
 * Waits for `promise` until `deadline` (epoch ms), then fails with `late()`; the promise itself goes on, so a shared
 * read keeps serving others. `giveUp` runs when the deadline is what ends the wait: it may return a value to answer
 * with instead (the last good `site()` answer), and does whatever else giving up means (stopping new callers joining
 * that shared read or kept answer).
 */
function beforeDeadline<T>(promise: Promise<T>, deadline: number | null, late: () => AroniaError, giveUp?: () => { value: T } | null): Promise<T> {
  if (deadline === null) return promise;
  const left = Math.min(deadline - Date.now(), MAX_TIMER_MS);
  if (left <= 0) {
    const fallback = giveUp?.();
    if (fallback !== null && fallback !== undefined) return Promise.resolve(fallback.value);
    void promise.catch(() => {});
    return Promise.reject(late());
  }
  return new Promise<T>((resolve, reject) => {
    const timer = setTimeout(() => {
      const fallback = giveUp?.();
      if (fallback !== null && fallback !== undefined) resolve(fallback.value);
      else reject(late());
    }, left);
    promise.then(
      (value) => {
        clearTimeout(timer);
        resolve(value);
      },
      (error: unknown) => {
        clearTimeout(timer);
        // The deadline ran out as the shared read failed: this caller's reason is the deadline, not the read's.
        reject(Date.now() >= deadline ? late() : error);
      },
    );
  });
}

/** The error of a read whose total time ran out: a DeadlineError (code `unavailable`, reason `deadline`, status 0). */
function deadlineError(method: string, url: string, cause?: unknown): DeadlineError {
  return new DeadlineError(
    {
      title: "The Aronia host didn't answer before the deadline",
      status: 0,
      code: "unavailable",
      reason: "deadline",
      detail: `The read ran out of time: ${method} ${url}`,
      hint: "Check that the host is running and that ARONIA_URL points at it, or raise the page's time limit.",
      fix: null,
      errors: [],
    },
    cause === undefined ? undefined : { cause },
  );
}

/** The error of an attempt that got no answer within `timeoutMs`: code `unavailable`, reason `timeout`, status 0. */
function timeoutError(method: string, url: string, timeoutMs: number, cause?: unknown): AroniaError {
  return new AroniaError(
    {
      title: "The Aronia host didn't answer in time",
      status: 0,
      code: "unavailable",
      reason: "timeout",
      detail: `No response within ${timeoutMs} ms: ${method} ${url}`,
      hint: "Check that the host is running and that ARONIA_URL points at it.",
      fix: null,
      errors: [],
    },
    cause === undefined ? undefined : { cause },
  );
}

/** The error of a request the host didn't answer at all (refused, dropped): code `unavailable`, reason `unreachable`, status 0. */
function unreachableError(method: string, url: string, cause: unknown): AroniaError {
  return new AroniaError(
    {
      title: "Can't reach the Aronia host",
      status: 0,
      code: "unavailable",
      reason: "unreachable",
      detail: `The request failed: ${method} ${url}`,
      hint: "Check that the host is running and that ARONIA_URL points at it.",
      fix: null,
      errors: [],
    },
    { cause },
  );
}

async function send(
  config: Config,
  inFlight: Map<string, Promise<Fetched>>,
  url: string,
  body: string | undefined,
  token: string | null,
  signal: AbortSignal | undefined,
  deadline: number | null,
  accept = "application/json",
  stega = false,
  hints = false,
  visitor: string | null = null,
  onShared?: (leave: () => void) => void,
): Promise<Fetched> {
  // Identical GETs in flight at the same time share one request. A caller's own signal opts out, so aborting one
  // caller never fails another; a POST is never shared.
  if (signal || body !== undefined) {
    return read(config, await fetchWithRetries(config, url, body, token, signal, deadline, accept, stega, hints, visitor));
  }
  const key = `${token ?? ""} ${stega ? "stega " : ""}${hints ? "hints " : ""}${visitor === null ? "" : `visitor:${visitor} `}${url}`;
  let shared = inFlight.get(key);
  if (!shared) {
    // A shared read is not bounded by one caller's deadline: they stop waiting for it, it goes on for the others.
    const mine: Promise<Fetched> = fetchWithRetries(config, url, undefined, token, undefined, null, accept, stega, hints, visitor)
      .then((attempt) => read(config, attempt))
      .finally(() => {
        if (inFlight.get(key) === mine) inFlight.delete(key);
      });
    inFlight.set(key, mine);
    shared = mine;
  }
  // A caller that gives up at its limit takes the shared read away from new callers; those already waiting keep it.
  const joined = shared;
  const leave = () => {
    if (inFlight.get(key) === joined) inFlight.delete(key);
  };
  onShared?.(leave);
  return beforeDeadline(joined, deadline, () => deadlineError("GET", url), () => {
    leave();
    return null;
  });
}

/** Reads a response's cache tags (header and `meta.cacheTags` in the body) and its JSON body, within the attempt's time. */
async function read(config: Config, attempt: Attempt): Promise<Fetched> {
  const { response, timeout, deadline } = attempt;
  const tags = new Set<string>();
  for (const tag of (response.headers.get(config.cacheTagHeader) ?? "").split(/[,\s]+/)) {
    if (tag.length > 0) tags.add(tag);
  }
  let body: unknown = null;
  let parseError: unknown = null;
  let timedOut: "timeout" | "deadline" | null = null;
  try {
    body = await beforeAbort(response.json(), timeout);
  } catch (error) {
    parseError = error;
    if (timeout.aborted) timedOut = deadline !== null && Date.now() >= deadline ? "deadline" : "timeout";
  }
  // REST carries them in meta.cacheTags, GraphQL in extensions.cacheTags.
  for (const holder of ["meta", "extensions"] as const) {
    const inner = typeof body === "object" && body !== null ? (body as { [key: string]: { cacheTags?: unknown } | undefined })[holder] : undefined;
    if (Array.isArray(inner?.cacheTags)) {
      for (const tag of inner.cacheTags) if (typeof tag === "string") tags.add(tag);
    }
  }
  return { status: response.status, ok: response.ok, tags: [...tags], body, parseError, timedOut };
}

/** The body read, stopped when the attempt's signal aborts (some fetch implementations don't reject the body themselves). */
function beforeAbort<T>(promise: Promise<T>, signal: AbortSignal): Promise<T> {
  if (signal.aborted) return Promise.reject(signal.reason ?? new Error("The read timed out."));
  return new Promise<T>((resolve, reject) => {
    const onAbort = () => reject(signal.reason ?? new Error("The read timed out."));
    signal.addEventListener("abort", onAbort, { once: true });
    promise.then(
      (value) => {
        signal.removeEventListener("abort", onAbort);
        resolve(value);
      },
      (error: unknown) => {
        signal.removeEventListener("abort", onAbort);
        reject(error);
      },
    );
  });
}

/** Waits between attempts, at most until `deadline`: past it the read fails with the deadline's error. */
async function delay(attempt: number, deadline: number | null, method: string, url: string): Promise<void> {
  const ms = 100 * 2 ** attempt;
  const left = deadline === null ? Number.POSITIVE_INFINITY : deadline - Date.now();
  if (left <= 0) throw deadlineError(method, url);
  await new Promise((resolve) => setTimeout(resolve, Math.min(ms, left)));
  if (deadline !== null && Date.now() >= deadline) throw deadlineError(method, url);
}

async function fetchWithRetries(
  config: Config,
  url: string,
  body: string | undefined,
  token: string | null,
  signal: AbortSignal | undefined,
  deadline: number | null,
  accept = "application/json",
  stega = false,
  hints = false,
  visitor: string | null = null,
): Promise<Attempt> {
  // By lowercase name, so what the client sets takes the place of a configured header instead of joining it.
  const headers: Record<string, string> = { accept };
  for (const [name, value] of Object.entries(config.headers)) headers[name.toLowerCase()] = value;
  if (token) headers["authorization"] = `Bearer ${token}`;
  // Only a preview token's read is marked; the header means nothing without one, so it goes only with a token.
  if (stega && token) headers["aronia-stega"] = "1";
  if (hints && token) headers["aronia-hints"] = "1";
  // A visitor's groups narrow a read token's; without a token the header means nothing, so it goes only with one, given
  // as the token or as a configured `Authorization` header.
  if (visitor !== null && headers["authorization"]) headers["aronia-visitor-groups"] = visitor;
  if (body !== undefined) headers["content-type"] = "application/json";
  const method = body === undefined ? "GET" : "POST";
  // Only GETs are retried.
  const retries = body === undefined ? config.retries : 0;

  for (let attempt = 0; ; attempt++) {
    if (deadline !== null && Date.now() >= deadline) throw deadlineError(method, url);
    const remaining = deadline === null ? Number.POSITIVE_INFINITY : deadline - Date.now();
    const boundedByDeadline = remaining <= config.timeoutMs;
    const waitMs = Math.max(1, Math.min(config.timeoutMs, remaining));
    const timeout = AbortSignal.timeout(waitMs);
    const combined = signal ? AbortSignal.any([signal, timeout]) : timeout;
    let response: Response;
    try {
      // Some fetch implementations ignore the signal while connecting: the attempt's timeout still ends the wait.
      response = await beforeAbort(config.fetch(url, body === undefined ? { method, headers, signal: combined } : { method, headers, body, signal: combined }), timeout);
    } catch (error) {
      if (signal?.aborted) throw error;
      // A timeout isn't retried: the host isn't answering, and the read's deadline bounds the wait.
      if (timeout.aborted) {
        if (boundedByDeadline || (deadline !== null && Date.now() >= deadline)) throw deadlineError(method, url, error);
        throw timeoutError(method, url, waitMs, error);
      }
      if (deadline !== null && Date.now() >= deadline) throw deadlineError(method, url, error);
      if (attempt >= retries) throw unreachableError(method, url, error);
      await delay(attempt, deadline, method, url);
      continue;
    }

    if (attempt < retries && (response.status === 502 || response.status === 503 || response.status === 504)) {
      await response.body?.cancel();
      await delay(attempt, deadline, method, url);
      continue;
    }
    return { response, timeout, deadline };
  }
}
