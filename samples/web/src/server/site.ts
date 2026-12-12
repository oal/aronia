import { isProblem } from "@aronia-cms/client";
import { withRequest } from "@aronia-cms/tanstack-start/server";
import { createServerFn } from "@tanstack/react-start";
import { isLocale, type Locale } from "../i18n";
import { menuLinks, type NavLink } from "../navigation";
import { cms } from "./cms";

/** What every page's header and footer show: the `main` and `footer` menus, and where the journal is. */
export interface SiteChrome {
  main: NavLink[];
  footer: NavLink[];
  /** The journal's URL, from the site settings (the front page links to it). */
  journal: string | null;
}

/**
 * The site's menus in a locale, for the header and footer: the built-in `Menu` type, a singleton per key (`main`,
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
        const { main, footer, settings } = await client.batch({
          main: client.q.singleton("menu", { key: "main", locale }),
          footer: client.q.singleton("menu", { key: "footer", locale }),
          settings: client.q.singleton("siteSettings", { locale, select: { newsPage: true } }),
        });
        return {
          main: isProblem(main) ? [] : menuLinks(main.fields.items),
          footer: isProblem(footer) ? [] : menuLinks(footer.fields.items),
          journal: isProblem(settings) ? null : settings.fields.newsPage.sys.url,
        };
      } catch {
        return null;
      }
    }),
  );
