// The entry on the stage (docs/spec/13-admin.md#layout): Browse, Edit and Translate, in the address and kept between
// entries; the drawer, remembered beside the page and closed at first over it; the page's frame and the form's element,
// which nothing here makes again; the bar's main action; F6 through the frame's parts; and a page that doesn't open.
import { act, cleanup, fireEvent, screen, waitFor, within } from "@testing-library/react";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { barSize } from "../src/components/Bar.js";
import { noteCreated } from "../src/editor/created.js";
import { SLOW_PAGE_MS } from "../src/editor/preview/PreviewPane.js";
import { readDrawer, writeDrawer } from "../src/model/drawer.js";
import { accessOf, axeViolations, fakeHost, fromMenu, keepDrawer, openDrawer, renderAt, type Call, type Json } from "./harness.js";

const BASE = "/api/authoring/v1";
const ID = "0195f3b0-1a2b-7c3d-8e4f-5a6b7c8d9e77";
const OTHER = "0195f3b0-1a2b-7c3d-8e4f-5a6b7c8d9e55";
const ORIGIN = "https://www.example.com";
const PREVIEW = `${ORIGIN}/__aronia/preview?path=/#token={token}`;
const USER = "ola@example.com";
const url = (call: Call) => new URL(call.path, "https://cms.example.com");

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
        { key: "heading", kind: "text", label: "Heading", required: true, localized: true },
        { key: "summary", kind: "text", label: "Summary", localized: true, nullable: true },
        { key: "source", kind: "text", label: "Source", nullable: true },
      ],
    },
  ],
  objects: [],
  enums: [],
  labels: {},
};
const reader = ["access.mine", "entries.get", "entries.find", "entries.whereUsed", "preview.createToken", "schema.get", "sites.list", "sites.tree"];
const operations = [...reader, "drafts.lease", "entries.publish", "entries.update"];

interface Options {
  operations?: string[];
  status?: string;
  publish?: () => { status: number; body: Json };
}

function host({ operations: may = operations, status = "changed", publish }: Options = {}) {
  let written: { [key: string]: Json } = {};
  let revision = 2;
  const entry = (id: string, locale: string): Json => ({
    id,
    type: "article",
    locale,
    sys: { site: "main", version: null, revision, status, title: id === ID ? "Hello" : "Elsewhere", url: id === ID ? "/news/hello" : "/news/elsewhere", locales: ["en", "nb"], createdAt: "2026-11-01T08:00:00Z", updatedAt: "2026-11-29T09:00:00Z", publishedAt: "2026-11-02T08:00:00Z", firstPublishedAt: "2026-11-02T08:00:00Z", parent: null, leases: [] },
    fields: { slug: "hello", heading: id === ID ? (locale === "nb" ? "Hei" : "Hello") : "Elsewhere", summary: null, source: null, ...(id === ID ? written : {}) },
  });
  return fakeHost((call) => {
    const path = url(call).pathname;
    const locale = url(call).searchParams.get("locale") ?? "en";
    if (path === `${BASE}/access`) return { status: 200, body: accessOf({ operations: may }) };
    if (path === `${BASE}/schema`) return { status: 200, body: { hash: "h", applied: true, appliedHash: "h", manifest } };
    if (path === `${BASE}/entries/${ID}/publish` && publish) return publish();
    if (path === `${BASE}/entries/${ID}` && call.method === "PATCH") {
      written = { ...written, ...((call.body as { set?: { [key: string]: Json } }).set ?? {}) };
      revision++;
      return { status: 200, body: { entry: entry(ID, "en"), warnings: [] } };
    }
    for (const id of [ID, OTHER]) if (path === `${BASE}/entries/${id}` && call.method === "GET") return { status: 200, body: entry(id, locale) };
    if (path === "/api/query/v1/sites/main/resolve") {
      const at = url(call).searchParams.get("path");
      const found = at === "/news/elsewhere" ? OTHER : ID;
      return { status: 200, body: { kind: "entry", entry: { id: found, type: "article", locale: "en", sys: {}, fields: {} }, route: { site: "main", locale: "en", path: at }, breadcrumbs: [], meta: { cacheTags: [] } } };
    }
    if (path.endsWith("/leases")) return { status: 200, body: { entry: ID, locale: "en", changeset: null, held: true, lease: null, takenOver: false, renewAfter: 30 } };
    if (path.endsWith("/leases/release")) return { status: 200, body: { released: true } };
    if (path.endsWith("/events")) return { status: 200, body: { items: [], next: null } };
    if (path === `${BASE}/preview-tokens`) {
      return { status: 201, body: { token: { id: "t1", kind: "preview", name: "Preview", display: "arp_abc…", user: null, client: null, agent: false, scopes: [], roles: [], site: "main", createdAt: "2026-12-01T10:00:00Z", expiresAt: "2099-12-01T10:15:00Z", lastUsedAt: null, revokedAt: null }, secret: "arp_abcdefghijklmnop" } };
    }
    return undefined;
  });
}

