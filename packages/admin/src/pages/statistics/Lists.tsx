// Searches, Missing pages and Sources (docs/spec/13-admin.md#statistics): the lists about the whole site. For somebody
// whose grant doesn't reach all of it the core refuses them, and the refusal shows. Search terms, addresses and hosts
// were sent by strangers: they are shown as text, never as links.
import { useInfiniteQuery, useQuery } from "@tanstack/react-query";
import { Link, useNavigate } from "@tanstack/react-router";
import { Fragment, useEffect, useRef, useState } from "react";
import { useApp } from "../../app.js";
import { Bars } from "../../components/Charts.js";
import { EmptyDocument, Read } from "../../components/DocumentPage.js";
import { Icon } from "../../components/icons.js";
import { PanelChoice } from "../../components/ListPanel.js";
import { Loading, ProblemNotice } from "../../components/Problem.js";
import { Badge, Button, Panel } from "../../components/ui.js";
import { useI18n } from "../../i18n/i18n.js";
import type { PlainKey } from "../../i18n/types.js";
import { DEFAULT_DAYS, readMissingSearch, readPeriod, readSearchesSearch, SEARCH_FILTERS, type Days, type MissingSearch, type PeriodSearch, type SearchesSearch, type SearchFilter, type SearchRow } from "../../model/statistics.js";
import { useOtherLanguage } from "../content/ContentLayout.js";
import { useListCount } from "../content/EntryList.js";
import { useStatisticsActions } from "./actions.js";
import { Change, keptFor, More, PartOff, useSince, useStatisticsSite } from "./parts.js";
import { StatisticsPage } from "./StatisticsPage.js";

export function StatisticsSearchesPage({ search }: { search: SearchesSearch }) {
  const { t } = useI18n();
  const counted = useListCount();
  const { api } = useApp();
  const navigate = useNavigate();
  const { site, collecting } = useStatisticsSite();
  const languageOf = useOtherLanguage(site);
  const days = search.days ?? DEFAULT_DAYS;
  const filter = search.filter ?? null;
  const query = useInfiniteQuery({
    queryKey: ["statistics", site, "searches", days, filter],
    enabled: site !== null,
    queryFn: ({ pageParam }) => api.call("statistics.searches", { site, days, ...(filter ? { filter } : {}), ...(pageParam ? { cursor: pageParam } : {}) }),
    initialPageParam: null as string | null,
    getNextPageParam: (page) => page.cursor,
    placeholderData: keptFor(site, days),
    staleTime: 60_000,
  });
  const first = query.data?.pages[0];
  const items = query.data?.pages.flatMap((p) => p.items) ?? [];
  const go = (next: SearchesSearch) => void navigate({ to: "/statistics/searches", search: next, replace: true });
  const choose = (next: SearchFilter | "all") => go({ ...(search.days ? { days: search.days } : {}), ...(next === "all" ? {} : { filter: next }) });
  // Made, but too seldom for their words to be shown, or past a day's limit.
  const unlisted = !filter && first !== undefined && first.hidden.searches + first.other.searches > 0;
  return (
    <StatisticsPage
      title={t("stats.tab.searches")}
      filters={{
        days,
        onDays: (next) => go(readSearchesSearch({ ...search, days: next })),
        active: filter ? 1 : 0,
        onClear: () => go({}),
        count: query.isSuccess && !query.isPlaceholderData ? counted(items.length, query.hasNextPage) : null,
        children: <PanelChoice label={t("stats.pages.show")} value={filter ?? "all"} onChange={choose} options={(["all", ...SEARCH_FILTERS] as const).map((id) => ({ id, label: t(`stats.searches.${id}`) }))} />,
      }}
    >
      <PartOff collecting={collecting} part="search" />
      <Read query={query}>
        {() => (
          <div aria-busy={query.isPlaceholderData}>
            {items.length === 0 ? (
              <EmptyDocument icon="search" title={t(filter ? "stats.searches.empty" : unlisted ? "stats.searches.unlisted" : "stats.none.title")}>
                {filter || unlisted ? null : t("stats.none.text")}
              </EmptyDocument>
            ) : (
              // Afresh for another period: the rows that were open close.
              <SearchTable key={days} items={items} days={search.days} term={search.term} languageOf={languageOf} />
            )}
            <More query={query} />
            {first && !filter && first.hidden.searches > 0 ? <p className="stats-note stats-after">{t("stats.searches.hidden", { count: first.hidden.searches })}</p> : null}
            {first && !filter && first.other.searches > 0 ? <p className="stats-note stats-after">{t("stats.searches.other", { count: first.other.searches })}</p> : null}
          </div>
        )}
      </Read>
    </StatisticsPage>
  );
}

