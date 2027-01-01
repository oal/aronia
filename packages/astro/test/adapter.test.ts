import { readFileSync } from "node:fs";
import { describe, expect, expectTypeOf, it, vi } from "vitest";
import type { APIContext } from "astro";
import { createClient, createTagCache, signWebhook, type AroniaClient, type Entry, type ResolvedEntry } from "@aronia-cms/client";
import { toHtml, type RichText } from "@aronia-cms/richtext";
import { stegaEncode } from "@aronia-cms/preview";
import { defineTemplates, editableFor, pageHead, pageOf, aroniaMiddleware, resolvePage, richTextSegments, seoHead, type AroniaLocals, type ResolvedPage, type TemplateProps } from "../src/index.js";

type Page = Entry<"landingPage", { heading: string }, "en" | "nb">;
interface Schema {
  types: { landingPage: Page };
  pageTypes: "landingPage";
  sites: { main: { locales: "en" | "nb" } };
}

const sys = { site: "main", version: "1", status: "published" as const, title: "Home", url: "/", alternates: { nb: "/nb" }, createdAt: "", updatedAt: "", publishedAt: "", firstPublishedAt: "", parent: null, requestedLocale: "en" as const };
const token = "arp_abcdefghijklmnop";

/** A CMS: resolve answers by path (and from the preview stack with the token), and the preview check knows one token. */
const cms: typeof fetch = async (input, init) => {
  const request = new Request(input, init);
  const url = new URL(request.url);
  const preview = request.headers.get("authorization") === `Bearer ${token}`;
  if (url.pathname === "/api/query/v1/preview") {
    return preview
      ? Response.json({ kind: "preview", site: "main", changesets: ["cs"], shared: false, cursor: "40", expiresAt: null })
      : Response.json({ code: "unauthenticated", reason: "invalidToken", title: "No", status: 401 }, { status: 401 });
  }
  if (url.pathname === "/api/query/v1/sites/main") {
    return Response.json({ id: "main", locales: ["en", "nb"], defaultLocale: "en", urlStrategy: "localePrefixExceptDefault", origin: "https://www.example.com",
      origins: { en: "https://www.example.com", nb: "https://www.example.com" }, indexable: true, meta: { cacheTags: [] } });
  }
  const path = url.searchParams.get("path");
  if (path === "/members") {
    // Members-only (M20): a read token's request for a visitor in "members" reads it, as does the token without the
    // header (it holds the group); anyone else is refused.
    const groups = request.headers.get("aronia-visitor-groups") ?? (request.headers.get("authorization") === "Bearer aru_read_token" ? "members" : null);
    if (groups === null || groups === "public") return Response.json({ code: "unauthenticated", reason: "restricted", title: "Sign in", status: 401, visibility: [["members"]] }, { status: 401 });
    if (groups !== "members") return Response.json({ code: "refused", reason: "restricted", title: "Members only", status: 403, visibility: [["members"]] }, { status: 403 });
    return Response.json(
      { kind: "entry", entry: { id: "0195-members", type: "landingPage", locale: "en", sys: { ...sys, url: "/members" }, fields: { heading: "For members" } }, route: { site: "main", locale: "en", path: "/members" }, breadcrumbs: [], meta: { cacheTags: ["e:0195-members"] } },
      { headers: { "Cache-Tag": "e:0195-members" } },
    );
  }
  if (path === "/old") return Response.json({ kind: "redirect", location: "/", status: 301, meta: { cacheTags: ["r:main:en"] } });
  if (path === "/About") return Response.json({ kind: "redirect", location: "/about", status: 301, meta: { cacheTags: ["r:main:en", "e:0195-about"] } });
  if (path === "/gone") return Response.json({ kind: "gone", locale: "en", meta: { cacheTags: ["r:main:en", "e:0195-gone"] } });
  if (path !== "/") return Response.json({ code: "not_found", reason: "route", title: "Not found", status: 404 }, { status: 404, headers: { "Cache-Tag": "r:main:en" } });
  const heading = preview ? "Draft home" : "Home";
  return Response.json(
    { kind: "entry", entry: { id: "0195-home", type: "landingPage", locale: "en", sys, fields: { heading } }, route: { site: "main", locale: "en", path: "/" }, breadcrumbs: [], meta: { cacheTags: ["e:0195-home", "r:main:en"] } },
    { headers: { "Cache-Tag": "e:0195-home,r:main:en" } },
  );
};

const client = createClient<Schema>({ baseUrl: "https://cms.example.com", site: "main", fetch: cms });
const secret = "whsec_" + btoa("a-secret-of-thirty-two-bytes-ok!");

/** The parts of Astro's context the middleware and resolvePage use. */
function contextFor(request: Request, prerendered = false): APIContext & { locals: { aronia?: AroniaLocals<Schema> } } {
  return { request, url: new URL(request.url), locals: {}, isPrerendered: prerendered } as unknown as APIContext & { locals: { aronia?: AroniaLocals<Schema> } };
}

/** A page the middleware renders: the catch-all's frontmatter (resolvePage) and its HTML. */
async function page(context: ReturnType<typeof contextFor>): Promise<Response> {
  const result = await resolvePage(context);
  if (result.kind !== "page") return result.response;
  const editable = editableFor(result.preview);
  const attributes = Object.entries(editable(result.page.entry, "heading")).map(([k, v]) => ` ${k}="${v}"`).join("");
  return new Response(`<h1${attributes}>${result.page.entry.fields.heading}</h1>`, { headers: { "content-type": "text/html" } });
}

/** The rest of a path as a visitor wrote it, as the router has it, and as resolve keeps it; the CMS's own tests run the same. */
const { rests, froms, misses } = JSON.parse(readFileSync(new URL("../../../tests/fixtures/redirects/paths.json", import.meta.url), "utf8")) as {
  rests: { sent: string; start: string; kept: string }[];
  froms: { sent: string; start: string }[];
  misses: { sent: string; start: string }[];
};

