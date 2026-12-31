// A form while someone else has the edit lease (docs/spec/13-admin.md#edit-leases), for each form with a lease of its own:
// the entry's, a picture's text, and that of an entry made in the picker. It locks the form without losing a word (the
// field the person is writing in takes text until they leave it, and the session holds what is typed), asks about the lease as soon
// as something says that it went, and says who has it, where the person's words are, and how to go on.
import { useCallback, useEffect, useLayoutEffect, useRef, useState, type ReactNode } from "react";
import { throughAgent, useAdminClient } from "../app.js";
import { Icon } from "../components/icons.js";
import { Button, Notice } from "../components/ui.js";
import { useI18n } from "../i18n/i18n.js";
import type { AuthoringResult } from "@aronia-cms/client/authoring";
import { holderName, isWhole, othersLeases, type Lease, type LeaseState, type useLease } from "./lease.js";
import { looseConflict, pathLabel, useCopyUnsaved, type OpenForm } from "./leave.js";
import type { FormSaving } from "./saving.js";
import { pathOf } from "../model/patch.js";
import { isPerson, sameId } from "../model/review.js";
import { AUTOSAVE_DELAY_MS, EVENT_PAGES, FIRST_WAIT, LEASED, LONGEST_WAIT, type EditorSession } from "./session.js";

/** How often the last words of the person taken over from are looked for. */
const ARRIVING_READ_MS = 400;
/** How long a write may be on its way beyond when it goes at the latest: from someone who was typing, and from anyone. */
const TYPING_WAY_MS = 2000;
const ON_ITS_WAY_MS = 1000;
/** Words came, and no sign that they were the last (the tab closed, or they come from elsewhere): so long without more is enough. */
const QUIET_MS = 3000;
/** Nobody waits longer than this, whatever goes on being saved. */
const LONGEST_ARRIVING_MS = 8000;

/** When a layer's draft of the entry was last written, by whom, and which part of it (null: nothing is drafted there). */
type LastWrite = { at: string; by: string; locale: string | null } | null;

/** The last write in the form's layer. The entry's own time doesn't move for what a changeset has. */
async function lastWrite({ api, target }: Pick<EditorSession, "api" | "target">): Promise<LastWrite> {
  const { items } = await api.call("drafts.list", { entry: target.entry });
  const here = items.filter((d) => sameId(d.changeset?.id ?? null, target.changeset) && (d.locale === null || d.locale === target.locale));
  const newest = here.reduce<(typeof here)[number] | null>((a, b) => (a === null || Date.parse(b.updatedAt) > Date.parse(a.updatedAt) ? b : a), null);
  return newest && { at: newest.updatedAt, by: newest.updatedBy.id, locale: newest.locale };
}

/** Whether its writer said that this write was their last: they kept it in the history as written (`EditorSession.wroteLast`). */
async function wasLast({ api, target }: Pick<EditorSession, "api" | "target">, write: NonNullable<LastWrite>): Promise<boolean> {
  const { items } = await api.call("entries.versions", { entry: target.entry, kind: "checkpoint", limit: 10 });
  return items.some((v) => sameId(v.changeset, target.changeset) && v.locale === write.locale && v.actor.id === write.by && Date.parse(v.createdAt) >= Date.parse(write.at));
}

/**
 * Whether this person was the last to take the lease over in a layer the form has left. The entry's events say so: its leases
 * don't, once its changeset is published. (Taking it back is one too.)
 */
async function tookLast({ api, target, me }: Pick<EditorSession, "api" | "target" | "me">, layer: string | null, adminClient: string | null): Promise<boolean> {
  let cursor: string | null = null;
  for (let page = 0; page < EVENT_PAGES; page++) {
    const events: AuthoringResult<"entries.events"> = await api.call("entries.events", { entry: target.entry, limit: 100, ...(cursor === null ? {} : { cursor }) });
    const taken = events.items.find((e) => e.type === "draft.leaseTakenOver" && sameId(e.changeset ?? null, layer) && (e.payload["locale"] ?? null) === target.locale && (e.payload["field"] ?? null) === null);
    if (taken) return taken.actor !== null && isPerson(taken.actor, me, adminClient);
    cursor = events.next;
    if (cursor === null) break;
  }
  return false;
}

/**
 * How long after a takeover the other person's first words after it may still come, by when the draft was last saved (both the
 * host's times). While they type, a write goes at the latest so long after the one before it; after a pause it goes soon.
 * With none by then, there was nothing, or their browser is closed or offline. `own`: the person taking over saved it last.
 */
