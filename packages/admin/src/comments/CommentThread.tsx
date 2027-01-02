// A comment's thread and the composer of a new one (docs/spec/15-comments.md#in-the-admin): who wrote what, what has become of it, and what
// the person may do. Presentational but for its writes; CommentPopover.tsx puts it over the page.
import { Link } from "@tanstack/react-router";
import { useLayoutEffect, useRef, useState, type KeyboardEvent, type ReactNode } from "react";
import { Label, TextArea, TextField } from "react-aria-components";
import { useAdminClient } from "../app.js";
import { Icon } from "../components/icons.js";
import { initials } from "../components/PersonMenu.js";
import { ProblemNotice } from "../components/Problem.js";
import { Badge, Button, ConfirmDialog, RelativeTime } from "../components/ui.js";
import { useI18n } from "../i18n/i18n.js";
import { actorName, actorWithClient, changesetTitle } from "../model/review.js";
import { AskAssistant, useCopyForAgent, useFixingAssistant } from "./AskFix.js";
import { useComments, useCommentWrites } from "./CommentsProvider.js";
import { draftKey, mayBeFixed, type Comment, type Draft, type Reply } from "./model.js";

/** The most characters a comment or a reply has (the core's limit). */
const BODY = 4_000;

/** The request a comment is fixed in by name, null where it isn't fixed; a request the person can't see has no name. */
export function useFixedIn(): (comment: Comment) => string | null {
  const { t } = useI18n();
  return ({ fixedIn }) => {
    if (!fixedIn) return null;
    if (fixedIn.changeset === null) return t("comments.fixedElsewhere");
    const owner = fixedIn.owner ?? fixedIn.by;
    return t("comments.fixedIn", { title: changesetTitle({ title: fixedIn.title ?? "", kind: "agent", owner }, { t }) });
  };
}

function Message({ by, onDelete, deleteLabel }: { by: Pick<Reply, "author" | "agent" | "createdAt" | "body">; onDelete: (() => void) | null; deleteLabel: string }) {
  const i18n = useI18n();
  const adminClient = useAdminClient();
  const name = actorWithClient(by.author, i18n, adminClient);
  return (
    <li className="comment-message">
      <span className={`avatar comment-avatar${by.agent ? " avatar-agent" : ""}`} aria-hidden="true">
        {by.agent ? <Icon name="spark" /> : initials(actorName(by.author, i18n))}
      </span>
      <div className="comment-words">
        <p className="comment-by">
          <strong>{name}</strong> <RelativeTime value={by.createdAt} />
        </p>
        <p className="comment-text">{by.body}</p>
      </div>
      {onDelete ? <Button className="comment-delete" size="sm" variant="quiet" icon="trash" aria-label={deleteLabel} onPress={onDelete} /> : null}
    </li>
  );
}

/** A box that grows with what is typed; Ctrl+Enter (Cmd on a Mac) sends it. */
export function CommentBox({ label, value, onChange, onSend, rows, disabled, testId }: { label: string; value: string; onChange: (text: string) => void; onSend: () => void; rows: number; disabled: boolean; testId: string }) {
  const box = useRef<HTMLTextAreaElement>(null);
  useLayoutEffect(() => {
    const el = box.current;
    if (!el) return;
    el.style.setProperty("height", "auto");
    if (el.scrollHeight > 0) el.style.setProperty("height", `${el.scrollHeight + 2}px`);
  }, [value]);
  const onKeyDown = (event: KeyboardEvent) => {
    if (event.key !== "Enter" || !(event.ctrlKey || event.metaKey) || event.nativeEvent.isComposing) return;
    event.preventDefault();
    onSend();
  };
  return (
    <TextField className="field comment-box" aria-label={label} value={value} onChange={onChange} maxLength={BODY} isReadOnly={disabled}>
      <TextArea ref={box} className="input textarea" rows={rows} placeholder={label} onKeyDown={onKeyDown} aria-keyshortcuts="Control+Enter Meta+Enter" data-testid={testId} />
    </TextField>
  );
}

/** The words a comment is about: shown where the page no longer has them, or there is no page to mark them on. */
function Quote({ children, gone = false }: { children: ReactNode; gone?: boolean }) {
  return gone ? <del className="comment-quote comment-quote-gone">{children}</del> : <q className="comment-quote">{children}</q>;
}

