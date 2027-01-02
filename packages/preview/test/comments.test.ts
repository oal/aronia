// @vitest-environment happy-dom
// Comments on the page (docs/spec/15-comments.md#in-the-admin): the admin's marks drawn beside the page and never in it, a press
// on one, and a selection said only after the person's own act. The boxes are scripted: happy-dom lays nothing out.
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { PREVIEW_FEATURES, PREVIEW_PROTOCOL_VERSION as version, mountPreviewOverlay, stegaEncode, stegaEncodeBefore, type CommentMark, type CommentsMessage, type PreviewSession } from "../src/index.js";

const ADMIN = "https://cms.example.com";
const session: PreviewSession = { kind: "preview", site: "main", changesets: [], shared: true, expiresAt: null, adminOrigin: ADMIN };
const PAGE = `<h1>${stegaEncode("A weekend in Bergen", "e1:en:title")}</h1><figure data-aronia="e1:en:image"><img alt=""></figure><p>${stegaEncodeBefore("Start at ", "e1:en:body")}<a href="/bryggen">Bryggen</a> early, before the cruise ships.</p><footer>Contact</footer>`;

let unmount: (() => void) | null = null;
beforeEach(() => {
  Range.prototype.getClientRects = function () {
    return [new DOMRect(100, 200, 80, 20)] as unknown as DOMRectList;
  };
  Element.prototype.getClientRects = function () {
    return [new DOMRect(100, 200, 400, 60)] as unknown as DOMRectList;
  };
});
afterEach(() => {
  unmount?.();
  unmount = null;
  vi.restoreAllMocks();
  document.body.innerHTML = "";
  Object.defineProperty(window, "parent", { configurable: true, get: () => window });
});

type Posted = { type: string } & Record<string, unknown>;
function page(html = PAGE) {
  const posted: Posted[] = [];
  const parent = { postMessage: (data: Posted) => posted.push(data) };
  Object.defineProperty(window, "parent", { configurable: true, get: () => parent });
  document.body.innerHTML = html;
  const rendered = document.body.innerHTML;
  unmount = mountPreviewOverlay({ session });
  const send = (data: object, origin = ADMIN) => window.dispatchEvent(new MessageEvent("message", { data: { version, ...data }, origin, source: parent as unknown as Window }));
  const comments = (over: Partial<CommentsMessage> = {}) => send({ type: "aronia:comments", marks: [words], chosen: null, select: true, messages: { comment: "Comment", list: "Comments" }, ...over });
  send({ type: "aronia:browse", on: true, offer: true });
  const last = (type: string) => posted.filter((m) => m.type === `aronia:${type}`).at(-1);
  const shadow = () => document.getElementById("aronia-comments")!.shadowRoot!;
  const markers = () => [...shadow().querySelectorAll<HTMLElement>(".marker")];
  return { posted, rendered, send, comments, last, shadow, markers };
}
const words: CommentMark = { id: "c1", entry: "e1", locale: "en", path: "body", quote: "before the cruise ships", tone: "open", label: "KN · 2", name: "Comment from Kari Nes, 2 messages" };
const click = (element: Element, init: MouseEventInit = {}) => {
  const event = new MouseEvent("click", { bubbles: true, cancelable: true, detail: 1, clientX: 120, clientY: 210, ...init });
  element.dispatchEvent(event);
  return event.defaultPrevented;
};
const settle = (ms = 30) => new Promise((resolve) => setTimeout(resolve, ms));
function selectWords(node: Node, from: number, to: number) {
  const range = document.createRange();
  range.setStart(node, from);
  range.setEnd(node, to);
  const selection = window.getSelection()!;
  selection.removeAllRanges();
  selection.addRange(range);
}
const press = (target: Element = document.body) => target.dispatchEvent(new Event("pointerdown", { bubbles: true }));
const release = (target: Element = document.body) => target.dispatchEvent(new Event("pointerup", { bubbles: true }));

