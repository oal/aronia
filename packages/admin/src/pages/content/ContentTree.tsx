// The page to organise a site on (docs/spec/13-admin.md#content): the panel's page tree (PageTree.tsx) over the whole
// stage, with columns for each locale, the site and who edits, the order of one long section (`?under=<page>&order=1`,
// from its list, Section.tsx), the lists of the tree's types, and the deleted pages, with Restore.
import { useInfiniteQuery, useQueryClient } from "@tanstack/react-query";
import { Link, useNavigate } from "@tanstack/react-router";
import { useEffect, useMemo, useRef, useState } from "react";
import type { Key } from "react-aria-components";
import { mayRun, useAccess, useApp, useWorkingIn } from "../../app.js";
import { useBreadcrumbs } from "../../components/frame.js";
import { Loading, ProblemNotice } from "../../components/Problem.js";
import { Button, CheckboxField, EmptyState, Notice, PageHeader, RelativeTime } from "../../components/ui.js";
import { useDocumentTitle, useI18n } from "../../i18n/i18n.js";
import { allowedIn, typeLabel, type FormModel } from "../../model/form.js";
import { limitedIn, mayRead } from "../../model/rights.js";
import { EntryActionDialog } from "./EntryActions.js";
import { readListSearch, truthy, type ListSearch } from "./EntryList.js";
import { PageTree } from "./PageTree.js";
import { useSectionOfSite, useSectionPage } from "./Section.js";

/** The page's address: `?under=<page>` one section's list with its filters (`&order=1` its tree), `?deleted=1` the deleted pages. */
export interface ContentSearch extends Omit<ListSearch, "origin"> {
  under?: string | undefined;
  order?: boolean | undefined;
}

export function readContentSearch(search: Record<string, unknown>): ContentSearch {
  if (truthy(search["deleted"])) return { deleted: true };
  const under = search["under"];
  if (typeof under !== "string" || under.length === 0) return {};
  const { origin: _origin, ...filters } = readListSearch(search);
  // The order view shows every page of the section, and keeps the list's filters for the way back.
  return { ...filters, under, ...(truthy(search["order"]) ? { order: true } : {}) };
}

export function ContentTree({
  model,
  site,
  locale,
  search,
  initialExpanded,
  focusHeading = false,
}: {
  model: FormModel;
  site: string;
  locale: string | null;
  search: ContentSearch;
  /** Pages open from the start (a story's; otherwise a single top page is). */
  initialExpanded?: readonly string[] | undefined;
  /**
   * Focus the page's heading once it shows: reached by Open on the sites to choose from, where the path stays /content
   * (the shell's focus on a new page's heading follows paths only).
   */
  focusHeading?: boolean;
}) {
  const { t } = useI18n();
  const navigate = useNavigate();
  const page = useRef<HTMLDivElement>(null);
  const under = search.under ?? null;
  useEffect(() => {
    if (focusHeading) focusHeadingIn(page.current);
  }, [focusHeading]);
  const { changeset, checking } = useWorkingIn();
  const access = useAccess();
  const scope = useMemo(() => ({ site, changeset, locale }), [site, changeset, locale]);
  const sectionPage = useSectionPage(scope, checking ? null : under);
  useSectionOfSite(site, under);
  const section = sectionPage === null ? null : (sectionPage.title ?? t("entry.untitled"));
  const deleted = search.deleted === true;
  const title = under !== null && section !== null ? t("content.tree.under", { title: section }) : t("content.tree.title");
  useDocumentTitle(title);
  useBreadcrumbs([{ label: t("nav.content"), to: "/content" }, { label: title }]);
  const [keys, setKeys] = useState<ReadonlySet<Key> | null>(() => (initialExpanded ? new Set(initialExpanded) : null));
  const types = [...model.types.values()].filter((type) => type.tree && allowedIn(type, site) && mayRead(access.data, site, type.key));
  return (
    <div className="content-tree-page" ref={page}>
      <PageHeader title={title} lede={changeset ? t("content.tree.ledeChangeset") : t("content.tree.lede")} />
      {limitedIn(access.data, site) ? (
        <Notice tone="info" testId="tree-limited">
          <p>{t("content.tree.limited")}</p>
        </Notice>
      ) : null}
      <div className="content-toolbar">
        {under !== null ? (
          <>
            <Link to="/content" search={{ ...search, order: undefined }} className="text-link">
              {t("section.list")}
            </Link>
            <Link to="/content" search={{}} className="text-link">
              {t("content.tree.whole")}
            </Link>
          </>
        ) : (
          <CheckboxField isSelected={deleted} onChange={(on) => void navigate({ to: "/content", search: on ? { deleted: true } : {}, replace: true })}>
            {t("content.tree.showDeleted")}
          </CheckboxField>
        )}
        {types.length > 0 ? (
          <nav className="tree-types" aria-label={t("content.tree.byType")}>
            <span aria-hidden="true">{t("content.tree.byType")}</span>
            <ul>
              {types.map((type) => (
                <li key={type.key}>
                  <Link to="/content/types/$type" params={{ type: type.key }} search={{}} className="text-link">
                    {typeLabel(model, type.key)}
                  </Link>
                </li>
              ))}
            </ul>
          </nav>
        ) : null}
      </div>
      {checking ? (
        <Loading label={t("common.loading")} />
      ) : deleted ? (
        <DeletedPages model={model} site={site} changeset={changeset} />
      ) : (
        <PageTree model={model} scope={scope} variant="stage" root={under} expansion={{ keys: under !== null && keys === null ? NONE : keys, set: setKeys }} />
      )}
    </div>
  );
}

