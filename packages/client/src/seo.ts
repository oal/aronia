// SEO and i18n helpers (docs/spec/07-frontend.md#seo-and-i18n-helpers): framework-free, from what the Query API
// returns (an entry's `sys.url` and `sys.alternates`, `resolve`'s route, the `routes` listing, the site from `sites`).

import { withoutMarks } from "./marks.js";
import type { ShareImage } from "./media.js";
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
export function siteOrigin(site: SiteOrigin, locale?: string): string | null {
  return (locale !== undefined ? site.origins?.[locale] : undefined) ?? site.origin;
}

/** The origin paths in a locale go on, from an explicit `baseUrl` or the site (for this package's own helpers). */
export function baseFor(options: BaseOptions, locale: string | undefined): string | undefined {
  return options.baseUrl ?? (options.site ? (siteOrigin(options.site, locale) ?? undefined) : undefined);
}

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
  sys: { url: string | null; alternates?: Partial<Record<string, string>>; locale?: string | null };
}

/** The locale an entry's `sys.url` is in: `sys.locale` where the host says (a host per locale), else the entry's. */
function urlLocaleOf(entry: PageLike): string {
  return entry.sys.locale ?? entry.locale;
}

/** A path on an origin; an absolute URL (or a path without an origin to put it on) as it is. */
export function absolute(path: string, baseUrl: string | undefined): string {
  if (baseUrl === undefined || /^[a-z][a-z0-9+.-]*:/i.test(path)) return path;
  return baseUrl.replace(/\/+$/, "") + (path.startsWith("/") ? path : `/${path}`);
}

/**
 * The page's `hreflang` links: its own locale and every locale it has a path in (`sys.alternates`), sorted by locale,
 * plus `x-default` when `xDefault` names one of them. Empty when the page has no path.
 */
export function alternateLinks(entry: PageLike, options: BaseOptions & { xDefault?: string } = {}): AlternateLink[] {
  if (entry.sys.url === null) return [];
  // A page served at another locale's URL from its fallback's content (a host per locale) is left out of hreflang: its
  // own URL is among its alternates.
  const paths: Partial<Record<string, string>> =
    urlLocaleOf(entry) === entry.locale ? { ...(entry.sys.alternates ?? {}), [entry.locale]: entry.sys.url } : { ...(entry.sys.alternates ?? {}) };
  const links = Object.keys(paths)
    .sort()
    .map((locale) => ({ hreflang: locale, href: absolute(paths[locale]!, baseFor(options, locale)) }));
  const fallback = options.xDefault !== undefined ? paths[options.xDefault] : undefined;
  if (fallback !== undefined) links.push({ hreflang: "x-default", href: absolute(fallback, baseFor(options, options.xDefault)) });
  return links;
}

/**
 * The canonical URL of a resolved page: the route's `canonical` (a locale served from its fallback's content points
 * there, on its locale's origin: `canonicalLocale`), else the page's own URL. Null when the page has no path. Absolute
 * with `baseUrl` or a `site` with an origin. `canonical` is one the page gives in its place.
 */
