// The assistant on the library (tests and stories): a host that has it on for Ola, its changeset, and conversations
// scripted as Aronia.Assistant returns them. Never imported by the app.
import { accessOf, type Answer, type Call, type Handler, type Json } from "./fakeHost.js";
import { ids, libraryHost } from "./fixtures.js";
import { scriptTurn, type ScriptedTurn } from "./assistantScript.js";
import type { Conversation } from "../src/assistant/conversation.js";
import type { Pointed, Pointer } from "../src/assistant/pointing.js";

const BASE = "/api/authoring/v1";

export const assistantChangeset = "0195f3b0-1a2b-7c3d-8e4f-00000000c0a1";
export const assistantTitle = "Assistant: Make the intro of the spring hours story…";

/** `aronia-config`'s assistant as the stories' and tests' host gives it. */
export const assistantConfig = { models: ["default"], budget: true } as const;

export interface AssistantHostOptions {
  /** `GET /assistant`'s answer: on (default), or off with the host's reason. */
  off?: string;
  /** What is left of today's budget, of 100 000 (default 72 000); 0 is spent. */
  remaining?: number;
  /** The models (default `default`). */
  models?: string[];
  /** How many entries the changeset changes (default 1). */
  entries?: number;
  /** The changeset's state (default open). */
  state?: string;
  /** Answers a turn (`POST /assistant/turns`) before the library does. */
  turn?: (call: Call) => Answer | Promise<Answer>;
}

const permissions = ["content.read", "content.write", "content.publish", "content.visibility", "changesets.approve", "tokens.manage", "users.manage", "assistant.use"];

/** The assistant's changeset as `changesets.get` answers. */
export function assistantChangesetView(entries = 1, state = "open"): { [key: string]: Json } {
  return {
    id: assistantChangeset,
    title: assistantTitle,
    description: "Make the intro of the spring hours story shorter",
    kind: "named",
    state,
    owner: { kind: "user", id: "ola@example.com", name: "Ola Nordmann", client: null, agent: false },
    publishAt: null,
    version: 3,
    contentHash: "c".repeat(64),
    createdAt: "2026-11-29T09:40:00Z",
    updatedAt: "2026-11-29T09:45:00Z",
    publishedAt: null,
    failure: null,
    entries: [ids.springHours, ids.oldExhibition, ids.hours].slice(0, entries).map((id) => ({ id, type: "newsStory", title: "Spring opening hours", created: false, parts: [], changes: [{ kind: "update", locale: "en" }] })),
    conflicts: 0,
    review: { requested: false, approved: false, approvalStale: false, steps: [], required: false, approvals: 0, needed: 0 },
  };
}

/** The library with the assistant on for Ola (who holds `assistant.use`), its state, its changeset and the turns given. */
export function assistantHost(options: AssistantHostOptions = {}): Handler {
  const library = libraryHost();
  return async (call: Call) => {
    const path = new URL(call.path, "https://cms.example.com").pathname;
    if (path === `${BASE}/assistant/turns` && options.turn) {
      const answer = await options.turn(call);
      if (answer) return answer;
    }
    if (path === `${BASE}/assistant`) {
      const remaining = options.remaining ?? 72_000;
      return {
        status: 200,
        body: {
          on: options.off === undefined,
          off: options.off ?? null,
          models: options.models ?? ["default"],
          defaultModel: (options.models ?? ["default"])[0]!,
          budget: { day: "2026-11-29", daily: 100_000, used: 100_000 - remaining, remaining },
        },
      };
    }
    if (path === `${BASE}/changesets/${assistantChangeset}` && call.method === "GET") return { status: 200, body: assistantChangesetView(options.entries ?? 1, options.state) };
    if (path === `${BASE}/changesets/${assistantChangeset}/abandon`) return { status: 200, headers: { "aronia-confirm-token": "ct_abandon" }, body: { ...assistantChangesetView(options.entries ?? 1), state: "abandoned" } };
    const answer = await library(call);
    if (path === `${BASE}/access` && answer && "body" in answer && answer.body && typeof answer.body === "object" && !Array.isArray(answer.body)) {
      return { ...answer, body: { ...answer.body, ...accessOf({ permissions }), operations: (answer.body as { operations: Json }).operations } };
    }
    return answer;
  };
}

/** The first turn: the intro of a story shortened in a changeset the turn made. */
export const shortenTurn: ScriptedTurn = {
  person: "Make the intro of the spring hours story shorter",
  changeset: { id: assistantChangeset, title: assistantTitle, made: true },
  parts: [
    { call: { id: "c1", tool: "search", input: { q: "spring hours" }, result: { items: [{ entry: { id: ids.springHours, title: "Spring opening hours" } }] } } },
    { call: { id: "c2", tool: "get_entry", input: { entry: ids.springHours, select: "summary" }, result: { id: ids.springHours, locale: "en", sys: { title: "Spring opening hours" }, fields: { summary: "…" } } } },
    {
      call: {
        id: "c3",
        tool: "update_entry",
        input: { entry: ids.springHours, locale: "en", fields: { summary: "Open until eight on weekdays from April." } },
        result: { entry: { id: ids.springHours, locale: "en", sys: { title: "Spring opening hours" } }, changes: [{ path: "summary" }] },
        wrote: { entry: ids.springHours, locale: "en" },
      },
    },
    { say: "Done. I cut the summary of **Spring opening hours** to one sentence:\n\n> Open until eight on weekdays from April.\n\nThe change is in the changeset; open it to review and publish." },
  ],
};

