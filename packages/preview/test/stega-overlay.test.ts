// @vitest-environment happy-dom
// Regions found from stega marks (docs/spec/07-frontend.md#stega): the overlay reads marks in text nodes and in `alt`,
// `title` and `aria-label`, keeps its regions beside the DOM (never writing to the page's elements), gives an element
// with several marks a region per mark (by the text's own box), lets a `data-aronia` attribute win, follows the page as
// it renders anew, outlines and highlights in a layer of its own, and copies text without marks.
import { afterEach, describe, expect, it, vi } from "vitest";
import { mountPreviewOverlay, stegaEncode, stegaEncodeBefore, type PreviewSession } from "../src/index.js";
import { MarkIndex, regionElement } from "../src/marks.js";

const ADMIN = "https://cms.example.com";
const session = (adminOrigin: string | null): PreviewSession => ({ kind: "preview", site: "main", changesets: [], shared: true, expiresAt: null, adminOrigin });
const m = (text: string, address: string) => stegaEncode(text, address);

function frame() {
  const posted: { data: unknown; origin: string }[] = [];
  const parent = { postMessage: (data: unknown, origin: string) => posted.push({ data, origin }) };
  Object.defineProperty(window, "parent", { configurable: true, get: () => parent });
  return { parent, posted };
}

let unmount: (() => void) | null = null;
afterEach(() => {
  unmount?.();
  unmount = null;
  document.body.innerHTML = "";
  vi.restoreAllMocks();
  Object.defineProperty(window, "parent", { configurable: true, get: () => window });
});

/** A page whose author card and byline come from text the front end didn't mark with `editable()`. */
function page() {
  document.body.innerHTML = "";
  const h2 = document.createElement("h2");
  h2.append("About ", m("Kari Nordmann", "a1:en:name"));
  const byline = document.createElement("p");
  byline.className = "byline";
  byline.append(`By ${m("Kari", "a1:en:name")} on ${m("3 May", "e1:en:date")}`);
  const body = document.createElement("div");
  body.setAttribute("data-aronia", "e1:en:body");
  const para = document.createElement("p");
  para.append(m("Hello.", "e1:en:summary"));
  body.append(para);
  const img = document.createElement("img");
  img.setAttribute("alt", m("A field of berries", "e1:en:caption"));
  const junk = document.createElement("p");
  junk.className = "junk";
  junk.append(`Plain⁤​‌⁤`);
  document.body.append(h2, byline, body, img, junk);
}

const at = (element: Element, x = 0, y = 0) => element.dispatchEvent(new MouseEvent("click", { bubbles: true, cancelable: true, clientX: x, clientY: y }));
const send = (data: unknown, origin: string, source: unknown) => window.dispatchEvent(new MessageEvent("message", { data, origin, source: source as Window }));
const focusOf = (posted: { data: unknown }[]) => posted.filter((p) => (p.data as { type: string }).type === "aronia:focus").map((p) => p.data);

