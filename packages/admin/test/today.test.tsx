// The panel's Today tab and `/admin` against the fake host: which section a changeset is in, how lists are read and go on,
// the number on the tab, and where `/admin` leads.
import { act, cleanup, fireEvent, screen, waitFor, within } from "@testing-library/react";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { mergeNewest, sortChangesets, type Changeset, type Detail } from "../src/model/today.js";
import { isPerson } from "../src/model/review.js";
import { ago, changesets, editorHost, ids, libraryHost, manifest, people } from "../testing/fixtures.js";
import { ADMIN_CLIENT, accessOf, axeViolations, fakeHost, problem, renderAt, sizeWindow, type Answer, type Call, type Handler, type Json } from "./harness.js";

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

const item = (id: string, extra: Partial<Changeset> = {}): Changeset => ({ id, title: id, kind: "named", state: "open", owner: { ...people.ola }, publishAt: null, wantedPublishAt: null, version: 1, createdAt: "2026-12-01T09:00:00Z", updatedAt: "2026-12-01T09:00:00Z", publishedAt: null, ...extra });
const detail = (extra: Partial<Detail> = {}): Detail => ({ requested: { by: people.nora, at: "2026-12-01T09:00:00Z" }, returned: null, first: null, entries: 1, approvers: null, ...extra });

