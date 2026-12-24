// Titles and addresses of the entries a diff references, read once each (entries.get, as published or in the shared
// draft): what the review page and the editor's history show for a reference instead of its id.
import { useQueries } from "@tanstack/react-query";
import { useMemo } from "react";
import type { JsonValue } from "@aronia-cms/client";
import { useApp } from "../app.js";
import type { AuthoringClient } from "@aronia-cms/client/authoring";
import { referencedIds } from "../model/diff.js";
import type { Titles } from "./FieldDiff.js";

/** One entry's title, type and address, or null when it can't be read. */
export function entryTitleQuery(api: AuthoringClient, entry: string) {
  return {
    queryKey: ["entry", entry],
    queryFn: async () => {
      try {
        const read = await api.call("entries.get", { entry });
        return { title: read.sys.title, type: read.type, url: read.sys.url };
      } catch {
        return null;
      }
    },
    staleTime: 60_000,
  };
}

export function useReferenceTitles(values: readonly JsonValue[]): Titles {
  const { api } = useApp();
  const ids = useMemo(() => {
    const found = new Set<string>();
    for (const v of values) referencedIds(v, found);
    return [...found].sort();
  }, [values]);
  const references = useQueries({ queries: ids.map((entry) => entryTitleQuery(api, entry)) });
  // Two sites can have one path: an address that two of the entries have tells them apart no more than a title does.
  const seen = new Set<string>();
  const shared = new Set<string>();
  for (const { data } of references) {
    if (!data?.url) continue;
    if (seen.has(data.url)) shared.add(data.url);
    seen.add(data.url);
  }
  return new Map(
    ids.flatMap((entry, i): [string, { title: string | null; type: string; url: string | null } | null][] => {
      const data = references[i]?.data;
      if (data === undefined) return [];
      return [[entry, data?.url && shared.has(data.url) ? { ...data, url: null } : data]];
    }),
  );
}
