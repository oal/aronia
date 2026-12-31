// A form in the Forms section (docs/spec/13-admin.md#forms): its page, its inbox and spam folder, and its recipients.
// Which submissions a person may open, export or pass on comes from forms.list's `access`; the admin adds no rule of
// its own. Answers are strangers' text and are only ever shown as text.
import { useInfiniteQuery, useQuery, useQueryClient } from "@tanstack/react-query";
import { Link, Outlet, useNavigate } from "@tanstack/react-router";
import { useEffect, useLayoutEffect, useMemo, useRef, useState, type ReactNode } from "react";
import { Button as AriaButton, Dialog, Modal, ModalOverlay, Tooltip, TooltipTrigger } from "react-aria-components";
import { isAroniaError } from "@aronia-cms/client";
import type { AuthoringResult } from "@aronia-cms/client/authoring";
import { showsForms, useAccess, useAdminClient, useApp, useSessionInfo, useSite } from "../../app.js";
import { useWidth } from "../../components/Charts.js";
import { useBreadcrumbs } from "../../components/frame.js";
import { Icon, type IconName } from "../../components/icons.js";
import { Loading, ProblemNotice } from "../../components/Problem.js";
import { NotFound } from "../../components/Shell.js";
import { SiteMark } from "../../components/SiteMark.js";
import { Toast, type ToastMessage } from "../../components/Toast.js";
import { Badge, Button, EmptyState, Notice, PageHeader, TextAreaField } from "../../components/ui.js";
import { useDocumentTitle, useI18n } from "../../i18n/i18n.js";
import { deletesSoon, showOf, shortTime, summaryOfRow, type FormRecipients, type InboxSearch, type InboxShow, type SubmissionSummary, type SubmissionView } from "../../model/forms.js";
import { actorName } from "../../model/review.js";
import { siteLabelOf } from "../../model/site.js";
import { DeleteSubmissionDialog } from "./DeleteSubmissionDialog.js";
import { adjustFormCounts, changeSubmission, FORMS_KEY, isGoneEntry, isGoneSubmission, recipientsKey, submissionKey, submissionsKey, useFormItem, type Folder } from "./queries.js";
import { SubmissionDetail } from "./SubmissionDetail.js";

/** From this width a submission opens beside the list, at about equal width; below it, over the list. */
const BESIDE = 860;

/** Says once, at the top, why an inbox can't be read. */
export function ClosedInbox() {
  const { t } = useI18n();
  return (
    <Notice tone="info" title={t("forms.closed.title")} testId="forms-closed">
      <p>{t("forms.closed.text")}</p>
    </Notice>
  );
}

