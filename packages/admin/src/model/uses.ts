// Where an entry is used, each referring entry once (docs/spec/13-admin.md#preview): `entries.whereUsed` answers a row
// per reference and per referring part's locale (an entry's invariant row first, then its locales in order), so a page
// that uses the entry in two locales comes twice. The row the admin shows for it is the one in the form's locale (for an
// entry without locales of its own, the one it was opened from, else the site's default), else
// an invariant one (no locale), else the first the core gave.

/** The part of a where-used row the choice reads. */
export interface UsedBy {
  from: { id: string };
  locale: string | null;
}

function rank(row: UsedBy, locale: string | null): number {
  if (row.locale === locale) return 0;
  return row.locale === null ? 1 : 2;
}

/**
 * Each referring entry once, in the order the core first gives it, as its row in `locale` (the form's), else its
 * invariant row, else its first. `keep` leaves rows out before choosing (a row without an address, for the preview).
 */
export function usesByEntry<T extends UsedBy>(rows: readonly T[], locale: string | null, keep: (row: T) => boolean = () => true): Map<string, T> {
  const chosen = new Map<string, T>();
  for (const row of rows) {
    if (!keep(row)) continue;
    const before = chosen.get(row.from.id);
    if (before === undefined || rank(row, locale) < rank(before, locale)) chosen.set(row.from.id, row);
  }
  return chosen;
}

/** The address a where-used row gives the entry that refers: the layer's, else its reference's where the summary's locale has none at all, or null. */
export function addressOf(row: { from: { sys: { url?: string | null } }; summary?: { url?: string | null; address?: string | null } | null }): string | null {
  // Published in the summary's locale and without an address: the layer takes it down.
  if (row.summary?.url && !row.summary.address) return null;
  return row.summary?.address ?? row.from.sys.url ?? null;
}
