// The list of entries that a type (TypeList.tsx) and a long section of the page tree (Section.tsx) show on the stage
// (docs/spec/13-admin.md#content): entries.find in the tab's layer, a page of 50 at a time with the cursor. Its search,
// filters and sort are in the panel and in the address (`?status=draft&mine=1`). Each row has the title, each locale's
// status, which of the site's locales it has, who edited it last and when, and who has it open.
import { keepPreviousData, useInfiniteQuery } from "@tanstack/react-query";
import { Link, useRouterState } from "@tanstack/react-router";
import { useState } from "react";
import { Button as AriaButton } from "react-aria-components";
import type { AuthoringInput } from "@aronia-cms/client/authoring";
import { mayRun, useAccess, useApp, useSite, useWorkingIn } from "../../app.js";
import { AddToChangesetButton, SharedOnlyChip, sharedOnly } from "../../components/sharedDraft.js";
import { Icon } from "../../components/icons.js";
import { ListPanel, NothingMatches, PanelChoice, PanelSearch } from "../../components/ListPanel.js";
import { Loading, ProblemNotice } from "../../components/Problem.js";
import { Button, CheckboxField, EmptyState, RelativeTime, SelectField, type Option } from "../../components/ui.js";
import { useI18n } from "../../i18n/i18n.js";
import { typeLabel, type FormModel, type TypeDef } from "../../model/form.js";
import { actorName } from "../../model/review.js";
import { EntryActionDialog } from "./EntryActions.js";
import { PresenceAvatars } from "../../components/PresenceAvatars.js";
import { LocaleStatuses } from "./parts.js";

export const LIST_SORTS = ["-updatedAt", "updatedAt", "title", "-title"] as const;
export type ListSort = (typeof LIST_SORTS)[number];
export const LIST_STATUSES = ["draft", "published", "changed", "scheduled"] as const;
type ListStatus = (typeof LIST_STATUSES)[number];

/** The list's filters and sort, kept in the URL. */
export interface ListSearch {
  sort?: ListSort | undefined;
  status?: ListStatus | undefined;
  locale?: string | undefined;
  mine?: boolean | undefined;
  deleted?: boolean | undefined;
  /** Text in the title; in the Redirects view (Redirects.tsx) an address to look up as well. */
  q?: string | undefined;
  /** A section's: only pages of this type. */
  type?: string | undefined;
  /** The Redirects view's: whose they are. */
  origin?: "manual" | "moved" | undefined;
}

/** Whether a switch in the address is on. */
export const truthy = (value: unknown) => value === true || value === "1" || value === 1 || value === "true";

export function readListSearch(search: Record<string, unknown>): ListSearch {
  const out: ListSearch = {};
  const sort = search["sort"];
  if (typeof sort === "string" && (LIST_SORTS as readonly string[]).includes(sort) && sort !== "-updatedAt") out.sort = sort as ListSort;
  const status = search["status"];
  if (typeof status === "string" && (LIST_STATUSES as readonly string[]).includes(status)) out.status = status as ListStatus;
  const locale = search["locale"];
  if (typeof locale === "string" && /^[A-Za-z]{2,3}(-[A-Za-z0-9]{2,8})*$/.test(locale)) out.locale = locale;
  if (truthy(search["mine"])) out.mine = true;
  if (truthy(search["deleted"])) out.deleted = true;
  const q = search["q"];
  if ((typeof q === "string" || typeof q === "number") && String(q).trim().length > 0) out.q = String(q);
  const type = search["type"];
  if (typeof type === "string" && type.length > 0) out.type = type;
  const origin = search["origin"];
  if (origin === "manual" || origin === "moved") out.origin = origin;
  return out;
}

