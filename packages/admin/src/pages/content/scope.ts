// What the panel's page tree and New page share: the entry on the stage, and the site, layer and locale they read.
import { useRouterState } from "@tanstack/react-router";
import { useMemo } from "react";
import { useWorkingIn } from "../../app.js";
import { useSiteLocale } from "./ContentLayout.js";
import type { TreeScope } from "./treeStore.js";

/** The entry the address opens on the stage, or null on another page. */
export function useOpenEntry(): string | null {
  return useRouterState({ select: (s) => /^(?:\/admin)?\/entries\/([^/]+)\/?$/.exec(s.location.pathname)?.[1] ?? null });
}

/** What the tab's tree reads: a site in the layer and locale the tab works in. */
export function useTreeScope(site: string): TreeScope {
  const { changeset } = useWorkingIn();
  const locale = useSiteLocale();
  return useMemo(() => ({ site, changeset, locale }), [site, changeset, locale]);
}
