// Scripted assistant turns for the fake host (tests and stories): a turn written as what the model says and the tools it
// calls, made into the host's event stream and the conversation the host returns at its end (`messages`), shaped as
// Aronia.Assistant shapes them (docs/spec/08-agents.md#a-turn). Never imported by the app.
import type { Json, TurnStep } from "./fakeHost.js";

type JsonObj = { [key: string]: Json };

/** A tool call in a scripted turn: its outcome, the result the host wrote for the model, and the write it made. */
export interface ScriptCall {
  id: string;
  tool: string;
  input: JsonObj;
  /** ok (default), refused (with `reason`), or confirm (the turn ends asking; `dryRun` is what it showed). */
  outcome?: "ok" | "refused" | "confirm";
  reason?: string;
  /** What the host gives the model as the result (ok's default `{}`; a refusal's `{ error }` is made from `reason`). */
  result?: JsonObj;
  dryRun?: JsonObj;
  /** The write it made: the `wrote` event (entry, locale) in the conversation's changeset. */
  wrote?: { entry: string; locale: string | null };
}

/** A step of the model: text it says, or a tool call. Text after calls starts the model's next message. */
export type ScriptPart = { say: string } | { call: ScriptCall };

export interface ScriptedTurn {
  /** The person's message (null: the turn answers the pending confirmation). */
  person: string | null;
  /** For a confirmation's answer: the call answered, whether applied, and the result its real run gives. */
  answer?: { toolCall: string; apply: boolean; result?: JsonObj };
  parts: readonly ScriptPart[];
  stop?: "answered" | "confirm" | "steps" | "outputLimit" | "budget" | "sessionEnded" | "notPermitted" | "failed";
  problem?: string;
  /** The problem's typed reason. */
  reason?: string;
  /** The changeset the conversation has (made by this turn's first write when `made` is set). */
  changeset?: { id: string; title: string; made?: boolean };
  /** Holds the stream here (after this many events) until the promise settles. */
  hold?: { after: number; until: Promise<unknown> };
  model?: string;
  /** The turn's context as the host put it before the person's message (default: the route only). */
  context?: JsonObj;
}

const ev = (event: string, data: JsonObj): TurnStep => ({ event, data });

/** The words of a text, streamed a few at a time as a model does. */
function chunks(text: string): string[] {
  const words = text.split(/(?<=\s)/);
  const out: string[] = [];
  for (let i = 0; i < words.length; i += 3) out.push(words.slice(i, i + 3).join(""));
  return out;
}

/** The turn's events and the conversation after it, from the conversation before it. */
export function scriptTurn(before: readonly JsonObj[], turn: ScriptedTurn): { events: TurnStep[]; messages: JsonObj[] } {
  const model = turn.model ?? "default";
  const messages: JsonObj[] = before.map((m) => structuredClone(m));
  const events: TurnStep[] = [];
  if (turn.person !== null) {
    const content: Json[] = [{ type: "text", text: `<context>\n${JSON.stringify(turn.context ?? { route: "/admin/" })}\n</context>` }, { type: "text", text: turn.person }];
    const last = messages[messages.length - 1];
    // A turn that ended before the model answered left the person's message last: this one joins it, as the host does.
    if (last && last["role"] === "user" && Array.isArray(last["content"])) last["content"].push(...content);
    else messages.push({ role: "user", content });
  } else if (turn.answer) {
    const last = messages[messages.length - 1];
    const result = turn.answer.apply ? JSON.stringify(turn.answer.result ?? {}) : '{"declined":true,"message":"The person declined, so nothing changed."}';
    const block = { type: "toolResult", toolCall: turn.answer.toolCall, content: result };
    if (last && last["role"] === "tool" && Array.isArray(last["content"])) last["content"].push(block);
    else messages.push({ role: "tool", content: [block] });
    events.push(ev("tool", { toolCall: turn.answer.toolCall, tool: "", outcome: turn.answer.apply ? "ok" : "refused", ...(turn.answer.apply ? {} : { reason: "declined" }) }));
  }
  let said: Json[] = [];
  let results: Json[] = [];
  const flush = () => {
    if (said.length > 0) messages.push({ role: "assistant", model, content: said });
    if (results.length > 0) messages.push({ role: "tool", content: results });
    said = [];
    results = [];
  };
  let stop = turn.stop ?? "answered";
  let madeChangeset = false;
  for (const part of turn.parts) {
    if ("say" in part) {
      if (results.length > 0) flush();
      for (const piece of chunks(part.say)) events.push(ev("text", { text: piece }));
      said.push({ type: "text", text: part.say });
      continue;
    }
    const call = part.call;
    said.push({ type: "toolCall", id: call.id, name: call.tool, input: call.input });
    events.push(ev("tool", { toolCall: call.id, tool: call.tool, input: call.input }));
    if (turn.changeset?.made && !madeChangeset && call.wrote) {
      events.push(ev("changeset", { id: turn.changeset.id, title: turn.changeset.title }));
      madeChangeset = true;
    }
    const outcome = call.outcome ?? "ok";
    if (outcome === "confirm") {
      events.push(ev("tool", { toolCall: call.id, tool: call.tool, outcome: "confirm" }));
      events.push(ev("confirm", { toolCall: call.id, tool: call.tool, input: call.input, dryRun: call.dryRun ?? {} }));
      stop = "confirm";
      break;
    }
    const result = outcome === "refused" ? { error: { code: "refused", reason: call.reason ?? "refused", message: "Refused." } } : (call.result ?? {});
    results.push({ type: "toolResult", toolCall: call.id, content: JSON.stringify(result) });
    events.push(ev("tool", { toolCall: call.id, tool: call.tool, outcome, ...(outcome === "refused" ? { reason: call.reason ?? "refused" } : {}) }));
    if (outcome === "ok" && call.wrote) events.push(ev("wrote", { entry: call.wrote.entry, locale: call.wrote.locale, changeset: turn.changeset?.id ?? null }));
  }
  if (stop === "confirm") {
    // The pending call's message ends the conversation, its result still to come.
    messages.push({ role: "assistant", model, content: said });
    if (results.length > 0) messages.push({ role: "tool", content: results });
  } else {
    flush();
  }
  events.push(ev("usage", { input: 1200, cacheWrite: 0, cacheRead: 3400, output: 80 }));
  events.push(ev("messages", { messages, changeset: turn.changeset?.id ?? null }));
  events.push(ev("done", { stop, ...(turn.problem ? { problem: { message: turn.problem, ...(turn.reason ? { reason: turn.reason } : {}) } } : {}) }));
  if (turn.hold) events.splice(turn.hold.after, 0, { wait: turn.hold.until });
  return { events, messages };
}

/** The fake host's answer for a turn: its events, streamed. */
export function turnAnswer(script: { events: TurnStep[] }): { status: 200; events: TurnStep[] } {
  return { status: 200, events: script.events };
}

/** A promise a test settles by hand: holds a scripted stream until `release()`. */
export function gate(): { until: Promise<void>; release: () => void } {
  let release: () => void = () => {};
  const until = new Promise<void>((resolve) => {
    release = resolve;
  });
  return { until, release };
}
