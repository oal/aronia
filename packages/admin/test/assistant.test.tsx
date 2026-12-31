// M22-B, the assistant's panel against the fake host (docs/spec/13-admin.md#the-assistant-m22): shown only when the host
// has it on and the person holds assistant.use; a turn streamed as events (text, tool rows), its `messages` replacing the
// transcript; a confirmation answered both ways; the conversation kept in sessionStorage per user and forgotten on
// sign-out; the off, budget and refusal states; Stop; New conversation with Keep or Abandon; the keyboard; an open form
// reading its draft again after the assistant's write; the wire's event parsing.
import { act, cleanup, fireEvent, render, screen, waitFor, within } from "@testing-library/react";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { useState } from "react";
import { conversations, assistantChangeset, assistantChangesetView, assistantConfig, assistantHost, assistantTitle, deleteTurn, shortenTurn, type AssistantHostOptions } from "../testing/assistantFixtures.js";
import { gate, scriptTurn, turnAnswer } from "../testing/assistantScript.js";
import { FakeAdmin, servicesFor, testQueryClient } from "../testing/fakeHost.js";
import { forgetConversations, liveAfter, readConversation, startLive, storageKey, transcript, writeConversation } from "../src/assistant/conversation.js";
import { assistantClientFor, eventSplitter, parseEvent, readAssistantConfig, type TurnEvent } from "../src/assistant/wire.js";
import { useAssistantLink } from "../src/assistant/AssistantProvider.js";
import { ids } from "../testing/fixtures.js";
import { StoryRouter } from "../testing/StoryRouter.js";
import { Frame } from "../src/components/Shell.js";
import { axeViolations, fakeHost, problem, renderAt, sizeWindow, type Call, type Json } from "./harness.js";

// The panel stands open beside the page.
beforeEach(() => sizeWindow());
afterEach(() => {
  cleanup();
  sessionStorage.clear();
  localStorage.clear();
});

const BASE = "/api/authoring/v1";
const USER = "ola@example.com";
const pathOf = (call: Call) => new URL(call.path, "https://cms.example.com").pathname;
const turns = (host: { calls: Call[] }) => host.calls.filter((c) => pathOf(c) === `${BASE}/assistant/turns`);

function setup(options: AssistantHostOptions = {}, path = "/settings", assistant: typeof assistantConfig | null = assistantConfig) {
  const host = fakeHost(assistantHost(options));
  const rendered = renderAt(path, host, { assistant });
  return { host, ...rendered };
}

async function openPanel() {
  const button = await screen.findByTestId("panel-tab-assistant");
  // On a narrow window the panel is closed at first.
  if (screen.getByTestId("panel").hidden) fireEvent.click(screen.getByTestId("panel-toggle"));
  fireEvent.click(button);
  return screen.findByTestId("assistant-panel");
}

async function type(text: string) {
  const box = await screen.findByTestId("assistant-box");
  fireEvent.change(box, { target: { value: text } });
  return box;
}

describe("whether the assistant shows", () => {
  it("shows its tab only when the host has it on and the person may use it", async () => {
    // Without aronia-config's assistant: no tab, even with the permission.
    setup({}, "/", null);
    await screen.findByRole("tab", { name: "Today" });
    expect(screen.queryByTestId("panel-tab-assistant")).toBeNull();
    cleanup();
    // On, but without assistant.use: none either.
    const host = fakeHost(() => undefined);
    renderAt("/", host, { assistant: assistantConfig });
    await screen.findByRole("tab", { name: "Today" });
    await act(() => new Promise((r) => setTimeout(r, 20)));
    expect(screen.queryByTestId("panel-tab-assistant")).toBeNull();
    cleanup();
    // Both: the tab, after Site and Today.
    setup();
    expect(await screen.findByTestId("panel-tab-assistant")).toHaveProperty("textContent", "Assistant");
  });

  it("reads aronia-config's assistant defensively", () => {
    expect(readAssistantConfig({ models: ["default", 3, ""], budget: true })).toEqual({ models: ["default"], budget: true });
    expect(readAssistantConfig({ models: [] })).toBeNull();
    expect(readAssistantConfig(null)).toBeNull();
  });

  it("opens with focus in the box, closes with the panel on Escape with focus back on its button, and passes axe", async () => {
    setup();
    const panel = await openPanel();
    const box = await screen.findByTestId("assistant-box");
    await waitFor(() => expect(document.activeElement).toBe(box));
    expect(screen.getByTestId("panel-tab-assistant").getAttribute("aria-selected")).toBe("true");
    expect(within(panel).getByRole("log", { name: "Conversation" })).toBeTruthy();
    await screen.findByText("72% of daily budget remaining");
    expect(await axeViolations()).toEqual([]);
    fireEvent.keyDown(box, { key: "Escape" });
    await waitFor(() => expect(screen.getByTestId("panel").hidden).toBe(true));
    await waitFor(() => expect(document.activeElement).toBe(screen.getByTestId("panel-toggle")));
  });

  it("opens from the palette's Ask the assistant", async () => {
    setup();
    fireEvent.click(await screen.findByRole("tab", { name: "Site" }));
    fireEvent.click(screen.getByTestId("palette-input"));
    const option = await screen.findByRole("option", { name: "Ask assistant" });
    fireEvent.click(option);
    await screen.findByTestId("assistant-panel");
  });

  it("says when the host has it off, and keeps the box closed", async () => {
    setup({ off: "no model is configured (Aronia:Assistant:Models)." });
    await openPanel();
    const notice = await screen.findByTestId("assistant-off");
    expect(notice.textContent).toContain("Assistant is disabled");
    expect(notice.textContent).toContain("no model is configured");
    expect((screen.getByTestId("assistant-box") as HTMLTextAreaElement).disabled).toBe(true);
  });

  it("says when today's budget is spent", async () => {
    setup({ remaining: 0 });
    await openPanel();
    expect((await screen.findByTestId("assistant-spent")).textContent).toContain("Daily limit reached");
    expect((screen.getByTestId("assistant-box") as HTMLTextAreaElement).disabled).toBe(true);
  });

  it("is in Norwegian with a Norwegian person", async () => {
    const host = fakeHost(assistantHost());
    renderAt("/", host, { assistant: assistantConfig, browserLanguages: ["nb-NO"] });
    fireEvent.click(await screen.findByTestId("panel-tab-assistant"));
    await screen.findByRole("log", { name: "Samtale" });
    expect(screen.getByTestId("assistant-send").textContent).toBe("Send");
    expect((screen.getByTestId("assistant-box") as HTMLTextAreaElement).placeholder).toBe("Be om en endring …");
  });
});

