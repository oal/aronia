// M22-C, the assistant in the full-screen preview against the fake host (docs/spec/13-admin.md#the-assistant-m22): the
// bar's button opening the window over the site; Point turning pointing on through `aronia:point`, the region pointed at
// becoming a chip with its field and entry, its reference (never its value: the host reads it) sent with the next
// message's context beside the page and layer, then cleared, after the page's own edits are saved; regions that aren't
// an entry's field refused; Escape and Stop pointing; a page that can't be pointed at; clearing the chip; the preview
// following the conversation's changeset as the assistant writes (with its notice), and offering it instead when the
// person chose another layer meanwhile; working in an open changeset the person chose; the window's side and fold; the
// editor's hidden sheet offering no pointer; and the pointing helpers.
import { PREVIEW_PROTOCOL_VERSION } from "@aronia-cms/preview/protocol";
import { RouterProvider } from "@tanstack/react-router";
import { act, cleanup, fireEvent, render, screen, waitFor, within } from "@testing-library/react";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { axeViolations, fakeHost, servicesFor, type Call, type Json } from "./harness.js";
import { accessOf, FakeAdmin, testQueryClient } from "../testing/fakeHost.js";
import { gate, scriptTurn, turnAnswer } from "../testing/assistantScript.js";
import { memoryRouter } from "../src/router.js";
import { readForm } from "../src/model/form.js";
import { fieldAtPath, pointable, pointedContext } from "../src/assistant/pointing.js";
import { pointedIn, storageKey, transcript } from "../src/assistant/conversation.js";
import { WINDOW_KEY } from "../src/assistant/AssistantPanel.js";

const BASE = "/api/authoring/v1";
const ID = "0195f3b0-1a2b-7c3d-8e4f-5a6b7c8d9e77";
const AUTHOR = "0195f3b0-1a2b-7c3d-8e4f-5a6b7c8d9e99";
const CS = "0195f3b0-1a2b-7c3d-8e4f-5a6b7c8d9c01";
const MINE = "0195f3b0-1a2b-7c3d-8e4f-5a6b7c8d9c02";
const PREVIEW = "https://www.example.com/__aronia/preview?path=/#token={token}";
const SITE_ORIGIN = "https://www.example.com";
const USER = "ola@example.com";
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
        { key: "hero", kind: "component", label: "Hero", components: ["hero"], nullable: true },
      ],
    },
    { key: "hero", kind: "component", name: "Hero", label: "Hero", fields: [{ key: "headline", kind: "text", label: "Hero headline" }] },
    {
      key: "author",
      kind: "entry",
      name: "Author",
      label: "Author",
      titleField: "name",
      fields: [
        { key: "name", kind: "text", label: "Name", required: true },
        { key: "email", kind: "text", label: "Email", personalData: true },
      ],
    },
  ],
  objects: [],
  enums: [],
  labels: {},
};

const operations = ["access.mine", "changesets.get", "changesets.abandon", "changesets.list", "changesets.update", "entries.find", "entries.get", "entries.update", "entries.whereUsed", "drafts.lease", "preview.createToken", "schema.get", "sites.list", "sites.tree"];
const permissions = ["content.read", "content.write", "content.publish", "assistant.use"];

function article(heading: string): Json {
  return {
    id: ID,
    type: "article",
    locale: "en",
    sys: { site: "main", version: null, revision: 2, status: "published", title: heading, url: "/news/hello", locales: ["en"], createdAt: "2026-11-01T08:00:00Z", updatedAt: "2026-11-29T09:00:00Z", publishedAt: "2026-11-02T08:00:00Z", firstPublishedAt: "2026-11-02T08:00:00Z", parent: null, leases: [] },
    fields: { slug: "hello", heading, summary: "A long summary.", hero: { key: "h1", type: "hero", fields: { headline: "Spring is here" } } },
  };
}

function changesetView(id: string, title: string): Json {
  return { id, title, description: null, state: "open", kind: "named", owner: { kind: "user", id: USER, client: null, name: "Ola Nordmann" }, createdAt: "2026-11-29T08:00:00Z", updatedAt: "2026-11-29T08:00:00Z", entries: [{ id: ID, type: "article", title: "Hello", created: false, parts: [], changes: [{ kind: "update", locale: "en" }] }], changes: 1, conflicts: 0, contentHash: "sha256:one", version: 1, publishAt: null, publishedAt: null, review: { state: "none", required: 0, approvals: [], rejected: null, approved: false, approvalStale: false, approvalPath: null, history: [], authors: [] } };
}

interface Options {
  turn?: (call: Call) => { status: 200; events: never[] } | ReturnType<typeof turnAnswer>;
  /** The schema's manifest (the test's own by default). */
  manifest?: Json;
  /** Held until it resolves: the article's save. */
  hold?: Promise<unknown>;
  /** Held until it resolves: the author's read, as pointing at the author reads it. */
  authorRead?: Promise<void>;
  /** An answer to the article's PATCH in place of the saved one. */
  patch?: () => { status: number; body: Json };
}

