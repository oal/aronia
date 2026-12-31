import { useInfiniteQuery } from "@tanstack/react-query";
import { Link, useNavigate } from "@tanstack/react-router";
import { useEffect, useState } from "react";
import { Button as AriaButton } from "react-aria-components";
import type { AuthoringInput, AuthoringResult } from "@aronia-cms/client/authoring";
import { mayRun, useAccess, useAdminClient, useApp, useSite, useWorkingIn } from "../app.js";
import { ChangesetSites } from "../components/ChangesetSites.js";
import { NewChangesetDialog } from "../components/WorkingIn.js";
import { Icon } from "../components/icons.js";
import { Loading, ProblemNotice } from "../components/Problem.js";
import { Button, EmptyState, PageHeader, RelativeTime, SelectField, StateBadge, useKindLabel, useStateLabel, type Option } from "../components/ui.js";
import { useDocumentTitle, useI18n } from "../i18n/i18n.js";
import { authorsText, changesetTitle } from "../model/review.js";
import { siteLabelOf } from "../model/site.js";

type Summary = AuthoringResult<"changesets.list">["items"][number];

/** Whose changesets: everyone's, waiting for my review, owned by me, or written to by me. */
export type ChangesetShow = "review" | "mine" | "wrote";

/** The list's filters, kept in the URL (`/admin/changesets?show=review&kind=agent`) so a view can be linked to. */
export interface ChangesetFilters {
  show?: ChangesetShow | undefined;
  state?: string | undefined;
  kind?: string | undefined;
}

export const CHANGESET_STATES = ["open", "in_review", "approved", "scheduled", "publishing", "published", "failed", "abandoned"] as const;
export const CHANGESET_KINDS = ["named", "agent", "migration", "sync"] as const;

const SHOWS: readonly ChangesetShow[] = ["review", "mine", "wrote"];

/** Reads the filters from the URL's search, dropping anything the list doesn't know. */
export function readFilters(search: Record<string, unknown>): ChangesetFilters {
  const filters: ChangesetFilters = {};
  const show = search["show"];
  if (typeof show === "string" && (SHOWS as readonly string[]).includes(show)) filters.show = show as ChangesetShow;
  const state = search["state"];
  if (typeof state === "string" && (CHANGESET_STATES as readonly string[]).includes(state)) filters.state = state;
  const kind = search["kind"];
  if (typeof kind === "string" && (CHANGESET_KINDS as readonly string[]).includes(kind)) filters.kind = kind;
  return filters;
}

/**
 * changesets.list's input for the filters (waiting for my review lists changesets in review only), and the site the
 * switcher has chosen (those that touch it; null: every site).
 */
export function listInput(filters: ChangesetFilters, site: string | null = null): AuthoringInput<"changesets.list"> {
  const input: AuthoringInput<"changesets.list"> = {};
  if (site !== null) input.site = site;
  if (filters.show === "review") input.awaitingMyReview = true;
  if (filters.show === "mine") input.owner = "me";
  if (filters.show === "wrote") input.author = "me";
  if (filters.state && filters.show !== "review") input.state = filters.state;
  if (filters.kind) input.kind = filters.kind;
  return input;
}

const PAGE_SIZE = 50;
/** How many more pages the list reads by itself when the requests read so far hold nothing. */
const BY_ITSELF = 3;

