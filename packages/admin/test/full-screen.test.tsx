// The full-screen preview (M22-A, docs/spec/13-admin.md#full-screen-m22-a) on the fake host: `/admin/preview` with the
// site, layer, path and locale in the address; the pane's frame (its token for the layer, the tab's slot, the admin's
// origin) at the window's size with nothing else of the admin; the bar (layer, locale, title and path, devices, Reload,
// Edit, Open in a new tab, Exit last) that takes the focus first and folds to a handle remembered per browser; a page
// the person goes to in the frame replaces the address's path; Exit goes back where it was opened from, else Home; the
// page's entry gets an editor session without a form that takes edits from the page; a region of another entry offers
// Edit {title}; the entry points (the editor's preview toolbar, a changeset's page, the tree's menu); and pointing
// (`aronia:point`) on the channel and the frame. The page holds no rule.
import { RouterProvider } from "@tanstack/react-router";
import { act, cleanup, fireEvent, render, screen, waitFor, within } from "@testing-library/react";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { useMemo, useState } from "react";
import { accessOf, axeViolations, fakeHost, servicesFor, type Call, type Json } from "./harness.js";
import { FakeAdmin, testQueryClient } from "../testing/fakeHost.js";
import { memoryRouter } from "../src/router.js";
import { PreviewChannel, readPreviewMessage, type FocusRequest } from "../src/editor/preview/link.js";
import { usePreviewFrame } from "../src/editor/preview/frame.js";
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

function host(options: { leases?: Json[]; operations?: string[]; leaseAnswer?: Promise<Json>; tokenWait?: Promise<void> } = {}) {
  let revision = 2;
  let heading = "Hello";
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
    if (path === `${BASE}/entries/${ID}` && call.method === "PATCH") {
      const set = (call.body as { set?: { heading?: string } }).set ?? {};
      if (set.heading !== undefined) heading = set.heading;
      revision++;
      const page = article(ID, heading, "/news/hello") as { [key: string]: Json };
      return { status: 200, body: { entry: { ...page, sys: { ...(page["sys"] as object), revision } }, warnings: [] } };
    }
    if (path === `${BASE}/entries/${ID}` && call.method === "GET") return { status: 200, body: article(ID, heading, "/news/hello", options.leases ?? []) };
    if (path === `${BASE}/entries/${ARTICLE2}` && call.method === "GET") return { status: 200, body: article(ARTICLE2, "Elsewhere", "/news/elsewhere") };
    if (path === `${BASE}/entries/${AUTHOR}` && call.method === "GET") return { status: 200, body: author() };
    if (path.endsWith("/leases") && options.leaseAnswer) return { status: 200, body: await options.leaseAnswer };
    if (path.endsWith("/leases")) return { status: 200, body: { entry: ID, locale: "en", changeset: null, held: true, lease: null, takenOver: false, renewAfter: 30 } };
    if (path.endsWith("/leases/release")) return { status: 200, body: { released: true } };
    if (path.endsWith("/events")) return { status: 200, body: { items: [], next: null } };
    if (path.endsWith("/references")) return { status: 200, body: { items: [], next: null } };
    if (path === `${BASE}/changesets/${CS}` && call.method === "GET") {
      return { status: 200, body: { id: CS, title: "Spring campaign", description: null, state: "open", kind: "named", owner: { kind: "user", id: "ola@example.com", client: null, name: "Ola Nordmann" }, createdAt: "2026-11-29T08:00:00Z", updatedAt: "2026-11-29T08:00:00Z", entries: [], changes: 1, conflicts: 0, contentHash: "sha256:one", version: 1, publishAt: null, publishedAt: null, review: { state: "none", required: 0, approvals: [], rejected: null, approved: false, approvalStale: false, approvalPath: `/admin/changesets/${CS}`, history: [], authors: [] } } };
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

function open(fake: ReturnType<typeof fakeHost>, path: string) {
  const router = memoryRouter(path);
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

const ready = (path: string, features = ["stega", "patch", "edit", "point"]): Json => ({ type: "aronia:ready", version: 2, path, features });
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
    expect(fake.calls.find((c) => pathOf(c) === `${BASE}/preview-tokens`)?.body).toEqual({ site: "main", changesets: [CS] });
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
    fromSite(iframe, { type: "aronia:focus", version: 2, entry: AUTHOR, locale: "en", path: "name" });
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
  const edit = (phase: string, value: string): Json => ({ type: "aronia:edit", version: 2, entry: ID, locale: "en", path: "heading", value, phase });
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
    expect(posted).toEqual([{ type: "aronia:point", version: 2, on: true }]);
    channel.ready(["point"]);
    expect(posted.at(-1)).toEqual({ type: "aronia:point", version: 2, on: true });
    // A frame that goes and a new one (a Reload): still pointing, asked again once its overlay says it points.
    channel.attach(null);
    channel.attach(iframe);
    expect(channel.pointing).toBe(true);
    posted.length = 0;
    expect(channel.ready(["point"])).toBe(false);
    expect(posted).toEqual([{ type: "aronia:point", version: 2, on: true }]);
    expect(channel.takePoint()).toBe(true);
    expect(channel.pointing).toBe(false);
    expect(channel.takePoint()).toBe(false);
    channel.point(true);
    channel.point(false);
    expect(posted.at(-1)).toEqual({ type: "aronia:point", version: 2, on: false });
    expect(readPreviewMessage({ type: "aronia:point", version: 2, on: false })).toEqual({ kind: "point", on: false });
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
    expect(siteOf(iframe).postMessage).toHaveBeenCalledWith({ type: "aronia:point", version: 2, on: true }, SITE_ORIGIN);
    fromSite(iframe, { type: "aronia:focus", version: 2, entry: ID, locale: "en", path: "heading" });
    expect(onPoint).toHaveBeenCalledWith({ entry: ID, locale: "en", path: "heading" });
    expect(onFocus).not.toHaveBeenCalled();
    // Pointing ended with the region: the next click is a focus again.
    fromSite(iframe, { type: "aronia:focus", version: 2, entry: AUTHOR, locale: "en", path: "name" });
    expect(onFocus).toHaveBeenCalledWith({ entry: AUTHOR, locale: "en", path: "name" });
    // Escape in the page ends it: the pointer hears null.
    fireEvent.click(screen.getByRole("button", { name: "Point" }));
    fromSite(iframe, { type: "aronia:point", version: 2, on: false });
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
    expect(siteOf(second).postMessage).toHaveBeenCalledWith({ type: "aronia:point", version: 2, on: true }, SITE_ORIGIN);
    expect(onPoint).not.toHaveBeenCalled();
    // The page there now, without pointing: it ends, and the pointer hears it.
    fromSite(second, ready("/news/hello", ["stega", "patch", "edit"]));
    expect(onPoint).toHaveBeenLastCalledWith(null);
  });
});