function host(options: Options = {}) {
  const tokens: Json[] = [];
  const fake = fakeHost(async (call) => {
    const path = pathOf(call);
    if (path === `${BASE}/access`) return { status: 200, body: accessOf({ operations, permissions }) };
    if (path === `${BASE}/schema`) return { status: 200, body: { hash: "h", applied: true, appliedHash: "h", manifest: options.manifest ?? manifest } };
    if (path === `${BASE}/assistant`) return { status: 200, body: { on: true, off: null, models: ["default"], defaultModel: "default", budget: null } };
    if (path === `${BASE}/assistant/turns` && options.turn) return options.turn(call);
    if (path === "/api/query/v1/sites/main/resolve") {
      return { status: 200, body: { kind: "entry", entry: { id: ID, type: "article", locale: "en", sys: {}, fields: {} }, route: { site: "main", locale: "en", path: "/news/hello" }, breadcrumbs: [], meta: { cacheTags: [] } } };
    }
    if (path === `${BASE}/entries/${ID}` && call.method === "GET") return { status: 200, body: article("Hello") };
    if (path === `${BASE}/entries/${ID}` && call.method === "PATCH" && options.patch) return options.patch();
    if (path.endsWith("/abandon")) return { status: 200, body: { ...(changesetView(CS, "x") as object), state: "abandoned" } };
    if (path === `${BASE}/entries/${ID}` && call.method === "PATCH") {
      await options.hold;
      const page = article("Hello") as { [key: string]: Json };
      const set = (call.body as { set?: { [key: string]: Json } }).set ?? {};
      return { status: 200, body: { entry: { ...page, sys: { ...(page["sys"] as object), revision: 3 }, fields: { ...(page["fields"] as object), ...set } }, warnings: [] } };
    }
    if (path === `${BASE}/entries/${AUTHOR}` && call.method === "GET") {
      await options.authorRead;
      return { status: 200, body: { id: AUTHOR, type: "author", locale: null, sys: { site: null, version: null, revision: 1, status: "published", title: "Ingrid", url: null, createdAt: "2026-11-01T08:00:00Z", updatedAt: "2026-11-29T09:00:00Z", publishedAt: null, firstPublishedAt: null, parent: null, leases: [] }, fields: { name: "Ingrid", email: "ingrid@example.com" } } };
    }
    if (path === `${BASE}/changesets/${CS}` && call.method === "GET") return { status: 200, body: changesetView(CS, "Assistant: Make the heading shorter") };
    if (path === `${BASE}/changesets/${MINE}` && call.method === "GET") return { status: 200, body: changesetView(MINE, "Spring campaign") };
    if (path === `${BASE}/changesets` && call.method === "GET") return { status: 200, body: { items: [changesetView(MINE, "Spring campaign")], next: null } };
    if (path.endsWith("/events")) return { status: 200, body: { items: [], next: null } };
    if (path.endsWith("/references")) return { status: 200, body: { items: [], next: null } };
    if (path.endsWith("/leases")) return { status: 200, body: { entry: ID, locale: "en", changeset: null, held: true, lease: null, takenOver: false, renewAfter: 30 } };
    if (path.endsWith("/leases/release")) return { status: 200, body: { released: true } };
    if (path === `${BASE}/preview-tokens`) {
      tokens.push(call.body);
      return { status: 201, body: { token: { id: "t1", kind: "preview", name: "Preview", display: "arp_abc…", user: null, client: null, agent: false, scopes: [], roles: [], site: "main", createdAt: "2026-12-01T10:00:00Z", expiresAt: "2099-12-01T10:15:00Z", lastUsedAt: null, revokedAt: null }, secret: `arp_${tokens.length}abcdefghijklmnop` } };
    }
    return undefined;
  });
  return { fake, tokens };
}

function open(fake: ReturnType<typeof fakeHost>, path: string) {
  const router = memoryRouter(path);
  const services = servicesFor(fake, { previewUrl: PREVIEW, assistant: { models: ["default"], budget: false } });
  render(
    <FakeAdmin services={services} queries={testQueryClient()}>
      <RouterProvider router={router} />
    </FakeAdmin>,
  );
  return router;
}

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

/** A message from the site; a focus follows a click in the frame unless `inFrame` is false (pointing keeps the press, and so the focus, from the page). */
function fromSite(iframe: HTMLIFrameElement, data: Json, inFrame = true) {
  act(() => {
    if (inFrame && (data as { type?: unknown }).type === "aronia:focus") iframe.focus();
    window.dispatchEvent(new MessageEvent("message", { data, origin: SITE_ORIGIN, source: siteOf(iframe) as unknown as Window }));
  });
}

const ready = (features = ["stega", "patch", "edit", "point"]): Json => ({ type: "aronia:ready", version: PREVIEW_PROTOCOL_VERSION, path: "/news/hello", features });
const at = (layer: string) => `/admin/preview?site=main&layer=${layer}&path=%2Fnews%2Fhello&locale=en`;
const turns = (fake: { calls: Call[] }) => fake.calls.filter((c) => pathOf(c) === `${BASE}/assistant/turns`);

/** The full screen at the article with its overlay listening, and the assistant's window opened from the bar. */
async function openWindow(layer = "shared", features?: string[], options: Options = {}) {
  const { fake, tokens } = host(options);
  const router = open(fake, at(layer));
  const iframe = await frame();
  fromSite(iframe, ready(features));
  // The page's entry is read before pointing at it reads its values from the session.
  await waitFor(() => expect(screen.getByTestId("fs-title").textContent).toBe("Hello"));
  fireEvent.click(await screen.findByTestId("assistant-button"));
  const panel = await screen.findByTestId("assistant-panel");
  return { fake, tokens, router, iframe, panel };
}

async function point(iframe: HTMLIFrameElement, path = "heading", entry = ID, locale = "en") {
  fireEvent.click(await screen.findByTestId("assistant-point"));
  await waitFor(() => expect(siteOf(iframe).postMessage).toHaveBeenCalledWith({ type: "aronia:point", version: PREVIEW_PROTOCOL_VERSION, on: true }, SITE_ORIGIN));
  fromSite(iframe, { type: "aronia:focus", version: PREVIEW_PROTOCOL_VERSION, entry, locale, path }, false);
  return screen.findByTestId("assistant-pointed");
}

beforeEach(() => (window as unknown as { happyDOM: { setViewport(v: { width: number; height: number }): void } }).happyDOM.setViewport({ width: 1440, height: 900 }));
afterEach(() => {
  cleanup();
  sessionStorage.clear();
  localStorage.clear();
});