export function canonicalUrl(
  page: PageLike | { entry: PageLike; route: { path: string; canonical?: string; canonicalLocale?: string } },
  options: CanonicalOptions = {},
): string | null {
  const { path, locale } = ownCanonical(page);
  const base = baseFor(options, locale);
  const own = path === null ? null : absolute(path, base);
  // The same rule as Aronia.Razor's SeoRules.Given (tests/fixtures/seo/cases.json).
  // A browser drops tabs and line breaks in a URL, which could otherwise stand between two slashes.
  const given = withoutMarks(options.canonical ?? "").replace(/#.*$/s, "").replace(/[\t\r\n]/g, "");
  if (given === "") return own;
  if (/^https?:\/\//i.test(given)) return given;
  if (given.startsWith("?")) return own === null ? null : own + given;
  return absolute(`/${given.replace(/^[/\\]+/, "")}`, base);
}

/** The path of a page's own canonical URL, and the locale whose origin it is on. */
function ownCanonical(page: PageLike | { entry: PageLike; route: { path: string; canonical?: string; canonicalLocale?: string } }): { path: string | null; locale: string } {
  if ("entry" in page) {
    const { entry, route } = page;
    if (route.canonical !== undefined) return { path: route.canonical, locale: route.canonicalLocale ?? entry.locale };
    return entry.sys.url === null ? { path: route.path, locale: entry.locale } : { path: entry.sys.url, locale: urlLocaleOf(entry) };
  }
  // Served at another locale's URL from its fallback's content: the canonical URL is its own, on its own origin.
  const own = page.sys.url !== null && urlLocaleOf(page) !== page.locale ? page.sys.alternates?.[page.locale] : undefined;
  return own !== undefined ? { path: own, locale: page.locale } : { path: page.sys.url, locale: urlLocaleOf(page) };
}

/** One tag in a page's head: a property (`og:title`) or a name (`twitter:card`), with its content. */
export type MetaTag = { property: string; content: string } | { name: string; content: string };

/** What a page's Open Graph tags are written from. */
export interface OpenGraphOptions {
  /** The document's title; `og:title` falls back to it when `shareTitle` is absent. */
  title?: string | null | undefined;
  description?: string | null | undefined;
  /** `og:type`: `"website"` by default; an empty string leaves it out. */
  type?: string | null | undefined;
  /** The canonical URL, for `og:url`. */
  url?: string | null | undefined;
  /** The site's name, for `og:site_name`. */
  siteName?: string | null | undefined;
  /** The title link previews show, when it differs from the document's title; falls back to `title`. */
  shareTitle?: string | null | undefined;
  /** The page's share image. */
  image?: ShareImage | null | undefined;
  /** The site's share image, used when the page has none. */
  defaultImage?: ShareImage | null | undefined;
  /**
   * The origin a relative image URL is made absolute on. Without one there are no image tags, rather than a path no
   * reader of them can follow.
   */
  origin?: string | null | undefined;
}

/** A share image in the head: the page's, else `defaultImage`, made absolute on `origin`; null without an image or an origin. */
export function headShareImage(
  image: ShareImage | null | undefined,
  defaultImage: ShareImage | null | undefined,
  origin: string | null | undefined,
): { url: string; alt: string | null; width: number | null; height: number | null } | null {
  const withUrl = (candidate: ShareImage | null | undefined): { image: ShareImage; url: string } | null => {
    if (!candidate?.url) return null;
    const url = withoutMarks(candidate.url);
    return url ? { image: candidate, url } : null;
  };
  const chosen = withUrl(image) ?? withUrl(defaultImage);
  if (!chosen || !origin) return null;
  const alt = chosen.image.alt ? withoutMarks(chosen.image.alt) : null;
  return {
    url: absolute(chosen.url, origin),
    alt: alt || null,
    width: chosen.image.width ?? null,
    height: chosen.image.height ?? null,
  };
}

/**
 * A page's Open Graph tags (docs/spec/07-frontend.md#seo-and-i18n-helpers): `og:title`, `og:description`, `og:type`,
 * `og:url` and `og:site_name` from the head's values, then the share image's `og:image`, its alt text and size, and
 * `twitter:card` (`summary_large_image`). Empty or null values are left out; `og:type` defaults to `website`. The image
 * is the page's own, else `defaultImage`, and is only written with an origin. Every text value is cleaned of stega
 * marks. The cases are `tests/fixtures/seo/cases.json`.
 */
export function openGraph(options: OpenGraphOptions = {}): MetaTag[] {
  const tags: MetaTag[] = [];
  const clean = (value: string | null | undefined): string | null => (value ? withoutMarks(value) : null);
  const title = clean(options.shareTitle) || clean(options.title);
  if (title) tags.push({ property: "og:title", content: title });
  const description = clean(options.description);
  if (description) tags.push({ property: "og:description", content: description });
  const type = options.type === undefined || options.type === null ? "website" : clean(options.type);
  if (type) tags.push({ property: "og:type", content: type });
  const url = clean(options.url);
  if (url) tags.push({ property: "og:url", content: url });
  const siteName = clean(options.siteName);
  if (siteName) tags.push({ property: "og:site_name", content: siteName });
  const image = headShareImage(options.image, options.defaultImage, options.origin);
  if (image) {
    tags.push({ property: "og:image", content: image.url });
    if (image.alt) tags.push({ property: "og:image:alt", content: image.alt });
    if (image.width !== null) tags.push({ property: "og:image:width", content: String(image.width) });
    if (image.height !== null) tags.push({ property: "og:image:height", content: String(image.height) });
    tags.push({ name: "twitter:card", content: "summary_large_image" });
  }
  return tags;
}

/**
 * `sitemap`'s options: the site (its origin per locale) or an explicit `baseUrl`; sitemaps need absolute URLs. With a
 * host per locale, each origin serves its own sitemap: `locale` keeps that locale's routes (their alternates still
 * point at the other origins).
 */
export type SitemapOptions = BaseOptions & { locale?: string };

function requireBase(options: BaseOptions, locale: string | undefined, what: string): string {
  const base = baseFor(options, locale);
  if (base === undefined) {
    throw new TypeError(
      `${what} needs absolute URLs: pass the site (cms.site()) with an origin, configured as Aronia:Sites:{site}:Origin on the host, or pass baseUrl.`,
    );
  }
  return base;
}

const escapeXml = (value: string): string =>
  value.replace(/&/g, "&amp;").replace(/</g, "&lt;").replace(/>/g, "&gt;").replace(/"/g, "&quot;").replace(/'/g, "&apos;");

/**
 * A sitemap (sitemaps.org, with `xhtml:link` alternates) from the `routes` listing: one `<url>` per route with its
 * `lastmod` and the page's other locales. Pass every page of `routes` (see `client.pages`).
 */
export function sitemap(routes: readonly RouteItem[], options: SitemapOptions): string {
  const lines = [
    '<?xml version="1.0" encoding="UTF-8"?>',
    '<urlset xmlns="http://www.sitemaps.org/schemas/sitemap/0.9" xmlns:xhtml="http://www.w3.org/1999/xhtml">',
  ];
  for (const route of routes) {
    if (options.locale !== undefined && route.locale !== options.locale) continue;
    lines.push("  <url>");
    lines.push(`    <loc>${escapeXml(absolute(route.path, requireBase(options, route.locale, "A sitemap")))}</loc>`);
    lines.push(`    <lastmod>${escapeXml(route.lastModified)}</lastmod>`);
    const alternates = Object.keys(route.alternates);
    if (alternates.length > 0) {
      const all: Record<string, string> = { ...route.alternates, [route.locale]: route.path };
      for (const locale of Object.keys(all).sort()) {
        lines.push(`    <xhtml:link rel="alternate" hreflang="${escapeXml(locale)}" href="${escapeXml(absolute(all[locale]!, requireBase(options, locale, "A sitemap")))}"/>`);
      }
    }
    lines.push("  </url>");
  }
  lines.push("</urlset>");
  return lines.join("\n") + "\n";
}

/** The routes by locale, in the order given: with a host per locale, one sitemap per origin (`sitemap(routes, { site, locale })`). */
export function routesByLocale(routes: readonly RouteItem[]): Record<string, RouteItem[]> {
  const byLocale: Record<string, RouteItem[]> = {};
  for (const route of routes) (byLocale[route.locale] ??= []).push(route);
  return byLocale;
}

/**
 * A `robots.txt` for a site (`cms.site()`): everything disallowed when the site isn't indexable (by default every
 * environment but production, so a staging copy never gets indexed), else everything allowed, with a `Sitemap:` line
 * when `sitemap` names one (a path is made absolute on the site's origin, or on `baseUrl`). With a host per locale,
 * each origin serves its own: `locale` is the request host's (default: the site's default locale).
 */
export function robots(
  site: SiteOrigin & { readonly indexable: boolean; readonly defaultLocale?: string },
  options: { sitemap?: string; baseUrl?: string; locale?: string } = {},
): string {
  if (!site.indexable) return "User-agent: *\nDisallow: /\n";
  const lines = ["User-agent: *", "Allow: /"];
  if (options.sitemap !== undefined) {
    const base = /^[a-z][a-z0-9+.-]*:/i.test(options.sitemap)
      ? undefined
      : requireBase({ ...options, site }, options.locale ?? site.defaultLocale, "robots.txt's Sitemap line");
    lines.push(`Sitemap: ${absolute(options.sitemap, base)}`);
  }
  return lines.join("\n") + "\n";
}

/**
 * The locale of a path under a site's URL strategy (from the generated `schema.sites`), and the path without its
 * locale prefix. `localePrefix` sites start every path with the locale; `localePrefixExceptDefault` all but the
 * default locale's; single-locale sites never. A path whose first segment isn't a locale is the default locale's.
 * With a host per locale (`hostPerLocale`) no path names one: the request's host does (pass `url` and a site with its
 * `origins`, `cms.site()`; see `localeFromHost`), else it is the default locale's.
 */
export function localeFromPath(
  path: string,
  site: { readonly locales: readonly string[]; readonly defaultLocale: string; readonly urlStrategy?: string; readonly origins?: Readonly<Record<string, string>> },
  options: { url?: string | URL } = {},
): { locale: string; path: string } {
  const strategy = site.urlStrategy ?? (site.locales.length > 1 ? "localePrefix" : "singleLocale");
  if (strategy === "singleLocale") return { locale: site.defaultLocale, path };
  if (strategy === "hostPerLocale") {
    const fromHost = options.url !== undefined && site.origins !== undefined ? localeFromHost(options.url, { origins: site.origins }) : null;
    return { locale: fromHost ?? site.defaultLocale, path };
  }
  const [, first = "", ...rest] = path.split("/");
  if (site.locales.includes(first) && (strategy !== "localePrefixExceptDefault" || first !== site.defaultLocale)) {
    return { locale: first, path: `/${rest.join("/")}` };
  }
  return { locale: site.defaultLocale, path };
}

/**
 * The locale whose origin a URL is on (a request's URL; with a host per locale each locale has its own), from the
 * site's `origins` (`cms.site()`): the scheme doesn't matter, nor does the port where the origin names none. Null when
 * the URL is on none of them (an alias the host redirects, or a host the site isn't configured for here).
 */
export function localeFromHost(url: string | URL, site: { readonly origins: Readonly<Record<string, string>> }): string | null {
  const target = typeof url === "string" ? new URL(url) : url;
  for (const [locale, origin] of Object.entries(site.origins)) {
    const parsed = new URL(origin);
    if (parsed.hostname.toLowerCase() !== target.hostname.toLowerCase()) continue;
    if (parsed.port !== "" && parsed.port !== target.port) continue;
    return locale;
  }
  return null;
}

/**
 * The href for a reference stub, a whole entry (an expanded reference, a listing's item: `sys.locale`, else its
 * `locale`), an internal link or a breadcrumb (`{ sys: { url, locale } }` or `{ url, locale }`): its
 * URL as is, unless it is in a locale other than the page's (`options.locale`) and the site has an origin for that
 * locale, which it is made absolute on. With a host per locale a path means nothing without its locale, so a link to a
 * page in another locale goes to that locale's origin; on other sites every locale shares the origin and nothing
 * changes. Null when there is no URL.
 */
export function urlOf(
  target:
    | { readonly locale?: string; readonly sys: { readonly title?: string | null; readonly url: string | null; readonly locale?: string | null } }
    | { readonly url: string | null; readonly locale?: string | null }
    | null
    | undefined,
  options: { site?: SiteOrigin | null; locale?: string } = {},
): string | null {
  if (target === null || target === undefined) return null;
  // A whole entry (an expanded reference, a listing's item) names its URL's locale in `sys.locale` where the host says
  // (a host per locale), else its own `locale` is its URL's.
  const { url, locale } = "sys" in target ? { url: target.sys.url, locale: target.sys.locale ?? target.locale } : target;
  if (url === null || url === undefined) return null;
  if (locale === null || locale === undefined || locale === options.locale || !url.startsWith("/")) return url;
  const origin = options.site?.origins?.[locale];
  if (origin === undefined) return url;
  // The page's own origin needs no host in front.
  if (options.locale !== undefined && options.site?.origins?.[options.locale] === origin) return url;
  return absolute(url, origin);
}

/**
 * Where a redirect `resolve` returned sends the browser: its `location` as is, unless it is a path in a locale other
 * than the request's on a site with a host per locale, which is made absolute on that locale's origin (`site.origins`).
 */
export function redirectLocation(redirect: Pick<ResolvedRedirect, "location" | "locale">, options: { site?: SiteOrigin | null; locale?: string } = {}): string {
  if (redirect.locale === undefined || redirect.locale === options.locale || !redirect.location.startsWith("/")) return redirect.location;
  const origin = options.site?.origins?.[redirect.locale];
  return origin === undefined ? redirect.location : absolute(redirect.location, origin);
}
