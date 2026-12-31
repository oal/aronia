// Write mode (docs/spec/13-admin.md#write-mode): a `[WriteMode]` type's entry laid out as one document from its fields'
// order and groups, through the form's own rows. The layout model; the document on the stage in Edit, with the page in
// Browse and the form while translating; Enter and ArrowUp between places; chips and their popover (Go to field opens
// one); a component list's last line; and the `/` menu going elsewhere and Escape coming back.
import { readFileSync } from "node:fs";
import { dirname, join } from "node:path";
import { fileURLToPath } from "node:url";
import { PREVIEW_PROTOCOL_VERSION } from "@aronia-cms/preview/protocol";
import type { Editor } from "@tiptap/core";
import { act, cleanup, fireEvent, screen, waitFor, within } from "@testing-library/react";
import { afterEach, beforeEach, describe, expect, it } from "vitest";
import { accessOf, axeViolations, fakeHost, openDrawer, renderAt, type Call, type Json } from "./harness.js";
import { REVEAL_EVENT } from "../src/editor/lists.js";
import { focusInto } from "../src/editor/write/focus.js";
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
  renderAt(`/admin/entries/${ID}?locale=en&mode=edit`, fake, { previewUrl: PREVIEW, ...(languages ? { browserLanguages: languages } : {}) });
  await screen.findByTestId("write-document");
  await waitFor(() => expect(document.querySelector(".rt .ProseMirror")).toBeTruthy());
}

const stageOf = () => screen.getByTestId("entry-editor").getAttribute("data-stage");
const body = (): { dom: HTMLElement; editor: Editor } => {
  const dom = document.querySelector<HTMLElement & { editor?: Editor }>('.rt[data-path="body"] .ProseMirror')!;
  return { dom, editor: dom.editor! };
};

const headingNode = (level: number, text: string): Json => ({ type: "heading", attrs: { level }, content: [{ type: "text", text }] });
const paragraphNode = (text: string): Json => ({ type: "paragraph", content: [{ type: "text", text }] });

/** Opens the article with the starting body, then reaches the text by Enter from the summary. */
async function enterBody(startingBody: Json) {
  const fake = host({ fields: { heading: "Planting garlic", summary: "Cloves in by October.", body: startingBody } });
  await open(fake);
  const summary = screen.getByRole("textbox", { name: "Summary" });
  summary.focus();
  fireEvent.keyDown(summary, { key: "Enter" });
  await waitFor(() => expect(document.activeElement?.closest('[data-path="body"]')).toBeTruthy());
  return { fake, ...body() };
}

