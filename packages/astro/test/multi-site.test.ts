// One Astro app serving two sites (docs/spec/07-frontend.md#which-site-and-locale): the middleware binds each request's
// client to its site (the request's host name, or the preview token's site in preview), and resolvePage reads it.
import { describe, expect, it, vi } from "vitest";
import type { APIContext } from "astro";
import { createClient, createTagCache, type Entry, type TagCache } from "@aronia-cms/client";
import { aroniaMiddleware, resolvePage, type AroniaLocals } from "../src/index.js";

type Page = Entry<"landingPage", { heading: string }>;
interface Schema {
  types: { landingPage: Page };
  pageTypes: "landingPage";
  sites: { main: { locales: "en" }; docs: { locales: "en" } };
}
const schema = { hash: "sha256:abc", sites: { main: { locales: ["en"], defaultLocale: "en" }, docs: { locales: ["en"], defaultLocale: "en" } } } as const;

const token = "arp_abcdefghijklmnop";
const origins: Record<string, string> = { main: "https://www.example.com", docs: "https://docs.example.org" };

/** A site's configured origins, or one origin shared by its locales. */
type FakeOrigins = Record<string, string | { origin: string | null; origins: Record<string, string> }>;

/** A CMS with two sites: resolve answers per site, the preview token is for `docs`. */
function fakeCms(bySite: FakeOrigins): typeof fetch {
  return async (input, init) => {
    const request = new Request(input, init);
    const url = new URL(request.url);
    const path = url.pathname.replace(/^\/api\/query\/v1/, "");
    const preview = request.headers.get("authorization") === `Bearer ${token}`;
    if (path === "/preview") {
      return preview
        ? Response.json({ kind: "preview", site: "docs", changesets: [], shared: true, expiresAt: null })
        : Response.json({ code: "unauthenticated", reason: "invalidToken", title: "No", status: 401 }, { status: 401 });
    }
    const site = (id: string) => {
      const given = bySite[id]!;
      const { origin, origins } = typeof given === "string" ? { origin: given, origins: { en: given } } : given;
      return { id, locales: Object.keys(origins), defaultLocale: Object.keys(origins)[0] ?? "en", urlStrategy: "singleLocale", origin, origins, indexable: true };
    };
    if (path === "/sites") return Response.json({ items: [site("main"), site("docs")], meta: { cacheTags: [] } });
    const one = /^\/sites\/(\w+)$/.exec(path);
    if (one) return Response.json({ ...site(one[1]!), meta: { cacheTags: [] } });
    if (path === "/resolve") return Response.json({ code: "not_found", reason: "host", title: "Not found", status: 404 }, { status: 404 });
    const resolve = /^\/sites\/(\w+)\/resolve$/.exec(path);
    if (resolve) {
      const id = resolve[1]!;
      const heading = `${id === "docs" ? "Docs" : "Main"}${preview ? " draft" : ""}`;
      return Response.json(
        { kind: "entry", entry: { id: `0195-${id}`, type: "landingPage", locale: "en", sys: { site: id, url: "/" }, fields: { heading } }, route: { site: id, locale: "en", path: "/" }, breadcrumbs: [], meta: { cacheTags: [`e:0195-${id}`] } },
        { headers: { "Cache-Tag": `e:0195-${id}` } },
      );
    }
    return Response.json({ code: "not_found", reason: "route", title: "Not found", status: 404 }, { status: 404 });
  };
}

const cms = fakeCms(origins);
const client = createClient<Schema>({ baseUrl: "https://cms.example.com", schema, fetch: cms });

function contextFor(request: Request): APIContext & { locals: { aronia?: AroniaLocals<Schema> } } {
  return { request, url: new URL(request.url), locals: {}, isPrerendered: false } as unknown as APIContext & { locals: { aronia?: AroniaLocals<Schema> } };
}

async function page(context: ReturnType<typeof contextFor>): Promise<Response> {
  const result = await resolvePage(context);
  if (result.kind !== "page") return result.response;
  return new Response(`<h1>${result.page.entry.fields.heading} (${result.site?.id})</h1>`, { headers: { "content-type": "text/html" } });
}

