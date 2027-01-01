// The rich-text field editor (M13-A) in the entry editor against the fake host: the toolbar offers only what the field
// allows (a roving tabindex, aria-pressed), the field is written whole as a `set` of its path, components are inserted,
// filled, moved and removed with stable keys, links go through the picker (an entry, or an address the
// core would accept), Markdown pastes become nodes, a refusal is held with the text kept, a conflict renders both sides,
// and translation mode shows the other locale's text beside it. The editor holds no rules: the core's answers are shown.
import type { Editor } from "@tiptap/core";
import { TextSelection } from "@tiptap/pm/state";
import { act, cleanup, fireEvent, screen, waitFor, within } from "@testing-library/react";
import { afterEach, describe, expect, it } from "vitest";
import { isSafeHref } from "@aronia-cms/richtext";
import { typedAddress } from "../src/editor/richtext/typedAddress.js";
import { pictureIn } from "../src/editor/richtext/NoPictures.js";
import { withStylesRenamed } from "../src/editor/richtext/convert.js";
import { EXTERNAL_CHANGE } from "../src/editor/richtext/entryLinks.js";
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

const operations = ["access.mine", "changesets.addEntry", "entries.find", "entries.get", "entries.search", "entries.update", "entries.create", "drafts.lease", "schema.get", "sites.list"];

