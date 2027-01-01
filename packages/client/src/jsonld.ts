// Structured data (docs/spec/07-frontend.md#structured-data): one schema.org graph per page, as JSON-LD. The parts every
// page has come from what the Query API returned (the route, the breadcrumbs, the site); what a page is about comes from
// its template. The cases in tests/fixtures/jsonld/cases.json say what the graph is, for every front end.

import { withoutMarks } from "./marks.js";
import { absolute, baseFor, canonicalUrl, type CanonicalOptions } from "./seo.js";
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
export type JsonLdInput = JsonLdNode | { readonly "@type": string | readonly string[]; readonly "@id"?: string };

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

/** What a template's or a component view's `jsonLd` gets beside its entry. */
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
  /** The page's title (default: the entry's). The breadcrumb list always ends with the entry's title. */
  title?: string | null;
  description?: string | null;
  /** The site's name, as search results may show it, and the root breadcrumb's when set. */
  siteName?: string | null;
  /**
   * Who publishes the site: an `Organization` (or a `Person`). It is the site's `publisher`. Relative string `url`,
   * `logo` and `image` values are made absolute on the page's origin; the object given is not changed.
   */
  organization?: JsonLdInput | null;
  /** What the page is about: the nodes its template adds, the main one first. */
  pieces?: JsonLdPieces;
  /** What the page's component views add, after the template's nodes in the order they render. None of them is what the page is about. */
  componentPieces?: readonly JsonLdPieces[];
}

function isObject(value: unknown): value is Record<string, unknown> {
  return typeof value === "object" && value !== null && !Array.isArray(value);
}

/** A value without stega marks and without what is empty; undefined when nothing is left of it. */
function compact(value: unknown): unknown {
  if (value === null || value === undefined) return undefined;
  if (typeof value === "string") {
    const clean = withoutMarks(value);
    return clean.trim() === "" ? undefined : clean;
  }
  if (value instanceof Date) return value.toISOString();
  if (Array.isArray(value)) {
    const items = value.map(compact).filter((item) => item !== undefined);
    return items.length > 0 ? items : undefined;
  }
  if (!isObject(value)) return typeof value === "number" && !Number.isFinite(value) ? undefined : value;
  const entries = Object.entries(value).flatMap(([key, item]) => {
    const kept = compact(item);
    return kept === undefined ? [] : [[key, kept] as const];
  });
  return entries.some(([key]) => key !== "@type") ? Object.fromEntries(entries) : undefined;
}

/**
 * The organization with its string `url`, `logo` and `image` made absolute on the origin. Empty and whitespace-only
 * strings are left as they are, for `compact` to drop; any other value is left as it is too. The object given is not
 * changed.
 */
function absoluteOrganization(organization: JsonLdInput, base: string): JsonLdInput {
  const normalized: Record<string, unknown> = { ...organization };
  for (const property of ["url", "logo", "image"] as const) {
    const value = normalized[property];
    if (typeof value !== "string") continue;
    const clean = withoutMarks(value);
    if (clean.trim() !== "") normalized[property] = absolute(clean, base);
  }
  return normalized as JsonLdInput;
}

const typeName = (node: JsonLdNode): string => {
  const type = typeof node["@type"] === "string" ? node["@type"] : (node["@type"]?.[0] ?? "thing");
  return type.toLowerCase();
};

/**
 * A page's structured data: a graph of the site (`WebSite`), who publishes it, the page (`WebPage`), its breadcrumbs, the
 * template's own nodes and the component views', joined by `@id`. The first of the template's nodes is what the page is
 * about (`mainEntityOfPage`); a component view's nodes come after the template's and never become the main entity. A node
 * with the `@id` of another is merged into it, its properties winning, so a template can make the page a `ContactPage`.
 * Null when the page has no absolute URL (the site has no origin here, and no `baseUrl`).
 */
