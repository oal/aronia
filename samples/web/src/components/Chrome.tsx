import { createContext } from "react";
import { schema, type SiteId } from "../aronia.gen";
import { homeOf, wordsOf, type Locale } from "../i18n";
import { isCurrent, type NavLink } from "../navigation";
import type { SiteChrome } from "../server/site";

/** The menus and the journal's URL as the root route loaded them, for the pages inside the frame (null while unread). */
export const SiteChromeContext = createContext<SiteChrome | null>(null);

/** The links of a menu that go somewhere (a heading without a link of its own is left out). */
function linked(links: readonly NavLink[]): (NavLink & { href: string })[] {
  return links.filter((link): link is NavLink & { href: string } => link.href !== null);
}

/** The wordmark: the company's name (on the help centre, "Halvard Help"), linking to the site's front page in the locale. */
function Wordmark({ locale, site }: { locale: Locale; site: SiteId }) {
  return (
    <a className="wordmark" href={homeOf(locale)}>
      <svg className="wordmark-mark" viewBox="0 0 32 32" aria-hidden="true" focusable="false">
        <path d="M2 26 L12 10 L17 17 L21 12 L30 26 Z" />
      </svg>
      <span className="wordmark-name">Halvard</span>{" "}
      <span className="wordmark-sub">{site === "docs" ? wordsOf(locale).helpName : "Outdoor"}</span>
    </a>
  );
}

/** A link in the header, marked when it is the current page or a page below it. */
function HeaderLink({ link, path }: { link: NavLink & { href: string }; path: string }) {
  return (
    <a href={link.href} {...(isCurrent(link, path) ? { "aria-current": "page" as const } : {})}>
      {link.label}
    </a>
  );
}

/**
 * The page's header: the wordmark, the `main` menu's top level (the current page's item marked), the search page
 * and the language switcher. A top-level item without a link of its own but with items under it is a group: a native disclosure
 * (`details`, opened with Enter or Space) holding its links. `alternates` are the page's own URLs in the other locales
 * (`sys.alternates`); a locale without one links to that locale's front page.
 */
export function SiteHeader({ chrome, locale, path, alternates }: { chrome: SiteChrome | null; locale: Locale; path: string; alternates: Record<string, string> }) {
  const words = wordsOf(locale);
  const items = (chrome?.main ?? []).filter((item) => item.href !== null || linked(item.children).length > 0);
  return (
    <header className="site-header">
      <div className="wrap header-inner">
        <Wordmark locale={locale} site={chrome?.site ?? "main"} />
        {items.length > 0 && (
          <nav className="main-nav" aria-label={words.mainMenu}>
            <ul>
              {items.map((item) => {
                if (item.href !== null) {
                  return (
                    <li key={item.key}>
                      <HeaderLink link={{ ...item, href: item.href }} path={path} />
                    </li>
                  );
                }
                const children = linked(item.children);
                return (
                  <li key={item.key} className="main-nav-group">
                    <details>
                      <summary>{item.label}</summary>
                      <ul>
                        {children.map((child) => (
                          <li key={child.key}>
                            <HeaderLink link={child} path={path} />
                          </li>
                        ))}
                      </ul>
                    </details>
                  </li>
                );
              })}
            </ul>
          </nav>
        )}
        {/* The search page is in the default locale alone (routes/search.tsx). */}
        {locale === schema.sites[chrome?.site ?? "main"].defaultLocale && (
          <a className="search-link" href="/search" {...(path === "/search" ? { "aria-current": "page" as const } : {})}>
            Search
          </a>
        )}
        <nav className="language" aria-label={words.language}>
          <ul>
            {(schema.sites[chrome?.site ?? "main"].locales as readonly Locale[]).map((other) => {
              const name = wordsOf(other).languageName;
              return (
                <li key={other}>
                  {other === locale ? (
                    <span aria-current="true" lang={other}>
                      {other.toUpperCase()}
                      <span className="visually-hidden"> ({name})</span>
                    </span>
                  ) : (
                    <a href={alternates[other] ?? homeOf(other)} hrefLang={other} lang={other}>
                      {other.toUpperCase()}
                      <span className="visually-hidden"> ({name})</span>
                    </a>
                  )}
                </li>
              );
            })}
          </ul>
        </nav>
      </div>
    </header>
  );
}

/**
 * The page's footer: what the company (or its help centre) is, and the `footer` menu: an item with items of its own is a column with its
 * label as the heading; the items without any share a column of their own.
 */
export function SiteFooter({ chrome, locale }: { chrome: SiteChrome | null; locale: Locale }) {
  const words = wordsOf(locale);
  const items = chrome?.footer ?? [];
  const groups = items.filter((item) => item.children.length > 0);
  const loose = linked(items.filter((item) => item.children.length === 0));
  return (
    <footer className="site-footer">
      <div className="wrap footer-inner">
        <div className="footer-brand">
          <Wordmark locale={locale} site={chrome?.site ?? "main"} />
          <p>{chrome?.site === "docs" ? words.helpAbout : words.footerAbout}</p>
        </div>
        {items.length > 0 && (
          <nav className="footer-nav" aria-label={words.footerNav}>
            {groups.map((group) => (
              <div key={group.key} className="footer-group">
                <h2 id={`footer-${group.key}`}>{group.href !== null ? <a href={group.href}>{group.label}</a> : group.label}</h2>
                <ul aria-labelledby={`footer-${group.key}`}>
                  {linked(group.children).map((link) => (
                    <li key={link.key}>
                      <a href={link.href}>{link.label}</a>
                    </li>
                  ))}
                </ul>
              </div>
            ))}
            {loose.length > 0 && (
              <ul className="footer-group">
                {loose.map((link) => (
                  <li key={link.key}>
                    <a href={link.href}>{link.label}</a>
                  </li>
                ))}
              </ul>
            )}
          </nav>
        )}
        <p className="footer-demo">{words.footerDemo}</p>
      </div>
    </footer>
  );
}