// Its buttons show no pending state: a second press does nothing while the first is out, and React Aria announces a pending
// button by its own id, which is gone from the page once the write is done.
export function CommentThread({ comment, marked }: { comment: Comment; /** The page marks the words, so the thread needn't say them. */ marked: boolean }) {
  const i18n = useI18n();
  const { t } = i18n;
  const comments = useComments();
  const adminClient = useAdminClient();
  const assistant = useFixingAssistant();
  const { copy, byHand } = useCopyForAgent();
  const fixedIn = useFixedIn();
  const { reply, settle, remove } = useCommentWrites();
  const [deleting, setDeleting] = useState<{ reply: string | null } | null>(null);
  const text = comments?.typed(comment.id) ?? "";
  const mayWrite = comments?.mayWrite ?? false;
  const mayResolve = comments?.mayResolve ?? false;
  const fixed = fixedIn(comment);
  const sending = comments?.sending(comment.id) ?? false;
  const problem = comments?.refused(comment.id) ?? settle.error ?? remove.error;
  const busy = sending || settle.isPending;
  const settledBy = comment.state !== "resolved" ? null : comment.resolvedBy ? t("comments.resolvedBy", { who: actorWithClient(comment.resolvedBy, i18n, adminClient) }) : t("comments.resolved");
  // Said when it happens while the thread is open, by somebody else or by a publish.
  const [first] = useState(comment.state);
  const toFix = mayBeFixed(comment);
  // Half an answer stays where it is written, whatever became of the comment: a resolved one takes answers too.
  const answers = mayWrite && (toFix || text !== "" || sending);
  const send = () => {
    if (busy || text.trim() === "") return;
    reply.mutate(
      { comment: comment.id, body: text.trim() },
      {
        onSuccess: () => {
          // Reply has nothing to send now, and a disabled button can't keep the focus: the thread takes it.
          const active = document.activeElement;
          if (active instanceof HTMLButtonElement) active.closest<HTMLElement>("[data-comment-thread]")?.focus({ preventScroll: true });
        },
      },
    );
  };
  const { quote } = comment.anchor;
  return (
    <div className="comment-thread" data-testid="comment-thread" data-comment={comment.id}>
      {comment.textChanged ? (
        <div className="comment-changed" data-testid="comment-text-changed">
          <p>{t(quote !== null ? "comments.textChanged" : "comments.placeGone")}</p>
          {quote !== null ? <Quote gone>{quote}</Quote> : null}
        </div>
      ) : !marked && quote !== null ? (
        <Quote>{quote}</Quote>
      ) : null}
      <ol className="comment-messages">
        <Message by={comment} deleteLabel={t("comments.delete")} onDelete={comment.mayDelete ? () => setDeleting({ reply: null }) : null} />
        {(comment.replies ?? []).map((r) => (
          <Message key={r.id} by={r} deleteLabel={t("comments.deleteReply")} onDelete={r.mayDelete ? () => setDeleting({ reply: r.id }) : null} />
        ))}
      </ol>
      {problem ? <ProblemNotice error={problem} /> : null}
      {comments?.lost ? <Lost {...comments.lost} /> : null}
      <p className="visually-hidden" role="status">
        {first === "open" ? settledBy : null}
      </p>
      {settledBy !== null ? (
        <p className="comment-state" data-testid="comment-resolved">
          <Badge tone="success">{settledBy}</Badge>
        </p>
      ) : fixed !== null ? (
        <div className="comment-state" data-testid="comment-fixed">
          {comment.fixedIn?.changeset ? (
            <Link to="/changesets/$id" params={{ id: comment.fixedIn.changeset }} search={{}} className="comment-request">
              <Badge tone="changeset">{fixed}</Badge>
            </Link>
          ) : (
            <Badge tone="changeset">{fixed}</Badge>
          )}
          <p className="comment-note">{t("comments.fixedWaits")}</p>
        </div>
      ) : null}
      {answers ? <CommentBox label={t("comments.reply")} value={text} onChange={(next) => comments?.type(comment.id, next)} onSend={send} rows={1} disabled={sending} testId="comment-reply" /> : null}
      {answers || (mayResolve && !toFix) ? (
        <div className="comment-actions">
          {answers ? (
            <Button size="sm" isDisabled={text.trim() === ""} onPress={send} data-testid="comment-reply-send">
              {t("comments.reply")}
            </Button>
          ) : null}
          {mayResolve && !toFix ? (
            <Button size="sm" isDisabled={busy} onPress={() => settle.mutate({ comment: comment.id, to: "reopen" })} data-testid="comment-reopen">
              {t("comments.reopen")}
            </Button>
          ) : mayResolve ? (
            <Button size="sm" onPress={() => (busy ? undefined : settle.mutate({ comment: comment.id, to: "resolve" }, { onSuccess: () => comments?.resolved(comment.id) }))} data-testid="comment-resolve">
              {t("comments.resolve")}
            </Button>
          ) : null}
          {!toFix ? null : assistant ? (
            <AskAssistant assistant={assistant} comments={[comment]} label={t("comments.askFix")} variant="quiet" size="sm" />
          ) : (
            <Button size="sm" variant="quiet" icon="copy" onPress={() => void copy([comment])} data-testid="comment-copy">
              {t("comments.copy")}
            </Button>
          )}
        </div>
      ) : null}
      {toFix ? byHand : null}
      <ConfirmDialog
        isOpen={deleting !== null}
        onOpenChange={(isOpen) => (isOpen ? undefined : setDeleting(null))}
        title={t(deleting?.reply ? "comments.deleteReply.title" : "comments.delete.title")}
        confirmLabel={t(deleting?.reply ? "comments.deleteReply" : "comments.delete")}
        onConfirm={() => remove.mutate({ comment: comment.id, ...(deleting?.reply ? { reply: deleting.reply } : {}) }, { onSuccess: (gone) => (gone.reply === null ? comments?.close() : undefined) })}
      >
        <p>{t(deleting?.reply ? "comments.deleteReply.text" : "comments.delete.text")}</p>
      </ConfirmDialog>
    </div>
  );
}

