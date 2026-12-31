import { describe, expect, expectTypeOf, it } from "vitest";
import {
  alternateLinks,
  canonicalJson,
  canonicalUrl,
  compileSelect,
  createClient,
  createTagCollector,
  isAroniaError,
  isProblem,
  localeFromHost,
  localeFromPath,
  nestTree,
  redirectLocation,
  robots,
  routesByLocale,
  siteOrigin,
  sitemap,
  unwrap,
  urlOf,
  type AroniaError,
  type AssetStub,
  type BatchProblem,
  type Component,
  type Entry,
  type SearchList,
  type IsoDate,
  type Keyed,
  type Link,
  type RefStub,
  type Tree,
  type TreePage,
  type ValueCounts,
} from "../src/index.js";
import type { ComponentLike, RichText } from "@aronia-cms/richtext";

// A schema in the shape aronia codegen writes, with every kind the builder distinguishes.
type Hero = Component<"hero", { headline: string; background: AssetStub<"image"> | null; callToAction: Link | null }>;
type Quote = Component<"quote", { text: string; attribution: string | null }>;
interface SeoMeta {
  title: string | null;
  noIndex: boolean;
}
interface LinkItem {
  label: string;
  url: string;
}
type ArticleKind = "story" | "guide";
type Article = Entry<
  "article",
  {
    slug: string;
    heading: string;
    summary: string | null;
    body: RichText<Quote | Hero>;
    note: RichText;
    publishedOn: IsoDate;
    readingMinutes: number;
    kind: ArticleKind;
    author: RefStub<"author"> | null;
    tags: RefStub<"tag">[];
    hero: AssetStub<"image"> | null;
    sections: (Hero | Quote)[];
    seo: SeoMeta;
    links: Keyed<LinkItem>[];
  },
  "en" | "nb"
>;
type Author = Entry<"author", { name: string; bio: string | null; portrait: AssetStub<"image"> | null }, "en" | "nb">;
type Tag = Entry<"tag", { label: string }, "en" | "nb">;
type Image = Entry<"image", { alt: string | null }, "en" | "nb">;
type LandingPage = Entry<"landingPage", { slug: string; heading: string; publishedOn: IsoDate }, "en" | "nb">;
type Menu = Entry<"menu", { key: string; items: Link[] }, "en" | "nb">;
interface Schema {
  types: { article: Article; author: Author; tag: Tag; image: Image; landingPage: LandingPage; menu: Menu };
  pageTypes: "article" | "landingPage";
  sites: { main: { locales: "en" | "nb" } };
  filters: {
    article: { publishedOn: "date"; readingMinutes: "number"; kind: "enum"; author: "ref"; tags: "refs"; slug: "slug" };
    author: {};
    tag: { label: "text" };
    image: {};
    landingPage: { publishedOn: "date"; slug: "text" };
    menu: {};
  };
  sorts: { article: "publishedOn" | "readingMinutes"; author: never; tag: "label"; image: never; landingPage: "publishedOn"; menu: never };
  singletons: { menu: true };
  presets: "card" | "wide";
}

const schema = {
  hash: "sha256:abc",
  sites: { main: { locales: ["en", "nb"], defaultLocale: "en", urlStrategy: "localePrefixExceptDefault" } },
  types: {
    article: {
      kind: "page",
      fields: {
        slug: { kind: "slug" },
        heading: { kind: "text" },
        summary: { kind: "text" },
        body: { kind: "richText", components: ["hero", "quote"] },
        note: { kind: "richText" },
        publishedOn: { kind: "date" },
        readingMinutes: { kind: "number" },
        kind: { kind: "enum" },
        author: { kind: "ref", targets: ["author"] },
        tags: { kind: "refs", targets: ["tag"] },
        successPage: { kind: "ref", targets: [] },
        hero: { kind: "asset", targets: ["image"] },
        ornament: { kind: "asset", targets: [] },
        sections: { kind: "components", components: ["hero", "quote"] },
        seo: { kind: "object", object: "SeoMeta" },
        links: { kind: "objects", object: "LinkItem" },
      },
    },
    author: { kind: "entry", fields: { name: { kind: "text" }, bio: { kind: "text" }, portrait: { kind: "asset", targets: ["image"] } } },
    tag: { kind: "entry", fields: { label: { kind: "text" } } },
    image: { kind: "asset", fields: { alt: { kind: "text" } } },
    landingPage: { kind: "page", fields: { slug: { kind: "slug" }, heading: { kind: "text" }, publishedOn: { kind: "date" } } },
    menu: { kind: "entry", fields: { key: { kind: "text" }, items: { kind: "list" } } },
    hero: { kind: "component", fields: { headline: { kind: "text" }, background: { kind: "asset", targets: ["image"] }, callToAction: { kind: "link" } } },
    quote: { kind: "component", fields: { text: { kind: "text" }, attribution: { kind: "text" } } },
  },
  objects: {
    SeoMeta: { fields: { title: { kind: "text" }, noIndex: { kind: "boolean" } } },
    LinkItem: { fields: { label: { kind: "text" }, url: { kind: "text" } } },
  },
} as const;

function fakeFetch(responses: (() => Response)[]) {
  const calls: { url: string; method: string; body: string | undefined; headers: Record<string, string> }[] = [];
  const impl = (async (input: RequestInfo | URL, init?: RequestInit) => {
    calls.push({ url: String(input), method: init?.method ?? "GET", body: init?.body as string | undefined, headers: (init?.headers ?? {}) as Record<string, string> });
    return responses[Math.min(calls.length - 1, responses.length - 1)]!();
  }) as typeof fetch;
  return { impl, calls };
}

const json = (body: object, headers: Record<string, string> = {}) =>
  new Response(JSON.stringify(body), { status: 200, headers: { "content-type": "application/json", ...headers } });

const cms = createClient<Schema>({ baseUrl: "http://cms.example.com", schema });