describe("regions found from stega marks", () => {
  it("focuses a marked text's field from its parent element, and never writes to the page's elements", () => {
    const { posted } = frame();
    page();
    const before = [...document.body.children].map((e) => e.outerHTML);
    unmount = mountPreviewOverlay({ session: session(ADMIN) });
    const h2 = document.querySelector("h2")!;
    expect(at(h2)).toBe(false);
    expect(focusOf(posted)).toEqual([{ type: "aronia:focus", version: 2, entry: "a1", locale: "en", path: "name" }]);
    // The page's own elements are as the framework rendered them: the overlay's nodes are appended beside them.
    expect([...document.body.children].filter((e) => !e.hasAttribute("data-aronia-ui")).map((e) => e.outerHTML)).toEqual(before);
  });

  it("gives an element with several marks a region per mark, chosen by the text's own box", () => {
    const { posted } = frame();
    page();
    // The byline's first marked piece is on the left (0–100), the second on the right (100–200).
    vi.spyOn(Range.prototype, "getClientRects").mockImplementation(function (this: Range) {
      const left = this.startOffset === 0 ? 0 : 100;
      return [new DOMRect(left, 0, 100, 20)] as unknown as DOMRectList;
    });
    unmount = mountPreviewOverlay({ session: session(ADMIN) });
    const byline = document.querySelector(".byline")!;
    at(byline, 150, 10);
    at(byline, 20, 10);
    expect(focusOf(posted)).toEqual([
      { type: "aronia:focus", version: 2, entry: "e1", locale: "en", path: "date" },
      { type: "aronia:focus", version: 2, entry: "a1", locale: "en", path: "name" },
    ]);
  });

  it("lets a data-aronia attribute win for its element and what it holds, reads attributes and ignores junk", () => {
    const { posted } = frame();
    page();
    unmount = mountPreviewOverlay({ session: session(ADMIN) });
    at(document.querySelector("[data-aronia] p")!);
    at(document.querySelector("img")!);
    expect(at(document.querySelector(".junk")!)).toBe(true);
    expect(focusOf(posted)).toEqual([
      { type: "aronia:focus", version: 2, entry: "e1", locale: "en", path: "body" },
      { type: "aronia:focus", version: 2, entry: "e1", locale: "en", path: "caption" },
    ]);
  });

  it("reads what the page renders anew", async () => {
    const { posted } = frame();
    page();
    unmount = mountPreviewOverlay({ session: session(ADMIN) });
    const added = document.createElement("li");
    added.append(m("Home", "s1:en:menu[k:home].label"));
    document.body.append(added);
    const junk = document.querySelector(".junk")!.firstChild as Text;
    junk.data = m("Now marked", "e1:en:note");
    await Promise.resolve();
    at(added);
    at(document.querySelector(".junk")!);
    expect(focusOf(posted)).toEqual([
      { type: "aronia:focus", version: 2, entry: "s1", locale: "en", path: "menu[k:home].label" },
      { type: "aronia:focus", version: 2, entry: "e1", locale: "en", path: "note" },
    ]);
  });

  it("outlines the region under the pointer in its own layer, in the admin's pane", () => {
    frame();
    page();
    unmount = mountPreviewOverlay({ session: session(ADMIN) });
    const hover = document.querySelector("#aronia-regions .aronia-mark-hover")!;
    document.querySelector("h2")!.dispatchEvent(new MouseEvent("mousemove", { bubbles: true }));
    expect(hover.hasAttribute("data-on")).toBe(true);
    expect(document.documentElement.hasAttribute("data-aronia-mark-hover")).toBe(true);
    document.querySelector("[data-aronia] p")!.dispatchEvent(new MouseEvent("mousemove", { bubbles: true }));
    expect(hover.hasAttribute("data-on")).toBe(false);
  });

  it("standing alone, outlines only while Alt is held and Alt-click copies the command", async () => {
    page();
    const writeText = vi.fn(async () => {});
    Object.defineProperty(navigator, "clipboard", { configurable: true, value: { writeText } });
    unmount = mountPreviewOverlay({ session: session(null) });
    const hover = document.querySelector("#aronia-regions .aronia-mark-hover")!;
    const h2 = document.querySelector("h2")!;
    h2.dispatchEvent(new MouseEvent("mousemove", { bubbles: true }));
    expect(hover.hasAttribute("data-on")).toBe(false);
    document.dispatchEvent(new KeyboardEvent("keydown", { key: "Alt", altKey: true, bubbles: true }));
    expect(hover.hasAttribute("data-on")).toBe(true);
    h2.dispatchEvent(new MouseEvent("click", { bubbles: true, cancelable: true, altKey: true }));
    // The page's own ids (a1) are no entry's: nothing to paste into a terminal.
    expect(writeText).not.toHaveBeenCalled();
    const id = "0b9f6a52-3c1e-4d7a-9f00-1c2d3e4f5a6b";
    const click = async (address: string) => {
      h2.textContent = m("Kari", address);
      await Promise.resolve();
      h2.dispatchEvent(new MouseEvent("click", { bubbles: true, cancelable: true, altKey: true }));
    };
    await click(`${id}:pt-BR:sections[k:7Hq2].items[k:q_1].headline`);
    expect(writeText).toHaveBeenCalledExactlyOnceWith(`aronia get ${id} --locale pt-BR --path sections[k:7Hq2].items[k:q_1].headline`);
    for (const address of [`${id}:en:name other`, `${id}:en:name\n`, `${id}:en other:name`, `${id} other:en:name`, `${id}:en:$name`, `${id}:en:--path`]) await click(address);
    expect(writeText).toHaveBeenCalledTimes(1);
  });

  it("highlights a field's regions found from marks on aronia:highlight", () => {
    const { parent } = frame();
    page();
    unmount = mountPreviewOverlay({ session: session(ADMIN) });
    const boxes = () => document.querySelectorAll("#aronia-regions .aronia-mark-highlight").length;
    send({ type: "aronia:highlight", version: 2, entry: "a1", path: "name" }, ADMIN, parent);
    expect(boxes()).toBe(2);
    // A region inside a data-aronia element isn't one of its own: the attribute wins.
    send({ type: "aronia:highlight", version: 2, entry: "e1", path: "summary" }, ADMIN, parent);
    expect(boxes()).toBe(0);
    expect(document.querySelectorAll(".aronia-highlight").length).toBe(0);
    // The whole entry: its attributed region, and the byline's date and the image's caption found from their marks.
    send({ type: "aronia:highlight", version: 2, entry: "e1" }, ADMIN, parent);
    expect([...document.querySelectorAll(".aronia-highlight")].map((e) => e.getAttribute("data-aronia"))).toEqual(["e1:en:body"]);
    expect(boxes()).toBe(2);
    send({ type: "aronia:highlight", version: 2, entry: null }, ADMIN, parent);
    expect(boxes()).toBe(0);
  });

  it("copies text out of the frame without its marks", () => {
    frame();
    page();
    unmount = mountPreviewOverlay({ session: session(ADMIN) });
    const range = document.createRange();
    range.selectNodeContents(document.querySelector(".byline")!);
    const selection = window.getSelection()!;
    selection.removeAllRanges();
    selection.addRange(range);
    const setData = vi.fn();
    const event = new Event("copy", { bubbles: true, cancelable: true });
    Object.defineProperty(event, "clipboardData", { value: { setData } });
    document.dispatchEvent(event);
    expect(event.defaultPrevented).toBe(true);
    expect(setData).toHaveBeenCalledWith("text/plain", "By Kari on 3 May");
  });
});

