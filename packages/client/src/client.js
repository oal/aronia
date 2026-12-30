import { withoutMarks } from "./marks.js";
import { AroniaError, DeadlineError, problemError, toProblem } from "./errors.js";
import { ARONIA_URL_MISSING } from "./cms-url.js";
import { isProduction } from "./env.js";
import { nestTree } from "./navigation.js";
import { documentId, declaresVariable, graphqlProblem, resolveDocument, } from "./graphql.js";
import { canonicalJson, compileSelect, } from "./query.js";
/** The Query API's base path on an Aronia host. */
export const QUERY_API_PATH = "/api/query/v1";
/** The most sub-queries a batch holds (docs/spec/06-api.md#batch). */
export const MAX_BATCH = 10;
/** The most pages `cms.tree` collects unless told otherwise (`maxNodes`). */
export const DEFAULT_TREE_NODES = 10_000;
/** The largest page the Query API returns (`limit`, docs/spec/06-api.md). */
const MAX_PAGE = 500;
/** A query as one entry of a batch: `{ "resolve": { "site": …, "path": … } }`. */
export function toBatchEntry(query) {
    if (!isBatchable(query)) {
        throw new TypeError(`A batch can't hold a ${query.kind} query.`);
    }
    return { [query.kind]: { ...query.args } };
}
/** Whether a batch can hold the query (`BatchableKind`). */
function isBatchable(query) {
    return query.kind !== "feed" && query.kind !== "batch" && query.kind !== "site" && query.kind !== "sites";
}
/** The name a query too long for a URL takes in the one-item batch it is posted as. */
const LONG_QUERY = "query";
function set(params, name, value) {
    if (value !== undefined)
        params[name] = String(value);
}
const enc = encodeURIComponent;
/** The HTTP request for a query: the path below the Query API's base path and its query-string parameters. */
export function buildRequest(query) {
    const params = {};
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
            const { site, type, locale, where, sort, limit, cursor, select, count } = query.args;
            set(params, "site", site);
            set(params, "type", type);
            set(params, "locale", locale);
            if (sort !== undefined && sort.length > 0)
                params["sort"] = sort.join(",");
            set(params, "limit", limit);
            set(params, "cursor", cursor);
            set(params, "select", select);
            set(params, "count", count);
            if (where !== undefined)
                flattenWhere(where, "where", params);
            return { path: "/entries", params };
        }
        case "counts": {
            const { site, type, by, locale, where, limit } = query.args;
            set(params, "site", site);
            set(params, "type", type);
            set(params, "by", by);
            set(params, "locale", locale);
            set(params, "limit", limit);
            if (where !== undefined)
                flattenWhere(where, "where", params);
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
            const { site, q, type, locale, where, mode, select, limit, cursor, snippet, prefix } = query.args;
            set(params, "site", site);
            set(params, "q", q);
            set(params, "type", type);
            set(params, "locale", locale);
            set(params, "mode", mode);
            set(params, "select", select);
            set(params, "limit", limit);
            set(params, "cursor", cursor);
            if (where !== undefined)
                flattenWhere(where, "where", params);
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
function flattenWhere(value, prefix, params) {
    if (Array.isArray(value)) {
        if (value.every((v) => v !== null && typeof v === "object")) {
            value.forEach((v, i) => flattenWhere(v, `${prefix}[${i}]`, params));
        }
        else {
            params[prefix] = value.map(String).join(",");
        }
    }
    else if (value !== null && typeof value === "object") {
        for (const [key, inner] of Object.entries(value)) {
            if (inner !== undefined)
                flattenWhere(inner, `${prefix}[${key}]`, params);
        }
    }
    else if (value !== undefined) {
        params[prefix] = String(value);
    }
}
/** The request URL for a query: base URL, Query API path, and the parameters sorted by name. */
export function buildUrl(baseUrl, query) {
    const { path, params } = buildRequest(query);
    const search = new URLSearchParams();
    for (const key of Object.keys(params).sort()) {
        search.append(key, params[key]);
    }
    const qs = search.toString();
    return `${baseUrl.replace(/\/+$/, "")}${QUERY_API_PATH}${path}${qs ? `?${qs}` : ""}`;
}
/** A tag collector that keeps the tags it receives, de-duplicated in arrival order. */
export function createTagCollector() {
    const seen = new Set();
    return {
        add(tags) {
            for (const tag of tags)
                seen.add(tag);
        },
        get tags() {
            return [...seen];
        },
    };
}
/** What separates names (in a stored visibility and in the header), whitespace and control characters: never in a group's name. */
const NOT_IN_GROUP = /[|&,\p{Cc}\p{Z}]/u;
/** A group's name is ASCII only: no letter outside it can be sent in the header. */
const ASCII_GROUP = /^[\x21-\x7e]+$/;
/**
 * Whether a visibility group can be called this: what a read token can be given (`CreateToken.Validate`;
 * tests/fixtures/visibility/groups.json holds both to it). A model that declares its groups is stricter.
 */
function isGroupName(name) {
    return typeof name === "string" && name.length > 0 && name.length <= 64 && name !== "public" && name !== "signedIn" && ASCII_GROUP.test(name) && !NOT_IN_GROUP.test(name);
}
/**
 * The `Aronia-Visitor-Groups` value for a visitor: their groups, `signedIn` for one in no group (an empty header may not
 * be sent), or `public` for a visitor who isn't signed in (`null`). The header lists names with commas, so a name no
 * read token can hold (a sign-in provider's own, passed on as it is) throws a TypeError that says which.
 */
export function visitorHeader(visitor) {
    if (visitor === null)
        return "public";
    for (const group of visitor.groups) {
        if (!isGroupName(group)) {
            throw new TypeError(`${JSON.stringify(group)} can't be a visibility group's name: one has 1 to 64 ASCII characters, without spaces, '|', '&' or ',' (public and signedIn are implied). ` +
                "Map the sign-in's groups to the ones the read token holds; a signed-in visitor in none of them is { groups: [] }.");
        }
    }
    return visitor.groups.length === 0 ? "signedIn" : visitor.groups.join(", ");
}
/** The visitor as given now, whatever the caller does with the object later. A name that can't be sent fails the reads, not a page that reads nothing. */
function visitorScope(visitor) {
    if (visitor === undefined)
        return null;
    try {
        return visitorHeader(visitor);
    }
    catch (error) {
        return { error };
    }
}
/** Whether a batch result is a problem (a failed sub-query) rather than the query's result. */
export function isProblem(value) {
    return (typeof value === "object" &&
        value !== null &&
        typeof value.code === "string" &&
        typeof value.status === "number" &&
        typeof value.title === "string");
}
/** A batch result's value, or the AroniaError its problem describes. */
export function unwrap(value) {
    if (isProblem(value))
        throw problemError(value);
    return value;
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
export function createClient(options) {
    return makeClient(normalize(options), new Map(), { collector: null, token: options.token ?? null, stega: false, hints: false, visitor: visitorScope(options.visitor), deadline: null }, new Map());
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
/** Numbers the reads of kept answers in the order they start, so a late answer never replaces a newer one. */
let siteReads = 0;
/** Whether a failed read may pass: the host unreachable or timing out (status 0), a 5xx or a 429. */
function passing(error) {
    return error instanceof AroniaError && (error.status === 0 || error.status === 429 || error.status >= 500);
}
function normalize(options) {
    if (!options.baseUrl) {
        // On a server it is nearly always the variable that is missing, so that is said as the adapters say it.
        const { process } = globalThis;
        if (process?.env && !process.env["ARONIA_URL"])
            throw new TypeError(ARONIA_URL_MISSING);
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
        site: options.site ?? (sites.length === 1 ? sites[0] : null),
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
function args(base, options, omit = []) {
    const out = {};
    for (const [key, value] of Object.entries(base)) {
        if (value !== undefined)
            out[key] = value;
    }
    for (const [key, value] of Object.entries(options ?? {})) {
        if (value !== undefined && key !== "signal" && key !== "token" && key !== "visitor" && key !== "site" && key !== "deadlineMs" && !omit.includes(key))
            out[key] = value;
    }
    return out;
}
/** The stale trusted-document entries already reported, per documents module (once per operation, not per call). */
const staleReported = new WeakMap();
function makeClient(config, inFlight, scope, sitesKept) {
    const visitorOf = (options) => {
        if (options?.visitor !== undefined)
            return visitorHeader(options.visitor);
        if (scope.visitor !== null && typeof scope.visitor === "object")
            throw scope.visitor.error;
        return scope.visitor;
    };
    const siteFor = (site) => {
        const id = site ?? config.site;
        if (!id) {
            throw new TypeError(config.schema !== undefined && Object.keys(config.schema.sites).length > 1
                ? "No site: the schema has several sites. Read through `cms.forSite(site)` (the framework adapters bind each request's client to its site), or pass `site` to createClient or to the query."
                : "No site: pass `site` to createClient or to the query, or pass the generated schema.");
        }
        return id;
    };
    // The schema is fixed for the client's life: its type lists are read once per client.
    const allTypes = Object.keys(config.schema?.types ?? {});
    const pageTypes = allTypes.filter((k) => config.schema?.types?.[k]?.kind === "page");
    const select = (types, value) => value === undefined ? undefined : compileSelect(config.schema, types, value);
    const q = {
        resolve(path, options) {
            return { kind: "resolve", args: args({ site: siteFor(options?.site), path: withoutMarks(path), locale: options?.locale, select: select(pageTypes, options?.select) }) };
        },
        resolveUrl(url, options) {
            return { kind: "resolveUrl", args: args({ url: withoutMarks(url), select: select(pageTypes, options?.select) }) };
        },
        entries(type, options) {
            const types = typeof type === "string" ? [type] : [...type];
            if (types.length === 0)
                throw new TypeError("entries needs at least one type.");
            return {
                kind: "entries",
                args: args({ site: siteFor(options?.site), type: types.join(","), select: select(types, options?.select) }, options, ["select"]),
            };
        },
        counts(type, by, options) {
            const types = typeof type === "string" ? [type] : [...type];
            if (types.length === 0)
                throw new TypeError("counts needs at least one type.");
            return { kind: "counts", args: args({ site: siteFor(options?.site), type: types.join(","), by }, options) };
        },
        entry(id, options) {
            const types = options?.type !== undefined ? [options.type] : allTypes;
            return { kind: "entry", args: args({ site: siteFor(options?.site), id, select: select(types, options?.select) }, options, ["select", "type"]) };
        },
        tree(options) {
            return { kind: "tree", args: args({ site: siteFor(options?.site), select: select(pageTypes, options?.select) }, options, ["select", "maxNodes", "pageSize"]) };
        },
        singleton(type, options) {
            return {
                kind: "singleton",
                args: args({ site: siteFor(options?.site), type, select: select([type], options?.select) }, options, ["select"]),
            };
        },
        routes(options) {
            return { kind: "routes", args: args({ site: siteFor(options?.site) }, options) };
        },
        search(text, options) {
            const types = options?.type === undefined ? allTypes : typeof options.type === "string" ? [options.type] : [...options.type];
            return {
                kind: "search",
                args: args({
                    site: siteFor(options?.site),
                    q: text,
                    type: options?.type === undefined ? undefined : types.join(","),
                    select: select(types, options?.select),
                }, options, ["select", "type"]),
            };
        },
        feed(options) {
            return { kind: "feed", args: args({ site: siteFor(options?.site) }, options) };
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
            const wire = {};
            for (const name of names) {
                if (!BATCH_NAME.test(name) || name === "meta") {
                    throw new TypeError(`'${name}' can't name a batch query: use letters, digits, - and _ (starting with a letter), and not 'meta'.`);
                }
                wire[name] = toBatchEntry(queries[name]);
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
    const deadlineFor = (isFeed, options) => {
        const asked = options?.deadlineMs;
        if (asked !== undefined && !(Number.isFinite(asked) && asked >= 0)) {
            throw new TypeError(`deadlineMs must be a number of milliseconds, 0 or more; it is ${String(asked)}.`);
        }
        // A change feed is not a page view: only a deadline it asks for itself applies to it.
        const exempt = isFeed;
        let deadline = exempt ? null : scope.deadline;
        const take = (value) => {
            if (value !== null && (deadline === null || value < deadline))
                deadline = value;
        };
        if (asked !== undefined && asked > 0)
            take(Date.now() + Math.min(asked, MAX_TIMER_MS));
        if (!exempt && config.deadlineMs !== null)
            take(Date.now() + config.deadlineMs);
        return deadline;
    };
    /** The last answer a kept site or sites entry had, if its day hasn't passed: what a blip or a spent limit answers with. */
    const goodOf = (entry) => entry?.good != null && Date.now() - entry.good.at < SITE_STALE_MS ? { ...entry.good, value: entry.good.value } : null;
    /**
     * What a caller does when its deadline runs out while it waits for a kept site or sites answer. With a good answer
     * within its day, that answer is returned and stands for a minute (then the host is asked again); the in-flight
     * refresh is no longer joined by new callers, but a late answer still fills the entry unless a newer read has answered. With
     * no good answer, the entry is dropped and new callers start a fresh read.
     */
    const giveUpOn = (key, entry) => () => {
        const good = goodOf(entry);
        if (sitesKept.get(key) === entry) {
            if (good !== null) {
                entry.expires = Date.now() + SITE_CACHE_MS;
                entry.value = Promise.resolve(good.value);
                entry.leave?.();
            }
            else {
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
    const keepSite = (key, entry) => {
        const now = Date.now();
        // Refreshing an entry makes it the newest, as touching it does.
        sitesKept.delete(key);
        for (const [keptKey, kept] of sitesKept) {
            if (kept.expires <= now && (kept.good === null || now - kept.good.at >= SITE_STALE_MS))
                sitesKept.delete(keptKey);
        }
        for (const keptKey of sitesKept.keys()) {
            if (sitesKept.size < SITE_CACHE_MAX_ENTRIES)
                break;
            sitesKept.delete(keptKey);
        }
        sitesKept.set(key, entry);
    };
    /** Marks a fresh kept answer as the most recently used, so the oldest-unused are evicted first. */
    const touchSite = (key, entry) => {
        if (sitesKept.get(key) === entry) {
            sitesKept.delete(key);
            sitesKept.set(key, entry);
        }
    };
    async function run(query, options) {
        const deadline = deadlineFor(query.kind === "feed", options);
        const url = buildUrl(config.baseUrl, query);
        const method = query.kind === "batch" ? "POST" : "GET";
        if (deadline !== null && Date.now() >= deadline)
            throw deadlineError(method, url);
        if (query.kind === "site" || query.kind === "sites") {
            // Before the answer is kept: it is shared, and a visitor that can't be sent fails their own read only.
            visitorOf(options);
            const token = options?.token ?? scope.token ?? "";
            const now = Date.now();
            const late = () => deadlineError("GET", url);
            if (query.kind === "site") {
                // A kept sites() answer already holds this site: answer from it rather than asking for the same item again.
                // While the list refreshes, wait for that answer; a failed refresh falls through to the site endpoint.
                const listKey = `${config.baseUrl}${QUERY_API_PATH}/sites\n${token}`;
                const keptSites = sitesKept.get(listKey);
                if (keptSites !== undefined && keptSites.expires > now) {
                    touchSite(listKey, keptSites);
                    let listed;
                    try {
                        listed = await beforeDeadline(keptSites.value, deadline, late, giveUpOn(listKey, keptSites));
                    }
                    catch {
                        listed = undefined;
                    }
                    const site = listed?.items.find((item) => item.id === query.args.site);
                    if (site !== undefined)
                        return site;
                }
            }
            const key = `${url}\n${token}`;
            const kept = sitesKept.get(key);
            if (kept !== undefined && kept.expires > now) {
                touchSite(key, kept);
                return await beforeDeadline(kept.value, deadline, late, giveUpOn(key, kept));
            }
            const good = goodOf(kept);
            if (deadline !== null && Date.now() >= deadline) {
                // The wait for the list took the whole limit: the site's own last good answer still stands.
                if (good !== null)
                    return good.value;
                throw late();
            }
            const read = ++siteReads;
            const entry = { expires: now + SITE_CACHE_MS, value: Promise.resolve(), good };
            // The answer is kept for every visitor: its own request is not limited by this caller's deadline.
            const sharedDeadline = config.deadlineMs === null ? null : Date.now() + config.deadlineMs;
            const value = send_(query, options, sharedDeadline, url, (leave) => {
                entry.leave = leave;
            }).then((answer) => {
                // A late answer fills the entry unless a newer read has answered: one that is still waiting is no answer.
                const current = sitesKept.get(key) ?? entry;
                if (current.good === null || current.good.read <= read) {
                    current.good = { value: answer, at: Date.now(), read };
                    current.expires = Date.now() + SITE_CACHE_MS;
                    current.value = Promise.resolve(answer);
                    keepSite(key, current);
                }
                return answer;
            }, (error) => {
                // A blip: the last answer stands (the entry stays, so the host is asked again a minute later, not per request).
                const last = goodOf(entry);
                if (last !== null && passing(error))
                    return last.value;
                if (sitesKept.get(key) === entry)
                    sitesKept.delete(key);
                throw error;
            });
            entry.value = value;
            keepSite(key, entry);
            return await beforeDeadline(value, deadline, late, giveUpOn(key, entry));
        }
        return send_(query, options, deadline, url);
    }
    async function send_(query, options, deadline, initialUrl, onShared) {
        let url = initialUrl;
        let body;
        // Too long for a URL (a long select, a large where): the same JSON as a POST body (never stored by shared caches).
        // A batch posts itself; any other query a batch can hold goes as a batch of one, and its answer is unwrapped below.
        const wrapped = url.length > config.batchGetLimit && query.kind !== "batch" && isBatchable(query);
        if (url.length > config.batchGetLimit && (query.kind === "batch" || wrapped)) {
            url = `${config.baseUrl}${QUERY_API_PATH}/batch`;
            body = canonicalJson(query.kind === "batch" ? query.args.queries : { [LONG_QUERY]: toBatchEntry(query) });
        }
        const method = body === undefined ? "GET" : "POST";
        if (deadline !== null && Date.now() >= deadline)
            throw deadlineError(method, url);
        const token = options?.token ?? scope.token;
        const fetched = await send(config, inFlight, url, body, token, options?.signal, deadline, "application/json", scope.stega, scope.hints, visitorOf(options), onShared);
        if (scope.collector && fetched.tags.length > 0)
            scope.collector.add(fetched.tags);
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
            throw new AroniaError({
                title: "The Aronia host sent a response that isn't JSON",
                status: fetched.status,
                code: "internal",
                reason: "badResponse",
                detail: `${body === undefined ? "GET" : "POST"} ${url} returned HTTP ${fetched.status} with a body that isn't valid JSON.`,
                hint: "Check that ARONIA_URL points at an Aronia host, not at a proxy or another site.",
                fix: null,
                errors: [],
            }, { cause: fetched.parseError, cacheTags: fetched.tags });
        }
        if (wrapped) {
            // What the query's own GET would have answered: its body (with its own meta), or its problem thrown as that GET's.
            const item = fetched.body?.[LONG_QUERY];
            if (item === undefined || item === null || typeof item !== "object") {
                throw new AroniaError({
                    title: "The Aronia host sent a batch without the query",
                    status: fetched.status,
                    code: "internal",
                    reason: "badResponse",
                    detail: `POST ${url} returned a batch without '${LONG_QUERY}', the query sent in it.`,
                    hint: "Check that ARONIA_URL points at an Aronia host, not at a proxy or another site.",
                    fix: null,
                    errors: [],
                }, { cacheTags: fetched.tags });
            }
            if (isProblem(item))
                throw problemError(toProblem(item.status, item), { cacheTags: fetched.tags });
            return item;
        }
        return fetched.body;
    }
    async function tree(options) {
        const max = options?.maxNodes ?? DEFAULT_TREE_NODES;
        if (!Number.isInteger(max) || max < 1)
            throw new TypeError(`maxNodes must be a whole number of at least 1; it is ${String(max)}.`);
        const pageSize = options?.pageSize ?? MAX_PAGE;
        if (!Number.isInteger(pageSize) || pageSize < 1 || pageSize > MAX_PAGE) {
            throw new TypeError(`pageSize must be a whole number from 1 to ${MAX_PAGE}; it is ${String(pageSize)}.`);
        }
        const base = q.tree(options);
        for (let attempt = 0;; attempt++) {
            const items = [];
            let version;
            let cursor;
            let truncated = false;
            let restart = false;
            for (;;) {
                const page = await run({ ...base, args: { ...base.args, limit: Math.min(pageSize, max - items.length), ...(cursor === undefined ? {} : { cursor }) } }, options);
                if (version !== undefined && page.meta.treeVersion !== version && attempt === 0) {
                    // The tree changed under the walk: pages may have been skipped or repeated. Start over, once.
                    restart = true;
                    break;
                }
                version = page.meta.treeVersion;
                items.push(...page.items);
                if (page.next === null)
                    break;
                if (items.length >= max) {
                    truncated = true;
                    break;
                }
                cursor = page.next;
            }
            if (restart)
                continue;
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
    async function graphql(document, ...args) {
        const [given, options] = args;
        const resolved = resolveDocument(document, config.documents);
        // A client bound to a site (forSite, or createClient's site) gives it to a document that declares `$site` and wasn't given one.
        const variables = config.site !== null && config.site !== undefined && given?.site === undefined && declaresVariable(document, resolved, "site")
            ? { ...(given ?? {}), site: config.site }
            : given;
        const trusted = options?.trusted ?? config.trustedDocuments;
        if (resolved.stale) {
            const message = `The trusted documents are stale for the GraphQL operation ${resolved.operationName}: its text there differs from the document's. Rerun aronia codegen (and aronia graphql register where documents are registered).`;
            // By id, the stale entry would run another document than the one the result is typed by: refuse. As text (in
            // development), the document's own text runs, and the stale module is reported once per operation.
            if (trusted)
                throw new TypeError(message);
            const reported = staleReported.get(config.documents) ?? new Set();
            staleReported.set(config.documents, reported);
            if (!reported.has(resolved.operationName)) {
                reported.add(resolved.operationName);
                globalThis.console?.warn(message);
            }
        }
        let id = resolved.id;
        if (trusted && id === null && resolved.query !== null)
            id = await documentId(resolved.query);
        const byId = trusted ? id : resolved.query === null ? id : null;
        if (byId === null && resolved.query === null) {
            throw new TypeError(`The GraphQL operation ${resolved.operationName ?? "(unnamed)"} isn't among the trusted documents: run aronia codegen with --graphql-documents (or codegen.graphql) and pass its documents to createClient.`);
        }
        const endpoint = `${config.baseUrl}${QUERY_API_PATH}/graphql`;
        const params = {};
        if (byId !== null)
            params["id"] = byId;
        else
            params["query"] = resolved.query;
        if (resolved.operationName !== null)
            params["operationName"] = resolved.operationName;
        if (variables !== undefined && Object.keys(variables).length > 0)
            params["variables"] = canonicalJson(variables);
        const search = new URLSearchParams();
        for (const key of Object.keys(params).sort())
            search.append(key, params[key]);
        let url = `${endpoint}?${search.toString()}`;
        let body;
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
        if (deadline !== null && Date.now() >= deadline)
            throw deadlineError(body === undefined ? "GET" : "POST", url);
        let fetched = await send(config, inFlight, url, body, token, options?.signal, deadline, GRAPHQL_ACCEPT, scope.stega, scope.hints, visitorOf(options));
        if (fetched.timedOut !== null)
            throw fetched.timedOut === "deadline" ? deadlineError(body === undefined ? "GET" : "POST", url) : timeoutError(body === undefined ? "GET" : "POST", url, config.timeoutMs, fetched.parseError);
        if (fetched.status === 404 && byId !== null && resolved.query !== null && isUnknownDocument(fetched.body)) {
            // The host doesn't know the id (the documents weren't registered with it): send the text once instead, as automatic
            // persisted queries do. A development host runs it; elsewhere the host refuses ad-hoc documents, and that is the error.
            const retry = new URLSearchParams();
            for (const key of Object.keys(params).sort())
                if (key !== "id")
                    retry.append(key, params[key]);
            retry.append("query", resolved.query);
            const retryUrl = `${endpoint}?${retry.toString()}`;
            const method = retryUrl.length > config.batchGetLimit ? "POST" : "GET";
            if (deadline !== null && Date.now() >= deadline)
                throw deadlineError(method, retryUrl);
            fetched =
                retryUrl.length > config.batchGetLimit
                    ? await send(config, inFlight, endpoint, JSON.stringify({ query: resolved.query, operationName: resolved.operationName, variables }), token, options?.signal, deadline, GRAPHQL_ACCEPT, scope.stega, scope.hints, visitorOf(options))
                    : await send(config, inFlight, retryUrl, undefined, token, options?.signal, deadline, GRAPHQL_ACCEPT, scope.stega, scope.hints, visitorOf(options));
            if (fetched.timedOut !== null)
                throw fetched.timedOut === "deadline" ? deadlineError(method, retryUrl) : timeoutError(method, retryUrl, config.timeoutMs, fetched.parseError);
        }
        if (scope.collector && fetched.tags.length > 0)
            scope.collector.add(fetched.tags);
        if (!fetched.ok || fetched.parseError !== null || typeof fetched.body !== "object" || fetched.body === null) {
            throw graphqlProblem(fetched.ok ? 200 : fetched.status, fetched.parseError !== null ? null : fetched.body, fetched.tags);
        }
        const response = fetched.body;
        if (response.data === undefined || response.data === null) {
            // Nothing ran (application/json answers that with 200 too).
            throw graphqlProblem(fetched.status === 200 ? 400 : fetched.status, response, fetched.tags);
        }
        // A restricted read (a page the visitor isn't admitted to) throws, as REST's does, so a front end can ask them to sign in.
        const restricted = response.errors?.find((e) => e.extensions?.code === "restricted");
        if (restricted !== undefined)
            throw graphqlProblem(fetched.status, { errors: [restricted] }, fetched.tags);
        return { data: response.data, errors: response.errors ?? [], cacheTags: fetched.tags };
    }
    async function* pages(query, options) {
        let current = query;
        for (;;) {
            const page = await run(current, options);
            yield page;
            if (page.next === null)
                return;
            current = { ...current, args: { ...current.args, cursor: page.next } };
        }
    }
    const client = {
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
            return tree(options);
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
            return makeClient(config, inFlight, { ...scope, collector }, sitesKept);
        },
        withToken(token) {
            return makeClient(config, inFlight, { ...scope, token: token ?? null }, sitesKept);
        },
        withStega(on) {
            return makeClient(config, inFlight, { ...scope, stega: on }, sitesKept);
        },
        withHints(on) {
            return makeClient(config, inFlight, { ...scope, hints: on }, sitesKept);
        },
        withVisitor(visitor) {
            return makeClient(config, inFlight, { ...scope, visitor: visitorScope(visitor) }, sitesKept);
        },
        withDeadline(deadline) {
            if (deadline !== null && !Number.isFinite(deadline)) {
                throw new TypeError(`withDeadline needs a time in milliseconds (Date.now() + ms), or null; it is ${String(deadline)}.`);
            }
            // 0 means no limit, as every deadlineMs option does; a far-off deadline is capped for the timer.
            const capped = deadline === null || deadline === 0 ? null : Math.min(deadline, Date.now() + MAX_TIMER_MS);
            return makeClient(config, inFlight, { ...scope, deadline: capped }, sitesKept);
        },
        siteId: config.site,
        baseUrl: config.baseUrl,
        schemaHash: config.schema?.hash ?? null,
        forSite(site) {
            if (typeof site !== "string" || site.length === 0)
                throw new TypeError("forSite needs a site id.");
            if (config.schema !== undefined && !Object.hasOwn(config.schema.sites, site)) {
                throw new TypeError(`No site '${site}' in the schema: its sites are ${Object.keys(config.schema.sites).join(", ")}.`);
            }
            if (site === config.site)
                return client;
            return makeClient({ ...config, site }, inFlight, scope, sitesKept);
        },
    };
    return client;
}
/** Whether a GraphQL error response says the trusted document's id isn't registered. */
function isUnknownDocument(body) {
    const errors = typeof body === "object" && body !== null ? body.errors : undefined;
    return Array.isArray(errors) && errors[0]?.extensions?.reason === "trustedDocument";
}
/** What `graphql` accepts: GraphQL over HTTP's media type, then plain JSON. */
const GRAPHQL_ACCEPT = "application/graphql-response+json, application/json;q=0.9";
/**
 * Waits for `promise` until `deadline` (epoch ms), then fails with `late()`; the promise itself goes on, so a shared
 * read keeps serving others. `giveUp` runs when the deadline is what ends the wait: it may return a value to answer
 * with instead (the last good `site()` answer), and does whatever else giving up means (stopping new callers joining
 * that shared read or kept answer).
 */
function beforeDeadline(promise, deadline, late, giveUp) {
    if (deadline === null)
        return promise;
    const left = Math.min(deadline - Date.now(), MAX_TIMER_MS);
    if (left <= 0) {
        const fallback = giveUp?.();
        if (fallback !== null && fallback !== undefined)
            return Promise.resolve(fallback.value);
        void promise.catch(() => { });
        return Promise.reject(late());
    }
    return new Promise((resolve, reject) => {
        const timer = setTimeout(() => {
            const fallback = giveUp?.();
            if (fallback !== null && fallback !== undefined)
                resolve(fallback.value);
            else
                reject(late());
        }, left);
        promise.then((value) => {
            clearTimeout(timer);
            resolve(value);
        }, (error) => {
            clearTimeout(timer);
            // The deadline ran out as the shared read failed: this caller's reason is the deadline, not the read's.
            reject(Date.now() >= deadline ? late() : error);
        });
    });
}
/** The error of a read whose total time ran out: a DeadlineError (code `unavailable`, reason `deadline`, status 0). */
function deadlineError(method, url, cause) {
    return new DeadlineError({
        title: "The Aronia host didn't answer before the deadline",
        status: 0,
        code: "unavailable",
        reason: "deadline",
        detail: `The read ran out of time: ${method} ${url}`,
        hint: "Check that the host is running and that ARONIA_URL points at it, or raise the page's time limit.",
        fix: null,
        errors: [],
    }, cause === undefined ? undefined : { cause });
}
/** The error of an attempt that got no answer within `timeoutMs`: code `unavailable`, reason `timeout`, status 0. */
function timeoutError(method, url, timeoutMs, cause) {
    return new AroniaError({
        title: "The Aronia host didn't answer in time",
        status: 0,
        code: "unavailable",
        reason: "timeout",
        detail: `No response within ${timeoutMs} ms: ${method} ${url}`,
        hint: "Check that the host is running and that ARONIA_URL points at it.",
        fix: null,
        errors: [],
    }, cause === undefined ? undefined : { cause });
}
/** The error of a request the host didn't answer at all (refused, dropped): code `unavailable`, reason `unreachable`, status 0. */
function unreachableError(method, url, cause) {
    return new AroniaError({
        title: "Can't reach the Aronia host",
        status: 0,
        code: "unavailable",
        reason: "unreachable",
        detail: `The request failed: ${method} ${url}`,
        hint: "Check that the host is running and that ARONIA_URL points at it.",
        fix: null,
        errors: [],
    }, { cause });
}
async function send(config, inFlight, url, body, token, signal, deadline, accept = "application/json", stega = false, hints = false, visitor = null, onShared) {
    // Identical GETs in flight at the same time share one request. A caller's own signal opts out, so aborting one
    // caller never fails another; a POST is never shared.
    if (signal || body !== undefined) {
        return read(config, await fetchWithRetries(config, url, body, token, signal, deadline, accept, stega, hints, visitor));
    }
    const key = `${token ?? ""} ${stega ? "stega " : ""}${hints ? "hints " : ""}${visitor === null ? "" : `visitor:${visitor} `}${url}`;
    let shared = inFlight.get(key);
    if (!shared) {
        // A shared read is not bounded by one caller's deadline: they stop waiting for it, it goes on for the others.
        const mine = fetchWithRetries(config, url, undefined, token, undefined, null, accept, stega, hints, visitor)
            .then((attempt) => read(config, attempt))
            .finally(() => {
            if (inFlight.get(key) === mine)
                inFlight.delete(key);
        });
        inFlight.set(key, mine);
        shared = mine;
    }
    // A caller that gives up at its limit takes the shared read away from new callers; those already waiting keep it.
    const joined = shared;
    const leave = () => {
        if (inFlight.get(key) === joined)
            inFlight.delete(key);
    };
    onShared?.(leave);
    return beforeDeadline(joined, deadline, () => deadlineError("GET", url), () => {
        leave();
        return null;
    });
}
/** Reads a response's cache tags (header and `meta.cacheTags` in the body) and its JSON body, within the attempt's time. */
async function read(config, attempt) {
    const { response, timeout, deadline } = attempt;
    const tags = new Set();
    for (const tag of (response.headers.get(config.cacheTagHeader) ?? "").split(/[,\s]+/)) {
        if (tag.length > 0)
            tags.add(tag);
    }
    let body = null;
    let parseError = null;
    let timedOut = null;
    try {
        body = await beforeAbort(response.json(), timeout);
    }
    catch (error) {
        parseError = error;
        if (timeout.aborted)
            timedOut = deadline !== null && Date.now() >= deadline ? "deadline" : "timeout";
    }
    // REST carries them in meta.cacheTags, GraphQL in extensions.cacheTags.
    for (const holder of ["meta", "extensions"]) {
        const inner = typeof body === "object" && body !== null ? body[holder] : undefined;
        if (Array.isArray(inner?.cacheTags)) {
            for (const tag of inner.cacheTags)
                if (typeof tag === "string")
                    tags.add(tag);
        }
    }
    return { status: response.status, ok: response.ok, tags: [...tags], body, parseError, timedOut };
}
/** The body read, stopped when the attempt's signal aborts (some fetch implementations don't reject the body themselves). */
function beforeAbort(promise, signal) {
    if (signal.aborted)
        return Promise.reject(signal.reason ?? new Error("The read timed out."));
    return new Promise((resolve, reject) => {
        const onAbort = () => reject(signal.reason ?? new Error("The read timed out."));
        signal.addEventListener("abort", onAbort, { once: true });
        promise.then((value) => {
            signal.removeEventListener("abort", onAbort);
            resolve(value);
        }, (error) => {
            signal.removeEventListener("abort", onAbort);
            reject(error);
        });
    });
}
/** Waits between attempts, at most until `deadline`: past it the read fails with the deadline's error. */
async function delay(attempt, deadline, method, url) {
    const ms = 100 * 2 ** attempt;
    const left = deadline === null ? Number.POSITIVE_INFINITY : deadline - Date.now();
    if (left <= 0)
        throw deadlineError(method, url);
    await new Promise((resolve) => setTimeout(resolve, Math.min(ms, left)));
    if (deadline !== null && Date.now() >= deadline)
        throw deadlineError(method, url);
}
async function fetchWithRetries(config, url, body, token, signal, deadline, accept = "application/json", stega = false, hints = false, visitor = null) {
    // By lowercase name, so what the client sets takes the place of a configured header instead of joining it.
    const headers = { accept };
    for (const [name, value] of Object.entries(config.headers))
        headers[name.toLowerCase()] = value;
    if (token)
        headers["authorization"] = `Bearer ${token}`;
    // Only a preview token's read is marked; the header means nothing without one, so it goes only with a token.
    if (stega && token)
        headers["aronia-stega"] = "1";
    if (hints && token)
        headers["aronia-hints"] = "1";
    // A visitor's groups narrow a read token's; without a token the header means nothing, so it goes only with one, given
    // as the token or as a configured `Authorization` header.
    if (visitor !== null && headers["authorization"])
        headers["aronia-visitor-groups"] = visitor;
    if (body !== undefined)
        headers["content-type"] = "application/json";
    const method = body === undefined ? "GET" : "POST";
    // Only GETs are retried.
    const retries = body === undefined ? config.retries : 0;
    for (let attempt = 0;; attempt++) {
        if (deadline !== null && Date.now() >= deadline)
            throw deadlineError(method, url);
        const remaining = deadline === null ? Number.POSITIVE_INFINITY : deadline - Date.now();
        const boundedByDeadline = remaining <= config.timeoutMs;
        const waitMs = Math.max(1, Math.min(config.timeoutMs, remaining));
        const timeout = AbortSignal.timeout(waitMs);
        const combined = signal ? AbortSignal.any([signal, timeout]) : timeout;
        let response;
        try {
            // Some fetch implementations ignore the signal while connecting: the attempt's timeout still ends the wait.
            response = await beforeAbort(config.fetch(url, body === undefined ? { method, headers, signal: combined } : { method, headers, body, signal: combined }), timeout);
        }
        catch (error) {
            if (signal?.aborted)
                throw error;
            // A timeout isn't retried: the host isn't answering, and the read's deadline bounds the wait.
            if (timeout.aborted) {
                if (boundedByDeadline || (deadline !== null && Date.now() >= deadline))
                    throw deadlineError(method, url, error);
                throw timeoutError(method, url, waitMs, error);
            }
            if (deadline !== null && Date.now() >= deadline)
                throw deadlineError(method, url, error);
            if (attempt >= retries)
                throw unreachableError(method, url, error);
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
//# sourceMappingURL=client.js.map