function size(width: number) {
  act(() => {
    (window as unknown as { happyDOM: { setViewport(v: { width: number; height: number }): void } }).happyDOM.setViewport({ width, height: 900 });
    window.dispatchEvent(new Event("resize"));
  });
}

beforeEach(() => size(1440));
afterEach(() => {
  cleanup();
  vi.useRealTimers();
  sessionStorage.clear();
  localStorage.clear();
});

async function open(fake = host(), search = "?locale=en", previewUrl: string | undefined = PREVIEW) {
  const { router } = renderAt(`/admin/entries/${ID}${search}`, fake, previewUrl ? { previewUrl } : {});
  await screen.findByTestId("entry-editor");
  await screen.findByTestId("editor-drawer-toggle");
  return router;
}

/** The page's frame, with a window that records what the stage posts to it. */
async function frame() {
  const iframe = await screen.findByTestId<HTMLIFrameElement>("preview-frame");
  const post = vi.fn();
  const site = { postMessage: post };
  Object.defineProperty(iframe, "contentWindow", { configurable: true, get: () => site });
  const say = (data: object) =>
    act(() => {
      iframe.focus();
      window.dispatchEvent(new MessageEvent("message", { data: { version: 2, ...data }, origin: ORIGIN, source: site as unknown as Window }));
    });
  const sent = (type: string) => post.mock.calls.map((c) => c[0] as { type: string; on?: boolean }).filter((m) => m.type === type);
  return { iframe, say, sent };
}

const modeOf = () => screen.getByTestId("entry-editor").getAttribute("data-mode");
const press = (mode: "browse" | "edit" | "translate") => fireEvent.click(screen.getByTestId(`editor-mode-${mode}`));
const drawer = () => screen.getByTestId("editor-drawer");

