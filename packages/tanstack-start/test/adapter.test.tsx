import { readFileSync } from "node:fs";
import { beforeEach, describe, expect, expectTypeOf, it, vi } from "vitest";
import { createMemoryHistory, createRootRoute, createRouter, HeadContent, RouterProvider } from "@tanstack/react-router";
import { renderToStaticMarkup } from "react-dom/server";
import { createClient, RestrictedError, signWebhook, type AroniaClient, type Entry, type ResolvedEntry } from "@aronia-cms/client";
import { defineTemplates, pageHead, seoHead, type Template } from "../src/index.js";

const headers = new Map<string, string>();
let status = 200;
let cookie: string | undefined;
let requestUrl = "https://www.example.com/";
/** The request being rendered, as the server functions of one page see it; null is a request of its own per call. */
let rendering: Request | null = null;
vi.mock("@tanstack/react-start/server", () => ({
  getRequest: () => rendering ?? new Request("https://www.example.com/"),
  getRequestHeader: (name: string) => (name === "cookie" ? cookie : undefined),
  getRequestUrl: () => new URL(requestUrl),
  getResponseHeader: (name: string) => headers.get(name),
  setResponseHeader: (name: string, value: string) => void headers.set(name, value),
  setResponseStatus: (code: number) => void (status = code),
}));
const { loadPage, aroniaHandler, createTagCache, withRequest } = await import("../src/server.js");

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
      ? Response.json({ kind: "preview", site: "main", changesets: ["cs"], shared: false, expiresAt: null })
      : Response.json({ code: "unauthenticated", reason: "invalidToken", title: "No", status: 401 }, { status: 401 });
  }
  if (url.pathname === "/api/query/v1/sites/main") {
    return Response.json({ id: "main", locales: ["en", "nb"], defaultLocale: "en", urlStrategy: "localePrefixExceptDefault", origin: "https://www.example.com",
      origins: { en: "https://www.example.com", nb: "https://www.example.com" }, indexable: true, meta: { cacheTags: [] } });
  }
  if (url.pathname === "/api/query/v1/graphql") {
    // A trusted document by id: its data, with the cache tags in the header and extensions.cacheTags.
    const heading = preview ? "Draft home" : "Home";
    return Response.json(
      { data: { entry: { heading } }, extensions: { cacheTags: ["e:0195-home", "e:0195-author"] } },
      { headers: { "Cache-Tag": "e:0195-home,e:0195-author", "content-type": "application/graphql-response+json" } },
    );
  }
  const path = url.searchParams.get("path");
  if (path === "/members") {
    // Members-only: a read token's visitor in the group reads it, as does the token without the header (it holds the
    // group); anyone else is told it is restricted.
    const visitorGroups = request.headers.get("aronia-visitor-groups");
    const member = visitorGroups === "members" || (visitorGroups === null && request.headers.get("authorization") === "Bearer arr_server");
    if (!member) {
      const groups = request.headers.get("aronia-visitor-groups");
      const signedIn = groups !== null && groups !== "public";
      return Response.json(
        { code: signedIn ? "refused" : "unauthenticated", reason: "restricted", title: "Restricted", status: signedIn ? 403 : 401, visibility: [["members"]] },
        { status: signedIn ? 403 : 401 },
      );
    }
    return Response.json(
      { kind: "entry", entry: { id: "0195-members", type: "landingPage", locale: "en", sys, fields: { heading: "Members" } }, route: { site: "main", locale: "en", path: "/members" }, breadcrumbs: [], meta: { cacheTags: ["e:0195-members"] } },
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
const options = { baseUrl: "https://cms.example.com", fetch: cms };

/** The rest of a path as a visitor wrote it, as the router has it, and as resolve keeps it; the CMS's own tests run the same. */
const { rests, froms, misses } = JSON.parse(readFileSync(new URL("../../../tests/fixtures/redirects/paths.json", import.meta.url), "utf8")) as {
  rests: { sent: string; start: string; kept: string }[];
  froms: { sent: string; start: string }[];
  misses: { sent: string; start: string }[];
};

describe("loadPage", () => {
  beforeEach(() => {
    headers.clear();
    cookie = undefined;
    status = 200;
  });

  it("resolves a page with its cache tags and public caching", async () => {
    const { page, preview } = await loadPage(client, "/", options);
    expect(page.entry.fields.heading).toBe("Home");
    expectTypeOf(page.entry.locale).toEqualTypeOf<"en" | "nb">();
    expectTypeOf(page.route.locale).toEqualTypeOf<"en" | "nb">();
    expectTypeOf(page.breadcrumbs[0]?.sys.locale).toEqualTypeOf<"en" | "nb" | null | undefined>();
    expect(preview).toBeNull();
    expect(headers.get("Cache-Tag")).toBe("e:0195-home,r:main:en");
    expect(headers.get("Cache-Control")).toContain("s-maxage");
  });

  it("accepts a client bound to a site whose locales differ from another site's", () => {
    type LocalizedPage = Entry<"landingPage", { heading: string }, "en" | "nb" | "fr">;
    interface TwoSites {
      types: { landingPage: LocalizedPage };
      pageTypes: "landingPage";
      sites: { main: { locales: "en" | "nb" }; docs: { locales: "en" | "fr" } };
    }
    const accepts = (docs: AroniaClient<TwoSites, "en" | "fr">) => {
      void loadPage(docs, "/", options);
      void withRequest(docs, async (bound) => bound, options);
      return docs;
    };
    expectTypeOf(accepts).toBeFunction();
  });

  it("reads the preview stack with the cookie's token, never cached", async () => {
    cookie = `aronia_preview=${token}`;
    const { page, preview } = await loadPage(client, "/", options);
    expect(page.entry.fields.heading).toBe("Draft home");
    expect(preview?.changesets).toEqual(["cs"]);
    expect(headers.get("Cache-Control")).toBe("private, no-store");
  });

  it("throws the router's redirect and not-found, still tagging the miss", async () => {
    await expect(loadPage(client, "/old", options)).rejects.toMatchObject({ options: { href: "/", statusCode: 301 } });
    await expect(loadPage(client, "/missing", options)).rejects.toMatchObject({ isNotFound: true });
    expect(headers.get("Cache-Tag")).toBe("r:main:en");
    await expect(loadPage(client, "/About", options)).rejects.toMatchObject({ options: { href: "/about", statusCode: 301 } });
    expect(headers.get("Cache-Tag")).toBe("r:main:en,e:0195-about");
  });

  it("throws not-found with status 410 for a gone path, still tagging it", async () => {
    await expect(loadPage(client, "/gone", options)).rejects.toMatchObject({ isNotFound: true, data: { gone: true } });
    expect(status).toBe(410);
    expect(headers.get("Cache-Tag")).toBe("r:main:en,e:0195-gone");
    expect(headers.get("Cache-Control")).toContain("s-maxage");
  });

  it("asks for the path as the router has it, and redirects to the location as it is", async () => {
    const paths = [
      ...rests.map(({ sent, start, kept }) => ({ sent: `/old/${sent}`, start: `/old/${start}`, kept })),
      ...[...froms, ...misses].map(({ sent, start }) => ({ sent: `/${sent}`, start: `/${start}`, kept: "" })),
    ];
    for (const { sent, start, kept } of paths) {
      const asked: (string | null)[] = [];
      const redirecting = createClient<Schema>({
        baseUrl: "https://cms.example.com", site: "main",
        fetch: async (input, init) => {
          const url = new URL(new Request(input, init).url);
          if (!url.pathname.endsWith("/resolve")) return cms(input, init);
          asked.push(url.searchParams.get("path"));
          return Response.json({ kind: "redirect", location: `/new/${kept}`, status: 301, meta: { cacheTags: [] } });
        },
      });
      const router = createRouter({ routeTree: createRootRoute(), history: createMemoryHistory({ initialEntries: [sent] }) });
      const thrown = await loadPage(redirecting, router.latestLocation.pathname, options).catch((error: unknown) => error);
      expect(asked).toEqual([start]);
      expect(router.resolveRedirect(thrown as Parameters<typeof router.resolveRedirect>[0]).headers.get("Location")).toBe(`/new/${kept}`);
    }
  });
});

describe("loadPage and members-only pages", () => {
  beforeEach(() => {
    headers.clear();
    cookie = undefined;
    status = 200;
  });

  const member = createClient<Schema>({ baseUrl: "https://cms.example.com", site: "main", fetch: cms, token: "arr_server" });

  it("reads for the visitor's groups, privately", async () => {
    const { page } = await loadPage(member, "/members", { ...options, visitor: { groups: ["members"] } });
    expect(page.entry.fields.heading).toBe("Members");
    expect(headers.get("Cache-Control")).toBe("private, max-age=0");
  });

  it("reads as a visitor who isn't signed in when the app names no visitor: never with the read token's groups, so never cached publicly", async () => {
    await expect(loadPage(member, "/members", options)).rejects.toMatchObject({ signedIn: false });
    expect(status).toBe(401);
    expect(headers.get("Cache-Control")).toBe("private, no-store");
  });

  it("throws RestrictedError with a 401 for a visitor who isn't signed in and a 403 for one in another group, never cached", async () => {
    await expect(loadPage(member, "/members", { ...options, visitor: null })).rejects.toBeInstanceOf(RestrictedError);
    expect(status).toBe(401);
    expect(headers.get("Cache-Control")).toBe("private, no-store");
    await expect(loadPage(member, "/members", { ...options, visitor: { groups: ["staff"] } })).rejects.toMatchObject({ signedIn: true, visibility: [["members"]] });
    expect(status).toBe(403);
  });
});

describe("loadPage and a site that can't be read", () => {
  beforeEach(() => {
    headers.clear();
    cookie = undefined;
  });

  it("fails closed: the site is null, the head noindex, and the warning comes once", async () => {
    // This CMS can't answer GET /sites/{site}: reading the site fails.
    const failing = createClient<Schema>({
      baseUrl: "https://cms.example.com", site: "main", retries: 0,
      fetch: async (input, init) =>
        new URL(new Request(input, init).url).pathname === "/api/query/v1/sites/main"
          ? Response.json({ code: "internal", title: "Unavailable", status: 503 }, { status: 503 })
          : cms(input, init),
    });
    vi.resetModules();
    const fresh = await import("../src/server.js");
    const warn = vi.spyOn(console, "warn").mockImplementation(() => {});
    try {
      const first = await fresh.loadPage(failing, "/", options);
      const second = await fresh.loadPage(failing, "/", options);
      expect(first.site).toBeNull();
      expect(second.site).toBeNull();
      expect(warn).toHaveBeenCalledTimes(1);
      expect(String(warn.mock.calls[0]![0])).toContain("noindex");
      expect(seoHead(first.page, { site: first.site }).meta).toContainEqual({ name: "robots", content: "noindex" });
      // Never kept: a cached noindex page would outlive the blip.
      expect(headers.get("Cache-Control")).toBe("no-store");
      // No site at all (none passed) is the caller's choice: indexable.
      expect(seoHead(first.page, {}).meta).not.toContainEqual({ name: "robots", content: "noindex" });
    } finally {
      warn.mockRestore();
    }
  });
});

describe("loadPage on a site with a host per locale", () => {
  const site = {
    id: "hosts", locales: ["en", "nb"], defaultLocale: "en", urlStrategy: "hostPerLocale",
    origin: "https://www.example.com", origins: { en: "https://www.example.com", nb: "https://www.example.no" }, indexable: true,
  };
  const asked: (string | null)[] = [];
  /** The CMS; `indexable` is the site's (a staging copy's isn't). By URL it knows nb's alias example.no, no other host. */
  const cmsFor = (indexable: boolean): typeof fetch => async (input, init) => {
    const url = new URL(new Request(input, init).url);
    if (url.pathname === "/api/query/v1/sites/hosts") return Response.json({ ...site, indexable });
    if (url.pathname === "/api/query/v1/preview") return Response.json({ kind: "preview", site: "hosts", changesets: [], shared: true, expiresAt: null });
    if (url.pathname === "/api/query/v1/resolve") {
      const target = new URL(url.searchParams.get("url")!);
      asked.push(target.href);
      if (target.host === "example.no") return Response.json({ kind: "redirect", location: `https://www.example.no${target.pathname}${target.search}`, status: 308, locale: "nb", meta: { cacheTags: [] } });
      return Response.json({ code: "not_found", reason: "host", title: "Not found", status: 404 }, { status: 404 });
    }
    const locale = url.searchParams.get("locale");
    asked.push(locale);
    const path = url.searchParams.get("path");
    if (path === "/guide" && locale === "nb") return Response.json({ kind: "redirect", location: "/guide", status: 301, locale: "en", meta: { cacheTags: ["r:hosts:nb"] } });
    if (path === "/veiledning" && locale === "nb") return Response.json({ kind: "redirect", location: "/rettledning", status: 301, locale: "nb", meta: { cacheTags: ["r:hosts:nb"] } });
    const entry = { id: "0195-home", type: "landingPage", locale, sys: { ...sys, site: "hosts", alternates: {} }, fields: { heading: locale === "nb" ? "Hjem" : "Home" } };
    return Response.json({ kind: "entry", entry, route: { site: "hosts", locale, path: "/" }, breadcrumbs: [], meta: { cacheTags: ["e:0195-home"] } });
  };
  interface HostsSchema {
    types: { landingPage: Page };
    pageTypes: "landingPage";
    sites: { hosts: { locales: "en" | "nb" } };
  }
  const hosts = cmsFor(true);
  const hostsClient = createClient<HostsSchema>({ baseUrl: "https://cms.example.com", site: "hosts", fetch: hosts });
  const hostsOptions = { baseUrl: "https://cms.example.com", fetch: hosts };
  const staging = cmsFor(false);
  const stagingClient = createClient<HostsSchema>({ baseUrl: "https://cms.example.com", site: "hosts", fetch: staging });
  const stagingOptions = { baseUrl: "https://cms.example.com", fetch: staging };

  beforeEach(() => {
    headers.clear();
    cookie = undefined;
    asked.length = 0;
  });

  it("resolves in the locale whose origin the request is on, and sends a redirect to another locale's origin", async () => {
    requestUrl = "https://www.example.no/";
    try {
      expect((await loadPage(hostsClient, "/", hostsOptions)).page.entry.fields.heading).toBe("Hjem");
      requestUrl = "https://www.example.com/";
      expect((await loadPage(hostsClient, "/", hostsOptions)).page.entry.fields.heading).toBe("Home");
      expect(asked).toEqual(["nb", "en"]);
      requestUrl = "https://www.example.no/guide";
      await expect(loadPage(hostsClient, "/guide", hostsOptions)).rejects.toMatchObject({ options: { href: "https://www.example.com/guide", statusCode: 301 } });
      requestUrl = "https://www.example.no/veiledning";
      await expect(loadPage(hostsClient, "/veiledning", hostsOptions)).rejects.toMatchObject({ options: { href: "/rettledning", statusCode: 301 } });
    } finally {
      requestUrl = "https://www.example.com/";
    }
  });

  it("resolves a host that is no locale's origin by its URL: an alias redirects, an unknown host is a 404 when indexable", async () => {
    try {
      requestUrl = "https://example.no/veiledning?page=2";
      await expect(loadPage(hostsClient, "/veiledning", hostsOptions)).rejects.toMatchObject({ options: { href: "https://www.example.no/veiledning?page=2", statusCode: 308 } });
      // A proxy that rewrites Host (or a host nobody configured) shows up as a 404 rather than one locale on every host.
      requestUrl = "http://web.internal:3000/";
      await expect(loadPage(hostsClient, "/", hostsOptions)).rejects.toMatchObject({ isNotFound: true });
      expect(asked).toEqual(["https://example.no/veiledning?page=2", "http://web.internal:3000/"]);
      // A site that isn't indexable (development, staging) reads the default locale there: noindex, and kept out of caches.
      asked.length = 0;
      headers.clear();
      const staged = await loadPage(stagingClient, "/", stagingOptions);
      expect(staged.page.entry.fields.heading).toBe("Home");
      expect(staged.site?.indexable).toBe(false);
      expect(headers.get("Cache-Control")).toBe("no-store");
      expect(asked).toEqual(["http://web.internal:3000/", "en"]);
    } finally {
      requestUrl = "https://www.example.com/";
    }
  });

  it("answers a health check on an IP address or localhost with the default locale's page, noindex and no-store, on an indexable site", async () => {
    try {
      for (const probe of ["http://10.1.2.3:3000/", "http://localhost:3000/", "http://[::1]:3000/"]) {
        requestUrl = probe;
        headers.clear();
        const loaded = await loadPage(hostsClient, "/", hostsOptions);
        expect(loaded.page.entry.fields.heading).toBe("Home");
        expect(loaded.site?.indexable).toBe(false);
        expect(seoHead(loaded.page, { site: loaded.site }).meta).toContainEqual({ name: "robots", content: "noindex" });
        expect(headers.get("Cache-Control")).toBe("no-store");
        expect(headers.get("Vary")).toBe("Host");
      }
      // A locale's own origin is public, and varies on Host.
      requestUrl = "https://www.example.no/";
      headers.clear();
      const nb = await loadPage(hostsClient, "/", hostsOptions);
      expect(nb.site?.indexable).toBe(true);
      expect(headers.get("Cache-Control")).toMatch(/^public/);
      expect(headers.get("Vary")).toBe("Host");
    } finally {
      requestUrl = "https://www.example.com/";
    }
  });

  it("in the admin's pane, a locale its link names wins over the host's, even on a locale's own origin", async () => {
    cookie = `aronia_preview=${token}`;
    requestUrl = "https://www.example.com/?aronia_locale=nb";
    try {
      expect((await loadPage(hostsClient, "/", hostsOptions)).page.entry.fields.heading).toBe("Hjem");
      expect(asked).toEqual(["nb"]);
    } finally {
      requestUrl = "https://www.example.com/";
    }
  });

  it("in the admin's pane, reads the locale its link named and keeps a redirect on the pane's origin", async () => {
    cookie = `aronia_preview=${token}`;
    requestUrl = "http://localhost:3000/?aronia_locale=nb";
    try {
      expect((await loadPage(hostsClient, "/", hostsOptions)).page.entry.fields.heading).toBe("Hjem");
      requestUrl = "http://localhost:3000/guide?aronia_locale=nb";
      await expect(loadPage(hostsClient, "/guide", hostsOptions)).rejects.toMatchObject({ options: { href: "/guide?aronia_locale=en" } });
    } finally {
      requestUrl = "https://www.example.com/";
    }
  });
});

describe("withRequest", () => {
  it("checks a preview at the client's own address", async () => {
    const asked: string[] = [];
    const fetching: typeof fetch = async (input, init) => (asked.push(new Request(input, init).url), cms(input, init));
    cookie = `aronia_preview=${token}`;
    try {
      await withRequest(createClient<Schema>({ baseUrl: "https://elsewhere.example.com", site: "main", fetch: fetching }), async () => null, { fetch: fetching });
    } finally {
      cookie = undefined;
    }
    expect(asked).toEqual(["https://elsewhere.example.com/api/query/v1/preview"]);
  });

  beforeEach(() => {
    headers.clear();
    cookie = undefined;
  });

  it("never caches an error: a server function that fails gets no-store", async () => {
    const down: typeof fetch = async () => Response.json({ code: "unavailable", reason: "databaseUnavailable", title: "Down", status: 503 }, { status: 503 });
    const broken = createClient<Schema>({ baseUrl: "https://cms.example.com", site: "main", fetch: down });
    await expect(loadPage(broken, "/", { baseUrl: "https://cms.example.com", fetch: down })).rejects.toBeTruthy();
    expect(headers.get("Cache-Control")).toBe("no-store");
    headers.clear();
    await expect(withRequest(client, async () => { throw new Error("template failed"); }, options)).rejects.toThrow("template failed");
    expect(headers.get("Cache-Control")).toBe("no-store");
    // A not-found is cached (and tagged, so it is purged when the page appears).
    headers.clear();
    await expect(loadPage(client, "/missing", options)).rejects.toMatchObject({ isNotFound: true });
    expect(headers.get("Cache-Control")).toContain("s-maxage");
  });

  it("merges the tags of every server function a page calls, and private, no-store wins", async () => {
    await loadPage(client, "/", options);
    await withRequest(client, async (c) => c.resolve("/missing").catch(() => null), options);
    expect(headers.get("Cache-Tag")).toBe("e:0195-home,r:main:en");
    headers.set("Cache-Tag", "l:main:article:en");
    await loadPage(client, "/", options);
    expect(headers.get("Cache-Tag")).toBe("l:main:article:en,e:0195-home,r:main:en");
    headers.set("Cache-Control", "private, no-store");
    await loadPage(client, "/", options);
    expect(headers.get("Cache-Control")).toBe("private, no-store");
  });
});

describe("withRequest and GraphQL", () => {
  beforeEach(() => {
    headers.clear();
    cookie = undefined;
  });

  const HomeQuery = { kind: "Document", definitions: [{ kind: "OperationDefinition", name: { value: "Home" } }] } as {
    kind: string;
    definitions: { kind: string; name: { value: string } }[];
    __apiType?: (variables: { id: string }) => { entry: { heading: string | null } | null };
  };
  const documents = { Home: { id: "c".repeat(64), query: "query Home($id: ID!) { entry(id: $id) { ... on LandingPage { heading } } }" } };
  const graphqlClient = createClient<Schema>({ baseUrl: "https://cms.example.com", site: "main", fetch: cms, documents, trustedDocuments: true });

  it("tags the page with a GraphQL call's cache tags beside its other calls', and reads the preview stack with the cookie's token", async () => {
    await loadPage(graphqlClient, "/", options);
    const data = await withRequest(graphqlClient, async (c) => (await c.graphql(HomeQuery, { id: "0195-home" })).data, options);
    expect(data.entry?.heading).toBe("Home");
    expect(headers.get("Cache-Tag")).toBe("e:0195-home,r:main:en,e:0195-author");
    expect(headers.get("Cache-Control")).toContain("s-maxage");

    headers.clear();
    cookie = `aronia_preview=${token}`;
    const draft = await withRequest(graphqlClient, async (c) => (await c.graphql(HomeQuery, { id: "0195-home" })).data, options);
    expect(draft.entry?.heading).toBe("Draft home");
    expect(headers.get("Cache-Control")).toBe("private, no-store");
  });
});

describe("aroniaHandler", () => {
  const secret = "whsec_" + btoa("a-secret-of-thirty-two-bytes-ok!");

  it("caps the Cache-Tag header to the budget with and without a page cache", async () => {
    for (const [cache, expected] of [
      [null, "s:main,x:main"],
      [createTagCache({ maxTags: 1 }), "s:main,x:main"],
    ] as const) {
      const handler = aroniaHandler({ baseUrl: "https://cms.example.com", cache, maxTags: 1 });
      const app = async () => new Response("ok", { headers: { "Cache-Tag": "e:0195-home,r:main:en" } });
      const response = await handler(new Request("https://www.example.com/"), app);
      expect(response.headers.get("Cache-Tag")).toBe(expected);
    }
  });

  it("caps an e:-only page over the budget with the site, with and without a page cache", async () => {
    for (const cache of [null, createTagCache({ maxTags: 1 })]) {
      const handler = aroniaHandler({ baseUrl: "https://cms.example.com", cache, maxTags: 1, site: "main" });
      const app = async () => new Response("ok", { headers: { "Cache-Tag": "e:1,e:2" } });
      const response = await handler(new Request("https://www.example.com/by-id"), app);
      expect(response.headers.get("Cache-Tag")).toBe("s:main,x:main");
      expect(response.headers.has("Aronia-Site")).toBe(false);
    }
  });

  it("caps an e:-only page over the budget with the site withRequest resolved", async () => {
    for (const cache of [null, createTagCache({ maxTags: 1 })]) {
      headers.clear();
      cookie = undefined;
      const handler = aroniaHandler({ baseUrl: "https://cms.example.com", cache, maxTags: 1 });
      let renders = 0;
      const app = async () => {
        renders++;
        await withRequest(client, async (c) => c.resolve("/").catch(() => null), options);
        // Start's response carries the headers withRequest set, including the resolved site.
        return new Response("ok", { headers: { "Cache-Tag": "e:1,e:2", "Aronia-Site": headers.get("Aronia-Site") ?? "" } });
      };
      const response = await handler(new Request("https://www.example.com/by-id"), app);
      expect(response.headers.get("Cache-Tag")).toBe("s:main,x:main");
      expect(response.headers.has("Aronia-Site")).toBe(false);
      // A cache hit keeps the site too.
      const again = await handler(new Request("https://www.example.com/by-id"), app);
      expect(again.headers.get("Cache-Tag")).toBe("s:main,x:main");
      expect(again.headers.has("Aronia-Site")).toBe(false);
      expect(renders).toBe(cache === null ? 2 : 1);
    }
  });

  it("keeps the union of several server functions' tags before capping it at the budget", async () => {
    headers.clear();
    cookie = undefined;
    const HomeQuery = { kind: "Document", definitions: [{ kind: "OperationDefinition", name: { value: "Home" } }] } as {
      kind: string;
      definitions: { kind: string; name: { value: string } }[];
      __apiType?: (variables: { id: string }) => { entry: { heading: string | null } | null };
    };
    const documents = { Home: { id: "c".repeat(64), query: "query Home($id: ID!) { entry(id: $id) { ... on LandingPage { heading } } }" } };
    const graphqlClient = createClient<Schema>({ baseUrl: "https://cms.example.com", site: "main", fetch: cms, documents, trustedDocuments: true });
    const app = async () => {
      await loadPage(client, "/", options);
      await withRequest(graphqlClient, async (c) => (await c.graphql(HomeQuery, { id: "0195-home" })).data, options);
      return new Response("ok", { headers: { "Cache-Tag": headers.get("Cache-Tag") ?? "" } });
    };
    const response = await aroniaHandler({ baseUrl: "https://cms.example.com", cache: null, maxTags: 3 })(new Request("https://www.example.com/"), app);
    expect(response.headers.get("Cache-Tag")).toBe("e:0195-home,r:main:en,e:0195-author");
    const capped = await aroniaHandler({ baseUrl: "https://cms.example.com", cache: null, maxTags: 2 })(new Request("https://www.example.com/"), app);
    expect(capped.headers.get("Cache-Tag")).toBe("s:main,x:main");
  });

  it("serves pages from the cache until a signed revalidate webhook purges their tags", async () => {
    const cache = createTagCache();
    const handler = aroniaHandler({ baseUrl: "https://cms.example.com", revalidateSecret: secret, cache });
    let version = 1;
    const app = async () => new Response(`v${version}`, { headers: { "Cache-Tag": "e:0195-home,r:main:en" } });
    const get = async () => (await handler(new Request("https://www.example.com/"), app)).text();
    expect(await get()).toBe("v1");
    version = 2;
    expect(await get()).toBe("v1");

    const body = JSON.stringify({ type: "aronia.revalidate", timestamp: "", data: { tags: ["e:0195-home"], event: { id: "e", type: "changeset.published", at: "" }, part: 1, parts: 1 } });
    const now = Math.floor(Date.now() / 1000);
    const unsigned = await handler(new Request("https://www.example.com/__aronia/revalidate", { method: "POST", body }), app);
    expect(unsigned.status).toBe(401);
    expect(await get()).toBe("v1");
    const signed = await handler(
      new Request("https://www.example.com/__aronia/revalidate", {
        method: "POST",
        body,
        headers: { "webhook-id": "msg_1", "webhook-timestamp": String(now), "webhook-signature": await signWebhook(secret, "msg_1", now, body) },
      }),
      app,
    );
    expect(signed.status).toBe(204);
    expect(await get()).toBe("v2");
  });

  it("forgets reads under way before purging, so a page rendered after the webhook reads the new content", async () => {
    headers.clear();
    cookie = undefined;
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
    const handler = aroniaHandler({ baseUrl: "https://cms.example.com", revalidateSecret: secret, cache, statistics: false });
    const app = async () => {
      let shown = "";
      await withRequest(reader, async (c) => {
        shown = (await c.entries("landingPage")).items[0]!.fields.heading;
      });
      return new Response(shown, { headers: { "Cache-Tag": headers.get("Cache-Tag") ?? "" } });
    };
    const get = (path: string) => handler(new Request(`https://www.example.com${path}`), app);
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
    expect((await handler(revalidate, app)).status).toBe(204);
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

  it("mounts the preview routes, bypasses the cache in preview, and answers 404 for revalidation without a secret", async () => {
    const cache = createTagCache();
    const handler = aroniaHandler({ baseUrl: "https://cms.example.com", cache, revalidateSecret: "" });
    const bootstrap = await handler(new Request("https://www.example.com/__aronia/preview?path=/"), async () => new Response("app"));
    expect(await bootstrap.text()).toContain("Opening preview");
    await handler(new Request("https://www.example.com/", { headers: { cookie: `aronia_preview=${token}` } }), async () => new Response("draft", { headers: { "Cache-Tag": "e:1" } }));
    expect(cache.size).toBe(0);
    const previous = process.env["ARONIA_REVALIDATE_SECRET"];
    delete process.env["ARONIA_REVALIDATE_SECRET"];
    expect((await aroniaHandler({ cache })(new Request("https://www.example.com/__aronia/revalidate", { method: "POST" }), async () => new Response())).status).toBe(404);
    if (previous !== undefined) process.env["ARONIA_REVALIDATE_SECRET"] = previous;
  });
});

describe("seoHead", () => {
  it("builds the title, description, canonical and hreflang links", () => {
    const page: ResolvedEntry<Page> = { kind: "entry", entry: { id: "1", type: "landingPage", locale: "en", sys, fields: { heading: "Home" } }, route: { site: "main", locale: "en", path: "/" }, breadcrumbs: [] };
    expect(seoHead(page, { description: "Welcome", baseUrl: "https://www.example.com", xDefault: "en", jsonLd: false })).toEqual({
      meta: [
        { title: "Home" },
        { name: "description", content: "Welcome" },
        { property: "og:title", content: "Home" },
        { property: "og:description", content: "Welcome" },
        { property: "og:type", content: "website" },
        { property: "og:url", content: "https://www.example.com/" },
      ],
      links: [
        { rel: "canonical", href: "https://www.example.com/" },
        { rel: "alternate", hrefLang: "en", href: "https://www.example.com/" },
        { rel: "alternate", hrefLang: "nb", href: "https://www.example.com/nb" },
        { rel: "alternate", hrefLang: "x-default", href: "https://www.example.com/" },
      ],
    });
  });

  it("takes absolute URLs from the site's origin and marks a site that isn't indexable noindex", () => {
    const page: ResolvedEntry<Page> = { kind: "entry", entry: { id: "1", type: "landingPage", locale: "en", sys, fields: { heading: "Home" } }, route: { site: "main", locale: "en", path: "/" }, breadcrumbs: [] };
    const site = { origin: "https://www.example.com", origins: { en: "https://www.example.com", nb: "https://www.example.com" }, indexable: false };
    const head = seoHead(page, { site });
    expect(head.meta).toContainEqual({ name: "robots", content: "noindex" });
    expect(head.links[0]).toEqual({ rel: "canonical", href: "https://www.example.com/" });
    expect(seoHead(page, { site: { ...site, indexable: true }, baseUrl: "http://localhost:3000", jsonLd: false })).toEqual({
      meta: [
        { title: "Home" },
        { property: "og:title", content: "Home" },
        { property: "og:type", content: "website" },
        { property: "og:url", content: "http://localhost:3000/" },
      ],
      links: [
        { rel: "canonical", href: "http://localhost:3000/" },
        { rel: "alternate", hrefLang: "en", href: "http://localhost:3000/" },
        { rel: "alternate", hrefLang: "nb", href: "http://localhost:3000/nb" },
      ],
    });
  });

  it("takes a paged list's canonical URL, which the structured data follows and the alternates don't", () => {
    const page: ResolvedEntry<Page> = { kind: "entry", entry: { id: "1", type: "landingPage", locale: "en", sys, fields: { heading: "Home" } }, route: { site: "main", locale: "en", path: "/" }, breadcrumbs: [] };
    const own = seoHead(page, { baseUrl: "https://www.example.com" });
    const head = seoHead(page, { baseUrl: "https://www.example.com", canonical: "?after=x" });
    expect(head.links).toEqual([{ rel: "canonical", href: "https://www.example.com/?after=x" }, ...own.links.slice(1)]);
    const graph = head.meta.flatMap((m) => ("script:ld+json" in m ? m["script:ld+json"]["@graph"] : []));
    expect(graph.find((node) => node["@type"] === "WebPage")).toMatchObject({ url: "https://www.example.com/?after=x" });
    expect(seoHead(page, { baseUrl: "https://www.example.com", canonical: null })).toEqual(own);
  });

  it("passes the template head's noIndex, canonical URL and share image on, and only ever adds noindex", () => {
    const page: ResolvedEntry<Page> = { kind: "entry", entry: { id: "1", type: "landingPage", locale: "en", sys, fields: { heading: "Home" } }, route: { site: "main", locale: "en", path: "/" }, breadcrumbs: [] };
    const site = { origin: "https://www.example.com", origins: { en: "https://www.example.com", nb: "https://www.example.com" }, indexable: true };
    const template: Template<Schema, "landingPage"> = Object.assign(() => null, {
      head: () => ({
        title: "Titled",
        description: "About",
        noIndex: true,
        canonical: "?after=x",
        type: "article",
        shareTitle: "Titled for sharing",
        image: { url: "/share.jpg", alt: "A lake", width: 1200, height: 800 },
      }),
    });
    const templates = defineTemplates<Schema>()({ landingPage: template });
    const head = seoHead(page, { ...pageHead<Schema>(templates, page), site, jsonLd: false });
    expect(head.meta).toContainEqual({ title: "Titled" });
    expect(head.meta).toContainEqual({ name: "description", content: "About" });
    expect(head.meta).toContainEqual({ name: "robots", content: "noindex" });
    expect(head.meta).toContainEqual({ property: "og:title", content: "Titled for sharing" });
    expect(head.meta).toContainEqual({ property: "og:type", content: "article" });
    expect(head.meta).toContainEqual({ property: "og:image", content: "https://www.example.com/share.jpg" });
    expect(head.meta).toContainEqual({ property: "og:image:alt", content: "A lake" });
    expect(head.meta).toContainEqual({ property: "og:image:width", content: "1200" });
    expect(head.meta).toContainEqual({ property: "og:image:height", content: "800" });
    expect(head.meta).toContainEqual({ name: "twitter:card", content: "summary_large_image" });
    expect(head.links[0]).toEqual({ rel: "canonical", href: "https://www.example.com/?after=x" });
    // A template saying false never makes a preview or a non-indexable site indexable; a route's preview noindex wins.
    const indexable: Template<Schema, "landingPage"> = Object.assign(() => null, { head: () => ({ noIndex: false }) });
    const off = defineTemplates<Schema>()({ landingPage: indexable });
    expect(seoHead(page, { ...pageHead<Schema>(off, page), site }).meta).not.toContainEqual({ name: "robots", content: "noindex" });
    expect(seoHead(page, { ...pageHead<Schema>(off, page), site: { ...site, indexable: false } }).meta).toContainEqual({ name: "robots", content: "noindex" });
    expect(seoHead(page, { ...pageHead<Schema>(off, page), noIndex: true }).meta).toContainEqual({ name: "robots", content: "noindex" });
  });

  it("writes the share image on the site's origin, keeps an absolute one, leaves it out without an origin, and cleans its text", () => {
    const page: ResolvedEntry<Page> = { kind: "entry", entry: { id: "1", type: "landingPage", locale: "en", sys, fields: { heading: "Home" } }, route: { site: "main", locale: "en", path: "/" }, breadcrumbs: [] };
    const origin = { origin: "https://www.example.com", origins: { en: "https://www.example.com", nb: "https://www.example.com" } };
    expect(seoHead(page, { site: origin, jsonLd: false, image: { url: "/share.jpg", alt: "A lake", width: 1200, height: 800 } }).meta).toEqual([
      { title: "Home" },
      { property: "og:title", content: "Home" },
      { property: "og:type", content: "website" },
      { property: "og:url", content: "https://www.example.com/" },
      { property: "og:image", content: "https://www.example.com/share.jpg" },
      { property: "og:image:alt", content: "A lake" },
      { property: "og:image:width", content: "1200" },
      { property: "og:image:height", content: "800" },
      { name: "twitter:card", content: "summary_large_image" },
    ]);
    expect(seoHead(page, { site: origin, jsonLd: false, image: { url: "https://media.example.com/api/query/v1/assets/a.jpg?v=ab12", alt: "A lake" } }).meta).toEqual([
      { title: "Home" },
      { property: "og:title", content: "Home" },
      { property: "og:type", content: "website" },
      { property: "og:url", content: "https://www.example.com/" },
      { property: "og:image", content: "https://media.example.com/api/query/v1/assets/a.jpg?v=ab12" },
      { property: "og:image:alt", content: "A lake" },
      { name: "twitter:card", content: "summary_large_image" },
    ]);
    expect(seoHead(page, { jsonLd: false, image: { url: "/share.jpg", alt: "A lake" } }).meta).toEqual([
      { title: "Home" },
      { property: "og:title", content: "Home" },
      { property: "og:type", content: "website" },
      { property: "og:url", content: "/" },
    ]);
    expect(seoHead(page, { site: { origin: null, origins: {} }, jsonLd: false, image: { url: "/share.jpg" } }).meta).toEqual([
      { title: "Home" },
      { property: "og:title", content: "Home" },
      { property: "og:type", content: "website" },
      { property: "og:url", content: "/" },
    ]);
    const mark = "⁤​⁠​​⁤";
    expect(seoHead(page, { site: origin, jsonLd: false, image: { url: "/share.jpg", alt: `A lake${mark}`, height: 10 } }).meta).toContainEqual({ property: "og:image:alt", content: "A lake" });
  });

  it("writes the Open Graph tags with the site's name, a share title, a type and a default image", () => {
    const page: ResolvedEntry<Page> = { kind: "entry", entry: { id: "1", type: "landingPage", locale: "en", sys, fields: { heading: "Home" } }, route: { site: "main", locale: "en", path: "/" }, breadcrumbs: [] };
    const origin = { origin: "https://www.example.com", origins: { en: "https://www.example.com", nb: "https://www.example.com" } };
    const head = seoHead(page, {
      site: origin,
      description: "Boil it.",
      siteName: "Jams",
      type: "article",
      shareTitle: "Jam on toast",
      defaultImage: { url: "/default.jpg", alt: "Default", width: 1200, height: 630 },
      jsonLd: false,
    });
    expect(head.meta).toEqual([
      { title: "Home" },
      { name: "description", content: "Boil it." },
      { property: "og:title", content: "Jam on toast" },
      { property: "og:description", content: "Boil it." },
      { property: "og:type", content: "article" },
      { property: "og:url", content: "https://www.example.com/" },
      { property: "og:site_name", content: "Jams" },
      { property: "og:image", content: "https://www.example.com/default.jpg" },
      { property: "og:image:alt", content: "Default" },
      { property: "og:image:width", content: "1200" },
      { property: "og:image:height", content: "630" },
      { name: "twitter:card", content: "summary_large_image" },
    ]);
    // An explicit page image wins over the default.
    const own = seoHead(page, { site: origin, defaultImage: { url: "/default.jpg" }, image: { url: "/own.jpg", alt: "Own" }, jsonLd: false });
    expect(own.meta).toContainEqual({ property: "og:image", content: "https://www.example.com/own.jpg" });
    expect(own.meta).toContainEqual({ property: "og:image:alt", content: "Own" });
    // Without an origin there are no image tags, but the rest are written.
    const nowhere = seoHead(page, { title: "Jam", defaultImage: { url: "/default.jpg" }, jsonLd: false });
    expect(nowhere.meta).toEqual([
      { title: "Jam" },
      { property: "og:title", content: "Jam" },
      { property: "og:type", content: "website" },
      { property: "og:url", content: "/" },
    ]);
  });
});

describe("structured data in the head", () => {
  const page: ResolvedEntry<Page> = { kind: "entry", entry: { id: "1", type: "landingPage", locale: "en", sys, fields: { heading: "Home" } }, route: { site: "main", locale: "en", path: "/" }, breadcrumbs: [] };
  const graphOf = (head: ReturnType<typeof seoHead>) => head.meta.flatMap((m) => ("script:ld+json" in m ? [m["script:ld+json"]["@graph"]] : []))[0];

  it("goes in with the title and description, the site and the template's nodes; not without an absolute URL", () => {
    const head = seoHead(page, {
      title: "Welcome",
      description: "Hello",
      baseUrl: "https://www.example.com",
      siteName: "Example",
      organization: { "@type": "Organization", name: "Example AS" },
      jsonLd: ({ ids }) => ({ "@type": "Event", name: "Opening", organizer: { "@id": ids.organization } }),
    });
    expect(graphOf(head)).toMatchObject([
      { "@type": "Organization", name: "Example AS" },
      { "@type": "WebSite", name: "Example" },
      { "@type": "WebPage", name: "Welcome", description: "Hello" },
      { "@type": "Event", organizer: { "@id": "https://www.example.com/#organization" } },
    ]);
    expect(graphOf(seoHead(page, {}))).toBeUndefined();
  });

  it("adds the component views' nodes after the template's, and none of them is the main entity", () => {
    const head = seoHead(page, {
      baseUrl: "https://www.example.com",
      jsonLd: () => ({ "@type": "Event", name: "Opening" }),
      componentJsonLd: () => [
        { "@type": "VideoObject", name: "Video" },
        { "@type": "Dataset", name: "Benchmarks" },
      ],
    });
    expect(graphOf(head)).toMatchObject([
      { "@type": "WebSite" },
      { "@type": "WebPage" },
      { "@type": "Event", "@id": "https://www.example.com/#event", mainEntityOfPage: { "@id": "https://www.example.com/" } },
      { "@type": "VideoObject", "@id": "https://www.example.com/#videoobject" },
      { "@type": "Dataset", "@id": "https://www.example.com/#dataset" },
    ]);
    const componentOnly = graphOf(seoHead(page, {
      baseUrl: "https://www.example.com",
      componentJsonLd: () => ({ "@type": "VideoObject", name: "Video" }),
    }));
    expect(componentOnly).toMatchObject([
      { "@type": "WebSite" },
      { "@type": "WebPage" },
      { "@type": "VideoObject", "@id": "https://www.example.com/#videoobject" },
    ]);
    expect(componentOnly?.[2]).not.toHaveProperty("mainEntityOfPage");
  });

  it("forwards a template's componentJsonLd through pageHead to seoHead", () => {
    const template: Template<Schema, "landingPage"> = Object.assign(() => null, {
      jsonLd: () => ({ "@type": "Event", name: "Opening" }),
      componentJsonLd: () => [
        { "@type": "VideoObject", name: "Video" },
        { "@type": "Dataset", name: "Benchmarks" },
      ],
    });
    const templates = defineTemplates<Schema>()({ landingPage: template });
    const head = seoHead(page, { ...pageHead<Schema>(templates, page), baseUrl: "https://www.example.com" });
    expect(graphOf(head)).toMatchObject([
      { "@type": "WebSite" },
      { "@type": "WebPage" },
      { "@type": "Event", "@id": "https://www.example.com/#event", mainEntityOfPage: { "@id": "https://www.example.com/" } },
      { "@type": "VideoObject", "@id": "https://www.example.com/#videoobject" },
      { "@type": "Dataset", "@id": "https://www.example.com/#dataset" },
    ]);
  });

  it("is escaped by the router's script", () => {
    const head = seoHead(page, { title: "</script><script>alert(1)</script>", baseUrl: "https://www.example.com" });
    const root = createRootRoute({ head: () => head, component: () => <HeadContent /> });
    const router = createRouter({ routeTree: root, history: createMemoryHistory({ initialEntries: ["/"] }) });
    return router.load().then(() => {
      const html = renderToStaticMarkup(<RouterProvider router={router} />);
      expect(html).toContain('<script type="application/ld+json">{');
      expect(html).not.toContain("<script>alert");
    });
  });
});

describe("stega marks in the admin's pane (M17-A)", () => {
  const admin = "https://cms.example.com";
  const asked: (string | null)[] = [];
  /** The CMS, confirming the admin's origin, and recording whether reads ask for marks. */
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
  const stegaOptions = { baseUrl: "https://cms.example.com", fetch: stegaCms };

  beforeEach(() => {
    headers.clear();
    asked.length = 0;
  });

  it("asks for marks only in a preview with a confirmed admin origin, unless the front end turns them off", async () => {
    cookie = `aronia_preview=${token}; aronia_preview_admin=${encodeURIComponent(admin)}`;
    await loadPage(stegaClient, "/", stegaOptions);
    await loadPage(stegaClient, "/", { ...stegaOptions, stega: false });
    // A preview tab of its own (no admin origin from the link), and a published read.
    cookie = `aronia_preview=${token}`;
    await loadPage(stegaClient, "/", stegaOptions);
    cookie = undefined;
    await loadPage(stegaClient, "/", stegaOptions);
    expect(asked).toEqual(["1", null, null, null]);
  });

  it("writes the head without marks", () => {
    const mark = "⁤​⁠​​⁤";
    const page = { kind: "entry", entry: { id: "0195-home", type: "landingPage", locale: "en", sys: { ...sys, title: `Home${mark}` }, fields: { heading: "Home" } }, route: { site: "main", locale: "en", path: "/" }, breadcrumbs: [] } as unknown as ResolvedEntry<Page>;
    const head = seoHead(page, { description: `About${mark}`, siteName: `Jams${mark}` });
    expect(head.meta).toEqual([
      { title: "Home" },
      { name: "description", content: "About" },
      { property: "og:title", content: "Home" },
      { property: "og:description", content: "About" },
      { property: "og:type", content: "website" },
      { property: "og:url", content: "/" },
      { property: "og:site_name", content: "Jams" },
    ]);
  });
});

describe("field hints in preview", () => {
  it("asks for hints on every preview read, including a tab of its own, and never on a published read", async () => {
    const asked: (string | null)[] = [];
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
    const hintOptions = { baseUrl: "https://cms.example.com", fetch: hintCms };
    const run = async (value?: string) => {
      cookie = value;
      await loadPage(hintClient, "/", hintOptions);
    };
    try {
      await run(`aronia_preview=${token}; aronia_preview_admin=${encodeURIComponent("https://cms.example.com")}`);
      await run(`aronia_preview=${token}`);
      await run(undefined);
    } finally {
      cookie = undefined;
    }
    expect(asked).toEqual(["1", "1", null]);
  });
});

describe("the cursor a page in preview was rendered at", () => {
  it("is the one before any of its loaders read, checked once per request", async () => {
    let cursor = 40;
    let checks = 0;
    const counting: typeof fetch = async (input, init) => {
      const answer = await cms(input, init);
      if (new URL(new Request(input, init).url).pathname !== "/api/query/v1/preview") return answer;
      checks++;
      return Response.json({ ...((await answer.json()) as object), cursor: String(cursor++) });
    };
    const options = { baseUrl: "https://cms.example.com", fetch: counting };
    const site = createClient<Schema>({ baseUrl: "https://cms.example.com", site: "main", fetch: counting });
    cookie = `aronia_preview=${token}`;
    try {
      rendering = new Request("https://www.example.com/");
      // The menus' loader, then the page's: an edit between the two is newer than what the bridge is given.
      const menus = await withRequest(site, async (_, preview) => preview, options);
      const page = await loadPage(site, "/", options);
      expect([menus?.cursor, page.preview?.cursor, checks]).toEqual(["40", "40", 1]);
      // The next request (a refresh's loader) reads its own.
      rendering = new Request("https://www.example.com/");
      expect((await loadPage(site, "/", options)).preview?.cursor).toBe("41");
    } finally {
      rendering = null;
      cookie = undefined;
    }
  });
});