describe("a turn that ends out of sight", () => {
  const said = () => screen.getByTestId("assistant-waits").textContent;
  const toggle = () => screen.getByTestId("panel-toggle");
  const tab = () => screen.getByTestId("panel-tab-assistant");
  const ends = {
    answer: { turn: scriptTurn([], shortenTurn), says: "Assistant replied." },
    question: { turn: scriptTurn([], deleteTurn), says: "Waiting for your answer." },
    failure: { turn: scriptTurn([], { person: "Shorten it.", parts: [], stop: "failed", reason: "providerError" }), says: "Assistant didn't finish." },
  } as const;

  /** A press as a browser makes it: the control takes the focus. */
  const press = (el: HTMLElement) => {
    act(() => el.focus());
    fireEvent.click(el);
  };

  /** Asks, leaves for `leave` while the turn runs, and lets it end there. */
  async function endsAway(kind: keyof typeof ends, leave: () => void) {
    const hold = gate();
    setup({
      turn: async () => {
        await hold.until;
        return turnAnswer(ends[kind].turn);
      },
    });
    await openPanel();
    fireEvent.keyDown(await type("Do it."), { key: "Enter" });
    await screen.findByTestId("assistant-stop");
    leave();
    expect(said()).toBe("");
    await act(async () => hold.release());
    await waitFor(() => expect(said()).toBe(ends[kind].says));
  }

  it.each(["answer", "question", "failure"] as const)("marks the tab and says it once from the frame: %s, with another tab shown", async (kind) => {
    await endsAway(kind, () => press(screen.getByRole("tab", { name: "Site" })));
    expect(screen.getByRole("tab", { name: `Assistant ${ends[kind].says}` })).toBe(tab());
    // The panel is open: its button says nothing of the assistant.
    expect(toggle().getAttribute("aria-label")).toBe("Panel. 1 waiting for you");
    // What is hidden says nothing itself and takes no focus.
    expect(screen.getByTestId("assistant-status").textContent).toBe("");
    expect(screen.getByTestId("assistant-panel").contains(document.activeElement)).toBe(false);
    expect(await axeViolations()).toEqual([]);
    // Seen: the message goes, and the focus is at what waits. A question keeps its mark until it is answered.
    const marked = kind === "question" ? `Assistant? ${ends[kind].says}` : "Assistant";
    fireEvent.click(tab());
    await waitFor(() => expect(tab().textContent).toBe(marked));
    expect(said()).toBe("");
    const at = kind === "question" ? within(screen.getByTestId("assistant-confirm")).getByRole("heading") : screen.getByTestId("assistant-box");
    await waitFor(() => expect(document.activeElement).toBe(at));
    fireEvent.click(screen.getByRole("tab", { name: "Site" }));
    expect(tab().textContent).toBe(marked);
    // Not said again.
    expect(said()).toBe("");
    if (kind !== "question") return;
    fireEvent.click(tab());
    fireEvent.click(screen.getByTestId("assistant-decline"));
    await waitFor(() => expect(screen.queryByTestId("assistant-confirm")).toBeNull());
    await waitFor(() => expect(tab().textContent).toBe("Assistant"));
  });

  it.each([1440, 390])("marks the panel's button while the panel is closed, at %s px", async (width) => {
    sizeWindow(width);
    await endsAway("question", () => fireEvent.click(toggle()));
    expect(screen.getByRole("button", { name: "Panel. 1 waiting for you. Waiting for your answer." })).toBe(toggle());
    fireEvent.click(toggle());
    await waitFor(() => expect(toggle().getAttribute("aria-label")).toBe("Panel. 1 waiting for you"));
    await waitFor(() => expect(document.activeElement).toBe(within(screen.getByTestId("assistant-confirm")).getByRole("heading")));
    // Looked at, not answered: the button says so again once the panel is closed.
    fireEvent.click(toggle());
    expect(toggle().getAttribute("aria-label")).toBe("Panel. 1 waiting for you. Waiting for your answer.");
  });

  it("takes no focus when its tab is passed with the arrow keys", async () => {
    await endsAway("question", () => fireEvent.click(screen.getByRole("tab", { name: /^Today/ })));
    const today = screen.getByRole("tab", { name: /^Today/ });
    act(() => today.focus());
    fireEvent.keyDown(today, { key: "ArrowRight" });
    await waitFor(() => expect(tab().getAttribute("aria-selected")).toBe("true"));
    await act(() => new Promise((r) => setTimeout(r, 20)));
    expect(document.activeElement).toBe(tab());
  });

  it("marks a question the tab still had when the page loads", async () => {
    sessionStorage.setItem(storageKey(USER), JSON.stringify(conversations["asking"]));
    setup();
    expect(await screen.findByRole("tab", { name: "Assistant Waiting for your answer." })).toBeTruthy();
  });
});

