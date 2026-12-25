// One time limit for the whole page view, and the visitor hook of aroniaHandler
// (docs/spec/07-frontend.md#per-framework, #members-only-content).
import { describe, expect, it, vi } from "vitest";
import { createClient, createTagCache, isDeadlineError, type Entry } from "@aronia-cms/client";

const responseHeaders = new Map<string, string>();
let status = 200;
const mock = vi.hoisted(() => ({ cookie: undefined as string | undefined }));
vi.mock("@tanstack/react-start/server", () => ({
  getRequest: () => new Request("https://www.example.com/"),
  getRequestHeader: (name: string) => (name === "cookie" ? mock.cookie : undefined),
  getRequestUrl: () => new URL("https://www.example.com/"),
  getResponseHeader: (name: string) => responseHeaders.get(name),
  setResponseHeader: (name: string, value: string) => void responseHeaders.set(name, value),
  setResponseStatus: (code: number) => void (status = code),
}));
const { loadPage, aroniaHandler, withRequest } = await import("../src/server.js");

type Page = Entry<"landingPage", { heading: string }, "en">;
interface Schema {
  types: { landingPage: Page };
  pageTypes: "landingPage";
  sites: { main: { locales: "en" } };
}
const schema = { hash: "sha256:abc", sites: { main: { locales: ["en"], defaultLocale: "en" } } } as const;
const VALID_PREVIEW = "arp_abcdefghijklmnop";
const EXPIRED_PREVIEW = "arp_expiredexpired12";
const site = { id: "main", locales: ["en"], defaultLocale: "en", urlStrategy: "singleLocale", origin: "https://www.example.com", indexable: true, meta: { cacheTags: [] } };

/** A CMS that counts requests, and either never answers (`hang`) or answers with the visitor's groups as the heading. */
function fakeCms() {
  const calls: string[] = [];
  const state = { hang: false };
  const impl = (async (input: RequestInfo | URL, init?: RequestInit) => {
    const request = new Request(input, init);
    const url = new URL(request.url);
    calls.push(url.pathname + url.search);
    if (state.hang) return new Promise<Response>(() => {});
    if (url.pathname === "/api/query/v1/preview") {
      const token = request.headers.get("authorization")?.replace(/^Bearer /, "");
      return token === VALID_PREVIEW
        ? Response.json({ kind: "preview", site: "main", changesets: [], shared: true, expiresAt: null })
        : Response.json({ code: "unauthenticated", reason: "invalidToken", title: "No", status: 401 }, { status: 401 });
    }
    if (url.pathname === "/api/query/v1/sites/main") return Response.json(site);
    const heading = request.headers.get("aronia-visitor-groups") ?? "public";
    return Response.json(
      {
        kind: "entry",
        entry: { id: "0195-home", type: "landingPage", locale: "en", sys: { site: "main", version: "1", status: "published", title: heading, url: "/", alternates: {}, requestedLocale: "en" }, fields: { heading } },
        route: { site: "main", locale: "en", path: "/" },
        breadcrumbs: [],
        meta: { cacheTags: ["e:0195-home"] },
      },
      { headers: { "Cache-Tag": "e:0195-home" } },
    );
  }) as typeof fetch;
  return { impl, calls, state };
}

