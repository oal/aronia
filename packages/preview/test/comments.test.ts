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
  vi.unstubAllGlobals();
  Reflect.deleteProperty(document, "elementFromPoint");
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

describe("where they are drawn", () => {
  const box = (over: Partial<DOMRect>) => ({ ...new DOMRect(0, 0, 0, 0).toJSON(), ...over }) as DOMRect;
  const boxes = (at: (element: Element) => DOMRect | null) =>
    vi.spyOn(Element.prototype, "getBoundingClientRect").mockImplementation(function (this: Element) {
      return at(this) ?? new DOMRect(100, 200, 400, 60);
    });

  it("counts from the layer's own place and scale, where the site positions its body or draws itself larger", () => {
    boxes((element) => (element.id === "aronia-comments" ? box({ x: 380, left: 380, y: 40, top: 40, width: 125 }) : null));
    const { comments, shadow } = page();
    const { quote: _, ...whole } = words;
    comments({ marks: [{ ...whole, path: "image" }] });
    const drawn = shadow().querySelector<HTMLElement>(".words > div")!.style;
    expect([drawn.left, drawn.top, drawn.width, drawn.height]).toEqual(["-224px", "128px", "320px", "48px"]);
  });

  it("is the page's own text where the browser can tint it, in the tone, the ground and the state it has", () => {
    const highlights = new Map<string, { ranges: Range[] }>();
    class Highlight {
      ranges: Range[];
      constructor(...ranges: Range[]) {
        this.ranges = ranges;
      }
    }
    vi.stubGlobal("CSS", { highlights });
    vi.stubGlobal("Highlight", Highlight);
    document.adoptedStyleSheets = [];
    const { comments, shadow, last } = page();
    document.querySelector("p")!.style.color = "rgb(250, 250, 250)";
    comments();
    expect(shadow().querySelectorAll(".words > div")).toHaveLength(0);
    expect([...highlights].map(([name, { ranges }]) => [name, ranges.map(String)])).toEqual([["aronia-comment-open-dark", ["before the cruise ships"]]]);
    expect(document.adoptedStyleSheets).toHaveLength(1);
    comments({ chosen: "c1", marks: [{ ...words, tone: "fixed" }] });
    expect([...highlights.keys()]).toEqual(["aronia-comment-fixed-dark-on"]);
    expect(last("marks")).toMatchObject({ found: ["c1"], chosen: { id: "c1" } });
    unmount!();
    unmount = null;
    expect([highlights.size, document.adoptedStyleSheets.length]).toEqual([0, 0]);
  });

  it("reads how light a text is from the color it is drawn in, not from the numbers it is written with", () => {
    const pen = { fillStyle: "", fillRect: vi.fn(), getImageData: () => ({ data: pen.fillStyle.startsWith("oklch(0.9") ? [240, 240, 238, 255] : [20, 20, 30, 255] }) };
    vi.spyOn(HTMLCanvasElement.prototype, "getContext").mockReturnValue(pen as never);
    const real = window.getComputedStyle.bind(window);
    let color = "oklch(0.95 0.01 100)";
    vi.spyOn(window, "getComputedStyle").mockImplementation((element) => new Proxy(real(element), { get: (style, key) => (key === "color" ? color : Reflect.get(style, key)) }));
    const { comments, shadow } = page();
    const ground = () => shadow().querySelector(".words > div")!.className;
    comments();
    expect(ground()).toBe("dark");
    color = "oklch(0.2 0.1 280)";
    comments({ marks: [{ ...words }], chosen: "c1" });
    expect(ground()).toBe("on");
  });

  it("has no marker where the words are scrolled out of a box, or under a header that stays", () => {
    const { comments, markers, last } = page(`<header style="position:sticky"><b>Menu</b></header><div id="list" style="overflow-x:auto;overflow-y:auto">${PAGE}</div>`);
    const list = { box: new DOMRect(0, 0, 800, 600) };
    boxes((element) => (element.id === "list" ? list.box : null));
    let over: Element | null = null;
    document.elementFromPoint = () => over;
    comments();
    expect(markers()[0]!.hidden).toBe(false);
    list.box = new DOMRect(0, 0, 800, 150);
    window.dispatchEvent(new Event("scroll"));
    expect(markers()[0]!.hidden).toBe(true);
    // It is on the page all the same: the list and the count keep it.
    expect(last("marks")!["found"]).toEqual(["c1"]);
    list.box = new DOMRect(0, 0, 800, 600);
    over = document.querySelector("header b");
    window.dispatchEvent(new Event("scroll"));
    expect(markers()[0]!.hidden).toBe(true);
    // A card's link that is stretched over it isn't in the way.
    over = document.querySelector("footer");
    window.dispatchEvent(new Event("scroll"));
    expect(markers()[0]!.hidden).toBe(false);
  });

  it("brings the words into view at once for a person who wants less motion", () => {
    Range.prototype.getClientRects = () => [new DOMRect(100, 4000, 80, 20)] as unknown as DOMRectList;
    const scroll = vi.spyOn(window, "scrollTo").mockImplementation(() => undefined);
    const calm = vi.spyOn(window, "matchMedia").mockImplementation((query) => ({ matches: query.includes("reduced-motion") }) as MediaQueryList);
    const { comments } = page();
    comments({ chosen: "c1" });
    expect(scroll.mock.calls[0]![0]).toMatchObject({ behavior: "instant" });
    calm.mockReturnValue({ matches: false } as MediaQueryList);
    comments({ chosen: null });
    comments({ chosen: "c1" });
    expect(scroll.mock.calls[1]![0]).toMatchObject({ behavior: "smooth" });
  });
});