function SearchTable({ items, days, term, languageOf }: { items: readonly SearchRow[]; days: Days | undefined; /** The search the address names, open from the start. */ term: string | undefined; languageOf: (locale: string | null) => string | null }) {
  const { t } = useI18n();
  const [open, setOpen] = useState<ReadonlySet<string>>(new Set());
  const toggle = (key: string) =>
    setOpen((now) => {
      const next = new Set(now);
      if (!next.delete(key)) next.add(key);
      return next;
    });
  return (
    <div className="table-card">
      <table className="list stats-table stats-searches-table" aria-label={t("stats.searches.table")}>
        <thead>
          <tr>
            <th scope="col">{t("stats.searches.search")}</th>
            <th scope="col" className="stats-num">
              {t("stats.searches.times")}
            </th>
            <th scope="col" className="stats-num">
              {t("stats.searches.results")}
            </th>
            <th scope="col" className="stats-num">
              {t("stats.searches.clicked")}
            </th>
          </tr>
        </thead>
        <tbody>
          {items.map((item) => {
            const key = `${item.locale}:${item.term}`;
            return <SearchRowView key={key} item={item} days={days} language={languageOf(item.locale)} named={item.term === term} open={open.has(key) !== (item.term === term)} onToggle={() => toggle(key)} />;
          })}
        </tbody>
      </table>
    </div>
  );
}

/** A search, opened to the pages people chose from what it gave. */
function SearchRowView({ item, days, language, named, open, onToggle }: { item: SearchRow; days: SearchesSearch["days"]; language: string | null; /** The address names it: shown when the list comes. */ named: boolean; open: boolean; onToggle: () => void }) {
  const { t, number, percent } = useI18n();
  const row = useRef<HTMLTableRowElement>(null);
  useEffect(() => {
    if (named) row.current?.scrollIntoView?.({ block: "center" });
  }, [named]);
  return (
    <Fragment>
      <tr ref={row} data-open={open ? "" : undefined}>
        <td>
          <button type="button" className="stats-open" aria-expanded={open} onClick={onToggle}>
            <Icon name={open ? "chevronDown" : "chevronRight"} />
            <span className="stats-term">{item.term}</span>
          </button>
          {language ? <span className="cell-detail stats-under-open">{language}</span> : null}
        </td>
        <td className="stats-num" data-label={t("stats.searches.times")}>
          {number(item.searches)}
        </td>
        <td className="stats-num" data-label={t("stats.searches.results")}>
          {item.results === 0 ? <Badge tone="warning">{t("stats.searches.none")}</Badge> : number(item.results)}
        </td>
        <td className="stats-num" data-label={t("stats.searches.clicked")}>
          {item.results === 0 && item.clicks === 0 ? "–" : percent(item.clickRate)}
        </td>
      </tr>
      {open ? (
        <tr className="stats-opened" data-testid="stats-opened">
          <td colSpan={4}>
            {item.entries.length === 0 ? (
              <p className="stats-note">{t(item.clicks > 0 ? "stats.searches.openedGone" : "stats.searches.openedNothing")}</p>
            ) : (
              <>
                <p className="stats-note">{t("stats.searches.opened")}</p>
                <ul className="stats-bots stats-terms">
                  {item.entries.map(({ entry, clicks }) => (
                    <li key={entry.id}>
                      <Link to="/statistics/pages" search={{ ...(days ? { days } : {}), entry: entry.id, locale: entry.locale }} className="stats-bot">
                        {entry.title ?? t("entry.untitled")}
                      </Link>
                      <span className="stats-num">{t("stats.page.clicks", { count: clicks })}</span>
                    </li>
                  ))}
                </ul>
              </>
            )}
          </td>
        </tr>
      ) : null}
    </Fragment>
  );
}

