// A server function limits how long its page is cached (docs/spec/07-frontend.md#cache-limits): the shortest limit
// wins, every cache follows it, and a late limit fails in development.
import { beforeEach, describe, expect, it, vi } from "vitest";
import { createClient, createTagCache, type Entry } from "@aronia-cms/client";

const headers = new Map<string, string>();
let current = new Request("https://www.example.com/");
vi.mock("@tanstack/react-start/server", () => ({
  getRequest: () => current,
  getRequestHeader: () => undefined,
  getRequestUrl: () => new URL(current.url),
  getResponseHeader: (name: string) => headers.get(name),
  setResponseHeader: (name: string, value: string) => void headers.set(name, value),
  setResponseStatus: () => undefined,
}));
const { aroniaHandler, cacheAtMost, loadPage, withRequest } = await import("../src/server.js");

interface Schema {
  types: { landingPage: Entry<"landingPage", { heading: string }, "en"> };
  pageTypes: "landingPage";
  sites: { main: { locales: "en" } };
}
const schema = { hash: "sha256:abc", sites: { main: { locales: ["en"], defaultLocale: "en" } } } as const;
const site = { id: "main", locales: ["en"], defaultLocale: "en", urlStrategy: "singleLocale", origin: "https://www.example.com", indexable: true, meta: { cacheTags: [] } };
const fetchCms = (async (input: RequestInfo | URL, init?: RequestInit) => {
  const url = new URL(new Request(input, init).url);
  if (url.pathname.endsWith("/sites/main")) return Response.json(site);
  return Response.json({ kind: "entry", entry: { id: "0195", type: "landingPage", locale: "en", sys: {}, fields: {} }, route: { site: "main", locale: "en", path: "/" }, breadcrumbs: [], meta: { cacheTags: ["e:0195"] } });
}) as typeof fetch;
const baseUrl = "https://cms.example.com";
const cms = createClient<Schema>({ baseUrl, site: "main", schema, fetch: fetchCms });
const PUBLIC = "public, max-age=0, s-maxage=31536000, stale-while-revalidate=60";

/** What a page's server function does, with the response headers it sets on the answer, as TanStack Start does. */
function app(run: () => Promise<unknown>): (request: Request) => Promise<Response> {
  return async () => {
    headers.clear();
    await run();
    return new Response("<h1>Home</h1>", { headers: { "content-type": "text/html", ...Object.fromEntries(headers) } });
  };
}

beforeEach(() => {
  headers.clear();
  current = new Request("https://www.example.com/");
});