describe("the modes", () => {
  it("opens a page in Browse, and puts the mode in the address, so that Back and a reload work", async () => {
    const router = await open();
    await frame();
    expect(modeOf()).toBe("browse");
    expect(screen.getAllByRole("radio").map((r) => [r.textContent, r.getAttribute("aria-checked")])).toEqual([["Browse", "true"], ["Edit", "false"], ["Translate", "false"]]);
    expect(await axeViolations()).toEqual([]);
    press("edit");
    await waitFor(() => expect(modeOf()).toBe("edit"));
    expect(router.state.location.search).toMatchObject({ locale: "en", mode: "edit" });
    act(() => router.history.back());
    await waitFor(() => expect(modeOf()).toBe("browse"));
    cleanup();
    await open(host(), "?locale=en&mode=translate");
    await waitFor(() => expect(modeOf()).toBe("translate"));
    // The form beside the other language, on the stage.
    expect(screen.getByTestId("entry-editor").getAttribute("data-stage")).toBe("form");
    expect((await screen.findAllByTestId("translation-aside")).length).toBeGreaterThan(0);
  });

  it("keeps the mode while going between pages", async () => {
    const router = await open(host(), "?locale=en&mode=edit");
    const { iframe } = await frame();
    await act(() => router.navigate({ to: "/entries/$id", params: { id: OTHER }, search: { locale: "en" } }));
    await waitFor(() => expect(screen.getByRole("heading", { level: 1 }).textContent).toBe("Elsewhere"));
    expect(modeOf()).toBe("edit");
    expect(router.state.location.search).toMatchObject({ mode: "edit" });
    expect(screen.getByTestId("preview-frame")).toBe(iframe);
  });

  it("opens an entry made here in Edit, the first time only", async () => {
    noteCreated(ID);
    await open();
    await waitFor(() => expect(modeOf()).toBe("edit"));
    cleanup();
    await open();
    expect(modeOf()).toBe("browse");
  });

  it("gives a person who may only read no modes to choose between, and no lease or action", async () => {
    const fake = host({ operations: reader });
    await open(fake, "?locale=en&mode=edit");
    await frame();
    expect(modeOf()).toBe("browse");
    expect(screen.queryByTestId("editor-mode")).toBeNull();
    expect(screen.queryByTestId("editor-publish")).toBeNull();
    expect(fake.calls.some((c) => c.path.includes("/leases"))).toBe(false);
  });

  it("holds the entry's lease only while the person may write in it", async () => {
    const fake = host();
    await open(fake);
    await frame();
    const taken = () => fake.calls.filter((c) => url(c).pathname.endsWith("/leases")).length;
    await act(() => new Promise((r) => setTimeout(r, 50)));
    expect(taken()).toBe(0);
    press("edit");
    await waitFor(() => expect(taken()).toBeGreaterThan(0));
    press("browse");
    await waitFor(() => expect(fake.calls.some((c) => c.path.includes("/leases/release"))).toBe(true));
  });

  it("asks only an overlay that names `browse` to browse, and tells it when that ends", async () => {
    await open();
    const { say, sent } = await frame();
    say({ type: "aronia:ready", path: "/news/hello", features: ["stega", "patch", "edit"] });
    expect(sent("aronia:browse")).toEqual([]);
    // An older overlay still says which region was clicked: Browse opens nothing for it.
    say({ type: "aronia:focus", entry: ID, locale: "en", path: "heading" });
    expect(drawer().hidden).toBe(true);
    say({ type: "aronia:ready", path: "/news/hello", features: ["stega", "patch", "edit", "browse"] });
    expect(sent("aronia:browse").map((m) => m.on)).toEqual([true]);
    press("edit");
    await waitFor(() => expect(sent("aronia:browse").map((m) => m.on)).toEqual([true, false]));
    say({ type: "aronia:focus", entry: ID, locale: "en", path: "heading" });
    await waitFor(() => expect(document.activeElement).toBe(screen.getByRole("textbox", { name: /^Heading/ })));
    expect(drawer().hidden).toBe(false);
  });
});

