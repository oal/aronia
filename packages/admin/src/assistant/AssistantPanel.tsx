// The assistant's panel (docs/spec/13-admin.md#the-assistant-m22): what the frame's Assistant tab shows. The conversation is a log
// of the person's messages, the assistant's text as it streams, its tool calls as rows, a confirmation as a card; the
// changeset shows as a card at the top once there is one. The box takes Enter to send and Shift+Enter for a new line,
// and Stop while a turn runs. The panel is drawn from the tab's assistant (AssistantProvider), so the full-screen preview
// draws it too (M22-C, `variant="window"`: a small window over the site's corner, moved to the other side and folded
// from its head, a sheet at the bottom on a phone). Since M22-C: **Point** (where a page with a preview offers a pointer)
// and the pointed element as a chip above the box, sent with the next message; and, on a new conversation, **Work in**
// an open changeset the person chooses instead of a new one.
import { useQuery, useQueryClient } from "@tanstack/react-query";
import { useRouterState } from "@tanstack/react-router";
import { useEffect, useId, useLayoutEffect, useRef, useState, type FormEvent, type KeyboardEvent, type ReactNode } from "react";
import { Button as AriaButton, Dialog, Heading, Modal, ModalOverlay } from "react-aria-components";
import { mayRun, useAccess, useApp, useSite, useWorkingIn, type ChangesetRecord } from "../app.js";
import { dryRunOutdated } from "../api.js";
import { Icon } from "../components/icons.js";
import { ProblemNotice, Loading } from "../components/Problem.js";
import { refreshAfterChange } from "../components/refresh.js";
import { Button, Notice, SelectField } from "../components/ui.js";
import { usePersonName } from "../components/PersonMenu.js";
import { hereInAdmin } from "../editor/preview/fullScreen.js";
import { useI18n } from "../i18n/i18n.js";
import { FINISHED_STATES } from "../model/workingIn.js";
import { changesetTitle } from "../model/review.js";
import { useAssistant, useAssistantIfAny, type AssistantApi } from "./AssistantProvider.js";
import { pointedContext, type Pointed, type Pointer } from "./pointing.js";
import { endWorthSaying, transcript, withAnswered, type Item, type PointedLabel } from "./conversation.js";
import { AssistantText, ChangesetCard, ConfirmCard, PersonMessage, PointedChip, StoppedNotice, stoppedWords, ToolRow, turnEndWords, TurnEndNotice, TurnProblem } from "./parts.js";
import type { JsonObject } from "./wire.js";

/** The Assistant button in the full-screen preview's bar (M22-C), for whoever may use the assistant on a host that has it on. */
export function AssistantButton() {
  const { t } = useI18n();
  const assistant = useAssistantIfAny();
  if (!assistant?.available) return null;
  return (
    <button
      ref={assistant.opener}
      type="button"
      className="assistant-button"
      aria-expanded={assistant.open}
      aria-controls={assistant.open ? "assistant-panel" : undefined}
      onClick={() => assistant.setOpen(!assistant.open)}
      data-testid="assistant-button"
    >
      <Icon name="spark" />
      <span className="assistant-button-label">{t("assistant.open")}</span>
    </button>
  );
}

/** Today in the person's time zone (YYYY-MM-DD) and the zone's name. */
function today(): { today: string; timeZone: string } {
  const timeZone = Intl.DateTimeFormat().resolvedOptions().timeZone;
  const parts = new Intl.DateTimeFormat("en-CA", { timeZone, year: "numeric", month: "2-digit", day: "2-digit" }).format(new Date());
  return { today: parts, timeZone };
}

/**
 * What the person is looking at, for each turn (08: context from the admin), as structured data: the route, the open
 * entry (id, type, locale and layer), the site, the layer the tab works in, the person's name and the admin's language,
 * the date and time zone. `extra` is what a host page adds (the full-screen preview's page and layer, M22-C), and what
 * was pointed at goes as `pointed`: its entry, locale, path and layer only (the host reads the rest).
 */
