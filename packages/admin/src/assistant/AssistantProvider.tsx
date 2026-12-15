// The tab's assistant (docs/spec/13-admin.md#the-assistant-m22): one conversation per tab, the same wherever the panel
// is drawn (docked in the frame now; over the full-screen preview in M22-C). It holds the conversation and the turn on
// its way, runs turns through the wire module, and tells whoever listens about the assistant's writes (an open form
// reads its draft again). No rule lives here: what it shows is what the turns' events say.
import { useQuery, useQueryClient } from "@tanstack/react-query";
import { createContext, useCallback, useContext, useEffect, useMemo, useRef, useState, type ReactNode, type RefObject } from "react";
import { isAroniaError } from "@aronia-cms/client";
import { useAccess, useApp, useSessionInfo, useWorkingIn } from "../app.js";
import {
  changesOf,
  EMPTY,
  FORGOTTEN_EVENT,
  forgetWithOtherTabs,
  keepTurn,
  liveAfter,
  readConversation,
  startLive,
  takeTurn,
  transcript,
  writeConversation,
  type Conversation,
  type LiveTurn,
  type PendingConfirm,
  type StoppedTurn,
  type TurnEnd,
} from "./conversation.js";
import { SignInRequired } from "../session.js";
import type { AssistantConfig, AssistantState, ConversationMessage, JsonObject, TurnRequest } from "./wire.js";

/** An assistant's write, as its `wrote` event names it: for an open form at that layer to read its draft again. */
export interface AssistantWrite {
  entry: string;
  locale: string | null;
  changeset: string | null;
}

/** What the page shows the assistant about itself beyond the route: the entry open in the form (id, type, locale, layer). */
export interface AssistantFocus {
  entry: string;
  type: string | null;
  locale: string | null;
  changeset: string | null;
}

export interface AssistantApi {
  /** Whether the assistant is offered here at all: the host has it on (`aronia-config`) and the person holds `assistant.use`. */
  available: boolean;
  config: AssistantConfig | null;
  /** `GET /assistant` while the panel is open: on or off now, the models, the budget left. */
  state: AssistantState | undefined;
  stateError: unknown;
  open: boolean;
  setOpen: (open: boolean) => void;
  /** The button that opens the panel: focus goes back to it when the panel closes. */
  opener: RefObject<HTMLButtonElement | null>;
  conversation: Conversation;
  live: LiveTurn | null;
  running: boolean;
  /** A refusal before the turn's stream started (the budget, the conversation's size, the assistant off…). */
  problem: unknown;
  /** The last turn, when it was cut short: stopped, broken off or reloaded under (what it wrote stays in the changeset). */
  stopped: StoppedTurn | null;
  /** What is typed in the box, kept while the panel is closed and given back when a turn is refused or stopped. */
  draft: string;
  setDraft: (text: string) => void;
  send: (message: string, context: JsonObject) => Promise<void>;
  answer: (apply: boolean) => Promise<void>;
  stop: () => void;
  /** Starts again: an empty conversation (what to do with the old changeset is the panel's question first). */
  reset: () => void;
  setModel: (model: string | null) => void;
  /** The changeset the conversation's first write made, offered as where the tab works, until taken or dismissed. */
  switchOffer: string | null;
  dismissSwitch: () => void;
  subscribeWrites: (listener: (write: AssistantWrite) => void) => () => void;
  focus: AssistantFocus | null;
  setFocus: (focus: AssistantFocus | null) => void;
}

const AssistantContext = createContext<AssistantApi | null>(null);

/** The tab's assistant (throws outside the provider, which `AppRoot` puts around every page). */
export function useAssistant(): AssistantApi {
  const value = useContext(AssistantContext);
  if (value === null) throw new Error("useAssistant needs an AssistantProvider.");
  return value;
}

/** The tab's assistant, or null outside a provider (a story of a single piece). */
export function useAssistantIfAny(): AssistantApi | null {
  return useContext(AssistantContext);
}

/**
 * Links an open form to the assistant: the form's entry goes into each turn's context, and a write the assistant makes to
 * that entry at the form's layer (and locale, or one shared by every locale) calls `onWrote`, which reads the draft again.
 */
