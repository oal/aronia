// Where the writing goes on (docs/spec/13-admin.md#write-mode): the place the model gives, the caret put there once and never
// later, the room of the text tools, the note while a changeset waits for approval, and whether a text is as it is on the site.
import { act, cleanup, fireEvent, screen, waitFor, within } from "@testing-library/react";
import { composeStories, setProjectAnnotations } from "@storybook/react-vite";
import { render } from "@testing-library/react";
import type { Editor } from "@tiptap/core";
import type { JsonValue } from "@aronia-cms/client";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import preview from "../.storybook/preview.js";
import { askForCaret, useCaretWish } from "../src/editor/caret.js";
import { noteCreated } from "../src/editor/created.js";
import * as strips from "../src/editor/TextToolsStrip.stories.js";
import { en } from "../src/i18n/en.js";
import { nb } from "../src/i18n/nb.js";
import { readForm } from "../src/model/form.js";
import type { JsonObject } from "../src/model/diff.js";
import { hasRichText, isBlank, placeToWrite } from "../src/model/writing.js";
import { ADMIN_CLIENT, accessOf, axeViolations, fakeHost, renderAt, type Call, type Json } from "./harness.js";

setProjectAnnotations(preview);
const { WritingChanged, WritingUnchanged } = composeStories(strips);

const BASE = "/api/authoring/v1";
const ID = "0195f3b0-1a2b-7c3d-8e4f-5a6b7c8d9e77";
const CHANGESET = "0195f3b0-1a2b-7c3d-8e4f-5a6b7c8d9e10";
const ME = "ola@example.com";
const doc = (...words: string[]): Json => ({ type: "doc", attrs: { schemaVersion: 1 }, content: words.map((text) => ({ type: "paragraph", ...(text ? { content: [{ type: "text", text }] } : {}) })) });

const manifest: Json = {
  types: [
    {
      key: "article",
      name: "Article",
      label: "Article",
      kind: "entry",
      writeMode: true,
      titleField: "heading",
      fields: [
        { key: "heading", kind: "text", label: "Heading", required: true },
        { key: "summary", kind: "text", label: "Summary", nullable: true },
        { key: "hero", kind: "asset", label: "Lead image", nullable: true },
        { key: "body", kind: "richText", label: "Text" },
        { key: "after", kind: "richText", label: "After" },
        { key: "note", kind: "richText", label: "Note", group: "Details" },
      ],
    },
    {
      key: "landing",
      name: "Landing",
      label: "Landing",
      kind: "entry",
      titleField: "title",
      fields: [
        { key: "title", kind: "text", label: "Title" },
        { key: "sections", kind: "components", components: ["banner"], label: "Sections", default: [] },
        { key: "footer", kind: "text", label: "Footer", nullable: true },
      ],
    },
    { key: "banner", kind: "component", name: "Banner", label: "Banner", fields: [{ key: "headline", kind: "text", label: "Headline" }, { key: "text", kind: "richText", label: "Text" }] },
    { key: "plain", kind: "entry", name: "Plain", label: "Plain", fields: [{ key: "name", kind: "text", label: "Name" }] },
  ],
  objects: [],
  enums: [],
  labels: {},
};
const pages: Json = { ...(manifest as { [key: string]: Json }), types: (manifest as { types: { [key: string]: Json }[] }).types.map((one) => (one["key"] === "article" ? { ...one, kind: "page", writeMode: false, route: { pattern: "/{slug}" } } : one)) };
const model = readForm(manifest as Parameters<typeof readForm>[0], "en");
const type = (key: string) => model.types.get(key)!;
const at = (key: string, values: { [key: string]: Json }, where: "end" | "empty", locked?: ReadonlySet<string>) => placeToWrite(model, type(key), values as unknown as JsonObject, where, locked);

