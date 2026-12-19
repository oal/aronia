// The Content section's frame (docs/spec/13-admin.md#content): an index beside the page (on a phone, a disclosure above
// it naming where you are) with the
// site's page tree, each type's list grouped as the manifest's kinds group them (pages, entries, assets), the site's
// singletons, which open their entry directly (entries.singleton), and each keyed singleton type's entries (menus, one
// per key) by key. Type names come from the manifest in the UI language. Under All sites the index keeps only what
// belongs to no site (Sites, the overview, and the types whose entries may be shared) and says where the rest went.
import { useQuery } from "@tanstack/react-query";
import { Link, Outlet, useNavigate, useParams, useRouterState } from "@tanstack/react-router";
import { useEffect, useMemo, useRef, useState, type ReactNode } from "react";
import { isAroniaError } from "@aronia-cms/client";
import { mayRun, useAccess, useApp, useSite, useWorkingIn } from "../../app.js";
import { Icon, type IconName } from "../../components/icons.js";
import { Loading, ProblemNotice } from "../../components/Problem.js";
import { Button } from "../../components/ui.js";
import { useI18n } from "../../i18n/i18n.js";
import { useMediaQuery } from "../../editor/preview/layout.js";
import { readForm, typeLabel, type FormModel, type TypeDef } from "../../model/form.js";
import { NewEntryDialog } from "./NewEntry.js";
import { asNoun } from "./parts.js";
import { contentGroups, hasTree, sharedGroups } from "./rules.js";

/** The content model, read once (schema.get) and shared with the editor's cache. */
export function useContentModel(): { model: FormModel | null; error: unknown } {
  const { api } = useApp();
  const i18n = useI18n();
  const schema = useQuery({ queryKey: ["schema"], queryFn: () => api.call("schema.get"), staleTime: 5 * 60_000 });
  const model = useMemo(() => (schema.data ? readForm(schema.data.manifest, i18n.lang) : null), [schema.data, i18n.lang]);
  return { model, error: schema.error };
}

/** The locale titles are read in: the site's default. */
export function useSiteLocale(): string | null {
  const { site, sites } = useSite();
  return sites.find((s) => s.id === site)?.defaultLocale ?? null;
}

/**
 * The types whose entries may be shared (belong to no site), as the core lists them: access.mine's `unsited`. Under All
 * sites these are the only types Content lists.
 */
export function useSharedTypes(): ReadonlySet<string> {
  const access = useAccess();
  return useMemo(() => new Set((access.data?.unsited ?? []).map((t) => t.type)), [access.data]);
}

/** The section's frame; `children` stand in for the route's page (a story's). */
export function ContentLayout({ children }: { children?: ReactNode }) {
  const { t } = useI18n();
  const { model, error } = useContentModel();
  const { site, allSites, ready } = useSite();
  if (error) return <ProblemNotice error={error} />;
  // Until the site choice is known (a fresh tab waits for access.mine), neither a site's tree nor the sites to choose from.
  if (!model || site === null || !ready) return <Loading label={t("common.loading")} />;
  return (
    <div className="content-layout">
      {/* Under All sites, no site's pages: the index keeps what belongs to no site (null). */}
      <ContentIndex model={model} site={allSites ? null : site} />
      <div className="content-main">{children ?? <Outlet />}</div>
    </div>
  );
}

function ContentIndex({ model, site }: { model: FormModel; site: string | null }) {
  const phone = useMediaQuery("(max-width: 760px)");
  return phone ? <PhoneIndex model={model} site={site} /> : <IndexNav model={model} site={site} />;
}

/**
 * On a phone: the index folded into a disclosure above the page, naming the page it shows; open, it floats over the page
 * as a menu, and it folds again after a choice, a tap outside it or Escape.
 */