describe("aroniaMiddleware and resolvePage", () => {
  const options = { baseUrl: "https://cms.example.com", fetch: cms, revalidateSecret: "" };

  it("sends a page's select, per page type, in the one resolve", async () => {
    const selects: (string | null)[] = [];
    const recording: typeof fetch = async (input, init) => {
      selects.push(new URL(new Request(input, init).url).searchParams.get("select"));
      return cms(input, init);
    };
    const schema = { hash: "sha256:x", sites: { main: { locales: ["en", "nb"], defaultLocale: "en" } }, types: { landingPage: { kind: "page", fields: { heading: { kind: "string" } } } } } as const;
    const typed = createClient<Schema>({ baseUrl: "https://cms.example.com", site: "main", fetch: recording, schema });
    const middleware = aroniaMiddleware(typed, { ...options, fetch: recording, cache: null });
    const context = contextFor(new Request("https://www.example.com/"));
    await middleware(context, async () => {
      const result = await resolvePage(context, { select: { "*": true, "...landingPage": { heading: true } } });
      if (result.kind !== "page") return result.response;
      return new Response(result.page.entry.fields.heading);
    });
    expect(selects).toContain("*,...landingPage{heading}");
    // Templates declared with the page's select get the entry as it returns it.
    const pageSelect = { heading: true } as const;
    const templates = defineTemplates<Schema, typeof pageSelect>()({ landingPage: { component: (props: TemplateProps<Schema, "landingPage", typeof pageSelect>) => props.entry.fields.heading } });
    expectTypeOf<Parameters<typeof templates.landingPage.component>[0]["entry"]>().toEqualTypeOf<Entry<"landingPage", { heading: string }, "en" | "nb">>();
    // A layout names the page by the same select.
    expectTypeOf<ResolvedPage<Schema, typeof pageSelect>["entry"]>().toEqualTypeOf<Entry<"landingPage", { heading: string }, "en" | "nb">>();
  });

  it("resolves a page through the request's client and tags the response, publicly cached", async () => {
    const middleware = aroniaMiddleware(client, { ...options, cache: null });
    const context = contextFor(new Request("https://www.example.com/"));
    const response = (await middleware(context, () => page(context))) as Response;
    expect(await response.text()).toBe("<h1>Home</h1>");
    expect(response.headers.get("Cache-Tag")).toBe("e:0195-home,r:main:en");
    expect(response.headers.get("Cache-Control")).toContain("s-maxage");
    expect(context.locals.aronia?.preview).toBeNull();
  });

  it("caps the Cache-Tag header to the budget with and without a page cache", async () => {
    for (const [cache, expected] of [
      [null, "s:main,x:main"],
      [createTagCache({ maxTags: 1 }), "s:main,x:main"],
    ] as const) {
      const middleware = aroniaMiddleware(client, { ...options, cache, maxTags: 1 });
      const context = contextFor(new Request("https://www.example.com/"));
      const response = (await middleware(context, () => page(context))) as Response;
      expect(response.headers.get("Cache-Tag")).toBe(expected);
    }
  });

  it("caps an e:-only page over the budget with the request's site, with and without a page cache", async () => {
    for (const cache of [null, createTagCache({ maxTags: 1 })]) {
      const middleware = aroniaMiddleware(client, { ...options, cache, maxTags: 1 });
      const context = contextFor(new Request("https://www.example.com/by-id"));
      const response = (await middleware(context, async () => new Response("ok", { headers: { "Cache-Tag": "e:1,e:2" } }))) as Response;
      expect(response.headers.get("Cache-Tag")).toBe("s:main,x:main");
      expect(response.headers.has("Aronia-Site")).toBe(false);
    }
  });

  it("keeps the union of a page's reads before capping, then caps it at the budget", async () => {
    const middleware = aroniaMiddleware(client, { ...options, cache: null, maxTags: 3 });
    const context = contextFor(new Request("https://www.example.com/"));
    const response = (await middleware(context, async () => {
      const rendered = await page(context);
      return new Response(await rendered.text(), { status: rendered.status, headers: { "content-type": "text/html", "Cache-Tag": "l:main:article:en" } });
    })) as Response;
    expect(response.headers.get("Cache-Tag")).toBe("l:main:article:en,e:0195-home,r:main:en");
    const tight = aroniaMiddleware(client, { ...options, cache: null, maxTags: 2 });
    const tightContext = contextFor(new Request("https://www.example.com/"));
    const capped = (await tight(tightContext, async () => {
      const rendered = await page(tightContext);
      return new Response(await rendered.text(), { status: rendered.status, headers: { "content-type": "text/html", "Cache-Tag": "l:main:article:en" } });
    })) as Response;
    expect(capped.headers.get("Cache-Tag")).toBe("s:main,x:main");
  });

  it("reads members-only pages for the app's signed-in visitor, privately, and answers 401 or 403 otherwise", async () => {
    const reader = createClient<Schema>({ baseUrl: "https://cms.example.com", site: "main", fetch: cms, token: "aru_read_token" });
    const cache = createTagCache();
    const middleware = aroniaMiddleware(reader, {
      ...options, cache,
      visitor: (context) => {
        const cookie = context.request.headers.get("cookie") ?? "";
        return cookie.includes("member") ? { groups: ["members"] } : cookie.includes("guest") ? { groups: [] } : null;
      },
    });
    const visit = async (cookie?: string) => {
      const context = contextFor(new Request("https://www.example.com/members", cookie ? { headers: { cookie } } : {}));
      const response = (await middleware(context, async () => {
        const result = await resolvePage(context);
        if (result.kind === "restricted") return result.response;
        return result.kind === "page" ? new Response(result.page.entry.fields.heading) : result.response;
      })) as Response;
      return response;
    };
    const member = await visit("session=member");
    expect(await member.text()).toBe("For members");
    expect(member.headers.get("Cache-Control")).toBe("private, max-age=0");
    const anonymous = await visit();
    expect(anonymous.status).toBe(401);
    expect(anonymous.headers.get("Cache-Control")).toBe("private, no-store");
    const guest = await visit("session=guest");
    expect(guest.status).toBe(403);
    expect(cache.size).toBe(0);
  });

  it("reads as a visitor who isn't signed in without the visitor hook, never with the read token's groups", async () => {
    const reader = createClient<Schema>({ baseUrl: "https://cms.example.com", site: "main", fetch: cms, token: "aru_read_token" });
    const cache = createTagCache();
    const middleware = aroniaMiddleware(reader, { ...options, cache });
    const context = contextFor(new Request("https://www.example.com/members"));
    const response = (await middleware(context, async () => {
      const result = await resolvePage(context);
      if (result.kind === "restricted") return result.response;
      return result.kind === "page" ? new Response(result.page.entry.fields.heading) : result.response;
    })) as Response;
    expect(response.status).toBe(401);
    expect(response.headers.get("Cache-Control")).toBe("private, no-store");
    expect(cache.size).toBe(0);
  });

  it("reads the preview stack with the cookie's token, with editable attributes, never cached", async () => {
    const cache = createTagCache();
    const middleware = aroniaMiddleware(client, { ...options, cache });
    const context = contextFor(new Request("https://www.example.com/", { headers: { cookie: `aronia_preview=${token}` } }));
    const response = (await middleware(context, () => page(context))) as Response;
    expect(await response.text()).toBe('<h1 data-aronia="0195-home:en:heading">Draft home</h1>');
    expect(response.headers.get("Cache-Control")).toBe("private, no-store");
    expect(context.locals.aronia?.preview?.changesets).toEqual(["cs"]);
    // Checked before the page reads anything, for the bridge to give its stream.
    expect(context.locals.aronia?.preview?.cursor).toBe("40");
    expect(cache.size).toBe(0);
  });

  it("fails closed when the site can't be read: the site is null, the head noindex, and the warning comes once", async () => {
    // This CMS can't answer GET /sites/{site}: reading the site fails.
    const failing = createClient<Schema>({
      baseUrl: "https://cms.example.com", site: "main", retries: 0,
      fetch: async (input, init) =>
        new URL(new Request(input, init).url).pathname === "/api/query/v1/sites/main"
          ? Response.json({ code: "internal", title: "Unavailable", status: 503 }, { status: 503 })
          : cms(input, init),
    });
    const warn = vi.spyOn(console, "warn").mockImplementation(() => {});
    try {
      vi.resetModules();
      const fresh = await import("../src/index.js");
      const middleware = fresh.aroniaMiddleware(failing, { ...options, cache: null });
      const sites: unknown[] = [];
      for (let i = 0; i < 2; i++) {
        const context = contextFor(new Request("https://www.example.com/"));
        const response = await middleware(context, async () => {
          const result = await fresh.resolvePage(context);
          if (result.kind === "page") {
            sites.push(result.site);
            expect(fresh.seoHead(result.page, { site: result.site }).noIndex).toBe(true);
          }
          return new Response("ok");
        });
        // Never kept: a cached noindex page would outlive the blip.
        expect((response as Response).headers.get("Cache-Control")).toBe("no-store");
      }
      expect(sites).toEqual([null, null]);
      expect(warn).toHaveBeenCalledTimes(1);
      expect(String(warn.mock.calls[0]![0])).toContain("noindex");
    } finally {
      warn.mockRestore();
    }
  });

  it("puts the resolved page in the locals, and leaves it null for a redirect and a 404", async () => {
    const middleware = aroniaMiddleware(client, { ...options, cache: null });
    const check = async (path: string) => {
      const context = contextFor(new Request(`https://www.example.com${path}`));
      await middleware(context, async () => {
        const result = await resolvePage(context);
        return result.kind === "page" ? new Response(result.page.entry.id) : result.response;
      });
      return pageOf(context.locals);
    };
    expect((await check("/"))?.entry.id).toBe("0195-home");
    expect(await check("/old")).toBeNull();
    expect(await check("/missing")).toBeNull();
    expect(pageOf(contextFor(new Request("https://www.example.com/")).locals)).toBeNull();
  });

  it("keeps each concurrent request's page in its own locals", async () => {
    const delayed: typeof fetch = async (input, init) => {
      const url = new URL(new Request(input, init).url);
      const path = url.searchParams.get("path");
      if (url.pathname.endsWith("/resolve") && (path === "/a" || path === "/b")) {
        await new Promise((resolve) => setTimeout(resolve, path === "/a" ? 25 : 5));
        const id = path === "/a" ? "0195-a" : "0195-b";
        return Response.json({
          kind: "entry",
          entry: { id, type: "landingPage", locale: "en", sys: { ...sys, url: path }, fields: { heading: id } },
          route: { site: "main", locale: "en", path },
          breadcrumbs: [],
          meta: { cacheTags: [] },
        });
      }
      return cms(input, init);
    };
    const delayedClient = createClient<Schema>({ baseUrl: "https://cms.example.com", site: "main", fetch: delayed });
    const middleware = aroniaMiddleware(delayedClient, { ...options, fetch: delayed, cache: null });
    const request = async (path: string) => {
      const context = contextFor(new Request(`https://www.example.com${path}`));
      const response = (await middleware(context, async () => {
        const result = await resolvePage(context);
        return new Response(result.kind === "page" ? result.page.entry.id : result.kind);
      })) as Response;
      return { id: pageOf(context.locals)?.entry.id ?? null, body: await response.text() };
    };
    expect(await Promise.all([request("/a"), request("/b")])).toEqual([
      { id: "0195-a", body: "0195-a" },
      { id: "0195-b", body: "0195-b" },
    ]);
  });

  it("types the page from the schema's page types", () => {
    type Other = Entry<"other", { heading: string }, "en" | "nb">;
    interface TwoPages {
      types: { landingPage: Page; other: Other };
      pageTypes: "landingPage" | "other";
      sites: { main: { locales: "en" | "nb" } };
    }
    const locals: { aronia?: AroniaLocals<TwoPages> } = {};
    expectTypeOf<AroniaLocals<TwoPages>["page"]>().toEqualTypeOf<ResolvedEntry<Page | Other> | null>();
    expectTypeOf(pageOf(locals)).toEqualTypeOf<ResolvedEntry<Page | Other> | null>();
    expectTypeOf(pageOf(locals)?.entry.locale).toEqualTypeOf<"en" | "nb" | undefined>();
    expectTypeOf(pageOf(locals)?.route.locale).toEqualTypeOf<"en" | "nb" | undefined>();
    expectTypeOf(pageOf(locals)?.breadcrumbs[0]?.sys.locale).toEqualTypeOf<"en" | "nb" | null | undefined>();
    expectTypeOf(pageOf(locals)?.entry.type).toEqualTypeOf<"landingPage" | "other" | undefined>();
    expectTypeOf<ResolvedPage<TwoPages>["entry"]["locale"]>().toEqualTypeOf<"en" | "nb">();
    expectTypeOf<ResolvedPage<TwoPages>["route"]["locale"]>().toEqualTypeOf<"en" | "nb">();
    expectTypeOf<ResolvedPage<TwoPages>["breadcrumbs"][number]["sys"]["locale"]>().toEqualTypeOf<"en" | "nb" | null | undefined>();
  });

  it("accepts a client bound to a site whose locales differ from another site's", () => {
    type LocalizedPage = Entry<"landingPage", { heading: string }, "en" | "nb" | "fr">;
    interface TwoSites {
      types: { landingPage: LocalizedPage };
      pageTypes: "landingPage";
      sites: { main: { locales: "en" | "nb" }; docs: { locales: "en" | "fr" } };
    }
    const accepts = (docs: AroniaClient<TwoSites, "en" | "fr">) =>
      aroniaMiddleware(docs, { baseUrl: "https://cms.example.com", fetch: cms, revalidateSecret: "", cache: null });
    expectTypeOf(accepts).toBeFunction();
  });

  it("returns a redirect's response and an empty 404, whose miss tags reach the 404 page", async () => {
    const middleware = aroniaMiddleware(client, { ...options, cache: null });
    const old = contextFor(new Request("https://www.example.com/old"));
    const moved = (await middleware(old, () => page(old))) as Response;
    expect(moved.status).toBe(301);
    expect(moved.headers.get("Location")).toBe("/");
    // A wrong letter case is the same redirect the CMS answers: permanent, with the CMS's cache tags.
    const wrong = contextFor(new Request("https://www.example.com/About"));
    const caseRedirect = (await middleware(wrong, () => page(wrong))) as Response;
    expect(caseRedirect.status).toBe(301);
    expect(caseRedirect.headers.get("Location")).toBe("/about");
    expect(caseRedirect.headers.get("Cache-Tag")).toBe("r:main:en,e:0195-about");
    const missing = contextFor(new Request("https://www.example.com/missing"));
    const gone = (await middleware(missing, () => page(missing))) as Response;
    expect(gone.status).toBe(404);
    expect(gone.headers.get("Cache-Tag")).toBeNull();
    // Astro renders 404.astro with the same request in its second pass.
    const rendered = (await middleware(missing, async () => new Response("<h1>Not found</h1>", { status: 404, headers: { "content-type": "text/html" } }))) as Response;
    expect(rendered.status).toBe(404);
    expect(rendered.headers.get("Cache-Tag")).toBe("r:main:en");
  });

  it("carries the first pass's responseHeaders and private Cache-Control into the 404 page", async () => {
    for (const [addedCache, ownCache, expected] of [
      ["no-store", null, "no-store"],
      [null, "private, max-age=0", "private, max-age=0"],
    ] as const) {
      const middleware = aroniaMiddleware(client, { ...options, cache: null });
      const context = contextFor(new Request("https://www.example.com/missing"));
      const first = (await middleware(context, async () => {
        const result = await resolvePage(context);
        expect(result.kind).toBe("notFound");
        context.locals.aronia?.responseHeaders?.set("Vary", "Host");
        if (addedCache !== null) context.locals.aronia?.responseHeaders?.set("Cache-Control", addedCache);
        return new Response(null, { status: 404, headers: ownCache === null ? {} : { "Cache-Control": ownCache } });
      })) as Response;
      expect(first.status).toBe(404);
      expect(first.headers.get("Cache-Tag")).toBeNull();
      const second = (await middleware(context, async () => new Response("<h1>Not found</h1>", { status: 404, headers: { "content-type": "text/html" } }))) as Response;
      expect(second.status).toBe(404);
      expect(second.headers.get("Vary")).toContain("Host");
      expect(second.headers.get("Cache-Control")).toBe(expected);
      expect(second.headers.get("Cache-Tag")).toBe("r:main:en");
    }
  });

  it("answers a gone path with 410 and the site's not-found page, tagged and cacheable", async () => {
    const middleware = aroniaMiddleware(client, { ...options, cache: null });
    const context = contextFor(new Request("https://www.example.com/gone"));
    const response = (await middleware(context, async (payload) => {
      if (payload !== undefined) return new Response("<h1>Not found</h1>", { status: 200, headers: { "content-type": "text/html" } });
      const resolved = await resolvePage(context);
      expect(resolved.kind).toBe("notFound");
      if (resolved.kind !== "notFound") throw new Error("expected notFound");
      expect(resolved.response.status).toBe(410);
      return resolved.response;
    })) as Response;
    expect(response.status).toBe(410);
    expect(await response.text()).toBe("<h1>Not found</h1>");
    expect(response.headers.get("Cache-Tag")).toBe("r:main:en,e:0195-gone");
    expect(response.headers.get("Cache-Control")).toContain("s-maxage");
    expect((context.locals as { aronia?: AroniaLocals<Schema> }).aronia?.gone).toBe(true);
    // The page cache keeps only 200s.
    const cache = createTagCache();
    const cached = aroniaMiddleware(client, { ...options, cache });
    const cachedContext = contextFor(new Request("https://www.example.com/gone"));
    const first = (await cached(cachedContext, async (payload) => {
      if (payload !== undefined) return new Response("<h1>Not found</h1>", { status: 200 });
      const resolved = await resolvePage(cachedContext);
      if (resolved.kind !== "notFound") throw new Error("expected notFound");
      return resolved.response;
    })) as Response;
    expect(first.status).toBe(410);
    expect(cache.size).toBe(0);
  });

  it("answers a short page when Astro refuses the rewrite to a prerendered 404, and never hides a 404 page that fails", async () => {
    const middleware = aroniaMiddleware(client, { ...options, cache: null });
    const ask = async (notFoundPage: () => Response) => {
      const context = contextFor(new Request("https://www.example.com/gone"));
      return (await middleware(context, async (payload) => {
        if (payload !== undefined) return notFoundPage();
        const resolved = await resolvePage(context);
        if (resolved.kind !== "notFound") throw new Error("expected notFound");
        return resolved.response;
      })) as Response;
    };
    const refused = await ask(() => {
      throw Object.assign(new Error("Can't rewrite to a prerendered route."), { name: "ForbiddenRewrite" });
    });
    expect(refused.status).toBe(410);
    expect(await refused.text()).toContain("410 Gone");
    expect(refused.headers.get("Cache-Control")).toContain("s-maxage");

    const logged = vi.spyOn(console, "error").mockImplementation(() => {});
    try {
      const broken = await ask(() => { throw new Error("the page is broken"); });
      expect(broken.status).toBe(410);
      expect(broken.headers.get("Cache-Control")).toBe("no-store");
      expect(logged).toHaveBeenCalledOnce();
    } finally {
      logged.mockRestore();
    }
    const failed = await ask(() => new Response("<h1>Something went wrong</h1>", { status: 500, headers: { "content-type": "text/html" } }));
    expect(failed.status).toBe(500);
    expect(failed.headers.get("Cache-Control")).toBe("no-store");
  });

  it("leaves an empty 410 that resolvePage didn't mark alone", async () => {
    const middleware = aroniaMiddleware(client, { ...options, cache: null });
    const context = contextFor(new Request("https://www.example.com/endpoint-gone"));
    const response = (await middleware(context, async () => new Response(null, { status: 410 }))) as Response;
    expect(response.status).toBe(410);
    expect(response.body).toBeNull();
    expect((context.locals as { aronia?: AroniaLocals<Schema> }).aronia?.gone).not.toBe(true);
  });

  it("never caches an error page for a year: a 500 after reading the CMS gets no-store, a 404 stays cacheable", async () => {
    const middleware = aroniaMiddleware(client, { ...options, cache: null });
    const context = contextFor(new Request("https://www.example.com/"));
    const failed = (await middleware(context, async () => {
      await resolvePage(context);
      return new Response("<h1>Something went wrong</h1>", { status: 500, headers: { "content-type": "text/html" } });
    })) as Response;
    expect(failed.status).toBe(500);
    expect(failed.headers.get("Cache-Control")).toBe("no-store");
    const missing = contextFor(new Request("https://www.example.com/missing"));
    const first = (await middleware(missing, () => page(missing))) as Response;
    expect(first.status).toBe(404);
    expect(first.headers.get("Cache-Control")).toBeNull();
    const gone = (await middleware(missing, async () => new Response("<h1>Not found</h1>", { status: 404, headers: { "content-type": "text/html" } }))) as Response;
    expect(gone.status).toBe(404);
    expect(gone.headers.get("Cache-Control")).toContain("s-maxage");
  });

  it("takes an error out of shared caches whatever the page set, also one that read nothing", async () => {
    const middleware = aroniaMiddleware(client, { ...options, cache: null });
    const answer = async (status: number, cacheControl: string) =>
      ((await middleware(contextFor(new Request("https://www.example.com/x")), async () => new Response("x", { status, headers: { "Cache-Control": cacheControl } }))) as Response).headers.get("Cache-Control");
    expect(await answer(503, "public, s-maxage=60")).toBe("no-store");
    expect(await answer(401, "private, no-store")).toBe("private, no-store");
    expect(await answer(404, "public, s-maxage=60")).toBe("public, s-maxage=60");
  });

  it("leaves a response that read nothing alone, and binds only the client for a prerendered page", async () => {
    const middleware = aroniaMiddleware(client, { ...options, cache: null });
    const asset = await middleware(contextFor(new Request("https://www.example.com/robots.txt")), async () => new Response("ok", { headers: { "Cache-Control": "max-age=60" } }));
    expect((asset as Response).headers.get("Cache-Control")).toBe("max-age=60");
    const prerendered = contextFor(new Request("https://www.example.com/"), true);
    await middleware(prerendered, async () => new Response("static"));
    expect((await prerendered.locals.aronia!.client.resolve("/")).kind).toBe("entry");
    expect(prerendered.locals.aronia?.preview).toBeNull();
  });

  it("keeps Astro's URL, no-store and answers a health check when the single site's origins can't be read", async () => {
    const offline: typeof fetch = async () => Response.json({ code: "internal", title: "Unavailable", status: 503 }, { status: 503 });
    const offlineClient = createClient<Schema>({ baseUrl: "https://cms.example.com", site: "main", fetch: offline, retries: 0 });
    const cache = createTagCache();
    const middleware = aroniaMiddleware(offlineClient, { ...options, fetch: offline, cache });
    const context = contextFor(new Request("http://localhost:4321/healthz", { headers: { host: "10.0.0.3:4321" } }));
    const response = (await middleware(context, async () => new Response("ok", { headers: { "content-type": "text/html", "Cache-Tag": "e:0195-home" } }))) as Response;
    expect(response.status).toBe(200);
    expect(await response.text()).toBe("ok");
    expect(response.headers.get("Cache-Control")).toBe("no-store");
    expect(cache.size).toBe(0);
  });

  it("answers revalidation on a probe Host before reading sites", async () => {
    let reads = 0;
    const offline: typeof fetch = async () => {
      reads++;
      return Response.json({ code: "internal", title: "Unavailable", status: 503 }, { status: 503 });
    };
    const offlineClient = createClient<Schema>({ baseUrl: "https://cms.example.com", site: "main", fetch: offline, retries: 0 });
    const middleware = aroniaMiddleware(offlineClient, { ...options, fetch: offline, revalidateSecret: secret, cache: null });
    const body = JSON.stringify({ type: "aronia.revalidate", timestamp: "", data: { tags: ["e:0195-home"], event: { id: "e", type: "changeset.published", at: "" }, part: 1, parts: 1 } });
    const now = Math.floor(Date.now() / 1000);
    const request = new Request("http://localhost:4321/__aronia/revalidate", {
      method: "POST", body, headers: { host: "10.0.0.3:4321", "webhook-id": "msg_1", "webhook-timestamp": String(now), "webhook-signature": await signWebhook(secret, "msg_1", now, body) },
    });
    const response = (await middleware(contextFor(request), async () => new Response("app"))) as Response;
    expect(response.status).toBe(204);
    expect(reads).toBe(0);
  });

  it("doesn't read sites when the probe Host is Astro's URL host", async () => {
    let reads = 0;
    const offline: typeof fetch = async () => {
      reads++;
      return Response.json({ code: "internal", title: "Unavailable", status: 503 }, { status: 503 });
    };
    const offlineClient = createClient<Schema>({ baseUrl: "https://cms.example.com", site: "main", fetch: offline, retries: 0 });
    const middleware = aroniaMiddleware(offlineClient, { ...options, fetch: offline, cache: null });
    const context = contextFor(new Request("http://localhost:4321/healthz", { headers: { host: "localhost:4321" } }));
    const response = (await middleware(context, async () => new Response("ok"))) as Response;
    expect(response.status).toBe(200);
    expect(await response.text()).toBe("ok");
    expect(reads).toBe(0);
  });

  it("serves pages from the cache until a signed revalidate webhook purges their tags", async () => {
    const cache = createTagCache();
    const middleware = aroniaMiddleware(client, { ...options, revalidateSecret: secret, cache });
    let version = 1;
    const get = async () => {
      const context = contextFor(new Request("https://www.example.com/"));
      const response = (await middleware(context, async () => {
        await resolvePage(context);
        return new Response(`v${version}`, { headers: { "content-type": "text/html" } });
      })) as Response;
      return { text: await response.text(), cache: response.headers.get("X-Aronia-Cache") };
    };
    expect(await get()).toEqual({ text: "v1", cache: "miss" });
    version = 2;
    expect(await get()).toEqual({ text: "v1", cache: "hit" });

    const body = JSON.stringify({ type: "aronia.revalidate", timestamp: "", data: { tags: ["e:0195-home"], event: { id: "e", type: "changeset.published", at: "" }, part: 1, parts: 1 } });
    const now = Math.floor(Date.now() / 1000);
    const post = (headers: Record<string, string>) => {
      const request = new Request("https://www.example.com/__aronia/revalidate", { method: "POST", body, headers });
      return middleware(contextFor(request), async () => new Response("app")) as Promise<Response>;
    };
    expect((await post({})).status).toBe(401);
    expect((await get()).text).toBe("v1");
    expect((await post({ "webhook-id": "msg_1", "webhook-timestamp": String(now), "webhook-signature": await signWebhook(secret, "msg_1", now, body) })).status).toBe(204);
    expect(await get()).toEqual({ text: "v2", cache: "miss" });
  });

  it("forgets reads under way before purging, so a page rendered after the webhook reads the new content", async () => {
    let content = "old";
    let requests = 0;
    let release!: () => void;
    let started!: () => void;
    const firstStarted = new Promise<void>((resolve) => (started = resolve));
    const firstGate = new Promise<void>((resolve) => (release = resolve));
    const fetchImpl = (async () => {
      const n = ++requests;
      const heading = content;
      if (n === 1) {
        started();
        await firstGate;
      }
      return new Response(JSON.stringify({ items: [{ id: "1", type: "landingPage", locale: "en", fields: { heading } }], meta: { cacheTags: ["e:1"] } }), {
        headers: { "Content-Type": "application/json" },
      });
    }) as typeof fetch;
    const cache = createTagCache();
    const reader = createClient<Schema>({ baseUrl: "https://cms.example.com", site: "main", fetch: fetchImpl });
    const middleware = aroniaMiddleware(reader, { baseUrl: "https://cms.example.com", fetch: fetchImpl, revalidateSecret: secret, cache, statistics: false });
    const render = async (context: ReturnType<typeof contextFor>) => {
      const { items } = await context.locals.aronia!.client.entries("landingPage");
      return new Response(items[0]!.fields.heading, { headers: { "content-type": "text/html" } });
    };
    const get = (path: string) => {
      const context = contextFor(new Request(`https://www.example.com${path}`));
      return middleware(context, () => render(context)) as Promise<Response>;
    };
    const a = get("/a");
    await firstStarted;
    content = "new";
    const body = JSON.stringify({ type: "aronia.revalidate", timestamp: "", data: { tags: ["e:1"], event: { id: "e", type: "changeset.published", at: "" }, part: 1, parts: 1 } });
    const now = Math.floor(Date.now() / 1000);
    const revalidate = new Request("https://www.example.com/__aronia/revalidate", {
      method: "POST",
      body,
      headers: { "webhook-id": "msg_1", "webhook-timestamp": String(now), "webhook-signature": await signWebhook(secret, "msg_1", now, body) },
    });
    expect(((await middleware(contextFor(revalidate), async () => new Response("app"))) as Response).status).toBe(204);
    const b = get("/b");
    await new Promise<void>((resolve) => setImmediate(resolve));
    release();
    expect(await (await a).text()).toBe("old");
    expect(await (await b).text()).toBe("new");
    const later = await get("/b");
    expect(await later.text()).toBe("new");
    expect(later.headers.get("X-Aronia-Cache")).toBe("hit");
    expect(requests).toBe(2);
  });

  it("revalidates when the middleware's client has no forgetReads method or it throws", async () => {
    for (const breakClient of [
      (legacy: AroniaClient<Schema>) => delete (legacy as { forgetReads?: () => void }).forgetReads,
      (legacy: AroniaClient<Schema>) => {
        legacy.forgetReads = () => {
          throw new Error("another version");
        };
      },
    ]) {
      const legacy = createClient<Schema>({ baseUrl: "https://cms.example.com", site: "main", fetch: cms });
      breakClient(legacy);
      const middleware = aroniaMiddleware(legacy, { ...options, revalidateSecret: secret, cache: createTagCache() });
      const body = JSON.stringify({ type: "aronia.revalidate", timestamp: "", data: { tags: ["e:0195-home"], event: { id: "e", type: "changeset.published", at: "" }, part: 1, parts: 1 } });
      const now = Math.floor(Date.now() / 1000);
      const request = new Request("https://www.example.com/__aronia/revalidate", {
        method: "POST",
        body,
        headers: { "webhook-id": "msg_1", "webhook-timestamp": String(now), "webhook-signature": await signWebhook(secret, "msg_1", now, body) },
      });
      expect(((await middleware(contextFor(request), async () => new Response("app"))) as Response).status).toBe(204);
    }
  });

  it("asks for the path as the visitor wrote it, and redirects to the location as it is", async () => {
    const paths = [...rests.map(({ sent, kept }) => ({ sent: `/old/${sent}`, kept })), ...[...froms, ...misses].map(({ sent }) => ({ sent: `/${sent}`, kept: "" }))];
    for (const { sent, kept } of paths) {
      const asked: (string | null)[] = [];
      const redirecting: typeof fetch = async (input, init) => {
        const url = new URL(new Request(input, init).url);
        if (!url.pathname.endsWith("/resolve")) return cms(input, init);
        asked.push(url.searchParams.get("path"));
        return Response.json({ kind: "redirect", location: `/new/${kept}`, status: 301, meta: { cacheTags: [] } });
      };
      const middleware = aroniaMiddleware(createClient<Schema>({ baseUrl: "https://cms.example.com", site: "main", fetch: redirecting }), { ...options, cache: null });
      const context = contextFor(new Request(`https://www.example.com${sent}?page=2`));
      const response = (await middleware(context, () => page(context))) as Response;
      expect(asked).toEqual([sent]);
      expect(response.headers.get("Location")).toBe(`/new/${kept}`);
    }
  });

  it("redirects an alias to the origin, also when the origin's page is in the cache", async () => {
    // The CMS knows example.com as the site's alias: resolve by URL answers with the redirect.
    const withAlias: typeof fetch = async (input, init) => {
      const url = new URL(new Request(input, init).url);
      if (url.pathname === "/api/query/v1/resolve") {
        const target = new URL(url.searchParams.get("url")!);
        if (target.host === "example.com") return Response.json({ kind: "redirect", location: `https://www.example.com${target.pathname}${target.search}`, status: 308, meta: { cacheTags: [] } });
        return Response.json({ code: "not_found", reason: "host", title: "Not found", status: 404 }, { status: 404 });
      }
      return cms(input, init);
    };
    const aliased = createClient<Schema>({ baseUrl: "https://cms.example.com", site: "main", fetch: withAlias });
    const middleware = aroniaMiddleware(aliased, { ...options, fetch: withAlias, cache: createTagCache() });
    const get = async (url: string, headers: Record<string, string> = {}) => {
      const context = contextFor(new Request(url, { headers }));
      return (await middleware(context, () => page(context))) as Response;
    };
    const first = await get("https://www.example.com/");
    expect(first.headers.get("X-Aronia-Cache")).toBe("miss");
    expect(first.headers.get("Aronia-Origin")).toBe("https://www.example.com");
    expect((await get("https://www.example.com/")).headers.get("X-Aronia-Cache")).toBe("hit");
    const alias = await get("https://example.com/?page=2");
    expect(alias.status).toBe(308);
    expect(alias.headers.get("Location")).toBe("https://www.example.com/?page=2");
    // An alias named only by the Host header, when Astro's URL is a probe host (localhost), redirects too.
    const fromHeader = await get("http://localhost:4321/?page=2", { host: "example.com" });
    expect(fromHeader.status).toBe(308);
    expect(fromHeader.headers.get("Location")).toBe("https://www.example.com/?page=2");
    // A host the CMS doesn't know gets the page, as before.
    expect((await get("http://web.internal:4321/")).status).toBe(200);
  });

  it("mounts the preview routes and answers 404 for revalidation without a secret", async () => {
    const middleware = aroniaMiddleware(client, { ...options, cache: null });
    const bootstrap = (await middleware(contextFor(new Request("https://www.example.com/__aronia/preview?path=/")), async () => new Response("app"))) as Response;
    expect(await bootstrap.text()).toContain("Opening preview");
    const previous = process.env["ARONIA_REVALIDATE_SECRET"];
    delete process.env["ARONIA_REVALIDATE_SECRET"];
    const refused = (await aroniaMiddleware(client, { cache: null })(contextFor(new Request("https://www.example.com/__aronia/revalidate", { method: "POST" })), async () => new Response())) as Response;
    expect(refused.status).toBe(404);
    if (previous !== undefined) process.env["ARONIA_REVALIDATE_SECRET"] = previous;
  });

  it("tells a page that runs without the middleware what is missing", async () => {
    await expect(resolvePage(contextFor(new Request("https://www.example.com/")))).rejects.toThrow(/aroniaMiddleware/);
  });

  it("keeps a POST's body when the host comes from the Host header", async () => {
    const middleware = aroniaMiddleware(client, { ...options, cache: null });
    const request = new Request("http://localhost:4321/", {
      method: "POST", headers: { host: "www.example.com", "content-type": "application/x-www-form-urlencoded" }, body: "field=value",
    });
    const context = contextFor(request);
    const response = (await middleware(context, async () => {
      const result = await resolvePage(context);
      const body = await context.request.text();
      return new Response(`${result.kind === "page" ? result.page.entry.fields.heading : result.kind}:${body}`);
    })) as Response;
    expect(await response.text()).toBe("Home:field=value");
    expect(context.locals.aronia?.url?.host).toBe("www.example.com");
  });
});

