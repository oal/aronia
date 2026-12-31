// The page a changeset's Preview opens at, shared by the changeset's page and the assistant's
// changeset card: in the changeset's order, the first of its first 20
// entries on a site with a preview address and with an address there (`sys.address`),
// else the front page of the first such entry's site. Entries the changeset deletes have no page in it and are stepped over, and one that can't be read (gone
// since, or not this person's to read) is no page either, rather than the end of the lookup. The entries are read a few
// at a time, not one after another.
import type { AuthoringClient } from "@aronia-cms/client/authoring";
import { neverPublished } from "../../model/onlyIn.js";
import { sitePath } from "./link.js";

/** How many of a changeset's entries Preview looks at for a page to open, and how many it reads at once. */
const PREVIEW_LOOKS = 20;
const PREVIEW_AT_ONCE = 5;

/** `fn` over `items`, at most `limit` at once; the results in the items' order. */
async function inParallel<T, R>(items: readonly T[], limit: number, fn: (item: T) => Promise<R>): Promise<R[]> {
  const results = new Array<R>(items.length);
  let next = 0;
  const worker = async () => {
    while (next < items.length) {
      const at = next++;
      results[at] = await fn(items[at]!);
    }
  };
  await Promise.all(Array.from({ length: Math.min(limit, items.length) }, worker));
  return results;
}

export interface PreviewPage {
  site: string;
  path: string;
  locale: string | null;
}

/** The entries of a changeset that can have a page in it, in its order: those it deletes are left out. */
export function entriesWithPages(entries: readonly { entry: string; changes: readonly { kind: string }[] }[]): string[] {
  return entries.filter((e) => !e.changes.some((c) => c.kind === "delete")).map((e) => e.entry);
}

/**
 * Where a changeset's preview opens, or why it can't: `nothing` (no entries) or `noSite` (none of them is on a site that
 * `previews`: one with a preview address here; every site when left out).
 */
export async function changesetPreviewPage(
  api: AuthoringClient,
  changeset: string,
  entries: readonly string[],
  previews: (site: string) => boolean = () => true,
): Promise<PreviewPage | "nothing" | "noSite"> {
  const look = async (id: string) => {
    const entry = await api.call("entries.get", { entry: id, changeset }).catch(() => null);
    const site = entry?.sys.site;
    if (!entry || !site || !previews(site)) return null;
    const url = entry.sys.address ?? null;
    return { site, locale: entry.locale ?? null, path: url === null ? null : sitePath(url) };
  };
  const pages = await inParallel(entries.slice(0, PREVIEW_LOOKS), PREVIEW_AT_ONCE, look);
  const found = pages.find((page) => page !== null && page.path !== null) ?? null;
  if (found !== null && found.path !== null) return { site: found.site, path: found.path, locale: found.locale };
  const fallback = pages.find((page) => page !== null) ?? null;
  if (fallback === null) return entries.length > 0 ? "noSite" : "nothing";
  return { site: fallback.site, locale: fallback.locale, path: "/" };
}

/**
 * An entry's own page on both sides of a changeset (its review, M24): its site and locale, its address as
 * published now (`before`; null when it has none: created in the changeset, or never published) and in the changeset's
 * stack (`after`; its `sys.address` there, null when the changeset takes it down or
 * deletes it, or it has no page). `neverLive`: it has never been on the site. Null when the entry belongs to no site, or can't be read on either side. `created`: the
 * changeset creates the entry, so nothing published is read.
 */
export interface EntryPlaces {
  site: string;
  locale: string | null;
  before: string | null;
  after: string | null;
  neverLive: boolean;
}

type PlaceAnswer = { locale: string | null } | null;

/**
 * Whether an entries.get answer is in the locale asked for. The Authoring API names the locale it read, and a host
 * that has no page or variant in that locale may answer in a fallback language instead; that is not this locale's page.
 */
function inLocale(entry: PlaceAnswer, locale: string | null): boolean {
  if (entry === null) return false;
  if (locale === null) return true;
  return entry.locale === locale;
}

export async function entryPlaces(api: AuthoringClient, changeset: string, entry: string, locale: string | null, takenDown: boolean, created = false): Promise<EntryPlaces | null> {
  // An entry the changeset creates has nothing published: it isn't asked for (it would only be a 404).
  const [readInChangeset, readPublished] = await Promise.all([
    api.call("entries.get", { entry, changeset, ...(locale ? { locale } : {}) }).catch(() => null),
    created ? Promise.resolve(null) : api.call("entries.get", { entry, ...(locale ? { locale } : {}) }).catch(() => null),
  ]);
  const inChangeset = inLocale(readInChangeset, locale) ? readInChangeset : null;
  const published = inLocale(readPublished, locale) ? readPublished : null;
  const site = inChangeset?.sys.site ?? published?.sys.site ?? null;
  if (site === null || site === undefined) return null;
  const at = inChangeset?.locale ?? published?.locale ?? locale ?? null;
  const before = published && published.sys.status !== "unpublished" && published.sys.url ? sitePath(published.sys.url) : null;
  let after: string | null = null;
  if (!takenDown && inChangeset) {
    const url = inChangeset.sys.address ?? null;
    after = url === null ? null : sitePath(url);
  }
  return { site, locale: at, before, after, neverLive: created || (published !== null && neverPublished(published)) };
}
