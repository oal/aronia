// Comparing a changeset on its pages (M24-A2, docs/spec/13-admin.md#comparing-on-the-pages-m24) on the fake host:
// `/admin/changesets/{id}/compare` with two frames (Before on a published-only token, After on the changeset's, each on a
// slot of its own), outlines of the changed regions, scrolling relayed from one frame to the other (and not while Scroll
// together is off), an older overlay shown one side at a time with the selected entry highlighted, After loaded only once
// Before's overlay said it compares, flip mode below 1100 px with F, the rail's
// Reviewed ticks bound to each entry's fingerprint, the entry's pages, Approve from the bar, and the ways in.
import { RouterProvider } from "@tanstack/react-router";
import { act, cleanup, fireEvent, render, screen, waitFor, within } from "@testing-library/react";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { fakeHost, servicesFor, type Call, type Json } from "./harness.js";
import { FakeAdmin, testQueryClient } from "../testing/fakeHost.js";
import { memoryRouter } from "../src/router.js";
import { PREVIEW_SUPPORT, supportKey } from "../src/editor/preview/support.js";
import { changesets, compareHost, ids, type CompareOptions } from "../testing/fixtures.js";
import { entryFingerprint, forgetReviewed, readReviewed, writeReviewed } from "../src/pages/compare/reviewed.js";
import { readCompareSearch, compareHref } from "../src/pages/compare/search.js";

const PREVIEW = "https://www.example.com/__aronia/preview?path=/#token={token}";
const SITE_ORIGIN = "https://www.example.com";
const CS = changesets.newsletter;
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

function open(path: string, options: CompareOptions = {}) {
  const fake = fakeHost(compareHost(CS, options));
  const router = memoryRouter(path);
  render(
    <FakeAdmin services={servicesFor(fake, { previewUrl: PREVIEW })} queries={testQueryClient()}>
      <RouterProvider router={router} />
    </FakeAdmin>,
  );
  return { fake, router };
}

interface SiteWindow {
  postMessage: ReturnType<typeof vi.fn>;
}
const windows = new WeakMap<HTMLIFrameElement, SiteWindow>();

async function frameOf(side: "before" | "after"): Promise<HTMLIFrameElement> {
  const box = await screen.findByTestId(`compare-frame-${side}`);
  const iframe = await within(box).findByTestId<HTMLIFrameElement>("preview-frame");
  if (!windows.has(iframe)) {
    const site: SiteWindow = { postMessage: vi.fn() };
    Object.defineProperty(iframe, "contentWindow", { configurable: true, get: () => site });
    windows.set(iframe, site);
  }
  return iframe;
}
const siteOf = (iframe: HTMLIFrameElement) => windows.get(iframe)!;
const sent = (iframe: HTMLIFrameElement, type: string) => siteOf(iframe).postMessage.mock.calls.map((c) => c[0] as { type: string; [key: string]: unknown }).filter((m) => m.type === type);

function fromSite(iframe: HTMLIFrameElement, data: Json) {
  act(() => void window.dispatchEvent(new MessageEvent("message", { data, origin: SITE_ORIGIN, source: siteOf(iframe) as unknown as Window })));
}
const ready = (path: string, features: string[] = ["stega", "patch", "edit", "point", "open", "compare"]): Json => ({ type: "aronia:ready", version: 2, path, features });
const anchor = { entry: ids.gardenTalk, path: "body", occurrence: 1, text: "Bring your", offset: 40, height: 100 };
const scroll: Json = { type: "aronia:scroll", version: 2, anchors: [anchor], ratio: 0.35 };

