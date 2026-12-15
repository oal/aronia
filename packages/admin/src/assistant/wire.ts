// The assistant's wire (docs/spec/08-agents.md#a-turn): the one module that knows the host's two assistant endpoints,
// `GET /assistant` (on or off, the models, the budget left today) and `POST /assistant/turns` (a turn streamed back as
// server-sent events). Everything else in the admin reads the typed events and the state this module makes of them, so a
// change to the wire stays here. Calls carry the session's bearer token (ADR 0025), refreshed once on a 401.
import { AUTHORING_API_PATH } from "@aronia-cms/client/authoring";
import { AroniaError, toProblem, type JsonValue } from "@aronia-cms/client";
import type { Session } from "../session.js";

export type JsonObject = { [key: string]: JsonValue };

/**
 * What `aronia-config` says about the assistant: present only when the host has it on (its models, whether a budget
 * applies, and whether the host sends personal data to the model: without it a pointed field the manifest marks
 * `personalData` goes without its value, 08: personal data).
 */
export interface AssistantConfig {
  models: readonly string[];
  budget: boolean;
  personalData?: boolean;
}

/** `GET /assistant`: whether it is on now (and why not), the models, and today's budget for the person. */
export interface AssistantState {
  on: boolean;
  off: string | null;
  models: readonly string[];
  defaultModel: string | null;
  budget: { day: string; daily: number; used: number; remaining: number } | null;
}

/**
 * A message of the conversation as the host returned it. The admin keeps these opaque and sends them back as they came
 * (the host's prompt cache depends on it); it only reads them to show the transcript.
 */
export type ConversationMessage = JsonObject;

/** What a turn's request carries (08: the turn request). */
export interface TurnRequest {
  model: string | null;
  changeset: string | null;
  messages: readonly ConversationMessage[];
  /** The person's message; left out when the turn answers a confirmation. */
  message?: string;
  /** What the person is looking at, as structured data (never in the system text). */
  context?: JsonObject;
  /** The answer to the last turn's `confirm`, sent without a message. */
  confirmation?: { toolCall: string; apply: boolean };
}

/** Why a turn ended (`done`'s stop), as the host names it. */
export type StopReason = "answered" | "confirm" | "steps" | "outputLimit" | "budget" | "cancelled" | "sessionEnded" | "failed";

/** A turn's events, typed (08: events). */
export type TurnEvent =
  | { type: "text"; text: string }
  | { type: "toolStart"; toolCall: string; tool: string; input: JsonObject }
  | { type: "toolEnd"; toolCall: string; tool: string; outcome: "ok" | "refused" | "confirm"; reason: string | null }
  | { type: "wrote"; entry: string; locale: string | null; changeset: string | null }
  | { type: "changeset"; id: string; title: string }
  | { type: "confirm"; toolCall: string; tool: string; input: JsonObject; dryRun: JsonObject }
  | { type: "messages"; messages: ConversationMessage[]; changeset: string | null }
  | { type: "usage"; input: number; cacheWrite: number; cacheRead: number; output: number }
  | { type: "done"; stop: StopReason; problem: string | null };

/** The assistant's endpoints as the panel calls them. */
export interface AssistantClient {
  state(): Promise<AssistantState>;
  /**
   * Runs a turn: resolves once the stream ends, after `onEvent` has had every event. A refusal before the stream starts
   * rejects with the problem (an `AroniaError`); aborting the signal stops the turn (the host keeps what it wrote).
   */
  turn(request: TurnRequest, onEvent: (event: TurnEvent) => void, signal?: AbortSignal): Promise<void>;
}

export const ASSISTANT_PATH = `${AUTHORING_API_PATH}/assistant`;

/** Reads `aronia-config`'s `assistant` defensively: null unless it names at least one model. */
export function readAssistantConfig(value: unknown): AssistantConfig | null {
  if (typeof value !== "object" || value === null) return null;
  const o = value as Record<string, unknown>;
  const models = Array.isArray(o["models"]) ? o["models"].filter((m): m is string => typeof m === "string" && m.length > 0) : [];
  return models.length > 0 ? { models, budget: o["budget"] === true, personalData: o["personalData"] === true } : null;
}

const isObject = (v: unknown): v is JsonObject => typeof v === "object" && v !== null && !Array.isArray(v);
const str = (v: unknown): string | null => (typeof v === "string" ? v : null);
const num = (v: unknown): number => (typeof v === "number" && Number.isFinite(v) ? v : 0);

function parseState(body: unknown): AssistantState {
  const o = isObject(body) ? body : {};
  const b = o["budget"];
  return {
    on: o["on"] === true,
    off: str(o["off"]),
    models: Array.isArray(o["models"]) ? o["models"].filter((m): m is string => typeof m === "string") : [],
    defaultModel: str(o["defaultModel"]),
    budget: isObject(b) ? { day: str(b["day"]) ?? "", daily: num(b["daily"]), used: num(b["used"]), remaining: num(b["remaining"]) } : null,
  };
}

const STOPS: readonly StopReason[] = ["answered", "confirm", "steps", "outputLimit", "budget", "cancelled", "sessionEnded", "failed"];

