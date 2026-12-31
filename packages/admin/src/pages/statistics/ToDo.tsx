// To do (docs/spec/13-admin.md#statistics): what the counts of the last 28 days ask somebody to look at, in the core's
// words and order, each with what to do about it; beside it how much people read the site and AI fetches it, which only
// whoever sees the whole site gets.
import { useQuery, useQueryClient } from "@tanstack/react-query";
import { Link } from "@tanstack/react-router";
import { useRef, useState } from "react";
import { mayRun, useAccess, useApp, useWorkingIn } from "../../app.js";
import { LineChart } from "../../components/Charts.js";
import { Icon } from "../../components/icons.js";
import { EmptyDocument, Read } from "../../components/DocumentPage.js";
import { Loading, ProblemNotice } from "../../components/Problem.js";
import { Toast, type ToastMessage } from "../../components/Toast.js";
import { Button, Panel } from "../../components/ui.js";
import { useI18n } from "../../i18n/i18n.js";
import type { PlainKey } from "../../i18n/types.js";
import { DEFAULT_DAYS, groupFindings, type Finding, type FindingGroup, type Findings } from "../../model/statistics.js";
import { useStatisticsActions, type StatisticsActions } from "./actions.js";
import { FindingText, useFindingName } from "./Finding.js";
import { Change, Figure, useSince, useStatisticsSite } from "./parts.js";
import { StatisticsPage } from "./StatisticsPage.js";

const GROUPS: { readonly [G in FindingGroup]: { title: PlainKey; lede: PlainKey | null } } = {
  find: { title: "stats.group.find", lede: "stats.group.find.lede" },
  ai: { title: "stats.group.ai", lede: "stats.group.ai.lede" },
  old: { title: "stats.group.old", lede: "stats.group.old.lede" },
  other: { title: "stats.group.other", lede: null },
};

export function ToDoPage() {
  const { t } = useI18n();
  const { api } = useApp();
  const client = useQueryClient();
  const access = useAccess();
  const { site, findings } = useStatisticsSite();
  const actions = useStatisticsActions(site);
  const nameOf = useFindingName();
  // Pressed and not answered yet: a second press asks nothing. The button doesn't say it is busy: it goes with its row, and
  // what react-aria announces for a busy button would then point at nothing. The toast says what happened.
  const pending = useRef(new Set<string>());
  const [problem, setProblem] = useState<unknown>(null);
  const [toast, setToast] = useState<ToastMessage | null>(null);
  const messages = useRef(0);
  const count = findings.data?.items.length ?? 0;
  const key = ["statistics", site, "findings"];
  const say = (text: string, action?: ToastMessage["action"]) => setToast({ id: ++messages.current, text, action });
  const undo = async (finding: Finding) => {
    setProblem(null);
    try {
      await api.call("statistics.dismiss", { site, finding: finding.id, undo: true });
      await client.invalidateQueries({ queryKey: key });
      say(t("stats.undone"));
    } catch (error) {
      setProblem(error);
    }
  };
  const dismiss = async (finding: Finding) => {
    if (pending.current.has(finding.id)) return;
    pending.current.add(finding.id);
    setProblem(null);
    try {
      await api.call("statistics.dismiss", { site, finding: finding.id });
      client.setQueryData<Findings>(key, (now) => (now ? { ...now, items: now.items.filter((f) => f.id !== finding.id) } : now));
      say(t("stats.dismissed"), { label: t("stats.undo"), run: () => void undo(finding) });
      // Others may have been waiting behind the ones shown.
      void client.invalidateQueries({ queryKey: key });
    } catch (error) {
      setProblem(error);
    } finally {
      pending.current.delete(finding.id);
    }
  };
  const mayDismiss = access.data !== undefined && mayRun(access.data, "statistics.dismiss");
  return (
    <StatisticsPage title={t("stats.tab.toDo")} lede={count === 0 ? null : <span data-testid="stats-count">{t("stats.toDo.count", { count })}</span>} problem={problem}>
      <Read query={findings}>
        {({ items, limited }) => (
          <div className="stats-box">
            <div className={limited ? "stats-to-do stats-to-do-alone" : "stats-to-do"}>
              <div className="stats-stack">
                {items.length === 0 ? (
                  <EmptyDocument icon="check" title={t("stats.toDo.nothing")}>
                    {t("stats.toDo.nothingText")}
                  </EmptyDocument>
                ) : null}
                {groupFindings(items).map((group) => {
                  const { title, lede } = GROUPS[group.id];
                  return (
                    <Panel key={group.id} id={`stats-group-${group.id}`} title={t(title)} count={String(group.items.length)}>
                      {lede ? <p className="stats-group-lede">{t(lede)}</p> : null}
                      <ul className="rows">
                        {group.items.map((finding) => (
                          <li key={finding.id} className="row stats-finding" data-testid="finding" data-kind={finding.kind}>
                            <FindingText finding={finding} site={site} />
                            <div className="stats-actions">
                              <FindingAction finding={finding} actions={actions} />
                              {mayDismiss ? (
                                <Button size="sm" variant="quiet" onPress={() => void dismiss(finding)} aria-label={t("stats.action.about", { action: t("stats.action.dismiss"), what: nameOf(finding) })}>
                                  {t("stats.action.dismiss")}
                                </Button>
                              ) : null}
                            </div>
                          </li>
                        ))}
                      </ul>
                    </Panel>
                  );
                })}
              </div>
              {limited || site === null ? null : <SiteNumbers site={site} />}
            </div>
          </div>
        )}
      </Read>
      {actions.dialogs}
      <Toast message={toast} onClose={() => setToast(null)} />
    </StatisticsPage>
  );
}

