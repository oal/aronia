import { createRootRoute, HeadContent, Link, Scripts } from "@tanstack/react-router";
import type { ReactNode } from "react";
import { useLocale } from "../locale";
import { readMenu, type Menu } from "../server/menu";
import { endpointUrl, localeOfPath, wordsOf, type Words } from "../words";
import stylesheet from "../styles/site.css?url";

export const Route = createRootRoute({
  // Read again for every page, and waited for: the next page can be in another language, and the menu changes with it.
  shouldReload: true,
  loader: { handler: ({ location }) => readMenu({ data: location.pathname }), staleReloadMode: "blocking" },
  head: ({ loaderData }) => ({
    meta: [
      { charSet: "utf-8" },
      { name: "viewport", content: "width=device-width, initial-scale=1" },
      { name: "color-scheme", content: "light dark" },
    ],
    links: [
      { rel: "stylesheet", href: stylesheet },
      {
        rel: "alternate",
        type: "application/rss+xml",
        title: wordsOf(loaderData?.locale ?? localeOfPath("/")).posts,
        href: endpointUrl(loaderData?.home, "feed.xml") ?? "/feed.xml",
      },
    ],
  }),
  shellComponent: SiteDocument,
});

/** What is around every page. `lang` and the words follow the page's locale. */
function SiteDocument({ children }: Readonly<{ children: ReactNode }>) {
  // Undefined on the error page when reading the menu is what failed: that page has no menu.
  const menu: Menu | undefined = Route.useLoaderData();
  const locale = useLocale();
  const words = wordsOf(locale);
  const name = menu?.name ?? words.blog;
  const searchUrl = endpointUrl(menu?.home, words.searchPath);
  const feedUrl = endpointUrl(menu?.home, "feed.xml") ?? "/feed.xml";
  return (
    <html lang={locale}>
      <head>
        <HeadContent />
      </head>
      <body>
        {menu && <SiteHeader name={name} home={menu.home ?? "/"} pages={menu.pages} searchUrl={searchUrl} words={words} />}
        <main>{children}</main>
        {menu && (
          <footer className="site-footer">
            <p className="wrap row muted">
              <span>{words.madeWith(name)}</span> <a href={feedUrl}>{words.feed}</a>
            </p>
          </footer>
        )}
        <Scripts />
      </body>
    </html>
  );
}

function SiteHeader({
  name,
  home,
  pages,
  searchUrl,
  words,
}: {
  name: string;
  home: string;
  pages: Menu["pages"];
  searchUrl: string | null;
  words: Words;
}) {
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
        {searchUrl !== null && <Link to={searchUrl}>{words.search}</Link>}
      </nav>
    </header>
  );
}
