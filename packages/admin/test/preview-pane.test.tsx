// The preview pane beside the entry editor (M13-B) against the fake host: the site in an iframe through a preview token
// for the form's layer, opened at the entry's page with the admin's origin in the link; a region clicked there focuses
// its field (another locale's form opened at it), a field focused here outlines its regions there, both only with the
// preview route's origin and the protocol's version; an entry without a page offers the pages that use it; a page the
// person navigates to inside the frame is resolved in the token's stack and the editor follows it, the frame kept. On a wide
// screen it is the Canvas layout's main area beside the inspector; narrower, or translating, it is a sheet the header's
// Preview opens. The site is drawn at a device's width and scaled to fit. The pane holds no rule: the token, the site
// and the core decide.
import { PREVIEW_PROTOCOL_VERSION } from "@aronia-cms/preview/protocol";
import { act, cleanup, fireEvent, screen, waitFor, within } from "@testing-library/react";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { accessOf, axeViolations, fakeHost, renderAt, type Call, type Json } from "./harness.js";
import { markTarget } from "../src/editor/EntryEditor.js";
import { writeWorkingIn } from "../src/model/workingIn.js";
import { focusTarget } from "../src/editor/focusTarget.js";
import { PreviewChannel, previewLink, SLOT_CLAIM_MS, SLOT_SETTLE_MS, SLOT_STORAGE_KEY, TAB_SLOT, TabSlot, tabSlot, type SlotChannel, type SlotPage } from "../src/editor/preview/link.js";

const BASE = "/api/authoring/v1";
const ID = "0195f3b0-1a2b-7c3d-8e4f-5a6b7c8d9e77";
const AUTHOR = "0195f3b0-1a2b-7c3d-8e4f-5a6b7c8d9e99";
const ARTICLE2 = "0195f3b0-1a2b-7c3d-8e4f-5a6b7c8d9e55";
const NOTICE = "0195f3b0-1a2b-7c3d-8e4f-5a6b7c8d9e33";
const ARTICLE3 = "0195f3b0-1a2b-7c3d-8e4f-5a6b7c8d9e44";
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
        { key: "contact", kind: "text", format: "email", label: "Contact", localized: true, nullable: true },
        { key: "author", kind: "ref", targets: ["author"], label: "Author", nullable: true },
        { key: "sections", kind: "components", components: ["hero"], label: "Sections", localized: true, default: [] },
      ],
    },
    { key: "author", kind: "entry", name: "Author", label: "Author", titleField: "name", fields: [{ key: "name", kind: "text", label: "Name", required: true }] },
    { key: "notice", kind: "entry", name: "Notice", label: "Notice", localized: true, titleField: "text", fields: [{ key: "text", kind: "text", label: "Text", required: true, localized: true }] },
    { key: "hero", kind: "component", name: "Hero", label: "Hero", titleField: "headline", fields: [{ key: "headline", kind: "text", label: "Headline", required: true }] },
  ],
  objects: [],
  enums: [],
  labels: {},
};

const operations = ["access.mine", "entries.find", "entries.get", "entries.update", "entries.whereUsed", "drafts.lease", "preview.createToken", "schema.get", "sites.list", "sites.tree"];

function article(locale: string): Json {
  return {
    id: ID,
    type: "article",
    locale,
    sys: {
      site: "main",
      version: null,
      revision: 2,
      status: "published",
      title: locale === "nb" ? "Hei" : "Hello",
      url: locale === "nb" ? "/nb/news/hei" : "/news/hello",
      locales: ["en", "nb"],
      createdAt: "2026-11-01T08:00:00Z",
      updatedAt: "2026-11-29T09:00:00Z",
      publishedAt: "2026-11-02T08:00:00Z",
      firstPublishedAt: "2026-11-02T08:00:00Z",
      parent: null,
      leases: [],
    },
    fields: {
      slug: locale === "nb" ? "hei" : "hello",
      heading: locale === "nb" ? "Hei" : "Hello",
      summary: null,
      contact: null,
      author: null,
      sections: [{ key: "a1", type: "hero", sys: { ref: null }, fields: { headline: "Welcome" } }],
    },
  };
}

