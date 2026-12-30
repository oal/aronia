// The full-screen preview (M22-A, docs/spec/13-admin.md#full-screen-m22-a) on the fake host: `/admin/preview` with the
// site, layer, path and locale in the address; the pane's frame (its token for the layer, the tab's slot, the admin's
// origin) at the window's size with nothing else of the admin; the bar (layer, locale, title and path, devices, Reload,
// Edit, Open in a new tab, Exit last) that takes the focus first and folds to a handle remembered per browser; a page
// the person goes to in the frame replaces the address's path; Exit goes back where it was opened from, else Home; the
// page's entry gets an editor session without a form that takes edits from the page; a region of another entry offers
// Edit {title}; the entry points (the editor's preview toolbar, a changeset's page, the tree's menu); and pointing
// (`aronia:point`) on the channel and the frame. The page holds no rule.
import { PREVIEW_PROTOCOL_VERSION } from "@aronia-cms/preview/protocol";
import { RouterProvider } from "@tanstack/react-router";
import { act, cleanup, fireEvent, render, screen, waitFor, within } from "@testing-library/react";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { useMemo, useState } from "react";
import { accessOf, axeViolations, fakeHost, servicesFor, type Answer, type Call, type Json } from "./harness.js";
import { FakeAdmin, testQueryClient } from "../testing/fakeHost.js";
import { createAdminRouter, memoryRouter } from "../src/router.js";
import { PreviewChannel, readPreviewMessage, type FocusRequest } from "../src/editor/preview/link.js";
import { usePreviewFrame } from "../src/editor/preview/frame.js";
import { writeWorkingIn } from "../src/model/workingIn.js";
import { REFRESH_MS } from "../src/editor/session.js";
import { FOLD_KEY } from "../src/pages/preview/FullScreenPreview.js";
import { adminReturnPath, readFullScreenSearch } from "../src/editor/preview/fullScreen.js";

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
      if (path === `${BASE}/entries/${id}` && call.method === "GET") return cms.readable() ? { status: 200, body: cms.read(id) } : { status: 404, body: { type: "about:blank", title: "Not found", status: 404, code: "not_found", reason: "entry" } };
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