function mayStillCome(savedAt: string | null, takenAt: string, own: boolean): number {
  const next = savedAt === null || own ? 0 : LONGEST_WAIT * AUTOSAVE_DELAY_MS - Math.max(0, Date.parse(takenAt) - Date.parse(savedAt));
  return next > 0 ? next + TYPING_WAY_MS : FIRST_WAIT * AUTOSAVE_DELAY_MS + ON_ITS_WAY_MS;
}

/**
 * Waits until the last words of whoever was taken over from are read, eight seconds at most. `from`: when it was taken over, by the
 * host's clock. `claim`: it was one field, so their first write after that has all they typed there, whatever they go on writing elsewhere.
 */
export async function lastWordsOf(session: EditorSession, from: string, isOver: () => boolean, claim = false): Promise<void> {
  const start = Date.now();
  const pause = (ms: number) => new Promise<void>((resolve) => setTimeout(resolve, Math.max(0, ms)));
  /** An answer, or undefined where none comes in time: that holds nobody up. */
  const soon = <T,>(answer: Promise<T>) => Promise.race([answer.catch(() => undefined), pause(start + LONGEST_ARRIVING_MS - Date.now()).then(() => undefined)]);
  let seen: string | null = null;
  let seenAt = 0;
  while (Date.now() - start < LONGEST_ARRIVING_MS) {
    const write = await soon(lastWrite(session));
    if (isOver()) return;
    if (write && write.by !== session.me && Date.parse(write.at) > Date.parse(from)) {
      if (seen === null || (!claim && write.at !== seen)) {
        [seen, seenAt] = [write.at, Date.now()];
        // Shown as they come: at the limit there may be no time for the read after this.
        void session.reread();
      }
      if ((await soon(wasLast(session, { ...write, at: seen }))) || Date.now() - seenAt > QUIET_MS) break;
    } else {
      const { updatedAt } = session.sys;
      const wait = write === undefined ? mayStillCome(updatedAt, from, session.savedAt === updatedAt) : mayStillCome(write?.at ?? null, from, write?.by === session.me);
      if (Date.now() - start > wait) break;
    }
    await pause(ARRIVING_READ_MS);
    if (isOver()) return;
  }
  await soon(session.reread());
}

/** Whether someone else has the lease, or had it and words of the person's wait for their choice. */
export function isElsewhere(lease: LeaseState): boolean {
  return lease.status === "other" || lease.status === "takenOver" || lease.status === "free";
}

/** The path of the form's field an element is in. A formatted text is one field, with the components in it. */
export function fieldPathAt(at: Element): string | null {
  let row = at.closest("[data-path]");
  for (let around = row; around !== null; around = around.parentElement?.closest("[data-path]") ?? null) if (around.getAttribute("data-kind") === "richText") row = around;
  return row?.getAttribute("data-path") ?? null;
}

/**
 * Keeps the session as the lease says, and returns whether the form is read-only, with the lease as the form shows it: words
 * that were held for someone else wait for Take back, also once that person has left (`free`). `fieldAt` names the form's field an element
 * is in. `otherwise`: it is read-only for another reason.
 */
