// The assistant's pointing on the stage, against the fake host (docs/spec/13-admin.md#the-assistant-m22): Point turns
// pointing on through `aronia:point`; the region pointed at becomes a chip with its field and entry; its reference (never
// its value: the host reads it) goes with the next message's context, then the chip is cleared, after the form's own
// changes are saved; regions that aren't an entry's field are refused; Escape and Stop pointing; a page that can't be
// pointed at; no pointer while a drawer lies over the page; working in an open changeset the person chose; and the
// pointing helpers.
import { PREVIEW_PROTOCOL_VERSION } from "@aronia-cms/preview/protocol";
import { RouterProvider } from "@tanstack/react-router";
import { act, cleanup, fireEvent, render, screen, waitFor, within } from "@testing-library/react";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { axeViolations, fakeHost, keepDrawer, servicesFor, type Call, type Json } from "./harness.js";
import { accessOf, FakeAdmin, testQueryClient } from "../testing/fakeHost.js";
import { gate, scriptTurn, turnAnswer } from "../testing/assistantScript.js";
import { memoryRouter } from "../src/router.js";
import { readForm } from "../src/model/form.js";
import { fieldAtPath, pointable, pointedContext } from "../src/assistant/pointing.js";
import { pointedIn, storageKey, transcript } from "../src/assistant/conversation.js";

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
      if (new URL(call.path, "https://cms.example.com").searchParams.get("path") === "/search") return { status: 404, body: { type: "about:blank", title: "Not found", status: 404, code: "not_found", reason: "route" } };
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
const at = (changeset: string | null) => `/admin/entries/${ID}?locale=en&mode=edit${changeset ? `&changeset=${changeset}` : ""}`;
const turns = (fake: { calls: Call[] }) => fake.calls.filter((c) => pathOf(c) === `${BASE}/assistant/turns`);