describe("the marks", () => {
  it("are asked for by name, and draw nothing into the page", () => {
    expect(PREVIEW_FEATURES).toContain("comments");
    const { comments, markers, shadow, rendered, last } = page();
    expect(document.getElementById("aronia-comments")).toBeNull();
    comments();
    expect(markers().map((m) => [m.textContent, m.getAttribute("aria-label")])).toEqual([["KN · 2", "Comment from Kari Nes, 2 messages"]]);
    expect(shadow().querySelectorAll(".words > div")).toHaveLength(1);
    expect(last("marks")).toMatchObject({ found: ["c1"], chosen: null });
    const own = [...document.body.children].filter((e) => !e.hasAttribute("data-aronia-ui"));
    expect(own.map((e) => e.outerHTML).join("")).toBe(rendered);
  });

  it("stay on their field when the words are gone, on their picture, or at the entry's first place, and not on another language's", () => {
    const { comments, last, shadow } = page();
    const at = (over: Partial<CommentMark>) => {
      comments({ marks: [{ ...words, ...over }] });
      return [last("marks")!["found"], shadow().querySelector(".words > div")?.className ?? null];
    };
    expect(at({ quote: "gone" })).toEqual([["c1"], "box"]);
    expect(at({ path: "title", quote: "An old title" })).toEqual([["c1"], ""]);
    const { quote: _, ...whole } = words;
    comments({ marks: [{ ...whole, path: "image" }] });
    expect(shadow().querySelector(".words > div")!.className).toBe("box");
    comments({ marks: [{ ...whole, path: null }] });
    expect(last("marks")!["found"]).toEqual(["c1"]);
    expect(at({ locale: "nb" })).toEqual([[], null]);
    expect(at({ entry: "other" })).toEqual([[], null]);
  });

  it("say where the chosen one is, again as it moves, and bring it into view", () => {
    const { comments, last, markers } = page();
    const scroll = vi.spyOn(window, "scrollTo").mockImplementation(() => undefined);
    Range.prototype.getClientRects = () => [new DOMRect(100, 4000, 80, 20)] as unknown as DOMRectList;
    comments({ chosen: "c1" });
    expect(last("marks")).toMatchObject({ chosen: { id: "c1", rect: { x: 100, y: 4000, width: 80, height: 20 } } });
    expect(markers()[0]!.getAttribute("aria-current")).toBe("true");
    expect(scroll).toHaveBeenCalledOnce();
    Range.prototype.getClientRects = () => [new DOMRect(100, 300, 80, 20)] as unknown as DOMRectList;
    window.dispatchEvent(new Event("scroll"));
    expect(last("marks")).toMatchObject({ chosen: { rect: { y: 300 } } });
    // The same one again leaves the page where the person has it.
    comments({ chosen: "c1" });
    expect(scroll).toHaveBeenCalledOnce();
  });

  it("keep their markers' size where the admin draws the page smaller", () => {
    const { comments, markers } = page();
    const size = () => document.getElementById("aronia-comments")!.style.getPropertyValue("--k");
    comments();
    expect(size()).toBe("1");
    comments({ scale: 0.625 });
    expect(size()).toBe("1.6");
    // A very small one grows to double at most, so the markers don't cover the page.
    comments({ scale: 0.2 });
    expect(size()).toBe("2");
    expect(markers()).toHaveLength(1);
  });

  it("are found again when the page renders anew, and the focused marker keeps the focus", async () => {
    const { comments, last, markers, shadow } = page();
    comments({ marks: [words, { ...words, id: "c2", quote: "early", label: "IB" }] });
    markers()[1]!.focus();
    const focused = shadow().activeElement;
    document.querySelector("p")!.lastChild!.textContent = " late, before the ships.";
    await settle(300);
    // Its words are gone: it stays on its field.
    expect(last("marks")!["found"]).toEqual(["c1", "c2"]);
    expect(shadow().activeElement).toBe(focused);
    document.querySelector("p")!.remove();
    await settle(300);
    expect(last("marks")!["found"]).toEqual([]);
    expect(markers()).toHaveLength(0);
  });
});

describe("a press", () => {
  it("on marked words or a marker opens the thread, a link there is followed, and beside them it ends", () => {
    const { comments, last, posted, markers } = page();
    comments();
    const p = document.querySelector("p")!;
    expect(click(p)).toBe(false);
    expect(last("chosen")).toEqual({ type: "aronia:chosen", version, id: "c1" });
    markers()[0]!.click();
    expect(last("chosen")).toEqual({ type: "aronia:chosen", version, id: "c1", marker: true });
    // The press leaves the page's selection alone, and the frame takes the focus all the same: the admin hears no frame without it.
    const focus = vi.spyOn(window, "focus");
    const down = new MouseEvent("mousedown", { bubbles: true, cancelable: true, composed: true });
    markers()[0]!.dispatchEvent(down);
    expect([down.defaultPrevented, focus.mock.calls.length]).toEqual([true, 1]);
    const before = posted.length;
    expect(click(p.querySelector("a")!)).toBe(false);
    click(p, { detail: 2 });
    click(document.querySelector("footer")!, { clientX: 900 });
    expect(posted).toHaveLength(before);
    comments({ chosen: "c1" });
    click(document.querySelector("footer")!, { clientX: 900 });
    expect(last("chosen")).toEqual({ type: "aronia:chosen", version, id: null });
  });

  it("does nothing while the person edits the page", () => {
    const { comments, last, send } = page();
    comments();
    send({ type: "aronia:browse", on: false });
    click(document.querySelector("p")!);
    expect(last("chosen")).toBeUndefined();
  });
});

