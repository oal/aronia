// The content layer loader (docs/spec/07-frontend.md#per-framework): a static build's pages from the Query API, read
// whole from `routes` on the first build and kept current from the change feed (`GET /feed?since=`) on the next ones.

import { createHash } from "node:crypto";
import type { Loader, LoaderContext } from "astro/loaders";
import { z } from "astro/zod";
import { canonicalJson, isAroniaError, isRestrictedError, type PageKeyOf, type Select, type FeedItem, type AroniaClient, type SchemaShape } from "@aronia-cms/client";
import type { ResolvedPage } from "./page.js";

/** One page of the collection: a canonical route and what resolving it gives (the page a template renders). */
export interface AroniaPage<S extends SchemaShape, X = undefined> {
  /** The route's path, as `getStaticPaths` wants it (`/` for the front page). */
  path: string;
  locale: string;
  /** The entry's id. */
  id: string;
  type: S["pageTypes"];
  page: ResolvedPage<S, X>;
}

export interface AroniaLoaderOptions<S extends SchemaShape, X extends Select<S, PageKeyOf<S>> | undefined = undefined> {
  /** The Query API client (`createClient<Schema>(…)`), with a read token for a private site. */
  client: AroniaClient<S>;
  /** The site. Default the client's default site. */
  site?: keyof S["sites"] & string;
  /** Only these page types. Default every page type. */
  types?: readonly S["pageTypes"][];
  /** Only this locale. Default every locale. */
  locale?: string;
  /**
   * What each page is resolved with, like `resolvePage`'s `select`: the store holds what `resolve` returns for it.
   * Give templates the same select (`defineTemplates<Schema, typeof pageSelect>()`), or they get fewer fields than
   * `resolvePage` gives them on demand. Needs the generated `schema` on the client. Changing it reads every route again.
   */
  select?: X;
  /** How many pages are resolved at a time. Default 8. */
  concurrency?: number;
}

/** The store's id of a page: the entry and the locale (a page keeps its id when it moves). */
export function pageKey(id: string, locale: string): string {
  return `${id}:${locale}`;
}

/** Runs `work` over `items`, at most `limit` at a time. */
async function inParallel<T>(items: readonly T[], limit: number, work: (item: T) => Promise<void>): Promise<void> {
  let next = 0;
  const lanes = Array.from({ length: Math.min(limit, items.length) }, async () => {
    while (next < items.length) {
      const item = items[next++]!;
      await work(item);
    }
  });
  await Promise.all(lanes);
}

/**
 * The Aronia content layer loader. In `src/content.config.ts`:
 *
 * ```ts
 * import { defineCollection } from "astro:content";
 * import { aroniaLoader } from "@aronia-cms/astro/loader";
 * export const collections = { pages: defineCollection({ loader: aroniaLoader({ client: cms }) }) };
 * ```
 *
 * Each entry is a page (`pageKey(id, locale)`): its path, locale, id, type and the resolved page, typed by the generated
 * schema. The first load reads every canonical route (`routes`) and resolves each; it notes where the change feed ends
 * first, so the next load (Astro keeps the store and the loader's meta between builds) reads only the feed since then:
 * a page taken down (`remove`) goes, a page published or changed (`upsert`) is resolved again where it is now, and the
 * pages that show an entry the feed names (a reference's title, say) are resolved again too. Each page is resolved with
 * the option's `select` (like `resolvePage`'s), and the store's fingerprint (the select, types, locale and schema hash)
 * makes a change to any of them read every route again. A cursor the host no longer knows (a database reset) starts over
 * with a full load.
 */