describe("a turn", () => {
  it("streams text and tool rows, then takes the host's messages as the conversation", async () => {
    const hold = gate();
    const script = scriptTurn([], { ...shortenTurn, hold: { after: 8, until: hold.until } });
    // The host's `messages` is what counts: its last text differs from what streamed, and replaces it.
    const final = structuredClone(script.messages);
    const said = final[final.length - 1]!["content"] as { [key: string]: Json }[];
    said[0]!["text"] = "Shortened. The **summary** is now one sentence.";
    const events = script.events.map((e) => ("event" in e && e.event === "messages" ? { event: "messages", data: { messages: final, changeset: assistantChangeset } } : e));
    const { host } = setup({ turn: () => ({ status: 200, events }) });
    await openPanel();
    const box = await type(shortenTurn.person!);
    fireEvent.keyDown(box, { key: "Enter" });
    // The person's message shows at once; the log is busy (streamed text isn't read out piece by piece).
    const log = await screen.findByRole("log");
    await waitFor(() => expect(log.getAttribute("aria-busy")).toBe("true"));
    expect(within(log).getByTestId("assistant-person").textContent).toContain(shortenTurn.person!);
    await waitFor(() => expect(within(log).getAllByTestId("assistant-tool").length).toBeGreaterThanOrEqual(2));
    expect(screen.getByTestId("assistant-stop")).toBeTruthy();
    expect((box as HTMLTextAreaElement).value).toBe("");
    // The first write made the changeset: its card, and the offer to work in it.
    await screen.findByTestId("assistant-changeset");
    hold.release();
    await waitFor(() => expect(log.getAttribute("aria-busy")).toBe("false"));
    await waitFor(() => expect(within(log).getByTestId("assistant-text").textContent).toContain("Shortened. The summary is now one sentence."));
    // The log isn't read out as it changes; the answer is said once, when it is complete.
    expect(log.getAttribute("aria-live")).toBe("off");
    await waitFor(() => expect(screen.getByTestId("assistant-status").textContent).toContain("Shortened. The **summary** is now one sentence."));
    expect(log.textContent).not.toContain("cut the summary");
    // The rows say what each did, linking to the entry at the changeset.
    const rows = within(log).getAllByTestId("assistant-tool");
    expect(rows.map((r) => r.textContent)).toEqual([expect.stringContaining("Searched for “spring hours”"), expect.stringContaining("Read Spring opening hours"), expect.stringContaining("Updated Spring opening hours (en)")]);
    expect(within(rows[2]!).getByRole("link").getAttribute("href")).toBe(`/admin/entries/${ids.springHours}?locale=en&changeset=${assistantChangeset}`);
    expect(screen.getByTestId("assistant-switch").textContent).toContain("Switch to request");
    // The request: the message, no changeset yet, the context as structured data.
    const sent = turns(host)[0]!.body as { [key: string]: Json };
    expect(sent["message"]).toBe(shortenTurn.person);
    expect(sent["changeset"]).toBeNull();
    expect(sent["messages"]).toEqual([]);
    const context = sent["context"] as { [key: string]: Json };
    expect(context["route"]).toBe("/admin/settings");
    expect(context["language"]).toBe("en");
    expect(context["layer"]).toBe("shared");
    expect(context["person"]).toBe("Ola Nordmann");
    expect(typeof context["timeZone"]).toBe("string");
    expect(context["today"]).toMatch(/^\d{4}-\d{2}-\d{2}$/);
    // Kept in this tab for the person, as the host returned it (stored just after what the screen shows).
    await waitFor(() => expect(readConversation(USER).messages).toEqual(final));
    const kept = readConversation(USER);
    expect(kept.changeset?.id).toBe(assistantChangeset);
    expect(kept.model).toBe("default");
  });

  it("shows the written entry even when a changeset read begun before the write answers last", async () => {
    const stale = gate();
    const afterWrite = gate();
    let reads = 0;
    const script = scriptTurn([], {
      person: "Translate this post to Norwegian.",
      changeset: { id: assistantChangeset, title: assistantTitle, made: true },
      parts: [
        {
          call: {
            id: "t1",
            tool: "add_locale",
            input: { entry: ids.springHours, locale: "nb" },
            result: { entry: { id: ids.springHours, locale: "nb", sys: { title: "Spring opening hours" } }, changes: [{ path: "heading" }] },
            wrote: { entry: ids.springHours, locale: "nb" },
          },
        },
        { say: "Translated it." },
      ],
    });
    const wroteAt = script.events.findIndex((step) => "event" in step && step.event === "wrote");
    const events = [...script.events.slice(0, wroteAt + 1), { wait: afterWrite.until }, ...script.events.slice(wroteAt + 1)];
    const base = assistantHost({ turn: () => ({ status: 200, events }) });
    const host = fakeHost(async (call) => {
      const path = new URL(call.path, "https://cms.example.com").pathname;
      if (call.method === "GET" && path === `${BASE}/changesets/${assistantChangeset}`) {
        reads++;
        if (reads === 1) {
          await stale.until;
          return { status: 200, body: assistantChangesetView(0) };
        }
        return { status: 200, body: assistantChangesetView(1) };
      }
      const answer = await base(call);
      if (path !== `${BASE}/access` || !answer || !("body" in answer) || typeof answer.body !== "object" || answer.body === null || Array.isArray(answer.body)) return answer;
      const body = answer.body;
      const operations = Array.isArray(body["operations"]) ? body["operations"] : [];
      return { ...answer, body: { ...body, operations: [...operations, "preview.createToken"] } };
    });
    renderAt("/settings", host, { assistant: assistantConfig, previewUrl: "https://preview.example.com/__aronia/preview?path=/#token={token}" });
    await openPanel();
    fireEvent.keyDown(await type("Translate this post to Norwegian."), { key: "Enter" });
    // The card reads the changeset while the turn is still writing: this read sees no entries and answers after the write.
    await waitFor(() => expect(reads).toBe(1));
    const card = await screen.findByTestId("assistant-changeset");
    // The `wrote` event alone refreshes the card, while the stream is held before the turn settles and the old read is held.
    await waitFor(() => expect(card.textContent).toContain("Changes 1 entry"));
    expect(within(card).getByTestId("assistant-changeset-preview")).toBeTruthy();
    // The old read now answers with no entries: it must not overwrite the fresh one.
    stale.release();
    afterWrite.release();
    await waitFor(() => expect(screen.getByRole("log").getAttribute("aria-busy")).toBe("false"));
    await waitFor(() => expect(screen.getByTestId("assistant-changeset").textContent).toContain("Changes 1 entry"));
    expect(within(screen.getByTestId("assistant-changeset")).getByTestId("assistant-changeset-preview")).toBeTruthy();
  });

  it("reads the changeset again when a turn settles, with no write event", async () => {
    sessionStorage.setItem(storageKey(USER), JSON.stringify(conversations["edited"]));
    let reviewed = false;
    const base = assistantHost({
      turn: () => {
        reviewed = true;
        return turnAnswer(
          scriptTurn(conversations["edited"]!.messages, {
            person: "Thanks",
            changeset: { id: assistantChangeset, title: assistantTitle },
            parts: [{ say: "You're welcome." }],
          }),
        );
      },
    });
    const host = fakeHost(async (call) => {
      const path = new URL(call.path, "https://cms.example.com").pathname;
      if (call.method === "GET" && path === `${BASE}/changesets/${assistantChangeset}`) return { status: 200, body: assistantChangesetView(1, reviewed ? "in_review" : "open") };
      return base(call);
    });
    renderAt("/settings", host, { assistant: assistantConfig });
    await openPanel();
    const card = await screen.findByTestId("assistant-changeset");
    await waitFor(() => expect(card.textContent).toContain("Changes 1 entry"));
    expect(card.textContent).not.toContain("In review");
    fireEvent.keyDown(await type("Thanks"), { key: "Enter" });
    await screen.findByText("You're welcome.");
    await waitFor(() => expect(screen.getByRole("log").getAttribute("aria-busy")).toBe("false"));
    await waitFor(() => expect(screen.getByTestId("assistant-changeset").textContent).toContain("In review"));
  });

  it("reads the changeset again when request_review succeeds, before the turn ends", async () => {
    sessionStorage.setItem(storageKey(USER), JSON.stringify(conversations["edited"]));
    let reviewed = false;
    const afterReview = gate();
    const script = scriptTurn(conversations["edited"]!.messages, {
      person: "Ask for review.",
      changeset: { id: assistantChangeset, title: assistantTitle },
      parts: [
        {
          call: {
            id: "r1",
            tool: "request_review",
            input: { changeset: assistantChangeset, comment: "Ready" },
            result: { id: assistantChangeset, state: "in_review" },
          },
        },
        { say: "Asked for review." },
      ],
    });
    const callAt = script.events.findIndex(
      (step) => "event" in step && step.event === "tool" && typeof step.data === "object" && step.data !== null && !Array.isArray(step.data) && step.data["outcome"] === "ok",
    );
    const events = [...script.events.slice(0, callAt + 1), { wait: afterReview.until }, ...script.events.slice(callAt + 1)];
    const base = assistantHost({ turn: () => ({ status: 200, events }) });
    const host = fakeHost(async (call) => {
      const path = new URL(call.path, "https://cms.example.com").pathname;
      if (path === `${BASE}/assistant/turns`) reviewed = true;
      if (call.method === "GET" && path === `${BASE}/changesets/${assistantChangeset}`) return { status: 200, body: assistantChangesetView(1, reviewed ? "in_review" : "open") };
      return base(call);
    });
    renderAt("/settings", host, { assistant: assistantConfig });
    await openPanel();
    const card = await screen.findByTestId("assistant-changeset");
    await waitFor(() => expect(card.textContent).toContain("Changes 1 entry"));
    fireEvent.keyDown(await type("Ask for review."), { key: "Enter" });
    // The stream is held right after request_review's success, before the turn's `messages` and `done`.
    await waitFor(() => expect(screen.getByTestId("assistant-changeset").textContent).toContain("In review"));
    afterReview.release();
    await screen.findByText("Asked for review.");
  });

  it("sends the conversation back as it was kept, with its changeset", async () => {
    sessionStorage.setItem(storageKey(USER), JSON.stringify(conversations["edited"]));
    const next = scriptTurn(conversations["edited"]!.messages, { person: "Thanks", changeset: { id: assistantChangeset, title: "" }, parts: [{ say: "You're welcome." }] });
    const { host } = setup({ turn: () => turnAnswer(next) });
    await openPanel();
    // Restored from sessionStorage: the transcript and the changeset card.
    await screen.findByText("Make the intro of the spring hours story shorter");
    await screen.findByTestId("assistant-changeset");
    const box = await type("Thanks");
    fireEvent.click(screen.getByTestId("assistant-send"));
    await screen.findByText("You're welcome.");
    const sent = turns(host)[0]!.body as { [key: string]: Json };
    expect(sent["messages"]).toEqual(conversations["edited"]!.messages);
    expect(sent["changeset"]).toBe(assistantChangeset);
    expect(sent["model"]).toBe("default");
    void box;
  });

  it("keeps Shift+Enter for a new line, and Enter sends", async () => {
    const { host } = setup({ turn: () => turnAnswer(scriptTurn([], { person: "Hi", parts: [{ say: "Hello." }] })) });
    await openPanel();
    const box = await type("Hi");
    fireEvent.keyDown(box, { key: "Enter", shiftKey: true });
    expect(turns(host)).toHaveLength(0);
    fireEvent.keyDown(box, { key: "Enter" });
    await screen.findByText("Hello.");
    expect(turns(host)).toHaveLength(1);
  });

  it("asks before a delete, and sends the answer: Apply, or Don't", async () => {
    sessionStorage.setItem(storageKey(USER), JSON.stringify(conversations["edited"]));
    const asked = scriptTurn(conversations["edited"]!.messages, deleteTurn);
    let round = 0;
    const { host } = setup({
      turn: (call) => {
        round++;
        const body = call.body as { [key: string]: Json };
        if (round === 1) return turnAnswer(asked);
        const apply = (body["confirmation"] as { apply: boolean }).apply;
        return turnAnswer(
          scriptTurn(asked.messages, {
            person: null,
            answer: { toolCall: "c4", apply, result: { entry: { id: ids.oldExhibition, sys: { title: "Winter exhibition" } } } },
            changeset: { id: assistantChangeset, title: "" },
            parts: [{ say: apply ? "Deleted it." : "Kept it." }],
          }),
        );
      },
    });
    await openPanel();
    await type(deleteTurn.person!);
    fireEvent.click(screen.getByTestId("assistant-send"));
    const card = await screen.findByTestId("assistant-confirm");
    expect(within(card).getByRole("heading").textContent).toBe("Delete Winter exhibition?");
    expect(card.textContent).toContain("The main menu links to it");
    // The box waits for the answer.
    expect((screen.getByTestId("assistant-box") as HTMLTextAreaElement).disabled).toBe(true);
    expect(await axeViolations()).toEqual([]);
    fireEvent.click(within(card).getByTestId("assistant-decline"));
    await screen.findByText("Kept it.");
    await waitFor(() => expect(screen.getByRole("log").getAttribute("aria-busy")).toBe("false"));
    const declined = turns(host)[1]!.body as { [key: string]: Json };
    expect(declined["confirmation"]).toEqual({ toolCall: "c4", apply: false });
    expect(declined["message"]).toBeUndefined();
    expect(screen.queryByTestId("assistant-confirm")).toBeNull();
    const row = screen.getAllByTestId("assistant-tool").at(-1)!;
    expect(row.getAttribute("data-outcome")).toBe("declined");
    expect(row.textContent).toContain("Declined — no changes made.");
  });

  it("applies a confirmation", async () => {
    sessionStorage.setItem(storageKey(USER), JSON.stringify(conversations["asking"]));
    const { host } = setup({
      turn: () =>
        turnAnswer(
          scriptTurn(conversations["asking"]!.messages, {
            person: null,
            answer: { toolCall: "c4", apply: true, result: { entry: { id: ids.oldExhibition, sys: { title: "Winter exhibition" } } } },
            changeset: { id: assistantChangeset, title: "" },
            parts: [{ say: "Deleted it." }],
          }),
        ),
    });
    await openPanel();
    fireEvent.click(await screen.findByTestId("assistant-apply"));
    await screen.findByText("Deleted it.");
    expect((turns(host)[0]!.body as { [key: string]: Json })["confirmation"]).toEqual({ toolCall: "c4", apply: true });
    await waitFor(() => expect(screen.getByRole("log").getAttribute("aria-busy")).toBe("false"));
    await waitFor(() => expect(readConversation(USER).pending).toBeNull());
    const row = screen.getAllByTestId("assistant-tool").at(-1)!;
    expect(row.getAttribute("data-outcome")).toBe("ok");
    expect(row.textContent).toContain("Deleted Winter exhibition");
  });

  it("stops a turn after a write: names what it changed, and doesn't put the message back", async () => {
    const hold = gate();
    // Held after the update's end and its `wrote`.
    const script = scriptTurn([], { ...shortenTurn, hold: { after: 8, until: hold.until } });
    setup({ turn: () => turnAnswer(script) });
    await openPanel();
    const box = await type(shortenTurn.person!);
    fireEvent.keyDown(box, { key: "Enter" });
    await waitFor(() => expect(screen.getAllByTestId("assistant-tool")).toHaveLength(3));
    fireEvent.click(await screen.findByTestId("assistant-stop"));
    const notice = await screen.findByTestId("assistant-stopped");
    expect(notice.textContent).toContain("Changes saved to the request:");
    expect(notice.textContent).toContain("This turn wasn't saved");
    // Only the write, not the search and the read.
    const changed = within(notice).getAllByTestId("assistant-tool");
    expect(changed.map((r) => r.textContent)).toEqual([expect.stringContaining("Updated")]);
    expect(within(changed[0]!).getByRole("link").getAttribute("href")).toBe(`/admin/entries/${ids.springHours}?locale=en&changeset=${assistantChangeset}`);
    // The person's message shows with it; the box stays empty, so asking again isn't a click away.
    expect(screen.getByTestId("assistant-person").textContent).toContain(shortenTurn.person!);
    expect((box as HTMLTextAreaElement).value).toBe("");
    expect(readConversation(USER).messages).toEqual([]);
    hold.release();
  });

  it("stops a turn before any step: the message goes back into the box", async () => {
    const hold = gate();
    const script = scriptTurn([], { ...shortenTurn, hold: { after: 0, until: hold.until } });
    setup({ turn: () => turnAnswer(script) });
    await openPanel();
    const box = await type(shortenTurn.person!);
    fireEvent.keyDown(box, { key: "Enter" });
    fireEvent.click(await screen.findByTestId("assistant-stop"));
    expect((await screen.findByTestId("assistant-stopped")).textContent).toContain("Your message has been restored.");
    expect((box as HTMLTextAreaElement).value).toBe(shortenTurn.person);
    hold.release();
  });

  it("keeps a confirmation when its answer fails before the stream, and answers it again", async () => {
    sessionStorage.setItem(storageKey(USER), JSON.stringify(conversations["asking"]));
    let round = 0;
    const { host } = setup({
      turn: () => {
        round++;
        if (round === 1) return problem(429, "usage", "rateLimited", "Too many requests.", "Wait a moment.");
        return turnAnswer(
          scriptTurn(conversations["asking"]!.messages, {
            person: null,
            answer: { toolCall: "c4", apply: true, result: { entry: { id: ids.oldExhibition, sys: { title: "Winter exhibition" } } } },
            changeset: { id: assistantChangeset, title: "" },
            parts: [{ say: "Deleted it." }],
          }),
        );
      },
    });
    await openPanel();
    fireEvent.click(await screen.findByTestId("assistant-apply"));
    await screen.findByRole("alert");
    // Still asking: the card, the row waiting (not "not run"), and the confirmation kept for a reload.
    const card = await screen.findByTestId("assistant-confirm");
    const row = screen.getAllByTestId("assistant-tool").at(-1)!;
    expect(row.getAttribute("data-outcome")).toBe("confirm");
    expect(row.textContent).toContain("Delete ");
    expect(row.textContent).not.toContain("Deleted");
    expect(readConversation(USER).pending?.toolCall).toBe("c4");
    fireEvent.click(within(card).getByTestId("assistant-apply"));
    await screen.findByText("Deleted it.");
    expect(turns(host).map((c) => (c.body as { [key: string]: Json })["confirmation"])).toEqual([
      { toolCall: "c4", apply: true },
      { toolCall: "c4", apply: true },
    ]);
    await waitFor(() => expect(readConversation(USER).pending).toBeNull());
  });

  it("keeps a confirmation through a Stop and a reload while its answer runs", async () => {
    sessionStorage.setItem(storageKey(USER), JSON.stringify(conversations["asking"]));
    const hold = gate();
    setup({ turn: () => ({ status: 200, events: [{ wait: hold.until }] }) });
    await openPanel();
    fireEvent.click(await screen.findByTestId("assistant-apply"));
    await screen.findByTestId("assistant-stop");
    // While the answer runs the card is gone, but the tab still keeps the confirmation (a reload brings it back).
    expect(screen.queryByTestId("assistant-confirm")).toBeNull();
    expect(readConversation(USER).pending?.toolCall).toBe("c4");
    fireEvent.click(screen.getByTestId("assistant-stop"));
    await screen.findByTestId("assistant-confirm");
    // Its row asks again; the notice of the stopped turn says the change may have been made.
    expect(screen.getAllByTestId("assistant-tool").map((row) => row.getAttribute("data-outcome")).slice(-2)).toEqual(["confirm", "unknown"]);
    hold.release();
    cleanup();
    setup();
    await openPanel();
    expect(await screen.findByTestId("assistant-confirm")).toBeTruthy();
  });

  it("moves focus to the card when it asks, and back to the box after the answer", async () => {
    sessionStorage.setItem(storageKey(USER), JSON.stringify(conversations["edited"]));
    const asked = scriptTurn(conversations["edited"]!.messages, deleteTurn);
    const hold = gate();
    let round = 0;
    setup({
      turn: () => {
        round++;
        if (round === 1) return turnAnswer(asked);
        const answered = scriptTurn(asked.messages, { person: null, answer: { toolCall: "c4", apply: false }, changeset: { id: assistantChangeset, title: "" }, parts: [{ say: "Kept it." }], hold: { after: 0, until: hold.until } });
        return turnAnswer(answered);
      },
    });
    await openPanel();
    const box = await type(deleteTurn.person!);
    expect(document.activeElement).toBe(box);
    fireEvent.keyDown(box, { key: "Enter" });
    const card = await screen.findByTestId("assistant-confirm");
    await waitFor(() => expect(document.activeElement).toBe(within(card).getByRole("heading")));
    fireEvent.click(within(card).getByTestId("assistant-decline"));
    // At once, while the answer's turn runs: the box takes the focus (Send waits for the turn).
    await waitFor(() => expect(document.activeElement).toBe(screen.getByTestId("assistant-box")));
    hold.release();
    await screen.findByText("Kept it.");
    expect(document.activeElement).toBe(screen.getByTestId("assistant-box"));
  });

  it("moves focus to the notice when the budget turns out spent", async () => {
    setup({ remaining: 0 });
    await openPanel();
    const notice = await screen.findByTestId("assistant-blocked");
    await waitFor(() => expect(document.activeElement).toBe(notice));
  });

  it("drops a turn New conversation left behind", async () => {
    const hold = gate();
    const script = scriptTurn([], { person: "Hi", parts: [{ say: "Hello there." }], hold: { after: 1, until: hold.until } });
    setup({ turn: () => turnAnswer(script) });
    await openPanel();
    const box = await type("Hi");
    fireEvent.keyDown(box, { key: "Enter" });
    await screen.findByTestId("assistant-stop");
    fireEvent.click(screen.getByTestId("assistant-new"));
    await waitFor(() => expect(screen.queryByTestId("assistant-stop")).toBeNull());
    hold.release();
    await new Promise((r) => setTimeout(r, 50));
    expect(screen.queryByTestId("assistant-person")).toBeNull();
    expect(screen.queryByTestId("assistant-stopped")).toBeNull();
    expect(screen.queryByText("Hello there.")).toBeNull();
    expect((box as HTMLTextAreaElement).value).toBe("");
    expect(screen.getByTestId("assistant-status").textContent).toBe("");
    expect(sessionStorage.getItem(storageKey(USER))).toBeNull();
  });

  it("writes nothing back after signing out forgot the conversation", async () => {
    sessionStorage.setItem(storageKey(USER), JSON.stringify(conversations["edited"]));
    const hold = gate();
    const script = scriptTurn(conversations["edited"]!.messages, { person: "More", changeset: { id: assistantChangeset, title: "" }, parts: [{ say: "Sure." }], hold: { after: 1, until: hold.until } });
    setup({ turn: () => turnAnswer(script) });
    await openPanel();
    fireEvent.keyDown(await type("More"), { key: "Enter" });
    await screen.findByTestId("assistant-stop");
    act(() => forgetConversations());
    hold.release();
    await new Promise((r) => setTimeout(r, 50));
    expect(sessionStorage.getItem(storageKey(USER))).toBeNull();
  });

  it("says why a turn was refused before it started, and offers a new conversation where that helps", async () => {
    sessionStorage.setItem(storageKey(USER), JSON.stringify(conversations["edited"]));
    setup({ turn: () => problem(400, "usage", "conversationTooLong", "The conversation is longer than this host's 200000 tokens.", "Continue in a new conversation.") });
    await openPanel();
    await type("One more thing");
    fireEvent.click(screen.getByTestId("assistant-send"));
    const alert = await screen.findByRole("alert");
    expect(alert.getAttribute("data-reason")).toBe("conversationTooLong");
    expect(within(alert).getByRole("button", { name: "New conversation" })).toBeTruthy();
    expect((screen.getByTestId("assistant-box") as HTMLTextAreaElement).value).toBe("One more thing");
  });

  it("says how a turn ended when it wasn't an answer: the step limit, a failure", async () => {
    const steps = scriptTurn([], { person: "Fix every page", parts: [{ say: "Working on it." }], stop: "steps" });
    const failed = scriptTurn(steps.messages, { person: "Go on", parts: [], stop: "failed", problem: "The model didn't answer in time." });
    let round = 0;
    setup({ turn: () => turnAnswer(round++ === 0 ? steps : failed) });
    await openPanel();
    await type("Fix every page");
    fireEvent.click(screen.getByTestId("assistant-send"));
    expect((await screen.findByTestId("assistant-end")).textContent).toContain("step limit for one turn");
    await type("Go on");
    fireEvent.click(screen.getByTestId("assistant-send"));
    await waitFor(() => expect(screen.getByTestId("assistant-end").getAttribute("data-reason")).toBe("failed"));
    expect(screen.getByTestId("assistant-end").textContent).toContain("The model didn't answer in time.");
  });

  it("says that an answer is already running, and keeps the message", async () => {
    setup({ turn: () => problem(409, "conflict", "turnRunning", "The assistant is already answering you, in this tab or another.", "Wait until it is done.") });
    await openPanel();
    await type("One more thing");
    fireEvent.click(screen.getByTestId("assistant-send"));
    const alert = await screen.findByRole("alert");
    expect(alert.getAttribute("data-reason")).toBe("turnRunning");
    expect(alert.textContent).toContain("It handles one message at a time");
    expect((screen.getByTestId("assistant-box") as HTMLTextAreaElement).value).toBe("One more thing");
  });

  it("says that the turn lost its place or its permission, and that a step broken off may have made its change", async () => {
    const call = { id: "c1", tool: "update_entry", input: { entry: ids.about }, outcome: "refused", reason: "outcomeUnknown" } as const;
    const replaced = scriptTurn([], { person: "Fix the title", parts: [{ call }], stop: "failed", problem: "The assistant started another answer to you, so this one ended.", reason: "turnRunning" });
    const refused = scriptTurn(replaced.messages, { person: "Go on", parts: [], stop: "notPermitted", problem: "You lack assistant.use.", reason: "missingPermission" });
    let round = 0;
    setup({ turn: () => turnAnswer(round++ === 0 ? replaced : refused) });
    await openPanel();
    await type("Fix the title");
    fireEvent.click(screen.getByTestId("assistant-send"));
    expect((await screen.findByTestId("assistant-end")).textContent).toBe("Superseded by another turn. Completed changes are saved in the request.");
    const row = screen.getByTestId("assistant-tool");
    expect(row.getAttribute("data-outcome")).toBe("unknown");
    expect(row.textContent).toContain("Interrupted before completing");
    await type("Go on");
    fireEvent.click(screen.getByTestId("assistant-send"));
    await waitFor(() => expect(screen.getByTestId("assistant-end").getAttribute("data-reason")).toBe("notPermitted"));
    expect(screen.getByTestId("assistant-end").textContent).toContain("Assistant access was revoked");
  });
});

