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

/** The name the admin gives a site: its origin's host (the default locale's, with a host per locale), else its id. */
export function siteLabel(site: { readonly id: string; readonly origin: string | null }): string {
  return site.origin !== null ? hostOf(site.origin) : site.id;
}

/**
 * Where a site (a locale of it, with a host per locale) is previewed, as sites.list gives it: a URL with `{token}` where the
 * preview token goes, or null when the site has no preview here. A template that is a path alone is the standard route of a
 * site the host renders on the CMS's own address: it opens where the admin is.
 */
export function previewTemplateOf(
  site: { readonly preview?: string | null; readonly previews?: { readonly [locale: string]: string } } | undefined,
  locale: string | null,
  here: string = globalThis.location?.origin ?? "",
): string | null {
  const template = (locale !== null ? site?.previews?.[locale] : undefined) ?? site?.preview ?? null;
  if (template === null || !template.includes("{token}")) return null;
  return template.startsWith("/") ? here + template : template;
}