it("say which entries the page shows, so the admin knows whose comments to send", async () => {
  const { comments, last } = page(`${PAGE}<p>${stegaEncode("Kari Nes", "a1:en:name")}</p>`);
  comments({ marks: [] });
  expect(last("marks")).toMatchObject({ found: [], entries: ["e1", "a1"] });
  document.querySelector("footer")!.innerHTML = stegaEncode("Contact", "f1:en:title");
  await settle(300);
  expect([...(last("marks")!["entries"] as string[])].sort()).toEqual(["a1", "e1", "f1"]);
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

  it("in a link, a date or a component's fixed label names its field and quotes what the page shows, and is marked from that", async () => {
    const { comments, last, markers } = page(
      `<a data-aronia="e1:en:sections[a].callToAction" href="/soups">More soups</a><time data-aronia="e1:en:publishedOn">14 December 2026</time><section data-aronia="e1:en:openingHours"><h2>Opening hours</h2></section>`,
    );
    comments({ marks: [] });
    for (const [selector, path, quote] of [["a", "sections[a].callToAction", "More soups"], ["time", "publishedOn", "14 December 2026"], ["h2", "openingHours", "Opening hours"]] as const) {
      const text = document.querySelector(selector)!.firstChild!;
      press();
      selectWords(text, 0, quote.length);
      release();
      await settle();
      expect(last("selection")!["selection"]).toMatchObject({ entry: "e1", locale: "en", path, quote });
      comments({ marks: [{ ...words, path, quote }] });
      expect(last("marks")).toMatchObject({ found: ["c1"] });
      expect(markers()).toHaveLength(1);
    }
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
    const event = new KeyboardEvent("keydown", { key: "µ", code: "KeyM", ctrlKey: true, altKey: true });
    // (happy-dom takes Alt for AltGr.)
    event.getModifierState = () => false;
    document.dispatchEvent(event);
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

  it("is left alone by a set that comes while the person writes", () => {
    const { comments } = page();
    const draft = { ...words, id: "new", tone: "draft" as const, label: undefined as never };
    comments({ marks: [draft], chosen: "new" });
    selectWords(document.querySelector("p")!.lastChild!, 8, 31);
    comments({ marks: [draft, words], chosen: "new" });
    expect(window.getSelection()!.toString()).toBe("before the cruise ships");
    comments({ marks: [{ ...draft, quote: "early" }], chosen: "new" });
    expect(window.getSelection()!.rangeCount).toBe(0);
  });
});

describe("the keys", () => {
  const key = (more: KeyboardEventInit = {}, altGr = false) => {
    const event = new KeyboardEvent("keydown", { key: "m", code: "KeyM", ctrlKey: true, altKey: true, bubbles: true, cancelable: true, ...more });
    event.getModifierState = (name) => altGr && name === "AltGraph";
    document.dispatchEvent(event);
    return event.defaultPrevented;
  };

  it("leave AltGr+M to the letter it writes, and take Option on a Mac", () => {
    const { comments, last } = page();
    comments();
    expect(key({ key: "µ" }, true)).toBe(false);
    expect(last("selection")).toBeUndefined();
    expect(key({ key: "µ", ctrlKey: false, metaKey: true }, true)).toBe(true);
    expect(last("selection")).toMatchObject({ write: true });
  });

  it("do nothing outside Browse", () => {
    const { comments, last, send } = page();
    comments({ chosen: "c1" });
    send({ type: "aronia:browse", on: false });
    expect(key()).toBe(false);
    document.dispatchEvent(new KeyboardEvent("keydown", { key: "Escape" }));
    expect([last("selection"), last("chosen")]).toEqual([undefined, undefined]);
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
