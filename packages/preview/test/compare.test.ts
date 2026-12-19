// @vitest-environment happy-dom
// Comparing two frames (M24, docs/spec/07-frontend.md#comparing-two-frames-m24): the admin outlines a changeset's changed
// regions (`aronia:outline`), the page says where it is when the person scrolls it (`aronia:scroll`), and the admin moves
// the other frame there (`aronia:scrollTo`). An admin that doesn't send an outline gets exactly what it got before.
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { PREVIEW_FEATURES, STATIC_FEATURES, anchorsAt, fingerprint, lineTarget, mountPreviewOverlay, readOutline, readScrollTo, stegaEncode, type PlacedRegion, type PreviewSession, type ScrollAnchor } from "../src/index.js";

const ADMIN = "https://cms.example.com";
const session: PreviewSession = { kind: "preview", site: "main", changesets: [], shared: false, published: true, expiresAt: null, adminOrigin: ADMIN };

type Posted = { type: string; anchors?: ScrollAnchor[]; ratio?: number };
let posted: Posted[] = [];
let parent: { postMessage: (data: unknown, origin: string) => void };
let unmount: (() => void) | null = null;
let frames: FrameRequestCallback[] = [];

beforeEach(() => {
  posted = [];
  frames = [];
  parent = { postMessage: (data, origin) => void (origin === ADMIN && posted.push(data as Posted)) };
  Object.defineProperty(window, "parent", { configurable: true, get: () => parent });
  Object.defineProperty(window, "innerHeight", { configurable: true, value: 1000 });
  vi.spyOn(window, "requestAnimationFrame").mockImplementation((callback) => {
    frames.push(callback);
    return frames.length;
  });
});
afterEach(() => {
  unmount?.();
  unmount = null;
  document.body.innerHTML = "";
  vi.restoreAllMocks();
  Object.defineProperty(window, "parent", { configurable: true, get: () => window });
  Object.defineProperty(window, "scrollY", { configurable: true, value: 0 });
});

const flush = () => {
  const now = frames;
  frames = [];
  for (const callback of now) callback(0);
};
const send = (data: object) => window.dispatchEvent(new MessageEvent("message", { data: { version: 2, ...data }, origin: ADMIN, source: parent as Window }));
const of = (type: string) => posted.filter((p) => p.type === type);
/** Places an element at a page offset `top` (the page scrolled to `window.scrollY`). */
const at = (element: Element, top: number, height = 100) =>
  vi.spyOn(element, "getBoundingClientRect").mockImplementation(() => {
    const y = top - window.scrollY;
    return { x: 0, y, left: 0, top: y, width: 600, height, right: 600, bottom: y + height, toJSON: () => ({}) };
  });
const scrollTo = vi.fn();
const scrolled = (y: number) => Object.defineProperty(window, "scrollY", { configurable: true, value: y });
const height = (h: number) => Object.defineProperty(document.documentElement, "scrollHeight", { configurable: true, value: h });

/** An article: a heading, a rich-text body (one region, its blocks marked with its path) and an author card from another entry. */
function page(extra = "") {
  document.body.innerHTML = `<h1 data-aronia="a1:en:title">Title</h1>
    <div id="body" data-aronia="a1:en:body"><p id="p1">First block about apples</p><p id="p2">Second block about pears</p></div>
    <aside id="card" data-aronia="au:en:name">Kari</aside>${extra}`;
  const by = (s: string) => document.querySelector<HTMLElement>(s)!;
  // The body's blocks as rich text marks them: each with the field's path.
  for (const id of ["#p1", "#p2"]) by(id).setAttribute("data-aronia", "a1:en:body");
  at(by("h1"), 0, 80);
  at(by("#body"), 100, 1000);
  at(by("#p1"), 100, 500);
  at(by("#p2"), 600, 500);
  at(by("#card"), 1200, 200);
  height(3000);
  window.scrollTo = scrollTo as typeof window.scrollTo;
  unmount = mountPreviewOverlay({ session });
  return by;
}