const NONE: ReadonlySet<Key> = new Set();

/** Puts the focus on the heading of a page that shows without a new path, which the shell's own focus follows. */
export function focusHeadingIn(page: Element | null) {
  const heading = page?.querySelector<HTMLElement>("h1");
  if (!heading) return;
  if (!heading.hasAttribute("tabindex")) heading.setAttribute("tabindex", "-1");
  heading.focus();
}

/** Deleted pages (entries.find with deleted, the tree's types), each with Restore. */
function DeletedPages({ model, site, changeset }: { model: FormModel; site: string; changeset: string | null }) {
  const { t } = useI18n();
  const { api } = useApp();
  const client = useQueryClient();
  const access = useAccess();
  const types = [...model.types.values()].filter((ty) => ty.tree).map((ty) => ty.key);
  const [restoring, setRestoring] = useState<{ id: string; title: string } | null>(null);
  const query = useInfiniteQuery({
    queryKey: ["content", "deleted", site, changeset, types],
    queryFn: ({ pageParam }) => api.call("entries.find", { type: types, site, deleted: true, sort: "-updatedAt", limit: 50, ...(changeset ? { changeset } : {}), ...(pageParam ? { cursor: pageParam } : {}) }),
    initialPageParam: null as string | null,
    getNextPageParam: (page) => page.next ?? null,
  });
  const items = useMemo(() => query.data?.pages.flatMap((p) => p.items) ?? [], [query.data]);
  if (query.isPending) return <Loading label={t("common.loading")} />;
  if (query.isError) return <ProblemNotice error={query.error} />;
  return (
    <>
      {items.length === 0 ? (
        <div className="card">
          <EmptyState icon="trash" title={t("content.deleted.empty")} />
        </div>
      ) : (
        <div className="table-card">
          <table className="list" data-testid="deleted-pages">
            <caption className="visually-hidden">{t("content.deleted.caption")}</caption>
            <thead>
              <tr>
                <th scope="col">{t("content.col.title")}</th>
                <th scope="col">{t("content.col.type")}</th>
                <th scope="col">{t("content.col.edited")}</th>
                <th scope="col">
                  <span className="visually-hidden">{t("content.col.actions")}</span>
                </th>
              </tr>
            </thead>
            <tbody>
              {items.map((item) => (
                <tr key={item.id}>
                  <td data-label={t("content.col.title")}>
                    <span className="cell-title">{item.title ?? t("entry.untitled")}</span>
                    {item.unplacedChildren ? (
                      <span className="cell-detail" data-testid="deleted-children">
                        {t("content.deleted.children", { count: item.unplacedChildren })}
                      </span>
                    ) : null}
                  </td>
                  <td data-label={t("content.col.type")} className="cell-muted">
                    {typeLabel(model, item.type)}
                  </td>
                  <td data-label={t("content.col.edited")} className="cell-muted cell-nowrap">
                    <RelativeTime value={item.lastEdit?.at ?? item.updatedAt} />
                  </td>
                  <td className="cell-actions">
                    {mayRun(access.data, "entries.restore") ? (
                      <Button size="sm" icon="restore" onPress={() => setRestoring({ id: item.id, title: item.title ?? t("entry.untitled") })}>
                        {t("content.action.restore")}
                      </Button>
                    ) : null}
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
      <EntryActionDialog
        action={restoring ? "restore" : null}
        entry={restoring?.id ?? ""}
        title={restoring?.title ?? ""}
        changeset={changeset}
        page
        onClose={() => setRestoring(null)}
        onDone={() => void client.invalidateQueries({ queryKey: ["content"] })}
      />
      {changeset ? <Notice tone="info">{t("content.deleted.changeset")}</Notice> : null}
    </>
  );
}
