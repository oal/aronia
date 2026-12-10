import { alternateLinks, canonicalUrl, type AnyEntry, type ResolvedEntry } from "@aronia-cms/client";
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
 * canonical URL, and `hreflang` alternates for every locale the page has a path in. Pages in preview are `noindex`.
 * The head carries no stega marks (docs/spec/07-frontend.md#stega).
 */
export function seoHead(
  page: ResolvedEntry<AnyEntry>,
  options: { title?: string | null; description?: string | null; baseUrl?: string; xDefault?: string; noIndex?: boolean } = {},
): AroniaHead {
  const baseOptions = options.baseUrl !== undefined ? { baseUrl: options.baseUrl } : {};
  return {
    title: stegaClean(options.title ?? page.entry.sys.title),
    description: stegaClean(options.description ?? null),
    noIndex: options.noIndex ?? false,
    canonical: canonicalUrl(page, baseOptions),
    alternates: alternateLinks(page.entry, { ...baseOptions, ...(options.xDefault !== undefined ? { xDefault: options.xDefault } : {}) }),
  };
}
