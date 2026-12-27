// After a change to a changeset or to what is published (an entry added, removed or published, a changeset scheduled,
// published or abandoned), every query that shows it is read again: the changeset's page, the lists, the Today tab, the
// banner, the content lists, the library, the tree's keyed lists, open pickers and the open editor.
import type { QueryClient } from "@tanstack/react-query";

const SHOWN_EVERYWHERE: readonly (readonly string[])[] = [["changesets"], ["entries"], ["assets"], ["content"], ["picker"], ["editor"], ["editor-statuses"], ["where-used"], ["palette"], ["entry-title"], ["statistics"]];

export async function refreshAfterChange(client: QueryClient, changeset: string | null): Promise<void> {
  await Promise.all([
    ...SHOWN_EVERYWHERE.map((queryKey) => client.invalidateQueries({ queryKey })),
    ...(changeset ? [client.invalidateQueries({ queryKey: ["changeset", changeset] })] : []),
  ]);
}
