// The address of a page in a preview (docs/spec/13-admin.md#preview): `/admin/preview?site=&layer=&path=&locale=` (the
// layer `shared` or a changeset's id). Links to it are out in the world: it leads to the page's entry on the stage, and an
// address without an entry shows there too. Holds no rule.

/** The search parameters, as the router keeps them. */
export interface PreviewSearch {
  site?: string;
  /** `shared`, or a changeset's id. */
  layer?: string;
  path?: string;
  locale?: string;
}

export function readPreviewSearch(search: Record<string, unknown>): PreviewSearch {
  const text = (key: string) => (typeof search[key] === "string" && (search[key] as string).length > 0 ? (search[key] as string) : undefined);
  const path = text("path");
  const out: PreviewSearch = {};
  const site = text("site");
  const layer = text("layer");
  const locale = text("locale");
  if (site) out.site = site;
  if (layer) out.layer = layer;
  if (path) out.path = path.startsWith("/") ? path : `/${path}`;
  if (locale) out.locale = locale;
  return out;
}

/** The layer a search names: null for the shared drafts (`shared`, or none), else the changeset's id. */
export function layerOf(search: PreviewSearch): string | null {
  return search.layer === undefined || search.layer === "shared" ? null : search.layer;
}

/** The search that opens a page of a site in a layer. */
export function previewSearch({ site, changeset, path, locale }: { site: string; changeset: string | null; path: string; locale: string | null }): PreviewSearch {
  return { site, layer: changeset ?? "shared", path, ...(locale ? { locale } : {}) };
}

/** The admin's base path (the router's). */
export const ADMIN_BASE = "/admin";

/** Where the admin is (a router location's `href`), as a path under the admin with its query: `/changesets/…?x=1`. */
export function hereInAdmin(href: string): string {
  const path = href.startsWith(ADMIN_BASE) ? href.slice(ADMIN_BASE.length) : href;
  return path.length === 0 ? "/" : path.startsWith("/") ? path : `/${path}`;
}