describe("the place to write in", () => {
  it("is the end of the last long text with something in it, else the first long text", () => {
    expect(at("article", { heading: "Hello", body: doc("One."), after: doc("Two."), note: doc("Aside.") }, "end")).toEqual({ path: "after", at: "end", rich: true });
    expect(at("article", { heading: "Hello", body: doc("One."), after: doc("") }, "end")).toEqual({ path: "body", at: "end", rich: true });
    expect(at("article", { heading: "Hello" }, "end")).toEqual({ path: "body", at: "end", rich: true });
  });
  it("is the last text with something in it where no long text is, inside components too", () => {
    const sections = [{ key: "a", type: "banner", fields: { headline: "Spring", text: doc("Come.") } }, { key: "b", type: "banner", fields: { headline: "Summer", text: doc("") } }];
    expect(at("landing", { title: "Home", sections, footer: null }, "end")).toEqual({ path: "sections[k:b].headline", at: "end", rich: false });
    expect(at("landing", { title: "Home", sections, footer: "Bye" }, "end")).toEqual({ path: "footer", at: "end", rich: false });
    expect(at("landing", { title: null, sections: [] }, "end")).toEqual({ path: "title", at: "start", rich: false });
  });
  it("is the first empty place in a page just made, stepping over a picture and what may not be written", () => {
    expect(at("article", {}, "empty")).toMatchObject({ path: "heading", at: "start" });
    expect(at("article", { heading: "Hello" }, "empty")).toMatchObject({ path: "summary" });
    expect(at("article", { heading: "Hello", summary: "Short" }, "empty")).toMatchObject({ path: "body", rich: true });
    expect(at("article", { heading: "Hello" }, "empty", new Set(["summary"]))).toMatchObject({ path: "body" });
  });
  it("knows blank text, and which types have rich text", () => {
    expect(isBlank(doc("", " ") as unknown as JsonValue)).toBe(true);
    expect(isBlank(doc("x") as unknown as JsonValue)).toBe(false);
    expect(["article", "landing", "plain"].map((key) => hasRichText(model, type(key)))).toEqual([true, true, false]);
  });
});

interface Options {
  /** The article is a page of the site, without an address yet. */
  page?: boolean;
  state?: "open" | "in_review" | "approved";
  asker?: string;
  /** The client the request was made through (this admin's, unless an agent asked). */
  through?: string;
  /** Someone else edits the entry; changed as the test goes on. */
  leases?: Json[];
  /** Answers a save in place of the host. */
  save?: () => { status: number; body: Json } | undefined;
  may?: string[];
}
const operations = ["access.mine", "entries.find", "entries.get", "entries.update", "drafts.lease", "schema.get", "sites.list", "changesets.get", "changesets.list"];

function host({ page = false, state = "in_review", asker = ME, through = ADMIN_CLIENT, leases = [], save, may = operations }: Options = {}) {
  const now = { leases, state, revision: 2, fields: { heading: "Hello", summary: null, hero: null, body: doc("One.", "The end."), after: doc(""), note: doc("") } as { [key: string]: Json } };
  const by = (id: string, client = ADMIN_CLIENT): Json => ({ kind: "user", id, client, name: id === ME ? "Ola Nordmann" : "Kari Nordmann" });
  const entry = (): Json => ({
    id: ID,
    type: "article",
    locale: null,
    sys: { site: "main", version: null, revision: now.revision, status: "changed", title: "Hello", url: null, locales: [], createdAt: "2026-11-01T08:00:00Z", updatedAt: "2026-11-29T09:00:00Z", publishedAt: null, firstPublishedAt: null, parent: null, leases: now.leases },
    fields: now.fields,
  });
  const fake = fakeHost((call: Call) => {
    const path = new URL(call.path, "https://cms.example.com").pathname;
    if (path === `${BASE}/access`) return { status: 200, body: accessOf({ operations: may }) };
    if (path === `${BASE}/schema`) return { status: 200, body: { hash: "h", applied: true, appliedHash: "h", manifest: page ? pages : manifest } };
    if (path === `${BASE}/entries/${ID}` && call.method === "PATCH") {
      const instead = save?.();
      if (instead) return instead;
      now.fields = { ...now.fields, ...((call.body as { set?: { [key: string]: Json } }).set ?? {}) };
      now.revision++;
      if (now.state === "approved") now.state = "in_review";
      return { status: 200, body: { entry: entry(), warnings: [] } };
    }
    if (path === `${BASE}/entries/${ID}`) return { status: 200, body: entry() };
    if (path === `${BASE}/preview-tokens`) return { status: 201, body: { token: { id: "t1", kind: "preview", name: "Preview", display: "arp_abc…", user: null, client: null, agent: false, scopes: [], roles: [], site: "main", createdAt: "2026-12-01T10:00:00Z", expiresAt: "2099-12-01T10:15:00Z", lastUsedAt: null, revokedAt: null }, secret: "arp_abcdefghijklmnop" } };
    if (path.endsWith("/leases")) return { status: 200, body: { entry: ID, locale: null, changeset: null, held: now.leases.length === 0, lease: now.leases[0] ?? null, takenOver: false, renewAfter: 30 } };
    if (path === `${BASE}/changesets/${CHANGESET}`) {
      return {
        status: 200,
        body: {
          id: CHANGESET,
          title: "Publish Hello",
          kind: "standard",
          state: now.state,
          owner: by(asker),
          entries: [{ id: ID, type: "article", title: "Hello", created: false, parts: [], changes: [] }],
          conflicts: [],
          review: {
            requested: now.state === "open" ? null : { by: by(asker, through), at: "2026-12-01T09:00:00Z", contentHash: "a", comment: null },
            approvals: now.state === "approved" ? [{ by: by("kari@example.com"), at: "2026-12-02T09:00:00Z", method: null, contentHash: "a", current: true, comment: null }] : [],
            rejected: null,
            approved: now.state === "approved",
            approvalStale: false,
            approvalPath: `/admin/changesets/${CHANGESET}`,
            history: [],
            authors: [],
          },
        },
      };
    }
    return undefined;
  });
  return { fake, now };
}

