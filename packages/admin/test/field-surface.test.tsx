// Fields opened over the page on the stage in Edit (M23): a region's field opens beside it on a press, another takes its
// place, a press elsewhere closes it; a dialog where it would cover its region; a drawer on a phone; changes autosave on
// the entry's one session; Escape asks when something changed; Undo takes back the person's own changes; held entries
// show why; another entry's region says whose it is; an older overlay gets the drawer All fields. With the units beside
// it: what a path opens, undoing, placing.
import { PREVIEW_PROTOCOL_VERSION } from "@aronia-cms/preview/protocol";
import { act, cleanup, fireEvent, render, screen, waitFor, within } from "@testing-library/react";
import { RouterProvider } from "@tanstack/react-router";
import type { Editor } from "@tiptap/core";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { accessOf, axeViolations, fakeHost, invalidEntry, servicesFor, type Call, type Json } from "./harness.js";
import { FakeAdmin, testQueryClient } from "../testing/fakeHost.js";
import { memoryRouter } from "../src/router.js";
import { readForm, shapeOf, type FormModel } from "../src/model/form.js";
import { applyOp, getAt, setAt, topOf, type ListOp } from "../src/model/patch.js";
import { merge, writesTo } from "../src/model/undo.js";
import type { JsonObject } from "../src/model/diff.js";
import { PreviewChannel } from "../src/editor/preview/link.js";
import { fromLocalInput } from "../src/editor/fields.js";
import { builtInEditors } from "../src/editor/builtins.js";
import { placeField } from "../src/editor/surface/fieldPlace.js";
import { placeBeside, placeOn } from "../src/editor/surface/fieldPlacement.js";
import { readVisible } from "../src/editor/surface/useVisible.js";

const BASE = "/api/authoring/v1";
const ID = "0195f3b0-1a2b-7c3d-8e4f-5a6b7c8d9e77";
const AUTHOR = "0195f3b0-1a2b-7c3d-8e4f-5a6b7c8d9e99";
const LINK_TARGET = "0195f3b0-1a2b-7c3d-8e4f-5a6b7c8d9e88";
const ORIGIN = "https://www.example.com";
const FEATURES = ["stega", "patch", "edit", "point", "open"];
const pathOf = (call: Call) => new URL(call.path, "https://cms.example.com").pathname;

const text = (key: string, label: string, more: object = {}) => ({ key, kind: "text", label, localized: true, ...more });
const manifest: Json = {
  types: [
    {
      key: "article",
      name: "Article",
      label: "Article",
      kind: "page",
      localized: true,
      titleField: "heading",
      route: { pattern: "/news/{slug}" },
      fields: [
        { key: "slug", kind: "slug", builtIn: true, required: true, localized: true, nullable: false },
        text("heading", "Heading", { required: true }),
        text("summary", "Summary", { nullable: true }),
        { key: "featured", kind: "boolean", label: "Featured", localized: true },
        text("internal", "Internal", { hidden: true }),
        { key: "sections", kind: "components", label: "Sections", localized: true, components: ["banner"] },
        { key: "seo", kind: "object", label: "Search", object: "seo", localized: true },
        { key: "minutes", kind: "number", format: "int32", label: "Minutes", nullable: true },
        { key: "tags", kind: "list", label: "Tags", item: { kind: "text" } },
        { key: "place", kind: "geo", label: "Place", nullable: true },
        { key: "price", kind: "decimal", label: "Price", nullable: true },
        { key: "data", kind: "json", label: "Data", nullable: true },
        { key: "more", kind: "link", label: "Read more", nullable: true },
        { key: "body", kind: "richText", label: "Text", localized: true },
      ],
    },
    { key: "banner", kind: "component", name: "Banner", label: "Banner", titleField: "headline", fields: [text("headline", "Headline", { required: true }), { key: "wide", kind: "boolean", label: "Wide" }, { key: "size", kind: "number", format: "int32", label: "Size", nullable: true }] },
    { key: "author", kind: "entry", name: "Author", label: "Author", titleField: "name", fields: [text("name", "Name", { required: true })] },
  ],
  objects: [{ name: "seo", fields: [text("title", "Search title", { nullable: true }), text("description", "Search description", { nullable: true })] }],
  enums: [],
  labels: {},
} as unknown as Json;

const banner = (key: string, headline: string): JsonObject => ({ key, type: "banner", sys: { ref: null }, fields: { headline, wide: false } });
const start = (): JsonObject => ({
  slug: "hello",
  heading: "Hello",
  summary: null,
  featured: false,
  internal: "x",
  sections: [banner("a", "Spring"), banner("b", "Autumn"), { key: "s", type: "banner", sys: { ref: "0195f3b0-1a2b-7c3d-8e4f-5a6b7c8d9e11" }, fields: { headline: "Shared" } }],
  seo: { title: "Hello there", description: "Yours" },
  minutes: 12,
  tags: ["garden"],
  place: null,
  price: null,
  data: { rows: 2 },
  more: null,
  body: { type: "doc", attrs: { schemaVersion: 1 }, content: [{ type: "paragraph", content: [{ type: "text", text: "Body text." }] }] },
});
const problem = (status: number, code: string, reason: string, more: object = {}) => ({ status, body: { type: "about:blank", title: "No", status, code, reason, detail: "The host said no.", ...more } as Json });

const operations = ["access.mine", "entries.find", "entries.get", "entries.search", "entries.update", "drafts.lease", "preview.createToken", "schema.get", "sites.list"];

/** The manifest with an article's own fields changed. */
function articleWith(changes: { [key: string]: { [key: string]: Json } }): Json {
  const edited = JSON.parse(JSON.stringify(manifest)) as { types: { key: string; fields: { [key: string]: Json }[] }[] };
  for (const f of edited.types[0]!.fields) Object.assign(f, changes[String(f["key"])]);
  return edited as unknown as Json;
}

function cms(options: { leases?: Json[]; operations?: string[]; warnings?: Json[]; manifest?: Json; readOnlyFields?: string[]; signInAgain?: Json[]; shared?: boolean; extra?: (call: Call) => { status: number; body: Json } | undefined } = {}) {
  let fields = start();
  let revision = 2;
  const entry = (): Json => ({
    id: ID,
    type: "article",
    locale: "en",
    sys: { site: options.shared ? null : "main", version: null, revision, status: "published", title: String(fields["heading"]), url: "/news/hello", locales: ["en"], createdAt: "2026-11-01T08:00:00Z", updatedAt: "2026-11-29T09:00:00Z", publishedAt: null, firstPublishedAt: "2026-11-02T08:00:00Z", parent: null, leases: options.leases ?? [] },
    fields: fields as Json,
  });
  const patches: { set?: { [path: string]: Json }; unset?: string[]; ops?: ListOp[]; baseRevision?: number }[] = [];
  // What another writer saves, and when each field was last theirs: a change based on an older draft is a conflict.
  const theirs = new Map<string, number>();
  const write = (path: string, value: Json) => {
    fields = setAt(fields, path, value);
    theirs.set(topOf(path), ++revision);
  };
  const host: { refuse: (patch: (typeof patches)[number]) => boolean; heldBy: Json | null } = { refuse: () => false, heldBy: null };
  const fake = fakeHost((call) => {
    const path = pathOf(call);
    const extra = options.extra?.(call);
    if (extra) return extra;
    if (path === `${BASE}/access`) return { status: 200, body: accessOf({
        operations: options.operations ?? operations,
        ...(options.signInAgain ? { signInAgain: options.signInAgain } : {}),
        ...(options.readOnlyFields ? { sites: [{ site: "main", types: [{ type: "article", permissions: ["content.read", "content.write"], publishDirectly: true, publishApproval: null, readOnlyFields: options.readOnlyFields }] }] } : {}),
      }) };
    if (path === `${BASE}/schema`) return { status: 200, body: { hash: "h", applied: true, appliedHash: "h", manifest: options.manifest ?? manifest } };
    if (path === "/api/query/v1/sites/main/resolve")
      return { status: 200, body: { kind: "entry", entry: { id: ID, type: "article", locale: "en", sys: {}, fields: {} }, route: { site: "main", locale: "en", path: "/news/hello" }, breadcrumbs: [], meta: { cacheTags: [] } } };
    if (path === `${BASE}/entries/${ID}` && call.method === "PATCH") {
      const body = call.body as (typeof patches)[number];
      patches.push(body);
      for (const path of [...Object.keys(body.set ?? {}), ...(body.unset ?? []), ...(body.ops ?? []).map((op) => op.path)]) {
        if ((theirs.get(topOf(path)) ?? 0) > (body.baseRevision ?? revision)) return problem(409, "conflict", "fieldConflict");
      }
      if (host.refuse(body)) return problem(422, "validation", "fieldInvalid");
      // The core refuses what names an item that isn't there.
      const keys = (path: string) => ((getAt(fields, path) as JsonObject[] | null) ?? []).map((i) => i["key"]);
      for (const op of body.ops ?? []) {
        const named = [op.op === "insert" ? undefined : op.key, op.op === "remove" ? undefined : (op.after ?? op.before)].filter((k) => k !== undefined);
        if (named.some((k) => !keys(op.path).includes(k))) return problem(404, "not_found", "component");
      }
      for (const op of body.ops ?? []) fields = setAt(fields, op.path, applyOp((getAt(fields, op.path) as Json[]) ?? [], op));
      for (const [at, value] of Object.entries(body.set ?? {})) fields = setAt(fields, at, value);
      for (const at of body.unset ?? []) fields = setAt(fields, at, null);
      revision++;
      return { status: 200, body: { entry: entry(), warnings: options.warnings ?? [] } };
    }
    if (path === `${BASE}/entries/search` && call.method === "GET") {
      return {
        status: 200,
        body: {
          items: [{ entry: { id: LINK_TARGET, type: "article", locale: "en", title: "Another article", status: "published", site: "main", url: "/news/another", locales: ["en"], parent: null, updatedAt: "2026-11-20T08:00:00Z" }, score: 1, highlights: [] }],
          next: null,
        },
      };
    }
    if (path === `${BASE}/entries/${LINK_TARGET}` && call.method === "GET") {
      return { status: 200, body: { id: LINK_TARGET, type: "article", locale: "en", sys: { title: "Another article", url: "/news/another" }, fields: {} } };
    }
    if (path === `${BASE}/entries/${ID}`) return { status: 200, body: entry() };
    if (path === `${BASE}/entries/${AUTHOR}`)
      return { status: 200, body: { id: AUTHOR, type: "author", locale: null, sys: { site: null, version: null, revision: 1, status: "published", title: "Ingrid", url: null, createdAt: "2026-11-01T08:00:00Z", updatedAt: "2026-11-29T09:00:00Z", publishedAt: null, firstPublishedAt: null, parent: null, leases: [] }, fields: { name: "Ingrid" } } };
    if (path.endsWith("/leases")) return { status: 200, body: { entry: ID, locale: "en", changeset: null, held: host.heldBy === null, lease: host.heldBy, takenOver: false, renewAfter: 0.05 } };
    if (path.endsWith("/leases/release")) return { status: 200, body: { released: true } };
    if (path.endsWith("/events") || path.endsWith("/references")) return { status: 200, body: { items: [], next: null } };
    if (path === `${BASE}/preview-tokens`)
      return { status: 201, body: { token: { id: "t1", kind: "preview", name: "Preview", display: "arp_abc…", user: null, client: null, agent: false, scopes: [], roles: [], site: "main", createdAt: "2026-12-01T10:00:00Z", expiresAt: "2099-12-01T10:15:00Z", lastUsedAt: null, revokedAt: null }, secret: "arp_abcdefghijklmnop" } };
    return undefined;
  });
  return { fake, patches, host, write, fields: () => fields, leased: () => fake.calls.some((c) => pathOf(c).endsWith("/leases")) };
}