export function FormLayout({ formId, children }: { formId: string; children?: ReactNode }) {
  const { t, lang, number } = useI18n();
  const access = useAccess();
  const shown = showsForms(access.data);
  const { item, isPending, isError, error } = useFormItem(formId, shown);
  const { sites, ready } = useSite();
  const title = item?.title || t("entry.untitled");
  useDocumentTitle(item?.title || t("nav.forms"));
  useBreadcrumbs(item ? [{ label: t("nav.forms"), to: "/forms" }, { label: title }] : [{ label: t("nav.forms"), to: "/forms" }]);
  if (access.isPending) return <Loading label={t("common.loading")} />;
  if (!shown) return <NotFound />;
  if (isPending) return <Loading label={t("common.loading")} />;
  if (isError) {
    return (
      <div className="forms-form-page">
        <PageHeader title={t("nav.forms")} />
        <ProblemNotice error={error} />
      </div>
    );
  }
  if (item === null) return <NotFound />;
  const site = item.site !== null && ready ? sites.find((s) => s.id === item.site) : undefined;
  const siteName = item.site !== null && ready ? siteLabelOf(sites, item.site, lang) : null;
  const tabs: { to: "/forms/$form" | "/forms/$form/spam" | "/forms/$form/recipients"; label: string; count: number | null; testId: string }[] = [
    { to: "/forms/$form", label: t("forms.tab.inbox"), count: item.unhandled, testId: "forms-tab-inbox" },
    { to: "/forms/$form/spam", label: t("forms.tab.spam"), count: item.spam, testId: "forms-tab-spam" },
    ...(item.access === "whole" && !item.deleted ? [{ to: "/forms/$form/recipients" as const, label: t("forms.tab.recipients"), count: null, testId: "forms-tab-recipients" }] : []),
  ];
  return (
    <div className="forms-form-page">
      <PageHeader
        title={title}
        actions={
          item.deleted ? null : (
            <Link to="/entries/$id" params={{ id: item.id }} search={{}} className="button button-secondary button-sm" aria-label={t("forms.editFor", { title })} data-testid="forms-edit-form">
              <Icon name="pencil" />
              {t("forms.edit")}
            </Link>
          )
        }
      >
        <div className="forms-form-meta">
          {siteName !== null ? (
            <span className="forms-form-site">
              {site !== undefined ? <SiteMark site={site} label={siteName} size="chip" /> : null}
              {siteName}
            </span>
          ) : null}
          {item.deleted ? <Badge tone="warning">{t("forms.deleted")}</Badge> : item.live ? <Badge tone="success">{t("forms.live")}</Badge> : <Badge>{t("forms.notLive")}</Badge>}
        </div>
      </PageHeader>
      {item.deleted ? (
        <Notice tone="info" testId="form-deleted-note">
          <p>{t("forms.deletedNote")}</p>
        </Notice>
      ) : null}
      {item.access === "none" ? (
        <ClosedInbox />
      ) : (
        <>
          {item.access === "locales" ? (
            <Notice tone="info" testId="forms-locales-note">
              <p>{t("forms.localesLimited")}</p>
            </Notice>
          ) : null}
          <nav className="tabs" aria-label={t("forms.sections")}>
            {tabs.map((entry) => (
              <Link
                key={entry.to}
                to={entry.to}
                params={{ form: formId }}
                search={{}}
                className="tab"
                activeOptions={{ exact: true, includeSearch: false }}
                activeProps={{ "aria-current": "page" }}
                data-testid={entry.testId}
              >
                {entry.label}
                {entry.count === null ? null : (
                  <span className="forms-tab-count" data-testid={`${entry.testId}-count`}>
                    {number(entry.count)}
                  </span>
                )}
              </Link>
            ))}
          </nav>
          <div className="forms-page">{children ?? <Outlet />}</div>
        </>
      )}
    </div>
  );
}

export function FormInboxTab({ formId, search }: { formId: string; search: InboxSearch }) {
  return <SubmissionsView formId={formId} folder="inbox" show={showOf(search)} />;
}

export function FormSpamTab({ formId }: { formId: string }) {
  return <SubmissionsView formId={formId} folder="spam" show="all" />;
}

/** A file from the session's own call, saved under its name. */
function saveFile(blob: Blob, filename: string): void {
  const url = URL.createObjectURL(blob);
  const link = document.createElement("a");
  link.href = url;
  link.download = filename;
  link.rel = "noopener";
  document.body.appendChild(link);
  link.click();
  link.remove();
  setTimeout(() => URL.revokeObjectURL(url), 1000);
}

/** An icon-only row action with an accessible name and the same words as its tooltip. */
function RowAction({ icon, label, onPress, disabled, testId }: { icon: IconName; label: string; onPress: () => void; disabled: boolean; testId: string }) {
  return (
    <TooltipTrigger delay={400}>
      <AriaButton className="button button-quiet button-sm forms-row-action" aria-label={label} onPress={onPress} isDisabled={disabled} data-testid={testId}>
        <Icon name={icon} />
      </AriaButton>
      <Tooltip className="forms-tip" placement="top">
        {label}
      </Tooltip>
    </TooltipTrigger>
  );
}

