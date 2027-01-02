// The hooks an extension's section asks about the person's choices: the site, where edits go, and reading content again.
import { useQueryClient } from "@tanstack/react-query";
import { useCallback, useMemo } from "react";
import type { ChosenSite, SiteOption, WorkingIn } from "@aronia-cms/admin-extensions";
import { useAccess, useSite, useWorkingIn as useTabWorkingIn } from "../../app.js";
import { refreshAfterChange } from "../../components/refresh.js";
import { useLayerFor, useLayerShown } from "../../components/WorkingIn.js";
import { useI18n } from "../../i18n/i18n.js";
import { siteLabel } from "../../model/site.js";
import { useSectionName } from "./context.js";

/** The chosen site. Only in a section. */
export function useChosenSite(): ChosenSite {
  useSectionName("useChosenSite");
  const { sites: allSites, site: chosenSite, allSites: all, ready: siteReady, setSite } = useSite();
  const access = useAccess();
  const lang = useI18n().lang;
  const ready = siteReady && !access.isPending;
  const sites = useMemo<readonly SiteOption[]>(
    () =>
      ready
        ? allSites
            .filter((site) => access.data?.sites.some((row) => row.site === site.id) ?? false)
            .map((site) => ({ id: site.id, label: siteLabel(site, lang) }))
        : [],
    [ready, allSites, access.data, lang],
  );
  const allSitesChosen = ready && all;
  // If access.mine failed, the person's sites aren't known and the site is as useSite says. Once access.mine is known,
  // a person who reads no site has no site, even if useSite still names one.
  const site = !ready || allSitesChosen || (access.data !== undefined && sites.length === 0) ? null : chosenSite;
  const choose = useCallback(
    (id: string) => {
      if (!sites.some((site) => site.id === id)) {
        console.error(`useChosenSite: cannot choose the site '${id}': it is not one of the sites the person reads.`);
        return;
      }
      setSite(id);
    },
    [sites, setSite],
  );
  return useMemo(() => ({ ready, site, allSites: allSitesChosen, sites, choose }), [ready, site, allSitesChosen, sites, choose]);
}

/** Where the person's edits go. Only in a section. */
export function useWorkingIn(): WorkingIn {
  useSectionName("useWorkingIn");
  const { changeset } = useTabWorkingIn();
  const layerForHere = useLayerFor();
  const layerShownHere = useLayerShown();
  const layerFor = useCallback((entry: string | null) => layerForHere(changeset, entry), [layerForHere, changeset]);
  const layerShown = useCallback((entry: string | null) => layerShownHere(changeset, entry), [layerShownHere, changeset]);
  return useMemo(() => ({ changeset, layerShown, layerFor }), [changeset, layerShown, layerFor]);
}

/** Has the admin read again what shows content, after the section wrote some to this layer. Only in a section. */
export function useRefreshAdmin(): (changeset: string | null) => void {
  useSectionName("useRefreshAdmin");
  const client = useQueryClient();
  return useCallback(
    (changeset: string | null) => {
      void refreshAfterChange(client, changeset);
    },
    [client],
  );
}
