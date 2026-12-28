// An entry's title as the form's layer has it, for what shows a reference by name outside its own editor (a rich-text
// component's shared entry, a link's target, write mode's chips).
import { useQuery } from "@tanstack/react-query";
import { useApp } from "../app.js";
import { useForm } from "./context.js";

/** An entry's title as the form's layer has it (known to the form, else read once), or null while unknown or untitled. */
export function useEntryTitle(id: string | null): string | null {
  const { api } = useApp();
  const ctx = useForm();
  const known = id === null ? undefined : ctx.titles.get(id);
  const entry = useQuery({
    queryKey: ["entry-title", id, null, ctx.changeset],
    enabled: id !== null && known === undefined,
    staleTime: 60_000,
    queryFn: async () => {
      const read = await api.call("entries.get", { entry: id!, changeset: ctx.changeset });
      ctx.titles.remember(id!, { title: read.sys.title, type: read.type, url: read.sys.address ?? null });
      return read.sys.title;
    },
  });
  return known?.title ?? entry.data ?? null;
}

