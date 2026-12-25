// The `@` menu's rules (docs/spec/13-admin.md#the--menu): where `@` may open, what it searches and what a chosen
// entry becomes. The search is the entry picker's own (entries.search with a query, else entries.find), in the field's
// site and layer, over the types links may point at; the link it makes is an ordinary internal link mark.
import type { AuthoringClient } from "@aronia-cms/client/authoring";
import type { LinkAttrs } from "./LinkDialog.js";

/** An entry `@` may link to, as the menu lists it. */
export interface EntryLink {
  id: string;
  type: string;
  title: string | null;
  url: string | null;
}

/** Where `@` searches: the types links may point at (none: every type), the site and the layer. */
export interface EntryLinkScope {
  types: readonly string[];
  site: string | null;
  changeset: string | null;
}

/** The characters `@` may follow: the start of the text or its line, a space, an opening bracket or a quote. */
export const ENTRY_LINK_PREFIXES: readonly string[] = [" ", "\u00a0", "\t", "(", "[", "{", "\"", "'", "«", "“", "‘", "„", "‹"];

/** entries.search's query limit (SearchEntries.MaxQuery). */
export const ENTRY_LINK_MAX_QUERY = 200;

export const entryLinkItemId = (id: string) => `entry:${id}`;

/** The text a link to an entry gets: its title, else "Untitled" (the picker's and link bar's own name for one). */
export function entryLinkText(entry: Pick<EntryLink, "title">, untitled: string): string {
  return entry.title ?? untitled;
}

/** The link mark's attributes for an internal link to an entry (as the link dialog's picker sets them). */
export function entryLinkAttrs(entry: EntryLink): LinkAttrs {
  return {
    kind: "internal",
    ref: { id: entry.id, type: entry.type, sys: { title: entry.title, url: entry.url ?? null } },
  };
}

/**
 * Whether a query typed after `@` keeps the menu open: short enough for entries.search, and not a `/` typed after a
 * space (which is the insert menu's, and one menu is open at a time).
 */
export function entryLinkQueryAllowed(query: string): boolean {
  return query.trim().length <= ENTRY_LINK_MAX_QUERY && !/(^|\s)\//.test(query);
}

/**
 * What `@` offers for a query: the entry picker's search, in the form's site and layer, limited to the types links may
 * point at. An empty query lists the latest edited entries, as the picker does.
 */
export async function searchEntryLinks(api: AuthoringClient, scope: EntryLinkScope, query: string): Promise<EntryLink[]> {
  const types = scope.types.length > 0 ? [...scope.types] : null;
  const layer = { ...(scope.changeset ? { changeset: scope.changeset } : {}), ...(scope.site ? { site: scope.site } : {}) };
  const q = query.trim();
  const rows =
    q.length > 0
      ? (
          await api.call("entries.search", {
            q,
            ...(types ? { type: types } : {}),
            ...layer,
            limit: 20,
          })
        ).items.map((hit) => hit.entry)
      : (
          await api.call("entries.find", {
            ...(types ? { type: types } : {}),
            ...layer,
            sort: "-updatedAt",
            limit: 20,
          })
        ).items;
  return rows.map((entry) => ({ id: entry.id, type: entry.type, title: entry.title ?? null, url: entry.url ?? null }));
}
