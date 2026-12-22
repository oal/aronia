import { useQuery } from "@tanstack/react-query";
import { Link } from "@tanstack/react-router";
import { useMemo } from "react";
import type { AuthoringInput, AuthoringResult } from "@aronia-cms/client/authoring";
import { mayRun, useAccess, useAnyPreview, useApp, useSessionInfo, useSite, useWorkingIn } from "../app.js";
import { ChangesetSites } from "../components/ChangesetSites.js";
import { siteLabelOf } from "../model/site.js";
import { Icon } from "../components/icons.js";
import { Loading, ProblemNotice } from "../components/Problem.js";
import { EmptyState, EntryStatusBadge, PageHeader, Panel, RelativeTime, StateBadge, useKindLabel } from "../components/ui.js";
import { useDocumentTitle, useI18n } from "../i18n/i18n.js";
import { readModel } from "../model/diff.js";
import { authorsText, changesetTitle, wellKnownName } from "../model/review.js";
import type { ChangesetFilters } from "./ChangesetList.js";
import { WorthALook } from "./statistics/WorthALook.js";

type Changeset = AuthoringResult<"changesets.list">["items"][number];
type Entry = AuthoringResult<"entries.find">["items"][number];

/** How many rows each panel shows. */
export const HOME_LIMIT = 5;

/** A panel's count: how many it shows, with a plus when there are more. */
function countOf(items: readonly unknown[] | undefined, more: boolean): string | null {
  if (items === undefined || items.length === 0) return null;
  return more ? `${items.length}+` : String(items.length);
}

/**
 * Changesets for a panel: one list call per input, merged newest first, or in the server's order for one sorted input
 * (publishAt). With a site chosen in the switcher, those that touch it (changesets.list's `site`).
 */
function useChangesets(key: string, inputs: readonly AuthoringInput<"changesets.list">[], enabled = true) {
  const { api } = useApp();
  const { scope, ready } = useSite();
  return useQuery({
    queryKey: ["changesets", "home", key, scope],
    enabled: enabled && ready,
    queryFn: async () => {
      const pages = await Promise.all(inputs.map((input) => api.call("changesets.list", { ...input, ...(scope ? { site: scope } : {}), limit: HOME_LIMIT })));
      const merged = pages.flatMap((p) => p.items);
      const items = inputs.length === 1 && inputs[0]?.sort === "publishAt" ? merged : merged.sort((a, b) => b.updatedAt.localeCompare(a.updatedAt));
      return { items: items.slice(0, HOME_LIMIT), more: items.length > HOME_LIMIT || pages.some((p) => p.next !== null) };
    },
  });
}

/**
 * The landing page: what needs the person now. Changesets waiting for their review, their own changesets in flight,
 * scheduled publishes, the changesets published last (to compare), the entries they edited last, and the changesets agents
 * have open.
 */
export function Home() {
  const { t, lang } = useI18n();
  const info = useSessionInfo();
  const access = useAccess();
  const { scope, sites } = useSite();
  useDocumentTitle(t("nav.home"));
  const mayApprove = access.data?.approve ?? false;
  const name = info ? (wellKnownName(info.user, { t }) ?? info.user.name ?? null) : null;
  return (
    <div className="home">
      <PageHeader title={name ? t("home.greeting", { name: name.split(" ")[0] ?? name }) : t("nav.home")} lede={scope ? t("home.ledeSite", { site: siteLabelOf(sites, scope, lang) }) : t("home.lede")} />
      <div className="home-grid">
        {mayApprove ? <ReviewPanel /> : null}
        <MinePanel />
        <ScheduledPanel />
        <WorthALook />
        <PublishedPanel />
        <RecentPanel />
        <AgentsPanel />
      </div>
    </div>
  );
}

function ChangesetRows({ items, meta, end }: { items: readonly Changeset[]; meta: (item: Changeset) => React.ReactNode; end?: (item: Changeset) => React.ReactNode }) {
  const kind = useKindLabel();
  const i18n = useI18n();
  return (
    <ul className="rows">
      {items.map((item) => (
        <li key={item.id} className="row">
          <div className="row-main">
            <Link to="/changesets/$id" params={{ id: item.id }} search={{}} className="row-title">
              {changesetTitle(item, i18n)}
            </Link>
            <p className="row-meta">
              {item.kind !== "named" ? <span className="chip">{kind(item.kind)}</span> : null}
              <ChangesetSites sites={item.sites} />
              {meta(item)}
            </p>
          </div>
          <div className="row-end">{end ? end(item) : <StateBadge state={item.state} />}</div>
        </li>
      ))}
    </ul>
  );
}

