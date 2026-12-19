// @vitest-environment happy-dom
// Comparing two frames (M24, docs/spec/07-frontend.md#comparing-two-frames-m24): the admin outlines a changeset's changed
// regions (`aronia:outline`), the page says where it is when the person scrolls it (`aronia:scroll`), and the admin moves
// the other frame there (`aronia:scrollTo`). An admin that doesn't send an outline gets exactly what it got before.
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { PREVIEW_FEATURES, fingerprint, mountPreviewOverlay, readOutline, readScrollTo, stegaEncode, type PreviewSession, type ScrollAnchor } from "../src/index.js";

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
    expect(message!.anchors![0]).toEqual({ entry: "a1", path: "body", occurrence: 2, text: "Second block about pears", offset: 0.2 });
    // The body holds the blocks: it carries no fingerprint.
    expect(message!.anchors!.find((a) => a.occurrence === 0 && a.path === "body")).toMatchObject({ text: null });
    expect(message!.ratio).toBeCloseTo(400 / 2000);
    expect(message!.anchors!.every((a) => a.offset >= 0 && a.offset <= 1)).toBe(true);
    vi.spyOn(Date, "now").mockReturnValue(Date.now() + 700);
    window.dispatchEvent(new Event("scroll"));
    flush();
    expect(of("aronia:scroll")).toHaveLength(1);
  });

  it("scrolls at once to the anchor with the same text, else the same occurrence, else the ratio, and says nothing of it", () => {
    page();
    send({ type: "aronia:outline", entries: [], style: "solid", labels: {} });
    // The other side's page has a block before it: the same text is found at another occurrence.
    send({ type: "aronia:scrollTo", anchors: [{ entry: "a1", path: "body", occurrence: 5, text: "Second block about pears", offset: 0.5 }], ratio: 0.9 });
    expect(scrollTo).toHaveBeenLastCalledWith({ top: 600 + 250 - 300, left: 0, behavior: "instant" });
    send({ type: "aronia:scrollTo", anchors: [{ entry: "au", path: "name", occurrence: 0, text: "Someone else", offset: 0 }], ratio: 0.9 });
    expect(scrollTo).toHaveBeenLastCalledWith({ top: 1200 - 300, left: 0, behavior: "instant" });
    send({ type: "aronia:scrollTo", anchors: [{ entry: "gone", path: "x", occurrence: 0, text: null, offset: 0 }], ratio: 0.5 });
    expect(scrollTo).toHaveBeenLastCalledWith({ top: 1000, left: 0, behavior: "instant" });
    // The scroll it made isn't the person's, even right after their gesture.
    window.dispatchEvent(new Event("wheel"));
    send({ type: "aronia:scrollTo", anchors: [], ratio: 0.25 });
    scrolled(500);
    window.dispatchEvent(new Event("scroll"));
    flush();
    expect(of("aronia:scroll")).toEqual([]);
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
    expect(readScrollTo({ type: "aronia:scrollTo", version: 2, anchors: [{ entry: "a", path: "p", occurrence: -1, text: null, offset: 0 }], ratio: 0 }, 2)).toBeNull();
    expect(readScrollTo({ type: "aronia:scrollTo", version: 2, anchors: [{ entry: "a", path: "p", occurrence: 0, text: "x", offset: 3 }], ratio: -1 }, 2)).toEqual({
      type: "aronia:scrollTo",
      version: 2,
      anchors: [{ entry: "a", path: "p", occurrence: 0, text: "x", offset: 1 }],
      ratio: 0,
    });
    expect(fingerprint(`  ${stegaEncode("Hello", "a:en:p")}\n  world `)).toBe("Hello world");
  });
});