function viewport(width: number, height = 900) {
  (window as unknown as { happyDOM: { setViewport(v: { width: number; height: number }): void } }).happyDOM.setViewport({ width, height });
}
beforeEach(() => viewport(1440));
afterEach(() => {
  cleanup();
  vi.restoreAllMocks();
  vi.unstubAllGlobals();
  sessionStorage.clear();
  localStorage.clear();
});

async function open(site = cms(), features: string[] = FEATURES) {
  const router = memoryRouter(`/admin/entries/${ID}?locale=en&mode=edit`);
  render(
    <FakeAdmin services={servicesFor(site.fake, { previewUrl: `${ORIGIN}/__aronia/preview?path=/#token={token}` })} queries={testQueryClient()}>
      <RouterProvider router={router} />
    </FakeAdmin>,
  );
  const iframe = await screen.findByTestId<HTMLIFrameElement>("preview-frame");
  const post = vi.fn<(data: { type: string; [key: string]: unknown }, origin: string) => void>();
  const win = { postMessage: post };
  Object.defineProperty(iframe, "contentWindow", { configurable: true, get: () => win });
  const say = (data: { type: string; [key: string]: unknown }) => {
    act(() => {
      if (data.type === "aronia:focus" || data.type === "aronia:edit") iframe.focus();
      window.dispatchEvent(new MessageEvent("message", { data: { version: PREVIEW_PROTOCOL_VERSION, entry: ID, locale: "en", ...data }, origin: ORIGIN, source: win as unknown as Window }));
    });
  };
  const sent = (type: string) => post.mock.calls.map(([m]) => m).filter((m) => m.type === type);
  await screen.findByTestId("editor-drawer-toggle");
  say({ type: "aronia:ready", path: "/news/hello", features });
  await waitFor(() => expect(sent("aronia:fields").at(-1)).toMatchObject({ entry: ID }));
  const rect = { x: 100, y: 100, width: 200, height: 40 };
  const ask = (path: string, more: object = {}) => say({ type: "aronia:focus", path, rect, open: true, ...more });
  const tap = (path: string, more: object = {}) => say({ type: "aronia:focus", path, rect, ...more });
  /** Several messages before the admin draws anything anew. */
  const sayAll = (...all: { type: string; [key: string]: unknown }[]) =>
    act(() => {
      if (all.some((m) => m.type === "aronia:focus")) iframe.focus();
      for (const data of all) window.dispatchEvent(new MessageEvent("message", { data: { version: PREVIEW_PROTOCOL_VERSION, entry: ID, locale: "en", ...data }, origin: ORIGIN, source: win as unknown as Window }));
    });
  /** The draft is read again, as it is when the page loads. */
  const reread = () => say({ type: "aronia:ready", path: "/news/hello", features });
  return { site, router, iframe, say, sayAll, sent, ask, tap, reread, rect };
}
const surface = () => screen.getByTestId("field-surface");
/** Whether the drawer All fields is open. */
const allFields = () => screen.getByTestId("editor-drawer-toggle").getAttribute("aria-expanded") === "true";
const none = () => expect(screen.queryByTestId("field-surface")).toBeNull();
const headline = () => screen.getByRole("textbox", { name: /Headline/ }) as HTMLInputElement;