interface Options {
  /** Once it resolves, the live stream says that someone claimed the note. */
  claimed?: Promise<void>;
  update?: (call: Call, n: number) => Answer | Promise<Answer> | undefined;
  read?: (locale: string, n: number) => Json | undefined;
  manifest?: Json;
  readOnlyFields?: string[];
  search?: (params: URLSearchParams, n: number, call: Call) => Answer | Promise<Answer> | undefined;
  find?: (params: URLSearchParams, n: number, call: Call) => Answer | Promise<Answer> | undefined;
  get?: (id: string, params: URLSearchParams, call: Call) => Answer | Promise<Answer> | undefined;
  lease?: (n: number) => Json;
  changeset?: string;
  addEntry?: (call: Call, n: number) => Answer | Promise<Answer> | undefined;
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
  let leases = 0;
  let adds = 0;
  return fakeHost(async (call) => {
    const path = pathOf(call);
    if (path === `${BASE}/access`) {
      const sites = options.readOnlyFields
        ? [{ site: "main", types: [{ type: "article", permissions: ["content.read", "content.write", "content.publish"], publishDirectly: true, publishApproval: null, readOnlyFields: options.readOnlyFields }] }]
        : [{ site: "main", types: [] }];
      return { status: 200, body: accessOf({ operations: options.claimed ? [...operations, "live.stream"] : operations, sites }) };
    }
    if (options.claimed && path === `${BASE}/live`)
      return { status: 200, events: [{ event: "ready", data: { changed: false } }, { wait: options.claimed }, { event: "claim", data: { entry: ID, locale: "en", changeset: null, field: "note" } }, { wait: new Promise(() => undefined) }] };
    if (path === `${BASE}/schema`) return { status: 200, body: { hash: "h", applied: true, appliedHash: "h", manifest: options.manifest ?? manifest } };
    if (options.changeset && path === `${BASE}/changesets/${options.changeset}` && call.method === "GET") {
      return { status: 200, body: { id: options.changeset, title: "Spring", description: null, kind: "named", state: "open", contentHash: "h", version: 1, conflicts: 0, publishAt: null, publishedAt: null, owner: { kind: "user", id: "ola@example.com", client: null, name: "Ola Nordmann" }, entries: [] } };
    }
    if (options.changeset && path === `${BASE}/changesets/${options.changeset}/entries` && call.method === "POST") {
      const answer = await options.addEntry?.(call, adds++);
      if (answer) return answer;
      return { status: 200, body: { id: options.changeset, title: "Spring", description: null, kind: "named", state: "open", contentHash: "h", version: 1, conflicts: 0, publishAt: null, publishedAt: null, owner: { kind: "user", id: "ola@example.com", client: null, name: "Ola Nordmann" }, entries: [] } };
    }
    if (path === `${BASE}/entries/${ID}` && call.method === "GET") {
      const locale = url(call).searchParams.get("locale") ?? "en";
      return { status: 200, body: options.read?.(locale, reads++) ?? entryBody(locale, fields[locale]!, revision) };
    }
    if (path === `${BASE}/entries/${ID}` && call.method === "PATCH") {
      updates++;
      const answer = await options.update?.(call, updates);
      if (answer) return answer;
      const body = call.body as { locale: string; set?: Fields };
      fields[body.locale] = { ...fields[body.locale]!, ...(body.set ?? {}) };
      revision++;
      return { status: 200, body: { entry: entryBody(body.locale, fields[body.locale]!, revision), warnings: [] } };
    }
    if (path === `${BASE}/entries/${ID}/leases`) {
      return { status: 200, body: options.lease?.(leases++) ?? { entry: ID, locale: "en", changeset: null, held: true, lease: null, takenOver: false, renewAfter: 30 } };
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
    const one = new RegExp(`^${BASE}/entries/([^/]+)$`).exec(path);
    if (one && one[1] !== ID && call.method === "GET") {
      const answer = await options.get?.(decodeURIComponent(one[1]!), url(call).searchParams, call);
      if (answer) return answer;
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

function deferred<T>() {
  let resolve!: (value: T) => void;
  const promise = new Promise<T>((r) => {
    resolve = r;
  });
  return { promise, resolve };
}

/** A text's tools, which stand in the strip over the bar while it has the caret. */
function toolbarOf(name: RegExp): HTMLElement {
  const there = screen.queryByRole("toolbar", { name });
  if (there) return there;
  const text = screen.getAllByRole("textbox", { name }).find((el) => el.classList.contains("ProseMirror"))!;
  act(() => text.focus());
  return within(screen.getByTestId("text-tools")).getByRole("toolbar", { name });
}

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
    expect(within(menu).getAllByRole("menuitem").map((m) => m.textContent)).toEqual(["Quote", "Table", "Divider"]);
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
    await waitFor(() => expect(screen.getByText(/moved .* to position/i)).toBeTruthy());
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

  const linkMarks = (fake: ReturnType<typeof host>, n: number) => {
    const body = (patches(fake)[n]!.body as { set: Fields }).set["note"] as { content: { content: { text: string; marks?: { type: string; attrs: { [key: string]: Json } }[] }[] }[] };
    return body.content[0]!.content;
  };
  const pressLink = async () => {
    // The focus the test asked of the editor comes a frame later: before the picker opens, as a person's does.
    await act(() => new Promise<number>((resolve) => requestAnimationFrame(resolve)));
    fireEvent.click(within(toolbarOf(/Note/)).getByRole("button", { name: "Link" }));
    return within(await screen.findByTestId("link-picker"));
  };
  const gone = () => waitFor(() => expect(screen.queryByTestId("link-picker")).toBeNull());
  const marked = (dom: HTMLElement) => [...dom.querySelectorAll(".rt-chosen")].map((el) => el.textContent).join("");
  const withNote = (note: Json) => host({ read: (locale) => (locale === "en" ? entryBody("en", { ...start(), note }, 3) : undefined) });
  const toOther = (more: { [key: string]: Json } = {}) => ({ type: "link", attrs: { kind: "internal", ref: { id: OTHER, type: "article", sys: { title: "Another article", url: null } }, ...more } });

  it("links the chosen words to a page picked in the link picker, and marks them meanwhile", async () => {
    const fake = host();
    await open(fake);
    const { editor, dom } = editorOf("note");
    act(() => {
      editor.commands.focus();
      editor.commands.setTextSelection({ from: 3, to: 7 });
    });
    const picker = await pressLink();
    expect(picker.getByRole("heading").textContent).toBe("Link “note”");
    expect(marked(dom)).toBe("note");
    // That the box has the focus is the browser's to show (`stageFlow`): in happy-dom react-aria doesn't see it there.
    expect(picker.getByRole("button", { name: /Create new/ })).toBeTruthy();
    const choice = await picker.findByRole("option", { name: /Another article/ });
    // It searches the entry's site, as the @ menu does.
    const find = fake.calls.filter((c) => pathOf(c) === `${BASE}/entries`).at(-1)!;
    expect(new URL(find.path, "https://cms.example.com").searchParams.get("site")).toBe("main");
    expect(await axeViolations()).toEqual([]);
    // Enter with nothing typed and nothing chosen links nothing.
    fireEvent.submit(picker.getByRole("combobox"));
    expect(screen.queryByTestId("link-picker")).not.toBeNull();
    fireEvent.click(choice);
    await gone();
    expect(marked(dom)).toBe("");
    expect(within(toolbarOf(/Note/)).getByRole("button", { name: "Link" }).getAttribute("aria-pressed")).toBe("true");
    // The words stay chosen.
    expect([editor.state.selection.from, editor.state.selection.to]).toEqual([3, 7]);
    fireEvent.blur(dom);
    await waitFor(() => expect(patches(fake)).toHaveLength(1));
    expect((patches(fake)[0]!.body as { set: Fields }).set["note"]).toEqual(doc(p(text("A "), text("note", [toOther()]), text("."))));
  });

  it("links to an address first, at once, and lists the pages after it", async () => {
    const fake = host({ search: () => searchAnswer(summary(OTHER, "article", "Your first night in a hammock", "/hammock")) });
    await open(fake);
    const { editor } = editorOf("note");
    const choose = () =>
      act(() => {
        editor.commands.focus();
        editor.commands.setTextSelection({ from: 3, to: 7 });
      });
    choose();
    let picker = await pressLink();
    fireEvent.change(picker.getByRole("combobox"), { target: { value: "example.com" } });
    await picker.findByRole("option", { name: /hammock/ });
    const listed = picker.getAllByRole("option");
    expect(listed.map((o) => o.textContent)).toEqual(["Link to https://example.com", expect.stringContaining("hammock")]);
    expect(listed[0]!.getAttribute("aria-selected")).toBe("true");
    expect(picker.getByRole("combobox").getAttribute("aria-activedescendant")).toBe(listed[0]!.id);
    fireEvent.submit(picker.getByRole("combobox"));
    await gone();
    expect(JSON.stringify(editor.getJSON())).toContain('"href":"https://example.com"');
    // Enter before the search has answered.
    choose();
    picker = await pressLink();
    fireEvent.change(picker.getByRole("combobox"), { target: { value: "example.org" } });
    fireEvent.submit(picker.getByRole("combobox"));
    await gone();
    expect(JSON.stringify(editor.getJSON())).toContain('"href":"https://example.org"');
  });

  it("links to a page with a dot in its title", async () => {
    const fake = host({ search: () => searchAnswer(summary(OTHER, "article", "Node.js", "/node")), get: () => ({ status: 200, body: { id: OTHER, type: "article", locale: "en", sys: { title: "Node.js", url: "/node" }, fields: {} } }) });
    await open(fake);
    const { editor } = editorOf("note");
    act(() => {
      editor.commands.focus();
      editor.commands.setTextSelection({ from: 3, to: 7 });
    });
    const picker = await pressLink();
    fireEvent.change(picker.getByRole("combobox"), { target: { value: "Node.js" } });
    fireEvent.submit(picker.getByRole("combobox"));
    await gone();
    const link = editor.getJSON().content![0]!.content!.flatMap((n) => n.marks ?? []).find((m) => m.type === "link");
    expect(link?.attrs).toMatchObject({ kind: "internal", ref: { id: OTHER } });
  });

  it("waits for the answer to a title with a dot, also after one that found nothing", async () => {
    let answer = () => {};
    const asked = new Promise<void>((resolve) => (answer = resolve));
    const fake = host({
      search: (q) => (q.get("q") === "Node.js" ? asked.then(() => searchAnswer(summary(OTHER, "article", "Node.js", "/node"))) : searchAnswer()),
      get: () => ({ status: 200, body: { id: OTHER, type: "article", locale: "en", sys: { title: "Node.js", url: "/node" }, fields: {} } }),
    });
    await open(fake);
    const { editor } = editorOf("note");
    act(() => {
      editor.commands.focus();
      editor.commands.setTextSelection({ from: 3, to: 7 });
    });
    const picker = await pressLink();
    fireEvent.change(picker.getByRole("combobox"), { target: { value: "Node.j" } });
    await waitFor(() => expect(picker.getByRole("status").textContent).toBe("No matching entries."));
    fireEvent.change(picker.getByRole("combobox"), { target: { value: "Node.js" } });
    fireEvent.submit(picker.getByRole("combobox"));
    answer();
    await gone();
    const link = editor.getJSON().content![0]!.content!.flatMap((n) => n.marks ?? []).find((m) => m.type === "link");
    expect(link?.attrs).toMatchObject({ kind: "internal", ref: { id: OTHER } });
  });

  it("keeps what the arrows chose when an answer that comes late puts another in its place", async () => {
    let answer = () => {};
    const rain = summary("0197a3f0-0000-7000-8000-0000000000c1", "article", "Rain", "/rain");
    const jacket = summary(OTHER, "article", "Rain jacket", "/jacket");
    const care = summary("0197a3f0-0000-7000-8000-0000000000c3", "article", "Rain jacket care", "/care");
    let late: Json[] = [];
    const fake = host({
      search: (q) => (q.get("q") === "rain" ? searchAnswer(rain, jacket) : new Promise<void>((resolve) => (answer = resolve)).then(() => searchAnswer(...late))),
      get: () => ({ status: 200, body: { id: OTHER, type: "article", locale: "en", sys: { title: "Rain jacket", url: "/jacket" }, fields: {} } }),
    });
    await open(fake);
    const { editor } = editorOf("note");
    const chooseSecond = async (typed: string) => {
      act(() => {
        editor.commands.focus();
        editor.commands.setTextSelection({ from: 3, to: 7 });
      });
      const picker = await pressLink();
      const box = picker.getByRole("combobox");
      fireEvent.change(box, { target: { value: "rain" } });
      await picker.findByRole("option", { name: /\/jacket/ });
      fireEvent.change(box, { target: { value: typed } });
      fireEvent.keyDown(box, { key: "ArrowDown" });
      const chosen = () => picker.getAllByRole("option").filter((o) => o.getAttribute("aria-selected") === "true").map((o) => o.textContent);
      expect(chosen()).toEqual([expect.stringContaining("/jacket")]);
      await act(() => new Promise((r) => setTimeout(r, 300)));
      answer();
      await picker.findByRole("option", { name: /care/ });
      return { box, chosen };
    };
    // It isn't in the answer: nothing is chosen then, and Enter takes no other.
    late = [rain, care];
    let { box, chosen } = await chooseSecond("rain c");
    expect(chosen()).toEqual([]);
    fireEvent.submit(box);
    expect(screen.queryByTestId("link-picker")).not.toBeNull();
    fireEvent.keyDown(box, { key: "Escape" });
    await gone();
    // It has another place in it.
    late = [jacket, care];
    ({ box, chosen } = await chooseSecond("rain j"));
    expect(chosen()).toEqual([expect.stringContaining("/jacket")]);
    fireEvent.submit(box);
    await gone();
    const link = editor.getJSON().content![0]!.content!.flatMap((n) => n.marks ?? []).find((m) => m.type === "link");
    expect(link?.attrs).toMatchObject({ kind: "internal", ref: { id: OTHER } });
  });

  it("puts the page's title in where no words are chosen, or a text of one's own, and typing on isn't linked", async () => {
    const fake = host();
    await open(fake);
    const { editor } = editorOf("note");
    act(() => {
      editor.commands.focus();
      editor.commands.setTextSelection(3);
    });
    let picker = await pressLink();
    expect(picker.getByText(/No text selected/)).toBeTruthy();
    fireEvent.click(await picker.findByRole("option", { name: /Another article/ }));
    await gone();
    expect(editor.getText()).toBe("A Another articlenote.");
    act(() => void editor.commands.insertContent("!"));
    const run = (value: string) => editor.getJSON().content![0]!.content!.find((n) => (n as { text?: string }).text?.includes(value));
    expect(run("!note.")?.marks ?? []).toEqual([]);
    picker = await pressLink();
    fireEvent.change(picker.getByRole("textbox", { name: "Text", hidden: true }), { target: { value: "our site" } });
    fireEvent.change(picker.getByRole("combobox"), { target: { value: "www.example.com" } });
    fireEvent.submit(picker.getByRole("combobox"));
    await gone();
    expect(run("our site")?.marks).toMatchObject([{ type: "link", attrs: { kind: "external", href: "https://www.example.com" } }]);
  });

  it("gives the caret back however it is closed, and changes nothing", async () => {
    const fake = host();
    await open(fake);
    const { editor, dom } = editorOf("note");
    for (const close of [(picker: ReturnType<typeof within>) => fireEvent.keyDown(picker.getByRole("combobox"), { key: "Escape" }), (picker: ReturnType<typeof within>) => fireEvent.click(picker.getByRole("button", { name: "Close" }))]) {
      act(() => {
        editor.commands.focus();
        editor.commands.setTextSelection({ from: 3, to: 7 });
      });
      close(await pressLink());
      await gone();
      await waitFor(() => expect(document.activeElement).toBe(dom));
      expect([editor.state.selection.from, editor.state.selection.to]).toEqual([3, 7]);
      expect(marked(dom)).toBe("");
    }
    fireEvent.blur(dom);
    expect(patches(fake)).toHaveLength(0);
  });

  it("says where a link leads, sets and clears its anchor, and keeps a query it doesn't show as a field", async () => {
    const fake = withNote(doc(p(text("A "), text("no", [toOther({ query: "tab=news" })]), text("te", [toOther({ query: "tab=news" }), { type: "bold" }]), text("."))));
    await open(fake);
    const { editor, dom } = editorOf("note");
    act(() => {
      editor.commands.focus();
      editor.commands.setTextSelection(4);
    });
    let picker = await pressLink();
    expect(picker.getByRole("heading").textContent).toBe("“note” links to Another article?tab=news");
    // The whole link, whatever other marks its words have.
    expect(marked(dom)).toBe("note");
    expect(picker.queryByRole("textbox", { name: /query/i, hidden: true })).toBeNull();
    fireEvent.change(picker.getByRole("textbox", { name: /Anchor/, hidden: true }), { target: { value: "section" } });
    fireEvent.click(picker.getByRole("button", { name: "Save options", hidden: true }));
    await gone();
    fireEvent.blur(dom);
    await waitFor(() => expect(patches(fake)).toHaveLength(1));
    for (const run of linkMarks(fake, 0).slice(1, 3)) expect(run.marks![0]!.attrs).toMatchObject({ kind: "internal", anchor: "section", query: "tab=news" });
    // Opening it again shows the anchor; clearing it leaves the query alone.
    act(() => void editor.commands.setTextSelection(4));
    picker = await pressLink();
    const again = picker.getByRole("textbox", { name: /Anchor/ });
    expect(again).toHaveProperty("value", "section");
    fireEvent.change(again, { target: { value: "" } });
    fireEvent.submit(again);
    await gone();
    fireEvent.blur(dom);
    await waitFor(() => expect(patches(fake)).toHaveLength(2));
    const attrs = linkMarks(fake, 1)[1]!.marks![0]!.attrs;
    expect(attrs["query"]).toBe("tab=news");
    expect(attrs).not.toHaveProperty("anchor");
  });

  it("refuses an address the core wouldn't accept, takes one it would, and removes the link with its words kept", async () => {
    const fake = host();
    await open(fake);
    const { editor } = editorOf("note");
    act(() => {
      editor.commands.focus();
      editor.commands.setTextSelection({ from: 3, to: 7 });
    });
    let picker = await pressLink();
    const box = picker.getByRole("combobox");
    fireEvent.change(box, { target: { value: "javascript:alert(1)" } });
    expect(picker.getByRole("alert").textContent).toBeTruthy();
    expect(box.getAttribute("aria-invalid")).toBe("true");
    expect(picker.queryAllByRole("option")).toEqual([]);
    fireEvent.submit(box);
    expect(screen.queryByTestId("link-picker")).not.toBeNull();
    fireEvent.change(box, { target: { value: "https://example.com/more" } });
    expect(picker.getAllByRole("option").map((o) => o.textContent)).toEqual(["Link to https://example.com/more"]);
    fireEvent.submit(box);
    await gone();
    act(() => void editor.commands.setTextSelection(5));
    picker = await pressLink();
    expect(picker.getByRole("heading").textContent).toBe("“note” links to https://example.com/more");
    // Its address is in the box, to correct.
    expect(picker.getByRole("combobox")).toHaveProperty("value", "https://example.com/more");
    fireEvent.click(picker.getByRole("button", { name: /Remove link/ }));
    await gone();
    expect(editor.getText()).toBe("A note.");
    expect(editor.getJSON().content?.[0]?.content?.some((n) => (n.marks ?? []).length > 0) ?? false).toBe(false);
  });

  it("sets and clears the new-tab choice in the link picker", async () => {
    const fake = host();
    await open(fake);
    const { editor, dom } = editorOf("note");
    act(() => {
      editor.commands.focus();
      editor.commands.setTextSelection({ from: 3, to: 7 });
    });
    let picker = await pressLink();
    const check = picker.getByRole("checkbox", { name: "Open in new tab", hidden: true });
    expect(check).toHaveProperty("checked", false);
    fireEvent.click(check);
    fireEvent.change(picker.getByRole("combobox"), { target: { value: "https://example.com/more" } });
    fireEvent.submit(picker.getByRole("combobox"));
    await gone();
    fireEvent.blur(dom);
    await waitFor(() => expect(patches(fake)).toHaveLength(1));
    expect(linkMarks(fake, 0)[1]!.marks![0]!.attrs).toMatchObject({ kind: "external", href: "https://example.com/more", newTab: true });
    act(() => void editor.commands.setTextSelection(5));
    picker = await pressLink();
    const again = picker.getByRole("checkbox", { name: "Open in new tab" });
    expect(again).toHaveProperty("checked", true);
    fireEvent.click(again);
    fireEvent.click(picker.getByRole("button", { name: "Save options" }));
    await gone();
    fireEvent.blur(dom);
    await waitFor(() => expect(patches(fake)).toHaveLength(2));
    expect(linkMarks(fake, 1)[1]!.marks![0]!.attrs["newTab"]).toBeUndefined();
  });

  it("links nothing, and says so, when an outside change takes the chosen words away meanwhile", async () => {
    const fake = host();
    await open(fake);
    const { editor } = editorOf("note");
    act(() => {
      editor.commands.focus();
      editor.commands.setTextSelection({ from: 3, to: 7 });
    });
    const picker = await pressLink();
    const choice = await picker.findByRole("option", { name: /Another article/ });
    act(() => editor.view.dispatch(editor.state.tr.replaceWith(0, editor.state.doc.content.size, editor.schema.nodes["paragraph"]!.create(null, editor.schema.text("Theirs."))).setMeta(EXTERNAL_CHANGE, true)));
    fireEvent.click(choice);
    expect(picker.getByRole("alert").textContent).toMatch(/link wasn't added/);
    fireEvent.click(picker.getByRole("button", { name: "Close" }));
    await gone();
    expect(editor.getText()).toBe("Theirs.");
    expect(editor.getJSON().content?.[0]?.content?.some((n) => (n.marks ?? []).length > 0) ?? false).toBe(false);
  });

  /** Another person's change to the text, which comes with the answer to a save of the heading, once `arrive` is called. */
  const others = (after: Json, before: Json = doc(p(text("A note.")))) => {
    let note = before;
    const saved = deferred<void>();
    const fake = host({
      read: (locale) => (locale === "en" ? entryBody("en", { ...start(), note }, 3) : undefined),
      update: async (call) => {
        const set = (call.body as { set?: Fields }).set ?? {};
        if (set["note"] === undefined) await saved.promise;
        note = set["note"] ?? after;
        return { status: 200, body: { entry: entryBody("en", { ...start(), ...set, note }, 9), warnings: [] } };
      },
    });
    const typeHeading = () => fireEvent.change(screen.getByRole("textbox", { name: /Heading/ }), { target: { value: "Hello there" } });
    return { fake, typeHeading, arrive: () => act(async () => saved.resolve()) };
  };

  it("keeps its words, and the caret's place, through a change by someone else while it is open", async () => {
    for (const [selection, linked] of [[{ from: 3, to: 7 }, "note"], [3, "Another article"]] as const) {
      const { fake, typeHeading, arrive } = others(doc(p(text("Before it.")), p(text("A note."))));
      await open(fake);
      const { editor, dom } = editorOf("note");
      typeHeading();
      act(() => {
        editor.commands.focus();
        editor.commands.setTextSelection(selection);
      });
      const picker = await pressLink();
      const choice = await picker.findByRole("option", { name: /Another article/ });
      await arrive();
      await waitFor(() => expect(editor.state.doc.childCount).toBe(2), { timeout: 4000 });
      expect(dom.querySelectorAll(".rt-chosen")).toHaveLength(1);
      expect(dom.children[1]!.querySelector(".rt-chosen")?.textContent).toBe(typeof selection === "number" ? "" : "note");
      expect(picker.queryByRole("alert")).toBeNull();
      fireEvent.click(choice);
      await gone();
      expect(editor.state.doc.child(1).textContent).toBe(typeof selection === "number" ? "A Another articlenote." : "A note.");
      const runs = editor.getJSON().content![1]!.content as { text: string; marks?: { type: string }[] }[];
      expect(runs.filter((r) => r.marks?.some((m) => m.type === "link")).map((r) => r.text)).toEqual([linked]);
      cleanup();
    }
  });

  it.each([["words", { from: 3, to: 7 }], ["the caret's place", 5]] as const)("says in the picker that %s went, and links nothing, when someone else changed the text", async (_what, selection) => {
    const { fake, typeHeading, arrive } = others(doc(p(text("Theirs."))));
    await open(fake);
    const { editor, dom } = editorOf("note");
    typeHeading();
    act(() => {
      editor.commands.focus();
      editor.commands.setTextSelection(selection);
    });
    const picker = await pressLink();
    await picker.findByRole("option", { name: /Another article/ });
    await arrive();
    expect((await picker.findByRole("alert", {}, { timeout: 4000 })).textContent).toMatch(/Someone else edited this text/);
    expect(picker.queryByRole("combobox")).toBeNull();
    expect(picker.queryAllByRole("option")).toEqual([]);
    expect(marked(dom)).toBe("");
    expect(await axeViolations()).toEqual([]);
    fireEvent.click(picker.getByRole("button", { name: "Close" }));
    await gone();
    expect(editor.getJSON().content).toEqual([p(text("Theirs."))]);
  });

  const leads = (href: string): Json => ({ type: "link", attrs: { kind: "external", href } });
  const linkedTo = (...marks: Json[]) => doc(p(text("A "), marks.length > 0 ? text("note", marks) : text("note"), text(".")));
  it.each([
    ["changed the address", linkedTo(leads("https://a.example")), 5, linkedTo(leads("https://b.example"))],
    ["removed the link", linkedTo(leads("https://a.example")), 5, doc(p(text("A note.")))],
    ["linked the chosen words", doc(p(text("A note."))), { from: 3, to: 7 }, linkedTo(leads("https://b.example"))],
    ["linked one of them", doc(p(text("A note."))), { from: 1, to: 7 }, linkedTo(leads("https://b.example"))],
  ] as const)("takes the words for changed when someone else %s, and keeps their change", async (_what, before, selection, after) => {
    const { fake, typeHeading, arrive } = others(after, before);
    await open(fake);
    const { editor } = editorOf("note");
    typeHeading();
    act(() => {
      editor.commands.focus();
      editor.commands.setTextSelection(selection);
    });
    const picker = await pressLink();
    await arrive();
    expect((await picker.findByRole("alert", {}, { timeout: 4000 })).textContent).toMatch(/Someone else edited this text/);
    expect(picker.queryByRole("button", { name: "Save options", hidden: true })).toBeNull();
    fireEvent.click(picker.getByRole("button", { name: "Close" }));
    await gone();
    const link = JSON.stringify(editor.getJSON()).match(/https:[^"]*/g);
    expect(link).toEqual(JSON.stringify(after).match(/https:[^"]*/g));
  });

  it("keeps the words when only the title of the page they lead to is read again", async () => {
    await open(withNote(linkedTo(toOther())));
    const { editor } = editorOf("note");
    act(() => {
      editor.commands.focus();
      editor.commands.setTextSelection(5);
    });
    const picker = await pressLink();
    act(() => {
      const mark = editor.state.doc.nodeAt(3)!.marks[0]!;
      const title = mark.type.create({ ...mark.attrs, ref: { ...(mark.attrs["ref"] as object), sys: { title: "A new title", url: null } } });
      editor.view.dispatch(editor.state.tr.addMark(3, 7, title).setMeta(EXTERNAL_CHANGE, true));
    });
    expect(JSON.stringify(editor.getJSON())).toContain("A new title");
    expect(picker.queryByRole("alert")).toBeNull();
  });

  it("links nothing when the words go while the chosen page is being read, and says so in the picker", async () => {
    const read = deferred<Answer>();
    const fake = host({ get: () => read.promise });
    await open(fake);
    const { editor } = editorOf("note");
    act(() => {
      editor.commands.focus();
      editor.commands.setTextSelection({ from: 3, to: 7 });
    });
    const picker = await pressLink();
    fireEvent.click(await picker.findByRole("option", { name: /Another article/ }));
    act(() => editor.view.dispatch(editor.state.tr.delete(3, 7).setMeta(EXTERNAL_CHANGE, true)));
    await act(async () => {
      read.resolve({ status: 200, body: { id: OTHER, type: "article", locale: "en", sys: { title: "Another article", url: null }, fields: {} } });
      await new Promise((r) => setTimeout(r, 50));
    });
    expect(picker.getByRole("alert")).toBeTruthy();
    expect(editor.getText()).toBe("A .");
  });

  it("changes only what differs for a value from outside, keeps the caret at its words, and leaves nothing to undo it with", async () => {
    const { fake, typeHeading, arrive } = others(doc(p(text("Before it.")), p(text("A note. Mine."))));
    await open(fake);
    const { editor } = editorOf("note");
    act(() => {
      editor.commands.focus();
      editor.commands.insertContentAt(8, " Mine.");
      editor.commands.setTextSelection(3);
    });
    fireEvent.blur(editor.view.dom);
    await waitFor(() => expect(patches(fake)).toHaveLength(1));
    await act(() => new Promise((r) => setTimeout(r, 50)));
    const steps: number[] = [];
    editor.on("transaction", ({ transaction }) => {
      if (transaction.getMeta(EXTERNAL_CHANGE)) steps.push(transaction.steps.length);
    });
    typeHeading();
    await arrive();
    await waitFor(() => expect(editor.state.doc.childCount).toBe(2), { timeout: 4000 });
    expect(steps).toEqual([1]);
    expect(editor.state.selection.$from.parent.textContent).toBe("A note. Mine.");
    expect(editor.state.selection.$from.parentOffset).toBe(2);
    // As before: what was typed before the change isn't undone after it, or an undo could take their words too.
    act(() => void editor.commands.undo());
    expect(editor.state.doc.childCount).toBe(2);
    expect(editor.state.doc.child(1).textContent).toBe("A note. Mine.");
    // What is typed after it is.
    act(() => void editor.commands.insertContent("own "));
    act(() => void editor.commands.undo());
    expect(editor.state.doc.child(1).textContent).toBe("A note. Mine.");
  });

  it("closes when the field turns read-only, and a pick after that writes nothing", async () => {
    let occupied = false;
    const other = { actor: { kind: "user", id: "kari@example.com", client: null }, name: "Kari", locale: "en", layer: null, field: "note", since: "2026-12-01T10:00:00Z", expiresAt: "2099-12-01T10:00:00Z" };
    let claims: () => void = () => undefined;
    const fake = host({
      claimed: new Promise((resolve) => (claims = resolve)),
      read: (locale) => {
        const body = entryBody(locale, locale === "en" ? start() : startNb(), 3) as { [key: string]: Json };
        return { ...body, sys: { ...(body["sys"] as { [key: string]: Json }), leases: occupied ? [other] : [] } };
      },
    });
    await open(fake);
    const { editor, dom } = editorOf("note");
    act(() => {
      editor.commands.focus();
      editor.commands.setTextSelection({ from: 3, to: 7 });
    });
    const choice = await (await pressLink()).findByRole("option", { name: /Another article/ });
    occupied = true;
    claims();
    await waitFor(() => expect(screen.queryByTestId("link-picker")).toBeNull(), { timeout: 3000 });
    expect(dom.getAttribute("contenteditable")).toBe("false");
    fireEvent.click(choice);
    await new Promise((r) => setTimeout(r, 100));
    expect(editor.getJSON().content).toEqual([p(text("A note."))]);
    cleanup();

    const locked = host();
    await open(locked);
    const second = editorOf("note").editor;
    act(() => {
      second.commands.focus();
      second.commands.setTextSelection({ from: 3, to: 7 });
    });
    const last = await (await pressLink()).findByRole("option", { name: /Another article/ });
    act(() => void second.setEditable(false));
    fireEvent.click(last);
    await new Promise((r) => setTimeout(r, 100));
    expect(second.getJSON().content).toEqual([p(text("A note."))]);
  });

  it("takes an Enter pressed while it searches: the first page found, unless the text has changed since", async () => {
    const reads: ReturnType<typeof deferred<Answer>>[] = [];
    const fake = host({
      search: () => {
        const next = deferred<Answer>();
        reads.push(next);
        return next.promise;
      },
    });
    await open(fake);
    const { editor } = editorOf("note");
    act(() => {
      editor.commands.focus();
      editor.commands.setTextSelection({ from: 3, to: 7 });
    });
    const picker = await pressLink();
    const box = picker.getByRole("combobox");
    fireEvent.change(box, { target: { value: "opening" } });
    fireEvent.submit(box);
    fireEvent.change(box, { target: { value: "another" } });
    await waitFor(() => expect(reads).toHaveLength(1));
    await act(async () => {
      reads[0]!.resolve(searchAnswer(summary(OTHER, "article", "Another article", null)));
      await new Promise((r) => setTimeout(r, 50));
    });
    expect(screen.queryByTestId("link-picker")).not.toBeNull();
    expect(JSON.stringify(editor.getJSON())).not.toContain('"link"');
    fireEvent.change(box, { target: { value: "another one" } });
    fireEvent.submit(box);
    await waitFor(() => expect(reads).toHaveLength(2));
    expect(screen.queryByTestId("link-picker")).not.toBeNull();
    await act(async () => reads[1]!.resolve(searchAnswer(summary(OTHER, "article", "Another article", null))));
    await gone();
    expect(JSON.stringify(editor.getJSON())).toContain(OTHER);
  });

  it("takes a chosen space for no words: the title goes in after it, and the space isn't linked", async () => {
    await open(host());
    const { editor } = editorOf("note");
    act(() => {
      editor.commands.focus();
      editor.commands.setTextSelection({ from: 2, to: 3 });
    });
    const picker = await pressLink();
    expect(picker.getByText(/No text selected/)).toBeTruthy();
    fireEvent.click(await picker.findByRole("option", { name: /Another article/ }));
    await gone();
    expect(editor.getText()).toBe("A Another articlenote.");
    const runs = editor.getJSON().content![0]!.content as { text: string; marks?: Json[] }[];
    expect(runs.filter((r) => r.marks).map((r) => r.text)).toEqual(["Another article"]);
  });

  it("knows a link chosen with the space after it: where it leads, and Remove link", async () => {
    await open(withNote(doc(p(text("A "), text("note", [toOther()]), text(" here.")))));
    const { editor, dom } = editorOf("note");
    act(() => {
      editor.commands.focus();
      editor.commands.setTextSelection({ from: 3, to: 8 });
    });
    const picker = await pressLink();
    expect(picker.getByRole("heading").textContent).toBe("“note” links to Another article");
    expect(marked(dom)).toBe("note");
    fireEvent.click(picker.getByRole("button", { name: /Remove link/ }));
    await gone();
    expect(JSON.stringify(editor.getJSON())).not.toContain('"link"');
    expect(editor.getText()).toBe("A note here.");
  });

  it("renames a pasted tag's style, and nothing inside an attribute's value or the text", () => {
    expect(withStylesRenamed('<a href="https://x.example/?a=1 style=2" style="color:red">a style=3</a>')).toBe('<a href="https://x.example/?a=1 style=2" data-rt-style="color:red">a style=3</a>');
    expect(withStylesRenamed(`<p title='a > b style=1' STYLE = 'x'>x</p><b\nstyle=y>`)).toBe(`<p title='a > b style=1' data-rt-style = 'x'>x</p><b\ndata-rt-style=y>`);
    // The worst input for each part of it.
    for (const worst of ["<a ", '<a "', '="', "= ", " style", "<a href='"]) withStylesRenamed(worst.repeat(100_000));
  });

  describe("a picture pasted or dropped", () => {
    const picture = () => new File(["x"], "bed.png", { type: "image/png" });
    const holding = (html = "", plain = "", file = true) => {
      const data = new DataTransfer();
      if (html) data.setData("text/html", html);
      if (plain) data.setData("text/plain", plain);
      if (file) data.items.add(picture());
      return data;
    };
    const types = manifest["types"] as { [key: string]: Json }[];
    const withPictures = (hero: boolean, figure: boolean): Json => ({
      ...(manifest as object),
      types: [
        { ...types[0]!, fields: [...(types[0]!["fields"] as { [key: string]: Json }[]).map((f) => (f["key"] === "body" && figure ? { ...f, components: ["quote", "figure"] } : f)), ...(hero ? [{ key: "hero", kind: "asset", label: "Lead image", targets: ["image"], nullable: true }] : [])] },
        types[1]!,
        { key: "image", kind: "asset", name: "Image", label: "Image", assetKind: "image", titleField: "alt", fields: [{ key: "alt", kind: "text", label: "Alt" }] },
        { key: "figure", kind: "component", name: "Figure", label: "Figure", fields: [{ key: "image", kind: "asset", label: "Picture", targets: ["image"] }] },
      ] as Json,
    });

    it("is told from text that office programs copy with a picture of itself", () => {
      expect(pictureIn(holding())).toBe("only");
      expect(pictureIn(holding('<meta charset="utf-8"><img src="https://x.example/a.png">'))).toBe("only");
      expect(pictureIn(holding("<p>Words</p>", "Words"))).toBeNull();
      expect(pictureIn(holding('<p>Words <img src="a.png"></p>', "Words", false))).toBe("text");
      expect(pictureIn(holding('<div data-pm-slice="0 0 []"><img src="a.png">Words</div>', "Words", false))).toBeNull();
      expect(pictureIn(holding('<p><svg viewBox="0 0 24 24"><path d="M0 0"/></svg> Words</p>', "Words", false))).toBeNull();
      expect(pictureIn(holding('<p><svg width="400" height="300"><path d="M0 0"/></svg> Words</p>', "Words", false))).toBe("text");
      expect(pictureIn(null)).toBeNull();
    });

    it("says that the text takes none, and goes to the entry's picture field", async () => {
      const fake = host({ manifest: withPictures(true, false) });
      await open(fake);
      const body = editorOf("body");
      const before = JSON.stringify(body.editor.getJSON());
      act(() => void body.dom.dispatchEvent(new ClipboardEvent("paste", { clipboardData: holding(), bubbles: true, cancelable: true })));
      const said = await screen.findByTestId("rt-no-pictures");
      expect(said.textContent).toContain("Images aren't allowed in this text field. Add images in the “Lead image” field.");
      expect(JSON.stringify(body.editor.getJSON())).toBe(before);
      expect(await axeViolations()).toEqual([]);
      fireEvent.click(within(said).getByRole("button", { name: "Go to Lead image" }));
      await waitFor(() => expect(document.activeElement?.closest('[data-path="hero"]')).toBeTruthy());
      expect(screen.queryByTestId("rt-no-pictures")).toBeNull();
    });

    it("points to the entry's picture field from Insert too", async () => {
      await open(host({ manifest: withPictures(true, false) }));
      act(() => editorOf("body").editor.commands.focus());
      // A text with nothing else to insert gets no Insert for it.
      expect(within(toolbarOf(/Note/)).queryByRole("button", { name: /^Insert/ })).toBeNull();
      const menu = async () => {
        fireEvent.click(within(toolbarOf(/Text/)).getByRole("button", { name: /^Insert/ }));
        return screen.findByRole("menu", { name: /Insert/ });
      };
      const item = within(await menu()).getByRole("menuitem", { name: /^Image/ });
      expect(item.textContent).toContain("Goes in “Lead image”");
      fireEvent.click(item);
      await waitFor(() => expect(document.activeElement?.closest('[data-path="hero"]')).toBeTruthy());
      cleanup();
      await open(host({ manifest: withPictures(false, true) }));
      act(() => editorOf("body").editor.commands.focus());
      expect(within(await menu()).queryByRole("menuitem", { name: /^Image/ })).toBeNull();
    });

    it("offers a component with a picture, and doesn't let a dropped file open in the browser", async () => {
      await open(host({ manifest: withPictures(false, true) }));
      const body = editorOf("body");
      act(() => body.editor.commands.focus());
      const drop = new Event("drop", { bubbles: true, cancelable: true });
      Object.defineProperty(drop, "dataTransfer", { value: holding() });
      act(() => void body.dom.dispatchEvent(drop));
      expect(drop.defaultPrevented).toBe(true);
      const said = await screen.findByTestId("rt-no-pictures");
      expect(within(said).queryByTestId("rt-picture-field")).toBeNull();
      fireEvent.click(within(said).getByRole("button", { name: "Insert Figure with image" }));
      await waitFor(() => expect(JSON.stringify(body.editor.getJSON())).toContain('"componentType":"figure"'));
    });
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

  it("reads a word processor's HTML: its paragraphs, and bold and italic it writes as styles", async () => {
    const fake = host();
    await open(fake);
    const { editor, dom } = editorOf("note");
    act(() => void editor.commands.setContent("<p></p>"));
    const data = new DataTransfer();
    data.setData("text/plain", "Plain bold slanted link\n\nSecond.");
    data.setData(
      "text/html",
      `<meta charset="utf-8"><b style="font-weight:normal;" id="docs-internal-guid-1"><p dir="ltr" style="line-height:1.38"><span style="font-weight:400">Plain </span><span style='font-weight:700;color:#000'>bold</span><span style="font-style:italic;font-weight:400"> slanted</span></p><p dir="ltr"><span style="font-weight:400">Second, where style="x" is text.</span></p></b>`,
    );
    fireEvent.paste(dom, { clipboardData: data });
    const kept = editor.getJSON().content!.map((block) => (block.content ?? []).map((n) => [(n as { text?: string }).text, (n.marks ?? []).map((m) => m.type)]));
    expect(kept).toEqual([[["Plain ", []], ["bold", ["bold"]], [" slanted", ["italic"]]], [['Second, where style="x" is text.', []]]]);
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
    fireEvent.click(within(box).getByRole("button", { name: "Use theirs" }));
    await waitFor(() => expect(screen.queryByTestId("field-conflict")).toBeNull());
    await waitFor(() => expect(editor.state.doc.textContent).toBe("Their note."));
    expect(patches(fake)).toHaveLength(1);
  });

  it("shows the other locale's text beside the editor in translation mode, and Copy writes it", async () => {
    const fake = host();
    await open(fake, `/admin/entries/${ID}?locale=nb`, ["nb-NO"]);
    fireEvent.click(screen.getByRole("radio", { name: "Oversett" }));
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
    expect(labels).toEqual(["Paragraph", "Heading 2", "Heading 3", "Heading 4", "Bulleted list", "Numbered list", "Quote", "Code block", "Divider", "Table", "Quote"]);
    // The text box keeps focus and names the menu and its active option; the first is active.
    expect(dom.getAttribute("aria-controls")).toBe(listbox.id);
    await waitFor(() => expect(dom.getAttribute("aria-activedescendant")).toBe(within(listbox).getAllByRole("option")[0]!.id));
    expect(within(listbox).getAllByRole("option")[0]!.getAttribute("aria-selected")).toBe("true");
    // Each option says what typing it as Markdown would do.
    expect(within(listbox).getByRole("option", { name: /Heading 2/ }).textContent).toContain("## and space");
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
    expect(hint.textContent).toBe("Type / to insert, or @ to link. Press Alt+F10 for formatting tools.");
    const body = document.querySelector('.rt[data-path="body"] .rt-hint')!;
    expect(body.textContent).toMatch(/^Type \/ to insert, or @ to link, # for heading, - for list/);
  });

  it("puts the caret at the end of the text when the room under it is clicked", async () => {
    const fake = host();
    await open(fake);
    const { editor } = editorOf("note");
    act(() => {
      editor.commands.setTextSelection(1);
    });
    expect(editor.isFocused).toBe(false);
    fireEvent.mouseDown(document.querySelector('.rt[data-path="note"] .rt-hint')!);
    await waitFor(() => expect(editor.isFocused).toBe(true));
    expect(editor.state.selection.from).toBe(editor.state.doc.content.size - 1);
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
    await waitFor(() => expect(announcer()).toBe("1 suggestion. Use arrow keys to choose."));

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
    await waitFor(() => expect(within(screen.getByTestId("slash-menu")).getByText("No matching entries.")).toBeTruthy());
    await waitFor(() => expect(announcer()).toBe("No matching entries."));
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
    expect(document.querySelector('.rt[data-path="note"] .rt-hint')!.textContent).toBe("Type / to insert. Press Alt+F10 for formatting tools.");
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
    // The nested field's box holds its editor and toolbar; its hint sits outside and below the box, aligned with it.
    const nested = document.querySelector('.rt[data-path="body[k:b1].text"]')!;
    const nestedBox = nested.querySelector(":scope > .rt-box")!;
    const nestedHint = nested.querySelector(":scope > .rt-hint")!;
    expect(nestedBox.contains(inside.dom)).toBe(true);
    expect(nestedBox.contains(nestedHint)).toBe(false);
    expect(nestedBox.nextElementSibling).toBe(nestedHint);
    expect(nestedHint.textContent).toMatch(/^Type \/ to insert/);
    // The body around it has the same structure: one box each, and an inner field's focus ring is its own.
    const outer = document.querySelector('.rt[data-path="body"]')!;
    expect(outer.querySelector(":scope > .rt-box")!.contains(outer.querySelector(":scope > .rt-hint")!)).toBe(false);
    act(() => inside.dom.focus());
    expect(document.activeElement).toBe(inside.dom);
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

  it("after no match, writing on dismisses the menu for that @ for good", async () => {
    const asked: string[] = [];
    const fake = host({
      search: (params) => {
        asked.push(params.get("q") ?? "");
        return searchAnswer();
      },
    });
    await open(fake);
    const { editor } = editorOf("body");
    startParagraph(editor);
    type(editor, "@zzz");
    await waitFor(() => expect(asked).toContain("zzz"));
    await waitFor(() => expect(within(screen.getByTestId("slash-menu")).getByText("No matching entries.")).toBeTruthy());
    const searches = asked.length;
    for (const ch of [" ", "a", "b", "c"]) {
      type(editor, ch);
      await new Promise((r) => setTimeout(r, 120));
      expect(screen.queryByTestId("slash-menu")).toBeNull();
    }
    await new Promise((r) => setTimeout(r, 350));
    expect(screen.queryByTestId("slash-menu")).toBeNull();
    expect(editor.state.doc.lastChild!.textContent).toBe("@zzz abc");
    expect(asked).toHaveLength(searches);
  });

  it("opens only on a typed change: not when the caret moves into old text, on paste or on an external change; Enter there is a new line", async () => {
    const fake = host({
      read: (locale) => (locale === "en" ? entryBody("en", { ...start(), body: doc(p(text("Follow @acme"))) }, 3) : undefined),
    });
    await open(fake);
    const { editor, dom } = editorOf("body");
    act(() => {
      editor.commands.setTextSelection(editor.state.doc.content.size - 1);
    });
    await new Promise((r) => setTimeout(r, 400));
    expect(screen.queryByTestId("slash-menu")).toBeNull();
    const children = editor.state.doc.childCount;
    act(() => {
      editor.commands.keyboardShortcut("Enter");
    });
    expect(editor.state.doc.childCount).toBe(children + 1);
    expect(editor.state.doc.child(0).textContent).toBe("Follow @acme");
    expect(editor.state.doc.lastChild!.textContent).toBe("");
    expect(editor.state.doc.lastChild!.content.childCount).toBe(0);
    expect(screen.queryByTestId("slash-menu")).toBeNull();

    // A paste that holds @ opens nothing.
    const paste = (value: string) => {
      const data = new DataTransfer();
      data.setData("text/plain", value);
      act(() => {
        dom.dispatchEvent(new ClipboardEvent("paste", { clipboardData: data, bubbles: true, cancelable: true }));
      });
    };
    paste(" @pasted");
    await new Promise((r) => setTimeout(r, 400));
    expect(screen.queryByTestId("slash-menu")).toBeNull();
    expect(editor.state.doc.textContent).toContain("@pasted");

    // An external change that holds @ opens nothing either.
    act(() => {
      const tr = editor.state.tr.insertText("@external", editor.state.doc.content.size - 1);
      tr.setSelection(TextSelection.create(tr.doc, tr.doc.content.size - 1));
      editor.view.dispatch(tr.setMeta("aroniaExternal", true));
    });
    expect(editor.state.doc.textContent).toContain("@external");
    await new Promise((r) => setTimeout(r, 400));
    expect(screen.queryByTestId("slash-menu")).toBeNull();
  });

  it("swallows Enter while a search is running", async () => {
    const first = deferred<Answer>();
    const fake = host({ find: () => first.promise });
    await open(fake);
    const { editor, dom } = editorOf("body");
    startParagraph(editor);
    type(editor, "@");
    await waitFor(() => expect(within(screen.getByTestId("slash-menu")).getByRole("status").textContent).toBe("Searching entries…"));
    const children = editor.state.doc.childCount;
    fireEvent.keyDown(dom, { key: "Enter" });
    expect(editor.state.doc.childCount).toBe(children);
    expect(editor.state.doc.lastChild!.textContent).toBe("@");
    expect(screen.getByTestId("slash-menu")).toBeTruthy();
    first.resolve(findAnswer(summary(OTHER, "article", TITLE, "/another-article")));
    await screen.findByRole("option", { name: new RegExp(TITLE) });
  });

  it("doesn't open mid-word after a formatted run, and does after a space there", async () => {
    const fake = host({ find: () => findAnswer(summary(OTHER, "article", TITLE, "/another-article")) });
    await open(fake);
    const { editor } = editorOf("note");
    startParagraph(editor);
    act(() => {
      editor.chain().focus().insertContent([
        { type: "text", text: "Name", marks: [{ type: "bold" }] },
        { type: "text", text: "@example.com", marks: [] },
      ]).run();
    });
    expect(editor.state.doc.lastChild!.content.childCount).toBeGreaterThan(1);
    await new Promise((r) => setTimeout(r, 400));
    expect(screen.queryByTestId("slash-menu")).toBeNull();

    act(() => {
      editor.chain().focus("end").insertContent({ type: "text", text: " @", marks: [{ type: "bold" }] }).run();
    });
    await screen.findByRole("listbox", { name: "Link to an entry in Note" });
  });

  it("keeps the marks at the @ on the link's text", async () => {
    const fake = host({ search: () => searchAnswer(summary(OTHER, "article", TITLE, "/another-article")) });
    await open(fake);
    const { editor, dom } = editorOf("note");
    startParagraph(editor);
    act(() => {
      editor.chain().focus().toggleBold().insertContent("@an").run();
    });
    await screen.findByRole("listbox", { name: "Link to an entry in Note" });
    fireEvent.keyDown(dom, { key: "Enter" });
    await waitFor(() => expect(screen.queryByTestId("slash-menu")).toBeNull());
    const last = editor.state.doc.lastChild!;
    expect(last.textContent).toBe(TITLE);
    const marks = last.content.child(0).marks.map((m) => m.type.name);
    expect(marks).toContain("link");
    expect(marks).toContain("bold");
  });

  it("closes the menu when focus leaves the text, for @ and /", async () => {
    const fake = host({ find: () => findAnswer(summary(OTHER, "article", TITLE, "/another-article")) });
    await open(fake);
    const { editor, dom } = editorOf("body");
    startParagraph(editor);
    type(editor, "@");
    await screen.findByRole("listbox", { name: "Link to an entry in Text" });
    fireEvent.blur(dom);
    await waitFor(() => expect(screen.queryByTestId("slash-menu")).toBeNull());

    startParagraph(editor);
    type(editor, "/");
    await screen.findByRole("listbox", { name: "Insert into Text" });
    fireEvent.blur(dom);
    await waitFor(() => expect(screen.queryByTestId("slash-menu")).toBeNull());
  });

  it("closes the menu when the field turns read-only, and inserts nothing when the editor isn't editable", async () => {
    let occupied = false;
    const other = { actor: { kind: "user", id: "kari@example.com", client: null }, name: "Kari", locale: "en", layer: null, since: "2026-12-01T10:00:00Z", expiresAt: "2099-12-01T10:00:00Z" };
    const fake = host({
      find: () => findAnswer(summary(OTHER, "article", TITLE, "/another-article")),
      lease: () => ({
        entry: ID,
        locale: "en",
        changeset: null,
        held: !occupied,
        lease: occupied ? other : null,
        takenOver: false,
        renewAfter: 0.05,
      }),
    });
    await open(fake);
    const { editor, dom } = editorOf("body");
    startParagraph(editor);
    type(editor, "@");
    await screen.findByRole("listbox", { name: "Link to an entry in Text" });
    occupied = true;
    // The person is writing in it: it takes their text until they leave it.
    await screen.findByTestId("lease-other", {}, { timeout: 3000 });
    expect(dom.getAttribute("contenteditable")).toBe("true");
    act(() => dom.blur());
    await waitFor(() => expect(screen.queryByTestId("slash-menu")).toBeNull(), { timeout: 3000 });
    await waitFor(() => expect(dom.getAttribute("contenteditable")).toBe("false"));
    cleanup();

    const second = host({ find: () => findAnswer(summary(OTHER, "article", TITLE, "/another-article")) });
    await open(second);
    const locked = editorOf("body");
    startParagraph(locked.editor);
    type(locked.editor, "@");
    await screen.findByRole("listbox", { name: "Link to an entry in Text" });
    act(() => {
      locked.editor.setEditable(false);
    });
    fireEvent.click(screen.getByRole("option"));
    await new Promise((r) => setTimeout(r, 100));
    const last = locked.editor.state.doc.lastChild!;
    expect(last.textContent).toBe("@");
    expect(last.content.child(0).marks).toEqual([]);
  });

  it("in a request, marks an entry that is only in the draft and adds it before inserting, mapping the range meanwhile", async () => {
    const CS = "0195f3b0-1a2b-7c3d-8e4f-00000000c001";
    const add = deferred<Answer>();
    const fake = host({
      changeset: CS,
      search: () => searchAnswer(summary(OTHER, "article", "Fresh page", "/fresh", { layer: "shared" })),
      get: (id) => (id === OTHER ? { status: 200, body: { id: OTHER, type: "article", locale: "en", sys: { title: "Fresh page", url: "/fresh" }, fields: {} } } : undefined),
      addEntry: () => add.promise,
    });
    await open(fake, `/admin/entries/${ID}?locale=en&changeset=${CS}`);
    const { editor } = editorOf("body");
    startParagraph(editor, "See ");
    type(editor, "@fresh");
    const listbox = await screen.findByRole("listbox", { name: "Link to an entry in Text" });
    const option = within(listbox).getByRole("option");
    expect(option.querySelector('[data-testid="shared-only"]')!.textContent).toBe("Draft only");
    expect(option.textContent).toContain("Selecting this adds it to the request");
    fireEvent.click(option);
    await waitFor(() => expect(fake.calls.some((c) => c.method === "POST" && pathOf(c) === `${BASE}/changesets/${CS}/entries`)).toBe(true));
    const posted = fake.calls.find((c) => c.method === "POST" && pathOf(c) === `${BASE}/changesets/${CS}/entries`)!;
    expect(posted.body).toEqual({ entry: OTHER, from: "shared" });
    await waitFor(() => expect(within(screen.getByTestId("slash-menu")).getByRole("status").textContent).toBe("Linking…"));
    // While the add is in flight the text shifts: the range must follow it.
    act(() => {
      editor.commands.insertContentAt(1, "New ");
    });
    add.resolve({ status: 200, body: { id: CS, title: "Spring", description: null, kind: "named", state: "open", contentHash: "h", version: 1, conflicts: 0, publishAt: null, publishedAt: null, owner: { kind: "user", id: "ola@example.com", client: null, name: "Ola Nordmann" }, entries: [] } });
    await waitFor(() => expect(screen.queryByTestId("slash-menu")).toBeNull());
    expect(editor.state.doc.firstChild!.textContent).toBe("New Intro");
    const last = editor.state.doc.lastChild!;
    expect(last.textContent).toBe("See Fresh page");
    const mark = last.content.child(last.content.childCount - 1).marks.find((m) => m.type.name === "link")!;
    expect(mark.attrs).toMatchObject({ kind: "internal", ref: { id: OTHER, type: "article", sys: { title: "Fresh page", url: "/fresh" } } });
  });

  it("shows a refusal when a shared draft can't be added to the changeset, and inserts nothing", async () => {
    const CS = "0195f3b0-1a2b-7c3d-8e4f-00000000c001";
    const fake = host({
      changeset: CS,
      search: () => searchAnswer(summary(OTHER, "article", "Fresh page", "/fresh", { layer: "shared" })),
      addEntry: () => ({ status: 403, body: { type: "about:blank", title: "Refused", status: 403, code: "refused", reason: "missingPermission", detail: "You can't add this entry.", hint: "Ask an administrator." } }),
    });
    await open(fake, `/admin/entries/${ID}?locale=en&changeset=${CS}`);
    const { editor } = editorOf("body");
    startParagraph(editor);
    type(editor, "@fresh");
    const listbox = await screen.findByRole("listbox", { name: "Link to an entry in Text" });
    fireEvent.click(within(listbox).getByRole("option"));
    await waitFor(() => expect(within(screen.getByTestId("slash-menu")).getByRole("alert").textContent).toBe("You can't add this entry."));
    await waitFor(() => expect(announcer()).toBe("You can't add this entry."));
    expect(editor.state.doc.lastChild!.textContent).toBe("@fresh");
    expect(editor.state.doc.lastChild!.content.child(0).marks.filter((m) => m.type.name === "link")).toEqual([]);
  });

  it("links the title in the form's locale, falls back to the listed one, and sends no locale filter", async () => {
    const fake = host({
      search: (params) => {
        const q = params.get("q");
        return q === "tittel" ? searchAnswer(summary(GUIDE, "article", "English title", "/guide")) : searchAnswer(summary(UNTITLED, "article", "Listed title", "/listed"));
      },
      get: (id, params) => {
        expect(params.get("locale")).toBe("nb");
        if (id === GUIDE) return { status: 200, body: { id: GUIDE, type: "article", locale: "nb", sys: { title: "Norsk tittel", url: "/guide" }, fields: {} } };
        if (id === UNTITLED) return { status: 200, body: { id: UNTITLED, type: "article", locale: "nb", sys: { title: null, url: "/listed" }, fields: {} } };
        return undefined;
      },
    });
    await open(fake, `/admin/entries/${ID}?locale=nb`);
    const { editor, dom } = editorOf("body");
    startParagraph(editor);
    type(editor, "@tittel");
    await screen.findByRole("option", { name: /English title/ });
    expect(url(searchCalls(fake).at(-1)!).searchParams.has("locale")).toBe(false);
    fireEvent.keyDown(dom, { key: "Enter" });
    await waitFor(() => expect(screen.queryByTestId("slash-menu")).toBeNull());
    expect(editor.state.doc.lastChild!.textContent).toBe("Norsk tittel");
    expect(editor.state.doc.lastChild!.content.child(0).marks.find((m) => m.type.name === "link")!.attrs).toMatchObject({
      kind: "internal",
      ref: { id: GUIDE, sys: { title: "Norsk tittel", url: "/guide" } },
    });

    startParagraph(editor);
    type(editor, "@listed");
    await screen.findByRole("option", { name: /Listed title/ });
    fireEvent.keyDown(dom, { key: "Enter" });
    await waitFor(() => expect(screen.queryByTestId("slash-menu")).toBeNull());
    expect(editor.state.doc.lastChild!.textContent).toBe("Listed title");
  });

  it("offers an untitled entry as Untitled, uses the typed query or its address as the link's text, and leaves out one with neither", async () => {
    const fake = host({
      find: () => findAnswer(summary(UNTITLED, "article", null, "/journal/untitled"), summary(GUIDE, "article", null, null)),
      search: () => searchAnswer(summary(UNTITLED, "article", null, "/journal/untitled"), summary(GUIDE, "article", null, null)),
    });
    await open(fake);
    const { editor } = editorOf("body");
    startParagraph(editor);
    type(editor, "@");
    const listbox = await screen.findByRole("listbox", { name: "Link to an entry in Text" });
    const first = within(listbox).getAllByRole("option");
    expect(first).toHaveLength(1);
    expect(first[0]!.textContent).toContain("Untitled");
    expect(first[0]!.textContent).toContain("Article · /journal/untitled");
    fireEvent.click(first[0]!);
    await waitFor(() => expect(screen.queryByTestId("slash-menu")).toBeNull());
    expect(editor.state.doc.lastChild!.textContent).toBe("/journal/untitled");

    // With a typed query, both untitled entries are offered and the query is the link's text.
    startParagraph(editor);
    type(editor, "@un");
    const searched = await screen.findByRole("listbox", { name: "Link to an entry in Text" });
    const options = within(searched).getAllByRole("option");
    expect(options.map((o) => o.querySelector(".slash-label")!.textContent)).toEqual(["Untitled", "Untitled"]);
    fireEvent.click(options[0]!);
    await waitFor(() => expect(screen.queryByTestId("slash-menu")).toBeNull());
    expect(editor.state.doc.lastChild!.textContent).toBe("un");
  });

  it("keeps text typed during the title read, maps the range so it stays, and keeps the caret after it", async () => {
    const read = deferred<Answer>();
    const fake = host({
      search: () => searchAnswer(summary(OTHER, "article", TITLE, "/another-article")),
      get: (id) => (id === OTHER ? read.promise : undefined),
    });
    await open(fake);
    const { editor, dom } = editorOf("body");
    startParagraph(editor, "See ");
    type(editor, "@an");
    await screen.findByRole("option", { name: new RegExp(TITLE) });
    fireEvent.keyDown(dom, { key: "Enter" });
    await waitFor(() => expect(within(screen.getByTestId("slash-menu")).getByRole("status").textContent).toBe("Linking…"));
    type(editor, " and more");
    expect(editor.state.doc.lastChild!.textContent).toBe("See @an and more");
    read.resolve({ status: 200, body: { id: OTHER, type: "article", locale: "en", sys: { title: TITLE, url: "/another-article" }, fields: {} } });
    await waitFor(() => expect(screen.queryByTestId("slash-menu")).toBeNull());
    const last = editor.state.doc.lastChild!;
    expect(last.textContent).toBe("See Another article and more");
    expect([0, 1, 2].map((i) => last.content.child(i).text)).toEqual(["See ", "Another article", " and more"]);
    expect(last.content.child(1).marks.map((m) => m.type.name)).toEqual(["link"]);
    expect(last.content.child(2).marks).toEqual([]);
    expect(editor.state.selection.from).toBe(editor.state.doc.content.size - 1);
    type(editor, "!");
    expect(editor.state.doc.lastChild!.textContent).toBe("See Another article and more!");
  });

  it("keeps the caret where the person moved it during the wait", async () => {
    const read = deferred<Answer>();
    const fake = host({
      search: () => searchAnswer(summary(OTHER, "article", TITLE, "/another-article")),
      get: () => read.promise,
    });
    await open(fake);
    const { editor, dom } = editorOf("body");
    startParagraph(editor, "See ");
    type(editor, "@an");
    await screen.findByRole("option", { name: new RegExp(TITLE) });
    fireEvent.keyDown(dom, { key: "Enter" });
    await waitFor(() => expect(within(screen.getByTestId("slash-menu")).getByRole("status").textContent).toBe("Linking…"));
    act(() => {
      editor.commands.setTextSelection(1);
    });
    expect(editor.state.selection.from).toBe(1);
    read.resolve({ status: 200, body: { id: OTHER, type: "article", locale: "en", sys: { title: TITLE, url: "/another-article" }, fields: {} } });
    await waitFor(() => expect(screen.queryByTestId("slash-menu")).toBeNull());
    expect(editor.state.selection.from).toBe(1);
    expect(editor.state.doc.lastChild!.textContent).toBe("See Another article");
  });

  it("keeps text typed while a shared draft is added, and does not time out into an insert without the add", async () => {
    const CS = "0195f3b0-1a2b-7c3d-8e4f-00000000c001";
    const add = deferred<Answer>();
    const fake = host({
      changeset: CS,
      search: () => searchAnswer(summary(OTHER, "article", "Fresh page", "/fresh", { layer: "shared" })),
      get: () => ({ status: 200, body: { id: OTHER, type: "article", locale: "en", sys: { title: "Fresh page", url: "/fresh" }, fields: {} } }),
      addEntry: () => add.promise,
    });
    await open(fake, `/admin/entries/${ID}?locale=en&changeset=${CS}`);
    const { editor, dom } = editorOf("body");
    startParagraph(editor, "See ");
    type(editor, "@fresh");
    await screen.findByRole("option", { name: /Fresh page/ });
    fireEvent.keyDown(dom, { key: "Enter" });
    await waitFor(() => expect(within(screen.getByTestId("slash-menu")).getByRole("status").textContent).toBe("Linking…"));
    type(editor, " after");
    // After the title read's timeout, a pending add still inserts nothing.
    await new Promise((r) => setTimeout(r, 1800));
    expect(editor.state.doc.lastChild!.textContent).toBe("See @fresh after");
    expect(editor.state.doc.lastChild!.content.child(0).marks).toEqual([]);
    expect(within(screen.getByTestId("slash-menu")).getByRole("status").textContent).toBe("Linking…");
    add.resolve({ status: 200, body: { id: CS, title: "Spring", description: null, kind: "named", state: "open", contentHash: "h", version: 1, conflicts: 0, publishAt: null, publishedAt: null, owner: { kind: "user", id: "ola@example.com", client: null, name: "Ola Nordmann" }, entries: [] } });
    await waitFor(() => expect(screen.queryByTestId("slash-menu")).toBeNull());
    const last = editor.state.doc.lastChild!;
    expect(last.textContent).toBe("See Fresh page after");
    expect([0, 1, 2].map((i) => last.content.child(i).text)).toEqual(["See ", "Fresh page", " after"]);
    expect(last.content.child(1).marks.map((m) => m.type.name)).toEqual(["link"]);
    expect(last.content.child(2).marks).toEqual([]);
    expect(editor.state.selection.from).toBe(editor.state.doc.content.size - 1);
  });

  it("inserts nothing and announces it when an outside change replaces the text during the wait", async () => {
    const read = deferred<Answer>();
    const fake = host({
      search: () => searchAnswer(summary(OTHER, "article", TITLE, "/another-article")),
      get: () => read.promise,
    });
    await open(fake);
    const { editor, dom } = editorOf("body");
    startParagraph(editor, "See ");
    type(editor, "@an");
    await screen.findByRole("option", { name: new RegExp(TITLE) });
    fireEvent.keyDown(dom, { key: "Enter" });
    await waitFor(() => expect(within(screen.getByTestId("slash-menu")).getByRole("status").textContent).toBe("Linking…"));
    act(() => {
      const replacement = editor.schema.nodeFromJSON(doc(p(text("Changed elsewhere."))));
      const tr = editor.state.tr.replaceWith(0, editor.state.doc.content.size, replacement.content).setMeta(EXTERNAL_CHANGE, true);
      editor.view.dispatch(tr);
    });
    // Let an autosave answer come back with the old value in a new object: it must not replace the outside change.
    await new Promise((r) => setTimeout(r, 1500));
    expect(editor.state.doc.textContent).toBe("Changed elsewhere.");
    read.resolve({ status: 200, body: { id: OTHER, type: "article", locale: "en", sys: { title: TITLE, url: "/another-article" }, fields: {} } });
    await waitFor(() => expect(announcer()).toBe("Couldn't insert link because the text changed."));
    expect(editor.state.doc.textContent).toBe("Changed elsewhere.");
    expect(JSON.stringify(editor.getJSON())).not.toContain('"type":"link"');
  });

  it("inserts nothing and announces it when the @query is deleted during the wait", async () => {
    const read = deferred<Answer>();
    const fake = host({
      search: () => searchAnswer(summary(OTHER, "article", TITLE, "/another-article")),
      get: () => read.promise,
    });
    await open(fake);
    const { editor, dom } = editorOf("body");
    startParagraph(editor, "See ");
    type(editor, "@an");
    await screen.findByRole("option", { name: new RegExp(TITLE) });
    fireEvent.keyDown(dom, { key: "Enter" });
    await waitFor(() => expect(within(screen.getByTestId("slash-menu")).getByRole("status").textContent).toBe("Linking…"));
    const to = editor.state.doc.content.size - 1;
    act(() => {
      editor.commands.deleteRange({ from: to - 3, to });
    });
    read.resolve({ status: 200, body: { id: OTHER, type: "article", locale: "en", sys: { title: TITLE, url: "/another-article" }, fields: {} } });
    await waitFor(() => expect(announcer()).toBe("Couldn't insert link because the text changed."));
    expect(editor.state.doc.lastChild!.textContent).toBe("See ");
    expect(JSON.stringify(editor.getJSON())).not.toContain('"type":"link"');
  });

  it("closes the old list when the query was edited during the wait, so Enter overwrites nothing", async () => {
    const read = deferred<Answer>();
    const fake = host({
      search: () => searchAnswer(summary(OTHER, "article", TITLE, "/another-article")),
      get: () => read.promise,
    });
    await open(fake);
    const { editor, dom } = editorOf("body");
    startParagraph(editor, "See ");
    type(editor, "@an");
    await screen.findByRole("option", { name: new RegExp(TITLE) });
    fireEvent.keyDown(dom, { key: "Enter" });
    await waitFor(() => expect(within(screen.getByTestId("slash-menu")).getByRole("status").textContent).toBe("Linking…"));
    const to = editor.state.doc.content.size - 1;
    act(() => {
      editor.commands.deleteRange({ from: to - 2, to });
    });
    type(editor, "guide");
    // Past the search's debounce: nothing searches again by itself once the choice is gone.
    await act(() => new Promise((r) => setTimeout(r, 400)));
    read.resolve({ status: 200, body: { id: OTHER, type: "article", locale: "en", sys: { title: TITLE, url: "/another-article" }, fields: {} } });
    await waitFor(() => expect(announcer()).toBe("Couldn't insert link because the text changed."));
    expect(screen.queryByTestId("slash-menu")).toBeNull();
    fireEvent.keyDown(dom, { key: "Enter" });
    expect(editor.state.doc.textContent).toContain("See @guide");
    expect(JSON.stringify(editor.getJSON())).not.toContain('"type":"link"');
  });

  it("cancels a pending choice on Escape and inserts nothing when its title read resolves", async () => {
    const read = deferred<Answer>();
    const fake = host({
      search: () => searchAnswer(summary(OTHER, "article", TITLE, "/another-article")),
      get: () => read.promise,
    });
    await open(fake);
    const { editor, dom } = editorOf("body");
    startParagraph(editor, "See ");
    type(editor, "@an");
    await screen.findByRole("option", { name: new RegExp(TITLE) });
    fireEvent.keyDown(dom, { key: "Enter" });
    await waitFor(() => expect(within(screen.getByTestId("slash-menu")).getByRole("status").textContent).toBe("Linking…"));
    fireEvent.keyDown(dom, { key: "Escape" });
    await waitFor(() => expect(screen.queryByTestId("slash-menu")).toBeNull());
    read.resolve({ status: 200, body: { id: OTHER, type: "article", locale: "en", sys: { title: TITLE, url: "/another-article" }, fields: {} } });
    await new Promise((r) => setTimeout(r, 100));
    const last = editor.state.doc.lastChild!;
    expect(last.textContent).toBe("See @an");
    expect(last.content.childCount).toBe(1);
    expect(last.content.child(0).marks).toEqual([]);
  });

  it("cancels a pending shared-draft add on Escape and inserts nothing when it resolves", async () => {
    const CS = "0195f3b0-1a2b-7c3d-8e4f-00000000c001";
    const add = deferred<Answer>();
    const fake = host({
      changeset: CS,
      search: () => searchAnswer(summary(OTHER, "article", "Fresh page", "/fresh", { layer: "shared" })),
      get: () => ({ status: 200, body: { id: OTHER, type: "article", locale: "en", sys: { title: "Fresh page", url: "/fresh" }, fields: {} } }),
      addEntry: () => add.promise,
    });
    await open(fake, `/admin/entries/${ID}?locale=en&changeset=${CS}`);
    const { editor, dom } = editorOf("body");
    startParagraph(editor, "See ");
    type(editor, "@fresh");
    await screen.findByRole("option", { name: /Fresh page/ });
    fireEvent.keyDown(dom, { key: "Enter" });
    await waitFor(() => expect(within(screen.getByTestId("slash-menu")).getByRole("status").textContent).toBe("Linking…"));
    fireEvent.keyDown(dom, { key: "Escape" });
    await waitFor(() => expect(screen.queryByTestId("slash-menu")).toBeNull());
    add.resolve({ status: 200, body: { id: CS, title: "Spring", description: null, kind: "named", state: "open", contentHash: "h", version: 1, conflicts: 0, publishAt: null, publishedAt: null, owner: { kind: "user", id: "ola@example.com", client: null, name: "Ola Nordmann" }, entries: [] } });
    await new Promise((r) => setTimeout(r, 100));
    expect(editor.state.doc.lastChild!.textContent).toBe("See @fresh");
    expect(JSON.stringify(editor.getJSON())).not.toContain('"type":"link"');
  });

  it("cancels a pending choice when focus leaves the text, and never takes the focus back", async () => {
    const read = deferred<Answer>();
    const fake = host({
      search: () => searchAnswer(summary(OTHER, "article", TITLE, "/another-article")),
      get: () => read.promise,
    });
    await open(fake);
    const { editor, dom } = editorOf("body");
    startParagraph(editor, "See ");
    type(editor, "@an");
    await screen.findByRole("option", { name: new RegExp(TITLE) });
    fireEvent.keyDown(dom, { key: "Enter" });
    await waitFor(() => expect(within(screen.getByTestId("slash-menu")).getByRole("status").textContent).toBe("Linking…"));
    const heading = screen.getByRole("textbox", { name: /Heading/ });
    act(() => {
      heading.focus();
    });
    fireEvent.blur(dom, { relatedTarget: heading });
    await waitFor(() => expect(screen.queryByTestId("slash-menu")).toBeNull());
    expect(document.activeElement).toBe(heading);
    read.resolve({ status: 200, body: { id: OTHER, type: "article", locale: "en", sys: { title: TITLE, url: "/another-article" }, fields: {} } });
    await new Promise((r) => setTimeout(r, 100));
    expect(document.activeElement).toBe(heading);
    expect(editor.state.doc.lastChild!.textContent).toBe("See @an");
    expect(JSON.stringify(editor.getJSON())).not.toContain('"type":"link"');
  });

  it("cancels a pending choice when the field turns read-only", async () => {
    let occupied = false;
    const read = deferred<Answer>();
    const other = { actor: { kind: "user", id: "kari@example.com", client: null }, name: "Kari", locale: "en", layer: null, since: "2026-12-01T10:00:00Z", expiresAt: "2099-12-01T10:00:00Z" };
    const fake = host({
      search: () => searchAnswer(summary(OTHER, "article", TITLE, "/another-article")),
      get: () => read.promise,
      lease: () => ({ entry: ID, locale: "en", changeset: null, held: !occupied, lease: occupied ? other : null, takenOver: false, renewAfter: 0.05 }),
    });
    await open(fake);
    const { editor, dom } = editorOf("body");
    startParagraph(editor, "See ");
    type(editor, "@an");
    await screen.findByRole("option", { name: new RegExp(TITLE) });
    fireEvent.keyDown(dom, { key: "Enter" });
    await waitFor(() => expect(within(screen.getByTestId("slash-menu")).getByRole("status").textContent).toBe("Linking…"));
    occupied = true;
    // The person is writing in it: it takes their text until they leave it.
    await screen.findByTestId("lease-other", {}, { timeout: 3000 });
    expect(dom.getAttribute("contenteditable")).toBe("true");
    act(() => dom.blur());
    await waitFor(() => expect(screen.queryByTestId("slash-menu")).toBeNull(), { timeout: 3000 });
    await waitFor(() => expect(dom.getAttribute("contenteditable")).toBe("false"));
    read.resolve({ status: 200, body: { id: OTHER, type: "article", locale: "en", sys: { title: TITLE, url: "/another-article" }, fields: {} } });
    await new Promise((r) => setTimeout(r, 100));
    expect(editor.state.doc.lastChild!.textContent).toBe("See @an");
    expect(JSON.stringify(editor.getJSON())).not.toContain('"type":"link"');
  });

  it("falls back to the listed title when the title read hangs", async () => {
    const fake = host({
      search: () => searchAnswer(summary(OTHER, "article", "Listed title", "/listed")),
      get: () => new Promise<Answer>(() => {}),
    });
    await open(fake);
    const { editor, dom } = editorOf("body");
    startParagraph(editor, "See ");
    type(editor, "@li");
    await screen.findByRole("option", { name: /Listed title/ });
    fireEvent.keyDown(dom, { key: "Enter" });
    await waitFor(() => expect(within(screen.getByTestId("slash-menu")).getByRole("status").textContent).toBe("Linking…"));
    await waitFor(() => expect(screen.queryByTestId("slash-menu")).toBeNull());
    const last = editor.state.doc.lastChild!;
    expect(last.textContent).toBe("See Listed title");
    expect(last.content.child(1).marks.find((m) => m.type.name === "link")!.attrs.ref.sys.title).toBe("Listed title");
  });

  it("ties a refusal to its @ and query, and Enter never chooses from the hidden list", async () => {
    const CS = "0195f3b0-1a2b-7c3d-8e4f-00000000c001";
    const fake = host({
      changeset: CS,
      search: (params) => {
        const q = params.get("q") ?? "";
        return q.startsWith("gui") ? searchAnswer(summary(GUIDE, "article", "Garden page", "/garden")) : searchAnswer(summary(OTHER, "article", "Fresh page", "/fresh", { layer: "shared" }));
      },
      get: (id) => ({
        status: 200,
        body: { id, type: "article", locale: "en", sys: { title: id === GUIDE ? "Garden page" : "Fresh page", url: id === GUIDE ? "/garden" : "/fresh" }, fields: {} },
      }),
      addEntry: () => ({ status: 403, body: { type: "about:blank", title: "Refused", status: 403, code: "refused", detail: "You can't add this entry." } }),
    });
    await open(fake, `/admin/entries/${ID}?locale=en&changeset=${CS}`);
    const { editor, dom } = editorOf("body");
    startParagraph(editor);
    type(editor, "@fresh");
    await screen.findByRole("option", { name: /Fresh page/ });
    fireEvent.keyDown(dom, { key: "Enter" });
    await waitFor(() => expect(within(screen.getByTestId("slash-menu")).getByRole("alert").textContent).toBe("You can't add this entry."));
    // Enter while the error hides the list must not choose Fresh page.
    fireEvent.keyDown(dom, { key: "Enter" });
    await new Promise((r) => setTimeout(r, 50));
    expect(JSON.stringify(editor.getJSON())).not.toContain('"type":"link"');
    // A new @ starts with no old refusal, and Enter chooses the visible entry.
    type(editor, "@gui");
    const listbox = await screen.findByRole("listbox", { name: "Link to an entry in Text" });
    expect(within(listbox).getByRole("option", { name: /Garden page/ })).toBeTruthy();
    expect(screen.queryByRole("alert")).toBeNull();
    fireEvent.keyDown(dom, { key: "Enter" });
    await waitFor(() => expect(screen.queryByTestId("slash-menu")).toBeNull());
    const links = (editor.getJSON().content ?? []).flatMap((n) => n.content ?? []).flatMap((n) => n.marks ?? []).filter((m) => m.type === "link");
    expect(links).toHaveLength(1);
    expect(links[0]!.attrs).toMatchObject({ kind: "internal", ref: { id: GUIDE } });
  });

  it("does not reopen the menu on a title containing ' @'", async () => {
    const fake = host({
      search: () => searchAnswer(summary(OTHER, "article", "Dinner @ Oslo", "/dinner")),
      get: () => ({ status: 200, body: { id: OTHER, type: "article", locale: "en", sys: { title: "Dinner @ Oslo", url: "/dinner" }, fields: {} } }),
    });
    await open(fake);
    const { editor, dom } = editorOf("body");
    startParagraph(editor);
    type(editor, "@dinner");
    await screen.findByRole("option", { name: /Dinner @ Oslo/ });
    fireEvent.keyDown(dom, { key: "Enter" });
    await waitFor(() => expect(screen.queryByTestId("slash-menu")).toBeNull());
    await new Promise((r) => setTimeout(r, 350));
    expect(screen.queryByTestId("slash-menu")).toBeNull();
    const last = editor.state.doc.lastChild!;
    expect(last.textContent).toBe("Dinner @ Oslo");
    expect(last.content.child(0).marks.find((m) => m.type.name === "link")).toBeTruthy();
  });

});

describe("what is typed in the link picker's box", () => {
  type Place = "only" | "first" | "last";
  const check = (cases: [string, string | null, Place?][]) => {
    for (const [typed, href, place] of cases) {
      expect([typed, typedAddress(typed)]).toEqual([typed, href === null ? null : { href, place }]);
      if (href !== null) expect([href, isSafeHref(href)]).toEqual([href, true]);
    }
  };

  it("is an address where it looks like one, also without https://", () => {
    check([
      ["https://example.com/a", "https://example.com/a", "only"],
      ["/about", "/about", "only"],
      ["#top", "#top", "only"],
      ["ola@example.com", "mailto:ola@example.com", "only"],
      ["ola.nordmann+news@mail.example.co.uk", "mailto:ola.nordmann+news@mail.example.co.uk", "only"],
      ["mailto:ola@example.com", "mailto:ola@example.com", "only"],
      ["www.example.com", "https://www.example.com", "only"],
      ["www.example.com.", "https://www.example.com", "only"],
      ["www.foo_bar.com", "https://www.foo_bar.com", "only"],
      ["www.example.com/a_b?c=1", "https://www.example.com/a_b?c=1", "only"],
      ["example.com:8080/a", "https://example.com:8080/a", "only"],
      ["example.com", "https://example.com", "first"],
      [" example.com ", "https://example.com", "first"],
      ["Example.com", "https://Example.com", "first"],
      ["EXAMPLE.COM", "https://EXAMPLE.COM", "first"],
      ["example.com#top", "https://example.com#top", "first"],
      ["example.org/a?b", "https://example.org/a?b", "first"],
      ["shop.example.co.uk", "https://shop.example.co.uk", "first"],
      ["my-shop.no", "https://my-shop.no", "first"],
      ["blåbær.no", "https://blåbær.no", "first"],
      ["xn--blbr-roah.no", "https://xn--blbr-roah.no", "first"],
      // An ending nobody knows, but a path after it.
      ["example.unknown/about", "https://example.unknown/about", "first"],
    ]);
  });

  it("is a title, with a dot or without, where it doesn't", () => {
    check([
      ["opening hours", null],
      ["Bread: a guide", null],
      ["Meet us at example.com", null],
      ["bread", null],
      ["  ", null],
      ["3.5", null],
      ["v2.0", null],
      ["1.2.3", null],
      ["e.g.", null],
      ["Hello...", null],
      ["J.R.R", null],
      ["www.", null],
      ["www...", null],
      // They could be addresses, so that is offered, after what the search finds.
      ["Node.js", "https://Node.js", "last"],
      ["ASP.NET", "https://ASP.NET", "last"],
      ["Dr.No", "https://Dr.No", "last"],
      ["St.Olav", "https://St.Olav", "last"],
      ["README.md", "https://README.md", "last"],
      ["report.pdf", "https://report.pdf", "last"],
      ["contact.html#form", "https://contact.html#form", "last"],
      ["index.php?page=2", "https://index.php?page=2", "last"],
      ["Org.nr", "https://Org.nr", "last"],
    ]);
  });
});