function PhoneIndex({ model, site }: { model: FormModel; site: string | null }) {
  const { t } = useI18n();
  const params = useParams({ strict: false }) as { type?: string };
  const pathname = useRouterState({ select: (s) => s.location.pathname });
  const details = useRef<HTMLDetailsElement>(null);
  useEffect(() => {
    if (details.current) details.current.open = false;
  }, [pathname]);
  // A menu over the page: a tap outside it or Escape folds it (Escape back onto its summary).
  useEffect(() => {
    const onPointer = (event: PointerEvent) => {
      const el = details.current;
      if (el?.open && event.target instanceof Node && !el.contains(event.target)) el.open = false;
    };
    const onKey = (event: KeyboardEvent) => {
      const el = details.current;
      if (event.key !== "Escape" || !el?.open) return;
      el.open = false;
      el.querySelector("summary")?.focus();
    };
    document.addEventListener("pointerdown", onPointer);
    document.addEventListener("keydown", onKey);
    return () => {
      document.removeEventListener("pointerdown", onPointer);
      document.removeEventListener("keydown", onKey);
    };
  }, []);
  const current = params.type !== undefined ? typeLabel(model, params.type) : site === null ? t("content.sites.nav") : t("content.tree.title");
  return (
    <details ref={details} className="content-index-phone" data-testid="content-index-phone">
      <summary className="content-index-summary">
        <span className="content-index-summary-label">{t("content.index.label")}</span>
        <span className="content-index-summary-current">{current}</span>
        <Icon name="chevronDown" />
      </summary>
      <IndexNav model={model} site={site} />
    </details>
  );
}

/** The index: a site's tree, types, settings and menus; with no site (All sites), Sites and the types that may be shared. */
export function IndexNav({ model, site }: { model: FormModel; site: string | null }): ReactNode {
  const { t } = useI18n();
  const label = (key: string) => typeLabel(model, key);
  const shared = useSharedTypes();
  const groups = site === null ? sharedGroups(model, label, shared) : contentGroups(model, label, site);
  const lists: { title: string; icon: IconName; types: TypeDef[] }[] = [
    { title: t("content.index.pages"), icon: "content", types: groups.pages },
    { title: t("content.index.entries"), icon: "changesets", types: groups.entries },
    { title: t("content.index.assets"), icon: "upload", types: groups.assets },
  ];
  return (
    <nav className="content-index" aria-label={t("content.index.label")}>
      {site === null ? (
        <ul className="content-index-list">
          <li>
            <Link to="/content" search={{}} className="content-index-link" activeOptions={{ exact: true, includeSearch: false }} activeProps={{ "aria-current": "page" }}>
              <Icon name="site" />
              <span>{t("content.sites.nav")}</span>
            </Link>
          </li>
        </ul>
      ) : hasTree(model) ? (
        <ul className="content-index-list">
          <li>
            <Link to="/content" search={{}} className="content-index-link" activeOptions={{ exact: true, includeSearch: false }} activeProps={{ "aria-current": "page" }}>
              <Icon name="tree" />
              <span>{t("content.tree.title")}</span>
            </Link>
          </li>
        </ul>
      ) : null}
      {lists
        .filter((g) => g.types.length > 0)
        .map((g) => (
          <section key={g.title} className="content-index-group">
            <h2 className="content-index-heading">{g.title}</h2>
            <ul className="content-index-list">
              {g.types.map((type) => (
                <li key={type.key}>
                  <Link to="/content/types/$type" params={{ type: type.key }} search={{}} className="content-index-link" activeOptions={{ includeSearch: false }} activeProps={{ "aria-current": "page" }}>
                    <span>{label(type.key)}</span>
                  </Link>
                </li>
              ))}
            </ul>
          </section>
        ))}
      {site !== null && groups.singletons.length > 0 ? (
        <section className="content-index-group">
          <h2 className="content-index-heading">{t("content.index.settings")}</h2>
          <ul className="content-index-list">
            {groups.singletons.map((type) => (
              <li key={type.key}>
                <SingletonLink model={model} type={type} site={site} />
              </li>
            ))}
          </ul>
        </section>
      ) : null}
      {site !== null
        ? groups.keyed.map((type) => <KeyedGroup key={type.key} model={model} type={type} site={site} />)
        : null}
      {site === null ? (
        <p className="content-index-hint" data-testid="content-index-sites-hint">
          {t("content.sites.indexHint")}
        </p>
      ) : null}
    </nav>
  );
}

