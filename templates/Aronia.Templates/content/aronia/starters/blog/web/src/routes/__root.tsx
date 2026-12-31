import { createRootRoute, HeadContent, Link, Scripts } from "@tanstack/react-router";
import type { ReactNode } from "react";
import { useLocale } from "../locale";
import { readMenu, type Menu } from "../server/menu";
import { localeOfPath, wordsOf, type Words } from "../words";
import stylesheet from "../styles/site.css?url";

export const Route = createRootRoute({
  loader: async ({ location }) => ({ ...(await readMenu()), locale: localeOfPath(location.pathname) }),
  head: ({ loaderData }) => ({
    meta: [
      { charSet: "utf-8" },
      { name: "viewport", content: "width=device-width, initial-scale=1" },
      { name: "color-scheme", content: "light dark" },
    ],
    links: [
      { rel: "stylesheet", href: stylesheet },
      { rel: "alternate", type: "application/rss+xml", title: wordsOf(loaderData?.locale ?? localeOfPath("/")).posts, href: "/feed.xml" },
    ],
  }),
  shellComponent: SiteDocument,
});

/** What is around every page. `lang` and the words follow the page's locale. */
function SiteDocument({ children }: Readonly<{ children: ReactNode }>) {
  // Undefined on the error page when reading the menu is what failed: that page has no menu.
  const menu: (Menu & { locale: string }) | undefined = Route.useLoaderData();
  const locale = useLocale();
  const words = wordsOf(locale);
  const name = menu?.name ?? words.blog;
  return (
    <html lang={locale}>
      <head>
        <HeadContent />
      </head>
      <body>
        {menu && <SiteHeader name={name} home={menu.home} pages={menu.pages} words={words} />}
        <main>{children}</main>
        {menu && (
          <footer className="site-footer">
            <p className="wrap row muted">
              <span>{words.madeWith(name)}</span> <a href="/feed.xml">{words.feed}</a>
            </p>
          </footer>
        )}
        <Scripts />
      </body>
    </html>
  );
}

function SiteHeader({ name, home, pages, words }: { name: string; home: string; pages: Menu["pages"]; words: Words }) {
  return (
    <header className="wrap row site-header">
      <Link className="brand" to={home}>
        {name}
      </Link>
      <nav className="row" aria-label={words.main}>
        {pages.map((page) => (
          // The router marks the link to the current page (aria-current), whatever ?page= says.
          <Link key={page.id} to={page.url} activeOptions={{ exact: true, includeSearch: false }}>
            {page.title}
          </Link>
        ))}
        <Link to="/search">{words.search}</Link>
      </nav>
    </header>
  );
}
