// Comparing a published changeset on its pages (M24-B2, docs/spec/13-admin.md#comparing-on-the-pages-m24) on the fake host:
// each side on a version-overlay token (before, after), the sides named for a published changeset, when and by whom in the bar
// instead of a decision, its entries from changesets.compare with their notes (changed again since, before missing, moved) and
// placeholders (created, unpublished), the drawer's field changes from entries.diff between the versions, Checked ticks bound
// to the versions it published, a token the Query API calls outdated made again unasked (and said only if that fails too), and
// the changeset's page listing its entries with Compare.
import { PREVIEW_PROTOCOL_VERSION } from "@aronia-cms/preview/protocol";
import { RouterProvider } from "@tanstack/react-router";
import { act, cleanup, fireEvent, render, screen, waitFor, within } from "@testing-library/react";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { fakeHost, servicesFor, type Call } from "./harness.js";
import { FakeAdmin, testQueryClient } from "../testing/fakeHost.js";
import { memoryRouter } from "../src/router.js";
import { PREVIEW_SUPPORT, supportKey } from "../src/editor/preview/support.js";
import { changesets, ids, publishedComparison, publishedCompareHost, type PublishedCompareOptions } from "../testing/fixtures.js";
import { publishedFingerprint, publishedPlace, type ComparedEntry } from "../src/pages/compare/published.js";
import { OUTDATED_PROBE_MS } from "../src/editor/preview/frame.js";

const PREVIEW = "https://www.example.com/__aronia/preview?path=/#token={token}";
const CS = changesets.published;
const at = (extra = "") => `/admin/changesets/${CS}/compare${extra}`;
const pathOf = (call: Call) => new URL(call.path, "https://cms.example.com").pathname;

function viewport(width: number, height = 900) {
  (window as unknown as { happyDOM: { setViewport(v: { width: number; height: number }): void } }).happyDOM.setViewport({ width, height });
}

// The site's overlay is known to compare (its first frame said so), so both frames load at once; `the site's preview package`
// below starts from nothing known.
beforeEach(() => {
  viewport(1440);
  PREVIEW_SUPPORT.set(supportKey(PREVIEW, "main"), "compares");
});
afterEach(() => {
  cleanup();
  PREVIEW_SUPPORT.clear();
  sessionStorage.clear();
  localStorage.clear();
});

function open(path: string, options: PublishedCompareOptions = {}) {
  const fake = fakeHost(publishedCompareHost(options));
  render(
    <FakeAdmin services={servicesFor(fake, { previewUrl: PREVIEW })} queries={testQueryClient()}>
      <RouterProvider router={memoryRouter(path)} />
    </FakeAdmin>,
  );
  return { fake };
}

async function iframeOf(side: "before" | "after"): Promise<HTMLIFrameElement> {
  const box = await screen.findByTestId(`compare-frame-${side}`);
  return within(box).findByTestId<HTMLIFrameElement>("preview-frame");
}
const tokenCalls = (fake: { calls: Call[] }) => fake.calls.filter((c) => pathOf(c) === "/api/authoring/v1/preview-tokens").map((c) => c.body);
const entryOf = (id: string) => (publishedComparison()["entries"] as unknown as ComparedEntry[]).find((e) => e.entry === id)!;

