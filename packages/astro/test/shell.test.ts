// The page shell (docs/spec/07-frontend.md#per-framework): started beside `resolvePage` and read once by `readShell`.
import { describe, expect, expectTypeOf, it } from "vitest";
import type { APIContext } from "astro";
import {
  AroniaError,
  createClient,
  isAroniaError,
  isProblem,
  unwrap,
  type AroniaClient,
  type BatchProblem,
  type BatchResult,
  type Entry,
  type Query,
  type Site,
} from "@aronia-cms/client";
import {
  aroniaMiddleware,
  defineShell,
  readShell,
  resolvePage,
  type AroniaLocals,
  type AroniaMiddlewareOptions,
  type PageContext,
} from "../src/index.js";

type Page = Entry<"landingPage", { heading: string }, "en" | "nb">;
type Menu = Entry<"menu", { name: string }, "en" | "nb">;
interface Schema {
  types: { landingPage: Page; menu: Menu };
  pageTypes: "landingPage";
  sites: { main: { locales: "en" | "nb" }; docs: { locales: "en" | "nb" } };
  singletons: { menu: true };
}
const schema = {
  hash: "sha256:test",
  sites: { main: { locales: ["en", "nb"], defaultLocale: "en" }, docs: { locales: ["en", "nb"], defaultLocale: "en" } },
} as const;

const mainSite: Site = {
  id: "main",
  locales: ["en", "nb"],
  defaultLocale: "en",
  urlStrategy: "localePrefixExceptDefault",
  origin: "https://www.example.com",
  origins: { en: "https://www.example.com", nb: "https://www.example.com" },
  indexable: true,
};
const docsSite: Site = {
  id: "docs",
  locales: ["en", "nb"],
  defaultLocale: "en",
  urlStrategy: "localePrefixExceptDefault",
  origin: "https://docs.example.org",
  origins: { en: "https://docs.example.org", nb: "https://docs.example.org" },
  indexable: true,
};
const hostsSite: Site = {
  id: "main",
  locales: ["en", "nb"],
  defaultLocale: "en",
  urlStrategy: "hostPerLocale",
  origin: "https://www.example.com",
  origins: { en: "https://www.example.com", nb: "https://www.example.no" },
  indexable: true,
};

const mainShell = defineShell<Schema>()(({ q, locale }) => ({
  main: q.singleton("menu", { key: "main", locale }),
}));
const twoMenus = defineShell<Schema>()(({ q, locale }) => ({
  main: q.singleton("menu", { key: "main", locale }),
  footer: q.singleton("menu", { key: "footer", locale }),
}));

function menu(locale: string, name: string): Menu {
  return {
    id: `menu-${locale}`,
    type: "menu",
    locale: locale as "en" | "nb",
    sys: { site: "main", version: "1", status: "published", title: name, url: null, alternates: {}, createdAt: "", updatedAt: "", publishedAt: "", firstPublishedAt: "", parent: null, requestedLocale: locale as "en" | "nb" },
    fields: { name },
  };
}

function nameOf(value: Menu | BatchProblem | undefined): string {
  return value !== undefined && !isProblem(value) ? value.fields.name : "";
}

function entryResponse(site: string, routeLocale: string, path: string, options: { entryLocale?: string; heading?: string } = {}): Response {
  const entryLocale = options.entryLocale ?? routeLocale;
  const id = `0195-${site}`;
  const tags = [`e:${id}`, `r:${site}:${routeLocale}`];
  return Response.json(
    {
      kind: "entry",
      entry: {
        id,
        type: "landingPage",
        locale: entryLocale,
        sys: {
          site, version: "1", status: "published", title: options.heading ?? `${routeLocale} page`, url: path, alternates: {},
          createdAt: "", updatedAt: "", publishedAt: "", firstPublishedAt: "", parent: null, requestedLocale: entryLocale, locale: entryLocale,
        },
        fields: { heading: options.heading ?? `${routeLocale} page` },
      },
      route: { site, locale: routeLocale, path },
      breadcrumbs: [],
      meta: { cacheTags: tags },
    },
    { headers: { "Cache-Tag": tags.join(",") } },
  );
}