describe("a field open over the page (M23)", () => {
  it("opens beside its region with the form's own editor, saves as patches on the entry's session, and Done gives the page the focus back", async () => {
    const { site, ask, sent, iframe } = await open();
    expect(sent("aronia:fields").at(-1)).toMatchObject({ open: "double" });
    ask("featured");
    const dialog = screen.getByRole("dialog", { name: "Featured" });
    expect(dialog.dataset["surface"]).toBe("popover");
    expect(sent("aronia:opened").at(-1)).toMatchObject({ ref: { entry: ID, locale: "en", path: "featured" } });
    expect(sent("aronia:highlight").at(-1)).toMatchObject({ entry: ID, path: "featured" });
    await waitFor(() => expect(dialog.contains(document.activeElement)).toBe(true));
    expect(await axeViolations()).toEqual([]);
    await waitFor(() => expect(site.leased()).toBe(true));
    fireEvent.click(within(dialog).getByRole("switch"));
    fireEvent.click(screen.getByTestId("field-surface-done"));
    none();
    await waitFor(() => expect(site.patches).toEqual([expect.objectContaining({ set: { featured: true } })]));
    expect(sent("aronia:opened").at(-1)).toMatchObject({ ref: null });
    expect(sent("aronia:highlight").at(-1)).toMatchObject({ entry: null });
    await waitFor(() => expect(document.activeElement).toBe(iframe));
  });

  it("keeps plain text in place, and drops an open field when an edit in place starts", async () => {
    const { ask, say } = await open();
    ask("featured");
    say({ type: "aronia:edit", path: "heading", value: "Hello", phase: "start" });
    // The frame has the person's focus (they double-clicked there).
    none();
    expect(document.querySelector('form.editor-form [data-path="heading"]')!.hasAttribute("data-on-page")).toBe(true);
  });

  it("switches to another field on one click, its own region changing nothing, and closes on a click elsewhere on the page", async () => {
    const { ask, tap, say, sent } = await open();
    ask("featured");
    tap("featured");
    expect(screen.getByRole("dialog", { name: "Featured" })).toBeTruthy();
    // Plain text waits out the double-click that would edit it in place.
    tap("sections[k:a].headline");
    expect(await screen.findByRole("dialog", { name: "Headline" })).toBeTruthy();
    expect(screen.getAllByRole("dialog")).toHaveLength(1);
    expect(sent("aronia:opened").at(-1)).toMatchObject({ ref: { path: "sections[k:a].headline" } });
    say({ type: "aronia:region", path: "sections[k:a].headline", rect: null, ended: "away" });
    none();
  });

  it("opens every field of a list item, and widens it to the whole list", async () => {
    const { ask, site } = await open();
    ask("sections[k:a]");
    const item = screen.getByRole("dialog", { name: "Banner: Spring" });
    expect(within(item).getByRole("switch", { name: "Wide" })).toBeTruthy();
    fireEvent.click(within(item).getByRole("button", { name: "All of Sections" }));
    const list = screen.getByRole("dialog", { name: "Sections" });
    expect(within(list).getByRole("list", { name: "Sections" }).children).toHaveLength(3);
    fireEvent.click(within(list).getByRole("button", { name: "Remove Banner: Autumn" }));
    expect(within(list).getAllByRole("status").some((s) => s.textContent?.includes("Autumn"))).toBe(true);
    fireEvent.click(screen.getByTestId("field-surface-undo"));
    fireEvent.click(screen.getByTestId("field-surface-done"));
    await waitFor(() => expect(site.fields()["sections"]).toEqual(start()["sections"]));
    for (const patch of site.patches) expect(patch.set ?? {}).toEqual({});
  });

  it("asks over a half-typed number in a folded item", async () => {
    const { ask } = await open();
    ask("sections");
    const list = screen.getByRole("dialog", { name: "Sections" });
    // The list has Banner items with a number field; the first one is half-typed, then folded, then Done is pressed.
    fireEvent.change(within(list).getAllByRole("textbox", { name: "Size" })[0]!, { target: { value: "12x" } });
    fireEvent.click(within(list).getAllByRole("button", { name: /^Collapse Banner/ })[0]!);
    fireEvent.click(screen.getByTestId("field-surface-done"));
    expect(screen.queryByTestId("field-surface-question")).toBeTruthy();
  });

  it("shows a list item's own problem above its fields, and on its card in the whole list", async () => {
    const said = "'sections' doesn't allow the component type 'banner'";
    const says = "“Sections” doesn't allow the component type 'banner'";
    const { ask } = await open(cms({ warnings: [{ code: "fieldInvalid", path: "/fields/sections/0/type", message: said }] }));
    ask("sections[k:a]");
    const item = screen.getByRole("dialog", { name: "Banner: Spring" });
    const field = headline();
    field.focus();
    fireEvent.change(field, { target: { value: "Springtime" } });
    await within(item).findByText(says, {}, { timeout: 3000 });
    // The fields stay as they were when it comes: the person is typing in one.
    expect(document.activeElement).toBe(field);
    const group = within(item).getByRole("group", { name: /^Banner: Spring/ });
    expect(document.getElementById(group.getAttribute("aria-describedby")!)?.textContent).toContain(says);
    expect(await axeViolations()).toEqual([]);
    fireEvent.click(within(item).getByRole("button", { name: "All of Sections" }));
    const card = document.querySelector('[data-item-path="sections[k:a]"]') as HTMLElement;
    expect(within(card).getByText(says)).toBeTruthy();
    expect(within(document.querySelector('[data-item-path="sections[k:b]"]') as HTMLElement).queryByText(says)).toBeNull();
  });

  it("is a dialog where it would cover its region as it opens, and never becomes one under the person's typing", async () => {
    let size = 1300;
    vi.spyOn(HTMLElement.prototype, "offsetWidth", "get").mockImplementation(function (this: HTMLElement) {
      return this.matches("[data-testid=field-surface]") ? size : 0;
    });
    vi.spyOn(HTMLElement.prototype, "offsetHeight", "get").mockImplementation(function (this: HTMLElement) {
      return this.matches("[data-testid=field-surface]") ? 850 : 0;
    });
    const { ask } = await open();
    ask("featured");
    await waitFor(() => expect(screen.getByRole("dialog", { name: "Featured" }).dataset["surface"]).toBe("dialog"));
    expect(await axeViolations()).toEqual([]);
    fireEvent.click(screen.getByTestId("field-surface-done"));
    none();
    size = 300;
    let grow: (() => void) | null = null;
    vi.stubGlobal(
      "ResizeObserver",
      class {
        constructor(private readonly run: () => void) {}
        observe(el: Element) {
          if (el.matches("[data-testid=field-surface]")) grow = this.run;
        }
        disconnect() {}
      },
    );
    ask("sections[k:a].headline");
    expect(surface().dataset["surface"]).toBe("popover");
    fireEvent.keyDown(headline(), { key: "a" });
    size = 1400;
    act(() => grow?.());
    expect(surface().dataset["surface"]).toBe("popover");
  });

  it("closes on Escape when nothing changed, and asks when something did: Keep, Undo, or going on", async () => {
    const { ask, site } = await open();
    const type = (value: string) => fireEvent.change(headline(), { target: { value } });
    const escape = () => fireEvent.keyDown(document.activeElement!, { key: "Escape" });
    const opened = async () => {
      ask("sections[k:a].headline");
      await waitFor(() => expect(document.activeElement).toBe(headline()));
    };
    await opened();
    escape();
    none();

    await opened();
    type("Spring sale");
    escape();
    const question = screen.getByRole("group", { name: "Keep your changes?" });
    expect(document.activeElement).toBe(within(question).getByRole("button", { name: "Keep changes" }));
    expect(screen.getAllByRole("dialog")).toHaveLength(1);
    expect(await axeViolations()).toEqual([]);
    // Escape again: back to the field.
    escape();
    expect(screen.queryByRole("group", { name: "Keep your changes?" })).toBeNull();
    expect(document.activeElement).toBe(headline());
    escape();
    fireEvent.click(screen.getByRole("button", { name: "Continue editing" }));
    expect(document.activeElement).toBe(headline());
    escape();
    fireEvent.click(screen.getByRole("button", { name: "Keep changes" }));
    none();
    await waitFor(() => expect(getAt(site.fields(), "sections[k:a].headline")).toBe("Spring sale"));

    await opened();
    type("Spring sale!");
    escape();
    fireEvent.click(screen.getByTestId("field-surface-undo-close"));
    none();
    await act(() => new Promise((r) => setTimeout(r, 50)));
    expect(getAt(site.fields(), "sections[k:a].headline")).toBe("Spring sale");
  });

  it("edits rich text over the page, and Escape closes the @ menu before the surface", async () => {
    const { ask } = await open();
    ask("body");
    const surfaceEl = await screen.findByRole("dialog", { name: "Text" });
    await waitFor(() => expect(surfaceEl.querySelector(".ProseMirror")).toBeTruthy());
    const pm = surfaceEl.querySelector<HTMLElement & { editor?: Editor }>(".ProseMirror")!;
    const editor = pm.editor!;
    act(() => {
      editor.commands.focus("end");
      editor.commands.insertContent(" @another");
    });
    const listbox = await screen.findByRole("listbox", { name: "Link to an entry in Text" });
    expect(within(listbox).getByRole("option").textContent).toContain("Another article");
    // Escape closes the menu only: the surface stays, with no question asked.
    fireEvent.keyDown(pm, { key: "Escape" });
    await waitFor(() => expect(screen.queryByTestId("slash-menu")).toBeNull());
    expect(screen.getByTestId("field-surface")).toBeTruthy();
    expect(screen.queryByRole("group", { name: "Keep your changes?" })).toBeNull();
    expect(editor.state.doc.lastChild!.textContent).toBe("Body text. @another");
    // Choosing from the menu inserts the link on the page's own editor session, replacing only the second @ and query.
    act(() => {
      editor.commands.insertContent(" @another");
    });
    await screen.findByRole("listbox", { name: "Link to an entry in Text" });
    fireEvent.keyDown(pm, { key: "Enter" });
    await waitFor(() => expect(screen.queryByTestId("slash-menu")).toBeNull());
    const last = editor.state.doc.lastChild!;
    expect(last.textContent).toBe("Body text. @another Another article");
    expect(last.content.child(last.content.childCount - 1).text).toBe("Another article");
    expect(last.content.child(last.content.childCount - 1).marks[0]!.type.name).toBe("link");
    expect(screen.getByTestId("field-surface")).toBeTruthy();
  });

  it("has the formatted text's tools in the strip over the bar, and the text keeps its words and the caret", async () => {
    const { ask } = await open();
    ask("body");
    const surfaceEl = await screen.findByRole("dialog", { name: "Text" });
    await waitFor(() => expect(surfaceEl.querySelector(".ProseMirror")).toBeTruthy());
    const editor = surfaceEl.querySelector<HTMLElement & { editor?: Editor }>(".ProseMirror")!.editor!;
    act(() => void editor.chain().focus().selectAll().run());
    const tools = await within(screen.getByTestId("text-tools")).findByRole("toolbar");
    expect(within(surfaceEl).queryByRole("toolbar")).toBeNull();
    fireEvent.click(within(tools).getByRole("button", { name: "Bold" }));
    expect(editor.isActive("bold")).toBe(true);
    expect(editor.state.selection.empty).toBe(false);
    expect(surface()).toBe(surfaceEl);
    // Pressed from the strip only, it is a change of this field all the same.
    fireEvent.click(await screen.findByTestId("field-surface-undo"));
    await waitFor(() => expect(screen.queryByTestId("field-surface-undo")).toBeNull());
  });

  it("opens the / menu only where the person types, not in the form's own editor of the same text behind", async () => {
    const { ask } = await open();
    ask("body");
    const both = () => [...document.querySelectorAll<HTMLElement & { editor?: Editor }>(".ProseMirror")];
    await waitFor(() => expect(both()).toHaveLength(2));
    const typing = both().find((pm) => surface().contains(pm))!;
    const behind = both().find((pm) => pm !== typing)!;
    act(() => {
      typing.editor!.commands.focus("end");
      typing.editor!.commands.insertContent(" /");
    });
    await waitFor(() => expect(behind.editor!.getText()).toBe("Body text. /"));
    await act(() => new Promise((r) => setTimeout(r, 50)));
    expect(screen.getAllByTestId("slash-menu")).toHaveLength(1);
  });

  it("asks for an Escape pressed on the page too", async () => {
    const { ask, say } = await open();
    ask("sections[k:a].headline");
    fireEvent.change(headline(), { target: { value: "Summer" } });
    say({ type: "aronia:region", path: "sections[k:a].headline", rect: null, ended: "escape" });
    expect(screen.getByRole("group", { name: "Keep your changes?" })).toBeTruthy();
  });

  it("opens the field on one press, and widens to the group around it", async () => {
    const { tap } = await open();
    tap("seo.title");
    // Text the page edits in place waits out a double-click first.
    expect(await screen.findByRole("dialog", { name: "Search title" })).toBeTruthy();
    fireEvent.click(screen.getByRole("button", { name: "All of Search" }));
    expect(screen.getByRole("dialog", { name: "Search" })).toBeTruthy();
  });

  it("says whose another entry's region is, and opens the field over the page there", async () => {
    const { ask, router, site } = await open();
    ask("featured");
    ask("name", { entry: AUTHOR, locale: "en" });
    none();
    const note = await screen.findByTestId("editor-other-entry");
    expect(note.textContent).toContain("This belongs to Ingrid");
    expect(await axeViolations()).toEqual([]);
    expect(router.state.location.pathname).toBe(`/entries/${ID}`);
    fireEvent.click(screen.getByTestId("editor-edit-other"));
    await waitFor(() => expect(router.state.location.pathname).toBe(`/entries/${AUTHOR}`));
    expect(router.state.location.search).toMatchObject({ field: "name", mode: "edit" });
    // Nothing of it is written to the entry that was open.
    expect(site.patches).toEqual([]);
  });

  it("says that another entry can't be opened when the person may not read it", async () => {
    const { ask } = await open(cms({ extra: (call) => (pathOf(call) === `${BASE}/entries/${AUTHOR}` ? problem(404, "not_found", "entry") : undefined) }));
    ask("name", { entry: AUTHOR, locale: "en" });
    expect(await screen.findByTestId("editor-other-closed")).toBeTruthy();
    fireEvent.click(screen.getByRole("button", { name: "Close" }));
    expect(screen.queryByTestId("editor-other-closed")).toBeNull();
  });

  it("opens the drawer All fields for what has no rows of its own: a hidden field, a shared component's", async () => {
    const { ask, router } = await open();
    for (const path of ["internal", "sections[k:s].headline"]) {
      expect(allFields()).toBe(false);
      ask(path);
      none();
      expect(allFields()).toBe(true);
      fireEvent.click(screen.getByTestId("editor-drawer-close"));
    }
    expect(router.state.location.pathname).toBe(`/entries/${ID}`);
  });

  it("goes on in the drawer All fields at the same field, from the surface and from the bar", async () => {
    const { ask, router } = await open();
    for (const button of ["field-surface-fields", "editor-drawer-toggle"]) {
      ask("featured");
      fireEvent.click(screen.getByTestId(button));
      none();
      expect(allFields()).toBe(true);
      await waitFor(() => expect(document.querySelector('form.editor-form [data-path="featured"]')!.contains(document.activeElement)).toBe(true));
      fireEvent.click(screen.getByTestId("editor-drawer-close"));
    }
    expect(router.state.location.pathname).toBe(`/entries/${ID}`);
  });

  it("keeps the frame and the form as they are while fields open, switch, widen and close", async () => {
    const { ask, iframe } = await open();
    const form = document.querySelector("form.editor-form")!;
    const heading = form.querySelector('[data-path="heading"] input')!;
    const src = iframe.src;
    ask("sections[k:a].headline");
    ask("seo.title");
    fireEvent.click(screen.getByRole("button", { name: "All of Search" }));
    fireEvent.click(screen.getByTestId("field-surface-done"));
    none();
    expect(screen.getByTestId("preview-frame")).toBe(iframe);
    expect(iframe.src).toBe(src);
    expect(document.querySelector("form.editor-form")).toBe(form);
    expect(form.querySelector('[data-path="heading"] input')).toBe(heading);
  });

  it("gives its rows ids of their own beside the form's, and shows in both what is typed in one", async () => {
    const { ask } = await open();
    ask("seo.title");
    const ids = [...document.querySelectorAll("[id]")].map((e) => e.id);
    expect(ids.filter((id, i) => ids.indexOf(id) !== i)).toEqual([]);
    const input = within(surface()).getByRole("textbox", { name: /Search title/ }) as HTMLInputElement;
    fireEvent.change(input, { target: { value: "Found" } });
    expect(document.querySelector<HTMLInputElement>('form.editor-form [data-path="seo.title"] input')!.value).toBe("Found");
  });

  it("shows a field read-only with why when someone else has the entry", async () => {
    const site = cms();
    site.host.heldBy = { actor: { kind: "user", id: "kari@example.com", client: null }, name: "Kari", locale: "en", layer: null, since: "2026-12-01T10:00:00Z", expiresAt: "2099-12-01T10:00:00Z" };
    const { ask } = await open(site);
    ask("sections[k:a].headline");
    const notice = await screen.findByTestId("field-surface-lease");
    expect(within(notice).getByText("Kari is editing this")).toBeTruthy();
    expect(within(notice).getByRole("button", { name: "Take over" })).toBeTruthy();
    expect(headline().readOnly).toBe(true);
    expect(await axeViolations()).toEqual([]);
    fireEvent.keyDown(headline(), { key: "Escape" });
    none();
    expect(site.patches).toEqual([]);
  });

  it.each([
    ["a retired field", { manifest: articleWith({ sections: { retired: true }, seo: { retired: true } }) }, "No longer used"],
    ["a field the person may not change", { readOnlyFields: ["sections", "seo"] }, "You can't change this field"],
  ])("shows what is inside %s read-only, with what the form says beside that field, and required no more", async (_, options, why) => {
    const site = cms(options);
    const { ask } = await open(site);
    for (const [path, name] of [["sections[k:a].headline", /Headline/], ["sections[k:a]", /Headline/], ["seo.title", /Search title/]] as const) {
      ask(path);
      const field = within(surface()).getByRole("textbox", { name }) as HTMLInputElement;
      expect(field.readOnly).toBe(true);
      expect(screen.getByTestId("field-surface-why").textContent).toBe(why);
      expect(surface().querySelector("[id$=-required]")).toBeNull();
      expect(await axeViolations()).toEqual([]);
      fireEvent.keyDown(field, { key: "Escape" });
      none();
    }
    // The other fields are written as before.
    ask("featured");
    expect(screen.queryByTestId("field-surface-why")).toBeNull();
    fireEvent.click(within(surface()).getByRole("switch"));
    fireEvent.click(screen.getByTestId("field-surface-done"));
    await waitFor(() => expect(site.patches).toEqual([expect.objectContaining({ set: { featured: true } })]));
  });

  it("opens the drawer All fields at the field on a site with an older overlay, plain text in place on a phone", async () => {
    const { tap, sent } = await open(cms(), ["stega", "patch", "edit", "point"]);
    expect(sent("aronia:fields").at(-1)).not.toHaveProperty("open");
    tap("featured");
    expect(allFields()).toBe(true);
    none();
    expect(sent("aronia:opened")).toEqual([]);
    cleanup();
    localStorage.clear();
    viewport(390, 844);
    const phone = await open(cms(), ["stega", "patch", "edit", "point"]);
    expect(phone.sent("aronia:fields").at(-1)!["editable"]).not.toEqual([]);
  });
});

