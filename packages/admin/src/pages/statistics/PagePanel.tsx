// One page's numbers (docs/spec/13-admin.md#statistics): how much people read it, with its publishes marked; whether AI
// search has fetched it since it last changed; and the searches that led to it. Beside the Pages list, and in the entry
// editor's Details tab, where what people read and what AI fetched each have a chart of their own.
import { useQuery } from "@tanstack/react-query";
import { Link } from "@tanstack/react-router";
import { isAroniaError } from "@aronia-cms/client";
import { showsStatistics, useAccess, useApp, useWorkingIn } from "../../app.js";
import { LineChart } from "../../components/Charts.js";
import { Icon } from "../../components/icons.js";
import { Loading, ProblemNotice } from "../../components/Problem.js";
import { Button, Panel } from "../../components/ui.js";
import { useI18n } from "../../i18n/i18n.js";
import { DEFAULT_DAYS, neverCounted, type Days, type EntryStatistics } from "../../model/statistics.js";
import { Change, Figure, PartOff, SinceBadge, useFindings, useSince } from "./parts.js";

function useEntryStatistics(site: string | null, entry: string, locale: string | null, days: Days, enabled = true) {
  const { api } = useApp();
  return useQuery({
    queryKey: ["statistics", site, "entry", entry, locale, days],
    enabled: enabled && site !== null,
    queryFn: () => api.call("statistics.entry", { entry, site, days, ...(locale ? { locale } : {}) }),
    staleTime: 60_000,
  });
}

/** The panel beside the Pages list (`onClose`: in a sheet, which closes). */
export function PagePanel({ site, entry, locale, days, title, onClose }: { site: string; entry: string; locale: string | null; days: Days; /** The row's title, until its numbers are read. */ title: string | null; onClose?: (() => void) | undefined }) {
  const { t } = useI18n();
  const { changeset } = useWorkingIn();
  const query = useEntryStatistics(site, entry, locale, days);
  const name = query.data?.entry.title ?? title ?? t("entry.untitled");
  return (
    <section className="panel stats-page-panel" aria-labelledby="stats-page-title" data-testid="stats-page-panel">
      <header className="panel-header">
        <h2 id="stats-page-title" className="panel-title">
          {name}
        </h2>
        <div className="panel-action">
          <Link to="/entries/$id" params={{ id: entry }} search={{ ...(locale ? { locale } : {}), ...(changeset ? { changeset } : {}) }} className="button button-secondary button-sm">
            <Icon name="pencil" />
            {t("stats.page.edit")}
          </Link>
          {onClose ? <Button size="sm" variant="quiet" icon="close" aria-label={t("stats.page.close")} onPress={onClose} /> : null}
        </div>
      </header>
      {query.isError ? <ProblemNotice error={query.error} /> : query.data ? <Sections site={site} data={query.data} days={days} apart={false} /> : <Loading label={t("common.loading")} />}
    </section>
  );
}

/**
 * The entry editor's own: the last 28 days of a page that has been published, on a site that has counted something. A
 * person whose grant leaves the page out sees nothing rather than a refusal beside their form.
 */
export function EntryStatisticsPanel({ site, entry, locale }: { site: string | null; entry: string; locale: string | null }) {
  const { t } = useI18n();
  const shown = showsStatistics(useAccess().data);
  const findings = useFindings(site);
  const counted = findings.data !== undefined && !neverCounted(findings.data.collecting);
  const query = useEntryStatistics(site, entry, locale, DEFAULT_DAYS, shown && counted);
  if (!shown || !counted || site === null || isAroniaError(query.error, "refused")) return null;
  return (
    <Panel id="stats-entry" title={t("stats.entry.title")} className="stats-page-panel stats-in-editor">
      {query.isError ? <ProblemNotice error={query.error} /> : query.data ? <Sections site={site} data={query.data} days={DEFAULT_DAYS} apart /> : <Loading label={t("common.loading")} />}
    </Panel>
  );
}

function Sections({ site, data, days, apart }: { site: string; data: EntryStatistics; days: Days; apart: boolean }) {
  const { t, day, list, number } = useI18n();
  const collecting = useFindings(site).data?.collecting;
  const people = useSince(collecting, "people", data.from, days);
  const bots = useSince(collecting, "bots", data.from, days);
  const kinds = (["aiSearch", "person", "training"] as const).filter((k) => data.fetchesByKind[k] > 0);
  const fetched = t("stats.page.fetched", { count: data.fetches });
  return (
    <>
      <div className="stats-section">
        <h3>{t("stats.people.title")}</h3>
        <PartOff collecting={collecting} part="people" />
        <Figure value={data.views} unit={t("stats.viewsWord", { count: data.views })}>
          <Change change={data.change} count={data.views} before={people.before} />
        </Figure>
        <LineChart
          values={data.viewSeries}
          from={data.from}
          tone="people"
          label={t("stats.chart.views", { count: data.views })}
          unit={(count) => t("stats.views", { count })}
          column={t("stats.chart.views.column")}
          published={data.publishes.map((p) => p.at.slice(0, 10))}
          note={people.note}
        />
      </div>
      {apart ? (
        <div className="stats-section">
          <h3>{t("stats.ai.title")}</h3>
          <PartOff collecting={collecting} part="bots" />
          <Figure value={data.fetches} unit={t("stats.fetchesWord", { count: data.fetches })} />
          <LineChart
            values={data.fetchSeries}
            from={data.from}
            tone="ai"
            height={128}
            label={t("stats.chart.fetches", { count: data.fetches })}
            unit={(count) => t("stats.fetches", { count })}
            column={t("stats.chart.fetches.column")}
            published={data.publishes.map((p) => p.at.slice(0, 10))}
            note={bots.note}
          />
        </div>
      ) : null}
      <div className="stats-section">
        <h3>{t("stats.page.aiSearch")}</h3>
        {apart ? null : <PartOff collecting={collecting} part="bots" />}
        <p className="stats-note">
          {data.published ? t("stats.page.lastPublished", { date: day(data.published, "long") }) : t("stats.page.notPublished")}{" "}
          {data.fetches === 0 ? t("stats.page.notFetched") : kinds.length === 0 ? `${fetched}.` : t("stats.page.fetchedKinds", { fetched, kinds: list(kinds.map((k) => t(`stats.page.kind.${k}`, { count: number(data.fetchesByKind[k]) }))) })}
        </p>
        {data.bots.length === 0 ? (
          <p className="stats-note">{t("stats.page.noBots")}</p>
        ) : (
          <ul className="stats-bots" aria-label={t("stats.page.bots")}>
            {data.bots.map((bot) => (
              <li key={bot.bot}>
                <span className="stats-bot">{bot.bot}</span>
                <span className="stats-bot-day">{bot.lastFetched ? day(bot.lastFetched) : t("stats.page.never")}</span>
                <SinceBadge since={bot.lastFetched ? bot.since : null} />
              </li>
            ))}
          </ul>
        )}
        <p className="stats-note muted">{t("stats.cdn")}</p>
      </div>
      <div className="stats-section">
        <h3>{t("stats.page.searches")}</h3>
        <PartOff collecting={collecting} part="search" />
        {data.searches.length === 0 ? (
          <p className="stats-note">{t("stats.page.noSearches")}</p>
        ) : (
          <ul className="stats-bots stats-terms">
            {data.searches.map((s, i) => (
              <li key={i}>
                <span className="stats-bot">{s.term}</span>
                <span className="stats-num">{t("stats.page.clicks", { count: s.clicks })}</span>
              </li>
            ))}
          </ul>
        )}
      </div>
    </>
  );
}