export function useLeased(session: EditorSession, own: LeaseState & Pick<ReturnType<typeof useLease>, "asks" | "check" | "takeOver">, otherwise: boolean, fieldAt: (at: Element) => string | null): { readOnly: boolean; lease: LeaseState; takeOver: () => Promise<void> } {
  const adminClient = useAdminClient();
  const { asks, status, check, takeOver: take } = own;
  const elsewhere = isElsewhere(own);
  // Taken over just now, from this holder: the form waits for their last words, so nobody writes over what is about to come.
  const [arriving, setArriving] = useState<Lease | null>(null);
  const began = useRef(false);
  /** When, by the host's clock. In another layer the lease starts anew, and their last words may be there already. */
  const tookAt = useRef<string | null>(null);
  /** Taken over here: whatever still comes from the other person, the person's own text stays in its field. */
  const tookOver = useRef(false);
  /** From whom, and whether the form went on in another layer since, where that person's form may ask for the lease first. */
  const tookFrom = useRef<Lease | null>(null);
  const [layer, setLayer] = useState(session.target.changeset);
  const [moved, setMoved] = useState<{ from: string | null } | null>(null);
  if (layer !== session.target.changeset) {
    setLayer(session.target.changeset);
    if (tookFrom.current !== null) setMoved({ from: layer });
  }
  const lastHeld = useRef<Lease | null>(null);
  if (status === "mine" && own.holder !== null) lastHeld.current = own.holder;
  // Once it went to someone else, the takeover is over.
  useEffect(() => {
    if (elsewhere && moved === null) tookFrom.current = null;
  }, [elsewhere, moved]);
  // And once the person stops editing: that gives the lease up, and someone else may have it before they edit again.
  useEffect(() => {
    if (asks) return;
    tookFrom.current = null;
    setMoved(null);
  }, [asks, moved]);
  const since = own.holder?.since ?? null;
  // Whatever becomes of the takeover and the reads, the wait ends.
  useEffect(() => {
    if (arriving === null) return;
    const timer = setTimeout(() => setArriving(null), LONGEST_ARRIVING_MS);
    return () => clearTimeout(timer);
  }, [arriving]);
  useEffect(() => {
    if (arriving === null) {
      began.current = false;
      tookAt.current = null;
      return;
    }
    if (status !== "mine" || since === null) {
      // The form is on its way to another layer, where the lease is asked for: the wait goes on there.
      if (moved !== null) return;
      // It went again, or there is no answer about it, or nothing to go by.
      if (began.current || status === "unavailable" || status === "mine") setArriving(null);
      return;
    }
    began.current = true;
    const from = (tookAt.current ??= since);
    let over = false;
    void lastWordsOf(session, from, () => over).then(() => {
      if (!over) setArriving(null);
    });
    return () => {
      over = true;
    };
  }, [arriving, status, since, moved, layer, session]);
  // The person chose to go on with their words.
  const [chosen, setChosen] = useState(false);
  useEffect(() => {
    if (elsewhere) setChosen(false);
  }, [elsewhere]);
  const last = useRef<LeaseState>(own);
  if (elsewhere) last.current = { status, holder: own.holder };
  const waits = !elsewhere && !chosen && session.takenOver && (session.dirty || session.heldAt().some((h) => h.refusal.reason === LEASED));
  const lease: LeaseState = arriving !== null ? { status: "arriving", holder: arriving } : !waits ? { status, holder: own.holder } : status === "mine" ? { status: "free", holder: last.current.holder } : last.current;
  const lost = !otherwise && (elsewhere || waits || arriving !== null);
  const readOnly = otherwise || lost;
  const told = useRef(false);
  const held = useRef(false);
  const where = useRef(fieldAt);
  where.current = fieldAt;
  // Before anything is drawn read-only: a text that turns read-only gives up the focus, which says where the person was.
  useLayoutEffect(() => {
    session.othersHold = (sys) => othersLeases(sys.leases, session.target, session.me, adminClient).some((l) => isWhole(l) && l.locale === session.target.locale);
    // Someone else's words that meet the person's in the field they are in never take its place under their hands.
    session.buffer.writingAt = (path) => {
      const at = document.activeElement;
      return tookOver.current || (at !== null && where.current(at) === path);
    };
  }, [session, adminClient]);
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
    const theirs = warnings.some((w) => w.code === "leasedBy") || refused.some((h) => h.refusal.reason === LEASED) || othersLeases(sys.leases, target, session.me, adminClient).some((l) => isWhole(l) && l.locale === target.locale);
    if (theirs) void check();
  }, [sys, warnings, refused]);
  // What was held because someone else had the lease goes again once the person has taken it back.
  useEffect(() => {
    if (chosen && status === "mine" && !lost && session.heldAt().some((h) => h.refusal.reason === LEASED)) void session.reread().then(() => session.retryHeld());
  }, [chosen, status, lost, session]);
  useEffect(() => {
    const onOnline = () => void session.keep();
    window.addEventListener("online", onOnline);
    return () => window.removeEventListener("online", onOnline);
  }, [session]);
  const takeOver = useCallback(async () => {
    setChosen(true);
    tookOver.current = true;
    if (isElsewhere(own) && own.holder !== null) {
      tookFrom.current = own.holder;
      // (Where the host refuses what they write now, nothing comes.)
      if (!session.refusesOthers) setArriving(own.holder);
    }
    if ((await take()) !== false) return;
    tookFrom.current = null;
    setChosen(false);
    setArriving(null);
  }, [take, session, own.status, own.holder]);
  // Both forms go to the shared draft when their changeset is published. Whoever took over keeps it there, unless it was
  // taken back, which this form may not have heard of.
  const { holder } = own;
  useEffect(() => {
    if (moved === null || holder === null || !sameId(holder.layer, layer) || (status !== "mine" && status !== "other")) return;
    const from = tookFrom.current?.actor;
    const lapsed = lastHeld.current === null || Date.parse(lastHeld.current.expiresAt) < Date.now();
    const over = () => {
      tookFrom.current = null;
      setMoved(null);
    };
    if (status === "mine" || lapsed || from?.kind !== holder.actor.kind || from.id !== holder.actor.id || from.client !== holder.actor.client) return over();
    let wanted = true;
    void tookLast(session, moved.from, adminClient)
      .catch(() => false)
      .then((mine) => {
        if (!wanted) return;
        over();
        if (!mine) return;
        setChosen(true);
        void take();
      });
    return () => {
      wanted = false;
    };
  }, [moved, layer, status, holder, take, session, adminClient]);
  return { readOnly: readOnly && (!told.current || session.readOnly), lease, takeOver };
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
  const held = session.heldAt();
  // (Words in a field someone else has claimed are said on the field.)
  const said = isElsewhere(lease) || (held.length > 0 && held.every((h) => session.isClaimed(pathOf(h.change))));
  return said && held.every((h) => h.refusal.reason === LEASED) && !session.conflictList().some(looseConflict);
}

