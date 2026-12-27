// The panel's Today tab and `/admin` against the fake host: which section a changeset is in, how lists are read and go on,
// the number on the tab, and where `/admin` leads.
import { act, cleanup, fireEvent, screen, waitFor, within } from "@testing-library/react";
import { afterEach, beforeEach, describe, expect, it } from "vitest";
import { mergeNewest, sortChangesets, type Changeset, type Detail } from "../src/model/today.js";
import { ago, changesets, ids, libraryHost, people } from "../testing/fixtures.js";
import { accessOf, axeViolations, fakeHost, problem, renderAt, sizeWindow, type Call, type Handler, type Json } from "./harness.js";

beforeEach(() => sizeWindow());
afterEach(() => {
  cleanup();
  sessionStorage.clear();
  localStorage.clear();
});

const BASE = "/api/authoring/v1";
const url = (call: Call) => new URL(call.path, "https://cms.example.com");
const of = (calls: readonly Call[], path: string) => calls.filter((c) => c.method === "GET" && url(c).pathname === `${BASE}${path}`).map((c) => Object.fromEntries(url(c).searchParams));
const PREVIEW = "https://library.example.com/__aronia/preview?path=/#token={token}";

const section = (name: string) => screen.findByRole("region", { name: new RegExp(`^${name}`) });
const titles = (el: HTMLElement) => [...el.querySelectorAll(".today-title")].map((t) => t.textContent);

const item = (id: string, extra: Partial<Changeset> = {}): Changeset => ({ id, title: id, kind: "named", state: "open", owner: { ...people.ola }, publishAt: null, version: 1, createdAt: "2026-12-01T09:00:00Z", updatedAt: "2026-12-01T09:00:00Z", publishedAt: null, ...extra });
const detail = (extra: Partial<Detail> = {}): Detail => ({ requested: { by: people.nora, at: "2026-12-01T09:00:00Z" }, returned: null, entries: 1, ...extra });

describe("sorting changesets", () => {
  const sort = (reviews: Changeset[], mine: Changeset[], details: { [id: string]: Detail | "unknown" | undefined }) => sortChangesets(reviews, mine, (id) => details[id], people.ola.id);
  const review = (id: string, extra: Partial<Changeset> = {}) => item(id, { state: "in_review", reviewRequestedAt: "2026-12-01T09:00:00Z", ...extra });

  it("leaves out the person's own requests from what waits, but not what an agent asked for them", () => {
    const own = detail({ requested: { by: people.ola, at: "2026-12-01T09:00:00Z" } });
    const agents = detail({ requested: { by: { ...people.ola, client: "Claude" }, at: "2026-12-01T09:00:00Z" } });
    const sorted = sort([review("a"), review("b"), review("c")], [], { a: detail(), b: own, c: agents });
    expect(sorted.waiting.map((c) => c.id)).toEqual(["a", "c"]);
    expect(sorted.withEditor.map((r) => [r.item.id, r.as])).toEqual([["b", "asked"]]);
  });

  it("holds a changeset back until it is known who asked, and shows it when that can't be read", () => {
    const sorted = sort([review("a"), review("b")], [], { a: undefined, b: "unknown" });
    expect(sorted.deciding).toBe(true);
    expect(sorted.waiting.map((c) => c.id)).toEqual(["b"]);
    expect([...sorted.placed]).toEqual(["a", "b"]);
  });

  it("puts the person's own in one place each: asked, approved, sent back, or being written", () => {
    const back = { by: people.nora, at: "2026-12-02T09:00:00Z", comment: "Shorter." };
    const sorted = sort(
      [],
      [
        review("asked"),
        item("approved", { state: "approved" }),
        item("back", { reviewRequestedAt: "2026-12-01T09:00:00Z" }),
        item("askedAgain", { reviewRequestedAt: "2026-12-03T09:00:00Z" }),
        item("open"),
        item("agents", { kind: "agent" }),
        item("scheduled", { state: "scheduled" }),
      ],
      { asked: detail(), back: detail({ returned: back }), askedAgain: detail({ requested: { by: people.ola, at: "2026-12-03T09:00:00Z" }, returned: back }) },
    );
    expect(Object.fromEntries(sorted.withEditor.map((r) => [r.item.id, r.as]))).toEqual({ asked: "asked", approved: "approved", back: "returned" });
    expect(sorted.writing.map((c) => c.id)).toEqual(["askedAgain", "open"]);
    expect(sorted.placed.has("agents")).toBe(false);
    expect(sorted.placed.has("scheduled")).toBe(false);
  });
});

describe("several lists as one", () => {
  const merge = (...streams: [string[], boolean][]) => mergeNewest(streams.map(([items, more]) => ({ items, downTo: items.at(-1) ?? null, more })), (t) => t, (t) => t);

  it("stops where a list that goes on could still have something newer, and says which", () => {
    expect(merge([["9", "5"], true], [["8", "3"], false], [["7", "6"], true])).toEqual({ items: ["9", "8", "7", "6"], behind: [2] });
    expect(merge([["9", "5"], false], [["8", "5", "3"], false])).toEqual({ items: ["9", "8", "5", "3"], behind: [] });
  });
});

