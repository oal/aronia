// The client-safe half of the adapter: what routes and components import. Server-only code (reading the preview
// cookie, response headers, the revalidate endpoint, the page cache) is in "@aronia-cms/tanstack-start/server".

import { useRouter, useRouterState, type AnyRouter } from "@tanstack/react-router";
import { useCallback, useEffect, useRef, type ReactNode } from "react";
import { alternateLinks, canonicalUrl, jsonLd, openGraph, siteOrigin, type AnyEntry, type BaseOptions, type JsonLdGraph, type JsonLdInput, type JsonLdPieces, type ResolvedEntry, type ShareImage, type SiteOrigin } from "@aronia-cms/client";
import { countMissing, countView } from "@aronia-cms/client/statistics";
import { PreviewBridge, PreviewProvider, usePreview } from "@aronia-cms/react";
import { stegaClean, type PreviewSession } from "@aronia-cms/preview";

export { Form } from "@aronia-cms/forms/react";
export type { FormContext, FormInputComponentProps, FormInputComponents, FormProps } from "@aronia-cms/forms/react";
export type { FormEntry, FormField, FormInput, FormMessages, FormState } from "@aronia-cms/forms";
export { ComponentItem, ComponentList, componentJsonLd, defineComponentView, defineRichTextComponentView, defineTemplates, FieldHint, Image, PageProvider, PageTemplate, pageHead, PreviewProvider, RichText, richTextComponentJsonLd, stegaClean, stegaDecode, stegaEncode, stegaSplit, useEditable, usePage, usePreview } from "@aronia-cms/react";
export type { ComponentItemProps, ComponentJsonLd, ComponentJsonLdRegistry, ComponentListProps, ComponentView, ComponentViewExtras, ComponentViewProps, ComponentViewPropsOption, ComponentViews, Edit, Editable, FieldHintProps, ImageProps, RichTextComponent, RichTextComponentJsonLd, RichTextComponentProps, RichTextComponents, RichTextProps, PageHead, StegaSegment, Template, TemplateHead, TemplateProps, Templates } from "@aronia-cms/react";
export { routerNonce } from "./nonce.js";
export type { PreviewSession } from "@aronia-cms/preview";

/**
 * Preview for a TanStack Start page: provides the session to `useEditable`/`usePreview` and, in preview, mounts the
 * badge, the editing overlay and the bridge, which re-runs the loaders (`router.invalidate()`) when a draft in the
 * stack changes, so the server renders the new draft. A loader that fails then (the CMS restarted meanwhile) is run
 * again later: the route's error page has no bridge that would.
 */
export function AroniaPreview({ session, children }: { session: PreviewSession | null; children?: ReactNode }): ReactNode {
  const router = useRouter();
  const refresh = useCallback(() => refreshPage(router), [router]);
  return (
    <PreviewProvider session={session}>
      {session && <PreviewBridge refresh={refresh} />}
      {children}
    </PreviewProvider>
  );
}

/** The last refresh of each router: a newer one takes over from one that is waiting to try again. */
const refreshes = new WeakMap<AnyRouter, object>();

async function refreshPage(router: AnyRouter): Promise<void> {
  const mine = {};
  refreshes.set(router, mine);
  const { href } = router.state.location;
  for (let delay = 2000; ; delay = Math.min(delay * 2, 30_000)) {
    // `sync` waits for the loaders of a page that is showing, which otherwise run on after this.
    await router.invalidate({ sync: true });
    if (!router.state.matches.some((match) => match.status === "error")) return;
    await new Promise((resolve) => setTimeout(resolve, delay));
    if (refreshes.get(router) !== mine || router.state.location.href !== href) return;
  }
}

/** A page's structured data as TanStack Router's `script:ld+json` takes it (the router writes and escapes the script). */
export type AroniaJsonLd = JsonLdGraph & Record<string, any>;

export type AroniaStatisticsProps =
  | {
      /** The page `loadPage` returned: its entry and locale are what is counted. */
      page: { entry: { id: string; locale: string } };
      /** The preview session: nothing is counted in a preview. */
      preview?: PreviewSession | null;
      missing?: never;
    }
  | {
      /** On the not-found page: the address is missing. */
      missing: true;
      page?: never;
      preview?: PreviewSession | null;
    };

/**
 * Counts the page for the statistics module (docs/spec/07-frontend.md#statistics): a view of the page's entry, also after
 * navigation in the browser, or (`missing`, in the not-found component) that the address leads nowhere. It renders
 * nothing, and a site without the module's token counts nothing.
 */
