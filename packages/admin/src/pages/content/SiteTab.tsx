// The panel's Site tab (docs/spec/13-admin.md#content), where a person picks what to have on the stage: the site, when
// there are several, and New page; the site's page tree; and what else the site has. It keeps which pages are open for
// each site, whatever layer the tab works in. Under All sites there is no tree: pages belong to one site.
import { Link, useRouterState } from "@tanstack/react-router";
import { memo, useCallback, useEffect, useMemo, useRef, useState, type SetStateAction } from "react";
import type { Key } from "react-aria-components";
import { mayRun, useAccess, useApp, useSite, useWorkingIn } from "../../app.js";
import { useStaged, type Staged } from "../../components/frame.js";
import { Loading, ProblemNotice } from "../../components/Problem.js";
import { SiteSwitcher } from "../../components/SiteSwitcher.js";
import { Button } from "../../components/ui.js";
import type { SuggestedParent } from "../../editor/CreateEntry.js";
import { useI18n } from "../../i18n/i18n.js";
import { allowedIn, type FormModel } from "../../model/form.js";
import { mayChangeSomewhere, mayRead } from "../../model/rights.js";
import { AlsoOnSite } from "./AlsoOnSite.js";
import { useContentModel, useSiteLocale } from "./ContentLayout.js";
import { NewEntryDialog } from "./NewEntry.js";
import { PageTree, type TreeMemory } from "./PageTree.js";
import { canPlace, childTypesFor, hasTree } from "./rules.js";
import { TOP, treeStoreFor, type TreeScope } from "./treeStore.js";

/** The entry the address opens on the stage, or null on another page. */
function useOpenEntry(): string | null {
  return useRouterState({ select: (s) => /^(?:\/admin)?\/entries\/([^/]+)\/?$/.exec(s.location.pathname)?.[1] ?? null });
}

/** `shown`: whether the tab can be seen. It is kept while another shows, and reads nothing then. */
export const SiteTab = memo(function SiteTab({ shown, onPick }: { shown: boolean; onPick: () => void }) {
  const { t } = useI18n();
  const access = useAccess();
  const { model, error } = useContentModel();
  const { site, allSites, ready } = useSite();
  const loaded = model !== null && site !== null && ready;
  const mayPick =
    loaded && mayRun(access.data, "sites.tree") && [...model.types.values()].some((type) => type.tree && allowedIn(type, site) && mayRead(access.data, site, type.key));
  return (
    <>
      {/* The switcher stays one element whatever is chosen or loading, so choosing a site keeps the focus on it. */}
      <div className="site-tab-head">
        <SiteSwitcher />
        {loaded && !allSites && mayPick ? <NewPage model={model} site={site} onPick={onPick} /> : null}
      </div>
      {!loaded ? (
        error ? (
          <ProblemNotice error={error} />
        ) : (
          <Loading label={t("common.loading")} />
        )
      ) : (
        <>
          {allSites || !hasTree(model) ? null : !mayPick ? (
            <p className="side-panel-note" data-testid="tree-no-rights">
              {t("content.tree.noRights")}
            </p>
          ) : (
            <SitePages model={model} site={site} shown={shown} onPick={onPick} />
          )}
          <AlsoOnSite model={model} site={allSites ? null : site} shown={shown} onPick={onPick} />
        </>
      )}
    </>
  );
});

/** What the tab's tree reads: a site in the layer and locale the tab works in. */
function useTreeScope(site: string): TreeScope {
  const { changeset } = useWorkingIn();
  const locale = useSiteLocale();
  return useMemo(() => ({ site, changeset, locale }), [site, changeset, locale]);
}

