// One time limit for the whole page view (docs/spec/07-frontend.md#per-framework): every read a page makes, its error
// page's included, shares it.
import { describe, expect, it, vi } from "vitest";
import type { APIContext } from "astro";
import { createClient, createTagCache, isDeadlineError, type Entry } from "@aronia-cms/client";
import { aroniaMiddleware, resolvePage, type AroniaLocals } from "../src/index.js";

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

function contextFor(request: Request, prerendered = false): APIContext & { locals: { aronia?: AroniaLocals<Schema> } } {
  return { request, url: new URL(request.url), locals: {}, isPrerendered: prerendered } as unknown as APIContext & { locals: { aronia?: AroniaLocals<Schema> } };
}

const VALID_PREVIEW = "arp_abcdefghijklmnop";
const EXPIRED_PREVIEW = "arp_expiredexpired12";

/** A CMS that counts requests and answers from `answer`, or never answers while `hang` is true. */
function fakeCms(delayMs = 0) {
  const calls: string[] = [];
  const seen: { url: string; auth: string | null; visitor: string | null }[] = [];
  const state = { hang: false };
  const impl = (async (input: RequestInfo | URL, init?: RequestInit) => {
    const url = String(input);
    const headers = new Headers(init?.headers);
    calls.push(url);
    seen.push({ url, auth: headers.get("authorization"), visitor: headers.get("aronia-visitor-groups") });
    if (state.hang) return new Promise<Response>(() => {});
    if (delayMs > 0) await new Promise((resolve) => setTimeout(resolve, delayMs));
    if (url.includes("/api/query/v1/preview")) {
      return headers.get("authorization") === `Bearer ${VALID_PREVIEW}`
        ? Response.json({ kind: "preview", site: "main", changesets: [], shared: true, expiresAt: null })
        : Response.json({ code: "unauthenticated", reason: "invalidToken", title: "No", status: 401 }, { status: 401 });
    }
    return Response.json(url.includes("/resolve") ? page : site);
  }) as typeof fetch;
  return { impl, calls, seen, state };
}

