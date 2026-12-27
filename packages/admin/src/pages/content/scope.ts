// What the panel's page tree and New page share: the entry on the stage, and the site, layer and locale they read.
import { useRouterState } from "@tanstack/react-router";
import { useCallback, useMemo } from "react";
import { useWorkingIn } from "../../app.js";
import { useSiteLocale } from "./ContentLayout.js";
import type { TreeScope } from "./treeStore.js";

/** The entry the address opens on the stage, or null on another page. */
export function useOpenEntry(): string | null {
  return useRouterState({ select: (s) => /^(?:\/admin)?\/entries\/([^/]+)\/?$/.exec(s.location.pathname)?.[1] ?? null });
}

/**
 * Called as the person goes to an entry of the shared draft: from a page without an open entry the tab leaves its
 * changeset first, or the editor would open the entry there. With an entry open its form is asked by the navigation, and
 * the tab follows the address; switching first would send that entry to the other layer, over this navigation.
 */
export function useToSharedDraft(): () => void {
  const openId = useOpenEntry();
  const { follow } = useWorkingIn();
  return useCallback(() => {
    if (openId === null) follow(null);
  }, [openId, follow]);
}

/** What the tab's tree reads: a site in the layer and locale the tab works in. */
export function useTreeScope(site: string): TreeScope {
  const { changeset } = useWorkingIn();
  const locale = useSiteLocale();
  return useMemo(() => ({ site, changeset, locale }), [site, changeset, locale]);
}
