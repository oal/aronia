// The assistant's conversation as the admin keeps it (docs/spec/13-admin.md#the-assistant-m22): the host's messages,
// kept opaque and sent back as they came, with what the transcript needs beside them (the changeset, the model, a
// confirmation waiting for the person, how the last turn ended). Kept per tab in sessionStorage per user
// (`aronia:assistant:{user}`); signing out forgets every user's. The transcript is read from the messages, so a reload
// shows the same conversation; a running turn's events make a live tail until its `messages` event replaces it.
import type { ConversationMessage, JsonObject, StopReason, TurnEvent } from "./wire.js";
import type { JsonValue } from "@aronia-cms/client";

/** A write the host asked the person to confirm: the pending tool call and what its dry run showed. */
export interface PendingConfirm {
  toolCall: string;
  tool: string;
  input: JsonObject;
  dryRun: JsonObject;
}

/** How a turn ended when it wasn't an answer or a confirmation (the step limit, the budget, a failure…). */
export interface TurnEnd {
  stop: StopReason;
  problem: string | null;
}

export interface Conversation {
  /** The model the conversation runs on (null: the host's default, until the first turn names it). */
  model: string | null;
  /** The conversation's changeset, once its first write made it (or the one it works in). */
  changeset: { id: string; title: string } | null;
  /**
   * The changeset is one the person chose to work in (M22-C), not one the conversation made: New conversation leaves it
   * as it is, never offering to abandon it.
   */
  chosen?: boolean;
  messages: ConversationMessage[];
  pending: PendingConfirm | null;
  end: TurnEnd | null;
}

export const EMPTY: Conversation = { model: null, changeset: null, messages: [], pending: null, end: null };

const PREFIX = "aronia:assistant";

export const storageKey = (user: string): string => `${PREFIX}:${user}`;

const isObject = (v: unknown): v is JsonObject => typeof v === "object" && v !== null && !Array.isArray(v);
const str = (v: unknown): string | null => (typeof v === "string" ? v : null);

function readPending(v: unknown): PendingConfirm | null {
  if (!isObject(v)) return null;
  const toolCall = str(v["toolCall"]);
  const tool = str(v["tool"]);
  return toolCall && tool ? { toolCall, tool, input: isObject(v["input"]) ? v["input"] : {}, dryRun: isObject(v["dryRun"]) ? v["dryRun"] : {} } : null;
}

/** Reads what was kept for the user in this tab; an empty conversation when there is nothing (or it isn't readable). */
export function readConversation(user: string | null): Conversation {
  if (user === null) return EMPTY;
  try {
    const raw = sessionStorage.getItem(storageKey(user));
    const o: unknown = raw ? JSON.parse(raw) : null;
    if (!isObject(o)) return EMPTY;
    const cs = o["changeset"];
    const end = o["end"];
    return {
      model: str(o["model"]),
      changeset: isObject(cs) && typeof cs["id"] === "string" ? { id: cs["id"], title: str(cs["title"]) ?? "" } : null,
      ...(o["chosen"] === true ? { chosen: true } : {}),
      messages: Array.isArray(o["messages"]) ? o["messages"].filter(isObject) : [],
      pending: readPending(o["pending"]),
      end: isObject(end) && typeof end["stop"] === "string" ? { stop: end["stop"] as StopReason, problem: str(end["problem"]) } : null,
    };
  } catch {
    return EMPTY;
  }
}

/** Keeps the conversation for the user in this tab (an empty one is removed). Without storage it lasts until a reload. */
export function writeConversation(user: string | null, conversation: Conversation): void {
  if (user === null) return;
  try {
    if (conversation.messages.length === 0 && conversation.changeset === null) sessionStorage.removeItem(storageKey(user));
    else sessionStorage.setItem(storageKey(user), JSON.stringify(conversation));
  } catch {
    // Kept in memory only, and nothing older left to restore on a reload.
    try {
      sessionStorage.removeItem(storageKey(user));
    } catch {
      // No storage at all.
    }
  }
}

/** Sent on the window when signing out forgets the conversations, so a turn on its way writes nothing back. */
export const FORGOTTEN_EVENT = "aronia:assistant-forgotten";

/** Forgets every user's conversation in this tab (on sign-out). */
export function forgetConversations(): void {
  try {
    const keys: string[] = [];
    for (let i = 0; i < sessionStorage.length; i++) {
      const key = sessionStorage.key(i);
      if (key !== null && key.startsWith(`${PREFIX}:`)) keys.push(key);
    }
    for (const key of keys) sessionStorage.removeItem(key);
  } catch {
    // Without storage there is nothing to forget.
  }
  if (typeof window !== "undefined") window.dispatchEvent(new Event(FORGOTTEN_EVENT));
}

