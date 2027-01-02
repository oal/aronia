// The Statistics section's frame (docs/spec/13-admin.md#statistics): a tab for each list, which keeps the period, and one
// site at a time. Only on a host with the module (`showsStatistics`). The tabs about the whole site are for whoever sees
// all of it; the core says whether that is so (`limited`) and refuses the rest.
import { Outlet, useNavigate, useRouterState } from "@tanstack/react-router";
import { Fragment, useEffect, useRef, type ReactNode } from "react";
import { showsStatistics, useAccess, useSite } from "../../app.js";
import { DocumentPage, DocumentSection } from "../../components/DocumentPage.js";
import { Loading } from "../../components/Problem.js";
import { NotFound } from "../../components/Shell.js";
import { SiteMark } from "../../components/SiteMark.js";
import { Button, Panel } from "../../components/ui.js";
import { useI18n } from "../../i18n/i18n.js";
import type { PlainKey } from "../../i18n/types.js";
import { hostOf, siteLabel } from "../../model/site.js";
import { neverCounted, readMissingSearch, readPagesSearch, readPeriod, readSearchesSearch, type MissingSearch, type PagesSearch, type SearchesSearch } from "../../model/statistics.js";
import { OffHere, SetUp, useStatisticsSite } from "./parts.js";

const TABS = [
  { to: "/statistics", label: "stats.tab.toDo", wholeSite: false, read: readPeriod },
  { to: "/statistics/pages", label: "stats.tab.pages", wholeSite: false, read: readPagesSearch },
  { to: "/statistics/searches", label: "stats.tab.searches", wholeSite: true, read: readSearchesSearch },
  { to: "/statistics/missing", label: "stats.tab.missing", wholeSite: true, read: readMissingSearch },
  { to: "/statistics/sources", label: "stats.tab.sources", wholeSite: true, read: readPeriod },
] as const satisfies readonly { to: string; label: PlainKey; wholeSite: boolean; read: (search: Record<string, unknown>) => PagesSearch | SearchesSearch | MissingSearch }[];

/** `children` stand in for the tab's page (a story's). */
export function StatisticsLayout({ children }: { children?: ReactNode }) {
  const { t } = useI18n();
  const access = useAccess();
  if (access.isPending) return <Loading label={t("common.loading")} />;
  return showsStatistics(access.data) ? <Section>{children}</Section> : <NotFound />;
}

function Section({ children = <Outlet /> }: { children?: ReactNode }) {
  const { t } = useI18n();
  const { allSites, ready } = useSite();
  const { site, findings } = useStatisticsSite();
  const navigate = useNavigate();
  const path = useRouterState({ select: (s) => s.location.pathname.replace(/\/$/, "") });
  const search = useRouterState({ select: (s) => s.location.search as Record<string, unknown> });
  const tab = TABS.find((entry) => path.endsWith(entry.to)) ?? TABS[0];
  // A page or a search named in the address was the site's before: another site opens the tab without it. All sites
  // and a site still loading keep the last one, so going from one site through All sites to another still sees it changed.
  const one = ready && !allSites ? site : null;
  const from = useRef(one);
  useEffect(() => {
    if (one === null) return;
    const before = from.current;
    from.current = one;
    if (before === null || before === one) return;
    const { entry: _entry, locale: _locale, term: _term, ...rest } = search;
    if (_entry !== undefined || _term !== undefined) void navigate({ to: tab.to, search: tab.read(rest), replace: true });
  }, [one, search, tab, navigate]);
  const data = findings.data;
  const unset = data !== undefined && neverCounted(data.collecting);
  if (!ready || allSites || unset)
    return (
      <DocumentPage title={t("nav.statistics")} lede={t("stats.lede")}>
        {!ready ? (
          <Loading label={t("common.loading")} />
        ) : allSites ? (
          <ChooseSite />
        ) : unset ? (
          <>
            <OffHere collecting={data.collecting} />
            {data.collecting.on ? <SetUp /> : null}
          </>
        ) : null}
      </DocumentPage>
    );
  // What the person sees of the site isn't known yet: the tabs everyone has, so none goes away again.
  const tabs = TABS.filter((entry) => !entry.wholeSite || entry === tab || (data ? !data.limited : findings.isError));
  return (
    <DocumentSection label={t("stats.sections")} tabs={tabs.map((entry) => ({ to: entry.to, label: t(entry.label), search: { ...readPeriod(search) } }))}>
      {/* Afresh for another site: what was opened there goes with it. */}
      <Fragment key={site}>{children}</Fragment>
    </DocumentSection>
  );
}

/** Under All sites: the sites the person reads, to choose one from (the switcher's choice, as in Content). */
function ChooseSite() {
  const { t, lang } = useI18n();
  const { sites, setSite } = useSite();
  const access = useAccess();
  const readable = sites.filter((s) => access.data?.sites.some((r) => r.site === s.id));
  return (
    <Panel id="stats-sites" title={t("stats.site.title")} icon="site" className="stats-setup">
      <p className="stats-group-lede">{t("stats.site.text")}</p>
      <ul className="rows" data-testid="stats-sites">
        {readable.map((site) => (
          <li key={site.id} className="row">
            <SiteMark site={site} label={siteLabel(site, lang)} />
            <div className="row-main">
              <span className="stats-site-name">{siteLabel(site, lang)}</span>
              {site.origin ? <p className="row-meta">{hostOf(site.origin)}</p> : null}
            </div>
            <Button size="sm" onPress={() => setSite(site.id)}>
              {t("content.sites.open", { site: siteLabel(site, lang) })}
            </Button>
          </li>
        ))}
      </ul>
    </Panel>
  );
}
