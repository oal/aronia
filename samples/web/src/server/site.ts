import type { Selected } from "@aronia-cms/client";
import { withRequest } from "@aronia-cms/tanstack-start/server";
import { createServerFn } from "@tanstack/react-start";
import type { Schema } from "../aronia.gen";
import { isLocale, type Locale } from "../i18n";
import { cms } from "./cms";

const chromeSelect = { menu: true, newsPage: true } as const;

/** What every page's header and footer show of the site settings: the main menu, and where the journal is. */
export type SiteChrome = Selected<Schema, "siteSettings", typeof chromeSelect>;

/**
 * The site settings' menu in a locale, for the header and footer: the `siteSettings` singleton through the query
 * engine (in preview, the preview stack's). Its cache tag (the settings entry's `e:` tag) joins the page's, so
 * publishing the menu purges every page that shows it. A CMS that can't answer leaves the page without a menu rather
 * than failing it: the page's own loader reports the outage.
 */
export const siteChrome = createServerFn({ method: "GET" })
  .validator((locale: unknown): Locale => {
    if (typeof locale !== "string" || !isLocale(locale)) throw new TypeError("siteChrome needs one of the site's locales.");
    return locale;
  })
  .handler(({ data: locale }): Promise<SiteChrome | null> =>
    withRequest(cms, async (client) => {
      try {
        return await client.singleton("siteSettings", { locale, select: chromeSelect });
      } catch {
        return null;
      }
    }),
  );