describe("comparing a published changeset", () => {
  it("reads each side through a version overlay, names the sides for a published changeset and says when and by whom it published", async () => {
    const { fake } = open(at());
    const before = await iframeOf("before");
    const after = await iframeOf("after");
    expect(tokenCalls(fake)).toContainEqual({ site: "main", versions: { changeset: CS, side: "before" }, language: "en" });
    expect(tokenCalls(fake)).toContainEqual({ site: "main", versions: { changeset: CS, side: "after" }, language: "en" });
    expect(tokenCalls(fake).some((b) => (b as { published?: unknown }).published === true)).toBe(false);
    expect(new URL(before.src).searchParams.get("path")).toBe("/garden-talk-in-april");
    expect(new URL(after.src).searchParams.get("path")).toBe("/garden-talk-in-april");
    expect(within(screen.getByTestId("compare-frame-before")).getByText("Before this changeset")).toBeTruthy();
    expect(within(screen.getByTestId("compare-frame-after")).getByText("Published version")).toBeTruthy();
    expect(screen.getByTestId("compare-published").textContent).toMatch(/^Published .+ by Kari Nilsen$/);
    expect(screen.queryByTestId("compare-approve")).toBeNull();
    expect(screen.queryByTestId("compare-reject")).toBeNull();
    // Garden talk was published again since: said above the frames, and in the rail.
    expect((await screen.findByTestId("compare-note-again")).textContent).toContain("Ola Nordmann");
    expect(within(screen.getByTestId("compare-rail")).getByText("Changed again since")).toBeTruthy();
    expect(changesetsGetEntries(fake)).toBe(true);
  });

  it("names the entries a published changeset's values reference, read in it first", async () => {
    const AUTHOR = "0195f3b0-0000-7000-8000-0000000000f1";
    const base = publishedCompareHost();
    const fake = fakeHost((call) => {
      if (pathOf(call).includes(`/entries/${ids.contact}/diff`)) {
        return { status: 200, body: { entry: ids.contact, type: "landingPage", from: "a", to: "b", parts: [{ locale: "en", before: true, after: true, changes: [{ path: "contact", before: null, after: { id: AUTHOR, type: "author" } }] }] } };
      }
      if (pathOf(call) === `/api/authoring/v1/entries/${AUTHOR}`) {
        return call.path.includes(`changeset=${CS}`) ? { status: 200, body: { id: AUTHOR, type: "author", locale: null, sys: { title: "Ingrid Berg", url: null, site: null }, fields: {} } } : { status: 503, body: {} };
      }
      return base(call);
    });
    render(
      <FakeAdmin services={servicesFor(fake, { previewUrl: PREVIEW })} queries={testQueryClient()}>
        <RouterProvider router={memoryRouter(at(`?entry=${ids.contact}&view=text`))} />
      </FakeAdmin>,
    );
    expect(await screen.findByText("Ingrid Berg")).toBeTruthy();
  });

  it("keeps the previous view while a published entry's diff is still pending, without flashing pages", async () => {
    let release!: () => void;
    const gate = new Promise<void>((resolve) => (release = resolve));
    let waited = false;
    const base = publishedCompareHost();
    const fake = fakeHost(async (call) => {
      if (pathOf(call).includes(`/entries/${ids.board}/diff`)) {
        waited = true;
        await gate;
      }
      return base(call);
    });
    const router = memoryRouter(at(`?entry=${ids.contact}`));
    render(
      <FakeAdmin services={servicesFor(fake, { previewUrl: PREVIEW })} queries={testQueryClient()}>
        <RouterProvider router={router} />
      </FakeAdmin>,
    );
    // Contact changed text only: it opens on Text and page.
    await waitFor(() => expect(document.querySelector<HTMLElement>(".compare-workspace")?.dataset["view"]).toBe("both"));
    const rail = screen.getByTestId("compare-rail");
    fireEvent.click(within(rail).getByText("Board members"));
    await waitFor(() => expect((router.state.location.search as { entry?: string }).entry).toBe(ids.board));
    await waitFor(() => expect(waited).toBe(true));
    // Pending isn't a diff without parts (which would open Pages): the previous view stays Both until the diff arrives.
    expect(document.querySelector<HTMLElement>(".compare-workspace")?.dataset["view"]).toBe("both");
    expect(screen.getByTestId("compare-diff")).toBeTruthy();
    release();
    // Board members moved, so once its diff is known it opens on Pages.
    await waitFor(() => expect(document.querySelector<HTMLElement>(".compare-workspace")?.dataset["view"]).toBe("pages"));
    expect(screen.getByTestId("compare-drawer")).toBeTruthy();
  });

  it("labels each side's outline with the title the entry had there: Before with the version it replaced (id@version)", async () => {
    open(at());
    const before = await iframeOf("before");
    const site = { postMessage: vi.fn() };
    Object.defineProperty(before, "contentWindow", { configurable: true, get: () => site });
    act(() => void window.dispatchEvent(new MessageEvent("message", { data: { type: "aronia:ready", version: PREVIEW_PROTOCOL_VERSION, path: "/garden-talk-in-april", features: ["compare"] }, origin: "https://www.example.com", source: site as unknown as Window })));
    const outlined = () => site.postMessage.mock.calls.map((c) => c[0] as { type: string; labels?: Record<string, string> }).filter((m) => m.type === "aronia:outline").at(-1);
    await waitFor(() => expect(outlined()?.labels?.[ids.gardenTalk]).toMatch(/^.+: Garden talk in March$/));
    // Only the selected entry is outlined; a page it created has no title before it and isn't outlined now.
    expect(outlined()?.labels?.[ids.springHours]).toBeUndefined();
  });

  it("shows placeholders for a page it created (before) and one it took down (after, at its last address)", async () => {
    open(at(`?entry=${ids.springHours}`));
    expect((await screen.findByTestId("compare-placeholder-before")).textContent).toContain("Not on the site before");
    await iframeOf("after");
    cleanup();
    open(at(`?entry=${ids.readingRoom}`));
    const placeholder = await screen.findByTestId("compare-placeholder-after");
    expect(placeholder.textContent).toContain("Removed from the site");
    expect(placeholder.textContent).toContain("/news/new-reading-room-opens");
    expect(new URL((await iframeOf("before")).src).searchParams.get("path")).toBe("/news/new-reading-room-opens");
  });

  it("opens a moved page at today's address on both sides and names the old one; says when the replaced version is missing", async () => {
    open(at(`?entry=${ids.board}`));
    expect(new URL((await iframeOf("before")).src).searchParams.get("path")).toBe("/about-us/board-members");
    expect(new URL((await iframeOf("after")).src).searchParams.get("path")).toBe("/about-us/board-members");
    expect((await screen.findByTestId("compare-note-moved")).textContent).toContain("/board-members to /about-us/board-members");
    cleanup();
    open(at(`?entry=${ids.contact}`));
    expect((await screen.findByTestId("compare-note-missing")).textContent).toContain("isn't in this database");
  });

  it("shows the field changes between the versions it replaced and published, from nothing for a part it created", async () => {
    const { fake } = open(at());
    const drawer = await screen.findByTestId("compare-drawer");
    await waitFor(() => expect(within(drawer).getAllByText(/with coffee/).length).toBeGreaterThan(0));
    const garden = entryOf(ids.gardenTalk).parts[0]!;
    const diffs = () => fake.calls.filter((c) => pathOf(c).endsWith("/diff")).map((c) => new URL(c.path, "https://cms.example.com"));
    expect(diffs().some((u) => u.pathname.includes(ids.gardenTalk) && u.searchParams.get("from") === garden.before && u.searchParams.get("to") === garden.after)).toBe(true);
    // The rail's pick: Spring opening hours, created, compares from nothing.
    const rail = screen.getByTestId("compare-rail");
    fireEvent.click(within(rail).getByText("Spring opening hours"));
    await waitFor(() => expect(diffs().some((u) => u.pathname.includes(ids.springHours) && u.searchParams.get("from") === "none")).toBe(true));
    // An open changeset's diff (changesets.diff) says nothing of a published one: it isn't what the drawer shows.
    expect(within(screen.getByTestId("compare-drawer")).queryByText("No field changes")).toBeNull();
  });

  it("ticks Checked, bound to the versions it published", async () => {
    open(at());
    const rail = await screen.findByTestId("compare-rail");
    await waitFor(() => expect(within(rail).getAllByTestId("compare-entry")).toHaveLength(5));
    expect(screen.getByTestId("compare-progress").textContent).toBe("Checked 0 of 5");
    fireEvent.click(within(rail).getAllByRole("checkbox")[0]!);
    await waitFor(() => expect(screen.getByTestId("compare-progress").textContent).toBe("Checked 1 of 5"));
    expect(within(screen.getByTestId("compare-drawer")).getByText("Checked")).toBeTruthy();
    const kept = JSON.parse(localStorage.getItem(`aronia:reviewed:ola@example.com:${CS}`) ?? "{}") as Record<string, string>;
    expect(kept[ids.gardenTalk]).toBe(publishedFingerprint(entryOf(ids.gardenTalk)));
    expect(publishedFingerprint(entryOf(ids.gardenTalk))).toContain(entryOf(ids.gardenTalk).parts[0]!.after!);
  });

  it(
    "makes an outdated token again unasked, and says so only when the new one is outdated too",
    async () => {
      const { fake } = open(at(), { outdated: "once" });
      await iframeOf("after");
      await waitFor(() => expect(tokenCalls(fake)).toHaveLength(4), { timeout: OUTDATED_PROBE_MS + 3_000 });
      await new Promise((resolve) => setTimeout(resolve, 200));
      expect(screen.queryByTestId("compare-outdated-after")).toBeNull();
      expect(screen.queryByTestId("compare-outdated-before")).toBeNull();
      cleanup();
      open(at(), { outdated: "always" });
      expect(await screen.findByTestId("compare-outdated-after", {}, { timeout: OUTDATED_PROBE_MS + 3_000 })).toBeTruthy();
    },
    OUTDATED_PROBE_MS * 2 + 10_000,
  );

  it("works out each entry's own page from changesets.compare", () => {
    expect(publishedPlace(entryOf(ids.springHours))).toMatchObject({ before: null, after: "/news/spring-opening-hours" });
    expect(publishedPlace(entryOf(ids.readingRoom))).toMatchObject({ before: "/news/new-reading-room-opens", after: null, previous: null });
    expect(publishedPlace(entryOf(ids.board))).toMatchObject({ before: "/about-us/board-members", after: "/about-us/board-members", previous: "/board-members" });
  });
});

