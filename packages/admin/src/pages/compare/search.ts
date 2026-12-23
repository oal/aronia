// The compare route's address (M24, docs/spec/13-admin.md#comparing-on-the-pages-m24):
// `/admin/changesets/{id}/compare?entry=&site=&path=&locale=&device=` is its state (the entry selected in the rail, the page
// both frames show, the width they are drawn at; without one, Phone on a phone's screen and Desktop elsewhere), so a reload and a shared link land on the same comparison; `resume` is
// the step-up page's way back (Approve). Holds no rule.

/** The widths the compare route draws its frames at. */
export type CompareDevice = "desktop" | "phone";

/** How the route leads: the text alone, the text beside one page, or the pages with the drawer (M24). */
export type CompareView = "text" | "both" | "pages";

export interface CompareSearch {
  entry?: string | undefined;
  site?: string | undefined;
  path?: string | undefined;
  locale?: string | undefined;
  device?: CompareDevice | undefined;
  view?: CompareView | undefined;
  resume?: string | undefined;
}

export function readCompareSearch(search: Record<string, unknown>): CompareSearch {
  const text = (key: string) => (typeof search[key] === "string" && (search[key] as string).length > 0 ? (search[key] as string) : undefined);
  const out: CompareSearch = {};
  const entry = text("entry");
  const site = text("site");
  const path = text("path");
  const locale = text("locale");
  const resume = text("resume");
  if (entry) out.entry = entry;
  if (site) out.site = site;
  if (path) out.path = path.startsWith("/") ? path : `/${path}`;
  if (locale) out.locale = locale;
  if (search["device"] === "phone" || search["device"] === "desktop") out.device = search["device"];
  if (search["view"] === "text" || search["view"] === "pages") out.view = search["view"];
  else if (search["view"] === "both" || search["view"] === "text-and-page" || search["view"] === "textAndPage") out.view = "both";
  if (resume) out.resume = resume;
  return out;
}

/** The compare route's address under the admin (a path with its query), for the step-up page's way back. */
export function compareHref(id: string, search: CompareSearch): string {
  const params = new URLSearchParams();
  for (const key of ["entry", "site", "path", "locale", "device", "view"] as const) {
    const value = search[key];
    if (value !== undefined) params.set(key, value);
  }
  const query = params.toString();
  return `/admin/changesets/${encodeURIComponent(id)}/compare${query ? `?${query}` : ""}`;
}