/** Who has the lease, what happened to the person's words, and what they can do. Nothing while it is theirs. */
export function LeaseNotice({ lease, form, onTakeOver, testId, quiet = false }: { lease: LeaseState; form: OpenForm; onTakeOver: () => void; testId?: string; /** Another one says it aloud. */ quiet?: boolean }) {
  const { t, list } = useI18n();
  const adminClient = useAdminClient();
  const { session, model, type } = form;
  const waits = session.unsaved;
  const { copy, feedback, warning } = useCopyUnsaved(waits ? [form] : NONE);
  // Said aloud once for each thing that happens to the lease. What the words on the screen say after that changes as the person types.
  const spoken = useRef<{ title: string; text: string } | null>(null);
  if (lease.status === "arriving") {
    spoken.current = null;
    const from = lease.holder ? holderName(lease.holder, t, adminClient) : t("lease.someone");
    return (
      <div className="editor-note" role={quiet ? undefined : "status"} data-testid={testId === undefined ? "lease-arriving" : `${testId}-arriving`}>
        <Icon name="pencil" />
        <p className="editor-note-text">
          <strong className="editor-note-title">{t("lease.arriving.title", { name: from })}</strong>
          <span>{t("lease.arriving.text")}</span>
        </p>
      </div>
    );
  }
  if (!isElsewhere(lease)) {
    spoken.current = null;
    return null;
  }
  const other = lease.status === "other";
  const name = lease.holder ? holderName(lease.holder, t, adminClient) : t("lease.someone");
  const title = t(other ? "lease.other.title" : lease.status === "free" ? "lease.free.title" : "lease.taken.title", { name });
  const except = session.notInHistory.map((path) => pathLabel(model, type, session.values, session.buffer.shape, path));
  const text = !waits ? t(other ? "lease.other.text" : "lease.taken.text") : session.inHistory ? t("lease.words.kept") : except.length > 0 ? t("lease.words.partly", { fields: list(except) }) : t("lease.words.waiting");
  if (spoken.current?.title !== title) spoken.current = { title, text };
  return (
    <EditorNote
      agent={lease.holder ? throughAgent(lease.holder.actor, adminClient) : false}
      testId={testId ?? (other ? "lease-other" : "lease-taken")}
      aloud={quiet ? null : `${spoken.current.title}. ${spoken.current.text}`}
      title={title}
      text={text}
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
function EditorNote({ agent, title, text, more, action, testId, aloud }: { agent: boolean; title: string; text: string; more: ReactNode; action: ReactNode; testId: string; aloud: string | null }) {
  const says = aloud === null ? null : (
    <span role="alert" className="visually-hidden">
      {aloud}
    </span>
  );
  if (!agent) {
    return (
      <Notice tone="warning" testId={testId} title={title}>
        {says}
        <p>{text}</p>
        {more}
        <div className="buttons">{action}</div>
      </Notice>
    );
  }
  return (
    <div className="editor-note" data-testid={testId}>
      {says}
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
