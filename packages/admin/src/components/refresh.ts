// After a change to a changeset or to what is published (an entry added, removed or published, a changeset scheduled,
// published or abandoned), every query that shows it is read again: the changeset's page, the lists, the Today tab, the
// banner, the content lists, the library, the tree's keyed lists and open pickers.
import { useQueryClient, type QueryClient } from "@tanstack/react-query";
import { useEffect, useRef } from "react";

// `["editor"]`, the read an entry's form opens from, is not here: the page hides the form while that is read again, and drops it
// where the read fails. The open form reads its entry itself (`touchesForm`).
const SHOWN_EVERYWHERE: readonly (readonly string[])[] = [["changesets"], ["entries"], ["assets"], ["content"], ["picker"], ["editor-locale"], ["where-used"], ["palette"], ["entry-title"], ["statistics"], ["comments"]];

export async function refreshAfterChange(client: QueryClient, changeset: string | null): Promise<void> {
  await Promise.all([
    ...SHOWN_EVERYWHERE.map((queryKey) => client.invalidateQueries({ queryKey })),
    ...(changeset ? [client.invalidateQueries({ queryKey: ["changeset", changeset] })] : []),
  ]);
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
