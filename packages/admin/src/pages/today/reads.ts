// What the panel's Today tab reads (docs/spec/13-admin.md#today). Each list is read once and goes on a page at a time.
// Only what waits for the person is read while the tab isn't shown. A list is read again when the window gets the focus, when
// something changes it here (components/refresh.ts) and when the tab is shown again. Only the person's own changesets are read by
// themselves, while an editor has one: what the editor does with it shows here.
import { useInfiniteQuery, useQueries, useQueryClient } from "@tanstack/react-query";
import { useCallback, useEffect, useMemo, useRef, useState } from "react";
import type { AuthoringInput, AuthoringResult } from "@aronia-cms/client/authoring";
import { mayRun, useAccess, useApp, useIsMe, useSite } from "../../app.js";
import { returnedOf } from "../../model/review.js";
import { mayChangeSomewhere } from "../../model/rights.js";
import { needsDetail, sortChangesets, type Changeset, type Detail, type Entry, type Sorted } from "../../model/today.js";

/** The entry somebody goes on writing in: not one the changeset deletes, which its review shows. */
function goesOnIn(entries: AuthoringResult<"changesets.get">["entries"]): Detail["first"] {
  const first = entries?.find((e) => !e.changes.some((c) => c.kind === "delete"));
  return first ? { id: first.id, locale: first.parts?.find((p) => p.locale !== null)?.locale ?? null } : null;
}

/** How many rows a section shows at first, and how many more each time. */
export const FIRST_ROWS = 5;
export const MORE_ROWS = 10;
const PAGE = 10;
/** The person's own changesets are sorted into sections here, so nearly all of them come at once. */
const MINE_PAGE = 50;
/** How many pages a list reads by itself while what it read has too little to show. */
const BY_ITSELF = 3;

export interface Listed<T> {
  /** Everything read so far. */
  items: readonly T[];
  more: boolean;
  /** Not read yet. */
  pending: boolean;
  error: unknown;
  fetching: boolean;
  next: () => void;
}

/** How often what an editor has is read again. */
const FOLLOW_MS = 30_000;
const isWithEditor = (item: Changeset) => item.state === "in_review" || item.state === "approved";

/** changesets.list for a section, those that touch the chosen site. `follows`: read again by itself while an editor has one of them. */
export function useChangesets(key: string, input: AuthoringInput<"changesets.list">, enabled: boolean, limit = PAGE, follows = false): Listed<Changeset> {
  const { api } = useApp();
  const { scope, ready } = useSite();
  const off = useOff("changesets.list");
  const query = useInfiniteQuery({
    queryKey: ["changesets", "today", key, scope],
    enabled: enabled && ready && off === false,
    initialPageParam: null as string | null,
    queryFn: ({ pageParam }) => api.call("changesets.list", { ...input, ...(scope ? { site: scope } : {}), limit, ...(pageParam ? { after: pageParam } : {}) }),
    getNextPageParam: (page) => page.next,
    refetchInterval: (read) => (follows && read.state.data?.pages.some((p) => p.items.some(isWithEditor)) ? FOLLOW_MS : false),
  });
  return useListed(query, off === true);
}

/** The person's unpublished edits in the shared draft, by entries.find's status: `draft` isn't on the site, `changed` is. */
export function useMyEntries(status: "draft" | "changed", enabled: boolean): Listed<Entry> {
  const { api } = useApp();
  const { ready } = useSite();
  const off = useOff("entries.find");
  const query = useInfiniteQuery({
    queryKey: ["entries", "today", status],
    enabled: enabled && ready && off === false,
    initialPageParam: null as string | null,
    // entries.find's `site` leaves out the shared entries, which belong to every site: the other sites' are left out here.
    queryFn: ({ pageParam }) => api.call("entries.find", { editedBy: "me", status, sort: "-updatedAt", limit: PAGE * 2, ...(pageParam ? { cursor: pageParam } : {}) }),
    getNextPageParam: (page) => page.next,
  });
  return useListed(query, off === true);
}

/** What should be off the site by now and isn't, for somebody who can do something about it. */
export function useFailedTakedowns(enabled: boolean): Listed<Entry> {
  const { api } = useApp();
  const access = useAccess().data;
  const { ready } = useSite();
  const off = useOff("entries.find");
  const may = mayRun(access, "entries.setPublishUntil");
  const query = useInfiniteQuery({
    queryKey: ["entries", "today", "takedowns"],
    enabled: enabled && ready && off === false && may,
    initialPageParam: null as string | null,
    queryFn: ({ pageParam }) => api.call("entries.find", { publishUntilFailed: true, sort: "-updatedAt", limit: PAGE, ...(pageParam ? { cursor: pageParam } : {}) }),
    getNextPageParam: (page) => page.next,
  });
  const listed = useListed(query, off === true || !may);
  return { ...listed, items: listed.items.filter((e) => mayChangeSomewhere(access, e.site, e.type, "content.publish")) };
}

/** Whether the person may not read a list at all, which then is as if it were empty; null until that is known. */
function useOff(operation: string): boolean | null {
  const access = useAccess();
  return access.isPending ? null : !mayRun(access.data, operation);
}

interface Pages<T> {
  data: { pages: readonly { items: readonly T[] }[] } | undefined;
  isPending: boolean;
  isError: boolean;
  error: unknown;
  hasNextPage: boolean;
  isFetchingNextPage: boolean;
  fetchNextPage: () => unknown;
}

function useListed<T>({ data, isPending, isError, error, hasNextPage, isFetchingNextPage, fetchNextPage }: Pages<T>, off: boolean): Listed<T> {
  const items = useMemo(() => data?.pages.flatMap((p) => p.items) ?? [], [data]);
  const next = useCallback(() => {
    if (hasNextPage && !isFetchingNextPage) void fetchNextPage();
  }, [hasNextPage, isFetchingNextPage, fetchNextPage]);
  return { items, more: hasNextPage, pending: isPending && !off, error: isError ? error : null, fetching: isFetchingNextPage, next };
}

