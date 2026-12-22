// What the Statistics section's pages share (docs/spec/13-admin.md#statistics): how a change is said, a total beside its
// chart, the notices for a host that doesn't count (or a part of it that is switched off), and the site's findings, which
// also say what is being counted.
import { useQuery } from "@tanstack/react-query";
import type { ReactNode } from "react";
import { showsStatistics, useAccess, useApp, useSite } from "../../app.js";
import { Icon } from "../../components/icons.js";
import { Badge, Button, Notice, Panel } from "../../components/ui.js";
import { useI18n } from "../../i18n/i18n.js";
import { changeOf, countedBefore, type Collecting, type Days, type Part } from "../../model/statistics.js";

/** Where setting the module up is described, and what its numbers count and leave out. */
const SETUP_DOCS = "https://getaronia.com/docs/how-to/statistics";
const COUNTING_DOCS = "https://getaronia.com/docs/topics/statistics";

/** A site's findings (the last 28 days), with what it counts and whether the person sees the whole site. */
export function useFindings(site: string | null, enabled = true) {
  const { api } = useApp();
  const shown = showsStatistics(useAccess().data);
  return useQuery({
    queryKey: ["statistics", site, "findings"],
    enabled: enabled && shown && site !== null,
    queryFn: () => api.call("statistics.findings", { site }),
    staleTime: 60_000,
  });
}

/**
 * What a list shows while another filter of it is read: the rows it had, so the page doesn't jump. Never another site's or
 * period's: those would stand under a heading they aren't about. For queries keyed `["statistics", site, list, days, …]`.
 */
export function keptFor(site: string | null, days: Days) {
  return <T,>(previous: T | undefined, before: { queryKey: readonly unknown[] } | undefined): T | undefined => (before?.queryKey[1] === site && before.queryKey[3] === days ? previous : undefined);
}

/** The section's site and what it counts, for a tab's page. */
export function useStatisticsSite() {
  const { site, allSites, ready } = useSite();
  const findings = useFindings(site, ready && !allSites);
  return { site, findings, collecting: findings.data?.collecting };
}

/** A change from the period before, in words as well as with an arrow. `days`: also what it is compared with. */
export function Change({ change, count, before, days }: { change: number | null; count: number; before: boolean | null; days?: Days }) {
  const { t, percent } = useI18n();
  const said = changeOf(change, count, before);
  if (said === null) return null;
  const from = days ? ` ${t("stats.change.from", { count: days })}` : "";
  if (said.kind === "new") return <span className="stats-change">{t("stats.change.new")}</span>;
  if (said.kind === "early") return <span className="stats-change stats-change-early">{t("stats.change.early")}</span>;
  if (said.kind === "none") return <span className="stats-change">{`${t("stats.change.none")}${from}`}</span>;
  return (
    <span className="stats-change">
      <Icon name={said.kind === "up" ? "arrowUp" : "arrowDown"} />
      <span aria-hidden="true">{percent(said.by)}</span>
      <span className="visually-hidden">{t(said.kind === "up" ? "stats.change.up" : "stats.change.down", { percent: percent(said.by) })}</span>
      {from}
    </span>
  );
}

/** A total: the number, what it counts, and its change. */
export function Figure({ value, unit, children }: { value: number; unit: string; children?: ReactNode }) {
  const { number } = useI18n();
  return (
    <p className="stats-figure">
      <strong>{number(value)}</strong> <span>{unit}</span> {children}
    </p>
  );
}

/** When counting began, for a chart that has days from before it; null when it has none. */
export function useSince(collecting: Collecting | undefined, part: Part, from: string | undefined, days: number) {
  const { t, day } = useI18n();
  const since = collecting?.[part].since ?? null;
  return {
    /** Whether the days before were counted too, so a change means something; null while that isn't known. */
    before: collecting === undefined || from === undefined ? null : countedBefore(since, from, days),
    note: since !== null && from !== undefined && since > from ? t("stats.since", { date: day(since, "long") }) : undefined,
  };
}

const COLLECT_TOKEN = 'aronia op tokens.create kind=service name="Website statistics" scopes=\'["statistics:collect"]\'';

