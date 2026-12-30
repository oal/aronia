// A form in the Forms section (docs/spec/13-admin.md#forms): its page, its inbox and spam folder, and its recipients.
// Which submissions a person may open, export or pass on comes from forms.list's `access`; the admin adds no rule of
// its own. Answers are strangers' text and are only ever shown as text.
import { useInfiniteQuery, useQuery, useQueryClient } from "@tanstack/react-query";
import { Link, Outlet, useNavigate } from "@tanstack/react-router";
import { useEffect, useMemo, useRef, useState, type ReactNode } from "react";
import { Dialog, Modal, ModalOverlay } from "react-aria-components";
import { isAroniaError } from "@aronia-cms/client";
import type { AuthoringResult } from "@aronia-cms/client/authoring";
import { showsForms, useAccess, useAdminClient, useApp, useSessionInfo, useSite } from "../../app.js";
import { useWidth } from "../../components/Charts.js";
import { Icon } from "../../components/icons.js";
import { Loading, ProblemNotice } from "../../components/Problem.js";
import { NotFound } from "../../components/Shell.js";
import { SiteMark } from "../../components/SiteMark.js";
import { Toast, type ToastMessage } from "../../components/Toast.js";
import { Badge, Button, EmptyState, Notice, PageHeader, RelativeTime, TextAreaField } from "../../components/ui.js";
import { useBreadcrumbs } from "../../components/frame.js";
import { useDocumentTitle, useI18n } from "../../i18n/i18n.js";
import { showOf, shortId, type FormRecipients, type InboxSearch, type InboxShow, type SubmissionSummary, type SubmissionView } from "../../model/forms.js";
import { actorName } from "../../model/review.js";
import { siteLabelOf } from "../../model/site.js";
import { DeleteSubmissionDialog } from "./DeleteSubmissionDialog.js";
import { FormCounts } from "./FormsList.js";
import { adjustFormCounts, changeSubmission, FORMS_KEY, isGoneEntry, isGoneSubmission, recipientsKey, submissionKey, submissionsKey, useFormItem, type Folder } from "./queries.js";
import { SubmissionDetail } from "./SubmissionDetail.js";

/** From this width a submission opens beside the list; below it, over the list. */
const BESIDE = 860;

/** Closes an inbox that the person's role doesn't let them read. */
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
        lede={siteName !== null ? t("forms.form.site", { site: siteName }) : undefined}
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
          {item.live ? <Badge tone="success">{t("forms.live")}</Badge> : <Badge>{t("forms.notLive")}</Badge>}
          {item.deleted ? <Badge tone="warning">{t("forms.deleted")}</Badge> : null}
        </div>
        <FormCounts item={item} />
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