export function useTurnContext(extra?: JsonObject): () => JsonObject {
  const { lang } = useI18n();
  const { name } = usePersonName();
  // The site chosen in the switcher; none under All sites (the open entry and the page say where).
  const chosen = useSite();
  const site = chosen.allSites ? null : chosen.site;
  const { changeset } = useWorkingIn();
  const { focus, pointed } = useAssistant();
  const pathname = useRouterState({ select: (s) => s.location.pathname });
  const latest = useRef<() => JsonObject>(() => ({}));
  latest.current = () => {
    const here = hereInAdmin(pathname);
    const context: JsonObject = { route: `/admin${here === "/" ? "/" : here}`, language: lang, ...today() };
    if (name) context["person"] = name;
    if (site) context["site"] = site;
    // The open entry's layer when there is one (its shared draft is "shared" even while the tab works in a changeset).
    context["layer"] = focus ? (focus.changeset ?? "shared") : (changeset ?? "shared");
    if (focus) {
      context["entry"] = focus.entry;
      if (focus.type) context["type"] = focus.type;
      if (focus.locale) context["locale"] = focus.locale;
    }
    const out: JsonObject = { ...context, ...(extra ?? {}) };
    if (pointed) out["pointed"] = pointedContext(pointed);
    return out;
  };
  return () => latest.current();
}

/** The log's items, the kept transcript then the live turn's. */
function useItems(assistant: AssistantApi): { items: Item[]; person: string | null; personPointed: PointedLabel | null; liveItems: Item[] } {
  const { conversation, live } = assistant;
  const items = withAnswered(transcript(conversation.messages, conversation.pending), live);
  return { items, person: live?.person ?? null, personPointed: live?.pointed ?? null, liveItems: live?.items ?? [] };
}

interface PanelPlace {
  variant: "tab" | "window";
  context?: JsonObject;
  banner?: ReactNode;
  /** New conversation left a changeset that takes no more changes (abandoned there, or finished before). */
  onFinished?: (changeset: string) => void;
  /** Whether the frame shows its tab: the panel is kept while it doesn't, out of sight and silent. */
  shown?: boolean;
  /** Escape in the frame's tab: the frame closes its panel (the window closes itself). */
  onClose?: () => void;
}

/** The panel: the window while it is open, the tab from when it is first shown. `variant` is where it is drawn: the frame's Assistant tab, or a window over full screen (M22-C). */
export function AssistantPanel({ variant, context, banner = null, onFinished, shown = true, onClose }: PanelPlace) {
  const assistant = useAssistantIfAny();
  if (!assistant?.available || (variant === "window" && !assistant.open)) return null;
  return <PanelBody assistant={assistant} active={shown && assistant.open} variant={variant} context={context} banner={banner} onFinished={onFinished} onClose={onClose} />;
}