describe("a page view's time limit", () => {
  it("[timing] ends at deadlineMs with a DeadlineError, keeps no page, and gives the error page only what is left", async () => {
    const cms = fakeCms();
    cms.state.hang = true;
    const cache = createTagCache();
    const client = createClient<Schema>({ baseUrl: "https://cms.example.com", site: "main", schema, fetch: cms.impl, timeoutMs: 5000, retries: 3 });
    const middleware = aroniaMiddleware(client, { baseUrl: "https://cms.example.com", fetch: cms.impl, cache, statistics: false, deadlineMs: 80 });
    const warn = vi.spyOn(console, "warn").mockImplementation(() => undefined);
    try {
      const request = new Request("https://www.example.com/");
      const context = contextFor(request);
      const started = Date.now();
      const error = await (middleware(context, async () => {
        const result = await resolvePage(context);
        return result.kind === "page" ? new Response(result.page.entry.fields.heading) : result.response;
      }) as Promise<Response>).then(() => undefined, (e: unknown) => e);
      const elapsed = Date.now() - started;
      expect(isDeadlineError(error)).toBe(true);
      expect(error).toMatchObject({ status: 0, code: "unavailable", reason: "deadline" });
      expect(elapsed).toBeGreaterThanOrEqual(50);
      expect(elapsed).toBeLessThan(2000);
      expect(cache.size).toBe(0);

      // Astro renders the error page with the same Request: its reads get only what is left, and start nothing.
      const before = cms.calls.length;
      const errorContext = contextFor(request);
      const response = (await middleware(errorContext, async () => {
        const read = await errorContext.locals.aronia!.client.site().catch((e: unknown) => e);
        expect(isDeadlineError(read)).toBe(true);
        return new Response("<h1>Something went wrong</h1>", { status: 500, headers: { "content-type": "text/html" } });
      })) as Response;
      expect(cms.calls.length).toBe(before);
      expect(await response.text()).toContain("Something went wrong");
      expect(response.status).toBe(500);
      expect(response.headers.get("Cache-Control")).toBe("no-store");
      expect(response.headers.get("Content-Security-Policy")).toBe("frame-ancestors 'self'");
      expect(response.headers.get("X-Content-Type-Options")).toBe("nosniff");
      expect(cache.size).toBe(0);
    } finally {
      warn.mockRestore();
    }
  });

  it("[timing] requests waiting for the same render get the deadline error too, leave nothing kept, and the next request tries again", async () => {
    const cms = fakeCms();
    cms.state.hang = true;
    const cache = createTagCache();
    const client = createClient<Schema>({ baseUrl: "https://cms.example.com", site: "main", schema, fetch: cms.impl, timeoutMs: 5000, retries: 1 });
    const middleware = aroniaMiddleware(client, { baseUrl: "https://cms.example.com", fetch: cms.impl, cache, statistics: false, deadlineMs: 100 });
    const warn = vi.spyOn(console, "warn").mockImplementation(() => undefined);
    try {
      const ask = (request: Request) => {
        const context = contextFor(request);
        return (middleware(context, async () => {
          const result = await resolvePage(context);
          return result.kind === "page" ? new Response(result.page.entry.fields.heading, { headers: { "content-type": "text/html" } }) : result.response;
        }) as Promise<Response>).then(() => null, (e: unknown) => e);
      };
      const started = Date.now();
      const both = await Promise.all([ask(new Request("https://www.example.com/")), ask(new Request("https://www.example.com/"))]);
      expect(Date.now() - started).toBeLessThan(2000);
      for (const error of both) {
        expect(isDeadlineError(error)).toBe(true);
        expect(error).toMatchObject({ code: "unavailable", reason: "deadline" });
      }
      expect(cache.size).toBe(0);

      // The same middleware and client: a caller that gave up is no longer joined by new ones.
      cms.state.hang = false;
      const context = contextFor(new Request("https://www.example.com/"));
      const next = (await middleware(context, async () => {
        const result = await resolvePage(context);
        return result.kind === "page" ? new Response(result.page.entry.fields.heading, { headers: { "content-type": "text/html" } }) : result.response;
      })) as Response;
      expect(next.status).toBe(200);
      expect(next.headers.get("X-Aronia-Cache")).toBe("miss");
      expect(cache.size).toBe(1);
    } finally {
      warn.mockRestore();
    }
  });

  it("[timing] a page that hangs in its own render shares the limit, and the next request tries again", async () => {
    const cms = fakeCms();
    const cache = createTagCache();
    const client = createClient<Schema>({ baseUrl: "https://cms.example.com", site: "main", schema, fetch: cms.impl, timeoutMs: 5000, retries: 1 });
    const middleware = aroniaMiddleware(client, { baseUrl: "https://cms.example.com", fetch: cms.impl, cache, statistics: false, deadlineMs: 100 });
    const started = Date.now();
    const pageContext = contextFor(new Request("https://www.example.com/"));
    const error = await (middleware(pageContext, async () => {
      // The page itself reads slowly through the request's client.
      const result = await resolvePage(pageContext);
      if (result.kind !== "page") return result.response;
      cms.state.hang = true;
      await result.client.entries("landingPage");
      return new Response("slow");
    }) as Promise<Response>).then(() => undefined, (e: unknown) => e);
    expect(isDeadlineError(error)).toBe(true);
    expect(Date.now() - started).toBeLessThan(2000);
    expect(cache.size).toBe(0);

    cms.state.hang = false;
    const context = contextFor(new Request("https://www.example.com/"));
    const response = (await middleware(context, async () => {
      const result = await resolvePage(context);
      if (result.kind !== "page") return result.response;
      return new Response(`<h1>${result.page.entry.fields.heading}</h1>`, { headers: { "content-type": "text/html" } });
    })) as Response;
    expect(response.status).toBe(200);
    expect(response.headers.get("X-Aronia-Cache")).toBe("miss");
    expect(await response.text()).toBe("<h1>Home</h1>");
    expect(cache.size).toBe(1);
  });

  it("[timing] a prerendered page, a statistics post and the revalidate route are not page views and get no limit", async () => {
    const cms = fakeCms(60);
    const client = createClient<Schema>({ baseUrl: "https://cms.example.com", site: "main", schema, fetch: cms.impl, timeoutMs: 5000 });
    const middleware = aroniaMiddleware(client, { baseUrl: "https://cms.example.com", fetch: cms.impl, cache: null, statistics: false, deadlineMs: 20 });
    // A static build reads as it may take as long as it takes.
    const prerendered = contextFor(new Request("https://www.example.com/"), true);
    await middleware(prerendered, async () => {
      const result = await resolvePage(prerendered);
      expect(result.kind).toBe("page");
      return new Response("static");
    });

    // deadlineMs: 0 turns the limit off on an on-demand page: it is the read's own timeout that applies.
    const unlimited = aroniaMiddleware(client, { baseUrl: "https://cms.example.com", fetch: cms.impl, cache: null, statistics: false, deadlineMs: 0 });
    const context = contextFor(new Request("https://www.example.com/"));
    const response = (await unlimited(context, async () => {
      const result = await resolvePage(context);
      expect(result.kind).toBe("page");
      return new Response("ok");
    })) as Response;
    expect(response.status).toBe(200);
  });

  it("[timing] an endpoint of the site's own can drop the limit with withDeadline(null)", async () => {
    const cms = fakeCms(80);
    const client = createClient<Schema>({ baseUrl: "https://cms.example.com", site: "main", schema, fetch: cms.impl, timeoutMs: 5000, retries: 0 });
    const middleware = aroniaMiddleware(client, { baseUrl: "https://cms.example.com", fetch: cms.impl, cache: null, statistics: false, deadlineMs: 20 });
    const context = contextFor(new Request("https://www.example.com/sitemap.xml"));
    const response = (await middleware(context, async () => {
      // A page endpoint or app endpoint that needs longer: the request's client, without its deadline.
      const site = await context.locals.aronia!.client.withDeadline(null).site();
      return new Response(`<urlset>${site.id}</urlset>`, { headers: { "content-type": "application/xml" } });
    })) as Response;
    expect(await response.text()).toBe("<urlset>main</urlset>");
  });

  it("[timing] a visitor hook that throws renders the 500 page, no-store, with the protective headers, and never the cached public page", async () => {
    const cms = fakeCms();
    const cache = createTagCache();
    const client = createClient<Schema>({ baseUrl: "https://cms.example.com", site: "main", schema, fetch: cms.impl, timeoutMs: 5000, retries: 0 });
    const publicMiddleware = aroniaMiddleware(client, { baseUrl: "https://cms.example.com", fetch: cms.impl, cache, statistics: false, deadlineMs: 5000 });
    const firstContext = contextFor(new Request("https://www.example.com/"));
    const first = (await publicMiddleware(firstContext, async () => {
      const result = await resolvePage(firstContext);
      return result.kind === "page" ? new Response(result.page.entry.fields.heading, { headers: { "content-type": "text/html" } }) : result.response;
    })) as Response;
    expect([first.headers.get("X-Aronia-Cache"), await first.text()]).toEqual(["miss", "Home"]);
    expect(cache.size).toBe(1);

    const log = vi.spyOn(console, "error").mockImplementation(() => undefined);
    try {
      const throwing = aroniaMiddleware(client, {
        baseUrl: "https://cms.example.com",
        fetch: cms.impl,
        cache,
        statistics: false,
        deadlineMs: 5000,
        visitor: () => {
          throw new Error("sign-in lookup failed");
        },
      });
      const request = new Request("https://www.example.com/");
      const hookError = await (throwing(contextFor(request), async () => new Response("public app")) as Promise<Response>).then(() => null, (e: unknown) => e);
      expect(hookError).toBeInstanceOf(Error);
      expect((hookError as Error).message).toBe("sign-in lookup failed");
      expect(log).toHaveBeenCalled();
      // Astro renders the 500 page with the same Request: without the hook and without the cache.
      const errorContext = contextFor(request);
      const answer = (await throwing(errorContext, async () =>
        new Response("<h1>Something went wrong</h1>", { status: 500, headers: { "content-type": "text/html", "Cache-Control": "private, max-age=0" } }),
      )) as Response;
      expect(answer.status).toBe(500);
      expect(await answer.text()).toBe("<h1>Something went wrong</h1>");
      expect(answer.headers.get("Cache-Control")).toBe("no-store");
      expect(answer.headers.get("X-Content-Type-Options")).toBe("nosniff");
      expect(answer.headers.get("Content-Security-Policy")).toBe("frame-ancestors 'self'");
      // The public page is still what the cache keeps, and it wasn't served to the failing request.
      expect(cache.size).toBe(1);
    } finally {
      log.mockRestore();
    }
  });

  it("a signed-in visitor's error page is no-store, even when a read had set private, max-age=0", async () => {
    const cms = fakeCms();
    const cache = createTagCache();
    const client = createClient<Schema>({ baseUrl: "https://cms.example.com", site: "main", schema, fetch: cms.impl, token: "aru_read", timeoutMs: 5000, retries: 0 });
    const middleware = aroniaMiddleware(client, {
      baseUrl: "https://cms.example.com", fetch: cms.impl, cache, statistics: false, deadlineMs: 5000,
      visitor: () => ({ groups: ["members"] }),
    });
    const request = new Request("https://www.example.com/");
    const answer = (await middleware(contextFor(request), async () =>
      new Response("<h1>Something went wrong</h1>", { status: 500, headers: { "content-type": "text/html", "Cache-Control": "private, max-age=0" } }),
    )) as Response;
    expect([answer.status, answer.headers.get("Cache-Control")]).toEqual([500, "no-store"]);
    expect(cache.size).toBe(0);
  });

  it.each([
    ["a page read through Aronia", "read"],
    ["a route with its own public header", "route"],
  ])("with a valid preview cookie and %s, the hook is asked and the answer is private, no-store, with and without a visitor", async (_name, kind) => {
    for (const session of [false, true]) {
      const cms = fakeCms();
      const cache = createTagCache();
      const client = createClient<Schema>({ baseUrl: "https://cms.example.com", site: "main", schema, fetch: cms.impl, token: "aru_read", timeoutMs: 5000, retries: 0 });
      let asked = 0;
      const middleware = aroniaMiddleware(client, {
        baseUrl: "https://cms.example.com",
        fetch: cms.impl,
        cache,
        statistics: false,
        deadlineMs: 5000,
        visitor: (context) => {
          asked++;
          return context.request.headers.get("cookie")?.includes("session=1") ? { groups: ["members"] } : null;
        },
      });
      const cookie = `aronia_preview=${VALID_PREVIEW}${session ? "; session=1" : ""}`;
      const context = contextFor(new Request("https://www.example.com/", { headers: { cookie } }));
      const response = (await middleware(context, async () => {
        if (kind === "route") return new Response("<h1>Hello Ola</h1>", { headers: { "content-type": "text/html", "Cache-Control": "public, s-maxage=600" } });
        const result = await resolvePage(context);
        return result.kind === "page" ? new Response(`<h1>${result.page.entry.fields.heading}</h1>`, { headers: { "content-type": "text/html" } }) : result.response;
      })) as Response;
      expect(asked).toBe(1);
      expect(response.status).toBe(200);
      expect(response.headers.get("Cache-Control")).toBe("private, no-store");
      expect(cache.size).toBe(0);
    }
  });

  it("an empty 404 with a preview cookie is never public, whatever header it set itself", async () => {
    const cms = fakeCms();
    const client = createClient<Schema>({ baseUrl: "https://cms.example.com", site: "main", schema, fetch: cms.impl, token: "aru_read", timeoutMs: 5000, retries: 0 });
    // A limit too large for a timer is capped, so checking the token doesn't fail on it.
    const middleware = aroniaMiddleware(client, { baseUrl: "https://cms.example.com", fetch: cms.impl, cache: null, statistics: false, deadlineMs: 1e13 });
    const ask = async (token: string | null, own: string | null) => {
      const context = contextFor(new Request("https://www.example.com/api/none", token === null ? {} : { headers: { cookie: `aronia_preview=${token}` } }));
      const answer = (await middleware(context, async () => new Response(null, { status: 404, headers: own === null ? {} : { "Cache-Control": own } }))) as Response;
      expect(answer.status).toBe(404);
      return answer.headers.get("Cache-Control");
    };
    for (const own of [null, "public, max-age=60", "private, max-age=600"]) {
      expect(await ask(VALID_PREVIEW, own)).toBe("private, no-store");
      expect(await ask(EXPIRED_PREVIEW, own)).toBe("private, max-age=0");
      expect(await ask(null, own)).toBe(own);
    }
    expect(await ask(EXPIRED_PREVIEW, "no-store")).toBe("no-store");
  });

  it.each([
    ["a page read through Aronia", "read"],
    ["a route with its own public header", "route"],
  ])("with an expired preview cookie and %s, the answer is at least private, max-age=0, with and without a visitor", async (_name, kind) => {
    for (const session of [false, true]) {
      const cms = fakeCms();
      const cache = createTagCache();
      const client = createClient<Schema>({ baseUrl: "https://cms.example.com", site: "main", schema, fetch: cms.impl, token: "aru_read", timeoutMs: 5000, retries: 0 });
      let asked = 0;
      const middleware = aroniaMiddleware(client, {
        baseUrl: "https://cms.example.com",
        fetch: cms.impl,
        cache,
        statistics: false,
        deadlineMs: 5000,
        visitor: (context) => {
          asked++;
          return context.request.headers.get("cookie")?.includes("session=1") ? { groups: ["members"] } : null;
        },
      });
      const cookie = `aronia_preview=${EXPIRED_PREVIEW}${session ? "; session=1" : ""}`;
      const context = contextFor(new Request("https://www.example.com/", { headers: { cookie } }));
      const response = (await middleware(context, async () => {
        if (kind === "route") return new Response("<h1>Hello Ola</h1>", { headers: { "content-type": "text/html", "Cache-Control": "public, s-maxage=600" } });
        const result = await resolvePage(context);
        return result.kind === "page" ? new Response(`<h1>${result.page.entry.fields.heading}</h1>`, { headers: { "content-type": "text/html" } }) : result.response;
      })) as Response;
      expect(asked).toBe(1);
      expect(response.status).toBe(200);
      expect(response.headers.get("Cache-Control")).toBe("private, max-age=0");
      if (kind === "read") {
        const resolve = cms.seen.find((seen) => seen.url.includes("/resolve"));
        expect(resolve?.visitor).toBe(session ? "members" : "public");
      }
      expect(cache.size).toBe(0);
    }
  });

  it("a visitor hook that throws in a preview renders the 500 page, no-store, with the protective headers", async () => {
    const cms = fakeCms();
    const cache = createTagCache();
    const client = createClient<Schema>({ baseUrl: "https://cms.example.com", site: "main", schema, fetch: cms.impl, timeoutMs: 5000, retries: 0 });
    const log = vi.spyOn(console, "error").mockImplementation(() => undefined);
    try {
      const middleware = aroniaMiddleware(client, {
        baseUrl: "https://cms.example.com",
        fetch: cms.impl,
        cache,
        statistics: false,
        deadlineMs: 5000,
        visitor: () => {
          throw new Error("sign-in lookup failed");
        },
      });
      const request = new Request("https://www.example.com/", { headers: { cookie: `aronia_preview=${VALID_PREVIEW}` } });
      const hookError = await (middleware(contextFor(request), async () => new Response("app")) as Promise<Response>).then(() => null, (e: unknown) => e);
      expect(hookError).toBeInstanceOf(Error);
      expect((hookError as Error).message).toBe("sign-in lookup failed");
      const answer = (await middleware(contextFor(request), async () =>
        new Response("<h1>Something went wrong</h1>", { status: 500, headers: { "content-type": "text/html" } }),
      )) as Response;
      expect([answer.status, await answer.text()]).toEqual([500, "<h1>Something went wrong</h1>"]);
      expect(answer.headers.get("Cache-Control")).toContain("no-store");
      expect(answer.headers.get("X-Content-Type-Options")).toBe("nosniff");
      expect(answer.headers.get("Content-Security-Policy")).toBe("frame-ancestors 'self'");
      expect(log).toHaveBeenCalled();
    } finally {
      log.mockRestore();
    }
  });

  it("[timing] a signed-in visitor's request neither reads from nor fills the shared page cache", async () => {
    const cms = fakeCms();
    const cache = createTagCache();
    let renders = 0;
    const client = createClient<Schema>({ baseUrl: "https://cms.example.com", site: "main", schema, fetch: cms.impl, token: "aru_read", timeoutMs: 5000, retries: 0 });
    const middleware = aroniaMiddleware(client, {
      baseUrl: "https://cms.example.com",
      fetch: cms.impl,
      cache,
      statistics: false,
      deadlineMs: 5000,
      visitor: (context) => (context.request.headers.get("cookie")?.includes("session") ? { groups: ["members"] } : null),
    });
    const ask = async (cookie?: string) => {
      const context = contextFor(new Request("https://www.example.com/", cookie ? { headers: { cookie } } : {}));
      renders++;
      return (await middleware(context, async () => {
        const result = await resolvePage(context);
        if (result.kind !== "page") return result.response;
        return new Response(`<h1>${result.page.entry.fields.heading} ${renders}</h1>`, { headers: { "content-type": "text/html" } });
      })) as Response;
    };
    const anonymous = await ask();
    expect(anonymous.headers.get("X-Aronia-Cache")).toBe("miss");
    expect(cache.size).toBe(1);
    const cached = await ask();
    expect(cached.headers.get("X-Aronia-Cache")).toBe("hit");
    const cachedText = await cached.text();

    const signedIn = await ask("session=1");
    expect(signedIn.headers.get("X-Aronia-Cache")).toBeNull();
    expect(signedIn.headers.get("Cache-Control")).toBe("private, max-age=0");
    expect(await signedIn.text()).not.toBe(cachedText);
    // Neither read from the cache nor put anything new in it: the anonymous page is still the one kept.
    expect(cache.size).toBe(1);
    expect(await (await ask()).text()).toBe(cachedText);
  });
});
