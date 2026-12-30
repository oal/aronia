// Where a site's collections are listed: a type like an article has no parent in the tree, its address begins at a page the
// site's settings name (the manifest's `mount:{settings}:{field}`). Under that page, its types are what one makes first.
import { useQuery } from "@tanstack/react-query";
import { mayRun, useAccess, useApp } from "../../app.js";
import { isObject } from "../../model/diff.js";
import { allowedIn, type FormModel, type TypeDef } from "../../model/form.js";
import type { TreeScope } from "./treeStore.js";

/** The types whose entries are listed under a page: none until the site's settings are read, or when they name no page. */
export type Mounted = (page: string) => readonly TypeDef[];

export function useMounts(model: FormModel | null, scope: TreeScope, enabled = true): Mounted {
  const { api } = useApp();
  const access = useAccess();
  const types = model === null ? [] : [...model.types.values()].filter((t) => t.mounts && t.mounts.length > 0 && allowedIn(t, scope.site));
  const settings = [...new Set(types.flatMap((t) => t.mounts!.map((m) => m.settings)))].sort();
  const read = useQuery({
    // Under "content", so what changes the settings reads it again.
    queryKey: ["content", "mounts", scope.site, scope.changeset, scope.locale, settings],
    enabled: enabled && scope.site !== "" && settings.length > 0 && mayRun(access.data, "entries.singleton"),
    staleTime: 30_000,
    queryFn: async () => {
      const at: { [mount: string]: string } = {};
      for (const type of settings) {
        // Settings nobody has made yet, or that this person may not read: no page is known to be a mount.
        const entry = await api.call("entries.singleton", { type, site: scope.site, locale: scope.locale, ...(scope.changeset ? { changeset: scope.changeset } : {}) }).catch(() => null);
        for (const [field, value] of Object.entries(entry?.fields ?? {})) {
          if (isObject(value) && typeof value["id"] === "string") at[`${type}:${field}`] = value["id"];
        }
      }
      return at;
    },
  });
  const at = read.data ?? {};
  return (page) => types.filter((t) => t.mounts!.some((m) => at[`${m.settings}:${m.field}`] === page));
}
