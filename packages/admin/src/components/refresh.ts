// After a change to a changeset or to what is published (an entry added, removed or published, a changeset scheduled,
// published or abandoned), every query that shows it is read again: the changeset's page, the lists, the Today tab, the
// banner, the content lists, the library, the tree's keyed lists and open pickers.
import { queryOptions, useQuery, useQueryClient, type QueryClient, type QueryKey } from "@tanstack/react-query";
import { useEffect, useRef } from "react";

// `["editor"]`, the read an entry's form opens from, is not here: the page hides the form while that is read again, and drops it
// where the read fails. The open form reads its entry itself (`touchesForm`).
const SHOWN_EVERYWHERE: readonly (readonly string[])[] = [["changesets"], ["entries"], ["assets"], ["content"], ["picker"], ["editor-locale"], ["where-used"], ["palette"], ["entry-title"], ["statistics"]];

export async function refreshAfterChange(client: QueryClient, changeset: string | null): Promise<void> {
  // (Of another's change the comments hear for themselves: `comments/live.ts`.)
  await Promise.all([refreshContent(client, changeset), client.invalidateQueries({ queryKey: ["comments"] })]);
}

/** As `refreshAfterChange`, for a change the live stream told of. */
export async function refreshContent(client: QueryClient, changeset: string | null): Promise<void> {
  await Promise.all([
    ...SHOWN_EVERYWHERE.map((queryKey) => client.invalidateQueries({ queryKey })),
    ...(changeset ? [client.invalidateQueries({ queryKey: ["changeset", changeset] })] : []),
  ]);
}

// The count is a query under `["content"]`, which `refreshAfterChange` invalidates and the app's root keeps observed:
// invalidating it runs its query function and adds one. So every caller of `refreshAfterChange` counts, as do the live
// stream's entry and changeset events and its "read everything", and the direct invalidations of `["content"]` in
// NewEntry, PageTree and ContentTree. The only place that leaves it out is typing's list read (`LiveProvider`).
let changes = 0;
const changeCount = queryOptions({
  queryKey: ["content", "change-count"],
  queryFn: () => ++changes,
  initialData: () => changes,
  staleTime: Infinity,
  gcTime: Infinity,
  networkMode: "always",
});

/** Keeps the count going while nothing shows it, and draws nothing again. */
export const useCountChanges = (): void => void useQuery({ ...changeCount, notifyOnChangeProps: [] });

/** A number that goes up when content, a changeset or what is published may have changed. */
export const useChangeCount = (): number => useQuery(changeCount).data;

/** Whether a query is the change count: both parts of its key. */
export function isChangeCount({ queryKey }: { queryKey: QueryKey }): boolean {
  return queryKey[0] === "content" && queryKey[1] === "change-count";
}

/**
 * Once an editor approved, published or sent back what they had, everything that shows it is read again, whichever list or note
 * learned of it first. `held`: the changesets as they were last read, null until they are; `of`: what they are read for.
 */
export function useMovedOn(held: readonly { id: string; state: string }[] | null, of = ""): void {
  const client = useQueryClient();
  const before = useRef<{ of: string; states: ReadonlyMap<string, string> }>({ of, states: new Map() });
  const states = held === null ? null : held.map((c) => `${c.id} ${c.state}`).join();
  useEffect(() => {
    if (held === null) return;
    const now = new Map(held.map((c) => [c.id, c.state]));
    const was = before.current.of === of ? before.current.states : new Map<string, string>();
    before.current = { of, states: now };
    for (const [id, state] of was) if ((state === "in_review" || state === "approved") && now.get(id) !== state) void refreshAfterChange(client, id);
  }, [client, states, of]);
}