describe("select narrows the result type", () => {
  it("returns only the selected fields, with selected references expanded and the rest as stubs", () => {
    const query = cms.q.entries("article", { select: { heading: true, author: { name: true }, tags: true } });
    type Item = NonNullable<typeof query.__result>["items"][number];
    expectTypeOf<Item["fields"]>().toEqualTypeOf<{
      heading: string;
      author: Entry<"author", { name: string }, "en" | "nb"> | null;
      tags: RefStub<"tag">[];
    }>();
    expectTypeOf<Item["type"]>().toEqualTypeOf<"article">();
    expectTypeOf<Item>().not.toBeAny();
  });

  it("keeps every field with '*', and types presets, components, objects and keyed lists", () => {
    const query = cms.q.entries("article", {
      select: {
        "*": true,
        hero: { preset: ["card", "wide"] },
        sections: { hero: { headline: true } },
        seo: { title: true },
        links: { label: true },
        author: { "*": true, portrait: { preset: ["card"] } },
      },
    });
    type Fields = NonNullable<typeof query.__result>["items"][number]["fields"];
    expectTypeOf<Fields["summary"]>().toEqualTypeOf<string | null>();
    expectTypeOf<Fields["hero"]>().toEqualTypeOf<(AssetStub<"image"> & { presets: { card: string | null; wide: string | null } }) | null>();
    expectTypeOf<Fields["sections"]>().toEqualTypeOf<(Component<"hero", { headline: string }> | Component<"quote", Record<never, never>>)[]>();
    expectTypeOf<Fields["seo"]>().toEqualTypeOf<{ title: string | null }>();
    expectTypeOf<Fields["links"]>().toEqualTypeOf<Keyed<{ label: string }>[]>();
    type Portrait = NonNullable<Fields["author"]>["fields"]["portrait"];
    expectTypeOf<Portrait>().toEqualTypeOf<(AssetStub<"image"> & { presets: { card: string | null } }) | null>();
    expectTypeOf<NonNullable<Fields["author"]>["fields"]["bio"]>().toEqualTypeOf<string | null>();
  });

  it("returns the full entry without a select, and no fields with sys alone", () => {
    expectTypeOf<NonNullable<ReturnType<typeof cms.q.entries<"article">>["__result"]>["items"][number]>().toEqualTypeOf<Article>();
    const sysOnly = cms.q.entry("0195", { type: "tag", select: { sys: true } });
    expectTypeOf<NonNullable<typeof sysOnly.__result>["fields"]>().toEqualTypeOf<{}>();
  });

  it("types resolve and tree over the page types, and singletons by key", () => {
    const resolved = cms.q.resolve("/hello", { select: { heading: true } });
    type Result = NonNullable<typeof resolved.__result>;
    type Page = Extract<Result, { kind: "entry" }>["entry"];
    expectTypeOf<Page>().toEqualTypeOf<Entry<"article", { heading: string }, "en" | "nb"> | Entry<"landingPage", { heading: string }, "en" | "nb">>();
    const tree = cms.q.tree({ depth: 1, select: { heading: true } });
    expectTypeOf<NonNullable<typeof tree.__result>>().toEqualTypeOf<TreePage<Entry<"article", { heading: string }, "en" | "nb"> | Entry<"landingPage", { heading: string }, "en" | "nb">>>();
    const menu = cms.q.singleton("menu", { key: "main" });
    expectTypeOf<NonNullable<typeof menu.__result>>().toEqualTypeOf<Menu>();
    // Per page type: the shared selection, and a fragment merged in for one type.
    const perType = cms.q.resolve("/hello", { select: { heading: true, "...article": { author: { name: true } } } });
    type PerType = Extract<NonNullable<typeof perType.__result>, { kind: "entry" }>["entry"];
    expectTypeOf<PerType>().toEqualTypeOf<
      Entry<"article", { heading: string; author: Entry<"author", { name: string }, "en" | "nb"> | null }, "en" | "nb"> | Entry<"landingPage", { heading: string }, "en" | "nb">
    >();
    expect(perType.args.select).toBe("...article{author{name}},heading");
    const found = cms.q.search("bikes", { type: "tag", select: { label: true } });
    expectTypeOf<NonNullable<typeof found.__result>>().toEqualTypeOf<SearchList<Entry<"tag", { label: string }, "en" | "nb">>>();
    const filtered = cms.q.search("bikes", { type: "tag", where: { label: { startsWith: "B" } } });
    expect(filtered.args.where).toEqual({ label: { startsWith: "B" } });
    // @ts-expect-error: article's field isn't a [Filterable] field of tag
    cms.q.search("bikes", { type: "tag", where: { publishedOn: { gte: "2027-01-01" } } });
  });

  it("rejects fields, presets and component types the schema doesn't have", () => {
    // Compile-time only (the runtime refuses them too, with a TypeError naming the field).
    const typeOnly = () => {
    // @ts-expect-error: not a field of article
    cms.q.entries("article", { select: { nope: true } });
    // @ts-expect-error: not a preset
    cms.q.entries("article", { select: { hero: { preset: ["huge"] } } });
    // @ts-expect-error: not a component type the field allows
    cms.q.entries("article", { select: { sections: { faq: true } } });
    // @ts-expect-error: rich text selects the components it embeds, nothing else
    cms.q.entries("article", { select: { body: { content: true } } });
    // @ts-expect-error: rich text without components is selected whole
    cms.q.entries("article", { select: { note: { quote: true } } });
    // @ts-expect-error: not a field of the referenced author
    cms.q.entries("article", { select: { author: { heading: true } } });
    // @ts-expect-error: not a singleton type
    cms.q.singleton("article");
    };
    expect(typeOnly).toThrow(TypeError);
  });
});

