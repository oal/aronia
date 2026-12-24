// A site's redirects (docs/spec/13-admin.md#redirects), in place of the plain list of the model's redirect type: those people
// made and those moved pages left (redirects.list), in the tab's layer, a page of 50 at a time. One search box looks in
// addresses and pages, and what reads as an address is looked up too (redirects.check), above the table. The search and
// filters are in the URL, and the plain list's links work (`?status=draft`, `?mine=1`, `?deleted=1`). It holds no rule: what
// an address does, what may be made and what may be published are the core's answers.
import { keepPreviousData, useInfiniteQuery, useQuery } from "@tanstack/react-query";
import { Link, useNavigate } from "@tanstack/react-router";
import { useEffect, useId, useRef, useState, type ReactNode } from "react";
import type { AuthoringInput } from "@aronia-cms/client/authoring";
import { mayRun, useAccess, useApp, useSite, useWorkingIn } from "../../app.js";
import { useBreadcrumbs } from "../../components/frame.js";
import { Icon } from "../../components/icons.js";
import { Loading, ProblemNotice } from "../../components/Problem.js";
import { AddToChangesetButton, SharedOnlyChip, sharedOnly } from "../../components/sharedDraft.js";
import { Badge, Button, CheckboxField, EmptyState, EntryStatusBadge, Notice, PageHeader, SelectField } from "../../components/ui.js";
import { PublishEntryDialog, publishActionFor } from "../../editor/PublishEntry.js";
import { useDocumentTitle, useI18n } from "../../i18n/i18n.js";
import type { PlainKey } from "../../i18n/types.js";
import { type FormModel, type TypeDef } from "../../model/form.js";
import { checkAddress, readsAsAddress, type RedirectItem } from "../../model/redirects.js";
import { actorName } from "../../model/review.js";
import { mayChangeSomewhere, rightsFor } from "../../model/rights.js";
import { writtenPath } from "../statistics/RedirectDialog.js";
import { AddressTrace, useVerdict } from "./AddressTrace.js";
import { EntryActionDialog, type EntryAction } from "./EntryActions.js";
import { LeaseAvatars } from "./parts.js";
import { RedirectForm } from "./RedirectForm.js";
import type { TypeListSearch } from "./TypeList.js";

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
export function redirectsInput(site: string, changeset: string | null, search: TypeListSearch): AuthoringInput<"redirects.list"> {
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

export function Redirects({ model, type, site, search }: { model: FormModel; type: TypeDef; site: string; search: TypeListSearch }) {
  const i18n = useI18n();
  const { t } = i18n;
  const { api } = useApp();
  const access = useAccess();
  const navigate = useNavigate();
  const { sites } = useSite();
  const { changeset, checking } = useWorkingIn();
  const searchId = useId();
  const label = t("redirects.title");
  useDocumentTitle(label);
  useBreadcrumbs([{ label: t("nav.content"), to: "/content" }, { label }]);
  const set = (next: TypeListSearch) => void navigate({ to: "/content/types/$type", params: { type: type.key }, search: next, replace: true });

  // What is typed goes to the URL once the typing pauses; the URL changed otherwise (Back, a link) is what the box shows.
  const [text, setText] = useState(search.q ?? "");
  const sent = useRef(search.q ?? "");
  useEffect(() => {
    if ((search.q ?? "") === sent.current) return;
    sent.current = search.q ?? "";
    setText(search.q ?? "");
  }, [search.q]);
  useEffect(() => {
    if (text.trim() === sent.current.trim()) return;
    const timer = setTimeout(() => {
      sent.current = text.trim();
      set({ ...search, q: text.trim() || undefined });
    }, 250);
    return () => clearTimeout(timer);
  });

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
  const [made, setMade] = useState<{ id: string; from: string; warnings: readonly string[] } | null>(null);
  const [acting, setActing] = useState<{ action: EntryAction; id: string; from: string } | null>(null);
  const [publishing, setPublishing] = useState<{ id: string; from: string } | null>(null);
  const [requested, setRequested] = useState<{ id: string; title: string } | null>(null);
  const newButton = useRef<HTMLButtonElement>(null);
  const mayCreate = mayRun(access.data, "entries.create") && mayChangeSomewhere(access.data, site, type.key);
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
  const publishButton = (id: string, from: string, rights: RedirectItem["rights"]): ReactNode => {
    const action = publishes(rights);
    return action ? (
      <Button size="sm" onPress={() => setPublishing({ id, from })} aria-label={t(action === "entry" ? "redirects.publishNamed" : "redirects.reviewNamed", { from })}>
        {t(action === "entry" ? "redirects.publish" : "changeset.requestReview")}
      </Button>
    ) : null;
  };
  const open = (id: string, from: string, children: ReactNode, className: string) => (
    <Link to="/entries/$id" params={{ id }} search={changeset ? { changeset } : {}} className={className} {...(className === "cell-title" ? {} : { "aria-label": t("redirects.openNamed", { title: from }) })}>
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

  return (
    <div className="type-list redirects">
      <PageHeader
        title={label}
        lede={t(changeset ? "redirects.ledeChangeset" : "redirects.lede")}
        actions={
          mayCreate ? (
            <Button ref={newButton} variant="primary" icon="plus" onPress={() => add("", locale)} isDisabled={adding !== null}>
              {t("redirects.new")}
            </Button>
          ) : null
        }
      />
      <div className="redirect-toolbar" role="group" aria-label={t("changesets.filters")}>
        <div className="field redirect-search">
          <label className="visually-hidden" htmlFor={searchId}>
            {t("redirects.search")}
          </label>
          <span className="search-input">
            <Icon name="search" />
            <input id={searchId} className="input" type="search" value={text} placeholder={t("redirects.search")} spellCheck={false} autoComplete="off" onChange={(e) => setText(e.target.value)} data-testid="redirect-search" />
          </span>
        </div>
        {locale !== null ? (
          <SelectField label={t("content.filter.locale")} hideLabel value={locale} options={locales.map((l) => ({ id: l, label: i18n.languageName(l) }))} onChange={(l) => set({ ...search, locale: l })} />
        ) : null}
        <SelectField label={t("redirects.show")} hideLabel value={show} options={(Object.keys(SHOWS) as Show[]).map((id) => ({ id, label: t(SHOWS[id]) }))} onChange={showing} />
        <CheckboxField isSelected={search.mine === true} isDisabled={show === "moved"} onChange={(on) => set({ ...search, mine: on ? true : undefined })}>
          {t("content.filter.mine")}
        </CheckboxField>
      </div>
      {/* Said once it is known; the region is there before, or it isn't announced. */}
      <p className="visually-hidden" role="status" data-testid="address-verdict">
        {asked !== null && check.data ? `${asked}: ${verdict(check.data)}` : ""}
      </p>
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
                {publishButton(redirect.entry.id, redirect.from ?? "", redirect.rights)}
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
              {publishButton(made.id, made.from, undefined)}
              {open(made.id, made.from, t("content.tree.open"), "redirect-open")}
            </div>
          )}
        </Notice>
      ) : null}
      {requested ? (
        <Notice tone="info" role="status">
          <p>
            {i18n.rich("publish.request.madeMoved", {
              changeset: (
                <Link to="/changesets/$id" params={{ id: requested.id }} search={{}}>
                  {requested.title}
                </Link>
              ),
            })}
          </p>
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
              setMade({ id: result.entry.id, from, warnings: (result.warnings ?? []).map((w) => w.message) });
              closeForm();
            }}
          />
        ) : null}
        {query.isPending ? (
          <Loading label={t("common.loading")} />
        ) : query.isError ? (
          <ProblemNotice error={query.error} />
        ) : items.length === 0 ? (
          <EmptyState icon="swap" title={t(filtered ? "redirects.emptyFiltered" : "redirects.empty")} />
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
                      {entry ? <LeaseAvatars leases={entry.leases} /> : null}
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
                          {entry.status === "published" ? null : publishButton(entry.id, from, item.rights)}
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
          <Button onPress={() => void query.fetchNextPage()} isDisabled={query.isFetchingNextPage}>
            {query.isFetchingNextPage ? t("common.loading") : t("content.more")}
          </Button>
        </div>
      ) : null}
      <EntryActionDialog
        action={acting?.action ?? null}
        entry={acting?.id ?? ""}
        title={acting?.from ?? ""}
        changeset={changeset}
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
          onPublished={() => setMade(null)}
          onMoved={(to) => {
            setMade(null);
            setRequested(to);
          }}
        />
      ) : null}
    </div>
  );
}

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