export function StatisticsMissingPage({ search }: { search: MissingSearch }) {
  const { t, number, list } = useI18n();
  const counted = useListCount();
  const { api } = useApp();
  const navigate = useNavigate();
  const { site, collecting } = useStatisticsSite();
  const actions = useStatisticsActions(site);
  const languageOf = useOtherLanguage(site);
  const days = search.days ?? DEFAULT_DAYS;
  const by = search.by ?? "people";
  const query = useInfiniteQuery({
    queryKey: ["statistics", site, "missing", days, by],
    enabled: site !== null,
    queryFn: ({ pageParam }) => api.call("statistics.missing", { site, days, by, ...(pageParam ? { cursor: pageParam } : {}) }),
    initialPageParam: null as string | null,
    getNextPageParam: (page) => page.cursor,
    staleTime: 60_000,
  });
  const first = query.data?.pages[0];
  const items = query.data?.pages.flatMap((p) => p.items) ?? [];
  const bots = by === "bots";
  const go = (next: MissingSearch) => void navigate({ to: "/statistics/missing", search: next, replace: true });
  // Nothing in the list, with more to look through or requests for addresses that weren't kept apart, isn't nothing at all.
  const nothing = query.hasNextPage ? "stats.missing.outOfReach" : first && first.other.requests > 0 ? "stats.missing.unlisted" : "stats.missing.noneTitle";
  return (
    <StatisticsPage
      title={t("stats.tab.missing")}
      lede={t("stats.missing.lede")}
      filters={{
        days,
        onDays: (next) => go(readMissingSearch({ ...search, days: next })),
        active: bots ? 1 : 0,
        onClear: () => go({}),
        count: query.isSuccess ? counted(items.length, query.hasNextPage) : null,
        children: (
          <PanelChoice
            label={t("stats.missing.by")}
            value={by}
            onChange={(next) => go(readMissingSearch({ ...search, by: next }))}
            options={[
              { id: "people", label: t("stats.missing.people") },
              { id: "bots", label: t("stats.missing.bots") },
            ]}
          />
        ),
      }}
    >
      <PartOff collecting={collecting} part={bots ? "bots" : "people"} />
      <Read query={query}>
        {() => (
          <div>
            {items.length === 0 ? (
              <EmptyDocument icon={nothing === "stats.missing.noneTitle" ? "check" : "link"} title={t(nothing)}>
                {nothing === "stats.missing.noneTitle" ? t("stats.missing.none") : null}
              </EmptyDocument>
            ) : (
              <div className="table-card">
                <table className="list stats-table stats-missing-table" aria-label={t("stats.missing.table")}>
                  <thead>
                    <tr>
                      <th scope="col">{t("stats.missing.address")}</th>
                      {bots ? <th scope="col">{t("stats.missing.askedBy")}</th> : null}
                      <th scope="col" className="stats-num">
                        {t("stats.missing.requests")}
                      </th>
                      {actions.createRedirect ? (
                        <th scope="col">
                          <span className="visually-hidden">{t("stats.missing.actions")}</span>
                        </th>
                      ) : null}
                    </tr>
                  </thead>
                  <tbody>
                    {items.map((item) => (
                      <tr key={`${item.locale ?? ""}:${item.path}`}>
                        <td>
                          <code>{item.path}</code>
                          {languageOf(item.locale) ? <span className="cell-detail">{languageOf(item.locale)}</span> : null}
                        </td>
                        {bots ? (
                          <td className="cell-muted" data-label={t("stats.missing.askedBy")}>
                            {list(item.bots.map((b) => (b.bot === "other" ? t("stats.sources.unnamed") : b.bot)))}
                          </td>
                        ) : null}
                        <td className="stats-num" data-label={t("stats.missing.requests")}>
                          {number(item.requests)}
                        </td>
                        {actions.createRedirect ? (
                          <td className="cell-actions">
                            <Button size="sm" onPress={() => actions.createRedirect?.({ path: item.path, locale: item.locale })} aria-label={t("stats.action.about", { action: t("stats.action.redirect"), what: item.path })}>
                              {t("stats.action.redirect")}
                            </Button>
                          </td>
                        ) : null}
                      </tr>
                    ))}
                  </tbody>
                </table>
              </div>
            )}
            <More query={query} />
            {first && first.other.requests > 0 ? <p className="stats-note stats-after">{t("stats.missing.other", { count: first.other.requests })}</p> : null}
          </div>
        )}
      </Read>
      {actions.dialogs}
    </StatisticsPage>
  );
}

