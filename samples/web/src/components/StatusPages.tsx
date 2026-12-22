import { AroniaStatistics } from "@aronia-cms/tanstack-start";
import { useRouterState, type ErrorComponentProps } from "@tanstack/react-router";
import { useContext } from "react";
import { homeOf, localeOfPath, wordsOf, type Locale } from "../i18n";
import type { NavLink } from "../navigation";
import { SiteChromeContext } from "./Chrome";

/** The locale of the address being shown: its prefix, since there is no page to ask. */
function useLocale(): Locale {
  return localeOfPath(useRouterState({ select: (state) => state.location.pathname }));
}

/**
 * Where to go from a page that isn't there: the front page, then the main menu's links in the address's locale (from
 * the root route, which reads the menus for the not-found and error pages too). Without the menus (the CMS can't
 * answer), the front page only.
 */
function UsefulLinks({ locale }: { locale: Locale }) {
  const words = wordsOf(locale);
  const menu = (useContext(SiteChromeContext)?.main ?? []).filter((link): link is NavLink & { href: string } => link.href !== null);
  return (
    <nav className="useful-links" aria-labelledby="useful-links-title">
      <h2 id="useful-links-title">{words.usefulLinks}</h2>
      <ul>
        <li>
          <a href={homeOf(locale)}>{words.goHome}</a>
        </li>
        {menu.map((link) => (
          <li key={link.key}>
            <a href={link.href}>{link.label}</a>
          </li>
        ))}
      </ul>
    </nav>
  );
}

/** A path nothing is published at (the router answers it with HTTP 404), inside the site's header and footer. */
export function NotFoundPage() {
  const locale = useLocale();
  const words = wordsOf(locale);
  return (
    <article className="status-page">
      {/* React hoists <title> and <meta> into the head. */}
      <title>{words.notFoundTitle}</title>
      <meta name="robots" content="noindex" />
      <p className="eyebrow">404</p>
      <h1>{words.notFoundTitle}</h1>
      <p className="summary">{words.notFoundText}</p>
      <UsefulLinks locale={locale} />
      <AroniaStatistics missing />
    </article>
  );
}

/** A page that couldn't be rendered (HTTP 500; 503 while the CMS can't answer), inside the site's header and footer. */
export function ErrorPage({ error }: ErrorComponentProps) {
  const locale = useLocale();
  const words = wordsOf(locale);
  return (
    <article className="status-page">
      <title>{words.errorTitle}</title>
      <meta name="robots" content="noindex" />
      <h1>{words.errorTitle}</h1>
      <p className="summary">{words.errorText}</p>
      {/* The details name the CMS host, so they are shown in development only. */}
      {import.meta.env.DEV && error instanceof Error && <pre>{error.message}</pre>}
      <UsefulLinks locale={locale} />
    </article>
  );
}