describe("the assistant in full screen", () => {
  it("opens from the bar as a window over the site, focus in its box; Escape closes it with focus back on the button", async () => {
    const { panel } = await openWindow();
    const bar = screen.getByRole("toolbar", { name: "Preview" });
    const button = within(bar).getByTestId("assistant-button");
    // The assistant's button sits before Exit, which stays last.
    expect(within(bar).getAllByRole("button").at(-1)!.textContent).toBe("Exit");
    expect(within(bar).getAllByRole("button").at(-2)).toBe(button);
    expect(panel.getAttribute("data-variant")).toBe("window");
    expect(panel.getAttribute("data-side")).toBe("right");
    await waitFor(() => expect(document.activeElement).toBe(screen.getByTestId("assistant-box")));
    expect(await axeViolations()).toEqual([]);
    fireEvent.keyDown(screen.getByTestId("assistant-box"), { key: "Escape" });
    await waitFor(() => expect(screen.queryByTestId("assistant-panel")).toBeNull());
    await waitFor(() => expect(document.activeElement).toBe(screen.getByTestId("assistant-button")));
  });

  it("leaves the focus on the bar when the full screen opens with the window already open", async () => {
    // The panel opened on Home, then the full screen opened in the same page: the window is open there too.
    const { fake } = host();
    const router = open(fake, "/admin/");
    fireEvent.click(await screen.findByTestId("assistant-button"));
    await screen.findByTestId("assistant-panel");
    await act(() => router.navigate({ href: at("shared") }));
    await frame();
    const bar = await screen.findByRole("toolbar", { name: "Preview" });
    expect((await screen.findByTestId("assistant-panel")).getAttribute("data-variant")).toBe("window");
    expect(bar.contains(document.activeElement)).toBe(true);
  });

  it("points at a region of the page: the chip names its field and entry, and the next message carries it with the page and the value", async () => {
    const hold = gate();
    const script = scriptTurn([], { person: "Make it shorter", parts: [{ say: "Shorter it is." }], hold: { after: 1, until: hold.until } });
    const { fake, iframe, panel } = await openWindow("shared", undefined, { turn: () => turnAnswer(script) });
    const pointButton = within(panel).getByTestId("assistant-point");
    expect(pointButton.textContent).toBe("Point");
    fireEvent.click(pointButton);
    // Pointing is on: the overlay was asked, and the panel says what to do.
    expect(siteOf(iframe).postMessage).toHaveBeenCalledWith({ type: "aronia:point", version: PREVIEW_PROTOCOL_VERSION, on: true }, SITE_ORIGIN);
    expect((await within(panel).findByTestId("assistant-pointing")).textContent).toContain("Click something on the page");
    expect(panel.getAttribute("data-pointing")).toBe("true");
    // Stop pointing takes the focus from the Point button it replaced.
    expect(document.activeElement).toBe(within(panel).getByTestId("assistant-point-stop"));
    fromSite(iframe, { type: "aronia:focus", version: PREVIEW_PROTOCOL_VERSION, entry: ID, locale: "en", path: "heading" });
    const chip = await within(panel).findByTestId("assistant-pointed");
    expect(chip.textContent).toContain("Heading on Hello");
    expect(panel.getAttribute("data-pointing")).toBeNull();
    // The focus comes back to the box to ask about it.
    await waitFor(() => expect(document.activeElement).toBe(screen.getByTestId("assistant-box")));
    expect(await axeViolations()).toEqual([]);
    fireEvent.change(screen.getByTestId("assistant-box"), { target: { value: "Make it shorter" } });
    fireEvent.click(screen.getByTestId("assistant-send"));
    await waitFor(() => expect(turns(fake)).toHaveLength(1));
    const context = (turns(fake)[0]!.body as { context: { [key: string]: Json } }).context;
    expect(context["route"]).toBe("/admin/preview");
    expect(context["layer"]).toBe("shared");
    expect(context["page"]).toEqual({ site: "main", path: "/news/hello", locale: "en", entry: ID });
    expect(context["entry"]).toBe(ID);
    // Where, never what: the host reads the value as the person's assistant.
    expect(context["pointed"]).toEqual({ entry: ID, locale: "en", path: "heading", changeset: null });
    // Sent: the chip goes with the message, which says what it pointed at.
    expect(within(panel).queryByTestId("assistant-pointed")).toBeNull();
    expect((await within(panel).findByTestId("assistant-person-pointed")).textContent).toContain("Heading on Hello");
    hold.release();
    await within(panel).findByText("Shorter it is.");
  });

  it("reads a nested field's label and value, and another entry's from entries.get at the layer", async () => {
    const { fake, iframe, panel } = await openWindow(CS);
    expect((await point(iframe, "hero.headline")).textContent).toContain("Hero headline on Hello");
    const chip = await point(iframe, "name", AUTHOR, "");
    await waitFor(() => expect(chip.textContent).toContain("Name on Ingrid"));
    expect(fake.calls.some((c) => pathOf(c) === `${BASE}/entries/${AUTHOR}` && url(c).searchParams.get("changeset") === CS)).toBe(true);
    // The context names the layer the page showed, where the host reads it.
    expect(pointedContext({ entry: AUTHOR, locale: null, path: "name", field: "Name", title: "Ingrid", changeset: CS })).toEqual({ entry: AUTHOR, locale: null, path: "name", changeset: CS });
    void panel;
  });

  it("makes no chip of a region that isn't an entry's field", async () => {
    const { iframe, panel } = await openWindow();
    fireEvent.click(within(panel).getByTestId("assistant-point"));
    await within(panel).findByTestId("assistant-pointing");
    fromSite(iframe, { type: "aronia:focus", version: PREVIEW_PROTOCOL_VERSION, entry: "not-an-id", locale: "en", path: "heading" }, false);
    fireEvent.click(within(panel).getByTestId("assistant-point"));
    fromSite(iframe, { type: "aronia:focus", version: PREVIEW_PROTOCOL_VERSION, entry: ID, locale: "en", path: "heading[0]" }, false);
    await act(() => new Promise((r) => setTimeout(r, 20)));
    expect(within(panel).queryByTestId("assistant-pointed")).toBeNull();
  });

  it("ends pointing with Escape in the panel without closing it, and with Stop pointing; an end from the page too", async () => {
    const { iframe, panel } = await openWindow();
    fireEvent.click(within(panel).getByTestId("assistant-point"));
    await within(panel).findByTestId("assistant-pointing");
    fireEvent.keyDown(screen.getByTestId("assistant-box"), { key: "Escape" });
    await waitFor(() => expect(within(panel).queryByTestId("assistant-pointing")).toBeNull());
    expect(siteOf(iframe).postMessage).toHaveBeenLastCalledWith({ type: "aronia:point", version: PREVIEW_PROTOCOL_VERSION, on: false }, SITE_ORIGIN);
    expect(screen.getByTestId("assistant-panel")).toBe(panel);
    fireEvent.click(within(panel).getByTestId("assistant-point"));
    fireEvent.click(await within(panel).findByTestId("assistant-point-stop"));
    await waitFor(() => expect(within(panel).queryByTestId("assistant-pointing")).toBeNull());
    expect(document.activeElement).toBe(screen.getByTestId("assistant-box"));
    // Escape on the page: the overlay says so.
    fireEvent.click(within(panel).getByTestId("assistant-point"));
    await within(panel).findByTestId("assistant-pointing");
    fromSite(iframe, { type: "aronia:point", version: PREVIEW_PROTOCOL_VERSION, on: false });
    await waitFor(() => expect(within(panel).queryByTestId("assistant-pointing")).toBeNull());
    // Nothing pointed at: no chip.
    expect(within(panel).queryByTestId("assistant-pointed")).toBeNull();
  });

  it("says when the page can't be pointed at", async () => {
    const { panel } = await openWindow("shared", ["stega", "patch", "edit"]);
    const button = within(panel).getByTestId("assistant-point");
    expect(button.hasAttribute("disabled") || button.getAttribute("aria-disabled") === "true" || button.hasAttribute("data-disabled")).toBe(true);
    expect(within(panel).getByTestId("assistant-point-cant").textContent).toBe("This page can't be pointed at.");
  });

  it("removes the chip, and then sends nothing pointed at", async () => {
    const { fake, iframe, panel } = await openWindow("shared", undefined, { turn: () => turnAnswer(scriptTurn([], { person: "Hi", parts: [{ say: "Hello." }] })) });
    await point(iframe);
    fireEvent.click(within(panel).getByRole("button", { name: "Remove Heading on Hello" }));
    expect(within(panel).queryByTestId("assistant-pointed")).toBeNull();
    expect(document.activeElement).toBe(screen.getByTestId("assistant-box"));
    fireEvent.change(screen.getByTestId("assistant-box"), { target: { value: "Hi" } });
    fireEvent.click(screen.getByTestId("assistant-send"));
    await waitFor(() => expect(turns(fake)).toHaveLength(1));
    expect((turns(fake)[0]!.body as { context: { [key: string]: Json } }).context).not.toHaveProperty("pointed");
  });

  it("puts the chip back when the message is refused before its turn starts", async () => {
    const { iframe, panel } = await openWindow("shared", undefined, {
      turn: () => ({ status: 429, body: { type: "about:blank", title: "Too many", status: 429, code: "rate_limited", reason: "budgetSpent", detail: "Spent." } }) as never,
    });
    await point(iframe);
    fireEvent.change(screen.getByTestId("assistant-box"), { target: { value: "Shorter" } });
    fireEvent.click(screen.getByTestId("assistant-send"));
    await waitFor(() => expect((screen.getByTestId("assistant-box") as HTMLTextAreaElement).value).toBe("Shorter"));
    expect((await within(panel).findByTestId("assistant-pointed")).textContent).toContain("Heading on Hello");
  });

  it("follows the conversation's changeset: the assistant's first write switches the preview to its layer, keeping the window", async () => {
    const script = scriptTurn([], {
      person: "Make the heading shorter",
      changeset: { id: CS, title: "Assistant: Make the heading shorter", made: true },
      parts: [{ call: { id: "c1", tool: "update_entry", input: { entry: ID, locale: "en", set: { heading: "Hi" } }, result: { entry: { id: ID, sys: { title: "Hi" } } }, wrote: { entry: ID, locale: "en" } } }, { say: "Done." }],
    });
    const { fake, tokens, router, panel } = await openWindow("shared", undefined, { turn: () => turnAnswer(script) });
    expect(tokens).toEqual([{ site: "main", shared: true, language: "en" }]);
    fireEvent.change(screen.getByTestId("assistant-box"), { target: { value: "Make the heading shorter" } });
    fireEvent.click(screen.getByTestId("assistant-send"));
    await waitFor(() => expect((router.state.location.search as { layer?: string }).layer).toBe(CS));
    // A token for the changeset's stack, the frame at the same page, the bar naming the changeset.
    await waitFor(() => expect(tokens.at(-1)).toEqual({ site: "main", changesets: [CS], language: "en" }));
    await waitFor(() => expect(within(screen.getByRole("toolbar", { name: "Preview" })).getByText("Assistant: Make the heading shorter")).toBeTruthy());
    expect((router.state.location.search as { path?: string }).path).toBe("/news/hello");
    // The window stayed, with its conversation and the focus, and says what the changeset's preview shows.
    expect((await within(panel).findByTestId("assistant-followed")).textContent).toContain("Unpublished shared drafts aren't shown here");
    expect(screen.getByTestId("assistant-panel")).toBe(panel);
    await within(panel).findByText("Done.");
    expect(panel.contains(document.activeElement)).toBe(true);
    // The page already shows the changeset, so the editor's offer to work in it isn't made here.
    expect(within(panel).queryByTestId("assistant-switch")).toBeNull();
    expect(JSON.parse(sessionStorage.getItem(storageKey(USER))!).changeset.id).toBe(CS);
    void fake;
  });

  it("doesn't take the person back to its changeset when they chose another layer mid-turn: the panel offers it", async () => {
    const hold = gate();
    const script = scriptTurn([], {
      person: "Shorter",
      changeset: { id: CS, title: "Assistant: Shorter", made: true },
      parts: [{ call: { id: "c1", tool: "update_entry", input: { entry: ID }, result: { entry: { id: ID } }, wrote: { entry: ID, locale: "en" } } }, { say: "Done." }],
      hold: { after: 0, until: hold.until },
    });
    const { router, panel } = await openWindow("shared", undefined, { turn: () => turnAnswer(script) });
    fireEvent.change(screen.getByTestId("assistant-box"), { target: { value: "Shorter" } });
    fireEvent.click(screen.getByTestId("assistant-send"));
    await waitFor(() => expect(screen.getByTestId("assistant-panel").querySelector('[aria-busy="true"]')).not.toBeNull());
    // The person looks at another changeset meanwhile.
    await act(() => router.navigate({ href: at(MINE) }));
    hold.release();
    await within(screen.getByTestId("assistant-panel")).findByText("Done.");
    expect((router.state.location.search as { layer?: string }).layer).toBe(MINE);
    const offer = await screen.findByTestId("assistant-follow-offer");
    expect(offer.textContent).toContain("You are looking at another layer");
    expect(screen.queryByTestId("assistant-followed")).toBeNull();
    fireEvent.click(within(offer).getByTestId("assistant-follow-yes"));
    await waitFor(() => expect((router.state.location.search as { layer?: string }).layer).toBe(CS));
    expect(screen.queryByTestId("assistant-follow-offer")).toBeNull();
    void panel;
  });

  it("goes back to the shared drafts from the notice after following", async () => {
    const script = scriptTurn([], {
      person: "Shorter",
      changeset: { id: CS, title: "Assistant: Shorter", made: true },
      parts: [{ call: { id: "c1", tool: "update_entry", input: { entry: ID }, result: { entry: { id: ID } }, wrote: { entry: ID, locale: "en" } } }, { say: "Done." }],
    });
    const { router } = await openWindow("shared", undefined, { turn: () => turnAnswer(script) });
    fireEvent.change(screen.getByTestId("assistant-box"), { target: { value: "Shorter" } });
    fireEvent.click(screen.getByTestId("assistant-send"));
    const notice = await screen.findByTestId("assistant-followed");
    expect(await axeViolations()).toEqual([]);
    fireEvent.click(within(notice).getByTestId("assistant-followed-shared"));
    await waitFor(() => expect((router.state.location.search as { layer?: string }).layer).toBe("shared"));
    expect(screen.queryByTestId("assistant-followed")).toBeNull();
  });

  it("re-reads the page's entry when the assistant writes it at the layer shown", async () => {
    const script = scriptTurn([], {
      person: "Shorter",
      changeset: { id: CS, title: "Assistant: Shorter" },
      parts: [{ call: { id: "c1", tool: "update_entry", input: { entry: ID }, result: {}, wrote: { entry: ID, locale: "en" } } }, { say: "Done." }],
    });
    const { fake } = await openWindow(CS, undefined, { turn: () => turnAnswer(script) });
    const reads = () => fake.calls.filter((c) => pathOf(c) === `${BASE}/entries/${ID}` && c.method === "GET").length;
    const before = reads();
    fireEvent.change(screen.getByTestId("assistant-box"), { target: { value: "Shorter" } });
    fireEvent.click(screen.getByTestId("assistant-send"));
    await screen.findByText("Done.");
    await waitFor(() => expect(reads()).toBeGreaterThan(before));
  });

  it("works in an open changeset the person chooses, sends it as the turn's, and leaves it on New conversation", async () => {
    const script = scriptTurn([], { person: "Hi", changeset: { id: MINE, title: "Spring campaign" }, parts: [{ say: "Hello." }] });
    const { fake, panel } = await openWindow("shared", undefined, { turn: () => turnAnswer(script) });
    const choice = await within(panel).findByTestId("assistant-work-in");
    expect(choice.textContent).toContain("A new changeset");
    fireEvent.click(within(choice).getByRole("button"));
    fireEvent.click(await screen.findByRole("option", { name: "Spring campaign" }));
    await waitFor(() => expect(within(panel).getByTestId("assistant-work-in").textContent).toContain("added as a contributor to this changeset"));
    fireEvent.change(screen.getByTestId("assistant-box"), { target: { value: "Hi" } });
    fireEvent.click(screen.getByTestId("assistant-send"));
    await within(panel).findByText("Hello.");
    expect((turns(fake)[0]!.body as { changeset: string }).changeset).toBe(MINE);
    // Once asked, the choice is gone; New conversation leaves a chosen changeset as it is, asking nothing.
    expect(within(panel).queryByTestId("assistant-work-in")).toBeNull();
    fireEvent.click(within(panel).getByTestId("assistant-new"));
    expect(screen.queryByTestId("assistant-new-dialog")).toBeNull();
    await waitFor(() => expect(within(panel).queryByText("Hello.")).toBeNull());
    expect(fake.calls.some((c) => pathOf(c).endsWith("/abandon"))).toBe(false);
  });

  it("moves to the other side and folds, remembered per browser", async () => {
    const { panel } = await openWindow();
    fireEvent.click(within(panel).getByRole("button", { name: "Move the assistant to the left" }));
    expect(panel.getAttribute("data-side")).toBe("left");
    fireEvent.click(within(panel).getByRole("button", { name: "Fold the assistant" }));
    expect(panel.getAttribute("data-folded")).toBe("true");
    expect(within(panel).queryByTestId("assistant-box")).toBeNull();
    expect(localStorage.getItem(WINDOW_KEY)).toBe("left folded");
    expect(await axeViolations()).toEqual([]);
    fireEvent.click(within(panel).getByRole("button", { name: "Unfold the assistant" }));
    expect(within(panel).getByTestId("assistant-box")).toBeTruthy();
    expect(localStorage.getItem(WINDOW_KEY)).toBe("left");
  });

  it("drops a pointed element whose read comes back after the message went", async () => {
    const read = gate();
    const { fake, iframe, panel } = await openWindow("shared", undefined, {
      authorRead: read.until,
      turn: () => turnAnswer(scriptTurn([], { person: "Hi", parts: [{ say: "Hello." }] })),
    });
    fireEvent.click(within(panel).getByTestId("assistant-point"));
    fromSite(iframe, { type: "aronia:focus", version: PREVIEW_PROTOCOL_VERSION, entry: AUTHOR, locale: "", path: "name" }, false);
    fireEvent.change(screen.getByTestId("assistant-box"), { target: { value: "Hi" } });
    fireEvent.click(screen.getByTestId("assistant-send"));
    await within(panel).findByText("Hello.");
    expect((turns(fake)[0]!.body as { context: { [key: string]: Json } }).context).not.toHaveProperty("pointed");
    read.release();
    await new Promise((r) => setTimeout(r, 30));
    expect(within(panel).queryByTestId("assistant-pointed")).toBeNull();
  });

  it("waits for an edit on the page to end before following the assistant's changeset", async () => {
    const script = scriptTurn([], {
      person: "Make the heading shorter",
      changeset: { id: CS, title: "Assistant: Make the heading shorter", made: true },
      parts: [{ call: { id: "c1", tool: "update_entry", input: { entry: ID, locale: "en", set: { summary: "Short." } }, result: { entry: { id: ID, sys: { title: "Hello" } } }, wrote: { entry: ID, locale: "en" } } }, { say: "Done." }],
    });
    const { router, iframe, panel } = await openWindow("shared", undefined, { turn: () => turnAnswer(script) });
    const edit = (phase: string, value: string): Json => ({ type: "aronia:edit", version: PREVIEW_PROTOCOL_VERSION, entry: ID, locale: "en", path: "heading", value, phase });
    act(() => iframe.focus());
    fromSite(iframe, edit("start", "Hello"));
    expect(await screen.findByTestId("fs-editing")).toBeTruthy();
    fireEvent.change(screen.getByTestId("assistant-box"), { target: { value: "Make the heading shorter" } });
    fireEvent.click(screen.getByTestId("assistant-send"));
    await within(panel).findByText("Done.");
    // The write came while the person was typing on the page: the layer stays until the edit ends.
    expect((router.state.location.search as { layer?: string }).layer).toBe("shared");
    act(() => iframe.focus());
    fromSite(iframe, edit("commit", "Hello"));
    await waitFor(() => expect((router.state.location.search as { layer?: string }).layer).toBe(CS));
  });

  it("names the pointed field in the transcript in the admin's language, and opens an answer's links in a new tab", async () => {
    const translated = { ...(manifest as { [key: string]: Json }), labels: { nb: { "article.heading": "Overskrift" } } };
    const context = { route: "/admin/preview", pointed: { entry: ID, locale: "en", path: "heading", layer: "shared", field: "Heading", fieldId: "article.heading", title: "Hello", value: "Hello" } };
    const before = scriptTurn([], { person: "Shorter", context, parts: [{ say: "Ok, as [the guide](https://docs.example.org/guide) says." }] }).messages;
    sessionStorage.setItem(storageKey(USER), JSON.stringify({ model: "default", changeset: null, messages: before, pending: null, end: null }));
    const { fake } = host({ manifest: translated });
    render(
      <FakeAdmin services={servicesFor(fake, { previewUrl: PREVIEW, assistant: { models: ["default"], budget: false }, browserLanguages: ["nb-NO"] })} queries={testQueryClient()}>
        <RouterProvider router={memoryRouter("/admin/")} />
      </FakeAdmin>,
    );
    fireEvent.click(await screen.findByRole("button", { name: "Assistent" }));
    const panel = await screen.findByTestId("assistant-panel");
    await waitFor(() => expect(within(panel).getByTestId("assistant-person-pointed").textContent).toContain("Overskrift"));
    // A link in an answer opens in a new tab, away from the admin.
    const link = within(panel).getByRole("link", { name: "the guide" });
    expect(link.getAttribute("target")).toBe("_blank");
    expect(link.getAttribute("rel")).toContain("noopener");
  });

  it("is in Norwegian with a Norwegian person", async () => {
    const { fake } = host();
    const router = memoryRouter(at("shared"));
    render(
      <FakeAdmin services={servicesFor(fake, { previewUrl: PREVIEW, assistant: { models: ["default"], budget: false }, browserLanguages: ["nb-NO"] })} queries={testQueryClient()}>
        <RouterProvider router={router} />
      </FakeAdmin>,
    );
    const iframe = await frame();
    fromSite(iframe, ready());
    fireEvent.click(await screen.findByRole("button", { name: "Assistent" }));
    const panel = await screen.findByTestId("assistant-panel");
    expect(within(panel).getByTestId("assistant-point").textContent).toBe("Pek");
    expect(await axeViolations()).toEqual([]);
  });
});