describe("a selection", () => {
  it("is said once the person lets go, with its field and quote, and goes with the next press and Escape", async () => {
    const { comments, last, posted } = page();
    comments({ marks: [] });
    const text = document.querySelector("p")!.lastChild!;
    press();
    selectWords(text, 8, 31);
    await settle(200);
    expect(last("selection")).toBeUndefined();
    release();
    await settle();
    expect(last("selection")).toEqual({
      type: "aronia:selection",
      version,
      selection: { entry: "e1", locale: "en", path: "body", quote: "before the cruise ships", before: "Start at Bryggen early, ", after: ".", rect: { x: 100, y: 200, width: 80, height: 20 } },
    });
    document.dispatchEvent(new KeyboardEvent("keydown", { key: "Escape" }));
    expect(last("selection")!["selection"]).toBeNull();
    const count = posted.filter((m) => m.type === "aronia:selection").length;
    press();
    expect(posted.filter((m) => m.type === "aronia:selection")).toHaveLength(count);
  });

  it("isn't said before the person did something here, or to an admin that didn't ask", async () => {
    const { comments, last } = page();
    comments();
    selectWords(document.querySelector("p")!.lastChild!, 8, 31);
    await settle(200);
    expect(last("selection")).toBeUndefined();
    comments({ select: false });
    press();
    release();
    await settle(200);
    expect(last("selection")).toBeUndefined();
  });

  it("without an address is the whole page's, and the key asks to write at once", async () => {
    const { comments, last } = page();
    comments();
    press();
    selectWords(document.querySelector("footer")!.firstChild!, 0, 7);
    release();
    await settle();
    expect(last("selection")!["selection"]).toMatchObject({ entry: null, path: null, quote: null });
    window.getSelection()!.removeAllRanges();
    document.dispatchEvent(new KeyboardEvent("keydown", { key: "µ", code: "KeyM", ctrlKey: true, altKey: true }));
    expect(last("selection")).toEqual({ type: "aronia:selection", version, selection: null, write: true });
  });

  it("gives way to what is being written about", async () => {
    const { comments } = page();
    comments();
    press();
    selectWords(document.querySelector("p")!.lastChild!, 8, 31);
    release();
    await settle();
    comments({ marks: [{ ...words, id: "new", tone: "draft", label: undefined as never }], chosen: "new" });
    expect(window.getSelection()!.rangeCount).toBe(0);
  });
});

describe("a picture", () => {
  it("offers a comment under the pointer, and leads to the one it has", () => {
    const { comments, last, shadow } = page();
    comments({ marks: [] });
    const button = shadow().querySelector<HTMLButtonElement>(".picture")!;
    const over = (element: Element) => element.dispatchEvent(new MouseEvent("mousemove", { bubbles: true }));
    over(document.querySelector("h1")!);
    expect(button.hidden).toBe(true);
    over(document.querySelector("img")!);
    expect([button.hidden, button.textContent]).toEqual([false, "Comment"]);
    button.click();
    expect(last("selection")).toMatchObject({ write: true, selection: { entry: "e1", path: "image", quote: null } });
    const { quote: _, ...whole } = words;
    comments({ marks: [{ ...whole, path: "image" }] });
    over(document.querySelector("img")!);
    button.click();
    expect(last("chosen")).toMatchObject({ id: "c1" });
  });
});

it("leaves nothing behind, and hears the admin alone", () => {
  const { comments, send } = page();
  send({ type: "aronia:comments", marks: [words], chosen: null, select: true }, "https://evil.example.org");
  expect(document.getElementById("aronia-comments")).toBeNull();
  comments();
  unmount!();
  unmount = null;
  expect(document.getElementById("aronia-comments")).toBeNull();
});