/** Nothing was ever counted here: what whoever runs the site has left to do. */
export function SetUp() {
  const { t, rich } = useI18n();
  return (
    <Panel id="stats-setup" title={t("stats.setup.title")} icon="chart" className="stats-setup">
      <div className="stats-pad" data-testid="stats-setup">
        <p>{t("stats.setup.text")}</p>
        <ol className="stats-steps">
          <li>{rich("stats.setup.token", { command: <code>{COLLECT_TOKEN}</code> })}</li>
          <li>{rich("stats.setup.variable", { variable: <code>ARONIA_STATISTICS_TOKEN</code> })}</li>
          <li>{t("stats.setup.component")}</li>
        </ol>
        <p className="muted">{t("stats.setup.when")}</p>
        <p>
          <DocsLink href={SETUP_DOCS}>{t("stats.setup.docs")}</DocsLink>
        </p>
      </div>
    </Panel>
  );
}

function DocsLink({ href, children }: { href: string; children: ReactNode }) {
  const { t } = useI18n();
  return (
    <a href={href} target="_blank" rel="noreferrer">
      {children}
      <span className="visually-hidden"> {t("stats.docs.newTab")}</span>
    </a>
  );
}

/** Under every tab: the numbers aren't another analytics tool's, and where it says why. */
export function HowCounted() {
  const { t } = useI18n();
  return (
    <p className="stats-note" data-testid="stats-how-counted">
      {t("stats.counted.text")} <DocsLink href={COUNTING_DOCS}>{t("stats.counted.docs")}</DocsLink>
    </p>
  );
}

/** This host doesn't count: why, above what is stored. */
export function OffHere({ collecting }: { collecting: Collecting }) {
  const { t, rich } = useI18n();
  if (collecting.on) return null;
  const restored = collecting.off === "restored";
  return (
    <Notice tone="info" title={t(restored ? "stats.off.restored" : "stats.off.disabled")} testId="stats-off">
      <p>{restored ? t("stats.off.restoredText") : rich("stats.off.disabledText", { key: <code>Aronia:Statistics:Enabled</code> })}</p>
    </Notice>
  );
}

const PARTS = {
  people: { title: "stats.off.people", key: "Aronia:Statistics:People" },
  search: { title: "stats.off.search", key: "Aronia:Statistics:Search" },
  bots: { title: "stats.off.bots", key: "Aronia:Statistics:Bots" },
} as const;

/** A part of the counting is switched off, said where its numbers would be. */
export function PartOff({ collecting, part }: { collecting: Collecting | undefined; part: Part }) {
  const { t, rich } = useI18n();
  if (!collecting || collecting[part].on) return null;
  return (
    <Notice tone="info" title={t(PARTS[part].title)} testId={`stats-off-${part}`}>
      <p>{rich("stats.off.part", { key: <code>{PARTS[part].key}</code> })}</p>
    </Notice>
  );
}

/** What a list shows, of a few kinds: one chosen at a time, with how many there are of each. */
export function Filters<T extends string>({ label, value, onChange, options }: { label: string; value: T; onChange: (value: T) => void; options: readonly { id: T; label: string; count?: number | undefined }[] }) {
  const { number } = useI18n();
  return (
    <div className="stats-filters" role="group" aria-label={label}>
      {options.map((o) => (
        <button key={o.id} type="button" className="stats-filter" aria-pressed={o.id === value} onClick={() => onChange(o.id)}>
          {o.label}
          {o.count === undefined ? null : <span className="stats-filter-count"> {number(o.count)}</span>}
        </button>
      ))}
    </div>
  );
}

/** Whether a bot has fetched a page since it was last published. */
export function SinceBadge({ since }: { since: string | null }) {
  const { t } = useI18n();
  if (since === "before") return <Badge tone="warning">{t("stats.page.before")}</Badge>;
  if (since === "after") return <Badge>{t("stats.page.after")}</Badge>;
  return null;
}

/** The next part of a list, when there is one. */
export function More({ query }: { query: { hasNextPage: boolean; isFetchingNextPage: boolean; fetchNextPage: () => unknown } }) {
  const { t } = useI18n();
  if (!query.hasNextPage) return null;
  return (
    <div className="load-more">
      <Button isPending={query.isFetchingNextPage} onPress={() => void query.fetchNextPage()}>
        {t("stats.more")}
      </Button>
    </div>
  );
}