describe("a focus from the page while not pointing", () => {
  it("still needs the frame to have the focus (only the pointed region does without it)", async () => {
    const { iframe, panel } = await openWindow();
    fromSite(iframe, { type: "aronia:focus", version: PREVIEW_PROTOCOL_VERSION, entry: AUTHOR, locale: "en", path: "name" }, false);
    await act(() => new Promise((r) => setTimeout(r, 20)));
    expect(within(panel).queryByTestId("assistant-pointed")).toBeNull();
    expect(screen.queryByTestId("fs-edit-other")).toBeNull();
  });
});

describe("pointing beside the editor's pane", () => {
  it("points at the page the pane shows, labelled from the form, and saves what is typed before the turn", async () => {
    const { fake } = host({ turn: () => turnAnswer(scriptTurn([], { person: "Shorter", parts: [{ say: "Ok." }] })) });
    open(fake, `/admin/entries/${ID}?locale=en`);
    await screen.findByTestId("entry-editor");
    const iframe = await frame();
    fromSite(iframe, { ...(ready() as { [key: string]: Json }) });
    const heading = await screen.findByRole("textbox", { name: /Heading/ });
    fireEvent.change(heading, { target: { value: "Hello there" } });
    fireEvent.click(await screen.findByTestId("assistant-button"));
    const panel = await screen.findByTestId("assistant-panel");
    expect(panel.getAttribute("data-variant")).toBe("docked");
    const chip = await point(iframe);
    expect(chip.textContent).toContain("Heading on Hello there");
    fireEvent.change(screen.getByTestId("assistant-box"), { target: { value: "Shorter" } });
    fireEvent.click(screen.getByTestId("assistant-send"));
    await waitFor(() => expect(turns(fake)).toHaveLength(1));
    // The form's change went out before the turn, so the host reads "Hello there".
    const save = fake.calls.findIndex((c) => c.method === "PATCH" && pathOf(c) === `${BASE}/entries/${ID}`);
    expect(save).toBeGreaterThanOrEqual(0);
    expect(save).toBeLessThan(fake.calls.indexOf(turns(fake)[0]!));
    expect((fake.calls[save]!.body as { set: { [key: string]: Json } }).set["heading"]).toBe("Hello there");
  });

  it("sends nothing while what was typed isn't saved, and says so", async () => {
    const { fake } = host({
      turn: () => turnAnswer(scriptTurn([], { person: "Shorter", parts: [{ say: "Ok." }] })),
      patch: () => ({ status: 409, body: { type: "about:blank", title: "Conflict", status: 409, code: "conflict", reason: "draftLeased", detail: "Kari is editing it." } }),
    });
    open(fake, `/admin/entries/${ID}?locale=en`);
    await screen.findByTestId("entry-editor");
    const iframe = await frame();
    fromSite(iframe, { ...(ready() as { [key: string]: Json }) });
    fireEvent.change(await screen.findByRole("textbox", { name: /Heading/ }), { target: { value: "Hello there" } });
    fireEvent.click(await screen.findByTestId("assistant-button"));
    const panel = await screen.findByTestId("assistant-panel");
    await point(iframe);
    fireEvent.change(screen.getByTestId("assistant-box"), { target: { value: "Shorter" } });
    fireEvent.click(screen.getByTestId("assistant-send"));
    expect((await within(panel).findByTestId("assistant-unsaved")).textContent).toContain("aren't all saved");
    expect(turns(fake)).toHaveLength(0);
    expect((screen.getByTestId("assistant-box") as HTMLTextAreaElement).value).toBe("Shorter");
    expect(within(panel).getByTestId("assistant-pointed")).toBeTruthy();
  });

  it("offers no pointer while the narrow arrangement's preview sheet is closed", async () => {
    (window as unknown as { happyDOM: { setViewport(v: { width: number; height: number }): void } }).happyDOM.setViewport({ width: 900, height: 900 });
    const { fake } = host();
    open(fake, `/admin/entries/${ID}?locale=en`);
    await screen.findByTestId("entry-editor");
    // Opened once, the sheet's pane offers Point; closed (kept, hidden), it doesn't.
    fireEvent.click(await screen.findByTestId("editor-preview-open"));
    const iframe = await frame();
    fromSite(iframe, ready());
    fireEvent.click(await screen.findByTestId("preview-close"));
    await waitFor(() => expect(screen.getByTestId("preview-frame").closest("[hidden]")).not.toBeNull());
    fireEvent.click(await screen.findByTestId("assistant-button"));
    const panel = await screen.findByTestId("assistant-panel");
    await act(() => new Promise((r) => setTimeout(r, 20)));
    expect(within(panel).queryByTestId("assistant-point")).toBeNull();
    fireEvent.keyDown(screen.getByTestId("assistant-box"), { key: "Escape" });
    fireEvent.click(await screen.findByTestId("editor-preview-open"));
    fireEvent.click(await screen.findByTestId("assistant-button"));
    expect(await within(await screen.findByTestId("assistant-panel")).findByTestId("assistant-point")).toBeTruthy();
  });
});

