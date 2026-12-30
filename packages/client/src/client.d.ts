import { type ProblemDetails } from "./errors.js";
import { type GraphQLDocument, type GraphQLResult, type TrustedDocuments, type VariablesArgument } from "./graphql.js";
import { type CountableOf, type CountedValue, type Select, type Selected, type SingletonsOf, type SortKey, type TypeKeyOf, type Where } from "./query.js";
import type { EntryList, Feed, LocaleOf, ResolvedEntry, ResolvedGone, ResolvedRedirect, RouteList, SchemaInfo, SchemaShape, SearchList, Site, SiteList, SiteLocaleOf, SiteOf, Tree, TreePage, ValueCounts, WhereInput } from "./types.js";
/** The Query API's base path on an Aronia host. */
export declare const QUERY_API_PATH = "/api/query/v1";
/** The most sub-queries a batch holds (docs/spec/06-api.md#batch). */
export declare const MAX_BATCH = 10;
/** The most pages `cms.tree` collects unless told otherwise (`maxNodes`). */
export declare const DEFAULT_TREE_NODES = 10000;
/**
 * The arguments of each query kind, in the shape `batch` sends them (docs/spec/06-api.md#batch:
 * `{ "page": { "resolve": { "site": "main", "path": "/hello" } } }`): `where` as JSON, `sort` as a list, `select` in
 * the compact syntax. The typed builder (`client.q`) produces them; nothing parses URLs.
 */
export interface QueryArgs {
    /** `locale` names the locale the path is in; a site with a host per locale needs it (its paths have no locale prefix). */
    resolve: {
        site: string;
        path: string;
        locale?: string;
        select?: string;
    };
    /** A full URL, its site picked by the host (`GET /resolve?url=`; the host's configured host names). */
    resolveUrl: {
        url: string;
        select?: string;
    };
    entries: {
        site: string;
        type?: string;
        locale?: string;
        where?: WhereInput;
        sort?: readonly string[];
        limit?: number;
        cursor?: string;
        select?: string;
        count?: "exact";
    };
    counts: {
        site: string;
        type: string;
        by: string;
        locale?: string;
        where?: WhereInput;
        limit?: number;
    };
    entry: {
        site: string;
        id: string;
        locale?: string;
        select?: string;
    };
    tree: {
        site: string;
        root?: string;
        depth?: number;
        locale?: string;
        select?: string;
        limit?: number;
        cursor?: string;
    };
    singleton: {
        site: string;
        type: string;
        key?: string;
        locale?: string;
        select?: string;
    };
    routes: {
        site: string;
        locale?: string;
        limit?: number;
        cursor?: string;
    };
    search: {
        site: string;
        q: string;
        type?: string;
        locale?: string;
        where?: WhereInput;
        mode?: "fts";
        select?: string;
        limit?: number;
        cursor?: string;
        snippet?: boolean;
        prefix?: boolean;
    };
    feed: {
        site: string;
        since?: string;
        limit?: number;
    };
    /** One served site: its locales, URL strategy, origin and whether it may be indexed. */
    site: {
        site: string;
    };
    /** The served sites the request may read. */
    sites: Record<never, never>;
    /** Sub-queries by name, each `{ kind: args }`. */
    batch: {
        queries: {
            readonly [name: string]: BatchEntry;
        };
    };
}
export type QueryKind = keyof QueryArgs;
/** The kinds a batch can hold (the feed moves on by itself, so it isn't one; sites are configuration). */
export type BatchableKind = Exclude<QueryKind, "feed" | "batch" | "site" | "sites">;
/** One sub-query of a batch on the wire: `{ "resolve": { "site": …, "path": … } }`. */
export type BatchEntry = {
    [K in BatchableKind]?: QueryArgs[K];
};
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
export declare function toBatchEntry(query: Query<unknown>): BatchEntry;
/** The HTTP request for a query: the path below the Query API's base path and its query-string parameters. */
export declare function buildRequest(query: Query<unknown>): {
    path: string;
    params: Record<string, string>;
};
/** The request URL for a query: base URL, Query API path, and the parameters sorted by name. */
export declare function buildUrl(baseUrl: string, query: Query<unknown>): string;
/** Receives the cache tags of every response, so a page can tag itself (`Cache-Tag`, `Surrogate-Key`). */
export interface TagCollector {
    add(tags: readonly string[]): void;
}
/** A tag collector that keeps the tags it receives, de-duplicated in arrival order. */
export declare function createTagCollector(): TagCollector & {
    readonly tags: readonly string[];
};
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
/**
 * The `Aronia-Visitor-Groups` value for a visitor: their groups, `signedIn` for one in no group (an empty header may not
 * be sent), or `public` for a visitor who isn't signed in (`null`). The header lists names with commas, so a name no
 * read token can hold (a sign-in provider's own, passed on as it is) throws a TypeError that says which.
 */
