// Pages on the stage, on the fake host: `/admin/preview` with a site, layer, path and locale (docs/spec/13-admin.md#preview)
// opens the page's entry on the stage in the same language and layer, and shows an address that has no entry on a stage of
// its own; an address without an entry reached from an open entry; edits on the page that can't be saved, or not yet
// (leaving asks, the page is taken back, the text is drawn again, the save is tried again); who else has the entry; and
// pointing (`aronia:point`) on the channel and the frame. The pages hold no rule.
import { PREVIEW_PROTOCOL_VERSION } from "@aronia-cms/preview/protocol";
import { RouterProvider } from "@tanstack/react-router";
import { act, cleanup, fireEvent, render, screen, waitFor, within } from "@testing-library/react";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { useMemo, useState } from "react";
import { accessOf, axeViolations, fakeHost, servicesFor, type Answer, type Call, type Json } from "./harness.js";
import { FakeAdmin, testQueryClient } from "../testing/fakeHost.js";
import { memoryRouter } from "../src/router.js";
import { PreviewChannel, readPreviewMessage, type FocusRequest } from "../src/editor/preview/link.js";
import { usePreviewFrame } from "../src/editor/preview/frame.js";
import { readWorkingIn, writeWorkingIn } from "../src/model/workingIn.js";
import { REFRESH_MS } from "../src/editor/session.js";
import { readPreviewSearch } from "../src/editor/preview/address.js";

const BASE = "/api/authoring/v1";
const ID = "0195f3b0-1a2b-7c3d-8e4f-5a6b7c8d9e77";
const ARTICLE2 = "0195f3b0-1a2b-7c3d-8e4f-5a6b7c8d9e55";
const AUTHOR = "0195f3b0-1a2b-7c3d-8e4f-5a6b7c8d9e99";
const CS = "0195f3b0-1a2b-7c3d-8e4f-5a6b7c8d9c01";
const PREVIEW = "https://www.example.com/__aronia/preview?path=/#token={token}";
const SITE_ORIGIN = "https://www.example.com";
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
      route: { pattern: "/news/{slug}" },
      fields: [
        { key: "slug", kind: "slug", builtIn: true, required: true, localized: true, nullable: false },
        { key: "heading", kind: "text", label: "Heading", required: true, localized: true },
        { key: "summary", kind: "text", label: "Summary", localized: true, nullable: true },
      ],
    },
    { key: "author", kind: "entry", name: "Author", label: "Author", titleField: "name", fields: [{ key: "name", kind: "text", label: "Name", required: true }] },
  ],
  objects: [],
  enums: [],
  labels: {},
};

const operations = ["access.mine", "changesets.get", "changesets.list", "entries.find", "entries.get", "entries.update", "entries.whereUsed", "drafts.lease", "preview.createToken", "schema.get", "sites.list", "sites.tree"];

function article(id: string, heading: string, path: string, leases: Json[] = []): Json {
  return {
    id,
    type: "article",
    locale: "en",
    sys: {
      site: "main",
      version: null,
      revision: 2,
      status: "published",
      title: heading,
      url: path,
      locales: ["en"],
      createdAt: "2026-11-01T08:00:00Z",
      updatedAt: "2026-11-29T09:00:00Z",
      publishedAt: "2026-11-02T08:00:00Z",
      firstPublishedAt: "2026-11-02T08:00:00Z",
      parent: null,
      leases,
    },
    fields: { slug: path.split("/").at(-1)!, heading, summary: null },
  };
}

function author(): Json {
  return {
    id: AUTHOR,
    type: "author",
    locale: null,
    sys: { site: null, version: null, revision: 1, status: "published", title: "Ingrid", url: null, createdAt: "2026-11-01T08:00:00Z", updatedAt: "2026-11-29T09:00:00Z", publishedAt: null, firstPublishedAt: null, parent: null, leases: [] },
    fields: { name: "Ingrid" },
  };
}

/** The two articles' drafts as the CMS has them; a test changes them as another person would (`theirs`). */
class Cms {
  private readonly drafts = new Map([[ID, { path: "/news/hello", headings: ["", "", "Hello"], leases: [] as Json[] }], [ARTICLE2, { path: "/news/elsewhere", headings: ["", "", "Elsewhere"], leases: [] as Json[] }]]);
  /** Answers a write instead of saving it (a refusal, no connection, a wait first). */
  onWrite: ((id: string, heading: string | undefined) => Answer | undefined | Promise<Answer | undefined>) | null = null;
  /** The answer to a request for a lease, instead of the person's own. */
  lease: Json | null = null;
  /** The changeset's state, and whether the entries can be read, as another person leaves them. */
  state: () => string = () => "open";
  readable: () => boolean = () => true;
  /** Waited for before an entry is answered: a slow read. */
  reading: (id: string) => Promise<void> | undefined = () => undefined;