describe("pointing's helpers", () => {
  const model = readForm(manifest, "en");
  it("finds a field by its path, into components and lists by key", () => {
    const fields = { heading: "Hello", hero: { key: "h1", type: "hero", fields: { headline: "Spring" } } };
    expect(fieldAtPath(model, "article", fields, "heading")?.value).toBe("Hello");
    expect(fieldAtPath(model, "article", fields, "hero.headline")?.field.label).toBe("Hero headline");
    expect(fieldAtPath(model, "article", fields, "hero.headline")?.value).toBe("Spring");
    expect(fieldAtPath(model, "article", fields, "nothing")).toBeNull();
    expect(fieldAtPath(model, "unknown", fields, "heading")).toBeNull();
  });

  it("writes the context's pointed element as a reference, and takes only an entry's field paths", () => {
    expect(pointedContext({ entry: ID, locale: "en", path: "heading", field: "Heading", title: "Hello", changeset: null, flush: () => Promise.resolve(true) })).toEqual({ entry: ID, locale: "en", path: "heading", changeset: null });
    expect(pointable({ entry: ID, locale: "en", path: "sections[k:7Hq2].headline" })).toBe(true);
    expect(pointable({ entry: ID, locale: "en", path: "seo.title" })).toBe(true);
    expect(pointable({ entry: "x", locale: "en", path: "heading" })).toBe(false);
    expect(pointable({ entry: ID, locale: "en", path: "" })).toBe(false);
    expect(pointable({ entry: ID, locale: "en", path: "[k:a].b" })).toBe(false);
    expect(pointable({ entry: ID, locale: "en", path: "heading..x" })).toBe(false);
    expect(pointable({ entry: ID, locale: "en", path: "a".repeat(301) })).toBe(false);
    // The core's field keys start with a lowercase letter: a path the host would refuse isn't pointable either.
    expect(pointable({ entry: ID, locale: "en", path: "_internal" })).toBe(false);
    expect(pointable({ entry: ID, locale: "en", path: "Heading" })).toBe(false);
    expect(pointable({ entry: ID, locale: "en", path: "items[k:_a].b" })).toBe(false);
  });

  it("reads what a turn's context said was pointed at into the person's message", () => {
    expect(pointedIn('<context>\n{"pointed":{"field":"Heading","title":"Hello","fieldId":"article.heading"}}\n</context>')).toEqual({ field: "Heading", title: "Hello", fieldId: "article.heading" });
    expect(pointedIn('<context>\n{"route":"/admin/"}\n</context>')).toBeNull();
    expect(pointedIn("<context>not json</context>")).toBeNull();
    const messages = scriptTurn([], { person: "Shorter", context: { pointed: { field: "Heading", title: "Hello" } }, parts: [{ say: "Ok." }] }).messages;
    expect(transcript(messages)[0]).toMatchObject({ kind: "person", text: "Shorter", pointed: { field: "Heading", title: "Hello" } });
  });
});

