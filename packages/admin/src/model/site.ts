// A site's origin as the admin shows it (docs/adr/0029-site-host-names-in-configuration.md): the host's configuration
// in this environment, from sites.list.

/** An origin's host and port (`www.example.com`, `localhost:3000`), or the origin itself when it doesn't parse. */
export function hostOf(origin: string): string {
  try {
    return new URL(origin).host;
  } catch {
    return origin;
  }
}

/**
 * A locale's origin on a site: its own with a host per locale (`origins`), else the site's; null when it has none here.
 */
export function originOf(site: { readonly origin: string | null; readonly origins?: { readonly [locale: string]: string } }, locale: string | null): string | null {
  return (locale !== null ? site.origins?.[locale] : undefined) ?? site.origin;
}

/** The address of a published page on its site, or null where this environment doesn't say where the site is. */
export function siteAddress(sites: readonly { readonly id: string; readonly origin: string | null; readonly origins?: { readonly [locale: string]: string } }[], page: { site: string | null; locale: string | null; path: string | null }): string | null {
  const site = sites.find((s) => s.id === page.site);
  const origin = site ? originOf(site, page.locale) : null;
  if (origin === null || page.path === null) return null;
  try {
    return new URL(page.path, origin).href;
  } catch {
    return null;
  }
}

/** The site a URL is on, by its origin, its path there and the locale whose own host it is; null where no site here has that origin. */
export function placeOf<S extends Parameters<typeof originOf>[0]>(sites: readonly S[], url: string): { site: S; path: string; locale: string | null } | null {
  if (!URL.canParse(url)) return null;
  const { origin, pathname } = new URL(url);
  const at = (known: string | null | undefined) => !!known && URL.canParse(known) && new URL(known).origin === origin;
  for (const site of sites) {
    const locale = Object.entries(site.origins ?? {}).find(([, own]) => at(own))?.[0] ?? null;
    if (locale !== null || at(site.origin)) return { site, path: pathname, locale };
  }
  return null;
}

/** A site as sites.list gives it, as far as naming it goes. */
export interface NamedSite {
  readonly id: string;
  readonly origin: string | null;
  readonly label?: string | null;
  readonly labels?: { readonly [language: string]: string };
}

/**
 * The name the admin gives a site: its label in the UI language (the model's `[Display]` and its translations), else its
 * label, else its origin's host (the default locale's, with a host per locale), else its id.
 */
export function siteLabel(site: NamedSite, lang: string | null = null): string {
  const translated = lang !== null ? site.labels?.[lang] : undefined;
  if (translated) return translated;
  if (site.label) return site.label;
  return site.origin !== null ? hostOf(site.origin) : site.id;
}

/** A site's name by its id among the sites (the id itself for one the host doesn't serve). */
export function siteLabelOf(sites: readonly NamedSite[], id: string, lang: string | null = null): string {
  const site = sites.find((s) => s.id === id);
  return site ? siteLabel(site, lang) : id;
}

/**
 * Where a site (a locale of it, with a host per locale) is previewed, as sites.list gives it: a URL with `{token}` where the
 * preview token goes, or null when the site has no preview here. With a host per locale a locale's own (`previews`; one left
 * out has none), else the site's (`preview`). A template that is a path alone is the standard route of a site the host
 * renders on the CMS's own address: it opens where the admin is.
 */
export function previewTemplateOf(
  site: { readonly urlStrategy?: string; readonly preview?: string | null; readonly previews?: { readonly [locale: string]: string } } | undefined,
  locale: string | null,
  here: string = globalThis.location?.origin ?? "",
): string | null {
  if (site === undefined) return null;
  const perLocale = site.urlStrategy === "hostPerLocale" && locale !== null && site.previews !== undefined;
  const template = perLocale ? (site.previews?.[locale] ?? null) : (site.preview ?? null);
  if (template === null || !template.includes("{token}")) return null;
  return template.startsWith("/") ? here + template : template;
}

/** Whether a site has a preview address here at all (any of its locales, with a host per locale). */
export function previewsAnywhere(site: Parameters<typeof previewTemplateOf>[0]): boolean {
  return previewTemplateOf(site, null) !== null || Object.values(site?.previews ?? {}).some((t) => t.includes("{token}"));
}

// The site the person used last on this device, for a new tab. Kept per signed-in user in this browser; it names no content, so signing out keeps it.
const lastSiteKey = (user: string | null) => `aronia:last-site:${user ?? "-"}`;

export function readLastSite(user: string | null): string | null {
  try {
    return localStorage.getItem(lastSiteKey(user));
  } catch {
    return null;
  }
}

export function writeLastSite(user: string | null, site: string): void {
  try {
    localStorage.setItem(lastSiteKey(user), site);
  } catch {
    // Without storage a new tab begins as if it were the first.
  }
}