describe("a static frame (a picture of the page, M24)", () => {
  afterEach(() => {
    sessionStorage.clear();
    window.name = "";
  });

  it("draws nothing and says once that it is there, naming compare and static, to the admin the host confirmed", () => {
    sessionStorage.setItem("aronia:preview", JSON.stringify({ slot: "SlotA1234b", secure: true, locale: null, static: true }));
    document.body.innerHTML = `<h1 data-aronia="a1:en:title">Title</h1>`;
    unmount = mountPreviewOverlay({ session });
    expect(posted).toEqual([{ type: "aronia:ready", version: 2, path: "/", features: ["compare", "static"] }]);
    expect(STATIC_FEATURES).toEqual(["compare", "static"]);
    expect(document.getElementById("aronia-regions")).toBeNull();
    // Nothing else: a message from the admin gets no answer.
    send({ type: "aronia:highlight", entry: "a1" });
    expect(posted).toHaveLength(1);
    unmount();
    // Without an admin origin the host confirms, it says nothing.
    posted = [];
    unmount = mountPreviewOverlay({ session: { ...session, adminOrigin: null } });
    expect(posted).toEqual([]);
  });
});

describe("comparing two frames (M24)", () => {
  it("names compare among the features, and says nothing of scrolling to an admin that sent no outline", () => {
    expect(PREVIEW_FEATURES).toContain("compare");
    page();
    window.dispatchEvent(new Event("wheel"));
    scrolled(400);
    window.dispatchEvent(new Event("scroll"));
    flush();
    expect(of("aronia:scroll")).toEqual([]);
  });

  it("outlines the changed regions, one label per entry, drops a region inside an outlined one, and clears on an empty set", () => {
    const by = page();
    send({ type: "aronia:outline", entries: [{ entry: "a1", paths: ["body"] }, { entry: "au" }], style: "dashed", labels: { a1: "The article", au: "Kari" } });
    const boxes = [...document.querySelectorAll("#aronia-regions>.aronia-compare-outline")];
    // The body's whole region, not its blocks inside it; the author card (another entry, on this page) too.
    expect(boxes.map((b) => b.getAttribute("data-entry"))).toEqual(["a1", "au"]);
    expect(boxes.every((b) => b.getAttribute("data-style") === "dashed")).toBe(true);
    expect([...document.querySelectorAll(".aronia-compare-label")].map((l) => l.textContent)).toEqual(["The article", "Kari"]);
    // The title wasn't changed: not outlined. A render draws them again.
    expect((boxes[0] as HTMLElement).style.top).toBe("100px");
    by("h1").textContent = "Title, again";
    flush();
    expect(document.querySelectorAll(".aronia-compare-outline")).toHaveLength(2);
    send({ type: "aronia:outline", entries: [], style: "solid", labels: {} });
    expect(document.querySelectorAll(".aronia-compare-outline,.aronia-compare-label")).toHaveLength(0);
  });

  it("finds an entry where marks render it on another entry's page", () => {
    const by = page(`<p id="byline">${stegaEncode("Ola", "au:en:name")}</p>`);
    at(by("#byline"), 1500, 30);
    send({ type: "aronia:outline", entries: [{ entry: "au", paths: ["name"] }], style: "solid", labels: {} });
    // The card and the marked byline: two regions of one entry, and no label without one.
    expect(document.querySelectorAll(".aronia-compare-outline")).toHaveLength(2);
    expect(document.querySelectorAll(".aronia-compare-label")).toHaveLength(0);
  });

  it("says where the page is only within a moment of the person's own gesture, once per frame", () => {
    page();
    send({ type: "aronia:outline", entries: [], style: "solid", labels: {} });
    scrolled(400);
    window.dispatchEvent(new Event("scroll"));
    flush();
    expect(of("aronia:scroll")).toEqual([]);
    window.dispatchEvent(new Event("wheel"));
    window.dispatchEvent(new Event("scroll"));
    window.dispatchEvent(new Event("scroll"));
    flush();
    const [message] = of("aronia:scroll");
    expect(of("aronia:scroll")).toHaveLength(1);
    // The line is 300 px down the viewport: 700 on the page, inside the second block (600..1100) and the body.
    // Each with the pixels from its top to the line, and its height.
    expect(message!.anchors![0]).toEqual({ entry: "a1", path: "body", occurrence: 2, text: "Second block about pears", offset: 100, height: 500 });
    // The body holds the blocks: it carries no fingerprint.
    expect(message!.anchors!.find((a) => a.occurrence === 0 && a.path === "body")).toMatchObject({ text: null, offset: 600, height: 1000 });
    // Regions nobody changed are anchors too, above the line and below it.
    expect(message!.anchors!.find((a) => a.path === "title")).toMatchObject({ entry: "a1", text: "Title", offset: 700, height: 80 });
    expect(message!.anchors!.find((a) => a.entry === "au")).toMatchObject({ text: "Kari", offset: -500, height: 200 });
    expect(message!.ratio).toBeCloseTo(400 / 2000);
    vi.spyOn(Date, "now").mockReturnValue(Date.now() + 700);
    window.dispatchEvent(new Event("scroll"));
    flush();
    expect(of("aronia:scroll")).toHaveLength(1);
  });

  it("scrolls at once to where the anchors both pages share put the line, else the ratio, and says nothing of it", () => {
    page();
    send({ type: "aronia:outline", entries: [], style: "solid", labels: {} });
    // The other side's page has a block before it: the same text is found at another occurrence, 250 px into it.
    send({ type: "aronia:scrollTo", anchors: [{ entry: "a1", path: "body", occurrence: 5, text: "Second block about pears", offset: 250, height: 500 }], ratio: 0.9 });
    expect(scrollTo).toHaveBeenLastCalledWith({ top: 600 + 250 - 300, left: 0, behavior: "instant" });
    // A changed text that is the only one at its address is found by it.
    send({ type: "aronia:scrollTo", anchors: [{ entry: "au", path: "name", occurrence: 0, text: "Someone else", offset: 0, height: 200 }], ratio: 0.9 });
    expect(scrollTo).toHaveBeenLastCalledWith({ top: 1200 - 300, left: 0, behavior: "instant" });
    // 50 px past the bottom of the only region found: the same 50 px past it here.
    send({ type: "aronia:scrollTo", anchors: [{ entry: "a1", path: "title", occurrence: 0, text: "Title", offset: 130, height: 80 }], ratio: 0.9 });
    expect(scrollTo).toHaveBeenLastCalledWith({ top: 0 + 130 - 300 < 0 ? 0 : 130 - 300, left: 0, behavior: "instant" });
    send({ type: "aronia:scrollTo", anchors: [{ entry: "gone", path: "x", occurrence: 0, text: null, offset: 0, height: 10 }], ratio: 0.5 });
    expect(scrollTo).toHaveBeenLastCalledWith({ top: 1000, left: 0, behavior: "instant" });
    // The scroll it made isn't the person's, even right after their gesture.
    window.dispatchEvent(new Event("wheel"));
    send({ type: "aronia:scrollTo", anchors: [], ratio: 0.25 });
    scrolled(500);
    window.dispatchEvent(new Event("scroll"));
    flush();
    expect(of("aronia:scroll")).toEqual([]);
  });

  it("brings an entry's first outlined region into view, and stays put on a page without it", () => {
    page(`<p id="bio" data-aronia="au:en:bio">Writes about pears.</p>`);
    at(document.querySelector("#bio")!, 1500, 40);
    send({ type: "aronia:outline", entries: [{ entry: "au", paths: ["bio"] }], style: "solid", labels: {} });
    // The changed bio, not the name before it: its top 15 % down the viewport.
    send({ type: "aronia:scrollTo", anchors: [], ratio: 0, entry: "au" });
    expect(scrollTo).toHaveBeenLastCalledWith({ top: 1500 - 150, left: 0, behavior: "instant" });
    // An entry outlined nowhere on the page: its first region.
    send({ type: "aronia:scrollTo", anchors: [], ratio: 0, entry: "a1" });
    expect(scrollTo).toHaveBeenLastCalledWith({ top: 0, left: 0, behavior: "instant" });
    scrollTo.mockClear();
    send({ type: "aronia:scrollTo", anchors: [], ratio: 0, entry: "elsewhere" });
    expect(scrollTo).not.toHaveBeenCalled();
  });

  it("draws a region found twice once, and puts its label above its right end, inside at the page's top", () => {
    const by = page(`<p id="lead" data-aronia="a1:en:summary">${stegaEncode("A lead", "a1:en:summary")}</p>`);
    at(by("#lead"), 2000, 60);
    send({ type: "aronia:outline", entries: [{ entry: "a1", paths: ["title", "summary"] }], style: "solid", labels: { a1: "Article: The article" } });
    // The summary's attribute and the mark in its own text are one region: one box each for the title and the summary.
    expect(document.querySelectorAll(".aronia-compare-outline")).toHaveLength(2);
    const [label] = [...document.querySelectorAll<HTMLElement>(".aronia-compare-label")];
    // The title is at the page's top: no room above it.
    expect(label!.hasAttribute("data-inside")).toBe(true);
    expect(label!.style.top).toBe("4px");
    send({ type: "aronia:outline", entries: [{ entry: "au" }], style: "solid", labels: { au: "Author: Kari" } });
    const card = document.querySelector<HTMLElement>(".aronia-compare-label")!;
    expect(card.hasAttribute("data-inside")).toBe(false);
    expect(card.style.top).toBe(`${1200 - card.offsetHeight - 6}px`);
    expect(card.style.left).toBe(`${600 - card.offsetWidth}px`);
  });

  it("keeps content both pages share aligned, and holds while the other page is in a stretch only it has", () => {
    const region = (path: string, top: number, height: number, text: string | null = path): PlacedRegion => ({ entry: "a", path, occurrence: 0, text, top, height });
    // The leading page: p1, an inserted block, p2. The line (300) is 100 px into the inserted block.
    const lead = [region("p1", 0, 200), region("new", 200, 400), region("p2", 600, 200)];
    const anchors = anchorsAt(lead, 300);
    expect(anchors.map((a) => [a.path, a.offset])).toEqual([["new", 100], ["p1", 300], ["p2", -300]]);
    // This page has p1 and p2 only (at its own scroll): the line goes a quarter of the way through the gap between them.
    // This page has p1 and p2 only, 40 px apart (at its own scroll): the line goes a quarter of the way through that gap,
    // as the other's is a quarter of the way through its 400 px.
    const here = [region("p1", -500, 200), region("p2", -260, 200)];
    expect(lineTarget(anchors, here, 300)).toBeCloseTo(-300 + 0.25 * 40 - 300);
    // Inside a block both have, the same pixel is at the line.
    const inside = anchorsAt(lead, 700);
    expect(lineTarget(inside, here, 300)).toBe(-260 + 100 - 300);
    // Past the last shared block, as far past it.
    expect(lineTarget([{ entry: "a", path: "p2", occurrence: 0, text: "p2", offset: 260, height: 200 }], here, 300)).toBe(-260 + 260 - 300);
    // Nothing shared: no answer (the ratio decides).
    expect(lineTarget([{ entry: "b", path: "x", occurrence: 0, text: null, offset: 0, height: 1 }], here, 300)).toBeNull();
    // A changed block at a repeated address isn't trusted over a sure one on the same side.
    const blocks = [region("body", 0, 100, "one"), region("body", 120, 100, "two")].map((r, i) => ({ ...r, occurrence: i }));
    const changed = [{ entry: "a", path: "body", occurrence: 1, text: "two, changed", offset: 50, height: 100 }, { entry: "a", path: "body", occurrence: 0, text: "one", offset: 170, height: 100 }];
    expect(lineTarget(changed, blocks, 300)).toBe(100 + 70 - 300);
  });

  it("reads only well-formed messages of its version", () => {
    expect(readOutline({ type: "aronia:outline", version: 1, entries: [], style: "solid", labels: {} }, 2)).toBeNull();
    expect(readOutline({ type: "aronia:outline", version: 2, entries: [{ entry: "" }], style: "solid", labels: {} }, 2)).toBeNull();
    expect(readOutline({ type: "aronia:outline", version: 2, entries: [{ entry: "a", paths: [1] }], style: "solid", labels: {} }, 2)).toBeNull();
    expect(readOutline({ type: "aronia:outline", version: 2, entries: [{ entry: "a" }], style: "wavy", labels: { a: "A", b: 3 } }, 2)).toEqual({
      type: "aronia:outline",
      version: 2,
      entries: [{ entry: "a" }],
      style: "solid",
      labels: { a: "A" },
    });
    expect(readScrollTo({ type: "aronia:scrollTo", version: 2, anchors: [{ entry: "a", path: "p", occurrence: -1, text: null, offset: 0, height: 1 }], ratio: 0 }, 2)).toBeNull();
    expect(readScrollTo({ type: "aronia:scrollTo", version: 2, anchors: [{ entry: "a", path: "p", occurrence: 0, text: null, offset: 0, height: -1 }], ratio: 0 }, 2)).toBeNull();
    expect(readScrollTo({ type: "aronia:scrollTo", version: 2, anchors: [{ entry: "a", path: "p", occurrence: 0, text: "x", offset: -30, height: 12 }], ratio: -1, entry: "e" }, 2)).toEqual({
      type: "aronia:scrollTo",
      version: 2,
      anchors: [{ entry: "a", path: "p", occurrence: 0, text: "x", offset: -30, height: 12 }],
      ratio: 0,
      entry: "e",
    });
    expect(fingerprint(`  ${stegaEncode("Hello", "a:en:p")}\n  world `)).toBe("Hello world");
  });
});
