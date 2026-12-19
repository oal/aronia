// A site's mark (docs/spec/13-admin.md#structure): its favicon, from the origin sites.list gives it, or else a letter tile
// in one of eight tints (`--site-1` … `--site-8` in styles.css), picked from the site's id so a site has the same colour
// in every tab and on every machine.

/** The number of site tints (`--site-N-soft`, `--site-N-ink` and `--site-N-rail` in styles.css). */
export const SITE_TINTS = 8;

/** A site's tint, 1 to 8, from its id (FNV-1a over its UTF-16 code units). */
export function siteTint(id: string): number {
  let hash = 0x811c9dc5;
  for (let i = 0; i < id.length; i++) {
    hash ^= id.charCodeAt(i);
    hash = Math.imul(hash, 0x01000193) >>> 0;
  }
  return (hash % SITE_TINTS) + 1;
}

const LETTER = /[\p{L}\p{N}]/u;

/** A word's first letter or digit (a whole code point), or null when it has none. */
function firstLetter(word: string): string | null {
  return Array.from(word).find((c) => LETTER.test(c)) ?? null;
}

/**
 * A site's letters from its name (`siteLabel`): the first letter of its first two words ("City Museum" → "CM"), else of
 * its one word ("Library" → "L", "events.example.org" → "E"), upper-cased. Words are what whitespace separates; one
 * without a letter or digit doesn't count.
 */
export function siteLetters(label: string): string {
  const letters = label
    .split(/\s+/u)
    .map(firstLetter)
    .filter((l): l is string => l !== null)
    .slice(0, 2)
    .join("");
  return letters.toUpperCase() || "?";
}

/** A site as sites.list gives it, as far as its mark goes. */
export interface MarkedSite {
  readonly id: string;
  readonly origin: string | null;
  readonly locales?: readonly string[];
  readonly origins?: { readonly [locale: string]: string };
}

/**
 * Where a site's favicon is looked for: its origin (the default locale's with a host per locale), else its first locale's
 * that has one; null when none is configured here, or it doesn't parse.
 */
export function markOrigin(site: MarkedSite): string | null {
  const origin = site.origin ?? (site.locales ?? []).map((l) => site.origins?.[l]).find((o) => o !== undefined) ?? null;
  if (origin === null) return null;
  try {
    const url = new URL(origin);
    return url.protocol === "https:" || url.protocol === "http:" ? url.origin : null;
  } catch {
    return null;
  }
}
