// Where the writing goes on (docs/spec/13-admin.md#write-mode): the place the model gives, the caret put there once and never
// later, the room of the text tools, the note while a changeset waits for approval, and whether a text is as it is on the site.
import { act, cleanup, fireEvent, screen, waitFor, within } from "@testing-library/react";
import { composeStories, setProjectAnnotations } from "@storybook/react-vite";
import { render } from "@testing-library/react";
import type { Editor } from "@tiptap/core";
import type { JsonValue } from "@aronia-cms/client";
import { afterEach, beforeEach, describe, expect, it } from "vitest";
import preview from "../.storybook/preview.js";
import { askForCaret } from "../src/editor/caret.js";
import { noteCreated } from "../src/editor/created.js";
import * as strips from "../src/editor/TextToolsStrip.stories.js";
import { readForm } from "../src/model/form.js";
import type { JsonObject } from "../src/model/diff.js";
import { hasRichText, isBlank, placeToWrite } from "../src/model/writing.js";
import { accessOf, axeViolations, fakeHost, renderAt, type Call, type Json } from "./harness.js";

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
  state?: "open" | "in_review" | "approved";
  asker?: string;
  may?: string[];
}
const operations = ["access.mine", "entries.find", "entries.get", "entries.update", "drafts.lease", "schema.get", "sites.list", "changesets.get", "changesets.list"];

function host({ state = "in_review", asker = ME, may = operations }: Options = {}) {
  const now = { state, revision: 2, fields: { heading: "Hello", summary: null, hero: null, body: doc("One.", "The end."), after: doc(""), note: doc("") } as { [key: string]: Json } };
  const by = (id: string): Json => ({ kind: "user", id, client: null, name: id === ME ? "Ola Nordmann" : "Kari Nordmann" });
  const entry = (): Json => ({
    id: ID,
    type: "article",
    locale: null,
    sys: { site: "main", version: null, revision: now.revision, status: "changed", title: "Hello", url: null, locales: [], createdAt: "2026-11-01T08:00:00Z", updatedAt: "2026-11-29T09:00:00Z", publishedAt: null, firstPublishedAt: null, parent: null, leases: [] },
    fields: now.fields,
  });
  const fake = fakeHost((call: Call) => {
    const path = new URL(call.path, "https://cms.example.com").pathname;
    if (path === `${BASE}/access`) return { status: 200, body: accessOf({ operations: may }) };
    if (path === `${BASE}/schema`) return { status: 200, body: { hash: "h", applied: true, appliedHash: "h", manifest } };
    if (path === `${BASE}/entries/${ID}` && call.method === "PATCH") {
      now.fields = { ...now.fields, ...((call.body as { set?: { [key: string]: Json } }).set ?? {}) };
      now.revision++;
      if (now.state === "approved") now.state = "in_review";
      return { status: 200, body: { entry: entry(), warnings: [] } };
    }
    if (path === `${BASE}/entries/${ID}`) return { status: 200, body: entry() };
    if (path.endsWith("/leases")) return { status: 200, body: { entry: ID, locale: null, changeset: null, held: true, lease: null, takenOver: false, renewAfter: 30 } };
    if (path === `${BASE}/changesets/${CHANGESET}`) {
      return {
        status: 200,
        body: {
          id: CHANGESET,
          title: "Publish Hello",
          kind: "standard",
          state: now.state,
          owner: by(asker),
          entries: [],
          conflicts: [],
          review: {
            requested: now.state === "open" ? null : { by: by(asker), at: "2026-12-01T09:00:00Z", contentHash: "a", comment: null },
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

describe("waiting for approval", () => {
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
