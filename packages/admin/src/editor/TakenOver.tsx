// A form while someone else has the edit lease (docs/spec/13-admin.md#edit-leases), for each form with a lease of its own:
// the entry's, a picture's text, and that of an entry made in the picker. It locks the form without losing a word (the
// field the person is writing in takes text until they leave it, and the session holds what is typed), asks about the lease as soon
// as something says that it went, and says who has it, where the person's words are, and how to go on.
import { useEffect, useLayoutEffect, useRef, type ReactNode } from "react";
import { throughAgent, useAdminClient } from "../app.js";
import { Icon } from "../components/icons.js";
import { Button, Notice } from "../components/ui.js";
import { useI18n } from "../i18n/i18n.js";
import { holderName, othersLeases, type LeaseState } from "./lease.js";
import { looseConflict, useCopyUnsaved, type OpenForm } from "./leave.js";
import type { FormSaving } from "./saving.js";
import { LEASED, type EditorSession } from "./session.js";

/** Whether someone else has the lease. */
export function isElsewhere(lease: LeaseState): boolean {
  return lease.status === "other" || lease.status === "takenOver";
}

/** The path of the form's field an element is in. A formatted text is one field, with the components in it. */
export function fieldPathAt(at: Element): string | null {
  let row = at.closest("[data-path]");
  for (let around = row; around !== null; around = around.parentElement?.closest("[data-path]") ?? null) if (around.getAttribute("data-kind") === "richText") row = around;
  return row?.getAttribute("data-path") ?? null;
}

/**
 * Keeps the session as the lease says, and returns whether the form is read-only. `fieldAt` names the form's field an element
 * is in. `otherwise`: it is read-only for another reason.
 */
export function useLeased(session: EditorSession, lease: LeaseState & { check: () => Promise<void> }, otherwise: boolean, fieldAt: (at: Element) => string | null): boolean {
  const adminClient = useAdminClient();
  const lost = !otherwise && isElsewhere(lease);
  const readOnly = otherwise || lost;
  const told = useRef(false);
  const held = useRef(false);
  const where = useRef(fieldAt);
  where.current = fieldAt;
  const { status, check } = lease;
  // Before anything is drawn read-only: a text that turns read-only gives up the focus, which says where the person was.
  useLayoutEffect(() => {
    const writing = told.current && !session.readOnly && (held.current || session.typed);
    const at = document.activeElement;
    told.current = true;
    held.current = status === "mine";
    session.setReadOnly(readOnly, lost ? { at: writing && at !== null ? where.current(at) : null } : null);
  }, [session, readOnly, lost, status]);

  const { goesOn } = session;
  useEffect(() => {
    if (goesOn === null) return;
    let timer: ReturnType<typeof setTimeout> | undefined;
    let pressed = false;
    const settle = () => {
      clearTimeout(timer);
      // Once the focus is where it goes, and what the field writes as it is left is in. Not during a press: what the
      // notice then says could move the button from under the pointer, and the press would do nothing.
      if (pressed) return;
      timer = setTimeout(() => {
        const at = document.activeElement;
        if (at === null || where.current(at) !== goesOn) session.leaveField();
      }, 0);
    };
    const onDown = () => {
      pressed = true;
    };
    const onUp = () => {
      pressed = false;
      settle();
    };
    document.addEventListener("focusout", settle);
    document.addEventListener("pointerdown", onDown, true);
    document.addEventListener("pointerup", onUp, true);
    document.addEventListener("pointercancel", onUp, true);
    return () => {
      clearTimeout(timer);
      document.removeEventListener("focusout", settle);
      document.removeEventListener("pointerdown", onDown, true);
      document.removeEventListener("pointerup", onUp, true);
      document.removeEventListener("pointercancel", onUp, true);
    };
  }, [session, goesOn]);

  // A write's answer, its refusal and every read say who has the lease, sooner than its next renewal.
  const { sys, warnings, target } = session;
  const refused = session.buffer.held;
  useEffect(() => {
    if (status !== "mine") return;
    const theirs = warnings.some((w) => w.code === "leasedBy") || refused.some((h) => h.refusal.reason === LEASED) || othersLeases(sys.leases, target, session.me, adminClient).some((l) => l.locale === target.locale);
    if (theirs) void check();
  }, [sys, warnings, refused]);
  // What was held because someone else had the lease goes again once it is the person's.
  useEffect(() => {
    if (status === "mine" && session.heldAt().some((h) => h.refusal.reason === LEASED)) void session.reread().then(() => session.retryHeld());
  }, [status, session]);
  useEffect(() => {
    const onOnline = () => void session.keep();
    window.addEventListener("online", onOnline);
    return () => window.removeEventListener("online", onOnline);
  }, [session]);
  return readOnly && (!told.current || session.readOnly);
}