function PanelBody({ assistant, active, variant, context, banner, onFinished, onClose }: { assistant: AssistantApi; active: boolean; variant: "tab" | "window"; onClose: (() => void) | undefined; context: JsonObject | undefined; banner: ReactNode; onFinished: ((changeset: string) => void) | undefined }) {
  const { t } = useI18n();
  const titleId = useId();
  const box = useRef<HTMLTextAreaElement>(null);
  const log = useRef<HTMLDivElement>(null);
  const [newOpen, setNewOpen] = useState(false);
  const contextOf = useTurnContext(context);
  const { conversation, running, state } = assistant;
  const { items, person, personPointed, liveItems } = useItems(assistant);
  const changeset = conversation.changeset;
  const empty = items.length === 0 && person === null && liveItems.length === 0;
  const off = state !== undefined && !state.on;
  const spent = state?.budget !== null && state?.budget !== undefined && state.budget.remaining <= 0;
  // A confirmation waiting for its answer (not while the answer's turn runs: then the box takes typing, Send waits).
  const waiting = conversation.pending !== null && !running;
  const blocked = off || spent || waiting;
  const notice = useRef<HTMLDivElement>(null);
  const returnFocus = useRef(false);
  const [said, setSaid] = useState("");
  const { pointer, pointed } = assistant;
  const pointing = pointer?.pointing === true;
  // The window over the full screen (M22-C): its side and whether it is folded, remembered per browser.
  const [place, setPlace] = useState(readWindowPlace);
  const folded = variant === "window" && place.folded;
  const placeWindow = (next: WindowPlace) => {
    setPlace(next);
    writeWindowPlace(next);
  };

  // Each showing moves focus to the box (to the card when a confirmation waits; to the notice when the assistant is off or
  // the budget spent). Only when the person opened it: remembered from their last visit, passed with the arrow keys, or
  // drawn anew over the full-screen preview, it leaves the focus where it is.
  const { opened } = assistant;
  const card = useRef<HTMLHeadingElement>(null);
  // A confirmation takes the focus when it comes while the panel shows, or when the person opened the panel to it.
  const asksAnew = useRef(false);
  const following = useRef(true);
  useLayoutEffect(() => {
    if (!active) return;
    const takes = opened.current;
    opened.current = false;
    asksAnew.current = takes;
    if (takes) (card.current ?? (box.current?.disabled ? notice.current : box.current))?.focus();
    return () => {
      // Out of sight: nothing here takes the focus or says anything until it shows again.
      asksAnew.current = false;
      returnFocus.current = false;
      setNewOpen(false);
      setSaid("");
    };
  }, [active, opened]);
  // Something pointed at on the page: the chip shows above the box, and the focus comes back to the box to ask about it.
  // Pointing ended without one (Stop pointing, Escape): back to the box too, unless the person went elsewhere.
  const activeNow = useRef(active);
  activeNow.current = active;
  const pointedKey = pointed ? `${pointed.entry}|${pointed.locale ?? ""}|${pointed.path}` : null;
  useEffect(() => {
    if (activeNow.current && pointedKey !== null && box.current && !box.current.disabled) box.current.focus();
  }, [pointedKey]);
  const wasPointing = useRef(pointing);
  useEffect(() => {
    const ended = wasPointing.current && !pointing;
    wasPointing.current = pointing;
    if (!ended || !activeNow.current) return;
    const at = document.activeElement;
    if ((at === null || at === document.body || at instanceof HTMLIFrameElement) && box.current && !box.current.disabled) box.current.focus();
  }, [pointing]);
  // Off or spent while the box had the focus (or nothing had): the notice that says why takes it, so it isn't lost.
  if (running && active) asksAnew.current = true;
  const stateBlocked = off || spent;
  const wasStateBlocked = useRef(false);
  useLayoutEffect(() => {
    if (activeNow.current && stateBlocked && !wasStateBlocked.current) {
      const at = document.activeElement;
      if (at === box.current || (asksAnew.current && (at === null || at === document.body))) notice.current?.focus();
    }
    wasStateBlocked.current = stateBlocked;
  }, [stateBlocked]);
  // After Apply or Don't the card goes: focus back to the box once it takes it.
  useLayoutEffect(() => {
    if (returnFocus.current && box.current && !box.current.disabled) {
      returnFocus.current = false;
      box.current.focus();
    } else if (returnFocus.current && !waiting && stateBlocked) {
      // Answered with the budget spent: the box stays closed, so the notice that says why takes it.
      returnFocus.current = false;
      notice.current?.focus();
    }
  });
  // What a folded window would hide: a question that waits, or a message that came to nothing.
  const asksFor = !folded || running ? null : conversation.pending ? t("assistant.tool.waiting") : assistant.problem || assistant.stopped || assistant.unsaved || endWorthSaying(conversation.end) ? t("editor.save.attention") : null;
  // Said once when a turn ends, not word by word (the log itself isn't live): the answer's last text, or how the turn
  // ended instead. A refusal says itself (an alert), and so does a confirmation (its card takes the focus).
  // Out of sight the frame says it (Shell.tsx).
  const wasRunning = useRef(running);
  const lastText = [...items].reverse().find((item) => item.kind === "text");
  useEffect(() => {
    if (!active) setSaid("");
    else if (wasRunning.current && !running) {
      // New conversation, or signing out, left nothing to say.
      if (assistant.problem || assistant.unsaved || (conversation.messages.length === 0 && !assistant.stopped && conversation.end === null) || (conversation.pending && !assistant.stopped)) setSaid("");
      else if (assistant.stopped) setSaid(stoppedWords(assistant.stopped, t));
      else if (endWorthSaying(conversation.end)) setSaid(turnEndWords(conversation.end, t));
      else setSaid(lastText?.kind === "text" ? `${t("assistant.answered")} ${lastText.text}` : t("assistant.answered"));
    }
    else if (running) setSaid("");
    wasRunning.current = running;
  }, [active, running, lastText, assistant.problem, assistant.unsaved, assistant.stopped, conversation.pending, conversation.end, t]);
  // However the panel closes (its button, the bar's), pointing ends with it: the next click on the page is the page's.
  const pointerNow = useRef(pointer);
  pointerNow.current = pointer;
  useEffect(
    () => () => {
      if (active && pointerNow.current?.pointing) pointerNow.current.stop();
    },
    [active],
  );
  // The log follows what comes in, unless the person scrolled up to read; where they were is kept while it is hidden.
  const readAt = useRef(0);
  const shownBefore = useRef(false);
  useLayoutEffect(() => {
    const el = log.current;
    if (el && active) {
      if (following.current) el.scrollTop = el.scrollHeight;
      else if (!shownBefore.current) el.scrollTop = readAt.current;
    }
    // A turn that ends out of sight is what the person comes back to.
    if (!active && running) following.current = true;
    shownBefore.current = active;
  });

  const close = onClose ?? (() => assistant.setOpen(false));
  const onKeyDown = (event: KeyboardEvent<HTMLElement>) => {
    if (event.key === "Escape" && !event.defaultPrevented && !newOpen) {
      event.preventDefault();
      // Escape ends pointing first, then closes the panel.
      if (pointing) pointer?.stop();
      else close();
    }
  };
  const submit = (event?: FormEvent) => {
    event?.preventDefault();
    if (running || blocked || assistant.draft.trim().length === 0) return;
    following.current = true;
    void assistant.send(assistant.draft, contextOf());
  };
  const onBoxKey = (event: KeyboardEvent<HTMLTextAreaElement>) => {
    if (event.key === "Enter" && !event.shiftKey && !event.nativeEvent.isComposing) {
      event.preventDefault();
      submit();
    }
  };
  const clearPointed = () => {
    assistant.setPointed(null);
    box.current?.focus();
  };
  const startNew = () => {
    // A changeset the person chose to work in is theirs: it is left as it is.
    if (changeset !== null && !conversation.chosen) setNewOpen(true);
    else assistant.reset();
  };
  // The frame's panel is the landmark in the frame; over the full screen the window is its own.
  const Root = variant === "window" ? "aside" : "div";
  const models = state?.models ?? assistant.config?.models ?? [];
  const budget = state?.budget ?? null;
  return (
    <Root
      id="assistant-panel"
      className="assistant"
      data-variant={variant}
      data-side={variant === "window" ? place.side : undefined}
      data-folded={folded ? "true" : undefined}
      data-pointing={pointing ? "true" : undefined}
      {...(variant === "window" ? { "aria-labelledby": titleId } : {})}
      onKeyDown={onKeyDown}
      data-testid="assistant-panel"
    >
      <header className="assistant-head">
        {/* In the frame its tab names it. */}
        {variant === "window" ? (
          <h2 id={titleId} className="assistant-title">
            <Icon name="spark" />
            {t("assistant.title")}
          </h2>
        ) : null}
        <div className="assistant-head-actions">
          {folded ? null : variant === "window" ? (
            // The window is narrow: New conversation by its icon, named.
            <Button variant="quiet" size="sm" icon="plus" aria-label={t("assistant.new")} onPress={startNew} isDisabled={empty && (changeset === null || conversation.chosen === true)} data-testid="assistant-new" />
          ) : (
            <Button variant="quiet" size="sm" icon="plus" onPress={startNew} isDisabled={empty && (changeset === null || conversation.chosen === true)} data-testid="assistant-new">
              {t("assistant.new")}
            </Button>
          )}
          {variant === "window" ? (
            <>
              <AriaButton
                className="icon-button assistant-window-side"
                aria-label={place.side === "right" ? t("assistant.window.left") : t("assistant.window.right")}
                onPress={() => placeWindow({ ...place, side: place.side === "right" ? "left" : "right" })}
                data-testid="assistant-side"
              >
                <Icon name="swap" />
              </AriaButton>
              <AriaButton
                className="icon-button"
                aria-label={folded ? t("assistant.window.unfold") : t("assistant.window.fold")}
                aria-expanded={!folded}
                onPress={() => placeWindow({ ...place, folded: !folded })}
                data-testid="assistant-fold"
              >
                <Icon name={folded ? "chevronUp" : "chevronDown"} />
              </AriaButton>
              <AriaButton className="icon-button" aria-label={t("assistant.close")} onPress={close} data-testid="assistant-close">
                <Icon name="close" />
              </AriaButton>
            </>
          ) : null}
        </div>
      </header>
      <div className="assistant-status visually-hidden" role="status" data-testid="assistant-status">
        {said || asksFor}
      </div>
      {asksFor !== null ? (
        <p className="assistant-folded-note" data-testid="assistant-folded-note" aria-hidden="true">
          <Icon name="alert" />
          {asksFor}
        </p>
      ) : null}
      {folded ? (
        pointing ? (
          <div className="assistant-compose">
            <PointingHint pointer={pointer!} />
          </div>
        ) : null
      ) : (
        <>
      {changeset ? <ChangesetCard id={changeset.id} title={changeset.title} /> : null}
      <SwitchOffer assistant={assistant} showing={typeof context?.["layer"] === "string" ? context["layer"] : null} />
      {banner}
      <div
        ref={log}
        className="assistant-log"
        role="log"
        aria-live="off"
        aria-label={t("assistant.log")}
        aria-busy={running}
        tabIndex={0}
        onScroll={(e) => {
          if (!active) return;
          const el = e.currentTarget;
          readAt.current = el.scrollTop;
          following.current = el.scrollHeight - el.scrollTop - el.clientHeight < 40;
        }}
        data-testid="assistant-log"
      >
        {empty ? (
          <div className="assistant-welcome">
            <p className="assistant-welcome-title">{t("assistant.welcome.title")}</p>
            <p>{t("assistant.welcome.text")}</p>
            {models.length > 1 ? (
              <SelectField
                label={t("assistant.model")}
                value={conversation.model ?? state?.defaultModel ?? models[0]!}
                onChange={(model) => assistant.setModel(model)}
                options={models.map((m) => ({ id: m, label: m }))}
              />
            ) : null}
            <WorkInChoice assistant={assistant} />
          </div>
        ) : null}
        {items.map((item) => (
          <LogItem key={item.key} item={item} changeset={changeset?.id ?? null} />
        ))}
        {person !== null ? <PersonMessage text={person} pointed={personPointed} /> : null}
        {liveItems.map((item, i) => (
          <LogItem key={item.key} item={item} changeset={changeset?.id ?? null} streaming={running && i === liveItems.length - 1} />
        ))}
        {running && liveItems.length === 0 ? (
          <p className="assistant-thinking" data-testid="assistant-thinking">
            <span className="spinner" aria-hidden="true" />
            {t("assistant.thinking")}
          </p>
        ) : null}
        {conversation.pending && !running ? (
          <ConfirmCard
            pending={conversation.pending}
            changeset={changeset?.id ?? null}
            busy={running}
            headingRef={card}
            autoFocus={active && asksAnew.current}
            onAnswer={(apply) => {
              returnFocus.current = true;
              void assistant.answer(apply);
            }}
          />
        ) : null}
        {endWorthSaying(conversation.end) && !running ? <TurnEndNotice end={conversation.end} /> : null}
        {assistant.stopped && !running ? <StoppedNotice stopped={assistant.stopped} changeset={changeset?.id ?? null} /> : null}
        {assistant.problem && !running ? <TurnProblem error={assistant.problem} onNewConversation={startNew} /> : null}
      </div>
      {off || spent ? (
        <div ref={notice} tabIndex={-1} className="assistant-notice-focus" data-testid="assistant-blocked">
          {off ? (
            <Notice tone="warning" title={t("assistant.off.title")} testId="assistant-off">
              <p>{t("assistant.off.text")}</p>
              {state?.off ? <p className="notice-hint">{state.off}</p> : null}
            </Notice>
          ) : (
            <Notice tone="warning" title={t("assistant.budget.spentTitle")} testId="assistant-spent">
              <p>{t("assistant.budget.spent")}</p>
            </Notice>
          )}
        </div>
      ) : null}
      {assistant.stateError ? <ProblemNotice error={assistant.stateError} /> : null}
      {assistant.unsaved && pointed !== null ? (
        <Notice tone="warning" role="alert" testId="assistant-unsaved">
          <p>{t("assistant.point.unsaved", { title: pointed.title ?? t("assistant.point.something") })}</p>
        </Notice>
      ) : null}
      <form className="assistant-compose" onSubmit={submit}>
        {pointer !== null || pointed !== null ? <PointRow pointer={pointer} pointed={pointed} onClear={clearPointed} /> : null}
        <label className="visually-hidden" htmlFor={`${titleId}-box`}>
          {t("assistant.message")}
        </label>
        <div className="assistant-field">
          <textarea
            ref={box}
            id={`${titleId}-box`}
            className="assistant-box"
            rows={3}
            value={assistant.draft}
            placeholder={waiting ? t("assistant.answerFirst") : t(pointed !== null ? "assistant.placeholderPointed" : "assistant.placeholder")}
            onChange={(e) => assistant.setDraft(e.target.value)}
            onKeyDown={onBoxKey}
            disabled={blocked}
            aria-describedby={`${titleId}-keys`}
            data-testid="assistant-box"
          />
          {running ? (
            <Button icon="close" className="assistant-send" onPress={assistant.stop} data-testid="assistant-stop">
              <span className="visually-hidden">{t("assistant.stop")}</span>
            </Button>
          ) : (
            <Button variant="primary" icon="arrowUp" className="assistant-send" type="submit" isDisabled={blocked || assistant.draft.trim().length === 0} data-testid="assistant-send">
              <span className="visually-hidden">{t("assistant.send")}</span>
            </Button>
          )}
        </div>
        <span id={`${titleId}-keys`} className="assistant-keys">
          {budget && !spent ? t("assistant.budget.left", { percent: Math.max(0, Math.min(100, Math.round((budget.remaining / Math.max(1, budget.daily)) * 100))) }) : t("assistant.keys")}
        </span>
      </form>
        </>
      )}
      {newOpen && changeset ? (
        <NewConversationDialog
          changeset={changeset.id}
          onClose={() => setNewOpen(false)}
          onDone={(finished) => {
            setNewOpen(false);
            if (finished) onFinished?.(changeset.id);
            assistant.reset();
            box.current?.focus();
          }}
        />
      ) : null}
    </Root>
  );
}

