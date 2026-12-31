// Pages (docs/spec/13-admin.md#statistics): every published page by how much people read it or AI fetches it, a filter for
// each thing the core can tell of one, and the chosen page's numbers beside the list, or in a sheet where there is no
// room. The filter, the sort and the page are in the address, and what chooses them in the panel.
import { useInfiniteQuery } from "@tanstack/react-query";
import { Link, useNavigate } from "@tanstack/react-router";
import { useMemo, useRef } from "react";
import { Dialog, Modal, ModalOverlay } from "react-aria-components";
import { useApp } from "../../app.js";
import { Spark, useWidth } from "../../components/Charts.js";
import { Icon } from "../../components/icons.js";
import { EmptyDocument, Read } from "../../components/DocumentPage.js";
import { PanelChoice } from "../../components/ListPanel.js";
import { SelectField } from "../../components/ui.js";
import { useI18n } from "../../i18n/i18n.js";
import { typeLabel } from "../../model/form.js";
import { DEFAULT_DAYS, PAGE_FILTERS, readPagesSearch, type PageFilter, type PageRow, type PagesSearch } from "../../model/statistics.js";
import { useContentModel } from "../content/ContentLayout.js";
import { useListCount } from "../content/EntryList.js";
import { useOtherLanguage } from "./Finding.js";
import { PagePanel } from "./PagePanel.js";
import { Change, keptFor, More, PartOff, useSince, useStatisticsSite } from "./parts.js";
import { StatisticsPage } from "./StatisticsPage.js";

/** The width from which a page's numbers go beside the list. */
const BESIDE = 860;

