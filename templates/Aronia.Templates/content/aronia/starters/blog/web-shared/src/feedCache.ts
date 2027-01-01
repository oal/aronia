import { localeFromHost, type Site } from "@aronia-cms/client";

/**
 * Whether a feed request came to one of the site's configured origins: then its absolute links name that origin and the
 * answer may be cached. Without an origin, or on any other host, the answer is no-store.
 */
export function isFeedCacheable(site: Site | null | undefined, url: string | URL): boolean {
  return site !== null && site !== undefined && localeFromHost(url, { origins: site.origins }) !== null;
}
