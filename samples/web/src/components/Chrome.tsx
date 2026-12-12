import { createContext } from "react";
import { schema } from "../aronia.gen";
import { homeOf, wordsOf, type Locale } from "../i18n";
import type { SiteChrome } from "../server/site";

type MenuItem = SiteChrome["fields"]["menu"][number];

/** The site settings as the root route loaded them, for templates that link to the journal (null while unread). */
export const SiteChromeContext = createContext<SiteChrome | null>(null);

/**
 * A menu item's label. The settings (and so the menu's labels) are shared by every locale in this model, so in another
 * locale an item that links to a page takes the page's title in that locale instead; links elsewhere keep their label.
 */
function labelOf(item: MenuItem, locale: Locale): string {
  const { label, target } = item.fields;
  if (locale === schema.sites.main.defaultLocale || target === null || target.kind !== "internal") return label;
  return target.ref.sys.title ?? label;
}

/** The menu's links (an internal link to an entry that isn't live here has no URL and is left out). */
function linksOf(chrome: SiteChrome | null, locale: Locale): { key: string; label: string; href: string; external: boolean }[] {
  return (chrome?.fields.menu ?? []).flatMap((item) => {
    const href = item.fields.target?.url ?? null;
    return href === null ? [] : [{ key: item.key, label: labelOf(item, locale), href, external: item.fields.target?.kind === "external" }];
  });
}

/** The wordmark: the company's name, linking to the front page in the locale. */
function Wordmark({ locale }: { locale: Locale }) {
  return (
    <a className="wordmark" href={homeOf(locale)}>
      <svg className="wordmark-mark" viewBox="0 0 32 32" aria-hidden="true" focusable="false">
        <path d="M2 26 L12 10 L17 17 L21 12 L30 26 Z" />
      </svg>
      <span className="wordmark-name">Halvard</span>
      <span className="wordmark-sub">Outdoor</span>
    </a>
  );
}

/**
 * The page's header: the wordmark, the main menu from the site settings (the current page's item marked), and the
 * language switcher. `alternates` are the page's own URLs in the other locales (`sys.alternates`); a locale without
 * one links to that locale's front page.
 */
export function SiteHeader({ chrome, locale, path, alternates }: { chrome: SiteChrome | null; locale: Locale; path: string; alternates: Record<string, string> }) {
  const words = wordsOf(locale);
  const links = linksOf(chrome, locale);
  return (
    <header className="site-header">
      <div className="wrap header-inner">
        <Wordmark locale={locale} />
        {links.length > 0 && (
          <nav className="main-nav" aria-label={words.mainMenu}>
            <ul>
              {links.map((link) => {
                const current = !link.external && (path === link.href || path.startsWith(`${link.href}/`));
                return (
                  <li key={link.key}>
                    <a href={link.href} {...(current ? { "aria-current": "page" as const } : {})}>
                      {link.label}
                    </a>
                  </li>
                );
              })}
            </ul>
          </nav>
        )}
        <nav className="language" aria-label={words.language}>
          <ul>
            {(schema.sites.main.locales as readonly Locale[]).map((other) => {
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

/** The page's footer: what the company is, the menu again, and a note that the company is made up. */
export function SiteFooter({ chrome, locale }: { chrome: SiteChrome | null; locale: Locale }) {
  const words = wordsOf(locale);
  const links = linksOf(chrome, locale);
  return (
    <footer className="site-footer">
      <div className="wrap footer-inner">
        <div className="footer-brand">
          <Wordmark locale={locale} />
          <p>{words.footerAbout}</p>
        </div>
        {links.length > 0 && (
          <nav aria-label={words.footerNav}>
            <ul>
              {links.map((link) => (
                <li key={link.key}>
                  <a href={link.href}>{link.label}</a>
                </li>
              ))}
            </ul>
          </nav>
        )}
        <p className="footer-demo">{words.footerDemo}</p>
      </div>
    </footer>
  );
}
