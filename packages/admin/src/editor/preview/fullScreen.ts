// The full-screen preview's address (docs/spec/13-admin.md#full-screen-m22-a): `/admin/preview?site=&layer=&path=&locale=`
// (the layer `shared` or a changeset's id) is its whole state, so a reload, Back and a shared link land on the same page
// and layer; `from` is where Exit goes back to (the admin page it was opened from; Home without it). Holds no rule.

/** The full-screen preview's search parameters, as the router keeps them. */
export interface FullScreenSearch {
  site?: string;
  /** `shared`, or a changeset's id. */
  layer?: string;
  path?: string;
  locale?: string;
  /** The admin page it was opened from (a path under /admin, with its query), for Exit. */
  from?: string;
}

/** A path under the admin to come back to: an absolute path on this host, never another origin's (`//…`) or the preview's own. */
export function adminReturnPath(value: unknown): string | null {
  if (typeof value !== "string" || !value.startsWith("/") || value.startsWith("//") || value.includes("\\")) return null;
  if (value === "/preview" || value.startsWith("/preview?") || value.startsWith("/preview/")) return null;
  return value;
}

export function readFullScreenSearch(search: Record<string, unknown>): FullScreenSearch {
  const text = (key: string) => (typeof search[key] === "string" && (search[key] as string).length > 0 ? (search[key] as string) : undefined);
  const path = text("path");
  const from = adminReturnPath(search["from"]);
  const out: FullScreenSearch = {};
  const site = text("site");
  const layer = text("layer");
  const locale = text("locale");
  if (site) out.site = site;
  if (layer) out.layer = layer;
  if (path) out.path = path.startsWith("/") ? path : `/${path}`;
  if (locale) out.locale = locale;
  if (from) out.from = from;
  return out;
}

/** The layer a search names: null for the shared drafts (`shared`, or none), else the changeset's id. */
export function layerOf(search: FullScreenSearch): string | null {
  return search.layer === undefined || search.layer === "shared" ? null : search.layer;
}

/** The search that opens the full-screen preview at a page of a site's layer, coming back to `from`. */
export function fullScreenSearch({ site, changeset, path, locale, from }: { site: string; changeset: string | null; path: string; locale: string | null; from: string | null }): FullScreenSearch {
  const out: FullScreenSearch = { site, layer: changeset ?? "shared", path };
  if (locale) out.locale = locale;
  const back = adminReturnPath(from);
  if (back) out.from = back;
  return out;
}

/** The admin's base path (the router's). */
export const ADMIN_BASE = "/admin";

/** Where the admin is (a router location's `href`), as a path under the admin with its query: `/changesets/…?x=1`. */
export function hereInAdmin(href: string): string {
  const path = href.startsWith(ADMIN_BASE) ? href.slice(ADMIN_BASE.length) : href;
  return path.length === 0 ? "/" : path.startsWith("/") ? path : `/${path}`;
}