export function useAssistantLink(focus: AssistantFocus | null, onWrote: () => void): void {
  const assistant = useAssistantIfAny();
  const setFocus = assistant?.setFocus;
  const subscribe = assistant?.subscribeWrites;
  const entry = focus?.entry ?? null;
  const type = focus?.type ?? null;
  const locale = focus?.locale ?? null;
  const changeset = focus?.changeset ?? null;
  const callback = useRef(onWrote);
  callback.current = onWrote;
  useEffect(() => {
    if (!setFocus || entry === null) return;
    setFocus({ entry, type, locale, changeset });
    return () => setFocus(null);
  }, [setFocus, entry, type, locale, changeset]);
  useEffect(() => {
    if (!subscribe || entry === null) return;
    return subscribe((write) => {
      if (write.entry === entry && write.changeset === changeset && (write.locale === null || locale === null || write.locale === locale)) callback.current();
    });
  }, [subscribe, entry, locale, changeset]);
}

/** The model an assistant message names, the first in the conversation. */
function modelOf(messages: readonly ConversationMessage[]): string | null {
  for (const message of messages) {
    if (message["role"] === "assistant" && typeof message["model"] === "string") return message["model"];
  }
  return null;
}

export interface AssistantInitial {
  conversation?: Conversation;
  live?: LiveTurn | null;
  open?: boolean;
  problem?: unknown;
  stopped?: StoppedTurn | null;
  switchOffer?: string | null;
}