describe("a page view's time limit", () => {
  const baseUrl = "https://cms.example.com";

  const fresh = () => {
    responseHeaders.clear();
    status = 200;
  };

  it("[timing] bounds the page's reads at deadlineMs with a DeadlineError, keeps no page, and gives its error render only what is left", async () => {
    fresh();
    const cms = fakeCms();
    cms.state.hang = true;
    const client = createClient<Schema>({ baseUrl, site: "main", schema, fetch: cms.impl, timeoutMs: 5000, retries: 3 });
    const cache = createTagCache();
    const handler = aroniaHandler({ baseUrl, cache, statistics: false, deadlineMs: 80 });
    const warn = vi.spyOn(console, "warn").mockImplementation(() => undefined);
    try {
      const started = Date.now();
      let lateCalls = -1;
      let lateError: unknown = undefined;
      const response = await handler(new Request("https://www.example.com/"), async () => {
        const error = await loadPage(client, "/", { baseUrl, fetch: cms.impl }).catch((e: unknown) => e);
        expect(isDeadlineError(error)).toBe(true);
        expect(error).toMatchObject({ status: 0, code: "unavailable", reason: "deadline" });
        expect(cache.size).toBe(0);
        // The error render reads too: its read starts nothing, and fails at once with the same typed error.
        const before = cms.calls.length;
        lateError = await withRequest(client, (c) => c.site(), { baseUrl, fetch: cms.impl }).catch((e: unknown) => e);
        lateCalls = cms.calls.length - before;
        return new Response("<h1>Something went wrong</h1>", { status: 500, headers: { "content-type": "text/html" } });
      });
      const elapsed = Date.now() - started;
      expect(isDeadlineError(lateError)).toBe(true);
      expect(lateCalls).toBe(0);
      expect(elapsed).toBeGreaterThanOrEqual(50);
      expect(elapsed).toBeLessThan(2000);
      expect(response.status).toBe(500);
      expect(await response.text()).toContain("Something went wrong");
      expect(responseHeaders.get("Cache-Control")).toBe("no-store");
      expect(response.headers.get("X-Content-Type-Options")).toBe("nosniff");
      expect(response.headers.get("Content-Security-Policy")).toBe("frame-ancestors 'self'");
      expect(cache.size).toBe(0);
    } finally {
      warn.mockRestore();
    }
  });

  it("[timing] those waiting for the same render get the same answer, and the next request tries again", async () => {
    fresh();
    const cms = fakeCms();
    cms.state.hang = true;
    const client = createClient<Schema>({ baseUrl, site: "main", schema, fetch: cms.impl, timeoutMs: 100, retries: 1 });
    const cache = createTagCache();
    const handler = aroniaHandler({ baseUrl, cache, statistics: false, deadlineMs: 100 });
    const warn = vi.spyOn(console, "warn").mockImplementation(() => undefined);
    try {
      const render = async () => {
        await loadPage(client, "/", { baseUrl, fetch: cms.impl });
        return new Response("ok", { headers: { "content-type": "text/html", "Cache-Tag": responseHeaders.get("Cache-Tag") ?? "" } });
      };
      const started = Date.now();
      const [a, b] = await Promise.allSettled([handler(new Request("https://www.example.com/"), render), handler(new Request("https://www.example.com/"), render)]);
      expect(Date.now() - started).toBeLessThan(2000);
      for (const result of [a, b]) {
        expect(result.status).toBe("rejected");
        expect(isDeadlineError((result as PromiseRejectedResult).reason)).toBe(true);
      }
      expect(cache.size).toBe(0);

      // The same handler and client: a caller that gave up is no longer joined by new ones.
      cms.state.hang = false;
      const next = await handler(new Request("https://www.example.com/"), render);
      expect(next.status).toBe(200);
      expect(next.headers.get("X-Aronia-Cache")).toBe("miss");
      expect(cache.size).toBe(1);
    } finally {
      warn.mockRestore();
    }
  });

  it("refuses a deadlineMs that isn't a number of milliseconds, and 0 turns the limit off", async () => {
    fresh();
    expect(() => aroniaHandler({ baseUrl, deadlineMs: -1 })).toThrow(TypeError);
    const cms = fakeCms();
    const client = createClient<Schema>({ baseUrl, site: "main", schema, fetch: cms.impl, timeoutMs: 80, retries: 0 });
    const handler = aroniaHandler({ baseUrl, cache: null, statistics: false, deadlineMs: 0 });
    cms.state.hang = true;
    const started = Date.now();
    const error = await handler(new Request("https://www.example.com/"), async () => {
      throw await loadPage(client, "/", { baseUrl, fetch: cms.impl }).catch((e: unknown) => e);
    }).catch((e: unknown) => e);
    expect(Date.now() - started).toBeLessThan(2000);
    // Without the page limit it is the attempt's own timeout.
    expect(error).toMatchObject({ code: "unavailable", reason: "timeout" });
  });

  it("[timing] a signed-in visitor's request neither reads from nor fills the shared page cache", async () => {
    fresh();
    const cms = fakeCms();
    const client = createClient<Schema>({ baseUrl, site: "main", schema, fetch: cms.impl, token: "arr_server", timeoutMs: 5000, retries: 0 });
    const cache = createTagCache();
    const handler = aroniaHandler({
      baseUrl,
      cache,
      statistics: false,
      deadlineMs: 5000,
      visitor: (request) => (request.headers.get("cookie")?.includes("session") ? { groups: ["members"] } : null),
    });
    let renders = 0;
    const render = async () => {
      renders++;
      const { page } = await loadPage(client, "/", { baseUrl, fetch: cms.impl });
      return new Response(`${page.entry.fields.heading} ${renders}`, { headers: { "content-type": "text/html", "Cache-Tag": "e:0195-home" } });
    };
    const ask = (cookie?: string) => {
      responseHeaders.clear();
      return handler(new Request("https://www.example.com/", cookie ? { headers: { cookie } } : {}), render);
    };

    const anonymous = await ask();
    expect([anonymous.status, anonymous.headers.get("X-Aronia-Cache"), await anonymous.text()]).toEqual([200, "miss", "public 1"]);
    expect(cache.size).toBe(1);
    const cached = await ask();
    expect([cached.headers.get("X-Aronia-Cache"), await cached.text()]).toEqual(["hit", "public 1"]);

    const signedIn = await ask("session=1");
    expect(signedIn.status).toBe(200);
    expect(signedIn.headers.get("X-Aronia-Cache")).toBeNull();
    expect(responseHeaders.get("Cache-Control")).toBe("private, max-age=0");
    expect(await signedIn.text()).toBe("members 2");
    // Neither read from the shared cache nor put anything in it.
    expect(cache.size).toBe(1);
    const again = await ask();
    expect([again.headers.get("X-Aronia-Cache"), await again.text()]).toEqual(["hit", "public 1"]);

    // A signed-in visitor first: nothing of theirs is kept for the next visitor.
    const freshCache = createTagCache();
    const signedInOnly = aroniaHandler({
      baseUrl,
      cache: freshCache,
      statistics: false,
      deadlineMs: 5000,
      visitor: (request) => (request.headers.get("cookie")?.includes("session") ? { groups: ["members"] } : null),
    });
    const first = await signedInOnly(new Request("https://www.example.com/", { headers: { cookie: "session=1" } }), async () => {
      const { page } = await loadPage(client, "/", { baseUrl, fetch: cms.impl });
      return new Response(page.entry.fields.heading, { headers: { "content-type": "text/html", "Cache-Tag": "e:0195-home" } });
    });
    expect(await first.text()).toBe("members");
    expect(first.headers.get("X-Aronia-Cache")).toBeNull();
    expect(freshCache.size).toBe(0);
    const any = await signedInOnly(new Request("https://www.example.com/"), async () => {
      const { page } = await loadPage(client, "/", { baseUrl, fetch: cms.impl });
      return new Response(page.entry.fields.heading, { headers: { "content-type": "text/html", "Cache-Tag": "e:0195-home" } });
    });
    expect([any.headers.get("X-Aronia-Cache"), await any.text()]).toEqual(["miss", "public"]);
  });

  it("when the hook names a visitor, the final answer is private, max-age=0 whatever its reads or route headers said, and no-store for an error", async () => {
    fresh();
    const cms = fakeCms();
    const client = createClient<Schema>({ baseUrl, site: "main", schema, fetch: cms.impl, token: "arr_server", timeoutMs: 5000, retries: 0 });
    const handler = aroniaHandler({
      baseUrl,
      cache: null,
      statistics: false,
      deadlineMs: 5000,
      visitor: () => ({ groups: ["members"] }),
    });
    // The page's own read names visitor: null, so withRequest sets public; the hook still makes the answer private.
    const viaPublicRead = await handler(new Request("https://www.example.com/"), async () => {
      const { page } = await loadPage(client, "/", { baseUrl, fetch: cms.impl, visitor: null });
      return new Response(page.entry.fields.heading, {
        headers: { "content-type": "text/html", "Cache-Control": responseHeaders.get("Cache-Control") ?? "" },
      });
    });
    expect(await viaPublicRead.text()).toBe("public");
    expect(viaPublicRead.headers.get("Cache-Control")).toBe("private, max-age=0");

    // A route that makes no Aronia read and sets a public header of its own.
    const ownHeader = await handler(
      new Request("https://www.example.com/"),
      () => new Response("<h1>Hello Ola</h1>", { headers: { "content-type": "text/html", "Cache-Control": "public, s-maxage=600" } }),
    );
    expect(ownHeader.headers.get("Cache-Control")).toBe("private, max-age=0");

    // An explicit private or no-store stays as it is.
    for (const kept of ["private, max-age=30", "no-store"]) {
      const answer = await handler(
        new Request("https://www.example.com/"),
        () => new Response("<h1>Hello Ola</h1>", { headers: { "content-type": "text/html", "Cache-Control": kept } }),
      );
      expect(answer.headers.get("Cache-Control")).toBe(kept);
    }

    // A signed-in visitor's error page is no-store, also when an earlier read set private, max-age=0.
    const failed = await handler(
      new Request("https://www.example.com/"),
      () => new Response("<h1>Something went wrong</h1>", { status: 503, headers: { "content-type": "text/html", "Cache-Control": "private, max-age=0" } }),
    );
    expect([failed.status, failed.headers.get("Cache-Control")]).toEqual([503, "no-store"]);
  });

  it("the time the visitor hook takes counts toward the page view's limit", async () => {
    fresh();
    const cms = fakeCms();
    const client = createClient<Schema>({ baseUrl, site: "main", schema, fetch: cms.impl, timeoutMs: 5000, retries: 0 });
    const handler = aroniaHandler({
      baseUrl,
      cache: null,
      statistics: false,
      deadlineMs: 20,
      visitor: async () => {
        await new Promise((resolve) => setTimeout(resolve, 60));
        return null;
      },
    });
    let failure: unknown;
    await handler(new Request("https://www.example.com/"), async () => {
      failure = await loadPage(client, "/", { baseUrl, fetch: cms.impl }).catch((error: unknown) => error);
      return new Response("late", { status: 500 });
    });
    expect(failure).toMatchObject({ code: "unavailable", reason: "deadline" });
  });

  it("a visitor hook that throws answers 500, no-store, with the protective headers, never the cached public page", async () => {
    fresh();
    const cms = fakeCms();
    const client = createClient<Schema>({ baseUrl, site: "main", schema, fetch: cms.impl, timeoutMs: 5000, retries: 0 });
    const cache = createTagCache();
    const publicHandler = aroniaHandler({ baseUrl, cache, statistics: false, deadlineMs: 5000 });
    const cached = await publicHandler(new Request("https://www.example.com/"), async () => {
      const { page } = await loadPage(client, "/", { baseUrl, fetch: cms.impl });
      return new Response(page.entry.fields.heading, { headers: { "content-type": "text/html", "Cache-Tag": "e:0195-home" } });
    });
    expect([cached.headers.get("X-Aronia-Cache"), await cached.text()]).toEqual(["miss", "public"]);
    expect(cache.size).toBe(1);

    const log = vi.spyOn(console, "error").mockImplementation(() => undefined);
    try {
      let rendered = 0;
      const throwing = aroniaHandler({
        baseUrl,
        cache,
        statistics: false,
        deadlineMs: 5000,
        visitor: () => {
          throw new Error("sign-in lookup failed");
        },
      });
      const answer = await throwing(new Request("https://www.example.com/"), async () => {
        rendered++;
        return new Response("public app", { headers: { "content-type": "text/html" } });
      });
      expect(rendered).toBe(0);
      expect(answer.status).toBe(500);
      expect(await answer.text()).toContain("Something went wrong");
      expect(answer.headers.get("Cache-Control")).toBe("no-store");
      expect(answer.headers.get("X-Content-Type-Options")).toBe("nosniff");
      expect(answer.headers.get("Content-Security-Policy")).toBe("frame-ancestors 'self'");
      expect(cache.size).toBe(1);
      expect(log).toHaveBeenCalled();
    } finally {
      log.mockRestore();
    }
  });

  it.each([
    ["a page read through Aronia", "read"],
    ["a route with its own public header", "route"],
  ])("with a valid preview cookie and %s, the hook is asked and the answer is private, no-store, with and without a visitor", async (_name, kind) => {
    fresh();
    const cms = fakeCms();
    const client = createClient<Schema>({ baseUrl, site: "main", schema, fetch: cms.impl, token: "arr_server", timeoutMs: 5000, retries: 0 });
    for (const session of [false, true]) {
      let asked = 0;
      const cache = createTagCache();
      const handler = aroniaHandler({
        baseUrl,
        fetch: cms.impl,
        cache,
        statistics: false,
        deadlineMs: 5000,
        visitor: (request) => {
          asked++;
          return request.headers.get("cookie")?.includes("session=1") ? { groups: ["members"] } : null;
        },
      });
      const cookie = `aronia_preview=${VALID_PREVIEW}${session ? "; session=1" : ""}`;
      const response = await handler(new Request("https://www.example.com/", { headers: { cookie } }), async () => {
        if (kind === "route") return new Response("<h1>Hello Ola</h1>", { headers: { "content-type": "text/html", "Cache-Control": "public, s-maxage=600" } });
        const text = await withRequest(client, async () => "Draft home", { baseUrl, fetch: cms.impl });
        return new Response(text, {
          headers: {
            "content-type": "text/html",
            "Cache-Control": responseHeaders.get("Cache-Control") ?? "",
            "Aronia-Preview-Admin": responseHeaders.get("Aronia-Preview-Admin") ?? "none",
          },
        });
      });
      expect(asked).toBe(1);
      expect(response.status).toBe(200);
      expect(response.headers.get("Cache-Control")).toBe("private, no-store");
      expect(cache.size).toBe(0);
    }
  });

  it.each([
    ["a page read through Aronia", "read"],
    ["a route with its own public header", "route"],
  ])("with an expired preview cookie and %s, the answer is at least private, max-age=0, with and without a visitor", async (_name, kind) => {
    fresh();
    const cms = fakeCms();
    const client = createClient<Schema>({ baseUrl, site: "main", schema, fetch: cms.impl, token: "arr_server", timeoutMs: 5000, retries: 0 });
    for (const session of [false, true]) {
      let asked = 0;
      const cache = createTagCache();
      const handler = aroniaHandler({
        baseUrl,
        fetch: cms.impl,
        cache,
        statistics: false,
        deadlineMs: 5000,
        visitor: (request) => {
          asked++;
          return request.headers.get("cookie")?.includes("session=1") ? { groups: ["members"] } : null;
        },
      });
      const cookie = `aronia_preview=${EXPIRED_PREVIEW}${session ? "; session=1" : ""}`;
      let heading: string | null = null;
      const response = await handler(new Request("https://www.example.com/", { headers: { cookie } }), async () => {
        if (kind === "route") return new Response("<h1>Hello Ola</h1>", { headers: { "content-type": "text/html", "Cache-Control": "public, s-maxage=600" } });
        const result = await loadPage(client, "/", { baseUrl, fetch: cms.impl });
        heading = result.page.entry.fields.heading;
        return new Response(`<h1>${heading}</h1>`, { headers: { "content-type": "text/html", "Cache-Control": responseHeaders.get("Cache-Control") ?? "" } });
      });
      expect(asked).toBe(1);
      expect(response.status).toBe(200);
      expect(response.headers.get("Cache-Control")).toBe("private, max-age=0");
      if (kind === "read") expect(heading).toBe(session ? "members" : "public");
      expect(cache.size).toBe(0);
    }
  });

  it("a visitor hook that throws in a preview answers 500, no-store, with the protective headers", async () => {
    fresh();
    const log = vi.spyOn(console, "error").mockImplementation(() => undefined);
    try {
      let rendered = 0;
      const handler = aroniaHandler({
        baseUrl,
        cache: createTagCache(),
        statistics: false,
        deadlineMs: 5000,
        visitor: () => {
          throw new Error("sign-in lookup failed");
        },
      });
      const response = await handler(
        new Request("https://www.example.com/", { headers: { cookie: `aronia_preview=${VALID_PREVIEW}` } }),
        async () => {
          rendered++;
          return new Response("app", { headers: { "content-type": "text/html" } });
        },
      );
      expect(rendered).toBe(0);
      expect(response.status).toBe(500);
      expect(await response.text()).toContain("Something went wrong");
      expect(response.headers.get("Cache-Control")).toBe("no-store");
      expect(response.headers.get("X-Content-Type-Options")).toBe("nosniff");
      expect(response.headers.get("Content-Security-Policy")).toBe("frame-ancestors 'self'");
      expect(log).toHaveBeenCalled();
    } finally {
      log.mockRestore();
    }
  });

  it("[timing] deadlineMs: 0 adds no limit to withRequest or loadPage", async () => {
    fresh();
    const slowCms = (async (input: RequestInfo | URL, init?: RequestInit) => {
      const request = new Request(input, init);
      const url = new URL(request.url);
      await new Promise((resolve) => setTimeout(resolve, url.pathname.endsWith("/resolve") ? 60 : 0));
      if (url.pathname === "/api/query/v1/sites/main") return Response.json(site);
      return Response.json({
        kind: "entry",
        entry: { id: "1", type: "landingPage", locale: "en", sys: { site: "main", title: "Home", url: "/" }, fields: { heading: "Home" } },
        route: { site: "main", locale: "en", path: "/" },
        breadcrumbs: [],
        meta: { cacheTags: ["e:1"] },
      });
    }) as typeof fetch;
    const client = createClient<Schema>({ baseUrl, site: "main", schema, fetch: slowCms, token: "arr_server", timeoutMs: 5000, retries: 0 });
    expect(await withRequest(client, (c) => c.resolve("/").then((p) => p.kind), { baseUrl, fetch: slowCms, deadlineMs: 0 })).toBe("entry");
    expect((await loadPage(client, "/", { baseUrl, fetch: slowCms, deadlineMs: 0 })).page.entry.fields.heading).toBe("Home");
  });
});
