import { alternateLinks, canonicalUrl, type AnyEntry, type BaseOptions, type ResolvedEntry, type SiteOrigin } from "@aronia-cms/client";
import { stegaClean } from "@aronia-cms/preview";

/** What `seoHead` returns, and `SeoHead.astro` renders: the head's title, description and links. */
export interface AroniaHead {
  title: string | null;
  description: string | null;
  noIndex: boolean;
  canonical: string | null;
  alternates: { hreflang: string; href: string }[];
}

/**
 * The page head for a resolved page (docs/spec/07-frontend.md#seo-and-i18n-helpers): the title and description, the
 * canonical URL, and `hreflang` alternates for every locale the page has a path in, absolute on the site's origin
 * (`site`, from `cms.site()`) or an explicit `baseUrl`. Pages in preview, and every page of a site that isn't
 * indexable (by default every environment but production) or couldn't be read (`site: null`), are `noindex`.
 * The head carries no stega marks (docs/spec/07-frontend.md#stega).
 */
export function seoHead(
  page: ResolvedEntry<AnyEntry>,
  options: {
    title?: string | null;
    description?: string | null;
    baseUrl?: string;
    /**
     * The site (`cms.site()`): absolute URLs from its origin, and `noindex` when it isn't indexable. `null` (the site
     * couldn't be read) is `noindex` too: a page is indexable only when the site says so, or when no site is passed.
     */
    site?: (SiteOrigin & { readonly indexable?: boolean }) | null;
    xDefault?: string;
    noIndex?: boolean;
  } = {},
): AroniaHead {
  const baseOptions: BaseOptions = {
    ...(options.baseUrl !== undefined ? { baseUrl: options.baseUrl } : {}),
    ...(options.site ? { site: options.site } : {}),
  };
  const noIndex = (options.noIndex ?? false) || options.site === null || options.site?.indexable === false;
  return {
    title: stegaClean(options.title ?? page.entry.sys.title),
    description: stegaClean(options.description ?? null),
    noIndex,
    canonical: canonicalUrl(page, baseOptions),
    alternates: alternateLinks(page.entry, { ...baseOptions, ...(options.xDefault !== undefined ? { xDefault: options.xDefault } : {}) }),
  };
}
