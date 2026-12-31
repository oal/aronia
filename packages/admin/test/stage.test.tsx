// The entry on the stage (docs/spec/13-admin.md#layout): Browse, Edit and Translate, in the address and kept between
// entries; the drawer, remembered beside the page and closed at first over it; the page's frame and the form's element,
// which nothing here makes again; the bar's main action; F6 through the frame's parts; and a page that doesn't open.
import { PREVIEW_PROTOCOL_VERSION } from "@aronia-cms/preview/protocol";
import { act, cleanup, fireEvent, screen, waitFor, within } from "@testing-library/react";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { barSize } from "../src/components/Bar.js";
import { noteCreated } from "../src/editor/created.js";
import { SLOW_PAGE_MS } from "../src/editor/preview/PreviewPane.js";
import { readDrawer, writeDrawer } from "../src/model/drawer.js";
import { accessOf, axeViolations, fakeHost, fromMenu, invalidEntry, keepDrawer, openDrawer, renderAt, type Call, type Json } from "./harness.js";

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
  problem?: { [key: string]: Json };
  /** Who holds each entry's lease, as reads show it. */
  leases?: () => Json[];
  /** Answers `drafts.lease`; default: held by the person. */
  lease?: (call: Call) => { status: number; body: Json } | Promise<{ status: number; body: Json }>;
  /** Holds back the other entry's read. */
  other?: Promise<void>;
  /** The status of the entry's Norwegian variant, or false where it can't be read. */
  nb?: string | false;
}

const kari: Json = { locale: "en", layer: null, actor: { kind: "user", id: "kari@example.com", client: null }, name: "Kari Nordmann", since: "2026-11-29T09:00:00Z", expiresAt: "2099-11-29T09:02:00Z" };
const leased = (held: boolean): { status: number; body: Json } => ({ status: 200, body: { entry: ID, locale: "en", changeset: null, held, lease: held ? null : kari, takenOver: false, renewAfter: 30 } });

