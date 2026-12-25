// The rich-text field editor (M13-A) in the entry editor against the fake host: the toolbar offers only what the field
// allows (a roving tabindex, aria-pressed), the field is written whole as a `set` of its path, components are inserted,
// filled, moved and removed with stable keys, links go through the dialog (an entry from the picker, or an address the
// core would accept), Markdown pastes become nodes, a refusal is held with the text kept, a conflict renders both sides,
// and translation mode shows the other locale's text beside it. The editor holds no rules: the core's answers are shown.
import type { Editor } from "@tiptap/core";
import { act, cleanup, fireEvent, screen, waitFor, within } from "@testing-library/react";
import { afterEach, describe, expect, it } from "vitest";
import { accessOf, axeViolations, fakeHost, renderAt, type Answer, type Call, type Json } from "./harness.js";

afterEach(() => {
  cleanup();
  sessionStorage.clear();
});

const BASE = "/api/authoring/v1";
const ID = "0195f3b0-1a2b-7c3d-8e4f-5a6b7c8d9e77";
const OTHER = "0195f3b0-1a2b-7c3d-8e4f-5a6b7c8d9e88";
const url = (call: Call) => new URL(call.path, "https://cms.example.com");
const pathOf = (call: Call) => url(call).pathname;

const manifest: Json = {
  types: [
    {
      key: "article",
      name: "Article",
      label: "Article",
      kind: "page",
      localized: true,
      titleField: "heading",
      route: { pattern: "/{slug}" },
      fields: [
        { key: "slug", kind: "slug", builtIn: true, required: true, localized: true, nullable: false },
        { key: "heading", kind: "text", label: "Heading", required: true, localized: true },
        { key: "body", kind: "richText", label: "Text", description: "The article itself.", localized: true, components: ["quote"] },
        { key: "note", kind: "richText", label: "Note", localized: true, allow: { nodes: ["paragraph"], marks: ["bold", "italic", "link"] } },
      ],
    },
    { key: "quote", kind: "component", name: "Quote", label: "Quote", titleField: "text", fields: [{ key: "text", kind: "text", label: "Quotation", multiLine: true }] },
  ],
  objects: [],
  enums: [],
  labels: { nb: { article: "Artikkel", "article.body": "Tekst", "article.note": "Merknad", quote: "Sitat", "quote.text": "Sitat" } },
};

const doc = (...content: Json[]): Json => ({ type: "doc", attrs: { schemaVersion: 1 }, content });
const p = (...content: Json[]): Json => ({ type: "paragraph", content });
const text = (value: string, marks?: Json[]): Json => (marks ? { type: "text", text: value, marks } : { type: "text", text: value });

const BODY = doc(
  { type: "heading", attrs: { level: 2 }, content: [text("Intro")] },
  p(text("Some "), text("bold", [{ type: "bold" }]), text(" text.")),
  { type: "component", attrs: { key: "q1", componentType: "quote", fields: { text: "First" } } },
  { type: "bulletList", content: [{ type: "listItem", content: [p(text("One"))] }] },
);

type Fields = { [key: string]: Json };
const start = (): Fields => ({ slug: "hello", heading: "Hello", body: BODY, note: doc(p(text("A note."))) });
const startNb = (): Fields => ({ slug: "hei", heading: "Hei", body: doc(p(text("Litt tekst."))), note: doc() });

function entryBody(locale: string, fields: Fields, revision: number): Json {
  return {
    id: ID,
    type: "article",
    locale,
    sys: {
      site: "main",
      version: null,
      revision,
      status: "changed",
      title: typeof fields["heading"] === "string" ? fields["heading"] : null,
      url: "/hello",
      locales: ["en", "nb"],
      createdAt: "2026-11-01T08:00:00Z",
      updatedAt: "2026-11-29T09:00:00Z",
      publishedAt: "2026-11-02T08:00:00Z",
      firstPublishedAt: "2026-11-02T08:00:00Z",
      parent: null,
      leases: [],
    },
    fields,
  };
}

const operations = ["access.mine", "entries.find", "entries.get", "entries.search", "entries.update", "entries.create", "drafts.lease", "schema.get", "sites.list"];

interface Options {
  update?: (call: Call, n: number) => Answer | undefined;
  read?: (locale: string, n: number) => Json | undefined;
  manifest?: Json;
  readOnlyFields?: string[];
  search?: (params: URLSearchParams, n: number, call: Call) => Answer | Promise<Answer> | undefined;
  find?: (params: URLSearchParams, n: number, call: Call) => Answer | Promise<Answer> | undefined;
}

/** One entry as entries.find lists it and entries.search wraps it. */
function summary(id: string, type: string, title: string | null, url: string | null, extra: Json = {}): Json {
  return { id, type, locale: "en", title, status: "published", site: "main", url, locales: ["en"], parent: null, updatedAt: "2026-11-20T08:00:00Z", ...(extra as { [key: string]: Json }) };
}
const searchHit = (entry: Json) => ({ entry, score: 1, highlights: [] });
const searchAnswer = (...entries: Json[]): Answer => ({ status: 200, body: { items: entries.map(searchHit), next: null } });
const findAnswer = (...entries: Json[]): Answer => ({ status: 200, body: { items: entries, next: null } });