export function aroniaLoader<S extends SchemaShape, const X extends Select<S, PageKeyOf<S>> | undefined = undefined>(
  options: AroniaLoaderOptions<S, X>,
): Loader & { schema: z.ZodType<AroniaPage<S, X>> } {
  // A static page has no visitor: it reads what a visitor who isn't signed in reads, whatever groups the token holds.
  const client = options.client.withVisitor(null);
  const concurrency = Math.max(1, options.concurrency ?? 8);
  const wanted = (type: string, locale: string) =>
    (options.types === undefined || (options.types as readonly string[]).includes(type)) && (options.locale === undefined || options.locale === locale);
  const siteOption = options.site !== undefined ? { site: options.site } : {};
  // What the stored pages were resolved with: a change means the store holds the wrong shape of every page.
  const fingerprint = createHash("sha256").update(canonicalJson({
    select: options.select ?? null,
    types: options.types ?? null,
    locale: options.locale ?? null,
    schema: client.schemaHash,
  })).digest("hex");

  /**
   * Reads the feed from `since` to its end; the items and the cursor after them. A response names at most `limit`
   * entries, so one change naming many pages (a parent's slug, a moved mount) comes over several responses.
   */
  async function drain(since: string | undefined): Promise<{ items: FeedItem[]; next: string | undefined }> {
    const items: FeedItem[] = [];
    let cursor = since;
    for (;;) {
      const feed = await client.feed({ ...siteOption, ...(cursor !== undefined ? { since: cursor } : {}), limit: 500 });
      items.push(...feed.items);
      cursor = feed.next;
      if (!feed.more) return { items, next: cursor };
    }
  }

  /**
   * Resolves a path in a locale into a page of the collection, or null when nothing (or another entry) is published
   * there. The locale goes along: a site with a host per locale has the same paths in every locale.
   */
  /** Pages left out of this load because they are members-only (`restricted`); reported in the build output. */
  let restricted: string[] = [];

  async function page(path: string, locale: string, expected?: string): Promise<AroniaPage<S, X> | null> {
    try {
      const result = await client.resolve(path, {
        ...siteOption,
        locale,
        ...(options.select === undefined ? {} : { select: options.select }),
      } as Parameters<typeof client.resolve>[1]);
      if (result.kind !== "entry") return null;
      const resolved = result as unknown as ResolvedPage<S, X>;
      const entry = resolved.entry;
      if (expected !== undefined && entry.id !== expected) return null;
      return { path: entry.sys.url ?? path, locale: entry.locale, id: entry.id, type: entry.type as S["pageTypes"], page: resolved };
    } catch (error) {
      if (isAroniaError(error, "not_found")) return null;
      // A members-only page (M20): a static build has no visitor, so it leaves the page out (and says so).
      if (isRestrictedError(error)) {
        restricted.push(`${locale}:${path}`);
        return null;
      }
      throw error;
    }
  }

  function keep(context: LoaderContext, data: AroniaPage<S, X>): void {
    const id = pageKey(data.id, data.locale);
    const json = data as unknown as Record<string, unknown>;
    context.store.set({ id, data: json, digest: context.generateDigest(json) });
  }

  async function full(context: LoaderContext, metaKey: string, fingerprintKey: string): Promise<void> {
    // Where the feed ends now: what changes while the routes are read comes again next time (applying it twice is
    // harmless). The host may be older and not know `latest`: it falls back to draining the feed from the start.
    let next: string | undefined;
    try {
      ({ next } = await drain("latest"));
    } catch (error) {
      if (!isAroniaError(error, "usage") || error.reason !== "badInput") throw error;
      ({ next } = await drain(undefined));
    }
    const routes: { path: string; id: string; locale: string; type: string }[] = [];
    for await (const list of client.pages(client.q.routes(siteOption))) {
      routes.push(...list.items.filter((r) => wanted(r.type, r.locale)));
    }
    const seen = new Set<string>();
    await inParallel(routes, concurrency, async (route) => {
      const data = await page(route.path, route.locale, route.id);
      if (data && wanted(data.type, data.locale)) {
        keep(context, data);
        seen.add(pageKey(data.id, data.locale));
      }
    });
    for (const key of context.store.keys()) {
      if (!seen.has(key)) context.store.delete(key);
    }
    if (next !== undefined) context.meta.set(metaKey, next);
    context.meta.set(fingerprintKey, fingerprint);
    context.logger.info(`${seen.size} pages from ${routes.length} routes`);
    reportRestricted(context);
  }

  function reportRestricted(context: LoaderContext): void {
    if (restricted.length > 0) {
      context.logger.info(`${restricted.length} members-only pages left out: ${restricted.sort().join(", ")}`);
    }
    restricted = [];
  }

  /** Where an entry's page is now in a locale: its URL, or null when it has none (not live there, or gone). */
  async function whereNow(id: string, locale: string): Promise<string | null> {
    try {
      const entry = await client.entry(id, { ...siteOption, locale });
      return (entry as { sys: { url: string | null } }).sys.url;
    } catch (error) {
      if (isAroniaError(error, "not_found")) return null;
      if (isRestrictedError(error)) {
        restricted.push(`${locale}:${id}`);
        return null;
      }
      throw error;
    }
  }

  async function incremental(context: LoaderContext, metaKey: string, since: string): Promise<void> {
    const { items, next } = await drain(since);
    // The last word on each entry and locale; an upsert is resolved again where the entry is now.
    const latest = new Map<string, FeedItem>();
    for (const item of items) latest.set(pageKey(item.id, item.locale), item);
    const changed = new Set(items.map((i) => i.id));
    const again = new Map<string, { id: string; locale: string }>();
    for (const [key, item] of latest) {
      if (item.kind === "remove" || !wanted(item.type, item.locale)) context.store.delete(key);
      else again.set(key, { id: item.id, locale: item.locale });
    }
    // Pages that show a changed entry (a reference's stub, a link's title): resolved again too. A stored path may be
    // stale (a parent's slug changed), so every page is looked up by its id, never by the path it had.
    for (const [key, stored] of context.store.entries()) {
      if (again.has(key)) continue;
      const data = stored.data as unknown as AroniaPage<S, X>;
      const shown = JSON.stringify(data.page);
      if ([...changed].some((id) => id !== data.id && shown.includes(`"${id}"`))) again.set(key, { id: data.id, locale: data.locale });
    }
    await inParallel([...again], concurrency, async ([key, target]) => {
      const path = await whereNow(target.id, target.locale);
      if (path === null) {
        context.store.delete(key);
        return;
      }
      const data = await page(path, target.locale, target.id);
      if (data && wanted(data.type, data.locale)) keep(context, data);
      else if (data) context.store.delete(key);
      // Nothing of the entry at its URL a moment later (it moved again meanwhile): it still exists, so its stored page
      // stays, and the feed names the move on the next load.
    });
    if (next !== undefined) context.meta.set(metaKey, next);
    context.logger.info(`${items.length} changes from the feed, ${again.size} pages resolved again`);
    reportRestricted(context);
  }

  return {
    name: "@aronia-cms/astro",
    schema: z.custom<AroniaPage<S, X>>((value) => typeof value === "object" && value !== null && "page" in value),
    load: async (context) => {
      const scope = options.site ?? "default";
      const metaKey = `feed:${scope}`;
      const fingerprintKey = `fingerprint:${scope}`;
      const since = context.meta.get(metaKey);
      if (since === undefined) {
        await full(context, metaKey, fingerprintKey);
        return;
      }
      const stored = context.meta.get(fingerprintKey);
      if (stored === undefined) {
        context.logger.info("The page store has no loader fingerprint (written by an older version); reading every route again.");
        context.meta.delete(metaKey);
        await full(context, metaKey, fingerprintKey);
        return;
      }
      if (stored !== fingerprint) {
        context.logger.info("The loader's select, types, locale or schema changed; reading every route again.");
        context.meta.delete(metaKey);
        await full(context, metaKey, fingerprintKey);
        return;
      }
      try {
        await incremental(context, metaKey, since);
      } catch (error) {
        // The host doesn't know the cursor (its database was reset or replaced): read everything again.
        if (!isAroniaError(error, "usage")) throw error;
        context.logger.warn(`The feed refused the stored cursor (${error.message}); reading every route again.`);
        context.meta.delete(metaKey);
        await full(context, metaKey, fingerprintKey);
      }
    },
  };
}
