// A page or component limits how long its page is cached (docs/spec/07-frontend.md#the-page-cache): the shortest
// limit wins, every cache follows it, and a late limit fails in development.
import { describe, expect, it, vi } from "vitest";
import type { APIContext } from "astro";
import { createClient, createTagCache, type Entry } from "@aronia-cms/client";
import { aroniaMiddleware, resolvePage, type AroniaLocals, type AroniaMiddlewareOptions } from "../src/index.js";

type Page = Entry<"landingPage", { heading: string }, "en">;
interface Schema {
  types: { landingPage: Page };
  pageTypes: "landingPage";
  sites: { main: { locales: "en" } };
}
const schema = { hash: "sha256:abc", sites: { main: { locales: ["en"], defaultLocale: "en" } } } as const;
const site = { id: "main", locales: ["en"], defaultLocale: "en", urlStrategy: "singleLocale", origin: "https://www.example.com", indexable: true, meta: { cacheTags: [] } };
const page = {
  kind: "entry",
  entry: { id: "0195", type: "landingPage", locale: "en", sys: { site: "main", version: "1", status: "published", title: "Home", url: "/", alternates: {}, requestedLocale: "en" }, fields: { heading: "Home" } },
  route: { site: "main", locale: "en", path: "/" },
  breadcrumbs: [],
  meta: { cacheTags: ["e:0195"] },
};
const VALID_PREVIEW = "arp_abcdefghijklmnop";
const PUBLIC = "public, max-age=0, s-maxage=31536000, stale-while-revalidate=60";

function contextFor(request: Request, prerendered = false): APIContext & { locals: { aronia?: AroniaLocals<Schema> } } {
  return { request, url: new URL(request.url), locals: {}, isPrerendered: prerendered } as unknown as APIContext & { locals: { aronia?: AroniaLocals<Schema> } };
}

function fakeCms() {
  const impl = (async (input: RequestInfo | URL, init?: RequestInit) => {
    const request = new Request(input, init);
    const url = new URL(request.url);
    if (url.pathname === "/api/query/v1/preview") {
      return request.headers.get("authorization") === `Bearer ${VALID_PREVIEW}`
        ? Response.json({ kind: "preview", site: "main", changesets: [], shared: true, expiresAt: null })
        : Response.json({ code: "unauthenticated", reason: "invalidToken", title: "No", status: 401 }, { status: 401 });
    }
    return Response.json(url.pathname.endsWith("/resolve") ? page : site);
  }) as typeof fetch;
  return { impl };
}

function setup(options: { cache?: ReturnType<typeof createTagCache> | null; stream?: boolean; visitor?: AroniaMiddlewareOptions["visitor"] } = {}) {
  const cms = fakeCms();
  const client = createClient<Schema>({ baseUrl: "https://cms.example.com", site: "main", schema, fetch: cms.impl, timeoutMs: 5000 });
  const middleware = aroniaMiddleware(client, {
    baseUrl: "https://cms.example.com", fetch: cms.impl, cache: options.cache ?? null, statistics: false, deadlineMs: 5000,
    ...(options.stream !== undefined ? { stream: options.stream } : {}),
    ...(options.visitor !== undefined ? { visitor: options.visitor } : {}),
  });
  const get = async (url = "https://www.example.com/", act?: (context: ReturnType<typeof contextFor>) => void, init?: RequestInit, prerendered = false) => {
    const context = contextFor(new Request(url, init), prerendered);
    const response = (await middleware(context, async () => {
      const result = await resolvePage(context);
      if (result.kind !== "page") return result.response;
      act?.(context);
      return new Response(`<h1>${result.page.entry.fields.heading}</h1>`, { headers: { "content-type": "text/html" } });
    })) as Response;
    await response.text();
    return { response, context };
  };
  return { cms, client, middleware, get };
}