  constructor(leases: Json[] = []) {
    this.drafts.get(ID)!.leases = leases;
  }

  heading(id: string): string {
    return this.drafts.get(id)!.headings.at(-1)!;
  }

  theirs(id: string, heading: string): void {
    this.drafts.get(id)!.headings.push(heading);
  }

  setLeases(id: string, leases: Json[]): void {
    this.drafts.get(id)!.leases = leases;
  }

  read(id: string): Json {
    const draft = this.drafts.get(id)!;
    const page = article(id, this.heading(id), draft.path, draft.leases) as { [key: string]: Json };
    return { ...page, sys: { ...(page["sys"] as { [key: string]: Json }), revision: draft.headings.length - 1 } };
  }

  async write(id: string, body: { set?: { heading?: string }; baseRevision: number }): Promise<Answer> {
    const heading = body.set?.heading;
    const answer = await this.onWrite?.(id, heading);
    if (answer) return answer;
    const { headings } = this.drafts.get(id)!;
    if (heading !== undefined && headings[body.baseRevision] !== headings.at(-1)) return refusal(409, "conflict", "fieldConflict", "Changed meanwhile.");
    headings.push(heading ?? headings.at(-1)!);
    return { status: 200, body: { entry: this.read(id), warnings: [] } };
  }
}

function refusal(status: number, code: string, reason: string, message: string): Answer {
  return { status, body: { type: "about:blank", title: "Refused", status, code, reason, detail: message, errors: [{ pointer: "/set/heading", code: reason, message }] } };
}

