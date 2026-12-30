import type { ResolvedRedirect, RouteItem } from "./types.js";
/**
 * The parts of a site (`cms.site()`, `GET /sites/{site}`) the helpers read: its origin, per locale where it has them.
 * A helper's explicit `baseUrl` wins over it.
 */
export interface SiteOrigin {
    readonly origin: string | null;
    readonly origins?: Readonly<Record<string, string>>;
}
/** Where the helpers make URLs absolute: an explicit `baseUrl` (it wins), else the site's origin for the locale. */
export interface BaseOptions {
    /** The origin to put in front of paths, such as `https://www.example.com`. Wins over `site`. */
    baseUrl?: string;
    /** The site (`cms.site()`): its origin for each URL's locale. */
    site?: SiteOrigin;
}
/** Where `canonicalUrl` makes its URL absolute, and the one a page gives in place of its own. */
export interface CanonicalOptions extends BaseOptions {
    /**
     * The canonical URL the page gives, as a paged list does: a path with its query (`/news?after=…`), or a query alone,
     * which goes after the page's own canonical URL (`?after=…`). It goes on that URL's origin, wins over the route's
     * `canonical`, and is written as it is (escape what goes in it: `encodeURIComponent`), without a fragment. An `http` or
     * `https` URL stays as it is; anything else is a path, so two slashes never name another host. Null or empty: the
     * page's own.
     */
    canonical?: string | null | undefined;
}
/** A locale's origin on a site: `origins[locale]`, else the site's `origin`; null when the site has none. */
export declare function siteOrigin(site: SiteOrigin, locale?: string): string | null;
/** The origin paths in a locale go on, from an explicit `baseUrl` or the site (for this package's own helpers). */
export declare function baseFor(options: BaseOptions, locale: string | undefined): string | undefined;
/** An alternate-language link for the page head: `<link rel="alternate" hreflang={hreflang} href={href}>`. */
export interface AlternateLink {
    hreflang: string;
    href: string;
}
/**
 * The parts of an entry the helpers read. `sys.locale` (a site with a host per locale) is the locale `sys.url` is in:
 * a page served from its fallback's content has the reading locale's URL there, and its own among `sys.alternates`.
 */
interface PageLike {
    locale: string;
    sys: {
        url: string | null;
        alternates?: Partial<Record<string, string>>;
        locale?: string | null;
    };
}
/** A path on an origin; an absolute URL (or a path without an origin to put it on) as it is. */
export declare function absolute(path: string, baseUrl: string | undefined): string;
/**
 * The page's `hreflang` links: its own locale and every locale it has a path in (`sys.alternates`), sorted by locale,
 * plus `x-default` when `xDefault` names one of them. Empty when the page has no path.
 */
export declare function alternateLinks(entry: PageLike, options?: BaseOptions & {
    xDefault?: string;
}): AlternateLink[];
/**
 * The canonical URL of a resolved page: the route's `canonical` (a locale served from its fallback's content points
 * there, on its locale's origin: `canonicalLocale`), else the page's own URL. Null when the page has no path. Absolute
 * with `baseUrl` or a `site` with an origin. `canonical` is one the page gives in its place.
 */
export declare function canonicalUrl(page: PageLike | {
    entry: PageLike;
    route: {
        path: string;
        canonical?: string;
        canonicalLocale?: string;
    };
}, options?: CanonicalOptions): string | null;
/**
 * `sitemap`'s options: the site (its origin per locale) or an explicit `baseUrl`; sitemaps need absolute URLs. With a
 * host per locale, each origin serves its own sitemap: `locale` keeps that locale's routes (their alternates still
 * point at the other origins).
 */
export type SitemapOptions = BaseOptions & {
    locale?: string;
};
/**
 * A sitemap (sitemaps.org, with `xhtml:link` alternates) from the `routes` listing: one `<url>` per route with its
 * `lastmod` and the page's other locales. Pass every page of `routes` (see `client.pages`).
 */
export declare function sitemap(routes: readonly RouteItem[], options: SitemapOptions): string;
/** The routes by locale, in the order given: with a host per locale, one sitemap per origin (`sitemap(routes, { site, locale })`). */
export declare function routesByLocale(routes: readonly RouteItem[]): Record<string, RouteItem[]>;
/**
 * A `robots.txt` for a site (`cms.site()`): everything disallowed when the site isn't indexable (by default every
 * environment but production, so a staging copy never gets indexed), else everything allowed, with a `Sitemap:` line
 * when `sitemap` names one (a path is made absolute on the site's origin, or on `baseUrl`). With a host per locale,
 * each origin serves its own: `locale` is the request host's (default: the site's default locale).
 */
export declare function robots(site: SiteOrigin & {
    readonly indexable: boolean;
    readonly defaultLocale?: string;
}, options?: {
    sitemap?: string;
    baseUrl?: string;
    locale?: string;
}): string;
/**
 * The locale of a path under a site's URL strategy (from the generated `schema.sites`), and the path without its
 * locale prefix. `localePrefix` sites start every path with the locale; `localePrefixExceptDefault` all but the
 * default locale's; single-locale sites never. A path whose first segment isn't a locale is the default locale's.
 * With a host per locale (`hostPerLocale`) no path names one: the request's host does (pass `url` and a site with its
 * `origins`, `cms.site()`; see `localeFromHost`), else it is the default locale's.
 */
export declare function localeFromPath(path: string, site: {
    readonly locales: readonly string[];
    readonly defaultLocale: string;
    readonly urlStrategy?: string;
    readonly origins?: Readonly<Record<string, string>>;
}, options?: {
    url?: string | URL;
}): {
    locale: string;
    path: string;
};
/**
 * The locale whose origin a URL is on (a request's URL; with a host per locale each locale has its own), from the
 * site's `origins` (`cms.site()`): the scheme doesn't matter, nor does the port where the origin names none. Null when
 * the URL is on none of them (an alias the host redirects, or a host the site isn't configured for here).
 */
export declare function localeFromHost(url: string | URL, site: {
    readonly origins: Readonly<Record<string, string>>;
}): string | null;
/**
 * The href for a reference stub, a whole entry (an expanded reference, a listing's item: `sys.locale`, else its
 * `locale`), an internal link or a breadcrumb (`{ sys: { url, locale } }` or `{ url, locale }`): its
 * URL as is, unless it is in a locale other than the page's (`options.locale`) and the site has an origin for that
 * locale, which it is made absolute on. With a host per locale a path means nothing without its locale, so a link to a
 * page in another locale goes to that locale's origin; on other sites every locale shares the origin and nothing
 * changes. Null when there is no URL.
 */
export declare function urlOf(target: {
    readonly locale?: string;
    readonly sys: {
        readonly title?: string | null;
        readonly url: string | null;
        readonly locale?: string | null;
    };
} | {
    readonly url: string | null;
    readonly locale?: string | null;
} | null | undefined, options?: {
    site?: SiteOrigin | null;
    locale?: string;
}): string | null;
/**
 * Where a redirect `resolve` returned sends the browser: its `location` as is, unless it is a path in a locale other
 * than the request's on a site with a host per locale, which is made absolute on that locale's origin (`site.origins`).
 */
export declare function redirectLocation(redirect: Pick<ResolvedRedirect, "location" | "locale">, options?: {
    site?: SiteOrigin | null;
    locale?: string;
}): string;
export {};