/** Where the window over the full-screen preview sits (M22-C), remembered per browser. */
export interface WindowPlace {
  side: "right" | "left";
  folded: boolean;
}

export const WINDOW_KEY = "aronia:assistant-window";

function readWindowPlace(): WindowPlace {
  try {
    const kept = localStorage.getItem(WINDOW_KEY) ?? "";
    return { side: kept.includes("left") ? "left" : "right", folded: kept.includes("folded") };
  } catch {
    return { side: "right", folded: false };
  }
}

function writeWindowPlace(place: WindowPlace): void {
  try {
    if (place.side === "right" && !place.folded) localStorage.removeItem(WINDOW_KEY);
    else localStorage.setItem(WINDOW_KEY, [place.side, ...(place.folded ? ["folded"] : [])].join(" "));
  } catch {
    // Without storage the place lasts as long as the page.
  }
}

/** While pointing: what to do on the page, and the way to stop. */
function PointingHint({ pointer }: { pointer: Pointer }) {
  const { t } = useI18n();
  const stop = useRef<HTMLButtonElement>(null);
  // The Point button it replaces had the focus: Stop pointing takes it (Escape there stops too).
  useEffect(() => {
    const active = document.activeElement;
    if (active === null || active === document.body || active.closest("#assistant-panel") !== null) stop.current?.focus();
  }, []);
  return (
    <div className="assistant-pointing" data-testid="assistant-pointing">
      <Icon name="point" />
      {/* The live region holds the words only; the button beside it isn't read out as part of the status. */}
      <span className="assistant-pointing-text" role="status">
        {t("assistant.point.hint")}
      </span>
      <Button ref={stop} size="sm" variant="quiet" onPress={pointer.stop} data-testid="assistant-point-stop">
        {t("assistant.point.stop")}
      </Button>
    </div>
  );
}

