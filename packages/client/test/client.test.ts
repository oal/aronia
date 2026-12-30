import { describe, expect, expectTypeOf, it, vi } from "vitest";
import {
  buildUrl,
  createClient,
  createTagCollector,
  isAroniaError,
  AroniaError,
  type AroniaClient,
  type BatchProblem,
  type BatchResult,
  type Entry,
  type EntryList,
  type EntryStub,
  type IsoDate,
  type LocaleOf,
  type PublishedSys,
  type Query,
  type RefStub,
  type ResolveResult,
  type ResolveResultOf,
  type ResolvedEntry,
  type ResolvedRoute,
  type SchemaShape,
  type SearchSnippet,
  snippetParts,
  toBatchEntry,
} from "../src/index.js";
import { SITE_CACHE_MAX_ENTRIES, SITE_CACHE_MS, SITE_STALE_MS } from "../src/client.js";

// A schema in the shape aronia codegen writes.
type Article = Entry<
  "article",
  { slug: string; heading: string; summary: string | null; publishedOn: IsoDate; author: RefStub<"author"> | null; tags: RefStub<"tag">[] },
  "en"
>;
type Author = Entry<"author", { name: string }, "en">;
type Tag = Entry<"tag", { label: string }, "en">;
interface Schema {
  types: { article: Article; author: Author; tag: Tag };
  pageTypes: "article";
  sites: { main: { locales: "en" } };
  filters: { article: { publishedOn: "date"; tags: "refs"; author: "ref" }; author: {}; tag: {} };
  sorts: { article: "publishedOn"; author: never; tag: never };
  singletons: {};
  presets: never;
}
const schema = { hash: "sha256:abc", sites: { main: { locales: ["en"], defaultLocale: "en" } } } as const;

const resolved = {
  kind: "entry",
  entry: {
    id: "0195",
    type: "article",
    locale: "en",
    sys: { site: "main", version: "0196", status: "published", title: "Hello", url: "/hello" },
    fields: { slug: "hello", heading: "Hello", summary: null, publishedOn: "2027-03-01" },
  },
  route: { site: "main", locale: "en", path: "/hello" },
  breadcrumbs: [{ id: "0194", type: "article", sys: { title: "Home", url: "/" } }],
};

interface Call {
  url: string;
  headers: Record<string, string>;
}

function fakeFetch(responses: (() => Response | Promise<Response>)[]) {
  const calls: Call[] = [];
  const impl = (async (input: RequestInfo | URL, init?: RequestInit) => {
    calls.push({ url: String(input), headers: (init?.headers ?? {}) as Record<string, string> });
    const next = responses[Math.min(calls.length - 1, responses.length - 1)];
    if (!next) throw new Error("no response");
    return next();
  }) as typeof fetch;
  return { impl, calls };
}

const json = (body: object, init: ResponseInit = {}) =>
  new Response(JSON.stringify(body), { status: 200, headers: { "content-type": "application/json" }, ...init });

describe("entries", () => {
  it("sends a listing with where in bracket syntax and returns typed items", async () => {
    const list = { items: [resolved.entry], next: "c1", meta: { cacheTags: ["l:main:article:en"] } };
    const { impl, calls } = fakeFetch([() => json(list, { headers: { "content-type": "application/json", "cache-tag": "l:main:article:en" } })]);
    const tags = createTagCollector();
    const cms = createClient<Schema>({ baseUrl: "http://cms.example.com", schema, fetch: impl }).withTags(tags);

    const result = await cms.entries("article", {
      locale: "en",
      where: { publishedOn: { gte: "2027-01-01" }, or: [{ tags: { contains: "t1" } }, { author: "a1" }] },
      sort: ["-publishedOn"],
      limit: 3,
    });

    const url = new URL(calls[0]!.url);
    expect(url.pathname).toBe("/api/query/v1/entries");
    expect(url.searchParams.get("where[publishedOn][gte]")).toBe("2027-01-01");
    expect(url.searchParams.get("where[or][0][tags][contains]")).toBe("t1");
    expect(url.searchParams.get("where[or][1][author]")).toBe("a1");
    expect(url.searchParams.get("sort")).toBe("-publishedOn");
    expect(url.searchParams.get("limit")).toBe("3");
    expect(url.searchParams.get("type")).toBe("article");
    expect(url.searchParams.get("site")).toBe("main");
    expectTypeOf(result.items[0]!).toEqualTypeOf<Article>();
    expect(result.next).toBe("c1");
    expect(tags.tags).toContain("l:main:article:en");
  });
});

describe("search", () => {
  it("asks for snippets and returns them typed on each item", async () => {
    const snippet: SearchSnippet = { text: "Hello there, hello", matches: [{ start: 0, end: 5 }, { start: 13, end: 18 }] };
    const list = { items: [{ ...resolved.entry, meta: { snippet } }], next: null, meta: { cacheTags: [] } };
    const { impl, calls } = fakeFetch([() => json(list)]);
    const cms = createClient<Schema>({ baseUrl: "http://cms.example.com", schema, fetch: impl });

    const result = await cms.search("hello", { type: "article", snippet: true, prefix: true, where: { publishedOn: { gte: "2027-01-01" } } });

    const url = new URL(calls[0]!.url);
    expect(url.pathname).toBe("/api/query/v1/search");
    expect(url.searchParams.get("snippet")).toBe("true");
    expect(url.searchParams.get("prefix")).toBe("true");
    expect(url.searchParams.get("where[publishedOn][gte]")).toBe("2027-01-01");
    expectTypeOf(result.items[0]!.meta).toEqualTypeOf<{ snippet: SearchSnippet | null } | undefined>();
    expect(snippetParts(result.items[0]!.meta!.snippet!)).toEqual([
      { text: "Hello", match: true },
      { text: " there, ", match: false },
      { text: "hello", match: true },
    ]);
    expect(snippetParts({ text: "abc", matches: [{ start: 2, end: 9 }] })).toEqual([{ text: "abc", match: false }]);
  });
});