const textOf = (path: string) => document.querySelector<HTMLElement & { editor?: Editor }>(`.rt[data-path="${path}"] .ProseMirror`);
const open = async (fake = host().fake, search = "?mode=edit") => {
  const { router } = renderAt(`/admin/entries/${ID}${search}`, fake);
  await screen.findByTestId("entry-editor");
  await waitFor(() => expect(textOf("body")).not.toBeNull());
  return router;
};

beforeEach(() => {
  act(() => (window as unknown as { happyDOM: { setViewport(v: { width: number; height: number }): void } }).happyDOM.setViewport({ width: 1440, height: 900 }));
});
afterEach(() => {
  cleanup();
  sessionStorage.clear();
  localStorage.clear();
});

describe("the caret", () => {
  it("goes to the end of the text when asked, once, and never after the person did something else", async () => {
    act(() => askForCaret(ID, "end"));
    await open();
    await waitFor(() => expect(document.activeElement).toBe(textOf("body")));
    const editor = textOf("body")!.editor!;
    expect(editor.state.selection.from).toBe(editor.state.doc.content.size - 1);
    const heading = screen.getByRole("textbox", { name: /Heading/ });
    act(() => heading.focus());
    await act(() => new Promise((r) => setTimeout(r, 400)));
    expect(document.activeElement).toBe(heading);

    // Asked for again in the open entry.
    act(() => askForCaret(ID, "end"));
    await waitFor(() => expect(document.activeElement).toBe(textOf("body")));
    cleanup();

    act(() => askForCaret(ID, "end"));
    await act(() => new Promise((r) => setTimeout(r, 5)));
    fireEvent.pointerDown(document.body);
    await open();
    await act(() => new Promise((r) => setTimeout(r, 200)));
    expect(document.activeElement).not.toBe(textOf("body"));
  });

  const wait = (ms: number) => act(() => new Promise((r) => setTimeout(r, ms)));
  it.each<[string, () => void]>([
    ["a wheel", () => fireEvent.wheel(document.body)],
    ["a touch", () => fireEvent.touchStart(document.body)],
    ["the stage scrolled", () => {
      const stage = document.createElement("div");
      stage.className = "editor-stage";
      document.body.append(stage);
      stage.scrollTop = 40;
      fireEvent.scroll(stage);
      stage.remove();
    }],
    ["the focus going to the page's frame or another window", () => fireEvent.blur(window)],
    ["another tab", () => {
      Object.defineProperty(document, "visibilityState", { value: "hidden", configurable: true });
      fireEvent(document, new Event("visibilitychange"));
      Reflect.deleteProperty(document, "visibilityState");
    }],
  ])("stays where it is after %s while the entry opens", async (_, does) => {
    act(() => askForCaret(ID, "end"));
    await wait(5);
    does();
    await open();
    await wait(300);
    expect(document.activeElement).not.toBe(textOf("body"));
  });

  it("doesn't go to a text that someone else was writing in when it opened, once they stop", async () => {
    const lease = { locale: null, layer: null, actor: { kind: "user", id: "kari@example.com", client: ADMIN_CLIENT }, name: "Kari Nordmann", since: "2026-12-01T09:00:00Z", expiresAt: "2099-12-01T09:00:00Z" };
    const { fake, now } = host({ leases: [lease] });
    act(() => askForCaret(ID, "end"));
    renderAt(`/admin/entries/${ID}?mode=edit`, fake);
    fireEvent.click(within(await screen.findByTestId("lease-other")).getByRole("button", { name: "Take over" }));
    now.leases = [];
    // Pressed by the test, not the person: nothing but the entry opening read-only stops the caret.
    await waitFor(() => expect(textOf("body")?.getAttribute("contenteditable")).toBe("true"));
    await wait(300);
    expect(document.activeElement).not.toBe(textOf("body"));
  });

  it("is given up when the entry takes too long", async () => {
    vi.useFakeTimers({ toFake: ["setTimeout", "clearTimeout"] });
    act(() => askForCaret(ID, "end"));
    act(() => void vi.advanceTimersByTime(60_000));
    vi.useRealTimers();
    await open();
    await wait(300);
    expect(document.activeElement).not.toBe(textOf("body"));
  });

  it("is given up for good when what opened changes, can't be written in, or is another entry", () => {
    const went = vi.fn();
    const Form = ({ entry = ID, opened, state }: { entry?: string; opened: string; state: "wait" | "ready" | "no" }) => (useCaretWish(entry, opened, state, went), null);
    for (const between of [<Form key="1" opened="nb" state="wait" />, <Form key="1" opened="en" state="no" />, <Form key="2" entry="other" opened="en" state="wait" />]) {
      const { rerender, unmount } = render(<Form key="1" opened="en" state="wait" />);
      act(() => askForCaret(ID, "end"));
      rerender(between);
      rerender(<Form key="1" opened="en" state="ready" />);
      unmount();
    }
    expect(went).not.toHaveBeenCalled();
    render(<Form opened="en" state="ready" />);
    act(() => askForCaret(ID, "end"));
    expect(went).toHaveBeenCalledTimes(1);
  });

  it("goes to the first empty place of an entry just made", async () => {
    act(() => noteCreated(ID));
    await open(host().fake, "");
    await waitFor(() => expect(document.activeElement).toBe(screen.getByRole("textbox", { name: /Summary/ })));
  });
});