function localeOfFakePath(path: string, site: Site): string {
  const [, first = ""] = path.split("/");
  if (site.urlStrategy === "localePrefix") return site.locales.includes(first) ? first : site.defaultLocale;
  if (site.urlStrategy === "localePrefixExceptDefault") return first !== site.defaultLocale && site.locales.includes(first) ? first : site.defaultLocale;
  return site.defaultLocale;
}

type BatchQueries = Record<string, Record<string, Record<string, unknown>>>;
interface Recorded {
  kind: "batch" | "resolve" | "resolveUrl" | "site" | "sites" | "preview";
  url: URL;
  request: Request;
  queries?: BatchQueries;
}

interface FakeOptions {
  sites?: Record<string, Site>;
  previewToken?: string;
  adminOrigin?: string;
  resolve?: (url: URL, request: Request, site: string) => Response | Promise<Response>;
  resolveUrl?: (url: URL, request: Request) => Response | Promise<Response>;
  batch?: (queries: BatchQueries, request: Request) => Response | Promise<Response>;
}

function fakeCms(options: FakeOptions = {}) {
  const sites = options.sites ?? { main: mainSite };
  const calls: Recorded[] = [];
  const fetch: typeof globalThis.fetch = async (input, init) => {
    const request = new Request(input, init);
    const url = new URL(request.url);
    const path = url.pathname.replace(/^\/api\/query\/v1/, "");
    if (path === "/preview") {
      calls.push({ kind: "preview", url, request });
      const ok = options.previewToken !== undefined && request.headers.get("authorization") === `Bearer ${options.previewToken}`;
      return ok
        ? Response.json({ kind: "preview", site: "main", changesets: [], shared: true, expiresAt: null, ...(options.adminOrigin ? { adminOrigin: options.adminOrigin } : {}) })
        : Response.json({ code: "unauthenticated", reason: "invalidToken", title: "No", status: 401 }, { status: 401 });
    }
    if (path === "/sites") {
      calls.push({ kind: "sites", url, request });
      return Response.json({ items: Object.values(sites) });
    }
    const one = /^\/sites\/([^/]+)$/.exec(path);
    if (one) {
      calls.push({ kind: "site", url, request });
      const site = sites[decodeURIComponent(one[1]!)];
      return site === undefined
        ? Response.json({ code: "not_found", reason: "site", title: "Not found", status: 404 }, { status: 404 })
        : Response.json(site);
    }
    const resolveOne = /^\/sites\/([^/]+)\/resolve$/.exec(path);
    if (resolveOne) {
      const site = decodeURIComponent(resolveOne[1]!);
      calls.push({ kind: "resolve", url, request });
      if (options.resolve) return options.resolve(url, request, site);
      const resolvePath = url.searchParams.get("path") ?? "/";
      if (resolvePath === "/missing") return Response.json({ code: "not_found", reason: "route", title: "Not found", status: 404 }, { status: 404, headers: { "Cache-Tag": "r:main:en" } });
      if (resolvePath === "/old") {
        return Response.json(
          { kind: "redirect", location: "/", status: 301, meta: { cacheTags: ["r:main:en"] } },
          { headers: { "Cache-Tag": "r:main:en" } },
        );
      }
      const siteConfig = sites[site]!;
      const routeLocale = url.searchParams.get("locale") ?? localeOfFakePath(resolvePath, siteConfig);
      return entryResponse(site, routeLocale, resolvePath);
    }
    if (path === "/resolve") {
      calls.push({ kind: "resolveUrl", url, request });
      if (options.resolveUrl) return options.resolveUrl(url, request);
      return Response.json({ code: "not_found", reason: "host", title: "Not found", status: 404 }, { status: 404 });
    }
    if (path === "/batch") {
      const raw = url.searchParams.get("q") ?? (await request.text());
      const queries = JSON.parse(raw) as BatchQueries;
      calls.push({ kind: "batch", url, request, queries });
      if (options.batch) return options.batch(queries, request);
      const result: Record<string, unknown> = {};
      const tags: string[] = [];
      for (const [name, entry] of Object.entries(queries)) {
        const singleton = entry["singleton"] as { site: string; type: string; locale?: string } | undefined;
        if (singleton !== undefined) {
          const locale = singleton.locale ?? "en";
          result[name] = menu(locale, `${singleton.site} ${locale} menu`);
          tags.push(`m:${name}:${locale}`);
        } else {
          result[name] = { items: [], next: null, meta: { treeVersion: "1" } };
        }
      }
      return Response.json({ ...result, meta: { cacheTags: tags } }, { headers: { "Cache-Tag": tags.join(",") } });
    }
    return Response.json({ code: "not_found", reason: "route", title: "Not found", status: 404 }, { status: 404 });
  };
  return { fetch, calls };
}