function host(options: Options = {}) {
  const fields: { [locale: string]: Fields } = { en: start(), nb: startNb() };
  let revision = 3;
  let updates = 0;
  let reads = 0;
  let searches = 0;
  let finds = 0;
  return fakeHost(async (call) => {
    const path = pathOf(call);
    if (path === `${BASE}/access`) {
      const sites = options.readOnlyFields
        ? [{ site: "main", types: [{ type: "article", permissions: ["content.read", "content.write", "content.publish"], publishDirectly: true, publishApproval: null, readOnlyFields: options.readOnlyFields }] }]
        : [{ site: "main", types: [] }];
      return { status: 200, body: accessOf({ operations, sites }) };
    }
    if (path === `${BASE}/schema`) return { status: 200, body: { hash: "h", applied: true, appliedHash: "h", manifest: options.manifest ?? manifest } };
    if (path === `${BASE}/entries/${ID}` && call.method === "GET") {
      const locale = url(call).searchParams.get("locale") ?? "en";
      return { status: 200, body: options.read?.(locale, reads++) ?? entryBody(locale, fields[locale]!, revision) };
    }
    if (path === `${BASE}/entries/${ID}` && call.method === "PATCH") {
      updates++;
      const answer = options.update?.(call, updates);
      if (answer) return answer;
      const body = call.body as { locale: string; set?: Fields };
      fields[body.locale] = { ...fields[body.locale]!, ...(body.set ?? {}) };
      revision++;
      return { status: 200, body: { entry: entryBody(body.locale, fields[body.locale]!, revision), warnings: [] } };
    }
    if (path === `${BASE}/entries/${ID}/leases`) {
      return { status: 200, body: { entry: ID, locale: "en", changeset: null, held: true, lease: null, takenOver: false, renewAfter: 30 } };
    }
    if (path === `${BASE}/entries/${ID}/leases/release`) return { status: 200, body: { released: true } };
    if (path === `${BASE}/entries/${ID}/events`) return { status: 200, body: { items: [], next: null } };
    if (path === `${BASE}/entries/search` && call.method === "GET") {
      const answer = await options.search?.(url(call).searchParams, searches++, call);
      if (answer) return answer;
      return { status: 200, body: { items: [], next: null } };
    }
    if (path === `${BASE}/entries` && call.method === "GET") {
      const answer = await options.find?.(url(call).searchParams, finds++, call);
      if (answer) return answer;
      return findAnswer(summary(OTHER, "article", "Another article", null));
    }
    return undefined;
  });
}

const patches = (fake: ReturnType<typeof fakeHost>) => fake.calls.filter((c) => c.method === "PATCH" && pathOf(c) === `${BASE}/entries/${ID}`);

/** The field's editor element, and its TipTap editor (TipTap puts it on the element). */
function editorOf(field: string): { dom: HTMLElement; editor: Editor } {
  const dom = document.querySelector<HTMLElement & { editor?: Editor }>(`.rt[data-path="${field}"] .ProseMirror`);
  if (!dom?.editor) throw new Error(`no editor for ${field}`);
  return { dom, editor: dom.editor };
}

async function open(fake: ReturnType<typeof fakeHost>, path = `/admin/entries/${ID}?locale=en`, languages?: string[], editors = 2) {
  const rendered = renderAt(path, fake, languages ? { browserLanguages: languages } : {});
  await screen.findByRole("textbox", { name: /Heading/ });
  // The editor is its own chunk: the field shows the text read-only until it has loaded.
  await waitFor(() => expect(document.querySelectorAll(".rt .ProseMirror")).toHaveLength(editors));
  return rendered;
}

const toolbarOf = (name: RegExp) => screen.getByRole("toolbar", { name });

