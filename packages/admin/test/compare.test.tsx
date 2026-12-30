// Reviewing a changeset on its pages (docs/spec/13-admin.md#comparing-on-the-pages-m24) on the fake host: two frames (Before
// on a published-only token, After on the changeset's, each on a slot of its own), outlines of the changed regions, scrolling
// relayed from one frame to the other (and not while Scroll together is off), an older overlay shown one side at a time with
// the selected entry highlighted, After loaded only once Before's overlay said it compares, one frame at a time below 1100 px
// with F, the Reviewed ticks bound to each entry's fingerprint, the entry's pages, Approve from the bar, and the old address.
import { PREVIEW_PROTOCOL_VERSION } from "@aronia-cms/preview/protocol";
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
const at = (extra = "") => `/admin/changesets/${CS}${extra}`;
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
const display = async (testId: string) => {
  if (screen.queryByTestId(testId) === null) fireEvent.click(screen.getByTestId("compare-display"));
  fireEvent.click(await screen.findByTestId(testId));
};

function fromSite(iframe: HTMLIFrameElement, data: Json, origin = SITE_ORIGIN) {
  act(() => void window.dispatchEvent(new MessageEvent("message", { data, origin, source: siteOf(iframe) as unknown as Window })));
}
const ready = (path: string, features: string[] = ["stega", "patch", "edit", "point", "open", "compare"]): Json => ({ type: "aronia:ready", version: PREVIEW_PROTOCOL_VERSION, path, features });
const anchor = { entry: ids.gardenTalk, path: "body", occurrence: 1, text: "Bring your", offset: 40, height: 100 };
const scroll: Json = { type: "aronia:scroll", version: PREVIEW_PROTOCOL_VERSION, anchors: [anchor], ratio: 0.35 };

