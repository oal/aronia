import { createClient } from "@aronia-cms/client";

interface Schema {
  types: {
    landingPage: { type: "landingPage"; locale: "en"; fields: { heading: string } };
    menu: { type: "menu"; locale: "en"; fields: { name: string } };
  };
  pageTypes: "landingPage";
  sites: { main: { locales: "en" } };
  singletons: { menu: true };
}

const site = { id: "main", locales: ["en"], defaultLocale: "en", urlStrategy: "singleLocale", origin: null, indexable: true, meta: { cacheTags: [] } };
const token = "arp_abcdefghijklmnop";

function entry(id: string, heading: string) {
  return {
    id,
    type: "landingPage",
    locale: "en",
    sys: { site: "main", version: "1", status: "published", title: heading, url: `/${id}`, alternates: {}, createdAt: "", updatedAt: "", publishedAt: "", firstPublishedAt: "", parent: null, requestedLocale: "en" },
    fields: { heading },
  };
}

export const cmsFetch: typeof globalThis.fetch = async (input, init) => {
  const request = new Request(input, init);
  const url = new URL(request.url);
  const path = url.pathname.replace(/^\/api\/query\/v1/, "");
  if (path === "/preview") {
    const ok = request.headers.get("authorization") === `Bearer ${token}`;
    return ok
      ? Response.json({ kind: "preview", site: "main", changesets: [], shared: true, cursor: "1", expiresAt: null })
      : Response.json({ code: "unauthenticated", reason: "invalidToken", title: "No", status: 401 }, { status: 401 });
  }
  if (path === "/sites") return Response.json({ items: [site] });
  if (path === "/sites/main") return Response.json(site);
  if (path === "/sites/main/resolve") {
    const wanted = url.searchParams.get("path") ?? "/";
    if (wanted === "/gone" || wanted === "/gone-b") {
      const tags = `r:main:en,e:${wanted.slice(1)}`;
      return Response.json({ kind: "gone", locale: "en", meta: { cacheTags: tags.split(",") } }, { headers: { "Cache-Tag": tags } });
    }
    if (wanted === "/page" || wanted === "/page-broken") {
      const page = entry("page", "A page");
      const tags = `e:page,p:${wanted}`;
      return Response.json({ kind: "entry", entry: page, route: { site: "main", locale: "en", path: wanted }, breadcrumbs: [], meta: { cacheTags: tags.split(",") } }, { headers: { "Cache-Tag": tags } });
    }
    return Response.json({ code: "not_found", reason: "route", title: "Not found", status: 404 }, { status: 404, headers: { "Cache-Tag": "r:main:en" } });
  }
  const byId = /^\/entries\/([^/]+)$/.exec(path);
  if (byId) {
    const id = decodeURIComponent(byId[1]!);
    if (id.includes("broken")) {
      return Response.json({ code: "internal", reason: "unavailable", title: "Unavailable", status: 503 }, { status: 503, headers: { "Cache-Tag": `l:${id}` } });
    }
    return Response.json({ code: "not_found", reason: "entry", title: "Not found", status: 404 }, { status: 404, headers: { "Cache-Tag": `l:${id}` } });
  }
  if (path === "/batch") {
    const raw = url.searchParams.get("q") ?? (await request.text());
    const queries = JSON.parse(raw) as Record<string, { singleton?: { key?: string } }>;
    const result: Record<string, unknown> = {};
    const tags: string[] = [];
    for (const [name, query] of Object.entries(queries)) {
      if (query.singleton === undefined) continue;
      const key = query.singleton.key ?? "main";
      if (key.includes("broken")) {
        return Response.json({ code: "internal", reason: "unavailable", title: "Unavailable", status: 503 }, { status: 503, headers: { "Cache-Tag": `m:${key}` } });
      }
      result[name] = {
        id: `menu-${name}`,
        type: "menu",
        locale: "en",
        sys: { site: "main", version: "1", status: "published", title: `Menu for ${key}`, url: null, alternates: {}, createdAt: "", updatedAt: "", publishedAt: "", firstPublishedAt: "", parent: null, requestedLocale: "en" },
        fields: { name: `Menu for ${key}` },
      };
      tags.push(`m:${key}`);
    }
    return Response.json({ ...result, meta: { cacheTags: tags } }, { headers: { "Cache-Tag": tags.join(",") } });
  }
  return Response.json({ code: "not_found", reason: "route", title: "Not found", status: 404 }, { status: 404 });
};

export const cms = createClient<Schema>({ baseUrl: "https://cms.example.com", site: "main", fetch: cmsFetch, retries: 0 });
