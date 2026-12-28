// A review's address (docs/spec/13-admin.md#comparing-on-the-pages-m24):
// `/admin/changesets/{id}?entry=&show=&view=&site=&path=&locale=&device=&change=` is what it shows (the entry selected, whether only what changed since the
// last review shows, how it is shown, the page the frames show and the width they are drawn at; without one, Phone on a phone's screen and Desktop
// elsewhere), so a reload and a shared link land on the same place. `change` is the change the person was on when they left
// for the editor; `resume` is the step-up page's way back (Approve). Holds no rule.

/** The widths the frames are drawn at. */
export type CompareDevice = "desktop" | "phone";

/** How an entry is shown: its text alone, the text beside its page, its page before and after side by side, or one page. */
export type CompareView = "text" | "both" | "pages" | "page";

const VIEWS: readonly CompareView[] = ["text", "both", "pages", "page"];

/** After an earlier review: only what changed since, or everything. */
export type SinceShow = "changed" | "all";

export interface CompareSearch {
  entry?: string | undefined;
  show?: SinceShow | undefined;
  site?: string | undefined;
  path?: string | undefined;
  locale?: string | undefined;
  device?: CompareDevice | undefined;
  view?: CompareView | undefined;
  change?: string | undefined;
  resume?: string | undefined;
}

export function readCompareSearch(search: Record<string, unknown>): CompareSearch {
  const text = (key: string) => (typeof search[key] === "string" && (search[key] as string).length > 0 ? (search[key] as string) : undefined);
  const out: CompareSearch = {};
  const entry = text("entry");
  const site = text("site");
  const path = text("path");
  const locale = text("locale");
  const change = text("change");
  const resume = text("resume");
  const view = VIEWS.find((known) => known === search["view"]);
  if (entry) out.entry = entry;
  if (site) out.site = site;
  if (path) out.path = path.startsWith("/") ? path : `/${path}`;
  if (locale) out.locale = locale;
  if (search["device"] === "phone" || search["device"] === "desktop") out.device = search["device"];
  if (search["show"] === "changed" || search["show"] === "all") out.show = search["show"];
  if (view) out.view = view;
  if (change) out.change = change;
  if (resume) out.resume = resume;
  return out;
}

/** The review's address under the admin (a path with its query), for the step-up page's way back. */
export function compareHref(id: string, search: CompareSearch): string {
  const params = new URLSearchParams();
  for (const key of ["entry", "show", "site", "path", "locale", "device", "view", "change"] as const) {
    const value = search[key];
    if (value !== undefined) params.set(key, value);
  }
  const query = params.toString();
  return `/admin/changesets/${encodeURIComponent(id)}${query ? `?${query}` : ""}`;
}