describe("the text tools over the bar", () => {
  it("have their room while writing is possible, and are those of the text with the caret", async () => {
    await open();
    const strip = screen.getByTestId("text-tools");
    expect(within(strip).queryByRole("toolbar")).toBeNull();
    expect(strip.textContent).toContain("Click any text and write.");
    act(() => textOf("body")!.focus());
    expect(within(strip).getByRole("toolbar", { name: /Text/ })).toBeTruthy();
    expect(await axeViolations()).toEqual([]);
    // Nothing has the focus: the tools go, their room stays.
    act(() => textOf("body")!.blur());
    await waitFor(() => expect(within(strip).queryByRole("toolbar")).toBeNull());
    expect(screen.getByTestId("text-tools")).toBe(strip);
  });

  it("aren't there for someone who only reads", async () => {
    renderAt(`/admin/entries/${ID}`, host({ may: operations.filter((o) => o !== "entries.update") }).fake);
    await screen.findByTestId("read-only-state");
    expect(screen.queryByTestId("text-tools")).toBeNull();
  });

  it("say nothing of pressing on the page while there is none", async () => {
    renderAt(`/admin/entries/${ID}?mode=edit`, host({ page: true, may: [...operations, "preview.createToken", "sites.tree", "entries.whereUsed"] }).fake, { previewUrl: "https://preview.example.com/__aronia/preview?path=/#token={token}" });
    await screen.findByTestId("preview-no-address");
    expect(screen.getByTestId("text-tools").textContent).toBe("");
    fireEvent.click(screen.getByRole("button", { name: "Preview the front page" }));
    await waitFor(() => expect(screen.getByTestId("text-tools").textContent).toBe("Click anything on the page to change it."));
  });

  it("say whether the text is as it is on the site, as it is typed", async () => {
    window.matchMedia = ((query: string) => ({ matches: query.includes("min-width"), media: query, addEventListener: () => undefined, removeEventListener: () => undefined })) as unknown as typeof window.matchMedia;
    const { unmount } = render(<WritingChanged />);
    await waitFor(() => expect(textOf("body")).not.toBeNull());
    act(() => textOf("body")!.focus());
    await waitFor(() => expect(screen.getByTestId("on-site").textContent).toBe("Changed"));
    unmount();
    render(<WritingUnchanged />);
    await waitFor(() => expect(textOf("intro")).not.toBeNull());
    act(() => textOf("intro")!.focus());
    await waitFor(() => expect(screen.getByTestId("on-site").textContent).toBe("Same as on the site"));
    act(() => void textOf("intro")!.editor!.commands.insertContent("x"));
    await waitFor(() => expect(screen.getByTestId("on-site").textContent).toBe("Changed"));
    act(() => void textOf("intro")!.editor!.commands.undo());
    await waitFor(() => expect(screen.getByTestId("on-site").textContent).toBe("Same as on the site"));
  });
});