/** The article on the stage with its overlay listening, and the assistant's tab open in the panel. */
async function openPanel(changeset: string | null = null, features?: string[], options: Options = {}) {
  const { fake, tokens } = host(options);
  const router = open(fake, at(changeset));
  await screen.findByTestId("editor-drawer-toggle");
  const iframe = await frame();
  fromSite(iframe, ready(features));
  fireEvent.click(await screen.findByTestId("panel-tab-assistant"));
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

it("names the page in the turn's context on an address without an entry, by its own address and behind an open entry", async () => {
  const script = () => scriptTurn([], { person: "What is this?", parts: [{ say: "A search page." }] });
  const ask = async (fake: { calls: Call[] }) => {
    fireEvent.change(await screen.findByTestId("assistant-box"), { target: { value: "What is this?" } });
    fireEvent.click(screen.getByTestId("assistant-send"));
    await waitFor(() => expect(turns(fake)).toHaveLength(1));
    return (turns(fake)[0]!.body as { context: { [key: string]: Json } }).context;
  };
  const { fake, iframe } = await openPanel(null, undefined, { turn: () => turnAnswer(script()) });
  fromSite(iframe, { type: "aronia:ready", version: PREVIEW_PROTOCOL_VERSION, path: "/search", features: ["stega"] });
  await screen.findByTestId("no-entry");
  const behind = await ask(fake);
  expect(behind).toMatchObject({ layer: "shared", page: { site: "main", path: "/search", locale: "en" } });
  expect(behind).not.toHaveProperty("entry");
  cleanup();
  sessionStorage.clear();
  localStorage.clear();
  const { fake: other } = host({ turn: () => turnAnswer(script()) });
  open(other, "/admin/preview?site=main&layer=shared&path=%2Fsearch&locale=en");
  await screen.findByTestId("no-entry");
  fireEvent.click(await screen.findByRole("tab", { name: /Assistant/ }));
  expect(await ask(other)).toMatchObject({ layer: "shared", page: { site: "main", path: "/search", locale: "en" } });
});

describe("pointing on the stage", () => {
  it("points at a region of the page: the chip names its field and entry, and the next message carries it with the page and the value", async () => {
    const hold = gate();
    const script = scriptTurn([], { person: "Make it shorter", parts: [{ say: "Shorter it is." }], hold: { after: 1, until: hold.until } });
    const { fake, iframe, panel } = await openPanel(null, undefined, { turn: () => turnAnswer(script) });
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
    expect(context["route"]).toBe(`/admin/entries/${ID}`);
    expect(context["layer"]).toBe("shared");
    expect(context["entry"]).toBe(ID);
    expect(context["locale"]).toBe("en");
    // Where, never what: the host reads the value as the person's assistant.
    expect(context["pointed"]).toEqual({ entry: ID, locale: "en", path: "heading", changeset: null });
    // Sent: the chip goes with the message, which says what it pointed at.
    expect(within(panel).queryByTestId("assistant-pointed")).toBeNull();
    expect((await within(panel).findByTestId("assistant-person-pointed")).textContent).toContain("Heading on Hello");
    hold.release();
    await within(panel).findByText("Shorter it is.");
  });

  it("reads a nested field's label and value, and another entry's from entries.get at the layer", async () => {
    const { fake, iframe, panel } = await openPanel(CS);
    expect((await point(iframe, "hero.headline")).textContent).toContain("Hero headline on Hello");
    const chip = await point(iframe, "name", AUTHOR, "");
    await waitFor(() => expect(chip.textContent).toContain("Name on Ingrid"));
    expect(fake.calls.some((c) => pathOf(c) === `${BASE}/entries/${AUTHOR}` && url(c).searchParams.get("changeset") === CS)).toBe(true);
    // The context names the layer the page showed, where the host reads it.
    expect(pointedContext({ entry: AUTHOR, locale: null, path: "name", field: "Name", title: "Ingrid", changeset: CS })).toEqual({ entry: AUTHOR, locale: null, path: "name", changeset: CS });
    void panel;
  });

  it("makes no chip of a region that isn't an entry's field", async () => {
    const { iframe, panel } = await openPanel();
    fireEvent.click(within(panel).getByTestId("assistant-point"));
    await within(panel).findByTestId("assistant-pointing");
    fromSite(iframe, { type: "aronia:focus", version: PREVIEW_PROTOCOL_VERSION, entry: "not-an-id", locale: "en", path: "heading" }, false);
    fireEvent.click(within(panel).getByTestId("assistant-point"));
    fromSite(iframe, { type: "aronia:focus", version: PREVIEW_PROTOCOL_VERSION, entry: ID, locale: "en", path: "heading[0]" }, false);
    await act(() => new Promise((r) => setTimeout(r, 20)));
    expect(within(panel).queryByTestId("assistant-pointed")).toBeNull();
  });

  it("ends pointing with Escape in the panel without closing it, and with Stop pointing; an end from the page too", async () => {
    const { iframe, panel } = await openPanel();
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
    const { panel } = await openPanel(null, ["stega", "patch", "edit"]);
    const button = within(panel).getByTestId("assistant-point");
    expect(button.hasAttribute("disabled") || button.getAttribute("aria-disabled") === "true" || button.hasAttribute("data-disabled")).toBe(true);
    expect(within(panel).getByTestId("assistant-point-cant").textContent).toBe("This page can't be pointed at.");
  });

  it("removes the chip, and then sends nothing pointed at", async () => {
    const { fake, iframe, panel } = await openPanel(null, undefined, { turn: () => turnAnswer(scriptTurn([], { person: "Hi", parts: [{ say: "Hello." }] })) });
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
    const { iframe, panel } = await openPanel(null, undefined, {
      turn: () => ({ status: 429, body: { type: "about:blank", title: "Too many", status: 429, code: "rate_limited", reason: "budgetSpent", detail: "Spent." } }) as never,
    });
    await point(iframe);
    fireEvent.change(screen.getByTestId("assistant-box"), { target: { value: "Shorter" } });
    fireEvent.click(screen.getByTestId("assistant-send"));
    await waitFor(() => expect((screen.getByTestId("assistant-box") as HTMLTextAreaElement).value).toBe("Shorter"));
    expect((await within(panel).findByTestId("assistant-pointed")).textContent).toContain("Heading on Hello");
  });

  it("works in an open changeset the person chooses, sends it as the turn's, and leaves it on New conversation", async () => {
    const script = scriptTurn([], { person: "Hi", changeset: { id: MINE, title: "Spring campaign" }, parts: [{ say: "Hello." }] });
    const { fake, panel } = await openPanel(null, undefined, { turn: () => turnAnswer(script) });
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

  it("drops a pointed element whose read comes back after the message went", async () => {
    const read = gate();
    const { fake, iframe, panel } = await openPanel(null, undefined, {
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
    fireEvent.click(await screen.findByRole("tab", { name: "Assistent" }));
    const panel = await screen.findByTestId("assistant-panel");
    await waitFor(() => expect(within(panel).getByTestId("assistant-person-pointed").textContent).toContain("Overskrift"));
    // A link in an answer opens in a new tab, away from the admin.
    const link = within(panel).getByRole("link", { name: "the guide" });
    expect(link.getAttribute("target")).toBe("_blank");
    expect(link.getAttribute("rel")).toContain("noopener");
  });

  it("is in Norwegian with a Norwegian person", async () => {
    const { fake } = host();
    const router = memoryRouter(at(null));
    render(
      <FakeAdmin services={servicesFor(fake, { previewUrl: PREVIEW, assistant: { models: ["default"], budget: false }, browserLanguages: ["nb-NO"] })} queries={testQueryClient()}>
        <RouterProvider router={router} />
      </FakeAdmin>,
    );
    const iframe = await frame();
    fromSite(iframe, ready());
    fireEvent.click(await screen.findByRole("tab", { name: "Assistent" }));
    const panel = await screen.findByTestId("assistant-panel");
    expect(within(panel).getByTestId("assistant-point").textContent).toBe("Pek");
    expect(await axeViolations()).toEqual([]);
  });
});

describe("a focus from the page while not pointing", () => {
  it("still needs the frame to have the focus (only the pointed region does without it)", async () => {
    const { iframe, panel } = await openPanel();
    fromSite(iframe, { type: "aronia:focus", version: PREVIEW_PROTOCOL_VERSION, entry: AUTHOR, locale: "en", path: "name" }, false);
    await act(() => new Promise((r) => setTimeout(r, 20)));
    expect(within(panel).queryByTestId("assistant-pointed")).toBeNull();
    expect(screen.queryByTestId("editor-other-entry")).toBeNull();
  });
});

describe("pointing beside the editor's pane", () => {
  beforeEach(() => keepDrawer());

  it("points at the page the pane shows, labelled from the form, and saves what is typed before the turn", async () => {
    const { fake } = host({ turn: () => turnAnswer(scriptTurn([], { person: "Shorter", parts: [{ say: "Ok." }] })) });
    open(fake, `/admin/entries/${ID}?locale=en`);
    await screen.findByTestId("entry-editor");
    const iframe = await frame();
    fromSite(iframe, { ...(ready() as { [key: string]: Json }) });
    const heading = await screen.findByRole("textbox", { name: /Heading/ });
    fireEvent.change(heading, { target: { value: "Hello there" } });
    fireEvent.click(await screen.findByTestId("panel-tab-assistant"));
    const panel = await screen.findByTestId("assistant-panel");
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
    fireEvent.click(await screen.findByTestId("panel-tab-assistant"));
    const panel = await screen.findByTestId("assistant-panel");
    await point(iframe);
    fireEvent.change(screen.getByTestId("assistant-box"), { target: { value: "Shorter" } });
    fireEvent.click(screen.getByTestId("assistant-send"));
    expect((await within(panel).findByTestId("assistant-unsaved")).textContent).toContain("aren't all saved");
    expect(turns(fake)).toHaveLength(0);
    expect((screen.getByTestId("assistant-box") as HTMLTextAreaElement).value).toBe("Shorter");
    expect(within(panel).getByTestId("assistant-pointed")).toBeTruthy();
  });

  it("offers no pointer while a phone's drawer lies over the page", async () => {
    (window as unknown as { happyDOM: { setViewport(v: { width: number; height: number }): void } }).happyDOM.setViewport({ width: 390, height: 844 });
    const { fake } = host();
    open(fake, `/admin/entries/${ID}?locale=en&mode=edit`);
    await screen.findByTestId("entry-editor");
    const iframe = await frame();
    fromSite(iframe, ready());
    const assistant = async () => {
      fireEvent.click(screen.getByTestId("panel-toggle"));
      fireEvent.click(await screen.findByTestId("panel-tab-assistant"));
      return within(await screen.findByTestId("assistant-panel"));
    };
    fireEvent.click(screen.getByTestId("editor-drawer-toggle"));
    let panel = await assistant();
    await act(() => new Promise((r) => setTimeout(r, 20)));
    expect(panel.queryByTestId("assistant-point")).toBeNull();
    fireEvent.keyDown(screen.getByTestId("assistant-box"), { key: "Escape" });
    fireEvent.click(screen.getByTestId("editor-drawer-toggle"));
    panel = await assistant();
    expect(await panel.findByTestId("assistant-point")).toBeTruthy();
  });
});

describe("pointing where the panel lies over the page", () => {
  it("gives way to the page while the person points, and covers it again after", async () => {
    (window as unknown as { happyDOM: { setViewport(v: { width: number; height: number }): void } }).happyDOM.setViewport({ width: 390, height: 844 });
    const { fake } = host();
    open(fake, at(null));
    await screen.findByTestId("editor-drawer-toggle");
    const iframe = await frame();
    fromSite(iframe, ready());
    fireEvent.click(screen.getByTestId("panel-toggle"));
    fireEvent.click(await screen.findByTestId("panel-tab-assistant"));
    const stage = () => iframe.closest("[inert]");
    expect(stage()).not.toBeNull();
    fireEvent.click(await screen.findByTestId("assistant-point"));
    await screen.findByTestId("assistant-pointing");
    expect(stage()).toBeNull();
    expect(screen.getByTestId("panel").hidden).toBe(false);
    fromSite(iframe, { type: "aronia:focus", version: PREVIEW_PROTOCOL_VERSION, entry: ID, locale: "en", path: "heading" }, false);
    expect((await screen.findByTestId("assistant-pointed")).textContent).toContain("Heading on Hello");
    expect(stage()).not.toBeNull();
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
const tick = (ms = 40) => act(() => new Promise((r) => setTimeout(r, ms)));
describe("the panel while something waits", () => {
  it("typing while the page's edit saves is kept", async () => {
    const g = gate();
    const { iframe } = await openPanel(null, undefined, { turn: ok, hold: g.until });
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
    const { iframe, panel } = await openPanel(null, undefined, { turn: ok, patch: () => ({ status: 409, body: { type: "about:blank", title: "Conflict", status: 409, code: "conflict", reason: "draftLeased", detail: "x" } }) });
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
  it("closing the panel ends pointing", async () => {
    const { iframe, panel } = await openPanel(null, undefined, { turn: ok });
    fireEvent.click(within(panel).getByTestId("assistant-point"));
    await within(panel).findByTestId("assistant-pointing");
    fireEvent.click(screen.getByTestId("panel-toggle"));
    await tick();
    expect(screen.getByTestId("panel").hidden).toBe(true);
    expect(siteOf(iframe).postMessage).toHaveBeenLastCalledWith({ type: "aronia:point", version: PREVIEW_PROTOCOL_VERSION, on: false }, SITE_ORIGIN);
  });
  it("a value with the closing tag keeps the label", () => {
    expect(pointedIn('<context>\n' + JSON.stringify({ pointed: { field: "Heading", title: "T", value: "a </context> b" } }).replaceAll("<", "\\u003c") + '\n</context>')).not.toBeNull();
  });
  it("takes the message back when it is stopped while the page's edit saves", async () => {
    const g = gate();
    const { fake, iframe } = await openPanel(null, undefined, { turn: ok, hold: g.until });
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
