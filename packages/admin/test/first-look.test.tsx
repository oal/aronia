// What a writer and an editor meet first: where New content is and which site it goes to, what a review counts and shows
// first, and a problem that is gone once it is fixed.
import { act, cleanup, fireEvent, screen, waitFor, within } from "@testing-library/react";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { readLastSite } from "../src/model/site.js";
import { changesets, compareHost, editorHost, ids, libraryHost, type LimitedTo } from "../testing/fixtures.js";
import { axeViolations, fakeHost, problem, renderAt, sizeWindow, type Call, type Handler, type Json } from "./harness.js";

beforeEach(() => sizeWindow());
afterEach(() => {
  cleanup();
  sessionStorage.clear();
  localStorage.clear();
});

const BASE = "/api/authoring/v1";
const PREVIEW = "https://library.example.com/__aronia/preview?path=/#token={token}";
const pathOf = (call: Call) => new URL(call.path, "https://cms.example.com").pathname;
/** What the switcher shows (its hidden select has every site in its text). */
const switcher = async () => within((await screen.findAllByTestId("site-switcher"))[0]!).getByRole("button", { hidden: true });
type Obj = { [key: string]: Json };

/** The library's access, changed. */
function withAccess(change: (access: Obj) => Obj, base: Handler = libraryHost({ twoSites: true })): Handler {
  return async (call) => {
    const answer = await base(call);
    return pathOf(call) === `${BASE}/access` ? { status: 200, body: change((answer as unknown as { body: Obj }).body) } : answer;
  };
}