describe("the rich-text editor", () => {
  it("shows the stored text, labelled and described by its field, with a toolbar of only what the field allows", async () => {
    const fake = host();
    await open(fake);
    const body = screen.getByRole("textbox", { name: "Text" });
    expect(body.getAttribute("aria-multiline")).toBe("true");
    expect(body.getAttribute("aria-describedby")).toBeTruthy();
    expect(document.getElementById(body.getAttribute("aria-describedby")!.split(" ")[0]!)?.textContent).toContain("The article itself.");
    expect(within(body).getByRole("heading", { level: 2, name: "Intro" })).toBeTruthy();
    expect(within(body).getByRole("group", { name: /Quote: First/ })).toBeTruthy();
    expect(within(body).getByRole("textbox", { name: "Quotation" })).toHaveProperty("value", "First");

    const full = toolbarOf(/Text/);
    expect(within(full).getByRole("button", { name: /Paragraph|Heading/ })).toBeTruthy();
    for (const name of ["Bold", "Italic", "Underline", "Strikethrough", "Code", "Link", "Bulleted list", "Numbered list", "Quote", "Code block", "Undo", "Redo"]) {
      expect(within(full).getByRole("button", { name })).toBeTruthy();
    }
    expect(within(full).getByRole("button", { name: /^Insert/ })).toBeTruthy();

    // Paragraphs, bold, italic and links: nothing else is offered.
    const few = toolbarOf(/Note/);
    expect(within(few).getAllByRole("button").map((b) => b.getAttribute("aria-label"))).toEqual(["Bold", "Italic", "Link", "Undo", "Redo"]);
    // No ProseMirror styles injected, and nothing rendered from the document has a style attribute (a node view's
    // wrapper gets its white-space through the CSSOM, which the CSP allows).
    expect(document.querySelector("style")).toBeNull();
    expect(document.querySelector(".rt [style]:not([data-node-view-wrapper])")).toBeNull();
    expect(await axeViolations()).toEqual([]);
  });

  it("is one tab stop: the arrow keys, Home and End move along the toolbar, and toggles say whether they are on", async () => {
    const fake = host();
    await open(fake);
    const few = toolbarOf(/Note/);
    const tools = within(few).getAllByRole("button");
    expect(tools.filter((b) => b.tabIndex === 0)).toHaveLength(1);
    const bold = within(few).getByRole("button", { name: "Bold" });
    expect(bold.getAttribute("aria-pressed")).toBe("false");
    expect(bold.getAttribute("aria-keyshortcuts")).toMatch(/B$/);
    bold.focus();
    fireEvent.keyDown(bold, { key: "ArrowRight" });
    expect(document.activeElement).toBe(within(few).getByRole("button", { name: "Italic" }));
    fireEvent.keyDown(document.activeElement!, { key: "End" });
    // Undo and Redo are disabled with nothing to undo: End stops at the last enabled tool.
    expect(document.activeElement).toBe(within(few).getByRole("button", { name: "Link" }));
    fireEvent.keyDown(document.activeElement!, { key: "Home" });
    expect(document.activeElement).toBe(bold);

    const { editor } = editorOf("note");
    act(() => {
      editor.commands.focus();
      editor.commands.setTextSelection({ from: 1, to: 3 });
    });
    fireEvent.click(bold);
    await waitFor(() => expect(bold.getAttribute("aria-pressed")).toBe("true"));
  });

  it("writes the whole field as a set of its path when the text changes, and at once on blur", async () => {
    const fake = host();
    await open(fake);
    const { editor, dom } = editorOf("note");
    act(() => {
      editor.commands.focus();
      editor.commands.selectAll();
    });
    fireEvent.click(within(toolbarOf(/Note/)).getByRole("button", { name: "Italic" }));
    act(() => editor.commands.insertContentAt(editor.state.doc.content.size - 1, " More."));
    fireEvent.blur(dom);
    await waitFor(() => expect(patches(fake)).toHaveLength(1));
    expect(patches(fake)[0]!.body).toMatchObject({
      locale: "en",
      // Typed at the end of italic text, the new text is italic too.
      set: { note: doc(p(text("A note. More.", [{ type: "italic" }]))) },
      baseRevision: 3,
    });
  });

  it("inserts a component from the allowed types, fills it with its form, and moves and removes it by key", async () => {
    const fake = host();
    await open(fake);
    const { editor, dom } = editorOf("body");
    // The cursor in the paragraph after the heading.
    act(() => {
      editor.commands.focus();
      editor.commands.setTextSelection(10);
    });
    fireEvent.click(within(toolbarOf(/Text/)).getByRole("button", { name: /^Insert/ }));
    const menu = await screen.findByRole("menu", { name: /Insert/ });
    expect(within(menu).getAllByRole("menuitem").map((m) => m.textContent)).toEqual(["Quote", "Table", "Horizontal line"]);
    expect(await axeViolations()).toEqual([]);
    fireEvent.click(within(menu).getByRole("menuitem", { name: "Quote" }));
    await waitFor(() => expect(within(dom).getAllByRole("textbox", { name: "Quotation" })).toHaveLength(2));
    const fresh = within(dom).getAllByRole("textbox", { name: "Quotation" })[0]!;
    fireEvent.change(fresh, { target: { value: "Second" } });
    // Shown at once (TipTap draws the node view again a microtask later; an input drawn with the old value meanwhile
    // would lose its caret while typing).
    expect(fresh).toHaveProperty("value", "Second");
    fireEvent.blur(dom);
    await waitFor(() => expect(patches(fake)).toHaveLength(1));
    const sent = (patches(fake)[0]!.body as { set: { body: { content: { type: string; attrs?: { key: string; componentType: string; fields: Json } }[] } } }).set.body.content;
    const components = sent.filter((n) => n.type === "component").map((n) => n.attrs!);
    expect(components).toHaveLength(2);
    expect(components[0]).toMatchObject({ componentType: "quote", fields: { text: "Second" } });
    expect(components[0]!.key).toMatch(/^[A-Za-z0-9]+$/);
    expect(components[1]).toEqual({ key: "q1", componentType: "quote", fields: { text: "First" } });
    const key = components[0]!.key;

    // Inserted after the paragraph the cursor was in, before the quote that was there: Move down puts it after that one.
    const group = within(dom).getByRole("group", { name: /Quote: Second/ });
    fireEvent.click(within(group).getByRole("button", { name: /Move .* down/ }));
    await waitFor(() => expect(screen.getByText(/moved to place/i)).toBeTruthy());
    const order = () => {
      const keys: string[] = [];
      editor.state.doc.forEach((n) => {
        if (n.type.name === "component") keys.push(String(n.attrs["key"]));
      });
      return keys;
    };
    expect(order()).toEqual(["q1", key]);
    fireEvent.click(within(within(dom).getByRole("group", { name: /Quote: First/ })).getByRole("button", { name: /Remove/ }));
    expect(order()).toEqual([key]);
  });

  it("links selected text to an entry chosen in the picker", async () => {
    const fake = host();
    await open(fake);
    const { editor, dom } = editorOf("note");
    act(() => {
      editor.commands.focus();
      editor.commands.setTextSelection({ from: 3, to: 7 });
    });
    fireEvent.click(within(toolbarOf(/Note/)).getByRole("button", { name: "Link" }));
    const dialog = await screen.findByTestId("link-dialog");
    expect(within(dialog).getByRole("radio", { name: /entry/i })).toHaveProperty("checked", true);
    expect(within(dialog).getByRole("button", { name: "Apply" })).toHaveProperty("disabled", true);
    fireEvent.click(within(dialog).getByRole("button", { name: /Choose/ }));
    const choice = await screen.findByRole("button", { name: /Another article/ });
    expect(screen.getByRole("button", { name: /Create new/ })).toBeTruthy();
    // The picker searches the entry's site, as the @ menu does.
    const find = fake.calls.filter((c) => pathOf(c) === `${BASE}/entries`).at(-1)!;
    expect(new URL(find.path, "https://cms.example.com").searchParams.get("site")).toBe("main");
    fireEvent.click(choice);
    await waitFor(() => expect(within(dialog).getByText("Another article")).toBeTruthy());
    expect(await axeViolations()).toEqual([]);
    fireEvent.click(within(dialog).getByRole("button", { name: "Apply" }));
    await waitFor(() => expect(screen.queryByTestId("link-dialog")).toBeNull());
    expect(screen.getByTestId("rt-linkbar").textContent).toContain("Another article");
    fireEvent.blur(dom);
    await waitFor(() => expect(patches(fake)).toHaveLength(1));
    const link = { type: "link", attrs: { kind: "internal", ref: { id: OTHER, type: "article", sys: { title: "Another article", url: null } } } };
    expect((patches(fake)[0]!.body as { set: Fields }).set["note"]).toEqual(doc(p(text("A "), text("note", [link]), text("."))));
  });


  it("sets and clears an anchor in the link dialog and keeps a query it doesn't show", async () => {
    const linked = doc(p(text("A "), text("note", [{ type: "link", attrs: { kind: "internal", ref: { id: OTHER, type: "article", sys: { title: "Another article", url: null } }, query: "tab=news" } }]), text(".")));
    const fake = host({ read: (locale) => (locale === "en" ? entryBody("en", { ...start(), note: linked }, 3) : undefined) });
    await open(fake);
    const { editor, dom } = editorOf("note");
    act(() => {
      editor.commands.focus();
      editor.commands.setTextSelection(4);
    });
    fireEvent.click(within(toolbarOf(/Note/)).getByRole("button", { name: "Link" }));
    let dialog = await screen.findByTestId("link-dialog");
    expect(within(dialog).queryByRole("textbox", { name: /query/i })).toBeNull();
    const anchor = within(dialog).getByRole("textbox", { name: /Anchor/ });
    fireEvent.change(anchor, { target: { value: "section" } });
    fireEvent.click(within(dialog).getByRole("button", { name: "Apply" }));
    await waitFor(() => expect(screen.queryByTestId("link-dialog")).toBeNull());
    fireEvent.blur(dom);
    await waitFor(() => expect(patches(fake)).toHaveLength(1));
    const linkAttrs = (n: number) => {
      const body = (patches(fake)[n]!.body as { set: Fields }).set["note"] as { content: { content: { marks: { attrs: Json }[] }[] }[] };
      return body.content[0]!.content[1]!.marks[0]!.attrs;
    };
    expect(linkAttrs(0)).toMatchObject({ kind: "internal", anchor: "section", query: "tab=news" });
    // Opening it again shows the anchor; clearing it leaves the query alone.
    act(() => editor.commands.setTextSelection(4));
    fireEvent.click(within(toolbarOf(/Note/)).getByRole("button", { name: "Link" }));
    dialog = await screen.findByTestId("link-dialog");
    const again = within(dialog).getByRole("textbox", { name: /Anchor/ });
    expect(again).toHaveProperty("value", "section");
    fireEvent.change(again, { target: { value: "" } });
    fireEvent.click(within(dialog).getByRole("button", { name: "Apply" }));
    await waitFor(() => expect(screen.queryByTestId("link-dialog")).toBeNull());
    fireEvent.blur(dom);
    await waitFor(() => expect(patches(fake)).toHaveLength(2));
    const attrs = linkAttrs(1) as { [key: string]: Json };
    expect(attrs["query"]).toBe("tab=news");
    expect(attrs).not.toHaveProperty("anchor");
  });

  it("refuses an address the core wouldn't accept, and edits and removes a link from the bar under the toolbar", async () => {
    const fake = host();
    await open(fake);
    const { editor } = editorOf("note");
    act(() => {
      editor.commands.focus();
      editor.commands.setTextSelection({ from: 3, to: 7 });
    });
    fireEvent.click(within(toolbarOf(/Note/)).getByRole("button", { name: "Link" }));
    const dialog = await screen.findByTestId("link-dialog");
    fireEvent.click(within(dialog).getByRole("radio", { name: /address/i }));
    const address = within(dialog).getByRole("textbox", { name: /Address/ });
    fireEvent.change(address, { target: { value: "javascript:alert(1)" } });
    expect(within(dialog).getByRole("alert").textContent).toBeTruthy();
    expect(address.getAttribute("aria-invalid")).toBe("true");
    expect(within(dialog).getByRole("button", { name: "Apply" })).toHaveProperty("disabled", true);
    fireEvent.change(address, { target: { value: "https://example.com/more" } });
    fireEvent.click(within(dialog).getByRole("button", { name: "Apply" }));
    await waitFor(() => expect(screen.queryByTestId("link-dialog")).toBeNull());
    act(() => editor.commands.setTextSelection(5));
    const bar = await screen.findByTestId("rt-linkbar");
    expect(bar.textContent).toContain("https://example.com/more");
    fireEvent.click(within(bar).getByRole("button", { name: /Remove link/ }));
    await waitFor(() => expect(screen.queryByTestId("rt-linkbar")).toBeNull());
    expect(editor.getJSON().content?.[0]?.content?.some((n) => (n.marks ?? []).length > 0) ?? false).toBe(false);
  });

  it("sets and clears the new-tab choice in the link dialog", async () => {
    const fake = host();
    await open(fake);
    const { editor, dom } = editorOf("note");
    act(() => {
      editor.commands.focus();
      editor.commands.setTextSelection({ from: 3, to: 7 });
    });
    fireEvent.click(within(toolbarOf(/Note/)).getByRole("button", { name: "Link" }));
    let dialog = await screen.findByTestId("link-dialog");
    fireEvent.click(within(dialog).getByRole("radio", { name: /address/i }));
    fireEvent.change(within(dialog).getByRole("textbox", { name: /Address/ }), { target: { value: "https://example.com/more" } });
    const check = within(dialog).getByRole("checkbox", { name: "Open in a new tab" });
    expect(check).toHaveProperty("checked", false);
    fireEvent.click(check);
    fireEvent.click(within(dialog).getByRole("button", { name: "Apply" }));
    await waitFor(() => expect(screen.queryByTestId("link-dialog")).toBeNull());
    fireEvent.blur(dom);
    await waitFor(() => expect(patches(fake)).toHaveLength(1));
    const linkAttrs = (n: number) => {
      const body = (patches(fake)[n]!.body as { set: Fields }).set["note"] as { content: { content: { marks: { attrs: Json }[] }[] }[] };
      return body.content[0]!.content[1]!.marks[0]!.attrs;
    };
    expect(linkAttrs(0)).toMatchObject({ kind: "external", href: "https://example.com/more", newTab: true });
    act(() => editor.commands.setTextSelection(5));
    expect(screen.getByTestId("rt-linkbar").textContent).toContain("Opens in a new tab");
    fireEvent.click(within(toolbarOf(/Note/)).getByRole("button", { name: "Link" }));
    dialog = await screen.findByTestId("link-dialog");
    const again = within(dialog).getByRole("checkbox", { name: "Open in a new tab" });
    expect(again).toHaveProperty("checked", true);
    fireEvent.click(again);
    fireEvent.click(within(dialog).getByRole("button", { name: "Apply" }));
    await waitFor(() => expect(screen.queryByTestId("link-dialog")).toBeNull());
    fireEvent.blur(dom);
    await waitFor(() => expect(patches(fake)).toHaveLength(2));
    const attrs = linkAttrs(1) as { [key: string]: Json };
    expect(attrs["newTab"]).toBeUndefined();
  });


  it("reads pasted Markdown into nodes (a directive becomes a component), and reduces it to what a field allows", async () => {
    const fake = host();
    await open(fake);
    const paste = (dom: HTMLElement, value: string) => {
      const data = new DataTransfer();
      data.setData("text/plain", value);
      act(() => {
        dom.dispatchEvent(new ClipboardEvent("paste", { clipboardData: data, bubbles: true, cancelable: true }));
      });
    };
    const markdown = "## Steps\n\n- one\n- **two**\n\n:::quote{text=\"Pasted\"}\n:::";
    const body = editorOf("body");
    // In a new paragraph at the end.
    act(() => {
      body.editor.commands.focus();
      body.editor.commands.insertContentAt(body.editor.state.doc.content.size, { type: "paragraph" });
      body.editor.commands.setTextSelection(body.editor.state.doc.content.size - 1);
    });
    paste(body.dom, markdown);
    const json = body.editor.getJSON().content ?? [];
    expect(json.some((n) => n.type === "heading" && JSON.stringify(n.content).includes('"Steps"'))).toBe(true);
    expect(json.filter((n) => n.type === "bulletList")).toHaveLength(2);
    const pasted = json.filter((n) => n.type === "component").map((n) => n.attrs as { key: string; fields: Json });
    expect(pasted).toHaveLength(2);
    expect(pasted[1]!.fields).toEqual({ text: "Pasted" });
    expect(pasted[1]!.key).not.toBe("q1");

    const note = editorOf("note");
    act(() => {
      note.editor.commands.focus();
      note.editor.commands.setTextSelection(note.editor.state.doc.content.size - 1);
    });
    paste(note.dom, markdown);
    const types = new Set<string>();
    note.editor.state.doc.descendants((n) => {
      types.add(n.type.name);
    });
    expect([...types].sort()).toEqual(["paragraph", "text"]);
    expect(note.editor.state.doc.textContent).toContain("Steps");
    expect(note.editor.state.doc.textContent).toContain("two");
  });

  it("holds a refused write with what the core said, keeping the text as typed", async () => {
    const refusal: Answer = {
      status: 422,
      body: { type: "about:blank", title: "Not valid", status: 422, code: "validation", reason: "fieldInvalid", detail: "A value isn't valid.", errors: [{ pointer: "/set/note", code: "richTextTooLarge", message: "The text has more than 5000 nodes." }] },
    };
    const fake = host({ update: (_call, n) => (n === 1 ? refusal : undefined) });
    await open(fake);
    const { editor, dom } = editorOf("note");
    act(() => {
      editor.commands.focus();
      editor.commands.insertContentAt(editor.state.doc.content.size - 1, " Typed.");
    });
    fireEvent.blur(dom);
    const refused = await screen.findByTestId("field-refused");
    expect(refused.closest("[data-path]")!.getAttribute("data-path")).toBe("note");
    expect(within(refused).getByText("The text has more than 5000 nodes.")).toBeTruthy();
    expect(editor.state.doc.textContent).toBe("A note. Typed.");
    expect(await axeViolations()).toEqual([]);
  });

  it("shows a conflict on the field as rendered text, and Take theirs puts their text in the editor", async () => {
    const conflict: Answer = { status: 409, body: { type: "about:blank", title: "Conflict", status: 409, code: "conflict", reason: "fieldConflict", detail: "A field changed.", errors: [] } };
    const theirs = { ...start(), note: doc(p(text("Their "), text("note", [{ type: "bold" }]), text("."))) };
    const fake = host({ update: (_call, n) => (n === 1 ? conflict : undefined), read: (_locale, n) => (n === 0 ? undefined : entryBody("en", theirs, 9)) });
    await open(fake);
    const { editor, dom } = editorOf("note");
    act(() => {
      editor.commands.focus();
      editor.commands.insertContentAt(editor.state.doc.content.size - 1, " Mine.");
    });
    fireEvent.blur(dom);
    const box = await screen.findByTestId("field-conflict");
    expect(within(box).getByText("A note. Mine.")).toBeTruthy();
    expect(within(box).getByText("note", { selector: "strong" })).toBeTruthy();
    expect(await axeViolations()).toEqual([]);
    fireEvent.click(within(box).getByRole("button", { name: "Take theirs" }));
    await waitFor(() => expect(screen.queryByTestId("field-conflict")).toBeNull());
    await waitFor(() => expect(editor.state.doc.textContent).toBe("Their note."));
    expect(patches(fake)).toHaveLength(1);
  });

  it("shows the other locale's text beside the editor in translation mode, and Copy writes it", async () => {
    const fake = host();
    await open(fake, `/admin/entries/${ID}?locale=nb`, ["nb-NO"]);
    fireEvent.click(screen.getByRole("button", { name: "Oversettelsesmodus" }));
    await waitFor(() => expect(screen.getAllByTestId("translation-aside").length).toBeGreaterThan(0));
    const aside = screen.getAllByTestId("translation-aside").find((a) => a.dataset["path"] === "body")!;
    expect(aside.getAttribute("lang")).toBe("en");
    expect(await within(aside).findByText("Intro")).toBeTruthy();
    expect(aside.querySelector("[contenteditable]")).toBeNull();
    expect(await axeViolations()).toEqual([]);
    fireEvent.click(within(aside).getByRole("button", { name: /Kopier/ }));
    await waitFor(() => expect(patches(fake)).toHaveLength(1));
    expect(patches(fake)[0]!.body).toMatchObject({ locale: "nb", set: { body: BODY } });
    await waitFor(() => expect(editorOf("body").editor.state.doc.textContent).toContain("Intro"));
  });

  it("speaks Norwegian", async () => {
    const fake = host();
    await open(fake, `/admin/entries/${ID}?locale=en`, ["nb-NO"]);
    expect(toolbarOf(/Tekst/)).toBeTruthy();
    expect(within(toolbarOf(/Merknad/)).getByRole("button", { name: "Fet" })).toBeTruthy();
    expect(await axeViolations()).toEqual([]);
  });
});

