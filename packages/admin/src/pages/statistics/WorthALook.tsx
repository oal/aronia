// What the statistics say elsewhere in the admin (docs/spec/13-admin.md#statistics): the first findings in the panel's Today tab, and how
// much an entry was used, before it is unpublished or deleted.
import { useQueries, useQuery } from "@tanstack/react-query";
import { Link } from "@tanstack/react-router";
import type { MouseEvent } from "react";
import { showsStatistics, useAccess, useApp, useSite } from "../../app.js";
import { Icon } from "../../components/icons.js";
import { useI18n } from "../../i18n/i18n.js";
import { siteLabelOf } from "../../model/site.js";
import type { Finding } from "../../model/statistics.js";
import { FindingLine } from "./Finding.js";

/** How many findings Today shows, and of how many sites at most under All sites. */
const SHOWN = 4;
const SITES = 6;

export interface Findings {
  items: readonly { site: string; finding: Finding }[];
  pending: boolean;
}

/** The first findings: the chosen site's, or under All sites the first of each site the person reads, in turn. */
export function useFindings(enabled: boolean): Findings {
  const { api } = useApp();
  const access = useAccess();
  const { sites, site, scope, allSites, ready } = useSite();
  const readable = (access.data?.sites ?? []).map((s) => s.site).filter((id) => sites.some((s) => s.id === id));
  const asked = !showsStatistics(access.data) || !ready ? [] : allSites ? readable.slice(0, SITES) : [scope ?? site].filter((id) => id !== null);
  const answers = useQueries({
    queries: asked.map((id) => ({ queryKey: ["statistics", id, "findings"], enabled, queryFn: () => api.call("statistics.findings", { site: id }), staleTime: 60_000 })),
  });
  const lists = answers.map((a) => (a.data?.collecting.on ? { site: a.data.site, items: a.data.items } : null)).filter((l) => l !== null);
  const items: { site: string; finding: Finding }[] = [];
  for (let i = 0; i < SHOWN; i++) for (const list of lists) if (list.items[i] && items.length < SHOWN) items.push({ site: list.site, finding: list.items[i]! });
  return { items, pending: answers.some((a) => a.isPending) };
}

/**
 * Today's findings, each leading to where it is answered. Nothing at all where there are none, the host doesn't count, or
 * they can't be read: the tab has more to say than that.
 */
export function WorthALook({ findings }: { findings: Findings }) {
  const { t } = useI18n();
  if (findings.items.length === 0) return null;
  return (
    <section className="today-section" aria-labelledby="today-statistics">
      <h2 id="today-statistics" className="also-heading">
        {t("stats.home.title")}
      </h2>
      <ul className="today-rows" data-testid="today-findings">
        {findings.items.map(({ site, finding }) => (
          <li key={`${site}|${finding.id}`} className="today-row">
            <FindingLink site={site} finding={finding} />
          </li>
        ))}
      </ul>
      <Link to="/statistics" search={{}} className="today-more">
        {t("stats.home.all")}
      </Link>
    </section>
  );
}

/** A finding leads to the entry it is about, the searches with its term, or the pages that are missing, on its own site. */
function FindingLink({ site, finding }: { site: string; finding: Finding }) {
  const { lang } = useI18n();
  const { sites, allSites, setSite } = useSite();
  const text = (
    <>
      <span className="today-face" aria-hidden="true">
        <Icon name="chart" />
      </span>
      <FindingLine finding={finding} site={site} where={allSites ? siteLabelOf(sites, site, lang) : null} />
    </>
  );
  // The statistics are one site's: under All sites the finding's is chosen on the way.
  const choose = (event: MouseEvent) => {
    if (allSites && !(event.metaKey || event.ctrlKey || event.shiftKey || event.altKey)) setSite(site);
  };
  if (finding.term)
    return (
      <Link to="/statistics/searches" search={{ ...(finding.kind === "searchFewClicks" ? { filter: "fewClicks" as const } : {}), term: finding.term }} className="today-link" onClick={choose}>
        {text}
      </Link>
    );
  if (finding.path)
    return (
      <Link to="/statistics/missing" search={finding.kind === "missingForAi" ? { by: "bots" } : {}} className="today-link" onClick={choose}>
        {text}
      </Link>
    );
  if (finding.entry)
    return (
      <Link to="/entries/$id" params={{ id: finding.entry.id }} search={finding.entry.locale ? { locale: finding.entry.locale } : {}} className="today-link">
        {text}
      </Link>
    );
  return (
    <Link to="/statistics" search={{}} className="today-link" onClick={choose}>
      {text}
    </Link>
  );
}

/** How much an entry was read and fetched in the last 28 days; nothing when it wasn't, or when that can't be told: a `shared` entry is counted on one site at a time. */
export function RecentUse({ entry, shared = false }: { entry: string; shared?: boolean }) {
  const { t } = useI18n();
  const { api } = useApp();
  const { sites, scope } = useSite();
  const oneSite = sites.length === 1 && scope === null;
  const shown = showsStatistics(useAccess().data) && (!shared || oneSite);
  const use = useQuery({ queryKey: ["statistics", "use", entry], enabled: shown, queryFn: () => api.call("statistics.entry", { entry }), retry: false, staleTime: 60_000 });
  const data = use.data;
  if (!data || (data.views === 0 && data.fetches === 0)) return null;
  return (
    <p className="stats-use" data-testid="entry-action-use">
      <Icon name="chart" />
      {t("stats.action.used", { views: t("stats.views", { count: data.views }), fetches: t("stats.fetches", { count: data.fetches }) })}
    </p>
  );
}