describe("the compare route", () => {
  it("shows Before on a published-only token and After on the changeset's, each on a slot of its own, at the entry's page", async () => {
    const { fake } = open(at());
    const before = await frameOf("before");
    const after = await frameOf("after");
    const tokens = fake.calls.filter((c) => pathOf(c) === "/api/authoring/v1/preview-tokens").map((c) => c.body);
    expect(tokens).toContainEqual({ site: "main", published: true });
    expect(tokens).toContainEqual({ site: "main", changesets: [CS] });
    expect(new URL(before.src).searchParams.get("path")).toBe("/garden-talk-in-april");
    expect(new URL(after.src).searchParams.get("path")).toBe("/garden-talk-in-april");
    const slotOf = (iframe: HTMLIFrameElement) => /slot=([A-Za-z0-9]+)/.exec(new URL(iframe.src).hash)?.[1];
    expect(slotOf(before)).toMatch(/^[A-Za-z0-9]{12}b$/);
    expect(slotOf(after)).toMatch(/^[A-Za-z0-9]{12}a$/);
    expect(slotOf(before)!.slice(0, 12)).toBe(slotOf(after)!.slice(0, 12));
    // The shell leaves the route bare: no sections.
    expect(screen.queryByRole("navigation", { name: "Sections" })).toBeNull();
  });

  it("outlines the changed regions, after solid and before dashed, labelled by entry", async () => {
    open(at());
    const before = await frameOf("before");
    const after = await frameOf("after");
    fromSite(before, ready("/garden-talk-in-april"));
    fromSite(after, ready("/garden-talk-in-april"));
    await waitFor(() => expect(sent(after, "aronia:outline").at(-1)).toBeDefined());
    const solid = sent(after, "aronia:outline").at(-1)!;
    expect(solid["style"]).toBe("solid");
    expect(solid["entries"]).toContainEqual({ entry: ids.gardenTalk, paths: ["summary", "starts", "body"] });
    // Each side labels an entry with its type and its own title; one the changeset creates has no title before.
    expect((solid["labels"] as Record<string, string>)[ids.gardenTalk]).toMatch(/^.+: Garden talk in April$/);
    const dashed = sent(before, "aronia:outline").at(-1)!;
    expect(dashed["style"]).toBe("dashed");
    await waitFor(() => expect((sent(before, "aronia:outline").at(-1)!["labels"] as Record<string, string>)[ids.gardenTalk]).toMatch(/^.+: Garden talk in April$/));
    const labels = sent(before, "aronia:outline").at(-1)!["labels"] as Record<string, string>;
    expect(labels[ids.springHours]).not.toContain("Spring opening hours");
    // Outline changes off: the outlines go.
    fireEvent.click(screen.getByRole("checkbox", { name: "Outline changes" }));
    await waitFor(() => expect(sent(after, "aronia:outline").at(-1)!["entries"]).toEqual([]));
  });

  it("relays where the person scrolled one frame to the other, and not while Scroll together is off", async () => {
    open(at());
    const before = await frameOf("before");
    const after = await frameOf("after");
    fromSite(before, ready("/garden-talk-in-april"));
    fromSite(after, ready("/garden-talk-in-april"));
    // Bringing the entry into view (below) is a scrollTo with an entry: these are the relayed ones.
    const relayed = (iframe: HTMLIFrameElement) => sent(iframe, "aronia:scrollTo").filter((m) => !("entry" in m));
    fromSite(after, scroll);
    expect(relayed(before)).toEqual([{ type: "aronia:scrollTo", version: 2, anchors: [anchor], ratio: 0.35 }]);
    expect(relayed(after)).toEqual([]);
    fromSite(before, scroll);
    expect(relayed(after)).toHaveLength(1);
    fireEvent.click(screen.getByRole("checkbox", { name: "Scroll together" }));
    fromSite(after, scroll);
    expect(relayed(before)).toHaveLength(1);
  });

  it("brings the selected entry's region into view in both frames once they show its page, and again on a pick", async () => {
    open(at());
    const before = await frameOf("before");
    const after = await frameOf("after");
    const reveals = (iframe: HTMLIFrameElement) => sent(iframe, "aronia:scrollTo").filter((m) => "entry" in m);
    // Not before the page asked for shows.
    fromSite(after, ready("/somewhere-else"));
    expect(reveals(after)).toEqual([]);
    fromSite(before, ready("/garden-talk-in-april"));
    fromSite(after, ready("/garden-talk-in-april"));
    await waitFor(() => expect(reveals(after)).toEqual([{ type: "aronia:scrollTo", version: 2, anchors: [], ratio: 0, entry: ids.gardenTalk }]));
    expect(reveals(before)).toHaveLength(1);
    // The outlines went first: the overlay finds the entry's changed region.
    const order = siteOf(after).postMessage.mock.calls.map((c) => (c[0] as { type: string }).type);
    expect(order.lastIndexOf("aronia:outline")).toBeLessThan(order.lastIndexOf("aronia:scrollTo"));
    // The same page again (a reload of its overlay): not again.
    fromSite(after, ready("/garden-talk-in-april"));
    expect(reveals(after)).toHaveLength(1);
    // Picking the page in the rail again brings it into view again.
    fireEvent.click((await within(screen.getByTestId("compare-rail")).findAllByTestId("compare-page"))[0]!);
    await waitFor(() => expect(reveals(after)).toHaveLength(2));
    expect(reveals(before)).toHaveLength(2);
  });

  it("flips below 1100 px: one frame shown, the other kept, and F toggles them", async () => {
    viewport(900);
    open(at());
    const main = await screen.findByTestId("compare");
    await waitFor(() => expect(main.dataset["flip"]).toBe("true"));
    expect(screen.queryByTestId("compare-sides")).toBeNull();
    await frameOf("before");
    expect(screen.getByTestId("compare-frame-before").dataset["hidden"]).toBe("true");
    expect(screen.getByTestId("compare-frame-after").dataset["hidden"]).toBeUndefined();
    fireEvent.keyDown(window, { key: "f" });
    expect(screen.getByTestId("compare-frame-before").dataset["hidden"]).toBeUndefined();
    expect(screen.getByTestId("compare-frame-after").dataset["hidden"]).toBe("true");
    // Not while typing.
    fireEvent.click(screen.getByTestId("compare-reject"));
    const text = await screen.findByRole("textbox");
    fireEvent.keyDown(text, { key: "f" });
    expect(screen.getByTestId("compare-frame-before").dataset["hidden"]).toBeUndefined();
  });

  it("on a phone's screen: two selects instead of the rail, the frames at a phone's width unless chosen otherwise", async () => {
    viewport(390, 844);
    const { router } = open(at());
    const picker = await screen.findByTestId("compare-picker");
    expect(screen.queryByTestId("compare-rail")).toBeNull();
    expect(within(picker).getByText("Entry")).toBeTruthy();
    await waitFor(() => expect(within(picker).getByText("Page")).toBeTruthy());
    await frameOf("after");
    expect(document.querySelector(".compare-frames")!.getAttribute("data-device")).toBe("phone");
    expect(screen.getByTestId("compare-flip-hint").textContent).toBe("F flips");
    fireEvent.click(screen.getByTestId("compare-device-desktop"));
    await waitFor(() => expect((router.state.location.search as { device?: string }).device).toBe("desktop"));
    expect(document.querySelector(".compare-frames")!.getAttribute("data-device")).toBe("desktop");
  });

  it("keeps the drawer folded on a short screen until opened, and remembers it in the tab", async () => {
    viewport(1440, 800);
    open(at());
    const toggle = await screen.findByTestId("compare-drawer-toggle");
    expect(toggle.getAttribute("aria-expanded")).toBe("false");
    fireEvent.click(toggle);
    expect(toggle.getAttribute("aria-expanded")).toBe("true");
    expect(sessionStorage.getItem("aronia:compare:drawer")).toBe("open");
    cleanup();
    open(at());
    expect((await screen.findByTestId("compare-drawer-toggle")).getAttribute("aria-expanded")).toBe("true");
    // The skip before the frames goes to it.
    fireEvent.click(screen.getByTestId("compare-skip"));
    expect(document.activeElement).toBe(screen.getByTestId("compare-drawer-toggle"));
  });

  it("doesn't read the published side of an entry the changeset creates", async () => {
    const { fake } = open(at(`?entry=${ids.springHours}`));
    await frameOf("after");
    await waitFor(() => expect(fake.calls.some((c) => pathOf(c) === `/api/authoring/v1/entries/${ids.springHours}` && c.path.includes("changeset="))).toBe(true));
    expect(fake.calls.filter((c) => pathOf(c) === `/api/authoring/v1/entries/${ids.springHours}` && !c.path.includes("changeset="))).toEqual([]);
  });

  it("offers Side by side or Flip where there is room", async () => {
    open(at());
    const main = await screen.findByTestId("compare");
    expect(main.dataset["flip"]).toBeUndefined();
    fireEvent.click(await screen.findByTestId("compare-flip"));
    await waitFor(() => expect(main.dataset["flip"]).toBe("true"));
  });

  it("shows a placeholder where the page doesn't exist on one side, and a moved page at each address", async () => {
    const { router } = open(at(`?entry=${ids.springHours}`));
    expect(await screen.findByTestId("compare-placeholder-before")).toBeTruthy();
    expect(new URL((await frameOf("after")).src).searchParams.get("path")).toBe("/news/spring-opening-hours");
    await act(() => router.navigate({ href: at(`?entry=${ids.board}`) }));
    await waitFor(async () => expect(new URL((await frameOf("before")).src).searchParams.get("path")).toBe("/board-members"));
    expect(new URL((await frameOf("after")).src).searchParams.get("path")).toBe("/about-us/board-members");
  });

  it("lists the entry's own page and the pages that use it, and says how many use it without a page", async () => {
    const { router } = open(at());
    const rail = await screen.findByTestId("compare-rail");
    const pages = await within(rail).findAllByTestId("compare-page");
    expect(pages.map((p) => p.textContent)).toEqual(["/garden-talk-in-april", "/uses it: Welcome to the library"]);
    expect(within(rail).getByTestId("compare-without-page").textContent).toBe("Used by 1 entry without a page.");
    fireEvent.click(pages[1]!);
    await waitFor(() => expect((router.state.location.search as { path?: string }).path).toBe("/"));
    await waitFor(async () => expect(new URL((await frameOf("before")).src).searchParams.get("path")).toBe("/"));
    expect(new URL((await frameOf("after")).src).searchParams.get("path")).toBe("/");
  });

  it("approves from the bar with the content hash opened and a comment", async () => {
    const { fake } = open(at());
    const approve = await screen.findByTestId("compare-approve");
    await waitFor(() => expect(approve.hasAttribute("disabled")).toBe(false));
    fireEvent.click(approve);
    const dialog = await screen.findByRole("dialog");
    fireEvent.change(within(dialog).getByRole("textbox"), { target: { value: "Checked on the pages" } });
    await waitFor(() => expect(within(dialog).getByTestId("compare-approve-submit").hasAttribute("disabled")).toBe(false));
    fireEvent.click(within(dialog).getByTestId("compare-approve-submit"));
    await waitFor(() => expect(fake.calls.some((c) => pathOf(c) === `/api/authoring/v1/changesets/${CS}/approve`)).toBe(true));
    const call = fake.calls.find((c) => pathOf(c) === `/api/authoring/v1/changesets/${CS}/approve`)!;
    expect(call.body).toEqual({ contentHash: "c0ffee", comment: "Checked on the pages" });
  });
});