describe("the page's frame", () => {
  it("is never made again: not by the mode, the drawer, its tab, the width, the language or the panel", async () => {
    await open();
    const { iframe } = await frame();
    const kept = async (what: () => unknown) => {
      await act(async () => void (await what()));
      await act(() => new Promise((r) => setTimeout(r, 0)));
      expect(screen.getByTestId("preview-frame")).toBe(iframe);
      expect(iframe.isConnected).toBe(true);
    };
    // A frame taken out of the page and put back loads again: it has to stay where it is, not only be the same element.
    const removed: Node[] = [];
    const watch = new MutationObserver((records) => removed.push(...records.flatMap((r) => [...r.removedNodes])));
    watch.observe(document.body, { childList: true, subtree: true });
    for (const mode of ["edit", "translate", "browse", "edit"] as const) await kept(() => press(mode));
    await kept(() => fireEvent.click(screen.getByTestId("editor-drawer-toggle")));
    for (const tab of ["problems", "details", "fields"]) await kept(() => fireEvent.click(screen.getByTestId(`editor-inspector-tab-${tab}`)));
    for (const width of [1000, 390, 1440]) await kept(() => size(width));
    await fromMenu("preview-view", "preview-device-phone");
    await kept(() => undefined);
    await kept(() => fireEvent.click(screen.getByTestId("panel-toggle")));
    fireEvent.click(screen.getByRole("button", { name: /^Language: English/ }));
    const menu = await screen.findByRole("menu");
    await kept(() => fireEvent.click(within(menu).getByRole("menuitem", { name: /Norwegian/ })));
    await waitFor(() => expect(screen.getByRole("heading", { level: 1 }).textContent).toBe("Hei"));
    await kept(() => undefined);
    watch.disconnect();
    expect(removed.some((node) => node.contains(iframe))).toBe(false);
  });

  it("says that the page takes long to open, with Try again and a way to the fields", async () => {
    vi.useFakeTimers({ shouldAdvanceTime: true });
    await open();
    await frame();
    expect(screen.getByTestId("preview-opening").textContent).toContain("Opening the preview");
    act(() => void vi.advanceTimersByTime(SLOW_PAGE_MS));
    expect(screen.getByTestId("preview-opening").dataset["slow"]).toBe("true");
    fireEvent.click(screen.getByTestId("preview-to-fields"));
    expect(drawer().hidden).toBe(false);
    fireEvent.click(screen.getByTestId("preview-retry"));
    await waitFor(() => expect(screen.getByTestId("preview-opening").dataset["slow"]).toBeUndefined());
    const { say } = await frame();
    say({ type: "aronia:ready", path: "/news/hello" });
    await waitFor(() => expect(screen.queryByTestId("preview-opening")).toBeNull());
  });

  it("gives the form the stage for a site without a preview address, with the same bar", async () => {
    await open(host(), "?locale=en", "");
    await waitFor(() => expect(screen.getByTestId("entry-editor").getAttribute("data-stage")).toBe("form"));
    expect(screen.getByTestId("editor-stage").contains(screen.getByRole("textbox", { name: /^Heading/ }))).toBe(true);
    expect(screen.getByTestId("editor-publish")).toBeTruthy();
    // The drawer has the rest: the form isn't in two places.
    await openDrawer("details");
    expect(within(drawer()).queryByRole("tab", { name: "Fields" })).toBeNull();
  });
});

describe("the drawer", () => {
  it("is closed at first, and open or closed is remembered for the person", async () => {
    await open();
    expect(drawer().hidden).toBe(true);
    // The form is there all along.
    expect(document.querySelector('form [data-path="heading"] input')).toBeTruthy();
    const button = screen.getByRole("button", { name: "All fields" });
    fireEvent.click(button);
    expect(drawer().hidden).toBe(false);
    expect(button.getAttribute("aria-expanded")).toBe("true");
    expect(readDrawer(USER)).toEqual({ open: true, tab: "fields" });
    cleanup();
    await open();
    await waitFor(() => expect(drawer().hidden).toBe(false));
    fireEvent.click(screen.getByTestId("editor-drawer-close"));
    expect(document.activeElement).toBe(screen.getByTestId("editor-drawer-toggle"));
    expect(readDrawer(USER).open).toBe(false);
  });

  it("opened by a link to a field isn't the person's choice", async () => {
    await open(host(), "?locale=en&field=summary");
    await waitFor(() => expect(document.activeElement).toBe(screen.getByRole("textbox", { name: /^Summary/ })));
    expect(drawer().hidden).toBe(false);
    expect(readDrawer(USER).open).toBe(false);
  });

  it("reads what it kept with care", () => {
    localStorage.setItem(`aronia:drawer:${USER}`, "{");
    expect(readDrawer(USER)).toEqual({ open: false, tab: "fields" });
    localStorage.setItem(`aronia:drawer:${USER}`, '{"open":"yes","tab":"other"}');
    expect(readDrawer(USER)).toEqual({ open: false, tab: "fields" });
    writeDrawer(USER, { open: true, tab: "history" });
    expect(readDrawer(USER)).toEqual({ open: true, tab: "history" });
    expect(readDrawer(null).open).toBe(false);
  });

  it("takes the form, what is typed in it and its focus along between the drawer and the stage", async () => {
    keepDrawer();
    await open(host(), "?locale=en&mode=edit");
    await frame();
    const source = screen.getByRole<HTMLInputElement>("textbox", { name: /^Source/ });
    source.focus();
    fireEvent.change(source, { target: { value: "Half a sentence" } });
    source.setSelectionRange(4, 4);
    act(() => press("translate"));
    await waitFor(() => expect(screen.getByTestId("editor-stage").contains(source)).toBe(true));
    expect(source.value).toBe("Half a sentence");
    expect(document.activeElement).toBe(source);
    expect(source.selectionStart).toBe(4);
  });
});