function ViewAll({ search, label }: { search: ChangesetFilters; label: string }) {
  const { t } = useI18n();
  return (
    <Link to="/changesets" search={search} className="panel-link">
      {t("home.viewAll")}
      <span className="visually-hidden"> {label}</span>
      <Icon name="chevronRight" />
    </Link>
  );
}

function PanelBody<T>({ query, empty, children }: { query: { isPending: boolean; isError: boolean; error: unknown; data: { items: readonly T[] } | undefined }; empty: React.ReactNode; children: (items: readonly T[]) => React.ReactNode }) {
  const { t } = useI18n();
  if (query.isPending) return <Loading label={t("common.loading")} />;
  if (query.isError) return <ProblemNotice error={query.error} />;
  const items = query.data?.items ?? [];
  return items.length === 0 ? <>{empty}</> : <>{children(items)}</>;
}

function ReviewPanel() {
  const i18n = useI18n();
  const { t } = i18n;
  const query = useChangesets("review", [{ awaitingMyReview: true }]);
  const title = t("home.review.title");
  return (
    <Panel id="home-review" className="panel-review" title={title} icon="review" count={countOf(query.data?.items, query.data?.more ?? false)} action={<ViewAll search={{ show: "review" }} label={title} />}>
      <PanelBody query={query} empty={<EmptyState icon="check" title={t("home.review.empty")} />}>
        {(items) => (
          <ChangesetRows
            items={items}
            meta={(item) => (
              <span>
                {authorsText(item, i18n)} · {t("home.review.requested")} <RelativeTime value={item.reviewRequestedAt ?? item.updatedAt} />
              </span>
            )}
          />
        )}
      </PanelBody>
    </Panel>
  );
}

function MinePanel() {
  const { t } = useI18n();
  const query = useChangesets("mine", [
    { owner: "me", state: "open" },
    { owner: "me", state: "in_review" },
    { owner: "me", state: "approved" },
  ]);
  const title = t("home.mine.title");
  return (
    <Panel id="home-mine" title={title} icon="mine" count={countOf(query.data?.items, query.data?.more ?? false)} action={<ViewAll search={{ show: "mine" }} label={title} />}>
      <PanelBody query={query} empty={<EmptyState icon="changesets" title={t("home.mine.empty")} />}>
        {(items) => (
          <ChangesetRows
            items={items}
            meta={(item) => (
              <span>
                {t("home.updated")} <RelativeTime value={item.updatedAt} />
              </span>
            )}
          />
        )}
      </PanelBody>
    </Panel>
  );
}

function ScheduledPanel() {
  const i18n = useI18n();
  const { t } = i18n;
  // Soonest first, from the server (changesets.list's sort=publishAt): the next publishes, however many are scheduled.
  const query = useChangesets("scheduled", [{ state: "scheduled", sort: "publishAt" }]);
  const title = t("home.scheduled.title");
  return (
    <Panel id="home-scheduled" title={title} icon="clock" count={countOf(query.data?.items, query.data?.more ?? false)} action={<ViewAll search={{ state: "scheduled" }} label={title} />}>
      <PanelBody query={query} empty={<EmptyState icon="clock" title={t("home.scheduled.empty")} />}>
        {(rows) => (
          <ChangesetRows
            items={rows}
            meta={(item) =>
              item.publishAt ? (
                <span>
                  {t("home.scheduled.publishes")}{" "}
                  <time dateTime={item.publishAt} title={i18n.relative(item.publishAt)}>
                    {i18n.dateTime(item.publishAt)}
                  </time>
                </span>
              ) : null
            }
          />
        )}
      </PanelBody>
    </Panel>
  );
}

/**
 * The changesets published last, newest first, each with Compare (M24-C): the way back to what a publish did, such as the
 * changeset `aronia seed` just made. Only for a person who can compare on pages (a site with a preview address, and preview
 * tokens). With a site chosen in the switcher, those that touch it (useChangesets).
 */
