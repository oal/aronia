// Titles of the entries a diff references, read once each (entries.get, as published or in the shared draft): what the
// review page and the editor's history show for a reference instead of its id.
import { useQueries } from "@tanstack/react-query";
import { useMemo } from "react";
import type { JsonValue } from "@aronia-cms/client";
import { useApp } from "../app.js";
import { referencedIds } from "../model/diff.js";
import type { Titles } from "./FieldDiff.js";

export function useReferenceTitles(values: readonly JsonValue[]): Titles {
  const { api } = useApp();
  const ids = useMemo(() => {
    const found = new Set<string>();
    for (const v of values) referencedIds(v, found);
    return [...found].sort();
  }, [values]);
  const references = useQueries({
    queries: ids.map((entry) => ({
      queryKey: ["entry", entry],
      queryFn: async () => {
        try {
          const read = await api.call("entries.get", { entry });
          return { title: read.sys.title, type: read.type };
        } catch {
          return null;
        }
      },
      staleTime: 60_000,
    })),
  });
  return new Map(
    ids.flatMap((entry, i): [string, { title: string | null; type: string } | null][] => {
      const data = references[i]?.data;
      return data === undefined ? [] : [[entry, data]];
    }),
  );
}