describe("the site's preview package", () => {
  beforeEach(() => PREVIEW_SUPPORT.clear());
  const loaded = (side: "before" | "after") => within(screen.getByTestId(`compare-frame-${side}`)).queryByTestId("preview-frame");

  it("loads After only once Before's overlay said it compares, and then both side by side", async () => {
    open(at());
    const before = await frameOf("before");
    // An older overlay keeps one slot state per tab: until Before says, After waits.
    expect(await screen.findByTestId("compare-waiting-after")).toBeTruthy();
    expect(loaded("after")).toBeNull();
    fromSite(before, ready("/garden-talk-in-april"));
    const after = await frameOf("after");
    expect(new URL(after.src).hash).toMatch(/slot=[A-Za-z0-9]{12}a(&|$)/);
    expect(screen.getByTestId("compare").dataset["flip"]).toBeUndefined();
    expect(screen.queryByTestId("compare-older")).toBeNull();
  });

  it("shows an older overlay one side at a time, each loaded alone, and says to update the site's packages", async () => {
    open(at());
    const before = await frameOf("before");
    fromSite(before, ready("/garden-talk-in-april", ["stega", "patch", "edit"]));
    expect(await screen.findByTestId("compare-older")).toBeTruthy();
    const main = screen.getByTestId("compare");
    await waitFor(() => expect(main.dataset["flip"]).toBe("true"));
    // No Side by side to choose; After is shown, and loaded alone.
    expect(screen.queryByTestId("compare-sides")).toBeNull();
    const after = await frameOf("after");
    await waitFor(() => expect(loaded("before")).toBeNull());
    fromSite(after, ready("/garden-talk-in-april", ["stega", "patch", "edit"]));
    await waitFor(() => expect(sent(after, "aronia:highlight").at(-1)).toEqual({ type: "aronia:highlight", version: 2, entry: ids.gardenTalk }));
    // Flipping to Before loads it, and After goes.
    fireEvent.keyDown(window, { key: "f" });
    expect(await frameOf("before")).toBeTruthy();
    await waitFor(() => expect(loaded("after")).toBeNull());
  });

  it("loads After alone first where Before has no page", async () => {
    open(at(`?entry=${ids.springHours}`));
    expect(await screen.findByTestId("compare-placeholder-before")).toBeTruthy();
    expect(await frameOf("after")).toBeTruthy();
  });
});