function SubmissionsView({ formId, folder, show }: { formId: string; folder: Folder; show: InboxShow }) {
  const i18n = useI18n();
  const { t, languageName, relative } = i18n;
  const { api } = useApp();
  const navigate = useNavigate();
  const client = useQueryClient();
  const session = useSessionInfo();
  const adminClient = useAdminClient();
  const { item } = useFormItem(formId);
  const box = useRef<HTMLDivElement>(null);
  const width = useWidth(box);
  const beside = width !== null && width >= BESIDE;
  const allowed = item !== null && item.access !== "none";
  const [opened, setOpened] = useState<string | null>(null);
  const [deleting, setDeleting] = useState<SubmissionSummary | null>(null);
  const [problem, setProblem] = useState<{ error: unknown; submission: string | null } | null>(null);
  const [toast, setToast] = useState<ToastMessage | null>(null);
  const [exporting, setExporting] = useState(false);
  const [busyId, setBusyId] = useState<string | null>(null);
  const [focusAfter, setFocusAfter] = useState<string | null>(null);
  const [loadingNextFor, setLoadingNextFor] = useState<string | null>(null);
  const loadingNextRef = useRef(false);
  const nextRequest = useRef(0);
  const focusTimer = useRef<ReturnType<typeof setTimeout> | null>(null);
  const messages = useRef(0);
  const pending = useRef(new Set<string>());
  const headingId = `forms-${folder}-heading`;

  const query = useInfiniteQuery({
    queryKey: submissionsKey(formId, folder, show),
    enabled: allowed,
    queryFn: ({ pageParam }) =>
      api.call("forms.listSubmissions", {
        form: formId,
        spam: folder === "spam",
        ...(folder === "inbox" && show !== "all" ? { handled: show === "handled" } : {}),
        ...(pageParam ? { cursor: pageParam } : {}),
      }),
    initialPageParam: null as string | null,
    getNextPageParam: (page) => page.next,
    staleTime: 15_000,
  });
  const items = useMemo(() => query.data?.pages.flatMap((page) => page.items) ?? [], [query.data]);
  const count = items.length;
  const showLanguage = useMemo(() => new Set(items.map((row) => row.locale)).size > 1, [items]);
  const openedAt = opened === null ? -1 : items.findIndex((row) => row.id === opened);
  const previousId = openedAt > 0 ? (items[openedAt - 1]?.id ?? null) : null;
  const nextId = openedAt >= 0 ? (items[openedAt + 1]?.id ?? null) : null;
  const latest = useRef({ formId, folder, show, opened, items, hasNextPage: query.hasNextPage });
  latest.current = { formId, folder, show, opened, items, hasNextPage: query.hasNextPage };

  // A different form or filter closes what was open in the old one.
  useEffect(() => {
    setOpened(null);
    setDeleting(null);
    setProblem(null);
  }, [formId, folder, show]);

  useLayoutEffect(() => {
    if (focusAfter === null) return;
    const target = document.getElementById(focusAfter) ?? document.getElementById(headingId);
    if (focusTimer.current !== null) clearTimeout(focusTimer.current);
    setFocusAfter(null);
    // After any dialog that is closing has given focus back.
    focusTimer.current = setTimeout(() => {
      focusTimer.current = null;
      if (target?.isConnected) target.focus();
    }, 0);
  }, [focusAfter, count, headingId]);
  useEffect(
    () => () => {
      if (focusTimer.current !== null) clearTimeout(focusTimer.current);
    },
    [],
  );

  const say = (text: string, action?: ToastMessage["action"]) => setToast({ id: ++messages.current, text, action });
  const sameView = (started: { formId: string; folder: Folder; show: InboxShow }): boolean =>
    latest.current.formId === started.formId && latest.current.folder === started.folder && latest.current.show === started.show;
  const openSubmission = (id: string) => {
    setProblem(null);
    setOpened(id);
  };
  const nextLoaded = (id: string): string | null => {
    const at = latest.current.items.findIndex((row) => row.id === id);
    return at >= 0 ? (latest.current.items[at + 1]?.id ?? null) : null;
  };
  const neighbourFocus = (id: string): string => {
    const at = latest.current.items.findIndex((row) => row.id === id);
    const next = at < 0 ? undefined : (latest.current.items[at + 1] ?? latest.current.items[at - 1]);
    return next ? `forms-open-${next.id}` : headingId;
  };

  /** Reads the next page when there is one; returns the first of its submissions, or null. */
  const loadNextPage = async (afterId: string): Promise<string | null> => {
    const request = ++nextRequest.current;
    loadingNextRef.current = true;
    setLoadingNextFor(afterId);
    try {
      const result = await query.fetchNextPage();
      const lastPage = result.data?.pages[result.data.pages.length - 1];
      return lastPage?.items[0]?.id ?? null;
    } finally {
      if (nextRequest.current === request) {
        loadingNextRef.current = false;
        setLoadingNextFor((now) => (now === afterId ? null : now));
      }
    }
  };

  /** Next by a button, the arrow key, or after handling: reads more first when the list has more. */
  const goNext = async (): Promise<void> => {
    const id = latest.current.opened;
    if (id === null || loadingNextRef.current) return;
    const loaded = nextLoaded(id);
    if (loaded !== null) {
      openSubmission(loaded);
      return;
    }
    if (!latest.current.hasNextPage) return;
    const started = { formId: latest.current.formId, folder: latest.current.folder, show: latest.current.show };
    try {
      const nextPage = await loadNextPage(id);
      if (nextPage !== null && latest.current.opened === id && sameView(started)) openSubmission(nextPage);
    } catch (error) {
      if (latest.current.opened === id && sameView(started)) setProblem({ error, submission: id });
    }
  };

  const markHandled = async (row: Pick<SubmissionSummary, "id" | "spam">, handled: boolean, fromDetail: boolean) => {
    const id = row.id;
    if (pending.current.has(id)) return;
    pending.current.add(id);
    setBusyId(id);
    setProblem(null);
    const started = { formId, folder, show };
    try {
      const result = await api.call("forms.setHandled", { form: formId, submissions: [id], handled });
      if (result.changed === 0) {
        say(t(handled ? "forms.alreadyHandled" : "forms.alreadyUnhandled"));
        void client.invalidateQueries({ queryKey: FORMS_KEY });
        void client.invalidateQueries({ queryKey: ["forms", formId, "submissions"] });
        void client.invalidateQueries({ queryKey: submissionKey(formId, id) });
        return;
      }
      const same = sameView(started);
      const stillOpen = latest.current.opened === id;
      const loadedNext = nextLoaded(id);
      const hasNextPage = latest.current.hasNextPage;
      // Spam has its own count, apart from the non-spam submissions and the unhandled ones.
      const unhandledBy = row.spam ? 0 : handled ? -1 : 1;
      const leaves = folder === "inbox" && ((show === "unhandled" && handled) || (show === "handled" && !handled));
      if (handled) {
        const at = new Date().toISOString();
        const user = session?.user;
        const actor = user ? { kind: "user" as const, id: user.id, client: adminClient, name: user.name } : null;
        adjustFormCounts(client, formId, { unhandled: unhandledBy });
        changeSubmission(client, formId, id, { handled: true, handledBy: actor, handledAt: at });
        say(t("forms.handled"), { label: t("forms.undo"), run: () => void markHandled(row, false, false) });
      } else {
        adjustFormCounts(client, formId, { unhandled: unhandledBy });
        changeSubmission(client, formId, id, { handled: false, handledBy: null, handledAt: null });
        await client.invalidateQueries({ queryKey: ["forms", formId, "submissions"] });
        say(t("forms.unhandled"));
      }
      if (!leaves) return;
      if (fromDetail && same && stillOpen) {
        // Only the open submission moves on, and only while it is still the one open in the same form and filter.
        if (loadedNext !== null) {
          openSubmission(loadedNext);
        } else if (hasNextPage) {
          try {
            const nextPage = await loadNextPage(id);
            if (nextPage !== null && latest.current.opened === id && sameView(started)) openSubmission(nextPage);
            else if (nextPage === null && latest.current.opened === id && sameView(started)) {
              setOpened(null);
              setFocusAfter(headingId);
            }
          } catch (error) {
            if (latest.current.opened === id && sameView(started)) setProblem({ error, submission: id });
          }
        } else {
          setOpened(null);
          setFocusAfter(headingId);
        }
      } else if (!fromDetail && same) {
        // The tick only handles its row; focus stays in the list.
        setFocusAfter(neighbourFocus(id));
      }
    } catch (error) {
      if (isGoneSubmission(error)) {
        changeSubmission(client, formId, id, null);
        void client.invalidateQueries({ queryKey: FORMS_KEY });
        void client.invalidateQueries({ queryKey: ["forms", formId, "submissions"] });
        say(t("forms.goneSubmission"));
        if (latest.current.opened === id && sameView(started)) {
          setOpened(null);
          setFocusAfter(headingId);
        }
      } else {
        setProblem({ error, submission: id });
      }
    } finally {
      pending.current.delete(id);
      setBusyId(null);
    }
  };

  const notSpam = async (row: Pick<SubmissionSummary, "id" | "handled">, fromDetail: boolean) => {
    const id = row.id;
    if (pending.current.has(id)) return;
    pending.current.add(id);
    setBusyId(id);
    setProblem(null);
    const started = { formId, folder, show };
    try {
      const result = await api.call("forms.setSpam", { form: formId, submissions: [id], spam: false });
      if (result.changed === 0) {
        say(t("forms.spamAlreadyMoved"));
        void client.invalidateQueries({ queryKey: FORMS_KEY });
        void client.invalidateQueries({ queryKey: ["forms", formId, "submissions"] });
        void client.invalidateQueries({ queryKey: submissionKey(formId, id) });
        return;
      }
      const same = sameView(started);
      const stillOpen = latest.current.opened === id;
      const focus = neighbourFocus(id);
      adjustFormCounts(client, formId, { spam: -1, submissions: 1, unhandled: row.handled ? 0 : 1 });
      changeSubmission(client, formId, id, { spam: false });
      void client.invalidateQueries({ queryKey: ["forms", formId, "submissions"], refetchType: "none" });
      say(t("forms.spamMoved"));
      if (!same) return;
      if (fromDetail && stillOpen) {
        setOpened(null);
        setFocusAfter(focus);
      } else if (!fromDetail) {
        setFocusAfter(focus);
      }
    } catch (error) {
      if (isGoneSubmission(error)) {
        changeSubmission(client, formId, id, null);
        void client.invalidateQueries({ queryKey: FORMS_KEY });
        void client.invalidateQueries({ queryKey: ["forms", formId, "submissions"] });
        say(t("forms.goneSubmission"));
        if (latest.current.opened === id && sameView(started)) {
          setOpened(null);
          setFocusAfter(headingId);
        }
      } else {
        setProblem({ error, submission: id });
      }
    } finally {
      pending.current.delete(id);
      setBusyId(null);
    }
  };

  const exportCsv = async () => {
    setExporting(true);
    setProblem(null);
    try {
      const blob = await api.call("forms.exportSubmissions", { form: formId, spam: folder === "spam" });
      saveFile(blob, `form-${formId}.csv`);
      say(t("forms.exported"));
    } catch (error) {
      if (isGoneEntry(error)) say(t("forms.exportGone"));
      else setProblem({ error, submission: null });
    } finally {
      setExporting(false);
    }
  };

  const onDeleted = (id: string, result: AuthoringResult<"forms.deleteSubmissions">) => {
    const row = deleting ?? latest.current.items.find((entry) => entry.id === id);
    const same = latest.current.formId === formId && latest.current.folder === folder && latest.current.show === show;
    const stillOpen = latest.current.opened === id;
    if (result.changed > 0 && row) {
      if (row.spam) adjustFormCounts(client, formId, { spam: -1 });
      else adjustFormCounts(client, formId, { submissions: -1, unhandled: row.handled ? 0 : -1 });
    }
    const focus = stillOpen ? neighbourFocus(id) : null;
    changeSubmission(client, formId, id, null);
    setDeleting(null);
    say(result.changed === 0 ? t("forms.deletedAlready") : t("forms.deletedToast"));
    if (same && stillOpen) {
      setOpened(null);
      setFocusAfter(focus ?? headingId);
    }
  };

  const onGone = (id: string) => {
    const same = latest.current.formId === formId && latest.current.folder === folder && latest.current.show === show;
    const stillOpen = latest.current.opened === id;
    changeSubmission(client, formId, id, null);
    setDeleting(null);
    void client.invalidateQueries({ queryKey: FORMS_KEY });
    void client.invalidateQueries({ queryKey: ["forms", formId, "submissions"] });
    say(t("forms.deletedAlready"));
    if (same && stillOpen) {
      setOpened(null);
      setFocusAfter(headingId);
    }
  };

  const emptyTitle =
    folder === "spam"
      ? t("forms.empty.spam")
      : show === "handled"
        ? t("forms.empty.handled")
        : show === "all"
          ? t("forms.empty.all")
          : t("forms.empty.unhandled");

  const listProblem = problem !== null && (opened === null || problem.submission !== opened) ? problem.error : null;
  const detailProblem = opened !== null && problem !== null && problem.submission === opened ? problem.error : null;

  const detail =
    opened === null ? null : (
      <SubmissionDetail
        formId={formId}
        submissionId={opened}
        prev={previousId}
        next={nextId}
        hasMoreNext={nextId === null && query.hasNextPage}
        loadingNext={loadingNextFor === opened}
        onOpen={openSubmission}
        onNext={() => void goNext()}
        onClose={() => {
          const back = `forms-open-${opened}`;
          setOpened(null);
          setProblem(null);
          setFocusAfter(document.getElementById(back) ? back : headingId);
        }}
        onHandle={(view, handled) => void markHandled(view, handled, true)}
        onDelete={(view) => setDeleting(view)}
        onNotSpam={(view) => void notSpam(view, true)}
        busy={busyId === opened}
        problem={detailProblem}
      />
    );

  return (
    <div ref={box} className="forms-view">
      <div className="forms-toolbar">
        {folder === "inbox" ? (
          <div className="forms-filters" role="group" aria-label={t("forms.filter.label")}>
            {(["unhandled", "handled", "all"] as const).map((option) => (
              <button
                key={option}
                type="button"
                className="forms-filter"
                aria-pressed={show === option}
                onClick={() =>
                  void navigate({
                    to: "/forms/$form",
                    params: { form: formId },
                    search: option === "unhandled" ? {} : { show: option },
                  })
                }
                data-testid={`forms-filter-${option}`}
              >
                {t(`forms.filter.${option}`)}
              </button>
            ))}
          </div>
        ) : (
          <span />
        )}
        {item?.access === "whole" ? (
          <Button size="sm" onPress={() => void exportCsv()} isDisabled={exporting} data-testid="forms-export">
            {exporting ? t("forms.exporting") : t("forms.export")}
          </Button>
        ) : null}
      </div>
      <h2 id={headingId} tabIndex={-1} className="section-title forms-list-heading">
        {folder === "spam" ? t("forms.tab.spam") : t("forms.inbox.heading")}
      </h2>
      {listProblem ? <ProblemNotice error={listProblem} /> : null}
      {query.isPending ? (
        <Loading label={t("common.loading")} />
      ) : query.isError ? (
        <ProblemNotice error={query.error} />
      ) : (
        <div className={beside && opened !== null ? "forms-submissions forms-submissions-beside" : "forms-submissions"} aria-busy={query.isPlaceholderData}>
          <div>
            {items.length === 0 ? (
              <div className="card">
                <EmptyState icon="inbox" title={emptyTitle} />
              </div>
            ) : (
              <ul className="history-list forms-inbox-list" aria-labelledby={headingId} data-testid="forms-submission-list">
                {items.map((row) => {
                  const { first, rest } = summaryOfRow(row);
                  const unhandled = folder === "inbox" && !row.handled;
                  const parts: ReactNode[] = [];
                  const push = (node: ReactNode) => {
                    if (parts.length > 0) parts.push(<span key={`sep-${parts.length}`} className="forms-row-sep" aria-hidden="true"> · </span>);
                    parts.push(node);
                  };
                  if (row.handled) {
                    push(
                      <span key="handled" className="forms-row-handled" data-testid="row-handled-by">
                        {row.handledBy ? t("forms.handledByShort", { name: actorName(row.handledBy, i18n) }) : t("forms.state.handled")}
                      </span>,
                    );
                  }
                  if (rest) push(<span key="rest" className="forms-row-rest">{rest}</span>);
                  if (showLanguage) push(<span key="language" className="forms-row-lang">{languageName(row.locale)}</span>);
                  if (deletesSoon(row.deleteAt)) push(<span key="deletes" className="forms-row-deletes">{t("forms.deletesAt", { when: relative(row.deleteAt) })}</span>);
                  return (
                    <li key={row.id} className="history-item forms-row" data-testid="submission-row" data-submission={row.id} data-handled={row.handled ? "true" : "false"}>
                      <button type="button" id={`forms-open-${row.id}`} className="history-pick forms-row-open" onClick={() => openSubmission(row.id)} data-testid={`open-${row.id}`}>
                        <span className="forms-row-main">
                          <span className="forms-row-head">
                            {unhandled ? <span className="forms-row-dot" aria-hidden="true" /> : null}
                            <span className={unhandled ? "forms-row-first forms-row-first-unhandled" : "forms-row-first"} data-testid="row-first">
                              {first || t("forms.noText")}
                            </span>
                            <span className="forms-row-time" data-testid="row-time">
                              {shortTime(row.receivedAt, i18n)}
                            </span>
                          </span>
                          {parts.length > 0 ? <span className="forms-row-second" data-testid="row-second">{parts}</span> : null}
                        </span>
                      </button>
                      {folder === "spam" ? (
                        <RowAction icon="restore" label={t("forms.row.notSpam")} onPress={() => void notSpam(row, false)} disabled={busyId === row.id} testId={`not-spam-${row.id}`} />
                      ) : unhandled ? (
                        <RowAction icon="check" label={t("forms.row.handle")} onPress={() => void markHandled(row, true, false)} disabled={busyId === row.id} testId={`handle-${row.id}`} />
                      ) : null}
                    </li>
                  );
                })}
              </ul>
            )}
            {query.hasNextPage ? (
              <div className="load-more">
                <Button onPress={() => void query.fetchNextPage()} isDisabled={query.isFetchingNextPage} data-testid="forms-more">
                  {query.isFetchingNextPage ? t("common.loading") : t("forms.more")}
                </Button>
              </div>
            ) : null}
          </div>
          {beside ? detail : null}
        </div>
      )}
      {!beside && opened !== null && width !== null ? (
        <ModalOverlay className="modal-overlay drawer-overlay" isOpen onOpenChange={(open) => (open ? undefined : setOpened(null))} isDismissable>
          <Modal className="drawer forms-drawer">
            <Dialog className="forms-drawer-dialog" aria-labelledby="forms-submission-title">
              {detail}
              <Toast message={!beside && opened !== null ? toast : null} onClose={() => setToast(null)} />
            </Dialog>
          </Modal>
        </ModalOverlay>
      ) : null}
      <DeleteSubmissionDialog
        formId={formId}
        submission={deleting?.id ?? null}
        onClose={() => setDeleting(null)}
        onDeleted={onDeleted}
        onGone={onGone}
      />
      <Toast message={beside || opened === null ? toast : null} onClose={() => setToast(null)} />
    </div>
  );
}