describe("something that stops the save, with the bar away", () => {
  const editor = () => screen.getByTestId("entry-editor");
  const type = async (words: string) => {
    act(() => textOf("body")!.focus());
    act(() => void textOf("body")!.editor!.commands.insertContent(words));
  };
  const said = () => screen.getByTestId("announcer").textContent ?? "";

  it("brings the bar back while a save doesn't arrive, and says so once", async () => {
    let broken = true;
    const heard: string[] = [];
    await open(host({ save: () => (broken ? { status: 503, body: { type: "about:blank", title: "Down", status: 503, code: "unavailable", detail: "Down." } } : undefined) }).fake);
    const watch = new MutationObserver(() => said() && heard.push(said()));
    watch.observe(screen.getByTestId("announcer"), { childList: true, characterData: true, subtree: true });
    expect(editor().dataset["trouble"]).toBeUndefined();
    await type("More.");
    await waitFor(() => expect(editor().dataset["trouble"]).toBe("true"), { timeout: 15_000 });
    // Tried again, and still down: the bar stays, and nothing is said anew.
    fireEvent.click(await screen.findByTestId("save-retry"));
    expect(editor().dataset["trouble"]).toBe("true");
    await waitFor(() => expect(screen.getByTestId("save-state").dataset["state"]).toBe("unsaved"), { timeout: 15_000 });
    await act(() => new Promise((r) => setTimeout(r, 60)));
    expect(heard.filter((words) => words.startsWith("Your latest changes aren't saved."))).toHaveLength(1);
    broken = false;
    // The press takes the focus to the button, and the text has the caret again.
    const retry = await screen.findByTestId("save-retry");
    act(() => retry.focus());
    fireEvent.click(retry);
    expect(document.activeElement).toBe(textOf("body"));
    await waitFor(() => expect(editor().dataset["trouble"]).toBeUndefined(), { timeout: 15_000 });
    watch.disconnect();
  }, 40_000);

  it("gives the text its caret back when the save arrives before the press on Try again ends", async () => {
    let broken = true;
    await open(host({ save: () => (broken ? { status: 503, body: { type: "about:blank", title: "Down", status: 503, code: "unavailable", detail: "Down." } } : undefined) }).fake);
    await type("More.");
    const retry = await screen.findByTestId("save-retry", undefined, { timeout: 15_000 });
    broken = false;
    // Leaving the text saves, and the button is there until that has arrived.
    act(() => retry.focus());
    expect(document.activeElement).toBe(retry);
    await waitFor(() => expect(screen.queryByTestId("save-retry")).toBeNull(), { timeout: 15_000 });
    expect(document.activeElement).toBe(textOf("body"));
  }, 40_000);

  it("brings it back for a change the core refuses, and says it", async () => {
    await open(host({ save: () => ({ status: 422, body: { type: "about:blank", title: "Refused", status: 422, code: "validation_failed", detail: "Too long.", errors: [{ code: "tooLong", detail: "Too long.", pointer: "/fields/body" }] } }) }).fake);
    await type("More.");
    await waitFor(() => expect(editor().dataset["trouble"]).toBe("true"), { timeout: 15_000 });
    await waitFor(() => expect(said()).toBe("1 change isn't saved"));
  }, 20_000);
});