describe("an Astro app serving two sites", () => {
  const options = { baseUrl: "https://cms.example.com", fetch: cms, revalidateSecret: "" };

  it("serves each host its own site, varying on Host so the page cache keeps both", async () => {
    const middleware = aroniaMiddleware(client, { ...options, cache: createTagCache() });
    const get = async (url: string, init?: RequestInit) => {
      const context = contextFor(new Request(url, init));
      return (await middleware(context, () => page(context))) as Response;
    };
    const docs = await get("https://docs.example.org/");
    expect(await docs.text()).toBe("<h1>Docs (docs)</h1>");
    expect(docs.headers.get("Vary")).toBe("Host");
    expect(docs.headers.get("Aronia-Origin")).toBe("https://docs.example.org");
    expect(await (await get("https://www.example.com/")).text()).toBe("<h1>Main (main)</h1>");
    // Both kept: each host gets its own page from the cache.
    const again = await get("https://docs.example.org/");
    expect(again.headers.get("X-Aronia-Cache")).toBe("hit");
    expect(await again.text()).toBe("<h1>Docs (docs)</h1>");
    expect(await (await get("https://www.example.com/")).text()).toBe("<h1>Main (main)</h1>");
  });

  it("varies on Host for a response without tags too, such as a robots.txt made of the site alone", async () => {
    const middleware = aroniaMiddleware(client, { ...options, cache: null });
    const context = contextFor(new Request("https://docs.example.org/robots.txt"));
    const response = (await middleware(context, async () =>
      new Response(`Sitemap: ${(await context.locals.aronia!.client.site()).origin}/sitemap.xml`, { headers: { "Cache-Control": "public, s-maxage=3600" } }))) as Response;
    expect(await response.text()).toContain("https://docs.example.org/");
    expect(response.headers.get("Vary")).toBe("Host");
    expect(response.headers.get("Cache-Control")).toBe("public, s-maxage=3600");
  });

  it("caps an e:-only page over the budget with the site the request resolved", async () => {
    for (const cache of [null, createTagCache({ maxTags: 1 })]) {
      const middleware = aroniaMiddleware(client, { ...options, cache, maxTags: 1 });
      const get = async (url: string) => {
        const context = contextFor(new Request(url));
        return (await middleware(context, async () => {
          await resolvePage(context);
          return new Response("ok", { headers: { "Cache-Tag": "e:1,e:2" } });
        })) as Response;
      };
      const docs = await get("https://docs.example.org/by-id");
      expect(docs.headers.get("Cache-Tag")).toBe("s:docs,x:docs");
      expect(docs.headers.has("Aronia-Site")).toBe(false);
      const main = await get("https://www.example.com/by-id");
      expect(main.headers.get("Cache-Tag")).toBe("s:main,x:main");
    }
  });

  it("uses the Host header when Astro's URL is a probe host, caching each site's page apart", async () => {
    const middleware = aroniaMiddleware(client, { ...options, cache: createTagCache() });
    const get = async (host: string) => {
      const context = contextFor(new Request("http://localhost:4321/", { headers: { host } }));
      return (await middleware(context, () => page(context))) as Response;
    };
    const docs = await get("docs.example.org");
    expect(await docs.text()).toBe("<h1>Docs (docs)</h1>");
    expect(docs.headers.get("Vary")).toBe("Host");
    expect(docs.headers.get("Aronia-Origin")).toBe("https://docs.example.org");
    expect(await (await get("www.example.com")).text()).toBe("<h1>Main (main)</h1>");
    const againDocs = await get("docs.example.org");
    expect(againDocs.headers.get("X-Aronia-Cache")).toBe("hit");
    expect(await againDocs.text()).toBe("<h1>Docs (docs)</h1>");
    const againMain = await get("www.example.com");
    expect(againMain.headers.get("X-Aronia-Cache")).toBe("hit");
    expect(await againMain.text()).toBe("<h1>Main (main)</h1>");
  });

  it("answers a Host that is no site's with a 404 and no-store, and keeps the first site for a probe Host", async () => {
    const middleware = aroniaMiddleware(client, options);
    const get = async (host: string) => {
      const context = contextFor(new Request("http://localhost:4321/", { headers: { host } }));
      const response = (await middleware(context, () => page(context))) as Response;
      return { response, context, status: response.status, cacheControl: response.headers.get("Cache-Control") };
    };
    const unknown = await get("web.internal");
    expect(unknown.status).toBe(404);
    expect(unknown.cacheControl).toBe("no-store");
    expect(unknown.context.locals.aronia?.unknownHost?.reason).toBe("host");
    for (const probe of ["localhost:4321", "10.1.2.3:4321"]) {
      const answer = await get(probe);
      expect(answer.status).toBe(200);
      expect(await answer.response.text()).toBe("<h1>Main (main)</h1>");
    }
  });

  it("reads the preview token's site, whatever the host", async () => {
    const middleware = aroniaMiddleware(client, options);
    const context = contextFor(new Request("https://www.example.com/", { headers: { cookie: `aronia_preview=${token}` } }));
    const response = (await middleware(context, () => page(context))) as Response;
    expect(await response.text()).toBe("<h1>Docs draft (docs)</h1>");
    expect(context.locals.aronia?.client.siteId).toBe("docs");
    expect(response.headers.get("Cache-Control")).toBe("private, no-store");
  });

  it("takes the site option over the host, and answers a host that is no site's with a 404", async () => {
    const pinned = aroniaMiddleware(client, { ...options, site: "main" });
    const context = contextFor(new Request("https://docs.example.org/"));
    expect(await ((await pinned(context, () => page(context))) as Response).text()).toBe("<h1>Main (main)</h1>");
    const middleware = aroniaMiddleware(client, options);
    const unknown = contextFor(new Request("https://web.internal/"));
    const response = (await middleware(unknown, () => page(unknown))) as Response;
    expect(response.status).toBe(404);
    expect(unknown.locals.aronia?.unknownHost?.reason).toBe("host");
  });

  const cacheModes: [string, () => TagCache | null][] = [
    ["with a page cache", () => createTagCache()],
    ["without a page cache", () => null],
  ];
  for (const [label, makeCache] of cacheModes) {
    it(`${label}: takes a probe Host that is a configured origin, and keeps the first site for another probe Host`, async () => {
      const probeCms = fakeCms({ main: "https://www.example.com", docs: "http://docs.localhost:3000" });
      const probeClient = createClient<Schema>({ baseUrl: "https://cms.example.com", schema, fetch: probeCms });
      const cache = makeCache();
      const middleware = aroniaMiddleware(probeClient, { baseUrl: "https://cms.example.com", fetch: probeCms, revalidateSecret: "", cache });
      const get = async (host: string) => {
        const context = contextFor(new Request("http://localhost:4321/", { headers: { host } }));
        return (await middleware(context, () => page(context))) as Response;
      };
      const docs = await get("docs.localhost:3000");
      expect(await docs.text()).toBe("<h1>Docs (docs)</h1>");
      expect(docs.headers.get("Vary")).toBe("Host");
      expect(docs.headers.get("Aronia-Origin")).toBe("http://docs.localhost:3000");
      expect(docs.headers.get("Cache-Control")).toContain("public");
      const other = await get("other.localhost:3000");
      expect(await other.text()).toBe("<h1>Main (main)</h1>");
      expect(other.headers.get("Cache-Control")).toContain("public");
      const again = await get("docs.localhost:3000");
      expect(again.headers.get("X-Aronia-Cache")).toBe(cache === null ? null : "hit");
      expect(await again.text()).toBe("<h1>Docs (docs)</h1>");
    });

    it(`${label}: takes a bare localhost origin whose public port differs from the server's`, async () => {
      const probeCms = fakeCms({ main: "https://www.example.com", docs: "http://localhost:3000" });
      const probeClient = createClient<Schema>({ baseUrl: "https://cms.example.com", schema, fetch: probeCms });
      const cache = makeCache();
      const middleware = aroniaMiddleware(probeClient, { baseUrl: "https://cms.example.com", fetch: probeCms, revalidateSecret: "", cache });
      const get = async (host: string) => {
        const context = contextFor(new Request("http://localhost:4321/", { headers: { host } }));
        return (await middleware(context, () => page(context))) as Response;
      };
      const docs = await get("localhost:3000");
      expect(await docs.text()).toBe("<h1>Docs (docs)</h1>");
      expect(docs.headers.get("Vary")).toBe("Host");
      expect(docs.headers.get("Aronia-Origin")).toBe("http://localhost:3000");
      const other = await get("localhost:4000");
      expect(await other.text()).toBe("<h1>Main (main)</h1>");
    });
  }

  it("takes a probe Host on a locale's own configured origin", async () => {
    const probeCms = fakeCms({
      main: "https://www.example.com",
      docs: { origin: null, origins: { en: "https://docs.example.org", nb: "http://nb.localhost:3000" } },
    });
    const probeClient = createClient<Schema>({ baseUrl: "https://cms.example.com", schema, fetch: probeCms });
    const middleware = aroniaMiddleware(probeClient, { baseUrl: "https://cms.example.com", fetch: probeCms, revalidateSecret: "", cache: null });
    const context = contextFor(new Request("http://localhost:4321/", { headers: { host: "nb.localhost:3000" } }));
    const response = (await middleware(context, () => page(context))) as Response;
    expect(await response.text()).toBe("<h1>Docs (docs)</h1>");
    expect(response.headers.get("Vary")).toBe("Host");
  });

  it("matches a probe origin's port exactly, using the origin's scheme for a default port", async () => {
    const httpCms = fakeCms({ main: "https://www.example.com", docs: "http://docs.localhost" });
    const httpClient = createClient<Schema>({ baseUrl: "https://cms.example.com", schema, fetch: httpCms });
    const httpMiddleware = aroniaMiddleware(httpClient, { baseUrl: "https://cms.example.com", fetch: httpCms, revalidateSecret: "", cache: null });
    const getHttp = async (host: string) => {
      const context = contextFor(new Request("http://localhost:4321/", { headers: { host } }));
      return (await httpMiddleware(context, () => page(context))) as Response;
    };
    for (const host of ["docs.localhost", "docs.localhost:80"]) expect(await (await getHttp(host)).text(), host).toBe("<h1>Docs (docs)</h1>");
    for (const host of ["docs.localhost:443", "docs.localhost:5001"]) expect(await (await getHttp(host)).text(), host).toBe("<h1>Main (main)</h1>");

    const httpsCms = fakeCms({ main: "https://www.example.com", docs: "https://docs.localhost" });
    const httpsClient = createClient<Schema>({ baseUrl: "https://cms.example.com", schema, fetch: httpsCms });
    const httpsMiddleware = aroniaMiddleware(httpsClient, { baseUrl: "https://cms.example.com", fetch: httpsCms, revalidateSecret: "", cache: null });
    const getHttps = async (host: string) => {
      const context = contextFor(new Request("http://localhost:4321/", { headers: { host } }));
      return (await httpsMiddleware(context, () => page(context))) as Response;
    };
    for (const host of ["docs.localhost", "docs.localhost:443"]) expect(await (await getHttps(host)).text(), host).toBe("<h1>Docs (docs)</h1>");
    for (const host of ["docs.localhost:80", "docs.localhost:444"]) expect(await (await getHttps(host)).text(), host).toBe("<h1>Main (main)</h1>");
  });

  it("keeps Astro's URL and no-store when the origins can't be read with the site option", async () => {
    const offline: typeof fetch = async (input, init) => {
      const path = new URL(new Request(input, init).url).pathname;
      if (path === "/api/query/v1/sites") return Response.json({ code: "internal", title: "Unavailable", status: 503 }, { status: 503 });
      return cms(input, init);
    };
    const offlineClient = createClient<Schema>({ baseUrl: "https://cms.example.com", schema, fetch: offline, retries: 0 });
    const cache = createTagCache();
    const middleware = aroniaMiddleware(offlineClient, { baseUrl: "https://cms.example.com", fetch: offline, revalidateSecret: "", cache, site: "main" });
    const context = contextFor(new Request("http://localhost:4321/healthz", { headers: { host: "docs.localhost:3000" } }));
    const response = (await middleware(context, async () => new Response("ok", { headers: { "content-type": "text/html", "Cache-Tag": "e:0195-main" } }))) as Response;
    expect(response.status).toBe(200);
    expect(await response.text()).toBe("ok");
    expect(response.headers.get("Cache-Control")).toBe("no-store");
    expect(cache.size).toBe(0);
  });

  it("doesn't keep the first site's page when the origin read fails and the CMS returns mid-request", async () => {
    const probeCms = fakeCms({ main: "https://www.example.com", docs: "http://docs.localhost:3000" });
    let failOrigins = true;
    const flaky: typeof fetch = async (input, init) => {
      const path = new URL(new Request(input, init).url).pathname;
      if (failOrigins && path === "/api/query/v1/sites") {
        failOrigins = false;
        return Response.json({ code: "internal", title: "Unavailable", status: 503 }, { status: 503 });
      }
      return probeCms(input, init);
    };
    const flakyClient = createClient<Schema>({ baseUrl: "https://cms.example.com", schema, fetch: flaky, retries: 0 });
    const cache = createTagCache();
    const middleware = aroniaMiddleware(flakyClient, { baseUrl: "https://cms.example.com", fetch: flaky, revalidateSecret: "", cache });
    const get = async () => {
      const context = contextFor(new Request("http://localhost:4321/", { headers: { host: "docs.localhost:3000" } }));
      return (await middleware(context, () => page(context))) as Response;
    };
    const first = await get();
    expect(await first.text()).toBe("<h1>Main (main)</h1>");
    expect(first.headers.get("Cache-Control")).toBe("no-store");
    expect(cache.size).toBe(0);
    const immediate = await get();
    expect(await immediate.text()).toBe("<h1>Main (main)</h1>");
    expect(immediate.headers.get("Cache-Control")).toBe("no-store");
    const now = Date.now();
    const nowSpy = vi.spyOn(Date, "now").mockReturnValue(now + 6_000);
    try {
      expect(await (await get()).text()).toBe("<h1>Docs (docs)</h1>");
    } finally {
      nowSpy.mockRestore();
    }
  });

  it("answers a page-cache hit on a probe Host from the last known origins while refreshing them", async () => {
    const probeCms = fakeCms({ main: "https://www.example.com", docs: "http://docs.localhost:3000" });
    let slow = false;
    let release = () => {};
    let blocked = Promise.resolve();
    let slowReads = 0;
    const slowCms: typeof fetch = async (input, init) => {
      const path = new URL(new Request(input, init).url).pathname;
      if (path === "/api/query/v1/sites" && slow) {
        slowReads++;
        await blocked;
      }
      return probeCms(input, init);
    };
    const slowClient = createClient<Schema>({ baseUrl: "https://cms.example.com", schema, fetch: slowCms });
    const middleware = aroniaMiddleware(slowClient, { baseUrl: "https://cms.example.com", fetch: slowCms, revalidateSecret: "", cache: createTagCache() });
    const get = async () => {
      const context = contextFor(new Request("http://localhost:4321/", { headers: { host: "docs.localhost:3000" } }));
      return (await middleware(context, () => page(context))) as Response;
    };
    const nowSpy = vi.spyOn(Date, "now");
    let now = nowSpy();
    nowSpy.mockImplementation(() => now);
    try {
      const first = await get();
      expect(await first.text()).toBe("<h1>Docs (docs)</h1>");
      expect(first.headers.get("X-Aronia-Cache")).toBe("miss");
      now += 61_000;
      slow = true;
      blocked = new Promise<void>((resolve) => { release = resolve; });
      const second = get();
      let timer: ReturnType<typeof setTimeout> | undefined;
      const outcome = await Promise.race([
        second.then((response) => response),
        new Promise<null>((resolve) => { timer = setTimeout(() => resolve(null), 250); }),
      ]);
      if (timer !== undefined) clearTimeout(timer);
      release();
      expect(outcome, "the request waited for the origin refresh").not.toBeNull();
      const hit = (await second)!;
      expect(hit.headers.get("X-Aronia-Cache")).toBe("hit");
      expect(await hit.text()).toBe("<h1>Docs (docs)</h1>");
      await new Promise((resolve) => setTimeout(resolve, 0));
      expect(slowReads).toBe(1);
    } finally {
      nowSpy.mockRestore();
    }
  });

  it("times out the first origin read, answers the failed path at once, and takes the read when it succeeds", async () => {
    const probeCms = fakeCms({ main: "https://www.example.com", docs: "http://docs.localhost:3000" });
    let resolveRead: ((response: Response) => void) | undefined;
    let reads = 0;
    const hanging: typeof fetch = (input, init) => {
      const url = new URL(new Request(input, init).url);
      if (url.pathname === "/api/query/v1/sites/docs") {
        reads++;
        return new Promise<Response>((resolve) => { resolveRead = resolve; });
      }
      return probeCms(input, init);
    };
    const hangingClient = createClient<Schema>({ baseUrl: "https://cms.example.com", site: "docs", schema, fetch: hanging, retries: 0 });
    const middleware = aroniaMiddleware(hangingClient, { baseUrl: "https://cms.example.com", fetch: hanging, revalidateSecret: "", cache: createTagCache() });
    const get = async () => {
      const context = contextFor(new Request("http://localhost:4321/healthz", { headers: { host: "docs.localhost:3000" } }));
      const response = (await middleware(context, async () => new Response("ok"))) as Response;
      return { response, url: context.locals.aronia?.url };
    };
    vi.useFakeTimers();
    try {
      const first = get();
      await vi.advanceTimersByTimeAsync(1_000);
      const firstAnswer = await first;
      expect(firstAnswer.response.status).toBe(200);
      expect(await firstAnswer.response.text()).toBe("ok");
      expect(firstAnswer.response.headers.get("Cache-Control")).toBe("no-store");
      expect(reads).toBe(1);
      const started = Date.now();
      const second = await get();
      expect(Date.now() - started).toBe(0);
      expect(second.response.headers.get("Cache-Control")).toBe("no-store");
      expect(reads).toBe(1);
      // The original read still runs; when it answers, the next request takes those origins.
      resolveRead!(await probeCms(new Request("https://cms.example.com/api/query/v1/sites/docs")));
      await vi.advanceTimersByTimeAsync(0);
      const third = await get();
      expect(third.response.headers.get("Cache-Control")).toBeNull();
      expect(third.url?.host).toBe("docs.localhost:3000");
    } finally {
      vi.useRealTimers();
    }
  });
});