function PublishedPanel() {
  const i18n = useI18n();
  const { t } = i18n;
  const access = useAccess();
  // Some site has a preview address here (sites.list's `preview`); a changeset of a site without one says so on its page.
  const anyPreview = useAnyPreview();
  const compares = anyPreview && access.data !== undefined && mayRun(access.data, "preview.createToken");
  const query = useChangesets("published", [{ state: "published" }], compares);
  const items = useMemo(() => (query.data ? [...query.data.items].sort((a, b) => (b.publishedAt ?? b.updatedAt).localeCompare(a.publishedAt ?? a.updatedAt)) : undefined), [query.data]);
  if (!compares) return null;
  const title = t("home.published.title");
  return (
    <Panel id="home-published" title={title} icon="swap" count={countOf(items, query.data?.more ?? false)} action={<ViewAll search={{ state: "published" }} label={title} />}>
      <PanelBody query={{ ...query, data: items ? { items } : undefined }} empty={<EmptyState icon="swap" title={t("home.published.empty")} />}>
        {(rows) => (
          <ChangesetRows
            items={rows}
            meta={(item) => (
              <span>
                {authorsText(item, i18n)} · {t("home.published.when")} <RelativeTime value={item.publishedAt ?? item.updatedAt} />
              </span>
            )}
            end={(item) => (
              <Link to="/changesets/$id/compare" params={{ id: item.id }} search={{}} className="entry-compare" aria-label={t("home.published.compare", { title: changesetTitle(item, i18n) })} data-testid="home-published-compare">
                <Icon name="swap" />
                {t("compare.short")}
              </Link>
            )}
          />
        )}
      </PanelBody>
    </Panel>
  );
}

/** How many entries Recently edited shows. */
const RECENT = 6;

function RecentPanel() {
  const { t, lang } = useI18n();
  const { api } = useApp();
  // In a changeset (the working-in switch), the entries as that changeset has them.
  const { changeset, checking } = useWorkingIn();
  const { scope, sites, ready } = useSite();
  const query = useQuery({
    queryKey: ["entries", "home", "recent", changeset, scope],
    // Not in a changeset the tab is still reading before it takes it up (it may be finished), nor before the site is known.
    enabled: !checking && ready,
    queryFn: async () => {
      // With a site chosen, its entries and the shared ones (which belong to every site): entries.find's `site` leaves the
      // shared out, so the person's last edits are read and those of other sites left out here, from a longer page.
      const page = await api.call("entries.find", { editedBy: "me", sort: "-updatedAt", limit: scope ? RECENT * 4 : RECENT, ...(changeset ? { changeset } : {}) });
      return scope ? { ...page, items: page.items.filter((e) => e.site === null || e.site === scope).slice(0, RECENT) } : page;
    },
  });
  const schema = useQuery({ queryKey: ["schema"], queryFn: () => api.call("schema.get"), staleTime: 5 * 60_000 });
  const model = useMemo(() => readModel(schema.data?.manifest, lang), [schema.data, lang]);
  return (
    <Panel id="home-recent" title={t("home.recent.title")} icon="pencil">
      <PanelBody query={query} empty={<EmptyState icon="pencil" title={t("home.recent.empty")} />}>
        {(items: readonly Entry[]) => (
          <ul className="rows">
            {items.map((entry) => (
              <li key={entry.id} className="row">
                <div className="row-main">
                  <Link
                    to="/entries/$id"
                    params={{ id: entry.id }}
                    search={{ ...(entry.locale ? { locale: entry.locale } : {}), ...(changeset ? { changeset } : {}) }}
                    className="row-title"
                  >
                    {entry.title ?? t("entry.untitled")}
                  </Link>
                  <p className="row-meta">
                    <span className="chip">{model.types.get(entry.type)?.name ?? entry.type}</span>
                    {sites.length > 1 && (scope === null || entry.site === null) ? <span className="chip">{entry.site === null ? t("site.shared") : siteLabelOf(sites, entry.site, lang)}</span> : null}
                    <span>
                      {t("home.edited")} <RelativeTime value={entry.lastEdit?.at ?? entry.updatedAt} />
                    </span>
                  </p>
                </div>
                <div className="row-end">
                  <EntryStatusBadge status={entry.status} />
                </div>
              </li>
            ))}
          </ul>
        )}
      </PanelBody>
    </Panel>
  );
}

function AgentsPanel() {
  const i18n = useI18n();
  const { t } = i18n;
  const query = useChangesets("agents", [{ kind: "agent", state: "open" }]);
  const title = t("home.agents.title");
  return (
    <Panel id="home-agents" title={title} icon="agent" count={countOf(query.data?.items, query.data?.more ?? false)} action={<ViewAll search={{ kind: "agent", state: "open" }} label={title} />}>
      <PanelBody query={query} empty={<EmptyState icon="agent" title={t("home.agents.empty")} />}>
        {(items) => (
          <ChangesetRows
            items={items}
            meta={(item) => (
              <span>
                {authorsText(item, i18n)} · {t("home.updated")} <RelativeTime value={item.updatedAt} />
              </span>
            )}
          />
        )}
      </PanelBody>
    </Panel>
  );
}
