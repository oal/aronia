import { createContext, useContext, type ComponentType, type ReactNode } from "react";
import type { AnyEntry, EntryOf, JsonLdContext, JsonLdPieces, PageEntry, ResolvedEntry, SchemaShape, ShareImage } from "@aronia-cms/client";
import { stegaClean } from "@aronia-cms/preview";

/** What a template gets: the typed entry, and the resolved page around it (route, breadcrumbs). */
export interface TemplateProps<S extends SchemaShape, K extends S["pageTypes"]> {
  entry: EntryOf<S, K>;
  page: ResolvedEntry<EntryOf<S, S["pageTypes"]>>;
}

/** Page-head data a template derives from its entry. The title comes from `sys.title` unless it gives one. */
export interface TemplateHead {
  title?: string;
  description?: string | null;
  /** Ask search engines not to index the page. A page in preview, or of a site that isn't indexable, is `noindex` anyway. */
  noIndex?: boolean;
  /** A canonical URL in place of the page's own (a paged list's), as `seoHead` takes it. */
  canonical?: string | null;
  /** The Open Graph type, `og:type`: `website` by default, `article` for a post, say. */
  type?: string;
  /** The title link previews show (`og:title`), when it differs from the document's title. */
  shareTitle?: string | null;
  /** The image a link to the page shows (`shareImageOf(asset, preset)`): `og:image` with its alt text and size, and a large Twitter card. */
  image?: ShareImage | null;
}

/** A template: a component, optionally with functions for its entry type: `head`, `jsonLd` for what the page is about (its structured data), and `componentJsonLd` for what its component views add. */
export type Template<S extends SchemaShape, K extends S["pageTypes"]> = ComponentType<TemplateProps<S, K>> & {
  head?: (entry: EntryOf<S, K>) => TemplateHead;
  jsonLd?: (entry: EntryOf<S, K>, context: JsonLdContext) => ReturnType<JsonLdPieces>;
  componentJsonLd?: (entry: EntryOf<S, K>, context: JsonLdContext) => ReturnType<JsonLdPieces>;
};

/** One template per page type: a page type without one is a type error, unless the registry has a `fallback`. */
export type Templates<S extends SchemaShape> =
  | { [K in S["pageTypes"]]: Template<S, K> }
  | ({ [K in S["pageTypes"]]?: Template<S, K> } & { fallback: Template<S, S["pageTypes"]> });

/**
 * Declares the template registry, keyed on the entry's `type` (docs/spec/07-frontend.md#routing-one-catch-all-route):
 * `defineTemplates<Schema>()({ article: ArticlePage, … })`.
 */
export function defineTemplates<S extends SchemaShape>() {
  return <T extends Templates<S>>(templates: T): T => templates;
}

// The registry is keyed on `type`, so the entry and its template always match. TypeScript can't correlate the two
// through the union, hence this one cast.
function templateFor<S extends SchemaShape>(templates: Templates<S>, type: string): Template<S, S["pageTypes"]> {
  const registry = templates as Record<string, Template<S, S["pageTypes"]> | undefined>;
  const template = (Object.hasOwn(registry, type) ? registry[type] : undefined) ?? registry["fallback"];
  if (!template) throw new Error(`There is no template for the page type '${type}'.`);
  return template;
}

const PageContext = createContext<ResolvedEntry<AnyEntry> | null>(null);

/** Provides the page to `usePage` for a template and the component views under it. `PageTemplate` does this itself. */
export function PageProvider<E extends AnyEntry>({ page, children }: { page: ResolvedEntry<E> | null; children?: ReactNode }): ReactNode {
  return <PageContext.Provider value={page}>{children}</PageContext.Provider>;
}

/**
 * The page being rendered: its entry, route and breadcrumbs; null outside `PageTemplate` (or a `PageProvider`). In
 * preview the entry's text carries stega marks like any other: its `id`, `type` and `locale` are safe to compare, but a
 * text value needs `stegaClean` before comparing, cutting or using it as a key.
 */
export function usePage<S extends SchemaShape = SchemaShape>(): ResolvedEntry<PageEntry<S>> | null {
  return useContext(PageContext) as unknown as ResolvedEntry<PageEntry<S>> | null;
}

/** Renders the template for the page's entry type, providing the page to `usePage` and the component views under it. */
export function PageTemplate<S extends SchemaShape>({ templates, page }: { templates: Templates<S>; page: ResolvedEntry<EntryOf<S, S["pageTypes"]>> }): ReactNode {
  const Template = templateFor(templates, page.entry.type);
  return (
    <PageProvider page={page}>
      <Template entry={page.entry} page={page} />
    </PageProvider>
  );
}

/** What `pageHead` returns, for `seoHead`: `seoHead(page, { ...pageHead(templates, page), site })`. */
export interface PageHead {
  title: string | null;
  description: string | null;
  noIndex?: boolean;
  canonical?: string | null;
  type?: string;
  shareTitle?: string | null;
  image?: ShareImage | null;
  /** The template's `jsonLd` for this page, when it has one. */
  jsonLd?: JsonLdPieces;
  /** The template's `componentJsonLd` for this page, when it has one: what its component views add after the template's nodes. */
  componentJsonLd?: JsonLdPieces;
}

/**
 * The page's head data: the template's `head`, over the entry's title, and its `jsonLd`. Works for every page type. The
 * title and description go outside the body, so they carry no stega marks (docs/spec/07-frontend.md#stega).
 */
export function pageHead<S extends SchemaShape>(templates: Templates<S>, page: ResolvedEntry<EntryOf<S, S["pageTypes"]>>): PageHead {
  const template = templateFor(templates, page.entry.type);
  const own = template.head?.(page.entry) ?? {};
  return {
    ...stegaClean({
      title: own.title ?? page.entry.sys.title,
      description: own.description ?? null,
      ...(own.noIndex !== undefined ? { noIndex: own.noIndex } : {}),
      ...(own.canonical !== undefined ? { canonical: own.canonical } : {}),
      ...(own.type !== undefined ? { type: own.type } : {}),
      ...(own.shareTitle !== undefined ? { shareTitle: own.shareTitle } : {}),
      ...(own.image !== undefined ? { image: own.image } : {}),
    }),
    ...(template.jsonLd ? { jsonLd: (context: JsonLdContext) => template.jsonLd!(page.entry, context) } : {}),
    ...(template.componentJsonLd ? { componentJsonLd: (context: JsonLdContext) => template.componentJsonLd!(page.entry, context) } : {}),
  };
}
