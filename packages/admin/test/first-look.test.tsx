// What a writer and an editor meet first: where New content is and which site it goes to, what a review counts and shows
// first, and a problem that is gone once it is fixed.
import { act, cleanup, fireEvent, screen, waitFor, within } from "@testing-library/react";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { readLastSite } from "../src/model/site.js";
import { changesets, compareHost, editorHost, ids, libraryHost } from "../testing/fixtures.js";
import { axeViolations, fakeHost, renderAt, sizeWindow, type Call, type Handler, type Json } from "./harness.js";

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