export function AroniaStatistics({ page, preview = null, missing }: AroniaStatisticsProps): null {
  // The address once the router has arrived there: on the way, the page shown is still the one before.
  const address = useRouterState({ select: ({ location, resolvedLocation }) => (resolvedLocation?.pathname === location.pathname ? location.pathname : null) });
  // A path gone for good (410) renders the not-found page too, but it isn't a missing address to fix.
  const gone = useRouterState({
    select: (state) => {
      const match = [...state.matches].reverse().find((m) => m.status === "notFound");
      const error = match?.error as { data?: { gone?: boolean } } | undefined;
      return error?.data?.gone === true;
    },
  });
  const inPreview = usePreview() !== null || preview !== null;
  const entry = page?.entry.id;
  const locale = page?.entry.locale;
  const counted = useRef<string | null>(null);
  useEffect(() => {
    if (address === null || inPreview || (missing && gone)) return;
    const key = `${missing === true} ${entry} ${locale} ${address}`;
    if (counted.current === key) return;
    counted.current = key;
    if (missing) countMissing();
    else if (entry !== undefined && locale !== undefined) countView({ entry, locale });
  }, [address, inPreview, missing, entry, locale, gone]);
  return null;
}

/** What `seoHead` returns: TanStack Router's `head()` shape. */
export interface AroniaHead {
  // The router types `meta` as <meta> attributes: `title` lets the structured data's entry through as one.
  meta: ({ title: string } | { name: string; content: string } | { property: string; content: string } | { "script:ld+json": AroniaJsonLd; title?: never })[];
  links: { rel: string; href: string; hrefLang?: string }[];
}

/**
 * The page head for a resolved page (docs/spec/07-frontend.md#seo-and-i18n-helpers): the title and description, the
 * canonical URL, `hreflang` alternates for every locale the page has a path in (absolute on the site's origin, `site`,
 * from `cms.site()`, or an explicit `baseUrl`), the Open Graph tags and the structured data. Pages in preview, and
 * every page of a site that isn't indexable (by default every environment but production) or couldn't be read
 * (`site: null`), are `noindex`. With an absolute URL the page gets its structured data too, one JSON-LD graph.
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
    /** The Open Graph type, `og:type`: `website` by default; an empty string leaves it out. `article` for a post, say. */
    type?: string | null;
    /** The title link previews show (`og:title`), when it differs from the document's title. Default: the title. */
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
  const meta: AroniaHead["meta"] = [];
  const title = stegaClean(options.title ?? page.entry.sys.title);
  const description = stegaClean(options.description);
  if (title) meta.push({ title });
  if (description) meta.push({ name: "description", content: description });
  if ((options.noIndex ?? false) || options.site === null || options.site?.indexable === false) meta.push({ name: "robots", content: "noindex" });
  const origin = options.baseUrl ?? (options.site ? (siteOrigin(options.site, page.entry.locale) ?? undefined) : undefined);
  const ownImage = options.image ? stegaClean(options.image) : null;
  const defaultImage = options.defaultImage ? stegaClean(options.defaultImage) : null;
  const links: AroniaHead["links"] = [];
  const baseOptions: BaseOptions = {
    ...(options.baseUrl !== undefined ? { baseUrl: options.baseUrl } : {}),
    ...(options.site ? { site: options.site } : {}),
  };
  const canonical = canonicalUrl(page, { ...baseOptions, canonical: options.canonical });
  for (const tag of openGraph({
    title,
    description: description ?? null,
    type: options.type,
    url: canonical,
    siteName: options.siteName,
    shareTitle: stegaClean(options.shareTitle ?? null),
    image: ownImage,
    defaultImage,
    origin,
  })) {
    meta.push(tag);
  }
  if (canonical) links.push({ rel: "canonical", href: canonical });
  for (const alternate of alternateLinks(page.entry, { ...baseOptions, ...(options.xDefault !== undefined ? { xDefault: options.xDefault } : {}) })) {
    links.push({ rel: "alternate", hrefLang: alternate.hreflang, href: alternate.href });
  }
  const graph = options.jsonLd === false ? null : jsonLd(page, {
    ...baseOptions,
    canonical: options.canonical,
    title,
    description: description ?? null,
    ...(options.siteName !== undefined ? { siteName: options.siteName } : {}),
    ...(options.organization !== undefined ? { organization: options.organization } : {}),
    ...(options.jsonLd ? { pieces: options.jsonLd } : {}),
    ...(options.componentJsonLd ? { componentPieces: [options.componentJsonLd] } : {}),
  });
  if (graph) meta.push({ "script:ld+json": graph });
  return { meta, links };
}