describe("Today", () => {
  it("lists what waits, what is with an editor, what the person was writing and what goes on, each changeset once", async () => {
    const fake = fakeHost(libraryHost({ withEditor: true, previews: true }));
    renderAt("/admin/changesets", fake, { previewUrl: PREVIEW });
    const tab = await screen.findByRole("tab", { name: /^Today/ });
    // The number is there before the tab is.
    await waitFor(() => expect(tab.textContent).toBe("Today1 1 waiting for you"));
    expect(of(fake.calls, "/entries")).toEqual([]);
    fireEvent.click(tab);
    const waiting = await section("Waiting for you");
    expect(titles(waiting)).toEqual(["Autumn newsletter"]);
    expect(waiting.textContent).toContain("Nora Berg asked for a review");
    expect(within(waiting).getByText("3 entries")).toBeTruthy();
    const editor = await section("With an editor");
    expect(titles(editor).sort()).toEqual(["Reading hour for families", "The children's corner"]);
    expect(editor.textContent).toContain("You asked for a review");
    expect(editor.textContent).toContain("Nora Berg sent it back");
    expect(editor.textContent).toContain("Say which days the corner is staffed, then it is ready.");
    const writing = await section("Carry on writing");
    await waitFor(() => expect(titles(writing).sort()).toEqual(["April programme", "Board members", "Volunteer with us"]));
    expect(writing.textContent).toContain("Not on the site yet");
    expect(titles(await section("In progress"))).toEqual(["Claude's changes for Kari Nilsen"]);
    expect((await section("Scheduled")).textContent).toContain("Publishes ");
    expect(within(await section("Published lately")).getByTestId("today-compare").getAttribute("href")).toMatch(/\/compare$/);
    expect(screen.getByRole("link", { name: "All changesets" }).getAttribute("href")).toBe("/admin/changesets");
    expect(await axeViolations()).toEqual([]);
    // Each list once.
    const lists = of(fake.calls, "/changesets").map((q) => JSON.stringify(q)).filter((q) => q.includes('"limit":"10"') || q.includes('"limit":"20"') || q.includes('"limit":"50"'));
    expect(new Set(lists).size).toBe(lists.length);
    expect(of(fake.calls, "/entries")).toEqual([
      { editedBy: "me", status: "draft", sort: "-updatedAt", limit: "20" },
      { editedBy: "me", status: "changed", sort: "-updatedAt", limit: "20" },
    ]);
  });

  it("reads nothing for someone who can't approve, nor while it can't be seen", async () => {
    const fake = fakeHost(libraryHost({ approve: false }));
    renderAt("/admin/people", fake);
    await screen.findByTestId("panel-tree");
    expect(of(fake.calls, "/changesets").some((q) => q["awaitingMyReview"] === "true")).toBe(false);
    fireEvent.click(screen.getByRole("tab", { name: "Today" }));
    await section("Carry on writing");
    expect(screen.queryByRole("region", { name: /Waiting/ })).toBeNull();
    fireEvent.click(screen.getByTestId("panel-close"));
    const before = fake.calls.length;
    act(() => void window.dispatchEvent(new Event("focus")));
    await act(() => new Promise((r) => setTimeout(r, 30)));
    expect(of(fake.calls.slice(before), "/entries")).toEqual([]);
  });

  it("says how to begin on a first day, with New page", async () => {
    renderAt("/admin/changesets", fakeHost(libraryHost({ empty: true })));
    fireEvent.click(await screen.findByRole("tab", { name: "Today" }));
    expect((await screen.findByTestId("today-nothing")).textContent).toContain("Nothing is waiting for you.");
    expect(screen.queryAllByRole("region", { name: /Waiting|Carry|progress|Scheduled|Published/ })).toEqual([]);
    fireEvent.click(screen.getByTestId("today-new-page"));
    expect(await screen.findByTestId("new-entry-dialog")).toBeTruthy();
  });

  it("goes on a page at a time, and follows the site, with shared entries kept and other sites' left out", async () => {
    sessionStorage.setItem("aronia:site", "main");
    const base = libraryHost({ twoSites: true });
    const entry = (n: number, site: string | null): Json => ({ id: `e${n}`, type: "article", locale: "en", title: n === 1 ? null : `Article ${n}`, status: "changed", site, url: null, locales: ["en"], parent: null, updatedAt: ago(n), hasDraftChanges: n !== 2 });
    const handler: Handler = (call) => {
      const q = url(call).searchParams;
      if (url(call).pathname !== `${BASE}/entries` || q.get("status") !== "changed") return url(call).pathname === `${BASE}/entries` ? { status: 200, body: { items: [], next: null } } : base(call);
      const page = q.get("cursor") === "p2" ? [7, 8, 9, 10, 11, 12] : [1, 2, 3, 4, 5, 6];
      return { status: 200, body: { items: page.map((n) => entry(n, n === 3 ? "events" : n === 4 ? null : "main")), next: q.get("cursor") ? null : "p2" } };
    };
    const fake = fakeHost(handler);
    renderAt("/admin/changesets", fake);
    fireEvent.click(await screen.findByRole("tab", { name: /^Today/ }));
    const writing = await section("Carry on writing");
    // 2 has nothing of its own in the shared draft, 3 is another site's. Too few for five, so the next page was read.
    await waitFor(() => expect(titles(writing)).toEqual(["Untitled", "Article 4", "Article 5", "Article 6", "Article 7"]));
    expect(within(writing).getByText("Shared")).toBeTruthy();
    fireEvent.click(within(writing).getByRole("button", { name: "Show more: Carry on writing" }));
    await waitFor(() => expect(titles(writing)).toContain("Article 12"));
    expect(within(writing).queryByRole("button")).toBeNull();
    expect(of(fake.calls, "/changesets").filter((q) => q["finished"] === "false").every((q) => q["site"] === "main")).toBe(true);
  });

  it("says what couldn't be read, and shows the rest", async () => {
    const base = libraryHost();
    renderAt("/admin/changesets", fakeHost((call) => (url(call).pathname === `${BASE}/changesets` && url(call).searchParams.get("state") === "scheduled" ? problem(500, "internal", "", "It broke.", "Try again.") : base(call))));
    fireEvent.click(await screen.findByRole("tab", { name: /^Today/ }));
    await waitFor(async () => expect(within(await section("Scheduled")).getByRole("alert")).toBeTruthy(), { timeout: 10_000 });
    expect(titles(await section("Waiting for you"))).toEqual(["Autumn newsletter"]);
  });

  it("goes back to the shared draft for an edit that is there", async () => {
    sessionStorage.setItem("aronia:working-in", changesets.april);
    renderAt("/admin/changesets", fakeHost(libraryHost()));
    fireEvent.click(await screen.findByRole("tab", { name: /^Today/ }));
    fireEvent.click(await screen.findByRole("link", { name: /Volunteer with us/ }));
    await waitFor(() => expect(sessionStorage.getItem("aronia:working-in")).toBeNull());
    await waitFor(() => expect(screen.getByRole("link", { name: /Volunteer with us/ }).getAttribute("aria-current")).toBe("page"));
  });
});

