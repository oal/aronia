import { alternateLinks, canonicalUrl, headShareImage, jsonLd, openGraph, siteOrigin, type AnyEntry, type BaseOptions, type JsonLdGraph, type JsonLdInput, type JsonLdPieces, type MetaTag, type ResolvedEntry, type ShareImage, type SiteOrigin } from "@aronia-cms/client";
import { stegaClean } from "@aronia-cms/preview";

/** The page's share image in the head: `og:image` and its alt and size. */
export interface AroniaHeadImage {
  url: string;
  alt: string | null;
  width: number | null;
  height: number | null;
}

/** What `seoHead` returns, and `SeoHead.astro` renders: the head's title, description, links, Open Graph tags and structured data. */
export interface AroniaHead {
  title: string | null;
  description: string | null;
  noIndex: boolean;
  canonical: string | null;
  alternates: { hreflang: string; href: string }[];
  /**
   * The share image: the page's, else the site's default, with a relative URL made absolute on the site's origin and
   * an absolute one kept (left out without an origin). That address must be reachable by the public, or a proxy must
   * send `/api/query/v1/assets` to the CMS.
   */
  image?: AroniaHeadImage | null;
  /**
   * The Open Graph tags: `og:title`, `og:description`, `og:type`, `og:url`, `og:site_name`, the share image's
   * `og:image`, its alt text and size, and `twitter:card`. Empty or null values are left out.
   */
  openGraph?: MetaTag[];
  /** The page's structured data (docs/spec/07-frontend.md#structured-data). */
  jsonLd?: JsonLdGraph | null;
}

/**
 * The page head for a resolved page (docs/spec/07-frontend.md#seo-and-i18n-helpers): the title and description, the
 * canonical URL, and `hreflang` alternates for every locale the page has a path in, absolute on the site's origin
 * (`site`, from `cms.site()`) or an explicit `baseUrl`. Pages in preview, and every page of a site that isn't
 * indexable (by default every environment but production) or couldn't be read (`site: null`), are `noindex`.
 * With an absolute URL the page gets its structured data too, one JSON-LD graph.
 * The head carries no stega marks (docs/spec/07-frontend.md#stega).
 */
export function seoHead(
  page: ResolvedEntry<AnyEntry>,
  options: {
    title?: string | null;
    description?: string | null;
    baseUrl?: string;
    /**
     * The canonical URL in place of the page's own: a path with its query, or a query alone after the page's own path
     * (`?after=…` on a paged list), made absolute on the site's origin (docs/spec/07-frontend.md#the-canonical-url-of-a-paged-list).
     * The structured data follows it, the alternates don't. Null or empty: the page's own.
     */
    canonical?: string | null | undefined;
    /**
     * The site (`cms.site()`): absolute URLs from its origin, and `noindex` when it isn't indexable. `null` (the site
     * couldn't be read) is `noindex` too: a page is indexable only when the site says so, or when no site is passed.
     */
    site?: (SiteOrigin & { readonly indexable?: boolean }) | null;
    xDefault?: string;
    noIndex?: boolean;
    /**
     * The page's share image (`shareImageOf(asset, preset)`): `og:image` and its alt text and size, and `twitter:card`.
     * A relative URL is made absolute on the site's origin and an absolute one is kept, and that address must be
     * reachable by the public (or a proxy must send `/api/query/v1/assets` to the CMS).
     */
    image?: ShareImage | null;
    /**
     * The site's share image, used when the page has none (`image`): `og:image` and its alt text and size, and
     * `twitter:card`. Same URL rules as `image`.
     */
    defaultImage?: ShareImage | null;
    /**
     * The Open Graph type, `og:type`: `website` by default; an empty string leaves it out. `article` for a post, say.
     */
    type?: string | null;
    /**
     * The title link previews show (`og:title`), when it differs from the document's title: a title without the site's
     * name, say. Default: the title.
     */
    shareTitle?: string | null;
    /** The site's name, for `og:site_name` and the structured data's `WebSite` (docs/spec/07-frontend.md#structured-data). */
    siteName?: string | null;
    /** Who publishes the site: the structured data's `Organization` (or `Person`). Relative string `url`, `logo` and `image` values are made absolute on the page's origin. */
    organization?: JsonLdInput | null;
    /** What the page is about, for the structured data (`pageHead` gives the template's); `false` writes none at all. */
    jsonLd?: JsonLdPieces | false;
    /** What the page's component views add, after the template's nodes in the order they render (`pageHead` gives the template's). */
    componentJsonLd?: JsonLdPieces;
  } = {},
): AroniaHead {
  const baseOptions: BaseOptions = {
    ...(options.baseUrl !== undefined ? { baseUrl: options.baseUrl } : {}),
    ...(options.site ? { site: options.site } : {}),
  };
  const noIndex = (options.noIndex ?? false) || options.site === null || options.site?.indexable === false;
  const title = stegaClean(options.title ?? page.entry.sys.title);
  const description = stegaClean(options.description ?? null);
  const origin = options.baseUrl ?? (options.site ? (siteOrigin(options.site, page.entry.locale) ?? undefined) : undefined);
  const ownImage = options.image ? stegaClean(options.image) : null;
  const defaultImage = options.defaultImage ? stegaClean(options.defaultImage) : null;
  const image: AroniaHeadImage | null = headShareImage(ownImage, defaultImage, origin);
  const canonical = canonicalUrl(page, { ...baseOptions, canonical: options.canonical });
  const shareTitle = stegaClean(options.shareTitle ?? null);
  return {
    title,
    description,
    noIndex,
    canonical,
    alternates: alternateLinks(page.entry, { ...baseOptions, ...(options.xDefault !== undefined ? { xDefault: options.xDefault } : {}) }),
    ...(image ? { image } : {}),
    openGraph: openGraph({
      title,
      description,
      type: options.type,
      url: canonical,
      siteName: options.siteName,
      shareTitle,
      image: ownImage,
      defaultImage,
      origin,
    }),
    jsonLd: options.jsonLd === false ? null : jsonLd(page, {
      ...baseOptions,
      canonical: options.canonical,
      title,
      description,
      ...(options.siteName !== undefined ? { siteName: options.siteName } : {}),
      ...(options.organization !== undefined ? { organization: options.organization } : {}),
      ...(options.jsonLd ? { pieces: options.jsonLd } : {}),
      ...(options.componentJsonLd ? { componentPieces: [options.componentJsonLd] } : {}),
    }),
  };
}