describe("New content", () => {
  it("asks which site under All sites, and goes on in that site", async () => {
    renderAt("/admin/changesets", fakeHost(libraryHost({ twoSites: true })));
    fireEvent.click(await screen.findByTestId("new-page"));
    const ask = await screen.findByTestId("new-which-site");
    expect(within(ask).getAllByRole("radio")).toHaveLength(2);
    expect(await axeViolations()).toEqual([]);
    fireEvent.click(within(ask).getByRole("radio", { name: "Events" }));
    fireEvent.click(within(ask).getByRole("button", { name: "Next" }));
    const dialog = await screen.findByTestId("new-entry-dialog");
    expect(within(dialog).getByRole("heading", { name: "New content in Events" })).toBeTruthy();
    expect(screen.queryByTestId("new-which-site")).toBeNull();
    // Making something there doesn't choose the site for the whole admin.
    expect((await switcher()).textContent).toContain("All sites");
  });

  it("asks in Norwegian", async () => {
    renderAt("/admin/changesets", fakeHost(libraryHost({ twoSites: true })), { browserLanguages: ["nb-NO"] });
    fireEvent.click(await screen.findByTestId("new-page"));
    const ask = await screen.findByTestId("new-which-site");
    expect(within(ask).getByRole("radio", { name: "Arrangementer" })).toBeTruthy();
  });

  it("asks nothing when the person can make something in one site only", async () => {
    // In Library every type may only be read.
    const types = (((await libraryHost({ twoSites: true })({ method: "GET", path: `${BASE}/schema` } as Call)) as unknown as { body: { manifest: { types: { key: string }[] } } }).body.manifest.types).map((t) => t.key);
    const only = withAccess((access) => ({ ...access, sites: [{ site: "main", types: types.map((type) => ({ type, permissions: ["content.read"] })) }, { site: "events", types: [] }] }));
    renderAt("/admin/changesets", fakeHost(only));
    fireEvent.click(await screen.findByTestId("new-page"));
    const dialog = await screen.findByTestId("new-entry-dialog");
    expect(within(dialog).getByRole("heading", { name: "New content in Events" })).toBeTruthy();
    expect(screen.queryByTestId("new-which-site")).toBeNull();
  });

  it("isn't there for someone who may create nothing anywhere", async () => {
    renderAt("/admin/changesets", fakeHost(withAccess((access) => ({ ...access, operations: (access["operations"] as string[]).filter((o) => o !== "entries.create") }))));
    await switcher();
    await screen.findByText("April programme");
    expect(screen.queryByTestId("new-page")).toBeNull();
  });

  it("lists and suggests only pages in the person's own section, their section first", async () => {
    const fake = fakeHost(libraryHost({ limitedTo: ids.news }));
    // On a page outside it.
    renderAt("/admin/content", fake);
    fireEvent.click(await screen.findByTestId("new-page"));
    const dialog = await screen.findByTestId("new-entry-dialog");
    // An article, an author or a file has no place in a section.
    expect(within(dialog).queryByRole("radio", { name: "Article" })).toBeNull();
    fireEvent.click(within(dialog).getByRole("radio", { name: "News story" }));
    fireEvent.click(within(dialog).getByRole("button", { name: "Next" }));
    const under = await within(dialog).findByRole("radiogroup", { name: "Parent page" });
    await waitFor(() => expect(within(under).getAllByRole("radio").map((r) => [r.closest("label")?.textContent, (r as HTMLInputElement).checked])).toEqual([["News · News list", true]]));
    expect(within(dialog).queryByRole("radio", { name: "No parent" })).toBeNull();
    const asked = fake.calls.filter((c) => pathOf(c) === `${BASE}/entries`).map((c) => new URL(c.path, "https://cms.example.com").searchParams).filter((q) => q.has("within"));
    expect(asked.map((q) => q.get("within"))).toEqual([ids.news]);
    expect(await axeViolations()).toEqual([]);
  });

  it("offers what a person's one type or one site lets them make, and nothing else", async () => {
    const offers = async (path: string, limitedTo: LimitedTo) => {
      cleanup();
      sessionStorage.clear();
      localStorage.clear();
      renderAt(path, fakeHost(libraryHost({ limitedTo })));
      await screen.findByTestId("type-list");
      await screen.findByTestId("new-page");
      return within(screen.getByTestId("bar")).queryByRole("button", { name: /^New / })?.textContent ?? null;
    };
    expect(await offers("/admin/content/types/article", { type: "article" })).toContain("New article");
    expect(await offers("/admin/content/types/author", { type: "article" })).toBeNull();
    // A type all sites share isn't one site's to make.
    expect(await offers("/admin/content/types/author", { site: "main" })).toBeNull();
    expect(await offers("/admin/content/types/newsStory", { site: "main" })).toContain("New news story");
    // Under the section, for the author of one.
    expect(await offers("/admin/content/types/newsStory", ids.news)).toContain("New news story");
    expect(await offers("/admin/content/types/article", ids.news)).toBeNull();
  });

  it("goes by the changeset one works in, and keeps what was offered until another has answered", async () => {
    // Only one changeset lets the person make articles.
    const library = libraryHost({ limitedTo: ids.news });
    let answer = () => {};
    const waits = new Promise<void>((resolve) => (answer = resolve));
    const fake = fakeHost(async (call) => {
      const said = (await library(call)) as unknown as { status: number; body: Obj };
      const layer = new URL(call.path, "https://cms.example.com").searchParams.get("changeset");
      if (pathOf(call) !== `${BASE}/access` || layer === null) return said as never;
      if (layer !== changesets.april) await waits;
      const unsited = (said.body["unsited"] as Obj[]).map((type) => (type["type"] === "article" ? { ...type, create: { anywhere: layer === changesets.april, under: [] } } : type));
      return { status: 200, body: { ...said.body, unsited } };
    });
    const button = () => within(screen.getByTestId("bar")).queryByRole("button", { name: "New article" });
    renderAt("/admin/content/types/article", fake);
    await screen.findByTestId("type-list");
    await screen.findByTestId("new-page");
    expect(button()).toBeNull();
    const workIn = async (name: RegExp) => {
      fireEvent.click(screen.getByTestId("working-in"));
      fireEvent.click(await screen.findByRole("menuitemradio", { name }));
    };
    await workIn(/April programme/);
    await waitFor(() => expect(button()).toBeTruthy());
    await workIn(/Claude/);
    await waitFor(() => expect(fake.calls.some((c) => pathOf(c) === `${BASE}/access` && c.path.includes(changesets.claude))).toBe(true));
    expect(button()).toBeTruthy();
    expect(screen.getByTestId("new-page")).toBeTruthy();
    answer();
    await waitFor(() => expect(button()).toBeNull());
  });

  it("says in plain words that the person's role doesn't reach there, when it is refused all the same", async () => {
    let aField = false;
    const library = libraryHost();
    const refused: Handler = (call) => (pathOf(call) === `${BASE}/entries` && call.method === "POST" ? problem(403, "refused", "missingPermission", "Ola doesn't hold content.write for author there.", "Don't try to reach the same result through another operation.", { errors: aField ? [] : [{ pointer: "/entries/x", code: "missingPermission", message: "needs 'content.write' here" }] }) : library(call));
    renderAt("/admin/content/types/author", fakeHost(refused));
    fireEvent.click(await within(await screen.findByTestId("bar")).findByRole("button", { name: "New author" }));
    const dialog = await screen.findByTestId("new-entry-dialog");
    fireEvent.click(within(dialog).getByRole("button", { name: "Create" }));
    const alert = await within(dialog).findByRole("alert");
    expect(alert.textContent).toBe("Couldn't add itemYour role doesn't allow adding this here.Choose another location, or ask an administrator.");
    // A field of it is refused wherever it goes.
    aField = true;
    fireEvent.click(within(dialog).getByRole("button", { name: "Create" }));
    await waitFor(() => expect(within(dialog).getByRole("alert").textContent).toBe("Couldn't add itemYour role doesn't allow editing all required fields.Ask an administrator for access."));
  });

  it("goes to the opened page's site, and a new tab begins there", async () => {
    const { router } = renderAt(`/admin/entries/${ids.gardenTalk}?locale=en`, fakeHost(editorHost({ site: "events" })), { previewUrl: PREVIEW });
    await waitFor(async () => expect((await switcher()).textContent).toContain("Events"));
    expect(await screen.findByTestId("new-page")).toBeTruthy();
    // Chosen by nobody: the tab keeps no choice, and lists leave nothing out.
    expect(sessionStorage.getItem("aronia:site")).toBeNull();
    await act(() => router.navigate({ to: "/changesets" } as never));
    await screen.findByText("April programme");
    cleanup();
    expect(readLastSite("ola@example.com")).toBe("events");
    sessionStorage.clear();
    renderAt("/admin/changesets", fakeHost(libraryHost({ twoSites: true })));
    expect((await switcher()).textContent).toContain("Events");
    fireEvent.click(await screen.findByTestId("new-page"));
    expect(await screen.findByTestId("new-entry-dialog")).toBeTruthy();
    expect(screen.queryByTestId("new-which-site")).toBeNull();
  });

  it("keeps All sites when it was chosen, whatever page is opened", async () => {
    sessionStorage.setItem("aronia:site", "*");
    renderAt(`/admin/entries/${ids.gardenTalk}?locale=en`, fakeHost(editorHost({ site: "events" })), { previewUrl: PREVIEW });
    await screen.findByTestId("editor-no-preview");
    expect((await switcher()).textContent).toContain("All sites");
    expect(await screen.findByTestId("new-page")).toBeTruthy();
  });

  it("begins at All sites when the last site is one the person no longer reads", async () => {
    localStorage.setItem("aronia:last-site:ola@example.com", "gone");
    renderAt("/admin/changesets", fakeHost(libraryHost({ twoSites: true })));
    expect(readLastSite("ola@example.com")).toBe("gone");
    expect((await switcher()).textContent).toContain("All sites");
  });
});