describe("resolvePage on a site with a host per locale", () => {
  const site = {
    id: "hosts", locales: ["en", "nb"], defaultLocale: "en", urlStrategy: "hostPerLocale",
    origin: "https://www.example.com", origins: { en: "https://www.example.com", nb: "https://www.example.no" }, indexable: true,
  };
  /** The CMS; `indexable` is the site's (a staging copy's isn't). By URL it knows nb's alias example.no, no other host. */
  const cmsFor = (indexable: boolean): typeof fetch => async (input, init) => {
    const url = new URL(new Request(input, init).url);
    if (url.pathname === "/api/query/v1/sites/hosts") return Response.json({ ...site, indexable });
    if (url.pathname === "/api/query/v1/preview") return Response.json({ kind: "preview", site: "hosts", changesets: [], shared: true, expiresAt: null });
    if (url.pathname === "/api/query/v1/resolve") {
      const target = new URL(url.searchParams.get("url")!);
      if (target.host === "example.no") return Response.json({ kind: "redirect", location: `https://www.example.no${target.pathname}${target.search}`, status: 308, locale: "nb", meta: { cacheTags: [] } });
      return Response.json({ code: "not_found", reason: "host", title: "Not found", status: 404 }, { status: 404 });
    }
    const locale = url.searchParams.get("locale");
    if (url.searchParams.get("path") === "/guide" && locale === "nb") return Response.json({ kind: "redirect", location: "/guide", status: 301, locale: "en", meta: { cacheTags: [] } });
    const entry = { id: "0195-home", type: "landingPage", locale, sys: { ...sys, site: "hosts", alternates: {} }, fields: { heading: locale === "nb" ? "Hjem" : "Home" } };
    return Response.json({ kind: "entry", entry, route: { site: "hosts", locale, path: "/" }, breadcrumbs: [], meta: { cacheTags: ["e:0195-home"] } });
  };
  interface HostsSchema {
    types: { landingPage: Page };
    pageTypes: "landingPage";
    sites: { hosts: { locales: "en" | "nb" } };
  }
  const renderer = (indexable: boolean) => {
    const hosts = cmsFor(indexable);
    const hostsClient = createClient<HostsSchema>({ baseUrl: "https://cms.example.com", site: "hosts", fetch: hosts });
    const middleware = aroniaMiddleware(hostsClient, { baseUrl: "https://cms.example.com", fetch: hosts, revalidateSecret: "", cache: null });
    return async (url: string, headers: Record<string, string> = {}) => {
      const context = { request: new Request(url, { headers }), url: new URL(url), locals: {}, isPrerendered: false } as unknown as APIContext & { locals: { aronia?: AroniaLocals<HostsSchema> } };
      return (await middleware(context, async () => {
        const result = await resolvePage(context);
        return result.kind === "page" ? new Response(result.page.entry.fields.heading) : result.response;
      })) as Response;
    };
  };
  const render = renderer(true);

  it("resolves in the locale whose origin the request's host is, and redirects to another locale's origin", async () => {
    expect(await (await render("https://www.example.no/")).text()).toBe("Hjem");
    expect(await (await render("https://www.example.com/")).text()).toBe("Home");
    const moved = await render("https://www.example.no/guide");
    expect(moved.status).toBe(301);
    expect(moved.headers.get("Location")).toBe("https://www.example.com/guide");
    // In the admin's pane (one origin), the link's locale, even when the pane frames a locale's own origin.
    expect(await (await render("http://localhost:4321/?aronia_locale=nb", { cookie: `aronia_preview=${token}` })).text()).toBe("Hjem");
    expect(await (await render("https://www.example.com/?aronia_locale=nb", { cookie: `aronia_preview=${token}` })).text()).toBe("Hjem");
  });

  it("resolves a host that is no locale's origin by its URL: an alias redirects, an unknown host is a 404 when indexable", async () => {
    const alias = await render("https://example.no/veiledning?page=2");
    expect(alias.status).toBe(308);
    expect(alias.headers.get("Location")).toBe("https://www.example.no/veiledning?page=2");
    expect((await render("http://web.internal:4321/")).status).toBe(404);
    // A site that isn't indexable (development, staging): the default locale's page, noindex and kept out of caches.
    const staged = await renderer(false)("http://web.internal:4321/");
    expect(await staged.text()).toBe("Home");
    expect(staged.headers.get("Cache-Control")).toBe("no-store");
  });

  it("answers a health check on an IP address or localhost with the default locale's page, no-store, and varies on Host", async () => {
    for (const probe of ["http://10.1.2.3:4321/", "http://localhost:4321/", "http://[::1]:4321/"]) {
      const answer = await render(probe);
      expect(answer.status).toBe(200);
      expect(await answer.text()).toBe("Home");
      expect(answer.headers.get("Cache-Control")).toBe("no-store");
      expect(answer.headers.get("Vary")).toBe("Host");
    }
    const nb = await render("https://www.example.no/");
    expect(nb.headers.get("Cache-Control")).toMatch(/^public/);
    expect(nb.headers.get("Vary")).toBe("Host");
  });

  it("reads the host-per-locale cases from the Host header when Astro's URL is localhost", async () => {
    const hosts = async (url: string, host: string) => render(url, { host });
    expect(await (await hosts("http://localhost:4321/", "www.example.no")).text()).toBe("Hjem");
    expect(await (await hosts("http://localhost:4321/", "www.example.com")).text()).toBe("Home");
    const moved = await hosts("http://localhost:4321/guide", "www.example.no");
    expect(moved.status).toBe(301);
    expect(moved.headers.get("Location")).toBe("https://www.example.com/guide");
    const alias = await hosts("http://localhost:4321/veiledning?page=2", "example.no");
    expect(alias.status).toBe(308);
    expect(alias.headers.get("Location")).toBe("https://www.example.no/veiledning?page=2");
    const unknown = await hosts("http://localhost:4321/", "web.internal:4321");
    expect(unknown.status).toBe(404);
    expect(unknown.headers.get("Cache-Control")).toBe("no-store");
    const staged = await renderer(false)("http://localhost:4321/", { host: "web.internal:4321" });
    expect(await staged.text()).toBe("Home");
    expect(staged.headers.get("Cache-Control")).toBe("no-store");
    for (const probe of ["localhost:4321", "10.1.2.3:4321"]) {
      const answer = await hosts("http://localhost:4321/", probe);
      expect(answer.status).toBe(200);
      expect(await answer.text()).toBe("Home");
      expect(answer.headers.get("Cache-Control")).toBe("no-store");
    }
  });
});