function host({ operations: may = operations, status = "changed", problem, leases = () => [], lease = () => leased(true), other, nb = status }: Options = {}) {
  let written: { [key: string]: Json } = {};
  let revision = 2;
  const entry = (id: string, locale: string): Json => ({
    id,
    type: "article",
    locale,
    sys: { site: "main", version: null, revision, status: locale === "nb" && nb !== false ? nb : status, title: id === ID ? "Hello" : "Elsewhere", url: id === ID ? "/news/hello" : "/news/elsewhere", locales: ["en", "nb"], createdAt: "2026-11-01T08:00:00Z", updatedAt: "2026-11-29T09:00:00Z", publishedAt: "2026-11-02T08:00:00Z", firstPublishedAt: "2026-11-02T08:00:00Z", parent: null, leases: leases() },
    fields: { slug: "hello", heading: id === ID ? (locale === "nb" ? "Hei" : "Hello") : "Elsewhere", summary: null, source: null, ...(id === ID ? written : {}) },
  });
  return fakeHost(async (call) => {
    const path = url(call).pathname;
    const locale = url(call).searchParams.get("locale") ?? "en";
    if (path === `${BASE}/access`) return { status: 200, body: accessOf({ operations: may }) };
    if (path === `${BASE}/schema`) return { status: 200, body: { hash: "h", applied: true, appliedHash: "h", manifest } };
    if (path === `${BASE}/entries/${ID}/validate` && problem) return invalidEntry(ID, problem);
    if (path === `${BASE}/entries/${ID}` && call.method === "PATCH") {
      written = { ...written, ...((call.body as { set?: { [key: string]: Json } }).set ?? {}) };
      revision++;
      return { status: 200, body: { entry: entry(ID, "en"), warnings: [] } };
    }
    if (path === `${BASE}/entries/${OTHER}`) await other;
    if (path === `${BASE}/entries/${ID}` && call.method === "GET" && locale === "nb" && nb === false) return { status: 500, body: { type: "about:blank", title: "Broken", status: 500, code: "internal" } };
    for (const id of [ID, OTHER]) if (path === `${BASE}/entries/${id}` && call.method === "GET") return { status: 200, body: entry(id, locale) };
    if (path === "/api/query/v1/sites/main/resolve") {
      const at = url(call).searchParams.get("path");
      if (at === "/search") return { status: 404, body: { type: "about:blank", title: "Nothing there", status: 404, code: "notFound" } };
      const found = at === "/news/elsewhere" ? OTHER : ID;
      return { status: 200, body: { kind: "entry", entry: { id: found, type: "article", locale: "en", sys: {}, fields: {} }, route: { site: "main", locale: "en", path: at }, breadcrumbs: [], meta: { cacheTags: [] } } };
    }
    if (path.endsWith("/leases")) return lease(call);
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
      window.dispatchEvent(new MessageEvent("message", { data: { version: PREVIEW_PROTOCOL_VERSION, ...data }, origin: ORIGIN, source: site as unknown as Window }));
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

  it("claims a field only once the person writes in it, and gives it up in Browse", async () => {
    const fake = host();
    await open(fake);
    await frame();
    const sent = (end: string) => fake.calls.filter((c) => url(c).pathname.endsWith(end)).map((c) => (c.body as { field?: string }).field);
    press("edit");
    await act(() => new Promise((r) => setTimeout(r, 50)));
    expect(sent("/leases")).toEqual([]);
    write("New");
    await waitFor(() => expect(sent("/leases")).toEqual(["heading"]));
    press("browse");
    await waitFor(() => expect(sent("/leases/release")).toEqual(["heading"]));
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

describe("text double-clicked in Browse", () => {
  const caret = { text: "Hello", nth: 0, at: 2, from: 0, to: 5 };
  const offer = (over: object = {}) => ({ type: "aronia:offer", offer: { entry: ID, locale: "en", path: "heading", rect: { x: 10, y: 200, width: 300, height: 40 }, word: { x: 10, y: 200, width: 50, height: 40 }, caret, ...over } });
  const features = ["stega", "patch", "edit", "open", "browse", "offer"];
  const browsing = async (fake = host()) => {
    await open(fake);
    const site = await frame();
    site.say({ type: "aronia:ready", path: "/news/hello", features });
    return site;
  };

  it("asks only an overlay that can say it, and offers Edit this, which opens the field there in Edit", async () => {
    const { say, sent } = await browsing();
    expect(sent("aronia:browse")).toEqual([{ type: "aronia:browse", version: PREVIEW_PROTOCOL_VERSION, on: true, offer: true }]);
    say({ type: "aronia:ready", path: "/news/hello", features: ["browse"] });
    expect(sent("aronia:browse").at(-1)).toEqual({ type: "aronia:browse", version: PREVIEW_PROTOCOL_VERSION, on: true });
    say({ type: "aronia:ready", path: "/news/hello", features });
    say(offer());
    const button = await screen.findByRole("button", { name: "Edit this" });
    expect(modeOf()).toBe("browse");
    expect(await axeViolations()).toEqual([]);
    fireEvent.click(button);
    await waitFor(() => expect(modeOf()).toBe("edit"));
    const field = await within(await screen.findByTestId("field-surface")).findByRole<HTMLInputElement>("textbox", { name: /^Heading/ });
    await waitFor(() => expect(document.activeElement).toBe(field));
    await waitFor(() => expect([field.selectionStart, field.selectionEnd]).toEqual([2, 2]));
    expect(screen.queryByTestId("edit-here")).toBeNull();
  });

  it("goes when the page says so, at a press elsewhere, at Escape and with the mode", async () => {
    const { say } = await browsing();
    for (const end of [() => say({ type: "aronia:offer", offer: null }), () => fireEvent.pointerDown(document.body), () => fireEvent.keyDown(document.body, { key: "Escape" }), () => press("edit")]) {
      say(offer());
      await screen.findByTestId("edit-here");
      end();
      await waitFor(() => expect(screen.queryByTestId("edit-here")).toBeNull());
    }
    say(offer());
    expect(screen.queryByTestId("edit-here")).toBeNull();
  });

  it("offers nothing where the person may not write, nor for a field the form hasn't got", async () => {
    const { say } = await browsing();
    say(offer({ path: "secret" }));
    expect(screen.queryByTestId("edit-here")).toBeNull();
    cleanup();
    const other = await browsing(host({ operations: reader }));
    other.say(offer());
    await act(() => new Promise((r) => setTimeout(r, 50)));
    expect(screen.queryByTestId("edit-here")).toBeNull();
  });

  it("names another entry, and goes to its field there", async () => {
    const { say } = await browsing();
    say(offer({ entry: OTHER, caret: { text: "Elsewhere", nth: 0, at: 4, from: 0, to: 9 } }));
    fireEvent.click(await screen.findByRole("button", { name: "Edit Elsewhere" }));
    await waitFor(() => expect(modeOf()).toBe("edit"));
    const field = await within(await screen.findByTestId("field-surface")).findByRole<HTMLInputElement>("textbox", { name: /^Heading/ });
    await waitFor(() => expect([field.value, field.selectionStart]).toEqual(["Elsewhere", 4]));
  });
});

describe("the menu", () => {
  it("has the history, for those who may read it", async () => {
    await open(host({ operations: [...operations, "entries.versions", "entries.events"] }));
    fireEvent.click(screen.getByTestId("editor-more"));
    fireEvent.click(await screen.findByTestId("editor-menu-history"));
    await waitFor(() => expect(drawer().hidden).toBe(false));
    expect(within(drawer()).getByRole("tab", { name: "History" }).getAttribute("aria-selected")).toBe("true");
    cleanup();
    await open();
    fireEvent.click(screen.getByTestId("editor-more"));
    await screen.findByTestId("editor-menu-check");
    expect(screen.queryByTestId("editor-menu-history")).toBeNull();
  });
});

/** Types in the heading, in the form beside the page. */
function write(value: string) {
  const heading = screen.getByRole("textbox", { name: /^Heading/, hidden: true });
  act(() => heading.focus());
  fireEvent.change(heading, { target: { value } });
}

describe("leases in Browse", () => {
  const all = [...operations, "drafts.discard", "drafts.checkpoint", "entries.versions", "entries.addLocale"];
  const taken = (fake: ReturnType<typeof host>) => fake.calls.filter((c) => url(c).pathname.endsWith("/leases"));
  const released = (fake: ReturnType<typeof host>) => fake.calls.filter((c) => url(c).pathname.endsWith("/leases/release"));
  const settle = (ms = 50) => act(() => new Promise((r) => setTimeout(r, ms)));

  it("someone else's lease: says who, and offers nothing that writes the draft, without asking for a lease", async () => {
    let held = true;
    const fake = host({ operations: all, leases: () => (held ? [kari] : []) });
    await open(fake);
    await frame();
    expect((await screen.findByTestId("lease-other")).textContent).toContain("Kari Nordmann is editing this");
    fireEvent.click(screen.getByTestId("editor-more"));
    const menu = await screen.findByRole("menu");
    expect(within(menu).getByTestId("editor-menu-checkpoint").getAttribute("aria-disabled")).toBe("true");
    expect(within(menu).queryByTestId("editor-menu-discard")).toBeNull();
    fireEvent.keyDown(menu, { key: "Escape" });
    await openDrawer("fields");
    expect(screen.getByRole<HTMLInputElement>("textbox", { name: /^Heading/ }).readOnly).toBe(true);
    expect(taken(fake)).toEqual([]);
    // Taking over is asked for, and holds it from then on, in Browse too.
    held = false;
    fireEvent.click(screen.getByRole("button", { name: "Take over" }));
    await waitFor(() => expect(screen.queryByTestId("lease-other")).toBeNull());
    expect(modeOf()).toBe("browse");
    expect(taken(fake).map((c) => (c.body as { takeOver?: boolean }).takeOver)).toEqual([true]);
    await waitFor(() => expect(screen.getByRole<HTMLInputElement>("textbox", { name: /^Heading/ }).readOnly).toBe(false), { timeout: 9000 });
  });

  it("keeps what Edit was told about the holder until the entry is read again", async () => {
    let now: Json[] = [];
    const fake = host({ operations: all, leases: () => now, lease: () => leased(false) });
    await open(fake, "?locale=en&mode=edit");
    write("New");
    await screen.findByTestId("lease-other");
    now = [kari];
    press("browse");
    await waitFor(() => expect(modeOf()).toBe("browse"));
    expect(screen.queryByTestId("lease-other")).not.toBeNull();
    await settle();
    expect(screen.queryByTestId("lease-other")).not.toBeNull();
  });

  it("releases a lease answered after the person left Edit, and shows nothing of a late answer", async () => {
    let answer: (a: { status: number; body: Json }) => void = () => undefined;
    const fake = host({ lease: () => new Promise((resolve) => (answer = resolve)) });
    await open(fake);
    await frame();
    press("edit");
    write("New");
    await waitFor(() => expect(taken(fake).length).toBe(1));
    press("browse");
    await waitFor(() => expect(modeOf()).toBe("browse"));
    expect(released(fake)).toEqual([]);
    await act(async () => answer(leased(true)));
    await waitFor(() => expect(released(fake).length).toBe(1));
    press("edit");
    write("Newer");
    await waitFor(() => expect(taken(fake).length).toBe(2));
    press("browse");
    await waitFor(() => expect(modeOf()).toBe("browse"));
    await act(async () => answer(leased(false)));
    await settle();
    expect(screen.queryByTestId("lease-other")).toBeNull();
    expect(released(fake).length).toBe(1);
  });

  it("releases it after leaving the entry or closing the page while the call is under way, and not when Edit is on again", async () => {
    const answers: ((a: { status: number; body: Json }) => void)[] = [];
    const fake = host({ lease: () => new Promise((resolve) => void answers.push(resolve)) });
    const router = await open(fake, "?locale=en&mode=edit");
    write("New");
    await waitFor(() => expect(answers.length).toBe(1));
    // Browse and Edit again before the answer: the form still wants it.
    press("browse");
    await waitFor(() => expect(modeOf()).toBe("browse"));
    press("edit");
    write("Newer");
    await waitFor(() => expect(answers.length).toBe(2));
    await act(async () => answers[0]!(leased(true)));
    await settle();
    expect(released(fake)).toEqual([]);
    // The page closing: asked for at once, since no answer comes to it.
    const closing = vi.spyOn(globalThis, "fetch").mockResolvedValue(new Response(null, { status: 204 }));
    act(() => void window.dispatchEvent(new Event("pagehide")));
    expect(closing.mock.calls.map(([to, init]) => [to, init?.keepalive])).toEqual([[`${BASE}/entries/${ID}/leases/release`, true]]);
    closing.mockRestore();
    expect(released(fake)).toEqual([]);
    await act(() => router.navigate({ to: "/content" }));
    await act(async () => answers[1]!(leased(true)));
    await waitFor(() => expect(released(fake).length).toBe(1));
  });

  it("claims a field in the drawer when it changes, not because the drawer is open or the field has the focus", async () => {
    keepDrawer();
    const fake = host();
    const router = await open(fake);
    await frame();
    await waitFor(() => expect(drawer().hidden).toBe(false));
    await settle();
    await act(() => router.navigate({ to: "/entries/$id", params: { id: OTHER }, search: { locale: "en" } }));
    await waitFor(() => expect(screen.getByRole("heading", { level: 1 }).textContent).toBe("Elsewhere"));
    await settle();
    expect(taken(fake)).toEqual([]);
    act(() => screen.getByRole("textbox", { name: /^Heading/ }).focus());
    await settle();
    expect(taken(fake)).toEqual([]);
    write("First");
    await waitFor(() => expect(taken(fake).map((c) => url(c).pathname)).toEqual([`${BASE}/entries/${OTHER}/leases`]));
    fireEvent.click(screen.getByTestId("editor-drawer-close"));
    await waitFor(() => expect(released(fake).length).toBe(1));
    // Open again: looking at the fields is still only looking, until one changes.
    fireEvent.click(screen.getByTestId("editor-drawer-toggle"));
    await settle();
    expect(taken(fake).length).toBe(1);
    fireEvent.change(screen.getByRole("textbox", { name: /^Heading/ }), { target: { value: "New" } });
    await waitFor(() => expect(taken(fake).length).toBe(2));
  });
});

describe("an address without an entry", () => {
  it("is what the bar says in Browse, with nothing for the entry before it but the way back", async () => {
    keepDrawer();
    await open();
    const { iframe, say } = await frame();
    say({ type: "aronia:ready", path: "/news/hello", features: ["browse"] });
    const bar = screen.getByTestId("bar");
    expect(within(bar).getByTestId("breadcrumbs").textContent).toContain("Hello");
    say({ type: "aronia:ready", path: "/search", features: ["browse"] });
    await waitFor(() => expect(within(bar).getByTestId("breadcrumbs").textContent).toContain("/search"));
    expect(bar.textContent).toContain("Not an entry");
    expect(bar.textContent).not.toContain("Saved");
    for (const id of ["editor-publish", "editor-more", "editor-drawer-toggle", "editor-mode", "locale-switcher", "save-state"]) expect(screen.queryByTestId(id), id).toBeNull();
    expect(drawer().hidden).toBe(true);
    expect(screen.getByRole("heading", { level: 1 }).textContent).toBe("/search");
    expect(await axeViolations()).toEqual([]);
    // Walked back in the page itself.
    say({ type: "aronia:ready", path: "/news/hello", features: ["browse"] });
    await screen.findByTestId("editor-publish");
    expect(screen.getByTestId("preview-frame")).toBe(iframe);
    expect(drawer().hidden).toBe(false);
    // Or with the bar's way back, which opens the entry's page again.
    say({ type: "aronia:ready", path: "/search", features: ["browse"] });
    fireEvent.click(await screen.findByRole("button", { name: "Back to Hello" }));
    await screen.findByTestId("editor-publish");
    expect(new URL((screen.getByTestId<HTMLIFrameElement>("preview-frame")).src).searchParams.get("path")).toBe("/news/hello");
  });

  it("doesn't outlast going to an entry in the admin", async () => {
    const router = await open();
    const { say } = await frame();
    say({ type: "aronia:ready", path: "/news/hello", features: ["browse"] });
    say({ type: "aronia:ready", path: "/search", features: ["browse"] });
    await waitFor(() => expect(screen.queryByTestId("editor-publish")).toBeNull());
    await act(() => router.navigate({ to: "/entries/$id", params: { id: OTHER }, search: { locale: "en" } }));
    await screen.findByTestId("editor-publish");
    expect(screen.getByRole("heading", { level: 1 }).textContent).toBe("Elsewhere");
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

/** There is no layout here: the bar is as wide as it is told. */
function barWidth(px: number) {
  vi.spyOn(HTMLElement.prototype, "clientWidth", "get").mockImplementation(function (this: HTMLElement) {
    return this.classList.contains("bar") ? px : 0;
  });
}

describe("on a phone", () => {
  beforeEach(() => {
    size(390);
    barWidth(390);
  });
  afterEach(() => vi.restoreAllMocks());

  async function openOnPhone() {
    const { router } = renderAt(`/admin/entries/${ID}?locale=en`, host(), { previewUrl: PREVIEW });
    await screen.findByTestId("entry-editor");
    await screen.findByTestId("editor-publish");
    return router;
  }

  it("has one button for the modes, and the rest in the menu, each list with a way back", async () => {
    await openOnPhone();
    expect(screen.queryByTestId("editor-drawer-toggle")).toBeNull();
    expect(screen.queryByTestId("locale-switcher")).toBeNull();
    const edit = screen.getByTestId("editor-mode-edit");
    expect(edit.getAttribute("aria-pressed")).toBe("false");
    fireEvent.click(edit);
    await waitFor(() => expect(modeOf()).toBe("edit"));
    expect(edit.getAttribute("aria-pressed")).toBe("true");
    fireEvent.click(edit);
    await waitFor(() => expect(modeOf()).toBe("browse"));

    await fromMenu("editor-more", "locale-switcher");
    expect(await screen.findByTestId("bar-menu-back")).toBeTruthy();
    expect(screen.getByRole("menuitem", { name: /Norwegian/ })).toBeTruthy();
    await act(async () => fireEvent.click(screen.getByTestId("bar-menu-back")));
    expect(screen.getByTestId("editor-menu-mode-translate")).toBeTruthy();
    await act(async () => fireEvent.click(screen.getByTestId("editor-menu-mode-translate")));
    await waitFor(() => expect(modeOf()).toBe("translate"));
    expect(screen.getByTestId("editor-mode-translate").textContent).toBe("Translate");
    expect(await axeViolations()).toEqual([]);
  });

  it("opens All fields from the menu, keeps it and what is typed past the breakpoint, and gives the focus to the menu's button", async () => {
    await openOnPhone();
    await fromMenu("editor-more", "editor-drawer-toggle");
    await waitFor(() => expect(drawer().hidden).toBe(false));
    const heading = document.querySelector<HTMLInputElement>('form [data-path="heading"] input')!;
    act(() => heading.focus());
    fireEvent.change(heading, { target: { value: "Half typed" } });
    size(1440);
    size(390);
    expect(document.querySelector('form [data-path="heading"] input')).toBe(heading);
    expect(heading.value).toBe("Half typed");
    expect(document.activeElement).toBe(heading);
    expect(drawer().hidden).toBe(false);
    // Open, it is closed by its own button alone.
    fireEvent.click(screen.getByTestId("editor-more"));
    expect(within(await screen.findByRole("menu")).queryByTestId("editor-drawer-toggle")).toBeNull();
    fireEvent.keyDown(screen.getByRole("menu"), { key: "Escape" });
    fireEvent.click(screen.getByTestId("editor-drawer-close"));
    await waitFor(() => expect(document.activeElement).toBe(screen.getByTestId("editor-more")));
  });

  it("tells the frame how much the on-screen keyboard covers", async () => {
    const real = window.visualViewport;
    const view = Object.assign(new EventTarget(), { height: 900, width: 390, offsetTop: 0, offsetLeft: 0, scale: 1 });
    Object.defineProperty(window, "visualViewport", { configurable: true, value: view });
    try {
      await openOnPhone();
      const root = document.documentElement;
      expect(root.dataset["keyboard"]).toBeUndefined();
      act(() => {
        view.height = 580;
        view.dispatchEvent(new Event("resize"));
      });
      expect(root.style.getPropertyValue("--keyboard")).toBe("320px");
      expect(root.dataset["keyboard"]).toBe("");
      // iOS moves the view down to the input: less is covered under it, or nothing, and the keyboard is still up.
      for (const [top, under] of [[240, "80px"], [320, "0px"]] as const) {
        act(() => {
          view.offsetTop = top;
          view.dispatchEvent(new Event("scroll"));
        });
        expect(root.dataset["keyboard"]).toBe("");
        expect(root.style.getPropertyValue("--keyboard")).toBe(under);
        expect(root.style.getPropertyValue("--visible-top")).toBe(`${top}px`);
      }
      // Pinched in, the view is lower than the window with no keyboard.
      act(() => Object.assign(view, { height: 450, width: 195, scale: 2, offsetTop: 100 }).dispatchEvent(new Event("resize")));
      expect(root.dataset["keyboard"]).toBeUndefined();
      Object.assign(view, { width: 390, scale: 1, offsetTop: 0 });
      // A browser's own bar coming and going isn't a keyboard.
      act(() => {
        view.height = 840;
        view.dispatchEvent(new Event("resize"));
      });
      expect(root.dataset["keyboard"]).toBeUndefined();
      expect(root.style.getPropertyValue("--keyboard")).toBe("");
    } finally {
      Object.defineProperty(window, "visualViewport", { configurable: true, value: real });
    }
  });
});

describe("the bar", () => {
  it("lays itself out by its width in the text's size", () => {
    expect([1440, 1408, 1407, 1120, 1119, 830, 820, 608, 607, 390, 368, 367, 320, 288, 287].map((px) => barSize(px / 16))).toEqual(["wide", "wide", "medium", "medium", "rows", "rows", "small", "small", "phone", "phone", "phone", "narrow", "narrow", "narrow", "tight"]);
    expect(barSize(932 / 16, true), "a phone on its side has one row").toBe("small");
    // A long word for the main action takes the second row earlier.
    expect([412, 400, 390, 375, 368, 360, 320].map((px) => barSize(px / 16, false, 25))).toEqual(["phone", "phone", "narrow", "narrow", "narrow", "narrow", "narrow"]);
  });

  it.each([
    [undefined, null],
    ["nb-NO", "24"],
  ])("asks for the second row earlier when the main action's word is long (%s)", async (language, below) => {
    renderAt(`/admin/entries/${ID}?locale=en`, host(), { previewUrl: PREVIEW, ...(language ? { browserLanguages: [language] } : {}) });
    expect((await screen.findByTestId("editor-publish")).querySelector(".bar-short")!.getAttribute("data-bar-row")).toBe(below);
  });

  it("offers Publish for changes, says there is nothing to publish without, and goes to what stops it", async () => {
    await open();
    expect(screen.getByTestId("editor-publish").textContent).toContain("Publish");
    cleanup();
    await open(host({ status: "published" }));
    expect((await screen.findByTestId("editor-nothing")).textContent).toContain("Nothing to publish");
    expect(screen.queryByTestId("editor-publish")).toBeNull();
    cleanup();
    const problem = { type: "about:blank", title: "The entry can't be published", status: 422, code: "validation", reason: "fieldInvalid", errors: [{ pointer: "/fields/summary", code: "fieldInvalid", message: "'summary' is required to publish", entry: ID }] };
    await open(host({ problem }));
    await fromMenu("editor-more", "editor-menu-check");
    const fix = await screen.findByRole("button", { name: "1 to fix" });
    const problems = await screen.findByTestId("problems-panel");
    fireEvent.click(await within(problems).findByRole("button", { name: "Go to field" }));
    expect(document.activeElement).toBe(screen.getByRole("textbox", { name: /^Summary/ }));
    fireEvent.click(screen.getByTestId("editor-drawer-close"));
    fireEvent.click(fix);
    await waitFor(() => expect(document.activeElement).toBe(screen.getByRole("tab", { name: /Problems/ })));
  });

  it("does nothing for the entry before while the next one is read", async () => {
    let answer: () => void = () => undefined;
    const router = await open(host({ other: new Promise((resolve) => (answer = resolve)) }));
    const publish = () => screen.getByTestId<HTMLButtonElement>("editor-publish");
    expect(publish().disabled).toBe(false);
    void act(() => void router.navigate({ to: "/entries/$id", params: { id: OTHER }, search: { locale: "en" } }));
    await waitFor(() => expect(screen.getByTestId("editor-stage").getAttribute("aria-busy")).toBe("true"));
    expect(publish().disabled).toBe(true);
    expect(screen.getByTestId<HTMLButtonElement>("editor-more").disabled).toBe(true);
    await act(async () => answer());
    await waitFor(() => expect(publish().disabled).toBe(false));
  });

  it("doesn't say there is nothing to publish when a language can't be read", async () => {
    await open(host({ status: "published", nb: false }));
    await act(() => new Promise((r) => setTimeout(r, 50)));
    expect(screen.queryByTestId("editor-nothing")).toBeNull();
    expect(screen.getByTestId("editor-publish")).toBeTruthy();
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