/** The model's one answer deletes two entries and changes a third: the host asks about the first, the others wait. */
const openCalls = [
  { role: "user", content: [{ type: "text", text: "Delete both and fix the title" }] },
  {
    role: "assistant",
    model: "default",
    content: [
      { type: "toolCall", id: "a", name: "delete_entry", input: { entry: ids.oldExhibition } },
      { type: "toolCall", id: "b", name: "delete_entry", input: { entry: ids.about } },
      { type: "toolCall", id: "c", name: "update_entry", input: { entry: ids.springHours, locale: "en" } },
    ],
  },
];
const keepOpenCalls = () =>
  sessionStorage.setItem(
    storageKey(USER),
    JSON.stringify({ model: "default", changeset: { id: assistantChangeset, title: "T" }, messages: openCalls, pending: { toolCall: "a", tool: "delete_entry", input: { entry: ids.oldExhibition }, dryRun: {} }, end: null }),
  );
const outcomes = () => screen.getAllByTestId("assistant-tool").map((row) => row.getAttribute("data-outcome"));
const rest = () => act(() => new Promise((r) => setTimeout(r, 50)));
const boxText = () => (screen.getByTestId("assistant-box") as HTMLTextAreaElement).value;

describe("a turn cut short", () => {
  it("shows the calls behind a confirmation as waiting, and runs them in their own rows", async () => {
    keepOpenCalls();
    const hold = gate();
    setup({
      turn: () => ({
        status: 200,
        events: [
          { event: "tool", data: { toolCall: "a", tool: "delete_entry", outcome: "ok" } },
          { event: "tool", data: { toolCall: "b", tool: "delete_entry", input: { entry: ids.about } } },
          { event: "tool", data: { toolCall: "b", tool: "delete_entry", outcome: "ok" } },
          { event: "tool", data: { toolCall: "c", tool: "update_entry", input: { entry: ids.springHours } } },
          { wait: hold.until },
        ],
      }),
    });
    await openPanel();
    await screen.findByTestId("assistant-confirm");
    expect(outcomes()).toEqual(["confirm", "waiting", "waiting"]);
    fireEvent.click(screen.getByTestId("assistant-apply"));
    await waitFor(() => expect(outcomes()).toEqual(["ok", "ok", "running"]));
    // Stopped now: the two deletes were made, and the update may have been.
    fireEvent.click(screen.getByTestId("assistant-stop"));
    const notice = await screen.findByTestId("assistant-stopped");
    expect(within(notice).getAllByTestId("assistant-tool").map((row) => row.getAttribute("data-outcome"))).toEqual(["ok", "ok", "unknown"]);
    hold.release();
  });

  it("says an Apply that was stopped may have made its change, and a Don't hasn't", async () => {
    for (const [button, text] of [["assistant-apply", "Some changes may have completed"], ["assistant-decline", "No changes were made"]] as const) {
      sessionStorage.setItem(storageKey(USER), JSON.stringify(conversations["asking"]));
      const hold = gate();
      setup({ turn: () => ({ status: 200, events: [{ wait: hold.until }] }) });
      await openPanel();
      fireEvent.click(await screen.findByTestId(button));
      fireEvent.click(await screen.findByTestId("assistant-stop"));
      expect((await screen.findByTestId("assistant-stopped")).textContent).toContain(text);
      await waitFor(() => expect(screen.getByTestId("assistant-status").textContent).toContain(text));
      hold.release();
      cleanup();
    }
  });

  it.each(["an error", "its end"])("names what was changed when the stream breaks off with %s", async (how) => {
    const script = scriptTurn([], shortenTurn);
    const broken = Promise.reject(new TypeError("network error"));
    broken.catch(() => undefined);
    setup({ turn: () => ({ status: 200, events: [...script.events.slice(0, 8), ...(how === "an error" ? [{ wait: broken }] : [])] }) });
    await openPanel();
    fireEvent.keyDown(await type(shortenTurn.person!), { key: "Enter" });
    const notice = await screen.findByTestId("assistant-stopped");
    expect(notice.textContent).toContain("Connection lost. Changes saved to the request:");
    expect(within(notice).getAllByTestId("assistant-tool")).toHaveLength(1);
    expect(screen.getByTestId("assistant-person").textContent).toContain(shortenTurn.person!);
    expect(boxText()).toBe("");
    expect(screen.getByTestId("assistant-status").textContent).not.toContain("Assistant replied");
  });

  it("keeps the host's question when the stream ends without its done", async () => {
    const script = scriptTurn([], { person: "Delete it", parts: [{ call: { id: "c4", tool: "delete_entry", input: { entry: ids.oldExhibition }, outcome: "confirm", dryRun: {} } }] });
    setup({ turn: () => ({ status: 200, events: script.events.slice(0, -1) }) });
    await openPanel();
    fireEvent.keyDown(await type("Delete it"), { key: "Enter" });
    await screen.findByTestId("assistant-confirm");
    // The card can be on screen before the conversation is stored.
    await waitFor(() => expect(readConversation(USER).pending?.toolCall).toBe("c4"));
  });

  it("puts the message back before what was typed since, refused or stopped", async () => {
    for (const how of ["refused", "stopped"]) {
      const hold = gate();
      setup({
        turn: async () => {
          if (how === "stopped") return { status: 200, events: [{ wait: hold.until }] };
          await hold.until;
          return problem(409, "conflict", "turnRunning", "x", "y");
        },
      });
      await openPanel();
      fireEvent.keyDown(await type("My first message"), { key: "Enter" });
      await screen.findByTestId("assistant-stop");
      await type("and then");
      if (how === "stopped") fireEvent.click(screen.getByTestId("assistant-stop"));
      else hold.release();
      await waitFor(() => expect(boxText()).toBe("My first message\n\nand then"));
      hold.release();
      cleanup();
    }
  });

  it("says after a reload what the turn it broke off had done, once", async () => {
    const hold = gate();
    setup({ turn: () => turnAnswer(scriptTurn([], { ...shortenTurn, hold: { after: 8, until: hold.until } })) });
    await openPanel();
    fireEvent.keyDown(await type(shortenTurn.person!), { key: "Enter" });
    await waitFor(() => expect(outcomes()).toEqual(["ok", "ok", "ok"]));
    act(() => void window.dispatchEvent(new Event("pagehide")));
    cleanup();
    await new Promise((r) => setTimeout(r, 20));
    setup();
    await openPanel();
    const notice = await screen.findByTestId("assistant-stopped");
    expect(notice.textContent).toContain("Page reloaded before completion. Changes saved to the request:");
    expect(screen.getByTestId("assistant-person").textContent).toContain(shortenTurn.person!);
    cleanup();
    setup();
    await openPanel();
    expect(screen.queryByTestId("assistant-stopped")).toBeNull();
    hold.release();
  });

  it("says only what it saw when the connection breaks before a step, without the turn before's end", async () => {
    sessionStorage.setItem(storageKey(USER), JSON.stringify(conversations["failed"]));
    const script = scriptTurn([], { person: "Go on", parts: [{ say: "Sure, I will." }] });
    setup({ turn: () => ({ status: 200, events: script.events.slice(0, 1) }) });
    await openPanel();
    await screen.findByTestId("assistant-end");
    fireEvent.keyDown(await type("Go on"), { key: "Enter" });
    expect((await screen.findByTestId("assistant-stopped")).textContent).toContain("server may have applied changes. Your message has been restored.");
    expect(screen.queryByTestId("assistant-end")).toBeNull();
    expect(boxText()).toBe("Go on");
  });

  /** What the tab keeps each time the turn's note is removed or written: what a reload at that moment would read (#769). */
  function atEachNote() {
    const turn = `${storageKey(USER)}:turn`;
    const removed: ReturnType<typeof readConversation>[] = [];
    const written: ReturnType<typeof readConversation>[] = [];
    const remove = sessionStorage.removeItem.bind(sessionStorage);
    const set = sessionStorage.setItem.bind(sessionStorage);
    const spies = [
      vi.spyOn(sessionStorage, "removeItem").mockImplementation((key) => {
        if (key === turn) removed.push(readConversation(USER));
        remove(key);
      }),
      vi.spyOn(sessionStorage, "setItem").mockImplementation((key, value) => {
        if (key === turn) written.push(readConversation(USER));
        set(key, value);
      }),
    ];
    return { removed, written, done: () => spies.forEach((spy) => spy.mockRestore()) };
  }

  it("stores the conversation before it removes the turn's note, so a reload then loses nothing (#769)", async () => {
    for (const script of [shortenTurn, deleteTurn]) {
      setup({ turn: () => turnAnswer(scriptTurn([], script)) });
      await openPanel();
      const notes = atEachNote();
      fireEvent.keyDown(await type(script.person!), { key: "Enter" });
      await waitFor(() => expect(screen.getByRole("log").getAttribute("aria-busy")).toBe("false"));
      await waitFor(() => expect(notes.removed.length).toBeGreaterThan(0));
      notes.done();
      const kept = notes.removed[0]!;
      expect(JSON.stringify(kept.messages)).toContain(script.person!);
      expect(kept.pending === null).toBe(script !== deleteTurn);
      // The changeset the first write made is kept as soon as the next step's note is, too.
      if (script === shortenTurn) expect(notes.written.at(-1)!.changeset?.id).toBe(assistantChangeset);
      cleanup();
      sessionStorage.clear();
    }
  });

  it("leaves no note behind a turn that came whole while the page was going away", async () => {
    const hold = gate();
    setup({ turn: () => turnAnswer(scriptTurn([], { ...shortenTurn, hold: { after: 8, until: hold.until } })) });
    await openPanel();
    fireEvent.keyDown(await type(shortenTurn.person!), { key: "Enter" });
    await waitFor(() => expect(outcomes()).toEqual(["ok", "ok", "ok"]));
    act(() => void window.dispatchEvent(new Event("beforeunload")));
    hold.release();
    await waitFor(() => expect(screen.queryByTestId("assistant-stop")).toBeNull());
    expect(sessionStorage.getItem(`${storageKey(USER)}:turn`)).toBeNull();
  });

  it("forgets the old conversation before the note of its turn on New conversation", async () => {
    sessionStorage.setItem(storageKey(USER), JSON.stringify(conversations["edited"]));
    setup();
    await openPanel();
    await screen.findByTestId("assistant-person");
    const notes = atEachNote();
    fireEvent.click(screen.getByTestId("assistant-new"));
    fireEvent.click(await screen.findByRole("button", { name: /Keep/ }));
    await waitFor(() => expect(notes.removed.length).toBeGreaterThan(0));
    notes.done();
    expect(notes.removed[0]!.messages).toEqual([]);
  });

  it("keeps the note when the stream ends between beforeunload and pagehide, and drops it when the page stays", async () => {
    const turn = `${storageKey(USER)}:turn`;
    for (const stays of [false, true]) {
      const hold = gate();
      setup({ turn: () => ({ status: 200, events: [{ wait: hold.until }] }) });
      await openPanel();
      fireEvent.keyDown(await type("Hello"), { key: "Enter" });
      await screen.findByTestId("assistant-stop");
      act(() => void window.dispatchEvent(new Event("beforeunload")));
      hold.release();
      await waitFor(() => expect(screen.queryByTestId("assistant-stop")).toBeNull());
      expect(sessionStorage.getItem(turn)).toContain("Hello");
      if (stays) fireEvent.pointerDown(document.body);
      expect(sessionStorage.getItem(turn) === null).toBe(stays);
      cleanup();
      sessionStorage.clear();
    }
  });

  it("drops everything when another person signs in, and sends none of it as them", async () => {
    const hold = gate();
    let who = USER;
    const script = scriptTurn([], { person: "Ola's question", parts: [{ say: "Sure." }], hold: { after: 1, until: hold.until } });
    const host = fakeHost(assistantHost({ turn: () => turnAnswer(script) }));
    const inner = host.env.fetch;
    host.env.fetch = ((input: RequestInfo | URL, init?: RequestInit) =>
      String(input) === "/auth/session/token"
        ? Promise.resolve(new Response(JSON.stringify({ access_token: "t", expires_in: 900, csrf: "c", user: { id: who, name: who, email: who }, session: {} }), { status: 200, headers: { "content-type": "application/json" } }))
        : inner(input, init)) as typeof fetch;
    const { services } = renderAt("/", host, { assistant: assistantConfig });
    await openPanel();
    fireEvent.keyDown(await type("Ola's question"), { key: "Enter" });
    await screen.findByTestId("assistant-stop");
    await type("Ola's draft");
    who = "nora@example.com";
    await act(async () => void (await services.session.refresh().catch(() => undefined)));
    hold.release();
    await rest();
    expect(host.navigated).toEqual(["/admin/"]);
    // The panel is the next person's own too: on its first tab.
    expect(screen.getByTestId("panel-tab-site").getAttribute("aria-selected")).toBe("true");
    await openPanel();
    expect(boxText()).toBe("");
    expect(screen.queryByTestId("assistant-person")).toBeNull();
    expect(screen.queryByTestId("assistant-stop")).toBeNull();
    expect(sessionStorage.getItem(storageKey("nora@example.com"))).toBeNull();
  });

  it("works on after a sign-out that failed, and forgets when another tab signs out", async () => {
    const hold = gate();
    const { services } = setup({ turn: () => ({ status: 200, events: [{ wait: hold.until }] }) });
    const env = (services.session as unknown as { env: { fetch: typeof fetch } }).env;
    const inner = env.fetch;
    env.fetch = ((input: RequestInfo | URL, init?: RequestInit) => (String(input) === "/auth/signout" ? Promise.resolve(new Response(null, { status: 503 })) : inner(input, init))) as typeof fetch;
    await openPanel();
    fireEvent.keyDown(await type("Hello"), { key: "Enter" });
    await screen.findByTestId("assistant-stop");
    await act(async () => services.session.signOut().catch(() => undefined));
    await waitFor(() => expect(screen.queryByTestId("assistant-stop")).toBeNull());
    await type("Typed after");
    expect(screen.getByTestId("assistant-send").hasAttribute("disabled")).toBe(false);
    sessionStorage.setItem(storageKey(USER), JSON.stringify(conversations["edited"]));
    const other = new BroadcastChannel("aronia:assistant-signed-out");
    other.postMessage("signed out");
    await waitFor(() => expect(sessionStorage.getItem(storageKey(USER))).toBeNull());
    await waitFor(() => expect(boxText()).toBe(""));
    other.close();
    hold.release();
  });

  it("moves focus to the notice when the last of the budget went on the answer", async () => {
    sessionStorage.setItem(storageKey(USER), JSON.stringify(conversations["asking"]));
    const script = scriptTurn(conversations["asking"]!.messages, { person: null, answer: { toolCall: "c4", apply: true, result: {} }, changeset: { id: assistantChangeset, title: "T" }, parts: [], stop: "budget" });
    setup({ remaining: 0, turn: () => turnAnswer(script) });
    await openPanel();
    await screen.findByTestId("assistant-spent");
    fireEvent.click(await screen.findByTestId("assistant-apply"));
    await waitFor(() => expect(screen.getByTestId("assistant-end").getAttribute("data-reason")).toBe("budget"));
    expect(document.activeElement).toBe(screen.getByTestId("assistant-blocked"));
    await waitFor(() => expect(screen.getByTestId("assistant-status").textContent).toContain("budget ran out"));
  });

  it("shows a module's own tool as it is, without promising that it stays in the changeset", async () => {
    sessionStorage.setItem(
      storageKey(USER),
      JSON.stringify({ model: "default", changeset: null, messages: openCalls.slice(0, 1), pending: { toolCall: "m", tool: "send_newsletter", input: { list: "everyone" }, dryRun: { recipients: 5120 } }, end: null }),
    );
    setup();
    await openPanel();
    const card = await screen.findByTestId("assistant-confirm");
    expect(card.textContent).toContain("Run send_newsletter?");
    expect(card.textContent).toContain("list: everyone");
    expect(card.textContent).toContain("recipients: 5120");
    expect(card.textContent).not.toContain("nothing is published");
  });

  it("keeps the conversation when its changeset can't be read, until the person says so", async () => {
    sessionStorage.setItem(storageKey(USER), JSON.stringify(conversations["edited"]));
    const base = assistantHost();
    let broken = false;
    const host = fakeHost((call) => (broken && call.path.includes(`/changesets/${assistantChangeset}`) ? problem(503, "unavailable", "unavailable", "Not now.", "") : base(call)));
    renderAt("/", host, { assistant: assistantConfig });
    await openPanel();
    await screen.findByTestId("assistant-changeset");
    broken = true;
    fireEvent.click(screen.getByTestId("assistant-new"));
    const dialog = await screen.findByTestId("assistant-new-dialog");
    expect(within(dialog).queryByTestId("assistant-abandon")).toBeNull();
    expect(sessionStorage.getItem(storageKey(USER))).not.toBeNull();
    fireEvent.click(within(dialog).getByTestId("assistant-keep"));
    await waitFor(() => expect(sessionStorage.getItem(storageKey(USER))).toBeNull());
  });
});