describe("Undo changes beside another writer (M23)", () => {
  const undo = () => fireEvent.click(screen.getByTestId("field-surface-undo"));
  const noUndo = () => expect(screen.queryByTestId("field-surface-undo")).toBeNull();
  const settled = () => act(() => new Promise((r) => setTimeout(r, 60)));
  /** Nothing the core refused, and nothing waiting for the person. */
  const calm = () => expect(screen.queryByTestId("field-refused")).toBeNull();
  const saved = async (site: ReturnType<typeof cms>, path: string, value: Json) => {
    fireEvent.blur(document.activeElement!);
    await waitFor(() => expect(getAt(site.fields(), path)).toEqual(value));
    await waitFor(() => expect(screen.getByTestId("field-surface-saving").textContent).toBe("Saved"));
  };

  it("never writes over what someone else saved in the same text since", async () => {
    const { ask, site, reread } = await open();
    ask("sections[k:a].headline");
    fireEvent.change(headline(), { target: { value: "Mine" } });
    await saved(site, "sections[k:a].headline", "Mine");
    expect(screen.getByTestId("field-surface-undo")).toBeTruthy();
    site.write("sections[k:a].headline", "Theirs");
    reread();
    await waitFor(() => expect(headline().value).toBe("Theirs"));
    // Nothing of the person's is left to undo: it isn't offered, and Escape closes without asking.
    noUndo();
    fireEvent.keyDown(headline(), { key: "Escape" });
    none();
    await settled();
    expect(getAt(site.fields(), "sections[k:a].headline")).toBe("Theirs");
  });

  it("leaves theirs after Take theirs on a conflict, and takes back what was typed before it only", async () => {
    const { ask, site } = await open();
    ask("sections[k:a]");
    fireEvent.click(screen.getByRole("switch", { name: "Wide" }));
    await saved(site, "sections[k:a].wide", true);
    site.write("sections[k:a].headline", "Theirs");
    fireEvent.change(headline(), { target: { value: "Mine" } });
    fireEvent.blur(headline());
    fireEvent.click(await screen.findByRole("button", { name: "Take theirs" }));
    undo();
    await waitFor(() => expect(getAt(site.fields(), "sections[k:a]")).toMatchObject({ fields: { headline: "Theirs", wide: false } }));
    calm();
  });

  it("keeps the bar in sight while two texts wait for a decision, also as a third is typed over them", async () => {
    const { ask, site } = await open();
    const trouble = () => screen.getByTestId("entry-editor").dataset["trouble"];
    ask("sections[k:a]");
    site.write("sections[k:a].headline", "Theirs");
    fireEvent.change(headline(), { target: { value: "Mine" } });
    fireEvent.blur(headline());
    await screen.findByRole("button", { name: "Take theirs" });
    expect(trouble()).toBe("true");
    expect(screen.getByTestId("editor-decide")).toBeTruthy();
    fireEvent.change(headline(), { target: { value: "A third" } });
    fireEvent.blur(headline());
    await act(() => new Promise((r) => setTimeout(r, 100)));
    expect(trouble()).toBe("true");
    fireEvent.click(screen.getByRole("button", { name: "Take theirs" }));
    await waitFor(() => expect(trouble()).toBeUndefined());
  });

  it("takes back one field of an object, not the one beside it someone else changed", async () => {
    const { ask, site, reread } = await open();
    ask("seo");
    fireEvent.change(screen.getByRole("textbox", { name: /Search title/ }), { target: { value: "Mine" } });
    await saved(site, "seo.title", "Mine");
    site.write("seo.description", "Theirs");
    reread();
    await waitFor(() => expect((screen.getByRole("textbox", { name: /Search description/ }) as HTMLInputElement).value).toBe("Theirs"));
    undo();
    await waitFor(() => expect(site.fields()["seo"]).toEqual({ title: "Hello there", description: "Theirs" }));
  });

  it("puts an item back beside what is there now, when the one before it was removed by someone else", async () => {
    const { ask, site, reread } = await open();
    ask("sections");
    fireEvent.click(within(surface()).getByRole("button", { name: "Remove Banner: Autumn" }));
    const keys = () => (site.fields()["sections"] as JsonObject[]).map((i) => i["key"]);
    await waitFor(() => expect(keys()).toEqual(["a", "s"]));
    await waitFor(() => expect(screen.getByTestId("field-surface-saving").textContent).toBe("Saved"));
    site.write("sections", (site.fields()["sections"] as Json[]).slice(1));
    reread();
    await waitFor(() => expect(within(surface()).getByRole("list", { name: "Sections" }).children).toHaveLength(1));
    undo();
    await waitFor(() => expect(keys()).toEqual(["b", "s"]));
    await settled();
    calm();
    expect(site.patches.at(-1)!.ops).toEqual([expect.objectContaining({ op: "insert", before: "s" })]);
  });

  it("drops an item the core refused, sending nothing about it", async () => {
    const { ask, site } = await open();
    site.host.refuse = (patch) => (patch.ops ?? []).some((op) => op.op === "insert");
    ask("sections");
    fireEvent.click(within(surface()).getByRole("button", { name: /^Add/ }));
    await within(surface()).findByTestId("field-refused");
    undo();
    await settled();
    calm();
    noUndo();
    expect(site.patches.flatMap((p) => p.ops ?? []).filter((op) => op.op === "remove")).toEqual([]);
    expect(within(surface()).getByRole("list", { name: "Sections" }).children).toHaveLength(3);
  });

  it("isn't offered while someone else has the entry, in the foot or by Escape, and is again once they are done", async () => {
    const { ask, site } = await open();
    ask("sections[k:a].headline");
    fireEvent.change(headline(), { target: { value: "Mine" } });
    await saved(site, "sections[k:a].headline", "Mine");
    site.host.heldBy = { actor: { kind: "user", id: "kari@example.com", client: null }, name: "Kari", locale: "en", layer: null, since: "2026-12-01T10:00:00Z", expiresAt: "2099-12-01T10:00:00Z" };
    await screen.findByTestId("field-surface-lease");
    noUndo();
    site.host.heldBy = null;
    await waitFor(() => expect(screen.queryByTestId("field-surface-lease")).toBeNull());
    undo();
    await waitFor(() => expect(getAt(site.fields(), "sections[k:a].headline")).toBe("Spring"));
    fireEvent.change(headline(), { target: { value: "Mine again" } });
    await saved(site, "sections[k:a].headline", "Mine again");
    site.host.heldBy = { actor: { kind: "user", id: "kari@example.com", client: null }, name: "Kari", locale: "en", layer: null, since: "2026-12-01T10:00:00Z", expiresAt: "2099-12-01T10:00:00Z" };
    await screen.findByTestId("field-surface-lease");
    fireEvent.keyDown(headline(), { key: "Escape" });
    none();
  });

  it("goes on after the item is widened to its list: Escape asks, and Undo takes back what was typed in the item", async () => {
    const { ask, site } = await open();
    ask("sections[k:a]");
    fireEvent.change(headline(), { target: { value: "Mine" } });
    await saved(site, "sections[k:a].headline", "Mine");
    fireEvent.click(screen.getByRole("button", { name: "All of Sections" }));
    expect(screen.getByRole("dialog", { name: "Sections" })).toBeTruthy();
    fireEvent.keyDown(document.activeElement!, { key: "Escape" });
    expect(screen.getByRole("group", { name: "Keep your changes?" })).toBeTruthy();
    fireEvent.click(screen.getByTestId("field-surface-undo-close"));
    none();
    await waitFor(() => expect(site.fields()["sections"]).toEqual(start()["sections"]));
  });
});