/** A site's singleton: opens its entry (entries.singleton); one not made yet is created first (entries.create). */
function SingletonLink({ model, type, site }: { model: FormModel; type: TypeDef; site: string }) {
  const { t } = useI18n();
  const { api } = useApp();
  const navigate = useNavigate();
  const { changeset } = useWorkingIn();
  const access = useAccess();
  const locale = useSiteLocale();
  const [problem, setProblem] = useState<unknown>(null);
  const [busy, setBusy] = useState(false);
  const label = typeLabel(model, type.key);
  const open = async () => {
    setBusy(true);
    setProblem(null);
    const search = { ...(type.localized && locale ? { locale } : {}), ...(changeset ? { changeset } : {}) };
    try {
      let id: string;
      const find = async () => (await api.call("entries.singleton", { type: type.key, site, ...(changeset ? { changeset } : {}) })).id;
      try {
        id = await find();
      } catch (error) {
        if (!(isAroniaError(error, "not_found") && mayRun(access.data, "entries.create"))) throw error;
        try {
          const created = await api.call("entries.create", { type: type.key, site, ...(type.localized && locale ? { locale } : {}), ...(changeset ? { changeset } : { target: "shared" }), fields: {} });
          id = created.entry.id;
        } catch (raced) {
          // Someone made it meanwhile: open theirs.
          if (!(isAroniaError(raced) && raced.reason === "singletonExists")) throw raced;
          id = await find();
        }
      }
      await navigate({ to: "/entries/$id", params: { id }, search });
    } catch (error) {
      setProblem(error);
      setBusy(false);
    }
  };
  return (
    <>
      <Button variant="quiet" className="content-index-link content-index-button" isDisabled={busy} onPress={() => void open()} data-testid={`singleton-${type.key}`}>
        <span>{label}</span>
      </Button>
      {problem ? <ProblemNotice error={problem} /> : null}
    </>
  );
}

/** A keyed singleton type (menus): its entries by key, each opening directly, and New for another key. */
function KeyedGroup({ model, type, site }: { model: FormModel; type: TypeDef; site: string }) {
  const { t } = useI18n();
  const { api } = useApp();
  const { changeset, checking } = useWorkingIn();
  const access = useAccess();
  const locale = useSiteLocale();
  const [creating, setCreating] = useState(false);
  const label = typeLabel(model, type.key);
  const query = useQuery({
    queryKey: ["content", "keyed", type.key, site, changeset],
    enabled: !checking,
    queryFn: () => api.call("entries.find", { type: [type.key], site, sort: "title", limit: 100, ...(changeset ? { changeset } : {}) }),
  });
  return (
    <section className="content-index-group">
      <h2 className="content-index-heading">{label}</h2>
      {query.isError ? <ProblemNotice error={query.error} /> : null}
      <ul className="content-index-list" data-testid={`keyed-${type.key}`}>
        {(query.data?.items ?? []).map((item) => (
          <li key={item.id}>
            <Link
              to="/entries/$id"
              params={{ id: item.id }}
              search={{ ...(type.localized && (item.locale ?? locale) ? { locale: item.locale ?? locale ?? "" } : {}), ...(changeset ? { changeset } : {}) }}
              className="content-index-link"
            >
              <span>{item.title ?? t("entry.untitled")}</span>
            </Link>
          </li>
        ))}
        {mayRun(access.data, "entries.create") ? (
          <li>
            <Button variant="quiet" size="sm" icon="plus" className="content-index-link content-index-button" onPress={() => setCreating(true)}>
              {t("content.index.newKeyed", { type: asNoun(label) })}
            </Button>
          </li>
        ) : null}
      </ul>
      <NewEntryDialog isOpen={creating} onClose={() => setCreating(false)} types={[type]} scope={{ model, site, changeset, locale }} heading={t("content.list.newOf", { type: asNoun(label) })} />
    </section>
  );
}
