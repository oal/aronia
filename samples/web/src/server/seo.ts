import { createTagCollector, robots, sitemap, type RouteItem } from "@aronia-cms/client";
import { clientForRequest } from "@aronia-cms/tanstack-start/server";
import { schema, type SiteId } from "../aronia.gen";
import { sitemapRoutes } from "../seo";
import { cms } from "./cms";

/**
 * The origin absolute URLs go on: the site's (`Aronia:Sites:{site}:Origin` on the host, from `cms.site()`), else the
 * request's, for a host configured without one.
 */
function baseOf(site: { origin: string | null }, request: Request): { baseUrl?: string } {
  return site.origin === null ? { baseUrl: new URL(request.url).origin } : {};
}

/**
 * How a shared cache keeps an answer made for the request's host: its site is picked by the host name, so one per host, and
 * without a configured origin not at all, since its URLs then name whatever host was asked for.
 */
function cachingOf(site: { origin: string | null }, shared: string): Record<string, string> {
  return { "Cache-Control": site.origin === null ? "no-store" : shared, Vary: "Host" };
}

function unavailable(what: string): Response {
  return new Response(`${what} can't be made right now: the CMS didn't answer.\n`, {
    status: 503,
    headers: { "Content-Type": "text/plain; charset=utf-8", "Cache-Control": "no-store", "Retry-After": "60" },
  });
}

/**
 * GET /sitemap.xml: the request's site's (by its host name: the shop's, or its help centre's) every page's canonical route (the Query API's routes listing, paged through) with its `hreflang`
 * alternates and last change, absolute on the site's origin, built by the client's `sitemap()`. Pages an editor hid
 * from search engines (an article's `seo.noIndex`, per locale) are left out. The response carries the listings' cache
 * tags, so the page cache keeps it until a publish changes a route or an article; on a site that isn't indexable here
 * (every environment but production, by default) it says `X-Robots-Tag: noindex`, as robots.txt disallows everything.
 */
export async function sitemapResponse(request: Request): Promise<Response> {
  const tags = createTagCollector();
  try {
    const client = (await clientForRequest(cms, request)).withTags(tags);
    const site = await client.site();
    const routes: RouteItem[] = [];
    for await (const page of client.pages(client.q.routes({ limit: 500 }))) routes.push(...page.items);
    // The variants hidden from search engines: an article's seo.noIndex, read per locale with only that field (the
    // journal is the shop's: the help centre has no articles).
    const hidden = new Set<string>();
    for (const locale of client.siteId === "main" ? schema.sites[client.siteId as SiteId].locales : []) {
      for await (const page of client.pages(client.q.entries("article", { locale, limit: 500, select: { seo: true } }))) {
        for (const article of page.items) if (article.fields.seo.noIndex) hidden.add(`${article.id}:${article.locale}`);
      }
    }
    const xml = sitemap(sitemapRoutes(routes, hidden), { site, ...baseOf(site, request) });
    return new Response(xml, {
      headers: {
        "Content-Type": "application/xml; charset=utf-8",
        ...cachingOf(site, "public, max-age=0, s-maxage=3600, stale-while-revalidate=60"),
        "Cache-Tag": tags.tags.join(","),
        ...(site.indexable ? {} : { "X-Robots-Tag": "noindex" }),
      },
    });
  } catch {
    return unavailable("The sitemap");
  }
}

/**
 * GET /robots.txt: the client's `robots()` for the request's site as the host configures it here: on an indexable site everything
 * allowed and the sitemap's absolute URL; elsewhere (staging, development) `Disallow: /`, so a copy is never indexed.
 */
export async function robotsResponse(request: Request): Promise<Response> {
  try {
    const site = await (await clientForRequest(cms, request)).site();
    return new Response(robots(site, { sitemap: "/sitemap.xml", ...baseOf(site, request) }), {
      headers: { "Content-Type": "text/plain; charset=utf-8", ...cachingOf(site, "public, max-age=0, s-maxage=3600") },
    });
  } catch {
    return unavailable("robots.txt");
  }
}