describe("something typed that isn't finished (M23)", () => {
  const asks = () => screen.getByRole("group", { name: "Your input is incomplete and hasn't been saved yet." });
  const notAsked = () => expect(screen.queryByTestId("field-surface-question")).toBeNull();

  it("is asked about by Escape, Done and a click elsewhere, and kept by going on", async () => {
    const { ask, tap, say, site } = await open();
    ask("tags");
    const tag = () => screen.getByRole("textbox", { name: /New value/ }) as HTMLInputElement;
    tag().focus();
    fireEvent.change(tag(), { target: { value: "spring" } });
    fireEvent.keyDown(tag(), { key: "Escape" });
    expect(document.activeElement).toBe(within(asks()).getByRole("button", { name: "Continue editing" }));
    expect(within(asks()).queryByRole("button", { name: "Undo changes" })).toBeNull();
    expect(await axeViolations()).toEqual([]);
    fireEvent.click(within(asks()).getByRole("button", { name: "Continue editing" }));
    expect(document.activeElement).toBe(tag());
    notAsked();
    for (const leave of [
      () => fireEvent.click(screen.getByTestId("field-surface-done")),
      () => say({ type: "aronia:region", path: "tags", rect: null, ended: "away" }),
      () => say({ type: "aronia:region", path: "tags", rect: null, ended: "escape" }),
      () => tap("featured"),
      () => fireEvent.click(screen.getByTestId("field-surface-fields")),
      () => say({ type: "aronia:edit", path: "heading", value: "Hello", phase: "start" }),
    ]) {
      leave();
      expect(asks()).toBeTruthy();
      expect(tag().value).toBe("spring");
      fireEvent.click(screen.getByTestId("field-surface-go-on"));
      notAsked();
    }
    // Added, it is a value like any other.
    fireEvent.keyDown(tag(), { key: "Enter" });
    fireEvent.click(screen.getByTestId("field-surface-done"));
    none();
    await waitFor(() => expect(site.fields()["tags"]).toEqual(["garden", "spring"]));
  });

  it.each([
    ["minutes", () => screen.getByRole("textbox", { name: /Minutes/ }), "12x"],
    ["price", () => screen.getByRole("textbox", { name: /Price/ }), "9 kr"],
    ["place", () => screen.getByRole("textbox", { name: /Latitude/ }), "59.9"],
  ] as const)("covers %s", async (path, input, value) => {
    const { ask, site } = await open();
    ask(path);
    fireEvent.change(input(), { target: { value } });
    fireEvent.click(screen.getByTestId("field-surface-done"));
    expect(asks()).toBeTruthy();
    fireEvent.click(screen.getByRole("button", { name: "Discard and close" }));
    none();
    await act(() => new Promise((r) => setTimeout(r, 30)));
    expect(site.fields()[path]).toEqual(start()[path]);
  });

  it("covers a file that waits for its site", async () => {
    const edited = JSON.parse(JSON.stringify(manifest)) as { types: { [key: string]: Json }[] };
    (edited.types[0]!["fields"] as Json[]).push({ key: "hero", kind: "asset", label: "Hero image", targets: ["image"], nullable: true });
    edited.types.push({ key: "image", kind: "asset", name: "Image", label: "Image", assetKind: "image", allowedSites: ["docs", "blog"], fields: [{ key: "blob", kind: "blob", required: true }] });
    const sites = ["main", "docs", "blog"].map((id) => ({ id, locales: ["en"], defaultLocale: "en", urlStrategy: "localePrefix", origin: null, aliases: [], indexable: false, label: id, labels: {} }));
    const { ask } = await open(
      cms({
        // Only a shared entry asks: an upload on a site's own entry is that site's.
        shared: true,
        manifest: edited as unknown as Json,
        operations: [...operations, "uploads.create", "entries.create"],
        extra: (call) => {
          if (pathOf(call) === `${BASE}/sites`) return { status: 200, body: { items: sites } };
          if (pathOf(call) === `${BASE}/uploads` && call.method === "POST")
            return { status: 201, body: { blob: { sha256: "11".repeat(32), size: 3, mediaType: "image/jpeg", width: 8, height: 6, duration: null, name: "face.jpg", createdAt: "2026-11-29T10:00:00Z" }, created: true } };
          return undefined;
        },
      }),
    );
    ask("hero");
    fireEvent.change(surface().querySelector('input[type="file"]')!, { target: { files: [new File(["x"], "face.jpg", { type: "image/jpeg" })] } });
    await within(surface()).findByTestId("upload-site");
    fireEvent.click(screen.getByTestId("field-surface-done"));
    expect(asks()).toBeTruthy();
  });

  it("is asked about by Go to field in Problems", async () => {
    const { ask } = await open(
      cms({
        operations: [...operations, "entries.publish"],
        extra: (call) => (pathOf(call) === `${BASE}/entries/${ID}/validate` ? invalidEntry(ID, { type: "about:blank", title: "Not valid", status: 422, code: "validation", reason: "invalidContent", errors: [{ pointer: "/fields/heading", code: "requiredMissing", message: "Too short.", entry: ID, locale: "en" }] }) : undefined),
      }),
    );
    fireEvent.click(screen.getByTestId("editor-drawer-toggle"));
    fireEvent.click(screen.getByRole("tab", { name: /Problems/ }));
    fireEvent.click(await screen.findByRole("button", { name: /Check/ }));
    const go = await screen.findByRole("button", { name: /Go to field/ });
    ask("minutes");
    const minutes = () => within(surface()).getByRole("textbox", { name: /Minutes/ }) as HTMLInputElement;
    fireEvent.change(minutes(), { target: { value: "12x" } });
    fireEvent.click(go);
    expect(asks()).toBeTruthy();
    expect(minutes().value).toBe("12x");
    fireEvent.click(screen.getByTestId("field-surface-go-on"));
    notAsked();
    fireEvent.change(minutes(), { target: { value: "15" } });
    fireEvent.click(go);
    none();
  });

  it("is asked about once by another entry, language or mode, in the question every leaving asks", async () => {
    const { ask, router } = await open();
    ask("minutes");
    const minutes = () => within(surface()).getByRole("textbox", { name: /Minutes/ }) as HTMLInputElement;
    fireEvent.change(minutes(), { target: { value: "12x" } });
    const ways: { [way: string]: () => unknown } = {
      mode: () => fireEvent.click(screen.getByTestId("editor-mode-browse")),
      language: () => router.navigate({ to: "/entries/$id", params: { id: ID }, search: { locale: "nb", mode: "edit" } }),
      page: () => router.navigate({ to: "/content" }),
    };
    for (const [way, go] of Object.entries(ways)) {
      await act(async () => void go());
      const dialog = await screen.findByTestId("unfinished-dialog");
      expect(screen.queryByTestId("field-surface-question"), way).toBeNull();
      fireEvent.click(within(dialog).getByRole("button", { name: "Continue editing" }));
      await waitFor(() => expect(screen.queryByTestId("unfinished-dialog"), way).toBeNull());
      expect(minutes().value, way).toBe("12x");
      expect(router.state.location.pathname, way).toBe(`/entries/${ID}`);
      expect(router.state.location.search, way).toMatchObject({ locale: "en", mode: "edit" });
    }
    fireEvent.click(screen.getByTestId("editor-mode-browse"));
    fireEvent.click(within(await screen.findByTestId("unfinished-dialog")).getByRole("button", { name: "Discard and leave" }));
    await waitFor(none);
    expect(router.state.location.search).toMatchObject({ mode: "browse" });
  });

  it("is asked about when the page goes to an address without an entry", async () => {
    const { ask, say } = await open(cms({ extra: (call) => (call.path.includes("/resolve?") && call.path.includes("search") ? problem(404, "not_found", "route") : undefined) }));
    ask("minutes");
    const minutes = () => within(surface()).getByRole("textbox", { name: /Minutes/ }) as HTMLInputElement;
    fireEvent.change(minutes(), { target: { value: "12x" } });
    say({ type: "aronia:ready", path: "/search", features: FEATURES });
    await screen.findByTestId("no-entry");
    await waitFor(() => expect(asks()).toBeTruthy());
    expect(minutes().value).toBe("12x");
    fireEvent.click(screen.getByTestId("field-surface-go-on"));
    fireEvent.change(minutes(), { target: { value: "15" } });
    fireEvent.click(screen.getByTestId("field-surface-done"));
    none();
  });

  it("keeps what was saved beside it by closing, and offers to take that back too", async () => {
    const { ask, site } = await open();
    ask("minutes");
    const minutes = () => screen.getByRole("textbox", { name: /Minutes/ });
    fireEvent.change(minutes(), { target: { value: "15" } });
    fireEvent.change(minutes(), { target: { value: "15x" } });
    fireEvent.keyDown(minutes(), { key: "Escape" });
    fireEvent.click(within(asks()).getByRole("button", { name: "Discard and close" }));
    none();
    await waitFor(() => expect(site.fields()["minutes"]).toBe(15));
    ask("minutes");
    fireEvent.change(minutes(), { target: { value: "20" } });
    fireEvent.change(minutes(), { target: { value: "20x" } });
    fireEvent.keyDown(minutes(), { key: "Escape" });
    fireEvent.click(within(asks()).getByRole("button", { name: "Undo changes" }));
    none();
    await act(() => new Promise((r) => setTimeout(r, 60)));
    expect(site.fields()["minutes"]).toBe(15);
  });
});