describe("the / menu", () => {
  /** Puts the caret at the end of the field's last paragraph, on a fresh line, and types `/` and a query there. */
  function typeSlash(editor: Editor, query = "") {
    act(() => {
      editor.commands.insertContentAt(editor.state.doc.content.size, { type: "paragraph" });
      editor.commands.focus("end");
    });
    act(() => {
      editor.commands.insertContent(`/${query}`);
    });
  }

  it("opens at a fresh line on /, offers only what the field allows, filters as you type, and Enter turns the line into it", async () => {
    const fake = host();
    await open(fake);
    const { editor, dom } = editorOf("body");
    typeSlash(editor);
    const listbox = await screen.findByRole("listbox", { name: "Insert into Text" });
    const labels = within(listbox).getAllByRole("option").map((o) => o.querySelector(".slash-label")!.textContent);
    expect(labels).toEqual(["Paragraph", "Heading 2", "Heading 3", "Heading 4", "Bulleted list", "Numbered list", "Quote", "Code block", "Horizontal line", "Table", "Quote"]);
    // The text box keeps focus and names the menu and its active option; the first is active.
    expect(dom.getAttribute("aria-controls")).toBe(listbox.id);
    await waitFor(() => expect(dom.getAttribute("aria-activedescendant")).toBe(within(listbox).getAllByRole("option")[0]!.id));
    expect(within(listbox).getAllByRole("option")[0]!.getAttribute("aria-selected")).toBe("true");
    // Each option says what typing it as Markdown would do.
    expect(within(listbox).getByRole("option", { name: /Heading 2/ }).textContent).toContain("## and a space");
    expect(await axeViolations()).toEqual([]);

    act(() => {
      editor.commands.insertContent("hea");
    });
    await waitFor(() => expect(within(screen.getByRole("listbox")).getAllByRole("option")).toHaveLength(3));
    fireEvent.keyDown(dom, { key: "ArrowDown" });
    await waitFor(() => expect(within(screen.getByRole("listbox")).getAllByRole("option")[1]!.getAttribute("aria-selected")).toBe("true"));
    fireEvent.keyDown(dom, { key: "Enter" });
    await waitFor(() => expect(screen.queryByRole("listbox")).toBeNull());
    const last = editor.state.doc.lastChild!;
    expect(last.type.name).toBe("heading");
    expect(last.attrs["level"]).toBe(3);
    expect(last.textContent).toBe("");
    expect(dom.hasAttribute("aria-activedescendant")).toBe(false);
  });

  it("inserts a component of the field's from the menu, and Escape closes it leaving what was typed", async () => {
    const fake = host();
    await open(fake);
    const { editor, dom } = editorOf("body");
    typeSlash(editor, "quo");
    const listbox = await screen.findByRole("listbox");
    // Quote as a block quote and the Quote component, the component described by its type.
    expect(within(listbox).getAllByRole("option")).toHaveLength(2);
    fireEvent.keyDown(dom, { key: "Escape" });
    await waitFor(() => expect(screen.queryByRole("listbox")).toBeNull());
    expect(editor.state.doc.lastChild!.textContent).toBe("/quo");

    act(() => {
      editor.commands.insertContent(" /quo");
    });
    const again = await screen.findByRole("listbox");
    fireEvent.click(within(again).getAllByRole("option")[1]!);
    await waitFor(() => expect(within(dom).getAllByRole("textbox", { name: "Quotation" })).toHaveLength(2));
    // The slash and the query are gone; what was typed before them stays.
    expect(editor.state.doc.textContent).not.toContain(" /quo");
  });

  it("offers only paragraphs in a field that allows only them, and says so under the field", async () => {
    const fake = host();
    await open(fake);
    const { editor } = editorOf("note");
    typeSlash(editor);
    const listbox = await screen.findByRole("listbox", { name: "Insert into Note" });
    expect(within(listbox).getAllByRole("option").map((o) => o.querySelector(".slash-label")!.textContent)).toEqual(["Paragraph"]);
    const hint = document.querySelector('.rt[data-path="note"] .rt-hint')!;
    expect(hint.textContent).toBe("Type / to insert, or @ to link.");
    const body = document.querySelector('.rt[data-path="body"] .rt-hint')!;
    expect(body.textContent).toMatch(/^Type \/ to insert, or @ to link, # for a heading, - for a list/);
  });

  it("doesn't open in the middle of a word", async () => {
    const fake = host();
    await open(fake);
    const { editor } = editorOf("note");
    act(() => {
      editor.commands.focus("end");
      editor.commands.insertContent("and/or");
    });
    await new Promise((r) => setTimeout(r, 20));
    expect(screen.queryByRole("listbox")).toBeNull();
  });
});

describe("the @ menu", () => {
  const GUIDE = "0195f3b0-0000-7000-8000-000000000b02";
  const UNTITLED = "0195f3b0-0000-7000-8000-000000000b03";
  const BOX = "0195f3b0-0000-7000-8000-000000000b04";
  const TITLE = "Another article";

  function deferred<T>() {
    let resolve!: (value: T) => void;
    const promise = new Promise<T>((r) => {
      resolve = r;
    });
    return { promise, resolve };
  }

  /** Appends a paragraph (with optional text before the @) and puts the caret at its end. */
  function startParagraph(editor: Editor, before = "") {
    act(() => {
      editor.commands.insertContentAt(editor.state.doc.content.size, { type: "paragraph" });
      editor.commands.focus("end");
      if (before.length > 0) editor.commands.insertContent(before);
    });
  }

  function type(editor: Editor, text: string) {
    act(() => {
      editor.commands.insertContent(text);
    });
  }

  const findCalls = (fake: ReturnType<typeof fakeHost>) => fake.calls.filter((c) => c.method === "GET" && pathOf(c) === `${BASE}/entries`);
  const searchCalls = (fake: ReturnType<typeof fakeHost>) => fake.calls.filter((c) => c.method === "GET" && pathOf(c) === `${BASE}/entries/search`);
  const announcer = () => screen.getByTestId("announcer").textContent;

  it("opens at the start of a paragraph or after a space, bracket or quote, and never inside an email address", async () => {
    const fake = host({ find: () => findAnswer(summary(OTHER, "article", TITLE, "/another-article")) });
    await open(fake);
    const { editor, dom } = editorOf("body");

    startParagraph(editor);
    type(editor, "@");
    const listbox = await screen.findByRole("listbox", { name: "Link to an entry in Text" });
    expect(within(listbox).getAllByRole("option").map((o) => o.querySelector(".slash-label")!.textContent)).toEqual([TITLE]);
    expect(within(listbox).getByRole("option", { name: new RegExp(TITLE) }).textContent).toContain("Article · /another-article");
    // The text box keeps focus, names the menu and its active option; the menu lists what the field may link to.
    expect(dom.getAttribute("aria-controls")).toBe(listbox.id);
    await waitFor(() => expect(dom.getAttribute("aria-activedescendant")).toBe(within(listbox).getAllByRole("option")[0]!.id));
    const find = findCalls(fake).at(-1)!;
    expect(Object.fromEntries(url(find).searchParams)).toMatchObject({ type: "article", site: "main", sort: "-updatedAt", limit: "20" });
    expect(url(find).searchParams.has("changeset")).toBe(false);

    // Escape closes the menu and keeps what was typed.
    fireEvent.keyDown(dom, { key: "Escape" });
    await waitFor(() => expect(screen.queryByTestId("slash-menu")).toBeNull());
    expect(editor.state.doc.lastChild!.textContent).toBe("@");
    expect(dom.hasAttribute("aria-controls")).toBe(false);

    for (const before of ["see ", "(", "«", "\""]) {
      startParagraph(editor, `${before}@`);
      await screen.findByRole("listbox", { name: "Link to an entry in Text" });
      fireEvent.keyDown(dom, { key: "Escape" });
      await waitFor(() => expect(screen.queryByTestId("slash-menu")).toBeNull());
      expect(editor.state.doc.lastChild!.textContent).toBe(`${before}@`);
    }

    const calls = findCalls(fake).length + searchCalls(fake).length;
    startParagraph(editor, "name@example.com");
    await new Promise((r) => setTimeout(r, 400));
    expect(screen.queryByTestId("slash-menu")).toBeNull();
    expect(findCalls(fake).length + searchCalls(fake).length).toBe(calls);
  });

  it("searches the linkable types in the field's site and layer, debounces, drops late answers, and shows loading, none found and failure", async () => {
    const first = deferred<Answer>();
    const waiting = new Map<string, ReturnType<typeof deferred<Answer>>>();
    const asked: string[] = [];
    const fake = host({
      find: () => first.promise,
      search: (params) => {
        const q = params.get("q") ?? "";
        asked.push(q);
        const d = deferred<Answer>();
        waiting.set(q, d);
        return d.promise;
      },
    });
    await open(fake);
    const { editor, dom } = editorOf("body");
    startParagraph(editor);
    type(editor, "@");
    // Loading is shown in the menu and announced while the first list is on its way.
    await waitFor(() => expect(within(screen.getByTestId("slash-menu")).getByRole("status").textContent).toBe("Searching entries…"));
    await waitFor(() => expect(announcer()).toBe("Searching entries…"));
    first.resolve(findAnswer(summary(OTHER, "article", TITLE, "/another-article")));
    await screen.findByRole("listbox", { name: "Link to an entry in Text" });
    await waitFor(() => expect(announcer()).toBe("1 suggestion. Use the up and down arrows to choose."));

    // A space in the query works, and the search is sent with the field's types and site, after a pause.
    type(editor, "berg");
    expect(asked).toEqual([]);
    await waitFor(() => expect(asked).toEqual(["berg"]));
    const search = searchCalls(fake).at(-1)!;
    expect(Object.fromEntries(url(search).searchParams)).toEqual({ q: "berg", type: "article", site: "main", limit: "20" });
    expect(within(screen.getByTestId("slash-menu")).getByText("Searching entries…")).toBeTruthy();

    // A late answer for "berg" never replaces the newer answer for "berg guide".
    type(editor, " guide");
    await waitFor(() => expect(asked).toContain("berg guide"));
    waiting.get("berg guide")!.resolve(searchAnswer(summary(OTHER, "article", "Bergen guide", "/journal/bergen")));
    await screen.findByRole("option", { name: /Bergen guide/ });
    waiting.get("berg")!.resolve(searchAnswer(summary(GUIDE, "article", "Old guide", "/journal/old")));
    await new Promise((r) => setTimeout(r, 100));
    expect(screen.getByRole("option", { name: /Bergen guide/ })).toBeTruthy();
    expect(screen.queryByRole("option", { name: /Old guide/ })).toBeNull();

    // Nothing matches: shown and announced; writing on closes the menu and leaves the text plain.
    type(editor, " x");
    await waitFor(() => expect(asked).toContain("berg guide x"));
    waiting.get("berg guide x")!.resolve(searchAnswer());
    await waitFor(() => expect(within(screen.getByTestId("slash-menu")).getByText("No entries match.")).toBeTruthy());
    await waitFor(() => expect(announcer()).toBe("No entries match."));
    type(editor, "y");
    await waitFor(() => expect(screen.queryByTestId("slash-menu")).toBeNull());
    expect(editor.state.doc.lastChild!.textContent).toBe("@berg guide xy");
    expect(asked).not.toContain("berg guide xy");

    // A failed search is shown and announced; Escape closes and keeps the text.
    startParagraph(editor);
    type(editor, "@fail");
    await waitFor(() => expect(asked).toContain("fail"));
    waiting.get("fail")!.resolve({ status: 500, body: { type: "about:blank", title: "Search failed", status: 500, code: "internal", detail: "The search failed." } });
    await waitFor(() => expect(within(screen.getByTestId("slash-menu")).getByRole("alert").textContent).toBe("The search failed."));
    await waitFor(() => expect(announcer()).toBe("The search failed."));
    fireEvent.keyDown(dom, { key: "Escape" });
    await waitFor(() => expect(screen.queryByTestId("slash-menu")).toBeNull());
    expect(editor.state.doc.lastChild!.textContent).toBe("@fail");
  });

  it("tells same-named entries apart by type and address, inserts an ordinary internal link with the title, and one undo restores the typed text", async () => {
    const fake = host({
      search: (params) => {
        const q = params.get("q") ?? "";
        if (q === "same") return searchAnswer(summary(OTHER, "article", "Same title", "/journal/a"), summary(GUIDE, "landingPage", "Same title", "/guide"));
        return searchAnswer(summary(UNTITLED, "article", null, "/journal/untitled"));
      },
    });
    await open(fake);
    const { editor, dom } = editorOf("body");
    startParagraph(editor, "Read ");
    type(editor, "@same");
    const listbox = await screen.findByRole("listbox", { name: "Link to an entry in Text" });
    const options = within(listbox).getAllByRole("option");
    expect(options.map((o) => o.querySelector(".slash-label")!.textContent)).toEqual(["Same title", "Same title"]);
    expect(options[0]!.textContent).toContain("Article · /journal/a");
    expect(options[1]!.textContent).toContain("Landing page · /guide");

    // Choosing with the keyboard replaces only @ and its query, with the entry's title as the link's text.
    fireEvent.keyDown(dom, { key: "ArrowDown" });
    fireEvent.keyDown(dom, { key: "Enter" });
    await waitFor(() => expect(screen.queryByTestId("slash-menu")).toBeNull());
    const last = editor.state.doc.lastChild!;
    expect(last.textContent).toBe("Read Same title");
    expect(last.content.childCount).toBe(2);
    expect(last.content.child(0).text).toBe("Read ");
    expect(last.content.child(0).marks).toEqual([]);
    expect(last.content.child(1).text).toBe("Same title");
    const mark = last.content.child(1).marks.find((m) => m.type.name === "link")!;
    expect(mark.attrs).toMatchObject({ kind: "internal", ref: { id: GUIDE, type: "landingPage", sys: { title: "Same title", url: "/guide" } } });
    // The caret ends after the link.
    expect(editor.state.selection.from).toBe(editor.state.doc.content.size - 1);

    // One undo takes the link back to what was typed.
    act(() => {
      editor.commands.undo();
    });
    expect(editor.state.doc.lastChild!.textContent).toBe("Read @same");
    expect(editor.state.doc.lastChild!.content.childCount).toBe(1);
    act(() => {
      editor.commands.redo();
    });

    // Typing on isn't linked (Enter and a pointer pick the same way).
    type(editor, " and more");
    const after = editor.state.doc.lastChild!;
    expect(after.textContent).toBe("Read Same title and more");
    const trailing = after.content.child(after.content.childCount - 1);
    expect(trailing.text).toBe(" and more");
    expect(trailing.marks).toEqual([]);

    // An entry without a title is shown as Untitled and the link's text is Untitled.
    startParagraph(editor);
    type(editor, "@un");
    const untitled = await screen.findByRole("option", { name: /Untitled/ });
    expect(untitled.textContent).toContain("Article · /journal/untitled");
    fireEvent.click(untitled);
    await waitFor(() => expect(screen.queryByTestId("slash-menu")).toBeNull());
    const linked = editor.state.doc.lastChild!;
    expect(linked.textContent).toBe("Untitled");
    const untitledMark = linked.content.child(0).marks.find((m) => m.type.name === "link")!;
    expect(untitledMark.attrs).toMatchObject({ kind: "internal", ref: { id: UNTITLED, type: "article", sys: { title: null, url: "/journal/untitled" } } });
  });

  it("opens nowhere links aren't allowed: a field without links, code blocks, inline code and read-only fields", async () => {
    const withoutLinks = JSON.parse(JSON.stringify(manifest)) as { types: { key: string; fields: { key: string; allow?: { nodes?: string[]; marks?: string[] } }[] }[] };
    const article = withoutLinks.types.find((t) => t.key === "article")!;
    article.fields.find((f) => f.key === "note")!.allow = { nodes: ["paragraph"], marks: ["bold", "italic"] };
    const noLinksHost = host({ manifest: withoutLinks });
    await open(noLinksHost);
    const note = editorOf("note");
    startParagraph(note.editor);
    type(note.editor, "@");
    await new Promise((r) => setTimeout(r, 400));
    expect(screen.queryByTestId("slash-menu")).toBeNull();
    expect(findCalls(noLinksHost).length + searchCalls(noLinksHost).length).toBe(0);
    expect(document.querySelector('.rt[data-path="note"] .rt-hint')!.textContent).toBe("Type / to insert.");
    cleanup();

    const fake = host();
    await open(fake);
    const { editor } = editorOf("body");
    // In a code block.
    startParagraph(editor);
    act(() => {
      editor.commands.setCodeBlock();
    });
    type(editor, "@");
    await new Promise((r) => setTimeout(r, 400));
    expect(editor.state.doc.lastChild!.type.name).toBe("codeBlock");
    expect(editor.state.doc.lastChild!.textContent).toBe("@");
    expect(screen.queryByTestId("slash-menu")).toBeNull();
    // In inline code.
    startParagraph(editor);
    act(() => {
      editor.commands.insertContent({ type: "text", text: "@", marks: [{ type: "code" }] });
    });
    await new Promise((r) => setTimeout(r, 400));
    expect(editor.state.doc.lastChild!.textContent).toBe("@");
    expect(screen.queryByTestId("slash-menu")).toBeNull();
    cleanup();

    const readOnly = host({ readOnlyFields: ["note"] });
    await open(readOnly);
    const locked = editorOf("note");
    expect(locked.dom.getAttribute("contenteditable")).toBe("false");
    act(() => {
      locked.editor.commands.focus("end");
      locked.editor.commands.insertContent(" @");
    });
    await new Promise((r) => setTimeout(r, 400));
    expect(screen.queryByTestId("slash-menu")).toBeNull();
    expect(findCalls(readOnly).length + searchCalls(readOnly).length).toBe(0);
  });

  it("works in Norwegian", async () => {
    const fake = host();
    await open(fake, `/admin/entries/${ID}?locale=en`, ["nb-NO"]);
    const { editor } = editorOf("body");
    startParagraph(editor);
    type(editor, "@");
    const listbox = await screen.findByRole("listbox", { name: "Lenk til en oppføring i Tekst" });
    expect(within(listbox).getByRole("group", { name: "Oppføringer" })).toBeTruthy();
    expect(document.querySelector('.rt[data-path="body"] .rt-hint')!.textContent).toMatch(/^Skriv \/ for å sette inn, eller @ for å lenke/);
  });

  it("works in rich text inside a component", async () => {
    const withBox = JSON.parse(JSON.stringify(manifest)) as {
      types: { key: string; fields: { key: string; components?: string[] }[] }[];
    };
    withBox.types.push({
      key: "noteBox",
      kind: "component",
      name: "Note box",
      label: "Note box",
      titleField: "title",
      fields: [
        { key: "title", kind: "text", label: "Note title" },
        { key: "text", kind: "richText", label: "Note text", allow: { nodes: ["paragraph"], marks: ["bold", "italic", "link"] } },
      ],
    } as never);
    withBox.types.find((t) => t.key === "article")!.fields.find((f) => f.key === "body")!.components = ["quote", "noteBox"];
    const withBoxValue = doc(
      p(text("Before.")),
      { type: "component", attrs: { key: "b1", componentType: "noteBox", fields: { title: "Box", text: doc(p(text("Inside."))) } } },
      p(text("After.")),
    );
    const fake = host({
      manifest: withBox as unknown as Json,
      read: (locale) => (locale === "en" ? entryBody("en", { ...start(), body: withBoxValue }, 3) : undefined),
      search: () => searchAnswer(summary(OTHER, "article", TITLE, "/another-article")),
    });
    await open(fake, `/admin/entries/${ID}?locale=en`, undefined, 3);
    const inside = editorOf("body[k:b1].text");
    startParagraph(inside.editor);
    type(inside.editor, "@an");
    const listbox = await screen.findByRole("listbox", { name: "Link to an entry in Note text" });
    expect(within(listbox).getByRole("option").textContent).toContain(TITLE);
    fireEvent.keyDown(inside.dom, { key: "Enter" });
    await waitFor(() => expect(screen.queryByTestId("slash-menu")).toBeNull());
    const last = inside.editor.state.doc.lastChild!;
    expect(last.textContent).toBe(TITLE);
    expect(last.content.child(0).marks[0]!.type.name).toBe("link");
  });
});