function SubmissionsView({ formId, folder, show }: { formId: string; folder: Folder; show: InboxShow }) {
  const i18n = useI18n();
  const { t, dateTime, languageName, relative } = i18n;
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
  const [problem, setProblem] = useState<unknown>(null);
  const [toast, setToast] = useState<ToastMessage | null>(null);
  const [exporting, setExporting] = useState(false);
  const [busyId, setBusyId] = useState<string | null>(null);
  const [focusAfter, setFocusAfter] = useState<string | null>(null);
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

  useEffect(() => {
    if (focusAfter === null) return;
    const target = document.getElementById(focusAfter) ?? document.getElementById(headingId);
    target?.focus();
    setFocusAfter(null);
  }, [focusAfter, count, headingId]);

  const say = (text: string, action?: ToastMessage["action"]) => setToast({ id: ++messages.current, text, action });
  const neighbour = (id: string): string => {
    const at = items.findIndex((row) => row.id === id);
    const next = at < 0 ? undefined : (items[at + 1] ?? items[at - 1]);
    return next ? `forms-open-${next.id}` : headingId;
  };

  const markHandled = async (row: Pick<SubmissionSummary, "id" | "spam">, handled: boolean) => {
    const id = row.id;
    if (pending.current.has(id)) return;
    pending.current.add(id);
    setBusyId(id);
    setProblem(null);
    try {
      const result = await api.call("forms.setHandled", { form: formId, submissions: [id], handled });
      if (result.changed === 0) {
        say(t(handled ? "forms.alreadyHandled" : "forms.alreadyUnhandled"));
        void client.invalidateQueries({ queryKey: FORMS_KEY });
        void client.invalidateQueries({ queryKey: ["forms", formId, "submissions"] });
        void client.invalidateQueries({ queryKey: submissionKey(formId, id) });
        return;
      }
      // Spam has its own count, apart from the non-spam submissions and the unhandled ones.
      const unhandledBy = row.spam ? 0 : handled ? -1 : 1;
      // On a phone the detail is a modal, which makes the page behind it (the toast included) inert: when the row
      // leaves the list, close the detail so the undo is reachable.
      const leaves = folder === "inbox" && ((show === "unhandled" && handled) || (show === "handled" && !handled));
      const next = neighbour(id);
      if (handled) {
        const at = new Date().toISOString();
        const user = session?.user;
        const actor = user ? { kind: "user" as const, id: user.id, client: adminClient, name: user.name } : null;
        adjustFormCounts(client, formId, { unhandled: unhandledBy });
        changeSubmission(client, formId, id, { handled: true, handledBy: actor, handledAt: at });
        say(t("forms.handled"), { label: t("forms.undo"), run: () => void markHandled(row, false) });
      } else {
        adjustFormCounts(client, formId, { unhandled: unhandledBy });
        changeSubmission(client, formId, id, { handled: false, handledBy: null, handledAt: null });
        await client.invalidateQueries({ queryKey: ["forms", formId, "submissions"] });
        say(t("forms.unhandled"));
      }
      if (leaves && !beside && opened === id) {
        setOpened(null);
        setFocusAfter(next);
      }
    } catch (error) {
      if (isGoneSubmission(error)) {
        changeSubmission(client, formId, id, null);
        setOpened((now) => (now === id ? null : now));
        void client.invalidateQueries({ queryKey: FORMS_KEY });
        void client.invalidateQueries({ queryKey: ["forms", formId, "submissions"] });
        say(t("forms.goneSubmission"));
        setFocusAfter(headingId);
      } else {
        setProblem(error);
      }
    } finally {
      pending.current.delete(id);
      setBusyId(null);
    }
  };

  const notSpam = async (row: SubmissionSummary) => {
    const id = row.id;
    if (pending.current.has(id)) return;
    pending.current.add(id);
    setBusyId(id);
    setProblem(null);
    try {
      const result = await api.call("forms.setSpam", { form: formId, submissions: [id], spam: false });
      if (result.changed === 0) {
        say(t("forms.spamAlreadyMoved"));
        void client.invalidateQueries({ queryKey: FORMS_KEY });
        void client.invalidateQueries({ queryKey: ["forms", formId, "submissions"] });
        void client.invalidateQueries({ queryKey: submissionKey(formId, id) });
        return;
      }
      adjustFormCounts(client, formId, { spam: -1, submissions: 1, unhandled: row.handled ? 0 : 1 });
      changeSubmission(client, formId, id, { spam: false });
      if (opened === id) void client.invalidateQueries({ queryKey: submissionKey(formId, id) });
      void client.invalidateQueries({ queryKey: ["forms", formId, "submissions"], refetchType: "none" });
      say(t("forms.spamMoved"));
      const next = neighbour(id);
      setOpened((now) => (now === id ? null : now));
      setFocusAfter(next);
    } catch (error) {
      if (isGoneSubmission(error)) {
        changeSubmission(client, formId, id, null);
        setOpened((now) => (now === id ? null : now));
        void client.invalidateQueries({ queryKey: FORMS_KEY });
        void client.invalidateQueries({ queryKey: ["forms", formId, "submissions"] });
        say(t("forms.goneSubmission"));
        setFocusAfter(headingId);
      } else {
        setProblem(error);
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
      else setProblem(error);
    } finally {
      setExporting(false);
    }
  };

  const onDeleted = (id: string, result: AuthoringResult<"forms.deleteSubmissions">) => {
    const row = deleting ?? items.find((entry) => entry.id === id);
    if (result.changed > 0 && row) {
      if (row.spam) adjustFormCounts(client, formId, { spam: -1 });
      else adjustFormCounts(client, formId, { submissions: -1, unhandled: row.handled ? 0 : -1 });
    }
    const next = neighbour(id);
    changeSubmission(client, formId, id, null);
    setDeleting(null);
    setOpened((now) => (now === id ? null : now));
    say(t("forms.deletedToast"));
    setFocusAfter(next);
  };

  const onGone = (id: string) => {
    changeSubmission(client, formId, id, null);
    setDeleting(null);
    setOpened((now) => (now === id ? null : now));
    void client.invalidateQueries({ queryKey: FORMS_KEY });
    void client.invalidateQueries({ queryKey: ["forms", formId, "submissions"] });
    say(t("forms.deletedAlready"));
    setFocusAfter(headingId);
  };

  const rowGiven = (row: SubmissionSummary) => {
    if (folder === "spam") {
      return (
        <Button size="sm" onPress={() => void notSpam(row)} isDisabled={busyId === row.id} aria-label={t("forms.notSpamFor", { when: dateTime(row.receivedAt) })} data-testid={`not-spam-${row.id}`}>
          {t("forms.row.notSpam")}
        </Button>
      );
    }
    return row.handled ? (
      <Button size="sm" variant="quiet" onPress={() => void markHandled(row, false)} isDisabled={busyId === row.id} aria-label={t("forms.unhandleFor", { when: dateTime(row.receivedAt) })} data-testid={`unhandle-${row.id}`}>
        {t("forms.row.unhandle")}
      </Button>
    ) : (
      <Button size="sm" onPress={() => void markHandled(row, true)} isDisabled={busyId === row.id} aria-label={t("forms.handleFor", { when: dateTime(row.receivedAt) })} data-testid={`handle-${row.id}`}>
        {t("forms.row.handle")}
      </Button>
    );
  };

  const emptyTitle =
    folder === "spam"
      ? t("forms.empty.spam")
      : show === "handled"
        ? t("forms.empty.handled")
        : show === "all"
          ? t("forms.empty.all")
          : t("forms.empty.unhandled");

  const detail =
    opened === null ? null : (
      <SubmissionDetail
        formId={formId}
        submissionId={opened}
        onClose={() => {
          const back = `forms-open-${opened}`;
          setOpened(null);
          setFocusAfter(document.getElementById(back) ? back : headingId);
        }}
        onHandle={(view, handled) => void markHandled(view, handled)}
        onDelete={(view) => setDeleting(view)}
        onNotSpam={(view) => void notSpam(view)}
        busy={busyId === opened}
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
                {option === "unhandled" && item?.unhandled !== null && item?.unhandled !== undefined ? <span className="forms-filter-count"> {item.unhandled}</span> : null}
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
      {problem ? <ProblemNotice error={problem} /> : null}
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
              <div className="table-card">
                <table className="list forms-table" aria-labelledby={headingId} data-testid="forms-submission-table">
                  <thead>
                    <tr>
                      <th scope="col">{t("forms.col.received")}</th>
                      <th scope="col">{t("forms.col.language")}</th>
                      <th scope="col">{t("forms.col.state")}</th>
                      <th scope="col">{t("forms.col.deletes")}</th>
                      <th scope="col">
                        <span className="visually-hidden">{t("forms.col.actions")}</span>
                      </th>
                    </tr>
                  </thead>
                  <tbody>
                    {items.map((row) => (
                      <tr key={row.id} data-testid="submission-row" data-submission={row.id} data-handled={row.handled ? "true" : "false"}>
                        <th scope="row" data-label={t("forms.col.received")}>
                          <button
                            type="button"
                            id={`forms-open-${row.id}`}
                            className="cell-title forms-open"
                            onClick={() => setOpened(row.id)}
                            aria-label={t("forms.row.openFor", { when: dateTime(row.receivedAt) })}
                            data-testid={`open-${row.id}`}
                          >
                            {dateTime(row.receivedAt)}
                          </button>
                          <span className="cell-detail">
                            <RelativeTime value={row.receivedAt} /> · <code>#{shortId(row.id)}</code>
                          </span>
                        </th>
                        <td data-label={t("forms.col.language")}>{languageName(row.locale)}</td>
                        <td data-label={t("forms.col.state")}>
                          {row.spam ? <Badge tone="danger">{t("forms.state.spam")}</Badge> : null}{" "}
                          {row.handled ? <Badge tone="success">{t("forms.state.handled")}</Badge> : <Badge tone="warning">{t("forms.state.unhandled")}</Badge>}
                          {row.handled ? (
                            <span className="cell-detail" data-testid="row-handled-by">
                              {row.handledBy && row.handledAt
                                ? t("forms.handledBy", { name: actorName(row.handledBy, i18n), when: dateTime(row.handledAt) })
                                : row.handledAt
                                  ? t("forms.handledByUnknown", { when: dateTime(row.handledAt) })
                                  : null}
                            </span>
                          ) : null}
                        </td>
                        <td data-label={t("forms.col.deletes")}>
                          <span>{t("forms.deletesAt", { when: dateTime(row.deleteAt) })}</span>
                          <span className="cell-detail">{relative(row.deleteAt)}</span>
                        </td>
                        <td className="cell-actions">
                          <div className="forms-row-actions">
                            {rowGiven(row)}
                            <Button
                              size="sm"
                              variant="danger"
                              onPress={() => setDeleting(row)}
                              isDisabled={busyId === row.id}
                              aria-label={t("forms.deleteFor", { when: dateTime(row.receivedAt) })}
                              data-testid={`delete-${row.id}`}
                            >
                              {t("forms.row.delete")}
                            </Button>
                          </div>
                        </td>
                      </tr>
                    ))}
                  </tbody>
                </table>
              </div>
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
      <Toast message={toast} onClose={() => setToast(null)} />
    </div>
  );
}

export function FormRecipientsTab({ formId }: { formId: string }) {
  const i18n = useI18n();
  const { t } = i18n;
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