describe("templates, the head and rich text", () => {
  const home: ResolvedEntry<Page> = { kind: "entry", entry: { id: "1", type: "landingPage", locale: "en", sys, fields: { heading: "Home" } }, route: { site: "main", locale: "en", path: "/" }, breadcrumbs: [] };

  it("builds the head from the template's head over the entry's title, with canonical and hreflang links", () => {
    const templates = defineTemplates<Schema>()({
      landingPage: {
        component: () => null,
        head: (entry) => ({ description: `About ${entry.fields.heading}` }),
        jsonLd: (entry, { absolute }) => ({ "@type": "Place", name: entry.fields.heading, image: absolute("/a.jpg") }),
      },
    });
    expect(seoHead(home, { ...pageHead<Schema>(templates, home), baseUrl: "https://www.example.com", xDefault: "en", noIndex: true })).toEqual({
      title: "Home",
      description: "About Home",
      noIndex: true,
      canonical: "https://www.example.com/",
      alternates: [
        { hreflang: "en", href: "https://www.example.com/" },
        { hreflang: "nb", href: "https://www.example.com/nb" },
        { hreflang: "x-default", href: "https://www.example.com/" },
      ],
      openGraph: [
        { property: "og:title", content: "Home" },
        { property: "og:description", content: "About Home" },
        { property: "og:type", content: "website" },
        { property: "og:url", content: "https://www.example.com/" },
      ],
      jsonLd: {
        "@context": "https://schema.org",
        "@graph": [
          expect.objectContaining({ "@type": "WebSite" }),
          expect.objectContaining({ "@type": "WebPage", name: "Home", description: "About Home" }),
          { "@type": "Place", "@id": "https://www.example.com/#place", name: "Home", image: "https://www.example.com/a.jpg", mainEntityOfPage: { "@id": "https://www.example.com/" } },
        ],
      },
    });
    expect(seoHead(home, { baseUrl: "https://www.example.com", jsonLd: false }).jsonLd).toBeNull();
  });

  it("adds the component views' nodes after the template's, and none of them is the main entity", () => {
    const templates = defineTemplates<Schema>()({
      landingPage: {
        component: () => null,
        jsonLd: () => ({ "@type": "Place", name: "Home" }),
        componentJsonLd: () => [
          { "@type": "VideoObject", name: "Video" },
          { "@type": "Dataset", name: "Benchmarks" },
        ],
      },
    });
    const graph = seoHead(home, { ...pageHead<Schema>(templates, home), baseUrl: "https://www.example.com" }).jsonLd?.["@graph"];
    expect(graph).toMatchObject([
      { "@type": "WebSite" },
      { "@type": "WebPage" },
      { "@type": "Place", "@id": "https://www.example.com/#place", mainEntityOfPage: { "@id": "https://www.example.com/" } },
      { "@type": "VideoObject", "@id": "https://www.example.com/#videoobject" },
      { "@type": "Dataset", "@id": "https://www.example.com/#dataset" },
    ]);
    const componentOnly = seoHead(home, { baseUrl: "https://www.example.com", componentJsonLd: () => ({ "@type": "VideoObject", name: "Video" }) }).jsonLd?.["@graph"];
    expect(componentOnly).toMatchObject([
      { "@type": "WebSite" },
      { "@type": "WebPage" },
      { "@type": "VideoObject", "@id": "https://www.example.com/#videoobject" },
    ]);
    expect(componentOnly?.[2]).not.toHaveProperty("mainEntityOfPage");
  });

  it("takes absolute URLs from the site's origin and marks a site that isn't indexable noindex", () => {
    const site = { origin: "https://www.example.com", origins: { en: "https://www.example.com", nb: "https://www.example.com" }, indexable: false };
    const head = seoHead(home, { site });
    expect(head.noIndex).toBe(true);
    expect(head.canonical).toBe("https://www.example.com/");
    expect(head.alternates[1]).toEqual({ hreflang: "nb", href: "https://www.example.com/nb" });
    expect(seoHead(home, { site: { ...site, indexable: true } }).noIndex).toBe(false);
  });

  it("takes a paged list's canonical URL, which the structured data follows and the alternates don't", () => {
    const own = seoHead(home, { baseUrl: "https://www.example.com" });
    const head = seoHead(home, { baseUrl: "https://www.example.com", canonical: "?after=x" });
    expect(head.canonical).toBe("https://www.example.com/?after=x");
    expect(head.alternates).toEqual(own.alternates);
    expect(head.jsonLd?.["@graph"].find((node) => node["@type"] === "WebPage")).toMatchObject({ url: "https://www.example.com/?after=x" });
    expect(seoHead(home, { baseUrl: "https://www.example.com", canonical: null })).toEqual(own);
  });

  it("passes the template head's noIndex, canonical URL and share image on, and only ever adds noindex", () => {
    const site = { origin: "https://www.example.com", origins: { en: "https://www.example.com", nb: "https://www.example.com" }, indexable: true };
    const templates = defineTemplates<Schema>()({
      landingPage: {
        component: () => null,
        head: () => ({
          title: "Titled",
          description: "About",
          noIndex: true,
          canonical: "?after=x",
          type: "article",
          shareTitle: "Titled for sharing",
          image: { url: "/share.jpg", alt: "A lake", width: 1200, height: 800 },
        }),
      },
    });
    const head = seoHead(home, { ...pageHead<Schema>(templates, home), site, jsonLd: false });
    expect(head).toMatchObject({
      title: "Titled",
      description: "About",
      noIndex: true,
      canonical: "https://www.example.com/?after=x",
      image: { url: "https://www.example.com/share.jpg", alt: "A lake", width: 1200, height: 800 },
    });
    expect(head.openGraph).toContainEqual({ property: "og:title", content: "Titled for sharing" });
    expect(head.openGraph).toContainEqual({ property: "og:type", content: "article" });
    // A template saying false never makes a preview or a non-indexable site indexable; a route's preview noindex wins.
    const indexable = defineTemplates<Schema>()({ landingPage: { component: () => null, head: () => ({ noIndex: false }) } });
    expect(seoHead(home, { ...pageHead<Schema>(indexable, home), site }).noIndex).toBe(false);
    expect(seoHead(home, { ...pageHead<Schema>(indexable, home), site: { ...site, indexable: false } }).noIndex).toBe(true);
    expect(seoHead(home, { ...pageHead<Schema>(indexable, home), noIndex: true }).noIndex).toBe(true);
  });

  it("writes the share image on the site's origin, keeps an absolute one, leaves it out without an origin, and cleans its text", () => {
    const origin = { origin: "https://www.example.com", origins: { en: "https://www.example.com", nb: "https://www.example.com" } };
    expect(seoHead(home, { site: origin, image: { url: "/share.jpg", alt: "A lake", width: 1200, height: 800 } }).image).toEqual({
      url: "https://www.example.com/share.jpg",
      alt: "A lake",
      width: 1200,
      height: 800,
    });
    expect(seoHead(home, { site: origin, image: { url: "https://media.example.com/api/query/v1/assets/a.jpg?v=ab12", alt: "A lake" } }).image).toEqual({
      url: "https://media.example.com/api/query/v1/assets/a.jpg?v=ab12",
      alt: "A lake",
      width: null,
      height: null,
    });
    expect(seoHead(home, { image: { url: "/share.jpg", alt: "A lake" } }).image).toBeUndefined();
    expect(seoHead(home, { site: { origin: null, origins: {} }, image: { url: "/share.jpg" } }).image).toBeUndefined();
    const mark = "⁤​⁠​​⁤";
    expect(seoHead(home, { site: origin, image: { url: "/share.jpg", alt: `A lake${mark}`, width: 10 } }).image).toEqual({
      url: "https://www.example.com/share.jpg",
      alt: "A lake",
      width: 10,
      height: null,
    });
  });

  it("writes the Open Graph tags with the site's name, a share title, a type and a default image", () => {
    const origin = { origin: "https://www.example.com", origins: { en: "https://www.example.com", nb: "https://www.example.com" } };
    const own = seoHead(home, {
      site: origin,
      description: "Boil it.",
      siteName: "Jams",
      type: "article",
      shareTitle: "Jam on toast",
      image: { url: "/share.jpg", alt: "A lake", width: 1200, height: 800 },
      defaultImage: { url: "/default.jpg", alt: "Default" },
      jsonLd: false,
    });
    expect(own.openGraph).toEqual([
      { property: "og:title", content: "Jam on toast" },
      { property: "og:description", content: "Boil it." },
      { property: "og:type", content: "article" },
      { property: "og:url", content: "https://www.example.com/" },
      { property: "og:site_name", content: "Jams" },
      { property: "og:image", content: "https://www.example.com/share.jpg" },
      { property: "og:image:alt", content: "A lake" },
      { property: "og:image:width", content: "1200" },
      { property: "og:image:height", content: "800" },
      { name: "twitter:card", content: "summary_large_image" },
    ]);
    expect(own.image).toEqual({ url: "https://www.example.com/share.jpg", alt: "A lake", width: 1200, height: 800 });
    // Without a page image the site's default one is used, and without an origin there are no image tags at all.
    const fallback = seoHead(home, { site: origin, defaultImage: { url: "/default.jpg", alt: "Default" }, jsonLd: false });
    expect(fallback.image).toEqual({ url: "https://www.example.com/default.jpg", alt: "Default", width: null, height: null });
    expect(fallback.openGraph).toContainEqual({ property: "og:image", content: "https://www.example.com/default.jpg" });
    const nowhere = seoHead(home, { title: "Jam", defaultImage: { url: "/default.jpg" }, jsonLd: false });
    expect(nowhere.image).toBeUndefined();
    expect(nowhere.openGraph).toEqual([
      { property: "og:title", content: "Jam" },
      { property: "og:type", content: "website" },
      { property: "og:url", content: "/" },
    ]);
  });

  it("cuts rich text into toHtml's markup around embedded components", () => {
    type Hero = { type: "hero"; fields: { headline: string } };
    const doc: RichText<Hero> = {
      type: "doc",
      attrs: { schemaVersion: 1 },
      content: [
        { type: "paragraph", content: [{ type: "text", text: "Before" }] },
        { type: "heading", attrs: { level: 2, id: null }, content: [{ type: "text", text: "Title" }] },
        { type: "component", attrs: { key: "k1", componentType: "hero", fields: { headline: "Hi" } } },
        { type: "paragraph", content: [{ type: "text", text: "After", marks: [{ type: "link", attrs: { kind: "external", href: "javascript:alert(1)" } }] }] },
      ],
    };
    const segments = richTextSegments(doc);
    expect(segments.map((s) => s.kind)).toEqual(["html", "component", "html"]);
    expect(segments[0]).toEqual({ kind: "html", html: "<p>Before</p><h2>Title</h2>" });
    expect(segments[2]).toEqual({ kind: "html", html: "<p>After</p>" });
    expect(segments.filter((s) => s.kind === "html").map((s) => s.html).join("")).toBe(toHtml(doc));
    expect(richTextSegments(null)).toEqual([]);
  });

  it("cuts out top-level blocks that have an override, with the markup they would have had", () => {
    const doc: RichText<never> = {
      type: "doc",
      attrs: { schemaVersion: 1 },
      content: [
        { type: "paragraph", content: [{ type: "text", text: "Before" }] },
        { type: "codeBlock", attrs: { language: "ts" }, content: [{ type: "text", text: "a < b" }] },
        { type: "blockquote", content: [{ type: "codeBlock", attrs: { language: null }, content: [{ type: "text", text: "nested" }] }] },
      ],
    };
    const segments = richTextSegments(doc, ["codeBlock"]);
    expect(segments.map((s) => s.kind)).toEqual(["html", "node", "html"]);
    expect(segments[1]).toEqual({ kind: "node", node: doc.content[1], html: '<pre><code class="language-ts">a &lt; b</code></pre>' });
    expect(segments.map((s) => (s.kind === "component" ? "" : s.html)).join("")).toBe(toHtml(doc));
  });
});

