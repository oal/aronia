// Write mode (docs/spec/13-admin.md#write-mode): a `[WriteMode]` type's entry laid out as one document from its fields'
// order and groups, through the form's own rows. The layout model; the write arrangement on a wide screen (the document
// the main area, Preview, Problems and Details beside it) and the Write tab on a narrow one; the Write/Canvas switch,
// remembered per person and type; Enter and ArrowUp between places; chips and their popover (Go to field opens one);
// a component list's last line; and the `/` menu going elsewhere and Escape coming back.
import { PREVIEW_PROTOCOL_VERSION } from "@aronia-cms/preview/protocol";
import type { Editor } from "@tiptap/core";
import { act, cleanup, fireEvent, screen, waitFor, within } from "@testing-library/react";
import { afterEach, beforeEach, describe, expect, it } from "vitest";
import { accessOf, axeViolations, fakeHost, renderAt, type Call, type Json } from "./harness.js";
import { REVEAL_EVENT } from "../src/editor/lists.js";
import type { JsonValue } from "@aronia-cms/client";
import type { JsonObject } from "../src/model/diff.js";
import { readForm } from "../src/model/form.js";
import { applyAsPatch, type Change, type ListOp } from "../src/model/patch.js";
import { textLikeType, writeLayout } from "../src/model/writeMode.js";

const BASE = "/api/authoring/v1";
const ID = "0195f3b0-1a2b-7c3d-8e4f-5a6b7c8d9e77";
const AUTHOR = "0195f3b0-1a2b-7c3d-8e4f-5a6b7c8d9e99";
const TARGET = "0195f3b0-1a2b-7c3d-8e4f-5a6b7c8d9e88";
const PREVIEW = "https://www.example.com/__aronia/preview?path=/#token={token}";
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
      writeMode: true,
      titleField: "heading",
      route: { pattern: "/news/{slug}" },
      fields: [
        { key: "slug", kind: "slug", builtIn: true, required: true, localized: true, nullable: false },
        { key: "heading", kind: "text", label: "Heading", placeholder: "Give it a heading", required: true, localized: true },
        { key: "summary", kind: "text", label: "Summary", placeholder: "Say what it's about", multiLine: true, localized: true, nullable: true },
        { key: "hero", kind: "asset", label: "Lead image", nullable: true },
        { key: "body", kind: "richText", label: "Text", placeholder: "Start writing", localized: true },
        { key: "publishedOn", kind: "date", label: "Published on", group: "Details", nullable: true },
        { key: "author", kind: "ref", targets: ["author"], label: "Author", group: "Details", nullable: true },
        { key: "note", kind: "richText", label: "Note", group: "Details", localized: true },
        { key: "sections", kind: "components", components: ["banner", "quote"], label: "Sections", description: "Banners and quotes after the text.", localized: true, default: [] },
      ],
    },
    { key: "author", kind: "entry", name: "Author", label: "Author", titleField: "name", fields: [{ key: "name", kind: "text", label: "Name", required: true }] },
    { key: "banner", kind: "component", name: "Banner", label: "Banner", titleField: "headline", fields: [{ key: "headline", kind: "text", label: "Headline", required: true }, { key: "text", kind: "text", label: "Text", multiLine: true, nullable: true }] },
    { key: "quote", kind: "component", name: "Quote", label: "Quote", fields: [{ key: "text", kind: "text", label: "Quotation", multiLine: true }] },
  ],
  objects: [],
  enums: [],
  labels: { nb: { article: "Artikkel", "group:Details": "Detaljer", "article.heading:placeholder": "Gi den en overskrift" } },
};

const operations = ["access.mine", "entries.find", "entries.get", "entries.search", "entries.update", "entries.whereUsed", "drafts.lease", "preview.createToken", "schema.get", "sites.list", "entries.publish"];

const doc = (...content: Json[]): Json => ({ type: "doc", attrs: { schemaVersion: 1 }, content });