/** What a finding is answered with: a new page, a redirect, the page itself, or what the search gave. */
function FindingAction({ finding, actions }: { finding: Finding; actions: StatisticsActions }) {
  const { t } = useI18n();
  const { changeset } = useWorkingIn();
  const nameOf = useFindingName();
  const about = (action: string) => t("stats.action.about", { action, what: nameOf(finding) });
  const { term, path, entry } = finding;
  if (finding.kind === "searchFewClicks" && term)
    return (
      <Link to="/statistics/searches" search={{ filter: "fewClicks", term }} className="button button-secondary button-sm" aria-label={about(t("stats.action.results"))}>
        {t("stats.action.results")}
      </Link>
    );
  if (term)
    return actions.createPage ? (
      <Button size="sm" onPress={() => actions.createPage?.(term, finding.locale)} aria-label={about(t("stats.action.create"))}>
        {t("stats.action.create")}
      </Button>
    ) : null;
  if (path)
    return actions.createRedirect ? (
      <Button size="sm" onPress={() => actions.createRedirect?.({ path, locale: finding.locale, suggestion: finding.suggestion })} aria-label={about(t("stats.action.redirect"))}>
        {t("stats.action.redirect")}
      </Button>
    ) : null;
  if (!entry) return null;
  return (
    <Link to="/entries/$id" params={{ id: entry.id }} search={{ locale: entry.locale, ...(changeset ? { changeset } : {}) }} className="button button-secondary button-sm" aria-label={about(t("stats.action.open"))}>
      {t("stats.action.open")}
    </Link>
  );
}

/** How much the site was read by people and fetched by AI, apart, and its most read pages. */
function SiteNumbers({ site }: { site: string }) {
  const { t } = useI18n();
  const { api } = useApp();
  const numbers = useQuery({ queryKey: ["statistics", site, "site", DEFAULT_DAYS], queryFn: () => api.call("statistics.site", { site, days: DEFAULT_DAYS }), staleTime: 60_000 });
  const top = useQuery({ queryKey: ["statistics", site, "most-read"], queryFn: () => api.call("statistics.pages", { site, days: DEFAULT_DAYS, limit: 5 }), staleTime: 60_000 });
  const n = numbers.data;
  const people = useSince(n?.collecting, "people", n?.from, DEFAULT_DAYS);
  const bots = useSince(n?.collecting, "bots", n?.from, DEFAULT_DAYS);
  const read = top.data?.items.filter((page) => page.views > 0) ?? [];
  if (numbers.isError) return <ProblemNotice error={numbers.error} />;
  return (
    <aside className="stats-stack stats-side" aria-label={t("stats.toDo.numbers")}>
      <Panel id="stats-people" title={t("stats.people.title")}>
        {n ? (
          <div className="stats-pad">
            <Figure value={n.views} unit={t("stats.viewsWord", { count: n.views })}>
              <Change change={n.change} count={n.views} before={people.before} />
            </Figure>
            <LineChart values={n.viewSeries} from={n.from} tone="people" height={128} label={t("stats.chart.views", { count: n.views })} unit={(count) => t("stats.views", { count })} column={t("stats.chart.views.column")} note={people.note} />
          </div>
        ) : (
          <Loading label={t("common.loading")} />
        )}
      </Panel>
      <Panel id="stats-ai" title={t("stats.ai.title")}>
        {n ? (
          <div className="stats-pad">
            <Figure value={n.fetches} unit={t("stats.fetchesWord", { count: n.fetches })}>
              <Change change={n.fetchesChange} count={n.fetches} before={bots.before} />
            </Figure>
            <LineChart values={n.fetchSeries} from={n.from} tone="ai" height={128} label={t("stats.chart.fetches", { count: n.fetches })} unit={(count) => t("stats.fetches", { count })} column={t("stats.chart.fetches.column")} note={bots.note} />
            <p className="stats-note">{t("stats.cdn")}</p>
          </div>
        ) : (
          <Loading label={t("common.loading")} />
        )}
      </Panel>
      {read.length > 0 ? (
        <Panel
          id="stats-most-read"
          title={t("stats.mostRead")}
          action={
            <Link to="/statistics/pages" search={{}} className="panel-link">
              {t("stats.allNumbers")}
              <Icon name="chevronRight" />
            </Link>
          }
        >
          <MostRead items={read} />
        </Panel>
      ) : null}
    </aside>
  );
}

function MostRead({ items }: { items: readonly { entry: { id: string; title: string | null; locale: string }; views: number }[] }) {
  const { t, number } = useI18n();
  return (
    <ol className="rows">
      {items.map(({ entry, views }) => (
        <li key={`${entry.id}:${entry.locale}`} className="row stats-most-read">
          <Link to="/statistics/pages" search={{ entry: entry.id, locale: entry.locale }} className="row-title row-main">
            {entry.title ?? t("entry.untitled")}
          </Link>
          <span className="stats-num">
            {number(views)}
            <span className="visually-hidden"> {t("stats.viewsWord", { count: views })}</span>
          </span>
        </li>
      ))}
    </ol>
  );
}
