import type { JsonLdContext, JsonLdPieces, LocaleOf, PageKeyOf, ResolvedEntry, SchemaShape, Selected, ShareImage } from "@aronia-cms/client";
import { stegaClean } from "@aronia-cms/preview";

/** What a template gets: the typed entry, and the resolved page around it (route, breadcrumbs). */
export interface TemplateProps<S extends SchemaShape, K extends S["pageTypes"], X = undefined> {
  /** The entry as the page's `select` returns it (`X`, what `resolvePage` was given; the whole entry without one). */
  entry: Selected<S, K, X>;
  page: ResolvedEntry<Selected<S, PageKeyOf<S>, X, LocaleOf<S>>, LocaleOf<S>>;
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

/**
 * A template: an Astro component (what importing a `.astro` file gives) for one page type, and optionally the head data
 * for its entries (`head`), which `pageHead` reads.
 */
export interface Template<S extends SchemaShape, K extends S["pageTypes"], X = undefined> {
  component: (props: TemplateProps<S, K, X>) => unknown;
  head?: (entry: Selected<S, K, X>) => TemplateHead;
  /** What the page is about, for its structured data (docs/spec/07-frontend.md#structured-data). */
  jsonLd?: (entry: Selected<S, K, X>, context: JsonLdContext) => ReturnType<JsonLdPieces>;
  /** What the page's component views add to its structured data, after the template's nodes. */
  componentJsonLd?: (entry: Selected<S, K, X>, context: JsonLdContext) => ReturnType<JsonLdPieces>;
}

/** One template per page type: a page type without one is a type error, unless the registry has a `fallback`. */
export type Templates<S extends SchemaShape, X = undefined> =
  | { [K in S["pageTypes"]]: Template<S, K, X> }
  | ({ [K in S["pageTypes"]]?: Template<S, K, X> } & { fallback: Template<S, S["pageTypes"], X> });

/**
 * Declares the template registry, keyed on the entry's `type`:
 * `defineTemplates<Schema>()({ article: { component: ArticlePage, head: (entry) => ({ description: entry.fields.summary }) } })`.
 * A page type added to the C# model is a type error here until it has a template. With the page's `select` as `X`
 * (`defineTemplates<Schema, typeof pageSelect>()`, the select `resolvePage` gets), each template's entry is typed as
 * that select returns it.
 */
export function defineTemplates<S extends SchemaShape, X = undefined>() {
  return <T extends Templates<S, X>>(templates: T): T => templates;
}

// The registry is keyed on `type`, so the entry and its template always match. TypeScript can't correlate the two
// through the union, hence this one cast.
/** The template for a page type (the registry's `fallback` when it has none of its own). */
export function templateFor<S extends SchemaShape, X = undefined>(templates: Templates<S, X>, type: string): Template<S, S["pageTypes"], X> {
  const registry = templates as Record<string, Template<S, S["pageTypes"], X> | undefined>;
  const template = (Object.hasOwn(registry, type) ? registry[type] : undefined) ?? registry["fallback"];
  if (!template) throw new Error(`There is no template for the page type '${type}'.`);
  return template;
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
export function pageHead<S extends SchemaShape, X = undefined>(
  templates: Templates<S, X>,
  page: ResolvedEntry<Selected<S, PageKeyOf<S>, X, LocaleOf<S>>, LocaleOf<S>>,
): PageHead {
  const template = templateFor(templates, page.entry.type);
  const entry = page.entry as Selected<S, S["pageTypes"], X>;
  const own = template.head?.(entry) ?? {};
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
    ...(template.jsonLd ? { jsonLd: (context: JsonLdContext) => template.jsonLd!(entry, context) } : {}),
    ...(template.componentJsonLd ? { componentJsonLd: (context: JsonLdContext) => template.componentJsonLd!(entry, context) } : {}),
  };
}
