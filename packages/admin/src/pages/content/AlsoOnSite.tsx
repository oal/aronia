// What a site has beside its page tree, under it in the panel's Site tab (docs/spec/13-admin.md#content): the lists of its
// other types, the media library, its menus, its settings and its redirects, each for those who may see it (a hint from
// access.mine; the core decides). An entry on the stage that isn't in the tree is marked here by its type. Under All
// sites it holds what belongs to no site: the sites to choose from and the types whose entries may be shared.
import { useQuery } from "@tanstack/react-query";
import { Link, useNavigate } from "@tanstack/react-router";
import { useEffect, useId, useLayoutEffect, useRef, useState } from "react";
import { isAroniaError } from "@aronia-cms/client";
import { mayRun, useAccess, useApp, useWorkingIn } from "../../app.js";
import { useStaged } from "../../components/frame.js";
import { Icon } from "../../components/icons.js";
import { ProblemNotice } from "../../components/Problem.js";
import { useLayerFor } from "../../components/WorkingIn.js";
import { useI18n } from "../../i18n/i18n.js";
import { typeLabel, type FormModel, type TypeDef } from "../../model/form.js";
import { mayChangeSomewhere, mayRead } from "../../model/rights.js";
import { useSharedTypes, useSiteLocale } from "./ContentLayout.js";
import { NewEntryDialog } from "./NewEntry.js";
import { inView } from "./PageTree.js";
import { asNoun } from "./parts.js";
import { contentGroups, sharedGroups } from "./rules.js";

const CURRENT = { "aria-current": "true" as const };

/** `site` is null under All sites. */
export function AlsoOnSite({ model, site, shown, onPick }: { model: FormModel; site: string | null; shown: boolean; onPick: () => void }) {
  const { t } = useI18n();
  const access = useAccess().data;
  const staged = useStaged();
  const heading = useId();
  const label = (key: string) => typeLabel(model, key);
  const shared = useSharedTypes();
  const groups = site === null ? sharedGroups(model, label, shared) : contentGroups(model, label, site);
  const visible = (type: TypeDef) => mayRead(access, site, type.key);
  const others = [...groups.pages.filter((type) => !type.tree), ...groups.entries].filter(visible);
  const lists = others.filter((type) => !type.redirects);
  const redirects = others.filter((type) => type.redirects);
  const media = groups.assets.some(visible);
  const menus = groups.keyed.filter(visible);
  const singletons = groups.singletons.filter(visible);
  // By type, for an entry of this site or of none: another site's isn't among what is listed here.
  const current = (type: TypeDef) => staged !== null && staged.type === type.key && (staged.site === null || staged.site === site);
  const mediaCurrent = staged !== null && groups.assets.some((type) => type.key === staged.type);
  const list = (type: TypeDef) => (
    <li key={type.key}>
      <Link to="/content/types/$type" params={{ type: type.key }} search={{}} className="nav-link" activeOptions={{ includeSearch: false }} activeProps={{ "aria-current": "page" }} {...(current(type) ? CURRENT : {})}>
        <Icon name={type.redirects ? "link" : "list"} />
        <span>{label(type.key)}</span>
      </Link>
    </li>
  );
  // An entry on the stage that is marked here: its mark is brought into view once, as the tree does for a page, unless
  // the person is in the panel.
  const nav = useRef<HTMLElement>(null);
  const marked = useRef<string | null>(null);
  useLayoutEffect(() => {
    if (!shown || marked.current === (staged?.id ?? null)) return;
    if (staged === null) {
      marked.current = null;
      return;
    }
    const mark = nav.current?.querySelector<HTMLElement>("[aria-current]");
    if (!mark) return;
    marked.current = staged.id;
    if (!mark.closest(".side-panel")?.contains(document.activeElement) && !inView(mark)) mark.scrollIntoView?.({ block: "center" });
  });
  if (site !== null && lists.length + redirects.length + menus.length + singletons.length === 0 && !media) return null;
  return (
    <nav ref={nav} className="also" aria-labelledby={heading} data-testid="also-on-site">
      <h2 id={heading} className="also-heading">
        {site === null ? t("content.also.shared") : t("content.also.title")}
      </h2>
      <ul className="nav-list">
        {site === null ? (
          <li>
            <Link to="/content" search={{}} className="nav-link" activeOptions={{ exact: true, includeSearch: false }} activeProps={{ "aria-current": "page" }}>
              <Icon name="site" />
              <span>{t("content.sites.nav")}</span>
            </Link>
          </li>
        ) : null}
        {lists.map(list)}
        {media ? (
          <li>
            <Link to="/assets" className="nav-link" activeOptions={{ includeSearch: false }} activeProps={{ "aria-current": "page" }} {...(mediaCurrent ? CURRENT : {})}>
              <Icon name="image" />
              <span>{t("content.also.media")}</span>
            </Link>
          </li>
        ) : null}
        {site === null ? null : (
          <>
            {menus.map((type) => (
              <li key={type.key}>
                <KeyedGroup key={site} model={model} type={type} site={site} shown={shown} current={current(type)} openId={staged?.id ?? null} onPick={onPick} />
              </li>
            ))}
            {singletons.map((type) => (
              <li key={type.key}>
                <SingletonLink model={model} type={type} site={site} current={current(type)} onPick={onPick} />
              </li>
            ))}
          </>
        )}
        {redirects.map(list)}
      </ul>
      {site === null ? (
        <p className="side-panel-note" data-testid="panel-sites-hint">
          {t("content.sites.indexHint")}
        </p>
      ) : null}
    </nav>
  );
}