describe("the Reviewed ticks", () => {
  const USER = "ola@example.com";
  it("keeps a tick only while the entry is as it was ticked, for this person and changeset, and forgets them on sign-out", () => {
    const garden = { parts: [{ locale: "en", revision: 9 }, { locale: "nb", revision: 5 }], changes: [] };
    writeReviewed(USER, CS, ids.gardenTalk, entryFingerprint(garden));
    writeReviewed(USER, CS, ids.board, entryFingerprint({ parts: [], changes: [{ kind: "move", locale: null }] }));
    expect(readReviewed(USER, CS)[ids.gardenTalk]).toBe(entryFingerprint(garden));
    expect(entryFingerprint({ ...garden, parts: [{ locale: "nb", revision: 5 }, { locale: "en", revision: 9 }] })).toBe(entryFingerprint(garden));
    expect(entryFingerprint({ ...garden, parts: [{ locale: "en", revision: 10 }, { locale: "nb", revision: 5 }] })).not.toBe(entryFingerprint(garden));
    expect(readReviewed("kari@example.com", CS)).toEqual({});
    expect(readReviewed(USER, changesets.april)).toEqual({});
    localStorage.setItem("aronia:recent:ola@example.com", "[]");
    forgetReviewed();
    expect(readReviewed(USER, CS)).toEqual({});
    expect(localStorage.getItem("aronia:recent:ola@example.com")).toBe("[]");
  });

  it("survives storage that throws", () => {
    const get = vi.spyOn(Storage.prototype, "getItem").mockImplementation(() => {
      throw new Error("blocked");
    });
    const set = vi.spyOn(Storage.prototype, "setItem").mockImplementation(() => {
      throw new Error("blocked");
    });
    expect(readReviewed(USER, CS)).toEqual({});
    expect(writeReviewed(USER, CS, ids.board, "x")).toEqual({ [ids.board]: "x" });
    get.mockRestore();
    set.mockRestore();
  });

  it("clears the tick of an entry edited since, and no other", async () => {
    open(at());
    const rail = await screen.findByTestId("compare-rail");
    await waitFor(() => expect(within(rail).getAllByTestId("compare-entry")).toHaveLength(3));
    const boxes = () => within(rail).getAllByRole("checkbox");
    fireEvent.click(boxes()[0]!);
    fireEvent.click(boxes()[2]!);
    await waitFor(() => expect(screen.getByTestId("compare-progress").textContent).toBe("Reviewed 2 of 3"));
    cleanup();
    // Garden talk was edited in the changeset meanwhile (its English part's revision went up).
    open(at(), { revision: 10 });
    const again = await screen.findByTestId("compare-rail");
    await waitFor(() => expect(within(again).getAllByTestId("compare-entry")).toHaveLength(3));
    await waitFor(() => expect(screen.getByTestId("compare-progress").textContent).toBe("Reviewed 1 of 3"));
    const ticked = within(again).getAllByRole("checkbox").map((b) => (b as HTMLInputElement).checked);
    expect(ticked).toEqual([false, false, true]);
  });
});