describe("the way from the text to its tools", () => {
  it("is named in the text's description and in the strip, in both languages", async () => {
    await open();
    const text = textOf("body")!;
    const words = () => text.getAttribute("aria-describedby")!.split(" ").map((id) => document.getElementById(id)?.textContent).join(" ");
    expect(words()).toContain("Alt+F10");
    expect(text.getAttribute("aria-keyshortcuts")).toBe("Alt+F10");
    expect(screen.getByTestId("text-tools").textContent).toContain("Alt+F10");
    for (const catalog of [en, nb]) expect(catalog["tools.keys"]).toContain("{keys}");
    act(() => text.focus());
    fireEvent.keyDown(text, { key: "F10", altKey: true });
    expect(within(screen.getByTestId("text-tools")).getByRole("toolbar").contains(document.activeElement)).toBe(true);
  });
});

describe("waiting for approval", () => {
  it("doesn't take an agent that asked with the person's name for the person", async () => {
    await open(host({ through: "Claude" }).fake, `?changeset=${CHANGESET}&mode=edit`);
    expect((await screen.findByTestId("approval-note")).textContent).toContain("Ola Nordmann (Claude) asked for approval");
    expect(screen.queryByTestId("editor-request")).toBeNull();
  });

  it("says who asked and since when, with the way to it, when the person comes back", async () => {
    await open(host().fake, `?changeset=${CHANGESET}&mode=edit`);
    const note = await screen.findByTestId("approval-note");
    expect(note.textContent).toContain("You asked for approval");
    expect(note.textContent).toContain("You can go on editing.");
    expect(note.querySelector("time")!.getAttribute("datetime")).toBe("2026-12-01T09:00:00Z");
    expect(screen.getByTestId("editor-request").getAttribute("href")).toContain(`/changesets/${CHANGESET}`);
    expect(within(note).queryByRole("link")).toBeNull();
    expect(screen.getByTestId("working-in").textContent).toContain("With an editor:");
    expect(await axeViolations()).toEqual([]);
  });

  it("says who else asked, with the way to the review in the note", async () => {
    await open(host({ asker: "kari@example.com" }).fake, `?changeset=${CHANGESET}&mode=edit`);
    const note = await screen.findByTestId("approval-note");
    expect(note.textContent).toContain("Kari Nordmann asked for approval");
    expect(within(note).getByRole("link").getAttribute("href")).toContain(`/changesets/${CHANGESET}`);
    expect(screen.queryByTestId("editor-request")).toBeNull();
  });

  it("says that a change drops the approval, and that it waits again once one is saved", async () => {
    await open(host({ state: "approved" }).fake, `?changeset=${CHANGESET}&mode=edit`);
    const note = await screen.findByTestId("approval-note");
    expect(note.textContent).toContain("Kari Nordmann approved this");
    expect(note.textContent).toContain("If you change anything, it has to be approved again.");
    fireEvent.change(screen.getByRole("textbox", { name: /Heading/ }), { target: { value: "Hello there" } });
    await waitFor(() => expect(screen.getByTestId("approval-note").getAttribute("data-state")).toBe("waiting"), { timeout: 5000 });
  });

  it("says nothing while nobody is asked", async () => {
    await open(host({ state: "open" }).fake, `?changeset=${CHANGESET}&mode=edit`);
    await screen.findByText("Publish Hello");
    expect(screen.queryByTestId("approval-note")).toBeNull();
  });
});