/** Every changeset the actor can see, most recently updated first, filtered by whose, state and kind. */
export function ChangesetList({ filters }: { filters: ChangesetFilters }) {
  const i18n = useI18n();
  const { t } = i18n;
  const { api } = useApp();
  const access = useAccess();
  const navigate = useNavigate();
  const stateLabel = useStateLabel();
  const kindLabel = useKindLabel();
  const { scope, sites, ready, mayChooseAll } = useSite();
  useDocumentTitle(t("nav.changesets"));
  const input = listInput(filters, scope);
  const query = useInfiniteQuery({
    queryKey: ["changesets", "list", input],
    // Once the site is known (the switcher's choice decides what is listed).
    enabled: ready,
    queryFn: ({ pageParam }) => api.call("changesets.list", { ...input, limit: PAGE_SIZE, ...(pageParam === null ? {} : { after: pageParam }) }),
    initialPageParam: null as string | null,
    getNextPageParam: (page) => page.next ?? null,
  });
  const set = (next: ChangesetFilters) => void navigate({ to: "/changesets", search: next, replace: true });

  const shows: Option<"all" | ChangesetShow>[] = [
    { id: "all", label: t("changesets.show.all") },
    ...(access.data?.approve === false ? [] : [{ id: "review" as const, label: t("changesets.show.review") }]),
    { id: "mine", label: t("changesets.show.mine") },
    { id: "wrote", label: t("changesets.show.wrote") },
  ];
  const states: Option<string>[] = [{ id: "any", label: t("changesets.anyState") }, ...CHANGESET_STATES.map((s) => ({ id: s, label: stateLabel(s) }))];
  const kinds: Option<string>[] = [{ id: "any", label: t("changesets.anyKind") }, ...CHANGESET_KINDS.map((k) => ({ id: k, label: kindLabel(k) }))];
  const items = query.data?.pages.flatMap((p) => p.items) ?? [];
  // A page can be empty and still have a next (changesets.list looks at no more than 200 changesets at a time): read
  // a few more by itself, then show the empty state with Show more.
  const inputKey = JSON.stringify(input);
  const [autoReads, setAutoReads] = useState<{ input: string; count: number }>({ input: inputKey, count: 0 });
  const autoReadsHere = autoReads.input === inputKey ? autoReads.count : 0;
  const emptyWithMore = query.data !== undefined && items.length === 0 && query.hasNextPage && !query.isError;
  const autoReading = emptyWithMore && autoReadsHere < BY_ITSELF;
  useEffect(() => {
    if (!autoReading || query.isFetchingNextPage) return;
    setAutoReads({ input: inputKey, count: autoReadsHere + 1 });
    void query.fetchNextPage();
  }, [autoReading, query.isFetchingNextPage, query.fetchNextPage, inputKey, autoReadsHere]);
  const active = [filters.show, filters.show === "review" ? undefined : filters.state, filters.kind].filter((f) => f !== undefined).length;
  const filtered = filters.show !== undefined || filters.state !== undefined || filters.kind !== undefined;
  const { setChangeset } = useWorkingIn();
  const [creating, setCreating] = useState(false);
  // At phone width the filters fold behind a "Filters" button with the active count (CSS shows the button there only).
  const [filtersOpen, setFiltersOpen] = useState(false);

  return (
    <div className="changesets">
      <PageHeader
        title={t("nav.changesets")}
        lede={scope ? t(mayChooseAll ? "changesets.ledeSite" : "changesets.ledeOnly", { site: siteLabelOf(sites, scope, i18n.lang) }) : t("changesets.lede")}
        actions={
          mayRun(access.data, "changesets.create") ? (
            <Button variant="primary" icon="plus" onPress={() => setCreating(true)} data-testid="new-changeset-button">
              {t("working.new")}
            </Button>
          ) : null
        }
      />
      <NewChangesetDialog
        isOpen={creating}
        onOpenChange={setCreating}
        onCreated={(id) => {
          // Created from the list, it opens on its page, and this tab works in it (as from the switch).
          void setChangeset(id).then(() => navigate({ to: "/changesets/$id", params: { id }, search: {} }));
        }}
      />
      <AriaButton
        className="filters-toggle"
        aria-expanded={filtersOpen}
        aria-controls="changeset-filters"
        onPress={() => setFiltersOpen((open) => !open)}
      >
        <Icon name="filter" />
        <span>{t("changesets.filters")}</span>
        {active > 0 ? (
          <span className="filters-count">
            <span aria-hidden="true">{active}</span>
            <span className="visually-hidden">{t("changesets.filtersActive", { count: active })}</span>
          </span>
        ) : null}
        <Icon name="chevronDown" className="filters-chevron" />
      </AriaButton>
      <div id="changeset-filters" className="filters" role="group" aria-label={t("changesets.filters")} data-open={filtersOpen ? "" : undefined}>
        <SelectField
          label={t("changesets.show")}
          value={filters.show ?? "all"}
          options={shows}
          onChange={(show) => set({ ...filters, ...{ show: show === "all" ? undefined : show }, ...(show === "review" ? { state: undefined } : {}) })}
        />
        <SelectField
          label={t("changesets.state")}
          value={filters.show === "review" ? "in_review" : (filters.state ?? "any")}
          options={states}
          isDisabled={filters.show === "review"}
          onChange={(state) => set({ ...filters, state: state === "any" ? undefined : state })}
        />
        <SelectField label={t("changesets.kind")} value={filters.kind ?? "any"} options={kinds} onChange={(kind) => set({ ...filters, kind: kind === "any" ? undefined : kind })} />
        {filtered ? (
          <Button variant="quiet" size="sm" className="filters-clear" onPress={() => set({})}>
            {t("changesets.clearFilters")}
          </Button>
        ) : null}
      </div>
      {query.isPending ? (
        <Loading label={t("common.loading")} />
      ) : query.isError ? (
        <ProblemNotice error={query.error} />
      ) : items.length === 0 ? (
        autoReading ? (
          <Loading label={t("common.loading")} />
        ) : (
          <div className="card">
            <EmptyState
              icon="changesets"
              title={emptyWithMore ? t("changesets.emptySoFar") : filtered ? t("changesets.emptyFiltered") : t("changesets.empty")}
              actions={
                emptyWithMore ? (
                  <Button onPress={() => void query.fetchNextPage()} isPending={query.isFetchingNextPage}>
                    {query.isFetchingNextPage ? t("common.loading") : t("changesets.more")}
                  </Button>
                ) : undefined
              }
            />
          </div>
        )
      ) : (
        <>
          <ChangesetTable items={items} />
          {query.hasNextPage ? (
            <div className="load-more">
              <Button onPress={() => void query.fetchNextPage()} isPending={query.isFetchingNextPage}>
                {query.isFetchingNextPage ? t("common.loading") : t("changesets.more")}
              </Button>
            </div>
          ) : null}
        </>
      )}
    </div>
  );

}
function ChangesetTable({ items: rows }: { items: Summary[] }) {
  const adminClient = useAdminClient();
  const i18n = useI18n();
const { t } = i18n;
const kindLabel = useKindLabel();
  return (
    <div className="table-card">
      <table className="list">
        <thead>
          <tr>
            <th scope="col">{t("changesets.col.changeset")}</th>
            <th scope="col">{t("changesets.col.state")}</th>
            <th scope="col">{t("changesets.col.authors")}</th>
            <th scope="col">{t("changesets.col.updated")}</th>
          </tr>
        </thead>
        <tbody>
          {rows.map((item) => (
            <tr key={item.id}>
              <td data-label={t("changesets.col.changeset")}>
                <Link to="/changesets/$id" params={{ id: item.id }} search={{}} className="cell-title">
                  {changesetTitle(item, i18n)}
                </Link>
                {item.kind !== "named" ? <span className="chip">{kindLabel(item.kind)}</span> : null}
                <ChangesetSites sites={item.sites} />
                {item.state === "scheduled" && item.publishAt ? <span className="cell-detail">{t("changesets.publishesAt", { when: i18n.dateTime(item.publishAt) })}</span> : null}
              </td>
              <td data-label={t("changesets.col.state")}>
                <StateBadge state={item.state} />
              </td>
              <td data-label={t("changesets.col.authors")} className="cell-muted">
                {authorsText(item, i18n, adminClient)}
              </td>
              <td data-label={t("changesets.col.updated")} className="cell-muted cell-nowrap">
                <RelativeTime value={item.updatedAt} />
              </td>
            </tr>
          ))}
        </tbody>
      </table>
    </div>
  );
}
