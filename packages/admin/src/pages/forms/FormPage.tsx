// A form in the Forms section (docs/spec/13-admin.md#forms): its page, its inbox and spam folder, and its recipients.
// Which submissions a person may open, export or pass on comes from forms.list's `access`; the admin adds no rule of
// its own. Answers are strangers' text and are only ever shown as text.
import { isCancelledError, useInfiniteQuery, useQuery, useQueryClient } from "@tanstack/react-query";
import { Link, Outlet, useBlocker, useNavigate } from "@tanstack/react-router";
import { useEffect, useMemo, useRef, useState, type ReactNode } from "react";
import { Dialog, Heading, Modal, ModalOverlay, Tooltip, TooltipTrigger } from "react-aria-components";
import { isAroniaError } from "@aronia-cms/client";
import type { AuthoringResult } from "@aronia-cms/client/authoring";
import { showsForms, useAccess, useAdminClient, useApp, useSessionInfo, useSite } from "../../app.js";
import { useWidth } from "../../components/Charts.js";
import { confirmed } from "../../confirmation.js";
import { Icon, type IconName } from "../../components/icons.js";
import { Loading, ProblemNotice } from "../../components/Problem.js";
import { NotFound } from "../../components/Shell.js";
import { SiteMark } from "../../components/SiteMark.js";
import { Toast, type ToastMessage } from "../../components/Toast.js";
import { DocumentPage, DocumentPart, EmptyDocument } from "../../components/DocumentPage.js";
import { Badge, Button, Notice, TextAreaField } from "../../components/ui.js";
import { useI18n } from "../../i18n/i18n.js";
import { deletesSoon, neighbourOf, recipientLines, showOf, shortTime, summaryOfRow, type FormItem, type FormRecipients, type InboxSearch, type InboxShow, type SubmissionSummary, type SubmissionView } from "../../model/forms.js";
import { actorName } from "../../model/review.js";
import { siteLabelOf } from "../../model/site.js";
import { slugify } from "../../model/slug.js";
import { DeleteSubmissionDialog } from "./DeleteSubmissionDialog.js";
import { adjustFormCounts, changeSubmission, FORMS_KEY, isGoneEntry, isGoneSubmission, recipientsKey, submissionKey, submissionsKey, useFormItem, useFormsList, writeForm, type Folder } from "./queries.js";
import { SubmissionDetail } from "./SubmissionDetail.js";

/** From this width a submission opens beside the list, at about equal width; below it, over the list. */
const BESIDE = 860;
/** How often the lists and counts are read again while the page is visible. */
const REFRESH_MS = 60_000;

/** Says once, at the top, why an inbox can't be read, with the number of submissions it speaks of. */
export function ClosedInbox({ item = null }: { item?: FormItem | null }) {
  const { t } = useI18n();
  const counts = item !== null && item.submissions !== null;
  return (
    <Notice tone="info" title={t("forms.closed.title")} testId="forms-closed">
      {counts ? (
        <p className="forms-closed-count" data-testid="forms-closed-count">
          {t("forms.submissionsWord", { count: item.submissions ?? 0 })}
          {item.spam !== null && item.spam > 0 ? ` · ${t("forms.spamWord", { count: item.spam })}` : ""}
        </p>
      ) : null}
      <p>{t("forms.closed.text")}</p>
    </Notice>
  );
}