describe("what an editor shows after Undo changes (M23)", () => {
  const undo = () => fireEvent.click(screen.getByTestId("field-surface-undo"));
  const done = () => fireEvent.click(screen.getByTestId("field-surface-done"));

  it("is the value as it is again: no error left over JSON, and Done closes", async () => {
    const { ask, site } = await open();
    ask("data");
    const data = () => screen.getByRole("textbox", { name: /Data/ }) as HTMLTextAreaElement;
    fireEvent.change(data(), { target: { value: '{ "rows": 3 }' } });
    fireEvent.change(data(), { target: { value: '{ "rows": 3' } });
    expect(within(surface()).getByRole("alert")).toBeTruthy();
    undo();
    expect(within(surface()).queryByRole("alert")).toBeNull();
    expect(JSON.parse(data().value)).toEqual({ rows: 2 });
    expect(surface().contains(document.activeElement)).toBe(true);
    done();
    none();
    await act(() => new Promise((r) => setTimeout(r, 60)));
    expect(site.fields()["data"]).toEqual({ rows: 2 });
  });

  it("is the link's kind and address as they were", async () => {
    const { ask } = await open();
    ask("more");
    const kind = (name: string) => screen.getByRole("radio", { name }) as HTMLInputElement;
    const address = () => screen.getByRole("textbox", { name: /Address/ }) as HTMLInputElement;
    fireEvent.click(kind("A web address"));
    fireEvent.change(address(), { target: { value: "https://example.com/a" } });
    undo();
    expect(kind("Nothing").checked).toBe(true);
    fireEvent.click(kind("A web address"));
    expect(address().value).toBe("");
  });

  it("saves an address typed without https:// with it, and shows it so once the box is left", async () => {
    const { ask, site } = await open();
    ask("more");
    fireEvent.click(screen.getByRole("radio", { name: "A web address" }));
    const address = () => screen.getByRole("textbox", { name: /Address/ }) as HTMLInputElement;
    // It isn't written over as it is typed: "ola.no" is an address too.
    for (const typed of ["ola.no", "ola.nordmann@example.com"]) {
      fireEvent.change(address(), { target: { value: typed } });
      expect(address().value).toBe(typed);
    }
    fireEvent.blur(address());
    expect(address().value).toBe("mailto:ola.nordmann@example.com");
    fireEvent.change(address(), { target: { value: "example.com:8080" } });
    expect(within(surface()).queryByRole("alert")).toBeNull();
    fireEvent.change(address(), { target: { value: "example.com" } });
    fireEvent.blur(address());
    expect(address().value).toBe("https://example.com");
    done();
    none();
    await waitFor(() => expect(site.fields()["more"]).toEqual({ kind: "external", href: "https://example.com" }));
  });

  it.each(["index.html", "contact.html#form", "report.pdf", "index.php?page=2", "files/report.pdf", "/about", "../about", "#form", "mailto:ola@example.com", "tel:+4712345678"])("saves %s as it is typed", async (typed) => {
    const { ask, site } = await open();
    ask("more");
    fireEvent.click(screen.getByRole("radio", { name: "A web address" }));
    const address = () => screen.getByRole("textbox", { name: /Address/ }) as HTMLInputElement;
    fireEvent.change(address(), { target: { value: typed } });
    fireEvent.blur(address());
    expect(address().value).toBe(typed);
    done();
    none();
    await waitFor(() => expect(site.fields()["more"]).toEqual({ kind: "external", href: typed }));
  });

  it("asks before closing over a link with no address: it isn't saved", async () => {
    const { ask } = await open();
    ask("more");
    fireEvent.click(screen.getByRole("radio", { name: "A web address" }));
    fireEvent.change(screen.getByRole("textbox", { name: /Address/ }), { target: { value: "https://example.com/a" } });
    fireEvent.change(screen.getByRole("textbox", { name: /Address/ }), { target: { value: "" } });
    done();
    expect(screen.getByRole("group", { name: "Your input is incomplete and hasn't been saved yet." })).toBeTruthy();
    fireEvent.click(screen.getByTestId("field-surface-go-on"));
    fireEvent.click(screen.getByRole("radio", { name: "Nothing" }));
    done();
    none();
  });
});

/** Every kind of editor: a value set in the form, one set over the page, and what is typed in the form after that. */
describe("a value set over the page, in the form's own editor of it", () => {
  const every: Json = (() => {
    const edited = JSON.parse(JSON.stringify(manifest)) as { types: { fields: Json[] }[]; enums: Json[] };
    edited.types[0]!.fields.push(
      ...([
        { key: "accent", kind: "text", format: "color", label: "Accent", nullable: true },
        { key: "day", kind: "date", label: "Day", nullable: true },
        { key: "hour", kind: "time", label: "Hour", nullable: true },
        { key: "moment", kind: "instant", label: "Moment", nullable: true },
        { key: "tone", kind: "enum", enum: "tone", label: "Tone", nullable: true },
        { key: "scores", kind: "list", label: "Scores", item: { kind: "number" } },
        { key: "writer", kind: "ref", label: "Writer", targets: ["author"], nullable: true },
        { key: "writers", kind: "refs", label: "Writers", targets: ["author"] },
      ] as Json[]),
    );
    edited.enums.push({ name: "tone", values: ["Calm", "Loud"] } as unknown as Json);
    return edited as unknown as Json;
  })();
  type Row = HTMLElement;
  const box = (row: Row, n = 0) => row.querySelectorAll<HTMLInputElement | HTMLTextAreaElement>("input:not([type=radio]):not([type=checkbox]):not([type=color]), textarea")[n]!;
  const type = (n = 0) => (row: Row, value: string) => void fireEvent.change(box(row, n), { target: { value } });
  const shows = (n = 0) => (row: Row) => box(row, n).value;
  const pick = (name: string) => (row: Row) => void fireEvent.click(within(row).getByRole("radio", { name, hidden: true }));
  const picked = (row: Row) => within(row).getAllByRole<HTMLInputElement>("radio", { hidden: true }).find((r) => r.checked)?.closest("label")?.textContent;
  const web = (row: Row, value: string) => {
    pick("A web address")(row);
    type()(row, value);
  };
  const add = (row: Row, value: string) => {
    const inputs = row.querySelectorAll("input");
    const last = inputs[inputs.length - 1]!;
    fireEvent.change(last, { target: { value } });
    fireEvent.keyDown(last, { key: "Enter" });
  };
  interface Case {
    path: string;
    /** In the form first; some leave text that isn't a value. */
    first: (row: Row) => void;
    over: (row: Row) => void;
    look: (row: Row) => unknown;
    shown: unknown;
    then: (row: Row) => void;
    saved: Json;
  }
  const plain = (path: string, first: string, over: string, then: string, saved: Json = then): Case => ({ path, first: (r) => type()(r, first), over: (r) => type()(r, over), look: shows(), shown: over, then: (r) => type()(r, then), saved });
  const cases: [string, Case][] = [
    ["text", plain("summary", "One", "Two", "Two more")],
    ["color", plain("accent", "#111111", "#222222", "#222223")],
    ["slug", plain("slug", "one", "two", "two-more")],
    ["slug, half typed", plain("slug", "one two", "two", "two-more")],
    ["number", plain("minutes", "13", "14", "145", 145)],
    ["number, half typed", plain("minutes", "13x", "14", "145", 145)],
    ["decimal, half typed", plain("price", "9 kr", "9.50", "9.505")],
    ["date", plain("day", "2027-01-01", "2027-01-02", "2027-01-03")],
    ["time", plain("hour", "10:00:01", "11:00:01", "12:00:01")],
    ["instant", plain("moment", "2027-01-01T10:00", "2027-01-02T10:00", "2027-01-03T10:00", fromLocalInput("2027-01-03T10:00"))],
    ["JSON, half typed", { ...plain("data", '{"rows":', "7", "78", 78), look: (r) => [shows()(r), within(r).queryByRole("alert", { hidden: true })], shown: ["7", null] }],
    ["boolean", { path: "featured", first: (r) => fireEvent.click(within(r).getByRole("switch", { hidden: true })), over: (r) => fireEvent.click(within(r).getByRole("switch", { hidden: true })), look: (r) => within(r).getByRole<HTMLInputElement>("switch", { hidden: true }).checked, shown: false, then: (r) => fireEvent.click(within(r).getByRole("switch", { hidden: true })), saved: true }],
    ["enum", { path: "tone", first: pick("Calm"), over: pick("Loud"), look: picked, shown: "Loud", then: pick("Calm"), saved: "Calm" }],
    ["list", { path: "tags", first: (r) => add(r, "one"), over: (r) => add(r, "two"), look: (r) => [...r.querySelectorAll(".chip span")].map((c) => c.textContent), shown: ["garden", "one", "two"], then: (r) => add(r, "three"), saved: ["garden", "one", "two", "three"] }],
    ["list of numbers", { path: "scores", first: (r) => add(r, "1"), over: (r) => type()(r, "2"), look: shows(), shown: "2", then: (r) => type()(r, "23"), saved: [23] }],
    [
      "position, half typed",
      {
        path: "place",
        first: (r) => type(0)(r, "59"),
        over: (r) => (type(0)(r, "60"), type(1)(r, "10")),
        look: (r) => [shows(0)(r), shows(1)(r)],
        shown: ["60", "10"],
        then: (r) => type(1)(r, "105"),
        saved: { lat: 60, lng: 105 },
      },
    ],
    [
      "position, one half cleared",
      {
        path: "place",
        first: (r) => (type(0)(r, "59"), type(1)(r, "10"), type(0)(r, "")),
        over: (r) => type(1)(r, "11"),
        look: (r) => [shows(0)(r), shows(1)(r)],
        shown: ["59", "11"],
        then: (r) => type(1)(r, "115"),
        saved: { lat: 59, lng: 115 },
      },
    ],
    ["link", { path: "more", first: (r) => web(r, "https://old.example.com"), over: (r) => type()(r, "https://new.example.com"), look: shows(), shown: "https://new.example.com", then: (r) => type()(r, "https://new.example.com/x"), saved: { kind: "external", href: "https://new.example.com/x" } }],
    ["link, taken away", { path: "more", first: (r) => web(r, "https://old.example.com"), over: pick("Nothing"), look: picked, shown: "Nothing", then: (r) => web(r, "https://x.example.com"), saved: { kind: "external", href: "https://x.example.com" } }],
    ["link, its kind chosen only", { path: "more", first: pick("A page or entry"), over: (r) => web(r, "https://new.example.com"), look: (r) => [picked(r), box(r)?.value], shown: ["A web address", "https://new.example.com"], then: (r) => type()(r, "https://new.example.com/x"), saved: { kind: "external", href: "https://new.example.com/x" } }],
    ["object", { path: "seo", first: (r) => type(0)(r, "One"), over: (r) => type(0)(r, "Two"), look: shows(0), shown: "Two", then: (r) => type(0)(r, "Two more"), saved: { title: "Two more", description: "Yours" } }],
  ];
  it.each(cases)("%s", async (_, c) => {
    const { ask, site } = await open(cms({ manifest: every }));
    const row = () => document.querySelector<HTMLElement>(`form.editor-form [data-path="${c.path}"]`)!;
    await waitFor(() => expect(site.leased()).toBe(true));
    act(() => c.first(row()));
    ask(c.path);
    act(() => c.over(surface()));
    fireEvent.click(screen.getByTestId("field-surface-done"));
    none();
    expect(c.look(row())).toEqual(c.shown);
    act(() => c.then(row()));
    await waitFor(() => expect(site.fields()[c.path]).toEqual(c.saved), { timeout: 4000 });
  });

  it("covers every kind of editor", () => {
    const covered = new Set(["text", "slug", "number", "decimal", "json", "date", "time", "boolean", "enum", "list", "geo", "link", "object", "instant"]);
    // Held elsewhere: rich text by its own test below; the rest keep no text, their rows or chips are the value's own.
    const elsewhere = new Set(["richText", "ref", "refs", "asset", "blob", "component", "components", "objects"]);
    expect(builtInEditors().kinds().map((k) => k.split(":")[0]!).filter((k) => !covered.has(k) && !elsewhere.has(k))).toEqual([]);
  });
});