/**
 * Point (M22-C): starts pointing on the page a preview shows (the overlay outlines regions, the next click is the
 * element), says how while it is on, and says when the page can't be pointed at; then the element as a chip, removable.
 */
function PointRow({ pointer, pointed, onClear }: { pointer: Pointer | null; pointed: Pointed | null; onClear: () => void }) {
  const { t } = useI18n();
  const hintId = useId();
  if (pointer?.pointing) return <PointingHint pointer={pointer} />;
  return (
    <div className="assistant-point-row">
      {pointed ? <PointedChip pointed={pointed} onClear={onClear} /> : null}
      {pointer ? (
        <>
          <Button size="sm" variant="quiet" icon="point" onPress={pointer.start} isDisabled={!pointer.can} {...(pointer.can ? {} : { "aria-describedby": hintId })} data-testid="assistant-point">
            {pointed ? t("assistant.point.again") : t("assistant.point.start")}
          </Button>
          {pointer.can ? null : (
            <span id={hintId} className="assistant-point-cant" data-testid="assistant-point-cant">
              {t("assistant.point.cant")}
            </span>
          )}
        </>
      ) : null}
    </div>
  );
}

/**
 * Work in (M22-C), on a conversation that hasn't asked anything yet: a new changeset (the default) or an open one the
 * person may write to (`changesets.list`), with what choosing one does. The host checks the choice on every write.
 */