export function FormLayout({ formId, children }: { formId: string; children?: ReactNode }) {
  const { t, lang, number } = useI18n();
  const access = useAccess();
  const shown = showsForms(access.data);
  const { item, data, isPending, isError, error } = useFormItem(formId, shown);
  const { sites, ready } = useSite();
  const title = item?.title || t("entry.untitled");
  if (access.isPending) return <Loading label={t("common.loading")} />;
  if (!shown) return <NotFound />;
  if (isPending && data === undefined) return <Loading label={t("common.loading")} />;
  if (item === null) {
    if (isError) {
      return (
        <DocumentPage title={t("nav.forms")}>
          <ProblemNotice error={error} />
        </DocumentPage>
      );
    }
    return <NotFound />;
  }
  const site = item.site !== null && ready ? sites.find((s) => s.id === item.site) : undefined;
  const siteName = item.site !== null && ready ? siteLabelOf(sites, item.site, lang) : null;
  const state = item.deleted ? <Badge tone="warning">{t("forms.deleted")}</Badge> : item.live ? <Badge tone="success">{t("forms.live")}</Badge> : <Badge>{t("forms.notLive")}</Badge>;
  const meta = (
    <span className="forms-form-meta">
      {siteName !== null ? (
        <span className="forms-form-site">
          {site !== undefined ? <SiteMark site={site} label={siteName} size="chip" /> : null}
          {siteName}
        </span>
      ) : null}
      {state}
    </span>
  );
  const tabs: { to: "/forms/$form" | "/forms/$form/spam" | "/forms/$form/recipients"; label: string; count: number | null; testId: string }[] = [
    { to: "/forms/$form", label: t("forms.tab.inbox"), count: item.unhandled, testId: "forms-tab-inbox" },
    { to: "/forms/$form/spam", label: t("forms.tab.spam"), count: item.spam, testId: "forms-tab-spam" },
    ...(item.access === "whole" && !item.deleted ? [{ to: "/forms/$form/recipients" as const, label: t("forms.tab.recipients"), count: null, testId: "forms-tab-recipients" }] : []),
  ];
  return (
    <DocumentPage
      title={title}
      trail={[{ label: t("nav.forms"), to: "/forms" }]}
      lede={meta}
      tools={
        item.deleted ? null : (
          <Link to="/entries/$id" params={{ id: item.id }} search={{}} className="button button-secondary button-sm" aria-label={t("forms.editFor", { title })} data-testid="forms-edit-form">
            <Icon name="pencil" />
            {t("forms.edit")}
          </Link>
        )
      }
    >
      <div className="forms-form-page">
        {isError && data !== undefined ? <ProblemNotice error={error} /> : null}
        {item.deleted ? (
          <Notice tone="info" testId="form-deleted-note">
            <p>{t("forms.deletedNote")}</p>
          </Notice>
        ) : null}
        {item.access === "none" ? (
          <ClosedInbox item={item} />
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
    </DocumentPage>
  );
}

export function FormInboxTab({ formId, search }: { formId: string; search: InboxSearch }) {
  return <SubmissionsPage formId={formId} folder="inbox" show={showOf(search)} />;
}

export function FormSpamTab({ formId }: { formId: string }) {
  return <SubmissionsPage formId={formId} folder="spam" show="all" />;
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

/** Today's date as YYYY-MM-DD, for an exported file's name. */
function localDate(date: Date): string {
  const pad = (value: number) => String(value).padStart(2, "0");
  return `${date.getFullYear()}-${pad(date.getMonth() + 1)}-${pad(date.getDate())}`;
}

/** An icon-only row action with an accessible name and the words of its tooltip. */
function RowAction({ icon, label, tip, onPress, disabled, testId }: { icon: IconName; label: string; tip?: string; onPress: () => void; disabled: boolean; testId: string }) {
  return (
    <TooltipTrigger delay={400}>
      <Button size="sm" variant="quiet" icon={icon} className="forms-row-action" aria-label={label} onPress={onPress} isDisabled={disabled} data-testid={testId} />
      <Tooltip className="forms-tip" placement="top">
        {tip ?? label}
      </Tooltip>
    </TooltipTrigger>
  );
}

/** A failed write, and the submission it was on (null for the list itself). */
interface SubmissionProblem {
  error: unknown;
  submission: string | null;
}

/** Where focus should go once the render that follows a write or refresh has settled. */
interface FocusRequest {
  /** A row's id, or null for the list's heading. */
  id: string | null;
}

/** A submission's place in the inbox's order. */
interface Position {
  id: string;
  receivedAt: string;
}

/** Wanting to open what follows a position once the list has it. */
interface Wish {
  position: Position;
  /** Close the opened submission when the list has been read to its end; otherwise stay on it. */
  closeAtEnd: boolean;
}

/** The filters, the export, the toast, write errors and focus, kept while the list below changes with the form and filter. */
function SubmissionsPage({ formId, folder, show }: { formId: string; folder: Folder; show: InboxShow }) {
  const { t } = useI18n();
  const { api } = useApp();
  const navigate = useNavigate();
  const { item } = useFormItem(formId);
  const [toast, setToast] = useState<ToastMessage | null>(null);
  const [exporting, setExporting] = useState(false);
  const [exportProblem, setExportProblem] = useState<unknown>(null);
  const [problem, setProblem] = useState<SubmissionProblem | null>(null);
  const [focusRequest, setFocusRequest] = useState<FocusRequest | null>(null);
  const requestFocus = (id: string | null) => setFocusRequest({ id });
  const messages = useRef(0);
  const say = (text: string, action?: ToastMessage["action"]) => setToast({ id: ++messages.current, text, action });
  const exportCsv = async () => {
    setExporting(true);
    setExportProblem(null);
    try {
      const blob = await api.call("forms.exportSubmissions", { form: formId, spam: folder === "spam" });
      const title = item?.title || t("nav.forms");
      saveFile(blob, `${slugify(title) || "form"}-${localDate(new Date())}.csv`);
      say(t("forms.exported"));
    } catch (error) {
      if (isGoneEntry(error)) say(t("forms.exportGone"));
      else setExportProblem(error);
    } finally {
      setExporting(false);
    }
  };
  return (
    <div className="forms-view">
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
      {exportProblem ? <ProblemNotice error={exportProblem} /> : null}
      <SubmissionsView
        key={`${formId}/${folder}/${show}`}
        formId={formId}
        folder={folder}
        show={show}
        say={say}
        toast={toast}
        onToastClose={() => setToast(null)}
        problem={problem}
        onProblem={setProblem}
        focusRequest={focusRequest}
        requestFocus={requestFocus}
        onFocusDone={() => setFocusRequest(null)}
        item={item}
      />
    </div>
  );
}

function SubmissionsView({
  formId,
  folder,
  show,
  say,
  toast,
  onToastClose,
  problem,
  onProblem,
  focusRequest,
  requestFocus,
  onFocusDone,
  item,
}: {
  formId: string;
  folder: Folder;
  show: InboxShow;
  say: (text: string, action?: ToastMessage["action"]) => void;
  toast: ToastMessage | null;
  onToastClose: () => void;
  problem: SubmissionProblem | null;
  onProblem: (problem: SubmissionProblem | null) => void;
  focusRequest: FocusRequest | null;
  requestFocus: (id: string | null) => void;
  onFocusDone: () => void;
  item: FormItem | null;
}) {
  const i18n = useI18n();
  const { t, languageName, relative } = i18n;
  const { api } = useApp();
  const client = useQueryClient();
  const session = useSessionInfo();
  const adminClient = useAdminClient();
  const box = useRef<HTMLDivElement>(null);
  const heading = useRef<HTMLHeadingElement>(null);
  const lastFocused = useRef<HTMLElement | null>(null);
  const width = useWidth(box);
  const beside = width !== null && width >= BESIDE;
  const allowed = item !== null && item.access !== "none";
  const [opened, setOpened] = useState<Position | null>(null);
  const [wish, setWish] = useState<Wish | null>(null);
  const [deleting, setDeleting] = useState<SubmissionSummary | null>(null);
  const [busyId, setBusyId] = useState<string | null>(null);
  const [retry, setRetry] = useState(0);
  const pending = useRef(new Set<string>());
  const autoTried = useRef<string | null>(null);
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
    refetchInterval: REFRESH_MS,
    refetchIntervalInBackground: false,
  });
  const items = useMemo(() => query.data?.pages.flatMap((page) => page.items) ?? [], [query.data]);
  const showLanguage = useMemo(() => new Set(items.map((row) => row.locale)).size > 1, [items]);
  const prevRow = opened === null ? null : neighbourOf(items, opened, -1);
  const nextRow = opened === null ? null : neighbourOf(items, opened, 1);
  const wantNext = wish !== null && opened !== null && wish.position.id === opened.id;
  const loadingNext = wantNext && nextRow === null && query.hasNextPage;
  const latest = useRef({ opened, items, wish });
  latest.current = { opened, items, wish };

  // What the person opens, closes or undoes clears a move-on that was waiting for a page.
  // A focus request waits for the render after a write or refresh and falls back to the heading.
  useEffect(() => {
    if (focusRequest === null) return;
    const timer = setTimeout(() => {
      const target = focusRequest.id === null ? null : document.getElementById(`forms-open-${focusRequest.id}`);
      const element = target ?? heading.current;
      if (element?.isConnected) element.focus();
      if (document.activeElement === document.body || document.activeElement === null) heading.current?.focus();
      onFocusDone();
    }, 0);
    return () => clearTimeout(timer);
  }, [focusRequest, items, onFocusDone]);

  useEffect(() => {
    const onFocusIn = (event: FocusEvent) => {
      if (event.target instanceof HTMLElement && box.current?.contains(event.target)) lastFocused.current = event.target;
    };
    document.addEventListener("focusin", onFocusIn);
    return () => document.removeEventListener("focusin", onFocusIn);
  }, []);

  // A refresh that removes the row focus was on leaves focus on the list's heading, never on body.
  useEffect(() => {
    const previous = lastFocused.current;
    if (previous === null || previous.isConnected) return;
    lastFocused.current = null;
    const active = document.activeElement;
    if (active === null || active === document.body || !active.isConnected) requestFocus(null);
  }, [items, opened, requestFocus]);

  // Move on once the list has a later row; ask for a page otherwise, if there is one.
  useEffect(() => {
    if (!wantNext || wish === null) return;
    const later = neighbourOf(items, wish.position, 1);
    if (later !== null) {
      setWish(null);
      setOpened({ id: later.id, receivedAt: later.receivedAt });
      return;
    }
    if (!query.hasNextPage) {
      setWish(null);
      if (wish.closeAtEnd) {
        setOpened(null);
        lastFocused.current = null;
        requestFocus(null);
      }
      return;
    }
    if (query.isFetchingNextPage) return;
    const token = wish;
    void query.fetchNextPage({ throwOnError: true }).then(
      () => undefined,
      (error: unknown) => {
        if (isCancelledError(error)) {
          // A write cancelled the load: ask again while the wish still stands.
          if (latest.current.wish === token) setRetry((value) => value + 1);
          return;
        }
        if (latest.current.wish !== token) return;
        setWish(null);
        if (latest.current.opened?.id === token.position.id) onProblem({ error, submission: token.position.id });
      },
    );
  }, [wantNext, wish, items, query.hasNextPage, query.isFetchingNextPage, query.fetchNextPage, retry, onProblem, requestFocus]);

  // Read the next page by itself when the loaded page is empty but the core has more.
  const emptyWithMore = query.data !== undefined && items.length === 0 && query.hasNextPage;
  useEffect(() => {
    if (!emptyWithMore || query.isFetchingNextPage) return;
    const marker = (query.data?.pages ?? []).map((page) => page.next ?? "").join("|");
    if (autoTried.current === marker) return;
    autoTried.current = marker;
    void query.fetchNextPage({ throwOnError: true }).then(
      () => undefined,
      (error: unknown) => {
        if (isCancelledError(error)) {
          autoTried.current = null;
          setRetry((value) => value + 1);
          return;
        }
        onProblem({ error, submission: null });
      },
    );
  }, [emptyWithMore, query.isFetchingNextPage, query.data, query.fetchNextPage, retry, onProblem]);

  const openSubmission = (row: Position) => {
    setWish(null);
    onProblem(null);
    setOpened({ id: row.id, receivedAt: row.receivedAt });
  };

  const openById = (id: string) => {
    const row = latest.current.items.find((entry) => entry.id === id);
    if (row) openSubmission(row);
  };

  const closeSubmission = () => {
    const current = opened;
    setWish(null);
    setOpened(null);
    onProblem(null);
    if (current !== null) {
      lastFocused.current = null;
      requestFocus(current.id);
    }
  };

  const neighbourFocusOf = (row: Position): string | null => {
    const after = neighbourOf(latest.current.items, row, 1);
    if (after !== null) return after.id;
    const before = neighbourOf(latest.current.items, row, -1);
    return before?.id ?? null;
  };

  const markHandled = async (row: Position & Pick<SubmissionSummary, "spam">, handled: boolean, fromDetail: boolean) => {
    const id = row.id;
    if (pending.current.has(id)) return;
    pending.current.add(id);
    setBusyId(id);
    onProblem(null);
    const leaves = folder === "inbox" && ((show === "unhandled" && handled) || (show === "handled" && !handled));
    let result: AuthoringResult<"forms.setHandled">;
    try {
      result = await writeForm(
        client,
        formId,
        () => api.call("forms.setHandled", { form: formId, submissions: [id], handled }),
        (answer) => {
          if (answer.changed === 0) return;
          // Spam has its own count, apart from the non-spam submissions and the unhandled ones.
          const unhandledBy = row.spam ? 0 : handled ? -1 : 1;
          adjustFormCounts(client, formId, { unhandled: unhandledBy });
          if (handled) {
            const at = new Date().toISOString();
            const user = session?.user;
            const actor = user ? { kind: "user" as const, id: user.id, client: adminClient, name: user.name } : null;
            changeSubmission(client, formId, id, { handled: true, handledBy: actor, handledAt: at });
          } else {
            changeSubmission(client, formId, id, { handled: false, handledBy: null, handledAt: null });
          }
        },
        // Undoing a handled row puts a row back that the list no longer held, so the list reads again.
        { refetchSubmissions: !handled },
      );
    } catch (error) {
      pending.current.delete(id);
      setBusyId(null);
      if (isGoneSubmission(error)) {
        changeSubmission(client, formId, id, null);
        say(t("forms.goneSubmission"));
        if (latest.current.opened?.id === id) {
          setWish(null);
          setOpened(null);
          lastFocused.current = null;
          requestFocus(null);
        }
      } else {
        onProblem({ error, submission: id });
      }
      return;
    }
    pending.current.delete(id);
    setBusyId(null);
    if (result.changed === 0) {
      say(t(handled ? "forms.alreadyHandled" : "forms.alreadyUnhandled"));
      await Promise.all([
        client.invalidateQueries({ queryKey: FORMS_KEY }),
        client.invalidateQueries({ queryKey: ["forms", formId, "submissions"] }),
        client.invalidateQueries({ queryKey: submissionKey(formId, id) }),
      ]);
      return;
    }
    if (handled) {
      say(t("forms.handled"), {
        label: t("forms.undo"),
        run: () => {
          setWish(null);
          void markHandled(row, false, false);
        },
      });
    } else {
      say(t("forms.unhandled"));
    }
    if (leaves) {
      if (fromDetail) {
        if (latest.current.opened?.id === id) setWish({ position: { id, receivedAt: row.receivedAt }, closeAtEnd: true });
      } else {
        lastFocused.current = null;
        requestFocus(neighbourFocusOf(row));
      }
    } else if (!fromDetail && !handled) {
      lastFocused.current = null;
      requestFocus(id);
    }
  };

  const notSpam = async (row: Position & Pick<SubmissionSummary, "handled">, fromDetail: boolean) => {
    const id = row.id;
    if (pending.current.has(id)) return;
    pending.current.add(id);
    setBusyId(id);
    onProblem(null);
    let result: AuthoringResult<"forms.setSpam">;
    try {
      result = await writeForm(
        client,
        formId,
        () => api.call("forms.setSpam", { form: formId, submissions: [id], spam: false }),
        (answer) => {
          if (answer.changed === 0) return;
          adjustFormCounts(client, formId, { spam: -1, submissions: 1, unhandled: row.handled ? 0 : 1 });
          changeSubmission(client, formId, id, { spam: false });
        },
      );
    } catch (error) {
      pending.current.delete(id);
      setBusyId(null);
      if (isGoneSubmission(error)) {
        changeSubmission(client, formId, id, null);
        say(t("forms.goneSubmission"));
        if (latest.current.opened?.id === id) {
          setWish(null);
          setOpened(null);
          lastFocused.current = null;
          requestFocus(null);
        }
      } else {
        onProblem({ error, submission: id });
      }
      return;
    }
    pending.current.delete(id);
    setBusyId(null);
    if (result.changed === 0) {
      say(t("forms.spamAlreadyMoved"));
      await Promise.all([
        client.invalidateQueries({ queryKey: FORMS_KEY }),
        client.invalidateQueries({ queryKey: ["forms", formId, "submissions"] }),
        client.invalidateQueries({ queryKey: submissionKey(formId, id) }),
      ]);
      return;
    }
    say(t("forms.spamMoved"));
    if (fromDetail && latest.current.opened?.id === id) {
      setWish(null);
      setOpened(null);
      lastFocused.current = null;
      requestFocus(neighbourFocusOf(row));
    } else if (!fromDetail) {
      lastFocused.current = null;
      requestFocus(neighbourFocusOf(row));
    }
  };

  const deleteSubmission = (id: string, confirmToken: string | undefined) =>
    writeForm(
      client,
      formId,
      () => api.call("forms.deleteSubmissions", { form: formId, submissions: [id] }, confirmed(confirmToken)),
      (result) => {
        const row = deleting ?? latest.current.items.find((entry) => entry.id === id);
        if (result.changed > 0 && row) {
          if (row.spam) adjustFormCounts(client, formId, { spam: -1 });
          else adjustFormCounts(client, formId, { submissions: -1, unhandled: row.handled ? 0 : -1 });
        }
        changeSubmission(client, formId, id, null);
      },
    );

  const onDeleted = (id: string, result: AuthoringResult<"forms.deleteSubmissions">) => {
    const row = deleting;
    setDeleting(null);
    say(result.changed === 0 ? t("forms.deletedAlready") : t("forms.deletedToast"));
    if (latest.current.opened?.id === id) {
      setWish(null);
      setOpened(null);
      lastFocused.current = null;
      requestFocus(row ? neighbourFocusOf(row) : null);
    }
  };

  const onGone = (id: string) => {
    const row = deleting;
    changeSubmission(client, formId, id, null);
    setDeleting(null);
    void client.invalidateQueries({ queryKey: FORMS_KEY });
    void client.invalidateQueries({ queryKey: ["forms", formId, "submissions"] });
    say(t("forms.deletedAlready"));
    if (latest.current.opened?.id === id) {
      setWish(null);
      setOpened(null);
      lastFocused.current = null;
      requestFocus(row ? neighbourFocusOf(row) : null);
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

  const listProblem = problem !== null && (opened === null || problem.submission !== opened.id) ? problem.error : null;
  const detailProblem = opened !== null && problem !== null && problem.submission === opened.id ? problem.error : null;

  const detail =
    opened === null ? null : (
      <SubmissionDetail
        formId={formId}
        submissionId={opened.id}
        prev={prevRow?.id ?? null}
        next={nextRow?.id ?? null}
        hasMoreNext={nextRow === null && query.hasNextPage}
        loadingNext={loadingNext}
        onOpen={openById}
        onNext={() => {
          if (latest.current.opened === null) return;
          onProblem(null);
          setWish({ position: latest.current.opened, closeAtEnd: false });
        }}
        onClose={closeSubmission}
        onHandle={(view, handled) => void markHandled(view, handled, true)}
        onDelete={(view) => setDeleting(view)}
        onNotSpam={(view) => void notSpam(view, true)}
        busy={busyId === opened.id || loadingNext}
        problem={detailProblem}
      />
    );

  return (
    <div ref={box} className="forms-view-body">
      <h2 ref={heading} id={headingId} tabIndex={-1} className="section-title forms-list-heading">
        {folder === "spam" ? t("forms.tab.spam") : t("forms.inbox.heading")}
      </h2>
      {listProblem ? <ProblemNotice error={listProblem} /> : null}
      {query.data === undefined ? (
        query.isPending ? (
          <Loading label={t("common.loading")} />
        ) : (
          <ProblemNotice error={query.error} />
        )
      ) : (
        <>
          {query.isError && problem === null ? <ProblemNotice error={query.error} /> : null}
          <div className={beside && opened !== null ? "forms-submissions forms-submissions-beside" : "forms-submissions"} aria-busy={query.isPlaceholderData}>
            <div>
              {items.length === 0 ? (
                query.isFetchingNextPage ? (
                  <Loading label={t("common.loading")} />
                ) : query.hasNextPage ? null : (
                  <EmptyDocument icon="inbox" title={emptyTitle} />
                )
              ) : (
                <ul className="history-list forms-inbox-list" aria-labelledby={headingId} data-testid="forms-submission-list">
                  {items.map((row) => {
                    const { first, rest } = summaryOfRow(row);
                    const firstText = first || t("forms.noText");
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
                    const current = opened?.id === row.id;
                    return (
                      <li key={row.id} className={current ? "history-item forms-row forms-row-current" : "history-item forms-row"} data-testid="submission-row" data-submission={row.id} data-handled={row.handled ? "true" : "false"}>
                        <button
                          type="button"
                          id={`forms-open-${row.id}`}
                          className="history-pick forms-row-open"
                          onClick={() => openSubmission(row)}
                          data-testid={`open-${row.id}`}
                          aria-current={current ? "true" : undefined}
                        >
                          <span className="forms-row-main">
                            <span className="forms-row-head">
                              {unhandled ? <span className="forms-row-dot" aria-hidden="true" /> : null}
                              <span className={unhandled ? "forms-row-first forms-row-first-unhandled" : "forms-row-first"} data-testid="row-first">
                                {firstText}
                              </span>
                              <span className="forms-row-time" data-testid="row-time">
                                {shortTime(row.receivedAt, i18n)}
                              </span>
                              {row.emailFailure !== null ? (
                                <span className="forms-row-email" data-testid="row-email-failed" title={t("forms.row.emailFailed")}>
                                  <Icon name="alert" />
                                  <span className="visually-hidden">{t("forms.row.emailFailed")}</span>
                                </span>
                              ) : null}
                            </span>
                            {parts.length > 0 ? <span className="forms-row-second" data-testid="row-second">{parts}</span> : null}
                          </span>
                        </button>
                        {folder === "spam" ? (
                          <RowAction
                            icon="restore"
                            label={t("forms.notSpamFor", { text: firstText })}
                            tip={t("forms.row.notSpam")}
                            onPress={() => void notSpam(row, false)}
                            disabled={busyId === row.id}
                            testId={`not-spam-${row.id}`}
                          />
                        ) : unhandled ? (
                          <RowAction
                            icon="check"
                            label={t("forms.handleFor", { text: firstText })}
                            tip={t("forms.row.handle")}
                            onPress={() => void markHandled(row, true, false)}
                            disabled={busyId === row.id}
                            testId={`handle-${row.id}`}
                          />
                        ) : null}
                      </li>
                    );
                  })}
                </ul>
              )}
              {query.hasNextPage ? (
                <div className="load-more">
                  <Button
                    onPress={() => {
                      onProblem(null);
                      void query.fetchNextPage({ throwOnError: true }).catch((error: unknown) => {
                        if (!isCancelledError(error)) onProblem({ error, submission: null });
                      });
                    }}
                    isDisabled={query.isFetchingNextPage}
                    data-testid="forms-more"
                  >
                    {query.isFetchingNextPage ? t("common.loading") : t("forms.more")}
                  </Button>
                </div>
              ) : null}
            </div>
            {beside ? detail : null}
          </div>
        </>
      )}
      {!beside && opened !== null && width !== null ? (
        <ModalOverlay className="modal-overlay drawer-overlay" isOpen onOpenChange={(open) => (open ? undefined : closeSubmission())} isDismissable>
          <Modal className="drawer forms-drawer">
            <Dialog className="forms-drawer-dialog" aria-labelledby="forms-submission-title">
              {detail}
              <Toast message={!beside && opened !== null ? toast : null} onClose={onToastClose} />
            </Dialog>
          </Modal>
        </ModalOverlay>
      ) : null}
      <DeleteSubmissionDialog
        formId={formId}
        submission={deleting?.id ?? null}
        deleteSubmission={deleteSubmission}
        onClose={() => setDeleting(null)}
        onDeleted={onDeleted}
        onGone={onGone}
      />
      <Toast message={beside || opened === null ? toast : null} onClose={onToastClose} />
    </div>
  );
}

export function FormRecipientsTab({ formId }: { formId: string }) {
  const { t } = useI18n();
  const { api } = useApp();
  const client = useQueryClient();
  const { item, data: formsData } = useFormItem(formId);
  const allowed = item?.access === "whole" && !item.deleted;
  const query = useQuery({
    queryKey: recipientsKey(formId),
    enabled: allowed,
    queryFn: () => api.call("forms.getRecipients", { form: formId }),
    retry: false,
  });
  const [text, setText] = useState<string | null>(null);
  const [edited, setEdited] = useState(false);
  const [expected, setExpected] = useState<string[] | null>(null);
  const [problem, setProblem] = useState<unknown>(null);
  const [conflict, setConflict] = useState(false);
  const [saving, setSaving] = useState(false);
  const [toast, setToast] = useState<ToastMessage | null>(null);
  const messages = useRef(0);
  const server = query.data?.recipients ?? null;
  // Follow the server list until the person types. After a conflict, keep what was read in step with
  // the list the notice shows, so saving again checks against what the person can see.
  useEffect(() => {
    if (server === null) return;
    if (!edited) {
      setText(server.join("\n"));
      setExpected(server);
    } else if (conflict) {
      setExpected(server);
    }
  }, [server, edited, conflict]);
  const blocker = useBlocker({
    shouldBlockFn: ({ current, next }) => allowed && edited && next.pathname !== current.pathname,
    enableBeforeUnload: () => allowed && edited,
    withResolver: true,
  });
  useEffect(() => {
    if (!allowed && blocker.status === "blocked") blocker.reset?.();
  }, [allowed, blocker]);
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
  const lines = text === null ? [] : recipientLines(text);
  const save = async () => {
    if (text === null) return;
    const recipients = recipientLines(text).map((line) => line.address);
    const expectedNow = (conflict ? server : null) ?? expected;
    setSaving(true);
    setProblem(null);
    setConflict(false);
    try {
      const result = await api.call("forms.setRecipients", {
        form: formId,
        recipients,
        ...(expectedNow !== null ? { expected: expectedNow } : {}),
      });
      const now = client.getQueryData<FormRecipients>(recipientsKey(formId));
      client.setQueryData<FormRecipients>(recipientsKey(formId), { form: formId, site: now?.site ?? item?.site ?? null, recipients });
      setText(recipients.join("\n"));
      setExpected(recipients);
      setEdited(false);
      setProblem(null);
      setToast({ id: ++messages.current, text: t("forms.recipients.saved", { count: result.count }) });
    } catch (error) {
      if (isGoneEntry(error)) {
        setToast({ id: ++messages.current, text: t("forms.recipients.gone") });
      } else if (isAroniaError(error, "conflict")) {
        let shown: string[] = [];
        try {
          const fresh = await api.call("forms.getRecipients", { form: formId });
          client.setQueryData<FormRecipients>(recipientsKey(formId), fresh);
          shown = fresh.recipients;
        } catch {
          const now = client.getQueryData<FormRecipients>(recipientsKey(formId));
          shown = now?.recipients ?? [];
        }
        setExpected(shown);
        setConflict(true);
      } else {
        setProblem(error);
      }
    } finally {
      setSaving(false);
    }
  };
  const fieldErrors = isAroniaError(problem) ? problem.fieldErrors : [];
  const lineErrors = fieldErrors.map((error) => {
    const found = /^\/recipients\/(\d+)$/.exec(error.pointer);
    if (!found) return error.message;
    const index = Number(found[1]);
    const line = lines[index]?.line ?? index + 1;
    return t("forms.recipients.lineError", { line, message: error.message });
  });
  const fieldInvalid = lineErrors.length > 0;
  const nobody = text !== null && text.trim().length === 0;
  const conflictList = conflict ? (server ?? expected ?? []) : null;
  const noSender = allowed && (server?.length ?? 0) > 0 && formsData?.emailSender === false;
  return (
    <>
      <DocumentPart id="forms-recipients-title" title={t("forms.tab.recipients")}>
        <div className="forms-recipients" data-testid="forms-recipients">
          <p className="section-text">{t("forms.recipients.text")}</p>
      {query.data === undefined ? (
        query.isPending && allowed ? (
          <Loading label={t("common.loading")} />
        ) : query.isError ? (
          <ProblemNotice error={query.error} />
        ) : null
      ) : (
        <div className="forms-recipients-form">
          {query.isError ? <ProblemNotice error={query.error} /> : null}
          {conflictList !== null ? (
            <Notice tone="warning" title={t("forms.recipients.conflict")} testId="forms-recipients-conflict">
              <p data-testid="forms-recipients-now">{conflictList.length === 0 ? t("forms.recipients.nobody") : conflictList.join(", ")}</p>
            </Notice>
          ) : null}
          {noSender ? (
            <Notice tone="warning" title={t("forms.recipients.noSender.title")} testId="forms-recipients-no-sender">
              <p>{t("forms.recipients.noSender.text")}</p>
            </Notice>
          ) : null}
          {nobody ? (
            <Notice tone="info" testId="forms-recipients-empty">
              <p>{t("forms.recipients.nobody")}</p>
              <p data-testid="forms-recipients-empty-note">{t("forms.recipients.emptyNote")}</p>
            </Notice>
          ) : null}
          <TextAreaField
            label={t("forms.recipients.label")}
            value={text ?? ""}
            onChange={(value) => {
              setEdited(true);
              setText(value);
            }}
            description={t("forms.recipients.help")}
            rows={6}
            isDisabled={saving}
            isInvalid={fieldInvalid}
          />
          {problem !== null ? (
            <ProblemNotice error={problem}>
              {lineErrors.length > 0 ? (
                <ul className="forms-field-errors">
                  {lineErrors.map((line, index) => (
                    <li key={index}>{line}</li>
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
        </div>
      </DocumentPart>
      <Toast message={toast} onClose={() => setToast(null)} />
      {blocker.status === "blocked" ? (
        <ModalOverlay className="modal-overlay" isOpen onOpenChange={(open) => (open ? undefined : blocker.reset?.())} isDismissable>
          <Modal className="modal">
            <Dialog role="alertdialog" className="dialog" data-testid="recipients-leave-dialog">
              <Heading slot="title" className="dialog-title">
                {t("forms.recipients.leave.title")}
              </Heading>
              <div className="dialog-body">
                <p>{t("forms.recipients.leave.text")}</p>
              </div>
              <div className="dialog-actions">
                <Button onPress={() => blocker.reset?.()} data-testid="recipients-leave-stay">
                  {t("forms.recipients.leave.stay")}
                </Button>
                <Button variant="danger" onPress={() => blocker.proceed?.()} data-testid="recipients-leave-go">
                  {t("forms.recipients.leave.go")}
                </Button>
              </div>
            </Dialog>
          </Modal>
        </ModalOverlay>
      ) : null}
    </>
  );
}
