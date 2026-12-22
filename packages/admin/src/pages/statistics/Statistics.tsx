// The Statistics section's frame (docs/spec/13-admin.md#statistics): its heading, a tab for each list, the period they
// share, and one site at a time. Only on a host with the module (`showsStatistics`). The tabs about the whole site are for
// whoever sees all of it; the core says whether that is so (`limited`) and refuses the rest.
import { Link, Outlet, useNavigate, useRouterState } from "@tanstack/react-router";
import { Fragment, useEffect, useRef, type ReactNode } from "react";
import { showsStatistics, useAccess, useSite } from "../../app.js";
import { Loading } from "../../components/Problem.js";
import { NotFound } from "../../components/Shell.js";
import { SiteMark } from "../../components/SiteMark.js";
import { Button, PageHeader, Panel, SelectField } from "../../components/ui.js";
import { useDocumentTitle, useI18n } from "../../i18n/i18n.js";
import type { PlainKey } from "../../i18n/types.js";
import { hostOf, siteLabel } from "../../model/site.js";
import { DAYS, DEFAULT_DAYS, neverCounted, readMissingSearch, readPagesSearch, readPeriod, readSearchesSearch, type Days, type MissingSearch, type PagesSearch, type SearchesSearch } from "../../model/statistics.js";
import { HowCounted, OffHere, SetUp, useStatisticsSite } from "./parts.js";

const TABS = [
  { to: "/statistics", label: "stats.tab.toDo", wholeSite: false, read: readPeriod },
  { to: "/statistics/pages", label: "stats.tab.pages", wholeSite: false, read: readPagesSearch },
  { to: "/statistics/searches", label: "stats.tab.searches", wholeSite: true, read: readSearchesSearch },
  { to: "/statistics/missing", label: "stats.tab.missing", wholeSite: true, read: readMissingSearch },
  { to: "/statistics/sources", label: "stats.tab.sources", wholeSite: true, read: readPeriod },
] as const satisfies readonly { to: string; label: PlainKey; wholeSite: boolean; read: (search: Record<string, unknown>) => PagesSearch | SearchesSearch | MissingSearch }[];

const DAY_LABELS: { readonly [D in Days]: PlainKey } = { 7: "stats.days.7", 28: "stats.days.28", 90: "stats.days.90" };

/** `children` stand in for the tab's page (a story's). */
export function StatisticsLayout({ children }: { children?: ReactNode }) {
  const { t } = useI18n();
  const access = useAccess();
  if (access.isPending) return <Loading label={t("common.loading")} />;
  return showsStatistics(access.data) ? <Section>{children}</Section> : <NotFound />;
}

function Section({ children }: { children?: ReactNode }) {
  const { t } = useI18n();
  useDocumentTitle(t("nav.statistics"));
  const { allSites, ready } = useSite();
  const { site, findings } = useStatisticsSite();
  const navigate = useNavigate();
  const path = useRouterState({ select: (s) => s.location.pathname.replace(/\/$/, "") });
  const search = useRouterState({ select: (s) => s.location.search as Record<string, unknown> });
  const period = readPeriod(search);
  const tab = TABS.find((entry) => path.endsWith(entry.to)) ?? TABS[0];
  const nav = useRef<HTMLElement>(null);
  const shown = `${tab.to} ${ready} ${allSites} ${findings.status}`;
  // On a phone the tabs scroll sideways: the one shown is brought into view, without moving the page.
  useEffect(() => {
    const at = nav.current?.querySelector('[aria-current="page"]')?.getBoundingClientRect();
    const box = nav.current?.getBoundingClientRect();
    if (nav.current && at && box && (at.right > box.right || at.left < box.left)) nav.current.scrollLeft += at.left - box.left - (box.width - at.width) / 2;
  }, [shown]);
  // A page or a search named in the address was the site's before: another site opens the tab without it.
  const one = ready && !allSites ? site : null;
  const from = useRef(one);
  useEffect(() => {
    const before = from.current;
    from.current = one;
    if (before === null || one === null || before === one) return;
    const { entry: _entry, locale: _locale, term: _term, ...rest } = search;
    if (_entry !== undefined || _term !== undefined) void navigate({ to: tab.to, search: tab.read(rest), replace: true });
  }, [one, search, tab, navigate]);
  const header = (actions?: ReactNode) => <PageHeader title={t("nav.statistics")} lede={t("stats.lede")} actions={actions} />;
  if (!ready)
    return (
      <>
        {header()}
        <Loading label={t("common.loading")} />
      </>
    );
  if (allSites)
    return (
      <>
        {header()}
        <ChooseSite />
      </>
    );
  const data = findings.data;
  if (data && neverCounted(data.collecting))
    return (
      <>
        {header()}
        <div className="stats-page">
          <OffHere collecting={data.collecting} />
          {data.collecting.on ? <SetUp /> : null}
        </div>
      </>
    );
  // What the person sees of the site isn't known yet: the tabs everyone has, so none goes away again.
  const tabs = TABS.filter((entry) => !entry.wholeSite || entry === tab || (data ? !data.limited : findings.isError));
  return (
    <div className="stats">
      {header(
        tab.to === "/statistics" ? null : (
          <SelectField
            label={t("stats.period")}
            hideLabel
            className="stats-period"
            value={String(period.days ?? DEFAULT_DAYS)}
            options={DAYS.map((d) => ({ id: String(d), label: t(DAY_LABELS[d]) }))}
            onChange={(value) => void navigate({ to: tab.to, search: tab.read({ ...search, days: value }), replace: true })}
          />
        ),
      )}
      <nav ref={nav} className="tabs" aria-label={t("stats.sections")}>
        {tabs.map((entry) => (
          <Link key={entry.to} to={entry.to} search={period} className="tab" activeOptions={{ exact: true, includeSearch: false }} activeProps={{ "aria-current": "page" }}>
            {t(entry.label)}
          </Link>
        ))}
      </nav>
      <div className="stats-page">
        {data ? <OffHere collecting={data.collecting} /> : null}
        {/* Afresh for another site or period: what was opened there goes with it. */}
        <Fragment key={`${site} ${period.days ?? DEFAULT_DAYS}`}>{children ?? <Outlet />}</Fragment>
        <HowCounted />
      </div>
    </div>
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
