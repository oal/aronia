// M22-B, the assistant's panel against the fake host (docs/spec/13-admin.md#the-assistant-m22): shown only when the host
// has it on and the person holds assistant.use; a turn streamed as events (text, tool rows), its `messages` replacing the
// transcript; a confirmation answered both ways; the conversation kept in sessionStorage per user and forgotten on
// sign-out; the off, budget and refusal states; Stop; New conversation with Keep or Abandon; the keyboard; an open form
// reading its draft again after the assistant's write; the wire's event parsing.
import { act, cleanup, fireEvent, render, screen, waitFor, within } from "@testing-library/react";
import { afterEach, describe, expect, it } from "vitest";
import { useState } from "react";
import { conversations, assistantChangeset, assistantConfig, assistantHost, deleteTurn, shortenTurn, type AssistantHostOptions } from "../testing/assistantFixtures.js";
import { gate, scriptTurn, turnAnswer } from "../testing/assistantScript.js";
import { FakeAdmin, servicesFor, testQueryClient } from "../testing/fakeHost.js";
import { forgetConversations, liveAfter, readConversation, startLive, storageKey, transcript } from "../src/assistant/conversation.js";
import { eventSplitter, parseEvent, readAssistantConfig } from "../src/assistant/wire.js";
import { useAssistantLink } from "../src/assistant/AssistantProvider.js";
import { ids } from "../testing/fixtures.js";
import { StoryRouter } from "../testing/StoryRouter.js";
import { Frame } from "../src/components/Shell.js";
import { axeViolations, fakeHost, problem, renderAt, type Call, type Json } from "./harness.js";

afterEach(() => {
  cleanup();
  sessionStorage.clear();
  localStorage.clear();
});

const BASE = "/api/authoring/v1";
const USER = "ola@example.com";
const pathOf = (call: Call) => new URL(call.path, "https://cms.example.com").pathname;
const turns = (host: { calls: Call[] }) => host.calls.filter((c) => pathOf(c) === `${BASE}/assistant/turns`);

function setup(options: AssistantHostOptions = {}, path = "/", assistant: typeof assistantConfig | null = assistantConfig) {
  const host = fakeHost(assistantHost(options));
  const rendered = renderAt(path, host, { assistant });
  return { host, ...rendered };
}

async function openPanel() {
  const button = await screen.findByTestId("assistant-button");
  fireEvent.click(button);
  return screen.findByTestId("assistant-panel");
}

async function type(text: string) {
  const box = await screen.findByTestId("assistant-box");
  fireEvent.change(box, { target: { value: text } });
  return box;
}