describe("the bar", () => {
  it("lays itself out by its width in the text's size", () => {
    expect([1440, 1408, 1407, 1120, 1119, 830, 820, 390, 288, 287].map((px) => barSize(px / 16))).toEqual(["wide", "wide", "medium", "medium", "rows", "rows", "phone", "phone", "phone", "tight"]);
  });

  it("offers Publish for changes, says there is nothing to publish without, and goes to what stops it", async () => {
    await open();
    expect(screen.getByTestId("editor-publish").textContent).toContain("Publish");
    cleanup();
    await open(host({ status: "published" }));
    expect((await screen.findByTestId("editor-nothing")).textContent).toContain("Nothing to publish");
    expect(screen.queryByTestId("editor-publish")).toBeNull();
    cleanup();
    const publish = () => ({ status: 422, body: { type: "about:blank", title: "The entry can't be published", status: 422, code: "validation", reason: "fieldInvalid", errors: [{ pointer: "/fields/summary", code: "fieldInvalid", message: "'summary' is required to publish", entry: ID }] } as Json });
    await open(host({ publish }));
    await fromMenu("editor-more", "editor-menu-check");
    const fix = await screen.findByRole("button", { name: "1 thing to fix" });
    const problems = await screen.findByTestId("problems-panel");
    fireEvent.click(await within(problems).findByRole("button", { name: "Go to field" }));
    expect(document.activeElement).toBe(screen.getByRole("textbox", { name: /^Summary/ }));
    fireEvent.click(screen.getByTestId("editor-drawer-close"));
    fireEvent.click(fix);
    await waitFor(() => expect(document.activeElement).toBe(screen.getByRole("tab", { name: /Problems/ })));
  });

  it("shows a ring around the page when Tab brings the focus into it, not when a click does", async () => {
    await open();
    const { iframe } = await frame();
    const ring = () => screen.getByTestId("preview-viewport").getAttribute("data-focus-ring");
    // The focus goes to something in the page: this window is told only that it lost it.
    const into = () => {
      iframe.tabIndex = 0;
      act(() => iframe.focus());
      fireEvent.blur(window);
    };
    fireEvent.keyDown(document.body, { key: "Tab" });
    into();
    await waitFor(() => expect(ring()).toBe("true"));
    fireEvent.focus(window);
    expect(ring()).toBeNull();
    fireEvent.keyDown(document.body, { key: "Tab" });
    fireEvent.pointerDown(document.body);
    into();
    await act(() => new Promise((done) => setTimeout(done, 20)));
    expect(ring()).toBeNull();
  });

  it("goes from the panel to the page, the bar and the drawer with F6, past the page while a drawer covers it", async () => {
    keepDrawer();
    await open();
    await frame();
    const part = () => ["panel", "bar", "editor-drawer"].find((id) => screen.queryByTestId(id)?.contains(document.activeElement)) ?? (screen.getByRole("main").contains(document.activeElement) ? "page" : "none");
    const f6 = (shiftKey = false) => {
      fireEvent.keyDown(document.activeElement ?? document.body, { key: "F6", shiftKey });
      return part();
    };
    act(() => (document.activeElement as HTMLElement | null)?.blur());
    expect([f6(), f6(), f6(), f6(), f6()]).toEqual(["panel", "page", "bar", "editor-drawer", "panel"]);
    expect([f6(true), f6(true), f6(true)]).toEqual(["editor-drawer", "bar", "page"]);
    fireEvent.click(screen.getByTestId("editor-drawer-close"));
    expect([f6(), f6(), f6()]).toEqual(["panel", "page", "bar"]);
    cleanup();
    size(390);
    await open();
    fireEvent.click(screen.getByTestId("editor-drawer-toggle"));
    await waitFor(() => expect(part()).toBe("editor-drawer"));
    // The panel is closed there: the bar and the drawer are what is left.
    expect([f6(), f6(), f6(true)]).toEqual(["bar", "editor-drawer", "bar"]);
  });
});