describe("a review of a page and a new picture", () => {
  const PICTURE = "0195f3b0-0000-7000-8000-0000000000d7";
  /** The picture comes first in the changeset. */
  const withPicture: Handler = async (call) => {
    const answer = await compareHost(changesets.newsletter)(call);
    if (!/\/changesets\/[^/]+\/diff$/.test(pathOf(call))) return answer;
    const body = (answer as unknown as { body: Obj }).body;
    const picture: Json = { entry: PICTURE, type: "image", title: "Garden gate", created: true, changes: [{ kind: "create" }], parts: [{ locale: null, changes: [{ path: "alt", before: null, after: "A garden gate" }], conflicts: [] }] };
    return { status: 200, body: { ...body, entries: [picture, ...(body["entries"] as Json[])] } };
  };

  it("puts the page first, counts every change and lets each be reached", async () => {
    renderAt(`/admin/changesets/${changesets.newsletter}`, fakeHost(withPicture), { previewUrl: PREVIEW });
    const progress = () => screen.getByTestId("compare-change-progress").textContent ?? "";
    await waitFor(() => expect(screen.getAllByTestId("compare-entry-pick").length).toBeGreaterThan(2));
    expect(screen.getAllByTestId("compare-entry-pick").at(-1)!.textContent).toContain("Garden gate");
    expect(screen.getAllByTestId("compare-entry-pick")[0]!.getAttribute("aria-current")).toBe("true");
    const [, first, total] = /(\d+) of (\d+)/.exec(progress())!;
    expect(first).toBe("1");
    for (let n = 2; n <= Number(total); n++) {
      fireEvent.click(screen.getByTestId("compare-next-change"));
      await waitFor(() => expect(progress()).toBe(`Change ${n} of ${total}`));
    }
    expect(screen.getAllByTestId("compare-entry-pick").at(-1)!.getAttribute("aria-current")).toBe("true");
  });
});