describe("/admin", () => {
  it("opens the site's first page with Today chosen the first time, and the tab the person left after that", async () => {
    const fake = fakeHost(libraryHost());
    renderAt("/admin/", fake);
    await waitFor(() => expect(fake.calls.some((c) => url(c).pathname === `${BASE}/entries/${ids.home}`)).toBe(true));
    expect(screen.getByRole("tab", { name: /^Today/ }).getAttribute("aria-selected")).toBe("true");
    cleanup();
    // The page it went to, loaded again.
    renderAt(`/admin/entries/${ids.home}`, fakeHost(libraryHost()));
    expect((await screen.findByRole("tab", { name: /^Today/ })).getAttribute("aria-selected")).toBe("true");
    fireEvent.click(screen.getByRole("tab", { name: "Site" }));
    cleanup();
    renderAt("/admin/", fakeHost(libraryHost()));
    expect((await screen.findByRole("tab", { name: "Site" })).getAttribute("aria-selected")).toBe("true");
  });

  it("welcomes the person to a site without pages, with New page", async () => {
    const base = libraryHost();
    renderAt("/admin/", fakeHost((call) => (url(call).pathname.endsWith("/tree") ? { status: 200, body: { site: "main", changeset: null, items: [], next: null } } : base(call))));
    const welcome = await screen.findByTestId("welcome");
    expect(within(welcome).getByRole("heading", { level: 1, name: "Hello, Ola" })).toBeTruthy();
    expect(welcome.textContent).toContain("Library is ready for its first page. Nobody sees it until you publish.");
    expect(within(welcome).getByTestId("welcome-new-page")).toBeTruthy();
    expect(await axeViolations()).toEqual([]);
  });

  it("doesn't call a site empty for someone who may not read its pages", async () => {
    const base = libraryHost();
    const access = accessOf({ operations: ["access.mine", "schema.get", "sites.list", "changesets.list"] });
    const fake = fakeHost((call) => (url(call).pathname === `${BASE}/access` ? { status: 200, body: access } : base(call)));
    renderAt("/admin/", fake);
    expect((await screen.findByTestId("welcome")).textContent).toContain("Pick a page or something else to work on in the panel.");
    expect(fake.calls.some((c) => url(c).pathname.endsWith("/tree"))).toBe(false);
  });
});
