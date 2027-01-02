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

describe("changed blocks and sticky outlines (M24)", () => {
  it("counts from the layer's own place and scale, where the site positions its body or draws itself larger", () => {
    page(`<nav id="menu" data-aronia="a1:en:menu">Contents</nav>`);
    at(document.querySelector<HTMLElement>("#menu")!, 200, 50);
    vi.spyOn(document.querySelector("#aronia-regions")!, "getBoundingClientRect").mockReturnValue({ x: 380, left: 380, y: 40, top: 40, width: 125, height: 0 } as DOMRect);
    send({ type: "aronia:outline", entries: [{ entry: "a1", paths: ["menu"] }], style: "solid", labels: {} });
    const { top, height } = document.querySelector<HTMLElement>(".aronia-compare-outline")!.style;
    expect([top, height]).toEqual(["128px", "40px"]);
  });

  it("follows a sticky element when the page itself scrolls, once per frame and without searching the page again", () => {
    page(`<nav id="sticky" data-aronia="a1:en:menu">Contents</nav>`);
    const sticky = document.querySelector<HTMLElement>("#sticky")!;
    at(sticky, 1200, 40);
    vi.spyOn(sticky, "getBoundingClientRect").mockImplementation(() => {
      const y = window.scrollY > 400 ? 20 : 1200 - window.scrollY;
      return { x: 0, y, left: 0, top: y, width: 200, height: 40, right: 200, bottom: y + 40, toJSON: () => ({}) } as DOMRect;
    });
    send({ type: "aronia:outline", entries: [{ entry: "a1", paths: ["menu"] }], style: "solid", labels: {} });
    const box = document.querySelector<HTMLElement>(".aronia-compare-outline")!;
    expect(box.style.top).toBe("1200px");
    (sticky.getBoundingClientRect as ReturnType<typeof vi.fn>).mockClear();
    const queries = vi.spyOn(document, "querySelectorAll");
    scrolled(500);
    window.dispatchEvent(new Event("scroll"));
    window.dispatchEvent(new Event("scroll"));
    flush();
    // Sticky at 20 px in the viewport, 500 px down the page.
    expect(box.style.top).toBe("520px");
    expect(sticky.getBoundingClientRect).toHaveBeenCalledTimes(1);
    expect(queries.mock.calls.some(([selector]) => selector === "[data-aronia]")).toBe(false);
  });

  it("outlines the changed blocks inside a rich text field's region, the current one stronger, falling back to the field when one isn't found", () => {
    const by = page(`<div id="rich" data-aronia="a2:en:body"><p id="b1">First changed paragraph</p><p id="b2">Second changed paragraph</p><h2 id="b3">A changed heading</h2></div>`);
    at(by("#rich"), 100, 800);
    at(by("#b1"), 110, 40);
    at(by("#b2"), 160, 40);
    at(by("#b3"), 210, 40);
    send({
      type: "aronia:outline",
      entries: [
        {
          entry: "a2",
          paths: ["body"],
          blocks: [
            { path: "body", text: "First changed paragraph", occurrence: 0 },
            { path: "body", text: "Second changed paragraph", occurrence: 0 },
          ],
          current: 1,
        },
      ],
      style: "solid",
      labels: { a2: "Article" },
    });
    const boxes = [...document.querySelectorAll<HTMLElement>(".aronia-compare-outline")];
    expect(boxes).toHaveLength(2);
    expect(boxes.every((b) => b.hasAttribute("data-block"))).toBe(true);
    expect(boxes.map((b) => b.style.top)).toEqual(["110px", "160px"]);
    expect(boxes.map((b) => b.hasAttribute("data-current"))).toEqual([false, true]);
    expect(document.querySelector(".aronia-compare-label")?.textContent).toBe("Article");
    // A block that isn't found falls back to the field's region outline, marked current if it was the current block.
    send({
      type: "aronia:outline",
      entries: [{ entry: "a2", paths: ["body"], blocks: [{ path: "body", text: "Gone from this page", occurrence: 0 }], current: 0 }],
      style: "dashed",
      labels: {},
    });
    const fallback = [...document.querySelectorAll<HTMLElement>(".aronia-compare-outline")];
    expect(fallback).toHaveLength(1);
    expect(fallback[0]!.hasAttribute("data-block")).toBe(false);
    expect(fallback[0]!.hasAttribute("data-current")).toBe(true);
    expect(fallback[0]!.hasAttribute("data-fallback")).toBe(true);
    expect(fallback[0]!.style.top).toBe("100px");
    expect(fallback[0]!.getAttribute("data-style")).toBe("dashed");
    // The fallback is only outlined, never filled, even when it is the current change.
    expect(document.head.querySelector("style")?.textContent).toContain("[data-fallback][data-current]{background-color:transparent}");
    // A side with no blocks (a one-sided change's other side) outlines nothing of the field.
    send({ type: "aronia:outline", entries: [{ entry: "a2", paths: [], blocks: [] }], style: "dashed", labels: {} });
    expect(document.querySelectorAll(".aronia-compare-outline")).toHaveLength(0);
  });

  it("outlines a changed component's own field regions by its address, marked current, without outlining the whole rich text", () => {
    const by = page(`<div id="rich2" data-aronia="a2:en:body"><p id="b1">A paragraph</p></div><div id="comp" data-aronia="a2:en:body[k:q1].text"><p id="ct">Quoted text</p></div>`);
    at(by("#rich2"), 100, 500);
    at(by("#b1"), 110, 40);
    at(by("#comp"), 700, 120);
    at(by("#ct"), 710, 60);
    send({ type: "aronia:outline", entries: [{ entry: "a2", paths: ["body[k:q1]"], currentPath: "body[k:q1]" }], style: "solid", labels: {} });
    const boxes = [...document.querySelectorAll<HTMLElement>(".aronia-compare-outline")];
    expect(boxes).toHaveLength(1);
    expect(boxes[0]!.style.top).toBe("700px");
    expect(boxes[0]!.hasAttribute("data-current")).toBe(true);
    // With a changed block in the same field too, the component path and the block both outline.
    send({
      type: "aronia:outline",
      entries: [{ entry: "a2", paths: ["body[k:q1]"], blocks: [{ path: "body", text: "A paragraph", occurrence: 0 }], current: 0 }],
      style: "solid",
      labels: {},
    });
    expect([...document.querySelectorAll<HTMLElement>(".aronia-compare-outline")].map((b) => b.style.top).sort((a, b) => parseFloat(a) - parseFloat(b))).toEqual(["110px", "700px"]);
  });

  it("finds a changed table row by its text and scrolls to a named block (falling back to its field)", () => {
    const by = page(`<div id="rich" data-aronia="a2:en:body"><table id="t"><tr id="h"><th>Heading</th></tr><tr id="r1"><td>One</td><td>Two</td></tr><tr id="r2"><td>Three</td><td>Four</td></tr></table></div>`);
    at(by("#rich"), 100, 600);
    at(by("#t"), 100, 200);
    at(by("#h"), 100, 40);
    at(by("#r1"), 140, 40);
    at(by("#r2"), 180, 40);
    send({
      type: "aronia:outline",
      entries: [{ entry: "a2", paths: ["body"], blocks: [{ path: "body", text: "OneTwo", occurrence: 0 }], current: 0 }],
      style: "solid",
      labels: {},
    });
    const box = document.querySelector<HTMLElement>(".aronia-compare-outline")!;
    expect(box.hasAttribute("data-block")).toBe(true);
    expect(box.style.top).toBe("140px");
    // Scroll to the second row by its text.
    send({ type: "aronia:scrollTo", anchors: [], ratio: 0, entry: "a2", block: { path: "body", text: "ThreeFour", occurrence: 0 } });
    expect(scrollTo).toHaveBeenLastCalledWith({ top: 180 - 150, left: 0, behavior: "instant" });
    // A block that isn't on this side falls back to the field's region.
    send({ type: "aronia:scrollTo", anchors: [], ratio: 0, entry: "a2", block: { path: "body", text: "Not here", occurrence: 0 } });
    expect(scrollTo).toHaveBeenLastCalledWith({ top: 100 - 150 < 0 ? 0 : 100 - 150, left: 0, behavior: "instant" });
    // Scrolling to a field by its path.
    send({ type: "aronia:scrollTo", anchors: [], ratio: 0, entry: "a2", path: "body" });
    expect(scrollTo).toHaveBeenLastCalledWith({ top: 100 - 150 < 0 ? 0 : 100 - 150, left: 0, behavior: "instant" });
  });

  it("keeps a region in a sticky element from anchoring what two pages share", () => {
    page(`<nav id="sticky" data-aronia="s1:en:menu" style="position:sticky;top:0">Contents</nav>`);
    const sticky = document.querySelector<HTMLElement>("#sticky")!;
    at(sticky, 200, 40);
    send({ type: "aronia:outline", entries: [{ entry: "s1", paths: ["menu"] }], style: "solid", labels: {} });
    scrolled(100);
    window.dispatchEvent(new Event("wheel"));
    window.dispatchEvent(new Event("scroll"));
    flush();
    const anchors = of("aronia:scroll")[0]!.anchors ?? [];
    expect(anchors.some((a) => a.entry === "s1")).toBe(false);
    expect(anchors.some((a) => a.entry === "a1")).toBe(true);
  });

  it("reads blocks strictly, caps their number, and ignores them from an older admin", () => {
    const blocks = Array.from({ length: 100 }, (_, i) => ({ path: "body", text: `text ${i}`, occurrence: i }));
    const outline = readOutline({ type: "aronia:outline", version: 2, entries: [{ entry: "a1", blocks, current: 3 }], style: "solid", labels: {} }, 2)!;
    expect(outline.entries[0]!.blocks).toHaveLength(64);
    expect(outline.entries[0]!.current).toBe(3);
    expect(readOutline({ type: "aronia:outline", version: 2, entries: [{ entry: "a1", blocks: [{ path: "body", text: "x", occurrence: -1 }] }], style: "solid", labels: {} }, 2)).toBeNull();
    expect(readOutline({ type: "aronia:outline", version: 2, entries: [{ entry: "a1", blocks: [{ path: "", text: "x", occurrence: 0 }] }], style: "solid", labels: {} }, 2)).toBeNull();
    expect(readOutline({ type: "aronia:outline", version: 2, entries: [{ entry: "a1", blocks: [], current: 0 }], style: "solid", labels: {} }, 2)).toEqual({
      type: "aronia:outline",
      version: 2,
      entries: [{ entry: "a1", blocks: [] }],
      style: "solid",
      labels: {},
    });
    expect(readOutline({ type: "aronia:outline", version: 2, entries: [{ entry: "a1", paths: ["body[k:q]"], currentPath: "body[k:q]" }], style: "solid", labels: {} }, 2)?.entries[0]).toEqual({
      entry: "a1",
      paths: ["body[k:q]"],
      currentPath: "body[k:q]",
    });
    expect(readOutline({ type: "aronia:outline", version: 2, entries: [{ entry: "a1", currentPath: "" }], style: "solid", labels: {} }, 2)).toBeNull();
    expect(readScrollTo({ type: "aronia:scrollTo", version: 2, anchors: [], ratio: 0, entry: "a1", path: "body", block: { path: "body", text: "x", occurrence: 0 } }, 2)).toEqual({
      type: "aronia:scrollTo",
      version: 2,
      anchors: [],
      ratio: 0,
      entry: "a1",
      path: "body",
      block: { path: "body", text: "x", occurrence: 0 },
    });
    expect(readScrollTo({ type: "aronia:scrollTo", version: 2, anchors: [], ratio: 0, block: { path: "body", text: "", occurrence: 0 } }, 2)).toBeNull();
    expect(readScrollTo({ type: "aronia:scrollTo", version: 2, anchors: [], ratio: 0, path: "" }, 2)).toBeNull();
    // An older admin's message (no blocks, no current) still reads and outlines as before.
    expect(readOutline({ type: "aronia:outline", version: 2, entries: [{ entry: "a1", paths: ["body"] }], style: "solid", labels: {} }, 2)?.entries[0]).toEqual({ entry: "a1", paths: ["body"] });
  });
});