/** A site's singleton: opens its entry (entries.singleton); one not made yet is created first (entries.create). */
function SingletonLink({ model, type, site, current, onPick }: { model: FormModel; type: TypeDef; site: string; current: boolean; onPick: () => void }) {
  const { t } = useI18n();
  const { api } = useApp();
  const navigate = useNavigate();
  const { changeset } = useWorkingIn();
  const layerFor = useLayerFor();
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
          const newIn = await layerFor(changeset, null);
          const created = await api.call("entries.create", { type: type.key, site, ...(type.localized && locale ? { locale } : {}), ...(newIn ? { changeset: newIn } : { target: "shared" }), fields: {} });
          id = created.entry.id;
        } catch (raced) {
          // Someone made it meanwhile: open theirs.
          if (!(isAroniaError(raced) && raced.reason === "singletonExists")) throw raced;
          id = await find();
        }
      }
      onPick();
      await navigate({ to: "/entries/$id", params: { id }, search });
    } catch (error) {
      setProblem(error);
    } finally {
      setBusy(false);
    }
  };
  return (
    <>
      <button type="button" className="nav-link" disabled={busy} onClick={() => void open()} data-testid={`singleton-${type.key}`} {...(current ? { "aria-current": "true" as const } : {})}>
        <Icon name="settings" />
        <span>{label}</span>
      </button>
      {problem ? <ProblemNotice error={problem} /> : null}
    </>
  );
}

/** A type with an entry per key (menus), folded: its entries, each opening directly, and New for another key. Read once it is opened. */
function KeyedGroup({ model, type, site, shown, current, openId, onPick }: { model: FormModel; type: TypeDef; site: string; shown: boolean; current: boolean; openId: string | null; onPick: () => void }) {
  const { t } = useI18n();
  const { api } = useApp();
  const { changeset, checking } = useWorkingIn();
  const access = useAccess();
  const locale = useSiteLocale();
  const id = useId();
  const [open, setOpen] = useState(current);
  const [creating, setCreating] = useState(false);
  // One of them on the stage: opened to show it.
  useEffect(() => {
    if (current) setOpen(true);
  }, [current]);
  const label = typeLabel(model, type.key);
  const query = useQuery({
    queryKey: ["content", "keyed", type.key, site, changeset],
    enabled: open && shown && !checking,
    queryFn: () => api.call("entries.find", { type: [type.key], site, sort: "title", limit: 100, ...(changeset ? { changeset } : {}) }),
  });
  return (
    <>
      <button type="button" className="nav-link also-fold" aria-expanded={open} aria-controls={id} onClick={() => setOpen(!open)} data-testid={`fold-${type.key}`}>
        <Icon name="menu" />
        <span>{label}</span>
        <Icon name="chevronRight" className="also-fold-mark" />
      </button>
      <div id={id} hidden={!open} className="also-items">
        {query.isError ? <ProblemNotice error={query.error} /> : null}
        {open && query.isPending ? <p className="side-panel-note">{t("common.loading")}</p> : null}
        <ul className="nav-list" data-testid={`keyed-${type.key}`}>
          {(query.data?.items ?? []).map((item) => (
            <li key={item.id}>
              <Link
                to="/entries/$id"
                params={{ id: item.id }}
                search={{ ...(type.localized && (item.locale ?? locale) ? { locale: item.locale ?? locale ?? "" } : {}), ...(changeset ? { changeset } : {}) }}
                className="nav-link"
                {...(item.id === openId ? { "aria-current": "page" as const } : {})}
              >
                <span>{item.title ?? t("entry.untitled")}</span>
              </Link>
            </li>
          ))}
          {mayRun(access.data, "entries.create") && mayChangeSomewhere(access.data, site, type.key) ? (
            <li>
              <button type="button" className="nav-link also-new" onClick={() => setCreating(true)}>
                <Icon name="plus" />
                <span>{t("content.index.newKeyed", { type: asNoun(label) })}</span>
              </button>
            </li>
          ) : null}
        </ul>
      </div>
      <NewEntryDialog isOpen={creating} onClose={() => setCreating(false)} onCreated={onPick} types={[type]} scope={{ model, site, changeset, locale }} heading={t("content.list.newOf", { type: asNoun(label) })} />
    </>
  );
}