describe("a new conversation", () => {
  it("asks to keep or abandon a request with changes, and abandons it after its dry run", async () => {
    sessionStorage.setItem(storageKey(USER), JSON.stringify(conversations["edited"]));
    const { host } = setup();
    await openPanel();
    await screen.findByTestId("assistant-changeset");
    fireEvent.click(screen.getByTestId("assistant-new"));
    const dialog = await screen.findByTestId("assistant-new-dialog");
    expect(dialog.textContent).toContain("has changes to 1 entry");
    fireEvent.click(within(dialog).getByTestId("assistant-abandon"));
    await waitFor(() => expect(screen.queryByTestId("assistant-new-dialog")).toBeNull());
    const abandons = host.calls.filter((c) => pathOf(c) === `${BASE}/changesets/${assistantChangeset}/abandon`);
    expect(abandons.map((c) => [c.path.includes("dryRun=true"), c.confirmToken])).toEqual([
      [true, null],
      [false, "ct_abandon"],
    ]);
    await waitFor(() => expect(screen.queryByTestId("assistant-changeset")).toBeNull());
    await waitFor(() => expect(readConversation(USER).messages).toEqual([]));
  });

  it("keeps the changeset when asked to", async () => {
    sessionStorage.setItem(storageKey(USER), JSON.stringify(conversations["edited"]));
    const { host } = setup();
    await openPanel();
    fireEvent.click(await screen.findByTestId("assistant-new"));
    fireEvent.click(within(await screen.findByTestId("assistant-new-dialog")).getByTestId("assistant-keep"));
    await waitFor(() => expect(screen.queryByTestId("assistant-changeset")).toBeNull());
    expect(host.calls.some((c) => pathOf(c).endsWith("/abandon"))).toBe(false);
  });
});