type Context = APIContext & { locals: { aronia?: AroniaLocals<Schema> } };

function contextFor(request: Request): Context {
  return { request, url: new URL(request.url), locals: {}, isPrerendered: false } as unknown as Context;
}

function clientFor(cms: ReturnType<typeof fakeCms>, overrides: { site?: "main" | "docs" | undefined; token?: string; visitor?: { groups: readonly string[] } | null } = {}): AroniaClient<Schema> {
  return createClient<Schema>({
    baseUrl: "https://cms.example.com",
    schema,
    fetch: cms.fetch,
    retries: 0,
    ...(overrides.site === undefined ? {} : { site: overrides.site }),
    ...(overrides.token === undefined ? {} : { token: overrides.token }),
    ...(overrides.visitor === undefined ? {} : { visitor: overrides.visitor }),
  });
}

async function through(
  cms: ReturnType<typeof fakeCms>,
  action: (context: Context) => Promise<Response>,
  options: { client?: AroniaClient<Schema>; request?: Request; url?: string; headers?: Record<string, string>; middleware?: Partial<AroniaMiddlewareOptions> } = {},
) {
  const request = options.request ?? new Request(options.url ?? "https://www.example.com/", options.headers === undefined ? {} : { headers: options.headers });
  const context = contextFor(request);
  const middleware = aroniaMiddleware(options.client ?? clientFor(cms, { site: "main" }), {
    baseUrl: "https://cms.example.com",
    fetch: cms.fetch,
    cache: null,
    statistics: false,
    revalidateSecret: "",
    ...options.middleware,
  });
  const response = (await middleware(context, () => action(context))) as Response;
  return { response, context, request };
}

const pageAction = (shell: typeof mainShell) => async (context: Context): Promise<Response> => {
  const result = await resolvePage(context, { shell });
  if (result.kind !== "page") return result.response;
  const answer = await readShell(context, shell);
  return new Response(`<h1>${result.page.entry.fields.heading}</h1><nav>${nameOf(answer.main)}</nav>`, { headers: { "content-type": "text/html" } });
};

function deferred<T = void>() {
  let resolve!: (value: T) => void;
  let reject!: (reason: unknown) => void;
  const promise = new Promise<T>((res, rej) => {
    resolve = res;
    reject = rej;
  });
  return { promise, resolve, reject };
}

const tick = () => new Promise<void>((resolve) => setImmediate(resolve));