const edit = (phase: string, value: string): Json => ({ type: "aronia:edit", version: PREVIEW_PROTOCOL_VERSION, entry: ID, locale: "en", path: "heading", value, phase });
const ok = () => turnAnswer(scriptTurn([], { person: "Shorter", parts: [{ say: "Ok." }] }));
const made = (hold?: { after: number; until: Promise<unknown> }) => scriptTurn([], {
  person: "Shorter", changeset: { id: CS, title: "Assistant: Shorter", made: true },
  parts: [{ call: { id: "c1", tool: "update_entry", input: { entry: ID }, result: { entry: { id: ID } }, wrote: { entry: ID, locale: "en" } } }, { say: "Done." }],
  ...(hold ? { hold } : {}),
});
const tick = (ms = 40) => act(() => new Promise((r) => setTimeout(r, ms)));
describe("the window while something waits", () => {
  it("typing while the page's edit saves is kept", async () => {
    const g = gate();
    const { iframe } = await openWindow("shared", undefined, { turn: ok, hold: g.until });
    await point(iframe);
    act(() => iframe.focus());
    fromSite(iframe, edit("start", "Hello"));
    fromSite(iframe, edit("input", "Hello there"));
    fromSite(iframe, edit("commit", "Hello there"));
    const box = screen.getByTestId("assistant-box") as HTMLTextAreaElement;
    fireEvent.change(box, { target: { value: "Shorter" } });
    fireEvent.click(screen.getByTestId("assistant-send"));
    await tick();
    // Sent, and waiting: nothing has gone out yet, and the box is the next message's.
    expect(box.value).toBe("");
    fireEvent.change(box, { target: { value: "And keep the date" } });
    g.release();
    await screen.findByText("Ok.");
    expect(box.value).toBe("And keep the date");
  });
  it("the unsaved notice is about the chip that failed only", async () => {
    const { iframe, panel } = await openWindow("shared", undefined, { turn: ok, patch: () => ({ status: 409, body: { type: "about:blank", title: "Conflict", status: 409, code: "conflict", reason: "draftLeased", detail: "x" } }) });
    await point(iframe);
    act(() => iframe.focus());
    fromSite(iframe, edit("start", "Hello"));
    fromSite(iframe, edit("input", "Hello there"));
    fromSite(iframe, edit("commit", "Hello there"));
    fireEvent.change(screen.getByTestId("assistant-box"), { target: { value: "Shorter" } });
    fireEvent.click(screen.getByTestId("assistant-send"));
    await within(panel).findByTestId("assistant-unsaved");
    fireEvent.click(within(panel).getByTestId("assistant-pointed-clear"));
    await point(iframe, "name", AUTHOR, "");
    expect(within(panel).queryByTestId("assistant-unsaved")?.textContent ?? null).toBeNull();
  });
  it("closing the window from the bar ends pointing", async () => {
    const { iframe, panel } = await openWindow("shared", undefined, { turn: ok });
    fireEvent.click(within(panel).getByTestId("assistant-point"));
    await within(panel).findByTestId("assistant-pointing");
    fireEvent.click(screen.getByTestId("assistant-button"));
    await tick();
    expect(screen.queryByTestId("assistant-panel")).toBeNull();
    expect(siteOf(iframe).postMessage).toHaveBeenLastCalledWith({ type: "aronia:point", version: PREVIEW_PROTOCOL_VERSION, on: false }, SITE_ORIGIN);
  });
  it("abandoning the followed changeset leaves its layer", async () => {
    const { router, panel } = await openWindow("shared", undefined, { turn: () => turnAnswer(made()) });
    fireEvent.change(screen.getByTestId("assistant-box"), { target: { value: "Shorter" } });
    fireEvent.click(screen.getByTestId("assistant-send"));
    await within(panel).findByTestId("assistant-followed");
    await within(panel).findByText("Done.");
    fireEvent.click(within(panel).getByTestId("assistant-new"));
    fireEvent.click(await screen.findByTestId("assistant-abandon"));
    await waitFor(() => expect(screen.queryByTestId("assistant-new-dialog")).toBeNull());
    await tick(100);
    expect((router.state.location.search as { layer?: string }).layer).toBe("shared");
  });
  it("a deferred follow whose layer the person left is offered", async () => {
    const { router, iframe, panel } = await openWindow("shared", undefined, { turn: () => turnAnswer(made()) });
    act(() => iframe.focus());
    fromSite(iframe, edit("start", "Hello"));
    await screen.findByTestId("fs-editing");
    fireEvent.change(screen.getByTestId("assistant-box"), { target: { value: "Shorter" } });
    fireEvent.click(screen.getByTestId("assistant-send"));
    await within(panel).findByText("Done.");
    await act(() => router.navigate({ href: at(MINE) }));
    await tick(100);
    expect(screen.queryByTestId("assistant-follow-offer")).not.toBeNull();
  });
  it("a folded window says a confirmation waits", async () => {
    const g = gate();
    const script = scriptTurn([], { person: "Delete", changeset: { id: CS, title: "A", made: true }, parts: [{ say: "Deleting." }, { call: { id: "c9", tool: "delete_entry", input: { entry: ID }, outcome: "confirm", dryRun: {} } }], hold: { after: 1, until: g.until } });
    const { panel } = await openWindow("shared", undefined, { turn: () => turnAnswer(script) });
    fireEvent.change(screen.getByTestId("assistant-box"), { target: { value: "Delete" } });
    fireEvent.click(screen.getByTestId("assistant-send"));
    await tick();
    fireEvent.click(within(panel).getByTestId("assistant-fold"));
    g.release();
    expect((await within(panel).findByTestId("assistant-folded-note")).textContent).toContain("Waiting for your answer");
    expect(within(panel).getByTestId("assistant-status").textContent).toBe("Waiting for your answer");
    fireEvent.click(within(panel).getByTestId("assistant-fold"));
    expect(within(panel).getByTestId("assistant-confirm")).toBeTruthy();
  });
  it("a value with the closing tag keeps the label", () => {
    expect(pointedIn('<context>\n' + JSON.stringify({ pointed: { field: "Heading", title: "T", value: "a </context> b" } }).replaceAll("<", "\\u003c") + '\n</context>')).not.toBeNull();
  });
  it("takes the message back when it is stopped while the page's edit saves", async () => {
    const g = gate();
    const { fake, iframe } = await openWindow("shared", undefined, { turn: ok, hold: g.until });
    await point(iframe);
    act(() => iframe.focus());
    fromSite(iframe, edit("start", "Hello"));
    fromSite(iframe, edit("input", "Hello there"));
    fromSite(iframe, edit("commit", "Hello there"));
    fireEvent.change(screen.getByTestId("assistant-box"), { target: { value: "Shorter" } });
    fireEvent.click(screen.getByTestId("assistant-send"));
    fireEvent.click(await screen.findByTestId("assistant-stop"));
    await waitFor(() => expect((screen.getByTestId("assistant-box") as HTMLTextAreaElement).value).toBe("Shorter"));
    expect(screen.getByTestId("assistant-pointed")).toBeTruthy();
    g.release();
    await tick();
    expect(turns(fake)).toHaveLength(0);
  });
});
