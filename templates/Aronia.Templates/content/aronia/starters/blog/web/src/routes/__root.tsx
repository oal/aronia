import { createRootRoute, HeadContent, Link, Scripts } from "@tanstack/react-router";
import type { ReactNode } from "react";
import { readMenu, type Menu } from "../server/menu";
import stylesheet from "../styles/site.css?url";

export const Route = createRootRoute({
  loader: () => readMenu(),
  head: () => ({
    meta: [
      { charSet: "utf-8" },
      { name: "viewport", content: "width=device-width, initial-scale=1" },
      { name: "color-scheme", content: "light dark" },
    ],
    links: [
      { rel: "stylesheet", href: stylesheet },
      { rel: "alternate", type: "application/rss+xml", title: "Posts", href: "/feed.xml" },
    ],
  }),
  shellComponent: SiteDocument,
});

/** What is around every page. With more than one locale, `lang` and the menu follow the page's. */
function SiteDocument({ children }: Readonly<{ children: ReactNode }>) {
  // Undefined on the error page when reading the menu is what failed: that page has no menu.
  const menu: Menu | undefined = Route.useLoaderData();
  return (
    <html lang="en">
      <head>
        <HeadContent />
      </head>
      <body>
        {menu && <SiteHeader {...menu} />}
        <main>{children}</main>
        {menu && (
          <footer className="site-footer">
            <p className="wrap row muted">
              <span>{menu.name} is made with Aronia.</span> <a href="/feed.xml">Feed</a>
            </p>
          </footer>
        )}
        <Scripts />
      </body>
    </html>
  );
}

function SiteHeader({ name, home, pages }: Menu) {
  return (
    <header className="wrap row site-header">
      <Link className="brand" to={home}>
        {name}
      </Link>
      <nav className="row" aria-label="Main">
        {pages.map((page) => (
          // The router marks the link to the current page (aria-current), whatever ?after= says.
          <Link key={page.id} to={page.url} activeOptions={{ exact: true, includeSearch: false }}>
            {page.title}
          </Link>
        ))}
        <Link to="/search">Search</Link>
      </nav>
    </header>
  );
}