describe("a published changeset's page", () => {
  it("lists what it published from changesets.compare, with Compare on pages and Compare per entry", async () => {
    const fake = fakeHost(publishedCompareHost());
    render(
      <FakeAdmin services={servicesFor(fake, { previewUrl: PREVIEW })} queries={testQueryClient()}>
        <RouterProvider router={memoryRouter(`/admin/changesets/${CS}`)} />
      </FakeAdmin>,
    );
    const list = await screen.findByTestId("published-entries");
    expect(within(list).getAllByTestId("published-entry")).toHaveLength(5);
    expect(within(list).getByText("Changed again since")).toBeTruthy();
    expect(within(list).getByText("Unpublished")).toBeTruthy();
    expect(screen.queryByText("It changes nothing.")).toBeNull();
    expect((await screen.findByTestId("changeset-compare")).getAttribute("href")).toBe(`/admin/changesets/${CS}/compare`);
    expect(within(list).getAllByTestId("entry-compare")[0]!.getAttribute("href")).toBe(`/admin/changesets/${CS}/compare?entry=${ids.gardenTalk}`);
    expect(screen.queryByTestId("changeset-preview")).toBeNull();
    // Its own list, under its own heading; not the open changeset's entries (its drafts are gone) or "what publishing it changes".
    expect(screen.getByRole("list", { name: "Entries it published" })).toBe(list);
    expect(screen.queryByText("What publishing it changes")).toBeNull();
    expect(screen.queryByTestId("add-entry")).toBeNull();
  });
});

/** The route read the published changeset's entries from changesets.compare. */
function changesetsGetEntries(fake: { calls: Call[] }): boolean {
  return fake.calls.some((c) => pathOf(c) === `/api/authoring/v1/changesets/${CS}/compare`);
}
