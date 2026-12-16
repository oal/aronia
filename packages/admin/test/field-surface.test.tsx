// Fields opened over the full-screen preview (M23, docs/spec/13-admin.md#editing-fields-in-full-screen): a region's field
// opens beside it on a double-click (the page's `open`), another takes its place on a click, a click elsewhere closes it;
// a dialog where it would cover its region; a drawer on a phone, offered by the bar; changes autosave on the page's own
// session; Escape asks when something changed; Undo takes back the person's own changes; held entries show why; a site
// with an older overlay keeps what it had. With the units beside it: what a path opens, undoing, placing.
import { act, cleanup, fireEvent, render, screen, waitFor, within } from "@testing-library/react";
import { RouterProvider } from "@tanstack/react-router";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { accessOf, axeViolations, fakeHost, servicesFor, type Call, type Json } from "./harness.js";
import { FakeAdmin, testQueryClient } from "../testing/fakeHost.js";
import { memoryRouter } from "../src/router.js";
import { readForm, type FormModel } from "../src/model/form.js";
import { applyOp, getAt, setAt, type ListOp } from "../src/model/patch.js";
import type { JsonObject } from "../src/model/diff.js";
import { PreviewChannel } from "../src/editor/preview/link.js";
import { placeField } from "../src/pages/preview/fieldPlace.js";
import { placeBeside, placeOn } from "../src/pages/preview/fieldPlacement.js";
import { undoChange } from "../src/pages/preview/undoChanges.js";

const BASE = "/api/authoring/v1";
const ID = "0195f3b0-1a2b-7c3d-8e4f-5a6b7c8d9e77";
const AUTHOR = "0195f3b0-1a2b-7c3d-8e4f-5a6b7c8d9e99";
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
      ],
    },
    { key: "banner", kind: "component", name: "Banner", label: "Banner", titleField: "headline", fields: [text("headline", "Headline", { required: true }), { key: "wide", kind: "boolean", label: "Wide" }] },
    { key: "author", kind: "entry", name: "Author", label: "Author", titleField: "name", fields: [text("name", "Name", { required: true })] },
  ],
  objects: [{ name: "seo", fields: [text("title", "Search title", { nullable: true })] }],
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
  seo: { title: "Hello there" },
});

const operations = ["access.mine", "entries.find", "entries.get", "entries.update", "drafts.lease", "preview.createToken", "schema.get", "sites.list"];

function cms(options: { leases?: Json[]; operations?: string[] } = {}) {
  let fields = start();
  let revision = 2;
  const entry = (): Json => ({
    id: ID,
    type: "article",
    locale: "en",
    sys: { site: "main", version: null, revision, status: "published", title: String(fields["heading"]), url: "/news/hello", locales: ["en"], createdAt: "2026-11-01T08:00:00Z", updatedAt: "2026-11-29T09:00:00Z", publishedAt: null, firstPublishedAt: "2026-11-02T08:00:00Z", parent: null, leases: options.leases ?? [] },
    fields: fields as Json,
  });
  const patches: { set?: { [path: string]: Json }; unset?: string[]; ops?: ListOp[] }[] = [];
  const fake = fakeHost((call) => {
    const path = pathOf(call);
    if (path === `${BASE}/access`) return { status: 200, body: accessOf({ operations: options.operations ?? operations }) };
    if (path === `${BASE}/schema`) return { status: 200, body: { hash: "h", applied: true, appliedHash: "h", manifest } };
    if (path === "/api/query/v1/sites/main/resolve")
      return { status: 200, body: { kind: "entry", entry: { id: ID, type: "article", locale: "en", sys: {}, fields: {} }, route: { site: "main", locale: "en", path: "/news/hello" }, breadcrumbs: [], meta: { cacheTags: [] } } };
    if (path === `${BASE}/entries/${ID}` && call.method === "PATCH") {
      const body = call.body as (typeof patches)[number];
      patches.push(body);
      for (const op of body.ops ?? []) fields = setAt(fields, op.path, applyOp((getAt(fields, op.path) as Json[]) ?? [], op));
      for (const [at, value] of Object.entries(body.set ?? {})) fields = setAt(fields, at, value);
      for (const at of body.unset ?? []) fields = setAt(fields, at, null);
      revision++;
      return { status: 200, body: { entry: entry(), warnings: [] } };
    }
    if (path === `${BASE}/entries/${ID}`) return { status: 200, body: entry() };
    if (path === `${BASE}/entries/${AUTHOR}`)
      return { status: 200, body: { id: AUTHOR, type: "author", locale: null, sys: { site: null, version: null, revision: 1, status: "published", title: "Ingrid", url: null, createdAt: "2026-11-01T08:00:00Z", updatedAt: "2026-11-29T09:00:00Z", publishedAt: null, firstPublishedAt: null, parent: null, leases: [] }, fields: { name: "Ingrid" } } };
    if (path.endsWith("/leases")) return { status: 200, body: { entry: ID, locale: "en", changeset: null, held: true, lease: null, takenOver: false, renewAfter: 30 } };
    if (path.endsWith("/leases/release")) return { status: 200, body: { released: true } };
    if (path.endsWith("/events") || path.endsWith("/references")) return { status: 200, body: { items: [], next: null } };
    if (path === `${BASE}/preview-tokens`)
      return { status: 201, body: { token: { id: "t1", kind: "preview", name: "Preview", display: "arp_abc…", user: null, client: null, agent: false, scopes: [], roles: [], site: "main", createdAt: "2026-12-01T10:00:00Z", expiresAt: "2099-12-01T10:15:00Z", lastUsedAt: null, revokedAt: null }, secret: "arp_abcdefghijklmnop" } };
    return undefined;
  });
  return { fake, patches, fields: () => fields, leased: () => fake.calls.some((c) => pathOf(c).endsWith("/leases")) };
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
  const router = memoryRouter("/admin/preview?site=main&layer=shared&path=%2Fnews%2Fhello&locale=en");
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
      window.dispatchEvent(new MessageEvent("message", { data: { version: 2, entry: ID, locale: "en", ...data }, origin: ORIGIN, source: win as unknown as Window }));
    });
  };
  const sent = (type: string) => post.mock.calls.map(([m]) => m).filter((m) => m.type === type);
  await waitFor(() => expect(screen.getByTestId("fs-title").textContent).toBe("Hello"));
  say({ type: "aronia:ready", path: "/news/hello", features });
  await waitFor(() => expect(sent("aronia:fields").at(-1)).toMatchObject({ entry: ID }));
  const rect = { x: 100, y: 100, width: 200, height: 40 };
  const ask = (path: string, more: object = {}) => say({ type: "aronia:focus", path, rect, open: true, ...more });
  const tap = (path: string, more: object = {}) => say({ type: "aronia:focus", path, rect, ...more });
  return { site, router, iframe, say, sent, ask, tap };
}
const surface = () => screen.getByTestId("field-surface");
const none = () => expect(screen.queryByTestId("field-surface")).toBeNull();
const headline = () => screen.getByRole("textbox", { name: /Headline/ }) as HTMLInputElement;

