// A type's entries (docs/spec/13-admin.md#content): entries.find in the tab's layer, a page of 50 at a time with the
// cursor, sorted by title or last edit, filtered by status, locale, edited by me and deleted, the filters in the URL
// (`/admin/content/types/article?status=draft&mine=1`). Each row shows the title, each locale's status, which of the
// site's locales it has, who edited it last and when, and who has it open. New creates one and opens the editor.
import { useInfiniteQuery } from "@tanstack/react-query";
import { Link, useNavigate } from "@tanstack/react-router";
import { useState } from "react";
import { Button as AriaButton } from "react-aria-components";
import type { AuthoringInput } from "@aronia-cms/client/authoring";
import { mayRun, useAccess, useApp, useSite, useWorkingIn } from "../../app.js";
import { AddToChangesetButton, SharedOnlyChip, sharedOnly } from "../../components/sharedDraft.js";
import { Icon } from "../../components/icons.js";
import { Loading, ProblemNotice } from "../../components/Problem.js";
import { Button, CheckboxField, EmptyState, PageHeader, RelativeTime, SelectField, type Option } from "../../components/ui.js";
import { useLayerFor } from "../../components/WorkingIn.js";
import { useDocumentTitle, useI18n } from "../../i18n/i18n.js";
import { useBreadcrumbs } from "../../components/frame.js";
import { creationTarget, type CreationPlace } from "../../model/create.js";
import { typeLabel, type FormModel, type TypeDef } from "../../model/form.js";
import { actorName } from "../../model/review.js";
import { EntryActionDialog } from "./EntryActions.js";
import { NewEntryDialog } from "./NewEntry.js";
import { asNoun, LeaseAvatars, LocaleStatuses } from "./parts.js";

export const LIST_SORTS = ["-updatedAt", "updatedAt", "title", "-title"] as const;
export type ListSort = (typeof LIST_SORTS)[number];
export const LIST_STATUSES = ["draft", "published", "changed", "scheduled"] as const;
type ListStatus = (typeof LIST_STATUSES)[number];

/** The list's filters and sort, kept in the URL. */
export interface TypeListSearch {
  sort?: ListSort | undefined;
  status?: ListStatus | undefined;
  locale?: string | undefined;
  mine?: boolean | undefined;
  deleted?: boolean | undefined;
  /** The Redirects view's (Redirects.tsx), which other types' lists leave alone: the text searched for or looked up, and whose they are. */
  q?: string | undefined;
  origin?: "manual" | "moved" | undefined;
}

const truthy = (value: unknown) => value === true || value === "1" || value === 1 || value === "true";

export function readTypeListSearch(search: Record<string, unknown>): TypeListSearch {
  const out: TypeListSearch = {};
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
  const origin = search["origin"];
  if (origin === "manual" || origin === "moved") out.origin = origin;
  return out;
}

/** entries.find's input for a type's list. */
export function typeListInput(type: TypeDef, site: string | null, changeset: string | null, search: TypeListSearch): AuthoringInput<"entries.find"> {
  return {
    type: [type.key],
    ...((type.hasRoute || type.singleton) && site ? { site } : {}),
    sort: search.sort ?? "-updatedAt",
    ...(search.deleted ? { deleted: true } : search.status ? { status: search.status } : {}),
    ...(search.locale ? { locale: search.locale } : {}),
    ...(search.mine ? { editedBy: "me" } : {}),
    ...(changeset ? { changeset } : {}),
  };
}

const PAGE = 50;