const GROUPS: { readonly [group: string]: { name: PlainKey; detail?: PlainKey } } = {
  ai: { name: "stats.sources.group.ai", detail: "stats.sources.group.ai.detail" },
  search: { name: "stats.sources.group.search" },
  social: { name: "stats.sources.group.social" },
  direct: { name: "stats.sources.group.direct" },
  other: { name: "stats.sources.group.other" },
};

const KINDS: { readonly [kind: string]: { name: PlainKey; detail: PlainKey } } = {
  person: { name: "stats.sources.kind.person", detail: "stats.sources.kind.person.detail" },
  aiSearch: { name: "stats.sources.kind.aiSearch", detail: "stats.sources.kind.aiSearch.detail" },
  training: { name: "stats.sources.kind.training", detail: "stats.sources.kind.training.detail" },
  search: { name: "stats.sources.kind.search", detail: "stats.sources.kind.search.detail" },
  other: { name: "stats.sources.kind.other", detail: "stats.sources.kind.other.detail" },
};

/** How many sites are listed before Show more. */
const HOSTS_SHOWN = 8;

export function StatisticsSourcesPage({ search }: { search: PeriodSearch }) {
  const { t } = useI18n();
  const { api } = useApp();
  const { site, collecting } = useStatisticsSite();
  const days = search.days ?? DEFAULT_DAYS;
  const referrers = useQuery({ queryKey: ["statistics", site, "referrers", days], enabled: site !== null, queryFn: () => api.call("statistics.referrers", { site, days }), staleTime: 60_000 });
  const bots = useQuery({ queryKey: ["statistics", site, "bots", days], enabled: site !== null, queryFn: () => api.call("statistics.bots", { site, days }), staleTime: 60_000 });
  const { before } = useSince(collecting, "bots", bots.data?.from, days);
  const navigate = useNavigate();
  const go = (next: PeriodSearch) => void navigate({ to: "/statistics/sources", search: next, replace: true });
  return (
    <StatisticsPage title={t("stats.tab.sources")} filters={{ days, onDays: (next) => go(readPeriod({ days: next })), onClear: () => go({}) }}>
      {/* Refused once, for both: said once. */}
      {referrers.isError && bots.isError ? (
        <Read query={referrers}>{() => null}</Read>
      ) : (
        <div className="stats-sources">
          <Panel id="stats-referrers" title={t("stats.sources.people")}>
            {referrers.isError ? (
              <ProblemNotice error={referrers.error} />
            ) : referrers.data ? (
              <div className="stats-pad stats-stack-tight">
                <PartOff collecting={collecting} part="people" />
                {referrers.data.entrances === 0 ? (
                  <p className="stats-note">{t("stats.sources.noPeople")}</p>
                ) : (
                  <>
                    <Bars
                      tone="people"
                      label={t("stats.sources.people")}
                      rows={referrers.data.groups.map((g) => {
                        const known = GROUPS[g.group];
                        return { id: g.group, name: known ? t(known.name) : g.group, detail: known?.detail ? t(known.detail) : undefined, value: g.entrances };
                      })}
                    />
                    <Hosts key={days} hosts={referrers.data.hosts} other={referrers.data.other.entrances} />
                  </>
                )}
              </div>
            ) : (
              <Loading label={t("common.loading")} />
            )}
          </Panel>
          <Panel id="stats-bot-kinds" title={t("stats.sources.bots")}>
            {bots.isError ? (
              <ProblemNotice error={bots.error} />
            ) : bots.data ? (
              <div className="stats-pad stats-stack-tight">
                <PartOff collecting={collecting} part="bots" />
                {bots.data.kinds.every((k) => k.fetches === 0) ? (
                  <p className="stats-note">{t("stats.sources.noBots")}</p>
                ) : (
                  <>
                    <Bars
                      tone="ai"
                      label={t("stats.sources.bots")}
                      rows={bots.data.kinds.map((k) => {
                        const known = KINDS[k.kind];
                        return { id: k.kind, name: known ? t(known.name) : k.kind, detail: known ? t(known.detail) : undefined, value: k.fetches };
                      })}
                    />
                    <BotList kinds={bots.data.kinds} before={before} />
                  </>
                )}
                <p className="stats-note">{t("stats.cdn")}</p>
              </div>
            ) : (
              <Loading label={t("common.loading")} />
            )}
          </Panel>
        </div>
      )}
    </StatisticsPage>
  );
}