export function StatisticsPagesPage({ search }: { search: PagesSearch }) {
  const { t } = useI18n();
  const counted = useListCount();
  const { api } = useApp();
  const navigate = useNavigate();
  const box = useRef<HTMLDivElement>(null);
  const width = useWidth(box);
  const { site, collecting } = useStatisticsSite();
  const languageOf = useOtherLanguage(site);
  const days = search.days ?? DEFAULT_DAYS;
  const filter = search.filter ?? null;
  const sort = search.sort ?? "views";
  const query = useInfiniteQuery({
    queryKey: ["statistics", site, "pages", days, filter, sort],
    enabled: site !== null,
    queryFn: ({ pageParam }) => api.call("statistics.pages", { site, days, sort, ...(filter ? { filter } : {}), ...(pageParam ? { cursor: pageParam } : {}) }),
    initialPageParam: null as string | null,
    getNextPageParam: (page) => page.cursor,
    placeholderData: keptFor(site, days),
    staleTime: 60_000,
  });
  const first = query.data?.pages[0];
  const items = useMemo(() => query.data?.pages.flatMap((p) => p.items) ?? [], [query.data]);
  const counts = first?.counts ?? null;
  const beside = width !== null && width >= BESIDE;
  // Beside the list a page is always shown: the one in the address, else the first.
  const at = search.entry ? { id: search.entry, locale: search.locale ?? null } : beside && items[0] ? { id: items[0].entry.id, locale: items[0].entry.locale } : null;
  const row = items.find((i) => i.entry.id === at?.id && (at.locale === null || i.entry.locale === at.locale));
  const go = (next: PagesSearch) => void navigate({ to: "/statistics/pages", search: next, replace: true });
  const { entry: _entry, locale: _locale, ...list } = search;
  const choose = (next: PageFilter | "all") => {
    const { filter: _filter, ...rest } = list;
    go(next === "all" ? rest : { ...rest, filter: next });
  };
  const sortBy = (next: "views" | "fetches") => {
    const { sort: _sort, ...rest } = list;
    go(next === "fetches" ? { ...rest, sort: next } : rest);
  };
  const { before } = useSince(collecting, "people", first?.from, days);
  const head = (key: "views" | "fetches", label: string) => (
    <th scope="col" className="stats-num" aria-sort={sort === key ? "descending" : "none"}>
      <button type="button" className="stats-sort" onClick={() => sortBy(key)}>
        {label}
        {sort === key ? <Icon name="arrowDown" /> : null}
      </button>
    </th>
  );
  // A filter the period can't tell isn't offered.
  const filters = PAGE_FILTERS.filter((f) => !(f === "readLess" && days === 90));
  return (
    <StatisticsPage
      title={t("stats.tab.pages")}
      filters={{
        days,
        onDays: (next) => go(readPagesSearch({ ...search, days: next })),
        active: filter ? 1 : 0,
        onClear: () => go(search.sort ? { sort: search.sort } : {}),
        count: query.isSuccess && !query.isPlaceholderData ? counted(items.length, query.hasNextPage) : null,
        children: (
          <PanelChoice
            label={t("stats.pages.show")}
            value={filter ?? "all"}
            onChange={choose}
            options={(["all", ...filters] as const).map((id) => ({ id, label: t(`stats.pages.${id}`), count: counts?.[id] ?? undefined }))}
          />
        ),
        sort: (
          <SelectField
            label={t("stats.pages.sort")}
            value={sort}
            onChange={sortBy}
            options={[
              { id: "views", label: t("stats.pages.views") },
              { id: "fetches", label: t("stats.pages.fetches") },
            ]}
          />
        ),
      }}
    >
      <PartOff collecting={collecting} part="people" />
      <PartOff collecting={collecting} part="bots" />
      <div ref={box}>
        <Read query={query}>
          {() => (
            <div className={beside && at ? "stats-pages stats-pages-beside" : "stats-pages"} aria-busy={query.isPlaceholderData}>
              <div>
                {items.length === 0 ? (
                  <EmptyDocument icon="content" title={query.hasNextPage ? t("stats.pages.outOfReach") : filter ? t("stats.pages.none") : t("stats.pages.noneAll")} />
                ) : (
                  <div className="table-card">
                    <table className="list stats-table stats-pages-table" aria-label={t("stats.pages.table")}>
                      <thead>
                        <tr>
                          <th scope="col">{t("stats.pages.page")}</th>
                          {head("views", t("stats.pages.views"))}
                          <td className="stats-spark-cell" />
                          <th scope="col" className="stats-num">
                            {t("stats.pages.change")}
                          </th>
                          {head("fetches", t("stats.pages.fetches"))}
                        </tr>
                      </thead>
                      <tbody>
                        {items.map((item) => (
                          <Row key={`${item.entry.id}:${item.entry.locale}`} item={item} search={list} chosen={item === row} language={languageOf(item.entry.locale)} before={before} />
                        ))}
                      </tbody>
                    </table>
                  </div>
                )}
                <More query={query} />
                {items.length === 0 ? null : <p className="stats-note stats-after">{t("stats.cdn")}</p>}
              </div>
              {beside && at && site ? <PagePanel key={`${at.id}:${at.locale}`} site={site} entry={at.id} locale={at.locale} days={days} title={row?.entry.title ?? null} /> : null}
            </div>
          )}
        </Read>
      </div>
      {site ? (
        <ModalOverlay className="modal-overlay drawer-overlay" isOpen={!beside && width !== null && at !== null} onOpenChange={(open) => (open ? undefined : go(list))} isDismissable>
          <Modal className="drawer stats-drawer">
            <Dialog className="stats-drawer-dialog" aria-labelledby="stats-page-title">
              {at ? <PagePanel site={site} entry={at.id} locale={at.locale} days={days} title={row?.entry.title ?? null} onClose={() => go(list)} /> : null}
            </Dialog>
          </Modal>
        </ModalOverlay>
      ) : null}
    </StatisticsPage>
  );
}

function Row({ item, search, chosen, language, before }: { item: PageRow; search: PagesSearch; chosen: boolean; language: string | null; before: boolean | null }) {
  const { t, number, day } = useI18n();
  const { model } = useContentModel();
  const { entry } = item;
  return (
    <tr data-chosen={chosen ? "" : undefined}>
      <td>
        <Link to="/statistics/pages" search={{ ...search, entry: entry.id, locale: entry.locale }} replace resetScroll={false} className="cell-title" aria-current={chosen ? "true" : undefined}>
          {entry.title ?? t("entry.untitled")}
        </Link>
        <span className="cell-detail">
          {[...(model ? [typeLabel(model, entry.type)] : []), ...(language ? [language] : [])].map((said) => `${said} · `)}
          <span className="stats-together">{t("stats.pages.published", { date: day(item.published) })}</span>
        </span>
      </td>
      <td className="stats-num">
        {number(item.views)}
        <span className="stats-phone-unit"> {t("stats.viewsWord", { count: item.views })}</span>
      </td>
      <td className="stats-spark-cell">
        <Spark values={item.viewSeries} tone="people" />
      </td>
      <td className="stats-num stats-change-cell">
        <Change change={item.change} count={item.views} before={before} />
      </td>
      <td className="stats-num stats-ai-cell">
        {number(item.fetches)}
        <span className="stats-phone-unit"> {t("stats.unit.fetches", { count: item.fetches })}</span>
      </td>
    </tr>
  );
}