/** entries.find's input for what the search says; where the entries are is the page's to add. */
export function listFilters(search: ListSearch): AuthoringInput<"entries.find"> {
  return {
    sort: search.sort ?? "-updatedAt",
    ...(search.q?.trim() ? { q: search.q.trim() } : {}),
    ...(search.deleted ? { deleted: true } : search.status ? { status: search.status } : {}),
    ...(search.locale ? { locale: search.locale } : {}),
    ...(search.mine ? { editedBy: "me" } : {}),
  };
}

/** How many filters are set. */
export function activeFilters(search: ListSearch): number {
  return [search.q, search.status, search.locale, search.mine, search.deleted, search.type, search.origin].filter((f) => f !== undefined).length;
}

const PAGE = 50;

/** The row last opened from a list, and the place in the browser's history it was opened at. */
let opened: { at: string; id: string } | null = null;

/** The row the person opened, once they come Back to its list: the frame's focus on a new page goes to it (Shell.tsx). */
export function useCameFrom(): { id: string | null; onOpen: (id: string) => void } {
  const at = useRouterState({ select: (s) => s.location.state.__TSR_key ?? null });
  const [id] = useState(() => (at !== null && opened?.at === at ? opened.id : null));
  return { id, onOpen: (next) => (opened = at === null ? null : { at, id: next }) };
}

/** A list's count, as the panel says it. */
export function useListCount(): (shown: number, more: boolean) => string {
  const { t } = useI18n();
  return (shown, more) => (more ? t("list.countMore", { count: shown }) : t("list.count", { count: shown }));
}