export function FormRecipientsTab({ formId }: { formId: string }) {
  const { t } = useI18n();
  const { api } = useApp();
  const client = useQueryClient();
  const { item } = useFormItem(formId);
  const allowed = item?.access === "whole" && !item.deleted;
  const query = useQuery({
    queryKey: recipientsKey(formId),
    enabled: allowed,
    queryFn: () => api.call("forms.getRecipients", { form: formId }),
    retry: false,
  });
  const [text, setText] = useState<string | null>(null);
  const [problem, setProblem] = useState<unknown>(null);
  const [saving, setSaving] = useState(false);
  const [toast, setToast] = useState<ToastMessage | null>(null);
  const messages = useRef(0);
  useEffect(() => {
    if (query.data && text === null) setText(query.data.recipients.join("\n"));
  }, [query.data, text]);
  if (item !== null && item.access !== "whole") {
    return (
      <Notice tone="info" title={t("forms.wholeOnly.title")} testId="forms-recipients-closed">
        <p>{t("forms.wholeOnly.text")}</p>
      </Notice>
    );
  }
  if (item?.deleted === true) {
    return (
      <Notice tone="info" testId="forms-recipients-deleted">
        <p>{t("forms.recipients.gone")}</p>
      </Notice>
    );
  }
  const save = async () => {
    if (text === null) return;
    const recipients = text
      .split(/\r?\n/)
      .map((line) => line.trim())
      .filter((line) => line.length > 0);
    setSaving(true);
    setProblem(null);
    try {
      const result = await api.call("forms.setRecipients", { form: formId, recipients });
      const now = client.getQueryData<FormRecipients>(recipientsKey(formId));
      client.setQueryData<FormRecipients>(recipientsKey(formId), { form: formId, site: now?.site ?? item?.site ?? null, recipients });
      setText(recipients.join("\n"));
      setToast({ id: ++messages.current, text: t("forms.recipients.saved", { count: result.count }) });
    } catch (error) {
      if (isGoneEntry(error)) setToast({ id: ++messages.current, text: t("forms.recipients.gone") });
      else setProblem(error);
    } finally {
      setSaving(false);
    }
  };
  const fieldErrors = isAroniaError(problem) ? problem.fieldErrors : [];
  const nobody = text !== null && text.trim().length === 0;
  return (
    <section className="forms-recipients" aria-labelledby="forms-recipients-title" data-testid="forms-recipients">
      <h2 id="forms-recipients-title" className="section-title">
        {t("forms.tab.recipients")}
      </h2>
      <p className="section-text">{t("forms.recipients.text")}</p>
      {query.isPending && allowed ? (
        <Loading label={t("common.loading")} />
      ) : query.isError ? (
        <ProblemNotice error={query.error} />
      ) : (
        <div className="forms-recipients-form">
          {nobody ? (
            <Notice tone="info" testId="forms-recipients-empty">
              <p>{t("forms.recipients.nobody")}</p>
            </Notice>
          ) : null}
          <TextAreaField
            label={t("forms.recipients.label")}
            value={text ?? ""}
            onChange={setText}
            description={t("forms.recipients.help")}
            rows={6}
          />
          {problem ? (
            <ProblemNotice error={problem}>
              {fieldErrors.length > 0 ? (
                <ul className="forms-field-errors">
                  {fieldErrors.map((error, index) => (
                    <li key={index}>{error.message}</li>
                  ))}
                </ul>
              ) : null}
            </ProblemNotice>
          ) : null}
          <div className="forms-recipients-actions">
            <Button variant="primary" onPress={() => void save()} isPending={saving} isDisabled={saving || text === null} data-testid="forms-recipients-save">
              {t("forms.recipients.save")}
            </Button>
          </div>
        </div>
      )}
      <Toast message={toast} onClose={() => setToast(null)} />
    </section>
  );
}
