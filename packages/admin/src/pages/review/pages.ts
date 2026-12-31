// The pages an entry under review shows on: its own before and after, those that use it one step out, and for one without
// either a published page that shows it (changesets.compare's `shownOn`); and the page the frames show, which stays while a
// newly picked entry's pages are read, and behind the text of an entry without one. Holds no rule: the addresses are the core's.
import { useQuery } from "@tanstack/react-query";
import { useMemo, useRef } from "react";
import { useApp, usePreviewTemplates, useSite } from "../../app.js";
import { entryPlaces } from "../../editor/preview/changesetPage.js";
import { previewOrigin, samePath, sitePath } from "../../editor/preview/link.js";
import { useI18n } from "../../i18n/i18n.js";
import type { EntryChange } from "../../model/changes.js";
import { addressOf, usesByEntry } from "../../model/uses.js";
import { publishedPlace, useChangesetComparison, type PublishedPlace } from "../compare/published.js";
import type { CompareSearch } from "../compare/search.js";
import type { EntryDiff } from "../changeset/decision.js";
import type { ReviewRow } from "./entries.js";

/** How many entries that use the selected one are looked at (one step out). */
export const USES_LIMIT = 50;

/** A page as the frames show it: its address on each side (null where it doesn't exist), and its site and locale where known. */
export interface ReviewPage {
  key: string;
  /** The address it is at: after, else before. */
  label: string;
  /** The entry the page is (null for the selected entry's own). */
  via: string | null;
  before: string | null;
  after: string | null;
  site: string | null;
  locale: string | null;
}

/** The page on the stage, the entry it was chosen for, and the preview address it is read at. */
export interface ShownPage extends ReviewPage {
  entry: string | null;
  linkLocale: string | null;
  template: string;
  origin: string;
}

/** Why an entry has no page on the stage: none shows it, or its page's site has no preview address here. */
export type NoPage = { why: "none" } | { why: "noPreview"; site: string };

/** Whether a page is at an address, on either side. */
function isAt(page: ReviewPage, path: string): boolean {
  return (page.after !== null && samePath(page.after, path)) || (page.before !== null && samePath(page.before, path));
}

/** A page the person went to inside a frame: shown on both sides. */
function pageAt(path: string, site: string | null, locale: string | null): ReviewPage {
  return { key: `path:${path}`, label: path, via: null, before: path, after: path, site, locale };
}

export interface ReviewPages {
  /** The selected entry's pages; null while they are read. */
  pages: ReviewPage[] | null;
  /** How many entries use the selected one without a page of their own. */
  withoutPage: number;
  /** The one of `pages` chosen (or where the person went); null while they are read and when there is none. */
  chosen: ReviewPage | null;
  /** What the frames show: the last page shown, for an entry without one. */
  shown: ShownPage | null;
  /** The selected entry has no page to show; null while that isn't known, and when it has one. */
  none: NoPage | null;
  /** A published changeset's page, with the address it moved from. */
  own: PublishedPlace | null;
  /** The selected entry's page is new: it has never been on the site, or has no page there now. Null while that is read. */
  isNew: boolean | null;
}

/**
 * The locale the review's page is read in: the locale of the change the person is on, else the first changed part's in
 * the changeset's order, else null (the site's default).
 */
export function reviewLocale(diff: EntryDiff | undefined, current: EntryChange | null): string | null {
  if (diff === undefined) return null;
  if (current !== null && current.part >= 0) {
    const locale = diff.parts[current.part]?.locale ?? null;
    if (locale !== null) return locale;
  }
  return diff.parts.find((p) => (p.changes.length > 0 || (p.conflicts?.length ?? 0) > 0) && p.locale !== null)?.locale ?? null;
}