describe("stega marks in the admin's pane (M17-A)", () => {
  const admin = "https://cms.example.com";
  const asked: (string | null)[] = [];
  const stegaCms: typeof fetch = async (input, init) => {
    const request = new Request(input, init);
    if (new URL(request.url).pathname === "/api/query/v1/preview") {
      if (request.headers.get("authorization") !== `Bearer ${token}`) return cms(input, init);
      return Response.json({ kind: "preview", site: "main", changesets: [], shared: true, expiresAt: null, adminOrigin: admin });
    }
    // The site beside each page (the head's origin) isn't content: only content reads count here.
    if (!/^\/api\/query\/v1\/sites\/[^/]+$/.test(new URL(request.url).pathname)) asked.push(request.headers.get("aronia-stega"));
    return cms(input, init);
  };
  const stegaClient = createClient<Schema>({ baseUrl: "https://cms.example.com", site: "main", fetch: stegaCms });

  it("asks for marks only in a preview with a confirmed admin origin, unless the front end turns them off", async () => {
    const run = async (cookie: string | null, stega?: boolean) => {
      const middleware = aroniaMiddleware(stegaClient, { baseUrl: "https://cms.example.com", fetch: stegaCms, revalidateSecret: "", cache: null, ...(stega === undefined ? {} : { stega }) });
      const context = contextFor(new Request("https://www.example.com/", cookie ? { headers: { cookie } } : {}));
      await middleware(context, () => page(context));
    };
    await run(`aronia_preview=${token}; aronia_preview_admin=${encodeURIComponent(admin)}`);
    await run(`aronia_preview=${token}; aronia_preview_admin=${encodeURIComponent(admin)}`, false);
    await run(`aronia_preview=${token}`);
    await run(null);
    expect(asked).toEqual(["1", null, null, null]);
  });

  it("leaves marks in a page's text only, and islands as rendered, while the page has them", async () => {
    const mark = stegaEncode("x", "0195-home:en:heading").slice(1);
    const html = `<html><head><title>Home${mark}</title></head><body class="c${mark}"><h1 title="t${mark}">Home${mark}</h1><astro-island props="p${mark}"><i class="i${mark}"></i></astro-island></body></html>`;
    const run = async (cookie: string | null, stream = false) => {
      const middleware = aroniaMiddleware(stegaClient, { baseUrl: "https://cms.example.com", fetch: stegaCms, revalidateSecret: "", cache: null, stream });
      const context = contextFor(new Request("https://www.example.com/", cookie ? { headers: { cookie } } : {}));
      return (await middleware(context, async () => new Response(html, { headers: { "content-type": "text/html; charset=utf-8", "content-length": "999" } }))) as Response;
    };
    const pane = await run(`aronia_preview=${token}; aronia_preview_admin=${encodeURIComponent(admin)}`);
    expect(pane.headers.get("content-length")).toBeNull();
    expect(await pane.text()).toBe(`<html><head><title>Home</title></head><body class="c"><h1 title="t${mark}">Home${mark}</h1><astro-island props="p${mark}"><i class="i${mark}"></i></astro-island></body></html>`);
    // Outside the pane (no marks asked for) and while streaming, the page is as rendered.
    expect(await (await run(`aronia_preview=${token}`)).text()).toBe(html);
    expect(await (await run(`aronia_preview=${token}; aronia_preview_admin=${encodeURIComponent(admin)}`, true)).text()).toBe(html);
  });

  it("writes the head without marks", () => {
    const mark = "⁤​⁠​​⁤";
    const resolved = { kind: "entry", entry: { id: "0195-home", type: "landingPage", locale: "en", sys: { ...sys, title: `Home${mark}` }, fields: { heading: "Home" } }, route: { site: "main", locale: "en", path: "/" }, breadcrumbs: [] } as unknown as ResolvedEntry<Page>;
    const head = seoHead(resolved, { description: `About${mark}`, siteName: `Jams${mark}` });
    expect([head.title, head.description]).toEqual(["Home", "About"]);
    expect(head.openGraph).toEqual([
      { property: "og:title", content: "Home" },
      { property: "og:description", content: "About" },
      { property: "og:type", content: "website" },
      { property: "og:url", content: "/" },
      { property: "og:site_name", content: "Jams" },
    ]);
  });
});