describe("where a review is scrolled to", () => {
  const FIRST = 2_000;
  let scrolls: { box: string; top: number }[] = [];
  /** Every change is far below what is in view, and what scrolls says where it went. */
  beforeEach(() => {
    scrolls = [];
    const rect = (top: number, height: number) => ({ top, bottom: top + height, left: 0, right: 300, width: 300, height, x: 0, y: top, toJSON: () => ({}) }) as DOMRect;
    const at = new WeakMap<Element, number>();
    vi.spyOn(HTMLElement.prototype, "getBoundingClientRect").mockImplementation(function (this: HTMLElement) {
      const box = this.closest("[data-testid=compare-diff], .side-panel-body");
      return this === box || box === null ? rect(0, 600) : rect(FIRST - (at.get(box) ?? 0), 40);
    });
    vi.spyOn(HTMLElement.prototype, "scrollHeight", "get").mockReturnValue(9_000);
    vi.spyOn(HTMLElement.prototype, "clientHeight", "get").mockReturnValue(600);
    vi.spyOn(HTMLElement.prototype, "scrollTop", "get").mockImplementation(function (this: HTMLElement) {
      return at.get(this) ?? 0;
    });
    vi.spyOn(HTMLElement.prototype, "scrollTop", "set").mockImplementation(function (this: HTMLElement, top: number) {
      at.set(this, top);
      if (this.matches("[data-testid=compare-diff]")) scrolls.push({ box: "text", top });
      else if (this.matches(".side-panel-body")) scrolls.push({ box: "panel", top });
    });
  });
  afterEach(() => vi.restoreAllMocks());

  const open = async (search = "") => {
    renderAt(`/admin/changesets/${changesets.newsletter}${search}`, fakeHost(compareHost(changesets.newsletter)), { previewUrl: PREVIEW });
    await waitFor(() => expect(document.querySelectorAll("[data-change-key]").length).toBeGreaterThan(0));
    await act(() => new Promise((r) => setTimeout(r, 50)));
  };
  const picks = () => screen.getAllByTestId("compare-entry-pick");

  it("opens with the writer's message in view, and goes to a change when asked to", async () => {
    await open();
    expect(screen.getAllByText(/Ready for a look before the newsletter goes out/).length).toBeGreaterThan(0);
    // The panel itself begins at its top.
    expect(scrolls.filter((s) => s.top !== 0)).toEqual([]);
    scrolls = [];
    fireEvent.click(screen.getByTestId("compare-next-change"));
    await waitFor(() => expect(scrolls).toEqual([{ box: "panel", top: FIRST - 12 }]));
  });

  it("begins another entry at its first change, not where the one before was scrolled to", async () => {
    await open("?view=text");
    const inText = () => scrolls.filter((s) => s.box === "text");
    expect(inText()).toEqual([]);
    const pane = screen.getByTestId("compare-diff");
    pane.scrollTop = 900;
    scrolls = [];
    fireEvent.click(picks()[1]!);
    await waitFor(() => expect(picks()[1]!.getAttribute("aria-current")).toBe("true"));
    await waitFor(() => expect(inText()).toEqual([{ box: "text", top: FIRST - 12 }]));
    // The first again, once it was left.
    pane.scrollTop = 900;
    scrolls = [];
    fireEvent.click(picks()[0]!);
    await waitFor(() => expect(inText()).toEqual([{ box: "text", top: FIRST - 12 }]));
  });
});