describe("text that isn't a value yet", () => {
  const withNumber = { ...(manifest as { [key: string]: Json }), types: (manifest as { types: { key: string; fields: Json[] }[] }).types.map((t) => (t.key === "article" ? { ...t, fields: [...t.fields, { key: "minutes", kind: "number", label: "Minutes", nullable: true }] } : t)) } as unknown as Json;
  const minutes = () => screen.getByRole<HTMLInputElement>("textbox", { name: /^Minutes/ });
  const stage = () => screen.getByTestId("entry-editor").getAttribute("data-mode");

  it("isn't lost by leaving the document: every way out asks, and going on keeps it", async () => {
    const fake = host({ manifest: withNumber, fields: { minutes: 5 } });
    const { router } = renderAt(`/admin/entries/${ID}?locale=en`, fake, { previewUrl: PREVIEW });
    await waitFor(() => expect(screen.queryByTestId("editor-mode-edit")).not.toBeNull());
    fireEvent.click(screen.getByTestId("editor-mode-edit"));
    await waitFor(() => expect(stage()).toBe("edit"));
    // Nothing unfinished: nothing is asked.
    fireEvent.click(screen.getByTestId("editor-mode-browse"));
    await waitFor(() => expect(stage()).toBe("browse"));
    fireEvent.click(screen.getByTestId("editor-mode-edit"));
    await waitFor(() => expect(stage()).toBe("edit"));
    fireEvent.change(minutes(), { target: { value: "12x" } });
    // The browser's Back and a reload are asked about in `scripts/admin-shots.mjs`: the history of a test does neither.
    const ways: [string, () => unknown][] = [
      ["the bar's Browse", () => fireEvent.click(screen.getByTestId("editor-mode-browse"))],
      ["the bar's Translate", () => fireEvent.click(screen.getByTestId("editor-mode-translate"))],
      ["the address", () => void router.navigate({ to: "/entries/$id", params: { id: ID }, search: { locale: "en", mode: "browse" } })],
      ["another page", () => void router.navigate({ to: "/content" })],
    ];
    for (const [way, go] of ways) {
      act(() => void go());
      const dialog = await screen.findByTestId("unfinished-dialog");
      expect(dialog.textContent, way).toContain("incomplete");
      fireEvent.click(within(dialog).getByRole("button", { name: "Continue editing" }));
      await waitFor(() => expect(screen.queryByTestId("unfinished-dialog")).toBeNull());
      expect(stage(), way).toBe("edit");
      expect(minutes().value, way).toBe("12x");
    }
    fireEvent.click(screen.getByTestId("editor-mode-browse"));
    fireEvent.click(within(await screen.findByTestId("unfinished-dialog")).getByRole("button", { name: "Discard and leave" }));
    await waitFor(() => expect(stage()).toBe("browse"));
  });

  it("staying drops the field that was offered in Browse: a later Edit doesn't go there", async () => {
    const fake = host({ manifest: withNumber, fields: { minutes: 5 } });
    renderAt(`/admin/entries/${ID}?locale=en`, fake, { previewUrl: PREVIEW });
    await waitFor(() => expect(stage()).toBe("browse"));
    const iframe = await screen.findByTestId<HTMLIFrameElement>("preview-frame");
    const site = { postMessage: () => {} };
    Object.defineProperty(iframe, "contentWindow", { configurable: true, get: () => site });
    const say = (data: object) =>
      act(() => {
        iframe.focus();
        window.dispatchEvent(new MessageEvent("message", { data: { version: PREVIEW_PROTOCOL_VERSION, ...data }, origin: "https://www.example.com", source: site as unknown as Window }));
      });
    say({ type: "aronia:ready", path: "/news/hello", features: ["browse", "offer"] });
    const typed = document.querySelector<HTMLInputElement>('[data-path="minutes"] input')!;
    fireEvent.change(typed, { target: { value: "12x" } });
    const word = { x: 10, y: 200, width: 50, height: 20 };
    say({ type: "aronia:offer", offer: { entry: ID, locale: "en", path: "heading", rect: word, word, caret: { text: "Hello", nth: 0, at: 2, from: 0, to: 5 } } });
    fireEvent.click(await screen.findByTestId("edit-here"));
    fireEvent.click(within(await screen.findByTestId("unfinished-dialog")).getByRole("button", { name: "Continue editing" }));
    await waitFor(() => expect(screen.queryByTestId("unfinished-dialog")).toBeNull());
    fireEvent.click(screen.getByTestId("editor-mode-edit"));
    fireEvent.click(within(await screen.findByTestId("unfinished-dialog")).getByRole("button", { name: "Discard and leave" }));
    await waitFor(() => expect(stage()).toBe("edit"));
    await act(() => new Promise((resolve) => setTimeout(resolve, 100)));
    expect(document.activeElement?.closest('[data-path="heading"]') ?? null).toBeNull();
  });

  it("stays where the fields do: Browse and Translate share the form", async () => {
    const fake = host({ manifest: withNumber, fields: { minutes: 5 } });
    renderAt(`/admin/entries/${ID}?locale=en&mode=translate`, fake, { previewUrl: PREVIEW });
    await waitFor(() => expect(stage()).toBe("translate"));
    fireEvent.change(minutes(), { target: { value: "12x" } });
    fireEvent.click(screen.getByTestId("editor-mode-browse"));
    await waitFor(() => expect(stage()).toBe("browse"));
    expect(screen.queryByTestId("unfinished-dialog")).toBeNull();
    expect(document.querySelector<HTMLInputElement>('[data-path="minutes"] input')!.value).toBe("12x");
  });
});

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
    renderAt(`/admin/entries/${ID}?locale=en&mode=edit`, hNb, { previewUrl: PREVIEW, browserLanguages: ["nb-NO"] });
    await screen.findByTestId("write-document");
    const nbChips = screen.getByRole("group", { name: "Om denne (artikkel)" });
    expect(within(nbChips).getByRole("button", { name: /Lesetid/ })).toBeTruthy();
  });
});