describe("the conversation kept in the tab", () => {
  it("isn't removed from storage while the person's id is still being read", async () => {
    sessionStorage.setItem(storageKey(USER), JSON.stringify(conversations["edited"]));
    const remove = vi.spyOn(sessionStorage, "removeItem");
    try {
      setup();
      await openPanel();
      await screen.findByTestId("assistant-changeset");
      expect(remove.mock.calls.map(([key]) => key)).not.toContain(storageKey(USER));
    } finally {
      remove.mockRestore();
    }
    expect(readConversation(USER).messages).toEqual(conversations["edited"]!.messages);
  });

  it("leaves nothing older to restore when a write fails", () => {
    sessionStorage.setItem(storageKey(USER), JSON.stringify(conversations["edited"]));
    const full = vi.spyOn(sessionStorage, "setItem").mockImplementation(() => {
      throw new DOMException("full", "QuotaExceededError");
    });
    try {
      writeConversation(USER, conversations["asking"]!);
    } finally {
      full.mockRestore();
    }
    expect(sessionStorage.getItem(storageKey(USER))).toBeNull();
  });

  it("is per user, and signing out forgets every user's", () => {
    sessionStorage.setItem(storageKey(USER), JSON.stringify(conversations["edited"]));
    sessionStorage.setItem(storageKey("kari@example.com"), JSON.stringify(conversations["asking"]));
    sessionStorage.setItem("aronia:site", "main");
    expect(readConversation(USER).messages).toHaveLength(conversations["edited"]!.messages.length);
    expect(readConversation("kari@example.com").pending?.toolCall).toBe("c4");
    expect(readConversation("nobody@example.com").messages).toEqual([]);
    forgetConversations();
    expect(readConversation(USER).messages).toEqual([]);
    expect(readConversation("kari@example.com").messages).toEqual([]);
    expect(sessionStorage.getItem("aronia:site")).toBe("main");
  });

  it("reads the transcript from the messages: the context left out, refusals with their reason", () => {
    const items = transcript(conversations["refused"]!.messages);
    expect(items.filter((i) => i.kind === "person").map((i) => (i.kind === "person" ? i.text : ""))).toEqual(["Make the intro of the spring hours story shorter", "Give the about page a friendlier title"]);
    const refused = items.find((i) => i.kind === "tool" && i.toolCall === "c5");
    expect(refused).toMatchObject({ outcome: "refused", reason: "draftLeased" });
  });

  it("shows each of the person's messages when one joined another after a turn that failed before answering", () => {
    const failed = scriptTurn([], { person: "Shorten the intro", parts: [], stop: "failed", problem: "overloaded" });
    expect(failed.messages.at(-1)?.["role"]).toBe("user");
    const next = scriptTurn(failed.messages, { person: "Try again, please", parts: [{ say: "Done." }] });
    expect(next.messages.filter((m) => m["role"] === "user")).toHaveLength(1);
    const people = transcript(next.messages).filter((i) => i.kind === "person");
    expect(people.map((i) => (i.kind === "person" ? i.text : ""))).toEqual(["Shorten the intro", "Try again, please"]);
  });

  it("builds the live turn from events, an earlier call's answer laid over it", () => {
    let live = startLive("Hi");
    live = liveAfter(live, { type: "text", text: "Hel" });
    live = liveAfter(live, { type: "text", text: "lo" });
    live = liveAfter(live, { type: "toolStart", toolCall: "a", tool: "search", input: { q: "x" } });
    live = liveAfter(live, { type: "toolEnd", toolCall: "a", tool: "search", outcome: "refused", reason: "missingPermission" });
    live = liveAfter(live, { type: "toolEnd", toolCall: "earlier", tool: "delete_entry", outcome: "refused", reason: "declined" });
    expect(live.items).toMatchObject([
      { kind: "text", text: "Hello" },
      { kind: "tool", toolCall: "a", outcome: "refused", reason: "missingPermission" },
    ]);
    expect(live.answered["earlier"]).toEqual({ outcome: "declined", reason: "declined" });
  });
});