function WorkInChoice({ assistant }: { assistant: AssistantApi }) {
  const i18n = useI18n();
  const { t } = i18n;
  const { api } = useApp();
  const access = useAccess();
  // Only what the person may write into, as the core says (access.mine, and changesets.list's state): the host checks
  // the choice again before the turn, as a write into it would be.
  const may = mayRun(access.data, "changesets.list") && mayRun(access.data, "entries.update") && mayRun(access.data, "changesets.update");
  const list = useQuery({ queryKey: ["changesets", "assistant-work-in"], queryFn: () => api.call("changesets.list", { state: "open", limit: 50 }), enabled: may, staleTime: 30_000 });
  const { conversation } = assistant;
  if (!may || conversation.messages.length > 0) return null;
  const chosen = conversation.chosen ? conversation.changeset : null;
  const items = (list.data?.items ?? []).filter((c) => c.id !== chosen?.id);
  if (items.length === 0 && chosen === null) return null;
  const options = [
    { id: NEW_CHANGESET, label: t("assistant.workIn.new") },
    ...(chosen ? [{ id: chosen.id, label: chosen.title }] : []),
    ...items.map((c) => ({ id: c.id, label: changesetTitle(c, i18n) })),
  ];
  return (
    <div className="assistant-work-in" data-testid="assistant-work-in">
      <SelectField
        label={t("assistant.workIn.label")}
        value={chosen?.id ?? NEW_CHANGESET}
        onChange={(id) => {
          if (id === NEW_CHANGESET) assistant.workIn(null);
          else assistant.workIn({ id, title: options.find((o) => o.id === id)?.label ?? "" });
        }}
        options={options}
      />
      <p className="assistant-work-in-note">{chosen ? t("assistant.workIn.chosen") : t("assistant.workIn.newNote")}</p>
    </div>
  );
}