describe("a page's cache limit in TanStack Start", () => {
  it("caps the header of the page that was loaded, the page cache's lifetime, and names the limit in development", async () => {
    let time = 0;
    const cache = createTagCache({ ttlMs: 60 * 60 * 1000, now: () => time });
    const handler = aroniaHandler({ baseUrl, cache, statistics: false, fetch: fetchCms });
    const next = app(async () => {
      await loadPage(cms, "/", { fetch: fetchCms });
      cacheAtMost(30, "PageTemplate");
    });
    const first = await handler(new Request("https://www.example.com/"), next);
    expect(first.headers.get("Cache-Control")).toBe("public, max-age=0, s-maxage=30, stale-while-revalidate=0");
    expect(first.headers.get("X-Aronia-Cache-Limit")).toBe("30; set by PageTemplate");
    expect(first.headers.get("Aronia-Limited")).toBeNull();

    time = 10_000;
    const hit = await handler(new Request("https://www.example.com/"), next);
    expect([hit.headers.get("X-Aronia-Cache"), hit.headers.get("Age"), hit.headers.get("Aronia-Limited")]).toEqual(["hit", "10", null]);
    time = 30_000;
    expect((await handler(new Request("https://www.example.com/"), next)).headers.get("X-Aronia-Cache")).toBe("miss");
  });

  it("keeps the shortest limit of all server functions, in any order, whatever cacheControl a later one asks for", async () => {
    for (const order of [[3600, 600], [600, 3600]]) {
      const handler = aroniaHandler({ baseUrl, cache: null, statistics: false, fetch: fetchCms });
      const response = await handler(new Request("https://www.example.com/"), app(async () => {
        await withRequest(cms, async () => cacheAtMost(order[0]!), { fetch: fetchCms });
        cacheAtMost(order[1]!);
        await withRequest(cms, async () => null, { fetch: fetchCms, cacheControl: "public, max-age=900, s-maxage=86400" });
      }));
      expect(response.headers.get("Cache-Control")).toBe("public, max-age=600, s-maxage=600");
    }
  });

  it("leaves a page that sets nothing as before", async () => {
    const handler = aroniaHandler({ baseUrl, cache: null, statistics: false, fetch: fetchCms });
    const response = await handler(new Request("https://www.example.com/"), app(() => loadPage(cms, "/", { fetch: fetchCms })));
    expect(response.headers.get("Cache-Control")).toBe(PUBLIC);
    expect(response.headers.get("X-Aronia-Cache-Limit")).toBeNull();
  });

  it("never makes a signed-in visitor's page public", async () => {
    const handler = aroniaHandler({ baseUrl, cache: null, statistics: false, fetch: fetchCms, visitor: () => ({ groups: ["members"] }) });
    const response = await handler(new Request("https://www.example.com/"), app(async () => {
      await loadPage(cms, "/", { fetch: fetchCms });
      cacheAtMost(60);
    }));
    expect(response.headers.get("Cache-Control")).toBe("private, max-age=0");
  });

  it("works without the handler, per request", async () => {
    await withRequest(cms, async () => cacheAtMost(60), { fetch: fetchCms });
    expect(headers.get("Cache-Control")).toBe("public, max-age=0, s-maxage=60, stale-while-revalidate=0");
    headers.clear();
    current = new Request("https://www.example.com/other");
    await withRequest(cms, async () => null, { fetch: fetchCms });
    expect(headers.get("Cache-Control")).toBe(PUBLIC);
  });

  it("fails in development on a limit after the response was returned", async () => {
    let late: (() => void) | undefined;
    const { AsyncResource } = await import("node:async_hooks");
    const handler = aroniaHandler({ baseUrl, cache: null, statistics: false, fetch: fetchCms });
    await handler(new Request("https://www.example.com/"), app(async () => {
      // A deferred read that finishes while the page streams: it still runs in the page view's context.
      late = AsyncResource.bind(() => cacheAtMost(60, "deferred"));
    }));
    expect(() => late!()).toThrow(/after the response headers were sent/);
  });

  it("caps the answer of a server route that returns a Response of its own, and the page cache keeps it no longer", async () => {
    let time = 0;
    const cache = createTagCache({ ttlMs: 60 * 60 * 1000, now: () => time });
    const handler = aroniaHandler({ baseUrl, cache, statistics: false, fetch: fetchCms });
    for (const [path, own, sent] of [["/untold", null, null], ["/own", "public, s-maxage=600", "public, s-maxage=2"], ["/again", "public, max-age=0", "public, max-age=0"]] as const) {
      const seconds = own === "public, max-age=0" ? 3600 : 2;
      const next = async () => {
        cacheAtMost(seconds);
        return new Response("x", { headers: { "Cache-Tag": "e:1", ...(own ? { "Cache-Control": own } : {}) } });
      };
      const get = () => handler(new Request(`https://www.example.com${path}`), next);
      time = 0;
      expect((await get()).headers.get("Cache-Control")).toBe(sent);
      time = 1_000;
      expect((await get()).headers.get("X-Aronia-Cache")).toBe("hit");
      time = 60_000;
      expect((await get()).headers.get("X-Aronia-Cache")).toBe(seconds === 2 ? "miss" : "hit");
    }
  });

  it("takes zero and a negative number as no-store, and refuses what isn't finite", async () => {
    for (const seconds of [0, -5]) {
      headers.clear();
      current = new Request("https://www.example.com/");
      await withRequest(cms, async () => cacheAtMost(seconds), { fetch: fetchCms });
      expect(headers.get("Cache-Control")).toBe("no-store");
      cacheAtMost(600);
      expect(headers.get("Cache-Control")).toBe("no-store");
    }
    expect(() => cacheAtMost(Number.NaN)).toThrow(RangeError);
  });
});