/** A session's token and its refresh, counted. */
function stubSession() {
  let n = 1;
  const user = { id: USER, name: "Ola Nordmann", email: USER };
  const stub = {
    refreshed: 0,
    token: async () => `tok-${n}`,
    refresh: async () => {
      stub.refreshed++;
      n++;
      return { accessToken: `tok-${n}`, expiresAt: Date.now() + 60_000, csrf: "c", user, session: { method: "passkey", authenticatedAt: "2026-12-14T10:00:00Z", steppedUpAt: null, stepUpUntil: null } };
    },
  };
  return stub;
}

describe("the wire", () => {
  const collect = (chunks: string[]) => {
    const seen: [string, string][] = [];
    const split = eventSplitter((name, data) => seen.push([name, data]));
    for (const chunk of chunks) split.push(chunk);
    split.end();
    return seen;
  };

  it("holds a carriage return at a chunk's end until the next chunk says whether a line feed follows", () => {
    const whole = 'event: text\r\ndata: {"text":"a"}\r\n\r\nevent: done\r\ndata: {"stop":"answered"}\r\n\r\n';
    const expected = [
      ["text", '{"text":"a"}'],
      ["done", '{"stop":"answered"}'],
    ];
    // Split at every place, CRLF pairs included.
    for (let at = 1; at < whole.length; at++) expect(collect([whole.slice(0, at), whole.slice(at)])).toEqual(expected);
    // One character at a time.
    expect(collect([...whole])).toEqual(expected);
    // A lone CR ends a line too, and one at the very end is a line end.
    expect(collect(["event: text\rdata: {}\r", "\r"])).toEqual([["text", "{}"]]);
  });

  it("reads UTF-8 split across chunks", async () => {
    const bytes = new TextEncoder().encode('event: text\ndata: {"text":"Blåbær ✓"}\n\nevent: done\ndata: {"stop":"answered"}\n\n');
    const cut = bytes.indexOf(0xc3) + 1; // inside "å"
    const tick = bytes.indexOf(0xe2) + 2; // inside "✓"
    const parts = [bytes.slice(0, cut), bytes.slice(cut, tick), bytes.slice(tick)];
    const fetchStub: typeof fetch = async () =>
      new Response(
        new ReadableStream<Uint8Array>({
          start(controller) {
            for (const part of parts) controller.enqueue(part);
            controller.close();
          },
        }),
        { status: 200, headers: { "content-type": "text/event-stream" } },
      );
    const client = assistantClientFor(stubSession(), fetchStub);
    const events: TurnEvent[] = [];
    await client.turn({ model: null, changeset: null, messages: [], message: "x" }, (e) => events.push(e));
    expect(events).toEqual([
      { type: "text", text: "Blåbær ✓" },
      { type: "done", stop: "answered", problem: null, reason: null },
    ]);
  });

  it("asks for a new token once after a 401, with the new one", async () => {
    const session = stubSession();
    const seen: string[] = [];
    let calls = 0;
    const fetchStub: typeof fetch = async (_input, init) => {
      calls++;
      seen.push(new Headers(init?.headers).get("authorization") ?? "");
      return calls === 1 ? new Response("{}", { status: 401 }) : new Response('{"on":true,"off":null,"models":["default"],"defaultModel":"default","budget":null}', { status: 200 });
    };
    const state = await assistantClientFor(session, fetchStub).state();
    expect(state.on).toBe(true);
    expect(seen).toEqual(["Bearer tok-1", "Bearer tok-2"]);
    expect(session.refreshed).toBe(1);
  });

  it("stops reading when the turn is aborted mid-stream", async () => {
    const controller = new AbortController();
    const fetchStub: typeof fetch = async (_input, init) =>
      new Response(
        new ReadableStream<Uint8Array>({
          start(stream) {
            stream.enqueue(new TextEncoder().encode('event: text\ndata: {"text":"Hel"}\n\n'));
            init?.signal?.addEventListener("abort", () => stream.error(new DOMException("Aborted", "AbortError")));
          },
        }),
        { status: 200 },
      );
    const events: TurnEvent[] = [];
    const turn = assistantClientFor(stubSession(), fetchStub).turn({ model: null, changeset: null, messages: [], message: "x" }, (e) => {
      events.push(e);
      controller.abort();
    }, controller.signal);
    await expect(turn).rejects.toThrow();
    expect(events).toEqual([{ type: "text", text: "Hel" }]);
  });

  it("splits server-sent events as their bytes arrive", () => {
    const seen: [string, string][] = [];
    const split = eventSplitter((name, data) => seen.push([name, data]));
    split.push('event: text\ndata: {"text":"He');
    split.push('llo"}\n\nevent: done\r\ndata: {"stop":"answered"}\r\n\r\n: a comment\n');
    split.end();
    expect(seen).toEqual([
      ["text", '{"text":"Hello"}'],
      ["done", '{"stop":"answered"}'],
    ]);
  });

  it("types the host's events", () => {
    expect(parseEvent("tool", '{"toolCall":"c1","tool":"search","input":{"q":"x"}}')).toEqual({ type: "toolStart", toolCall: "c1", tool: "search", input: { q: "x" } });
    expect(parseEvent("tool", '{"toolCall":"c1","tool":"search","outcome":"refused","reason":"draftLeased"}')).toEqual({ type: "toolEnd", toolCall: "c1", tool: "search", outcome: "refused", reason: "draftLeased" });
    expect(parseEvent("done", '{"stop":"failed","problem":{"message":"boom"}}')).toEqual({ type: "done", stop: "failed", problem: "boom", reason: null });
    expect(parseEvent("done", '{"stop":"failed","problem":{"message":"boom","reason":"turnRunning"}}')).toMatchObject({ stop: "failed", reason: "turnRunning" });
    expect(parseEvent("done", '{"stop":"notPermitted","problem":{"message":"no","reason":"missingPermission"}}')).toMatchObject({ stop: "notPermitted", reason: "missingPermission" });
    expect(parseEvent("done", '{"stop":"somethingNew"}')).toEqual({ type: "done", stop: "failed", problem: null, reason: null });
    expect(parseEvent("unknown", "{}")).toBeNull();
    expect(parseEvent("text", "not json")).toBeNull();
  });
});