describe("the caret where the page was clicked", () => {
  const TEXT = "Body text.";
  const caret = { text: TEXT, nth: 0, at: 7, from: 5, to: 9 };
  const prose = () => screen.findByTestId("field-surface").then((s) => waitFor(() => s.querySelector<HTMLElement & { editor: Editor }>(".ProseMirror") ?? Promise.reject(new Error("no editor"))));
  const chosen = (e: Editor) => [e.state.selection.from, e.state.selection.to];

  it("is there in formatted text, and a double-click selects the word, the field already open or not", async () => {
    const { tap, iframe } = await open();
    tap("body", { caret });
    const { editor } = await prose();
    await waitFor(() => expect(chosen(editor)).toEqual([8, 8]));
    // The second press gave the page the keyboard.
    tap("body", { open: true, caret: { ...caret, select: true } });
    await waitFor(() => expect(chosen(editor)).toEqual([6, 10]));
    expect(document.activeElement).not.toBe(iframe);
    expect(editor.view.hasFocus()).toBe(true);
  });

  it("is there in a plain field, or at its end when the page shows another text", async () => {
    const { tap } = await open();
    const box = () => within(surface()).getByRole<HTMLInputElement>("textbox");
    tap("heading", { open: true, caret: { text: "Hello", nth: 0, at: 2, from: 0, to: 5 } });
    expect(document.activeElement).toBe(box());
    expect([box().selectionStart, box().selectionEnd]).toEqual([2, 2]);
    tap("heading", { open: true, caret: { text: "Other", nth: 0, at: 2, from: 0, to: 5, select: true } });
    expect([box().selectionStart, box().selectionEnd]).toEqual([5, 5]);
  });

  it("types what was pressed before the editor was drawn, where the click was", async () => {
    // The editor's code still loading: it isn't found yet.
    let drawn = false;
    const real = Element.prototype.querySelector;
    vi.spyOn(Element.prototype, "querySelector").mockImplementation(function (this: Element, selector: string) {
      return selector === ".ProseMirror" && !drawn ? null : real.call(this, selector);
    });
    const { tap } = await open();
    tap("body", { caret });
    const root = surface();
    expect(document.activeElement).toBe(root);
    for (const key of "ab") fireEvent.keyDown(root, { key });
    drawn = true;
    const { editor } = await prose();
    await waitFor(() => expect(editor.getText()).toBe("Body teabxt."));
  });
});

describe("the second press of a double press", () => {
  /** What a mouse or a finger sends, where the region was. */
  const press = (el: Element, at = { clientX: 150, clientY: 120 }) => {
    const init = { ...at, button: 0, pointerId: 1, pointerType: "mouse", detail: 1 };
    fireEvent.pointerDown(el, init);
    fireEvent.mouseDown(el, init);
    fireEvent.pointerUp(el, init);
    fireEvent.mouseUp(el, init);
    fireEvent.click(el, init);
  };
  const covering = () => {
    for (const side of ["offsetWidth", "offsetHeight"] as const)
      vi.spyOn(HTMLElement.prototype, side, "get").mockImplementation(function (this: HTMLElement) {
        return this.matches("[data-testid=field-surface]") ? 1300 : 0;
      });
  };
  const later = () => vi.spyOn(performance, "now").mockReturnValue(performance.now() + 600);

  it("doesn't close a dialog that opened under it, and a press outside later does", async () => {
    covering();
    const { tap } = await open();
    tap("featured");
    await waitFor(() => expect(surface().closest("[data-surface=dialog]")).toBeTruthy());
    const overlay = document.querySelector(".modal-overlay")!;
    press(overlay);
    expect(surface()).toBeTruthy();
    later();
    press(overlay);
    none();
  });

  it.each([["popover", 1440], ["drawer", 390]] as const)("presses nothing in a %s that opened under it", async (kind, width) => {
    viewport(width, 844);
    const { tap } = await open();
    tap("featured");
    expect(surface().dataset["surface"]).toBe(kind);
    press(screen.getByTestId("field-surface-done"));
    expect(surface()).toBeTruthy();
    // Beside the region the person didn't press before: it is a press of its own.
    press(screen.getByTestId("field-surface-done"), { clientX: 500, clientY: 500 });
    none();
  });

  it("presses nothing in the note about another entry's region", async () => {
    const { tap, router } = await open();
    tap("name", { entry: AUTHOR, locale: "" });
    const edit = await screen.findByTestId("editor-edit-other");
    press(edit);
    await act(() => new Promise((r) => setTimeout(r, 30)));
    expect(router.state.location.pathname).toBe(`/entries/${ID}`);
  });
});

describe("where the region is, said late (M23)", () => {
  it("doesn't open a field again that was closed, or go back to one that was left", async () => {
    const { ask, sayAll, rect } = await open();
    ask("featured");
    sayAll({ type: "aronia:region", path: "featured", rect: null, ended: "away" }, { type: "aronia:region", path: "featured", rect });
    none();
    ask("featured");
    sayAll({ type: "aronia:focus", path: "tags", rect }, { type: "aronia:region", path: "featured", rect: { ...rect, y: 5 } });
    expect(screen.getByRole("dialog", { name: "Tags" })).toBeTruthy();
    ask("seo.title");
    // Widened, the place of the region it came from doesn't narrow it again.
    fireEvent.click(screen.getByRole("button", { name: "All of Search" }));
    sayAll({ type: "aronia:region", path: "seo.title", rect: { ...rect, y: 9 } });
    expect(screen.getByRole("dialog", { name: "Search" })).toBeTruthy();
  });
});

describe("on a phone (M23)", () => {
  beforeEach(() => viewport(390, 844));

  it("opens a tapped region's field in the drawer: plain text too, none in place", async () => {
    const { tap, sent, site, iframe } = await open();
    expect(sent("aronia:fields").at(-1)).toMatchObject({ open: "tap", editable: [] });
    tap("heading");
    await waitFor(() => expect(sent("aronia:highlight").at(-1)).toMatchObject({ entry: ID, path: "heading" }));
    const drawer = screen.getByRole("dialog", { name: "Heading" });
    expect(drawer.dataset["surface"]).toBe("drawer");
    // The drawer takes the focus, not its input, and the page gives way to it.
    expect(document.activeElement).toBe(drawer);
    expect(document.documentElement.dataset["fieldDrawer"]).toBe("");
    expect(drawer.style.getPropertyValue("max-height")).toBe("422px");
    expect(await axeViolations()).toEqual([]);
    fireEvent.change(within(drawer).getByRole("textbox", { name: /Heading/ }), { target: { value: "Hi" } });
    // One tap takes another field in; a tap beside the fields leaves it open.
    tap("featured");
    expect(screen.getByRole("dialog", { name: "Featured" })).toBeTruthy();
    fireEvent.click(screen.getByTestId("field-surface-done"));
    none();
    expect(document.documentElement.dataset["fieldDrawer"]).toBeUndefined();
    await waitFor(() => expect(document.activeElement).toBe(iframe));
    await waitFor(() => expect(site.fields()["heading"]).toBe("Hi"));
  });

  it("has the formatted text's tools in the drawer, which covers the strip", async () => {
    const { tap } = await open();
    tap("body");
    const drawer = await screen.findByRole("dialog", { name: "Text" });
    expect(await within(drawer).findByRole("toolbar")).toBeTruthy();
    expect(within(screen.getByTestId("text-tools")).queryByRole("toolbar")).toBeNull();
  });

  it("grows and shrinks by its handle, dragged or tapped, and closes when swiped down, keeping the changes", async () => {
    const { tap, site } = await open();
    tap("heading");
    const handle = () => screen.getByTestId("field-drawer-handle");
    fireEvent.click(handle());
    expect(handle().getAttribute("aria-expanded")).toBe("true");
    expect(surface().style.getPropertyValue("height")).toBe("832px");
    fireEvent.click(screen.getByRole("button", { name: "Make the drawer smaller" }));
    expect(handle().getAttribute("aria-label")).toBe("Make the drawer taller");
    const drag = (by: number) => {
      fireEvent.pointerDown(handle(), { button: 0, clientY: 400, pointerId: 1 });
      fireEvent.pointerMove(handle(), { clientY: 400 + by, pointerId: 1 });
      fireEvent.pointerUp(handle(), { clientY: 400 + by, pointerId: 1 });
      // The browser's click after a drag on the handle.
      if (screen.queryByTestId("field-drawer-handle")) fireEvent.click(handle());
    };
    drag(-60);
    expect(handle().getAttribute("aria-expanded")).toBe("true");
    drag(90);
    expect(handle().getAttribute("aria-expanded")).toBe("false");
    fireEvent.change(screen.getByRole("textbox", { name: /Heading/ }), { target: { value: "Kept" } });
    drag(90);
    none();
    await waitFor(() => expect(site.fields()["heading"]).toBe("Kept"));
  });

  it("slides in however soon the region's place is said again, and only another field skips that", async () => {
    const { ask, say, rect } = await open();
    ask("heading");
    say({ type: "aronia:region", path: "heading", rect: { ...rect, y: 40 } });
    expect(surface().dataset["switched"]).toBeUndefined();
    ask("featured");
    expect(surface().dataset["switched"]).toBe("");
  });

  it("asks before a swipe down drops what isn't finished", async () => {
    const { ask } = await open();
    ask("minutes");
    fireEvent.change(screen.getByRole("textbox", { name: /Minutes/ }), { target: { value: "12x" } });
    const handle = screen.getByTestId("field-drawer-handle");
    fireEvent.pointerDown(handle, { button: 0, clientY: 400, pointerId: 1 });
    fireEvent.pointerMove(handle, { clientY: 500, pointerId: 1 });
    fireEvent.pointerUp(handle, { clientY: 500, pointerId: 1 });
    expect(screen.getByTestId("field-surface-go-on")).toBeTruthy();
  });

  it("takes the handle's next press after a drag by the title", async () => {
    const { ask } = await open();
    ask("heading");
    const title = screen.getByRole("heading", { name: "Heading" });
    fireEvent.pointerDown(title, { button: 0, clientY: 400, pointerId: 1 });
    fireEvent.pointerMove(title, { clientY: 420, pointerId: 1 });
    fireEvent.pointerUp(title, { clientY: 420, pointerId: 1 });
    fireEvent.click(screen.getByTestId("field-drawer-handle"));
    expect(screen.getByTestId("field-drawer-handle").getAttribute("aria-expanded")).toBe("true");
  });

  it("stands on the keyboard, where a list takes the height that is left", async () => {
    const view = Object.assign(new EventTarget(), { height: 500, width: 390, offsetTop: 0, offsetLeft: 0, scale: 1 });
    vi.stubGlobal("visualViewport", view);
    const { tap } = await open();
    tap("heading");
    expect(surface().style.getPropertyValue("bottom")).toBe("344px");
    expect(surface().style.getPropertyValue("max-height")).toBe("250px");
    tap("sections");
    expect(surface().style.getPropertyValue("height")).toBe("488px");
    act(() => {
      view.height = 844;
      view.dispatchEvent(new Event("resize"));
    });
    expect(surface().style.getPropertyValue("bottom")).toBe("0px");
    expect(surface().style.getPropertyValue("max-height")).toBe("422px");
  });

  it("asks on Escape in the drawer too", async () => {
    const { ask } = await open();
    ask("heading");
    const input = screen.getByRole("textbox", { name: /Heading/ });
    fireEvent.change(input, { target: { value: "Hi" } });
    fireEvent.keyDown(input, { key: "Escape" });
    expect(document.activeElement).toBe(screen.getByRole("button", { name: "Keep changes" }));
  });
});

