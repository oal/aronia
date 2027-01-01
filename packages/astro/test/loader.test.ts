import { spawn } from "node:child_process";
import { existsSync, readFileSync, rmSync } from "node:fs";
import { dirname, join } from "node:path";
import { fileURLToPath } from "node:url";
import { afterAll, describe, expect, expectTypeOf, it } from "vitest";
import type { LoaderContext } from "astro/loaders";
import { createClient, type Entry } from "@aronia-cms/client";
import { defineTemplates, type ResolvedPage, type TemplateProps } from "../src/index.js";
import { aroniaLoader, type AroniaPage } from "../src/loader.js";
import { FakeCms } from "./fake-cms.js";

type Page = Entry<"landingPage", { heading: string; author: { id: string; sys: { title: string | null } } | null }>;
interface Schema {
  types: { landingPage: Page };
  pageTypes: "landingPage";
  sites: { main: { locales: "en" } };
}

/** The runtime schema the generated module exports, with a hash the fingerprint can notice changing. */
function schemaFor(hash: string) {
  return {
    hash,
    sites: { main: { locales: ["en"], defaultLocale: "en" } },
    types: {
      landingPage: { kind: "page", fields: { heading: { kind: "text" }, author: { kind: "ref", targets: ["author"] } } },
      author: { kind: "entry", fields: { name: { kind: "text" } } },
    },
  };
}

/** The store and meta Astro keeps between builds, in memory. */
function contextFor() {
  const entries = new Map<string, { id: string; data: Record<string, unknown>; digest?: string | number }>();
  const meta = new Map<string, string>();
  const logs: string[] = [];
  const context = {
    collection: "pages",
    store: {
      get: (key: string) => entries.get(key),
      entries: () => [...entries],
      set: (entry: { id: string; data: Record<string, unknown>; digest?: string | number }) => (entries.set(entry.id, entry), true),
      keys: () => [...entries.keys()],
      delete: (key: string) => void entries.delete(key),
      clear: () => entries.clear(),
      has: (key: string) => entries.has(key),
    },
    meta: { get: (key: string) => meta.get(key), set: (key: string, value: string) => void meta.set(key, value), delete: (key: string) => void meta.delete(key), has: (key: string) => meta.has(key) },
    logger: { info: (m: string) => logs.push(m), warn: (m: string) => logs.push(m), error: (m: string) => logs.push(m), debug: () => {} },
    generateDigest: (data: unknown) => JSON.stringify(data).length,
  } as unknown as LoaderContext;
  const pages = () => [...entries.values()].map((e) => e.data as unknown as AroniaPage<Schema>);
  return { context, pages, logs, meta };
}

function site(): FakeCms {
  const cms = new FakeCms();
  cms.author("0195-kari", "Kari");
  cms.put({ id: "0195-home", path: "/", heading: "Welcome", author: "0195-kari" });
  cms.put({ id: "0195-about", path: "/about", heading: "About" });
  cms.put({ id: "0195-old", path: "/old", heading: "Old news" });
  return cms;
}