/** Holds the tab's conversation and runs its turns. `initial` is a story's starting point (a conversation mid-turn, say). */
export function AssistantProvider({ children, initial }: { children: ReactNode; initial?: AssistantInitial }) {
  const { assistant: client, config, session } = useApp();
  const queries = useQueryClient();
  const access = useAccess();
  const userId = useSessionInfo()?.user.id ?? null;
  const working = useWorkingIn();
  const available = config.assistant !== null && (access.data?.permissions.includes("assistant.use") ?? false);
  const [open, setOpenState] = useState(initial?.open ?? false);
  const [conversation, setConversation] = useState<Conversation>(() => initial?.conversation ?? readConversation(userId));
  // Whose conversation is in state: written back only for that person, so it isn't written (or removed) before it's read.
  const [owner, setOwner] = useState<string | null>(userId);
  const [live, setLive] = useState<LiveTurn | null>(initial?.live ?? null);
  const [running, setRunning] = useState(initial?.live != null);
  const [problem, setProblem] = useState<unknown>(initial?.problem ?? null);
  const [stopped, setStopped] = useState<StoppedTurn | null>(initial?.stopped ?? null);
  const [draft, setDraft] = useState("");
  const [switchOffer, setSwitchOffer] = useState<string | null>(initial?.switchOffer ?? null);
  const [focus, setFocus] = useState<AssistantFocus | null>(null);
  const opener = useRef<HTMLButtonElement | null>(null);
  const current = useRef(conversation);
  current.current = conversation;
  const abort = useRef<AbortController | null>(null);
  const listeners = useRef(new Set<(write: AssistantWrite) => void>());
  const workingIn = useRef(working.changeset);
  workingIn.current = working.changeset;
  // Each turn's number: a turn that `reset` or signing out left behind changes nothing when its answers come.
  const generation = useRef(0);
  // The page is going away: the turn's note stays for the page that comes after it.
  const leaving = useRef(false);
  const person = useRef(userId);
  person.current = userId;

  /** Puts a message that wasn't answered back into the box, before what was typed since. */
  const putBack = useCallback((message: string) => setDraft((typed) => (typed.trim().length === 0 ? message : `${message}\n\n${typed}`)), []);

  /** Drops everything a person sees here, the turn on its way with it: nobody after them in this tab sees or sends it. */
  const clear = useCallback(() => {
    generation.current++;
    abort.current?.abort();
    abort.current = null;
    setOwner(null);
    setConversation(EMPTY);
    setLive(null);
    setRunning(false);
    setProblem(null);
    setStopped(null);
    setDraft("");
    setSwitchOffer(null);
  }, []);

  // The person is known once the session's token is read: their conversation in this tab is read then.
  useEffect(() => {
    if (userId === null || owner === userId) return;
    setOwner(userId);
    if (!initial?.conversation) setConversation(readConversation(userId));
  }, [userId, owner, initial?.conversation]);
  useEffect(() => {
    if (userId !== null && owner === userId) writeConversation(userId, conversation);
  }, [userId, owner, conversation]);
  // A turn a reload broke off: what it had done is said, and its message goes back when it hadn't begun.
  const scripted = initial !== undefined;
  useEffect(() => {
    if (owner === null || scripted) return;
    const left = takeTurn(owner);
    if (left === null) return;
    setStopped(left.early ? { ...left, person: null } : left);
    if (left.early && left.person !== null) putBack(left.person);
  }, [owner, scripted, putBack]);
  // Signing out, here or in another tab, forgets every conversation: a turn on its way is dropped.
  useEffect(() => {
    window.addEventListener(FORGOTTEN_EVENT, clear);
    const stopListening = forgetWithOtherTabs();
    return () => {
      window.removeEventListener(FORGOTTEN_EVENT, clear);
      stopListening();
    };
  }, [clear]);
  // Another person signed in (from another tab): heard as the session hears it, before a call goes out with their token.
  useEffect(
    () =>
      session.subscribe(() => {
        const now = session.info?.user.id ?? null;
        if (now !== null && person.current !== null && now !== person.current) clear();
        if (now !== null) person.current = now;
      }),
    [session, clear],
  );
  useEffect(() => {
    // Firefox ends the stream before `pagehide`, so `beforeunload` counts too. The page stayed after all when the person
    // uses it again: then a turn that ended meanwhile leaves no note.
    const away = () => (leaving.current = true);
    const back = () => {
      if (!leaving.current) return;
      leaving.current = false;
      if (abort.current === null) keepTurn(person.current, null);
    };
    const leaves = ["beforeunload", "pagehide"];
    const stays = ["pageshow", "pointerdown", "keydown"];
    for (const name of leaves) window.addEventListener(name, away);
    for (const name of stays) window.addEventListener(name, back, true);
    return () => {
      for (const name of leaves) window.removeEventListener(name, away);
      for (const name of stays) window.removeEventListener(name, back, true);
    };
  }, []);
  // A turn still on its way when the page goes away is stopped (the host keeps what it wrote).
  useEffect(() => () => abort.current?.abort(), []);

  const state = useQuery({
    queryKey: ["assistant-state"],
    queryFn: () => client.state(),
    enabled: available && open,
    staleTime: 30_000,
  });

  const setOpen = useCallback((next: boolean) => {
    setOpenState(next);
    if (!next) requestAnimationFrame(() => opener.current?.focus());
  }, []);

  const subscribeWrites = useCallback((listener: (write: AssistantWrite) => void) => {
    listeners.current.add(listener);
    return () => {
      listeners.current.delete(listener);
    };
  }, []);

  const run = useCallback(
    async (request: Pick<TurnRequest, "message" | "context" | "confirmation">, start: LiveTurn) => {
      const base = current.current;
      const controller = new AbortController();
      const turn = ++generation.current;
      const mine = () => generation.current === turn;
      abort.current = controller;
      let liveNow = start;
      let toolStarted = false;
      let heard = false;
      const user = person.current;
      const applied = request.confirmation?.apply === true;
      const soFar = () => {
        const early = !toolStarted && Object.keys(liveNow.answered).length === 0;
        return { person: request.message ?? null, early, changes: changesOf(liveNow, base, applied) };
      };
      /** The turn ended without the host's conversation. Its message goes back only when nothing ran: else asking again would do it twice. */
      const cutShort = (how: StoppedTurn["how"]) => {
        const turnSoFar = soFar();
        if (turnSoFar.early && request.message !== undefined) putBack(request.message);
        setStopped({ how, ...turnSoFar, person: turnSoFar.early ? null : turnSoFar.person });
        if (changeset !== null) void queries.invalidateQueries({ queryKey: ["changeset", changeset.id] });
      };
      keepTurn(user, soFar());
      setLive(start);
      setRunning(true);
      setProblem(null);
      setStopped(null);
      setConversation((c) => (c.end === null ? c : { ...c, end: null }));
      leaving.current = false;
      let changeset = base.changeset;
      let messages: ConversationMessage[] | null = null;
      let pending: PendingConfirm | null = null;
      let end: TurnEnd | null = null;
      /** Takes the host's conversation as the turn left it; false when none came. */
      const settle = (): boolean => {
        const said = messages;
        if (said === null) return false;
        // Without its `done` the stream broke off at the very end: what it asks still waits for an answer.
        const ended = end ?? { stop: pending !== null ? ("confirm" as const) : ("failed" as const), problem: null, reason: "brokenOff" };
        const kept = changeset;
        const asks = ended.stop === "confirm" ? pending : null;
        setConversation((c) => ({
          model: c.model ?? modelOf(said) ?? null,
          changeset: kept,
          messages: said,
          pending: asks,
          end: ended.stop === "answered" || ended.stop === "confirm" ? null : ended,
        }));
        return true;
      };
      try {
        await client.turn(
          { model: base.model, changeset: base.changeset?.id ?? null, messages: base.messages, ...request },
          (event) => {
            if (!mine()) return;
            heard = true;
            switch (event.type) {
              case "text":
              case "toolStart":
              case "toolEnd":
                if (event.type === "toolStart") toolStarted = true;
                liveNow = liveAfter(liveNow, event);
                setLive(liveNow);
                if (event.type !== "text") keepTurn(user, soFar());
                break;
              case "changeset": {
                changeset = { id: event.id, title: event.title };
                const made = changeset;
                setConversation((c) => ({ ...c, changeset: made }));
                if (workingIn.current !== event.id) setSwitchOffer(event.id);
                void queries.invalidateQueries({ queryKey: ["changesets"] });
                break;
              }
              case "wrote":
                for (const listener of [...listeners.current]) listener({ entry: event.entry, locale: event.locale, changeset: event.changeset });
                if (event.changeset) void queries.invalidateQueries({ queryKey: ["changeset", event.changeset] });
                break;
              case "confirm":
                pending = { toolCall: event.toolCall, tool: event.tool, input: event.input, dryRun: event.dryRun };
                break;
              case "messages":
                messages = event.messages;
                if (event.changeset !== null && changeset?.id !== event.changeset) changeset = { id: event.changeset, title: changeset?.title ?? "" };
                break;
              case "done":
                end = { stop: event.stop, problem: event.problem, reason: event.reason };
                break;
              case "usage":
                break;
            }
          },
          controller.signal,
        );
        if (!mine()) return;
        if (!settle()) cutShort("broke");
      } catch (error) {
        if (!mine()) return;
        if (settle()) {
          // The host's conversation had come: the turn was done, whatever became of its last event.
        } else if (controller.signal.aborted) {
          cutShort("stopped");
        } else if (isAroniaError(error) || (!heard && !applied)) {
          setProblem(error);
          // A message that didn't become part of the conversation goes back into the box.
          if (request.message !== undefined) putBack(request.message);
          // On its way to the sign-in page: the message is back in the box after it.
          if (error instanceof SignInRequired) leaving.current = request.message !== undefined;
        } else {
          cutShort("broke");
        }
        if (isAroniaError(error) && (error.reason === "assistantOff" || error.reason === "budgetSpent")) void queries.invalidateQueries({ queryKey: ["assistant-state"] });
      } finally {
        if (abort.current === controller) abort.current = null;
        if (mine()) {
          if (!leaving.current) keepTurn(user, null);
          setLive(null);
          setRunning(false);
        }
        void queries.invalidateQueries({ queryKey: ["assistant-state"] });
      }
    },
    [client, queries, putBack],
  );

  const send = useCallback(
    async (message: string, context: JsonObject) => {
      const text = message.trim();
      if (text.length === 0 || abort.current !== null) return;
      setDraft("");
      await run({ message: text, context }, startLive(text));
    },
    [run],
  );

  const answer = useCallback(
    async (apply: boolean) => {
      const pending = current.current.pending;
      if (pending === null || abort.current !== null) return;
      const waiting = transcript(current.current.messages, pending).flatMap((item) => (item.kind === "tool" && item.outcome === "waiting" ? [item.toolCall] : []));
      // The confirmation stays until the host's conversation replaces it, so a turn that fails or is stopped can answer again.
      await run({ confirmation: { toolCall: pending.toolCall, apply } }, startLive(null, pending.toolCall, waiting));
    },
    [run],
  );

  const stop = useCallback(() => abort.current?.abort(), []);

  const reset = useCallback(() => {
    keepTurn(person.current, null);
    generation.current++;
    abort.current?.abort();
    abort.current = null;
    setConversation((c) => ({ ...EMPTY, model: c.messages.length === 0 ? c.model : null }));
    setLive(null);
    setRunning(false);
    setProblem(null);
    setStopped(null);
    setSwitchOffer(null);
  }, []);

  const setModel = useCallback((model: string | null) => setConversation((c) => (c.messages.length === 0 ? { ...c, model } : c)), []);
  const dismissSwitch = useCallback(() => setSwitchOffer(null), []);

  const value = useMemo<AssistantApi>(
    () => ({
      available,
      config: config.assistant,
      state: state.data,
      stateError: state.error,
      open: open && available,
      setOpen,
      opener,
      conversation,
      live,
      running,
      problem,
      stopped,
      draft,
      setDraft,
      send,
      answer,
      stop,
      reset,
      setModel,
      switchOffer: switchOffer !== null && switchOffer !== working.changeset ? switchOffer : null,
      dismissSwitch,
      subscribeWrites,
      focus,
      setFocus,
    }),
    [available, config.assistant, state.data, state.error, open, setOpen, conversation, live, running, problem, stopped, draft, send, answer, stop, reset, setModel, switchOffer, working.changeset, dismissSwitch, subscribeWrites, focus],
  );
  return <AssistantContext.Provider value={value}>{children}</AssistantContext.Provider>;
}
