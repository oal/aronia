import { isProblem } from "@aronia-cms/client";
import { withRequest } from "@aronia-cms/tanstack-start/server";
import { createServerFn } from "@tanstack/react-start";
import type { SiteId } from "../aronia.gen";
import { isLocale, type Locale } from "../i18n";
import { menuLinks, type NavLink } from "../navigation";
import { cms } from "./cms";

/** What every page's header and footer show: which site it is, the `main` and `footer` menus, and where the journal is. */
export interface SiteChrome {
  /** The request's site (the host name's: the shop, or its help centre). */
  site: SiteId;
  main: NavLink[];
  footer: NavLink[];
  /** The journal's URL, from the site settings (the front page links to it); null on the help centre, which has none. */
  journal: string | null;
}

/**
 * The request's site's menus in a locale, for the header and footer (`withRequest` binds the client to the site of the
 * request's host name): the built-in `Menu` type, a singleton per key (`main`,
 * `footer`) with labels per locale, and the site settings' journal, in one `batch` round trip through the query engine
 * (in preview, the preview stack's). A menu that isn't there yet is an empty one. Their cache tags (each entry's `e:`
 * tag) join the page's, so publishing a menu purges every page that shows it. A CMS that can't answer leaves the page
 * without menus rather than failing it: the page's own loader reports the outage.
 */
export const siteChrome = createServerFn({ method: "GET" })
  .validator((locale: unknown): Locale => {
    if (typeof locale !== "string" || !isLocale(locale)) throw new TypeError("siteChrome needs one of the site's locales.");
    return locale;
  })
  .handler(({ data: locale }): Promise<SiteChrome | null> =>
    withRequest(cms, async (client) => {
      try {
        const menus = {
          main: client.q.singleton("menu", { key: "main", locale }),
          footer: client.q.singleton("menu", { key: "footer", locale }),
        };
        // The site settings are the main site's alone ([AllowedIn<MainSite>]): the help centre has no journal.
        const { main, footer, settings } =
          client.siteId === "main"
            ? await client.batch({ ...menus, settings: client.q.singleton("siteSettings", { locale, select: { newsPage: true } }) })
            : { ...(await client.batch(menus)), settings: null };
        return {
          site: client.siteId as SiteId,
          main: isProblem(main) ? [] : menuLinks(main.fields.items),
          footer: isProblem(footer) ? [] : menuLinks(footer.fields.items),
          journal: settings === null || isProblem(settings) ? null : settings.fields.newsPage.sys.url,
        };
      } catch {
        return null;
      }
    }),
  );