describe("the Astro page shell", () => {
  it("starts the shell beside resolve and makes one batch for two readShell calls", async () => {
    const gate = deferred();
    const resolveStarted = deferred();
    let batchesBeforeResolve = 0;
    const cms = fakeCms({
      resolve: async (url, _request, site) => {
        batchesBeforeResolve = cms.calls.filter((call) => call.kind === "batch").length;
        resolveStarted.resolve();
        await gate.promise;
        return entryResponse(site, "en", url.searchParams.get("path") ?? "/");
      },
    });
    const running = through(cms, async (context) => {
      const result = await resolvePage(context, { shell: twoMenus });
      if (result.kind !== "page") return result.response;
      const first = await readShell(context, twoMenus);
      const second = await readShell(context, twoMenus);
      return new Response(`${result.page.entry.fields.heading}|${nameOf(first.main)}|${nameOf(second.main)}|${nameOf(second.footer)}`);
    });
    await resolveStarted.promise;
    expect(batchesBeforeResolve).toBe(1);
    gate.resolve();
    const { response } = await running;
    expect(await response.text()).toBe("en page|main en menu|main en menu|main en menu");
    expect(cms.calls.filter((call) => call.kind === "batch")).toHaveLength(1);
    expect(response.headers.get("Cache-Tag")).toContain("m:main:en");
    expect(response.headers.get("Cache-Tag")).toContain("m:footer:en");
  });

  it("makes one batch for the 404 page and its second pass", async () => {
    const cms = fakeCms();
    const first = await through(
      cms,
      async (context) => {
        const result = await resolvePage(context, { shell: mainShell });
        if (result.kind === "page") return new Response("unexpected page", { status: 500 });
        return result.response;
      },
      { url: "https://www.example.com/missing" },
    );
    expect(first.response.status).toBe(404);
    expect(first.response.body).toBeNull();
    expect(cms.calls.filter((call) => call.kind === "batch")).toHaveLength(1);

    const second = await through(
      cms,
      async (context) => {
        const answer = await readShell(context, mainShell);
        return new Response(nameOf(answer.main), { headers: { "content-type": "text/html" } });
      },
      { request: first.request },
    );
    expect(second.response.status).toBe(200);
    expect(await second.response.text()).toBe("main en menu");
    expect(cms.calls.filter((call) => call.kind === "batch")).toHaveLength(1);
    expect(second.context.locals.aronia?.tags.tags).toContain("m:main:en");
  });

  it("answers a shell whose queries are all left out without a batch, and drops undefined entries", async () => {
    const emptyShell = defineShell<Schema>()(() => ({ main: undefined }));
    const cms = fakeCms();
    const empty = await through(
      cms,
      async (context) => {
        const result = await resolvePage(context, { shell: emptyShell });
        if (result.kind !== "page") return result.response;
        return Response.json(await readShell(context, emptyShell));
      },
      {},
    );
    expect(await empty.response.json()).toEqual({ meta: { cacheTags: [] } });
    expect(cms.calls.filter((call) => call.kind === "batch")).toHaveLength(0);

    const partialShell = defineShell<Schema>()(({ q, locale }) => ({
      main: q.singleton("menu", { key: "main", locale }),
      footer: undefined,
    }));
    const partialCms = fakeCms();
    const partial = await through(
      partialCms,
      async (context) => {
        const result = await resolvePage(context, { shell: partialShell });
        if (result.kind !== "page") return result.response;
        const answer = await readShell(context, partialShell);
        return Response.json({ main: nameOf(answer.main), footer: answer.footer === undefined });
      },
      {},
    );
    expect(await partial.response.json()).toEqual({ main: "main en menu", footer: true });
    const batches = partialCms.calls.filter((call) => call.kind === "batch");
    expect(batches).toHaveLength(1);
    expect(Object.keys(batches[0]!.queries ?? {})).toEqual(["main"]);
  });

  it("throws unknownHost from readShell so a multi-site layout can render its 404 page", async () => {
    const cms = fakeCms({ sites: { main: mainSite, docs: docsSite } });
    const client = clientFor(cms, { site: undefined });
    const first = await through(
      cms,
      async (context) => {
        const result = await resolvePage(context, { shell: mainShell });
        if (result.kind === "page") return new Response("unexpected page", { status: 500 });
        return result.response;
      },
      { client, url: "https://web.internal/" },
    );
    expect(first.response.status).toBe(404);
    expect(cms.calls.filter((call) => call.kind === "batch")).toHaveLength(0);

    let seen: unknown = null;
    const second = await through(
      cms,
      async (context) => {
        try {
          await readShell(context, mainShell);
          return new Response("unexpected page", { status: 500 });
        } catch (error) {
          seen = error;
          if (isAroniaError(error, "not_found")) return new Response("Page not found", { status: 404 });
          throw error;
        }
      },
      { client, request: first.request },
    );
    expect(second.response.status).toBe(404);
    expect(await second.response.text()).toBe("Page not found");
    expect(seen).toBe(second.context.locals.aronia?.unknownHost);
    expect(isAroniaError(seen, "not_found")).toBe(true);
    expect((seen as AroniaError).reason).toBe("host");
    expect(cms.calls.filter((call) => call.kind === "batch")).toHaveLength(0);
  });

  it("gives a redirect no shell tags, even when the shell batch fails, and leaves no unhandled rejection", async () => {
    const unhandled: unknown[] = [];
    const onUnhandled = (reason: unknown) => unhandled.push(reason);
    process.on("unhandledRejection", onUnhandled);
    try {
      const cms = fakeCms({
        batch: () => Response.json({ title: "Failed", status: 503, code: "internal", reason: "unavailable", detail: null, hint: null, fix: null, errors: [] }, { status: 503, headers: { "Cache-Tag": "m:main:en" } }),
      });
      const { response } = await through(
        cms,
        async (context) => {
          const result = await resolvePage(context, { shell: mainShell });
          if (result.kind === "page") return new Response("unexpected page", { status: 500 });
          return result.response;
        },
        { url: "https://www.example.com/old" },
      );
      expect(response.status).toBe(301);
      expect(response.headers.get("Location")).toBe("/");
      expect(response.headers.get("Cache-Tag")).toBe("r:main:en");
      await tick();
      expect(unhandled).toEqual([]);
      expect(cms.calls.filter((call) => call.kind === "batch")).toHaveLength(1);
    } finally {
      process.off("unhandledRejection", onUnhandled);
    }
  });

  it("keeps a redirect's resolve tags and not a successful shell's", async () => {
    const cms = fakeCms();
    const { response } = await through(
      cms,
      async (context) => {
        const result = await resolvePage(context, { shell: mainShell });
        if (result.kind === "page") return new Response("unexpected page", { status: 500 });
        return result.response;
      },
      { url: "https://www.example.com/old" },
    );
    expect(response.status).toBe(301);
    expect(response.headers.get("Cache-Tag")).toBe("r:main:en");
    await tick();
    expect(response.headers.get("Cache-Tag")).toBe("r:main:en");
    expect(cms.calls.filter((call) => call.kind === "batch")).toHaveLength(1);
  });

  it("doesn't fail resolvePage when queries throw, and keeps it as the rejected answer", async () => {
    const unhandled: unknown[] = [];
    const onUnhandled = (reason: unknown) => unhandled.push(reason);
    process.on("unhandledRejection", onUnhandled);
    try {
      const broken = defineShell<Schema>()(() => {
        throw new Error("shell broke");
      });
      const cms = fakeCms();
      const { response } = await through(
        cms,
        async (context) => {
          const result = await resolvePage(context, { shell: broken });
          if (result.kind !== "page") return result.response;
          const rejected = await readShell(context, broken).then(
            () => null,
            (error: unknown) => error,
          );
          return new Response(`${result.page.entry.fields.heading}|${rejected instanceof Error ? rejected.message : "no error"}`);
        },
        {},
      );
      expect(await response.text()).toBe("en page|shell broke");
      await tick();
      expect(unhandled).toEqual([]);
    } finally {
      process.off("unhandledRejection", onUnhandled);
    }
  });

  it("rejects readShell for a failing batch but still tags the page", async () => {
    const cms = fakeCms({
      batch: () => Response.json({ title: "Unavailable", status: 503, code: "internal", reason: "unavailable", detail: null, hint: null, fix: null, errors: [] }, { status: 503, headers: { "Cache-Tag": "m:main:en" } }),
    });
    let failure: unknown = null;
    const { response, context } = await through(
      cms,
      async (context) => {
        const result = await resolvePage(context, { shell: mainShell });
        if (result.kind !== "page") return result.response;
        failure = await readShell(context, mainShell).then(
          () => null,
          (error: unknown) => error,
        );
        return new Response("failed", { headers: { "content-type": "text/html" } });
      },
      {},
    );
    expect(failure).toBeInstanceOf(AroniaError);
    expect(isAroniaError(failure, "internal")).toBe(true);
    expect(context.locals.aronia?.tags.tags).toContain("m:main:en");
    expect(response.headers.get("Cache-Tag")).toContain("m:main:en");
  });

  it("reads again in the right locale for a percent-encoded prefix, with only the right read's tags", async () => {
    const cms = fakeCms({
      resolve: (url, _request, site) => {
        const path = url.searchParams.get("path") ?? "/";
        if (path === "/%6Eb") return entryResponse(site, "nb", path, { heading: "nb page" });
        return entryResponse(site, "en", path);
      },
    });
    const { response } = await through(cms, pageAction(mainShell), { url: "https://www.example.com/%6Eb" });
    expect(await response.text()).toBe("<h1>nb page</h1><nav>main nb menu</nav>");
    const batches = cms.calls.filter((call) => call.kind === "batch");
    expect(batches).toHaveLength(2);
    expect(batches.map((call) => (call.queries?.["main"]?.["singleton"] as { locale?: string } | undefined)?.locale)).toEqual(["en", "nb"]);
    expect(response.headers.get("Cache-Tag")).toContain("m:main:nb");
    expect(response.headers.get("Cache-Tag")).not.toContain("m:main:en");
  });

  it("uses the address's locale for a page served through a fallback, not the entry's", async () => {
    for (const withShell of [true, false]) {
      const cms = fakeCms({
        resolve: (url, _request, site) => {
          const path = url.searchParams.get("path") ?? "/";
          if (path === "/nb/fallback") return entryResponse(site, "nb", path, { entryLocale: "en", heading: "Fallback" });
          return entryResponse(site, "en", path);
        },
      });
      const { response } = await through(
        cms,
        async (context) => {
          const result = await resolvePage(context, withShell ? { shell: mainShell } : {});
          if (result.kind !== "page") return result.response;
          const answer = await readShell(context, mainShell);
          return new Response(`${result.page.entry.locale}|${result.page.route.locale}|${nameOf(answer.main)}`);
        },
        { url: "https://www.example.com/nb/fallback" },
      );
      expect(await response.text()).toBe("en|nb|main nb menu");
      const batches = cms.calls.filter((call) => call.kind === "batch");
      expect(batches).toHaveLength(1);
      expect((batches[0]!.queries?.["main"]?.["singleton"] as { locale?: string } | undefined)?.locale).toBe("nb");
    }
  });

  it("works without resolvePage, as on a search page", async () => {
    const cms = fakeCms();
    const { response } = await through(
      cms,
      async (context) => {
        const answer = await readShell(context, mainShell);
        return new Response(nameOf(answer.main), { headers: { "content-type": "text/html" } });
      },
      { url: "https://www.example.com/nb/search" },
    );
    expect(await response.text()).toBe("main nb menu");
    const batches = cms.calls.filter((call) => call.kind === "batch");
    expect(batches).toHaveLength(1);
    expect((batches[0]!.queries?.["main"]?.["singleton"] as { locale?: string } | undefined)?.locale).toBe("nb");
    expect(cms.calls.some((call) => call.kind === "site")).toBe(true);
  });

  it("follows hostPerLocale: an origin starts the shell, an alias and an unknown host don't", async () => {
    const cms = fakeCms({
      sites: { main: hostsSite },
      resolveUrl: (url) => {
        const target = new URL(url.searchParams.get("url")!);
        if (target.host === "example.no") {
          return Response.json(
            { kind: "redirect", location: `https://www.example.no${target.pathname}`, status: 308, locale: "nb", meta: { cacheTags: ["r:main:nb"] } },
            { headers: { "Cache-Tag": "r:main:nb" } },
          );
        }
        return Response.json({ code: "not_found", reason: "host", title: "Not found", status: 404 }, { status: 404 });
      },
    });
    for (const [url, locale] of [["https://www.example.com/", "en"], ["https://www.example.no/nyheter", "nb"]] as const) {
      const before = cms.calls.length;
      const { response } = await through(cms, pageAction(mainShell), { url });
      expect(await response.text()).toBe(`<h1>${locale} page</h1><nav>main ${locale} menu</nav>`);
      const batches = cms.calls.slice(before).filter((call) => call.kind === "batch");
      expect(batches).toHaveLength(1);
      expect((batches[0]!.queries?.["main"]?.["singleton"] as { locale?: string } | undefined)?.locale).toBe(locale);
    }

    const aliasBefore = cms.calls.length;
    const alias = await through(cms, pageAction(mainShell), { url: "https://example.no/nyheter" });
    expect(alias.response.status).toBe(308);
    expect(alias.response.headers.get("Location")).toBe("https://www.example.no/nyheter");
    expect(cms.calls.slice(aliasBefore).filter((call) => call.kind === "batch")).toHaveLength(0);

    const unknownBefore = cms.calls.length;
    const unknown = await through(cms, pageAction(mainShell), { url: "https://web.internal/" });
    expect(unknown.response.status).toBe(404);
    expect(unknown.response.headers.get("Cache-Control")).toBe("no-store");
    expect(cms.calls.slice(unknownBefore).filter((call) => call.kind === "batch")).toHaveLength(0);
  });

  it("starts a hostPerLocale shell in the preview pane's named locale", async () => {
    const token = "arp_abcdefghijklmnop";
    const cms = fakeCms({ sites: { main: hostsSite }, previewToken: token });
    const { response } = await through(cms, pageAction(mainShell), {
      url: "https://www.example.com/?aronia_locale=nb",
      headers: { cookie: `aronia_preview=${token}` },
    });
    expect(await response.text()).toBe("<h1>nb page</h1><nav>main nb menu</nav>");
    const batches = cms.calls.filter((call) => call.kind === "batch");
    expect(batches).toHaveLength(1);
    expect((batches[0]!.queries?.["main"]?.["singleton"] as { locale?: string } | undefined)?.locale).toBe("nb");
  });

  it("binds the shell to the request's site when the app serves several", async () => {
    const cms = fakeCms({ sites: { main: mainSite, docs: docsSite } });
    const multiShell = defineShell<Schema>()(({ q, site, locale }) => ({
      main: q.singleton("menu", { key: site, locale }),
    }));
    const { response } = await through(
      cms,
      async (context) => {
        const result = await resolvePage(context, { shell: multiShell });
        if (result.kind !== "page") return result.response;
        const answer = await readShell(context, multiShell);
        return new Response(`${result.page.entry.fields.heading}|${nameOf(answer.main)}`);
      },
      { client: clientFor(cms), url: "https://docs.example.org/" },
    );
    expect(await response.text()).toBe("en page|docs en menu");
    const batches = cms.calls.filter((call) => call.kind === "batch");
    expect(batches).toHaveLength(1);
    expect((batches[0]!.queries?.["main"]?.["singleton"] as { site?: string; key?: string } | undefined)).toMatchObject({ site: "docs", key: "docs" });
  });

  it("puts the preview token and stega on the batch as on resolve", async () => {
    const token = "arp_abcdefghijklmnop";
    const admin = "https://cms.example.com";
    const cms = fakeCms({ previewToken: token, adminOrigin: admin });
    const { response } = await through(cms, pageAction(mainShell), {
      headers: { cookie: `aronia_preview=${token}; aronia_preview_admin=${encodeURIComponent(admin)}` },
    });
    expect(await response.text()).toContain("main en menu");
    const batch = cms.calls.find((call) => call.kind === "batch")!;
    const resolve = cms.calls.find((call) => call.kind === "resolve")!;
    for (const call of [batch, resolve]) {
      expect(call.request.headers.get("authorization")).toBe(`Bearer ${token}`);
      expect(call.request.headers.get("aronia-stega")).toBe("1");
    }
  });

  it("puts the visitor's groups on the batch as on resolve, and keeps each request's shell its own", async () => {
    const cms = fakeCms({
      batch: (queries, request) => {
        const visitor = request.headers.get("aronia-visitor-groups") ?? "none";
        const result: Record<string, unknown> = {};
        const tags: string[] = [];
        for (const [name, entry] of Object.entries(queries)) {
          const locale = ((entry["singleton"] as { locale?: string } | undefined)?.locale) ?? "en";
          result[name] = menu(locale, `menu:${visitor}`);
          tags.push(`m:${name}:${visitor}`);
        }
        return Response.json({ ...result, meta: { cacheTags: tags } }, { headers: { "Cache-Tag": tags.join(",") } });
      },
    });
    const visitor = (context: APIContext) => (context.request.headers.get("cookie") === "member" ? { groups: ["members"] } : null);
    const client = clientFor(cms, { token: "arr_server" });
    const visit = (cookie?: string) =>
      through(
        cms,
        async (context) => {
          const result = await resolvePage(context, { shell: mainShell });
          if (result.kind !== "page") return result.response;
          const answer = await readShell(context, mainShell);
          return new Response(`${result.page.entry.fields.heading}|${nameOf(answer.main)}`);
        },
        { client, headers: cookie === undefined ? {} : { cookie }, middleware: { visitor } },
      );

    const member = await visit("member");
    expect(await member.response.text()).toBe("en page|menu:members");
    expect(member.response.headers.get("Cache-Tag")).toContain("m:main:members");
    const publicVisit = await visit();
    expect(await publicVisit.response.text()).toBe("en page|menu:public");
    expect(publicVisit.response.headers.get("Cache-Tag")).toContain("m:main:public");

    const batches = cms.calls.filter((call) => call.kind === "batch");
    expect(batches).toHaveLength(2);
    expect(batches.map((call) => call.request.headers.get("aronia-visitor-groups"))).toEqual(["members", "public"]);
    const resolves = cms.calls.filter((call) => call.kind === "resolve");
    expect(resolves.map((call) => call.request.headers.get("aronia-visitor-groups"))).toEqual(["members", "public"]);
    for (const call of [...batches, ...resolves]) expect(call.request.headers.get("authorization")).toBe("Bearer arr_server");
  });

  it("types BatchResult entries and readShell's result by name", () => {
    expectTypeOf<BatchResult<{ one: Query<string, "singleton"> }>["one"]>().toEqualTypeOf<string | BatchProblem>();
    expectTypeOf<BatchResult<{ one?: Query<string, "singleton"> }>["one"]>().toEqualTypeOf<string | BatchProblem | undefined>();
    const conditionalObject = (main: boolean) => ({
      always: null as unknown as Query<string, "singleton">,
      ...(main ? { extra: null as unknown as Query<number, "singleton"> } : {}),
    });
    const conditional = {} as BatchResult<ReturnType<typeof conditionalObject>>;
    expectTypeOf(conditional.always).toEqualTypeOf<string | BatchProblem>();
    expectTypeOf(conditional.extra).toEqualTypeOf<number | BatchProblem | undefined>();

    const readRequired = () => readShell({} as PageContext<Schema>, mainShell);
    expectTypeOf<Awaited<ReturnType<typeof readRequired>>["main"]>().toEqualTypeOf<Menu | BatchProblem>();
    const optionalShell = defineShell<Schema>()(({ q, site }) => ({
      main: q.singleton("menu", { key: "main" }),
      ...(site === "main" ? { extra: q.singleton("menu", { key: "extra" }) } : {}),
    }));
    const readOptional = () => readShell({} as PageContext<Schema>, optionalShell);
    expectTypeOf<Awaited<ReturnType<typeof readOptional>>["main"]>().toEqualTypeOf<Menu | BatchProblem>();
    expectTypeOf<Awaited<ReturnType<typeof readOptional>>["extra"]>().toEqualTypeOf<Menu | BatchProblem | undefined>();

    expect(unwrap(menu("en", "Main")).fields.name).toBe("Main");
  });
});