function SitePages({ model, site, shown, onPick }: { model: FormModel; site: string; shown: boolean; onPick: () => void }) {
  const { t } = useI18n();
  const { checking } = useWorkingIn();
  const openId = useOpenEntry();
  const staged = useStaged();
  const scope = useTreeScope(site);
  const [bySite, setBySite] = useState<{ readonly [site: string]: ReadonlySet<Key> | null }>({});
  const setKeys = useCallback((next: SetStateAction<ReadonlySet<Key> | null>) => setBySite((all) => ({ ...all, [site]: typeof next === "function" ? next(all[site] ?? null) : next })), [site]);
  const memory = useRef<TreeMemory>({ folded: new Set(), revealed: null, inView: null });
  const mine = staged?.id === openId ? staged : null;
  useSavedRow(scope, mine, shown);
  return (
    <div className="site-pages">
      <div className="site-pages-head">
        <h2 className="also-heading">{t("content.index.pages")}</h2>
        <Link to="/content" search={{}} className="nav-link site-organise" activeOptions={{ exact: true, includeSearch: false }} activeProps={{ "aria-current": "page" }} data-testid="organise">
          {t("content.tree.organise")}
        </Link>
      </div>
      {checking ? (
        <Loading label={t("common.loading")} />
      ) : (
        <PageTree model={model} scope={scope} variant="panel" expansion={{ keys: bySite[site] ?? null, set: setKeys }} memory={memory.current} openId={openId} keepLocale={mine?.locale ?? null} shown={shown} onPick={onPick} />
      )}
    </div>
  );
}

/** Reads the open page's row again when its form saves something the row shows: its status and its title. */
function useSavedRow(scope: TreeScope, staged: Staged | null, shown: boolean) {
  const { api } = useApp();
  const seen = useRef<{ id: string; as: string } | null>(null);
  const id = staged?.id ?? null;
  const locale = staged?.locale ?? null;
  const status = staged?.status ?? null;
  const as = JSON.stringify([status, staged?.title ?? null]);
  useEffect(() => {
    if (id === null || !shown) return;
    const store = treeStoreFor(api, scope);
    const node = store.node(id);
    const saved = seen.current?.id === id && seen.current.as !== as;
    seen.current = { id, as };
    const known = node?.statuses.find((s) => s.locale === locale)?.status ?? node?.status;
    if (node && (saved || known !== status)) void store.reread(id);
  }, [api, scope, id, locale, status, as, shown]);
}

/** New page: any type the person may make here, under the page on the stage to begin with. */
function NewPage({ model, site, onPick }: { model: FormModel; site: string; onPick: () => void }) {
  const { t } = useI18n();
  const { api } = useApp();
  const access = useAccess();
  const openId = useOpenEntry();
  const scope = useTreeScope(site);
  const [suggested, setSuggested] = useState<SuggestedParent | null>(null);
  const [creating, setCreating] = useState(false);
  const types = [...model.types.values()].filter((type) => type.tree && allowedIn(type, scope.site) && mayChangeSomewhere(access.data, scope.site, type.key));
  if (!mayRun(access.data, "entries.create") || types.length === 0) return null;
  /** The page on the stage where it takes pages, else the page it is under, else the site's one top page. */
  const suggest = (): SuggestedParent | null => {
    const store = treeStoreFor(api, scope);
    const open = openId === null ? undefined : store.node(openId);
    const above = open === undefined ? undefined : store.node(store.find(open.id)?.parent ?? "");
    const top = store.level(TOP)?.items ?? [];
    const node = [open, above, top.length === 1 ? top[0] : undefined].find((n) => n !== undefined && childTypesFor(model, n.type, scope.site).length > 0);
    return node ? { id: node.id, type: node.type, label: node.title ?? t("entry.untitled") } : null;
  };
  // Those that go under the suggested page first.
  const fits = (key: string) => (suggested !== null && canPlace(model, key, suggested.type) ? 0 : 1);
  return (
    <>
      <Button
        variant="secondary"
        icon="plus"
        className="site-new"
        onPress={() => {
          setSuggested(suggest());
          setCreating(true);
        }}
        data-testid="new-page"
      >
        {t("content.tree.newTop")}
      </Button>
      <NewEntryDialog
        isOpen={creating}
        onClose={() => setCreating(false)}
        onCreated={(id) => {
          void treeStoreFor(api, scope).keep(id);
          onPick();
        }}
        types={[...types].sort((a, b) => fits(a.key) - fits(b.key))}
        scope={{ model, ...scope }}
        suggested={suggested ?? undefined}
        heading={t("content.tree.newTop")}
      />
    </>
  );
}