describe("whether the assistant shows", () => {
  it("shows the button only when the host has it on and the person may use it", async () => {
    // Without aronia-config's assistant: no button, even with the permission.
    setup({}, "/", null);
    await screen.findByTestId("search-button");
    expect(screen.queryByTestId("assistant-button")).toBeNull();
    cleanup();
    // On, but without assistant.use: none either.
    const host = fakeHost(() => undefined);
    renderAt("/", host, { assistant: assistantConfig });
    await screen.findByTestId("search-button");
    await act(() => new Promise((r) => setTimeout(r, 20)));
    expect(screen.queryByTestId("assistant-button")).toBeNull();
    cleanup();
    // Both: the button, beside Search.
    setup();
    expect(await screen.findByTestId("assistant-button")).toHaveProperty("textContent", "Assistant");
  });

  it("reads aronia-config's assistant defensively", () => {
    expect(readAssistantConfig({ models: ["default", 3, ""], budget: true })).toEqual({ models: ["default"], budget: true });
    expect(readAssistantConfig({ models: [] })).toBeNull();
    expect(readAssistantConfig(null)).toBeNull();
  });

  it("opens with focus in the box, closes on Escape with focus back on the button, and passes axe", async () => {
    setup();
    const panel = await openPanel();
    const box = await screen.findByTestId("assistant-box");
    await waitFor(() => expect(document.activeElement).toBe(box));
    expect(screen.getByTestId("assistant-button").getAttribute("aria-expanded")).toBe("true");
    expect(within(panel).getByRole("log", { name: "Conversation" })).toBeTruthy();
    await screen.findByText("72% of today's budget left");
    expect(await axeViolations()).toEqual([]);
    fireEvent.keyDown(box, { key: "Escape" });
    await waitFor(() => expect(screen.queryByTestId("assistant-panel")).toBeNull());
    await waitFor(() => expect(document.activeElement).toBe(screen.getByTestId("assistant-button")));
  });

  it("opens from the palette's Ask the assistant", async () => {
    setup();
    fireEvent.click(await screen.findByTestId("search-button"));
    const option = await screen.findByRole("option", { name: "Ask the assistant" });
    fireEvent.click(option);
    await screen.findByTestId("assistant-panel");
  });

  it("says when the host has it off, and keeps the box closed", async () => {
    setup({ off: "no model is configured (Aronia:Assistant:Models)." });
    await openPanel();
    const notice = await screen.findByTestId("assistant-off");
    expect(notice.textContent).toContain("The assistant is off");
    expect(notice.textContent).toContain("no model is configured");
    expect((screen.getByTestId("assistant-box") as HTMLTextAreaElement).disabled).toBe(true);
  });

  it("says when today's budget is spent", async () => {
    setup({ remaining: 0 });
    await openPanel();
    expect((await screen.findByTestId("assistant-spent")).textContent).toContain("Today's budget is spent");
    expect((screen.getByTestId("assistant-box") as HTMLTextAreaElement).disabled).toBe(true);
  });

  it("is in Norwegian with a Norwegian person", async () => {
    const host = fakeHost(assistantHost());
    renderAt("/", host, { assistant: assistantConfig, browserLanguages: ["nb-NO"] });
    fireEvent.click(await screen.findByTestId("assistant-button"));
    await screen.findByRole("log", { name: "Samtale" });
    expect(screen.getByTestId("assistant-send").textContent).toBe("Send");
    expect((screen.getByTestId("assistant-box") as HTMLTextAreaElement).placeholder).toBe("Be om en endring …");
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
    expect(log.textContent).not.toContain("cut the summary");
    // The rows say what each did, linking to the entry at the changeset.
    const rows = within(log).getAllByTestId("assistant-tool");
    expect(rows.map((r) => r.textContent)).toEqual([expect.stringContaining("Searched for “spring hours”"), expect.stringContaining("Read Spring opening hours"), expect.stringContaining("Updated Spring opening hours (en)")]);
    expect(within(rows[2]!).getByRole("link").getAttribute("href")).toBe(`/admin/entries/${ids.springHours}?locale=en&changeset=${assistantChangeset}`);
    expect(screen.getByTestId("assistant-switch").textContent).toContain("Work in it");
    // The request: the message, no changeset yet, the context as structured data.
    const sent = turns(host)[0]!.body as { [key: string]: Json };
    expect(sent["message"]).toBe(shortenTurn.person);
    expect(sent["changeset"]).toBeNull();
    expect(sent["messages"]).toEqual([]);
    const context = sent["context"] as { [key: string]: Json };
    expect(context["route"]).toBe("/admin/");
    expect(context["language"]).toBe("en");
    expect(context["layer"]).toBe("shared");
    expect(context["person"]).toBe("Ola Nordmann");
    expect(typeof context["timeZone"]).toBe("string");
    expect(context["today"]).toMatch(/^\d{4}-\d{2}-\d{2}$/);
    // Kept in this tab for the person, as the host returned it.
    const kept = readConversation(USER);
    expect(kept.messages).toEqual(final);
    expect(kept.changeset?.id).toBe(assistantChangeset);
    expect(kept.model).toBe("default");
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
    expect(row.textContent).toContain("You said no");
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
    expect(readConversation(USER).pending).toBeNull();
    const row = screen.getAllByTestId("assistant-tool").at(-1)!;
    expect(row.getAttribute("data-outcome")).toBe("ok");
    expect(row.textContent).toContain("Deleted Winter exhibition");
  });

  it("stops a turn: what it wrote stays, the message goes back into the box", async () => {
    const hold = gate();
    const script = scriptTurn([], { ...shortenTurn, hold: { after: 3, until: hold.until } });
    setup({ turn: () => turnAnswer(script) });
    await openPanel();
    const box = await type(shortenTurn.person!);
    fireEvent.keyDown(box, { key: "Enter" });
    fireEvent.click(await screen.findByTestId("assistant-stop"));
    await screen.findByTestId("assistant-stopped");
    expect((box as HTMLTextAreaElement).value).toBe(shortenTurn.person);
    expect(readConversation(USER).messages).toEqual([]);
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
    expect((await screen.findByTestId("assistant-end")).textContent).toContain("the most steps a turn may take");
    await type("Go on");
    fireEvent.click(screen.getByTestId("assistant-send"));
    await waitFor(() => expect(screen.getByTestId("assistant-end").getAttribute("data-reason")).toBe("failed"));
    expect(screen.getByTestId("assistant-end").textContent).toContain("The model didn't answer in time.");
  });
});

describe("a new conversation", () => {
  it("asks to keep or abandon a changeset with changes, and abandons it after its dry run", async () => {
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
    expect(readConversation(USER).messages).toEqual([]);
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

describe("the wire", () => {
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
    expect(parseEvent("done", '{"stop":"failed","problem":{"message":"boom"}}')).toEqual({ type: "done", stop: "failed", problem: "boom" });
    expect(parseEvent("done", '{"stop":"somethingNew"}')).toEqual({ type: "done", stop: "failed", problem: null });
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
    ];
    for (const [name, testId] of expectations) {
      const Story = stories[name];
      render(<Story />);
      expect((await screen.findAllByTestId(testId)).length, name).toBeGreaterThan(0);
      cleanup();
    }
  });
});