describe("resolve", () => {
  it("sends the path to the site's resolve endpoint and returns the typed result", async () => {
    const { impl, calls } = fakeFetch([() => json(resolved)]);
    const cms = createClient<Schema>({ baseUrl: "http://cms.example.com/", schema, fetch: impl, token: "arr_x" });

    const result = await cms.resolve("/hello");

    expect(calls[0]!.url).toBe("http://cms.example.com/api/query/v1/sites/main/resolve?path=%2Fhello");
    expect(calls[0]!.headers["authorization"]).toBe("Bearer arr_x");
    expect(result.kind).toBe("entry");
    expectTypeOf(result).toEqualTypeOf<ResolveResult<Schema>>();
    if (result.kind === "entry") {
      // Only page types come back from resolve, and they narrow on `type`.
      expectTypeOf(result.entry).toEqualTypeOf<Article>();
      expectTypeOf(result.entry.fields.summary).toEqualTypeOf<string | null>();
      expect(result.entry.fields.heading).toBe("Hello");
    }
  });

  it("sends the locale the path is in (a site with a host per locale needs it)", async () => {
    const { impl, calls } = fakeFetch([() => json(resolved)]);
    const cms = createClient<Schema>({ baseUrl: "http://cms.example.com/", schema, fetch: impl });
    await cms.resolve("/", { locale: "en" });
    expect(calls[0]!.url).toBe("http://cms.example.com/api/query/v1/sites/main/resolve?locale=en&path=%2F");
  });

  it("resolves a full URL by its host, typed like resolve, and batches it", async () => {
    const { impl, calls } = fakeFetch([() => json(resolved)]);
    const cms = createClient<Schema>({ baseUrl: "http://cms.example.com", schema, fetch: impl });

    const result = await cms.resolveUrl("https://www.example.com/hello?utm=x");

    expect(calls[0]!.url).toBe("http://cms.example.com/api/query/v1/resolve?url=https%3A%2F%2Fwww.example.com%2Fhello%3Futm%3Dx");
    expectTypeOf(result).toEqualTypeOf<ResolveResult<Schema>>();
    expect(result.kind).toBe("entry");
    expect(cms.q.resolveUrl("https://example.com/")).toEqual({ kind: "resolveUrl", args: { url: "https://example.com/" } });
    expect(toBatchEntry(cms.q.resolveUrl("https://example.com/"))).toEqual({ resolveUrl: { url: "https://example.com/" } });
  });

  it("reads a site and the sites, and never batches them", async () => {
    const site = { id: "main", locales: ["en", "nb"], defaultLocale: "en", urlStrategy: "localePrefixExceptDefault", origin: "https://www.example.com",
      origins: { en: "https://www.example.com", nb: "https://www.example.com" }, indexable: true };
    const { impl, calls } = fakeFetch([() => json(site), () => json({ items: [site], meta: { cacheTags: [] } })]);
    const cms = createClient<Schema>({ baseUrl: "http://cms.example.com", schema, fetch: impl });

    const one = await cms.site();
    expect(calls[0]!.url).toBe("http://cms.example.com/api/query/v1/sites/main");
    expect(one.origin).toBe("https://www.example.com");
    expectTypeOf(one.indexable).toEqualTypeOf<boolean>();
    const all = await cms.sites();
    expect(calls[1]!.url).toBe("http://cms.example.com/api/query/v1/sites");
    expect(all.items[0]!.id).toBe("main");
    expect(() => toBatchEntry(cms.q.site())).toThrow(/batch/);
    expect(() => toBatchEntry(cms.q.sites())).toThrow(/batch/);
  });

  it("answers site() from a kept sites() answer: one request, refreshed after the minute", async () => {
    interface TwoSites extends Omit<Schema, "sites"> {
      sites: { main: { locales: "en" }; docs: { locales: "en" } };
    }
    const twoSitesSchema = {
      hash: "sha256:abc",
      sites: { main: { locales: ["en"], defaultLocale: "en" }, docs: { locales: ["en"], defaultLocale: "en" } },
    } as const;
    const site = (id: string, origin = `https://${id}.example.com`) => ({ id, locales: ["en"], defaultLocale: "en", urlStrategy: "singleLocale", origin, origins: { en: origin }, indexable: true });
    const { impl, calls } = fakeFetch([
      () => json({ items: [site("main"), site("docs")], meta: { cacheTags: [] } }),
      () => json(site("docs")),
      () => json({ items: [site("main"), site("docs", "https://docs-new.example.com")], meta: { cacheTags: [] } }),
    ]);
    const cms = createClient<TwoSites>({ baseUrl: "http://cms.example.com", schema: twoSitesSchema, fetch: impl });
    expect(cms.siteId).toBeNull();
    let now = 1_000_000;
    const clock = vi.spyOn(Date, "now").mockImplementation(() => now);
    try {
      const all = await cms.sites();
      expect(calls).toHaveLength(1);
      const docs = await cms.forSite("docs").site();
      expect(calls).toHaveLength(1);
      expect(docs).toEqual(all.items[1]);
      expect((await cms.forSite("main").site()).origin).toBe("https://main.example.com");
      expect(calls).toHaveLength(1);
      now += 60_001;
      // The kept list has expired: site() does not answer from it.
      expect((await cms.forSite("docs").site()).origin).toBe("https://docs.example.com");
      expect(calls).toHaveLength(2);
      expect(calls[1]!.url).toBe("http://cms.example.com/api/query/v1/sites/docs");
      await cms.sites();
      expect(calls).toHaveLength(3);
      expect((await cms.forSite("docs").site()).origin).toBe("https://docs-new.example.com");
      expect(calls).toHaveLength(3);
    } finally {
      clock.mockRestore();
    }
  });

  it("waits for a sites() refresh in flight before answering site()", async () => {
    const site = (origin: string) => ({ id: "main", locales: ["en"], defaultLocale: "en", urlStrategy: "singleLocale", origin, origins: { en: origin }, indexable: true });
    let release!: (response: Response) => void;
    const held = new Promise<Response>((resolve) => {
      release = resolve;
    });
    const { impl, calls } = fakeFetch([
      () => json({ items: [site("https://old.example.com")], meta: { cacheTags: [] } }),
      () => held,
    ]);
    const cms = createClient<Schema>({ baseUrl: "http://cms.example.com", schema, fetch: impl, retries: 0 });
    let now = 1_000_000;
    const clock = vi.spyOn(Date, "now").mockImplementation(() => now);
    try {
      await cms.sites();
      now += 60_001;
      const refresh = cms.sites();
      const sitePromise = cms.site();
      release(json({ items: [site("https://new.example.com")], meta: { cacheTags: [] } }));
      await refresh;
      expect((await sitePromise).origin).toBe("https://new.example.com");
      expect(calls).toHaveLength(2);
    } finally {
      clock.mockRestore();
    }
  });

  it("falls back to /sites/{site} when a sites() refresh in flight is refused with a 403", async () => {
    const site = (origin: string) => ({ id: "main", locales: ["en"], defaultLocale: "en", urlStrategy: "singleLocale", origin, origins: { en: origin }, indexable: true });
    let release!: (response: Response) => void;
    const held = new Promise<Response>((resolve) => {
      release = resolve;
    });
    const { impl, calls } = fakeFetch([
      () => json({ items: [site("https://old.example.com")], meta: { cacheTags: [] } }),
      () => held,
      () => json(site("https://direct.example.com")),
    ]);
    const cms = createClient<Schema>({ baseUrl: "http://cms.example.com", schema, fetch: impl, retries: 0 });
    let now = 1_000_000;
    const clock = vi.spyOn(Date, "now").mockImplementation(() => now);
    try {
      await cms.sites();
      now += 60_001;
      const refresh = cms.sites();
      const sitePromise = cms.site();
      release(
        json(
          { title: "Refused", status: 403, code: "refused", reason: "missingPermission", detail: null, hint: null, fix: null, errors: [] },
          { status: 403, headers: { "content-type": "application/problem+json" } },
        ),
      );
      await expect(refresh).rejects.toBeInstanceOf(AroniaError);
      expect((await sitePromise).origin).toBe("https://direct.example.com");
      expect(calls).toHaveLength(3);
      expect(calls[1]!.url).toBe("http://cms.example.com/api/query/v1/sites");
      expect(calls[2]!.url).toBe("http://cms.example.com/api/query/v1/sites/main");
    } finally {
      clock.mockRestore();
    }
  });

  it("falls back to /sites/{site} when the kept sites() holds no such site or failed, and keeps another token's list apart", async () => {
    const site = (id: string, origin: string) => ({ id, locales: ["en"], defaultLocale: "en", urlStrategy: "singleLocale", origin, origins: { en: origin }, indexable: true });
    const main = site("main", "https://main.example.com");
    const docs = site("docs", "https://docs.example.com");
    const { impl, calls } = fakeFetch([() => json({ items: [docs], meta: { cacheTags: [] } }), () => json(main)]);
    const cms = createClient<Schema>({ baseUrl: "http://cms.example.com", schema, fetch: impl, retries: 0 });
    await cms.sites();
    expect(calls).toHaveLength(1);
    // The list doesn't hold main.
    expect((await cms.site()).origin).toBe("https://main.example.com");
    expect(calls).toHaveLength(2);
    expect(calls[1]!.url).toBe("http://cms.example.com/api/query/v1/sites/main");
    // Another token's list is another answer, even when the kept list holds the site asked for.
    const otherMain = site("main", "https://other.example.com");
    const other = fakeFetch([() => json({ items: [main], meta: { cacheTags: [] } }), () => json(otherMain)]);
    const cmsOther = createClient<Schema>({ baseUrl: "http://cms.example.com", schema, fetch: other.impl, retries: 0 });
    await cmsOther.sites();
    expect(other.calls).toHaveLength(1);
    expect((await cmsOther.withToken("arr_other").site()).origin).toBe("https://other.example.com");
    expect(other.calls).toHaveLength(2);
    expect(other.calls[1]!.url).toBe("http://cms.example.com/api/query/v1/sites/main");
    expect(other.calls[1]!.headers["authorization"] ?? other.calls[1]!.headers["Authorization"]).toBe("Bearer arr_other");
    expect((await cmsOther.site()).origin).toBe("https://main.example.com");
    expect(other.calls).toHaveLength(2);
    // A failed sites() is never kept, so site() still asks for the site itself.
    const failing = fakeFetch([
      () => json({ title: "Unavailable", status: 503, code: "internal", reason: "unavailable", detail: null, hint: null, fix: null, errors: [] }, { status: 503, headers: { "content-type": "application/problem+json" } }),
      () => json(main),
    ]);
    const cms2 = createClient<Schema>({ baseUrl: "http://cms.example.com", schema, fetch: failing.impl, retries: 0 });
    await expect(cms2.sites()).rejects.toBeInstanceOf(AroniaError);
    expect((await cms2.site()).origin).toBe("https://main.example.com");
    expect(failing.calls).toHaveLength(2);
    expect(failing.calls[1]!.url).toBe("http://cms.example.com/api/query/v1/sites/main");
  });

  it("types a batch's required, optional and conditionally spread entries", () => {
    type One = Query<{ id: string }, "singleton">;
    expectTypeOf<BatchResult<{ always: One }>["always"]>().toEqualTypeOf<{ id: string } | BatchProblem>();
    expectTypeOf<BatchResult<{ always: One; settings?: One }>["settings"]>().toEqualTypeOf<{ id: string } | BatchProblem | undefined>();
    const conditional = (main: boolean) => ({ always: null as unknown as One, ...(main ? { settings: null as unknown as One } : {}) });
    expectTypeOf<BatchResult<ReturnType<typeof conditional>>["settings"]>().toEqualTypeOf<{ id: string } | BatchProblem | undefined>();
  });

  it("keeps a site's answer for a minute per site and token, and never a failure", async () => {
    const site = { id: "main", locales: ["en"], defaultLocale: "en", urlStrategy: "singleLocale", origin: null, origins: {}, indexable: false, meta: { cacheTags: [] } };
    const failure = { title: "Unavailable", status: 503, code: "internal", reason: "unavailable", detail: null, hint: null, fix: null, errors: [] };
    const { impl, calls } = fakeFetch([
      () => json(failure, { status: 503, headers: { "content-type": "application/problem+json" } }),
      () => json(failure, { status: 503, headers: { "content-type": "application/problem+json" } }),
      () => json(site),
    ]);
    const cms = createClient<Schema>({ baseUrl: "http://cms.example.com", schema, fetch: impl, retries: 0 });
    let now = 1_000_000;
    const clock = vi.spyOn(Date, "now").mockImplementation(() => now);
    try {
      await expect(cms.site()).rejects.toBeInstanceOf(AroniaError);
      await expect(cms.site()).rejects.toBeInstanceOf(AroniaError);
      expect(calls.length).toBe(2);
      expect((await cms.site()).id).toBe("main");
      // Kept: the same client, and those made from it with the same token, read it once.
      await cms.site();
      await cms.withTags(createTagCollector()).site();
      expect(calls.length).toBe(3);
      // Another token is another answer.
      await cms.withToken("arr_other").site();
      expect(calls.length).toBe(4);
      expect(calls[3]!.headers["authorization"] ?? calls[3]!.headers["Authorization"]).toBe("Bearer arr_other");
      now += 60_001;
      await cms.site();
      expect(calls.length).toBe(5);
    } finally {
      clock.mockRestore();
    }
  });

  it("bounds kept site answers and keeps recently used ones", async () => {
    const site = { id: "main", locales: ["en"], defaultLocale: "en", urlStrategy: "singleLocale", origin: null, origins: {}, indexable: false, meta: { cacheTags: [] } };
    const { impl, calls } = fakeFetch([() => json(site)]);
    const cms = createClient<Schema>({ baseUrl: "http://cms.example.com", schema, fetch: impl, retries: 0 });
    let now = 1_000_000;
    const clock = vi.spyOn(Date, "now").mockImplementation(() => now);
    try {
      // Fill the cache with one answer per token.
      for (let i = 0; i < SITE_CACHE_MAX_ENTRIES; i++) {
        await cms.withToken(`tok_${i}`).site();
      }
      expect(calls.length).toBe(SITE_CACHE_MAX_ENTRIES);
      // Touching the oldest keeps it recently used.
      await cms.withToken("tok_0").site();
      expect(calls.length).toBe(SITE_CACHE_MAX_ENTRIES);
      // A new entry evicts the least recently used (tok_1), not the touched one.
      await cms.withToken("tok_new").site();
      expect(calls.length).toBe(SITE_CACHE_MAX_ENTRIES + 1);
      await cms.withToken("tok_0").site();
      expect(calls.length).toBe(SITE_CACHE_MAX_ENTRIES + 1);
      await cms.withToken("tok_1").site();
      expect(calls.length).toBe(SITE_CACHE_MAX_ENTRIES + 2);
      // Expired entries without a usable stale answer are pruned: after refreshing one and filling the cache
      // again, the refreshed one is still a hit (without pruning it would have been the first evicted).
      now += SITE_STALE_MS + SITE_CACHE_MS;
      await cms.withToken("tok_2").site();
      expect(calls.length).toBe(SITE_CACHE_MAX_ENTRIES + 3);
      const beforeRefill = calls.length;
      for (let i = 0; i < SITE_CACHE_MAX_ENTRIES - 1; i++) {
        await cms.withToken(`tok_next_${i}`).site();
      }
      expect(calls.length).toBe(beforeRefill + SITE_CACHE_MAX_ENTRIES - 1);
      await cms.withToken("tok_2").site();
      expect(calls.length).toBe(beforeRefill + SITE_CACHE_MAX_ENTRIES - 1);
    } finally {
      clock.mockRestore();
    }
  });

  it("falls back on the last site when a refresh fails for a passing reason, never on a 4xx or past a day", async () => {
    const site = { id: "main", locales: ["en"], defaultLocale: "en", urlStrategy: "singleLocale", origin: "https://www.example.com", origins: { en: "https://www.example.com" }, indexable: true, meta: { cacheTags: [] } };
    const problem = (status: number) => () =>
      json({ title: "Failed", status, code: status === 404 ? "not_found" : "internal", reason: null, detail: null, hint: null, fix: null, errors: [] }, { status, headers: { "content-type": "application/problem+json" } });
    const { impl, calls } = fakeFetch([() => json(site), problem(503), problem(503), problem(404), () => json(site), problem(503)]);
    const cms = createClient<Schema>({ baseUrl: "http://cms.example.com", schema, fetch: impl, retries: 0 });
    let now = 1_000_000;
    const clock = vi.spyOn(Date, "now").mockImplementation(() => now);
    try {
      expect((await cms.site()).origin).toBe("https://www.example.com");
      now += 60_001;
      // The refresh fails with a 503: the last answer stands, and the host is asked again only a minute later.
      expect((await cms.site()).origin).toBe("https://www.example.com");
      expect((await cms.site()).origin).toBe("https://www.example.com");
      expect(calls.length).toBe(2);
      now += 60_001;
      expect((await cms.site()).indexable).toBe(true);
      expect(calls.length).toBe(3);
      // A 404 isn't a blip: the site is gone, and nothing covers it.
      now += 60_001;
      await expect(cms.site()).rejects.toBeInstanceOf(AroniaError);
      // A good answer, then a failure more than a day later: too old to fall back on.
      await cms.site();
      now += 25 * 60 * 60_000;
      await expect(cms.site()).rejects.toBeInstanceOf(AroniaError);
      expect(calls.length).toBe(6);
    } finally {
      clock.mockRestore();
    }
  });

  it("throws a typed not_found error with the problem's details", async () => {
    const problem = { title: "Not found", status: 404, code: "not_found", reason: "route", detail: "Nothing is published at '/nope'.", hint: null, fix: null, errors: [], traceId: "00-1" };
    const { impl } = fakeFetch([() => json(problem, { status: 404, headers: { "content-type": "application/problem+json" } })]);
    const cms = createClient<Schema>({ baseUrl: "http://cms.example.com", schema, fetch: impl });

    const error = await cms.resolve("/nope").catch((e: unknown) => e);

    expect(isAroniaError(error, "not_found")).toBe(true);
    const e = error as AroniaError;
    expect(e.status).toBe(404);
    expect(e.reason).toBe("route");
    expect(e.message).toBe("Nothing is published at '/nope'.");
    expect(e.traceId).toBe("00-1");
  });

  it("keeps the problem's errors as fieldErrors, never as an errors array on the error itself", async () => {
    // Error reporters (Astro's dev overlay, for one) take an error with an array `errors` for an aggregate and report
    // its first item instead: undefined when it is empty (a 414 without a problem body), so the report itself failed.
    const placed = { pointer: "/fields/title", code: "required", message: "A title is required." };
    const problem = { type: "about:blank", title: "Invalid", status: 422, code: "validation" as const, reason: null, detail: null, hint: null, fix: null, errors: [placed] };
    const { impl } = fakeFetch([
      () => json(problem, { status: 422, headers: { "content-type": "application/problem+json" } }),
      () => new Response("", { status: 414 }),
    ]);
    const cms = createClient<Schema>({ baseUrl: "http://cms.example.com", schema, fetch: impl, retries: 0 });

    const invalid = (await cms.resolve("/a").catch((e: unknown) => e)) as AroniaError;
    expect(invalid.fieldErrors).toEqual([placed]);
    const tooLong = (await cms.resolve("/b").catch((e: unknown) => e)) as AroniaError;
    expect(isAroniaError(tooLong)).toBe(true);
    expect(tooLong.fieldErrors).toEqual([]);
    for (const error of [invalid, tooLong, new AroniaError({ ...problem, errors: [] })]) {
      expect("errors" in error).toBe(false);
      expect(Array.isArray((error as unknown as { errors?: unknown }).errors)).toBe(false);
    }
  });

  it("builds a problem from the status when the body isn't JSON", async () => {
    const { impl } = fakeFetch([() => new Response("oops", { status: 500 })]);
    const cms = createClient<Schema>({ baseUrl: "http://cms.example.com", schema, fetch: impl, retries: 0 });
    const error = await cms.resolve("/").catch((e: unknown) => e);
    expect(isAroniaError(error, "internal")).toBe(true);
  });

  it("retries a GET once after a 503", async () => {
    const { impl, calls } = fakeFetch([() => new Response("", { status: 503 }), () => json(resolved)]);
    const cms = createClient<Schema>({ baseUrl: "http://cms.example.com", schema, fetch: impl });
    await cms.resolve("/hello");
    expect(calls).toHaveLength(2);
  });

  it("reports an unreachable host as unavailable/unreachable", async () => {
    const impl = (async () => {
      throw new TypeError("fetch failed");
    }) as typeof fetch;
    const cms = createClient<Schema>({ baseUrl: "http://cms.example.com", schema, fetch: impl, retries: 0 });
    const error = (await cms.resolve("/").catch((e: unknown) => e)) as AroniaError;
    expect(error.code).toBe("unavailable");
    expect(error.reason).toBe("unreachable");
    expect(error.status).toBe(0);
  });

  it("shares one request between identical calls in flight", async () => {
    const { impl, calls } = fakeFetch([() => json(resolved)]);
    const cms = createClient<Schema>({ baseUrl: "http://cms.example.com", schema, fetch: impl });
    const [a, b] = await Promise.all([cms.resolve("/hello"), cms.resolve("/hello")]);
    expect(calls).toHaveLength(1);
    expect(a).toEqual(b);
  });

  it("needs a site when the schema doesn't settle it", async () => {
    const { impl } = fakeFetch([() => json(resolved)]);
    const cms = createClient<Schema>({ baseUrl: "http://cms.example.com", fetch: impl });
    expect(() => cms.q.resolve("/")).toThrow(/No site/);
    expect(cms.q.resolve("/", { site: "main" })).toEqual({ kind: "resolve", args: { site: "main", path: "/" } });
  });

  it("binds a client to a site with forSite, and points a bare client on several sites at it", async () => {
    interface TwoSites extends Omit<Schema, "sites"> {
      sites: { main: { locales: "en" }; docs: { locales: "en" } };
    }
    const two = { hash: "sha256:abc", sites: { main: { locales: ["en"], defaultLocale: "en" }, docs: { locales: ["en"], defaultLocale: "en" } } } as const;
    const { impl, calls } = fakeFetch([() => json(resolved)]);
    const cms = createClient<TwoSites>({ baseUrl: "http://cms.example.com", schema: two, fetch: impl, token: "arr_x" });
    expect(cms.siteId).toBeNull();
    expect(() => cms.q.resolve("/")).toThrow(/several sites.*forSite/);
    const tags = createTagCollector();
    const docs = cms.withTags(tags).forSite("docs");
    expect(docs.siteId).toBe("docs");
    expect(docs.q.resolve("/")).toEqual({ kind: "resolve", args: { site: "docs", path: "/" } });
    expect(docs.q.resolve("/", { site: "main" })).toEqual({ kind: "resolve", args: { site: "main", path: "/" } });
    await docs.resolve("/hello");
    expect(calls[0]!.url).toContain("/sites/docs/resolve");
    expect(calls[0]!.headers["Authorization"] ?? calls[0]!.headers["authorization"]).toBe("Bearer arr_x");
    expect(() => cms.forSite("blog" as "docs")).toThrow(/No site 'blog'/);
    const main = createClient<Schema>({ baseUrl: "http://cms.example.com", schema, fetch: impl });
    expect(main.siteId).toBe("main");
    expect(main.forSite("main")).toBe(main);
  });

  it("tags resolve misses too, and reads tags from the body's meta", async () => {
    const problem = { title: "Not found", status: 404, code: "not_found", reason: "route", detail: null, hint: null, fix: null, errors: [], meta: { cacheTags: ["s:main"] } };
    const { impl } = fakeFetch([() => json(problem, { status: 404, headers: { "surrogate-key": "r:main:en" } })]);
    const cms = createClient<Schema>({ baseUrl: "http://cms.example.com", schema, fetch: impl, cacheTagHeader: "Surrogate-Key" });
    const tags = createTagCollector();

    const error = (await cms.withTags(tags).resolve("/nope").catch((e: unknown) => e)) as AroniaError;

    expect(error.code).toBe("not_found");
    expect(error.cacheTags).toEqual(["r:main:en", "s:main"]);
    expect(tags.tags).toEqual(["r:main:en", "s:main"]);
  });

  it("turns a 200 that isn't JSON into an AroniaError", async () => {
    const { impl } = fakeFetch([() => new Response("<html>proxy</html>", { status: 200 })]);
    const cms = createClient<Schema>({ baseUrl: "http://cms.example.com", schema, fetch: impl });
    const error = (await cms.resolve("/").catch((e: unknown) => e)) as AroniaError;
    expect(isAroniaError(error, "internal")).toBe(true);
    expect(error.reason).toBe("badResponse");
  });

  it("sends a per-request or scoped token instead of the configured one", async () => {
    const { impl, calls } = fakeFetch([() => json(resolved)]);
    const cms = createClient<Schema>({ baseUrl: "http://cms.example.com", schema, fetch: impl, token: "arr_read" });

    await cms.withToken("arp_preview").resolve("/a");
    await cms.resolve("/b", { token: "arp_other" });
    await cms.resolve("/c");

    expect(calls.map((c) => c.headers["authorization"])).toEqual(["Bearer arp_preview", "Bearer arp_other", "Bearer arr_read"]);
  });

  it("asks for stega marks with a token only, and resolves paths without marks", async () => {
    const { impl, calls } = fakeFetch([() => json(resolved)]);
    const cms = createClient<Schema>({ baseUrl: "http://cms.example.com", schema, fetch: impl });

    await cms.withToken("arp_preview").withStega(true).resolve("/a\u2064\u200b\u200c\u200d\u2060\u2064");
    await cms.withStega(true).resolve("/b");
    await cms.withToken("arp_preview").withStega(false).resolve("/c");

    expect(calls.map((c) => c.headers["aronia-stega"] ?? null)).toEqual(["1", null, null]);
    expect(new URL(calls[0]!.url).searchParams.get("path")).toBe("/a");
  });

  it("asks for field hints with a token only, and keeps a hinted read apart from a plain one", async () => {
    const { impl, calls } = fakeFetch([() => json(resolved)]);
    const cms = createClient<Schema>({ baseUrl: "http://cms.example.com", schema, fetch: impl });

    await cms.withToken("arp_preview").withHints(true).resolve("/a");
    await cms.withHints(true).resolve("/b");
    await cms.withToken("arp_preview").withHints(false).resolve("/c");
    await cms.withToken("arp_preview").withHints(true).resolve("/d");

    expect(calls.map((c) => c.headers["aronia-hints"] ?? null)).toEqual(["1", null, null, "1"]);
    expect(calls.map((c) => c.headers["aronia-stega"] ?? null)).toEqual([null, null, null, null]);
  });

  it("describes queries logically, so batches encode them without URLs", () => {
    const cms = createClient<Schema>({ baseUrl: "http://cms.example.com", schema });
    const query = cms.q.resolve("/en/news/hello");
    // The batch encoding of docs/spec/06-api.md#batch.
    expect({ page: toBatchEntry(query) }).toEqual({ page: { resolve: { site: "main", path: "/en/news/hello" } } });
    expect(buildUrl("http://cms.example.com/", query)).toBe("http://cms.example.com/api/query/v1/sites/main/resolve?path=%2Fen%2Fnews%2Fhello");
  });

  it("collects cache tags", async () => {
    const { impl } = fakeFetch([() => json(resolved, { headers: { "cache-tag": "e:0195, e:0194" } })]);
    const cms = createClient<Schema>({ baseUrl: "http://cms.example.com", schema, fetch: impl });
    const tags = createTagCollector();
    await cms.withTags(tags).resolve("/hello");
    expect(tags.tags).toEqual(["e:0195", "e:0194"]);
  });
});

