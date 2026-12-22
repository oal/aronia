// What the statistics say elsewhere in the admin (docs/spec/13-admin.md#statistics): the first findings on Home, and how
// much an entry was used, before it is unpublished or deleted.
import { useQueries, useQuery } from "@tanstack/react-query";
import { Link, useNavigate } from "@tanstack/react-router";
import { showsStatistics, useAccess, useApp, useSite } from "../../app.js";
import { Icon } from "../../components/icons.js";
import { Button, Panel } from "../../components/ui.js";
import { useI18n } from "../../i18n/i18n.js";
import { siteLabelOf } from "../../model/site.js";
import type { Finding } from "../../model/statistics.js";
import { FindingText } from "./Finding.js";

/** How many findings Home shows, and of how many sites at most under All sites. */
const SHOWN = 4;
const SITES = 6;

/**
 * Home's first findings: the chosen site's, or under All sites the first of each site the person reads, in turn. Nothing
 * at all where there are none, the host doesn't count, or they can't be read: Home has more to say than that.
 */
export function WorthALook() {
  const { t, lang } = useI18n();
  const { api } = useApp();
  const access = useAccess();
  const navigate = useNavigate();
  const { sites, site, scope, allSites, ready, setSite } = useSite();
  const shown = showsStatistics(access.data);
  const readable = (access.data?.sites ?? []).map((s) => s.site).filter((id) => sites.some((s) => s.id === id));
  const asked = !shown || !ready ? [] : allSites ? readable.slice(0, SITES) : [scope ?? site].filter((id) => id !== null);
  const answers = useQueries({
    queries: asked.map((id) => ({ queryKey: ["statistics", id, "findings"], queryFn: () => api.call("statistics.findings", { site: id }), staleTime: 60_000 })),
  });
  const lists = answers.map((a) => (a.data?.collecting.on ? { site: a.data.site, items: a.data.items } : null)).filter((l) => l !== null);
  const items: { site: string; finding: Finding }[] = [];
  for (let i = 0; i < SHOWN; i++) for (const list of lists) if (list.items[i] && items.length < SHOWN) items.push({ site: list.site, finding: list.items[i]! });
  if (items.length === 0) return null;
  return (
    <Panel
      id="home-statistics"
      title={t("stats.home.title")}
      icon="chart"
      action={
        <Link to="/statistics" search={{}} className="panel-link">
          {t("stats.home.all")}
          <Icon name="chevronRight" />
        </Link>
      }
    >
      <ul className="rows" data-testid="home-findings">
        {items.map(({ site: of, finding }) => (
          <li key={`${of}|${finding.id}`} className="row stats-finding stats-finding-short">
            <FindingText finding={finding} site={of} />
            {allSites ? (
              <Button
                size="sm"
                variant="quiet"
                onPress={() => {
                  setSite(of);
                  void navigate({ to: "/statistics", search: {} });
                }}
              >
                {siteLabelOf(sites, of, lang)}
              </Button>
            ) : null}
          </li>
        ))}
      </ul>
    </Panel>
  );
}

/** How much an entry was read and fetched in the last 28 days; nothing when it wasn't, or when that can't be told. */
export function RecentUse({ entry }: { entry: string }) {
  const { t } = useI18n();
  const { api } = useApp();
  const shown = showsStatistics(useAccess().data);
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