describe("the ways in", () => {
  it("links from the changeset's page and from each entry's diff", async () => {
    const fake = fakeHost(compareHost(CS));
    const router = memoryRouter(`/admin/changesets/${CS}`);
    render(
      <FakeAdmin services={servicesFor(fake, { previewUrl: PREVIEW })} queries={testQueryClient()}>
        <RouterProvider router={router} />
      </FakeAdmin>,
    );
    const header = await screen.findByTestId("changeset-compare");
    expect(header.getAttribute("href")).toBe(`/admin/changesets/${CS}/compare`);
    const links = await screen.findAllByTestId("entry-compare");
    expect(links[0]!.getAttribute("href")).toBe(`/admin/changesets/${CS}/compare?entry=${ids.gardenTalk}`);
  });

  it("reads and writes its address", () => {
    expect(readCompareSearch({ entry: "e1", path: "news", device: "phone", locale: "", resume: "n1" })).toEqual({ entry: "e1", path: "/news", device: "phone", resume: "n1" });
    expect(readCompareSearch({ device: "tablet" })).toEqual({});
    expect(compareHref("c1", { entry: "e1", path: "/a b", device: "phone" })).toBe("/admin/changesets/c1/compare?entry=e1&path=%2Fa+b&device=phone");
  });
});

describe("with several sites", () => {
  // The library with its preview address, the events site with one of its own, and the docs site without one here.
  const EVENTS = "https://events.example.org/__aronia/preview?path=/#token={token}";
  const site = (id: string, preview: string | null): Json => ({ id, locales: ["en"], defaultLocale: "en", urlStrategy: "localePrefixExceptDefault", origin: null, aliases: [], indexable: false, preview });
  function openSites(path: string) {
    const review = compareHost(CS);
    const fake = fakeHost((call) =>
      pathOf(call) === "/api/authoring/v1/sites" ? { status: 200, body: { items: [site("main", PREVIEW), site("events", EVENTS), site("docs", null)] } } : review(call),
    );
    render(
      <FakeAdmin services={servicesFor(fake)} queries={testQueryClient()}>
        <RouterProvider router={memoryRouter(path)} />
      </FakeAdmin>,
    );
    return fake;
  }

  it("compares a page on its own site's preview address, with tokens for that site", async () => {
    PREVIEW_SUPPORT.set(supportKey(EVENTS, "events"), "compares");
    const fake = openSites(at("?path=/agenda&site=events"));
    const before = await frameOf("before");
    const after = await frameOf("after");
    expect(new URL(before.src).origin).toBe("https://events.example.org");
    expect(new URL(after.src).origin).toBe("https://events.example.org");
    expect(new URL(after.src).searchParams.get("path")).toBe("/agenda");
    const tokens = fake.calls.filter((c) => pathOf(c) === "/api/authoring/v1/preview-tokens").map((c) => c.body);
    expect(tokens).toContainEqual({ site: "events", published: true });
    expect(tokens).toContainEqual({ site: "events", changesets: [CS] });
    expect(tokens).not.toContainEqual({ site: "main", published: true });
  });

  it("says a page's site has no preview address here, in place of the frames", async () => {
    openSites(at("?path=/start&site=docs"));
    const notice = await screen.findByTestId("compare-no-preview");
    expect(notice.textContent).toContain("Aronia:Sites:docs:PreviewUrl");
    expect(screen.queryByTestId("compare-frame-before")).toBeNull();
  });
});
