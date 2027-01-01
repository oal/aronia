// One long section of a site's page tree (docs/spec/13-admin.md#content), where the panel's All row leads
// (`/content?under=<page>`): the pages right under a page, to search, filter and sort like a type's list, with New page in
// the bar. The order of the pages is the tree's, one link away (`&order=1`, ContentTree.tsx).
import { Link, useNavigate } from "@tanstack/react-router";
import { useEffect, useMemo, useRef, useState, useSyncExternalStore } from "react";
import { useAutoNavigate } from "../../navigation.js";
import type { AuthoringInput } from "@aronia-cms/client/authoring";
import { mayRun, useAccessIn, useApp, useWorkingIn } from "../../app.js";
import { BarSlot, useBreadcrumbs } from "../../components/frame.js";
import { ListFiltersButton } from "../../components/ListPanel.js";
import { PageHeader } from "../../components/ui.js";
import { useDocumentTitle, useI18n } from "../../i18n/i18n.js";
import type { FormModel } from "../../model/form.js";
import { mayCreateUnder } from "../../model/rights.js";
import { activeFilters, EntryList, listFilters, type ListSearch } from "./EntryList.js";
import { useMounts } from "./mounts.js";
import { NewEntryDialog } from "./NewEntry.js";
import { NewInBar } from "./parts.js";
import { childTypesFor } from "./rules.js";
import { treeStoreFor, type TreeNode, type TreeScope } from "./treeStore.js";

/** entries.find's input for a section. */
export function sectionInput(under: string, changeset: string | null, search: ListSearch): AuthoringInput<"entries.find"> {
  return { parent: under, ...(search.type ? { type: [search.type] } : {}), ...listFilters(search), ...(changeset ? { changeset } : {}) };
}

export function Section({ model, site, locale, under, search }: { model: FormModel; site: string; locale: string | null; under: string; search: ListSearch }) {
  const { t } = useI18n();
  const { api } = useApp();
  const navigate = useNavigate();
  const { changeset, checking } = useWorkingIn();
  const access = useAccessIn(changeset);
  const scope = useMemo<TreeScope>(() => ({ site, changeset, locale }), [site, changeset, locale]);
  const page = useSectionPage(scope, checking ? null : under);
  const mounted = useMounts(model, scope);
  useSectionOfSite(site, under);
  const title = page?.title ?? t("entry.untitled");
  const name = page ? t("content.tree.under", { title }) : t("content.tree.title");
  useDocumentTitle(name);
  useBreadcrumbs([{ label: t("nav.content"), to: "/content" }, { label: name }]);
  const [creating, setCreating] = useState(false);
  const children = page ? childTypesFor(model, page.type, site) : [];
  const makes = page
    ? [...mounted(page.id), ...children].filter((type) => mayCreateUnder(access.data, site, type, [page.id, ...treeStoreFor(api, scope).above(page.id)]))
    : [];
  return (
    <div className="type-list">
      <PageHeader
        title={name}
        lede={changeset ? t("content.list.ledeChangeset") : t("content.list.lede")}
        actions={
          <>
            {page ? (
              <Link to="/content" search={{ ...search, under, order: true }} className="text-link">
                {t("section.order")}
              </Link>
            ) : null}
            <ListFiltersButton active={activeFilters(search)} />
          </>
        }
      />
      <EntryList
        model={model}
        name={name}
        input={sectionInput(under, changeset, search)}
        search={search}
        onSearch={(next) => void navigate({ to: "/content", search: { ...next, under }, replace: true })}
        empty={t("section.empty")}
        types={children}
        localized={children.some((type) => type.localized)}
        deletable={false}
        testId="section-list"
      />
      <BarSlot place="action">{mayRun(access.data, "entries.create") && makes.length > 0 ? <NewInBar label={t("section.new")} onPress={() => setCreating(true)} /> : null}</BarSlot>
      <NewEntryDialog
        isOpen={creating}
        onClose={() => setCreating(false)}
        types={makes}
        scope={{ model, ...scope }}
        parent={{ id: under, label: title }}
        heading={t("content.tree.newUnder", { title })}
        onCreated={(id) => void treeStoreFor(api, scope).keep(id)}
      />
    </div>
  );
}

/** The page whose section shows, once the tree has it. */
export function useSectionPage(scope: TreeScope, under: string | null): TreeNode | null {
  const { api } = useApp();
  const store = useMemo(() => treeStoreFor(api, scope), [api, scope]);
  useSyncExternalStore(store.subscribe, store.getVersion, store.getVersion);
  useEffect(() => {
    if (under === null) return;
    void store.reveal("section", under);
    return () => store.release("section");
  }, [store, under]);
  return under === null ? null : (store.node(under) ?? null);
}

/** A section belongs to one site: another site chosen shows that one's tree. */
export function useSectionOfSite(site: string, under: string | null) {
  const navigate = useAutoNavigate();
  const of = useRef(site);
  useEffect(() => {
    if (of.current === site) return;
    of.current = site;
    if (under !== null) void navigate({ to: "/content", search: {}, replace: true });
  }, [site, under, navigate]);
}
