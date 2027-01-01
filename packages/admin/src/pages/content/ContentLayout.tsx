// What every page of the Content section needs (docs/spec/13-admin.md#content): the content model, the site chosen and
// the locale its titles are read in. The pages are drawn once those are known; what the site has is in the panel's Site
// tab (SiteTab.tsx).
import { useQuery } from "@tanstack/react-query";
import { Outlet } from "@tanstack/react-router";
import { useMemo, type ReactNode } from "react";
import { useAccess, useApp, useSite } from "../../app.js";
import { Loading, ProblemNotice } from "../../components/Problem.js";
import { useI18n } from "../../i18n/i18n.js";
import { readForm, type FormModel } from "../../model/form.js";

let shownModel: FormModel | null = null;

/** The content model last shown, for a route's preload or warm (router.tsx) that runs outside React. */
export function shownContentModel(): FormModel | null {
  return shownModel;
}

/** The content model, read once (schema.get) and shared with the editor's cache. */
export function useContentModel(): { model: FormModel | null; error: unknown } {
  const { api } = useApp();
  const i18n = useI18n();
  const schema = useQuery({ queryKey: ["schema"], queryFn: () => api.call("schema.get"), staleTime: 5 * 60_000 });
  const model = useMemo(() => (schema.data ? readForm(schema.data.manifest, i18n.lang) : null), [schema.data, i18n.lang]);
  if (model !== null) shownModel = model;
  return { model, error: schema.error };
}

/** The locale titles are read in: the site's default. */
export function useSiteLocale(): string | null {
  const { site, sites } = useSite();
  return sites.find((s) => s.id === site)?.defaultLocale ?? null;
}

/**
 * The types whose entries may be shared (belong to no site), as the core lists them: access.mine's `unsited`. Under All
 * sites these are the only types Content lists.
 */
export function useSharedTypes(): ReadonlySet<string> {
  const access = useAccess();
  return useMemo(() => new Set((access.data?.unsited ?? []).map((t) => t.type)), [access.data]);
}

/** The section's pages once the model and the site are known; `children` stand in for the route's page (a story's). */
export function ContentLayout({ children }: { children?: ReactNode }) {
  const { t } = useI18n();
  const { model, error } = useContentModel();
  const { site, ready } = useSite();
  if (error) return <ProblemNotice error={error} />;
  // Until the site choice is known (a fresh tab waits for access.mine), neither a site's tree nor the sites to choose from.
  if (!model || site === null || !ready) return <Loading label={t("common.loading")} />;
  return <>{children ?? <Outlet />}</>;
}
