// Titles and addresses of the entries a diff references, read once each (entries.get, in the changeset under review
// first, else as published or in the shared draft): what the review page and the editor's history show for a reference instead of its id.
import { useQueries } from "@tanstack/react-query";
import { useMemo } from "react";
import { isAroniaError, type JsonValue } from "@aronia-cms/client";
import { useApp } from "../app.js";
import type { AuthoringClient, EntriesGetResult } from "@aronia-cms/client/authoring";
import { referencedIds } from "../model/diff.js";
import type { EntryTitle, Titles } from "./FieldDiff.js";

/** Whether the host answered that the entry isn't there for this person, rather than failing to answer. */
const cannotRead = (error: unknown) => isAroniaError(error, "not_found") || isAroniaError(error, "refused");

/**
 * One entry's title, type and address as the changeset has it (one it leaves alone, or outside one: as it is), or null when it
 * can't be read. A read that fails in any other way is an error: it says nothing about the entry.
 */
export function entryTitleQuery(api: AuthoringClient, entry: string, changeset: string | null = null) {
  return {
    queryKey: ["entry", entry, changeset],
    queryFn: async () => {
      const get = (layer: string | null) =>
        api.call("entries.get", { entry, ...(layer ? { changeset: layer } : {}) }).catch((error: unknown) => {
          if (cannotRead(error)) return null;
          throw error;
        });
      const within = changeset ? await get(changeset) : null;
      const read = within ?? (await get(null));
      if (read === null) return null;
      return { title: read.sys.title, type: read.type, url: within && changeset ? await addressWithin(api, changeset, within) : read.sys.url };
    },
    staleTime: 60_000,
  };
}

/** An entry's address in a changeset: its page's in the changeset's tree (entries.get has the published one), else its own. */
async function addressWithin(api: AuthoringClient, changeset: string, read: EntriesGetResult): Promise<string | null> {
  const { site } = read.sys;
  if (!site) return read.sys.url;
  try {
    const tree = await api.call("sites.tree", { site, root: read.id, depth: 0, changeset, locale: read.locale, limit: 1 });
    return tree.items.find((node) => node.id === read.id)?.url ?? null;
  } catch (error) {
    // Not a page of the tree: its own. Not answered: none, so its id is shown instead of an address it may not have.
    return cannotRead(error) ? read.sys.url : null;
  }
}

/** The entries the values reference, as `changeset` has them (null: as they are). */
export function useReferenceTitles(values: readonly JsonValue[], changeset: string | null): Titles {
  const { api } = useApp();
  const ids = useMemo(() => {
    const found = new Set<string>();
    for (const v of values) referencedIds(v, found);
    return [...found].sort();
  }, [values]);
  const references = useQueries({ queries: ids.map((entry) => entryTitleQuery(api, entry, changeset)) });
  // The results' values, so the map stays the same object while nothing was read anew (a review page re-renders
  // on every keystroke in its comment, and the entry cards are memoised on it).
  const dataKey = references.map(({ data, isError }) => (data === undefined ? (isError ? "!" : "-") : JSON.stringify(data))).join("\u0001");
  return useMemo(() => {
    // Two sites can have one path: an address that two of the entries have tells them apart no more than a title does.
    const seen = new Set<string>();
    const shared = new Set<string>();
    for (const { data } of references) {
      if (!data?.url) continue;
      if (seen.has(data.url)) shared.add(data.url);
      seen.add(data.url);
    }
    return new Map(
      ids.flatMap((entry, i): [string, EntryTitle | null][] => {
        const data = references[i]?.data;
        if (data === undefined && references[i]?.isError) return [[entry, { title: null, type: null, url: null, failed: true }]];
        if (data === undefined) return [];
        return [[entry, data?.url && shared.has(data.url) ? { ...data, url: null } : data]];
      }),
    );
  }, [ids, dataKey]);
}
