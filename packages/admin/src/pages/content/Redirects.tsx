// A site's redirects (docs/spec/13-admin.md#redirects), in place of the plain list of the model's redirect type: those people
// made and those moved pages left (redirects.list), in the tab's layer, a page of 50 at a time. One search box looks in
// addresses and pages, and what reads as an address is looked up too (redirects.check), above the table. The search and
// filters are in the panel and in the URL, and the plain list's links work (`?status=draft`, `?mine=1`, `?deleted=1`). It holds no rule: what
// an address does, what may be made and what may be published are the core's answers.
import { keepPreviousData, useInfiniteQuery, useQuery } from "@tanstack/react-query";
import { Link, useNavigate } from "@tanstack/react-router";
import { useEffect, useRef, useState, type ReactNode } from "react";
import type { AuthoringInput } from "@aronia-cms/client/authoring";
import { mayRun, useAccessIn, useApp, useSite, useWorkingIn } from "../../app.js";
import { BarSlot, useBreadcrumbs } from "../../components/frame.js";
import { ListFiltersButton, ListPanel, NothingMatches, PanelChoice, PanelSearch } from "../../components/ListPanel.js";
import { Loading, ProblemNotice } from "../../components/Problem.js";
import { AddToChangesetButton, SharedOnlyChip, sharedOnly } from "../../components/sharedDraft.js";
import { Badge, Button, CheckboxField, EmptyState, EntryStatusBadge, Notice, PageHeader, SelectField } from "../../components/ui.js";
import { PublishEntryDialog, publishActionFor } from "../../editor/PublishEntry.js";
import { useReleasedToast } from "../../editor/publish/released.js";
import { Toast } from "../../components/Toast.js";
import { useDocumentTitle, useI18n } from "../../i18n/i18n.js";
import type { PlainKey } from "../../i18n/types.js";
import { type FormModel, type TypeDef } from "../../model/form.js";
import { checkAddress, readsAsAddress, type RedirectItem } from "../../model/redirects.js";
import { actorName } from "../../model/review.js";
import { mayCreate as mayCreateType, rightsFor } from "../../model/rights.js";
import { writtenPath } from "../statistics/RedirectDialog.js";
import { AddressTrace, useVerdict } from "./AddressTrace.js";
import { EntryActionDialog, type EntryAction } from "./EntryActions.js";
import { PresenceAvatars } from "../../components/PresenceAvatars.js";
import { NewInBar } from "./parts.js";
import { RedirectForm } from "./RedirectForm.js";
import { activeFilters, useCameFrom, useListCount, type ListSearch } from "./EntryList.js";

const PAGE = 50;

/** How many empty pages are read past on their own: a search among very many redirects can answer several before one matches. */
const EMPTY_PAGES = 20;

const SHOWS = {
  all: "redirects.show.all",
  manual: "redirects.show.manual",
  moved: "redirects.show.moved",
  draft: "content.filter.draft",
  published: "status.published",
  changed: "status.changed",
  scheduled: "content.filter.scheduled",
  deleted: "content.filter.deleted",
} as const satisfies { readonly [show: string]: PlainKey };
type Show = keyof typeof SHOWS;

/** redirects.list's input for the view. */
export function redirectsInput(site: string, changeset: string | null, search: ListSearch): AuthoringInput<"redirects.list"> {
  const status = search.deleted ? "deleted" : search.status;
  // A redirect a moved page left has neither a status nor an editor.
  const moved = search.origin === "moved" && !status && !search.mine;
  return {
    site,
    ...(search.q?.trim() ? { q: search.q.trim() } : {}),
    ...(moved ? { origin: "moved" as const } : search.origin === "manual" ? { origin: "manual" as const } : {}),
    ...(status ? { status } : {}),
    ...(search.mine ? { editedBy: "me" } : {}),
    ...(changeset ? { changeset } : {}),
  };
}

