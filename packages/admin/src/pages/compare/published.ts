// A published changeset compared on its pages (M24-B2, docs/spec/13-admin.md#comparing-on-the-pages-m24): what the compare
// route reads of it. Its entries come from changesets.compare (every page of it), each with its kind, its parts' before and
// after versions, whether it was changed again since and whether a replaced version is missing; its own page from the
// entry's pages there (both sides at today's address, a page it took down at its last one); its field changes from
// entries.diff between the two versions of each part (from nothing for a part it created). Holds no rule: what the
// versions and addresses are is the core's.
import { useInfiniteQuery, useQueries } from "@tanstack/react-query";
import { useEffect, useMemo } from "react";
import type { AuthoringResult } from "@aronia-cms/client/authoring";
import { useApp } from "../../app.js";
import type { EntryDiff } from "../changeset/decision.js";

export type Comparison = AuthoringResult<"changesets.compare">;
export type ComparedEntry = Comparison["entries"][number];

/** How many entries each changesets.compare call reads: the route loads them all, page after page. */
export const COMPARE_PAGE_SIZE = 200;

/** Every page of changesets.compare for a changeset, read one after another, as one. */
export function useChangesetComparison(id: string, enabled: boolean) {
  const { api } = useApp();
  const pages = useInfiniteQuery({
    queryKey: ["changeset", id, "compare"],
    enabled,
    queryFn: ({ pageParam }) => api.call("changesets.compare", { changeset: id, limit: COMPARE_PAGE_SIZE, ...(pageParam === null ? {} : { cursor: pageParam }) }),
    initialPageParam: null as string | null,
    getNextPageParam: (page) => page.next ?? null,
    staleTime: 60_000,
  });
  useEffect(() => {
    if (pages.hasNextPage && !pages.isFetchingNextPage && !pages.isError) void pages.fetchNextPage();
  }, [pages]);
  const data = useMemo(() => {
    const all = pages.data?.pages ?? [];
    if (all.length === 0) return undefined;
    const last = all[all.length - 1]!;
    return { ...last, entries: all.flatMap((p) => p.entries), complete: !last.next };
  }, [pages.data]);
  return { data, error: pages.error, isPending: enabled && pages.isPending };
}

/** Whether the changeset took the entry's page down: its After has none. */
export function isTakenDown(entry: Pick<ComparedEntry, "kind">): boolean {
  return entry.kind === "deleted" || entry.kind === "unpublished";
}

/**
 * What the entry is as the changeset published it: each part's locale and the version it published (none for a part it took
 * down). A tick bound to it stays as long as the changeset is (published, it doesn't change).
 */
export function publishedFingerprint(entry: Pick<ComparedEntry, "parts" | "kind">): string {
  return [entry.kind, ...entry.parts.map((p) => `${p.locale ?? "-"}@${p.after ?? "-"}`).sort()].join(",");
}

/** The entry's own page on both sides: today's address (a page taken down at its last one), none before for a page it created. */
export interface PublishedPlace {
  site: string;
  locale: string;
  before: string | null;
  after: string | null;
  /** The address it had before the changeset moved or renamed it, if it did. */
  previous: string | null;
}

export function publishedPlace(entry: ComparedEntry): PublishedPlace | null {
  const page = entry.pages.find((p) => p.path !== null) ?? entry.pages.find((p) => p.previousPath !== null);
  if (!page) return null;
  const at = page.path ?? page.previousPath;
  return {
    site: page.site,
    locale: page.locale,
    before: entry.kind === "created" ? null : at,
    after: isTakenDown(entry) ? null : at,
    previous: page.path !== null ? page.previousPath : null,
  };
}

/** A part's field changes, before to after, as entries.diff reads them (from nothing where the changeset created the part). */
export function usePublishedDiff(entry: ComparedEntry | null): { diff: EntryDiff | null; pending: boolean; /** Reads the parts that couldn't be read again; null when none failed. */ retry: (() => void) | null } {
  const { api } = useApp();
  const parts = entry === null ? [] : entry.parts.filter((p) => p.after !== null);
  const reads = useQueries({
    queries: parts.map((part) => ({
      queryKey: ["entry", entry!.entry, "diff", part.before ?? "none", part.after],
      queryFn: () => api.call("entries.diff", { entry: entry!.entry, from: part.before ?? "none", to: part.after! }),
      staleTime: Number.POSITIVE_INFINITY,
      retry: false,
    })),
  });
  const pending = reads.some((r) => r.isPending);
  // Worked out again only when a read's answer changes (the array useQueries returns is new each render).
  const stamp = reads.map((r) => r.dataUpdatedAt).join(",");
  const diff = useMemo((): EntryDiff | null => {
    if (entry === null) return null;
    const changes: EntryDiff["changes"] = [];
    if (entry.kind === "deleted") changes.push({ kind: "delete", locale: null });
    else if (entry.kind === "unpublished") changes.push({ kind: "unpublish", locale: null });
    else {
      if (entry.kind === "moved") changes.push({ kind: "move", locale: null });
      for (const part of entry.parts) if (part.after === null) changes.push({ kind: "unpublish", locale: part.locale });
    }
    const read = reads.flatMap((r) => r.data?.parts ?? []).map((p) => ({ locale: p.locale, changes: p.changes, conflicts: [] }));
    return { entry: entry.entry, type: entry.type, title: entry.title, created: entry.kind === "created", parts: read, changes, visibility: null };
  }, [entry, stamp]);
  const failed = reads.filter((r) => r.isError);
  return { diff, pending, retry: failed.length > 0 ? () => failed.forEach((r) => void r.refetch()) : null };
}

/** The changed paths of an entry's parts, each once (its outline's); none for an entry whose changes aren't read. */
export function changedPathsOf(diff: EntryDiff | null | undefined): string[] | undefined {
  if (!diff || diff.parts.length === 0) return undefined;
  const paths = new Set<string>();
  for (const part of diff.parts) for (const change of part.changes) paths.add(change.path);
  return paths.size > 0 ? [...paths] : undefined;
}
