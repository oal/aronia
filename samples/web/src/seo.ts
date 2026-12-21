import type { PageEntry, ResolvedEntry, RouteItem, Site } from "@aronia-cms/client";
import { pageHead, seoHead, type PreviewSession } from "@aronia-cms/tanstack-start";
import type { Schema } from "./aronia.gen";
import { templates } from "./templates";

/** The site's name and publisher, for the structured data (docs/spec/07-frontend.md#structured-data). */
const siteName = "Halvard Outdoor";

type Page = ResolvedEntry<PageEntry<Schema>>;

/** Whether an editor hid a page from search engines: an article's `seo.noIndex` (the other page types have no such field). */
export function hiddenFromSearch(entry: Page["entry"]): boolean {
  return entry.type === "article" && entry.fields.seo.noIndex;
}

/**
 * The page's head: the template's title and description, the canonical URL and `hreflang` alternates (absolute on the
 * site's origin), the structured data (the template's `jsonLd` says what the page is about), and `noindex` for a page an editor hid from search engines, for every page in preview, and for every
 * page of a site that isn't indexable here (`site.indexable`: by default every environment but production).
 */
export function headOf(page: Page, options: { preview: PreviewSession | null; site: Site | null }) {
  const own = pageHead<Schema>(templates, page);
  return seoHead(page, {
    ...own,
    site: options.site,
    siteName,
    organization: { "@type": "Organization", name: siteName },
    noIndex: options.preview !== null || hiddenFromSearch(page.entry) || own.noIndex === true,
  });
}

/**
 * The routes a sitemap lists: every route but those of pages hidden from search engines (`hidden` holds
 * `{id}:{locale}`, the variants whose `seo.noIndex` is set), and no alternate pointing at one of those.
 */
export function sitemapRoutes(routes: readonly RouteItem[], hidden: ReadonlySet<string>): RouteItem[] {
  return routes
    .filter((route) => !hidden.has(`${route.id}:${route.locale}`))
    .map((route) => ({
      ...route,
      alternates: Object.fromEntries(Object.entries(route.alternates).filter(([locale]) => !hidden.has(`${route.id}:${locale}`))),
    }));
}