function Hosts({ hosts, other }: { hosts: readonly { host: string; name: string | null; entrances: number }[]; other: number }) {
  const { t, number } = useI18n();
  const [all, setAll] = useState(false);
  if (hosts.length === 0) return null;
  const shown = all ? hosts : hosts.slice(0, HOSTS_SHOWN);
  return (
    <div className="stats-by-name">
      <h3 id="stats-hosts">{t("stats.sources.hosts")}</h3>
      <ul className="stats-bots stats-terms" aria-labelledby="stats-hosts">
        {shown.map((h) => (
          <li key={h.host}>
            <span className="stats-bot">
              {h.name ?? h.host}
              {h.name ? <span className="cell-detail">{h.host}</span> : null}
            </span>
            <span className="stats-num">{number(h.entrances)}</span>
          </li>
        ))}
        {other > 0 && shown.length === hosts.length ? (
          <li>
            <span className="stats-bot">{t("stats.sources.otherHosts")}</span>
            <span className="stats-num">{number(other)}</span>
          </li>
        ) : null}
      </ul>
      {shown.length < hosts.length ? (
        <Button size="sm" variant="quiet" onPress={() => setAll(true)}>
          {t("stats.sources.moreHosts", { count: hosts.length - shown.length })}
        </Button>
      ) : null}
    </div>
  );
}

function BotList({ kinds, before }: { kinds: readonly { kind: string; bots: readonly { bot: string; fetches: number; change: number | null; lastDay: string }[] }[]; before: boolean | null }) {
  const { t, number, day } = useI18n();
  const bots = kinds.flatMap((k) => k.bots.map((b) => ({ ...b, kind: k.kind }))).sort((a, b) => b.fetches - a.fetches);
  return (
    <div className="stats-by-name">
      <h3 id="stats-bot-names">{t("stats.sources.byName")}</h3>
      <p className="stats-note">{t("stats.sources.byNameLede")}</p>
      <ul className="stats-bots stats-named" aria-labelledby="stats-bot-names">
        {bots.map((b) => {
          const kind = KINDS[b.kind];
          return (
            <li key={`${b.kind}:${b.bot}`}>
              <span className="stats-bot">
                {b.bot === "other" ? t("stats.sources.unnamed") : b.bot}
                <span className="cell-detail">{[...(b.bot === "other" ? [] : [kind ? t(kind.name) : b.kind]), `${t("stats.sources.last")} ${day(b.lastDay)}`].join(" · ")}</span>
              </span>
              <Change change={b.change} count={b.fetches} before={before} />
              <span className="stats-num">{number(b.fetches)}</span>
            </li>
          );
        })}
      </ul>
    </div>
  );
}