export function EntryList({
  model,
  name,
  input,
  search,
  onSearch,
  empty,
  types,
  localized,
  deletable,
  testId,
}: {
  model: FormModel;
  /** What is listed, as the page's heading says. */
  name: string;
  /** entries.find's input, filters and layer included. */
  input: AuthoringInput<"entries.find">;
  search: ListSearch;
  onSearch: (next: ListSearch) => void;
  /** Said when there is nothing at all. */
  empty: string;
  /** The types a section's pages may have: each row says its own, and several can be told apart. */
  types?: readonly TypeDef[];
  /** Whether the entries have variants, and so a language each. */
  localized: boolean;
  /** Deleted entries can be listed (they have no place in a section). */
  deletable: boolean;
  testId: string;
}) {
  const i18n = useI18n();
  const { t } = i18n;
  const { api } = useApp();
  const access = useAccess();
  const { site, sites, allSites } = useSite();
  const { changeset, checking } = useWorkingIn();
  const count = useListCount();
  const cameFrom = useCameFrom();
  const query = useInfiniteQuery({
    queryKey: ["content", "list", input],
    enabled: !checking,
    queryFn: ({ pageParam }) => api.call("entries.find", { ...input, limit: PAGE, ...(pageParam ? { cursor: pageParam } : {}) }),
    initialPageParam: null as string | null,
    getNextPageParam: (page) => page.next ?? null,
    placeholderData: keepPreviousData,
  });
  const [restoring, setRestoring] = useState<{ id: string; type: string; title: string } | null>(null);
  // Under All sites (a type whose entries may be shared), every site's locales.
  const siteLocales = allSites ? [...new Set(sites.flatMap((s) => s.locales))] : (sites.find((s) => s.id === site)?.locales ?? []);
  const showsLocales = siteLocales.length > 1 && localized;
  const items = query.data?.pages.flatMap((p) => p.items) ?? [];
  const sort = search.sort ?? "-updatedAt";
  const active = activeFilters(search);
  const set = onSearch;
  const clear = () => set(search.sort ? { sort: search.sort } : {});

  const shows: Option<ListStatus | "all" | "deleted">[] = [
    { id: "all", label: t("list.show.all") },
    { id: "draft", label: t("content.filter.draft") },
    { id: "published", label: t("status.published") },
    { id: "changed", label: t("status.changed") },
    { id: "scheduled", label: t("content.filter.scheduled") },
    ...(deletable ? [{ id: "deleted" as const, label: t("content.filter.deleted") }] : []),
  ];
  const locales: Option<string>[] = [{ id: "any", label: t("content.filter.anyLocale") }, ...siteLocales.map((l) => ({ id: l, label: i18n.languageName(l) }))];

  const sortButton = (column: "title" | "updatedAt", text: string) => {
    const on = sort === column || sort === `-${column}`;
    const descending = sort === `-${column}`;
    const next: ListSort = on ? (descending ? column : `-${column}`) : column === "title" ? "title" : "-updatedAt";
    return (
      <th scope="col" aria-sort={on ? (descending ? "descending" : "ascending") : "none"}>
        <AriaButton className="sort-button" onPress={() => set({ ...search, sort: next === "-updatedAt" ? undefined : next })}>
          {text}
          {on ? <Icon name={descending ? "arrowDown" : "arrowUp"} className="sort-icon" /> : null}
        </AriaButton>
      </th>
    );
  };

  return (
    <>
      <ListPanel name={name} active={active} onClear={clear} count={query.isSuccess && !query.isPlaceholderData ? count(items.length, query.hasNextPage) : null}>
        <PanelSearch label={t("list.search")} value={search.q ?? ""} onChange={(q) => set({ ...search, q: q || undefined })} testId="list-search" />
        <PanelChoice
          label={t("list.show")}
          value={search.deleted ? "deleted" : (search.status ?? "all")}
          options={shows}
          onChange={(show) => set({ ...search, deleted: show === "deleted" ? true : undefined, status: show === "all" || show === "deleted" ? undefined : show })}
        />
        {types && types.length > 1 ? (
          <SelectField
            label={t("content.col.type")}
            value={search.type ?? "any"}
            options={[{ id: "any", label: t("list.anyType") }, ...types.map((type) => ({ id: type.key, label: typeLabel(model, type.key) }))]}
            onChange={(type) => set({ ...search, type: type === "any" ? undefined : type })}
          />
        ) : null}
        {localized || siteLocales.length > 1 ? (
          <SelectField label={t("content.filter.locale")} value={search.locale ?? "any"} options={locales} onChange={(locale) => set({ ...search, locale: locale === "any" ? undefined : locale })} />
        ) : null}
        <SelectField
          label={t("content.filter.sort")}
          value={sort}
          options={[
            { id: "-updatedAt", label: t("content.sort.newest") },
            { id: "updatedAt", label: t("content.sort.oldest") },
            { id: "title", label: t("content.sort.title") },
            { id: "-title", label: t("content.sort.titleDesc") },
          ]}
          onChange={(next) => set({ ...search, sort: next === "-updatedAt" ? undefined : (next as ListSort) })}
        />
        <CheckboxField isSelected={search.mine === true} onChange={(on) => set({ ...search, mine: on ? true : undefined })}>
          {t("content.filter.mine")}
        </CheckboxField>
      </ListPanel>
      {query.isPending ? (
        <Loading label={t("common.loading")} />
      ) : query.isError ? (
        <ProblemNotice error={query.error} />
      ) : items.length === 0 ? (
        <div className="card">
          {active > 0 ? <NothingMatches icon="content" title={t("content.list.emptyFiltered")} onClear={clear} text={search.q} /> : <EmptyState icon="content" title={empty} />}
        </div>
      ) : (
        <div className="table-card" aria-busy={query.isPlaceholderData}>
          <table className="list" data-testid={testId}>
            <caption className="visually-hidden">{name}</caption>
            <thead>
              <tr>
                {sortButton("title", t("content.col.title"))}
                {types ? <th scope="col">{t("content.col.type")}</th> : null}
                <th scope="col">{t("content.col.status")}</th>
                {showsLocales ? <th scope="col">{t("content.col.locales")}</th> : null}
                {sortButton("updatedAt", t("content.col.edited"))}
                <th scope="col">{t("content.col.leases")}</th>
              </tr>
            </thead>
            <tbody>
              {items.map((item) => (
                <tr key={item.id} data-deleted={item.deleted ? "" : undefined}>
                  <td data-label={t("content.col.title")}>
                    {item.deleted ? (
                      <span className="cell-title">{item.title ?? t("entry.untitled")}</span>
                    ) : (
                      <Link
                        to="/entries/$id"
                        params={{ id: item.id }}
                        search={{ ...(search.locale ? { locale: search.locale } : item.locale ? { locale: item.locale } : {}), ...(changeset ? { changeset } : {}) }}
                        className="cell-title"
                        data-came-from={item.id === cameFrom.id ? "" : undefined}
                        onClick={() => cameFrom.onOpen(item.id)}
                      >
                        {item.title ?? t("entry.untitled")}
                      </Link>
                    )}
                    {item.deleted && mayRun(access.data, "entries.restore") ? (
                      <Button size="sm" icon="restore" className="cell-action" onPress={() => setRestoring({ id: item.id, type: item.type, title: item.title ?? t("entry.untitled") })}>
                        {t("content.action.restore")}
                      </Button>
                    ) : null}
                    {sharedOnly(item, changeset) ? <SharedOnlyChip /> : null}
                    {sharedOnly(item, changeset) && changeset && mayRun(access.data, "changesets.addEntry") ? (
                      <AddToChangesetButton entry={item.id} changeset={changeset} title={item.title ?? t("entry.untitled")} />
                    ) : null}
                    {item.scheduledAt ? <span className="cell-detail">{t("content.list.scheduled", { when: i18n.dateTime(item.scheduledAt) })}</span> : null}
                    {item.publishUntil ? <span className="cell-detail">{t(item.publishUntilFailed ? "content.list.endFailed" : "content.list.ends", { when: i18n.dateTime(item.publishUntil) })}</span> : null}
                  </td>
                  {types ? (
                    <td data-label={t("content.col.type")} className="cell-muted">
                      {typeLabel(model, item.type)}
                    </td>
                  ) : null}
                  <td data-label={t("content.col.status")}>
                    {item.deleted ? <span className="chip">{t("content.list.deleted")}</span> : <LocaleStatuses statuses={item.statuses} fallback={item.status} />}
                  </td>
                  {showsLocales ? (
                    <td data-label={t("content.col.locales")} className="cell-muted">
                      <span className="sr-coverage">{t("content.list.coverage", { have: item.locales.length, of: siteLocales.length })}</span>{" "}
                      <span className="cell-detail">{i18n.list(item.locales.map((l) => l.toUpperCase()))}</span>
                    </td>
                  ) : null}
                  <td data-label={t("content.col.edited")} className="cell-muted">
                    {item.lastEdit ? (
                      <>
                        <span>{actorName(item.lastEdit.by, { t })}</span>
                        <span className="cell-detail">
                          <RelativeTime value={item.lastEdit.at} />
                        </span>
                      </>
                    ) : (
                      <RelativeTime value={item.updatedAt} />
                    )}
                  </td>
                  <td data-label={t("content.col.leases")}>
                    <PresenceAvatars entry={item.id} leases={item.leases} />
                  </td>
                </tr>
              ))}
            </tbody>
          </table>
        </div>
      )}
      {query.hasNextPage ? (
        <div className="load-more">
          <Button onPress={() => void query.fetchNextPage()} isPending={query.isFetchingNextPage}>
            {query.isFetchingNextPage ? t("common.loading") : t("content.more")}
          </Button>
        </div>
      ) : null}
      <EntryActionDialog
        action={restoring ? "restore" : null}
        entry={restoring?.id ?? ""}
        title={restoring?.title ?? ""}
        changeset={changeset}
        page={model.types.get(restoring?.type ?? "")?.kind === "page"}
        onClose={() => setRestoring(null)}
        onDone={() => void query.refetch()}
      />
    </>
  );
}