describe("the channel (M23)", () => {
  it("says how fields open and which one is open only to an overlay that opens them, again after every load", () => {
    const sent: { type: string; [key: string]: unknown }[] = [];
    const channel = new PreviewChannel(ORIGIN, (run) => run());
    channel.attach({ contentWindow: { postMessage: (m: never) => sent.push(m) } } as unknown as HTMLIFrameElement);
    const fields = { entry: ID, locale: "en", editable: [{ path: "heading", label: "Heading", multiLine: false }], messages: { start: "", startMultiLine: "", commit: "", cancel: "", linkHint: "" }, open: "tap" as const };
    const edit = { entry: ID, locale: "en", path: "heading", value: "", phase: "start" as const };
    channel.ready(["edit"]);
    channel.fields(fields);
    channel.opened({ entry: ID, locale: "en", path: "heading" });
    expect(sent).toHaveLength(1);
    expect(sent[0]).not.toHaveProperty("open");
    expect(channel.allowsEdit(edit)).toBe(true);
    channel.ready(["edit", "open"]);
    expect(sent.slice(1)).toMatchObject([{ type: "aronia:fields", open: "tap", editable: [] }, { type: "aronia:opened", ref: { path: "heading" } }]);
    expect(channel.allowsEdit(edit)).toBe(false);
    // The open field before its outline, so the page doesn't scroll to it.
    channel.highlight({ entry: ID, path: "heading" });
    sent.length = 0;
    channel.ready(["edit", "open"]);
    expect(sent.map((m) => m.type)).toEqual(["aronia:fields", "aronia:opened", "aronia:highlight"]);
  });
});

describe("what a path opens, undoing and placing (M23)", () => {
  const model: FormModel = readForm(manifest, "en");
  const type = model.types.get("article")!;
  const words = { label: (_: unknown, f: { key: string }) => f.key, item: (n: number) => `Item ${n}` };
  const place = (path: string) => placeField(model, type, (at) => getAt(start(), at), path, words);

  it("finds a field, an item's fields and what they sit in, and nothing for what this form doesn't show", () => {
    expect(place("heading")).toMatchObject({ label: "heading", item: false, around: null });
    expect(place("seo.title")).toMatchObject({ label: "title", around: { path: "seo" } });
    expect(place("sections[k:b]")).toMatchObject({ label: "Banner: Autumn", item: true, around: { path: "sections" } });
    expect(place("sections[k:b]")!.rows.map((r) => r.path)).toEqual(["sections[k:b].headline", "sections[k:b].wide", "sections[k:b].size"]);
    for (const path of ["internal", "nothing", "sections[k:gone]", "sections[k:s]", "sections[k:s].headline", "heading.x", "heading[k:a]"]) expect(place(path)).toBeNull();
  });

  it("says which fields are around it", () => {
    const inside = (path: string) => place(path)?.inside.map((r) => [r.path, r.depth]);
    expect([inside("sections"), inside("sections[k:b]"), inside("sections[k:b].headline"), inside("seo.title")]).toEqual([[], [["sections", 0]], [["sections", 0]], [["seo", 0]]]);
  });

  // What the person has (`last`), what it held without their changes, and what others did meanwhile: what Undo leaves.
  const shape = shapeOf(model, "article");
  const undone = (field: string, was: Json, last: Json, now: Json) => {
    const to = merge(shape, field, last, was, now, "theirs");
    let fields: JsonObject = { [field]: now };
    const writes = writesTo(shape, field, now, to);
    for (const w of writes) {
      if (w.kind === "set") fields = setAt(fields, w.path, w.value);
      else fields = setAt(fields, w.op.path, applyOp(getAt(fields, w.op.path) as Json[], w.op));
    }
    expect(fields[field]).toEqual(to);
    return { left: to as Json, writes };
  };

  it("takes back the person's changes to a list item by item, leaving what others did meanwhile", () => {
    const was = [banner("a", "A"), banner("b", "B"), banner("c", "C")];
    // Removed a, moved c first, added n, changed b.
    const last = [banner("c", "C"), banner("b", "B2"), banner("n", "N")];
    const headlines = (list: Json) => (list as JsonObject[]).map((i) => [i["key"], (i["fields"] as JsonObject)["headline"]]);
    expect(headlines(undone("sections", was, last, [banner("c", "C theirs"), banner("b", "B2"), banner("n", "N"), banner("t", "Theirs")]).left)).toEqual([
      ["a", "A"],
      ["b", "B"],
      ["c", "C theirs"],
      ["t", "Theirs"],
    ]);
    // The item the person changed is gone, and so is the one their removal was beside: neither is written to.
    const gone = undone("sections", was, [banner("a", "A"), banner("b", "B2")], [banner("t", "Theirs")]);
    expect(headlines(gone.left)).toEqual([["t", "Theirs"], ["c", "C"]]);
    expect(gone.writes).toEqual([{ kind: "op", op: { op: "insert", path: "sections", value: banner("c", "C"), after: "t" } }]);
  });

  it("takes back an object's fields one by one, and leaves a value someone else has written since", () => {
    expect(undone("seo", { title: "A", description: "D" }, { title: "Mine", description: "D" }, { title: "Mine", description: "Theirs" }).writes).toEqual([{ kind: "set", path: "seo.title", value: "A", unset: false }]);
    expect(undone("heading", "A", "Mine", "Theirs").writes).toEqual([]);
    // A field that can't hold null goes back to its default.
    expect(writesTo(shape, "slug", "mine", null)).toEqual([{ kind: "set", path: "slug", value: null, unset: true }]);
    expect(writesTo(shape, "summary", "mine", null)).toEqual([{ kind: "set", path: "summary", value: null, unset: false }]);
  });

  it("takes the first side with room beside the region, and none where none has", () => {
    const within = { left: 0, top: 0, right: 1000, bottom: 800 };
    const size = { width: 300, height: 200 };
    const region = { left: 400, top: 100, right: 550, bottom: 140 };
    expect(placeBeside(region, size, within)).toMatchObject({ side: "right", left: 564, top: 100 });
    expect(placeBeside({ ...region, left: 600, right: 750 }, size, within)).toMatchObject({ side: "left", left: 286 });
    expect(placeBeside({ left: 0, top: 10, right: 1000, bottom: 60 }, size, within)).toMatchObject({ side: "below", top: 74 });
    expect(placeBeside({ left: 0, top: 500, right: 1000, bottom: 790 }, size, within)).toMatchObject({ side: "above", top: 286 });
    expect(placeBeside({ left: 0, top: 0, right: 1000, bottom: 800 }, size, within)).toBeNull();
    // Scrolled away, it stays in the window on the side it has.
    expect(placeOn("right", { ...region, top: -900, bottom: -860 }, size, within)).toMatchObject({ top: 12, covers: false });
  });
});

describe("what the keyboard covers (M23)", () => {
  it("is known when the page is pinched in too", () => {
    viewport(390, 844);
    const view = (more: object) => vi.stubGlobal("visualViewport", { height: 844, width: 390, offsetTop: 0, offsetLeft: 0, scale: 1, ...more });
    view({ scale: 2, height: 422, offsetTop: 100 });
    expect(readVisible()).toEqual({ top: 0, height: 844, under: 0, keyboard: false });
    view({ scale: 2, height: 250, offsetTop: 100 });
    expect(readVisible()).toEqual({ top: 0, height: 500, under: 344, keyboard: true });
  });
});