/** What the delete's dry run showed. */
const deleteDryRun: { [key: string]: Json } = {
  entry: { id: ids.oldExhibition, locale: "en", sys: { title: "Winter exhibition" } },
  changes: [],
  warnings: [{ code: "referenced", path: null, message: "The main menu links to it; the link will go nowhere." }],
  dryRun: true,
};

/** The second turn: a delete the host asks the person to confirm. */
export const deleteTurn: ScriptedTurn = {
  person: "Delete the old winter exhibition page",
  changeset: { id: assistantChangeset, title: assistantTitle },
  parts: [
    { say: "I'll delete **Winter exhibition**; it asks you first." },
    {
      call: {
        id: "c4",
        tool: "delete_entry",
        input: { entry: ids.oldExhibition },
        outcome: "confirm",
        dryRun: deleteDryRun,
      },
    },
  ],
};

/** A turn with a refusal: someone else has the page open under blocking leases. */
export const refusedTurn: ScriptedTurn = {
  person: "Give the about page a friendlier title",
  changeset: { id: assistantChangeset, title: assistantTitle },
  parts: [
    { call: { id: "c5", tool: "update_entry", input: { entry: ids.about, locale: "en", fields: { title: "About the library" } }, outcome: "refused", reason: "draftLeased" } },
    { say: "Nora has **About us** open right now, so I couldn't change it. Ask again when she is done." },
  ],
};

const first = scriptTurn([], shortenTurn);
const asking = scriptTurn(first.messages, deleteTurn);

/** Conversations as the panel keeps them. */
export const conversations: { [name: string]: Conversation } = {
  edited: { model: "default", changeset: { id: assistantChangeset, title: assistantTitle }, messages: first.messages, pending: null, end: null },
  asking: {
    model: "default",
    changeset: { id: assistantChangeset, title: assistantTitle },
    messages: asking.messages,
    pending: {
      toolCall: "c4",
      tool: "delete_entry",
      input: { entry: ids.oldExhibition },
      dryRun: deleteDryRun,
    },
    end: null,
  },
  refused: { model: "default", changeset: { id: assistantChangeset, title: assistantTitle }, messages: scriptTurn(first.messages, refusedTurn).messages, pending: null, end: null },
  steps: { model: "default", changeset: { id: assistantChangeset, title: assistantTitle }, messages: first.messages, pending: null, end: { stop: "steps", problem: null, reason: null } },
  failed: { model: "default", changeset: { id: assistantChangeset, title: assistantTitle }, messages: first.messages, pending: null, end: { stop: "failed", problem: "The model provider (openai) failed mid-answer: overloaded", reason: null } },
  unknown: {
    model: "default",
    changeset: { id: assistantChangeset, title: assistantTitle },
    messages: scriptTurn(first.messages, { ...refusedTurn, parts: [{ call: { id: "c5", tool: "update_entry", input: { entry: ids.about, locale: "en", fields: { title: "About the library" } }, outcome: "refused", reason: "outcomeUnknown" } }] }).messages,
    pending: null,
    end: { stop: "failed", problem: "The assistant started another answer to you, so this one ended.", reason: "turnRunning" },
  },
};

/** What the person pointed at on the page (M22-C): the story's heading, read from its draft. */
export const pointedHeading: Pointed = { entry: ids.springHours, locale: "en", path: "heading", field: "Heading", title: "Spring opening hours", changeset: null };

/** A pointer as a page with a preview offers it (M22-C), for stories: pointing on or off, or a page that can't be pointed at. */
export function storyPointer(options: { can?: boolean; pointing?: boolean } = {}): Pointer {
  return { can: options.can ?? true, pointing: options.pointing ?? false, start: () => undefined, stop: () => undefined };
}

/** A turn asked pointing at the heading (M22-C): the person's message says what it was sent with. */
export const pointedTurn: ScriptedTurn = {
  person: "Make this shorter",
  context: { route: "/admin/preview", layer: "shared", page: { site: "main", path: "/spring-opening-hours" }, pointed: { entry: ids.springHours, locale: "en", path: "heading", layer: "shared", field: "Heading", title: "Spring opening hours", value: "Spring opening hours at the main library" } },
  changeset: { id: assistantChangeset, title: assistantTitle, made: true },
  parts: [
    {
      call: {
        id: "p1",
        tool: "update_entry",
        input: { entry: ids.springHours, locale: "en", set: { heading: "Spring opening hours" } },
        result: { entry: { id: ids.springHours, locale: "en", sys: { title: "Spring opening hours" } }, changes: [{ path: "heading" }] },
        wrote: { entry: ids.springHours, locale: "en" },
      },
    },
    { say: "Shortened the heading to **Spring opening hours**. The preview shows the changeset now." },
  ],
};

conversations["pointed"] = { model: "default", changeset: { id: assistantChangeset, title: assistantTitle }, messages: scriptTurn([], pointedTurn).messages, pending: null, end: null };