/** `enabled`: this person may read previews here and the changeset has pages to compare. `locale`: the locale of the change the person is on. */
export function useReviewPages({ id, row, published, search, enabled, locale }: { id: string; row: ReviewRow | null; published: boolean; search: CompareSearch; enabled: boolean; locale: string | null }): ReviewPages {
  const { t } = useI18n();
  const { api } = useApp();
  const { sites } = useSite();
  const templateOf = usePreviewTemplates();
  const selected = row?.id ?? null;
  const down = row?.down ?? false;
  const places = useQuery({
    queryKey: ["compare-places", id, selected, down, locale],
    enabled: enabled && selected !== null && !published && row?.diff != null,
    retry: false,
    queryFn: () => entryPlaces(api, id, selected!, locale, down, row?.created === true),
  });
  const publishedOwn = useMemo(() => (row?.compared ? publishedPlace(row.compared) : null), [row]);
  const own = published ? publishedOwn : (places.data ?? null);
  const place = places.data ?? null;
  const isNew = row?.created === true || (published || !enabled || selected === null ? false : places.isPending ? null : place !== null && (place.neverLive || (place.before === null && place.after !== null)));
  const placeLocale = own?.locale ?? null;
  const uses = useQuery({
    queryKey: ["compare-uses", id, selected, published],
    enabled: enabled && selected !== null,
    retry: false,
    queryFn: () => api.call("entries.whereUsed", published ? { entry: selected!, published: true, limit: USES_LIMIT } : { entry: selected!, changeset: id, limit: USES_LIMIT }),
  });
  const read = !(enabled && selected !== null && ((!published && places.isPending) || uses.isPending));
  const { direct, withoutPage } = useMemo(() => {
    const out: ReviewPage[] = [];
    if (own && (own.before !== null || own.after !== null)) {
      out.push({ key: "own", label: own.after ?? own.before ?? "/", via: null, before: own.before, after: own.after, site: own.site, locale: own.locale });
    }
    const items = uses.data?.items ?? [];
    const beforeOf = (item: (typeof items)[number]) => item.summary?.url ?? item.from.sys.url ?? null;
    // Where the changeset has it; a published one's pages are where the site has them.
    const afterOf = (item: (typeof items)[number]) => (published ? beforeOf(item) : addressOf(item));
    const all = usesByEntry(items, placeLocale);
    const withPage = usesByEntry(items, placeLocale, (item) => (afterOf(item) ?? beforeOf(item)) !== null);
    for (const item of withPage.values()) {
      if (item.from.id === selected) continue;
      const [before, after] = [beforeOf(item), afterOf(item)].map((url) => (url === null ? null : sitePath(url))) as [string | null, string | null];
      out.push({ key: `use:${item.from.id}`, label: (after ?? before)!, via: item.summary?.title ?? item.from.sys.title ?? t("entry.untitled"), before, after, site: item.summary?.site ?? null, locale: item.summary?.locale ?? null });
    }
    return { direct: out, withoutPage: [...all.keys()].filter((key) => !withPage.has(key) && key !== selected).length };
  }, [own, uses.data, placeLocale, selected, published, t]);
  // Neither a page nor a use with one: the published page the core names for it, asked only then.
  const asksShownOn = enabled && selected !== null && read && direct.length === 0;
  const comparison = useChangesetComparison(id, asksShownOn);
  const shownOn = row?.compared?.shownOn ?? comparison.data?.entries.find((e) => e.entry === selected)?.shownOn ?? null;
  const waits = asksShownOn && shownOn === null && comparison.error === null && !comparison.data?.complete;
  const pages = useMemo(
    () => (!read || waits ? null : shownOn && direct.length === 0 ? [{ key: `use:${shownOn.entry}`, label: shownOn.path, via: shownOn.title ?? t("entry.untitled"), before: shownOn.path, after: shownOn.path, site: shownOn.site, locale: shownOn.locale }] : direct),
    [read, waits, shownOn, direct, t],
  );

  // The address's page, else the entry's first.
  const chosen = useMemo(() => {
    if (!enabled || pages === null) return null;
    if (search.path !== undefined) return pages.find((p) => isAt(p, search.path!)) ?? pageAt(search.path, search.site ?? own?.site ?? null, search.locale ?? null);
    return pages[0] ?? null;
  }, [enabled, pages, search.path, search.site, search.locale, own]);

  const resolve = (page: ReviewPage, entry: string | null, site: string | null, locale: string | null): ShownPage | null => {
    if (site === null) return null;
    const linkLocale = sites.find((s) => s.id === site)?.urlStrategy === "hostPerLocale" ? locale : null;
    const template = templateOf(site, linkLocale);
    const origin = template ? previewOrigin(template) : null;
    return template === null || origin === null ? null : { ...page, entry, site, locale, linkLocale, template, origin };
  };
  const kept = useRef<ShownPage | null>(null);
  let none: NoPage | null = null;
  if (!enabled) none = { why: "none" };
  else if (chosen !== null) {
    const site = chosen.site ?? search.site ?? own?.site ?? sites[0]?.id ?? null;
    const next = resolve(chosen, selected, site, chosen.locale ?? search.locale ?? placeLocale);
    if (next !== null) kept.current = next;
    else none = site === null ? { why: "none" } : { why: "noPreview", site };
  } else if (pages !== null) none = { why: "none" };
  else if (kept.current !== null && search.path !== undefined && !isAt(kept.current, search.path)) {
    // Where the person goes inside a frame while the entry's pages are read.
    kept.current = resolve(pageAt(search.path, null, null), kept.current.entry, search.site ?? kept.current.site, kept.current.locale) ?? kept.current;
  }
  return { pages, withoutPage, chosen, shown: kept.current, none, own: published ? publishedOwn : null, isNew };
}