function Lost({ error, again }: { error: unknown; again: () => void }) {
  const { t } = useI18n();
  return (
    <ProblemNotice error={error}>
      <Button size="sm" onPress={again} data-testid="comment-again">
        {t("common.retry")}
      </Button>
    </ProblemNotice>
  );
}

/** A thread without its comment: on its way, not readable, or deleted by somebody else, with what the person was writing in it. */
export function CommentAbsent({ id }: { id: string }) {
  const { t } = useI18n();
  const comments = useComments();
  const box = useRef<HTMLTextAreaElement>(null);
  const text = comments?.typed(id) ?? "";
  const copy = async () => {
    try {
      await navigator.clipboard.writeText(text);
      comments?.say(t("comments.copiedReply"));
    } catch {
      box.current?.select();
    }
  };
  if (!comments?.gone) return comments?.lost ? <Lost {...comments.lost} /> : <p className="muted">{t("common.loading")}</p>;
  return (
    <div className="comment-thread" data-testid="comment-gone">
      <p role="status">{t("comments.deleted")}</p>
      {text !== "" ? (
        <>
          <TextField className="field comment-box" value={text} isReadOnly>
            <Label className="field-label">{t("comments.unsent")}</Label>
            <TextArea ref={box} className="input textarea" rows={2} />
          </TextField>
          <div className="comment-actions">
            <Button size="sm" icon="copy" onPress={() => void copy()} data-testid="comment-copy-text">
              {t("comments.copyReply")}
            </Button>
          </div>
        </>
      ) : null}
    </div>
  );
}

/** A new comment: what it is about, and what should change. */
export function CommentComposer({ draft, hasPage }: { draft: Draft; /** The entry has a page of its own. */ hasPage: boolean }) {
  const { t } = useI18n();
  const comments = useComments();
  const { create } = useCommentWrites();
  const key = draftKey(draft);
  const text = comments?.typed(key) ?? "";
  const sending = comments?.sending(key) ?? false;
  const problem = comments?.refused(key) ?? null;
  const send = () => {
    if (sending || text.trim() === "") return;
    create.mutate({ draft, body: text.trim() }, { onSuccess: (comment) => comments?.choose(comment.id) });
  };
  return (
    <div className="comment-thread" data-testid="comment-composer">
      {draft.quote !== null ? <Quote>{draft.quote}</Quote> : <p className="comment-quote">{t(draft.path !== null ? "comments.about.field" : hasPage ? "comments.about.page" : "comments.about.entry")}</p>}
      <CommentBox label={t("comments.new.what")} value={text} onChange={(next) => comments?.type(key, next)} onSend={send} rows={3} disabled={sending} testId="comment-new" />
      {problem ? <ProblemNotice error={problem} /> : null}
      <div className="comment-actions">
        <Button size="sm" variant="primary" isDisabled={text.trim() === ""} onPress={send} data-testid="comment-send">
          {t("comments.write")}
        </Button>
        <Button
          size="sm"
          variant="quiet"
          onPress={() => {
            comments?.type(key, "");
            comments?.close();
          }}
          data-testid="comment-cancel"
        >
          {t("common.cancel")}
        </Button>
      </div>
    </div>
  );
}