/** One server-sent event's name and data as the host writes them, typed; null for anything this admin doesn't know. */
export function parseEvent(name: string, data: string): TurnEvent | null {
  let o: unknown;
  try {
    o = JSON.parse(data);
  } catch {
    return null;
  }
  if (!isObject(o)) return null;
  switch (name) {
    case "text":
      return typeof o["text"] === "string" ? { type: "text", text: o["text"] } : null;
    case "tool": {
      const toolCall = str(o["toolCall"]);
      const tool = str(o["tool"]);
      if (toolCall === null || tool === null) return null;
      const outcome = o["outcome"];
      if (outcome === "ok" || outcome === "refused" || outcome === "confirm") return { type: "toolEnd", toolCall, tool, outcome, reason: str(o["reason"]) };
      return { type: "toolStart", toolCall, tool, input: isObject(o["input"]) ? o["input"] : {} };
    }
    case "wrote": {
      const entry = str(o["entry"]);
      return entry === null ? null : { type: "wrote", entry, locale: str(o["locale"]), changeset: str(o["changeset"]) };
    }
    case "changeset": {
      const id = str(o["id"]);
      return id === null ? null : { type: "changeset", id, title: str(o["title"]) ?? "" };
    }
    case "confirm": {
      const toolCall = str(o["toolCall"]);
      const tool = str(o["tool"]);
      if (toolCall === null || tool === null) return null;
      return { type: "confirm", toolCall, tool, input: isObject(o["input"]) ? o["input"] : {}, dryRun: isObject(o["dryRun"]) ? o["dryRun"] : {} };
    }
    case "messages":
      return Array.isArray(o["messages"]) ? { type: "messages", messages: o["messages"].filter(isObject), changeset: str(o["changeset"]) } : null;
    case "usage":
      return { type: "usage", input: num(o["input"]), cacheWrite: num(o["cacheWrite"]), cacheRead: num(o["cacheRead"]), output: num(o["output"]) };
    case "done": {
      const stop = STOPS.find((s) => s === o["stop"]) ?? "failed";
      const problem = isObject(o["problem"]) ? str(o["problem"]["message"]) : null;
      return { type: "done", stop, problem };
    }
    default:
      return null;
  }
}

/**
 * Splits a server-sent event stream into events as its bytes arrive (the WHATWG format: `event:` and `data:` lines, a
 * blank line ending each). Feed it text; it calls `emit` for each complete event.
 */
export function eventSplitter(emit: (name: string, data: string) => void): { push(text: string): void; end(): void } {
  let buffer = "";
  let name: string | null = null;
  let data: string[] = [];
  const line = (text: string) => {
    if (text === "") {
      if (data.length > 0) emit(name ?? "message", data.join("\n"));
      name = null;
      data = [];
      return;
    }
    if (text.startsWith(":")) return;
    const colon = text.indexOf(":");
    const field = colon < 0 ? text : text.slice(0, colon);
    let value = colon < 0 ? "" : text.slice(colon + 1);
    if (value.startsWith(" ")) value = value.slice(1);
    if (field === "event") name = value;
    else if (field === "data") data.push(value);
  };
  const drain = (final: boolean) => {
    let at: number;
    while ((at = buffer.search(/\r\n|\r|\n/)) >= 0) {
      // A carriage return that ends the chunk may be the first half of a CRLF: held until the next chunk says.
      if (!final && buffer[at] === "\r" && at === buffer.length - 1) return;
      const end = buffer[at] === "\r" && buffer[at + 1] === "\n" ? at + 2 : at + 1;
      line(buffer.slice(0, at));
      buffer = buffer.slice(end);
    }
  };
  return {
    push(text) {
      buffer += text;
      drain(false);
    },
    end() {
      drain(true);
      if (buffer.length > 0) line(buffer);
      buffer = "";
      line("");
    },
  };
}

function parseBody(text: string): unknown {
  try {
    return text.length > 0 ? JSON.parse(text) : null;
  } catch {
    return null;
  }
}

/** The assistant's client for the page: the session's token, refreshed once on a 401, as the Authoring API client does. */
export function assistantClientFor(session: Pick<Session, "token" | "refresh">, fetchImpl?: typeof fetch): AssistantClient {
  const doFetch = fetchImpl ?? globalThis.fetch.bind(globalThis);
  const send = async (path: string, init: RequestInit): Promise<Response> => {
    const go = async () =>
      doFetch(path, {
        ...init,
        credentials: "same-origin",
        headers: { ...(init.headers as Record<string, string>), authorization: `Bearer ${await session.token()}` },
      });
    let response = await go();
    if (response.status === 401) {
      await session.refresh();
      response = await go();
    }
    return response;
  };
  const fail = async (response: Response): Promise<never> => {
    throw new AroniaError(toProblem(response.status, parseBody(await response.text())));
  };
  return {
    async state() {
      const response = await send(ASSISTANT_PATH, { method: "GET", headers: { accept: "application/json" } });
      if (!response.ok) return fail(response);
      return parseState(parseBody(await response.text()));
    },
    async turn(request, onEvent, signal) {
      const body: JsonObject = { messages: [...request.messages], changeset: request.changeset };
      if (request.model !== null) body["model"] = request.model;
      if (request.message !== undefined) body["message"] = request.message;
      if (request.context !== undefined) body["context"] = request.context;
      if (request.confirmation !== undefined) body["confirmation"] = { ...request.confirmation };
      const response = await send(`${ASSISTANT_PATH}/turns`, {
        method: "POST",
        headers: { accept: "text/event-stream", "content-type": "application/json" },
        body: JSON.stringify(body),
        ...(signal ? { signal } : {}),
      });
      if (!response.ok) return fail(response);
      const splitter = eventSplitter((name, data) => {
        const event = parseEvent(name, data);
        if (event) onEvent(event);
      });
      if (response.body === null) {
        splitter.push(await response.text());
        splitter.end();
        return;
      }
      const reader = response.body.getReader();
      const decoder = new TextDecoder();
      try {
        for (;;) {
          const { done, value } = await reader.read();
          if (done) break;
          splitter.push(decoder.decode(value, { stream: true }));
        }
        splitter.push(decoder.decode());
        splitter.end();
      } finally {
        reader.releaseLock();
      }
    },
  };
}