describe("component selects", () => {
  it("keeps the component types not named whole with '*'", () => {
    const query = cms.q.entries("article", { select: { sections: { "*": true, hero: { headline: true } } } });
    type Sections = NonNullable<typeof query.__result>["items"][number]["fields"]["sections"];
    expectTypeOf<Sections>().toEqualTypeOf<(Component<"hero", { headline: string }> | Quote)[]>();
    expect(query.args.select).toBe("sections{*,...hero{headline}}");
    expect(cms.q.entries("article", { select: { sections: { "*": true } } }).args.select).toBe("sections{*}");
  });

  it("selects into the components rich text embeds, the document itself whole", () => {
    const query = cms.q.entries("article", { select: { body: { quote: { text: true }, hero: { background: { alt: true } } } } });
    expect(query.args.select).toBe("body{...hero{background{alt}},...quote{text}}");
    type Body = NonNullable<typeof query.__result>["items"][number]["fields"]["body"];
    expectTypeOf<Body>().toEqualTypeOf<
      RichText<Component<"hero", { background: Entry<"image", { alt: string | null }, "en" | "nb"> | null }> | Component<"quote", { text: string }>>
    >();
    // Still rich text a renderer infers its components from (as @aronia-cms/react's and astro's do).
    const render = <C extends ComponentLike>(_value: RichText<C>, components: { [T in C["type"]]: (fields: Extract<C, { type: T }>["fields"]) => string }) => components;
    const renderers = (body: Body) => render(body, { quote: (fields) => fields.text, hero: (fields) => fields.background?.fields.alt ?? "" });
    expectTypeOf(renderers).returns.toHaveProperty("quote");

    const rest = cms.q.entries("article", { select: { body: { "*": true, hero: { headline: true } } } });
    expect(rest.args.select).toBe("body{*,...hero{headline}}");
    type RestBody = NonNullable<typeof rest.__result>["items"][number]["fields"]["body"];
    expectTypeOf<RestBody>().toEqualTypeOf<RichText<Component<"hero", { headline: string }> | Quote>>();
  });

  it("refuses component types the field doesn't allow, and rich text without components, at runtime", () => {
    expect(() => compileSelect(schema, ["article"], { sections: { faq: true } })).toThrow(/faq isn't a component type/);
    expect(() => compileSelect(schema, ["article"], { note: { quote: true } })).toThrow(/embeds no components/);
  });
});

describe("counts by a field's values", () => {
  it("asks for the counts with the listing's where, typed by the field", async () => {
    const tag = { id: "t1", type: "tag", sys: { title: "Hiking", url: null, locale: "en" } };
    const { impl, calls } = fakeFetch([() => json({ items: [{ value: tag, count: 12 }], more: false, meta: { cacheTags: ["l:main:article:en", "l:main:tag:en", "e:t1"] } })]);
    const tags = createTagCollector();
    const counted = createClient<Schema>({ baseUrl: "http://cms.example.com", schema, fetch: impl }).withTags(tags);

    const cloud = await counted.counts("article", "tags", { locale: "en", limit: 100, where: { publishedOn: { gte: "2027-01-01" } } });

    const url = new URL(calls[0]!.url);
    expect(url.pathname).toBe("/api/query/v1/entries/counts");
    expect(Object.fromEntries(url.searchParams)).toMatchObject({ site: "main", type: "article", by: "tags", locale: "en", limit: "100", "where[publishedOn][gte]": "2027-01-01" });
    expect(cloud.items[0]!.value.sys.title).toBe("Hiking");
    expect(tags.tags).toContain("e:t1");
    expectTypeOf(cloud).toEqualTypeOf<ValueCounts<RefStub<"tag">>>();
  });

  it("counts by references, lists, enums and booleans only", () => {
    const kinds = cms.q.counts("article", "kind");
    expect(kinds).toMatchObject({ kind: "counts", args: { site: "main", type: "article", by: "kind" } });
    expectTypeOf<NonNullable<typeof kinds.__result>>().toEqualTypeOf<ValueCounts<ArticleKind>>();
    const authors = cms.q.counts("article", "author");
    expectTypeOf<NonNullable<typeof authors.__result>>().toEqualTypeOf<ValueCounts<RefStub<"author">>>();
    // @ts-expect-error: a date's values make no groups
    cms.q.counts("article", "publishedOn");
    // @ts-expect-error: heading isn't [Filterable]
    cms.q.counts("article", "heading");
    // @ts-expect-error: kind is in article only
    cms.q.counts(["article", "landingPage"], "kind");
    // @ts-expect-error: every type needs the field
    expect(() => cms.q.counts([], "kind")).toThrow(TypeError);
  });
});

describe("listings over several types", () => {
  it("lists several types in one sort and one cursor, typed as a union with per-type fragments", () => {
    const query = cms.q.entries(["article", "landingPage"], {
      where: { publishedOn: { gte: "2027-01-01" }, type: "article" },
      sort: ["-publishedOn"],
      select: { heading: true, "...article": { author: { name: true } } },
    });
    expect(query.args).toMatchObject({ type: "article,landingPage", select: "...article{author{name}},heading", sort: ["-publishedOn"] });
    type Item = NonNullable<typeof query.__result>["items"][number];
    expectTypeOf<Item>().toEqualTypeOf<
      Entry<"article", { heading: string; author: Entry<"author", { name: string }, "en" | "nb"> | null }, "en" | "nb"> | Entry<"landingPage", { heading: string }, "en" | "nb">
    >();
    expect(cms.q.entries(["tag"]).args.type).toBe("tag");
    expect(() => cms.q.entries([])).toThrow(TypeError);
  });

  it("filters and sorts only on what every listed type has, and where.type only narrows", () => {
    const typeOnly = () => {
    // @ts-expect-error: readingMinutes is [Sortable] in article only
    cms.q.entries(["article", "landingPage"], { sort: ["readingMinutes"] });
    // @ts-expect-error: kind is [Filterable] in article only
    cms.q.entries(["article", "landingPage"], { where: { kind: "story" } });
    // @ts-expect-error: slug is filtered as a slug in article and as text in landingPage
    cms.q.entries(["article", "landingPage"], { where: { slug: "hello" } });
    // @ts-expect-error: where.type narrows the listing, it never widens it
    cms.q.entries(["article", "landingPage"], { where: { type: "tag" } });
    cms.q.entries([]);
    };
    expect(typeOnly).toThrow(TypeError);
  });
});

describe("where and sort are typed by [Filterable] and [Sortable]", () => {
  it("takes each kind's operators and rejects the rest", () => {
    cms.q.entries("article", {
      where: {
        publishedOn: { gte: "2027-01-01" },
        readingMinutes: { in: [5, 10] },
        kind: "guide",
        tags: { contains: ["t1", "t2"] },
        author: { ne: "a1" },
        slug: { startsWith: "how-", containsText: "OW" },
        parent: "p1",
        id: { in: ["e1", "e2"] },
        publishedAt: { lt: "2027-06-01" },
        or: [{ kind: { in: ["story"] } }, { not: { author: { exists: true } } }],
      },
      sort: ["-publishedOn", "readingMinutes", "title"],
    });
    // @ts-expect-error: heading isn't [Filterable]
    cms.q.entries("article", { where: { heading: "Hello" } });
    // @ts-expect-error: startsWith is for text and slugs
    cms.q.entries("article", { where: { publishedOn: { startsWith: "2027" } } });
    // @ts-expect-error: containsText is for text and slugs
    cms.q.entries("article", { where: { publishedOn: { containsText: "2027" } } });
    // @ts-expect-error: a reference list takes contains, not equality
    cms.q.entries("article", { where: { tags: "t1" } });
    // @ts-expect-error: not a member of the enum
    cms.q.entries("article", { where: { kind: "poem" } });
    // @ts-expect-error: readingMinutes compares numbers
    cms.q.entries("article", { where: { readingMinutes: { gt: "5" } } });
    // @ts-expect-error: an entry's id has no order
    cms.q.entries("article", { where: { id: { gt: "e1" } } });
    // @ts-expect-error: heading isn't [Sortable]
    cms.q.entries("article", { sort: ["heading"] });
    // @ts-expect-error: not a locale of the site
    cms.q.entries("article", { locale: "de" });
    expect(true).toBe(true);
  });
});

describe("the wire forms", () => {
  it("compiles a typed select to the compact syntax, sorted", () => {
    expect(
      compileSelect(schema, ["article"], {
        tags: true,
        heading: true,
        author: { portrait: { preset: ["wide", "card"] }, name: true },
        hero: { preset: ["wide", "card"] },
        sections: { quote: true, hero: { headline: true } },
        seo: { title: true },
        links: { label: true },
        "*": true,
      }),
    ).toBe("*,author{name,portrait:card:wide},heading,hero:card:wide,links{label},sections{...hero{headline},...quote{*}},seo{title},tags");
    expect(compileSelect(schema, ["tag"], { sys: true })).toBe("sys");
    expect(compileSelect(schema, ["article", "landingPage"], { "*": true, "...landingPage": { slug: true } })).toBe("*,...landingPage{slug}");
    expect(() => compileSelect(schema, ["article"], { "...tag": { label: true } })).toThrow(/isn't one of/);
    expect(() => compileSelect(schema, ["article"], { body: { content: true } })).toThrow(/content isn't a component type/);
    expect(() => compileSelect(schema, ["article"], { successPage: { title: true } })).toThrow("'successPage' has no target types, so nothing in it can be selected");
    expect(() => compileSelect(schema, ["article"], { ornament: { alt: true } })).toThrow("'ornament' has no target types, so nothing in it can be selected");
    expect(() => compileSelect(undefined, ["article"], { heading: true })).toThrow(/generated schema/);
  });

  it("sends every kind to its endpoint", async () => {
    const { impl, calls } = fakeFetch([() => json({ items: [], next: null })]);
    const client = createClient<Schema>({ baseUrl: "http://cms.example.com", schema, fetch: impl });
    await client.entries("article", { select: { heading: true }, where: { kind: "guide" }, count: "exact", locale: "nb", offset: 3 });
    await client.entry("0195", { type: "article", locale: "nb", select: { heading: true } });
    await client.run(client.q.tree({ root: "0194", depth: 2, select: { heading: true }, limit: 20, cursor: "c" }));
    await client.singleton("menu", { key: "primary" });
    await client.routes({ locale: "en", limit: 100 });
    await client.search("bike ride", { type: ["article", "tag"], select: { heading: true, label: true }, limit: 5 });
    await client.feed({ since: "c1" });
    const paths = calls.map((c) => {
      const url = new URL(c.url);
      return url.pathname.replace("/api/query/v1", "") + url.search;
    });
    expect(paths).toEqual([
      "/entries?count=exact&locale=nb&offset=3&select=heading&site=main&type=article&where%5Bkind%5D=guide",
      "/entries/0195?locale=nb&select=heading&site=main",
      "/sites/main/tree?cursor=c&depth=2&limit=20&root=0194&select=heading",
      "/sites/main/singletons/menu?key=primary",
      "/sites/main/routes?limit=100&locale=en",
      "/search?limit=5&q=bike+ride&select=heading%2Clabel&site=main&type=article%2Ctag",
      "/feed?since=c1&site=main",
    ]);
  });

  it("follows next through every page", async () => {
    const { impl, calls } = fakeFetch([() => json({ items: [1], next: "c1" }), () => json({ items: [2], next: "c2" }), () => json({ items: [3], next: null })]);
    const client = createClient<Schema>({ baseUrl: "http://cms.example.com", schema, fetch: impl });
    const seen: number[] = [];
    for await (const page of client.pages(client.q.routes({ limit: 1 }))) {
      seen.push(...(page.items as unknown as number[]));
    }
    expect(seen).toEqual([1, 2, 3]);
    expect(calls.map((c) => new URL(c.url).searchParams.get("cursor"))).toEqual([null, "c1", "c2"]);
  });

  it("drops offset once a cursor is set", async () => {
    const { impl, calls } = fakeFetch([() => json({ items: [1], next: "c1" }), () => json({ items: [2], next: null })]);
    const client = createClient<Schema>({ baseUrl: "http://cms.example.com", schema, fetch: impl });
    const seen: number[] = [];
    for await (const page of client.pages(client.q.entries("article", { limit: 1, offset: 1 }))) {
      seen.push(...(page.items as unknown as number[]));
    }
    expect(seen).toEqual([1, 2]);
    const first = new URL(calls[0]!.url);
    const second = new URL(calls[1]!.url);
    expect([first.searchParams.get("offset"), first.searchParams.get("cursor")]).toEqual(["1", null]);
    expect([second.searchParams.get("offset"), second.searchParams.get("cursor")]).toEqual([null, "c1"]);
  });

  it("sends a search's offset and count, types its total, and drops offset on the next page", async () => {
    const { impl, calls } = fakeFetch([() => json({ items: [], next: null, total: 1000, totalKind: "moreThan", meta: { cacheTags: [] } })]);
    const client = createClient<Schema>({ baseUrl: "http://cms.example.com", schema, fetch: impl });
    const query = client.q.search("bike", { offset: 10, count: "exact", limit: 5 });
    expect(query.args).toMatchObject({ site: "main", q: "bike", offset: 10, count: "exact", limit: 5 });
    const page = await client.run(query);
    expectTypeOf(page.total).toEqualTypeOf<number | undefined>();
    expectTypeOf(page.totalKind).toEqualTypeOf<"exact" | "moreThan" | "ranked" | undefined>();
    expect([page.total, page.totalKind]).toEqual([1000, "moreThan"]);
    const first = new URL(calls[0]!.url);
    expect(Object.fromEntries(first.searchParams)).toMatchObject({ site: "main", q: "bike", limit: "5", offset: "10", count: "exact" });

    const paged = fakeFetch([
      () => json({ items: [], next: "c1", total: 1000, totalKind: "moreThan", meta: { cacheTags: [] } }),
      () => json({ items: [], next: null, total: 1000, totalKind: "moreThan", meta: { cacheTags: [] } }),
    ]);
    const pagedClient = createClient<Schema>({ baseUrl: "http://cms.example.com", schema, fetch: paged.impl });
    for await (const _ of pagedClient.pages(query)) {
      // two pages
    }
    expect(paged.calls).toHaveLength(2);
    const pagedFirst = new URL(paged.calls[0]!.url);
    const pagedSecond = new URL(paged.calls[1]!.url);
    expect([pagedFirst.searchParams.get("offset"), pagedFirst.searchParams.get("cursor")]).toEqual(["10", null]);
    expect([pagedSecond.searchParams.get("offset"), pagedSecond.searchParams.get("cursor")]).toEqual([null, "c1"]);
    expect(pagedSecond.searchParams.get("count")).toBe("exact");
  });
});

describe("batch", () => {
  const page = {
    kind: "entry",
    entry: { id: "0195", type: "article", locale: "en", sys: {}, fields: { heading: "Hello" } },
    route: { site: "main", locale: "en", path: "/hello" },
    breadcrumbs: [],
    meta: { cacheTags: ["e:0195"] },
  };
  const problem = { title: "Not found", status: 404, code: "not_found", reason: "entry", detail: "No entry.", hint: null, fix: null, errors: [] };

  it("sends one canonical GET, types each name, and collects every tag", async () => {
    const body = { page, menu: problem, meta: { cacheTags: ["e:0195", "s:main"] } };
    const { impl, calls } = fakeFetch([() => json(body, { "cache-tag": "e:0195,s:main" })]);
    const tags = createTagCollector();
    const client = createClient<Schema>({ baseUrl: "http://cms.example.com", schema, fetch: impl }).withTags(tags);
    const result = await client.batch({
      page: client.q.resolve("/hello", { select: { heading: true } }),
      menu: client.q.singleton("menu", { key: "primary", select: { items: true } }),
    });
    const url = new URL(calls[0]!.url);
    expect(url.pathname).toBe("/api/query/v1/batch");
    expect(url.searchParams.get("q")).toBe(
      '{"menu":{"singleton":{"key":"primary","select":"items","site":"main","type":"menu"}},"page":{"resolve":{"path":"/hello","select":"heading","site":"main"}}}',
    );
    expectTypeOf(result.menu).toEqualTypeOf<Entry<"menu", { items: Link[] }, "en" | "nb"> | BatchProblem>();
    expect(isProblem(result.menu)).toBe(true);
    expect(() => unwrap(result.menu)).toThrow(/No entry/);
    const resolved = unwrap(result.page);
    if (resolved.kind === "entry") {
      expectTypeOf(resolved.entry.fields).toEqualTypeOf<{ heading: string }>();
      expect(resolved.entry.fields.heading).toBe("Hello");
    }
    expect(tags.tags).toEqual(["e:0195", "s:main"]);
  });

  it("posts a batch too long for a URL, and refuses bad names", async () => {
    const { impl, calls } = fakeFetch([() => json({ a: { items: [], next: null }, meta: { cacheTags: [] } })]);
    const client = createClient<Schema>({ baseUrl: "http://cms.example.com", schema, fetch: impl, batchGetLimit: 100 });
    await client.batch({ a: client.q.entries("article", { where: { slug: { startsWith: "x".repeat(200) } } }) });
    expect(calls[0]!.method).toBe("POST");
    expect(calls[0]!.url).toBe("http://cms.example.com/api/query/v1/batch");
    expect(JSON.parse(calls[0]!.body!)).toEqual({ a: { entries: { site: "main", type: "article", where: { slug: { startsWith: "x".repeat(200) } } } } });
    // @ts-expect-error: meta names the batch's own cache tags
    expect(() => client.q.batch({ meta: client.q.routes() })).toThrow(/meta/);
    expect(() => client.q.batch({ "1st": client.q.routes() })).toThrow(/letters/);
    expect(() => client.q.batch({})).toThrow(/1 to 10/);
    // @ts-expect-error: the feed isn't batchable
    expect(() => client.q.batch({ f: client.q.feed() })).toThrow(/feed/);
  });

  it("posts any other query too long for a URL as a batch of one, answering as its GET would", async () => {
    // Stands in for a long select: what makes the URL long doesn't matter.
    const long = "/" + "x".repeat(120);
    const select = { heading: true } as const;
    const { impl, calls } = fakeFetch([
      () => json({ query: page, meta: { cacheTags: ["e:0195"] } }, { "cache-tag": "e:0195" }),
      () => json({ query: problem, meta: { cacheTags: ["r:main:en"] } }, { "cache-tag": "r:main:en" }),
      () => json({ query: page, meta: { cacheTags: ["e:0195"] } }),
      () => json({ items: [], next: null, meta: { cacheTags: [] } }),
    ]);
    const tags = createTagCollector();
    const client = createClient<Schema>({ baseUrl: "http://cms.example.com", schema, fetch: impl, batchGetLimit: 100 }).withTags(tags);

    const resolved = await client.resolve(long, { select });
    expect(calls[0]!.method).toBe("POST");
    expect(calls[0]!.url).toBe("http://cms.example.com/api/query/v1/batch");
    expect(JSON.parse(calls[0]!.body!)).toEqual({ query: { resolve: { site: "main", path: long, select: "heading" } } });
    expect(resolved).toEqual(page);
    expect(tags.tags).toEqual(["e:0195"]);

    // A problem throws the error the GET would have, with its cache tags (a 404 revalidates too).
    const error = await client.resolve(long, { select }).catch((e: unknown) => e);
    expect(isAroniaError(error, "not_found")).toBe(true);
    expect((error as AroniaError).status).toBe(404);
    expect((error as AroniaError).cacheTags).toEqual(["r:main:en"]);

    // A full URL is batchable too, so a long select there posts the same way.
    await client.resolveUrl("https://www.example.com" + long, { select });
    expect(JSON.parse(calls[2]!.body!)).toEqual({ query: { resolveUrl: { url: "https://www.example.com" + long, select: "heading" } } });

    // A short query is still a GET.
    await client.routes();
    expect(calls[3]!.method).toBe("GET");
  });

  it("encodes JSON canonically", () => {
    expect(canonicalJson({ b: [1, { d: 1, c: undefined, a: "x" }], a: null })).toBe('{"a":null,"b":[1,{"a":"x","d":1}]}');
  });
});

describe("SEO and i18n helpers", () => {
  const entry = { locale: "en", sys: { url: "/news/hello", alternates: { nb: "/nb/nyheter/hei" } } };

  it("builds hreflang links and the canonical URL", () => {
    expect(alternateLinks(entry, { baseUrl: "https://www.example.com", xDefault: "en" })).toEqual([
      { hreflang: "en", href: "https://www.example.com/news/hello" },
      { hreflang: "nb", href: "https://www.example.com/nb/nyheter/hei" },
      { hreflang: "x-default", href: "https://www.example.com/news/hello" },
    ]);
    expect(canonicalUrl(entry, { baseUrl: "https://www.example.com/" })).toBe("https://www.example.com/news/hello");
    expect(canonicalUrl({ entry, route: { path: "/nb/news/hello", canonical: "/news/hello" } })).toBe("/news/hello");
    expect(alternateLinks({ locale: "en", sys: { url: null } })).toEqual([]);
  });

  it("writes a sitemap with alternates", () => {
    const xml = sitemap(
      [
        { path: "/news/hello", locale: "en", id: "1", type: "article", lastModified: "2027-03-01T09:00:00Z", alternates: { nb: "/nb/nyheter/hei" } },
        { path: "/about?x=1&y=2", locale: "en", id: "2", type: "landingPage", lastModified: "2027-03-02T09:00:00Z", alternates: {} },
      ],
      { baseUrl: "https://www.example.com" },
    );
    expect(xml).toContain("<loc>https://www.example.com/news/hello</loc>");
    expect(xml).toContain('<xhtml:link rel="alternate" hreflang="nb" href="https://www.example.com/nb/nyheter/hei"/>');
    expect(xml).toContain("<loc>https://www.example.com/about?x=1&amp;y=2</loc>");
    expect(xml).toContain("<lastmod>2027-03-02T09:00:00Z</lastmod>");
  });

  it("takes absolute URLs from the site's origin per locale, an explicit baseUrl winning", () => {
    const site = { origin: "https://www.example.com", origins: { en: "https://www.example.com", nb: "https://www.example.no" } };
    expect(siteOrigin(site, "nb")).toBe("https://www.example.no");
    expect(siteOrigin(site, "de")).toBe("https://www.example.com");
    expect(siteOrigin({ origin: null }, "en")).toBeNull();
    expect(alternateLinks(entry, { site, xDefault: "nb" })).toEqual([
      { hreflang: "en", href: "https://www.example.com/news/hello" },
      { hreflang: "nb", href: "https://www.example.no/nb/nyheter/hei" },
      { hreflang: "x-default", href: "https://www.example.no/nb/nyheter/hei" },
    ]);
    expect(canonicalUrl(entry, { site })).toBe("https://www.example.com/news/hello");
    expect(canonicalUrl({ entry: { ...entry, locale: "nb" }, route: { path: "/nb/x" } }, { site })).toBe("https://www.example.no/news/hello");
    expect(canonicalUrl(entry, { site, baseUrl: "http://localhost:3000" })).toBe("http://localhost:3000/news/hello");
    // A site without an origin leaves paths as they are.
    expect(canonicalUrl(entry, { site: { origin: null, origins: {} } })).toBe("/news/hello");
  });

  it("writes a sitemap from the site's origin, and refuses one without any", () => {
    const routes = [{ path: "/news/hello", locale: "en", id: "1", type: "article", lastModified: "2027-03-01T09:00:00Z", alternates: { nb: "/nb/nyheter/hei" } }];
    const xml = sitemap(routes, { site: { origin: "https://www.example.com", origins: { en: "https://www.example.com", nb: "https://www.example.no" } } });
    expect(xml).toContain("<loc>https://www.example.com/news/hello</loc>");
    expect(xml).toContain('<xhtml:link rel="alternate" hreflang="nb" href="https://www.example.no/nb/nyheter/hei"/>');
    expect(sitemap(routes, { site: { origin: null }, baseUrl: "https://example.org" })).toContain("<loc>https://example.org/news/hello</loc>");
    expect(() => sitemap(routes, { site: { origin: null, origins: {} } })).toThrow(/Aronia:Sites:\{site\}:Origin/);
    expect(sitemap([], { site: { origin: null } })).toContain("<urlset");
  });

  it("writes robots.txt by whether the site may be indexed", () => {
    const site = { origin: "https://www.example.com", origins: {}, indexable: true, defaultLocale: "en" };
    expect(robots(site, { sitemap: "/sitemap.xml" })).toBe("User-agent: *\nAllow: /\nSitemap: https://www.example.com/sitemap.xml\n");
    expect(robots(site)).toBe("User-agent: *\nAllow: /\n");
    expect(robots({ ...site, origin: null }, { sitemap: "https://cdn.example.com/sitemap.xml" })).toContain("Sitemap: https://cdn.example.com/sitemap.xml");
    expect(() => robots({ ...site, origin: null }, { sitemap: "/sitemap.xml" })).toThrow(/absolute/);
    expect(robots({ ...site, indexable: false }, { sitemap: "/sitemap.xml" })).toBe("User-agent: *\nDisallow: /\n");
  });

  it("reads the locale from a path under the site's URL strategy", () => {
    const site = schema.sites.main;
    expect(localeFromPath("/nb/nyheter/hei", site)).toEqual({ locale: "nb", path: "/nyheter/hei" });
    expect(localeFromPath("/news/hello", site)).toEqual({ locale: "en", path: "/news/hello" });
    expect(localeFromPath("/en/news", { ...site, urlStrategy: "localePrefix" })).toEqual({ locale: "en", path: "/news" });
    expect(localeFromPath("/nb", { locales: ["nb"], defaultLocale: "nb", urlStrategy: "singleLocale" })).toEqual({ locale: "nb", path: "/nb" });
  });

  describe("with a host per locale", () => {
    const site = {
      locales: ["en", "nb"],
      defaultLocale: "en",
      urlStrategy: "hostPerLocale",
      origin: "https://www.example.com",
      origins: { en: "https://www.example.com", nb: "https://www.example.no" },
      indexable: true,
    };
    const routes = [
      { path: "/", locale: "en", id: "1", type: "article", lastModified: "2027-03-01T09:00:00Z", alternates: { nb: "/" } },
      { path: "/guide", locale: "en", id: "2", type: "article", lastModified: "2027-03-01T09:00:00Z", alternates: { nb: "/veiledning" } },
      { path: "/", locale: "nb", id: "1", type: "article", lastModified: "2027-03-01T09:00:00Z", alternates: { en: "/" } },
      { path: "/veiledning", locale: "nb", id: "2", type: "article", lastModified: "2027-03-01T09:00:00Z", alternates: { en: "/guide" } },
    ];

    it("reads the locale from the request's host, never from the path", () => {
      expect(localeFromHost("https://www.example.no/veiledning", site)).toBe("nb");
      expect(localeFromHost(new URL("http://WWW.example.com:8080/"), site)).toBe("en");
      expect(localeFromHost("https://example.no/", site)).toBeNull();
      expect(localeFromHost("http://localhost:3000/", { origins: { en: "http://localhost:3000", nb: "http://localhost:3001" } })).toBe("en");
      expect(localeFromHost("http://localhost:3001/", { origins: { en: "http://localhost:3000", nb: "http://localhost:3001" } })).toBe("nb");
      expect(localeFromPath("/nb/x", site, { url: "https://www.example.no/nb/x" })).toEqual({ locale: "nb", path: "/nb/x" });
      expect(localeFromPath("/x", site)).toEqual({ locale: "en", path: "/x" });
    });

    it("puts alternates and the canonical link on each locale's own origin", () => {
      const page = { locale: "nb", sys: { url: "/veiledning", alternates: { en: "/guide" } } };
      expect(alternateLinks(page, { site, xDefault: "en" })).toEqual([
        { hreflang: "en", href: "https://www.example.com/guide" },
        { hreflang: "nb", href: "https://www.example.no/veiledning" },
        { hreflang: "x-default", href: "https://www.example.com/guide" },
      ]);
      expect(canonicalUrl(page, { site })).toBe("https://www.example.no/veiledning");
      // Served on nb's host from en's content: canonical to en's origin.
      const fallback = { entry: { locale: "en", sys: { url: "/only-en" } }, route: { path: "/only-en", canonical: "/only-en", canonicalLocale: "en" } };
      expect(canonicalUrl(fallback, { site })).toBe("https://www.example.com/only-en");
    });

    it("writes a sitemap per origin with alternates across hosts, and robots.txt per host", () => {
      expect(Object.keys(routesByLocale(routes))).toEqual(["en", "nb"]);
      expect(routesByLocale(routes)["nb"]!.map((r) => r.path)).toEqual(["/", "/veiledning"]);
      const nb = sitemap(routes, { site, locale: "nb" });
      expect(nb).toContain("<loc>https://www.example.no/veiledning</loc>");
      expect(nb).not.toContain("<loc>https://www.example.com/");
      expect(nb).toContain('<xhtml:link rel="alternate" hreflang="en" href="https://www.example.com/guide"/>');
      expect(nb.match(/<url>/g)).toHaveLength(2);
      expect(robots(site, { sitemap: "/sitemap.xml", locale: "nb" })).toContain("Sitemap: https://www.example.no/sitemap.xml");
      expect(robots(site, { sitemap: "/sitemap.xml" })).toContain("Sitemap: https://www.example.com/sitemap.xml");
    });

    it("puts a stub, a link or a breadcrumb in another locale on that locale's origin", () => {
      const stub = { sys: { title: "Guide", url: "/guide", locale: "en" } };
      expect(urlOf(stub, { site, locale: "nb" })).toBe("https://www.example.com/guide");
      expect(urlOf(stub, { site, locale: "en" })).toBe("/guide");
      expect(urlOf({ url: "/veiledning/only-en#top", locale: "nb" }, { site, locale: "nb" })).toBe("/veiledning/only-en#top");
      expect(urlOf({ url: "/guide", locale: "en" }, { site, locale: "nb" })).toBe("https://www.example.com/guide");
      expect(urlOf({ sys: { title: null, url: null, locale: null } }, { site, locale: "nb" })).toBeNull();
      expect(urlOf(null)).toBeNull();
      // Without a locale beside it, without the site, or with one origin for every locale: as returned.
      expect(urlOf({ sys: { title: "x", url: "/x" } }, { site, locale: "nb" })).toBe("/x");
      expect(urlOf(stub, { locale: "nb" })).toBe("/guide");
      const shared = { origin: "https://www.example.com", origins: { en: "https://www.example.com", nb: "https://www.example.com" } };
      expect(urlOf(stub, { site: shared, locale: "nb" })).toBe("/guide");
    });

    it("puts a whole entry at its URL's locale: sys.locale where the host says, else its own", () => {
      // An expanded reference or a listing's item read in nb, served from en's content at nb's fallback route.
      const served = { id: "1", locale: "en", sys: { url: "/veiledning/only-en", locale: "nb", alternates: { en: "/guide/only-en" } } };
      expect(urlOf(served, { site, locale: "nb" })).toBe("/veiledning/only-en");
      expect(urlOf(served, { site, locale: "en" })).toBe("https://www.example.no/veiledning/only-en");
      // Without sys.locale (other URL strategies), the entry's locale is its URL's.
      const own = { id: "2", locale: "en", sys: { url: "/guide" } };
      expect(urlOf(own, { site, locale: "nb" })).toBe("https://www.example.com/guide");
      expect(urlOf(own, { site, locale: "en" })).toBe("/guide");
      // hreflang leaves the fallback URL out (its own URL is an alternate), and the canonical URL is its own.
      expect(alternateLinks(served, { site })).toEqual([{ hreflang: "en", href: "https://www.example.com/guide/only-en" }]);
      expect(canonicalUrl(served, { site })).toBe("https://www.example.com/guide/only-en");
    });

    it("sends a redirect to another locale's origin", () => {
      expect(redirectLocation({ location: "/guide", locale: "en" }, { site, locale: "nb" })).toBe("https://www.example.com/guide");
      expect(redirectLocation({ location: "/rettledning", locale: "nb" }, { site, locale: "nb" })).toBe("/rettledning");
      expect(redirectLocation({ location: "https://example.org/x" }, { site, locale: "nb" })).toBe("https://example.org/x");
      expect(redirectLocation({ location: "/guide", locale: "en" }, { site: null, locale: "nb" })).toBe("/guide");
    });
  });
});

describe("trees and navigation", () => {
  const item = (id: string, parent: string | null, depth: number, hasChildren = false) => ({
    id,
    type: "landingPage",
    locale: "en",
    sys: { parent },
    fields: { heading: `Page ${id}` },
    depth,
    hasChildren,
  });
  const page = (items: object[], next: string | null, treeVersion = "7") => ({ items, next, meta: { cacheTags: ["r:main:en"], treeVersion } });
  const shape = (node: { id: string; children: { id: string; children: unknown[] }[] }): unknown =>
    node.children.length > 0 ? { [node.id]: node.children.map((c) => shape(c as typeof node)) } : node.id;

  it("pages through the walk and nests it", async () => {
    const { impl, calls } = fakeFetch([
      () => json(page([item("0", null, 0, true), item("1", "0", 1, true)], "c1")),
      () => json(page([item("11", "1", 2), item("2", "0", 1)], "c2")),
      () => json(page([], "c3")),
      () => json(page([item("3", "0", 1)], null)),
    ]);
    const client = createClient<Schema>({ baseUrl: "http://cms.example.com", schema, fetch: impl });
    const tree = await client.tree({ depth: 2, select: { heading: true } });
    expectTypeOf(tree).toEqualTypeOf<Tree<Entry<"article", { heading: string }, "en" | "nb"> | Entry<"landingPage", { heading: string }, "en" | "nb">>>();
    expectTypeOf(tree.root.children[0]!.hasChildren).toEqualTypeOf<boolean>();
    expect(tree.truncated).toBe(false);
    expect(shape(tree.root)).toEqual({ "0": [{ "1": ["11"] }, "2", "3"] });
    expect(tree.root.children[0]!.depth).toBe(1);
    expect(tree.root.children[0]!.hasChildren).toBe(true);
    // An empty page (the host's budget ran out) is no end: only next: null is.
    const params = calls.map((c) => Object.fromEntries(new URL(c.url).searchParams));
    expect(params.map((p) => p["cursor"])).toEqual([undefined, "c1", "c2", "c3"]);
    expect(params.every((p) => p["limit"] === "500" && p["depth"] === "2" && p["select"] === "heading")).toBe(true);
    expect(params.some((p) => "maxNodes" in p)).toBe(false);
  });

  it("stops at maxNodes and says so", async () => {
    const { impl, calls } = fakeFetch([() => json(page([item("0", null, 0, true), item("1", "0", 1)], "c1")), () => json(page([item("2", "0", 1)], "c2"))]);
    const client = createClient<Schema>({ baseUrl: "http://cms.example.com", schema, fetch: impl });
    const tree = await client.tree({ maxNodes: 3 });
    expect(tree.truncated).toBe(true);
    expect(shape(tree.root)).toEqual({ "0": ["1", "2"] });
    expect(calls.map((c) => new URL(c.url).searchParams.get("limit"))).toEqual(["3", "1"]);
    // Exactly maxNodes with nothing after is whole.
    const { impl: exact } = fakeFetch([() => json(page([item("0", null, 0, true), item("1", "0", 1)], null))]);
    expect((await createClient<Schema>({ baseUrl: "http://cms.example.com", schema, fetch: exact }).tree({ maxNodes: 2 })).truncated).toBe(false);
    await expect(client.tree({ maxNodes: 0 })).rejects.toThrow(/maxNodes/);
  });

  it("asks for as many pages at a time as pageSize says", async () => {
    const { impl, calls } = fakeFetch([() => json(page([item("0", null, 0, true), item("1", "0", 1)], "c1")), () => json(page([item("2", "0", 1)], null))]);
    const client = createClient<Schema>({ baseUrl: "http://cms.example.com", schema, fetch: impl });
    const tree = await client.tree({ pageSize: 2, maxNodes: 3 });
    expect(tree.truncated).toBe(false);
    expect(shape(tree.root)).toEqual({ "0": ["1", "2"] });
    const params = calls.map((c) => new URL(c.url).searchParams);
    expect(params.map((p) => p.get("limit"))).toEqual(["2", "1"]);
    expect(params.some((p) => p.has("pageSize"))).toBe(false);
    for (const pageSize of [0, 1.5, 501]) await expect(client.tree({ pageSize })).rejects.toThrow(/pageSize/);
  });

  it("starts over once when the tree changes between pages, then keeps the first copy of a page and drops orphans", async () => {
    const { impl, calls } = fakeFetch([
      () => json(page([item("0", null, 0, true), item("1", "0", 1)], "c1", "7")),
      // Changed: start over.
      () => json(page([item("2", "0", 1)], "c2", "8")),
      () => json(page([item("0", null, 0, true), item("2", "0", 1)], "d1", "8")),
      // Changed again: go on, without the repeated page and the page whose parent wasn't seen.
      () => json(page([item("2", "0", 1), item("9", "gone", 2), item("3", "0", 1)], null, "9")),
    ]);
    const client = createClient<Schema>({ baseUrl: "http://cms.example.com", schema, fetch: impl });
    const tree = await client.tree();
    expect(calls.map((c) => new URL(c.url).searchParams.get("cursor"))).toEqual([null, "c1", null, "d1"]);
    expect(shape(tree.root)).toEqual({ "0": ["2", "3"] });
  });

  it("nests items under their parents, leaving out repeats and orphans with their descendants", () => {
    expect(nestTree([])).toBeNull();
    const root = nestTree([item("0", null, 0, true), item("a", "0", 1, true), item("x", "missing", 1, true), item("y", "x", 2), item("a", "0", 1), item("b", "a", 2), item("c", "0", 1)]);
    expect(shape(root!)).toEqual({ "0": [{ a: ["b"] }, "c"] });
  });

  it("streams the walk's pages with pages, and passes a page through a batch", async () => {
    const { impl } = fakeFetch([() => json(page([item("0", null, 0, true)], "c1")), () => json(page([item("1", "0", 1)], null))]);
    const client = createClient<Schema>({ baseUrl: "http://cms.example.com", schema, fetch: impl });
    const seen: string[] = [];
    for await (const p of client.pages(client.q.tree({ root: "0", depth: 1, limit: 1 }))) {
      expectTypeOf(p.meta.treeVersion).toEqualTypeOf<string>();
      seen.push(...p.items.map((i) => i.id));
    }
    expect(seen).toEqual(["0", "1"]);

    const problem = { title: "Not found", status: 404, code: "not_found", reason: "entry", detail: "No page.", hint: null, fix: null, errors: [] };
    const body = { nav: page([item("0", null, 0)], null), missing: problem, meta: { cacheTags: [] } };
    const { impl: batchFetch } = fakeFetch([() => json(body)]);
    const batching = createClient<Schema>({ baseUrl: "http://cms.example.com", schema, fetch: batchFetch });
    const result = await batching.batch({ nav: batching.q.tree({ depth: 1, select: { heading: true } }), missing: batching.q.tree({ root: "nope" }) });
    const nav = unwrap(result.nav);
    expect(nav.items.map((i) => [i.id, i.depth, i.hasChildren])).toEqual([["0", 0, false]]);
    expect(nav.meta.treeVersion).toBe("7");
    expect(isProblem(result.missing)).toBe(true);
  });
});
