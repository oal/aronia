// The client-safe half of the adapter: what routes and components import. Server-only code (reading the preview
// cookie, response headers, the revalidate endpoint, the page cache) is in "@aronia-cms/tanstack-start/server".

import { useRouter } from "@tanstack/react-router";
import { useCallback, type ReactNode } from "react";
import { alternateLinks, canonicalUrl, type AnyEntry, type BaseOptions, type ResolvedEntry, type SiteOrigin } from "@aronia-cms/client";
import { PreviewBridge, PreviewProvider } from "@aronia-cms/react";
import { stegaClean, type PreviewSession } from "@aronia-cms/preview";

export { defineTemplates, Image, PageTemplate, pageHead, PreviewProvider, RichText, stegaClean, stegaDecode, stegaEncode, stegaSplit, useEditable, usePreview } from "@aronia-cms/react";
export type { Editable, ImageProps, RichTextComponentProps, RichTextComponents, RichTextProps, StegaSegment, Template, TemplateHead, TemplateProps, Templates } from "@aronia-cms/react";
export type { PreviewSession } from "@aronia-cms/preview";

/**
 * Preview for a TanStack Start page: provides the session to `useEditable`/`usePreview` and, in preview, mounts the
 * badge, the editing overlay and the bridge, which re-runs the loaders (`router.invalidate()`) when a draft in the
 * stack changes, so the server renders the new draft.
 */
export function AroniaPreview({ session, children }: { session: PreviewSession | null; children?: ReactNode }): ReactNode {
  const router = useRouter();
  const refresh = useCallback(() => router.invalidate(), [router]);
  return (
    <PreviewProvider session={session}>
      {session && <PreviewBridge refresh={refresh} />}
      {children}
    </PreviewProvider>
  );
}

/** What `seoHead` returns: TanStack Router's `head()` shape. */
export interface AroniaHead {
  meta: ({ title: string } | { name: string; content: string })[];
  links: { rel: string; href: string; hrefLang?: string }[];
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
  const meta: AroniaHead["meta"] = [];
  const title = stegaClean(options.title ?? page.entry.sys.title);
  const description = stegaClean(options.description);
  if (title) meta.push({ title });
  if (description) meta.push({ name: "description", content: description });
  if ((options.noIndex ?? false) || options.site === null || options.site?.indexable === false) meta.push({ name: "robots", content: "noindex" });
  const links: AroniaHead["links"] = [];
  const baseOptions: BaseOptions = {
    ...(options.baseUrl !== undefined ? { baseUrl: options.baseUrl } : {}),
    ...(options.site ? { site: options.site } : {}),
  };
  const canonical = canonicalUrl(page, baseOptions);
  if (canonical) links.push({ rel: "canonical", href: canonical });
  for (const alternate of alternateLinks(page.entry, { ...baseOptions, ...(options.xDefault !== undefined ? { xDefault: options.xDefault } : {}) })) {
    links.push({ rel: "alternate", hrefLang: alternate.hreflang, href: alternate.href });
  }
  return { meta, links };
}