const NEW_CHANGESET = "new";

function LogItem({ item, changeset, streaming = false }: { item: Item; changeset: string | null; streaming?: boolean }) {
  switch (item.kind) {
    case "person":
      return <PersonMessage text={item.text} pointed={item.pointed ?? null} />;
    case "text":
      return <AssistantText text={item.text} streaming={streaming} />;
    case "tool":
      return <ToolRow item={item} changeset={changeset} />;
  }
}

/**
 * When the conversation's first write made its changeset: offers to work in it, so the form and the preview show its
 * changes. Not where the page in view already shows it (full screen follows the conversation's changeset, M22-C).
 */
function SwitchOffer({ assistant, showing }: { assistant: AssistantApi; showing: string | null }) {
  const { t } = useI18n();
  const { setChangeset } = useWorkingIn();
  const offer = assistant.switchOffer;
  if (offer === null || offer === showing) return null;
  return (
    <Notice tone="info" title={t("assistant.switch.title")} testId="assistant-switch">
      <p>{t("assistant.switch.text")}</p>
      <div className="assistant-switch-actions">
        <Button
          size="sm"
          variant="primary"
          onPress={() => {
            void setChangeset(offer).then((switched) => {
              if (switched) assistant.dismissSwitch();
            });
          }}
          data-testid="assistant-switch-yes"
        >
          {t("assistant.switch.yes")}
        </Button>
        <Button size="sm" variant="quiet" onPress={assistant.dismissSwitch}>
          {t("assistant.switch.no")}
        </Button>
      </div>
    </Notice>
  );
}