/** What became of a tool call, as the transcript says it. */
export type ToolOutcome = "running" | "ok" | "refused" | "confirm" | "declined" | "expired" | "notRun";

/** One line of the transcript. */
export type Item =
  | { kind: "person"; key: string; text: string; pointed?: PointedLabel | null }
  | { kind: "text"; key: string; text: string }
  | { kind: "tool"; key: string; toolCall: string; tool: string; input: JsonObject; outcome: ToolOutcome; reason: string | null; message: string | null; result: JsonObject | null };

/** A tool call's result as the host wrote it into the conversation: its outcome, the refusal's reason and words, the data. */
export function readResult(content: string): { outcome: ToolOutcome; reason: string | null; message: string | null; result: JsonObject | null } {
  let parsed: unknown;
  try {
    parsed = JSON.parse(content);
  } catch {
    return { outcome: "ok", reason: null, message: null, result: null };
  }
  if (!isObject(parsed)) return { outcome: "ok", reason: null, message: null, result: null };
  const error = parsed["error"];
  if (isObject(error)) return { outcome: "refused", reason: str(error["reason"]) ?? str(error["code"]), message: str(error["message"]), result: null };
  if (parsed["declined"] === true) return { outcome: "declined", reason: "declined", message: null, result: null };
  if (parsed["expired"] === true) return { outcome: "expired", reason: "expired", message: null, result: null };
  if (parsed["notRun"] === true) return { outcome: "notRun", reason: "notRun", message: str(parsed["message"]), result: null };
  return { outcome: "ok", reason: null, message: null, result: parsed };
}

const blocks = (message: ConversationMessage): JsonObject[] => (Array.isArray(message["content"]) ? message["content"].filter(isObject) : []);

/** What a turn's context says was pointed at (M22-C), for the person's message to show: the field and the entry's title. */
export interface PointedLabel {
  field: string | null;
  title: string | null;
  /** The field as `{owner}.{key}` (its type or object, and its key), for its label in the admin's language. */
  fieldId?: string | null;
}

/** The pointed element a context block (`<context>{json}</context>`) names, or null. */
export function pointedIn(text: string): PointedLabel | null {
  const match = /^<context>\s*([\s\S]*?)\s*<\/context>/.exec(text);
  if (!match) return null;
  try {
    const context: unknown = JSON.parse(match[1]!);
    const pointed = isObject(context) ? context["pointed"] : null;
    return isObject(pointed) ? { field: str(pointed["field"]), title: str(pointed["title"]), fieldId: str(pointed["fieldId"]) } : null;
  } catch {
    return null;
  }
}

/**
 * The person's messages in a user message, each with what its context said was pointed at, without the context the
 * host put before each: more than one when a turn ended before the model answered, since the next message joins that
 * one (08's as-built notes).
 */
function personTexts(message: ConversationMessage): { text: string; pointed: PointedLabel | null }[] {
  const out: { text: string; pointed: PointedLabel | null }[] = [];
  let pointed: PointedLabel | null = null;
  for (const block of blocks(message)) {
    const text = str(block["text"]) ?? "";
    if (text.startsWith("<context>")) pointed = pointedIn(text);
    else if (text.trim().length > 0) {
      out.push({ text, pointed });
      pointed = null;
    }
  }
  return out;
}

/** The transcript of a conversation: the person's messages, the assistant's text and its tool calls with their outcomes. */
export function transcript(messages: readonly ConversationMessage[], pending: PendingConfirm | null = null): Item[] {
  const results = new Map<string, string>();
  for (const message of messages) {
    if (message["role"] !== "tool") continue;
    for (const block of blocks(message)) {
      const call = str(block["toolCall"]);
      const content = str(block["content"]);
      if (call !== null && content !== null) results.set(call, content);
    }
  }
  const items: Item[] = [];
  messages.forEach((message, i) => {
    if (message["role"] === "user") {
      personTexts(message).forEach(({ text, pointed }, j) => items.push({ kind: "person", key: `m${i}p${j}`, text, pointed }));
      return;
    }
    if (message["role"] !== "assistant") return;
    blocks(message).forEach((block, j) => {
      const key = `m${i}b${j}`;
      if (block["type"] === "text") {
        const text = str(block["text"]) ?? "";
        if (text.trim().length > 0) items.push({ kind: "text", key, text });
      } else if (block["type"] === "toolCall") {
        const toolCall = str(block["id"]) ?? key;
        const input = isObject(block["input"]) ? block["input"] : {};
        const content = results.get(toolCall);
        const read = content !== undefined ? readResult(content) : { outcome: (pending?.toolCall === toolCall ? "confirm" : "notRun") as ToolOutcome, reason: null, message: null, result: null };
        items.push({ kind: "tool", key, toolCall, tool: str(block["name"]) ?? "", input, ...read });
      }
    });
  });
  return items;
}