describe("a field open over the page (M23)", () => {
  it("opens beside its region with the form's own editor, saves as patches on the page's session, and Done gives the page the focus back", async () => {
    const { site, ask, sent, iframe } = await open();
    expect(sent("aronia:fields").at(-1)).toMatchObject({ open: "double" });
    expect(site.leased()).toBe(false);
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
    expect(screen.getByTestId("fs-editing").textContent).toBe("Editing Heading");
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

  it("asks for an Escape pressed on the page too", async () => {
    const { ask, say } = await open();
    ask("sections[k:a].headline");
    fireEvent.change(headline(), { target: { value: "Summer" } });
    say({ type: "aronia:region", path: "sections[k:a].headline", rect: null, ended: "escape" });
    expect(screen.getByRole("group", { name: "Keep your changes?" })).toBeTruthy();
  });

  it("offers a click on the page's own field in the bar, and a region of another entry as before", async () => {
    const { tap, ask, router } = await open();
    tap("seo.title");
    fireEvent.click(await screen.findByRole("button", { name: "Edit Search title" }));
    expect(screen.getByRole("dialog", { name: "Search title" })).toBeTruthy();
    expect(screen.getByRole("button", { name: "All of Search" })).toBeTruthy();
    ask("name", { entry: AUTHOR, locale: "en" });
    none();
    fireEvent.click(await screen.findByRole("button", { name: "Edit Ingrid" }));
    await waitFor(() => expect(router.state.location.pathname).toBe(`/entries/${AUTHOR}`));
  });

  it("offers the editor for what this form has no field for: a hidden field, a shared component's", async () => {
    const { ask, router } = await open();
    ask("internal");
    none();
    ask("sections[k:s].headline");
    none();
    fireEvent.click(screen.getByRole("button", { name: "Edit Hello" }));
    await waitFor(() => expect(router.state.location.pathname).toBe(`/entries/${ID}`));
    expect(router.state.location.search).toMatchObject({ field: "sections[k:s].headline" });
  });

  it("opens the field in the entry's own form from the surface", async () => {
    const { ask, router } = await open();
    ask("featured");
    fireEvent.click(screen.getByRole("button", { name: "Open this field in the editor" }));
    await waitFor(() => expect(router.state.location.pathname).toBe(`/entries/${ID}`));
    expect(router.state.location.search).toMatchObject({ field: "featured" });
  });

  it("shows a field read-only with why when someone else has the entry, taking no lease", async () => {
    const leases = [{ actor: { kind: "user", id: "kari@example.com", client: null }, name: "Kari", locale: "en", layer: null, since: "2026-12-01T10:00:00Z", expiresAt: "2099-12-01T10:00:00Z" }] as unknown as Json[];
    const site = cms({ leases });
    const { ask } = await open(site);
    ask("sections[k:a].headline");
    expect(screen.getByTestId("field-surface-why").textContent).toBe("Kari is editing this page");
    expect(headline().readOnly).toBe(true);
    expect(await axeViolations()).toEqual([]);
    await act(() => new Promise((r) => setTimeout(r, 50)));
    expect(site.leased()).toBe(false);
    fireEvent.keyDown(headline(), { key: "Escape" });
    none();
  });

  it("says the page can't be changed without the permission", async () => {
    const { ask } = await open(cms({ operations: operations.filter((o) => o !== "entries.update") }));
    ask("featured");
    expect(screen.getByTestId("field-surface-why").textContent).toBe("You can read this page, but not change it");
  });

  it("leaves a site with an older overlay as it was: the editor offered, nothing opened, plain text in place on a phone", async () => {
    const { tap, sent } = await open(cms(), ["stega", "patch", "edit", "point"]);
    expect(sent("aronia:fields").at(-1)).not.toHaveProperty("open");
    tap("featured");
    expect(await screen.findByRole("button", { name: "Edit Hello" })).toBeTruthy();
    none();
    expect(sent("aronia:opened")).toEqual([]);
    cleanup();
    viewport(390, 844);
    const phone = await open(cms(), ["stega", "patch", "edit", "point"]);
    expect(phone.sent("aronia:fields").at(-1)!["editable"]).not.toEqual([]);
  });
});

describe("on a phone (M23)", () => {
  beforeEach(() => viewport(390, 844));

  it("outlines a tapped region and offers it in the bar, which opens the drawer: plain text too, none in place", async () => {
    const { tap, sent, site } = await open();
    expect(sent("aronia:fields").at(-1)).toMatchObject({ open: "tap", editable: [] });
    tap("heading");
    none();
    await waitFor(() => expect(sent("aronia:highlight").at(-1)).toMatchObject({ entry: ID, path: "heading" }));
    fireEvent.click(screen.getByRole("button", { name: "Edit Heading" }));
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
    await waitFor(() => expect(document.activeElement).toBe(screen.getByRole("button", { name: "Edit Featured" })));
    await waitFor(() => expect(site.fields()["heading"]).toBe("Hi"));
  });

  it("grows and shrinks by its handle, dragged or tapped, and closes when swiped down, keeping the changes", async () => {
    const { tap, site } = await open();
    tap("heading");
    fireEvent.click(screen.getByRole("button", { name: "Edit Heading" }));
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

  it("stands on the keyboard, where a list takes the height that is left", async () => {
    const view = Object.assign(new EventTarget(), { height: 500, width: 390, offsetTop: 0, offsetLeft: 0, scale: 1 });
    vi.stubGlobal("visualViewport", view);
    const { tap } = await open();
    tap("heading");
    fireEvent.click(screen.getByRole("button", { name: "Edit Heading" }));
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
    expect(place("sections[k:b]")!.rows.map((r) => r.path)).toEqual(["sections[k:b].headline", "sections[k:b].wide"]);
    for (const path of ["internal", "nothing", "sections[k:gone]", "sections[k:s]", "sections[k:s].headline", "heading.x", "heading[k:a]"]) expect(place(path)).toBeNull();
  });

  it("takes back the person's changes to a list item by item, leaving what others did meanwhile", () => {
    const was = [banner("a", "A"), banner("b", "B"), banner("c", "C")];
    // Removed a, moved c first, added n, changed b.
    const last = [banner("c", "C"), banner("b", "B2"), banner("n", "N")];
    let now: JsonObject = { sections: [banner("c", "C theirs"), banner("b", "B2"), banner("n", "N"), banner("t", "Theirs")] };
    undoChange("sections", was, last, {
      set: (at, value) => (now = setAt(now, at, value ?? null)),
      op: (op) => (now = setAt(now, op.path, applyOp(getAt(now, op.path) as Json[], op))),
    });
    expect((now["sections"] as JsonObject[]).map((i) => [i["key"], (i["fields"] as JsonObject)["headline"]])).toEqual([
      ["a", "A"],
      ["b", "B"],
      ["c", "C theirs"],
      ["t", "Theirs"],
    ]);
  });

  it("takes the first side with room beside the region, clear of the assistant's window where one is, and none where none has", () => {
    const within = { left: 0, top: 0, right: 1000, bottom: 800 };
    const size = { width: 300, height: 200 };
    const region = { left: 400, top: 100, right: 550, bottom: 140 };
    expect(placeBeside(region, size, within, null)).toMatchObject({ side: "right", left: 564, top: 100 });
    expect(placeBeside(region, size, within, { left: 600, top: 0, right: 1000, bottom: 500 })).toMatchObject({ side: "left", left: 86 });
    expect(placeBeside({ left: 0, top: 10, right: 1000, bottom: 60 }, size, within, null)).toMatchObject({ side: "below", top: 74 });
    expect(placeBeside({ left: 0, top: 500, right: 1000, bottom: 790 }, size, within, null)).toMatchObject({ side: "above", top: 286 });
    expect(placeBeside({ left: 0, top: 0, right: 1000, bottom: 800 }, size, within, null)).toBeNull();
    // Scrolled away, it stays in the window on the side it has.
    expect(placeOn("right", { ...region, top: -900, bottom: -860 }, size, within)).toMatchObject({ top: 12, covers: false });
  });
});
