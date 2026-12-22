// One app serving two sites (docs/spec/07-frontend.md#which-site-and-locale): the request's host name picks the site,
// a preview token's site wins over the host's, and every read of the request goes to that site.
import { beforeEach, describe, expect, it, vi } from "vitest";
import { createClient, type Entry } from "@aronia-cms/client";

const headers = new Map<string, string>();
let cookie: string | undefined;
let requestUrl = "https://www.example.com/";
vi.mock("@tanstack/react-start/server", () => ({
  getRequest: () => new Request("https://www.example.com/"),
  getRequestHeader: (name: string) => (name === "cookie" ? cookie : undefined),
  getRequestUrl: () => new URL(requestUrl),
  getResponseHeader: (name: string) => headers.get(name),
  setResponseHeader: (name: string, value: string) => void headers.set(name, value),
  setResponseStatus: () => undefined,
}));
const { loadPage, withRequest, clientForRequest } = await import("../src/server.js");

type Page = Entry<"landingPage", { heading: string }>;
interface Schema {
  types: { landingPage: Page };
  pageTypes: "landingPage";
  sites: { main: { locales: "en" }; docs: { locales: "en" } };
}
const schema = { hash: "sha256:abc", sites: { main: { locales: ["en"], defaultLocale: "en" }, docs: { locales: ["en"], defaultLocale: "en" } } } as const;

const token = "arp_abcdefghijklmnop";
const origins: Record<string, string> = { main: "https://www.example.com", docs: "https://docs.example.org" };
const asked: string[] = [];

/** A CMS with two sites: resolve and singletons answer per site, the preview token is for `docs`. */
const cms: typeof fetch = async (input, init) => {
  const request = new Request(input, init);
  const url = new URL(request.url);
  const path = url.pathname.replace(/^\/api\/query\/v1/, "");
  asked.push(path + url.search);
  const preview = request.headers.get("authorization") === `Bearer ${token}`;
  if (path === "/preview") {
    return preview
      ? Response.json({ kind: "preview", site: "docs", changesets: [], shared: true, expiresAt: null })
      : Response.json({ code: "unauthenticated", reason: "invalidToken", title: "No", status: 401 }, { status: 401 });
  }
  const site = (id: string) => ({ id, locales: ["en"], defaultLocale: "en", urlStrategy: "singleLocale", origin: origins[id], origins: { en: origins[id] }, indexable: true });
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
  const singleton = /^\/sites\/(\w+)\/singletons\/menu$/.exec(path);
  if (singleton) return Response.json({ id: `menu-${singleton[1]}`, type: "menu", locale: "en", sys: {}, fields: { label: singleton[1] }, meta: { cacheTags: [] } });
  return Response.json({ code: "not_found", reason: "route", title: "Not found", status: 404 }, { status: 404 });
};

const client = createClient<Schema>({ baseUrl: "https://cms.example.com", schema, fetch: cms });
const options = { baseUrl: "https://cms.example.com", fetch: cms };

describe("an app serving two sites", () => {
  beforeEach(() => {
    headers.clear();
    cookie = undefined;
    asked.length = 0;
  });

  it("picks the site by the request's host, varies on Host, and names the site's origin", async () => {
    requestUrl = "https://docs.example.org/";
    const docs = await loadPage(client, "/", options);
    expect(docs.page.entry.fields.heading).toBe("Docs");
    expect(docs.site?.id).toBe("docs");
    expect(headers.get("Vary")).toBe("Host");
    expect(headers.get("Aronia-Origin")).toBe("https://docs.example.org");
    headers.clear();
    requestUrl = "https://www.example.com/";
    const main = await loadPage(client, "/", options);
    expect(main.page.entry.fields.heading).toBe("Main");
    expect(asked).toContain("/sites/main/resolve?path=%2F");
  });

  it("reads the preview token's site, whatever the host", async () => {
    requestUrl = "https://www.example.com/";
    cookie = `aronia_preview=${token}`;
    const { page, preview } = await loadPage(client, "/", options);
    expect(preview?.site).toBe("docs");
    expect(page.entry.fields.heading).toBe("Docs draft");
    expect(headers.get("Cache-Control")).toBe("private, no-store");
  });

  it("binds the app's own reads (menus, singletons) to the request's site", async () => {
    requestUrl = "https://docs.example.org/guide";
    const menu = await withRequest(client, (c) => c.singleton("menu" as never), options);
    expect((menu as { fields: { label: string } }).fields.label).toBe("docs");
  });

  it("takes the site option over the host", async () => {
    requestUrl = "https://docs.example.org/";
    const { page } = await loadPage(client, "/", { ...options, site: "main" });
    expect(page.entry.fields.heading).toBe("Main");
    expect(headers.get("Vary")).toBeUndefined();
  });

  it("answers a host that is no site's with the router's not-found, never cached", async () => {
    requestUrl = "https://web.internal/";
    await expect(loadPage(client, "/", options)).rejects.toMatchObject({ isNotFound: true });
    expect(headers.get("Cache-Control")).toBe("no-store");
  });

  it("gives a server route (a sitemap, robots.txt) the request's site", async () => {
    const docs = await clientForRequest(client, new Request("https://docs.example.org/sitemap.xml"));
    expect(docs.siteId).toBe("docs");
    expect((await docs.site()).origin).toBe("https://docs.example.org");
    expect(() => client.q.routes()).toThrow(/forSite/);
  });
});