/** A turn on its way: the person's message (none for a confirmation's answer) and what its events said so far. */
export interface LiveTurn {
  person: string | null;
  /** What the person's message was sent with as pointed at (M22-C). */
  pointed?: PointedLabel | null;
  items: Item[];
  /** Outcomes of calls made in an earlier turn (the confirmation this turn answers), by tool call. */
  answered: { readonly [toolCall: string]: { outcome: ToolOutcome; reason: string | null } };
}

/** A turn just sent: the person's message, or the confirmation it answers (shown as running until its outcome comes). */
export function startLive(person: string | null, answering: string | null = null, pointed: PointedLabel | null = null): LiveTurn {
  return { person, ...(pointed ? { pointed } : {}), items: [], answered: answering ? { [answering]: { outcome: "running", reason: null } } : {} };
}

/** The transcript with a live turn's outcomes for earlier calls laid over it. */
export function withAnswered(items: readonly Item[], live: LiveTurn | null): Item[] {
  if (live === null || Object.keys(live.answered).length === 0) return [...items];
  return items.map((item) => {
    const answer = item.kind === "tool" ? live.answered[item.toolCall] : undefined;
    return answer && item.kind === "tool" ? { ...item, ...answer } : item;
  });
}

/** A live turn after one more event: text appended to the text it streams, tool rows added and finished. */
export function liveAfter(live: LiveTurn, event: TurnEvent): LiveTurn {
  switch (event.type) {
    case "text": {
      const last = live.items[live.items.length - 1];
      if (last?.kind === "text") return { ...live, items: [...live.items.slice(0, -1), { ...last, text: last.text + event.text }] };
      return { ...live, items: [...live.items, { kind: "text", key: `live${live.items.length}`, text: event.text }] };
    }
    case "toolStart":
      return {
        ...live,
        items: [...live.items, { kind: "tool", key: `live${live.items.length}`, toolCall: event.toolCall, tool: event.tool, input: event.input, outcome: "running", reason: null, message: null, result: null }],
      };
    case "toolEnd": {
      const outcome: ToolOutcome = event.outcome === "refused" && (event.reason === "declined" || event.reason === "expired") ? event.reason : event.outcome;
      const at = live.items.findIndex((item) => item.kind === "tool" && item.toolCall === event.toolCall);
      if (at < 0) return { ...live, answered: { ...live.answered, [event.toolCall]: { outcome, reason: event.reason } } };
      const item = live.items[at]!;
      if (item.kind !== "tool") return live;
      const next = [...live.items];
      next[at] = { ...item, outcome, reason: event.reason };
      return { ...live, items: next };
    }
    default:
      return live;
  }
}

/** Whether a turn's end is worth a line of its own (an answer and a confirmation say themselves). */
export function endWorthSaying(end: TurnEnd | null): end is TurnEnd {
  return end !== null && end.stop !== "answered" && end.stop !== "confirm";
}

/** The entry a tool call is about: its result's entry, else an id the input names (a path or URL isn't one). */
export function entryOf(item: Extract<Item, { kind: "tool" }>): { id: string; title: string | null; locale: string | null } | null {
  const result = item.result;
  const entry = result && isObject(result["entry"]) ? result["entry"] : result && typeof result["id"] === "string" && isObject(result["sys"]) ? result : null;
  const sys = entry && isObject(entry["sys"]) ? entry["sys"] : null;
  const id = entry ? str(entry["id"]) : null;
  const named = str(item.input["entry"]);
  const uuid = /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i;
  const which = id ?? (named !== null && uuid.test(named) ? named : null);
  if (which === null) return null;
  return { id: which, title: sys ? str(sys["title"]) : null, locale: (entry ? str(entry["locale"]) : null) ?? str(item.input["locale"]) };
}

/** A value read as text, for the confirmation card's lists. */
export function textOf(value: JsonValue | undefined): string | null {
  return typeof value === "string" ? value : typeof value === "number" ? String(value) : null;
}
