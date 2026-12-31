// One of the Statistics section's pages (docs/spec/13-admin.md#statistics) as a document: its place in the section, the
// period and the page's own filters in the panel, that this host doesn't count when it doesn't, and how the numbers are
// counted under them.
import type { ReactNode } from "react";
import { DocumentPage } from "../../components/DocumentPage.js";
import { ListFiltersButton, ListPanel } from "../../components/ListPanel.js";
import { SelectField } from "../../components/ui.js";
import { useSite } from "../../app.js";
import { siteLabelOf } from "../../model/site.js";
import { useI18n } from "../../i18n/i18n.js";
import type { PlainKey } from "../../i18n/types.js";
import { DAYS, DEFAULT_DAYS, type Days } from "../../model/statistics.js";
import { HowCounted, OffHere, useStatisticsSite } from "./parts.js";

const DAY_LABELS: { readonly [D in Days]: PlainKey } = { 7: "stats.days.7", 28: "stats.days.28", 90: "stats.days.90" };

export interface StatisticsFilters {
  days: Days;
  onDays: (days: Days) => void;
  /** How many of the page's own filters are set (the period is counted here). */
  active?: number;
  /** Back to the usual period, and none of the page's own filters. */
  onClear: () => void;
  /** How many the list shows; null for a page without a list, and while it is read. */
  count?: string | null;
  /** The page's own filter, before the period. */
  children?: ReactNode;
  /** After the period: how the list is sorted. */
  sort?: ReactNode;
}

/** `filters` is left out by the page that is always about the last 28 days (To do). */
export function StatisticsPage({ title, lede, filters, problem, children }: { title: string; lede?: ReactNode; filters?: StatisticsFilters; problem?: unknown; children: ReactNode }) {
  const { t, lang } = useI18n();
  const { sites } = useSite();
  const { site, collecting } = useStatisticsSite();
  const active = filters ? (filters.active ?? 0) + (filters.days === DEFAULT_DAYS ? 0 : 1) : 0;
  // What the numbers are for: the filters that say it aren't always in sight.
  const about = filters ? (
    <>
      <span data-testid="stats-about">{[...(site ? [siteLabelOf(sites, site, lang)] : []), site ? t(DAY_LABELS[filters.days]).toLocaleLowerCase(lang) : t(DAY_LABELS[filters.days])].join(", ")}</span>
      {lede ? <>. {lede}</> : null}
    </>
  ) : (
    lede
  );
  return (
    // To do is the section's own first page: the section's step leads there from the others.
    <DocumentPage title={title} trail={[{ label: t("nav.statistics"), to: filters ? "/statistics" : undefined }]} lede={about} tools={filters ? <ListFiltersButton active={active} search={false} /> : null} problem={problem}>
      {filters ? (
        <ListPanel name={title} active={active} onClear={filters.onClear} count={filters.count ?? null}>
          {filters.children}
          <SelectField
            label={t("stats.period")}
            value={String(filters.days)}
            options={DAYS.map((d) => ({ id: String(d), label: t(DAY_LABELS[d]) }))}
            onChange={(value) => filters.onDays(DAYS.find((d) => String(d) === value) ?? DEFAULT_DAYS)}
          />
          {filters.sort}
        </ListPanel>
      ) : null}
      {collecting ? <OffHere collecting={collecting} /> : null}
      {children}
      <HowCounted />
    </DocumentPage>
  );
}
