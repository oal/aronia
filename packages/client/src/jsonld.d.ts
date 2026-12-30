import { type CanonicalOptions } from "./seo.js";
import type { AnyEntry, ResolvedEntry } from "./types.js";
/** A node of the graph, as it is written: a schema.org type, an id others refer to, and its properties. */
export interface JsonLdNode {
    "@type": string | readonly string[];
    "@id"?: string;
    [property: string]: unknown;
}
/**
 * A node a site writes: an object literal with a `@type`, or a value of a type from a schema.org typings package
 * (`schema-dts`). Values may be null, undefined or empty: they are left out, as is an object that is left with nothing
 * but its `@type`, so optional fields need no conditions.
 */
export type JsonLdInput = JsonLdNode | {
    readonly "@type": string | readonly string[];
    readonly "@id"?: string;
};
/** What goes in `<script type="application/ld+json">`. */
export interface JsonLdGraph {
    "@context": "https://schema.org";
    "@graph": JsonLdNode[];
}
/** The ids of the nodes every graph may hold, to refer to them: `{ publisher: { "@id": ids.organization } }`. */
export interface JsonLdIds {
    page: string;
    website: string;
    organization: string;
    breadcrumbs: string;
}
/** What a template's `jsonLd` gets beside its entry. */
export interface JsonLdContext {
    /** The page's absolute canonical URL. */
    url: string;
    ids: JsonLdIds;
    /** A path made absolute on the page's origin (an image's `url`); an absolute URL as it is, and null for none. */
    absolute(path: string | null | undefined): string | null;
}
/** The nodes a page adds to its graph, the one it is about first. */
export type JsonLdPieces = (context: JsonLdContext) => JsonLdInput | readonly (JsonLdInput | null | undefined)[] | null | undefined;
export interface JsonLdOptions extends CanonicalOptions {
    /** The page's title (default: the entry's). */
    title?: string | null;
    description?: string | null;
    /** The site's name, as search results may show it. */
    siteName?: string | null;
    /** Who publishes the site: an `Organization` (or a `Person`). It is the site's `publisher`. */
    organization?: JsonLdInput | null;
    /** What the page is about. */
    pieces?: JsonLdPieces;
}
/**
 * A page's structured data: a graph of the site (`WebSite`), who publishes it, the page (`WebPage`), its breadcrumbs and
 * the template's own nodes, joined by `@id`. The first of the template's nodes is what the page is about
 * (`mainEntityOfPage`). A node with the `@id` of another is merged into it, its properties winning, so a template can make
 * the page a `ContactPage`. Null when the page has no absolute URL (the site has no origin here, and no `baseUrl`).
 */
export declare function jsonLd(page: ResolvedEntry<AnyEntry>, options?: JsonLdOptions): JsonLdGraph | null;
/**
 * The graph as the text of a `<script type="application/ld+json">`: JSON in which nothing can end the script element or
 * start a comment in it, whatever the content says. Write it unescaped (`set:html`, `dangerouslySetInnerHTML`).
 */
export declare function jsonLdText(graph: JsonLdGraph): string;