describe("typed locales", () => {
  type Locale = "en" | "nb" | "fr";
  type Page = Entry<"landingPage", { heading: string }, Locale>;
  interface Sites {
    types: { landingPage: Page };
    pageTypes: "landingPage";
    sites: { main: { locales: "en" | "nb" }; docs: { locales: "en" | "fr" } };
  }
  const sitesSchema = {
    hash: "sha256:abc",
    sites: { main: { locales: ["en", "nb"], defaultLocale: "en" }, docs: { locales: ["en", "fr"], defaultLocale: "en" } },
  } as const;
  const page = (locale: string, path = "/") => ({
    kind: "entry",
    entry: {
      id: "1",
      type: "landingPage",
      locale,
      sys: { site: "main", version: "1", status: "published", title: "Home", url: path, alternates: {}, requestedLocale: locale },
      fields: { heading: "Home" },
    },
    route: { site: "main", locale, path },
    breadcrumbs: [{ id: "0", type: "landingPage", sys: { title: "Root", url: "/", locale } }],
    meta: { cacheTags: [] },
  });

  it("takes a client's locales from its schema, and narrows one bound to a single site", async () => {
    const { impl } = fakeFetch([
      () => json(page("en")),
      () => json(page("fr")),
      () => json({ kind: "redirect", location: "/", status: 301, locale: "fr", meta: { cacheTags: [] } }),
      () => json(page("fr")),
      () => json(page("fr")),
      () => json(page("nb")),
      () => json({ items: [page("fr").entry], next: null, meta: { cacheTags: [] } }),
    ]);
    const cms = createClient<Sites>({ baseUrl: "http://cms.example.com", schema: sitesSchema, fetch: impl });

    const all = await cms.resolve("/", { site: "main" });
    expectTypeOf(all).toEqualTypeOf<ResolveResultOf<Sites, undefined, "en" | "nb">>();
    if (all.kind === "entry") {
      expectTypeOf(all.entry.locale).toEqualTypeOf<"en" | "nb">();
      expectTypeOf(all.route.locale).toEqualTypeOf<"en" | "nb">();
      expectTypeOf(all.entry.sys.alternates).toEqualTypeOf<{ en?: string; nb?: string }>();
      expectTypeOf(all.breadcrumbs[0]!.sys.locale).toEqualTypeOf<"en" | "nb" | null | undefined>();
    }

    const docs = cms.forSite("docs");
    const bound = await docs.resolve("/");
    expectTypeOf(bound).toEqualTypeOf<ResolveResultOf<Sites, undefined, "en" | "fr">>();
    if (bound.kind === "entry") {
      expectTypeOf(bound.entry.locale).toEqualTypeOf<"en" | "fr">();
      expectTypeOf(bound.route.locale).toEqualTypeOf<"en" | "fr">();
      expectTypeOf(bound.entry.sys.alternates).toEqualTypeOf<{ en?: string; fr?: string }>();
      expectTypeOf(bound.breadcrumbs[0]!.sys.locale).toEqualTypeOf<"en" | "fr" | null | undefined>();
      const resolved: ResolvedEntry<Page> = bound;
      expectTypeOf(resolved).toEqualTypeOf<ResolvedEntry<Page>>();
      const manual: Entry<"landingPage", { heading: string }> = bound.entry;
      expectTypeOf(manual).toEqualTypeOf<Entry<"landingPage", { heading: string }>>();
      const accept = (p: ResolvedEntry<Page>) => p;
      expect(accept(bound)).toBe(bound);
    }
    const redirect = await docs.resolve("/old");
    expectTypeOf(redirect).toEqualTypeOf<ResolveResultOf<Sites, undefined, "en" | "fr">>();
    if (redirect.kind === "redirect") expectTypeOf(redirect.locale).toEqualTypeOf<"en" | "fr" | undefined>();

    // A bound client's result is assignable to a generated page type and to a helper's broad client.
    const boundEntry = await docs.entry("1", { type: "landingPage" });
    expectTypeOf(boundEntry.locale).toEqualTypeOf<"en" | "fr">();
    const p: Page = boundEntry;
    expectTypeOf(p.locale).toEqualTypeOf<Locale>();
    const boundClient: AroniaClient<Sites> = docs;
    const helper = <S extends SchemaShape>(c: AroniaClient<S>) => c;
    expect(helper(boundClient)).toBe(boundClient);
    expectTypeOf<AroniaClient<Sites, "en" | "fr">>().toMatchTypeOf<AroniaClient<Sites>>();

    // A full URL's site comes from the URL: every locale of the schema can come back.
    const viaUrl = await docs.resolveUrl("https://www.example.com/");
    expectTypeOf(viaUrl).toEqualTypeOf<ResolveResultOf<Sites, undefined, Locale>>();
    if (viaUrl.kind === "entry") expectTypeOf(viaUrl.route.locale).toEqualTypeOf<Locale>();

    // A call that names another site accepts and returns that site's locales.
    const cross = await docs.resolve("/", { site: "main", locale: "nb" });
    expectTypeOf(cross).toEqualTypeOf<ResolveResultOf<Sites, undefined, "en" | "nb">>();
    if (cross.kind === "entry") expectTypeOf(cross.route.locale).toEqualTypeOf<"en" | "nb">();

    const crossEntries = (d: AroniaClient<Sites, "en" | "fr">) => d.entries("landingPage", { site: "main", locale: "nb" });
    expectTypeOf(crossEntries).returns.toMatchTypeOf<Promise<EntryList<Entry<"landingPage", { heading: string }, "en" | "nb">>>>();

    // Naming the site as a type argument binds the client to it too.
    const onlyDocs = createClient<Sites, "docs">({ baseUrl: "http://cms.example.com", schema: sitesSchema, site: "docs", fetch: impl });
    expectTypeOf(onlyDocs).toEqualTypeOf<AroniaClient<Sites, "en" | "fr">>();
    const listed = await onlyDocs.entries("landingPage");
    expectTypeOf(listed.items[0]!.locale).toEqualTypeOf<"en" | "fr">();
  });

  it("types entries from a schema whose entry types have no locale argument", async () => {
    type PlainPage = Entry<"p", { heading: string }>;
    interface PlainSchema {
      types: { p: PlainPage };
      pageTypes: "p";
      sites: { main: { locales: "en" | "nb" } };
    }
    const { impl } = fakeFetch([() => json({ items: [page("en").entry], next: null, meta: { cacheTags: [] } })]);
    const cms = createClient<PlainSchema>({ baseUrl: "http://cms.example.com", schema: sitesSchema, site: "main", fetch: impl });
    const listed = await cms.entries("p");
    expectTypeOf(listed.items[0]!.locale).toEqualTypeOf<"en" | "nb">();
    const plain: PlainPage = listed.items[0]!;
    expectTypeOf(plain.locale).toEqualTypeOf<string>();
  });

  it("types entries, routes and breadcrumbs as strings without a schema", async () => {
    const { impl } = fakeFetch([() => json(page("en")), () => json(page("en", "/"))]);
    const plain = createClient({ baseUrl: "http://cms.example.com", fetch: impl });
    const result = await plain.resolve("/", { site: "main" });
    if (result.kind === "entry") {
      expectTypeOf(result.entry.locale).toEqualTypeOf<string>();
      expectTypeOf(result.route.locale).toEqualTypeOf<string>();
      expectTypeOf(result.breadcrumbs[0]!.sys.locale).toEqualTypeOf<string | null | undefined>();
    }
    const docs = await plain.forSite("docs").resolve("/");
    if (docs.kind === "entry") expectTypeOf(docs.route.locale).toEqualTypeOf<string>();
  });

  it("defaults Entry, ResolvedEntry and ResolvedRoute to string when written by hand", () => {
    type Manual = Entry<"article", { heading: string }>;
    expectTypeOf<Manual["locale"]>().toEqualTypeOf<string>();
    expectTypeOf<Manual["sys"]["alternates"]>().toEqualTypeOf<Record<string, string>>();
    expectTypeOf<Manual["sys"]["requestedLocale"]>().toEqualTypeOf<string>();
    expectTypeOf<ResolvedEntry<Manual>["route"]["locale"]>().toEqualTypeOf<string>();
    expectTypeOf<ResolvedRoute["locale"]>().toEqualTypeOf<string>();
    expectTypeOf<EntryStub["sys"]["locale"]>().toEqualTypeOf<string | null | undefined>();
    expectTypeOf<ResolvedEntry<Manual, "en">["route"]["locale"]>().toEqualTypeOf<"en">();
    expectTypeOf<ResolvedEntry<Manual, "en">["breadcrumbs"][number]["sys"]["locale"]>().toEqualTypeOf<"en" | null | undefined>();
  });

  it("types requestedLocale as string for a schema with no sites", () => {
    interface EmptySchema {
      types: { p: Entry<"p", { heading: string }> };
      pageTypes: "p";
      sites: {};
    }
    expectTypeOf<LocaleOf<EmptySchema>>().toEqualTypeOf<string>();
    expectTypeOf<Entry<"p", { heading: string }, LocaleOf<EmptySchema>>["sys"]["requestedLocale"]>().toEqualTypeOf<string>();
    expectTypeOf<PublishedSys<LocaleOf<EmptySchema>>["requestedLocale"]>().toEqualTypeOf<string>();
  });
});