/** Written at once as the tab is hidden or closes: the timer may not get its second. */
export function useLastWords(saving: FormSaving): void {
  useEffect(() => {
    const onHide = () => {
      if (document.visibilityState === "hidden") void saving.flushLeaving();
    };
    const onGone = () => saving.lastWords();
    document.addEventListener("visibilitychange", onHide);
    window.addEventListener("pagehide", onGone);
    return () => {
      document.removeEventListener("visibilitychange", onHide);
      window.removeEventListener("pagehide", onGone);
    };
  }, [saving]);
}

/** Whether the notice about the lease says all there is to say about what isn't saved. */
export function saysWhatWaits(lease: LeaseState, session: EditorSession): boolean {
  return isElsewhere(lease) && session.heldAt().every((h) => h.refusal.reason === LEASED) && !session.conflictList().some(looseConflict);
}

/** Who has the lease, what happened to the person's words, and what they can do. Nothing while it is theirs. */
export function LeaseNotice({ lease, form, onTakeOver, testId, quiet = false }: { lease: LeaseState; form: OpenForm; onTakeOver: () => void; testId?: string; /** Another one says it aloud. */ quiet?: boolean }) {
  const { t } = useI18n();
  const adminClient = useAdminClient();
  const { session } = form;
  const waits = session.unsaved;
  const { copy, feedback, warning } = useCopyUnsaved(waits ? [form] : NONE);
  if (!isElsewhere(lease)) return null;
  const other = lease.status === "other";
  const name = lease.holder ? holderName(lease.holder, t, adminClient) : t("lease.someone");
  return (
    <EditorNote
      agent={lease.holder ? throughAgent(lease.holder.actor, adminClient) : false}
      testId={testId ?? (other ? "lease-other" : "lease-taken")}
      role={quiet ? undefined : "alert"}
      title={t(other ? "lease.other.title" : "lease.taken.title", { name })}
      text={t(waits ? (session.inHistory ? "lease.words.kept" : "lease.words.waiting") : other ? "lease.other.text" : "lease.taken.text")}
      more={
        waits ? (
          <>
            {warning}
            {feedback}
          </>
        ) : null
      }
      action={
        <>
          <Button variant="primary" size="sm" onPress={onTakeOver}>
            {t(other ? "lease.takeOver" : "lease.takeBack")}
          </Button>
          {waits ? (
            <Button size="sm" onPress={() => void copy()}>
              {t("editor.leave.copy")}
            </Button>
          ) : null}
          {session.heldAt().length > 0 || session.buffer.dirty ? (
            <Button
              size="sm"
              variant="quiet"
              onPress={() => {
                session.leaveField();
                // What was typed last is held with the rest first.
                void session.flush().then(() => {
                  session.discardHeld();
                  void session.reread();
                });
              }}
            >
              {t("refused.discardAll")}
            </Button>
          ) : null}
        </>
      }
    />
  );
}

const NONE: readonly OpenForm[] = [];

/** A note about someone else's work here: a person's as an attention notice; an agent's neutral, its spark and name carrying it (13, Look and layout). */
function EditorNote({ agent, title, text, more, action, testId, role }: { agent: boolean; title: string; text: string; more: ReactNode; action: ReactNode; testId: string; role: "alert" | undefined }) {
  if (!agent) {
    return (
      <Notice tone="warning" role={role} testId={testId} title={title}>
        <p>{text}</p>
        {more}
        <div className="buttons">{action}</div>
      </Notice>
    );
  }
  return (
    <div className="editor-note" role={role} data-testid={testId}>
      <Icon name="spark" className="agent-spark" />
      <div className="editor-note-text">
        <p className="editor-note-title">{title}</p>
        <p>{text}</p>
        {more}
      </div>
      <div className="buttons">{action}</div>
    </div>
  );
}
