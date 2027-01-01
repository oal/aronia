// `/admin` (docs/spec/13-admin.md#today): the site's first page on the stage. Where there is none, or none the person may
// open, a plain welcome says how to begin.
import { useQuery } from "@tanstack/react-query";
import { useEffect } from "react";
import { mayRun, useAccessIn, useApp, useSessionInfo, useSite, useWorkingIn } from "../app.js";
import { Loading, ProblemNotice } from "../components/Problem.js";
import { useDocumentTitle, useI18n } from "../i18n/i18n.js";
import type { FormModel, TypeDef } from "../model/form.js";
import { wellKnownName } from "../model/review.js";
import { mayRead, ownPlace, rightsFor, writes } from "../model/rights.js";
import { siteLabelOf } from "../model/site.js";
import { useAutoNavigate } from "../navigation.js";
import { useContentModel, useSiteLocale } from "./content/ContentLayout.js";
import { NewPage, useNewPage } from "./content/NewPage.js";
import { hasTree, newTypesFor } from "./content/rules.js";

/** The types a person may have all their work in: pages and entries, not files, settings or redirects. */
function startTypes(model: FormModel, site: string): TypeDef[] {
  const { pages, entries } = newTypesFor(model, site, () => true);
  return [...pages, ...entries];
}

export function Start() {
  const { t } = useI18n();
  const { api } = useApp();
  const navigate = useAutoNavigate();
  const { site, ready } = useSite();
  const { changeset, checking } = useWorkingIn();
  const access = useAccessIn(changeset);
  const { model, error } = useContentModel();
  const locale = useSiteLocale();
  useDocumentTitle(t("start.title"));
  const known = ready && !checking && model !== null && site !== null && !access.isPending;
  const reads = known && hasTree(model) && mayRun(access.data, "sites.tree");
  const top = useQuery({
    queryKey: ["content", "start", site, changeset, locale],
    enabled: reads,
    // The page there was last time may be gone.
    gcTime: 0,
    queryFn: () => api.call("sites.tree", { site: site!, depth: 0, limit: 1, ...(changeset ? { changeset } : {}), ...(locale ? { locale } : {}) }),
  });
  const first = top.isFetching || !mayRead(access.data, site) ? undefined : top.data?.items[0];
  // Someone who can't change that page begins where their own work is, if that is one place.
  const own = first === undefined || writes(rightsFor(access.data, site, first.type, first.rights)) ? null : ownPlace(access.data, site!, startTypes(model!, site!));
  useEffect(() => {
    if (own && "type" in own) void navigate({ to: "/content/types/$type", params: { type: own.type }, search: {}, replace: true });
    else if (own) void navigate({ to: "/entries/$id", params: { id: own.page }, search: { ...(locale ? { locale } : {}), ...(changeset ? { changeset } : {}) }, replace: true });
    else if (first) void navigate({ to: "/entries/$id", params: { id: first.id }, search: { ...(first.locale ? { locale: first.locale } : {}), ...(changeset ? { changeset } : {}) }, replace: true });
  }, [first, own === null, changeset, navigate]);
  if (error) return <Welcome model={null} site={null} problem={error} empty={false} />;
  if (!known ? access.error === null || access.isPending : reads && (top.isFetching || first !== undefined)) return <Loading label={t("common.loading")} />;
  return <Welcome model={model} site={site} problem={top.error} empty={top.data?.items.length === 0} />;
}

/** `empty`: the site has no pages at all, rather than none for this person. */
export function Welcome({ model, site, problem, empty }: { model: FormModel | null; site: string | null; problem: unknown; empty: boolean }) {
  const { t, lang } = useI18n();
  const { sites } = useSite();
  const info = useSessionInfo();
  const name = info ? (wellKnownName(info.user, { t }) ?? info.user.name ?? null) : null;
  return (
    <section className="welcome" data-testid="welcome">
      <h1>{name ? t("home.greeting", { name: name.split(" ")[0] ?? name }) : t("start.title")}</h1>
      {problem ? (
        <ProblemNotice error={problem} />
      ) : model !== null && site !== null && empty ? (
        <FirstPage model={model} site={site} label={siteLabelOf(sites, site, lang)} />
      ) : (
        <p>{t("start.pick")}</p>
      )}
    </section>
  );
}

function FirstPage({ model, site, label }: { model: FormModel; site: string; label: string }) {
  const { t } = useI18n();
  const mayBegin = useNewPage(model, site, () => undefined).open !== null;
  if (!mayBegin) return <p>{t("start.none", { site: label })}</p>;
  return (
    <>
      <p>{t("start.first", { site: label })}</p>
      <NewPage model={model} site={site} variant="primary" testId="welcome-new-page" onPick={() => undefined} />
    </>
  );
}