function elsewhere(): Json {
  const page = article("en") as { [key: string]: Json };
  const sys = page["sys"] as { [key: string]: Json };
  return { ...page, id: ARTICLE2, sys: { ...sys, title: "Elsewhere", url: "/news/elsewhere", locales: ["en"] }, fields: { slug: "elsewhere", heading: "Elsewhere", summary: null, author: null, sections: [] } };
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

function notice(locale: string): Json {
  return {
    id: NOTICE,
    type: "notice",
    locale,
    sys: { site: null, version: null, revision: 1, status: "published", title: "Notice", url: null, locales: ["en", "nb"], createdAt: "2026-11-01T08:00:00Z", updatedAt: "2026-11-29T09:00:00Z", publishedAt: null, firstPublishedAt: null, parent: null, leases: [] },
    fields: { text: "Notice" },
  };
}

function host(options: { uses?: Json[]; hold?: Promise<void>; refuse?: () => boolean; operations?: string[]; closed?: string; hostPerLocale?: boolean } = {}) {
  let written: { [key: string]: Json } = {};
  let revision = 2;
  let closedReads = 0;
  return fakeHost(async (call) => {
    const path = pathOf(call);
    if (path === `${BASE}/entries/${ID}` && call.method === "PATCH") {
      if (options.refuse?.()) {
        return { status: 409, body: { type: "about:blank", title: "Conflict", status: 409, code: "conflict", reason: "draftLeased", detail: "Someone else is editing this.", errors: [{ pointer: "/set/heading", code: "draftLeased", message: "Kari is editing this." }] } };
      }
      written = { ...written, ...((call.body as { set?: { [key: string]: Json } }).set ?? {}) };
      revision++;
      const page = article("en") as { [key: string]: Json };
      return { status: 200, body: { entry: { ...page, sys: { ...(page["sys"] as object), revision }, fields: { ...(page["fields"] as object), ...written } }, warnings: [] } };
    }
    // The Query API, resolving a path in the preview token's stack.
    if (path === "/api/query/v1/sites/main/resolve") {
      const at = url(call).searchParams.get("path");
      const found = at === "/news/elsewhere" ? { id: ARTICLE2, locale: "en" } : at === "/news/hello" ? { id: ID, locale: "en" } : at === "/nb/news/hei" ? { id: ID, locale: "nb" } : null;
      if (found === null) return { status: 404, body: { type: "about:blank", title: "Not found", status: 404, code: "not_found", reason: "route" } };
      return { status: 200, body: { kind: "entry", entry: { id: found.id, type: "article", locale: found.locale, sys: {}, fields: {} }, route: { site: "main", locale: found.locale, path: at }, breadcrumbs: [], meta: { cacheTags: [] } } };
    }
    if (path === `${BASE}/entries/${ARTICLE2}` && call.method === "GET") {
      await options.hold;
      return { status: 200, body: elsewhere() };
    }
    if (options.hostPerLocale && path === `${BASE}/sites`) {
      return { status: 200, body: { items: [{ id: "main", locales: ["en", "nb"], defaultLocale: "en", urlStrategy: "hostPerLocale", origin: "https://www.example.com", aliases: [], indexable: true, localeOrigins: {} }] } };
    }
    if (path === `${BASE}/access`) return { status: 200, body: accessOf({ operations: options.operations ?? operations }) };
    if (path === `${BASE}/schema`) return { status: 200, body: { hash: "h", applied: true, appliedHash: "h", manifest } };
    if (path === `${BASE}/entries/${ID}` && call.method === "GET") return { status: 200, body: article(url(call).searchParams.get("locale") ?? "en") };
    if (path === `${BASE}/entries/${AUTHOR}` && call.method === "GET") return { status: 200, body: author() };
    if (path === `${BASE}/entries/${NOTICE}` && call.method === "GET") return { status: 200, body: notice(url(call).searchParams.get("locale") ?? "en") };
    if (path.endsWith("/leases")) return { status: 200, body: { entry: ID, locale: "en", changeset: null, held: true, lease: null, takenOver: false, renewAfter: 30 } };
    if (path.endsWith("/leases/release")) return { status: 200, body: { released: true } };
    if (path.endsWith("/events")) return { status: 200, body: { items: [], next: null } };
    if (path === `${BASE}/entries/${AUTHOR}/references` || path === `${BASE}/entries/${NOTICE}/references`) {
      // As the core answers: the layer's references only (another changeset's drafts are left out).
      const layer = new URL(call.path, "https://cms.example.com").searchParams.get("changeset");
      const items = (options.uses ?? []).filter((u) => {
        const changeset = (u as { changeset: string | null }).changeset;
        return changeset === null || changeset === layer;
      });
      return { status: 200, body: { items, next: null } };
    }
    // A changeset published while the person works in it: open when the tab takes it up, published when read again,
    // and no preview token for it.
    if (options.closed && path === `${BASE}/changesets/${options.closed}`) {
      const state = closedReads++ === 0 ? "open" : "published";
      return { status: 200, body: { id: options.closed, title: "Spring campaign", description: null, state, kind: "manual", owner: { kind: "user", id: "ola@example.com", client: null, name: "Ola Nordmann" }, createdAt: "2026-11-29T08:00:00Z", updatedAt: "2026-11-29T08:00:00Z", entries: [], changes: 0 } };
    }
    if (options.closed && path === `${BASE}/preview-tokens` && JSON.stringify(call.body).includes(options.closed)) {
      return { status: 409, body: { type: "about:blank", title: "Not open", status: 409, code: "conflict", reason: "changesetNotOpen", detail: "The changeset isn't open for this." } };
    }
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

function viewport(width: number) {
  (window as unknown as { happyDOM: { setViewport(v: { width: number; height: number }): void } }).happyDOM.setViewport({ width, height: 900 });
}

beforeEach(() => viewport(1440));
afterEach(() => {
  cleanup();
  sessionStorage.clear();
  localStorage.clear();
});

async function open(fake: ReturnType<typeof fakeHost>, path = `/admin/entries/${ID}?locale=en`, languages?: string[]) {
  const { router } = renderAt(path, fake, { previewUrl: PREVIEW, ...(languages ? { browserLanguages: languages } : {}) });
  await screen.findByTestId("entry-editor");
  return router;
}

// happy-dom loads no page into the iframe (`disableIframePageLoading`), so it has no window: each test gives it one
// that records what the pane posts, and messages "from the site" name it as their source.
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

/** A message from the site in the frame; `aronia:focus` follows a click there (the frame has the focus) unless `gesture: false`. */
function fromSite(iframe: HTMLIFrameElement, data: Json, origin = SITE_ORIGIN, source: unknown = siteOf(iframe), gesture = true) {
  act(() => {
    if (gesture && ((data as { type?: unknown }).type === "aronia:focus" || (data as { type?: unknown }).type === "aronia:edit")) iframe.focus();
    window.dispatchEvent(new MessageEvent("message", { data, origin, source: source as Window }));
  });
}

describe("the preview pane", () => {
  it("shows the site beside the form through a shared-drafts token, at the entry's page, naming the admin's origin", async () => {
    const fake = host();
    await open(fake);
    expect(screen.getByTestId("entry-editor").getAttribute("data-layout")).toBe("canvas");
    const iframe = await frame();
    const src = new URL(iframe.src);
    expect(src.origin).toBe(SITE_ORIGIN);
    expect(src.pathname).toBe("/__aronia/preview");
    expect(src.searchParams.get("path")).toBe("/news/hello");
    // M14-A: the tab's slot, so another admin tab previewing another layer on the same site keeps its own token.
    const [tokenPart, adminPart, slotPart] = src.hash.split("&");
    expect(tokenPart).toBe("#token=arp_abcdefghijklmnop");
    expect(adminPart).toBe(`admin=${encodeURIComponent(window.location.origin)}`);
    expect(slotPart).toMatch(/^slot=[A-Za-z0-9]{12}$/);
    expect(iframe.title).toBe("Preview of Hello");
    expect(iframe.getAttribute("referrerpolicy")).toBe("no-referrer");
    expect(iframe.getAttribute("sandbox")).toBe("allow-scripts allow-same-origin allow-forms allow-popups allow-popups-to-escape-sandbox");
    const created = fake.calls.find((c) => pathOf(c) === `${BASE}/preview-tokens`);
    expect(created?.body).toEqual({ site: "main", shared: true, language: "en" });
    // The inspector's tabs: the form, problems and the entry's details; the preview's controls are labelled.
    const inspector = screen.getByRole("tablist", { name: "Fields, problems and details" });
    expect(within(inspector).getAllByRole("tab").map((t) => t.textContent)).toEqual(["Fields", "Problems", "Details"]);
    const toolbar = screen.getByRole("toolbar", { name: "Preview controls" });
    const widths = within(toolbar).getByRole("radiogroup", { name: "Width" });
    expect(within(widths).getAllByRole("radio").map((r) => r.getAttribute("aria-label"))).toEqual(["Desktop", "Tablet", "Phone"]);
    for (const name of ["Reload the preview", "Open the preview in a new tab"]) expect(within(toolbar).getByRole("button", { name })).toBeTruthy();
    // The preview is the main area: no Preview button to open it, and not a dialog.
    expect(screen.queryByTestId("editor-preview-open")).toBeNull();
    expect(screen.getByTestId("editor-canvas").getAttribute("role")).toBeNull();
    expect(await axeViolations()).toEqual([]);
  });

  it("opens the collapsed item a region's field is in, and focuses the field", async () => {
    const fake = host();
    await open(fake);
    const iframe = await frame();
    await screen.findByRole("textbox", { name: /Headline/ });
    fireEvent.click(screen.getByRole("button", { name: /^Collapse/ }));
    await waitFor(() => expect(screen.queryByRole("textbox", { name: /Headline/ })).toBeNull());
    fromSite(iframe, { type: "aronia:focus", version: PREVIEW_PROTOCOL_VERSION, entry: ID, locale: "en", path: "sections[k:a1].headline" });
    await waitFor(() => expect(document.activeElement).toBe(screen.getByRole("textbox", { name: /Headline/ })));
  });

  it("focuses the field a region names, opening another locale's form at it, and ignores other origins and versions", async () => {
    const fake = host();
    await open(fake);
    const iframe = await frame();
    const headline = await screen.findByRole("textbox", { name: /Headline/ });
    fromSite(iframe, { type: "aronia:focus", version: PREVIEW_PROTOCOL_VERSION, entry: ID, locale: "en", path: "sections[k:a1].headline" }, "https://evil.example.net");
    fromSite(iframe, { type: "aronia:focus", version: 1, entry: ID, locale: "en", path: "sections[k:a1].headline" });
    fromSite(iframe, { type: "aronia:focus", version: PREVIEW_PROTOCOL_VERSION, entry: ID, locale: "en", path: "sections[k:a1].headline" }, SITE_ORIGIN, window);
    await new Promise((r) => setTimeout(r, 50));
    expect(document.activeElement).not.toBe(headline);
    fromSite(iframe, { type: "aronia:focus", version: PREVIEW_PROTOCOL_VERSION, entry: ID, locale: "en", path: "sections[k:a1].headline" });
    await waitFor(() => expect(document.activeElement).toBe(headline));
    // A field the form shows inside another: the closest one (a path the form has no row for).
    fromSite(iframe, { type: "aronia:focus", version: PREVIEW_PROTOCOL_VERSION, entry: ID, locale: "en", path: "heading.missing" });
    await waitFor(() => expect(document.activeElement).toBe(screen.getByRole("textbox", { name: /^Heading/ })), { timeout: 3000 });
    // Another locale: its form opens with the field.
    fromSite(iframe, { type: "aronia:focus", version: PREVIEW_PROTOCOL_VERSION, entry: ID, locale: "nb", path: "heading" });
    await waitFor(() => expect(fake.calls.some((c) => pathOf(c) === `${BASE}/entries/${ID}` && url(c).searchParams.get("locale") === "nb")).toBe(true));
    await waitFor(() => expect((document.activeElement as HTMLInputElement | null)?.value).toBe("Hei"));
    // And it keeps it: the shell's move to a new page's main heading leaves a form opened at a field alone.
    await new Promise((r) => setTimeout(r, 700));
    expect((document.activeElement as HTMLInputElement | null)?.value).toBe("Hei");
  });

  it("lands focus on a group editor's group, rich text's text, else the first control that takes it", () => {
    const row = document.createElement("div");
    row.innerHTML = '<span class="field-label">Authors</span><div role="group" class="field-group"><ul><li><button disabled>Move up</button><button>Move down</button></li></ul></div>';
    const group = focusTarget(row);
    expect(group.getAttribute("role")).toBe("group");
    expect(group.tabIndex).toBe(-1);
    row.innerHTML = '<label>Version</label><button disabled>Clear</button><input value="1.0">';
    expect(focusTarget(row).tagName).toBe("INPUT");
    row.innerHTML = '<div role="group" class="field-group"><div class="ProseMirror" contenteditable="true"></div></div>';
    expect(focusTarget(row).className).toBe("ProseMirror");
    // A list of components: its group, not the first item's rich text.
    row.innerHTML =
      '<span class="field-label">Items</span><div role="group" class="field-group"><ol><li><div class="form-field"><div class="ProseMirror" contenteditable="true"></div></div></li></ol></div>';
    expect(focusTarget(row).getAttribute("role")).toBe("group");
  });

  it("marks the field it reaches until focus or a click goes elsewhere", async () => {
    document.body.innerHTML = '<div class="form-field" id="a"><input id="in-a"></div><div class="form-field" id="b"><input id="in-b"></div>';
    const a = document.getElementById("a")!;
    markTarget(a);
    (document.getElementById("in-a") as HTMLInputElement).focus();
    await new Promise((r) => setTimeout(r, 0));
    expect(a.hasAttribute("data-target")).toBe(true);
    // Inside it: still marked. Outside: gone.
    fireEvent.pointerDown(document.getElementById("in-a")!);
    expect(a.hasAttribute("data-target")).toBe(true);
    (document.getElementById("in-b") as HTMLInputElement).focus();
    expect(a.hasAttribute("data-target")).toBe(false);
    // Another field marked takes the mark.
    markTarget(a);
    markTarget(document.getElementById("b")!);
    expect(a.hasAttribute("data-target")).toBe(false);
    document.body.innerHTML = "";
  });

  it("opens another entry at the field a region names, and the field keeps the focus", async () => {
    const fake = host();
    await open(fake);
    const iframe = await frame();
    await screen.findByRole("textbox", { name: /Headline/ });
    fromSite(iframe, { type: "aronia:focus", version: PREVIEW_PROTOCOL_VERSION, entry: AUTHOR, locale: "en", path: "name" });
    await waitFor(() => expect(document.activeElement).toBe(screen.getByRole("textbox", { name: /^Name/ })), { timeout: 3000 });
    // A new page: the shell's move to its main heading would take the focus from the field.
    await new Promise((r) => setTimeout(r, 700));
    expect(document.activeElement).toBe(screen.getByRole("textbox", { name: /^Name/ }));
  });

  it("follows a page the person navigates to in the frame: resolved with the preview token, the frame kept as it is", async () => {
    let release = () => {};
    const hold = new Promise<void>((resolve) => (release = resolve));
    const fake = host({ hold });
    await open(fake);
    const iframe = await frame();
    const src = iframe.src;
    const resolves = () => fake.calls.filter((c) => pathOf(c) === "/api/query/v1/sites/main/resolve");
    const tokens = () => fake.calls.filter((c) => pathOf(c) === `${BASE}/preview-tokens`).length;
    // The pane's own load (the entry's page): nothing to follow.
    fromSite(iframe, { type: "aronia:ready", version: PREVIEW_PROTOCOL_VERSION, path: "/news/hello" });
    await new Promise((r) => setTimeout(r, 20));
    expect(resolves()).toEqual([]);
    // A page that resolves to nothing (a listing, a 404): the editor stays.
    fromSite(iframe, { type: "aronia:ready", version: PREVIEW_PROTOCOL_VERSION, path: "/news" });
    await waitFor(() => expect(resolves()).toHaveLength(1));
    await new Promise((r) => setTimeout(r, 20));
    expect(fake.calls.some((c) => pathOf(c) === `${BASE}/entries/${ARTICLE2}`)).toBe(false);
    // Another entry's page: resolved in the frame's stack (the preview token), and that entry's form opens.
    fromSite(iframe, { type: "aronia:ready", version: PREVIEW_PROTOCOL_VERSION, path: "/news/elsewhere" });
    await waitFor(() => expect(resolves()).toHaveLength(2));
    expect(resolves()[1]!.authorization).toBe("Bearer arp_abcdefghijklmnop");
    expect(url(resolves()[1]!).searchParams.get("path")).toBe("/news/elsewhere");
    await waitFor(() => expect(fake.calls.some((c) => pathOf(c) === `${BASE}/entries/${ARTICLE2}`)).toBe(true));
    // While it is read: the last form's frame stays, loading shows where the form goes, and the preview is untouched.
    expect(screen.getByTestId("entry-editor").getAttribute("data-layout")).toBe("canvas");
    const inspector = screen.getByTestId("editor-inspector");
    expect(inspector.getAttribute("aria-busy")).toBe("true");
    expect(within(inspector).getByRole("status").textContent).toContain("Loading");
    expect(screen.getByTestId("preview-frame")).toBe(iframe);
    release();
    await waitFor(() => expect((screen.getByRole("textbox", { name: /^Heading/ }) as HTMLInputElement).value).toBe("Elsewhere"));
    expect(screen.getByRole("heading", { level: 1 }).textContent).toBe("Elsewhere");
    expect(inspector.getAttribute("aria-busy")).toBeNull();
    // The same frame, the same link: nothing loaded again, and no new token.
    expect(screen.getByTestId("preview-frame")).toBe(iframe);
    expect(iframe.src).toBe(src);
    expect(iframe.title).toBe("Preview of Elsewhere");
    expect(iframe.getAttribute("data-showing")).toBe("/news/elsewhere");
    expect(tokens()).toBe(1);
    // A region clicked there now focuses this entry's field.
    fromSite(iframe, { type: "aronia:focus", version: PREVIEW_PROTOCOL_VERSION, entry: ARTICLE2, locale: "en", path: "heading" });
    await waitFor(() => expect(document.activeElement).toBe(screen.getByRole("textbox", { name: /^Heading/ })));
    // Back in the frame to the first entry's page in another locale: its form in that locale.
    fromSite(iframe, { type: "aronia:ready", version: PREVIEW_PROTOCOL_VERSION, path: "/nb/news/hei" });
    await waitFor(() => expect((screen.getByRole("textbox", { name: /^Heading/ }) as HTMLInputElement).value).toBe("Hei"));
    expect(screen.getByTestId("preview-frame")).toBe(iframe);
    expect(iframe.src).toBe(src);
  });

  it("never follows an entry without a page to the pages it is previewed on", async () => {
    const use = (from: string, title: string, path: string): Json => ({ from: { id: from, type: "article", sys: { title, url: path } }, to: { id: AUTHOR, type: "author", sys: { title: "Ingrid", url: null } }, locale: "en", path: "author", kind: "ref", required: false, published: true, draft: false, changeset: null });
    const fake = host({ uses: [use(ID, "Hello", "/news/hello"), use(ARTICLE2, "Elsewhere", "/news/elsewhere")] });
    const resolves = () => fake.calls.filter((c) => pathOf(c) === "/api/query/v1/sites/main/resolve");
    await open(fake, `/admin/entries/${AUTHOR}`);
    fireEvent.click(within(await screen.findByTestId("preview-uses")).getAllByRole("button")[0]!);
    let iframe = await frame();
    // The page chosen loads: the author's form stays.
    fromSite(iframe, { type: "aronia:ready", version: PREVIEW_PROTOCOL_VERSION, path: "/news/hello" });
    await new Promise((r) => setTimeout(r, 30));
    expect(resolves()).toEqual([]);
    expect(screen.getByRole("textbox", { name: /^Name/ })).toBeTruthy();
    // A token renewal (the same page again) neither.
    fromSite(iframe, { type: "aronia:ready", version: PREVIEW_PROTOCOL_VERSION, path: "/news/hello" });
    // Nor another page chosen in the pane.
    fireEvent.click(screen.getByRole("button", { name: /Other pages/ }));
    fireEvent.click(within(await screen.findByTestId("preview-uses")).getAllByRole("button")[1]!);
    iframe = await frame();
    fromSite(iframe, { type: "aronia:ready", version: PREVIEW_PROTOCOL_VERSION, path: "/news/elsewhere" });
    await new Promise((r) => setTimeout(r, 30));
    expect(resolves()).toEqual([]);
    expect(screen.getByRole("textbox", { name: /^Name/ })).toBeTruthy();
    // A page the person goes to from there is followed.
    fromSite(iframe, { type: "aronia:ready", version: PREVIEW_PROTOCOL_VERSION, path: "/news/hello" });
    await waitFor(() => expect((screen.getByRole("textbox", { name: /^Heading/ }) as HTMLInputElement).value).toBe("Hello"));
    expect(screen.getByTestId("preview-frame")).toBe(iframe);
  });

  it("keeps the frame showing its page when a region of an entry without a page opens that entry", async () => {
    const use: Json = { from: { id: ID, type: "article", sys: { title: "Hello", url: "/news/hello" } }, to: { id: AUTHOR, type: "author", sys: { title: "Ingrid", url: null } }, locale: "en", path: "author", kind: "ref", required: false, published: true, draft: false, changeset: null };
    const fake = host({ uses: [use] });
    await open(fake);
    const iframe = await frame();
    const src = iframe.src;
    fromSite(iframe, { type: "aronia:ready", version: PREVIEW_PROTOCOL_VERSION, path: "/news/hello" });
    fromSite(iframe, { type: "aronia:focus", version: PREVIEW_PROTOCOL_VERSION, entry: AUTHOR, locale: "en", path: "name" });
    await waitFor(() => expect(document.activeElement).toBe(screen.getByRole("textbox", { name: /^Name/ })), { timeout: 3000 });
    // The page it was clicked on uses it: the frame stays there, picked in the page picker.
    await waitFor(() => expect(screen.getByRole("button", { name: /Other pages/ })).toBeTruthy());
    expect(screen.getByTestId("preview-frame")).toBe(iframe);
    expect(iframe.src).toBe(src);
  });

  it("outlines a focused field's regions in the preview, to the preview's origin only", async () => {
    const fake = host();
    await open(fake);
    const iframe = await frame();
    const post = siteOf(iframe).postMessage;
    act(() => {
      screen.getByRole("textbox", { name: /^Heading/ }).focus();
    });
    expect(post).toHaveBeenLastCalledWith({ type: "aronia:highlight", version: PREVIEW_PROTOCOL_VERSION, entry: ID, path: "heading" }, SITE_ORIGIN);
    // A list item's controls outline the item; the overlay saying it is ready gets the last outline again.
    act(() => {
      screen.getByRole("button", { name: /Collapse Hero/ }).focus();
    });
    expect(post).toHaveBeenLastCalledWith({ type: "aronia:highlight", version: PREVIEW_PROTOCOL_VERSION, entry: ID, path: "sections[k:a1]" }, SITE_ORIGIN);
    post.mockClear();
    fromSite(iframe, { type: "aronia:ready", version: PREVIEW_PROTOCOL_VERSION, path: "/news/hello" });
    expect(post).toHaveBeenCalledWith({ type: "aronia:highlight", version: PREVIEW_PROTOCOL_VERSION, entry: ID, path: "sections[k:a1]" }, SITE_ORIGIN);
    expect(iframe.getAttribute("data-ready")).toBe("true");
  });

  it("lets the page follow a plain text field as the editor types, to an overlay that takes patches (M17-B)", async () => {
    const fake = host();
    await open(fake);
    const iframe = await frame();
    const post = siteOf(iframe).postMessage;
    const patches = () => post.mock.calls.map((c) => c[0] as { type: string }).filter((m) => m.type === "aronia:patch");
    const heading = screen.getByRole("textbox", { name: /^Heading/ });
    // An overlay that doesn't say it takes patches (an older one, or none yet) gets none.
    fromSite(iframe, { type: "aronia:ready", version: PREVIEW_PROTOCOL_VERSION, path: "/news/hello", features: ["stega"] });
    fireEvent.change(heading, { target: { value: "Hello t" } });
    await new Promise((r) => setTimeout(r, 50));
    expect(patches()).toEqual([]);
    fromSite(iframe, { type: "aronia:ready", version: PREVIEW_PROTOCOL_VERSION, path: "/news/hello", features: ["stega", "patch"] });
    // Keystrokes in one frame are one patch, from the value the field showed before the first.
    fireEvent.change(heading, { target: { value: "Hello th" } });
    fireEvent.change(heading, { target: { value: "Hello the" } });
    await waitFor(() => expect(patches()).toHaveLength(1));
    expect(post).toHaveBeenLastCalledWith({ type: "aronia:patch", version: PREVIEW_PROTOCOL_VERSION, entry: ID, locale: "en", path: "heading", previous: "Hello t", value: "Hello the" }, SITE_ORIGIN);
    // A component's text field, by key; a field with a format (an email) never.
    fireEvent.change(await screen.findByRole("textbox", { name: /Headline/ }), { target: { value: "Welcome back" } });
    fireEvent.change(screen.getByRole("textbox", { name: /^Contact/ }), { target: { value: "kari@example.com" } });
    await waitFor(() => expect(patches()).toHaveLength(2));
    await new Promise((r) => setTimeout(r, 50));
    expect(patches().at(-1)).toEqual({ type: "aronia:patch", version: PREVIEW_PROTOCOL_VERSION, entry: ID, locale: "en", path: "sections[k:a1].headline", previous: "Welcome", value: "Welcome back" });
    expect(patches()).toHaveLength(2);
  });

  it("posts patches at most once per animation frame per field, only after the overlay said it takes them, and none for a frame that went", () => {
    const frames: (() => void)[] = [];
    const channel = new PreviewChannel(SITE_ORIGIN, (callback) => frames.push(callback));
    const site = { postMessage: vi.fn() };
    const iframe = document.createElement("iframe");
    Object.defineProperty(iframe, "contentWindow", { configurable: true, get: () => site });
    channel.attach(iframe);
    const patch = { entry: ID, locale: null, path: "name", previous: "Ingrid", value: "Ingrid H" };
    channel.patch(patch);
    expect(frames).toHaveLength(0);
    channel.ready(["stega", "patch"]);
    channel.patch(patch);
    channel.patch({ ...patch, previous: "Ingrid H", value: "Ingrid Ha" });
    channel.patch({ ...patch, path: "bio", previous: "", value: "W" });
    expect(frames).toHaveLength(1);
    frames.shift()!();
    expect(site.postMessage.mock.calls).toEqual([
      [{ type: "aronia:patch", version: PREVIEW_PROTOCOL_VERSION, entry: ID, locale: null, path: "name", previous: "Ingrid", value: "Ingrid Ha" }, SITE_ORIGIN],
      [{ type: "aronia:patch", version: PREVIEW_PROTOCOL_VERSION, entry: ID, locale: null, path: "bio", previous: "", value: "W" }, SITE_ORIGIN],
    ]);
    // Typed back to what it was: nothing to patch. A new frame element says again what it takes.
    channel.patch({ ...patch, previous: "Ingrid Ha", value: "Ingrid Ha" });
    frames.shift()!();
    channel.attach(document.createElement("iframe"));
    channel.patch(patch);
    expect(frames).toHaveLength(0);
    expect(site.postMessage).toHaveBeenCalledTimes(2);
  });

  it("outlines the field a freshly opened form focuses (another entry's region clicked in the frame)", async () => {
    const fake = host();
    await open(fake, `/admin/entries/${ID}?locale=en&field=summary`);
    const iframe = await frame();
    await waitFor(() => expect(document.activeElement).toBe(screen.getByRole("textbox", { name: /^Summary/ })), { timeout: 3000 });
    const post = siteOf(iframe).postMessage;
    post.mockClear();
    fromSite(iframe, { type: "aronia:ready", version: PREVIEW_PROTOCOL_VERSION, path: "/news/hello", features: ["stega", "patch"] });
    expect(post).toHaveBeenCalledWith({ type: "aronia:highlight", version: PREVIEW_PROTOCOL_VERSION, entry: ID, path: "summary" }, SITE_ORIGIN);
  });

  it("draws the site at a device's width scaled to fit the canvas, as tall as the canvas, and says so", async () => {
    const fake = host();
    await open(fake);
    await frame();
    const viewport = screen.getByTestId("preview-viewport");
    const stage = viewport.parentElement!;
    const sizer = viewport.firstElementChild as HTMLElement;
    // happy-dom lays nothing out: the stage gets a size, and choosing a device fits the frame to it again.
    Object.defineProperty(stage, "clientWidth", { configurable: true, get: () => 900 });
    Object.defineProperty(stage, "clientHeight", { configurable: true, get: () => 630 });
    fireEvent.click(screen.getByRole("radio", { name: "Tablet" }));
    await waitFor(() => expect(screen.getByTestId("preview-scale").textContent).toBe("768 px"));
    expect(sizer.style.getPropertyValue("--preview-width")).toBe("768px");
    expect(sizer.style.getPropertyValue("--preview-scale")).toBe("1");
    expect(sizer.style.getPropertyValue("--preview-height")).toBe("630px");
    fireEvent.click(screen.getByRole("radio", { name: "Desktop" }));
    await waitFor(() => expect(screen.getByTestId("preview-scale").textContent).toBe("1,280 px · shown at 70%"));
    expect(sizer.style.getPropertyValue("--preview-width")).toBe("1280px");
    expect(Number(sizer.style.getPropertyValue("--preview-scale"))).toBeCloseTo(900 / 1280);
    // The frame is the canvas's height divided by the scale, so the site scrolls inside it; the box around it (which
    // draws the focus ring) takes the scaled size.
    expect(sizer.style.getPropertyValue("--preview-height")).toBe(`${Math.ceil(630 / (900 / 1280))}px`);
    expect(viewport.style.getPropertyValue("--preview-box-width")).toBe("900px");
    expect(viewport.style.getPropertyValue("--preview-box-height")).toBe("630px");
    expect(localStorage.getItem("aronia:preview-device")).toBe("desktop");
  });

  it("puts Check for problems on the Problems tab, and the inspector's tabs move with the arrow keys", async () => {
    const fake = host();
    await open(fake);
    await frame();
    fireEvent.click(screen.getByRole("tab", { name: "Details" }));
    expect(screen.getByRole("tab", { name: "Details" }).getAttribute("aria-selected")).toBe("true");
    expect(document.querySelector("form.editor-form")!.closest("[hidden]")).not.toBeNull();
    fireEvent.keyDown(screen.getByRole("tab", { name: "Details" }), { key: "ArrowLeft" });
    expect(screen.getByRole("tab", { name: "Problems" }).getAttribute("aria-selected")).toBe("true");
    expect(screen.getByRole("button", { name: "Check for problems" })).toBeTruthy();
    fireEvent.keyDown(screen.getByRole("tab", { name: "Problems" }), { key: "Home" });
    expect(screen.getByRole("tab", { name: "Fields" }).getAttribute("aria-selected")).toBe("true");
    // The form kept its place in the page while hidden; the preview stayed beside it all along.
    expect(screen.getByTestId("preview-frame")).toBeTruthy();
  });

  it("offers the pages that use an entry without a page of its own, and opens one", async () => {
    const use = (from: string, title: string, path: string | null, changeset: string | null = null): Json => ({
      from: { id: from, type: "article", sys: { title, url: path } },
      to: { id: AUTHOR, type: "author", sys: { title: "Ingrid", url: null } },
      locale: "en",
      path: "author",
      kind: "ref",
      required: false,
      published: true,
      draft: false,
      changeset,
    });
    const fake = host({ uses: [use(ID, "Hello", "/news/hello"), use(ID, "Hello", "/news/hello"), use(ARTICLE2, "Elsewhere", "/news/elsewhere", "0195-other-changeset"), use(ARTICLE2, "Unpublished", null)] });
    await open(fake, `/admin/entries/${AUTHOR}`);
    const list = await screen.findByTestId("preview-uses");
    const pages = within(list).getAllByRole("button");
    expect(pages.map((b) => b.textContent)).toEqual(["HelloArticle/news/hello"]);
    expect(await axeViolations()).toEqual([]);
    fireEvent.click(pages[0]!);
    const iframe = await frame();
    expect(new URL(iframe.src).searchParams.get("path")).toBe("/news/hello");
    expect(fake.calls.find((c) => pathOf(c) === `${BASE}/entries/${AUTHOR}/references`)).toBeTruthy();
  });

  it("offers each page that uses an entry once: its row in the form's locale, else its invariant row, else its first", async () => {
    // The core answers a row per referring part's locale, ordered by entry and then locale: an invariant row first, then
    // `en` before `nb`.
    const use = (from: string, title: string, path: string, locale: string | null): Json => ({
      from: { id: from, type: "article", sys: { title, url: path } },
      to: { id: NOTICE, type: "notice", sys: { title: "Notice", url: null } },
      locale,
      path: "sections[0]",
      kind: "ref",
      required: false,
      published: true,
      draft: false,
      changeset: null,
    });
    const uses = [
      use(ID, "Hello", "/news/hello", "en"),
      use(ID, "Hei", "/nb/news/hei", "nb"),
      use(ARTICLE2, "Elsewhere", "/news/elsewhere-shared", null),
      use(ARTICLE2, "Elsewhere", "/news/elsewhere", "en"),
      // Used only in `en`: the last resort, its `en` address.
      use(ARTICLE3, "Only here", "/news/only-here", "en"),
    ];
    const pages = () => within(screen.getByTestId("preview-uses")).getAllByRole("button").map((b) => b.textContent);
    await open(host({ uses }), `/admin/entries/${NOTICE}?locale=nb`);
    await screen.findByTestId("preview-uses");
    expect(pages()).toEqual(["HeiArticle/nb/news/hei", "ElsewhereArticle/news/elsewhere-shared", "Only hereArticle/news/only-here"]);
    cleanup();
    await open(host({ uses }), `/admin/entries/${NOTICE}?locale=en`);
    await screen.findByTestId("preview-uses");
    expect(pages()).toEqual(["HelloArticle/news/hello", "ElsewhereArticle/news/elsewhere", "Only hereArticle/news/only-here"]);
  });

  it("offers the pages that use an entry without locales in the locale it was opened from, else the site's default", async () => {
    const use = (title: string, path: string, locale: string): Json => ({
      from: { id: ID, type: "article", sys: { title, url: path } },
      to: { id: AUTHOR, type: "author", sys: { title: "Ingrid", url: null } },
      locale,
      path: "author",
      kind: "ref",
      required: false,
      published: true,
      draft: false,
      changeset: null,
    });
    const pages = () => within(screen.getByTestId("preview-uses")).getAllByRole("button").map((b) => b.textContent);
    // Opened from a region clicked on the Norwegian page: its address carries that page's locale, and the form has none.
    let fake = host({ uses: [use("Hello", "/news/hello", "en"), use("Hei", "/nb/news/hei", "nb")] });
    await open(fake, `/admin/entries/${AUTHOR}?locale=nb`);
    await screen.findByTestId("preview-uses");
    expect(pages()).toEqual(["HeiArticle/nb/news/hei"]);
    const references = fake.calls.filter((c) => pathOf(c) === `${BASE}/entries/${AUTHOR}/references`);
    expect(references.length).toBeGreaterThan(0);
    expect(references.every((c) => url(c).searchParams.get("locale") === "nb")).toBe(true);
    cleanup();
    // Opened on its own: the site's default locale (en), wherever its row comes.
    fake = host({ uses: [use("Hei", "/nb/news/hei", "nb"), use("Hello", "/news/hello", "en")] });
    await open(fake, `/admin/entries/${AUTHOR}`);
    await screen.findByTestId("preview-uses");
    expect(pages()).toEqual(["HelloArticle/news/hello"]);
  });

  it("names the chosen page's locale in the link of a site with a host per locale, and none for an address it doesn't know the locale of", async () => {
    const use = (from: string, title: string, url: string | null, reference: string, locale: string): Json => ({
      from: { id: from, type: "article", sys: { title, url: reference } },
      to: { id: AUTHOR, type: "author", sys: { title: "Ingrid", url: null } },
      locale,
      path: "author",
      kind: "ref",
      required: false,
      published: true,
      draft: false,
      changeset: null,
      summary: { id: from, type: "article", locale: "nb", title, status: url === null ? "unpublished" : "published", statuses: [], site: "main", url, locales: ["nb"], parent: null, updatedAt: "2026-11-29T09:00:00Z", leases: [] },
    });
    // The second page is live in `en` only: its summary (nb) has no address, so the pane uses the reference's, which is `en`'s.
    const uses = [use(ID, "Hei", "/news/hei", "/news/hei", "nb"), use(ARTICLE2, "Elsewhere", null, "/news/elsewhere", "nb")];
    await open(host({ uses, hostPerLocale: true }), `/admin/entries/${AUTHOR}?locale=nb`);
    fireEvent.click(within(await screen.findByTestId("preview-uses")).getAllByRole("button")[0]!);
    const query = async () => new URL((await frame()).src).searchParams;
    expect([(await query()).get("path"), (await query()).get("locale")]).toEqual(["/news/hei", "nb"]);
    fireEvent.click(screen.getByRole("button", { name: /Other pages/ }));
    fireEvent.click(within(await screen.findByTestId("preview-uses")).getAllByRole("button")[1]!);
    await waitFor(async () => expect([(await query()).get("path"), (await query()).get("locale")]).toEqual(["/news/elsewhere", null]));

    // Full screen opens the same page in the same locale.
    fireEvent.click(screen.getByRole("button", { name: /Other pages/ }));
    fireEvent.click(within(await screen.findByTestId("preview-uses")).getAllByRole("button")[0]!);
    await waitFor(async () => expect((await query()).get("path")).toBe("/news/hei"));
    fireEvent.click(screen.getByTestId("preview-full-screen"));
    await waitFor(() => expect(screen.queryByTestId("entry-editor")).toBeNull());
    expect([(await query()).get("path"), (await query()).get("locale")]).toEqual(["/news/hei", "nb"]);
  });

  it("is a sheet in the narrow arrangement: a modal dialog Preview opens, closed by Escape, the frame kept while closed", async () => {
    viewport(1000);
    const fake = host();
    await open(fake);
    expect(screen.getByTestId("entry-editor").getAttribute("data-layout")).toBe("narrow");
    // Nothing is made before the sheet first opens: no frame, no token.
    expect(screen.queryByTestId("preview-frame")).toBeNull();
    const tokens = () => fake.calls.filter((c) => pathOf(c) === `${BASE}/preview-tokens`).length;
    expect(tokens()).toBe(0);
    const button = screen.getByRole("button", { name: "Preview" });
    expect(button.getAttribute("aria-haspopup")).toBe("dialog");
    fireEvent.click(button);
    const sheet = await screen.findByRole("dialog", { name: "Preview" });
    expect(sheet.getAttribute("aria-modal")).toBe("true");
    const iframe = await frame();
    await waitFor(() => expect(document.activeElement).toBe(within(sheet).getByRole("button", { name: "Close the preview" })));
    // Everything outside the sheet is inert while it is open.
    expect(screen.getByTestId("editor-inspector").closest("[inert]")).not.toBeNull();
    expect(screen.getByTestId("editor-header").closest("[inert]")).not.toBeNull();
    expect(sheet.closest("[inert]")).toBeNull();
    fromSite(iframe, { type: "aronia:ready", version: PREVIEW_PROTOCOL_VERSION, path: "/news/elsewhere" });
    expect(await axeViolations()).toEqual([]);
    fireEvent.keyDown(document.activeElement!, { key: "Escape" });
    await waitFor(() => expect(document.activeElement).toBe(button));
    expect(sheet.hidden).toBe(true);
    expect(document.querySelector("[inert]")).toBeNull();
    // Closed, the frame stays in the page (hidden): opened again, the same page, no new token.
    expect(screen.getByTestId("preview-frame")).toBe(iframe);
    fireEvent.click(button);
    expect(sheet.hidden).toBe(false);
    expect(screen.getByTestId("preview-frame")).toBe(iframe);
    expect(iframe.getAttribute("data-showing")).toBe("/news/elsewhere");
    expect(tokens()).toBe(1);
    // Open in a new tab names neither the admin nor the slot: it never touches the pane's cookies.
    const opened = vi.spyOn(window, "open").mockReturnValue(null);
    fireEvent.click(screen.getByRole("button", { name: "Open the preview in a new tab" }));
    const link = new URL(String(opened.mock.calls[0]?.[0]));
    expect(link.hash).toBe("#token=arp_abcdefghijklmnop");
    expect(link.searchParams.get("path")).toBe("/news/elsewhere");
    opened.mockRestore();
    fireEvent.click(screen.getByRole("button", { name: "Close the preview" }));
    await waitFor(() => expect(document.activeElement).toBe(button));
  });

  it("follows a page navigated to in the sheet, keeping the sheet open on it while the form behind switches", async () => {
    viewport(1000);
    const fake = host();
    await open(fake);
    fireEvent.click(screen.getByRole("button", { name: "Preview" }));
    const sheet = await screen.findByRole("dialog", { name: "Preview" });
    const iframe = await frame();
    const src = iframe.src;
    fromSite(iframe, { type: "aronia:ready", version: PREVIEW_PROTOCOL_VERSION, path: "/news/hello" });
    fromSite(iframe, { type: "aronia:ready", version: PREVIEW_PROTOCOL_VERSION, path: "/news/elsewhere" });
    await waitFor(() => expect(screen.getByRole("heading", { level: 1 }).textContent).toBe("Elsewhere"));
    expect(screen.getByRole("dialog", { name: "Preview" })).toBe(sheet);
    expect(sheet.hidden).toBe(false);
    expect(screen.getByTestId("editor-inspector").closest("[inert]")).not.toBeNull();
    expect(screen.getByTestId("preview-frame")).toBe(iframe);
    expect(iframe.src).toBe(src);
    // Closed, focus goes back to the new form's Preview.
    fireEvent.click(screen.getByRole("button", { name: "Close the preview" }));
    await waitFor(() => expect(document.activeElement).toBe(screen.getByRole("button", { name: "Preview" })));
    expect(document.querySelector("[inert]")).toBeNull();
  });

  it("uses the narrow arrangement in translation mode at any width", async () => {
    const fake = host();
    await open(fake);
    expect(screen.getByTestId("entry-editor").getAttribute("data-layout")).toBe("canvas");
    fireEvent.click(screen.getByTestId("translation-toggle"));
    await waitFor(() => expect(screen.getByTestId("entry-editor").getAttribute("data-layout")).toBe("narrow"));
    expect(screen.getByRole("button", { name: "Preview" })).toBeTruthy();
  });

  it("acts on a region clicked in the frame only after a person's gesture there: the frame has the focus, and an activation where the browser reports one", async () => {
    const fake = host();
    await open(fake);
    const iframe = await frame();
    const heading = screen.getByRole("textbox", { name: /^Heading/ });
    const activation = { isActive: false };
    Object.defineProperty(navigator, "userActivation", { configurable: true, get: () => activation });
    try {
      fromSite(iframe, { type: "aronia:focus", version: PREVIEW_PROTOCOL_VERSION, entry: ID, locale: "en", path: "heading" });
      await new Promise((r) => setTimeout(r, 50));
      expect(document.activeElement).not.toBe(heading);
      // An activation from a gesture elsewhere in the admin (the frame doesn't have the focus) doesn't count either.
      activation.isActive = true;
      const elsewhere = screen.getByRole("button", { name: "Reload the preview" });
      act(() => elsewhere.focus());
      fromSite(iframe, { type: "aronia:focus", version: PREVIEW_PROTOCOL_VERSION, entry: ID, locale: "en", path: "heading" }, SITE_ORIGIN, siteOf(iframe), false);
      await new Promise((r) => setTimeout(r, 50));
      expect(document.activeElement).toBe(elsewhere);
      fromSite(iframe, { type: "aronia:focus", version: PREVIEW_PROTOCOL_VERSION, entry: ID, locale: "en", path: "heading" });
      await waitFor(() => expect(document.activeElement).toBe(heading));
    } finally {
      Reflect.deleteProperty(navigator, "userActivation");
    }
  });

  it("gives the form the page's width when no page uses an entry without a page of its own", async () => {
    const fake = host();
    await open(fake, `/admin/entries/${AUTHOR}`);
    await waitFor(() => expect(fake.calls.some((c) => pathOf(c) === `${BASE}/entries/${AUTHOR}/references`)).toBe(true));
    await new Promise((r) => setTimeout(r, 20));
    expect(screen.getByTestId("entry-editor").getAttribute("data-layout")).toBe("plain");
    expect(screen.queryByTestId("preview-pane")).toBeNull();
    expect(screen.queryByRole("button", { name: "Preview" })).toBeNull();
  });

  it("closes the sheet when a region is clicked in it and focuses the field, and offers the sheet on a phone too", async () => {
    viewport(1000);
    const fake = host();
    await open(fake);
    fireEvent.click(screen.getByRole("button", { name: "Preview" }));
    const iframe = await frame();
    fromSite(iframe, { type: "aronia:focus", version: PREVIEW_PROTOCOL_VERSION, entry: ID, locale: "en", path: "heading" });
    await waitFor(() => expect(document.activeElement).toBe(screen.getByRole("textbox", { name: /^Heading/ })));
    expect(screen.getByTestId("editor-canvas").hidden).toBe(true);
    cleanup();

    viewport(390);
    await open(host());
    expect(screen.getByTestId("entry-editor").getAttribute("data-layout")).toBe("narrow");
    fireEvent.click(screen.getByRole("button", { name: "Preview" }));
    expect(await screen.findByRole("dialog", { name: "Preview" })).toBeTruthy();
    await frame();
  });

  it("closes the sheet too when the region belongs to another entry, whose form opens at the field", async () => {
    viewport(1000);
    const use: Json = { from: { id: ID, type: "article", sys: { title: "Hello", url: "/news/hello" } }, to: { id: AUTHOR, type: "author", sys: { title: "Ingrid", url: null } }, locale: "en", path: "author", kind: "ref", required: false, published: true, draft: false, changeset: null };
    await open(host({ uses: [use] }));
    fireEvent.click(screen.getByRole("button", { name: "Preview" }));
    const iframe = await frame();
    fromSite(iframe, { type: "aronia:ready", version: PREVIEW_PROTOCOL_VERSION, path: "/news/hello" });
    fromSite(iframe, { type: "aronia:focus", version: PREVIEW_PROTOCOL_VERSION, entry: AUTHOR, locale: "en", path: "name" });
    const name = await screen.findByRole("textbox", { name: /^Name/ });
    await waitFor(() => expect(document.activeElement).toBe(name), { timeout: 3000 });
    expect(name.closest("[inert]")).toBeNull();
    expect(screen.getByTestId("editor-canvas").hidden).toBe(true);
    // The same page is in the sheet when it is opened again.
    expect(screen.getByTestId("preview-frame")).toBe(iframe);
  });

  it("shows the form's tab when the address names a field of the entry that is open", async () => {
    const router = await open(host());
    fireEvent.click(screen.getByRole("tab", { name: "Details" }));
    expect(screen.getByRole("tab", { name: "Details" }).getAttribute("aria-selected")).toBe("true");
    await act(() => router.navigate({ to: "/entries/$id", params: { id: ID }, search: { locale: "en", field: "summary" } }));
    await waitFor(() => expect(document.activeElement).toBe(screen.getByRole("textbox", { name: /^Summary/ })), { timeout: 3000 });
    expect(screen.getByRole("tab", { name: "Fields" }).getAttribute("aria-selected")).toBe("true");
  });

  it("keeps the field an address names when the tab works in a changeset it doesn't name", async () => {
    const changeset = "0195f3b0-1a2b-7c3d-8e4f-5a6b7c8d9e22";
    writeWorkingIn(changeset);
    const router = await open(host({ closed: changeset }), `/admin/entries/${ID}?locale=en&field=summary`);
    await waitFor(() => expect(document.activeElement).toBe(screen.getByRole("textbox", { name: /^Summary/ })), { timeout: 3000 });
    expect(router.state.location.search).toEqual({ locale: "en", changeset, field: "summary" });
  });

  it("speaks Norwegian", async () => {
    const fake = host();
    await open(fake, `/admin/entries/${ID}?locale=en`, ["nb-NO"]);
    const iframe = await frame();
    expect(fake.calls.find((c) => pathOf(c) === `${BASE}/preview-tokens`)?.body).toMatchObject({ site: "main", shared: true, language: "nb" });
    expect(iframe.title).toBe("Forhåndsvisning av Hello");
    expect(screen.getByRole("toolbar", { name: "Kontroller for forhåndsvisningen" })).toBeTruthy();
    expect(screen.getByRole("button", { name: "Last forhåndsvisningen på nytt" })).toBeTruthy();
  });

  it("names the form's locale beside the path for a site with a host per locale, whose paths name none", () => {
    const link = new URL(previewLink("https://www.example.com/__aronia/preview#token={token}", "arp_x", "/veiledning", "https://cms.example.com", "SlotA1234", "nb")!);
    expect(link.searchParams.get("path")).toBe("/veiledning");
    expect(link.searchParams.get("locale")).toBe("nb");
    expect(new URL(previewLink("https://www.example.com/__aronia/preview#token={token}", "arp_x", "/en", null)!).searchParams.has("locale")).toBe(false);
  });

  it("keeps the tab's slot in its session storage, so a reload reuses the slot's cookies on the site (M14-A2)", () => {
    expect(TAB_SLOT.current).toMatch(/^[A-Za-z0-9]{12}$/);
    const kept = new Map<string, string>();
    const storage = { getItem: (k: string) => kept.get(k) ?? null, setItem: (k: string, v: string) => void kept.set(k, v) };
    const first = tabSlot(storage);
    expect(first).toMatch(/^[A-Za-z0-9]{12}$/);
    expect(tabSlot(storage)).toBe(first);
    // Something that isn't a slot is replaced; storage that throws gives a slot for the page load.
    kept.set(SLOT_STORAGE_KEY, "../x");
    expect(tabSlot(storage)).not.toBe("../x");
    const blocked = { getItem: () => { throw new Error("blocked"); }, setItem: () => { throw new Error("blocked"); } };
    expect(tabSlot(blocked)).toMatch(/^[A-Za-z0-9]{12}$/);
    expect(tabSlot(null)).toMatch(/^[A-Za-z0-9]{12}$/);
  });

  it("gives a duplicated tab a slot of its own: it asks who has its slot, and a live tab that does answers (M14-A3)", () => {
    // A fake BroadcastChannel: what one tab posts reaches every other tab on it, at once.
    const tabs: { listeners: ((event: MessageEvent) => void)[] }[] = [];
    const channel = (): SlotChannel => {
      const me = { listeners: [] as ((event: MessageEvent) => void)[] };
      tabs.push(me);
      return {
        postMessage: (message) => {
          for (const other of tabs.filter((t) => t !== me)) for (const l of other.listeners) l({ data: message } as MessageEvent);
        },
        addEventListener: (_type, listener) => void me.listeners.push(listener),
      };
    };
    const timers: (() => void)[] = [];
    const clock = { setTimeout: (callback: () => void, ms: number) => { expect([SLOT_SETTLE_MS, SLOT_CLAIM_MS]).toContain(ms); timers.push(callback); } };
    const store = () => {
      const kept = new Map<string, string>();
      return { kept, getItem: (k: string) => kept.get(k) ?? null, setItem: (k: string, v: string) => void kept.set(k, v) };
    };

    const first = store();
    const original = new TabSlot(first, channel(), clock);
    const slot = original.current;
    // The claim window passes: the original keeps its slot whatever it hears from now on.
    timers.splice(0).forEach((t) => t());

    // Duplicate tab copies sessionStorage: the copy starts with the same slot, hears it is taken and moves on.
    const copied = store();
    copied.kept.set(SLOT_STORAGE_KEY, slot);
    let changed = 0;
    const duplicate = new TabSlot(copied, channel(), clock);
    expect(original.current).toBe(slot);
    expect(duplicate.current).not.toBe(slot);
    expect(duplicate.current).toMatch(/^[A-Za-z0-9]{12}$/);
    expect(copied.kept.get(SLOT_STORAGE_KEY)).toBe(duplicate.current);
    duplicate.subscribe(() => changed++);

    // A third tab with its own slot changes nobody's.
    const third = new TabSlot(store(), channel(), clock);
    expect(new Set([original.current, duplicate.current, third.current]).size).toBe(3);
    expect(changed).toBe(0);
    expect(original.current).toBe(slot);
    // Without a channel (no BroadcastChannel): the stored slot, as before, settled at once.
    expect(new TabSlot(first, null).current).toBe(slot);
    expect(new TabSlot(first, null).settled).toBe(slot);
  });

  // Tabs on a fake BroadcastChannel, any of which can be frozen (a background tab the browser froze hears nothing), and
  // a clock whose timers run when the test says.
  function slotWorld() {
    const tabs: { frozen: boolean; listeners: ((event: MessageEvent) => void)[] }[] = [];
    const channel = () => {
      const me = { frozen: false, listeners: [] as ((event: MessageEvent) => void)[] };
      tabs.push(me);
      const port: SlotChannel = {
        postMessage: (message) => {
          for (const other of tabs.filter((t) => t !== me && !t.frozen)) for (const l of other.listeners) l({ data: message } as MessageEvent);
        },
        addEventListener: (_type, listener) => void me.listeners.push(listener),
      };
      return { me, port };
    };
    const timers: { ms: number; run: () => void }[] = [];
    const clock = { setTimeout: (run: () => void, ms: number) => void timers.push({ ms, run }) };
    const elapse = (ms: number) => {
      for (const timer of timers.filter((t) => t.ms <= ms)) {
        timers.splice(timers.indexOf(timer), 1);
        timer.run();
      }
    };
    const store = (slot?: string) => {
      const kept = new Map<string, string>(slot === undefined ? [] : [[SLOT_STORAGE_KEY, slot]]);
      return { kept, getItem: (k: string) => kept.get(k) ?? null, setItem: (k: string, v: string) => void kept.set(k, v) };
    };
    const page = () => {
      const listeners: (() => void)[] = [];
      const view = {
        visibilityState: "hidden" as DocumentVisibilityState,
        addEventListener: (_type: "visibilitychange", listener: () => void) => void listeners.push(listener),
        show: () => {
          view.visibilityState = "visible";
          for (const l of listeners) l();
        },
      };
      return view satisfies SlotPage;
    };
    return { channel, clock, elapse, store, page };
  }

  it("holds the first frame until the slot's claim settles, so a duplicated tab never loads with the copied slot (M14-A4)", () => {
    const world = slotWorld();
    const original = new TabSlot(world.store(), world.channel().port, world.clock);
    // Nobody answers: the slot is held back until the settle time passes, then it is the tab's.
    expect(original.settled).toBeNull();
    world.elapse(SLOT_SETTLE_MS);
    const slot = original.settled;
    expect(slot).toBe(original.current);

    // A duplicate starts with the copied slot: the original answers at once, and the duplicate's first settled slot is
    // a fresh one, never the copy.
    const seen: (string | null)[] = [];
    const duplicate = new TabSlot(world.store(slot!), world.channel().port, world.clock);
    seen.push(duplicate.settled);
    duplicate.subscribe(() => seen.push(duplicate.settled));
    world.elapse(SLOT_CLAIM_MS);
    expect(seen.every((s) => s !== slot)).toBe(true);
    expect(duplicate.settled).not.toBeNull();
    expect(original.settled).toBe(slot);
  });

  it("claims again when the tab comes back into view: a frozen original that answered nobody moves on (M14-A4)", () => {
    const world = slotWorld();
    const originalPage = world.page();
    const tab = world.channel();
    const original = new TabSlot(world.store(), tab.port, world.clock, originalPage);
    world.elapse(SLOT_CLAIM_MS);
    const slot = original.current;

    // The original is frozen in the background: the duplicate hears no answer and keeps the copied slot.
    tab.me.frozen = true;
    const duplicatePage = world.page();
    const duplicate = new TabSlot(world.store(slot), world.channel().port, world.clock, duplicatePage);
    world.elapse(SLOT_CLAIM_MS);
    expect(duplicate.settled).toBe(slot);

    // Back in view, the original asks who has its slot; the duplicate answers, and the original takes a new one.
    tab.me.frozen = false;
    let changed = 0;
    original.subscribe(() => changed++);
    originalPage.show();
    expect(changed).toBe(1);
    expect(original.current).not.toBe(slot);
    expect(original.settled).toBe(original.current);
    expect(duplicate.current).toBe(slot);
    // Coming into view again with a slot nobody else holds changes nothing.
    world.elapse(SLOT_CLAIM_MS);
    duplicatePage.show();
    originalPage.show();
    expect(changed).toBe(1);
    expect(new Set([original.current, duplicate.current]).size).toBe(2);
  });
});

describe("a changeset that no longer takes edits", () => {
  const CS = "0195f3b0-0000-7000-8000-00000000c501";
  it("says so in the pane, with the way back to the shared draft, instead of the plain refusal", async () => {
    const fake = host({ closed: CS });
    await open(fake, `/admin/entries/${ID}?locale=en&changeset=${CS}`);
    const pane = await screen.findByTestId("preview-closed");
    expect(pane.textContent).toContain("Spring campaign is closed");
    expect(pane.textContent).toContain("A published or abandoned changeset has no preview.");
    expect(screen.queryByText("The changeset isn't open for this")).toBeNull();
    // The frame is told too: the switch's alert, with its own way back, naming the state read again.
    await waitFor(() => expect(screen.getByTestId("working-in").dataset["closed"]).toBe("true"));
    await waitFor(() => expect(screen.getByTestId("working-closed").textContent).toContain("is published"));
    expect(await axeViolations()).toEqual([]);
    fireEvent.click(within(pane).getByRole("button", { name: "Back to the shared draft" }));
    await waitFor(() => expect(document.querySelector(".app")?.getAttribute("data-layer")).toBe("shared"));
    expect(sessionStorage.getItem("aronia:working-in")).toBeNull();
    // The focus goes to the page's main area, not back to the document.
    await waitFor(() => expect(document.activeElement?.id).toBe("main"));
    // The pane shows the shared drafts.
    await frame();
    expect(screen.queryByTestId("preview-closed")).toBeNull();
    const shared = fake.calls.filter((c) => pathOf(c) === `${BASE}/preview-tokens`).at(-1);
    expect(shared?.body).toMatchObject({ site: "main", shared: true });
  });
});

describe("editing on the page (M17-C)", () => {
  const edit = (phase: string, value: string, extra: object = {}): Json => ({ type: "aronia:edit", version: PREVIEW_PROTOCOL_VERSION, entry: ID, locale: "en", path: "heading", value, phase, ...extra });
  interface FieldsSent {
    type: string;
    entry: string;
    locale: string | null;
    editable: { path: string; label: string; multiLine: boolean }[];
    messages: { start: string };
  }
  const fieldsSent = (post: ReturnType<typeof vi.fn>) => post.mock.calls.map((c) => c[0] as FieldsSent).filter((m) => m.type === "aronia:fields");
  const patchesSent = (post: ReturnType<typeof vi.fn>) => post.mock.calls.map((c) => c[0] as { type: string }).filter((m) => m.type === "aronia:patch");
  const updates = (fake: ReturnType<typeof fakeHost>) => fake.calls.filter((c) => c.method === "PATCH" && pathOf(c) === `${BASE}/entries/${ID}`);

  it("tells an overlay that edits which fields it may edit in place: plain text the person may write, labelled, by key", async () => {
    const fake = host();
    await open(fake);
    const iframe = await frame();
    const post = siteOf(iframe).postMessage;
    // An overlay that doesn't edit gets nothing.
    fromSite(iframe, { type: "aronia:ready", version: PREVIEW_PROTOCOL_VERSION, path: "/news/hello", features: ["stega", "patch"] });
    expect(fieldsSent(post)).toEqual([]);
    fromSite(iframe, { type: "aronia:ready", version: PREVIEW_PROTOCOL_VERSION, path: "/news/hello", features: ["stega", "patch", "edit"] });
    await waitFor(() => expect(fieldsSent(post)).toHaveLength(1));
    const message = fieldsSent(post)[0]!;
    expect(message).toMatchObject({ type: "aronia:fields", version: PREVIEW_PROTOCOL_VERSION, entry: ID, locale: "en" });
    // Not the slug, the email (a format), the reference.
    expect(message.editable).toEqual([
      { path: "heading", label: "Heading", multiLine: false },
      { path: "summary", label: "Summary", multiLine: false },
      { path: "sections[k:a1].headline", label: "Headline", multiLine: false },
    ]);
    expect(message.messages.start).toBe("Editing {label} on the page. Enter saves, Escape cancels.");
    expect(post.mock.calls.find((c) => (c[0] as { type: string }).type === "aronia:fields")![1]).toBe(SITE_ORIGIN);
    // Typing doesn't send them again (nothing about them changed); a new load does.
    fireEvent.change(screen.getByRole("textbox", { name: /^Heading/ }), { target: { value: "Hello again" } });
    await new Promise((r) => setTimeout(r, 30));
    expect(fieldsSent(post)).toHaveLength(1);
    fromSite(iframe, { type: "aronia:ready", version: PREVIEW_PROTOCOL_VERSION, path: "/news/hello", features: ["stega", "patch", "edit"] });
    expect(fieldsSent(post)).toHaveLength(2);
  });

  it("waits out a double-click before a focus from the page takes a field the page edits, and drops it when an edit starts (M17-C3)", async () => {
    const fake = host();
    await open(fake);
    const iframe = await frame();
    const post = siteOf(iframe).postMessage;
    fromSite(iframe, { type: "aronia:ready", version: PREVIEW_PROTOCOL_VERSION, path: "/news/hello", features: ["stega", "patch", "edit"] });
    await waitFor(() => expect(fieldsSent(post)).toHaveLength(1));
    const heading = screen.getByRole("textbox", { name: /^Heading/ });
    // A single click: the frame keeps the focus for the double-click time, then the field has it.
    fromSite(iframe, { type: "aronia:focus", version: PREVIEW_PROTOCOL_VERSION, entry: ID, locale: "en", path: "heading" });
    await new Promise((r) => setTimeout(r, 200));
    expect(document.activeElement).toBe(iframe);
    await waitFor(() => expect(document.activeElement).toBe(heading));
    // A double-click: its first click's focus is dropped when the edit starts, and the frame keeps the focus.
    act(() => iframe.focus());
    fromSite(iframe, { type: "aronia:focus", version: PREVIEW_PROTOCOL_VERSION, entry: ID, locale: "en", path: "heading" });
    fromSite(iframe, edit("start", "Hello"));
    await new Promise((r) => setTimeout(r, 700));
    expect(document.activeElement).toBe(iframe);
    fromSite(iframe, edit("cancel", "Hello"));
  });

  it("lists no field when the person can't write the entry", async () => {
    const fake = host({ operations: operations.filter((o) => o !== "entries.update") });
    await open(fake);
    const iframe = await frame();
    const post = siteOf(iframe).postMessage;
    fromSite(iframe, { type: "aronia:ready", version: PREVIEW_PROTOCOL_VERSION, path: "/news/hello", features: ["stega", "patch", "edit"] });
    await waitFor(() => expect(fieldsSent(post)).toHaveLength(1));
    expect(fieldsSent(post)[0]!.editable).toEqual([]);
  });

  it("sets the field through the form as an edit on the page goes, marks its row while the page has it, and saves on commit", async () => {
    const fake = host();
    await open(fake);
    const iframe = await frame();
    const post = siteOf(iframe).postMessage;
    const heading = screen.getByRole("textbox", { name: /^Heading/ });
    fromSite(iframe, { type: "aronia:ready", version: PREVIEW_PROTOCOL_VERSION, path: "/news/hello", features: ["stega", "patch", "edit"] });
    fromSite(iframe, edit("start", "Hello"));
    const row = heading.closest(".form-field")!;
    expect(row.hasAttribute("data-on-page")).toBe(true);
    expect(within(row as HTMLElement).getByTestId("field-on-page").textContent).toBe("Being edited on the page");
    // The focus stays in the frame.
    expect(document.activeElement).toBe(iframe);
    fromSite(iframe, edit("input", "Hello t"));
    fromSite(iframe, edit("input", "Hello there"));
    expect(heading).toHaveProperty("value", "Hello there");
    // Other places on the page showing the field follow.
    await waitFor(() => expect(patchesSent(post).at(-1)).toEqual({ type: "aronia:patch", version: PREVIEW_PROTOCOL_VERSION, entry: ID, locale: "en", path: "heading", previous: "Hello", value: "Hello there" }));
    fromSite(iframe, edit("commit", "Hello there"));
    await waitFor(() => expect(updates(fake)).toHaveLength(1));
    expect(updates(fake)[0]!.body).toMatchObject({ set: { heading: "Hello there" } });
    expect(row.hasAttribute("data-on-page")).toBe(false);
    expect(await axeViolations()).toEqual([]);
  });

  it("puts the start value back on cancel, even without an activation (a cancel only sets back what the form had)", async () => {
    const fake = host();
    await open(fake);
    const iframe = await frame();
    const heading = screen.getByRole("textbox", { name: /^Heading/ });
    fromSite(iframe, { type: "aronia:ready", version: PREVIEW_PROTOCOL_VERSION, path: "/news/hello", features: ["stega", "patch", "edit"] });
    fromSite(iframe, edit("start", "Hello"));
    fromSite(iframe, edit("input", "Oops"));
    expect(heading).toHaveProperty("value", "Oops");
    act(() => screen.getByRole("button", { name: "Reload the preview" }).focus());
    fromSite(iframe, edit("cancel", "Something else"), SITE_ORIGIN, siteOf(iframe), false);
    expect(heading).toHaveProperty("value", "Hello");
    expect(heading.closest(".form-field")!.hasAttribute("data-on-page")).toBe(false);
  });

  it("takes new values only for the one edit a person started on the page: none without a start, none for another field (M17-C2 finding)", async () => {
    const fake = host();
    await open(fake);
    const iframe = await frame();
    const heading = screen.getByRole("textbox", { name: /^Heading/ });
    const summary = screen.getByRole("textbox", { name: /^Summary/ });
    const summaryBefore = (summary as HTMLInputElement).value;
    fromSite(iframe, { type: "aronia:ready", version: PREVIEW_PROTOCOL_VERSION, path: "/news/hello", features: ["stega", "patch", "edit"] });
    // A script in the site, while the person's activation in the frame lasts, writes no field without a start.
    fromSite(iframe, edit("input", "Scripted"));
    fromSite(iframe, edit("commit", "Scripted"));
    expect(heading).toHaveProperty("value", "Hello");
    expect(heading.closest(".form-field")!.hasAttribute("data-on-page")).toBe(false);
    // Nor, while the person edits the heading, another field.
    fromSite(iframe, edit("start", "Hello"));
    fromSite(iframe, edit("input", "Scripted", { path: "summary" }));
    fromSite(iframe, edit("commit", "Scripted", { path: "summary" }));
    fromSite(iframe, edit("cancel", "Scripted", { path: "summary" }));
    expect(summary).toHaveProperty("value", summaryBefore);
    fromSite(iframe, edit("input", "Hello you"));
    expect(heading).toHaveProperty("value", "Hello you");
    // A start without an activation opens nothing.
    act(() => screen.getByRole("button", { name: "Reload the preview" }).focus());
    fromSite(iframe, edit("start", summaryBefore, { path: "summary" }), SITE_ORIGIN, siteOf(iframe), false);
    expect(summary.closest(".form-field")!.hasAttribute("data-on-page")).toBe(false);
    expect(heading.closest(".form-field")!.hasAttribute("data-on-page")).toBe(true);
    // One edit at a time: a new start (activated) ends the last.
    fromSite(iframe, edit("start", summaryBefore, { path: "summary" }));
    expect(summary.closest(".form-field")!.hasAttribute("data-on-page")).toBe(true);
    expect(heading.closest(".form-field")!.hasAttribute("data-on-page")).toBe(false);
    fromSite(iframe, edit("input", "Scripted"));
    expect(heading).toHaveProperty("value", "Hello you");
  });

  it("takes the final value a commit carries after the focus left the frame (M17-C2 finding)", async () => {
    const fake = host();
    await open(fake);
    const iframe = await frame();
    const heading = screen.getByRole("textbox", { name: /^Heading/ });
    fromSite(iframe, { type: "aronia:ready", version: PREVIEW_PROTOCOL_VERSION, path: "/news/hello", features: ["stega", "patch", "edit"] });
    fromSite(iframe, edit("start", "Hello"));
    fromSite(iframe, edit("input", "Hello th"));
    // The person clicked into the admin: the page's blur commits, with the value the last input didn't carry.
    act(() => screen.getByRole("button", { name: "Reload the preview" }).focus());
    fromSite(iframe, edit("commit", "Hello there"), SITE_ORIGIN, siteOf(iframe), false);
    expect(heading).toHaveProperty("value", "Hello there");
    await waitFor(() => expect(updates(fake).at(-1)?.body).toMatchObject({ set: { heading: "Hello there" } }));
    expect(heading.closest(".form-field")!.hasAttribute("data-on-page")).toBe(false);
  });

  it("ends an edit whose end never came when the page loads again, and a late end overwrites no typing in the form (M17-C2 finding)", async () => {
    const fake = host();
    await open(fake);
    const iframe = await frame();
    const heading = screen.getByRole("textbox", { name: /^Heading/ });
    const row = heading.closest(".form-field")!;
    fromSite(iframe, { type: "aronia:ready", version: PREVIEW_PROTOCOL_VERSION, path: "/news/hello", features: ["stega", "patch", "edit"] });
    fromSite(iframe, edit("start", "Hello"));
    fromSite(iframe, edit("input", "Hello page"));
    // The person typed in the form meanwhile: a late cancel (or commit) leaves their typing.
    fireEvent.change(heading, { target: { value: "Typed in the form" } });
    fromSite(iframe, edit("cancel", "Hello"), SITE_ORIGIN, siteOf(iframe), false);
    expect(heading).toHaveProperty("value", "Typed in the form");
    expect(row.hasAttribute("data-on-page")).toBe(false);
    fromSite(iframe, edit("start", "Typed in the form"));
    fireEvent.change(heading, { target: { value: "Typed again" } });
    fromSite(iframe, edit("commit", "From the page"), SITE_ORIGIN, siteOf(iframe), false);
    expect(heading).toHaveProperty("value", "Typed again");
    // A new load of the page ends the open edit: the row is no longer marked, and nothing of it is taken after.
    fromSite(iframe, edit("start", "Typed again"));
    fromSite(iframe, edit("input", "Half typed"));
    expect(row.hasAttribute("data-on-page")).toBe(true);
    // (the same page: a reload inside the frame, the overlay mounted again)
    fromSite(iframe, { type: "aronia:ready", version: PREVIEW_PROTOCOL_VERSION, path: "/news/hello", features: ["stega", "patch", "edit"] });
    expect(row.hasAttribute("data-on-page")).toBe(false);
    fromSite(iframe, edit("cancel", "Typed again"), SITE_ORIGIN, siteOf(iframe), false);
    fromSite(iframe, edit("input", "Too late"));
    expect(heading).toHaveProperty("value", "Half typed");
    // So does a reload of the frame.
    fromSite(iframe, edit("start", "Half typed"));
    expect(row.hasAttribute("data-on-page")).toBe(true);
    fireEvent.click(screen.getByRole("button", { name: "Reload the preview" }));
    await waitFor(() => expect(row.hasAttribute("data-on-page")).toBe(false));
  });

  it("ignores edits for another path, entry or locale, from elsewhere, and new values without a person's activation in the frame", async () => {
    const fake = host();
    await open(fake);
    const iframe = await frame();
    const heading = screen.getByRole("textbox", { name: /^Heading/ });
    // Before the overlay said it edits: nothing was offered, nothing is taken.
    fromSite(iframe, edit("input", "Too early"));
    expect(heading).toHaveProperty("value", "Hello");
    fromSite(iframe, { type: "aronia:ready", version: PREVIEW_PROTOCOL_VERSION, path: "/news/hello", features: ["stega", "patch", "edit"] });
    fromSite(iframe, edit("input", "Slug", { path: "slug" }));
    fromSite(iframe, edit("input", "Mail", { path: "contact" }));
    fromSite(iframe, edit("input", "Author", { entry: AUTHOR, path: "name" }));
    fromSite(iframe, edit("input", "Hei", { locale: "nb" }));
    fromSite(iframe, edit("input", "Evil"), "https://evil.example.net");
    fromSite(iframe, edit("input", "Evil"), SITE_ORIGIN, window);
    fromSite(iframe, { ...(edit("input", "Old") as object), version: 1 });
    expect(heading).toHaveProperty("value", "Hello");
    expect(screen.getByRole("textbox", { name: /^Contact/ })).toHaveProperty("value", "");
    // The frame doesn't have the focus (a gesture elsewhere in the admin).
    act(() => screen.getByRole("button", { name: "Reload the preview" }).focus());
    fromSite(iframe, edit("input", "Scripted"), SITE_ORIGIN, siteOf(iframe), false);
    // No activation where the browser reports one.
    const activation = { isActive: false };
    Object.defineProperty(navigator, "userActivation", { configurable: true, get: () => activation });
    try {
      fromSite(iframe, edit("input", "Scripted"));
      // A commit with a value nobody typed is no write either.
      fromSite(iframe, edit("commit", "Scripted"));
    } finally {
      Reflect.deleteProperty(navigator, "userActivation");
    }
    expect(heading).toHaveProperty("value", "Hello");
    await new Promise((r) => setTimeout(r, 30));
    expect(updates(fake)).toHaveLength(0);
  });

  it("sets the page back to the saved value when a held change is discarded (M17-B finding)", async () => {
    let refuse = true;
    const fake = host({ refuse: () => refuse });
    await open(fake);
    const iframe = await frame();
    const post = siteOf(iframe).postMessage;
    const heading = screen.getByRole("textbox", { name: /^Heading/ });
    fromSite(iframe, { type: "aronia:ready", version: PREVIEW_PROTOCOL_VERSION, path: "/news/hello", features: ["stega", "patch", "edit"] });
    fireEvent.change(heading, { target: { value: "Never saved" } });
    fireEvent.blur(heading);
    const refused = await screen.findByTestId("field-refused");
    await waitFor(() => expect(patchesSent(post).at(-1)).toMatchObject({ previous: "Hello", value: "Never saved" }));
    refuse = false;
    fireEvent.click(within(refused).getByRole("button", { name: "Discard yours" }));
    await waitFor(() => expect(heading).toHaveProperty("value", "Hello"));
    await waitFor(() => expect(patchesSent(post).at(-1)).toEqual({ type: "aronia:patch", version: PREVIEW_PROTOCOL_VERSION, entry: ID, locale: "en", path: "heading", previous: "Never saved", value: "Hello" }));
  });

  it("patches the page back only for a field it patched, and forgets that after a load", () => {
    const frames: (() => void)[] = [];
    const channel = new PreviewChannel(SITE_ORIGIN, (callback) => frames.push(callback));
    const site = { postMessage: vi.fn() };
    const iframe = document.createElement("iframe");
    Object.defineProperty(iframe, "contentWindow", { configurable: true, get: () => site });
    channel.attach(iframe);
    channel.ready(["stega", "patch", "edit"]);
    channel.sync({ entry: ID, locale: "en", path: "heading", value: "Hello" });
    expect(frames).toHaveLength(0);
    channel.patch({ entry: ID, locale: "en", path: "heading", previous: "Hello", value: "Typed" });
    frames.shift()!();
    channel.sync({ entry: ID, locale: "en", path: "heading", value: "Typed" });
    expect(frames).toHaveLength(0);
    channel.sync({ entry: ID, locale: "en", path: "heading", value: "Hello" });
    frames.shift()!();
    expect(site.postMessage).toHaveBeenLastCalledWith({ type: "aronia:patch", version: PREVIEW_PROTOCOL_VERSION, entry: ID, locale: "en", path: "heading", previous: "Typed", value: "Hello" }, SITE_ORIGIN);
    channel.patch({ entry: ID, locale: "en", path: "heading", previous: "Hello", value: "Typed again" });
    frames.shift()!();
    channel.ready(["stega", "patch", "edit"]);
    channel.sync({ entry: ID, locale: "en", path: "heading", value: "Hello" });
    expect(frames).toHaveLength(0);
  });
});
