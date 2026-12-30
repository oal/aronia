// Structured data (docs/spec/07-frontend.md#structured-data): one schema.org graph per page, as JSON-LD. The parts every
// page has come from what the Query API returned (the route, the breadcrumbs, the site); what a page is about comes from
// its template. The cases in tests/fixtures/jsonld/cases.json say what the graph is, for every front end.
import { withoutMarks } from "./marks.js";
import { absolute, baseFor, canonicalUrl } from "./seo.js";
function isObject(value) {
    return typeof value === "object" && value !== null && !Array.isArray(value);
}
/** A value without stega marks and without what is empty; undefined when nothing is left of it. */
function compact(value) {
    if (value === null || value === undefined)
        return undefined;
    if (typeof value === "string") {
        const clean = withoutMarks(value);
        return clean.trim() === "" ? undefined : clean;
    }
    if (value instanceof Date)
        return value.toISOString();
    if (Array.isArray(value)) {
        const items = value.map(compact).filter((item) => item !== undefined);
        return items.length > 0 ? items : undefined;
    }
    if (!isObject(value))
        return typeof value === "number" && !Number.isFinite(value) ? undefined : value;
    const entries = Object.entries(value).flatMap(([key, item]) => {
        const kept = compact(item);
        return kept === undefined ? [] : [[key, kept]];
    });
    return entries.some(([key]) => key !== "@type") ? Object.fromEntries(entries) : undefined;
}
const typeName = (node) => {
    const type = typeof node["@type"] === "string" ? node["@type"] : (node["@type"]?.[0] ?? "thing");
    return type.toLowerCase();
};
/**
 * A page's structured data: a graph of the site (`WebSite`), who publishes it, the page (`WebPage`), its breadcrumbs and
 * the template's own nodes, joined by `@id`. The first of the template's nodes is what the page is about
 * (`mainEntityOfPage`). A node with the `@id` of another is merged into it, its properties winning, so a template can make
 * the page a `ContactPage`. Null when the page has no absolute URL (the site has no origin here, and no `baseUrl`).
 */
export function jsonLd(page, options = {}) {
    // The page's own URL says where the site is; one it gives in its place (`canonical`) may be on another host.
    const own = canonicalUrl(page, { ...options, canonical: null });
    const url = canonicalUrl(page, options);
    if (own === null || url === null || !/^https?:\/\//i.test(own))
        return null;
    const { entry } = page;
    const base = (options.baseUrl ?? new URL(own).origin).replace(/\/+$/, "");
    const ids = { page: url, website: `${base}/#website`, organization: `${base}/#organization`, breadcrumbs: `${url}#breadcrumbs` };
    // A crumb on a site with a host per locale may be in another locale than the page, on that locale's origin.
    const crumbs = page.breadcrumbs.flatMap(({ sys }) => sys.url && sys.title ? [{ name: sys.title, item: absolute(sys.url, baseFor(options, sys.locale ?? entry.locale) ?? base) }] : []);
    const title = options.title ?? entry.sys.title;
    const nodes = [];
    const add = (input, fallbackId) => {
        const node = compact(input);
        if (node === undefined || node["@type"] === undefined)
            return null;
        const { "@type": type, "@id": own, ...rest } = node;
        const id = own ?? fallbackId?.(node);
        const same = id === undefined ? undefined : nodes.find((other) => other["@id"] === id);
        if (same)
            return Object.assign(same, rest, { "@type": type });
        const added = { "@type": type, ...(id === undefined ? {} : { "@id": id }), ...rest };
        nodes.push(added);
        return added;
    };
    const organization = options.organization ? add({ url: `${base}/`, ...options.organization }, () => ids.organization) : null;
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
            itemListElement: [...crumbs, { name: title, item: url }]
                .filter((crumb) => crumb.name)
                .map((crumb, i) => ({ "@type": "ListItem", position: i + 1, ...crumb })),
        });
    }
    // The organization's own id, when the site gave it one, is the one templates refer to.
    const given = options.pieces?.({ url, ids: { ...ids, organization: organization?.["@id"] ?? ids.organization }, absolute: (path) => (path ? absolute(withoutMarks(path), base) : null) });
    const pieces = (Array.isArray(given) ? given : [given]);
    const automatic = new Set(nodes);
    let main = false;
    for (const piece of pieces) {
        const node = add(piece, (named) => {
            const id = `${url}#${typeName(named)}`;
            let unique = id;
            for (let n = 2; nodes.some((other) => other["@id"] === unique); n++)
                unique = `${id}-${n}`;
            return unique;
        });
        // The first node that isn't a change to one of the page's own is what the page is about.
        if (node === null || main || automatic.has(node))
            continue;
        main = true;
        node["mainEntityOfPage"] ??= { "@id": ids.page };
    }
    return { "@context": "https://schema.org", "@graph": nodes };
}
/**
 * The graph as the text of a `<script type="application/ld+json">`: JSON in which nothing can end the script element or
 * start a comment in it, whatever the content says. Write it unescaped (`set:html`, `dangerouslySetInnerHTML`).
 */
export function jsonLdText(graph) {
    return JSON.stringify(graph).replace(/[<>&\u2028\u2029]/g, (c) => `\\u${c.charCodeAt(0).toString(16).padStart(4, "0")}`);
}
//# sourceMappingURL=jsonld.js.map