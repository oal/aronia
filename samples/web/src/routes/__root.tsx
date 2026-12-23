import { createRootRoute, HeadContent, Scripts, useMatch, useRouterState } from "@tanstack/react-router";
import type { ReactNode } from "react";
import { SiteChromeContext, SiteFooter, SiteHeader } from "../components/Chrome";
import { isLocale, localeOfPath, wordsOf, type Locale } from "../i18n";
import { siteChrome, type SiteChrome } from "../server/site";
// The site's styles, inlined into the head (one small file: no extra request before the first paint).
import styles from "../styles.css?raw";

/**
 * The last header and footer the browser saw per locale. The root loader runs again in the browser when the preview
 * refreshes the page after an edit (`router.invalidate()`, for any entry in the preview stack, the menus included), so it
 * reads the menus again each time; a read that fails there (a refresh cut short by a full-page navigation, say) keeps the
 * menus the page already shows instead of dropping them.
 */
const lastChromes = new Map<Locale, SiteChrome>();
const inBrowser = typeof window !== "undefined";

export const Route = createRootRoute({
  // The header and footer's menus (the `main` and `footer` menus) and the journal's URL, in the address's locale (the
  // 404 page has them too).
  loader: async ({ location }) => {
    const locale = localeOfPath(location.pathname);
    let chrome: SiteChrome | null = null;
    try {
      chrome = await siteChrome({ data: locale });
    } catch {
      // A CMS that can't answer leaves the page without menus (the page's own loader reports the outage), unless the
      // browser already shows them.
      chrome = inBrowser ? (lastChromes.get(locale) ?? null) : null;
    }
    if (inBrowser && chrome !== null) lastChromes.set(locale, chrome);
    return { locale, chrome };
  },
  head: () => ({
    meta: [{ charSet: "utf-8" }, { name: "viewport", content: "width=device-width, initial-scale=1" }, { name: "color-scheme", content: "light dark" }],
    styles: [{ children: styles }],
  }),
  // The shell wraps every page, the not-found and error pages included; the matched route renders inside it.
  shellComponent: RootDocument,
});

function RootDocument({ children }: Readonly<{ children: ReactNode }>) {
  const root = Route.useLoaderData();
  const path = useRouterState({ select: (state) => state.location.pathname });
  // The page, when the catch-all route resolved one: its locale is the document's, and its alternates feed the
  // language switcher.
  const page = useMatch({ from: "/$", shouldThrow: false })?.loaderData?.page ?? null;
  const locale = page !== null && isLocale(page.entry.locale) ? page.entry.locale : (root?.locale ?? localeOfPath(path));
  const chrome = root?.chrome ?? null;
  // The server's answer, hydrated, is the browser's first one.
  if (inBrowser && root?.chrome && !lastChromes.has(root.locale)) lastChromes.set(root.locale, root.chrome);
  return (
    <html lang={locale}>
      <head>
        <HeadContent />
      </head>
      <body>
        <a className="skip-link" href="#content">
          {wordsOf(locale).skipToContent}
        </a>
        <SiteHeader chrome={chrome} locale={locale} path={path} alternates={page?.entry.sys.alternates ?? {}} />
        <SiteChromeContext.Provider value={chrome}>
          <main id="content" tabIndex={-1}>
            {children}
          </main>
        </SiteChromeContext.Provider>
        <SiteFooter chrome={chrome} locale={locale} />
        <Scripts />
      </body>
    </html>
  );
}