/**
 * New conversation with a changeset: one that is finished, or has no changes, is left as it is; one that has changes
 * asks Keep the changeset or Abandon it (`changesets.abandon`, after its dry run).
 */
function NewConversationDialog({ changeset, onClose, onDone }: { changeset: string; onClose: () => void; onDone: (finished: boolean) => void }) {
  const i18n = useI18n();
  const { t } = i18n;
  const { api } = useApp();
  const queries = useQueryClient();
  const { changeset: workingIn, setChangeset } = useWorkingIn();
  const [view, setView] = useState<ChangesetRecord | null>(null);
  const [error, setError] = useState<unknown>(null);
  const [busy, setBusy] = useState(false);
  useEffect(() => {
    let live = true;
    api
      .call("changesets.get", { changeset })
      .then((read) => {
        if (!live) return;
        // Nothing to decide: finished, or nothing in it.
        if (FINISHED_STATES.includes(read.state) || read.entries.length === 0) onDone(FINISHED_STATES.includes(read.state));
        else setView(read);
      })
      .catch((err: unknown) => {
        if (live) setError(err);
      });
    return () => {
      live = false;
    };
    // Read once when the dialog opens.
  }, [api, changeset]);
  const abandon = async () => {
    if (!view) return;
    setBusy(true);
    setError(null);
    try {
      for (let round = 0; round < 2; round++) {
        const current = round === 0 ? view : await api.call("changesets.get", { changeset });
        let token: string | null = null;
        await api.call("changesets.abandon", { changeset, version: current.version }, { dryRun: true, onConfirmToken: (tk) => (token = tk) });
        try {
          await api.call("changesets.abandon", { changeset, version: current.version }, token ? { confirmToken: token } : {});
          break;
        } catch (err) {
          if (round === 0 && dryRunOutdated(err)) continue;
          throw err;
        }
      }
      if (workingIn === changeset) await setChangeset(null);
      await refreshAfterChange(queries, changeset);
      onDone(true);
    } catch (err) {
      setError(err);
    } finally {
      setBusy(false);
    }
  };
  if (view === null && error === null) {
    return null;
  }
  return (
    <ModalOverlay className="modal-overlay" isOpen onOpenChange={(open) => (open ? undefined : onClose())} isDismissable={!busy}>
      <Modal className="modal">
        <Dialog role="alertdialog" className="dialog" data-testid="assistant-new-dialog">
          <Heading slot="title" className="dialog-title">
            {t("assistant.newDialog.title")}
          </Heading>
          <div className="dialog-body">
            {view ? <p>{t("assistant.newDialog.text", { title: view.title, count: view.entries.length })}</p> : null}
            {busy ? <Loading label={t("assistant.newDialog.abandoning")} /> : null}
            {error ? <ProblemNotice error={error} /> : null}
          </div>
          <div className="dialog-actions">
            <Button onPress={onClose} isDisabled={busy}>
              {t("common.cancel")}
            </Button>
            {view ? (
              <Button variant="danger" onPress={() => void abandon()} isDisabled={busy} data-testid="assistant-abandon">
                {t("assistant.newDialog.abandon")}
              </Button>
            ) : null}
            <Button variant="primary" onPress={() => onDone(false)} isDisabled={busy} data-testid="assistant-keep">
              {t("assistant.newDialog.keep")}
            </Button>
          </div>
        </Dialog>
      </Modal>
    </ModalOverlay>
  );
}
