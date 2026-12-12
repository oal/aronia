import { createRootRoute, HeadContent, Scripts, useMatch, useRouterState } from "@tanstack/react-router";
import type { ReactNode } from "react";
import { SiteChromeContext, SiteFooter, SiteHeader } from "../components/Chrome";
import { isLocale, localeOfPath, wordsOf } from "../i18n";
import { siteChrome } from "../server/site";
// The site's styles, inlined into the head (one small file: no extra request before the first paint).
import styles from "../styles.css?raw";

export const Route = createRootRoute({
  // The header and footer's menu, from the site settings in the address's locale (the 404 page has them too).
  loader: async ({ location }) => {
    const locale = localeOfPath(location.pathname);
    try {
      return { locale, chrome: await siteChrome({ data: locale }) };
    } catch {
      return { locale, chrome: null };
    }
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