describe("field hints in preview", () => {
  const asked: (string | null)[] = [];
  /** The CMS, confirming the admin's preview and recording whether content reads ask for hints. */
  const hintCms: typeof fetch = async (input, init) => {
    const request = new Request(input, init);
    if (new URL(request.url).pathname === "/api/query/v1/preview") {
      if (request.headers.get("authorization") !== `Bearer ${token}`) return cms(input, init);
      return Response.json({ kind: "preview", site: "main", changesets: [], shared: true, expiresAt: null });
    }
    if (!/^\/api\/query\/v1\/sites\/[^/]+$/.test(new URL(request.url).pathname)) asked.push(request.headers.get("aronia-hints"));
    return cms(input, init);
  };
  const hintClient = createClient<Schema>({ baseUrl: "https://cms.example.com", site: "main", fetch: hintCms });

  it("asks for hints on every preview read, including a tab of its own, and never on a published read", async () => {
    const run = async (cookie: string | null) => {
      const middleware = aroniaMiddleware(hintClient, { baseUrl: "https://cms.example.com", fetch: hintCms, revalidateSecret: "", cache: null });
      const context = contextFor(new Request("https://www.example.com/", cookie ? { headers: { cookie } } : {}));
      await middleware(context, () => page(context));
    };
    asked.length = 0;
    await run(`aronia_preview=${token}; aronia_preview_admin=${encodeURIComponent("https://cms.example.com")}`);
    await run(`aronia_preview=${token}`);
    await run(null);
    expect(asked).toEqual(["1", "1", null]);
  });
});