describe("a page's cache limit in Astro", () => {
  it("caps Cache-Control, the page cache's lifetime, sends Age on a hit, and names the limit in development", async () => {
    let time = 0;
    const cache = createTagCache({ ttlMs: 60 * 60 * 1000, now: () => time });
    const { get } = setup({ cache });
    const act = (context: ReturnType<typeof contextFor>) => context.locals.aronia!.cacheAtMost(30, "PageTemplate");
    const first = await get("https://www.example.com/", act);
    expect(first.response.headers.get("X-Aronia-Cache")).toBe("miss");
    expect(first.response.headers.get("Cache-Control")).toBe("public, max-age=0, s-maxage=30, stale-while-revalidate=0");
    expect(first.response.headers.get("X-Aronia-Cache-Limit")).toBe("30; set by PageTemplate");
    // The mark for the page cache is between it and the adapter.
    expect(first.response.headers.get("Aronia-Limited")).toBeNull();

    time = 10_000;
    const hit = await get("https://www.example.com/", act);
    expect([hit.response.headers.get("X-Aronia-Cache"), hit.response.headers.get("Age")]).toEqual(["hit", "10"]);
    expect(hit.response.headers.get("Cache-Control")).toBe("public, max-age=0, s-maxage=30, stale-while-revalidate=0");

    time = 31_000;
    const expired = await get("https://www.example.com/", act);
    expect(expired.response.headers.get("X-Aronia-Cache")).toBe("miss");
    expect(cache.size).toBe(1);
  });

  it("keeps the shortest limit whichever component or template set it, and in whatever order", async () => {
    for (const order of [[3600, 600, 7200], [7200, 600, 3600]]) {
      const { get } = setup();
      const { response } = await get("https://www.example.com/", (context) => {
        context.locals.aronia!.cacheAtMost(order[0]!, "Layout");
        context.locals.aronia!.cacheAtMost(order[1]!, "RatingBox");
        context.locals.aronia!.cacheAtMost(order[2]!, "Footer");
      });
      expect(response.headers.get("Cache-Control")).toBe("public, max-age=0, s-maxage=600, stale-while-revalidate=0");
      expect(response.headers.get("X-Aronia-Cache-Limit")).toBe("600; set by RatingBox");
    }
  });

  it("leaves a page that sets nothing byte for byte as before", async () => {
    const { get } = setup();
    const { response } = await get();
    expect(response.headers.get("Cache-Control")).toBe(PUBLIC);
    expect(response.headers.get("X-Aronia-Cache-Limit")).toBeNull();
  });

  it("lets private and no-store win, and never makes a preview or signed-in visitor public", async () => {
    const cache = createTagCache();
    const { get } = setup({ cache });
    for (const [own, expected] of [["private, max-age=120", "private, max-age=120"], ["no-store", "no-store"]] as const) {
      const cms = fakeCms();
      const middleware = aroniaMiddleware(createClient<Schema>({ baseUrl: "https://cms.example.com", site: "main", schema, fetch: cms.impl }), {
        baseUrl: "https://cms.example.com", fetch: cms.impl, cache, statistics: false, deadlineMs: 5000,
      });
      const context = contextFor(new Request("https://www.example.com/"));
      const response = (await middleware(context, async () => {
        await resolvePage(context);
        context.locals.aronia!.cacheAtMost(60, "Page");
        return new Response("x", { status: 200, headers: { "content-type": "text/html", "Cache-Control": own } });
      })) as Response;
      expect(response.headers.get("Cache-Control")).toBe(expected);
    }
    expect(cache.size).toBe(0);

    const signedIn = setup({ cache, visitor: () => ({ groups: ["members"] }) });
    const privateAnswer = await signedIn.get("https://www.example.com/", (context) => context.locals.aronia!.cacheAtMost(60, "Page"));
    expect(privateAnswer.response.headers.get("Cache-Control")).toBe("private, max-age=0");
    expect(cache.size).toBe(0);

    const preview = await signedIn.get("https://www.example.com/", (context) => context.locals.aronia!.cacheAtMost(60, "Page"), {
      headers: { cookie: `aronia_preview=${VALID_PREVIEW}` },
    });
    expect(preview.response.headers.get("Cache-Control")).toBe("private, no-store");
    expect(cache.size).toBe(0);
  });

  it("refuses zero and negative limits, and allows one second and a huge limit", async () => {
    const { get } = setup();
    const refused = await get("https://www.example.com/", (context) => {
      for (const seconds of [0, -1, 0.5, Number.NaN, Number.POSITIVE_INFINITY]) {
        expect(() => context.locals.aronia!.cacheAtMost(seconds, "Bad")).toThrow(RangeError);
      }
    });
    expect(refused.response.headers.get("Cache-Control")).toBe(PUBLIC);

    const one = await get("https://www.example.com/", (context) => context.locals.aronia!.cacheAtMost(1, "One"));
    expect(one.response.headers.get("Cache-Control")).toBe("public, max-age=0, s-maxage=1, stale-while-revalidate=0");

    const huge = await get("https://www.example.com/", (context) => context.locals.aronia!.cacheAtMost(999999999999, "Huge"));
    expect(huge.response.headers.get("Cache-Control")).toBe(PUBLIC);
  });

  it("fails loudly in development when a streamed page sets its limit after the headers are sent", async () => {
    const cms = fakeCms();
    const middleware = aroniaMiddleware(createClient<Schema>({ baseUrl: "https://cms.example.com", site: "main", schema, fetch: cms.impl }), {
      baseUrl: "https://cms.example.com", fetch: cms.impl, cache: null, statistics: false, deadlineMs: 5000, stream: true,
    });
    const context = contextFor(new Request("https://www.example.com/"));
    let captured: AroniaLocals<Schema> | undefined;
    const answer = (await middleware(context, async () => {
      const result = await resolvePage(context);
      if (result.kind !== "page") return result.response;
      captured = context.locals.aronia;
      return new Response("<h1>Home</h1>", { headers: { "content-type": "text/html" } });
    })) as Response;
    expect(answer.status).toBe(200);
    expect(captured).toBeDefined();
    expect(() => captured!.cacheAtMost(60, "LateBox")).toThrow(/after the response headers were sent/);
    expect(answer.headers.get("Cache-Control")).toBe(PUBLIC);
  });

  it("carries a limit from the 404 pass into the 404 page, and takes the shorter one", async () => {
    const cms = fakeCms();
    const middleware = aroniaMiddleware(createClient<Schema>({ baseUrl: "https://cms.example.com", site: "main", schema, fetch: cms.impl }), {
      baseUrl: "https://cms.example.com", fetch: cms.impl, cache: null, statistics: false, deadlineMs: 5000,
    });
    const request = new Request("https://www.example.com/missing");
    const firstContext = contextFor(request);
    await middleware(firstContext, async () => {
      firstContext.locals.aronia!.tags.add(["r:main:en"]);
      firstContext.locals.aronia!.cacheAtMost(120, "Route");
      return new Response(null, { status: 404 });
    });
    const secondContext = contextFor(request);
    const second = (await middleware(secondContext, async () => {
      secondContext.locals.aronia!.cacheAtMost(60, "NotFoundPage");
      return new Response("<h1>Not found</h1>", { status: 404, headers: { "content-type": "text/html" } });
    })) as Response;
    expect(second.status).toBe(404);
    expect(second.headers.get("Cache-Control")).toBe("public, max-age=0, s-maxage=60, stale-while-revalidate=0");
    expect(second.headers.get("X-Aronia-Cache-Limit")).toBe("60; set by NotFoundPage");
  });

  it("warns where a prerendered page sets a limit in a build, and caps the headers it has", async () => {
    const cms = fakeCms();
    const middleware = aroniaMiddleware(createClient<Schema>({ baseUrl: "https://cms.example.com", site: "main", schema, fetch: cms.impl }), {
      baseUrl: "https://cms.example.com", fetch: cms.impl, cache: null, statistics: false,
    });
    const warn = vi.spyOn(console, "warn").mockImplementation(() => {});
    vi.stubEnv("DEV", false);
    try {
      const context = contextFor(new Request("https://www.example.com/"), true);
      const response = (await middleware(context, async () => {
        context.locals.aronia!.cacheAtMost(60, "StaticPage");
        return new Response("<h1>Home</h1>", { headers: { "content-type": "text/html", "Cache-Control": "public, max-age=600" } });
      })) as Response;
      expect(response.headers.get("Cache-Control")).toBe("public, max-age=60");
      expect(response.headers.get("Aronia-Limited")).toBeNull();
      expect(warn).toHaveBeenCalledWith(expect.stringContaining("/ limits its cache to 60 seconds, but it is prerendered"));
    } finally {
      vi.unstubAllEnvs();
      warn.mockRestore();
    }
  });
});