describe("aroniaLoader", () => {
  it("loads every route the first time, then only what the change feed names", async () => {
    const cms = site();
    const loader = aroniaLoader({ client: createClient<Schema>({ baseUrl: "https://cms.example.com", site: "main", fetch: cms.fetch }) });
    const { context, pages } = contextFor();
    await loader.load(context);
    expect(pages().map((p) => p.path).sort()).toEqual(["/", "/about", "/old"]);
    expect(pages().find((p) => p.path === "/")?.page.entry.fields.author?.sys.title).toBe("Kari");
    expect(cms.requests.filter((r) => r.startsWith("/api/query/v1/sites/main/routes"))).toHaveLength(1);

    // A page renamed and moved, one taken down, one published, and an author whose name a page shows.
    cms.requests.length = 0;
    cms.put({ id: "0195-about", path: "/about-us", heading: "About us" });
    cms.remove("0195-old");
    cms.put({ id: "0195-news", path: "/news", heading: "News" });
    cms.author("0195-kari", "Kari Nordmann");
    await loader.load(context);
    expect(pages().map((p) => `${p.path} ${p.page.entry.fields.heading}`).sort()).toEqual(["/ Welcome", "/about-us About us", "/news News"]);
    expect(pages().find((p) => p.path === "/")?.page.entry.fields.author?.sys.title).toBe("Kari Nordmann");
    expect(cms.requests.some((r) => r.includes("/routes"))).toBe(false);
    expect(cms.requests.filter((r) => r.startsWith("/api/query/v1/feed")).every((r) => r.includes("since="))).toBe(true);

    // Nothing changed: nothing is resolved.
    cms.requests.length = 0;
    await loader.load(context);
    expect(cms.requests.filter((r) => r.includes("/resolve"))).toHaveLength(0);
  });

  it("starts a first load at the end of the feed in one request", async () => {
    const cms = site();
    const loader = aroniaLoader({ client: createClient<Schema>({ baseUrl: "https://cms.example.com", site: "main", fetch: cms.fetch }) });
    const { context, pages } = contextFor();
    await loader.load(context);
    const feeds = cms.requests.filter((r) => r.startsWith("/api/query/v1/feed"));
    expect(feeds).toHaveLength(1);
    expect(feeds[0]).toContain("since=latest");
    expect(pages().map((p) => p.path).sort()).toEqual(["/", "/about", "/old"]);
  });

  it("does not retry a latest request that failed for another usage reason", async () => {
    const cms = site();
    cms.latestSupported = false;
    cms.latestErrorReason = "badCursor";
    const loader = aroniaLoader({ client: createClient<Schema>({ baseUrl: "https://cms.example.com", site: "main", fetch: cms.fetch }) });
    const { context } = contextFor();
    await expect(loader.load(context)).rejects.toMatchObject({ code: "usage", reason: "badCursor" });
    expect(cms.requests.filter((r) => r.startsWith("/api/query/v1/feed"))).toHaveLength(1);
  });

  it("falls back to draining the feed when the host doesn't know latest", async () => {
    const cms = site();
    cms.latestSupported = false;
    cms.pageSize = 2;
    const loader = aroniaLoader({ client: createClient<Schema>({ baseUrl: "https://cms.example.com", site: "main", fetch: cms.fetch }) });
    const { context, pages } = contextFor();
    await loader.load(context);
    const feeds = cms.requests.filter((r) => r.startsWith("/api/query/v1/feed"));
    expect(feeds.length).toBeGreaterThan(1);
    expect(feeds[0]).toContain("since=latest");
    expect(feeds.some((r) => !r.includes("since="))).toBe(true);
    expect(pages().map((p) => p.path).sort()).toEqual(["/", "/about", "/old"]);

    // The cursor the old host gave is followed as before.
    cms.requests.length = 0;
    cms.put({ id: "0195-news", path: "/news", heading: "News" });
    await loader.load(context);
    expect(cms.requests.some((r) => r.includes("/routes"))).toBe(false);
    expect(pages().map((p) => p.path).sort()).toEqual(["/", "/about", "/news", "/old"]);
  });

  it("leaves members-only pages out of a static build and names them in its output", async () => {
    const cms = site();
    cms.put({ id: "0195-members", path: "/members", heading: "Members", restricted: true });
    const loader = aroniaLoader({ client: createClient<Schema>({ baseUrl: "https://cms.example.com", site: "main", fetch: cms.fetch }) });
    const { context, pages, logs } = contextFor();
    await loader.load(context);
    expect(pages().map((p) => p.path).sort()).toEqual(["/", "/about", "/old"]);
    expect(logs.some((m) => m.includes("1 members-only pages left out: en:/members"))).toBe(true);

    // A public page made members-only: the next load takes it out.
    cms.put({ id: "0195-about", path: "/about", heading: "About", restricted: true });
    await loader.load(context);
    expect(pages().map((p) => p.path).sort()).toEqual(["/", "/old"]);
  });

  for (const named of [false, true]) {
    it(`keeps and re-paths every descendant when a parent's route changes (descendants ${named ? "named" : "not named"} by the feed)`, async () => {
      const cms = site();
      cms.put({ id: "0195-docs", path: "/docs", heading: "Docs" });
      cms.put({ id: "0195-start", path: "/docs/start", heading: "Start", parent: "0195-docs" });
      cms.put({ id: "0195-deep", path: "/docs/start/deep", heading: "Deep", parent: "0195-start" });
      const loader = aroniaLoader({ client: createClient<Schema>({ baseUrl: "https://cms.example.com", site: "main", fetch: cms.fetch }) });
      const { context, pages } = contextFor();
      await loader.load(context);
      expect(pages().map((p) => p.path).sort()).toEqual(["/", "/about", "/docs", "/docs/start", "/docs/start/deep", "/old"]);

      // The parent's slug changes: its descendants move with it, and their old paths redirect.
      cms.put({ id: "0195-docs", path: "/guides", heading: "Guides" });
      cms.redirects.set("/docs", "/guides");
      cms.repath("0195-start", "/guides/start", named);
      cms.repath("0195-deep", "/guides/start/deep", named);
      await loader.load(context);
      expect(pages().map((p) => `${p.path} ${p.page.entry.fields.heading}`).sort()).toEqual(
        ["/ Welcome", "/about About", "/guides Guides", "/guides/start Start", "/guides/start/deep Deep", "/old Old news"]);
    });
  }

  it("follows the feed over several responses when one change names more entries than a response holds", async () => {
    const cms = site();
    cms.put({ id: "0195-docs", path: "/docs", heading: "Docs" });
    const children = Array.from({ length: 10 }, (_, i) => `0195-child-${i}`);
    for (const [i, id] of children.entries()) cms.put({ id, path: `/docs/page-${i}`, heading: `Page ${i}`, parent: "0195-docs" });
    const loader = aroniaLoader({ client: createClient<Schema>({ baseUrl: "https://cms.example.com", site: "main", fetch: cms.fetch }) });
    const { context, pages } = contextFor();
    await loader.load(context);

    // One slug change moves ten pages; the host names three entries per response (its cursor resumes inside the event).
    cms.pageSize = 3;
    cms.requests.length = 0;
    cms.put({ id: "0195-docs", path: "/guides", heading: "Guides" });
    cms.redirects.set("/docs", "/guides");
    for (const [i, id] of children.entries()) cms.repath(id, `/guides/page-${i}`, true);
    await loader.load(context);
    expect(cms.requests.filter((r) => r.startsWith("/api/query/v1/feed")).length).toBeGreaterThanOrEqual(4);
    expect(pages().filter((p) => p.id.startsWith("0195-child-")).map((p) => p.path).sort()).toEqual(children.map((_, i) => `/guides/page-${i}`).sort());
    expect(pages().find((p) => p.id === "0195-docs")?.path).toBe("/guides");
  });

  it("reads every route again when the host refuses the stored cursor (a database reset)", async () => {
    const cms = site();
    const loader = aroniaLoader({ client: createClient<Schema>({ baseUrl: "https://cms.example.com", site: "main", fetch: cms.fetch }) });
    const { context, pages, logs } = contextFor();
    await loader.load(context);
    cms.epoch = "b";
    cms.remove("0195-old");
    await loader.load(context);
    expect(pages().map((p) => p.path).sort()).toEqual(["/", "/about"]);
    expect(logs.some((l) => l.includes("refused the stored cursor"))).toBe(true);
  });

  it("resolves every page with the loader's select, in full and incremental loads", async () => {
    const cms = site();
    const select = { heading: true } as const;
    const client = createClient<Schema>({ baseUrl: "https://cms.example.com", site: "main", fetch: cms.fetch, schema: schemaFor("sha256:a") });
    const loader = aroniaLoader({ client, select });
    const { context, pages } = contextFor();
    await loader.load(context);
    const selects = () =>
      cms.requests
        .filter((r) => r.includes("/resolve"))
        .map((r) => new URL(r, "https://cms.example.com").searchParams.get("select"));
    expect(selects()).toHaveLength(3);
    expect(selects().every((s) => s === "heading")).toBe(true);
    expect(pages()).toHaveLength(3);

    cms.requests.length = 0;
    cms.put({ id: "0195-about", path: "/about", heading: "About us" });
    await loader.load(context);
    expect(selects().length).toBeGreaterThan(0);
    expect(selects().every((s) => s === "heading")).toBe(true);
    expect(pages().find((p) => p.path === "/about")?.page.entry.fields.heading).toBe("About us");
  });

  it("reads every route again when the select or schema hash changes, and only then", async () => {
    const cms = site();
    const select = { heading: true } as const;
    const { context, logs, meta } = contextFor();
    const client = (hash: string) =>
      createClient<Schema>({ baseUrl: "https://cms.example.com", site: "main", fetch: cms.fetch, schema: schemaFor(hash) });
    const routesRead = () => cms.requests.some((r) => r.includes("/routes"));

    await aroniaLoader({ client: client("sha256:a"), select }).load(context);
    cms.requests.length = 0;
    // The same select and schema: the feed is enough.
    await aroniaLoader({ client: client("sha256:a"), select }).load(context);
    expect(routesRead()).toBe(false);

    // A different select.
    cms.requests.length = 0;
    await aroniaLoader({ client: client("sha256:a"), select: { "*": true } as const }).load(context);
    expect(routesRead()).toBe(true);
    expect(logs.some((l) => l.includes("select, types, locale or schema changed"))).toBe(true);

    // A different schema hash.
    cms.requests.length = 0;
    await aroniaLoader({ client: client("sha256:b"), select: { "*": true } as const }).load(context);
    expect(routesRead()).toBe(true);

    // A store written by an older version has the feed cursor but no fingerprint: one full load, then incremental.
    for (const key of [...meta.keys()]) {
      if (!key.startsWith("feed:")) meta.delete(key);
    }
    cms.requests.length = 0;
    logs.length = 0;
    await aroniaLoader({ client: client("sha256:b"), select: { "*": true } as const }).load(context);
    expect(routesRead()).toBe(true);
    expect(logs.some((l) => l.includes("no loader fingerprint"))).toBe(true);
    cms.requests.length = 0;
    await aroniaLoader({ client: client("sha256:b"), select: { "*": true } as const }).load(context);
    expect(routesRead()).toBe(false);
  });

  it("types the stored page as the select returns it, for templates declared with that select", () => {
    const pageSelect = { heading: true } as const;
    const templates = defineTemplates<Schema, typeof pageSelect>()({
      landingPage: {
        component: (props: TemplateProps<Schema, "landingPage", typeof pageSelect>) => props.entry.fields.heading,
      },
    });
    expectTypeOf<AroniaPage<Schema, typeof pageSelect>["page"]>().toEqualTypeOf<ResolvedPage<Schema, typeof pageSelect>>();
    expectTypeOf<AroniaPage<Schema, typeof pageSelect>["page"]>().toEqualTypeOf<Parameters<typeof templates.landingPage.component>[0]["page"]>();
  });
});