describe("sorting changesets", () => {
  const sort = (reviews: Changeset[], mine: Changeset[], details: { [id: string]: Detail | "unknown" | undefined }) => sortChangesets(reviews, mine, (id) => details[id], (actor) => isPerson(actor, people.ola.id, ADMIN_CLIENT));
  const review = (id: string, extra: Partial<Changeset> = {}) => item(id, { state: "in_review", reviewRequestedAt: "2026-12-01T09:00:00Z", ...extra });

  it("leaves out the person's own requests from what waits, but not what an agent asked for them", () => {
    const own = detail({ requested: { by: people.ola, at: "2026-12-01T09:00:00Z" } });
    const agents = detail({ requested: { by: { ...people.ola, client: "Claude" }, at: "2026-12-01T09:00:00Z" } });
    const sorted = sort([review("a"), review("b"), review("c")], [], { a: detail(), b: own, c: agents });
    expect(sorted.waiting.map((c) => c.id)).toEqual(["a", "c"]);
    expect(sorted.withEditor.map((r) => [r.item.id, r.as])).toEqual([["b", "asked"]]);
  });

  it("holds a request back until it is known who asked, and shows it when that can't be read", () => {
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
      { asked: detail(), back: detail({ returned: back }), askedAgain: detail({ requested: { by: people.ola, at: "2026-12-03T09:00:00Z" } }) },
    );
    expect(Object.fromEntries(sorted.withEditor.map((r) => [r.item.id, r.as]))).toEqual({ asked: "asked", approved: "approved" });
    expect(sorted.returned.map((r) => [r.item.id, r.detail.returned.comment])).toEqual([["back", "Shorter."]]);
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

/** A host without the live stream, where the screens read again by themselves every 30 seconds. */
const NO_STREAM = { status: 409, body: { code: "refused", reason: "liveOff", path: null, message: "The stream is off.", fix: "", related: [], problems: [] } };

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
    expect(waiting.textContent).toContain("Nora Berg requested approval");
    expect(within(waiting).getByText("3 entries")).toBeTruthy();
    const editor = await section("With an editor");
    expect(titles(editor)).toEqual(["Reading hour for families"]);
    expect(editor.textContent).toContain("Waiting for Kari Nilsen or Nora Berg");
    const back = await section("Sent back to you");
    expect(titles(back)).toEqual(["The children's corner"]);
    expect(back.textContent).toContain("Sent back by Nora Berg");
    expect(back.textContent).toContain("Say which days the corner is staffed, then it is ready.");
    const writing = await section("Continue writing");
    await waitFor(() => expect(titles(writing).sort()).toEqual(["April program", "Board members", "Volunteer with us"]));
    expect(writing.textContent).toContain("Not published");
    expect(titles(await section("In progress"))).toEqual(["Claude's changes for Kari Nilsen"]);
    expect((await section("Scheduled")).textContent).toContain("Publishes ");
    expect(within(await section("Recently published")).getByTestId("today-compare").getAttribute("href")).toMatch(/\/compare$/);
    expect(screen.getByRole("link", { name: "All requests" }).getAttribute("href")).toBe("/admin/changesets");
    expect(await axeViolations()).toEqual([]);
    // Each list once.
    const lists = of(fake.calls, "/changesets").map((q) => JSON.stringify(q)).filter((q) => q.includes('"limit":"10"') || q.includes('"limit":"20"') || q.includes('"limit":"50"'));
    expect(new Set(lists).size).toBe(lists.length);
    expect(of(fake.calls, "/entries")).toEqual([
      { editedBy: "me", status: "draft", sort: "-updatedAt", limit: "20" },
      { editedBy: "me", status: "changed", sort: "-updatedAt", limit: "20" },
      { publishUntilFailed: "true", sort: "-updatedAt", limit: "10" },
    ]);
    // Nothing should have been taken off the site.
    expect(screen.queryByRole("region", { name: /^Failed unpublishes/ })).toBeNull();
  });

  it("lists what couldn't be taken off the site, with why, and opens it", async () => {
    renderAt("/admin/changesets", fakeHost(libraryHost({ stillLive: true })));
    fireEvent.click(await screen.findByRole("tab", { name: /^Today/ }));
    const still = await section("Failed unpublishes");
    expect(titles(still)).toEqual(["Winter exhibition"]);
    expect(still.textContent).toMatch(/Scheduled for .*has live child pages.*retrying automatically/);
    expect(within(still).getByTestId("today-takedown").getAttribute("href")).toBe(`/admin/entries/${ids.oldExhibition}?locale=en`);
    expect(await axeViolations()).toEqual([]);
  });

  it("doesn't ask what is still on the site for someone who can't end it", async () => {
    const base = libraryHost({ stillLive: true });
    const fake = fakeHost(async (call) => {
      const answer = (await base(call)) as { status: number; body: { operations?: { [key: string]: unknown } | string[] } } | undefined;
      if (url(call).pathname !== `${BASE}/access` || !Array.isArray(answer?.body.operations)) return answer as never;
      return { ...answer, body: { ...answer.body, operations: answer.body.operations.filter((o) => o !== "entries.setPublishUntil") } } as never;
    });
    renderAt("/admin/changesets", fake);
    fireEvent.click(await screen.findByRole("tab", { name: /^Today/ }));
    await section("Continue writing");
    expect(of(fake.calls, "/entries").some((q) => q["publishUntilFailed"])).toBe(false);
    expect(screen.queryByRole("region", { name: /^Failed unpublishes/ })).toBeNull();
  });

  it("lets go of what was with an editor once the editor published it, without a reload, and reads what is live again", async () => {
    vi.useFakeTimers({ toFake: ["setInterval", "clearInterval", "setTimeout", "clearTimeout"], shouldAdvanceTime: true });
    try {
      const base = libraryHost({ withEditor: true });
      let published = false;
      const fake = fakeHost(async (call) => {
        if (url(call).pathname === `${BASE}/live`) return NO_STREAM;
        const answer = (await base(call)) as { status: number; body: { items?: { id: string }[] } } | undefined;
        if (!published || url(call).pathname !== `${BASE}/changesets` || !answer?.body.items) return answer as never;
        return { ...answer, body: { ...answer.body, items: answer.body.items.filter((c) => c.id !== changesets.readingHour) } } as never;
      });
      renderAt("/admin/settings", fake);
      fireEvent.click(await screen.findByRole("tab", { name: /^Today/ }));
      const others = await section("With an editor");
      await waitFor(() => expect(titles(others)).toContain("Reading hour for families"));
      const lately = () => of(fake.calls, "/changesets").filter((q) => q["state"] === "published").length;
      await waitFor(() => expect(lately()).toBeGreaterThan(0));
      const before = lately();
      published = true;
      await act(() => vi.advanceTimersByTimeAsync(31_000));
      await waitFor(() => expect(titles(screen.getByRole("tabpanel", { name: /^Today/ }))).not.toContain("Reading hour for families"));
      await waitFor(() => expect(lately()).toBeGreaterThan(before));
    } finally {
      vi.useRealTimers();
    }
  });

  it("lets go of the person's own request, which they could have approved themselves, once somebody published it", async () => {
    vi.useFakeTimers({ toFake: ["setInterval", "clearInterval", "setTimeout", "clearTimeout"], shouldAdvanceTime: true });
    try {
      const base = libraryHost();
      let published = false;
      const mine = item("own", { title: "Easter hours", state: "in_review", reviewRequestedAt: ago(20), sites: ["main"] } as Partial<Changeset>);
      const fake = fakeHost((call) => {
        const { pathname, searchParams: q } = url(call);
        const now = published ? "published" : "in_review";
        if (pathname === `${BASE}/live`) return NO_STREAM;
        if (pathname === `${BASE}/changesets/own`) return { status: 200, body: { ...mine, state: now, entries: [], conflicts: 0, review: { requested: { by: people.ola, at: ago(20), contentHash: "c0ffee", comment: null }, history: [], approvals: [], approved: false } } as unknown as Json };
        if (pathname !== `${BASE}/changesets`) return base(call);
        const asks = q.has("awaitingMyReview") || q.get("owner") === "me" || q.get("author") === "me";
        return { status: 200, body: { items: asks && !published ? [mine as unknown as Json] : [], next: null } };
      });
      renderAt("/admin/settings", fake);
      fireEvent.click(await screen.findByRole("tab", { name: /^Today/ }));
      const withEditor = await section("With an editor");
      await waitFor(() => expect(titles(withEditor)).toEqual(["Easter hours"]));
      published = true;
      await act(() => vi.advanceTimersByTimeAsync(31_000));
      await waitFor(() => expect(titles(screen.getByRole("tabpanel", { name: /^Today/ }))).not.toContain("Easter hours"));
    } finally {
      vi.useRealTimers();
    }
  });

  it("reads nothing for someone who can't approve, nor while it can't be seen", async () => {
    const fake = fakeHost(libraryHost({ approve: false }));
    renderAt("/admin/settings", fake);
    await screen.findByTestId("panel-tree");
    expect(of(fake.calls, "/changesets").some((q) => q["awaitingMyReview"] === "true")).toBe(false);
    fireEvent.click(screen.getByRole("tab", { name: "Today" }));
    await section("Continue writing");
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
    expect((await screen.findByTestId("today-nothing")).textContent).toContain("Nothing waiting for you.");
    expect(screen.queryAllByRole("region", { name: /Waiting|Continue|progress|Scheduled|published/ })).toEqual([]);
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
    const writing = await section("Continue writing");
    // 2 has nothing of its own in the shared draft, 3 is another site's. Too few for five, so the next page was read.
    await waitFor(() => expect(titles(writing)).toEqual(["Untitled", "Article 4", "Article 5", "Article 6", "Article 7"]));
    expect(within(writing).getByText("Shared")).toBeTruthy();
    fireEvent.click(within(writing).getByRole("button", { name: "Show more: Continue writing" }));
    await waitFor(() => expect(titles(writing)).toContain("Article 12"));
    expect(within(writing).queryByRole("button")).toBeNull();
    expect(of(fake.calls, "/changesets").filter((q) => q["finished"] === "false").every((q) => q["site"] === "main")).toBe(true);
  });

  it("leaves a file that was only uploaded out of what the person writes", async () => {
    const base = libraryHost();
    const asset = { sha256: "a", name: "hut.jpg", mediaType: "image/jpeg", size: 1, width: 1, height: 1, described: false };
    const lease = { locale: null, layer: null, actor: { kind: "user", id: "ola", client: null }, name: "Ola", since: ago(1), expiresAt: ago(-1) };
    const entry = (id: string, status: string, more: Json = {}): Json => ({ id, type: "image", locale: null, title: id, status, site: null, url: null, locales: [], parent: null, updatedAt: ago(1), hasDraftChanges: true, ...(more as object) });
    const rows: { [status: string]: Json[] } = { draft: [entry("Uploaded", "unpublished", { asset }), entry("Open elsewhere", "unpublished", { asset, leases: [lease] }), entry("Half described", "unpublished", { asset: { ...asset, described: true } }), entry("A page", "unpublished")], changed: [entry("Live, with edits", "changed", { asset })] };
    renderAt("/admin/changesets", fakeHost((call) => (url(call).pathname === `${BASE}/entries` && url(call).searchParams.get("editedBy") === "me" ? { status: 200, body: { items: rows[url(call).searchParams.get("status")!]!, next: null } } : base(call))));
    fireEvent.click(await screen.findByRole("tab", { name: /^Today/ }));
    const writing = await section("Continue writing");
    await waitFor(() => expect(titles(writing)).toEqual(expect.arrayContaining(["Half described", "A page", "Live, with edits"])));
    expect(titles(writing)).not.toContain("Uploaded");
    expect(titles(writing)).not.toContain("Open elsewhere");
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

  it("opens the shared draft's entry from a request's form with typing on its way, which is saved first", async () => {
    sessionStorage.setItem("aronia:working-in", changesets.april);
    // The editor's code loads when it is first opened.
    await import("../src/editor/EntryEditor.js");
    const base = editorHost({ changeset: changesets.april });
    const patched: Call[] = [];
    const fake = fakeHost(async (call) => {
      if (call.method === "PATCH") {
        patched.push(call);
        await new Promise((r) => setTimeout(r, 80));
        const read = (await base({ ...call, method: "GET" }))!.body as { sys: { [key: string]: Json }; fields: { [key: string]: Json } };
        return { status: 200, body: { entry: { ...read, sys: { ...read.sys, revision: 8 }, fields: { ...read.fields, title: "Garden talk in May" } }, warnings: [] } as Json };
      }
      return base(call);
    });
    const { router } = renderAt(`/admin/entries/${ids.gardenTalk}?changeset=${changesets.april}`, fake);
    fireEvent.change(await screen.findByRole("textbox", { name: /^Title/ }), { target: { value: "Garden talk in May" } });
    fireEvent.click(await screen.findByRole("tab", { name: /^Today/ }));
    const row = await screen.findByRole("link", { name: /Volunteer with us/ });
    expect(row.textContent).toContain("Removed from request");
    fireEvent.click(row);
    await waitFor(() => expect(router.state.location.pathname).toContain(ids.volunteer));
    await act(() => new Promise((r) => setTimeout(r, 300)));
    expect(router.state.location.pathname).toContain(ids.volunteer);
    expect(router.state.location.search).not.toHaveProperty("changeset");
    expect(patched).toHaveLength(1);
    expect(sessionStorage.getItem("aronia:working-in")).toBeNull();
    expect(screen.getByRole("link", { name: /Volunteer with us/ }).textContent).not.toContain("Removed from request");
  }, 20_000);

  const waitingHost = (count: number, answer: (id: string) => Promise<void> = () => Promise.resolve()): Handler => {
    const base = libraryHost();
    const review = (n: number): Json => ({ ...item(`r${n}`, { title: `Review ${n}`, state: "in_review", owner: { ...people.nora }, updatedAt: ago(n), reviewRequestedAt: ago(n) }), sites: ["main"] }) as unknown as Json;
    return async (call) => {
      const path = url(call).pathname;
      const q = url(call).searchParams;
      if (path === `${BASE}/changesets` && q.get("awaitingMyReview")) {
        const from = Number(q.get("after") ?? 0);
        return { status: 200, body: { items: Array.from({ length: Math.min(10, count - from) }, (_, i) => review(from + i + 1)), next: from + 10 < count ? String(from + 10) : null } };
      }
      const id = /\/changesets\/(r\d+)$/.exec(path)?.[1];
      if (id === undefined) return base(call);
      await answer(id);
      return { status: 200, body: { ...(review(Number(id.slice(1))) as { [key: string]: Json }), entries: [], review: { requested: { by: people.nora, at: ago(1), contentHash: "h", comment: null }, rejected: null, approvals: [] } } };
    };
  };

  it("doesn't count what the person asked for here, which waits for others, and does count what an agent asked with their name", async () => {
    const base = waitingHost(3);
    renderAt(
      "/admin/changesets",
      fakeHost(async (call) => {
        const answer = (await base(call)) as { status: number; body: { [key: string]: Json } };
        const by = /\/changesets\/r1$/.test(url(call).pathname) ? people.ola : /\/changesets\/r2$/.test(url(call).pathname) ? { ...people.ola, client: "Claude" } : null;
        return by === null ? answer : { ...answer, body: { ...answer.body, review: { requested: { by, at: ago(1), contentHash: "h", comment: null }, rejected: null, approvals: [] } } };
      }),
    );
    const tab = await screen.findByRole("tab", { name: /^Today/ });
    await waitFor(() => expect(tab.textContent).toContain("2"));
    fireEvent.click(tab);
    const waiting = await section("Waiting for you");
    expect(titles(waiting)).toEqual(["Review 2", "Review 3"]);
    expect(waiting.textContent).toContain("Ola Nordmann (Claude)");
    expect(waiting.textContent).not.toContain(ADMIN_CLIENT);
    const others = await section("With an editor");
    expect(titles(others)).toEqual(["Review 1"]);
    expect(others.textContent).toContain("You requested approval");
  });

  it("stays as it is while the next reviews are read, with the focus kept", async () => {
    let release = () => {};
    const held = new Promise<void>((r) => (release = r));
    renderAt("/admin/changesets", fakeHost(waitingHost(12, (id) => (Number(id.slice(1)) > 10 ? held : Promise.resolve()))));
    const tab = await screen.findByRole("tab", { name: /^Today/ });
    await waitFor(() => expect(tab.textContent).toContain("10+"));
    fireEvent.click(tab);
    const waiting = await section("Waiting for you");
    expect(titles(waiting)).toHaveLength(5);
    const more = within(waiting).getByRole("button", { name: "Show more: Waiting for you" });
    act(() => more.focus());
    fireEvent.click(more);
    await waitFor(() => expect(titles(waiting)).toHaveLength(10));
    await act(() => new Promise((r) => setTimeout(r, 50)));
    expect(waiting.isConnected).toBe(true);
    expect(tab.textContent).toContain("10+");
    expect(document.activeElement).toBe(more);
    release();
    await waitFor(() => expect(titles(waiting)).toHaveLength(12));
    expect(tab.textContent).toContain("12");
    // The button went with the last page: the first of the new rows has the focus.
    expect(within(waiting).queryByRole("button")).toBeNull();
    await waitFor(() => expect(document.activeElement?.textContent).toContain("Review 6"));
  });

  it("reads past an empty first page of waiting reviews to the number on the tab", async () => {
    const base = libraryHost();
    const review = (n: number): Json => ({ ...item(`r${n}`, { title: `Review ${n}`, state: "in_review", owner: { ...people.nora }, updatedAt: ago(n), reviewRequestedAt: ago(n) }), sites: ["main"] }) as unknown as Json;
    const fake = fakeHost((call) => {
      const path = url(call).pathname;
      const q = url(call).searchParams;
      if (path === `${BASE}/changesets` && q.get("awaitingMyReview")) {
        return q.get("after")
          ? { status: 200, body: { items: [review(1)], next: null } }
          : { status: 200, body: { items: [], next: "p1" } };
      }
      if (path === `${BASE}/changesets/r1`) {
        return { status: 200, body: { ...(review(1) as { [key: string]: Json }), entries: [], review: { requested: { by: people.nora, at: ago(1), contentHash: "h", comment: null }, rejected: null, approvals: [] } } };
      }
      return base(call);
    });
    renderAt("/admin/changesets", fake);
    const tab = await screen.findByRole("tab", { name: /^Today/ });
    await waitFor(() => expect(tab.textContent).toBe("Today1 1 waiting for you"));
    expect(of(fake.calls, "/changesets").filter((q) => q["awaitingMyReview"] === "true")).toHaveLength(2);
  });

  it("stops reading waiting pages after three extra ones", async () => {
    const base = libraryHost();
    const fake = fakeHost((call) => {
      const path = url(call).pathname;
      const q = url(call).searchParams;
      if (path === `${BASE}/changesets` && q.get("awaitingMyReview")) {
        return { status: 200, body: { items: [], next: "more" } };
      }
      return base(call);
    });
    renderAt("/admin/changesets", fake);
    const tab = await screen.findByRole("tab", { name: /^Today/ });
    const reads = () => of(fake.calls, "/changesets").filter((q) => q["awaitingMyReview"] === "true");
    await waitFor(() => expect(reads()).toHaveLength(4));
    await act(() => new Promise((r) => setTimeout(r, 50)));
    expect(reads()).toHaveLength(4);
    expect(tab.textContent).toBe("Today");
  });

  it("opens an edit in the language it is in, and says of a page only what is known", async () => {
    const base = libraryHost();
    const entry = (id: string, title: string, en: string, nb: string): Json => ({ id, type: "landingPage", locale: "en", title, status: en, statuses: [{ locale: "en", status: en }, { locale: "nb", status: nb }], site: "main", url: null, locales: ["en", "nb"], parent: ids.home, updatedAt: ago(5), hasDraftChanges: true });
    renderAt(
      "/admin/changesets",
      fakeHost((call) => {
        if (url(call).pathname !== `${BASE}/entries` || !url(call).searchParams.get("editedBy")) return base(call);
        return { status: 200, body: { items: url(call).searchParams.get("status") === "changed" ? [entry(ids.contact, "Contact", "published", "changed"), entry(ids.volunteer, "Volunteer", "changed", "changed")] : [entry(ids.board, "Board", "unpublished", "published")], next: null } };
      }),
    );
    fireEvent.click(await screen.findByRole("tab", { name: /^Today/ }));
    expect((await screen.findByRole("link", { name: /^Contact/ })).getAttribute("href")).toContain("locale=nb");
    expect(screen.getByRole("link", { name: /^Contact/ }).textContent).toContain("Unpublished edits");
    expect(screen.getByRole("link", { name: /^Volunteer/ }).getAttribute("href")).toContain("locale=en");
    // Never published, or taken down: the list doesn't say which.
    expect(screen.getByRole("link", { name: /^Board/ }).textContent).toContain("Not published");
    expect(screen.getByRole("link", { name: /^Board/ }).textContent).not.toContain("yet");
  });

  it("names whose changeset it is when the person only wrote to it", async () => {
    const base = libraryHost();
    const karis = { ...item("k1", { title: "Kari's plans", owner: { ...people.kari }, updatedAt: ago(3) }), sites: ["main"] } as unknown as Json;
    renderAt("/admin/changesets", fakeHost((call) => (url(call).pathname === `${BASE}/changesets` && url(call).searchParams.get("author") === "me" ? { status: 200, body: { items: [karis], next: null } } : base(call))));
    fireEvent.click(await screen.findByRole("tab", { name: /^Today/ }));
    await section("Continue writing");
    const row = await screen.findByRole("link", { name: /Kari's plans/ });
    expect(row.textContent).toContain("Kari Nilsen's request");
    expect(row.textContent).not.toContain("Your request");
    expect(within(await section("Continue writing")).getByRole("link", { name: /April program/ }).textContent).toContain("Your request");
  });

  it("says that the person's rights couldn't be read", async () => {
    const base = libraryHost();
    renderAt("/admin/changesets", fakeHost((call) => (url(call).pathname === `${BASE}/access` ? problem(403, "forbidden", "", "Not for you.", "Ask someone.") : base(call))));
    fireEvent.click(await screen.findByRole("tab", { name: /^Today/ }));
    const today = await screen.findByTestId("today");
    expect((await within(today).findByRole("alert", undefined, { timeout: 8000 })).textContent).toContain("Not for you.");
    expect(within(today).queryByText("Loading")).toBeNull();
  }, 15_000);

  it.each(["owner", "author"])("says once that the person's own changesets couldn't be read (%s)", async (who) => {
    const base = libraryHost();
    renderAt("/admin/changesets", fakeHost((call) => (url(call).pathname === `${BASE}/changesets` && url(call).searchParams.get(who) === "me" ? problem(403, "forbidden", "", "Not for you.", "Ask someone.") : base(call))));
    fireEvent.click(await screen.findByRole("tab", { name: /^Today/ }));
    const today = screen.getByTestId("today");
    const writing = await within(today).findByRole("region", { name: "Continue writing" }, { timeout: 8000 });
    expect(within(writing).getByRole("alert").textContent).toContain("Not for you.");
    expect(within(today).getAllByRole("alert")).toHaveLength(1);
    expect(titles(writing)).toContain("Volunteer with us");
  }, 15_000);
});

const WELCOME_MADE = "0195f3b0-0000-7000-8000-00000000c0de";

function welcomeEntry(): Json {
  return {
    id: WELCOME_MADE,
    type: "article",
    locale: "en",
    sys: {
      site: null,
      version: null,
      revision: 1,
      status: "unpublished",
      title: "First article",
      url: null,
      locales: ["en"],
      createdAt: "2026-11-29T10:00:00Z",
      updatedAt: "2026-11-29T10:00:00Z",
      publishedAt: null,
      firstPublishedAt: null,
      parent: null,
      leases: [],
    },
    fields: { title: "First article" },
  };
}

function welcomeManifest(): Json {
  return {
    ...(manifest as { [key: string]: Json }),
    types: (manifest as { types: Json[] }).types.map((type) =>
      type !== null && typeof type === "object" && !Array.isArray(type) && type["key"] === "article"
        ? {
            ...type,
            fields: [...((type["fields"] as Json[]) ?? []), { key: "tag", kind: "ref", targets: ["tag"], label: "Tag", nullable: true, localized: true, requiresTargetLanguage: true }],
          }
        : type,
    ),
  };
}

function welcomeHost(options: { delayTreeMs?: number; manifestOf?: Json; localesFail?: boolean; onCreate?: () => Answer | Promise<Answer>; onRead?: () => Answer; events?: string[] } = {}): Handler {
  const base = libraryHost();
  let trees = 0;
  return async (call) => {
    const path = new URL(call.path, "https://cms.example.com").pathname;
    if (path === `${BASE}/sites/main/tree`) {
      trees++;
      options.events?.push(`tree:${trees}`);
      if (trees > 1 && (options.delayTreeMs ?? 30) > 0) await new Promise((resolve) => setTimeout(resolve, options.delayTreeMs ?? 30));
      return { status: 200, body: { site: "main", changeset: null, items: [], next: null } };
    }
    if (path === `${BASE}/schema` && options.manifestOf !== undefined) return { status: 200, body: { hash: "h", applied: true, appliedHash: "h", manifest: options.manifestOf } };
    if (path === `${BASE}/entries` && call.method === "POST") {
      options.events?.push("create");
      return options.onCreate ? await options.onCreate() : { status: 201, body: { entry: welcomeEntry() } };
    }
    if (path === `${BASE}/entries/${WELCOME_MADE}` && call.method === "GET") {
      options.events?.push("read");
      return options.onRead ? options.onRead() : { status: 200, body: welcomeEntry() };
    }
    if (options.localesFail && path === `${BASE}/entries/${WELCOME_MADE}/locales`) return problem(403, "refused", "missingPermission", "You can't add this language.", "Ask for access.");
    return base(call);
  };
}

async function beginWelcomeCreate(type = "Article", field = "Title"): Promise<HTMLElement> {
  const welcome = await screen.findByTestId("welcome");
  fireEvent.click(within(welcome).getByTestId("welcome-new-page"));
  const dialog = await screen.findByTestId("new-entry-dialog");
  fireEvent.click(within(dialog).getByRole("radio", { name: type }));
  fireEvent.click(within(dialog).getByRole("button", { name: "Next" }));
  const step = await within(dialog).findByTestId("create-step");
  fireEvent.change(within(step).getByRole("textbox", { name: field }), { target: { value: "First article" } });
  return step;
}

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

  it("begins where the work of a person with a limited role is", async () => {
    const article = renderAt("/admin/", fakeHost(libraryHost({ limitedTo: { type: "article" }, twoSites: true })));
    await waitFor(() => expect(article.router.state.location.pathname).toBe("/content/types/article"));
    cleanup();
    const news = renderAt("/admin/", fakeHost(libraryHost({ limitedTo: ids.news })));
    await waitFor(() => expect(news.router.state.location.pathname).toBe(`/entries/${ids.news}`));
    cleanup();
    const site = renderAt("/admin/", fakeHost(libraryHost({ limitedTo: { site: "main" }, twoSites: true })));
    await waitFor(() => expect(site.router.state.location.pathname).toBe(`/entries/${ids.home}`));
  });

  it("welcomes the person to a site without pages, with New page", async () => {
    const base = libraryHost();
    renderAt("/admin/", fakeHost((call) => (url(call).pathname.endsWith("/tree") ? { status: 200, body: { site: "main", changeset: null, items: [], next: null } } : base(call))));
    const welcome = await screen.findByTestId("welcome");
    expect(within(welcome).getByRole("heading", { level: 1, name: "Hello, Ola" })).toBeTruthy();
    expect(welcome.textContent).toContain("Library is ready for its first page. Nothing is visible to visitors until you publish.");
    expect(within(welcome).getByTestId("welcome-new-page")).toBeTruthy();
    expect(await axeViolations()).toEqual([]);
  });

  it("makes an article from the welcome page and opens it while the tree refetches", async () => {
    const events: string[] = [];
    const view = renderAt("/admin/", fakeHost(welcomeHost({ delayTreeMs: 30, events })));
    const step = await beginWelcomeCreate();
    const invalidate = vi.spyOn(view.queries, "invalidateQueries");
    fireEvent.click(within(step).getByRole("button", { name: "Create" }));
    await waitFor(() => expect(view.router.state.location.pathname).toBe(`/entries/${WELCOME_MADE}`));
    expect(screen.queryByTestId("new-entry-dialog")).toBeNull();
    expect(invalidate.mock.calls.filter(([filters]) => filters?.queryKey?.[0] === "content")).toHaveLength(1);
    expect(events.indexOf("tree:2")).toBeGreaterThan(events.indexOf("read"));
  });

  it("keeps a failed read's error in the welcome page's dialog and refreshes content when it closes", async () => {
    const view = renderAt(
      "/admin/",
      fakeHost(welcomeHost({ delayTreeMs: 30, onRead: () => problem(500, "internal", "internal", "The entry couldn't be read.", "Try again.") })),
    );
    const step = await beginWelcomeCreate();
    await waitFor(() => expect(view.queries.getQueryData(["content", "change-count"])).toBeTypeOf("number"));
    const before = view.queries.getQueryData<number>(["content", "change-count"])!;
    const invalidate = vi.spyOn(view.queries, "invalidateQueries");
    fireEvent.click(within(step).getByRole("button", { name: "Create" }));
    const dialog = screen.getByTestId("new-entry-dialog");
    expect(await within(dialog).findByText(/The entry couldn't be read\./)).toBeTruthy();
    expect(within(dialog).getByRole("button", { name: "Open" })).toBeTruthy();
    await act(async () => {
      await new Promise((resolve) => setTimeout(resolve, 60));
    });
    expect(screen.getByTestId("welcome")).toBeTruthy();
    expect(screen.getByTestId("new-entry-dialog")).toBeTruthy();
    expect(invalidate.mock.calls.filter(([filters]) => filters?.queryKey?.[0] === "content")).toHaveLength(0);
    expect(view.queries.getQueryData<number>(["content", "change-count"])).toBe(before);
    fireEvent.keyDown(document.activeElement ?? document.body, { key: "Escape" });
    await waitFor(() => expect(view.queries.getQueryData<number>(["content", "change-count"])).toBe(before + 1));
    await waitFor(() => expect(screen.queryByTestId("new-entry-dialog")).toBeNull());
  });

  it("keeps the missing languages notice on the welcome page without refreshing until it closes", async () => {
    const view = renderAt("/admin/", fakeHost(welcomeHost({ delayTreeMs: 30, manifestOf: welcomeManifest(), localesFail: true })));
    const step = await beginWelcomeCreate("Tag", "Label");
    await waitFor(() => expect(view.queries.getQueryData(["content", "change-count"])).toBeTypeOf("number"));
    const before = view.queries.getQueryData<number>(["content", "change-count"])!;
    const invalidate = vi.spyOn(view.queries, "invalidateQueries");
    fireEvent.click(within(step).getByRole("checkbox", { name: "Norwegian Bokmål" }));
    fireEvent.click(within(step).getByRole("button", { name: "Create" }));
    const dialog = screen.getByTestId("new-entry-dialog");
    expect((await within(dialog).findByTestId("create-missing-languages")).textContent).toContain("Norwegian Bokmål");
    await act(async () => {
      await new Promise((resolve) => setTimeout(resolve, 60));
    });
    expect(screen.getByTestId("welcome")).toBeTruthy();
    expect(screen.getByTestId("new-entry-dialog")).toBeTruthy();
    expect(invalidate.mock.calls.filter(([filters]) => filters?.queryKey?.[0] === "content")).toHaveLength(0);
    expect(view.queries.getQueryData<number>(["content", "change-count"])).toBe(before);
    fireEvent.click(within(dialog).getByRole("button", { name: "Open" }));
    await waitFor(() => expect(view.queries.getQueryData<number>(["content", "change-count"])).toBe(before + 1));
    await waitFor(() => expect(view.router.state.location.pathname).toBe(`/entries/${WELCOME_MADE}`));
  });

  it("refreshes content once when the welcome page goes away during a create", async () => {
    let asked = 0;
    let release: () => void = () => undefined;
    const held = new Promise<Answer>((resolve) => {
      release = () => resolve({ status: 201, body: { entry: welcomeEntry() } });
    });
    const view = renderAt(
      "/admin/",
      fakeHost(
        welcomeHost({
          onCreate: () => {
            asked++;
            return held;
          },
          onRead: () => problem(500, "internal", "internal", "The entry couldn't be read.", "Try again."),
        }),
      ),
    );
    const step = await beginWelcomeCreate();
    const invalidate = vi.spyOn(view.queries, "invalidateQueries");
    fireEvent.click(within(step).getByRole("button", { name: "Create" }));
    await waitFor(() => expect(asked).toBe(1));
    expect(invalidate.mock.calls.filter(([filters]) => filters?.queryKey?.[0] === "content")).toHaveLength(0);
    view.unmount();
    await act(async () => release());
    await waitFor(() => expect(invalidate.mock.calls.filter(([filters]) => filters?.queryKey?.[0] === "content")).toHaveLength(1));
    await act(async () => {
      await new Promise((resolve) => setTimeout(resolve, 60));
    });
    expect(invalidate.mock.calls.filter(([filters]) => filters?.queryKey?.[0] === "content")).toHaveLength(1);
  });

  /** A host whose live stream tells of the new entry once `tell` is called. */
  function tellingHost(base: Handler): { host: Handler; tell: () => Promise<void> } {
    let release: () => void = () => undefined;
    const wait = new Promise<void>((resolve) => {
      release = resolve;
    });
    const made = { id: 5, type: "entry.created", entry: WELCOME_MADE, locale: "en", changeset: null, fields: [], actor: null, at: "2026-12-01T10:00:00Z" };
    return {
      host: (call) =>
        url(call).pathname === `${BASE}/live`
          ? { status: 200, events: [{ event: "ready", id: "1", data: { changed: false } }, { wait }, { event: "change", data: made }, { wait: new Promise(() => undefined) }] }
          : base(call),
      // Hints are collected for 300 ms before content is read again.
      tell: () =>
        act(async () => {
          release();
          await new Promise((resolve) => setTimeout(resolve, 600));
        }),
    };
  }

  it("opens what was made though the live stream tells of it before it is read", async () => {
    let answer: () => void = () => undefined;
    const read = new Promise<Answer>((resolve) => {
      answer = () => resolve({ status: 200, body: welcomeEntry() });
    });
    const events: string[] = [];
    const base = welcomeHost({ events });
    const live = tellingHost((call) => (call.method === "GET" && url(call).pathname === `${BASE}/entries/${WELCOME_MADE}` ? read : base(call)));
    const view = renderAt("/admin/", fakeHost(live.host));
    const step = await beginWelcomeCreate();
    fireEvent.click(within(step).getByRole("button", { name: "Create" }));
    await waitFor(() => expect(events).toContain("create"));
    await live.tell();
    expect(events).toContain("tree:2");
    expect(screen.queryByTestId("new-entry-dialog")).not.toBeNull();
    await act(async () => answer());
    await waitFor(() => expect(view.router.state.location.pathname).toBe(`/entries/${WELCOME_MADE}`));
  });

  it("keeps a failed read's error though the live stream tells of the entry, also once the site has a page", async () => {
    let listed = false;
    const base = welcomeHost({ onRead: () => problem(500, "internal", "internal", "The entry couldn't be read.", "Try again.") });
    const page = { id: WELCOME_MADE, type: "landingPage", title: "First", locale: "en", status: "unpublished", hasChildren: false };
    let trees = 0;
    const live = tellingHost((call) => {
      if (url(call).pathname !== `${BASE}/sites/main/tree` || !listed) return base(call);
      trees++;
      return { status: 200, body: { site: "main", changeset: null, items: [page], next: null } };
    });
    const view = renderAt("/admin/", fakeHost(live.host));
    const step = await beginWelcomeCreate();
    fireEvent.click(within(step).getByRole("button", { name: "Create" }));
    await screen.findByText(/couldn't be read\./);
    listed = true;
    await live.tell();
    expect(trees).toBeGreaterThan(0);
    expect(screen.queryByText(/couldn't be read\./)).not.toBeNull();
    expect(view.router.state.location.pathname).toBe("/");
  });

  it("doesn't call a site empty for someone who may not read its pages", async () => {
    const base = libraryHost();
    const access = accessOf({ operations: ["access.mine", "schema.get", "sites.list", "changesets.list"] });
    const fake = fakeHost((call) => (url(call).pathname === `${BASE}/access` ? { status: 200, body: access } : base(call)));
    renderAt("/admin/", fake);
    expect((await screen.findByTestId("welcome")).textContent).toContain("Select a page or entry from the panel to start editing.");
    expect(fake.calls.some((c) => url(c).pathname.endsWith("/tree"))).toBe(false);
  });
});