beforeEach(() => viewport(1440));
afterEach(() => {
  cleanup();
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

describe("the full-screen preview", () => {
  it("shows the site at the window's size in the address's layer, with the bar and nothing else of the admin", async () => {
    const fake = host();
    open(fake, at("/news/hello"));
    const iframe = await frame();
    const src = new URL(iframe.src);
    expect(src.origin).toBe(SITE_ORIGIN);
    expect(src.searchParams.get("path")).toBe("/news/hello");
    expect(src.hash).toContain(`admin=${encodeURIComponent(window.location.origin)}`);
    expect(src.hash).toMatch(/slot=[A-Za-z0-9]{12}/);
    expect(fake.calls.find((c) => pathOf(c) === `${BASE}/preview-tokens`)?.body).toEqual({ site: "main", changesets: [CS], language: "en" });
    // No shell: no sidebar, sections or top line.
    expect(screen.queryByRole("navigation", { name: "Sections" })).toBeNull();
    expect(screen.queryByTestId("working-in")).toBeNull();
    const bar = screen.getByRole("toolbar", { name: "Preview" });
    // The layer (the changeset's title, in its colour), the locale, the page's title and path.
    await waitFor(() => expect(within(bar).getByText("Spring campaign").className).toContain("badge-tone-changeset"));
    expect(within(bar).getByText("English")).toBeTruthy();
    await waitFor(() => expect(within(bar).getByTestId("fs-title").textContent).toBe("Hello"));
    expect(within(bar).getByTestId("fs-path").textContent).toBe("/news/hello");
    expect(iframe.title).toBe("Preview of Hello");
    expect(within(within(bar).getByRole("radiogroup", { name: "Width" })).getAllByRole("radio").map((r) => r.getAttribute("aria-label"))).toEqual(["Desktop", "Tablet", "Phone"]);
    // Exit is the bar's last control; Edit, Reload, Open in a new tab and Fold are there.
    const buttons = within(bar).getAllByRole("button");
    expect(buttons.at(-1)!.textContent).toBe("Exit");
    for (const name of ["Reload the preview", "Edit", "Open the preview in a new tab", "Fold the preview bar"]) expect(within(bar).getByRole("button", { name })).toBeTruthy();
    // Focus starts on the bar's first control, and the bar comes before the frame.
    expect(bar.contains(document.activeElement)).toBe(true);
    expect(bar.compareDocumentPosition(iframe) & Node.DOCUMENT_POSITION_FOLLOWING).toBeTruthy();
    // Desktop is the window's own width, unscaled.
    expect(screen.getByTestId("preview-viewport").getAttribute("data-device")).toBe("desktop");
    expect(await axeViolations()).toEqual([]);
  });

  it("puts a page the person goes to in the frame into the address, keeping the frame, and names its entry", async () => {
    const fake = host();
    const router = open(fake, at("/news/hello"));
    const iframe = await frame();
    const first = iframe.src;
    fromSite(iframe, ready("/news/hello"));
    fromSite(iframe, ready("/news/elsewhere"));
    await waitFor(() => expect(search(router)["path"]).toBe("/news/elsewhere"));
    expect(search(router)["layer"]).toBe(CS);
    expect(search(router)["site"]).toBe("main");
    await waitFor(() => expect(screen.getByTestId("fs-title").textContent).toBe("Elsewhere"));
    // The same frame and link: nothing loaded again.
    expect(screen.getByTestId("preview-frame")).toBe(iframe);
    expect(iframe.src).toBe(first);
    // Replaced, not pushed: Back leaves the preview rather than stepping through the frame's pages twice.
    expect(router.history.length).toBe(1);
  });

  it("folds to a handle remembered per browser, and unfolds with focus back on the bar", async () => {
    const fake = host();
    open(fake, at("/news/hello"));
    await frame();
    fireEvent.click(screen.getByRole("button", { name: "Fold the preview bar" }));
    expect(screen.queryByRole("toolbar")).toBeNull();
    const handle = screen.getByRole("button", { name: "Show the preview bar" });
    expect(document.activeElement).toBe(handle);
    expect(localStorage.getItem(FOLD_KEY)).toBe("folded");
    expect(await axeViolations()).toEqual([]);
    cleanup();
    open(host(), at("/news/hello"));
    await frame();
    expect(screen.queryByRole("toolbar")).toBeNull();
    fireEvent.click(screen.getByRole("button", { name: "Show the preview bar" }));
    const bar = screen.getByRole("toolbar", { name: "Preview" });
    expect(bar.contains(document.activeElement)).toBe(true);
    expect(localStorage.getItem(FOLD_KEY)).toBeNull();
  });

  it("keeps working when the browser's storage throws", async () => {
    const getItem = vi.spyOn(Storage.prototype, "getItem").mockImplementation(() => {
      throw new Error("blocked");
    });
    const setItem = vi.spyOn(Storage.prototype, "setItem").mockImplementation(() => {
      throw new Error("blocked");
    });
    try {
      open(host(), at("/news/hello"));
      await frame();
      fireEvent.click(screen.getByRole("button", { name: "Fold the preview bar" }));
      expect(screen.getByRole("button", { name: "Show the preview bar" })).toBeTruthy();
    } finally {
      getItem.mockRestore();
      setItem.mockRestore();
    }
  });

  it("goes back where it was opened from with Exit, else Home", async () => {
    const router = open(host(), at("/news/hello", `&from=${encodeURIComponent(`/changesets/${CS}?resume=x`)}`));
    await frame();
    fireEvent.click(screen.getByRole("button", { name: "Exit" }));
    await waitFor(() => expect(location(router).pathname).toBe(`/changesets/${CS}`));
    expect(search(router)["resume"]).toBe("x");
    cleanup();
    const home = open(host(), at("/news/hello"));
    await frame();
    fireEvent.click(screen.getByRole("button", { name: "Exit" }));
    await waitFor(() => expect(location(home).pathname).toBe("/"));
  });

  it("opens the page's entry in the editor at the layer with Edit", async () => {
    const router = open(host(), at("/news/hello"));
    await frame();
    await waitFor(() => expect(screen.getByRole("button", { name: "Edit" }).hasAttribute("disabled")).toBe(false));
    fireEvent.click(screen.getByRole("button", { name: "Edit" }));
    await waitFor(() => expect(location(router).pathname).toBe(`/entries/${ID}`));
    expect(search(router)).toMatchObject({ locale: "en", changeset: CS });
  });

  it("offers Edit {title} for a region of another entry clicked in the frame, opening its form at the field", async () => {
    const router = open(host(), at("/news/hello"));
    const iframe = await frame();
    fromSite(iframe, ready("/news/hello"));
    fromSite(iframe, { type: "aronia:focus", version: PREVIEW_PROTOCOL_VERSION, entry: AUTHOR, locale: "en", path: "name" });
    const offer = await screen.findByRole("button", { name: "Edit Ingrid" });
    fireEvent.click(offer);
    await waitFor(() => expect(location(router).pathname).toBe(`/entries/${AUTHOR}`));
    expect(search(router)).toMatchObject({ field: "name", changeset: CS });
  });

  it("speaks Norwegian", async () => {
    const router = memoryRouter(at("/news/hello"));
    render(
      <FakeAdmin services={servicesFor(host(), { previewUrl: PREVIEW, browserLanguages: ["nb-NO"] })} queries={testQueryClient()}>
        <RouterProvider router={router} />
      </FakeAdmin>,
    );
    await frame();
    const bar = screen.getByRole("toolbar", { name: "Forhåndsvisning" });
    expect(within(bar).getByRole("button", { name: "Avslutt" })).toBeTruthy();
    expect(within(bar).getByRole("button", { name: "Fell sammen linjen" })).toBeTruthy();
    expect(await axeViolations()).toEqual([]);
  });

  it("hides the device widths on a phone (the phone is the device)", async () => {
    viewport(390);
    open(host(), at("/news/hello"));
    await frame();
    expect(screen.queryByRole("radiogroup", { name: "Width" })).toBeNull();
    expect(screen.getByTestId("preview-viewport").getAttribute("data-device")).toBe("desktop");
    // Focus starts on the first control, Reload, once it is enabled (not on Fold, the first enabled one at first).
    await waitFor(() => expect(document.activeElement).toBe(screen.getByRole("button", { name: "Reload the preview" })));
  });

  it("leaves the focus where the person moved it when a control before it is enabled", async () => {
    viewport(390);
    let token: () => void = () => undefined;
    open(host({ tokenWait: new Promise<void>((resolve) => (token = resolve)) }), at("/news/hello"));
    const exit = await screen.findByRole("button", { name: "Exit" });
    expect(screen.getByRole("button", { name: "Reload the preview" }).hasAttribute("disabled")).toBe(true);
    exit.focus();
    token();
    await frame();
    await waitFor(() => expect(screen.getByRole("button", { name: "Reload the preview" }).hasAttribute("disabled")).toBe(false));
    expect(document.activeElement).toBe(exit);
  });

  it("says there is nothing to preview without a site in the address", async () => {
    open(host(), "/admin/preview");
    expect(await screen.findByRole("heading", { name: "Nothing to preview", level: 1 })).toBeTruthy();
  });
});

describe("editing on the page in full screen", () => {
  const edit = (phase: string, value: string): Json => ({ type: "aronia:edit", version: PREVIEW_PROTOCOL_VERSION, entry: ID, locale: "en", path: "heading", value, phase });
  const fieldsSent = (post: ReturnType<typeof vi.fn>) => post.mock.calls.map((c) => c[0] as { type: string; entry: string; editable: { path: string }[] }).filter((m) => m.type === "aronia:fields");
  const updates = (fake: ReturnType<typeof fakeHost>) => fake.calls.filter((c) => c.method === "PATCH" && pathOf(c) === `${BASE}/entries/${ID}`);
  const leases = (fake: ReturnType<typeof fakeHost>) => fake.calls.filter((c) => pathOf(c).endsWith("/leases"));

  it("gives the page's entry a session without a form: it offers the page its fields and takes an edit through set, saving it", async () => {
    const fake = host();
    open(fake, at("/news/hello"));
    const iframe = await frame();
    const post = siteOf(iframe).postMessage;
    fromSite(iframe, ready("/news/hello"));
    await waitFor(() => expect(fieldsSent(post).at(-1)?.entry).toBe(ID));
    expect(fieldsSent(post).at(-1)!.editable.map((f) => f.path)).toEqual(["heading", "summary"]);
    // Walking the site leases nothing.
    expect(leases(fake)).toHaveLength(0);
    fromSite(iframe, edit("start", "Hello"));
    expect(await screen.findByTestId("fs-editing")).toHaveProperty("textContent", "Editing Heading");
    fromSite(iframe, edit("input", "Hello there"));
    // The title follows the field as it is typed; the page's other places follow by patch.
    await waitFor(() => expect(screen.getByTestId("fs-title").textContent).toBe("Hello there"));
    await waitFor(() => expect(post.mock.calls.some((c) => (c[0] as { type: string; value?: string }).type === "aronia:patch" && (c[0] as { value: string }).value === "Hello there")).toBe(true));
    fromSite(iframe, edit("commit", "Hello there"));
    await waitFor(() => expect(updates(fake)).toHaveLength(1));
    expect(updates(fake)[0]!.body).toMatchObject({ set: { heading: "Hello there" }, locale: "en", changeset: CS });
    // The person's own lease, taken once they edited on the page.
    await waitFor(() => expect(leases(fake).length).toBeGreaterThan(0));
    expect(screen.queryByTestId("fs-editing")).toBeNull();
    await waitFor(() => expect(screen.getByTestId("fs-saving").textContent).toBe("Saved"));
    expect(await axeViolations()).toEqual([]);
  });

  it("takes no edit without a start after the person's gesture, and offers nothing someone else is editing", async () => {
    const fake = host({ leases: [{ actor: { kind: "user", id: "kari@example.com", client: null }, name: "Kari", locale: "en", layer: CS, since: "2026-12-01T10:00:00Z", expiresAt: "2099-12-01T10:00:00Z" }] });
    open(fake, at("/news/hello"));
    const iframe = await frame();
    const post = siteOf(iframe).postMessage;
    fromSite(iframe, ready("/news/hello"));
    await waitFor(() => expect(fieldsSent(post).at(-1)?.entry).toBe(ID));
    expect(fieldsSent(post).at(-1)!.editable).toEqual([]);
    fromSite(iframe, edit("start", "Hello"));
    fromSite(iframe, edit("input", "Nope"));
    fromSite(iframe, edit("commit", "Nope"));
    await new Promise((r) => setTimeout(r, 50));
    expect(updates(fake)).toHaveLength(0);
  });

  it("ends an open edit when its lease turns out to be someone else's, putting the field back as a cancel does", async () => {
    let answer: (body: Json) => void = () => undefined;
    const kari = { actor: { kind: "user", id: "kari@example.com", client: null }, name: "Kari", locale: "en", layer: CS, since: "2026-12-01T10:00:00Z", expiresAt: "2099-12-01T10:00:00Z" };
    const fake = host({ leaseAnswer: new Promise<Json>((resolve) => (answer = resolve)) });
    open(fake, at("/news/hello"));
    const iframe = await frame();
    const post = siteOf(iframe).postMessage;
    fromSite(iframe, ready("/news/hello"));
    await waitFor(() => expect(fieldsSent(post).at(-1)?.entry).toBe(ID));
    fromSite(iframe, edit("start", "Hello"));
    fromSite(iframe, edit("input", "Hello there"));
    await waitFor(() => expect(screen.getByTestId("fs-title").textContent).toBe("Hello there"));
    expect(screen.getByTestId("fs-editing").textContent).toBe("Editing Heading");
    // Kari holds it: the answer comes after the edit started and took input.
    answer({ entry: ID, locale: "en", changeset: CS, held: false, lease: kari, takenOver: false, renewAfter: 30 });
    await waitFor(() => expect(screen.queryByTestId("fs-editing")).toBeNull());
    // The page is told the field is back as it was, and is offered nothing to edit.
    await waitFor(() => expect(fieldsSent(post).at(-1)!.editable).toEqual([]));
    expect(post.mock.calls.some((c) => (c[0] as { type: string; previous?: string; value?: string }).type === "aronia:patch" && (c[0] as { previous: string }).previous === "Hello there" && (c[0] as { value: string }).value === "Hello")).toBe(true);
    expect(screen.getByTestId("fs-title").textContent).toBe("Hello");
    // The page's own cancel, refused now, changes nothing; nothing typed is written.
    fromSite(iframe, edit("cancel", "Hello there"));
    await new Promise((r) => setTimeout(r, 1300));
    expect(updates(fake).every((u) => (u.body as { set?: { heading?: string } }).set?.heading !== "Hello there")).toBe(true);
  });

  it("ignores an input that no gesture in the frame started", async () => {
    const fake = host();
    open(fake, at("/news/hello"));
    const iframe = await frame();
    const post = siteOf(iframe).postMessage;
    fromSite(iframe, ready("/news/hello"));
    await waitFor(() => expect(fieldsSent(post).at(-1)?.entry).toBe(ID));
    fromSite(iframe, edit("start", "Hello"), false);
    fromSite(iframe, edit("input", "Sneaky"), false);
    fromSite(iframe, edit("commit", "Sneaky"), false);
    await new Promise((r) => setTimeout(r, 50));
    expect(updates(fake)).toHaveLength(0);
    expect(screen.queryByTestId("fs-editing")).toBeNull();
  });
});

describe("an edit on the page that isn't saved, or not yet", () => {
  const edit = (phase: string, value: string, entry = ID): Json => ({ type: "aronia:edit", version: PREVIEW_PROTOCOL_VERSION, entry, locale: "en", path: "heading", value, phase });
  const fieldsFor = (iframe: HTMLIFrameElement, entry: string) =>
    waitFor(() => {
      const sent = siteOf(iframe).postMessage.mock.calls.map((c) => c[0] as { type: string; entry: string; editable: { path: string }[] }).filter((m) => m.type === "aronia:fields");
      expect(sent.at(-1)?.entry).toBe(entry);
      expect(sent.at(-1)!.editable.length).toBeGreaterThan(0);
    });
  const patches = (iframe: HTMLIFrameElement) => siteOf(iframe).postMessage.mock.calls.map((c) => c[0] as { type: string; entry: string; previous: string; value: string }).filter((m) => m.type === "aronia:patch");
  const writesOf = (fake: ReturnType<typeof fakeHost>, id = ID) => fake.calls.filter((c) => c.method === "PATCH" && pathOf(c) === `${BASE}/entries/${id}`);
  const headings = (fake: ReturnType<typeof fakeHost>, id = ID) => writesOf(fake, id).map((c) => (c.body as { set?: { heading?: string } }).set?.heading);
  const reads = (fake: ReturnType<typeof fakeHost>, id = ID) => fake.calls.filter((c) => c.method === "GET" && pathOf(c) === `${BASE}/entries/${id}`).length;
  const released = (fake: ReturnType<typeof fakeHost>, id = ID) => fake.calls.filter((c) => pathOf(c) === `${BASE}/entries/${id}/leases/release` || (pathOf(c).endsWith("/leases/release") && JSON.stringify(c.body ?? {}).includes(id))).length;
  const tooLong = () => refusal(422, "validation", "fieldInvalid", "At most 20 characters.");
  const offline = (): Answer => ({ status: 503, body: { type: "about:blank", title: "Unavailable", status: 503, code: "unavailable", detail: "Try again." } });
  const status = () => screen.getByTestId("fs-status").textContent;
  const kari = { actor: { kind: "user", id: "kari@example.com", client: null }, name: "Kari", locale: "en", layer: CS, since: "2026-12-01T10:00:00Z", expiresAt: "2099-12-01T10:00:00Z" };
  const dialog = () => screen.findByTestId("leave-dialog");
  const press = (name: string) => fireEvent.click(screen.getByRole("button", { name }));

  /** The interval timers the page started for reading the draft again, run by hand. */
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
  let cleanUp: (() => void) | null = null;
  afterEach(() => {
    vi.restoreAllMocks();
    cleanUp?.();
    cleanUp = null;
  });
  const later = () =>
    act(async () => {
      for (const fn of intervals.values()) fn();
      await Promise.resolve();
    });

  async function start(cms: Cms, address = at("/news/hello"), through = memoryRouter(address)) {
    const fake = host({ cms });
    const router = open(fake, address, through);
    const iframe = await frame();
    fromSite(iframe, ready("/news/hello"));
    await fieldsFor(iframe, ID);
    return { fake, router, iframe };
  }

  function type(iframe: HTMLIFrameElement, from: string, to: string, entry = ID) {
    fromSite(iframe, edit("start", from, entry));
    fromSite(iframe, edit("input", to, entry));
    fromSite(iframe, edit("commit", to, entry));
  }

  /** The person follows a link in the frame: the next page's overlay says it listens. */
  async function follow(iframe: HTMLIFrameElement, path: string, entry: string) {
    fromSite(iframe, ready(path));
    await fieldsFor(iframe, entry);
  }

  it("leaving with a refused edit asks first: Keep editing stays, Discard goes", async () => {
    const cms = new Cms();
    cms.onWrite = tooLong;
    const { router, iframe, fake } = await start(cms);
    type(iframe, "Hello", "Hello, far too long");
    await waitFor(() => expect(screen.getByTestId("fs-saving").textContent).toBe("Needs your attention"));
    expect(status()).toContain("Needs your attention: Heading");
    press("Exit");
    const asked = await dialog();
    expect(asked.textContent).toContain("Heading");
    expect(asked.textContent).toContain("At most 20 characters.");
    expect(location(router).pathname).toBe("/preview");
    fireEvent.click(within(asked).getByRole("button", { name: "Keep editing" }));
    await waitFor(() => expect(screen.queryByTestId("leave-dialog")).toBeNull());
    expect(location(router).pathname).toBe("/preview");
    expect(screen.getByTestId("fs-title").textContent).toBe("Hello, far too long");
    press("Exit");
    fireEvent.click(within(await dialog()).getByRole("button", { name: "Discard and leave" }));
    await waitFor(() => expect(location(router).pathname).toBe("/"));
    await waitFor(() => expect(released(fake)).toBe(1));
    expect(cms.heading(ID)).toBe("Hello");
  });

  it("leaving writes what isn't written yet first, and asks nothing when it is saved", async () => {
    const cms = new Cms();
    let answer: () => void = () => undefined;
    cms.onWrite = () => new Promise((resolve) => (answer = () => resolve(undefined)));
    const { router, iframe, fake } = await start(cms);
    fromSite(iframe, edit("start", "Hello"));
    fromSite(iframe, edit("input", "Hello there"));
    press("Exit");
    await waitFor(() => expect(writesOf(fake)).toHaveLength(1));
    // Still here until the answer is in.
    await new Promise((r) => setTimeout(r, 30));
    expect(location(router).pathname).toBe("/preview");
    act(() => answer());
    await waitFor(() => expect(location(router).pathname).toBe("/"));
    expect(screen.queryByTestId("leave-dialog")).toBeNull();
    expect(cms.heading(ID)).toBe("Hello there");
  });

  it("Edit while a save is on its way opens the form with what was saved", async () => {
    const cms = new Cms();
    let answer: () => void = () => undefined;
    cms.onWrite = () => new Promise((resolve) => (answer = () => resolve(undefined)));
    const { router, iframe, fake } = await start(cms);
    type(iframe, "Hello", "Hello there");
    await waitFor(() => expect(writesOf(fake)).toHaveLength(1));
    press("Edit");
    await new Promise((r) => setTimeout(r, 30));
    expect(location(router).pathname).toBe("/preview");
    act(() => answer());
    await waitFor(() => expect(location(router).pathname).toBe(`/entries/${ID}`));
    await screen.findByTestId("entry-editor");
    expect(screen.getByRole<HTMLInputElement>("textbox", { name: /Heading/ }).value).toBe("Hello there");
    expect(screen.queryByTestId("leave-dialog")).toBeNull();
  });

  it("closing the tab prompts while something isn't saved, here or kept from another page, and not otherwise", async () => {
    const cms = new Cms();
    cms.onWrite = offline;
    // The browser's own history: only it hears the tab close.
    const before = window.location.href;
    window.history.replaceState(null, "", at("/news/hello"));
    const router = createAdminRouter();
    cleanUp = () => {
      router.history.destroy();
      window.history.replaceState(null, "", before);
    };
    const { iframe } = await start(cms, at("/news/hello"), router);
    const unload = () => {
      const event = new Event("beforeunload", { cancelable: true });
      window.dispatchEvent(event);
      return event.defaultPrevented;
    };
    expect(unload()).toBe(false);
    type(iframe, "Hello", "Hello there");
    await waitFor(() => expect(status()).toContain("Not saved"));
    expect(unload()).toBe(true);
    await follow(iframe, "/news/elsewhere", ARTICLE2);
    await screen.findByTestId("fs-kept");
    expect(unload()).toBe(true);
    cms.onWrite = null;
    await later();
    await waitFor(() => expect(screen.queryByTestId("fs-kept")).toBeNull());
    expect(unload()).toBe(false);
  });

  it("opens the refused field in the editor with the typed text, asking nothing, where Try again works on it", async () => {
    const cms = new Cms();
    cms.onWrite = tooLong;
    const { router, iframe, fake } = await start(cms);
    type(iframe, "Hello", "Hello, far too long");
    fireEvent.click(await screen.findByRole("button", { name: "Resolve Heading in the editor" }));
    await waitFor(() => expect(location(router).pathname).toBe(`/entries/${ID}`));
    expect(search(router)).toMatchObject({ locale: "en", changeset: CS, field: "heading" });
    expect(screen.queryByTestId("leave-dialog")).toBeNull();
    await screen.findByTestId("entry-editor");
    expect(screen.getByRole<HTMLInputElement>("textbox", { name: /Heading/ }).value).toBe("Hello, far too long");
    const notice = screen.getByTestId("unsaved-changes");
    expect(notice.textContent).toContain("At most 20 characters.");
    expect(writesOf(fake)).toHaveLength(1);
    cms.onWrite = null;
    fireEvent.click(within(notice).getByRole("button", { name: "Try again" }));
    await waitFor(() => expect(cms.heading(ID)).toBe("Hello, far too long"));
    await waitFor(() => expect(screen.queryByTestId("unsaved-changes")).toBeNull());
  });

  it("asks before the form opens when its changeset was finished meanwhile: the typed text can't go with it", async () => {
    const cms = new Cms();
    const { router, iframe } = await start(cms);
    cms.state = () => "published";
    cms.onWrite = () => ({ status: 409, body: { type: "about:blank", title: "Refused", status: 409, code: "conflict", reason: "changesetNotOpen", detail: "The changeset is published." } });
    type(iframe, "Hello", "Hello there");
    fireEvent.click(await screen.findByRole("button", { name: "Resolve Heading in the editor" }));
    const asked = await dialog();
    expect(asked.textContent).toContain("The changeset is published.");
    expect(location(router).pathname).toBe("/preview");
    fireEvent.click(within(asked).getByRole("button", { name: "Discard and leave" }));
    await waitFor(() => expect(location(router).pathname).toBe(`/entries/${ID}`));
    await screen.findByTestId("entry-editor");
    // Let go of: nothing of it turns up in a form opened later.
    expect(screen.getByRole<HTMLInputElement>("textbox", { name: /Heading/ }).value).toBe("Hello");
    expect(screen.queryByTestId("waiting-edit")).toBeNull();
  });

  it("asks before the form opens when its script is gone since an upgrade: only this page holds the typed text", async () => {
    const cms = new Cms();
    cms.onWrite = tooLong;
    const { router, iframe } = await start(cms);
    vi.doMock("../src/editor/EntryEditor.js", () => {
      throw new TypeError("Failed to fetch dynamically imported module");
    });
    try {
      type(iframe, "Hello", "Hello, far too long");
      fireEvent.click(await screen.findByRole("button", { name: "Resolve Heading in the editor" }));
      const asked = await dialog();
      expect(asked.textContent).toContain("At most 20 characters.");
      fireEvent.click(within(asked).getByRole("button", { name: "Keep editing" }));
      await waitFor(() => expect(screen.queryByTestId("leave-dialog")).toBeNull());
      expect(location(router).pathname).toBe("/preview");
    } finally {
      vi.doUnmock("../src/editor/EntryEditor.js");
    }
  });

  it("asks on Exit to the entry's shared form while the tab works in a changeset: that form opens there instead", async () => {
    const cms = new Cms();
    cms.onWrite = tooLong;
    writeWorkingIn(CS);
    await start(cms, `/admin/preview?site=main&path=%2Fnews%2Fhello&locale=en&from=${encodeURIComponent(`/entries/${ID}?locale=en`)}`).then(({ iframe }) => type(iframe, "Hello", "Hello, far too long"));
    await waitFor(() => expect(screen.getByTestId("fs-saving").textContent).toBe("Needs your attention"));
    press("Exit");
    expect((await dialog()).textContent).toContain("At most 20 characters.");
  });

  it.each([
    ["its changeset is finished as the form opens", (cms: Cms, left: () => boolean) => (cms.state = () => (left() ? "published" : "open"))],
    ["the entry can't be read as the form opens", (cms: Cms, left: () => boolean) => (cms.readable = () => !left())],
  ])("shows an edit no form took, to copy or discard, when %s", async (_, change) => {
    const cms = new Cms();
    cms.onWrite = tooLong;
    const { router, iframe, fake } = await start(cms);
    change(cms, () => location(router).pathname.startsWith("/entries"));
    type(iframe, "Hello", "Hello, far too long");
    fireEvent.click(await screen.findByRole("button", { name: "Resolve Heading in the editor" }));
    const notice = await screen.findByTestId("waiting-edit");
    expect(location(router).pathname).toBe(`/entries/${ID}`);
    expect(notice.textContent).toContain("Your edit on Hello, far too long isn't saved");
    expect(notice.textContent).toContain("At most 20 characters.");
    expect(await axeViolations()).toEqual([]);
    const copied = vi.spyOn(navigator.clipboard, "writeText").mockResolvedValue();
    fireEvent.click(within(notice).getByRole("button", { name: "Copy what isn't saved" }));
    await waitFor(() => expect(copied).toHaveBeenCalledWith("Hello, far too long\n\nHeading: Hello, far too long"));
    // Leaving asks; staying keeps it.
    act(() => void router.navigate({ to: "/" }));
    fireEvent.click(within(await dialog()).getByRole("button", { name: "Keep editing" }));
    await waitFor(() => expect(screen.queryByTestId("leave-dialog")).toBeNull());
    fireEvent.click(within(screen.getByTestId("waiting-edit")).getByRole("button", { name: "Discard these changes" }));
    await waitFor(() => expect(screen.queryByTestId("waiting-edit")).toBeNull());
    act(() => void router.navigate({ to: "/" }));
    await waitFor(() => expect(location(router).pathname).toBe("/"));
    expect(writesOf(fake)).toHaveLength(1);
  });

  it("draws a save that didn't arrive on its page again, and copies it when leaving", async () => {
    const cms = new Cms();
    cms.onWrite = (id) => (id === ID ? offline() : undefined);
    const { iframe } = await start(cms);
    type(iframe, "Hello", "Hello there");
    await waitFor(() => expect(status()).toContain("Not saved"));
    await follow(iframe, "/news/elsewhere", ARTICLE2);
    fireEvent.click(await screen.findByRole("button", { name: "Go back to Hello there" }));
    await waitFor(() => expect(screen.getByTestId("preview-frame")).not.toBe(iframe));
    const back = await frame();
    await follow(back, "/news/hello", ID);
    await waitFor(() => expect(patches(back).at(-1)).toMatchObject({ entry: ID, previous: "Hello", value: "Hello there" }));
    press("Exit");
    const asked = await dialog();
    expect(within(asked).getByTestId("leave-unsaved").textContent).toBe("Heading: Not saved");
    const copied = vi.spyOn(navigator.clipboard, "writeText").mockResolvedValue();
    fireEvent.click(within(asked).getByRole("button", { name: "Copy what isn't saved" }));
    await waitFor(() => expect(copied).toHaveBeenCalledWith("Hello there\n\nHeading: Hello there"));
    fireEvent.click(within(asked).getByRole("button", { name: "Keep editing" }));
    cms.onWrite = null;
    type(back, "Hello there", "Hello there!");
    await waitFor(() => expect(cms.heading(ID)).toBe("Hello there!"));
  });

  it("opens a conflict in the editor, with theirs and yours, where Keep yours saves what was typed", async () => {
    const cms = new Cms();
    const { router, iframe } = await start(cms);
    fromSite(iframe, edit("start", "Hello"));
    fromSite(iframe, edit("input", "Mine"));
    cms.theirs(ID, "Theirs");
    fromSite(iframe, edit("commit", "Mine"));
    fireEvent.click(await screen.findByRole("button", { name: "Resolve Heading in the editor" }));
    await waitFor(() => expect(location(router).pathname).toBe(`/entries/${ID}`));
    await screen.findByTestId("entry-editor");
    expect(screen.queryByTestId("leave-dialog")).toBeNull();
    expect(cms.heading(ID)).toBe("Theirs");
    fireEvent.click(await screen.findByRole("button", { name: "Keep yours" }));
    await waitFor(() => expect(cms.heading(ID)).toBe("Mine"));
  });

  it("keeps an unsaved edit past its page: the bar names it, Go back returns to it in the same session", async () => {
    const cms = new Cms();
    cms.onWrite = (id) => (id === ID ? tooLong() : undefined);
    const { router, iframe, fake } = await start(cms);
    type(iframe, "Hello", "Hello, far too long");
    await waitFor(() => expect(writesOf(fake)).toHaveLength(1));
    await follow(iframe, "/news/elsewhere", ARTICLE2);
    const kept = await screen.findByTestId("fs-kept");
    expect(kept.textContent).toContain("Unsaved edit on Hello, far too long");
    expect(status()).toContain("Unsaved edit on Hello, far too long");
    // The page shown has nothing waiting itself, and the one left keeps its lease.
    expect(screen.queryByTestId("fs-resolve")).toBeNull();
    expect(released(fake)).toBe(0);
    expect(await axeViolations()).toEqual([]);
    // The bar folded: the handle says so.
    press("Fold the preview bar");
    expect(screen.getByTestId("fs-unfold").getAttribute("aria-label")).toBe("Show the preview bar (Unsaved edit on Hello, far too long)");
    expect(screen.getByTestId("fs-unfold").getAttribute("data-waiting")).toBe("true");
    expect(status()).toContain("Unsaved edit on Hello, far too long");
    expect(await axeViolations()).toEqual([]);
    fireEvent.click(screen.getByTestId("fs-unfold"));
    fireEvent.click(screen.getByRole("button", { name: "Go back to Hello, far too long" }));
    await waitFor(() => expect(search(router)["path"]).toBe("/news/hello"));
    // The frame walked away from the page its link names: it is loaded again (a new frame), not left where it was.
    await waitFor(() => expect(screen.getByTestId("preview-frame")).not.toBe(iframe));
    const back = await frame();
    await follow(back, "/news/hello", ID);
    await waitFor(() => expect(screen.queryByTestId("fs-kept")).toBeNull());
    // Its text is drawn on the page again and what it needs is offered; typing goes on from it.
    expect(screen.getByTestId("fs-title").textContent).toBe("Hello, far too long");
    expect(screen.getByRole("button", { name: "Resolve Heading in the editor" })).toBeTruthy();
    await waitFor(() => expect(patches(back).at(-1)).toMatchObject({ entry: ID, previous: "Hello", value: "Hello, far too long" }));
    cms.onWrite = null;
    type(back, "Hello, far too long", "Hi");
    await waitFor(() => expect(cms.heading(ID)).toBe("Hi"));
    await waitFor(() => expect(screen.getByTestId("fs-saving").textContent).toBe("Saved"));
    expect(released(fake)).toBe(0);
  });

  it("keeps the frame when its own navigation brings the address back to the page its link names", async () => {
    const { iframe, router } = await start(new Cms());
    await follow(iframe, "/news/elsewhere", ARTICLE2);
    await follow(iframe, "/news/hello", ID);
    expect(search(router)["path"]).toBe("/news/hello");
    expect(screen.getByTestId("preview-frame")).toBe(iframe);
  });

  it("finds the kept edit when its page is reached by a link too: one session for it, never two", async () => {
    const cms = new Cms();
    cms.onWrite = (id) => (id === ID ? tooLong() : undefined);
    const { iframe, fake } = await start(cms);
    type(iframe, "Hello", "Hello, far too long");
    await follow(iframe, "/news/elsewhere", ARTICLE2);
    await screen.findByTestId("fs-kept");
    await follow(iframe, "/news/hello", ID);
    await waitFor(() => expect(screen.queryByTestId("fs-kept")).toBeNull());
    expect(screen.getByTestId("fs-title").textContent).toBe("Hello, far too long");
    expect(screen.getByTestId("fs-resolve")).toBeTruthy();
    // One lease taken, by the one session.
    expect(fake.calls.filter((c) => pathOf(c).endsWith("/leases") && JSON.stringify([c.path, c.body ?? null]).includes(ID))).toHaveLength(1);
  });

  it("discards a kept edit from the bar: nothing is sent, its lease is released and the focus stays on the bar", async () => {
    const cms = new Cms();
    cms.onWrite = (id) => (id === ID ? tooLong() : undefined);
    const { router, iframe, fake } = await start(cms);
    type(iframe, "Hello", "Hello, far too long");
    await follow(iframe, "/news/elsewhere", ARTICLE2);
    const discard = await screen.findByRole("button", { name: "Discard the edit on Hello, far too long" });
    const before = writesOf(fake).length;
    discard.focus();
    fireEvent.click(discard);
    await waitFor(() => expect(screen.queryByTestId("fs-kept")).toBeNull());
    await waitFor(() => expect(released(fake)).toBe(1));
    expect(screen.getByTestId("fs-bar").contains(document.activeElement)).toBe(true);
    press("Exit");
    await waitFor(() => expect(location(router).pathname).toBe("/"));
    expect(screen.queryByTestId("leave-dialog")).toBeNull();
    expect(writesOf(fake)).toHaveLength(before);
  });

  it("keeps several, asks about them all, and lets go of one whose save arrives later", async () => {
    const cms = new Cms();
    cms.onWrite = offline;
    const { router, iframe, fake } = await start(cms);
    type(iframe, "Hello", "First");
    await follow(iframe, "/news/elsewhere", ARTICLE2);
    await screen.findByTestId("fs-kept");
    type(iframe, "Elsewhere", "Second", ARTICLE2);
    await waitFor(() => expect(writesOf(fake, ARTICLE2).length).toBeGreaterThan(0));
    fromSite(iframe, ready("/nowhere"));
    await waitFor(() => expect(screen.getAllByTestId("fs-kept").map((k) => k.querySelector(".fs-kept-text")!.textContent)).toEqual(["Unsaved edit on First", "Unsaved edit on Second"]));
    cms.onWrite = (id) => (id === ARTICLE2 ? tooLong() : undefined);
    // The connection is back: the first is saved and closes, its lease with it; the second is refused, and waits.
    act(() => void window.dispatchEvent(new Event("online")));
    await waitFor(() => expect(screen.getAllByTestId("fs-kept")).toHaveLength(1));
    expect(cms.heading(ID)).toBe("First");
    await waitFor(() => expect(released(fake)).toBe(1));
    expect(released(fake, ARTICLE2)).toBe(0);
    press("Exit");
    const asked = await dialog();
    expect(asked.textContent).toContain("Second");
    expect(asked.textContent).not.toContain("First");
    fireEvent.click(within(asked).getByRole("button", { name: "Discard and leave" }));
    await waitFor(() => expect(location(router).pathname).toBe("/"));
  });

  it("Edit on one page asks about an edit kept from another, and hands neither over when the person stays", async () => {
    const cms = new Cms();
    cms.onWrite = tooLong;
    const { router, iframe } = await start(cms);
    type(iframe, "Hello", "First, too long");
    await follow(iframe, "/news/elsewhere", ARTICLE2);
    await screen.findByTestId("fs-kept");
    type(iframe, "Elsewhere", "Second, too long", ARTICLE2);
    await waitFor(() => expect(screen.getByTestId("fs-resolve")).toBeTruthy());
    press("Edit");
    const asked = await dialog();
    expect(asked.textContent).toContain("First, too long");
    expect(asked.textContent).not.toContain("Second, too long");
    fireEvent.click(within(asked).getByRole("button", { name: "Keep editing" }));
    await waitFor(() => expect(screen.queryByTestId("leave-dialog")).toBeNull());
    expect(location(router).pathname).toBe("/preview");
    expect(screen.getByTestId("fs-kept")).toBeTruthy();
    press("Edit");
    fireEvent.click(within(await dialog()).getByRole("button", { name: "Discard and leave" }));
    await waitFor(() => expect(location(router).pathname).toBe(`/entries/${ARTICLE2}`));
    await screen.findByTestId("entry-editor");
    expect(screen.getByRole<HTMLInputElement>("textbox", { name: /Heading/ }).value).toBe("Second, too long");
  });

  it("offers Try again for a save that didn't arrive, saying so once", async () => {
    const cms = new Cms();
    cms.onWrite = offline;
    const { iframe } = await start(cms);
    type(iframe, "Hello", "Hello there");
    const retry = await screen.findByTestId("fs-retry");
    expect(status()).toBe("Not saved");
    press("Fold the preview bar");
    expect(screen.getByTestId("fs-unfold").getAttribute("aria-label")).toBe("Show the preview bar (Not saved)");
    fireEvent.click(screen.getByTestId("fs-unfold"));
    cms.onWrite = null;
    expect(retry).toBeTruthy();
    fireEvent.click(screen.getByTestId("fs-retry"));
    await waitFor(() => expect(cms.heading(ID)).toBe("Hello there"));
    await waitFor(() => expect(status()).toBe(""));
  });

  it("an edit of what the page shows after someone else saved is based on it, not a conflict", async () => {
    const cms = new Cms();
    const { iframe, fake } = await start(cms);
    // Kari saved, the site followed (the page shows it), and the person types there at once.
    cms.theirs(ID, "Kari's heading");
    type(iframe, "Kari's heading", "Kari's better heading");
    await waitFor(() => expect(cms.heading(ID)).toBe("Kari's better heading"));
    await waitFor(() => expect(screen.getByTestId("fs-saving").textContent).toBe("Saved"));
    expect(screen.queryByTestId("fs-resolve")).toBeNull();
    expect(headings(fake).at(-1)).toBe("Kari's better heading");
  });

  it("reads the draft again on the editor's interval and as a page loads, without dropping what is typed", async () => {
    const cms = new Cms();
    const { iframe, fake } = await start(cms);
    cms.theirs(ID, "Second");
    await later();
    await waitFor(() => expect(screen.getByTestId("fs-title").textContent).toBe("Second"));
    cms.theirs(ID, "Third");
    const before = reads(fake);
    fromSite(iframe, ready("/news/hello"));
    await waitFor(() => expect(screen.getByTestId("fs-title").textContent).toBe("Third"));
    expect(reads(fake)).toBeGreaterThan(before);
    // While the person types, Kari saves again: the text being typed stays, and nothing goes over Kari's unseen.
    fromSite(iframe, edit("start", "Third"));
    await waitFor(() => expect(screen.getByTestId("fs-editing")).toBeTruthy());
    cms.theirs(ID, "Fourth");
    await later();
    fromSite(iframe, edit("input", "Mine"));
    // The page keeps what is typed there (no patch over it); the draft stays Kari's, and the two are a conflict.
    expect(patches(iframe).every((p) => p.value !== "Fourth")).toBe(true);
    fromSite(iframe, edit("commit", "Mine"));
    expect(await screen.findByTestId("fs-resolve")).toBeTruthy();
    expect(cms.heading(ID)).toBe("Fourth");
    press("Exit");
    const asked = await dialog();
    expect(asked.textContent).toContain("Heading");
  });

  it("says who is editing the page while someone else holds its lease, and takes edits once it ends", async () => {
    const cms = new Cms([kari]);
    const fake = host({ cms });
    open(fake, at("/news/hello"));
    const iframe = await frame();
    fromSite(iframe, ready("/news/hello"));
    expect((await screen.findByTestId("fs-held-by")).textContent).toBe("Kari is editing this page");
    expect(status()).toBe("Kari is editing this page");
    type(iframe, "Hello", "Nope");
    cms.setLeases(ID, []);
    await later();
    await waitFor(() => expect(screen.queryByTestId("fs-held-by")).toBeNull());
    await fieldsFor(iframe, ID);
    type(iframe, "Hello", "Mine now");
    await waitFor(() => expect(cms.heading(ID)).toBe("Mine now"));
    expect(headings(fake)).toEqual(["Mine now"]);
  });

  it("says it when the lease turns out to be someone else's as the edit starts, and clears it when that ends", async () => {
    const cms = new Cms();
    cms.lease = { entry: ID, locale: "en", changeset: CS, held: false, lease: kari, takenOver: false, renewAfter: 0.05 };
    const { iframe } = await start(cms);
    fromSite(iframe, edit("start", "Hello"));
    expect((await screen.findByTestId("fs-held-by")).textContent).toBe("Kari is editing this page");
    cms.lease = null;
    await waitFor(() => expect(screen.queryByTestId("fs-held-by")).toBeNull());
    await fieldsFor(iframe, ID);
  });

  it("says these in Norwegian", async () => {
    const cms = new Cms();
    cms.onWrite = (id) => (id === ID ? tooLong() : undefined);
    render(
      <FakeAdmin services={servicesFor(host({ cms }), { previewUrl: PREVIEW, browserLanguages: ["nb-NO"] })} queries={testQueryClient()}>
        <RouterProvider router={memoryRouter(at("/news/hello"))} />
      </FakeAdmin>,
    );
    const iframe = await frame();
    fromSite(iframe, ready("/news/hello"));
    await fieldsFor(iframe, ID);
    type(iframe, "Hello", "Hei på deg");
    expect((await screen.findByTestId("fs-resolve")).textContent).toBe("Løs Heading i redigeringen");
    cms.setLeases(ARTICLE2, [kari]);
    fromSite(iframe, ready("/news/elsewhere"));
    expect((await screen.findByTestId("fs-kept")).textContent).toContain("Ulagret endring på Hei på deg");
    expect((await screen.findByTestId("fs-held-by")).textContent).toBe("Kari redigerer denne siden");
    expect(await axeViolations()).toEqual([]);
  });
});

describe("the entry points", () => {
  it("opens from the editor's preview toolbar at the page it shows, and Exit comes back to the form", async () => {
    const router = open(host(), `/admin/entries/${ID}?locale=en`);
    await screen.findByTestId("entry-editor");
    const iframe = await frame();
    fromSite(iframe, ready("/news/hello"));
    fireEvent.click(await screen.findByRole("button", { name: "Show the preview full screen" }));
    await waitFor(() => expect(location(router).pathname).toBe("/preview"));
    expect(search(router)).toMatchObject({ site: "main", layer: "shared", path: "/news/hello", locale: "en", from: `/entries/${ID}?locale=en` });
    await screen.findByTestId("full-screen");
    fireEvent.click(screen.getByRole("button", { name: "Exit" }));
    await waitFor(() => expect(location(router).pathname).toBe(`/entries/${ID}`));
    expect(search(router)["locale"]).toBe("en");
  });

  it("reads only a path under the admin as where to come back to", () => {
    expect(adminReturnPath("/changesets/x?y=1")).toBe("/changesets/x?y=1");
    for (const bad of ["//evil.example.net/x", "https://evil.example.net", "/preview?site=main", "\\\\x", 3]) expect(adminReturnPath(bad)).toBeNull();
    expect(readFullScreenSearch({ site: "main", layer: "shared", path: "news", from: "//x" })).toEqual({ site: "main", layer: "shared", path: "/news" });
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
