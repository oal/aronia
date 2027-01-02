// Which comments are read again for what the live stream said, and how often (docs/spec/15-comments.md#in-the-admin). A refresh is a call for
// each page of the site's list that is read, and one or a few for the page's entries: never one for each entry.
import { useQueryClient } from "@tanstack/react-query";
import { useCallback, useEffect, useRef } from "react";
import type { LiveHint } from "../live/events.js";
import { DRAFT_ONLY } from "../live/invalidate.js";
import { LISTS_MS, useHints } from "../live/LiveProvider.js";
import { sameId } from "../model/review.js";

export type Read = "site" | "page";

/** A deleted entry takes its comments out of every list, and one that is back brings them. */
const WHOLE_ENTRY: ReadonlySet<string> = new Set(["entry.deleted", "entry.restored"]);

/**
 * What changes which entries a reader has, or what a layer holds, with no event of its own for the entry: a new entry goes live with its
 * changeset, or goes with it, and a draft taken out of a changeset leaves the text there as it was.
 */
const WHOLE_CHANGESET: ReadonlySet<string> = new Set(["changeset.published", "changeset.abandoned", "changeset.entryRemoved"]);

/** How long a first read is waited for before looking again. */
const FIRST_MS = 500;

/**
 * What of the comments a hint can have changed. A comment's own event (one for each that a publish resolves or an abandoned changeset lets
 * go of): both lists. A change to an entry on the page: whether the quoted words are still there, which only the page's tell. A save is
 * its own layer's alone.
 */
export function staleComments(hints: readonly LiveHint[], { entries, changeset }: { entries: readonly string[]; changeset: string | null }): ReadonlySet<Read> {
  const stale = new Set<Read>();
  for (const hint of hints) {
    if (hint.kind !== "change") continue;
    if (hint.type.startsWith("comment.") || WHOLE_ENTRY.has(hint.type) || WHOLE_CHANGESET.has(hint.type)) stale.add("site").add("page");
    else if (hint.type.startsWith("entry.") && entries.some((id) => sameId(id, hint.entry)) && (!DRAFT_ONLY.has(hint.type) || sameId(hint.changeset, changeset))) stale.add("page");
  }
  return stale;
}

/** Reads the comments again when they may have changed: at once, and then at most every few seconds. */
export function useLiveComments(shown: { entries: readonly string[]; changeset: string | null }): void {
  const client = useQueryClient();
  const waiting = useRef(new Set<Read>());
  const timer = useRef<ReturnType<typeof setTimeout> | undefined>(undefined);
  const last = useRef(Number.NEGATIVE_INFINITY);
  const read = useCallback(() => {
    // A first read under way may have been answered from before the change, and isn't started again by what comes now.
    if (client.isFetching({ queryKey: ["comments"], predicate: (query) => query.state.data === undefined }) > 0) {
      timer.current = setTimeout(read, FIRST_MS);
      return;
    }
    timer.current = undefined;
    last.current = Date.now();
    const site = waiting.current.has("site");
    waiting.current.clear();
    // With the site's list goes the one comment that is in no list.
    void client.invalidateQueries({ queryKey: site ? ["comments"] : ["comments", "page"] });
  }, [client]);
  // (After something was missed the stream's own reader reads everything.)
  useHints(
    (hint) => staleComments([hint], shown).size > 0,
    (hints) => {
      for (const what of staleComments(hints, shown)) waiting.current.add(what);
      if (waiting.current.size > 0) timer.current ??= setTimeout(read, Math.max(0, last.current + LISTS_MS - Date.now()));
    },
  );
  useEffect(() => () => clearTimeout(timer.current), []);
}