function host(options: { leases?: Json[]; operations?: string[]; leaseAnswer?: Promise<Json>; tokenWait?: Promise<void>; cms?: Cms } = {}) {
  const cms = options.cms ?? new Cms(options.leases);
  return fakeHost(async (call) => {
    const path = pathOf(call);
    if (path === `${BASE}/access`) return { status: 200, body: accessOf({ operations: options.operations ?? operations }) };
    if (path === `${BASE}/schema`) return { status: 200, body: { hash: "h", applied: true, appliedHash: "h", manifest } };
    if (path === "/api/query/v1/sites/main/resolve") {
      const at = url(call).searchParams.get("path");
      const found = at === "/news/elsewhere" ? ARTICLE2 : at === "/news/hello" ? ID : null;
      if (found === null) return { status: 404, body: { type: "about:blank", title: "Not found", status: 404, code: "not_found", reason: "route" } };
      return { status: 200, body: { kind: "entry", entry: { id: found, type: "article", locale: "en", sys: {}, fields: {} }, route: { site: "main", locale: "en", path: at }, breadcrumbs: [], meta: { cacheTags: [] } } };
    }
    for (const id of [ID, ARTICLE2]) {
      if (path === `${BASE}/entries/${id}` && call.method === "PATCH") return cms.write(id, call.body as { set?: { heading?: string }; baseRevision: number });
      if (path === `${BASE}/entries/${id}` && call.method === "GET") {
        await cms.reading(id);
        return cms.readable() ? { status: 200, body: cms.read(id) } : { status: 404, body: { type: "about:blank", title: "Not found", status: 404, code: "not_found", reason: "entry" } };
      }
    }
    if (path === `${BASE}/entries/${AUTHOR}` && call.method === "GET") return { status: 200, body: author() };
    if (path.endsWith("/leases") && options.leaseAnswer) return { status: 200, body: await options.leaseAnswer };
    if (path.endsWith("/leases") && cms.lease) return { status: 200, body: cms.lease };
    if (path.endsWith("/leases")) return { status: 200, body: { entry: ID, locale: "en", changeset: null, held: true, lease: null, takenOver: false, renewAfter: 30 } };
    if (path.endsWith("/leases/release")) return { status: 200, body: { released: true } };
    if (path.endsWith("/events")) return { status: 200, body: { items: [], next: null } };
    if (path.endsWith("/references")) return { status: 200, body: { items: [], next: null } };
    if (path === `${BASE}/changesets/${CS}` && call.method === "GET") {
      return { status: 200, body: { id: CS, title: "Spring campaign", description: null, state: cms.state(), kind: "named", owner: { kind: "user", id: "ola@example.com", client: null, name: "Ola Nordmann" }, createdAt: "2026-11-29T08:00:00Z", updatedAt: "2026-11-29T08:00:00Z", entries: [], changes: 1, conflicts: 0, contentHash: "sha256:one", version: 1, publishAt: null, publishedAt: null, review: { state: "none", required: 0, approvals: [], rejected: null, approved: false, approvalStale: false, approvalPath: `/admin/changesets/${CS}`, history: [], authors: [] } } };
    }
    if (path === `${BASE}/preview-tokens`) {
      await options.tokenWait;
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

function viewport(width: number) {
  (window as unknown as { happyDOM: { setViewport(v: { width: number; height: number }): void } }).happyDOM.setViewport({ width, height: 900 });
}

beforeEach(() => {
  viewport(1440);
});
afterEach(() => {
  cleanup();
  vi.restoreAllMocks();
  sessionStorage.clear();
  localStorage.clear();
});

function open(fake: ReturnType<typeof fakeHost>, path: string, router = memoryRouter(path)) {
  const services = servicesFor(fake, { previewUrl: PREVIEW });
  render(
    <FakeAdmin services={services} queries={testQueryClient()}>
      <RouterProvider router={router} />
    </FakeAdmin>,
  );
  return router;
}

const location = (router: ReturnType<typeof memoryRouter>) => router.state.location;
const search = (router: ReturnType<typeof memoryRouter>) => location(router).search as { [key: string]: unknown };

interface SiteWindow {
  postMessage: ReturnType<typeof vi.fn>;
}
const windows = new WeakMap<HTMLIFrameElement, SiteWindow>();

async function frame(): Promise<HTMLIFrameElement> {
  const iframe = await screen.findByTestId<HTMLIFrameElement>("preview-frame");
  if (!windows.has(iframe)) {
    const site: SiteWindow = { postMessage: vi.fn() };
    Object.defineProperty(iframe, "contentWindow", { configurable: true, get: () => site });
    windows.set(iframe, site);
  }
  return iframe;
}
const siteOf = (iframe: HTMLIFrameElement) => windows.get(iframe)!;

function fromSite(iframe: HTMLIFrameElement, data: Json, gesture = true) {
  act(() => {
    const type = (data as { type?: unknown }).type;
    if (gesture && (type === "aronia:focus" || type === "aronia:edit")) iframe.focus();
    window.dispatchEvent(new MessageEvent("message", { data, origin: SITE_ORIGIN, source: siteOf(iframe) as unknown as Window }));
  });
}

const ready = (path: string, features = ["stega", "patch", "edit", "point"]): Json => ({ type: "aronia:ready", version: PREVIEW_PROTOCOL_VERSION, path, features });
const at = (path: string, extra = "") => `/admin/preview?site=main&layer=${CS}&path=${encodeURIComponent(path)}&locale=en${extra}`;

const title = () => screen.getByRole("heading", { level: 1 }).textContent;
const editor = async () => {
  await screen.findByTestId("editor-drawer-toggle");
  return frame();
};
const saving = () => screen.getByTestId("save-state").textContent;

describe("a page by its address (/admin/preview)", () => {
  it("opens the page's entry on the stage with the same page, language and layer, in place of the address", async () => {
    const fake = host();
    const router = open(fake, at("/news/hello"));
    await waitFor(() => expect(location(router).pathname).toBe(`/entries/${ID}`));
    expect(search(router)).toEqual({ locale: "en", changeset: CS, mode: "browse" });
    expect(router.history.length).toBe(1);
    const iframe = await editor();
    const src = new URL(iframe.src);
    expect(src.origin).toBe(SITE_ORIGIN);
    expect(src.searchParams.get("path")).toBe("/news/hello");
    expect(src.hash).toMatch(/slot=[A-Za-z0-9]{12}/);
    for (const call of fake.calls.filter((c) => pathOf(c) === `${BASE}/preview-tokens`)) expect(call.body).toEqual({ site: "main", changesets: [CS], language: "en" });
    expect(await axeViolations()).toEqual([]);
  });

  it("leaves the changeset the tab works in for an address in the drafts", async () => {
    writeWorkingIn(CS);
    const router = open(host(), "/admin/preview?site=main&layer=shared&path=%2Fnews%2Fhello&locale=en");
    await waitFor(() => expect(location(router).pathname).toBe(`/entries/${ID}`));
    await editor();
    expect(search(router)["changeset"]).toBeUndefined();
    expect(readWorkingIn()).toBeNull();
  });

  it("shows an address that has no entry, says so in the bar, and goes on to the entry of a page followed from it", async () => {
    const router = open(host(), at("/search"));
    const iframe = await frame();
    expect(location(router).pathname).toBe("/preview");
    expect(new URL(iframe.src).searchParams.get("path")).toBe("/search");
    expect((await screen.findByTestId("no-entry")).textContent).toContain("Not an entry");
    expect(await axeViolations()).toEqual([]);
    fromSite(iframe, ready("/search"));
    // Another address without one: the same frame, and the address follows it.
    fromSite(iframe, ready("/sitemap"));
    await waitFor(() => expect(search(router)["path"]).toBe("/sitemap"));
    expect(screen.getByTestId("preview-frame")).toBe(iframe);
    fromSite(iframe, ready("/news/elsewhere"));
    await waitFor(() => expect(location(router).pathname).toBe(`/entries/${ARTICLE2}`));
    expect(search(router)).toMatchObject({ locale: "en", changeset: CS, mode: "browse" });
  });

  it("says there is nothing to preview without a site in the address", async () => {
    open(host(), "/admin/preview");
    expect(await screen.findByRole("heading", { name: "Nothing to preview", level: 1 })).toBeTruthy();
    expect(await axeViolations()).toEqual([]);
  });

  it("speaks Norwegian", async () => {
    render(
      <FakeAdmin services={servicesFor(host(), { previewUrl: PREVIEW, browserLanguages: ["nb-NO"] })} queries={testQueryClient()}>
        <RouterProvider router={memoryRouter(at("/search"))} />
      </FakeAdmin>,
    );
    await frame();
    expect((await screen.findByTestId("no-entry")).textContent).toContain("Ikke en oppføring");
    expect(await axeViolations()).toEqual([]);
  });

  it("reads its parameters with care, and forgets where the old full screen came from", () => {
    expect(readPreviewSearch({ site: "main", layer: "shared", path: "news", from: "/entries/x" })).toEqual({ site: "main", layer: "shared", path: "/news" });
  });
});

describe("an address without an entry, reached from an open entry", () => {
  it("shows in the bar with the way back, and the entry stays open with what is typed", async () => {
    const cms = new Cms();
    cms.onWrite = () => refusal(422, "validation", "fieldInvalid", "At most 20 characters.");
    const router = open(host({ cms }), `/admin/entries/${ID}?locale=en&mode=edit`);
    const iframe = await editor();
    fromSite(iframe, ready("/news/hello"));
    fireEvent.change(document.querySelector('form.editor-form [data-path="heading"] input')!, { target: { value: "Hello, far too long" } });
    fromSite(iframe, ready("/search"));
    expect(await screen.findByTestId("no-entry")).toBeTruthy();
    expect(screen.queryByTestId("editor-drawer-toggle")).toBeNull();
    expect(location(router).pathname).toBe(`/entries/${ID}`);
    expect(await axeViolations()).toEqual([]);
    fireEvent.click(screen.getByRole("button", { name: /^Back to / }));
    const back = await frame();
    expect(new URL(back.src).searchParams.get("path")).toBe("/news/hello");
    fromSite(back, ready("/news/hello"));
    await screen.findByTestId("editor-drawer-toggle");
    expect(screen.queryByTestId("no-entry")).toBeNull();
    expect(document.querySelector<HTMLInputElement>('form.editor-form [data-path="heading"] input')!.value).toBe("Hello, far too long");
  });
});

describe("an edit on the page that isn't saved, or not yet", () => {
  const edit = (phase: string, value: string): Json => ({ type: "aronia:edit", version: PREVIEW_PROTOCOL_VERSION, entry: ID, locale: "en", path: "heading", value, phase });
  const sent = (iframe: HTMLIFrameElement, type: string) => siteOf(iframe).postMessage.mock.calls.map((c) => c[0] as { type: string; entry: string; previous: string; value: string; editable: { path: string }[] }).filter((m) => m.type === type);
  const offered = (iframe: HTMLIFrameElement) => waitFor(() => expect(sent(iframe, "aronia:fields").at(-1)).toMatchObject({ entry: ID, editable: [{ path: "heading" }, { path: "summary" }] }));
  const writes = (fake: ReturnType<typeof fakeHost>) => fake.calls.filter((c) => c.method === "PATCH" && pathOf(c) === `${BASE}/entries/${ID}`);
  const kari = { actor: { kind: "user", id: "kari@example.com", client: null }, name: "Kari", locale: "en", layer: null, since: "2026-12-01T10:00:00Z", expiresAt: "2099-12-01T10:00:00Z" };
  const tooLong = () => refusal(422, "validation", "fieldInvalid", "At most 20 characters.");
  const offline = (): Answer => ({ status: 503, body: { type: "about:blank", title: "Unavailable", status: 503, code: "unavailable", detail: "Try again." } });

  /** The interval timers the form started for reading the draft again, run by hand. */
  let intervals: Map<unknown, () => void>;
  beforeEach(() => {
    intervals = new Map();
    const set = globalThis.setInterval;
    const clear = globalThis.clearInterval;
    vi.spyOn(globalThis, "setInterval").mockImplementation(((fn: () => void, ms?: number) => {
      const id = set(fn, ms);
      if (ms === REFRESH_MS) intervals.set(id, fn);
      return id;
    }) as typeof setInterval);
    vi.spyOn(globalThis, "clearInterval").mockImplementation(((id: Parameters<typeof clear>[0]) => {
      intervals.delete(id);
      clear(id);
    }) as typeof clearInterval);
  });
  const later = () =>
    act(async () => {
      for (const fn of intervals.values()) fn();
      await Promise.resolve();
    });

  async function start(cms = new Cms(), options: Parameters<typeof host>[0] = {}) {
    const fake = host({ ...options, cms });
    const router = open(fake, `/admin/entries/${ID}?locale=en&mode=edit`);
    const iframe = await editor();
    fromSite(iframe, ready("/news/hello"));
    return { fake, router, iframe };
  }
  function type(iframe: HTMLIFrameElement, from: string, to: string) {
    fromSite(iframe, edit("start", from));
    fromSite(iframe, edit("input", to));
    fromSite(iframe, edit("commit", to));
  }

  it("asks before a page followed in the frame closes it: staying takes the page back, discarding goes on", async () => {
    const cms = new Cms();
    cms.onWrite = tooLong;
    const { router, iframe, fake } = await start(cms);
    await offered(iframe);
    type(iframe, "Hello", "Hello, far too long");
    await waitFor(() => expect(writes(fake)).toHaveLength(1));
    fromSite(iframe, ready("/news/elsewhere"));
    const asked = await screen.findByTestId("leave-dialog");
    expect(asked.textContent).toContain("At most 20 characters.");
    fireEvent.click(within(asked).getByRole("button", { name: "Keep editing" }));
    await waitFor(() => expect(screen.getByTestId("preview-frame")).not.toBe(iframe));
    expect(location(router).pathname).toBe(`/entries/${ID}`);
    const back = await frame();
    expect(new URL(back.src).searchParams.get("path")).toBe("/news/hello");
    fromSite(back, ready("/news/hello"));
    // Its text is drawn on the page again: the site renders what is saved.
    await waitFor(() => expect(sent(back, "aronia:patch").at(-1)).toMatchObject({ entry: ID, previous: "Hello", value: "Hello, far too long" }));
    fromSite(back, ready("/news/elsewhere"));
    fireEvent.click(within(await screen.findByTestId("leave-dialog")).getByRole("button", { name: "Discard and leave" }));
    await waitFor(() => expect(location(router).pathname).toBe(`/entries/${ARTICLE2}`));
    expect(cms.heading(ID)).toBe("Hello");
    expect(cms.heading(ARTICLE2)).toBe("Elsewhere");
  });

  it("takes the page back when Back is pressed before the entry of a page followed in the frame was read", async () => {
    const cms = new Cms();
    const { router, iframe } = await start(cms);
    await offered(iframe);
    let answer: () => void = () => undefined;
    cms.reading = (id) => (id === ARTICLE2 ? new Promise((resolve) => (answer = resolve)) : undefined);
    fromSite(iframe, ready("/news/elsewhere"));
    await waitFor(() => expect(location(router).pathname).toBe(`/entries/${ARTICLE2}`));
    act(() => router.history.back());
    await waitFor(() => expect(location(router).pathname).toBe(`/entries/${ID}`));
    await waitFor(() => expect(screen.getByTestId("preview-frame")).not.toBe(iframe));
    const back = await frame();
    expect(new URL(back.src).searchParams.get("path")).toBe("/news/hello");
    act(() => answer());
    fromSite(back, ready("/news/hello"));
    expect(location(router).pathname).toBe(`/entries/${ID}`);
    expect(screen.getByTestId("preview-frame")).toBe(back);
  });

  it("writes what isn't written yet before a page followed in the frame closes it, asking nothing", async () => {
    const cms = new Cms();
    let answer: () => void = () => undefined;
    cms.onWrite = () => new Promise((resolve) => (answer = () => resolve(undefined)));
    const { router, iframe, fake } = await start(cms);
    await offered(iframe);
    fromSite(iframe, edit("start", "Hello"));
    fromSite(iframe, edit("input", "Hello there"));
    fromSite(iframe, ready("/news/elsewhere"));
    await waitFor(() => expect(writes(fake)).toHaveLength(1));
    await new Promise((r) => setTimeout(r, 30));
    expect(location(router).pathname).toBe(`/entries/${ID}`);
    act(() => answer());
    await waitFor(() => expect(location(router).pathname).toBe(`/entries/${ARTICLE2}`));
    expect(screen.queryByTestId("leave-dialog")).toBeNull();
    expect(cms.heading(ID)).toBe("Hello there");
  });

  it("saves it when the connection comes back, or on the interval", async () => {
    const cms = new Cms();
    cms.onWrite = offline;
    const { iframe } = await start(cms);
    await offered(iframe);
    type(iframe, "Hello", "First");
    await waitFor(() => expect(saving()).toContain("Not saved"));
    cms.onWrite = null;
    act(() => void window.dispatchEvent(new Event("online")));
    await waitFor(() => expect(cms.heading(ID)).toBe("First"));
    cms.onWrite = offline;
    type(iframe, "First", "Second");
    await waitFor(() => expect(saving()).toContain("Not saved"));
    cms.onWrite = null;
    await later();
    await waitFor(() => expect(cms.heading(ID)).toBe("Second"));
  });

  it("is based on what the page shows after someone else saved, not a conflict", async () => {
    const cms = new Cms();
    const { iframe } = await start(cms);
    await offered(iframe);
    cms.theirs(ID, "Kari's heading");
    type(iframe, "Kari's heading", "Kari's better heading");
    await waitFor(() => expect(cms.heading(ID)).toBe("Kari's better heading"));
    expect(screen.queryByRole("button", { name: "Keep mine" })).toBeNull();
  });

  it("reads the draft again on the interval and as the page loads, and never writes over a colleague's save unseen", async () => {
    const cms = new Cms();
    const { iframe } = await start(cms);
    await offered(iframe);
    cms.theirs(ID, "Second");
    await later();
    await waitFor(() => expect(title()).toBe("Second"));
    cms.theirs(ID, "Third");
    fromSite(iframe, ready("/news/hello"));
    await waitFor(() => expect(title()).toBe("Third"));
    fromSite(iframe, edit("start", "Third"));
    cms.theirs(ID, "Fourth");
    await later();
    fromSite(iframe, edit("input", "Mine"));
    expect(sent(iframe, "aronia:patch").every((p) => p.value !== "Fourth")).toBe(true);
    fromSite(iframe, edit("commit", "Mine"));
    expect(await screen.findByRole("button", { name: "Keep mine", hidden: true })).toBeTruthy();
    expect(cms.heading(ID)).toBe("Fourth");
  });

  it("offers nothing to edit in place while someone else has the entry, and writes nothing", async () => {
    const cms = new Cms([kari]);
    cms.lease = { entry: ID, locale: "en", changeset: null, held: false, lease: kari, takenOver: false, renewAfter: 0.05 };
    const { iframe, fake } = await start(cms);
    await waitFor(() => expect(sent(iframe, "aronia:fields").at(-1)).toMatchObject({ entry: ID, editable: [] }));
    type(iframe, "Hello", "Nope");
    await new Promise((r) => setTimeout(r, 50));
    expect(writes(fake)).toHaveLength(0);
    // Hers ends: it is the person's.
    cms.lease = null;
    cms.setLeases(ID, []);
    await offered(iframe);
    type(iframe, "Hello", "Mine now");
    await waitFor(() => expect(cms.heading(ID)).toBe("Mine now"));
  });

  it("ends an open edit when the lease turns out to be someone else's, once the person leaves the text, which stays, not saved", async () => {
    let answer: (body: Json) => void = () => undefined;
    const { iframe, fake } = await start(new Cms(), { leaseAnswer: new Promise<Json>((resolve) => (answer = resolve)) });
    await offered(iframe);
    fromSite(iframe, edit("start", "Hello"));
    fromSite(iframe, edit("input", "Hello there"));
    await waitFor(() => expect(title()).toBe("Hello there"));
    answer({ entry: ID, locale: "en", changeset: null, held: false, lease: kari, takenOver: false, renewAfter: 30 });
    await screen.findByTestId("lease-other");
    // Only the text being written is still offered: what is typed there next isn't lost either.
    await waitFor(() => expect(sent(iframe, "aronia:fields").at(-1)!.editable).toMatchObject([{ path: "heading" }]));
    fromSite(iframe, edit("input", "Hello there, all"));
    fromSite(iframe, edit("commit", "Hello there, all"));
    await waitFor(() => expect(sent(iframe, "aronia:fields").at(-1)!.editable).toEqual([]));
    expect(title()).toBe("Hello there, all");
    await waitFor(() => expect(fake.calls.filter((c) => c.path.endsWith("/checkpoints")).at(-1)?.body).toMatchObject({ set: { heading: "Hello there, all" } }));
    await new Promise((r) => setTimeout(r, 1300));
    expect(writes(fake).every((u) => (u.body as { set?: { heading?: string } }).set?.heading === undefined)).toBe(true);
  });
});

describe("pointing (M22-A)", () => {
  it("posts aronia:point only to an overlay that points, again after a load while on, and reads its end", () => {
    const posted: unknown[] = [];
    const channel = new PreviewChannel(SITE_ORIGIN, (callback) => callback());
    const iframe = document.createElement("iframe");
    Object.defineProperty(iframe, "contentWindow", { configurable: true, get: () => ({ postMessage: (m: unknown) => posted.push(m) }) });
    channel.attach(iframe);
    channel.ready(["stega", "patch", "edit"]);
    expect(channel.point(true)).toBe(false);
    expect(channel.pointing).toBe(false);
    expect(posted).toEqual([]);
    channel.ready(["stega", "patch", "edit", "point"]);
    expect(channel.point(true)).toBe(true);
    expect(posted).toEqual([{ type: "aronia:point", version: PREVIEW_PROTOCOL_VERSION, on: true }]);
    channel.ready(["point"]);
    expect(posted.at(-1)).toEqual({ type: "aronia:point", version: PREVIEW_PROTOCOL_VERSION, on: true });
    // A frame that goes and a new one (a Reload): still pointing, asked again once its overlay says it points.
    channel.attach(null);
    channel.attach(iframe);
    expect(channel.pointing).toBe(true);
    posted.length = 0;
    expect(channel.ready(["point"])).toBe(false);
    expect(posted).toEqual([{ type: "aronia:point", version: PREVIEW_PROTOCOL_VERSION, on: true }]);
    expect(channel.takePoint()).toBe(true);
    expect(channel.pointing).toBe(false);
    expect(channel.takePoint()).toBe(false);
    channel.point(true);
    channel.point(false);
    expect(posted.at(-1)).toEqual({ type: "aronia:point", version: PREVIEW_PROTOCOL_VERSION, on: false });
    expect(readPreviewMessage({ type: "aronia:point", version: PREVIEW_PROTOCOL_VERSION, on: false })).toEqual({ kind: "point", on: false });
    expect(readPreviewMessage({ type: "aronia:point", version: 1, on: false })).toBeNull();
  });

  function Moving() {
    const channel = useMemo(() => new PreviewChannel(SITE_ORIGIN), []);
    const [at, setAt] = useState<{ start: string; changeset: string | null }>({ start: "/news/hello", changeset: CS });
    const frame = usePreviewFrame({ channel, template: PREVIEW, site: "main", ...at, linkLocale: null, onFocus: () => undefined });
    return (
      <div>
        <button type="button" onClick={() => setAt({ start: "/news/other", changeset: null })}>
          Move
        </button>
        {frame.src ? <iframe key={frame.nonce} ref={frame.frameRef} src={frame.src} title="Site" data-testid="preview-frame" /> : null}
      </div>
    );
  }

  it("shows the page that was opened when the layer changes with it, not the page before it", async () => {
    render(
      <FakeAdmin services={servicesFor(host(), { previewUrl: PREVIEW })} queries={testQueryClient()}>
        <Moving />
      </FakeAdmin>,
    );
    fromSite(await frame(), ready("/news/hello"));
    fireEvent.click(screen.getByRole("button", { name: "Move" }));
    await waitFor(() => expect(new URL(screen.getByTestId<HTMLIFrameElement>("preview-frame").src).searchParams.get("path")).toBe("/news/other"));
  });

  function Pointer({ onPoint, onFocus }: { onPoint: (focus: FocusRequest | null) => void; onFocus: (focus: FocusRequest) => void }) {
    const channel = useMemo(() => new PreviewChannel(SITE_ORIGIN), []);
    const [on, setOn] = useState(false);
    const frame = usePreviewFrame({ channel, template: PREVIEW, site: "main", changeset: null, linkLocale: null, start: "/news/hello", onFocus, onPoint });
    return (
      <div>
        <button type="button" onClick={() => setOn(channel.point(true))}>
          Point
        </button>
        <button type="button" onClick={frame.reload}>
          Reload
        </button>
        <span data-testid="pointing">{on ? "on" : "off"}</span>
        {frame.src ? <iframe key={frame.nonce} ref={frame.frameRef} src={frame.src} title="Site" data-testid="preview-frame" /> : null}
      </div>
    );
  }

  it("hands the region pointed at to the pointer, not to the focus, and an end from the page as null", async () => {
    const onPoint = vi.fn();
    const onFocus = vi.fn();
    render(
      <FakeAdmin services={servicesFor(host(), { previewUrl: PREVIEW })} queries={testQueryClient()}>
        <Pointer onPoint={onPoint} onFocus={onFocus} />
      </FakeAdmin>,
    );
    const iframe = await frame();
    fromSite(iframe, ready("/news/hello"));
    fireEvent.click(screen.getByRole("button", { name: "Point" }));
    expect(screen.getByTestId("pointing").textContent).toBe("on");
    expect(siteOf(iframe).postMessage).toHaveBeenCalledWith({ type: "aronia:point", version: PREVIEW_PROTOCOL_VERSION, on: true }, SITE_ORIGIN);
    fromSite(iframe, { type: "aronia:focus", version: PREVIEW_PROTOCOL_VERSION, entry: ID, locale: "en", path: "heading" });
    expect(onPoint).toHaveBeenCalledWith({ entry: ID, locale: "en", path: "heading" });
    expect(onFocus).not.toHaveBeenCalled();
    // Pointing ended with the region: the next click is a focus again.
    fromSite(iframe, { type: "aronia:focus", version: PREVIEW_PROTOCOL_VERSION, entry: AUTHOR, locale: "en", path: "name" });
    expect(onFocus).toHaveBeenCalledWith({ entry: AUTHOR, locale: "en", path: "name" });
    // Escape in the page ends it: the pointer hears null.
    fireEvent.click(screen.getByRole("button", { name: "Point" }));
    fromSite(iframe, { type: "aronia:point", version: PREVIEW_PROTOCOL_VERSION, on: false });
    expect(onPoint).toHaveBeenLastCalledWith(null);
  });

  it("keeps pointing across a Reload (a new frame), asking the new page again, and ends it when that page can't point", async () => {
    const onPoint = vi.fn();
    render(
      <FakeAdmin services={servicesFor(host(), { previewUrl: PREVIEW })} queries={testQueryClient()}>
        <Pointer onPoint={onPoint} onFocus={() => undefined} />
      </FakeAdmin>,
    );
    const first = await frame();
    fromSite(first, ready("/news/hello"));
    fireEvent.click(screen.getByRole("button", { name: "Point" }));
    fireEvent.click(screen.getByRole("button", { name: "Reload" }));
    await waitFor(() => expect(screen.getByTestId("preview-frame")).not.toBe(first));
    const second = await frame();
    fromSite(second, ready("/news/hello"));
    expect(siteOf(second).postMessage).toHaveBeenCalledWith({ type: "aronia:point", version: PREVIEW_PROTOCOL_VERSION, on: true }, SITE_ORIGIN);
    expect(onPoint).not.toHaveBeenCalled();
    // The page there now, without pointing: it ends, and the pointer hears it.
    fromSite(second, ready("/news/hello", ["stega", "patch", "edit"]));
    expect(onPoint).toHaveBeenLastCalledWith(null);
  });
});