describe("the M17-A findings", () => {
  const select = (node: Node, start: number, end: number) => {
    const range = document.createRange();
    range.setStart(node, start);
    range.setEnd(node, end);
    const selection = window.getSelection()!;
    selection.removeAllRanges();
    selection.addRange(range);
  };

  it("drags text out without its marks, and copies a selection that starts inside a mark without its tail", () => {
    frame();
    page();
    unmount = mountPreviewOverlay({ session: session(ADMIN) });
    const byline = document.querySelector(".byline")!.firstChild as Text;
    // From inside the first mark ("By Kari⁤…|…⁤ on 3 May⁤…⁤") to the end.
    const inside = byline.data.indexOf("⁤") + 9;
    select(byline, inside, byline.data.length);
    const copied = vi.fn();
    const copy = new Event("copy", { bubbles: true, cancelable: true });
    Object.defineProperty(copy, "clipboardData", { value: { setData: copied } });
    document.dispatchEvent(copy);
    expect(copied).toHaveBeenCalledWith("text/plain", " on 3 May");
    expect(copied.mock.calls.find((c) => c[0] === "text/html")?.[1]).toBe(" on 3 May");

    select(byline, 0, byline.data.length);
    const dragged = vi.fn();
    const drag = new Event("dragstart", { bubbles: true, cancelable: true });
    Object.defineProperty(drag, "dataTransfer", { value: { setData: dragged } });
    document.dispatchEvent(drag);
    expect(drag.defaultPrevented).toBe(false);
    expect(dragged).toHaveBeenCalledWith("text/plain", "By Kari on 3 May");
  });

  it("makes the block the region of rich text's first text in a formatting element", () => {
    const { posted } = frame();
    document.body.innerHTML = "";
    const p = document.createElement("p");
    const strong = document.createElement("strong");
    strong.append(stegaEncodeBefore("Bold start", "e1:en:body"));
    p.append(strong, " and the rest of the paragraph.");
    const nav = document.createElement("nav");
    const first = document.createElement("a");
    first.append(m("Home", "s1:en:menu[k:home].label"));
    const second = document.createElement("a");
    second.append(m("About", "s1:en:menu[k:about].label"));
    nav.append(first, second);
    document.body.append(p, nav);
    unmount = mountPreviewOverlay({ session: session(ADMIN) });
    // A click on the paragraph's plain text finds the region (the paragraph), not only on the bold words.
    p.lastChild!.parentElement!.dispatchEvent(new MouseEvent("click", { bubbles: true, cancelable: true }));
    // A link among others stays its own region.
    nav.dispatchEvent(new MouseEvent("click", { bubbles: true, cancelable: true }));
    second.dispatchEvent(new MouseEvent("click", { bubbles: true, cancelable: true }));
    expect(focusOf(posted)).toEqual([
      { type: "aronia:focus", version: 2, entry: "e1", locale: "en", path: "body" },
      { type: "aronia:focus", version: 2, entry: "s1", locale: "en", path: "menu[k:about].label" },
    ]);
  });

  it("gives a block's mark (before its text) the block's text as its box, and a mark's own text inside it the clicks on it (M17-C2 finding)", () => {
    const { posted } = frame();
    document.body.innerHTML = "";
    const p = document.createElement("p");
    const opening = document.createTextNode(stegaEncodeBefore("A long paragraph of rich text ", "e1:en:body"));
    // An inline component's value in the same block, its mark appended.
    const inline = document.createTextNode(`with ${m("Kari", "e1:en:body[k:c1].name")}`);
    p.append(opening, inline, " and more words after it, to the block's end.");
    document.body.append(p);
    // The paragraph is 600 × 40; the opening mark is a zero-width box at its start, the inline value at 300–350.
    vi.spyOn(p, "getBoundingClientRect").mockReturnValue(new DOMRect(0, 0, 600, 40));
    vi.spyOn(Range.prototype, "getClientRects").mockImplementation(function (this: Range) {
      return [this.startContainer === opening ? new DOMRect(0, 0, 0, 20) : new DOMRect(300, 0, 50, 20)] as unknown as DOMRectList;
    });
    unmount = mountPreviewOverlay({ session: session(ADMIN) });
    // Across the paragraph, away from the inline value: the block.
    at(p, 520, 30);
    at(p, 40, 10);
    // On the inline value: its own field.
    at(p, 320, 10);
    expect(focusOf(posted)).toEqual([
      { type: "aronia:focus", version: 2, entry: "e1", locale: "en", path: "body" },
      { type: "aronia:focus", version: 2, entry: "e1", locale: "en", path: "body" },
      { type: "aronia:focus", version: 2, entry: "e1", locale: "en", path: "body[k:c1].name" },
    ]);
  });

  it("never climbs from a plain value's mark: a name in a link stays the link, not the sentence's paragraph", () => {
    document.body.innerHTML = "";
    const p = document.createElement("p");
    const a = document.createElement("a");
    a.append(m("Kari", "a1:en:name"));
    p.append(a, " wrote this");
    const q = document.createElement("p");
    const em = document.createElement("em");
    em.append(stegaEncodeBefore("Rich", "e1:en:body"));
    q.append(em, " text");
    document.body.append(p, q);
    expect(regionElement(a.firstChild as Text)).toBe(a);
    expect(regionElement(em.firstChild as Text)).toBe(q);
    const { posted } = frame();
    unmount = mountPreviewOverlay({ session: session(ADMIN) });
    // The sentence's own words aren't the author's region.
    p.dispatchEvent(new MouseEvent("click", { bubbles: true, cancelable: true }));
    a.dispatchEvent(new MouseEvent("click", { bubbles: true, cancelable: true }));
    expect(focusOf(posted)).toEqual([{ type: "aronia:focus", version: 2, entry: "a1", locale: "en", path: "name" }]);
  });

  it("watches the page only in the admin's pane or once it had marks", async () => {
    document.body.innerHTML = "<p>Nothing marked</p>";
    const observe = vi.spyOn(MutationObserver.prototype, "observe");
    unmount = mountPreviewOverlay({ session: session(null) });
    expect(observe).not.toHaveBeenCalled();
    unmount();
    page();
    unmount = mountPreviewOverlay({ session: session(null) });
    expect(observe).toHaveBeenCalledTimes(1);
  });

  it("lets go of elements that left the page", async () => {
    page();
    const index = new MarkIndex(document, () => false);
    index.scan(document.body);
    expect(index.found).toBe(true);
    const removed = [...document.body.children];
    document.body.innerHTML = "";
    index.update([{ type: "childList", target: document.body, addedNodes: [] as unknown as NodeList, removedNodes: removed as unknown as NodeList } as unknown as MutationRecord]);
    expect(index.found).toBe(false);
    expect(index.all()).toEqual([]);
  });
});