export function TypeList({ model, type, search }: { model: FormModel; type: TypeDef; search: TypeListSearch }) {
  const i18n = useI18n();
  const { t } = i18n;
  const { api } = useApp();
  const access = useAccess();
  const navigate = useNavigate();
  const { site, sites, allSites, ready } = useSite();
  const { changeset, checking } = useWorkingIn();
  const layerFor = useLayerFor();
  const label = typeLabel(model, type.key);
  const place: CreationPlace = { from: "typeList", site: allSites ? null : site, locale: search.locale ?? sites.find((s) => s.id === site)?.defaultLocale ?? null };
  const canCreate = creationTarget({ type, place, sites, sitesLoaded: ready }).offered;
  useDocumentTitle(label);
  useBreadcrumbs([{ label: t("nav.content"), to: "/content" }, { label }]);
  const input = typeListInput(type, site, changeset, search);
  const query = useInfiniteQuery({
    queryKey: ["content", "list", input],
    enabled: !checking,
    queryFn: ({ pageParam }) => api.call("entries.find", { ...input, limit: PAGE, ...(pageParam ? { cursor: pageParam } : {}) }),
    initialPageParam: null as string | null,
    getNextPageParam: (page) => page.next ?? null,
  });
  const set = (next: TypeListSearch) => void navigate({ to: "/content/types/$type", params: { type: type.key }, search: next, replace: true });
  const [creating, setCreating] = useState(false);
  const [restoring, setRestoring] = useState<{ id: string; title: string } | null>(null);
  const [filtersOpen, setFiltersOpen] = useState(false);
  // Under All sites (a type whose entries may be shared), every site's locales.
  const siteLocales = allSites ? [...new Set(sites.flatMap((s) => s.locales))] : (sites.find((s) => s.id === site)?.locales ?? []);
  const items = query.data?.pages.flatMap((p) => p.items) ?? [];
  const sort = search.sort ?? "-updatedAt";
  const active = [search.status, search.locale, search.mine, search.deleted].filter((f) => f !== undefined).length;

  const statuses: Option<string>[] = [
    { id: "any", label: t("content.filter.anyStatus") },
    { id: "draft", label: t("content.filter.draft") },
    { id: "published", label: t("status.published") },
    { id: "changed", label: t("status.changed") },
    { id: "scheduled", label: t("content.filter.scheduled") },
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
    <div className="type-list">
      <PageHeader
        title={label}
        lede={changeset ? t("content.list.ledeChangeset") : t("content.list.lede")}
        actions={
          mayRun(access.data, "entries.create") && !type.singleton && canCreate ? (
            <Button variant="primary" icon="plus" onPress={() => setCreating(true)}>
              {t("content.list.new")}
            </Button>
          ) : null
        }
      />
      <AriaButton className="filters-toggle" aria-expanded={filtersOpen} aria-controls="type-filters" onPress={() => setFiltersOpen((open) => !open)}>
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
      <div id="type-filters" className="filters" role="group" aria-label={t("changesets.filters")} data-open={filtersOpen ? "" : undefined}>
        <SelectField
          label={t("content.filter.status")}
          value={search.deleted ? "any" : (search.status ?? "any")}
          options={statuses}
          isDisabled={search.deleted === true}
          onChange={(status) => set({ ...search, status: status === "any" ? undefined : (status as ListStatus) })}
        />
        {type.localized || siteLocales.length > 1 ? (
          <SelectField label={t("content.filter.locale")} value={search.locale ?? "any"} options={locales} onChange={(locale) => set({ ...search, locale: locale === "any" ? undefined : locale })} />
        ) : null}
        <SelectField
          className="filters-sort-phone"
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
        <div className="filters-checks">
          <CheckboxField isSelected={search.mine === true} onChange={(on) => set({ ...search, mine: on ? true : undefined })}>
            {t("content.filter.mine")}
          </CheckboxField>
          <CheckboxField isSelected={search.deleted === true} onChange={(on) => set({ ...search, deleted: on ? true : undefined, ...(on ? { status: undefined } : {}) })}>
            {t("content.filter.deleted")}
          </CheckboxField>
        </div>
        {active > 0 ? (
          <Button variant="quiet" size="sm" className="filters-clear" onPress={() => set(search.sort ? { sort: search.sort } : {})}>
            {t("changesets.clearFilters")}
          </Button>
        ) : null}
      </div>
      {query.isPending ? (
        <Loading label={t("common.loading")} />
      ) : query.isError ? (
        <ProblemNotice error={query.error} />
      ) : items.length === 0 ? (
        <div className="card">
          <EmptyState icon="content" title={active > 0 ? t("content.list.emptyFiltered") : t("content.list.empty", { type: label })} />
        </div>
      ) : (
        <div className="table-card">
          <table className="list" data-testid="type-list">
            <caption className="visually-hidden">{label}</caption>
            <thead>
              <tr>
                {sortButton("title", t("content.col.title"))}
                <th scope="col">{t("content.col.status")}</th>
                {siteLocales.length > 1 && type.localized ? <th scope="col">{t("content.col.locales")}</th> : null}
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
                      >
                        {item.title ?? t("entry.untitled")}
                      </Link>
                    )}
                    {item.deleted && mayRun(access.data, "entries.restore") ? (
                      <Button size="sm" icon="restore" className="cell-action" onPress={() => setRestoring({ id: item.id, title: item.title ?? t("entry.untitled") })}>
                        {t("content.action.restore")}
                      </Button>
                    ) : null}
                    {sharedOnly(item, changeset) ? <SharedOnlyChip /> : null}
                    {sharedOnly(item, changeset) && changeset && mayRun(access.data, "changesets.addEntry") ? (
                      <AddToChangesetButton entry={item.id} changeset={changeset} title={item.title ?? t("entry.untitled")} />
                    ) : null}
                    {item.scheduledAt ? <span className="cell-detail">{t("content.list.scheduled", { when: i18n.dateTime(item.scheduledAt) })}</span> : null}
                  </td>
                  <td data-label={t("content.col.status")}>
                    {item.deleted ? <span className="chip">{t("content.list.deleted")}</span> : <LocaleStatuses statuses={item.statuses} fallback={item.status} />}
                  </td>
                  {siteLocales.length > 1 && type.localized ? (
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
                    <LeaseAvatars leases={item.leases} />
                  </td>
                </tr>
              ))}
            </tbody>
          </table>
        </div>
      )}
      {query.hasNextPage ? (
        <div className="load-more">
          <Button onPress={() => void query.fetchNextPage()} isDisabled={query.isFetchingNextPage}>
            {query.isFetchingNextPage ? t("common.loading") : t("content.more")}
          </Button>
        </div>
      ) : null}
      <NewEntryDialog
        isOpen={creating}
        onClose={() => setCreating(false)}
        types={[type]}
        scope={{ model, site: place.site, changeset, locale: place.locale }}
        heading={t("content.list.newOf", { type: asNoun(label) })}
      />
      <EntryActionDialog
        action={restoring ? "restore" : null}
        entry={restoring?.id ?? ""}
        title={restoring?.title ?? ""}
        changeset={layerFor(changeset, restoring?.id ?? null)}
        page={type.kind === "page"}
        onClose={() => setRestoring(null)}
        onDone={() => void query.refetch()}
      />
    </div>
  );
}