describe("write mode", () => {
  it("lays the entry out as a document on the stage, with problems and details in the drawer", async () => {
    const fake = host();
    await open(fake);
    expect(stageOf()).toBe("document");
    const title = screen.getByRole("textbox", { name: "Heading" });
    expect(title).toHaveProperty("value", "Hello");
    expect(title.getAttribute("placeholder")).toBe("Give it a heading");
    expect(title.closest(".form-field")!.querySelector(".field-label")!.classList.contains("visually-hidden")).toBe(true);
    // The chips under the title: the slug, then Details.
    const chips = screen.getByRole("group", { name: "About this article" });
    expect(within(chips).getAllByRole("button").map((b) => b.getAttribute("data-chip"))).toEqual(["slug", "publishedOn", "author", "note"]);
    expect(within(chips).getByRole("button", { name: /^Author\s*:\s*Ingrid$/ })).toBeTruthy();
    expect(within(chips).getByRole("button", { name: "Add Published on" })).toBeTruthy();
    // The page isn't there while the person writes, and the drawer has no second form.
    expect(screen.getByTestId("editor-canvas").hidden).toBe(true);
    await openDrawer("details");
    expect(within(screen.getByTestId("editor-drawer")).getAllByRole("tab").map((t) => t.textContent)).toEqual(["Problems", "Details"]);
    expect(await axeViolations()).toEqual([]);
  });

  it("shows the page in Browse, the document in Edit and the form in Translate, one form and one frame throughout", async () => {
    renderAt(`/admin/entries/${ID}?locale=en`, host(), { previewUrl: PREVIEW });
    const frame = await screen.findByTestId("preview-frame");
    expect(stageOf()).toBe("page");
    fireEvent.click(screen.getByTestId("editor-mode-edit"));
    await waitFor(() => expect(stageOf()).toBe("document"));
    await screen.findByTestId("write-document");
    expect(screen.getByTestId("preview-frame")).toBe(frame);
    fireEvent.click(screen.getByTestId("editor-mode-translate"));
    await waitFor(() => expect(stageOf()).toBe("form"));
    expect(screen.queryByTestId("write-document")).toBeNull();
    expect(screen.getByTestId("preview-frame")).toBe(frame);
    fireEvent.click(screen.getByTestId("editor-mode-browse"));
    await waitFor(() => expect(stageOf()).toBe("page"));
    expect(screen.getByTestId("preview-frame")).toBe(frame);
  });

  it("puts the caret in the paragraph under a leading heading when Enter reaches the text, and stores what is typed as a paragraph", async () => {
    const startingBody = doc(
      { type: "heading", attrs: { level: 2 }, content: [{ type: "text", text: "Overview" }] },
      { type: "heading", attrs: { level: 2 }, content: [{ type: "text", text: "Details" }] },
    );
    const fake = host({ fields: { heading: "Planting garlic", summary: "Cloves in by October.", body: startingBody } });
    await open(fake);
    const { editor, dom } = body();
    // The editor has a paragraph to write in under each heading; none of them is stored yet.
    expect([...Array(editor.state.doc.childCount)].map((_, index) => editor.state.doc.child(index).type.name)).toEqual(["heading", "paragraph", "heading", "paragraph"]);
    const summary = screen.getByRole("textbox", { name: "Summary" });
    summary.focus();
    fireEvent.keyDown(summary, { key: "Enter" });
    await waitFor(() => expect(document.activeElement?.closest('[data-path="body"]')).toBeTruthy());
    const { $from } = editor.state.selection;
    expect($from.parent.type.name).toBe("paragraph");
    expect($from.parent.textContent).toBe("");
    expect(editor.state.doc.child(0).textContent).toBe("Overview");
    // The hint in the empty paragraph is the field's placeholder, not text.
    expect(dom.querySelector(".is-empty")?.getAttribute("data-placeholder")).toBe("Start writing");
    // What is typed goes into the paragraph under Overview, not into the heading's text.
    act(() => editor.commands.insertContent("Garlic wants a cold spell to split into cloves."));
    expect([...Array(editor.state.doc.childCount)].map((_, index) => [editor.state.doc.child(index).type.name, editor.state.doc.child(index).textContent])).toEqual([
      ["heading", "Overview"],
      ["paragraph", "Garlic wants a cold spell to split into cloves."],
      ["heading", "Details"],
      ["paragraph", ""],
    ]);
    fireEvent.blur(dom);
    await waitFor(() => expect(patches(fake)).toHaveLength(1));
    const stored = (patches(fake)[0]!.body as { set: { body: { content: Json[] } } }).set.body.content;
    expect(stored.map((node) => (node as { type: string }).type)).toEqual(["heading", "paragraph", "heading"]);
    expect(stored[1]).toEqual({ type: "paragraph", content: [{ type: "text", text: "Garlic wants a cold spell to split into cloves." }] });
  });

  it("focuses an existing paragraph right after a heading without adding a slot", async () => {
    const { editor } = await enterBody(doc(headingNode(2, "Overview"), paragraphNode("The first sentence.")));
    expect(editor.state.doc.childCount).toBe(2);
    expect(editor.state.selection.$from.parent.type.name).toBe("paragraph");
    expect(editor.state.selection.$from.parent.textContent).toBe("The first sentence.");
    expect(editor.state.selection.$from.parentOffset).toBe(0);
  });

  it("puts a slot between headings and focuses the existing paragraph after them", async () => {
    const { editor } = await enterBody(doc(headingNode(2, "Overview"), headingNode(2, "Details"), paragraphNode("The details.")));
    expect([...Array(editor.state.doc.childCount)].map((_, index) => editor.state.doc.child(index).type.name)).toEqual(["heading", "paragraph", "heading", "paragraph"]);
    expect(editor.state.doc.child(1).textContent).toBe("");
    expect(editor.state.selection.$from.parent.type.name).toBe("paragraph");
    expect(editor.state.selection.$from.parent.textContent).toBe("The details.");
    expect(editor.state.selection.$from.parentOffset).toBe(0);
  });

  it.each([
    ["blockquote", { type: "blockquote", content: [paragraphNode("Quoted.")] }],
    ["bulletList", { type: "bulletList", content: [{ type: "listItem", content: [paragraphNode("One.")] }] }],
    ["codeBlock", { type: "codeBlock", content: [{ type: "text", text: "const a = 1;" }] }],
    ["horizontalRule", { type: "horizontalRule" }],
  ] as [string, Json][])("puts a writing slot under a heading followed by %s and focuses it", async (_name, block) => {
    const { editor } = await enterBody(doc(headingNode(2, "Overview"), block));
    expect([...Array(editor.state.doc.childCount)].map((_, index) => editor.state.doc.child(index).type.name)).toEqual(["heading", "paragraph", editor.state.doc.child(2).type.name]);
    expect(editor.state.selection.$from.parent.type.name).toBe("paragraph");
    expect(editor.state.selection.$from.parent.textContent).toBe("");
    expect(editor.state.selection.$from.parentOffset).toBe(0);
  });

  it.each([1, 3])("puts the caret in the slot under a level %i heading", async (level) => {
    const { editor } = await enterBody(doc(headingNode(level, "Overview"), headingNode(level, "Details")));
    expect(editor.state.selection.$from.parent.type.name).toBe("paragraph");
    expect(editor.state.selection.$from.parent.textContent).toBe("");
    expect(editor.state.selection.$from.parentOffset).toBe(0);
  });

  it("leaves the caret at the start of text without headings", async () => {
    const { editor } = await enterBody(doc(paragraphNode("One."), paragraphNode("Two.")));
    expect(editor.state.selection.$from.parent.type.name).toBe("paragraph");
    expect(editor.state.selection.$from.parent.textContent).toBe("One.");
    expect(editor.state.selection.$from.parentOffset).toBe(0);
  });

  it("leaves the caret at the end when asked there", async () => {
    const { editor } = await enterBody(doc(headingNode(2, "Overview"), paragraphNode("The last words.")));
    const row = document.querySelector('[data-path="body"]')!;
    act(() => expect(focusInto(row, "end")).toBe(true));
    expect(editor.state.selection.$from.parent.textContent).toBe("The last words.");
    expect(editor.state.selection.$from.parentOffset).toBe("The last words.".length);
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

  it("keeps the caret where a line break came into the title, which holds one line", async () => {
    await open(host({ fields: { heading: "Hello world" } }));
    const title = screen.getByRole<HTMLTextAreaElement>("textbox", { name: "Heading" });
    const set = Object.getOwnPropertyDescriptor(HTMLTextAreaElement.prototype, "value")!.set!;
    /** What the browser leaves after text is put in at `at`: the new value, the caret behind it, one input event. */
    const put = (text: string, at: number) => {
      set.call(title, title.value.slice(0, at) + text + title.value.slice(at));
      title.setSelectionRange(at + text.length, at + text.length);
      fireEvent.input(title);
    };
    title.focus();
    for (const [text, value, caret] of [
      ["\n", "Hello world", 5],
      [" big\nwide\n", "Hello big wide world", 14],
      ["\r\n", "Hello world", 5],
    ] as const) {
      fireEvent.change(title, { target: { value: "Hello world" } });
      put(text, 5);
      expect(title.value).toBe(value);
      expect([title.selectionStart, title.selectionEnd]).toEqual([caret, caret]);
    }
  });

  it("shows a problem with a block itself on the block, and marks the chip of a field with one inside it", async () => {
    const said = "'sections' doesn't allow the component type 'banner'";
    const says = "“Sections” doesn't allow the component type 'banner'";
    const fake = host({
      warnings: [
        { code: "fieldInvalid", path: "/fields/sections/0/type", message: said },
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

  it("opens a list's types at a tap where a finger is the pointer, and asks for no /", async () => {
    const original = window.matchMedia;
    window.matchMedia = ((query: string) => (query === "(pointer: coarse)" ? { matches: true, media: query, addEventListener: () => undefined, removeEventListener: () => undefined } : original.call(window, query))) as typeof window.matchMedia;
    try {
      await open(host());
      const line = screen.getByRole("combobox", { name: "Add to Sections" });
      expect(line.getAttribute("placeholder")).toBe("Write here, or tap to add to Sections");
      fireEvent.click(line);
      expect(line.getAttribute("aria-expanded")).toBe("true");
      fireEvent.keyDown(line, { key: "Escape" });
      expect(line.getAttribute("aria-expanded")).toBe("false");
      fireEvent.click(line);
      // Tab on a keyboard beside the screen moves on, and adds nothing.
      expect(fireEvent.keyDown(line, { key: "Tab" })).toBe(true);
      expect(screen.getAllByRole("textbox", { name: "Headline" })).toHaveLength(1);
      fireEvent.blur(line);
      expect(line.getAttribute("aria-expanded")).toBe("false");
      fireEvent.click(line);
      fireEvent.click(within(await screen.findByRole("listbox")).getByRole("option", { name: /Banner/ }));
      await waitFor(() => expect(screen.getAllByRole("textbox", { name: "Headline" })).toHaveLength(2));
      expect(line.getAttribute("aria-expanded")).toBe("false");
    } finally {
      window.matchMedia = original;
    }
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
    const elsewhere = within(listbox).getByRole("group", { name: "Other fields in this article" });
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

  it("leaves Escape to a list line's open menu while there is a way back, and to the drawer", async () => {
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
    await openDrawer("details");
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
    expect(screen.getByRole("group", { name: "Om denne (artikkel)" })).toBeTruthy();
    expect(screen.getByRole("radiogroup", { name: "Sidemodus" })).toBeTruthy();
    expect(await axeViolations()).toEqual([]);
  });
});

describe("the sample article's starting content", () => {
  it("is its headings only, with no hint text that could be published", () => {
    const root = join(dirname(fileURLToPath(import.meta.url)), "../../..");
    const manifest = JSON.parse(readFileSync(join(root, "samples/Example.Model/aronia.schema.json"), "utf8")) as { types: { key: string; startingContent?: unknown }[] };
    expect(manifest.types.find((type) => type.key === "article")?.startingContent).toEqual({ body: { $markdown: "## Overview\n\n## Details" } });
  });
});

describe("an entry opened at a field (?field=)", () => {
  const focused = () => document.activeElement?.closest("[data-path]")?.getAttribute("data-path") ?? null;
  const gate = () => {
    let release = () => {};
    const held = new Promise<void>((resolve) => (release = resolve));
    return { held, release };
  };

  it("keeps the field focused when an entry without a page, opened from the preview, settles on its own stage", async () => {
    const pages = gate();
    // Without write mode, so that Edit has the page and its regions.
    const plain = { ...(manifest as { types: { [key: string]: Json }[] }), types: (manifest as { types: { [key: string]: Json }[] }).types.map((t) => ({ ...t, writeMode: false })) };
    const fake = host({ uses: pages.held, manifest: plain as Json });
    renderAt(`/admin/entries/${ID}?locale=en&mode=edit`, fake, { previewUrl: PREVIEW });
    const iframe = await screen.findByTestId<HTMLIFrameElement>("preview-frame");
    const site = { postMessage: () => {} };
    Object.defineProperty(iframe, "contentWindow", { configurable: true, get: () => site });
    const say = (data: Json) => window.dispatchEvent(new MessageEvent("message", { data, origin: "https://www.example.com", source: site as unknown as Window }));
    act(() => {
      say({ type: "aronia:ready", version: PREVIEW_PROTOCOL_VERSION, path: "/news/hello" });
      iframe.focus();
      say({ type: "aronia:focus", version: PREVIEW_PROTOCOL_VERSION, entry: AUTHOR, locale: "en", path: "name" });
    });
    fireEvent.click(await screen.findByTestId("editor-edit-other"));
    // Its form shows on the stage the article had until the pages that use it are read.
    await waitFor(() => expect(focused()).toBe("name"));
    expect(stageOf()).toBe("page");
    const name = document.activeElement;
    act(() => pages.release());
    await act(() => new Promise((r) => setTimeout(r, 50)));
    expect(stageOf()).toBe("page");
    expect(focused()).toBe("name");
    // The same input, so what was typed and where the caret was stay too.
    expect(document.activeElement).toBe(name);
    expect(screen.getByTestId("preview-frame")).toBe(iframe);
  });

  // Opened by its address (a link, a reload): the form is there before the sites are, and with them what has the stage.
  it.each([
    { stage: "document", width: 1440, mode: "edit", path: "summary" },
    { stage: "document", width: 1440, mode: "edit", path: "sections[k:s1].headline" },
    { stage: "document", width: 1440, mode: "edit", path: "publishedOn" },
    { stage: "page", width: 1440, mode: "browse", path: "summary" },
    { stage: "page", width: 1440, mode: "browse", path: "sections[k:s1].headline" },
    { stage: "document", width: 390, mode: "edit", path: "sections[k:s1].headline" },
    { stage: "page", width: 390, mode: "browse", path: "sections[k:s1].headline" },
  ])("focuses $path with the $stage on a stage $width px wide once that is known", async ({ stage, width, mode, path }) => {
    viewport(width);
    const sites = gate();
    const fake = host({ sitesRead: sites.held });
    renderAt(`/admin/entries/${ID}?locale=en&mode=${mode}&field=${encodeURIComponent(path)}`, fake, { previewUrl: PREVIEW });
    await waitFor(() => expect(focused()).toBe(path), { timeout: 3000 });
    // Edit of a type with write mode needs no page to know what has the stage.
    expect(stageOf()).toBe(stage === "document" ? "document" : null);
    act(() => sites.release());
    await waitFor(() => expect(stageOf()).toBe(stage));
    expect(focused()).toBe(path);
  });
});
