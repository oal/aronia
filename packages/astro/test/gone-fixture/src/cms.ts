import { createClient } from "@aronia-cms/client";

interface Schema {
  types: { landingPage: { type: "landingPage"; locale: "en"; fields: { heading: string } } };
  pageTypes: "landingPage";
  sites: { main: { locales: "en" } };
}

const fetch: typeof globalThis.fetch = async (input, init) => {
  const request = new Request(input, init);
  const url = new URL(request.url);
  if (url.pathname === "/api/query/v1/sites") return Response.json({ items: [{ id: "main", locales: ["en"], defaultLocale: "en", urlStrategy: "singleLocale", origin: null, indexable: true }], meta: { cacheTags: [] } });
  if (url.pathname === "/api/query/v1/sites/main") return Response.json({ id: "main", locales: ["en"], defaultLocale: "en", urlStrategy: "singleLocale", origin: null, indexable: true, meta: { cacheTags: [] } });
  if (url.pathname === "/api/query/v1/sites/main/resolve") {
    const path = url.searchParams.get("path");
    if (path === "/gone") return Response.json({ kind: "gone", locale: "en", meta: { cacheTags: ["r:main:en", "e:gone"] } }, { headers: { "Cache-Tag": "r:main:en,e:gone" } });
    if (path === "/missing") return Response.json({ code: "not_found", reason: "route", title: "Not found", status: 404 }, { status: 404 });
    return Response.json({ kind: "entry", entry: { id: "home", type: "landingPage", locale: "en", sys: { site: "main", title: "Home", url: "/", alternates: {} }, fields: { heading: "Home" } }, route: { site: "main", locale: "en", path: "/" }, breadcrumbs: [], meta: { cacheTags: ["e:home"] } }, { headers: { "Cache-Tag": "e:home" } });
  }
  return Response.json({ code: "not_found", reason: "route", title: "Not found", status: 404 }, { status: 404 });
};

export const cms = createClient<Schema>({ baseUrl: "https://cms.example.com", site: "main", fetch });