function article(locale: string, fields: { [key: string]: Json }, revision: number): Json {
  return {
    id: ID,
    type: "article",
    locale,
    sys: {
      site: "main",
      version: null,
      revision,
      status: "changed",
      title: "Hello",
      url: "/news/hello",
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

const start = (): { [key: string]: Json } => ({
  slug: "hello",
  heading: "Hello",
  summary: null,
  hero: null,
  body: doc({ type: "paragraph", content: [{ type: "text", text: "Some text." }] }),
  publishedOn: null,
  author: { id: AUTHOR, type: "author", sys: { title: "Ingrid" } },
  sections: [{ key: "s1", type: "banner", fields: { headline: "Welcome", text: null } }],
});

/** The author (an entry without a page of its own), and the article as a page that uses it. */
const ingrid: Json = {
  id: AUTHOR,
  type: "author",
  locale: null,
  sys: { site: null, version: null, revision: 1, status: "published", title: "Ingrid", url: null, createdAt: "2026-11-01T08:00:00Z", updatedAt: "2026-11-29T09:00:00Z", publishedAt: null, firstPublishedAt: null, parent: null, leases: [] },
  fields: { name: "Ingrid" },
};
const authorUse: Json = { from: { id: ID, type: "article", sys: { title: "Hello", url: "/news/hello" } }, to: { id: AUTHOR, type: "author", sys: { title: "Ingrid", url: null } }, locale: "en", path: "author", kind: "ref", required: false, published: true, draft: false, changeset: null };

/** `uses` holds back the answer of which pages use the author, `sites` the sites' (and with them whether there is a preview). */
function host({ readOnlyFields = [], uses, sitesRead, warnings = [], fields: initial = {}, manifest: model = manifest, hold }: { readOnlyFields?: string[]; uses?: Promise<void>; sitesRead?: Promise<void>; warnings?: Json[]; fields?: { [key: string]: Json }; manifest?: Json; hold?: Promise<void> } = {}) {
  let fields = { ...start(), ...initial };
  let revision = 2;
  const sites: Json = [{ site: "main", types: [{ type: "article", permissions: ["content.read", "content.write", "content.publish"], publishDirectly: true, publishApproval: null, readOnlyFields }] }];
  return fakeHost(async (call) => {
    const path = pathOf(call);
    if (path === `${BASE}/sites`) {
      await sitesRead;
      return undefined;
    }
    if (path === `${BASE}/entries/${AUTHOR}` && call.method === "GET") return { status: 200, body: ingrid };
    if (path === `${BASE}/entries/${AUTHOR}/references`) {
      await uses;
      return { status: 200, body: { items: [authorUse], next: null } };
    }
    if (path === `${BASE}/access`) return { status: 200, body: accessOf({ operations, ...(readOnlyFields.length > 0 ? { sites } : {}) }) };
    if (path === `${BASE}/schema`) return { status: 200, body: { hash: "h", applied: true, appliedHash: "h", manifest: model } };
    if (path === `${BASE}/entries/search` && call.method === "GET") {
      return {
        status: 200,
        body: {
          items: [{ entry: { id: TARGET, type: "article", locale: "en", title: "Another article", status: "published", site: "main", url: "/news/another", locales: ["en"], parent: null, updatedAt: "2026-11-20T08:00:00Z" }, score: 1, highlights: [] }],
          next: null,
        },
      };
    }
    if (path === `${BASE}/entries/${TARGET}` && call.method === "GET") {
      return { status: 200, body: { id: TARGET, type: "article", locale: "en", sys: { title: "Another article", url: "/news/another" }, fields: {} } };
    }
    if (path === `${BASE}/entries/${ID}` && call.method === "GET") return { status: 200, body: article(url(call).searchParams.get("locale") ?? "en", fields, revision) };
    if (path === `${BASE}/entries/${ID}` && call.method === "PATCH") {
      await hold;
      const patch = (call.body ?? {}) as { set?: { [path: string]: JsonValue }; ops?: ListOp[] };
      const changes: Change[] = [
        ...Object.entries(patch.set ?? {}).map(([at, value]): Change => ({ kind: "set", path: at, value, base: undefined })),
        ...(patch.ops ?? []).map((op): Change => ({ kind: "op", op })),
      ];
      fields = applyAsPatch(fields as JsonObject, changes) as { [key: string]: Json };
      revision++;
      return { status: 200, body: { entry: article("en", fields, revision), warnings } };
    }
    if (path.endsWith("/leases")) return { status: 200, body: { entry: ID, locale: "en", changeset: null, held: true, lease: null, takenOver: false, renewAfter: 30 } };
    if (path.endsWith("/leases/release")) return { status: 200, body: { released: true } };
    if (path.endsWith("/events")) return { status: 200, body: { items: [], next: null } };
    if (path === `${BASE}/preview-tokens`) {
      return {
        status: 201,
        body: {
          token: { id: "t1", kind: "preview", name: "Preview", display: "arp_abc…", user: null, client: null, agent: false, scopes: [], roles: [], site: "main", createdAt: "2026-12-01T10:00:00Z", expiresAt: "2099-12-01T10:15:00Z", lastUsedAt: null, revokedAt: null },
          secret: "arp_abcdefghijklmnop",
        },
      };
    }
    return undefined;
  });
}

const patches = (fake: ReturnType<typeof fakeHost>) => fake.calls.filter((c) => c.method === "PATCH" && pathOf(c) === `${BASE}/entries/${ID}`);

function viewport(width: number) {
  (window as unknown as { happyDOM: { setViewport(v: { width: number; height: number }): void } }).happyDOM.setViewport({ width, height: 900 });
}

beforeEach(() => viewport(1440));
afterEach(() => {
  cleanup();
  sessionStorage.clear();
  localStorage.clear();
});

async function open(fake: ReturnType<typeof fakeHost>, languages?: string[]) {
  renderAt(`/admin/entries/${ID}?locale=en`, fake, { previewUrl: PREVIEW, ...(languages ? { browserLanguages: languages } : {}) });
  await screen.findByTestId("write-document");
  await waitFor(() => expect(document.querySelector(".rt .ProseMirror")).toBeTruthy());
}

const layoutOf = () => screen.getByTestId("entry-editor").getAttribute("data-layout");
const body = (): { dom: HTMLElement; editor: Editor } => {
  const dom = document.querySelector<HTMLElement & { editor?: Editor }>('.rt[data-path="body"] .ProseMirror')!;
  return { dom, editor: dom.editor! };
};

describe("the layout", () => {
  it("shows the starting content the core filled in as ordinary field values", async () => {
    const h = host({ fields: { summary: "Starting summary", body: doc({ type: "paragraph", content: [{ type: "text", text: "Before you start" }] }) } });
    await open(h);
    expect(screen.getByRole("textbox", { name: "Summary" })).toHaveProperty("value", "Starting summary");
    expect(body().dom.textContent).toContain("Before you start");
  });
  it("makes the first text field the title and the next the subtitle, every grouped (or built-in) field a chip, and labels the places after the first long one", () => {
    const model = readForm(manifest, "en");
    const layout = writeLayout(model.types.get("article")!);
    expect(layout.places.map((p) => [p.field.key, p.role, p.labelled])).toEqual([
      ["heading", "title", false],
      ["summary", "lede", false],
      ["hero", "asset", false],
      ["body", "text", false],
      ["sections", "list", true],
    ]);
    expect(layout.chips.map((g) => [g.group, g.fields.map((f) => f.key)])).toEqual([
      [null, ["slug"]],
      ["Details", ["publishedOn", "author", "note"]],
    ]);
  });

  it("finds a list's one text-like type: a component whose only field is rich text or multi-line text", () => {
    const model = readForm(manifest, "en");
    expect(textLikeType(model, ["banner", "quote"])).toMatchObject({ type: "quote", field: { key: "text" } });
    expect(textLikeType(model, ["banner"])).toBeNull();
  });

  it("shows a computed value's display name as a chip, in its group, and leaves a [Hidden] one out", async () => {
    const model = JSON.parse(JSON.stringify(manifest)) as {
      types: { key: string; computed?: { [key: string]: Json }[] }[];
      labels: { nb: { [key: string]: Json } };
    };
    const article = model.types.find((t) => t.key === "article")!;
    article.computed = [
      { key: "plainCount", kind: "number", label: "Plain count" },
      { key: "readingTime", kind: "number", label: "Reading time", group: "Details" },
      { key: "secretScore", kind: "number", label: "Secret score", hidden: true },
    ];
    model.labels.nb["article.readingTime"] = "Lesetid";
    const read = readForm(model as unknown as Json, "en");
    const layout = writeLayout(read.types.get("article")!);
    expect(layout.chips.map((g) => [g.group, g.fields.map((f) => f.key)])).toEqual([
      [null, ["slug", "plainCount"]],
      ["Details", ["publishedOn", "author", "note", "readingTime"]],
    ]);
    expect(layout.places.flatMap((p) => p.field.key)).not.toContain("secretScore");

    const h = host({ manifest: model as unknown as Json, fields: { readingTime: 3, plainCount: 4 } });
    await open(h);
    const chips = screen.getByRole("group", { name: "About this article" });
    expect(within(chips).getByRole("button", { name: /Reading time/ })).toBeTruthy();
    expect(within(chips).getByRole("button", { name: /Plain count/ })).toBeTruthy();
    expect(within(chips).queryByRole("button", { name: /Secret score/ })).toBeNull();
    expect(screen.queryByText("Secret score")).toBeNull();

    // In Norwegian, the label is the translation, both as the chip's label and in the layout's groups.
    const nb = readForm(model as unknown as Json, "nb");
    expect(nb.types.get("article")!.fields.find((f) => f.key === "readingTime")!.label).toBe("Reading time");
    expect(nb.labels["article.readingTime"]).toBe("Lesetid");
    cleanup();
    const hNb = host({ manifest: model as unknown as Json, fields: { readingTime: 3, plainCount: 4 } });
    renderAt(`/admin/entries/${ID}?locale=en`, hNb, { previewUrl: PREVIEW, browserLanguages: ["nb-NO"] });
    await screen.findByTestId("write-document");
    const nbChips = screen.getByRole("group", { name: "Om denne: artikkel" });
    expect(within(nbChips).getByRole("button", { name: /Lesetid/ })).toBeTruthy();
  });
});

describe("write mode", () => {
  it("lays the entry out as a document on a wide screen, with the preview, problems and details as tabs beside it", async () => {
    const fake = host();
    await open(fake);
    expect(layoutOf()).toBe("write");
    const title = screen.getByRole("textbox", { name: "Heading" });
    expect(title).toHaveProperty("value", "Hello");
    expect(title.getAttribute("placeholder")).toBe("Give it a heading");
    expect(title.closest(".form-field")!.querySelector(".field-label")!.classList.contains("visually-hidden")).toBe(true);
    // The chips under the title: the slug, then Details.
    const chips = screen.getByRole("group", { name: "About this article" });
    expect(within(chips).getAllByRole("button").map((b) => b.getAttribute("data-chip"))).toEqual(["slug", "publishedOn", "author", "note"]);
    expect(within(chips).getByRole("button", { name: /^Author\s*:\s*Ingrid$/ })).toBeTruthy();
    expect(within(chips).getByRole("button", { name: "Add Published on" })).toBeTruthy();
    // Beside it: Preview, Problems and Details; the document isn't a tab.
    const side = screen.getByRole("tablist", { name: "Preview, problems and details" });
    expect(within(side).getAllByRole("tab").map((t) => t.textContent)).toEqual(["Preview", "Problems", "Details"]);
    expect(screen.queryByRole("tablist", { name: "Fields, problems and details" })).toBeNull();
    expect(screen.getByTestId("editor-canvas").hidden).toBe(false);
    // Preview in the header folds the column away, and back.
    const preview = screen.getByTestId("editor-preview-open");
    expect(preview.getAttribute("aria-pressed")).toBe("true");
    fireEvent.click(preview);
    await waitFor(() => expect(screen.getByTestId("entry-editor").getAttribute("data-side")).toBe("closed"));
    expect(screen.getByTestId("editor-canvas").hidden).toBe(true);
    fireEvent.click(preview);
    await waitFor(() => expect(screen.getByTestId("entry-editor").getAttribute("data-side")).toBe("preview"));
    fireEvent.click(within(side).getByRole("tab", { name: "Details" }));
    await waitFor(() => expect(screen.getByTestId("entry-editor").getAttribute("data-side")).toBe("panel"));
    expect(screen.getByTestId("editor-canvas").hidden).toBe(true);
    expect(await axeViolations()).toEqual([]);
  });

  it("switches to Canvas and back from the header, remembering the choice for the type", async () => {
    const fake = host();
    await open(fake);
    const choice = screen.getByRole("radiogroup", { name: "How the editor is laid out" });
    expect(within(choice).getByRole("radio", { name: "Write" }).getAttribute("aria-checked")).toBe("true");
    const canvas = screen.getByTestId("editor-canvas");
    fireEvent.click(within(choice).getByRole("radio", { name: "Canvas" }));
    await waitFor(() => expect(layoutOf()).toBe("canvas"));
    expect(screen.queryByTestId("write-document")).toBeNull();
    expect(screen.getByRole("tablist", { name: "Fields, problems and details" })).toBeTruthy();
    // The same preview, never made again.
    expect(screen.getByTestId("editor-canvas")).toBe(canvas);
    expect(await screen.findByText("Canvas: the fields beside the preview.")).toBeTruthy();
    cleanup();
    renderAt(`/admin/entries/${ID}?locale=en`, fake, { previewUrl: PREVIEW });
    await waitFor(() => expect(layoutOf()).toBe("canvas"));
  });

  it("shows the document in a Write tab on a narrow screen, and the form while translating", async () => {
    viewport(900);
    const fake = host();
    await open(fake);
    expect(layoutOf()).toBe("narrow");
    expect(screen.getByRole("tab", { name: "Write" }).getAttribute("aria-selected")).toBe("true");
    fireEvent.click(screen.getByTestId("translation-toggle"));
    await waitFor(() => expect(screen.queryByTestId("write-document")).toBeNull());
    expect(screen.queryByTestId("editor-arrangement")).toBeNull();
    expect(screen.getByRole("tab", { name: "Fields" })).toBeTruthy();
  });

  it("widened from a narrow screen with focus lost, focuses the side column's tab shown", async () => {
    viewport(900);
    const fake = host();
    await open(fake);
    expect(layoutOf()).toBe("narrow");
    (document.activeElement as HTMLElement | null)?.blur();
    act(() => {
      viewport(1440);
      window.dispatchEvent(new Event("resize"));
    });
    await waitFor(() => expect(layoutOf()).toBe("write"));
    await waitFor(() => expect(document.activeElement?.getAttribute("role")).toBe("tab"));
    expect(document.activeElement?.closest(".editor-side")).toBeTruthy();
    expect(document.activeElement?.getAttribute("aria-selected")).toBe("true");
  });

  it("goes on with Enter from the title and the subtitle, and back with ArrowUp at a place's start", async () => {
    const fake = host();
    await open(fake);
    const title = screen.getByRole("textbox", { name: "Heading" });
    const summary = screen.getByRole("textbox", { name: "Summary" });
    title.focus();
    fireEvent.keyDown(title, { key: "Enter" });
    expect(document.activeElement).toBe(summary);
    (summary as HTMLTextAreaElement).setSelectionRange(0, 0);
    fireEvent.keyDown(summary, { key: "ArrowUp" });
    expect(document.activeElement).toBe(title);
    summary.focus();
    fireEvent.keyDown(summary, { key: "Enter" });
    // Over the picture (chosen, not written) into the text.
    await waitFor(() => expect(document.activeElement?.closest('[data-path="body"]')).toBeTruthy());
    expect(document.activeElement?.closest('[data-path="hero"]')).toBeNull();
    // Enter wrote no line break and sent no form.
    expect(patches(fake)).toHaveLength(0);
  });

  it("shows a problem with a block itself on the block, and marks the chip of a field with one inside it", async () => {
    const says = "'sections' doesn't allow the component type 'banner'";
    const fake = host({
      warnings: [
        { code: "fieldInvalid", path: "/fields/sections/0/type", message: says },
        { code: "fieldInvalid", path: "/fields/note/content/0/content/1/type", message: "'note' doesn't allow the node 'heading'" },
      ],
    });
    await open(fake);
    const heading = screen.getByRole("textbox", { name: /Heading/ });
    fireEvent.change(heading, { target: { value: "Again" } });
    fireEvent.blur(heading);
    const block = document.querySelector('[data-item-path="sections[k:s1]"]') as HTMLElement;
    await within(block).findByText(says);
    const described = block.querySelector(".item-toggle")!.getAttribute("aria-describedby")!;
    expect(document.getElementById(described)?.textContent).toContain(says);
    expect(document.querySelector('[data-chip="note"]')!.hasAttribute("data-attention")).toBe(true);
    expect(document.querySelector('[data-chip="author"]')!.hasAttribute("data-attention")).toBe(false);
    expect(await axeViolations()).toEqual([]);
  });

  it("opens a chip's field in a popover, which Escape closes back to the chip; Go to field opens it too", async () => {
    const fake = host();
    await open(fake);
    const chip = screen.getByRole("button", { name: "Add Published on" });
    fireEvent.click(chip);
    const popover = await screen.findByRole("dialog", { name: "Published on" });
    expect(chip.getAttribute("aria-expanded")).toBe("true");
    expect(chip.getAttribute("aria-controls")).toBe(popover.id);
    expect(await axeViolations()).toEqual([]);
    fireEvent.keyDown(popover, { key: "Escape" });
    await waitFor(() => expect(screen.queryByRole("dialog", { name: "Published on" })).toBeNull());
    await waitFor(() => expect(document.activeElement).toBe(chip));

    act(() => {
      document.dispatchEvent(new CustomEvent(REVEAL_EVENT, { detail: "author" }));
    });
    expect(await screen.findByRole("dialog", { name: "Author" })).toBeTruthy();
    fireEvent.click(screen.getByTestId("write-chip-done"));
    await waitFor(() => expect(screen.queryByRole("dialog", { name: "Author" })).toBeNull());
  });

  it("closes a chip's popover on Escape from formatted text, which its editor always prevents", async () => {
    const fake = host();
    await open(fake);
    const chip = screen.getByRole("button", { name: "Add Note" });
    fireEvent.click(chip);
    const popover = await screen.findByRole("dialog", { name: "Note" });
    const text = await waitFor(() => {
      const pm = popover.querySelector<HTMLElement>(".ProseMirror");
      if (pm === null) throw new Error("no editor yet");
      return pm;
    });
    // ProseMirror handles Escape (keyCode 27) itself and prevents its default.
    fireEvent.keyDown(text, { key: "Escape", keyCode: 27 });
    await waitFor(() => expect(screen.queryByRole("dialog", { name: "Note" })).toBeNull());
    await waitFor(() => expect(document.activeElement).toBe(chip));
  });

  it("adds to a component list from its last line: / lists its types, and typing makes an item of its one text-like type", async () => {
    const fake = host();
    await open(fake);
    const line = screen.getByRole("combobox", { name: "Add to Sections" });
    expect(line.getAttribute("placeholder")).toBe("Write here, or type / to add to Sections");
    fireEvent.change(line, { target: { value: "/" } });
    const listbox = await screen.findByRole("listbox", { name: "Insert into Sections" });
    expect(within(within(listbox).getByRole("group", { name: "In Sections" })).getAllByRole("option").map((o) => o.querySelector(".slash-label")!.textContent)).toEqual(["Banner", "Quote"]);
    expect(line.getAttribute("aria-expanded")).toBe("true");
    expect(line.getAttribute("aria-activedescendant")).toBe(within(listbox).getAllByRole("option")[0]!.id);
    expect(await axeViolations()).toEqual([]);
    fireEvent.change(line, { target: { value: "/ban" } });
    fireEvent.keyDown(line, { key: "Enter" });
    await waitFor(() => expect(screen.getAllByRole("textbox", { name: "Headline" })).toHaveLength(2));

    fireEvent.change(line, { target: { value: "W" } });
    const quotation = await screen.findByRole("textbox", { name: "Quotation" });
    await waitFor(() => expect(document.activeElement).toBe(quotation));
    expect(quotation).toHaveProperty("value", "W");
    fireEvent.blur(quotation);
    type Op = { op: string; after?: string; value?: { type: string; fields: Json } };
    const ops = () => patches(fake).flatMap((c) => (c.body as { ops?: Op[] }).ops ?? []);
    await waitFor(() => expect(ops()).toHaveLength(2));
    expect(ops()[0]).toMatchObject({ op: "insert", path: "sections", after: "s1", value: { type: "banner" } });
    expect(ops()[1]).toMatchObject({ op: "insert", path: "sections", value: { type: "quote", fields: { text: "W" } } });
  });

  it("links an entry with @ in write mode and Escape closes the menu, keeping the text and the document", async () => {
    const fake = host();
    await open(fake);
    const { dom, editor } = body();
    act(() => {
      editor.commands.focus("end");
      editor.commands.insertContent(" @another");
    });
    const listbox = await screen.findByRole("listbox", { name: "Link to an entry in Text" });
    expect(within(listbox).getAllByRole("option")).toHaveLength(1);
    const inside = within(listbox).getByRole("option");
    expect(inside.textContent).toContain("Another article");
    expect(inside.textContent).toContain("Article · /news/another");
    fireEvent.keyDown(dom, { key: "Enter" });
    await waitFor(() => expect(screen.queryByTestId("slash-menu")).toBeNull());
    const last = editor.state.doc.lastChild!;
    expect(last.textContent).toBe("Some text. Another article");
    const link = last.content.child(last.content.childCount - 1);
    expect(link.text).toBe("Another article");
    expect(link.marks.find((m) => m.type.name === "link")!.attrs).toMatchObject({
      kind: "internal",
      ref: { id: TARGET, type: "article", sys: { title: "Another article", url: "/news/another" } },
    });

    // Escape closes the @ menu without leaving the write document, and leaves what was typed.
    act(() => {
      editor.commands.insertContent(" @ban");
    });
    await screen.findByRole("listbox", { name: "Link to an entry in Text" });
    fireEvent.keyDown(dom, { key: "Escape" });
    await waitFor(() => expect(screen.queryByTestId("slash-menu")).toBeNull());
    expect(screen.getByTestId("write-document")).toBeTruthy();
    expect(editor.state.doc.lastChild!.textContent).toBe("Some text. Another article @ban");
  });

  it("goes from the text to another place by the / menu, and Escape brings the caret back where it was", async () => {
    const fake = host();
    await open(fake);
    const { dom, editor } = body();
    act(() => {
      editor.commands.focus("end");
      editor.commands.insertContent(" /ban");
    });
    const listbox = await screen.findByRole("listbox", { name: "Insert into Text" });
    const elsewhere = within(listbox).getByRole("group", { name: "Elsewhere in this article" });
    const banner = within(elsewhere).getByRole("option", { name: /Banner/ });
    expect(banner.textContent).toContain("→ Sections");
    fireEvent.click(banner);
    await waitFor(() => expect(screen.getAllByRole("textbox", { name: "Headline" })).toHaveLength(2));
    // The slash and its query are gone from the text; the caret is in the new banner, and the way back shows.
    expect(editor.state.doc.textContent).toBe("Some text. ");
    await waitFor(() => expect(document.activeElement).toBe(screen.getAllByRole("textbox", { name: "Headline" })[1]));
    expect(screen.getByTestId("write-back").textContent).toContain("Back to where you were");
    fireEvent.keyDown(document.activeElement!, { key: "Escape" });
    await waitFor(() => expect(screen.queryByTestId("write-back")).toBeNull());
    await waitFor(() => expect(document.activeElement).toBe(dom));
    expect(editor.state.selection.from).toBe(editor.state.doc.content.size - 1);
  });

  it("puts what is typed before the caret reaches the new item into that item, not a new one per key", async () => {
    const fake = host();
    await open(fake);
    const line = screen.getByRole("combobox", { name: "Add to Sections" });
    fireEvent.change(line, { target: { value: "W" } });
    fireEvent.change(line, { target: { value: "i" } });
    fireEvent.change(line, { target: { value: "n" } });
    const quotation = await screen.findByRole("textbox", { name: "Quotation" });
    await waitFor(() => expect(document.activeElement).toBe(quotation));
    expect(quotation).toHaveProperty("value", "Win");
    expect(screen.getAllByRole("textbox", { name: "Quotation" })).toHaveLength(1);
  });

  it("goes up from a list's line into its last item, and ArrowUp inside an item stays in the list", async () => {
    const fake = host();
    await open(fake);
    const line = screen.getByRole("combobox", { name: "Add to Sections" });
    line.focus();
    fireEvent.keyDown(line, { key: "ArrowUp" });
    const text = document.querySelector<HTMLTextAreaElement>("[data-item-path] textarea")!;
    await waitFor(() => expect(document.activeElement?.closest('[data-item-path]')).toBeTruthy());
    text.focus();
    text.setSelectionRange(0, 0);
    fireEvent.keyDown(text, { key: "ArrowUp" });
    await new Promise((r) => setTimeout(r, 50));
    expect(document.activeElement).toBe(text);
  });

  it("leaves Escape to a list line's open menu while there is a way back, and to the side's panels", async () => {
    const fake = host();
    await open(fake);
    const { editor } = body();
    act(() => {
      editor.commands.focus("end");
      editor.commands.insertContent(" /ban");
    });
    const listbox = await screen.findByRole("listbox", { name: "Insert into Text" });
    fireEvent.click(within(listbox).getByRole("option", { name: /Banner/ }));
    await screen.findByTestId("write-back");
    const line = screen.getByRole("combobox", { name: "Add to Sections" });
    line.focus();
    fireEvent.change(line, { target: { value: "/" } });
    await screen.findByRole("listbox", { name: "Insert into Sections" });
    fireEvent.keyDown(line, { key: "Escape" });
    await waitFor(() => expect(screen.queryByRole("listbox", { name: "Insert into Sections" })).toBeNull());
    expect(screen.getByTestId("write-back")).toBeTruthy();
    const details = screen.getByRole("tab", { name: "Details" });
    details.focus();
    fireEvent.keyDown(details, { key: "Escape" });
    expect(screen.getByTestId("write-back")).toBeTruthy();
  });

  it("doesn't offer a single component that was just filled in, and never replaces it", async () => {
    let release: () => void = () => {};
    const hold = new Promise<void>((resolve) => (release = resolve));
    const withFact = JSON.parse(JSON.stringify(manifest)) as { types: { key: string; fields: { [key: string]: Json }[] }[] };
    const articleFields = withFact.types.find((t) => t["key"] === "article")!.fields;
    articleFields.splice(articleFields.findIndex((f) => f["key"] === "sections"), 0, { key: "fact", kind: "component", components: ["banner"], label: "Fact box", localized: true, nullable: true });
    const fake = host({ manifest: withFact as unknown as Json, hold });
    await open(fake);
    fireEvent.click(within(document.querySelector('[data-path="fact"]') as HTMLElement).getByRole("button", { name: /Banner/ }));
    const headline = await waitFor(() => {
      const el = document.querySelector('[data-path="fact.headline"] input') as HTMLInputElement | null;
      expect(el).toBeTruthy();
      return el!;
    });
    fireEvent.change(headline, { target: { value: "My important fact" } });
    const { editor } = body();
    act(() => {
      editor.commands.focus("end");
      editor.commands.insertContent(" /ban");
    });
    const listbox = await screen.findByRole("listbox", { name: "Insert into Text" });
    const options = within(listbox).getAllByRole("option").map((o) => o.textContent ?? "");
    expect(options.some((text) => text.includes("Fact box"))).toBe(false);
    expect(options).toEqual(["Banner→ Sections"]);
    release();
    expect((document.querySelector('[data-path="fact.headline"] input') as HTMLInputElement).value).toBe("My important fact");
  });

  it("keeps the focus where it is in a chip's popover while the field changes", async () => {
    const fake = host();
    await open(fake);
    fireEvent.click(screen.getByRole("button", { name: "Add Published on" }));
    const popover = await screen.findByRole("dialog", { name: "Published on" });
    const done = within(popover).getByTestId("write-chip-done");
    await waitFor(() => expect(popover.contains(document.activeElement)).toBe(true));
    done.focus();
    fireEvent.change(within(popover).getByLabelText("Published on"), { target: { value: "2026-10-01" } });
    await new Promise((r) => setTimeout(r, 50));
    expect(document.activeElement).toBe(done);
    // The chip outside the popover shows the new value at once (it is a row of its own).
    await waitFor(() => expect(document.querySelector('[data-chip="publishedOn"]')?.textContent).toContain("2026"));
  });

  it("offers no elsewhere item for a place the actor may not change", async () => {
    const fake = host({ readOnlyFields: ["sections"] });
    await open(fake);
    const { editor } = body();
    act(() => {
      editor.commands.focus("end");
      editor.commands.insertContent(" /");
    });
    const listbox = await screen.findByRole("listbox", { name: "Insert into Text" });
    expect(within(listbox).queryByRole("group", { name: "Elsewhere in this article" })?.textContent ?? "").not.toContain("Sections");
  });

  it("speaks Norwegian", async () => {
    const fake = host();
    await open(fake, ["nb-NO"]);
    expect(screen.getByRole("textbox", { name: "Heading" }).getAttribute("placeholder")).toBe("Gi den en overskrift");
    expect(screen.getByRole("group", { name: "Om denne: artikkel" })).toBeTruthy();
    expect(screen.getByRole("radiogroup", { name: "Hvordan redigeringen er lagt opp" })).toBeTruthy();
    expect(await axeViolations()).toEqual([]);
  });
});

describe("an entry opened at a field (?field=)", () => {
  const focused = () => document.activeElement?.closest("[data-path]")?.getAttribute("data-path") ?? null;
  const gate = () => {
    let release = () => {};
    const held = new Promise<void>((resolve) => (release = resolve));
    return { held, release };
  };

  it("keeps the field focused when an entry without a page, opened from the preview, settles in its own arrangement", async () => {
    const pages = gate();
    const fake = host({ uses: pages.held });
    await open(fake);
    const iframe = await screen.findByTestId<HTMLIFrameElement>("preview-frame");
    const site = { postMessage: () => {} };
    Object.defineProperty(iframe, "contentWindow", { configurable: true, get: () => site });
    const say = (data: Json) => window.dispatchEvent(new MessageEvent("message", { data, origin: "https://www.example.com", source: site as unknown as Window }));
    act(() => {
      say({ type: "aronia:ready", version: PREVIEW_PROTOCOL_VERSION, path: "/news/hello" });
      iframe.focus();
      say({ type: "aronia:focus", version: PREVIEW_PROTOCOL_VERSION, entry: AUTHOR, locale: "en", path: "name" });
    });
    // Its form shows in the article's arrangement until the pages that use it are read.
    await waitFor(() => expect(focused()).toBe("name"));
    expect(layoutOf()).toBe("write");
    const name = document.activeElement;
    act(() => pages.release());
    await waitFor(() => expect(layoutOf()).toBe("canvas"));
    expect(focused()).toBe("name");
    // The same input, so what was typed and where the caret was stay too.
    expect(document.activeElement).toBe(name);
    expect(screen.getByTestId("preview-frame")).toBe(iframe);
  });

  // Opened by its address (a link, a reload): the form is there before the sites are, and with them the arrangement.
  it.each([
    { layout: "write", width: 1440, choice: null, path: "summary" },
    { layout: "write", width: 1440, choice: null, path: "sections[k:s1].headline" },
    { layout: "write", width: 1440, choice: null, path: "publishedOn" },
    { layout: "canvas", width: 1440, choice: "canvas", path: "summary" },
    { layout: "canvas", width: 1440, choice: "canvas", path: "sections[k:s1].headline" },
    { layout: "narrow", width: 900, choice: null, path: "sections[k:s1].headline" },
  ])("focuses $path in the $layout arrangement once that is known", async ({ layout, width, choice, path }) => {
    viewport(width);
    const sites = gate();
    const fake = host({ sitesRead: sites.held });
    if (choice) for (const user of ["-", "ola@example.com"]) localStorage.setItem(`aronia:arrangement:${user}:article`, choice);
    renderAt(`/admin/entries/${ID}?locale=en&field=${encodeURIComponent(path)}`, fake, { previewUrl: PREVIEW });
    await waitFor(() => expect(focused()).toBe(path), { timeout: 3000 });
    expect(layoutOf()).toBe("plain");
    act(() => sites.release());
    await waitFor(() => expect(layoutOf()).toBe(layout));
    expect(focused()).toBe(path);
  });
});