export function jsonLd(page: ResolvedEntry<AnyEntry>, options: JsonLdOptions = {}): JsonLdGraph | null {
  // The page's own URL says where the site is; one it gives in its place (`canonical`) may be on another host.
  const own = canonicalUrl(page, { ...options, canonical: null });
  const url = canonicalUrl(page, options);
  if (own === null || url === null || !/^https?:\/\//i.test(own)) return null;
  const { entry } = page;
  const base = (options.baseUrl ?? new URL(own).origin).replace(/\/+$/, "");
  const ids: JsonLdIds = { page: url, website: `${base}/#website`, organization: `${base}/#organization`, breadcrumbs: `${url}#breadcrumbs` };
  // A crumb on a site with a host per locale may be in another locale than the page, on that locale's origin.
  const crumbs = page.breadcrumbs.flatMap(({ sys }) =>
    sys.url && sys.title ? [{ name: sys.title, item: absolute(sys.url, baseFor(options, sys.locale ?? entry.locale) ?? base) }] : [],
  );
  const rootName = options.siteName;
  if (crumbs.length > 0 && rootName && rootName.trim() !== "") {
    crumbs[0] = { ...crumbs[0]!, name: rootName };
  }
  const title = options.title ?? entry.sys.title;

  const nodes: JsonLdNode[] = [];
  const add = (input: unknown, fallbackId?: (node: JsonLdNode) => string): JsonLdNode | null => {
    const node = compact(input) as JsonLdNode | undefined;
    if (node === undefined || node["@type"] === undefined) return null;
    const { "@type": type, "@id": own, ...rest } = node;
    const id = own ?? fallbackId?.(node);
    const same = id === undefined ? undefined : nodes.find((other) => other["@id"] === id);
    if (same) return Object.assign(same, rest, { "@type": type });
    const added: JsonLdNode = { "@type": type, ...(id === undefined ? {} : { "@id": id }), ...rest };
    nodes.push(added);
    return added;
  };

  const organization = options.organization ? add({ url: `${base}/`, ...absoluteOrganization(options.organization, base) }, () => ids.organization) : null;
  add({
    "@type": "WebSite",
    "@id": ids.website,
    url: `${base}/`,
    name: options.siteName,
    publisher: organization && { "@id": organization["@id"] },
  });
  add({
    "@type": "WebPage",
    "@id": ids.page,
    url,
    name: title,
    description: options.description,
    inLanguage: entry.locale,
    datePublished: entry.sys.firstPublishedAt,
    dateModified: entry.sys.publishedAt,
    isPartOf: { "@id": ids.website },
    breadcrumb: crumbs.length > 0 ? { "@id": ids.breadcrumbs } : null,
  });
  if (crumbs.length > 0) {
    add({
      "@type": "BreadcrumbList",
      "@id": ids.breadcrumbs,
      itemListElement: [...crumbs, { name: entry.sys.title, item: url }]
        .filter((crumb) => crumb.name)
        .map((crumb, i) => ({ "@type": "ListItem", position: i + 1, ...crumb })),
    });
  }

  // The organization's own id, when the site gave it one, is the one templates refer to.
  const context: JsonLdContext = { url, ids: { ...ids, organization: organization?.["@id"] ?? ids.organization }, absolute: (path) => (path ? absolute(withoutMarks(path), base) : null) };
  const fallbackId = (named: JsonLdNode): string => {
    const id = `${url}#${typeName(named)}`;
    let unique = id;
    for (let n = 2; nodes.some((other) => other["@id"] === unique); n++) unique = `${id}-${n}`;
    return unique;
  };
  const piecesOf = (given: JsonLdInput | readonly (JsonLdInput | null | undefined)[] | null | undefined) =>
    (Array.isArray(given) ? given : [given]) as readonly (JsonLdInput | null | undefined)[];
  const given = options.pieces?.(context);
  const automatic = new Set(nodes);
  let main = false;
  for (const piece of piecesOf(given)) {
    const node = add(piece, fallbackId);
    // The first node that isn't a change to one of the page's own is what the page is about.
    if (node === null || main || automatic.has(node)) continue;
    main = true;
    node["mainEntityOfPage"] ??= { "@id": ids.page };
  }
  // Component views' nodes follow the template's in render order, and are never what the page is about.
  for (const component of options.componentPieces ?? []) {
    for (const piece of piecesOf(component(context))) {
      add(piece, fallbackId);
    }
  }
  return { "@context": "https://schema.org", "@graph": nodes };
}

/**
 * The graph as the text of a `<script type="application/ld+json">`: JSON in which nothing can end the script element or
 * start a comment in it, whatever the content says. Write it unescaped (`set:html`, `dangerouslySetInnerHTML`).
 */
export function jsonLdText(graph: JsonLdGraph): string {
  return JSON.stringify(graph).replace(/[<>&\u2028\u2029]/g, (c) => `\\u${c.charCodeAt(0).toString(16).padStart(4, "0")}`);
}