export function Redirects({ model, type, site, search }: { model: FormModel; type: TypeDef; site: string; search: ListSearch }) {
  const i18n = useI18n();
  const { t } = i18n;
  const { api } = useApp();
  const navigate = useNavigate();
  const { sites } = useSite();
  const { changeset, checking } = useWorkingIn();
  const access = useAccessIn(changeset);
  const count = useListCount();
  const cameFrom = useCameFrom();
  const label = t("redirects.title");
  useDocumentTitle(label);
  useBreadcrumbs([{ label: t("nav.content"), to: "/content" }, { label }]);
  const set = (next: ListSearch) => void navigate({ to: "/content/types/$type", params: { type: type.key }, search: next, replace: true });

  const here = sites.find((s) => s.id === site);
  // With a host per locale a path doesn't say its locale, so it is chosen; a full URL's host says it.
  const locales = here?.urlStrategy === "hostPerLocale" ? here.locales : [];
  const locale = locales.length > 0 ? (locales.find((l) => l === search.locale) ?? here?.defaultLocale ?? null) : null;
  const asked = search.q !== undefined && readsAsAddress(search.q) ? search.q.trim() : null;
  const input = redirectsInput(site, changeset, search);
  const query = useInfiniteQuery({
    queryKey: ["content", "redirects", input],
    enabled: !checking,
    queryFn: async ({ pageParam }) => {
      let page = await api.call("redirects.list", { ...input, limit: PAGE, ...(pageParam ? { cursor: pageParam } : {}) });
      for (let i = 0; page.items.length === 0 && page.next && i < EMPTY_PAGES; i++) page = await api.call("redirects.list", { ...input, limit: PAGE, cursor: page.next });
      return page;
    },
    initialPageParam: null as string | null,
    getNextPageParam: (page) => page.next ?? null,
    placeholderData: keepPreviousData,
  });
  const check = useQuery({
    queryKey: ["content", "address", site, changeset, locale, asked],
    enabled: !checking && asked !== null,
    queryFn: () => checkAddress(api, { address: asked!, site, ...(changeset ? { changeset } : {}) }, locale),
  });

  const verdict = useVerdict();

  const [adding, setAdding] = useState<{ from: string; locale: string | null } | null>(null);
  const [made, setMade] = useState<{ id: string; from: string; at: Languages; warnings: readonly string[] } | null>(null);
  const [acting, setActing] = useState<{ action: EntryAction; id: string; from: string } | null>(null);
  const [publishing, setPublishing] = useState<{ id: string; from: string; at: Languages } | null>(null);
  const toast = useReleasedToast();
  const newButton = useRef<HTMLButtonElement>(null);
  const mayCreate = mayRun(access.data, "entries.create") && mayCreateType(access.data, site, type);
  const publishes = (rights: RedirectItem["rights"]) => {
    const action = publishActionFor(access.data, { changeset, site, type: type.key, rights: rightsFor(access.data, site, type.key, rights) });
    // A changeset is published whole, from its own page.
    return action === "changeset" ? null : action;
  };
  const add = (from: string, at: string | null) => {
    setMade(null);
    setAdding({ from, locale: at });
  };
  const closeForm = () => setAdding(null);
  // Focus goes back to New redirect when the form closes, once the button takes it again.
  const wasAdding = useRef(false);
  useEffect(() => {
    if (wasAdding.current && adding === null) newButton.current?.focus();
    wasAdding.current = adding !== null;
  }, [adding]);
  const publishButton = (id: string, from: string, at: Languages, rights: RedirectItem["rights"]): ReactNode => {
    const action = publishes(rights);
    return action ? (
      <Button size="sm" onPress={() => setPublishing({ id, from, at })} aria-label={t(action === "entry" ? "redirects.publishNamed" : "redirects.reviewNamed", { from })}>
        {t(action === "entry" ? "redirects.publish" : "publish.request.open")}
      </Button>
    ) : null;
  };
  const open = (id: string, from: string, children: ReactNode, className: string) => (
    <Link to="/entries/$id" params={{ id }} search={changeset ? { changeset } : {}} className={className} {...(className === "cell-title" ? {} : { "aria-label": t("redirects.openNamed", { title: from }) })} data-came-from={className === "cell-title" && id === cameFrom.id ? "" : undefined} onClick={() => cameFrom.onOpen(id)}>
      {children}
    </Link>
  );

  const items = query.data?.pages.flatMap((p) => p.items) ?? [];
  const show: Show = search.deleted ? "deleted" : (search.status ?? search.origin ?? "all");
  const filtered = show !== "all" || search.mine === true || input.q !== undefined;
  const showing = (next: Show) => {
    const { origin: _origin, status: _status, deleted: _deleted, ...rest } = search;
    if (next === "moved") delete rest.mine;
    set({ ...rest, ...(next === "all" ? {} : next === "manual" || next === "moved" ? { origin: next } : next === "deleted" ? { deleted: true } : { status: next }) });
  };
  const clear = () => set(search.locale ? { locale: search.locale } : {});

  return (
    <div className="type-list redirects">
      <PageHeader title={label} lede={t(changeset ? "redirects.ledeChangeset" : "redirects.lede")} actions={<ListFiltersButton active={activeFilters({ ...search, locale: undefined })} />} />
      <BarSlot place="action">{mayCreate ? <NewInBar ref={newButton} label={t("redirects.new")} onPress={() => add("", locale)} isDisabled={adding !== null} /> : null}</BarSlot>
      <ListPanel
        name={label}
        active={activeFilters({ ...search, locale: undefined })}
        onClear={clear}
        count={query.isSuccess && !query.isPlaceholderData ? count(items.length, query.hasNextPage) : null}
      >
        <PanelSearch label={t("redirects.search")} value={search.q ?? ""} onChange={(q) => set({ ...search, q: q || undefined })} testId="redirect-search">
          {/* Said once it is known; the region is there before, or it isn't announced. */}
          <p className="panel-search-says" role="status" data-testid="address-verdict">
            {asked !== null && check.data ? `${asked}: ${verdict(check.data)}` : ""}
          </p>
        </PanelSearch>
        {locale !== null ? (
          <SelectField label={t("content.filter.locale")} value={locale} options={locales.map((l) => ({ id: l, label: i18n.languageName(l) }))} onChange={(l) => set({ ...search, locale: l })} />
        ) : null}
        <PanelChoice label={t("list.show")} value={show} options={(Object.keys(SHOWS) as Show[]).map((id) => ({ id, label: t(SHOWS[id]) }))} onChange={showing} />
        <CheckboxField isSelected={search.mine === true} isDisabled={show === "moved"} onChange={(on) => set({ ...search, mine: on ? true : undefined })}>
          {t("content.filter.mine")}
        </CheckboxField>
      </ListPanel>
      {asked === null ? null : check.isError ? (
        <ProblemNotice error={check.error} changeset={changeset} />
      ) : check.data ? (
        <AddressTrace
          check={check.data}
          changeset={changeset}
          onCreate={mayCreate && adding === null ? (step) => add(writtenPath(step.address), step.locale ?? locale) : undefined}
          actions={(redirect) =>
            redirect.entry ? (
              <>
                {open(redirect.entry.id, redirect.from ?? "", t("content.tree.open"), "redirect-open")}
                {publishButton(redirect.entry.id, redirect.from ?? "", languagesOf(redirect.entry), redirect.rights)}
              </>
            ) : null
          }
        />
      ) : (
        <Loading label={t("redirects.checking")} />
      )}
      {made ? (
        <Notice tone={made.warnings.length > 0 ? "warning" : "success"} role="status" testId="redirect-made" title={t("redirects.made", { from: made.from })}>
          <p>{t(changeset ? "redirects.madeChangeset" : "redirects.madeShared")}</p>
          {made.warnings.map((w, i) => (
            <p key={i}>{w}</p>
          ))}
          {/* The lookup above offers the same where it found this one waiting. */}
          {asked !== null && check.data?.steps.some((s) => s.waiting?.entry?.id === made.id) ? null : (
            <div className="redirect-actions">
              {publishButton(made.id, made.from, made.at, undefined)}
              {open(made.id, made.from, t("content.tree.open"), "redirect-open")}
            </div>
          )}
        </Notice>
      ) : null}
      <div className="table-card" aria-busy={query.isPlaceholderData}>
        {adding ? (
          <RedirectForm
            key={`${adding.locale ?? ""}|${adding.from}`}
            model={model}
            type={type}
            site={site}
            locales={locales}
            from={adding.from}
            locale={adding.locale}
            onCancel={closeForm}
            onCreated={(result, from) => {
              setMade({ id: result.entry.id, from, at: { locales: result.entry.sys.locales ?? [], locale: result.entry.locale }, warnings: (result.warnings ?? []).map((w) => w.message) });
              closeForm();
            }}
          />
        ) : null}
        {query.isPending ? (
          <Loading label={t("common.loading")} />
        ) : query.isError ? (
          <ProblemNotice error={query.error} />
        ) : items.length === 0 && filtered ? (
          <NothingMatches icon="swap" title={t("redirects.emptyFiltered")} onClear={clear} />
        ) : items.length === 0 ? (
          <EmptyState icon="swap" title={t("redirects.empty")} />
        ) : (
          <table className="list redirect-table" data-testid="redirect-list">
            <caption className="visually-hidden">{label}</caption>
            <thead>
              <tr>
                <th scope="col">{t("redirects.col.from")}</th>
                <th scope="col">{t("redirects.col.to")}</th>
                <th scope="col">{t("redirects.col.kind")}</th>
                <th scope="col">{t("content.col.status")}</th>
                <th scope="col">
                  <span className="visually-hidden">{t("content.col.actions")}</span>
                </th>
              </tr>
            </thead>
            <tbody>
              {items.map((item, i) => {
                const { entry } = item;
                const from = item.from ?? t("entry.untitled");
                const rights = rightsFor(access.data, site, type.key, item.rights);
                return (
                  <tr key={entry?.id ?? `${item.locale}|${item.from}|${i}`} data-deleted={entry?.deleted ? "" : undefined} data-origin={item.origin}>
                    <td data-label={t("redirects.col.from")}>
                      {entry && !entry.deleted ? open(entry.id, from, <code className="redirect-path">{from}</code>, "cell-title") : <code className="redirect-path">{from}</code>}
                      {locales.length > 0 && item.locale ? <span className="chip">{i18n.languageName(item.locale)}</span> : null}
                      {entry && sharedOnly(entry, changeset) ? <SharedOnlyChip /> : null}
                      <span className="cell-detail">
                        {entry?.lastEdit
                          ? t("redirects.edited", { name: actorName(entry.lastEdit.by, { t }), when: i18n.relative(entry.lastEdit.at) })
                          : item.movedAt && item.expiresAt
                            ? t("redirects.kept", { from: i18n.day(item.movedAt), until: i18n.day(item.expiresAt) })
                            : null}
                      </span>
                      {entry ? <PresenceAvatars entry={entry.id} leases={entry.leases} /> : null}
                    </td>
                    <td data-label={t("redirects.col.to")}>
                      <Destination item={item} />
                    </td>
                    <td data-label={t("redirects.col.kind")}>{item.status}</td>
                    <td data-label={t("content.col.status")}>
                      {!entry ? <Badge>{t("redirects.pageMoved")}</Badge> : entry.deleted ? <span className="chip">{t("content.list.deleted")}</span> : <EntryStatusBadge status={entry.status} />}
                      {entry?.scheduledAt ? <span className="cell-detail">{t("content.list.scheduled", { when: i18n.dateTime(entry.scheduledAt) })}</span> : null}
                    </td>
                    <td className="cell-actions">
                      {!entry ? null : entry.deleted ? (
                        mayRun(access.data, "entries.restore") ? (
                          <Button size="sm" icon="restore" onPress={() => setActing({ action: "restore", id: entry.id, from })}>
                            {t("content.action.restore")}
                          </Button>
                        ) : null
                      ) : (
                        <span className="redirect-actions">
                          {sharedOnly(entry, changeset) && changeset && mayRun(access.data, "changesets.addEntry") ? <AddToChangesetButton entry={entry.id} changeset={changeset} title={from} /> : null}
                          {entry.status === "published" ? null : publishButton(entry.id, from, languagesOf(entry), item.rights)}
                          {mayRun(access.data, "entries.delete") && rights.invariant.includes("content.delete") ? (
                            <Button size="sm" variant="quiet" icon="trash" aria-label={t("redirects.deleteNamed", { from })} onPress={() => setActing({ action: "delete", id: entry.id, from })} />
                          ) : null}
                        </span>
                      )}
                    </td>
                  </tr>
                );
              })}
            </tbody>
          </table>
        )}
      </div>
      {query.hasNextPage ? (
        <div className="load-more">
          <Button onPress={() => void query.fetchNextPage()} isPending={query.isFetchingNextPage}>
            {query.isFetchingNextPage ? t("common.loading") : t("content.more")}
          </Button>
        </div>
      ) : null}
      <EntryActionDialog
        action={acting?.action ?? null}
        entry={acting?.id ?? ""}
        title={acting?.from ?? ""}
        changeset={changeset}
        type={type.key}
        onClose={() => setActing(null)}
        onDone={() => {
          if (acting?.id === made?.id) setMade(null);
          void query.refetch();
          if (asked !== null) void check.refetch();
        }}
      />
      {publishing ? (
        <PublishEntryDialog
          isOpen
          onOpenChange={(isOpen) => (isOpen ? undefined : setPublishing(null))}
          target={{ entry: publishing.id }}
          model={model}
          type={type}
          title={publishing.from}
          site={site}
          locales={type.localized ? publishing.at.locales : []}
          language={type.localized ? publishing.at.locale : null}
          onReleased={(released) => {
            setMade(null);
            toast.say(released);
          }}
        />
      ) : null}
      <Toast message={toast.message} onClose={toast.close} />
    </div>
  );
}

/** The languages a redirect's entry has, and the one its row is in. */
interface Languages {
  locales: readonly string[];
  locale: string | null;
}
const languagesOf = ({ locales, locale }: NonNullable<RedirectItem["entry"]>): Languages => ({ locales, locale });

/** What a redirect leads to: the page's title and its address, or the address somebody wrote. */
function Destination({ item }: { item: RedirectItem }) {
  const { t } = useI18n();
  const { to } = item;
  if (to === null) return <span className="cell-detail">{t("redirects.to.gone")}</span>;
  if (to.live === null) {
    return (
      <>
        <code className="redirect-path">{to.url ?? "—"}</code>
        {to.url ? <span className="cell-detail">{t(to.url.startsWith("/") ? "redirects.to.here" : "redirects.to.elsewhere")}</span> : null}
      </>
    );
  }
  return (
    <>
      <span className="redirect-page-title">{to.title ?? t("entry.untitled")}</span>
      {to.url ? <code className="redirect-path redirect-path-dim">{to.url}</code> : null}
      {to.live ? null : <span className="cell-detail">{t("redirects.to.notLive")}</span>}
    </>
  );
}