describe("the review's pages", () => {
  it("shows Before on a published-only token and After on the changeset's, each on a slot of its own, at the entry's page", async () => {
    const { fake } = open(at());
    const before = await frameOf("before");
    const after = await frameOf("after");
    const tokens = fake.calls.filter((c) => pathOf(c) === "/api/authoring/v1/preview-tokens").map((c) => c.body);
    expect(tokens).toContainEqual({ site: "main", published: true, language: "en" });
    expect(tokens).toContainEqual({ site: "main", changesets: [CS], language: "en" });
    expect(new URL(before.src).searchParams.get("path")).toBe("/garden-talk-in-april");
    expect(new URL(after.src).searchParams.get("path")).toBe("/garden-talk-in-april");
    const slotOf = (iframe: HTMLIFrameElement) => /slot=([A-Za-z0-9]+)/.exec(new URL(iframe.src).hash)?.[1];
    expect(slotOf(before)).toMatch(/^[A-Za-z0-9]{12}b$/);
    expect(slotOf(after)).toMatch(/^[A-Za-z0-9]{12}a$/);
    expect(slotOf(before)!.slice(0, 12)).toBe(slotOf(after)!.slice(0, 12));
    // Both frames are comparison frames: their overlays hide hints.
    expect(new URL(before.src).hash).toMatch(/(^#|&)compare=1(&|$)/);
    expect(new URL(after.src).hash).toMatch(/(^#|&)compare=1(&|$)/);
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
    // Only the selected entry is outlined (an open changeset and a published one): its changed paths.
    expect(solid["entries"]).toHaveLength(1);
    expect(solid["entries"]).toContainEqual(expect.objectContaining({ entry: ids.gardenTalk, paths: ["summary", "starts", "body"] }));
    expect((solid["labels"] as Record<string, string>)[ids.gardenTalk]).toMatch(/^.+: Garden talk in April$/);
    const dashed = sent(before, "aronia:outline").at(-1)!;
    expect(dashed["style"]).toBe("dashed");
    await waitFor(() => expect((sent(before, "aronia:outline").at(-1)!["labels"] as Record<string, string>)[ids.gardenTalk]).toMatch(/^.+: Garden talk in April$/));
    const labels = sent(before, "aronia:outline").at(-1)!["labels"] as Record<string, string>;
    expect(Object.keys(labels)).toEqual([ids.gardenTalk]);
    // Outline changes off: the outlines go.
    await display("compare-outline");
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
    expect(relayed(before)).toEqual([{ type: "aronia:scrollTo", version: PREVIEW_PROTOCOL_VERSION, anchors: [anchor], ratio: 0.35 }]);
    expect(relayed(after)).toEqual([]);
    fromSite(before, scroll);
    expect(relayed(after)).toHaveLength(1);
    await display("compare-together");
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
    await waitFor(() => expect(reveals(after)).toEqual([{ type: "aronia:scrollTo", version: PREVIEW_PROTOCOL_VERSION, anchors: [], ratio: 0, entry: ids.gardenTalk }]));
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

  it("shows one frame below 1100 px, keeps the other, and F goes from one to the other", async () => {
    viewport(900);
    open(at());
    const main = await screen.findByTestId("compare");
    // Side by side isn't offered where the two don't fit, and a link that asks for it shows one.
    await waitFor(() => expect(main.dataset["view"]).toBe("page"));
    expect(screen.queryByTestId("compare-view-pages")).toBeNull();
    await frameOf("before");
    expect(screen.getByTestId("compare-frame-before").dataset["hidden"]).toBe("true");
    expect(screen.getByTestId("compare-frame-after").dataset["hidden"]).toBeUndefined();
    fireEvent.keyDown(window, { key: "f" });
    expect(screen.getByTestId("compare-frame-before").dataset["hidden"]).toBeUndefined();
    expect(screen.getByTestId("compare-frame-after").dataset["hidden"]).toBe("true");
    // Not while typing.
    const reject = screen.getByTestId("compare-reject");
    await waitFor(() => expect(reject.hasAttribute("disabled")).toBe(false));
    fireEvent.click(reject);
    const text = await screen.findByRole("textbox");
    fireEvent.keyDown(text, { key: "f" });
    expect(screen.getByTestId("compare-frame-before").dataset["hidden"]).toBeUndefined();
  });

  it("on a phone's screen: the page has the stage at a phone's width, and the panel is one press away and says how many are left", async () => {
    viewport(390, 844);
    const { router } = open(at());
    const opener = await screen.findByTestId("review-open-panel");
    expect(opener.textContent).toBe("Reviewed 0 of 3");
    // The panel is there, closed.
    const panel = screen.getByTestId("panel");
    expect(panel.hidden).toBe(true);
    await frameOf("after");
    expect(document.querySelector(".compare-frames")!.getAttribute("data-device")).toBe("phone");
    await display("compare-device-desktop");
    await waitFor(() => expect((router.state.location.search as { device?: string }).device).toBe("desktop"));
    expect(document.querySelector(".compare-frames")!.getAttribute("data-device")).toBe("desktop");
    // Picking an entry there closes the panel over the page again.
    fireEvent.click(opener);
    await waitFor(() => expect(panel.hidden).toBe(false));
    const rail = await screen.findByTestId("compare-rail");
    fireEvent.click(within(rail).getAllByTestId("compare-entry-pick").find((b) => b.textContent!.includes("Board members"))!);
    await waitFor(() => expect((router.state.location.search as { entry?: string }).entry).toBe(ids.board));
    await waitFor(() => expect(panel.hidden).toBe(true));
    expect(screen.getByTestId("review-open-panel")).toBeTruthy();
  });

  it("doesn't read the published side of an entry the changeset creates", async () => {
    const { fake } = open(at(`?entry=${ids.springHours}`));
    await frameOf("after");
    await waitFor(() => expect(fake.calls.some((c) => pathOf(c) === `/api/authoring/v1/entries/${ids.springHours}` && c.path.includes("changeset="))).toBe(true));
    expect(fake.calls.filter((c) => pathOf(c) === `/api/authoring/v1/entries/${ids.springHours}` && !c.path.includes("changeset="))).toEqual([]);
  });

  it("keeps both frames when the panel, the view or the change changes, and shows Before or After where one shows", async () => {
    open(at());
    const main = await screen.findByTestId("compare");
    const before = await frameOf("before");
    const after = await frameOf("after");
    fireEvent.click(await screen.findByTestId("compare-view-page"));
    await waitFor(() => expect(main.dataset["view"]).toBe("page"));
    fireEvent.click(screen.getByTestId("compare-side-before"));
    expect(screen.getByTestId("compare-frame-before").dataset["hidden"]).toBeUndefined();
    expect(screen.getByTestId("compare-frame-after").dataset["hidden"]).toBe("true");
    // Behind the text they stay loaded, out of reach.
    fireEvent.click(screen.getByTestId("compare-view-text"));
    await waitFor(() => expect(main.dataset["view"]).toBe("text"));
    expect(document.querySelector(".review-pages")!.getAttribute("aria-hidden")).toBe("true");
    fireEvent.click(screen.getByTestId("compare-view-pages"));
    fireEvent.click(screen.getByTestId("compare-next-change"));
    fireEvent.click(within(await screen.findByTestId("review-wording-switch")).getByRole("switch"));
    expect(await frameOf("before")).toBe(before);
    expect(await frameOf("after")).toBe(after);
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
    await within(rail).findByTestId("compare-uses-toggle");
    const pages = within(rail).getAllByTestId("compare-page").filter((p) => p.closest("[hidden]") === null);
    // Its own address, and the pages that use it folded away under one disclosure.
    expect(pages.map((p) => p.textContent)).toEqual(["/garden-talk-in-april"]);
    // An open changeset's moved entry carries its Moved badge.
    const moved = within(rail).getAllByTestId("compare-entry").find((e) => e.textContent?.includes("Board members"))!;
    expect(within(moved).getByText("Moved")).toBeTruthy();
    const toggle = within(rail).getByTestId("compare-uses-toggle");
    expect(toggle.getAttribute("aria-expanded")).toBe("false");
    expect(toggle.textContent).toBe("Used on 1 other page");
    fireEvent.click(toggle);
    expect(toggle.getAttribute("aria-expanded")).toBe("true");
    // Its items lead with the page's title, its path second.
    const all = await within(rail).findAllByTestId("compare-page");
    expect(all.map((p) => p.textContent)).toEqual(["/garden-talk-in-april", "Welcome to the library/"]);
    expect(within(rail).getByTestId("compare-without-page").textContent).toBe("Used by 1 entry without a page.");
    fireEvent.click(all[1]!);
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

describe("picking an entry whose pages aren't known yet (#458)", () => {
  const EVENTS = "https://events.example.org/__aronia/preview?path=/#token={token}";
  const GARDEN = "/garden-talk-in-april";
  /** What Board members is here: an entry without a page of its own, shown on Garden talk's page, on none, or on another site's. */
  type Board = "used" | "nowhere" | "events" | "own";
  /** The route with Garden talk's page showing in both frames; what is read of the other entries waits for `answer`. */
  async function openHeld(board: Board = "own") {
    const review = compareHost(CS);
    const answers = new Map<string, () => void>();
    const gates = new Map([ids.board, ids.springHours].map((id): [string, Promise<void>] => [id, new Promise<void>((resolve) => answers.set(id, resolve))]));
    const site = (id: string, preview: string): Json => ({ id, locales: ["en"], defaultLocale: "en", urlStrategy: "localePrefixExceptDefault", origin: null, aliases: [], indexable: false, preview });
    const fake = fakeHost(async (call) => {
      const path = pathOf(call);
      if (path === "/api/authoring/v1/sites") return { status: 200, body: { items: [site("main", PREVIEW), site("events", EVENTS)] } };
      const read = /^\/api\/authoring\/v1\/entries\/([^/]+)(\/references)?$/.exec(path);
      // The rail's reads: an entry in the changeset, and where it is used.
      if (read && gates.has(read[1]!) && (read[2] || call.path.includes("changeset="))) await gates.get(read[1]!);
      if (read?.[1] === ids.board && board !== "own") {
        if (!read[2]) return { status: 404, body: { code: "not_found", title: "No entry has that id here.", status: 404, reason: "entryNotFound" } };
        if (board === "nowhere") return { status: 200, body: { items: [], next: null } };
        const sys = { title: "Garden talk in April", url: board === "events" ? "/agenda" : GARDEN };
        const summary = { id: ids.gardenTalk, type: "eventPage", locale: "en", ...sys, status: "published", site: board === "events" ? "events" : "main", locales: ["en"], parent: null, updatedAt: "2026-11-29T10:00:00Z" };
        const row = { from: { id: ids.gardenTalk, type: "eventPage", sys }, to: { id: ids.board, type: "landingPage", sys: { title: "Board members", url: null } }, locale: "en", path: "host", kind: "reference", required: false, published: true, draft: true, summary };
        return { status: 200, body: { items: [row], next: null } };
      }
      return review(call);
    });
    const router = memoryRouter(at());
    render(
      <FakeAdmin services={servicesFor(fake)} queries={testQueryClient()}>
        <RouterProvider router={router} />
      </FakeAdmin>,
    );
    const before = await frameOf("before");
    const after = await frameOf("after");
    fromSite(before, ready(GARDEN));
    fromSite(after, ready(GARDEN));
    await waitFor(() => expect(reveals(after)).toEqual([ids.gardenTalk]));
    return { router, before, after, answer: (id: string) => act(async () => answers.get(id)!()) };
  }
  const reveals = (iframe: HTMLIFrameElement) => sent(iframe, "aronia:scrollTo").filter((m) => "entry" in m).map((m) => m["entry"]);
  const frameNow = (side: "before" | "after") => within(screen.getByTestId(`compare-frame-${side}`)).queryByTestId("preview-frame");
  const pathOfFrame = async (side: "before" | "after") => new URL((await frameOf(side)).src).searchParams.get("path");
  const loading = () => within(screen.getByTestId("compare-rail")).queryByText("Finding its page…");
  const chosen = () => screen.getByTestId("compare-rail").querySelector<HTMLElement>('[data-selected="true"]')!;
  const search = (router: ReturnType<typeof memoryRouter>) => router.state.location.search as { entry?: string; path?: string };
  async function pick(title: string) {
    const button = screen.getAllByTestId("compare-entry-pick").find((b) => b.textContent!.includes(title))!;
    fireEvent.click(button);
    await waitFor(() => expect(button.getAttribute("aria-current")).toBe("true"));
  }

  it("keeps both frames while they are read, and when the entry is on the page showing", async () => {
    const { before, after, answer } = await openHeld("used");
    const src = after.src;
    await pick("Board members");
    // Only the panel says it is loading; the changes shown are the new entry's already.
    expect(loading()).toBeTruthy();
    expect(frameNow("before")).toBe(before);
    expect(frameNow("after")).toBe(after);
    expect(chosen().dataset["entry"]).toBe(ids.board);
    fireEvent.click(within(chosen()).getByRole("checkbox"));
    const boxes = within(screen.getByTestId("compare-rail")).getAllByRole("checkbox") as HTMLInputElement[];
    await waitFor(() => expect(boxes.filter((b) => b.checked)).toHaveLength(1));
    expect(Object.keys(readReviewed("ola@example.com", CS))).toEqual([ids.board]);
    // Nothing is brought into view until the page is known to be the entry's.
    expect(reveals(after)).toEqual([ids.gardenTalk]);
    await answer(ids.board);
    await waitFor(() => expect(reveals(after)).toEqual([ids.gardenTalk, ids.board]));
    expect(reveals(before)).toEqual([ids.gardenTalk, ids.board]);
    expect(loading()).toBeNull();
    expect(frameNow("before")).toBe(before);
    expect(frameNow("after")).toBe(after);
    expect(after.src).toBe(src);
    expect(after.dataset["ready"]).toBe("true");
  });

  it("goes to the entry's page once it is known, and brings the entry into view there only", async () => {
    const { after, answer } = await openHeld();
    await pick("Board members");
    expect(await pathOfFrame("after")).toBe(GARDEN);
    await answer(ids.board);
    await waitFor(async () => expect(await pathOfFrame("before")).toBe("/board-members"));
    expect(await pathOfFrame("after")).toBe("/about-us/board-members");
    expect(reveals(after)).not.toContain(ids.board);
    const now = await frameOf("after");
    fromSite(now, ready("/about-us/board-members"));
    await waitFor(() => expect(reveals(now)).toContain(ids.board));
  });

  it("ends at the last of quick picks, whatever is answered first", async () => {
    const { router, after, answer } = await openHeld();
    await pick("Spring opening hours");
    await pick("Board members");
    // The one passed by is answered: the frames stay, and why its page has no Before isn't said.
    await answer(ids.springHours);
    expect(loading()).toBeTruthy();
    expect(frameNow("after")).toBe(after);
    expect(screen.queryByTestId("compare-placeholder-before")).toBeNull();
    await answer(ids.board);
    await waitFor(async () => expect(await pathOfFrame("after")).toBe("/about-us/board-members"));
    expect(await pathOfFrame("before")).toBe("/board-members");
    expect(search(router).entry).toBe(ids.board);
    expect(chosen().dataset["entry"]).toBe(ids.board);
  });

  it("goes back to an entry picked again while the other's page still loads", async () => {
    const { answer } = await openHeld();
    await pick("Board members");
    await answer(ids.board);
    await waitFor(async () => expect(await pathOfFrame("after")).toBe("/about-us/board-members"));
    // The frames haven't said they show it yet.
    await pick("Garden talk in April");
    await waitFor(async () => expect(await pathOfFrame("after")).toBe(GARDEN));
    expect(await pathOfFrame("before")).toBe(GARDEN);
  });

  it("counts what the frames say meanwhile for the entry picked: the page showing isn't its address, one gone to is", async () => {
    const { router, after, answer } = await openHeld();
    await pick("Board members");
    // The page showing again (its overlay said so once more): not an address for Board members.
    fromSite(after, ready(GARDEN));
    expect(search(router)).toEqual({ entry: ids.board });
    // The person goes to another page in After, and Before follows at once.
    fromSite(after, ready("/contact"));
    await waitFor(() => expect(search(router)).toMatchObject({ entry: ids.board, path: "/contact" }));
    await waitFor(async () => expect(await pathOfFrame("before")).toBe("/contact"));
    expect(frameNow("after")).toBe(after);
    // And back: the address follows, and stays there once the entry's pages are known.
    fromSite(after, ready(GARDEN));
    await waitFor(() => expect(search(router).path).toBe(GARDEN));
    await answer(ids.board);
    await waitFor(() => expect(loading()).toBeNull());
    expect(search(router)).toMatchObject({ entry: ids.board, path: GARDEN });
    expect(await pathOfFrame("before")).toBe(GARDEN);
    expect(frameNow("after")).toBe(after);
  });

  it("keeps the page the person went to meanwhile when yet another entry is picked", async () => {
    const { after } = await openHeld();
    await pick("Board members");
    fromSite(after, ready("/contact"));
    await waitFor(async () => expect(await pathOfFrame("before")).toBe("/contact"));
    await pick("Spring opening hours");
    expect(loading()).toBeTruthy();
    expect(await pathOfFrame("before")).toBe("/contact");
    expect(frameNow("after")).toBe(after);
  });

  it("selects another entry clicked in a frame meanwhile, on the page showing", async () => {
    const { router, after } = await openHeld();
    await pick("Board members");
    after.focus();
    fromSite(after, { type: "aronia:focus", version: PREVIEW_PROTOCOL_VERSION, entry: ids.springHours, locale: "en", path: "title" });
    await waitFor(() => expect(search(router)).toMatchObject({ entry: ids.springHours, path: GARDEN }));
    expect(frameNow("after")).toBe(after);
  });

  it("shows the text alone for an entry without any page once that is known", async () => {
    const { after, answer } = await openHeld("nowhere");
    await pick("Board members");
    expect(frameNow("after")).toBe(after);
    await answer(ids.board);
    expect(await screen.findByTestId("compare-diff")).toBeTruthy();
    expect((await screen.findByTestId("changeset-no-preview")).textContent).toContain("page");
    // An entry without a page has no view switch: it shows its text alone.
    expect(screen.queryByTestId("compare-view-text")).toBeNull();
    expect(screen.queryByTestId("compare-view-pages")).toBeNull();
  });

  it("opens a page of another site at that site's preview address, at the page itself", async () => {
    PREVIEW_SUPPORT.set(supportKey(EVENTS, "events"), "compares");
    const { router, answer } = await openHeld("events");
    await pick("Board members");
    await answer(ids.board);
    await waitFor(async () => expect(new URL((await frameOf("after")).src).origin).toBe("https://events.example.org"));
    expect(await pathOfFrame("after")).toBe("/agenda");
    expect(await pathOfFrame("before")).toBe("/agenda");
    // Another entry clicked there stays on that site, whatever site its own page is on.
    const after = await frameOf("after");
    fromSite(after, ready("/agenda"), "https://events.example.org");
    after.focus();
    fromSite(after, { type: "aronia:focus", version: PREVIEW_PROTOCOL_VERSION, entry: ids.springHours, locale: "en", path: "title" }, "https://events.example.org");
    await waitFor(() => expect(search(router)).toMatchObject({ entry: ids.springHours, path: "/agenda", site: "events" }));
    await answer(ids.springHours);
    await waitFor(() => expect(loading()).toBeNull());
    expect(frameNow("after")).toBe(after);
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
    expect(screen.getByTestId("compare").dataset["view"]).toBe("pages");
    expect(screen.queryByTestId("compare-older")).toBeNull();
  });

  it("shows an older overlay one side at a time, each loaded alone, and says to update the site's packages", async () => {
    open(at());
    const before = await frameOf("before");
    fromSite(before, ready("/garden-talk-in-april", ["stega", "patch", "edit"]));
    expect(await screen.findByTestId("compare-older")).toBeTruthy();
    const main = screen.getByTestId("compare");
    await waitFor(() => expect(main.dataset["view"]).toBe("page"));
    // No side by side to choose; After is shown, and loaded alone.
    expect(screen.queryByTestId("compare-view-pages")).toBeNull();
    const after = await frameOf("after");
    await waitFor(() => expect(loaded("before")).toBeNull());
    fromSite(after, ready("/garden-talk-in-april", ["stega", "patch", "edit"]));
    await waitFor(() => expect(sent(after, "aronia:highlight").at(-1)).toEqual({ type: "aronia:highlight", version: PREVIEW_PROTOCOL_VERSION, entry: ids.gardenTalk }));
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
    const edited = (after: string) => ({ created: false, parts: [{ locale: "en", changes: [{ path: "heading", before: "Old", after }], conflicts: [] }], changes: [], visibility: null });
    const garden = edited("New");
    writeReviewed(USER, CS, ids.gardenTalk, entryFingerprint(garden));
    writeReviewed(USER, CS, ids.board, entryFingerprint({ created: false, parts: [], changes: [{ kind: "move", locale: null }] }));
    expect(readReviewed(USER, CS)[ids.gardenTalk]).toBe(entryFingerprint(edited("New")));
    expect(entryFingerprint(edited("Newer"))).not.toBe(entryFingerprint(garden));
    expect(entryFingerprint({ ...garden, changes: [{ kind: "move", locale: null }] })).not.toBe(entryFingerprint(garden));
    // A conflict isn't part of what gets approved.
    expect(entryFingerprint({ ...garden, parts: [{ ...garden.parts[0]!, conflicts: [{}] }] })).toBe(entryFingerprint(garden));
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
    // Garden talk was edited in the changeset meanwhile (its heading, in English).
    open(at(), { edited: true });
    const again = await screen.findByTestId("compare-rail");
    await waitFor(() => expect(within(again).getAllByTestId("compare-entry")).toHaveLength(3));
    await waitFor(() => expect(screen.getByTestId("compare-progress").textContent).toBe("Reviewed 1 of 3"));
    const ticked = within(again).getAllByRole("checkbox").map((b) => (b as HTMLInputElement).checked);
    expect(ticked).toEqual([false, false, true]);
  });
});

describe("the ways in", () => {
  it("leads an old compare link to the review, with its entry and view", async () => {
    const { router } = open(`/admin/changesets/${CS}/compare?entry=${ids.board}&view=text`);
    await waitFor(() => expect(router.state.location.pathname).toBe(`/changesets/${CS}`));
    expect(router.state.location.search).toEqual({ entry: ids.board, view: "text" });
    expect(await screen.findByTestId("compare-diff")).toBeTruthy();
    expect(screen.getByTestId("compare-rail").querySelector<HTMLElement>('[data-selected="true"]')!.dataset["entry"]).toBe(ids.board);
  });

  it("goes to the editor from an entry and back to the same change", async () => {
    const { router } = open(at("?view=pages"));
    await screen.findByTestId("review-wording");
    fireEvent.click(screen.getByTestId("compare-next-change"));
    await waitFor(() => expect(screen.getByTestId("compare-change-progress").textContent).toMatch(/^Change 2 of/));
    fireEvent.click(screen.getByTestId("review-edit"));
    await waitFor(() => expect(router.state.location.pathname).toBe(`/entries/${ids.gardenTalk}`));
    expect(router.state.location.search).toMatchObject({ changeset: CS });
    act(() => router.history.back());
    await waitFor(() => expect(router.state.location.pathname).toBe(`/changesets/${CS}`));
    expect(router.state.location.search).toMatchObject({ entry: ids.gardenTalk, view: "pages" });
    await waitFor(() => expect(screen.getByTestId("compare-change-progress").textContent).toMatch(/^Change 2 of/));
  });

  it("reads and writes its address", () => {
    expect(readCompareSearch({ entry: "e1", path: "news", device: "phone", view: "both", locale: "", resume: "n1" })).toEqual({ entry: "e1", path: "/news", device: "phone", view: "both", resume: "n1" });
    expect(readCompareSearch({ device: "tablet", view: "cards" })).toEqual({});
    expect(readCompareSearch({ view: "text-and-page" })).toEqual({});
    expect(readCompareSearch({ view: "textAndPage" })).toEqual({});
    expect(compareHref("c1", { entry: "e1", path: "/a b", device: "phone", view: "text" })).toBe("/admin/changesets/c1?entry=e1&path=%2Fa+b&device=phone&view=text");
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
    expect(tokens).toContainEqual({ site: "events", published: true, language: "en" });
    expect(tokens).toContainEqual({ site: "events", changesets: [CS], language: "en" });
    expect(tokens).not.toContainEqual({ site: "main", published: true });
  });

  it("says a page's site has no preview address here, in place of the frames", async () => {
    openSites(at("?path=/start&site=docs"));
    const notice = await screen.findByTestId("compare-no-preview");
    expect(notice.textContent).toContain("Aronia:Sites:docs:PreviewUrl");
    expect(screen.queryByTestId("compare-frame-before")).toBeNull();
  });
});