describe("an open form", () => {
  it("reads its draft again after the assistant writes its entry at its layer", async () => {
    sessionStorage.setItem(storageKey(USER), JSON.stringify(conversations["edited"]));
    sessionStorage.setItem("aronia:working-in", assistantChangeset);
    const script = scriptTurn(conversations["edited"]!.messages, {
      person: "Shorten it more",
      changeset: { id: assistantChangeset, title: "" },
      parts: [
        { call: { id: "w1", tool: "update_entry", input: { entry: ids.springHours, locale: "en" }, wrote: { entry: ids.springHours, locale: "en" } } },
        { call: { id: "w2", tool: "update_entry", input: { entry: ids.about, locale: "en" }, wrote: { entry: ids.about, locale: "en" } } },
        { say: "Done." },
      ],
    });
    const host = fakeHost(assistantHost({ turn: () => turnAnswer(script) }));
    const services = servicesFor(host, { assistant: assistantConfig });
    const reads: string[] = [];
    function Form() {
      const [n, setN] = useState(0);
      useAssistantLink({ entry: ids.springHours, type: "newsStory", locale: "en", changeset: assistantChangeset }, () => {
        reads.push("again");
        setN((x) => x + 1);
      });
      return <p data-testid="reads">{n}</p>;
    }
    render(
      <FakeAdmin services={services} queries={testQueryClient()}>
        <StoryRouter path={`/entries/${ids.springHours}`}>
          <Frame>
            <Form />
          </Frame>
        </StoryRouter>
      </FakeAdmin>,
    );
    await openPanel();
    await type("Shorten it more");
    fireEvent.click(screen.getByTestId("assistant-send"));
    await screen.findByText("Done.");
    // Only the write to the form's entry, at its layer.
    expect(reads).toEqual(["again"]);
    // The form's entry went into the turn's context.
    const context = (turns(host)[0]!.body as { context: { [key: string]: Json } }).context;
    expect(context).toMatchObject({ entry: ids.springHours, type: "newsStory", locale: "en", layer: assistantChangeset });
  });
});

describe("the panel's stories", () => {
  it("draw what they name (the stories test only runs axe on them)", async () => {
    const { composeStories, setProjectAnnotations } = await import("@storybook/react-vite");
    const preview = await import("../.storybook/preview.js");
    setProjectAnnotations([preview]);
    const stories = composeStories(await import("../src/assistant/AssistantPanel.stories.js"));
    const expectations: [keyof typeof stories, string][] = [
      ["Empty", "assistant-box"],
      ["Streaming", "assistant-tool"],
      ["Confirmation", "assistant-confirm"],
      ["ChangesetAndToolRows", "assistant-changeset"],
      ["OffersTheChangeset", "assistant-switch"],
      ["BudgetSpent", "assistant-spent"],
      ["Off", "assistant-off"],
      ["StepLimit", "assistant-end"],
      ["Stopped", "assistant-stopped"],
      ["BrokenOff", "assistant-stopped"],
      ["ModuleToolAsks", "assistant-confirm"],
    ];
    for (const [name, testId] of expectations) {
      const Story = stories[name];
      render(<Story />);
      expect((await screen.findAllByTestId(testId)).length, name).toBeGreaterThan(0);
      cleanup();
    }
  });
});