/**
 * How many rows of a section show. Show more asks for more of them, and reads on where they aren't here yet; a list whose
 * pages have little of what the section shows reads a few pages by itself.
 */
export function useRows(have: number, more: boolean, fetching: boolean, failed: boolean, next: () => void): { shown: number; showMore: () => void; hasMore: boolean } {
  const [shown, setShown] = useState(FIRST_ROWS);
  const [reads, setReads] = useState(0);
  const short = have < shown && more && !fetching && !failed && reads < BY_ITSELF;
  useEffect(() => {
    if (!short) return;
    setReads((n) => n + 1);
    next();
  }, [short, next]);
  return {
    shown,
    hasMore: have > shown || more,
    showMore: () => {
      setShown(Math.min(shown, Math.max(have, FIRST_ROWS)) + MORE_ROWS);
      setReads(0);
      if (failed) next();
    },
  };
}

/** What changesets.get says of each of these, as the changeset's own page keeps it. */
function useDetails(items: readonly Changeset[], enabled: boolean): (id: string) => Detail | "unknown" | undefined {
  const { api } = useApp();
  const ids = [...new Set(items.filter(needsDetail).map((c) => c.id))];
  const answers = useQueries({
    queries: ids.map((id) => ({ queryKey: ["changeset", id, "get"], enabled, staleTime: 30_000, queryFn: () => api.call("changesets.get", { changeset: id }) })),
  });
  const found = new Map<string, Detail | "unknown" | undefined>();
  ids.forEach((id, i) => {
    const answer = answers[i];
    const got = answer?.data;
    found.set(
      id,
      got
        ? {
            requested: got.review?.requested ? { by: got.review.requested.by, at: got.review.requested.at } : null,
            returned: got.review ? returnedOf(got) : null,
            first: goesOnIn(got.entries),
            entries: got.entries?.length ?? 0,
            approvers: got.review?.approvers ?? null,
          }
        : answer?.isError
          ? "unknown"
          : undefined,
    );
  });
  return (id) => (found.has(id) ? found.get(id) : "unknown");
}

/** A value kept while it is being read again or read further, for the same site: null until it was known once. */
export function useKept<T>(known: boolean, value: T): T | null {
  const { scope } = useSite();
  const kept = useRef<{ scope: string | null; value: T } | null>(null);
  if (known) kept.current = { scope, value };
  return kept.current?.scope === scope ? kept.current.value : null;
}

export interface Waiting {
  list: Listed<Changeset>;
  items: readonly Changeset[];
  detailOf: (id: string) => Detail | "unknown" | undefined;
  /** Some of them can't be placed until more is read. */
  deciding: boolean;
  /** How many wait, for the tab: null for none or while it isn't known, with a plus when there are more. */
  count: string | null;
}

/** The reviews this person can give, without those they asked for themselves. Read with the frame, for the number on the panel's button and its tab. */
export function useWaiting(enabled: boolean): Waiting {
  const access = useAccess();
  const isMe = useIsMe();
  const list = useChangesets("waiting", { awaitingMyReview: true }, enabled && (access.data?.approve ?? false));
  const detailOf = useDetails(list.items, enabled);
  const { waiting, deciding } = sortChangesets(list.items, [], detailOf, isMe);
  const count = useKept(!deciding, waiting.length === 0 ? null : `${waiting.length}${list.more ? "+" : ""}`);
  return { list, items: waiting, detailOf, deciding, count };
}

/** Once an editor approved, published or sent back what they had, the lists and the page that show it are read again. */
function useMovedOn(mine: readonly Changeset[], known: boolean): void {
  const client = useQueryClient();
  const before = useRef<ReadonlyMap<string, string>>(new Map());
  const states = known ? mine.map((c) => `${c.id} ${c.state}`).join() : null;
  useEffect(() => {
    if (states === null) return;
    const now = new Map(mine.map((c) => [c.id, c.state]));
    const moved = [...before.current].filter(([id, state]) => (state === "in_review" || state === "approved") && now.get(id) !== state).map(([id]) => id);
    before.current = now;
    if (moved.length === 0) return;
    for (const id of moved) void client.invalidateQueries({ queryKey: ["changeset", id, "get"] });
    for (const list of ["progress", "scheduled", "published"]) void client.invalidateQueries({ queryKey: ["changesets", "today", list] });
    void client.invalidateQueries({ queryKey: ["changesets", "of-entry"] });
  }, [client, states]);
}

/** The person's own changesets that aren't finished, whether they made them or wrote to them, sorted with the reviews. */
export function useMine(waiting: Waiting, enabled: boolean): { owned: Listed<Changeset>; authored: Listed<Changeset>; sorted: Sorted; detailOf: Waiting["detailOf"] } {
  const isMe = useIsMe();
  const owned = useChangesets("owned", { owner: "me", finished: false }, enabled, MINE_PAGE, true);
  const authored = useChangesets("authored", { author: "me", finished: false }, enabled, MINE_PAGE, true);
  const mine = [...owned.items, ...authored.items].sort((a, b) => b.updatedAt.localeCompare(a.updatedAt));
  useMovedOn(mine, !owned.pending && !authored.pending);
  const more = useDetails(mine, enabled);
  const detailOf = (id: string) => (waiting.items.some((c) => c.id === id) || waiting.list.items.some((c) => c.id === id) ? waiting.detailOf(id) : more(id));
  return { owned, authored, sorted: sortChangesets(waiting.list.items, mine, detailOf, isMe), detailOf };
}