export declare function visitorHeader(visitor: Visitor | null): string;
/** `graphql`'s options: a request's, and whether to send this document by id (default: the client's `trustedDocuments`). */
export interface GraphQLRequestOptions extends RequestOptions {
    trusted?: boolean;
}
/** The keys of a schema's page types. */
export type PageKeyOf<S extends SchemaShape> = S["pageTypes"] & TypeKeyOf<S>;
/** The singleton types (every type when the generated module doesn't list them). */
export type SingletonKeyOf<S extends SchemaShape> = [keyof SingletonsOf<S>] extends [never] ? TypeKeyOf<S> : keyof SingletonsOf<S> & TypeKeyOf<S>;
/** What `resolve` returns for a selection: the page as selected, a redirect, or gone for good (410). A missing route throws. */
export type ResolveResultOf<S extends SchemaShape, X, TLocale extends string = LocaleOf<S>> = ResolvedEntry<Selected<S, PageKeyOf<S>, X, TLocale>, TLocale> | ResolvedRedirect<TLocale> | ResolvedGone<TLocale>;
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
    cursor?: string;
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
} & {
    meta: {
        cacheTags: string[];
    };
};
/** Whether a batch result is a problem (a failed sub-query) rather than the query's result. */
export declare function isProblem(value: unknown): value is BatchProblem;
/** A batch result's value, or the AroniaError its problem describes. */
export declare function unwrap<T>(value: T | BatchProblem): T;
/** The locale a call uses: the named site's when it names one, else the client's. */
export type LocaleForSite<S extends SchemaShape, TLocale extends string, TSite extends SiteOf<S> | undefined> = [
    TSite
] extends [undefined] ? TLocale : TSite extends SiteOf<S> ? SiteLocaleOf<S, TSite> : TLocale;
/** Options that may name a site, typed so the site is inferred from what the caller passes. */
type WithSite<O, TSite> = Omit<O, "site"> & {
    site?: TSite;
};
/** Builds query descriptors, typed by the schema and the client's locale type. */
export interface QueryBuilder<S extends SchemaShape, TLocale extends string = LocaleOf<S>> {
    /** The catch-all route: what is published at `path`. Naming another site takes that site's locales. */
    resolve<const X extends Select<S, PageKeyOf<S>> | undefined = undefined, const TSite extends SiteOf<S> | undefined = undefined>(path: string, options?: WithSite<ResolveQueryOptions<S, X, LocaleOf<S>>, TSite>): Query<ResolveResultOf<S, X, LocaleForSite<S, TLocale, TSite>>, "resolve">;
    /** What is published at a full URL, its site picked by the URL's host: any of the schema's locales. */
    resolveUrl<const X extends Select<S, PageKeyOf<S>> | undefined = undefined>(url: string, options?: ResolveUrlOptions<X>): Query<ResolveResultOf<S, X, LocaleOf<S>>, "resolveUrl">;
    /**
     * A listing of one type's entries, or of several types' in one sort and one cursor (`["article", "news"]`; `where`
     * and `sort` then take the fields every one of them can filter and sort on, and `"...article": { … }` selects per type).
     */
    entries<K extends TypeKeyOf<S>, const X extends Select<S, K> | undefined = undefined, const TSite extends SiteOf<S> | undefined = undefined>(type: K | readonly K[], options?: WithSite<EntriesOptions<S, NoInfer<K>, X, LocaleOf<S>>, TSite>): Query<EntryList<Selected<S, K, X, LocaleForSite<S, TLocale, TSite>>>, "entries">;
    /** How many entries have each value of one `[Filterable]` field, the largest counts first (a tag cloud, a menu with numbers). */
    counts<K extends TypeKeyOf<S>, F extends CountableOf<S, NoInfer<K>>, const TSite extends SiteOf<S> | undefined = undefined>(type: K | readonly K[], by: F, options?: WithSite<CountsOptions<S, NoInfer<K>, LocaleOf<S>>, TSite>): Query<ValueCounts<CountedValue<S, K, F>>, "counts">;
    /** One entry by id, in the locale (or the first of its fallback chain where it is live). */
    entry<K extends TypeKeyOf<S> = TypeKeyOf<S>, const X extends Select<S, K> | undefined = undefined, const TSite extends SiteOf<S> | undefined = undefined>(id: string, options?: WithSite<EntryOptions<S, K, X, LocaleOf<S>>, TSite>): Query<Selected<S, K, X, LocaleForSite<S, TLocale, TSite>>, "entry">;
    /**
     * One page of a tree walk: a page and its descendants in depth-first pre-order with `depth` and `hasChildren` (see
     * `TreePage`). Follow `next` (or use `pages`), or let `cms.tree` page through and nest them.
     */
    tree<const X extends Select<S, PageKeyOf<S>> | undefined = undefined, const TSite extends SiteOf<S> | undefined = undefined>(options?: WithSite<TreeOptions<S, X, LocaleOf<S>>, TSite>): Query<TreePage<Selected<S, PageKeyOf<S>, X, LocaleForSite<S, TLocale, TSite>>>, "tree">;
    /** The site's singleton of a type (settings, a footer; a menu with `key`). */
    singleton<K extends SingletonKeyOf<S>, const X extends Select<S, K> | undefined = undefined, const TSite extends SiteOf<S> | undefined = undefined>(type: K, options?: WithSite<SingletonOptions<S, X, LocaleOf<S>>, TSite>): Query<Selected<S, K, X, LocaleForSite<S, TLocale, TSite>>, "singleton">;
    /** Every canonical route with its alternates and last change, for sitemaps and static builds, by locale and then entry id. */
    routes<const TSite extends SiteOf<S> | undefined = undefined>(options?: WithSite<RoutesOptions<S, LocaleOf<S>>, TSite>): Query<RouteList, "routes">;
    /** Full-text search in a locale, best match first. `q` takes web-search syntax. */
    search<K extends TypeKeyOf<S> = TypeKeyOf<S>, const X extends Select<S, K> | undefined = undefined, const TSite extends SiteOf<S> | undefined = undefined>(q: string, options?: WithSite<SearchOptions<S, K, X, LocaleOf<S>>, TSite>): Query<SearchList<Selected<S, K, X, LocaleForSite<S, TLocale, TSite>>>, "search">;
    /** The change feed since a cursor (not batchable; never cached). */
    feed(options?: FeedOptions<S>): Query<Feed, "feed">;
    /** A served site: its locales, URL strategy, origin and whether it may be indexed (not batchable). Default: the client's site. */
    site(id?: SiteOf<S>): Query<Site, "site">;
    /** The served sites the request may read (not batchable). */
    sites(): Query<SiteList, "sites">;
    /** Several queries in one round trip (up to 10, named; not `meta`). */
    batch<const Q extends Record<string, Query<unknown, BatchableKind>>>(queries: Q & {
        meta?: never;
    }): Query<BatchResult<Q>, "batch">;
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
    resolve<const X extends Select<S, PageKeyOf<S>> | undefined = undefined, const TSite extends SiteOf<S> | undefined = undefined>(path: string, options?: WithSite<ResolveQueryOptions<S, X, LocaleOf<S>>, TSite> & RequestOptions): Promise<ResolveResultOf<S, X, LocaleForSite<S, TLocale, TSite>>>;
    /**
     * What is published at a full URL (`https://www.example.com/en/hello`), its site picked by the host from the host
     * names it has configured: the same result as `resolve`, typed with all of the schema's locales. An unknown host
     * throws an AroniaError with code `not_found` and reason `host`.
     */
    resolveUrl<const X extends Select<S, PageKeyOf<S>> | undefined = undefined>(url: string, options?: ResolveUrlOptions<X> & RequestOptions): Promise<ResolveResultOf<S, X, LocaleOf<S>>>;
    /**
     * A page of one type's entries, or several types' (`["article", "news"]`): `{ items, next }`. Send `next` back as
     * `cursor` for the next page, or use `pages`.
     */
    entries<K extends TypeKeyOf<S>, const X extends Select<S, K> | undefined = undefined, const TSite extends SiteOf<S> | undefined = undefined>(type: K | readonly K[], options?: WithSite<EntriesOptions<S, NoInfer<K>, X, LocaleOf<S>>, TSite> & RequestOptions): Promise<EntryList<Selected<S, K, X, LocaleForSite<S, TLocale, TSite>>>>;
    /**
     * How many entries have each value of one `[Filterable]` reference, list, enum or boolean field, the largest counts
     * first: `cms.counts("article", "tags")`. A reference's value is a stub with the target's title and URL, so a tag cloud
     * needs no other read; targets that aren't live in the locale, or that the reader can't see, are left out.
     */
    counts<K extends TypeKeyOf<S>, F extends CountableOf<S, NoInfer<K>>, const TSite extends SiteOf<S> | undefined = undefined>(type: K | readonly K[], by: F, options?: WithSite<CountsOptions<S, NoInfer<K>, LocaleOf<S>>, TSite> & RequestOptions): Promise<ValueCounts<CountedValue<S, K, F>>>;
    entry<K extends TypeKeyOf<S> = TypeKeyOf<S>, const X extends Select<S, K> | undefined = undefined, const TSite extends SiteOf<S> | undefined = undefined>(id: string, options?: WithSite<EntryOptions<S, K, X, LocaleOf<S>>, TSite> & RequestOptions): Promise<Selected<S, K, X, LocaleForSite<S, TLocale, TSite>>>;
    /**
     * The navigation tree from a root page (default: the site's root), down to `depth` levels (default: every level),
     * paged through and nested: `{ root, truncated }`, each node with `depth`, `hasChildren` and `children` in sort order.
     * It stops at `maxNodes` pages (default 10 000; `truncated` then). If the tree changes while it pages (the page's
     * `treeVersion` changes), it starts over once; if it changes again, it finishes the walk, keeping the first copy of a
     * page seen twice and leaving out pages whose parent it hasn't seen.
     */
    tree<const X extends Select<S, PageKeyOf<S>> | undefined = undefined, const TSite extends SiteOf<S> | undefined = undefined>(options?: WithSite<TreeWalkOptions<S, X, LocaleOf<S>>, TSite> & RequestOptions): Promise<Tree<Selected<S, PageKeyOf<S>, X, LocaleForSite<S, TLocale, TSite>>>>;
    singleton<K extends SingletonKeyOf<S>, const X extends Select<S, K> | undefined = undefined, const TSite extends SiteOf<S> | undefined = undefined>(type: K, options?: WithSite<SingletonOptions<S, X, LocaleOf<S>>, TSite> & RequestOptions): Promise<Selected<S, K, X, LocaleForSite<S, TLocale, TSite>>>;
    routes<const TSite extends SiteOf<S> | undefined = undefined>(options?: WithSite<RoutesOptions<S, LocaleOf<S>>, TSite> & RequestOptions): Promise<RouteList>;
    search<K extends TypeKeyOf<S> = TypeKeyOf<S>, const X extends Select<S, K> | undefined = undefined, const TSite extends SiteOf<S> | undefined = undefined>(q: string, options?: WithSite<SearchOptions<S, K, X, LocaleOf<S>>, TSite> & RequestOptions): Promise<SearchList<Selected<S, K, X, LocaleForSite<S, TLocale, TSite>>>>;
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
    batch<const Q extends Record<string, Query<unknown, BatchableKind>>>(queries: Q & {
        meta?: never;
    }, options?: RequestOptions): Promise<BatchResult<Q>>;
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
    graphql<TResult, TVariables>(document: GraphQLDocument<TResult, TVariables>, ...args: [...VariablesArgument<TVariables>, options?: GraphQLRequestOptions]): Promise<GraphQLResult<TResult>>;
    /** Every page of a paged query (a listing, search, routes or a tree walk), following `next` until the last one. */
    pages<T extends {
        next: string | null;
    }>(query: Query<T, PagedKind>, options?: RequestOptions): AsyncIterable<T>;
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
export declare function createClient<S extends SchemaShape, const TSite extends SiteOf<S> = SiteOf<S>>(options: ClientOptions<S, TSite>): AroniaClient<S, [TSite] extends [never] ? string : SiteLocaleOf<S, TSite>>;
/**
 * What the framework adapters give a page view when their `deadlineMs` option isn't set: the most a page's reads may
 * take in all, in milliseconds.
 */
export declare const DEFAULT_DEADLINE_MS = 10000;
/**
 * How long `site()` and `sites()` keep an answer, per client (and the clients made from it), URL and token: the
 * response's own `s-maxage`. Sites come from the host's configuration and change only when it restarts, and the
 * adapters read the site for every page's head.
 */
export declare const SITE_CACHE_MS = 60000;
/**
 * How long `site()` and `sites()` fall back on their last answer while refreshing it fails for a reason that passes (the
 * host unreachable or timing out, a 5xx, a 429). Sites change only when the host restarts, so the last answer is
 * almost always still right; a 4xx other than 429 (a site no longer served, a token refused) is never covered.
 */
export declare const SITE_STALE_MS: number;
/**
 * The most kept `site()`/`sites()` answers a client holds across sites, URLs and tokens. Inserting prunes expired
 * entries first, then evicts the oldest entries when the limit is reached; the entry being kept is never evicted.
 */
export declare const SITE_CACHE_MAX_ENTRIES = 100;
export {};