describe("a static Astro build over the loader", () => {
  const root = join(dirname(fileURLToPath(import.meta.url)), "fixture");
  const runner = join(dirname(fileURLToPath(import.meta.url)), "build-fixture.mjs");
  const cms = site();
  let server: { close(): void } | undefined;
  afterAll(() => {
    server?.close();
    rmSync(join(root, "dist"), { recursive: true, force: true });
    rmSync(join(root, "node_modules"), { recursive: true, force: true });
    rmSync(join(root, ".astro"), { recursive: true, force: true });
  });

  // In another process, and awaited without blocking: the fake Query API answers from this one.
  const build = (url: string) =>
    new Promise<void>((resolve, reject) => {
      const child = spawn(process.execPath, [runner, root], { env: { ...process.env, ARONIA_URL: url, ASTRO_TELEMETRY_DISABLED: "1" } });
      let output = "";
      child.stdout.on("data", (d: Buffer) => (output += d.toString()));
      child.stderr.on("data", (d: Buffer) => (output += d.toString()));
      child.on("close", (code) => (code === 0 ? resolve() : reject(new Error(`astro build failed:\n${output}`))));
    });
  const html = (path: string) => readFileSync(join(root, "dist", path, "index.html"), "utf8");

  const asset = (name: string) => readFileSync(join(root, "dist", "_astro", name), "utf8");
  /** The JavaScript a page loads: its module scripts, inline or not, and everything they import statically. */
  const scriptsOf = (page: string) => {
    const loaded = new Map<string, string>();
    const follow = (code: string): string => {
      for (const [, name] of code.matchAll(/(?:from|import)\s*["'`]\.\/([^"'`]+)["'`]/g)) {
        if (loaded.has(name!)) continue;
        loaded.set(name!, "");
        loaded.set(name!, follow(asset(name!)));
      }
      return code;
    };
    const own = [...page.matchAll(/<script type="module"(?: src="\/_astro\/([^"]+)")?[^>]*>(.*?)<\/script>/gs)].map(([, src, code]) => follow(src ? asset(src) : code!));
    expect(own).not.toHaveLength(0);
    return [...own, ...loaded.values()].join("\n");
  };

  it("builds a page per route, then rebuilds from the change feed", async () => {
    rmSync(join(root, "node_modules"), { recursive: true, force: true });
    const listening = await cms.listen();
    server = listening.server;
    await build(listening.url);
    expect(html("")).toContain("<h1>Welcome</h1>");
    expect(html("")).toContain('<p class="author">Kari</p>');
    expect(html("")).toContain('<div class="body"><p>About Welcome.</p><figure class="code" data-language="ts"><pre><code class="language-ts">let x = 1 &lt; 2;</code></pre></figure></div>');
    expect(html("")).toContain('<link rel="canonical" href="/">');
    // The component lists (views.astro), in preview and not.
    const main = (page: string) => /<main>(.*)<\/main>/s.exec(html(page))![1]!.replace(/\s*\n\s*/g, "");
    // The statistics components: a view of the page's entry, the missing page, a page of results; nothing in a preview.
    const result = '<a href="/" data-aronia-entry="0195-home">Home</a>';
    const elements = (page: string) => main(page).replace(/<script.*?<\/script>/g, "").replace(/> </g, "><").trim();
    const search = `<aronia-search term="a <b>" locale="en" results="2">${result}</aronia-search>`;
    expect(elements("statistics/page")).toBe(`<aronia-statistics entry="0195-home" locale="en"></aronia-statistics><aronia-statistics missing="true"></aronia-statistics>${search}`);
    expect(elements("statistics/none")).toBe(`<aronia-statistics missing="true"></aronia-statistics>${search}`);
    expect(elements("statistics/gone")).toBe(search);
    expect(elements("statistics/preview")).toBe(result);
    const statistics = scriptsOf(html("statistics/page"));
    expect(statistics).toContain("/__aronia/collect");
    expect(statistics).toContain("aronia-search");
    expect(statistics).not.toContain("Bearer");
    expect(main("views/preview")).toBe(
      '<section><h2 data-aronia="a1:en:sections[k:h].headline">Hi</h2></section>' +
        '<q id="q" data-aronia="shared:nb:text">So<span class="page">a1</span></q>' +
        '<section><h2 data-aronia="a1:en:sections[k:n].headline">Outer</h2><q id="in" data-aronia="a1:en:sections[k:n].inner[k:in].text">So<span class="page">a1</span></q></section>' +
        '<q id="b" data-aronia="a1:en:box.text">So<span class="page">a1</span></q>' +
        '<section data-tone="object"><h2 data-aronia="a1:en:sections[k:h].headline">Hi</h2></section>' +
        '<q data-tone="object" id="q" data-aronia="shared:nb:text">So</q>' +
        '<section data-tone="object"><h2 data-aronia="a1:en:sections[k:n].headline">Outer</h2></section>' +
        '<section data-tone="fn-hero"><h2 data-aronia="a1:en:sections[k:h].headline">Hi</h2></section>' +
        '<q data-tone="fn-quote" id="q" data-aronia="shared:nb:text">So</q>' +
        '<section data-tone="fn-hero"><h2 data-aronia="a1:en:sections[k:n].headline">Outer</h2></section>' +
        '<q data-tone="item" id="b" data-aronia="a1:en:box.text">So</q>' +
        '<div class="loop"><section><h2 data-aronia="a1:en:sections[k:h].headline">Hi</h2></section></div>' +
        '<p>Text</p><q id="r" data-aronia="a1:en:body[k:r].text">So<span class="page">a1</span></q>' +
        '<p>Text</p><q id="r">So<span class="page">a1</span></q>',
    );
    expect(main("views/live")).toBe(main("views/preview").replace(/ data-aronia="[^"]*"/g, ""));
    // Field hints in preview only (hints/preview against hints/live): the shared render fixture's text and asset
    // hints, addressed in the entry, in a shared component (the page's hint map carried through its edit) and in rich
    // text; nothing outside preview, no inline style.
    const hints = main("hints/preview");
    const render = JSON.parse(readFileSync(join(dirname(fileURLToPath(import.meta.url)), "../../../tests/fixtures/hints/render.json"), "utf8")) as {
      entry: { id: string };
      cases: { path: string; attributes: Record<string, string>; text: string }[];
    };
    for (const c of render.cases) {
      const a = c.attributes;
      const expected = `<span class="${a.class}" data-aronia="${a["data-aronia"]!.replace(render.entry.id, "a1")}" data-aronia-hint data-kind="${a["data-kind"]}" role="${a.role}" aria-label="${a["aria-label"]}">${c.text}</span>`;
      expect(hints, c.path).toContain(expected);
    }
    for (const [address, label, placeholder, kind] of [
      ["shared:nb:text", "Quotation", "Say it", "text"],
      ["a1:en:body[k:r].text", "Quotation", "Say it in the text", "text"],
    ] as const) {
      expect(hints).toContain('class="aronia-hint"');
      expect(hints).toContain(`data-aronia="${address}"`);
      expect(hints).toContain(`data-kind="${kind}"`);
      expect(hints).toContain('role="note"');
      expect(hints).toContain(`aria-label="${label}: ${placeholder}"`);
      expect(hints).toContain(`>${placeholder}</span>`);
    }
    // Each hint carries the marker the overlay looks for (Astro prints the boolean attribute without a value).
    expect(hints.match(/data-aronia-hint(?=[ >])/g)?.length ?? 0).toBeGreaterThanOrEqual(4);
    expect(hints).not.toContain("style=");
    const live = main("hints/live");
    expect(live).not.toContain("aronia-hint");
    expect(live).not.toContain("data-aronia");
    expect(live).not.toContain("style=");
    // Without the middleware (no locals): the page template leaves the locals alone and pageOf answers null.
    expect(main("views/bare")).toBe(main("views/live").replaceAll('<span class="page">a1</span>', '<span class="page">none</span>'));
    // The structured data: one script, only for the head with absolute URLs, and nothing in it ends the script.
    const scripts = [...html("").matchAll(/<script type="application\/ld\+json">(.*?)<\/script>/gs)];
    expect(scripts).toHaveLength(1);
    expect(JSON.parse(scripts[0]![1]!)["@graph"][1]).toMatchObject({ "@type": "WebPage", "@id": "https://www.example.com/", name: "</script><b>" });
    expect(html("")).toMatch(/<picture class="hero-picture"><source type="image\/avif" srcset="[^"]+fmt=avif 750w"/);
    // An editing attribute passed to the image lands on its <img>, so the preview can outline and open the field.
    expect(html("")).toMatch(/<img class="[^"]*" data-aronia="fixture:en:hero"|<img data-aronia="fixture:en:hero"/);
    expect(html("")).toContain('<meta property="og:title" content="Welcome"');
    expect(html("")).toContain('<meta property="og:type" content="website"');
    expect(html("")).toContain('<meta property="og:url" content="/"');
    expect(html("head")).toContain('<meta property="og:image" content="https://www.example.com/share.jpg"');
    expect(html("head")).toContain('<meta property="og:image:alt" content="A lake"');
    expect(html("head")).toContain('<meta property="og:image:width" content="800"');
    expect(html("head")).toContain('<meta property="og:image:height" content="600"');
    expect(html("head")).toContain('<meta name="twitter:card" content="summary_large_image"');
    expect(html("about")).toContain("<h1>About</h1>");
    expect(html("old")).toContain("<h1>Old news</h1>");
    // A picture marked decorative renders alt="" (printed as an empty alt attribute) even when the asset has alt text.
    expect(html("decorative")).toMatch(/<img alt(?=[ >])/);
    expect(html("decorative")).not.toContain('alt="A lake"');

    // Without a preview session the page loads a small script; the overlay is a chunk only a dynamic import reaches.
    expect(html("")).not.toContain("<aronia-preview");
    const sent = scriptsOf(html(""));
    expect(sent.includes("aronia-preview-badge")).toBe(false);
    expect(sent.length).toBeLessThan(3000);
    const lazy = [...sent.matchAll(/import\(\s*["'`]\.\/([^"'`]+)["'`]\s*\)/g)].map((m) => asset(m[1]!));
    expect(lazy.some((chunk) => chunk.includes("aronia-preview-badge"))).toBe(true);

    cms.requests.length = 0;
    cms.put({ id: "0195-about", path: "/about", heading: "About us" });
    cms.remove("0195-old");
    cms.author("0195-kari", "Kari Nordmann");
    await build(listening.url);
    expect(html("about")).toContain("<h1>About us</h1>");
    expect(existsSync(join(root, "dist", "old"))).toBe(false);
    expect(html("")).toContain('<p class="author">Kari Nordmann</p>');
    expect(cms.requests.some((r) => r.includes("/routes"))).toBe(false);
  }, 120_000);
});
