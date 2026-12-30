// @vitest-environment happy-dom
// Fields opened over the page (M23, docs/spec/07-frontend.md#fields-opened-over-the-page): where `aronia:fields` says the
// admin opens them, a double-click, Enter or Alt-click on a region that isn't edited in place asks for its field with the
// region's place; `aronia:opened` makes the overlay say where that region is as it moves, and when the person clicks or
// presses Escape outside it; on a phone a tap selects a field inside a link and the next one follows it. An admin that
// doesn't say so gets exactly what it got before.
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { readFields } from "../src/protocol.js";
import { PREVIEW_FEATURES, mountPreviewOverlay, readOpened, stegaEncode, type OpenMode, type PreviewSession } from "../src/index.js";

const ADMIN = "https://cms.example.com";
const session: PreviewSession = { kind: "preview", site: "main", changesets: [], shared: true, expiresAt: null, adminOrigin: ADMIN };

type Posted = { type: string; path?: string; rect?: unknown; open?: boolean; ended?: string };
let posted: Posted[] = [];
let parent: { postMessage: (data: unknown, origin: string) => void };
let unmount: (() => void) | null = null;

beforeEach(() => {
  posted = [];
  parent = { postMessage: (data, origin) => void (origin === ADMIN && posted.push(data as Posted)) };
  Object.defineProperty(window, "parent", { configurable: true, get: () => parent });
});
afterEach(() => {
  unmount?.();
  unmount = null;
  document.body.innerHTML = "";
  vi.restoreAllMocks();
  Object.defineProperty(window, "parent", { configurable: true, get: () => window });
});

const send = (data: object) => window.dispatchEvent(new MessageEvent("message", { data: { version: 2, ...data }, origin: ADMIN, source: parent as Window }));
const fields = (open?: OpenMode, editable: object[] = []) => send({ type: "aronia:fields", entry: "e1", locale: "en", editable, messages: { followHint: "Trykk igjen" }, ...(open ? { open } : {}) });
const of = (type: string) => posted.filter((p) => p.type === type);
const click = (element: Element, init: MouseEventInit = {}) => {
  const event = new MouseEvent("click", { bubbles: true, cancelable: true, detail: 1, ...init });
  element.dispatchEvent(event);
  return event;
};
const doubleClick = (element: Element) => {
  click(element);
  click(element, { detail: 2 });
  const event = new MouseEvent("dblclick", { bubbles: true, cancelable: true, detail: 2 });
  element.dispatchEvent(event);
  return event;
};
const key = (element: Element, init: KeyboardEventInit) => element.dispatchEvent(new KeyboardEvent("keydown", { bubbles: true, cancelable: true, ...init }));
const at = (element: Element, x: number, y: number, width = 100, height = 50) =>
  vi.spyOn(element, "getBoundingClientRect").mockImplementation(() => ({ x, y, left: x, top: y, width, height, right: x + width, bottom: y + height, toJSON: () => ({}) }));

function page() {
  document.body.innerHTML = `<h1 data-aronia="e1:en:heading">Hello</h1><figure data-aronia="e1:en:image" tabindex="0"><img alt=""></figure><p id="plain">Nothing</p>
    <a id="own" href="/en/other" data-aronia="e1:en:cta">Read on</a><a id="menu" href="/en/news" data-aronia="e9:en:title">News</a><a id="none" href="/en/x">X</a>`;
  const by = (s: string) => document.querySelector<HTMLElement>(s)!;
  unmount = mountPreviewOverlay({ session });
  return { heading: by("h1"), figure: by("figure"), plain: by("#plain"), own: by("#own"), menu: by("#menu"), none: by("#none") };
}

const heading = { path: "heading", label: "Heading", multiLine: false };

describe("fields opened over the page (M23)", () => {
  it("names open among the features, and changes nothing for an admin that doesn't open fields", () => {
    expect(PREVIEW_FEATURES).toContain("open");
    const { figure, own } = page();
    fields();
    expect(doubleClick(figure).defaultPrevented).toBe(false);
    click(own, { altKey: true });
    expect(of("aronia:focus")).toEqual([
      { type: "aronia:focus", version: 2, entry: "e1", locale: "en", path: "image" },
      { type: "aronia:focus", version: 2, entry: "e1", locale: "en", path: "cta" },
    ]);
    click(own);
    expect(of("aronia:region")).toEqual([]);
  });

  it("asks for the field on a double-click, Enter and Alt-click, with where the region is", () => {
    const { figure, own, heading: h1 } = page();
    at(figure, 10, 20);
    fields("double", [heading]);
    doubleClick(figure);
    const rect = { x: 10, y: 20, width: 100, height: 50 };
    expect(of("aronia:focus")).toEqual([
      { type: "aronia:focus", version: 2, entry: "e1", locale: "en", path: "image", rect },
      { type: "aronia:focus", version: 2, entry: "e1", locale: "en", path: "image", rect, open: true },
    ]);
    figure.focus();
    key(figure, { key: "Enter" });
    expect(of("aronia:focus").at(-1)).toMatchObject({ path: "image", open: true });
    click(own, { altKey: true });
    expect(of("aronia:focus").at(-1)).toMatchObject({ path: "cta", open: true });
    // Plain text is edited in place, as before.
    doubleClick(h1);
    expect(of("aronia:edit")).toMatchObject([{ path: "heading", phase: "start" }]);
    expect(of("aronia:focus").at(-1)).not.toHaveProperty("open");
  });

  it("asks for nothing at the end of a drag over the region, and for the field on a press that hardly moves", () => {
    const { figure } = page();
    fields("double");
    const down = (x: number) => figure.dispatchEvent(new MouseEvent("mousedown", { bubbles: true, clientX: x, clientY: 30 }));
    down(20);
    expect(click(figure, { clientX: 90, clientY: 30 }).defaultPrevented).toBe(true);
    expect(of("aronia:focus")).toEqual([]);
    down(20);
    click(figure, { clientX: 23, clientY: 30 });
    // Chosen without a pointer (a screen reader): no press before it.
    click(figure, { clientX: 90, clientY: 30 });
    expect(of("aronia:focus")).toHaveLength(2);
  });

  it("says where the open field's region is as it moves, and nothing while it stays", () => {
    const { figure } = page();
    const box = at(figure, 10, 20);
    fields("double");
    send({ type: "aronia:opened", ref: { entry: "e1", locale: "en", path: "image" } });
    expect(of("aronia:region")).toEqual([{ type: "aronia:region", version: 2, entry: "e1", locale: "en", path: "image", rect: { x: 10, y: 20, width: 100, height: 50 } }]);
    window.dispatchEvent(new Event("scroll"));
    expect(of("aronia:region")).toHaveLength(1);
    box.mockRestore();
    at(figure, 10, -30);
    window.dispatchEvent(new Event("scroll"));
    expect(of("aronia:region").at(-1)).toMatchObject({ rect: { y: -30 } });
    send({ type: "aronia:opened", ref: null });
    box.mockRestore();
    at(figure, 10, 60);
    window.dispatchEvent(new Event("scroll"));
    expect(of("aronia:region")).toHaveLength(2);
  });

  it("leaves the page where it is as the open field is outlined, unless its region doesn't show", () => {
    const { figure } = page();
    const scrolled = vi.fn();
    figure.scrollIntoView = scrolled;
    const place = at(figure, 10, 20);
    fields("double");
    send({ type: "aronia:opened", ref: { entry: "e1", locale: "en", path: "image" } });
    send({ type: "aronia:highlight", entry: "e1", path: "image" });
    expect(figure.classList.contains("aronia-highlight")).toBe(true);
    expect(scrolled).not.toHaveBeenCalled();
    place.mockRestore();
    at(figure, 10, 5000);
    send({ type: "aronia:highlight", entry: "e1", path: "image" });
    expect(scrolled).toHaveBeenCalledTimes(1);
    // The editor's pane, with nothing open: as ever.
    send({ type: "aronia:opened", ref: null });
    send({ type: "aronia:highlight", entry: "e1", path: "image" });
    expect(scrolled).toHaveBeenCalledTimes(2);
  });

  it("keeps the region in view when the drawer took its height before the overlay heard what opened", () => {
    const { figure } = page();
    const scrolled = vi.fn();
    figure.scrollIntoView = scrolled;
    at(figure, 10, 20);
    fields("double");
    const height = vi.spyOn(window, "innerHeight", "get").mockReturnValue(844);
    doubleClick(figure);
    height.mockReturnValue(459);
    window.dispatchEvent(new Event("resize"));
    expect(scrolled).not.toHaveBeenCalled();
    send({ type: "aronia:opened", ref: { entry: "e1", locale: "en", path: "image" } });
    expect(scrolled).toHaveBeenCalledTimes(1);
    // Said again (after a load, say) at the same height: the page stays.
    send({ type: "aronia:opened", ref: { entry: "e1", locale: "en", path: "image" } });
    expect(scrolled).toHaveBeenCalledTimes(1);
  });

  it("follows the region the person clicked, of two with one address, and the nearest to it once the page rendered it anew", () => {
    document.body.innerHTML = `<p id="a" data-aronia="e1:en:image">One</p><div><p id="b" data-aronia="e1:en:image">Two</p></div>`;
    const b = document.querySelector("#b")!;
    at(document.querySelector("#a")!, 0, 0);
    at(b, 0, 500);
    unmount = mountPreviewOverlay({ session });
    fields("double");
    click(b);
    send({ type: "aronia:opened", ref: { entry: "e1", locale: "en", path: "image" } });
    expect(of("aronia:region").at(-1)).toMatchObject({ rect: { y: 500 } });
    const anew = b.cloneNode(true) as Element;
    at(anew, 0, 480);
    b.replaceWith(anew);
    window.dispatchEvent(new Event("scroll"));
    expect(of("aronia:region").at(-1)).toMatchObject({ rect: { y: 480 } });
  });

  it("places a field without a region of its own around what is inside it", () => {
    document.body.innerHTML = `<p data-aronia="e1:en:sections[k:a].headline">One</p><p data-aronia="e1:en:sections[k:a].text">Two</p><p data-aronia="e1:en:sections[k:b].text">Three</p>`;
    const [one, two, three] = [...document.querySelectorAll("p")];
    at(one!, 10, 10);
    at(two!, 30, 100);
    at(three!, 0, 900);
    unmount = mountPreviewOverlay({ session });
    send({ type: "aronia:opened", ref: { entry: "e1", locale: "en", path: "sections[k:a]" } });
    expect(of("aronia:region").at(-1)).toMatchObject({ rect: { x: 10, y: 10, width: 120, height: 140 } });
  });

  it("says when the person clicked outside every region, or pressed Escape on the page", () => {
    const { plain, figure } = page();
    click(plain);
    expect(of("aronia:region")).toEqual([]);
    send({ type: "aronia:opened", ref: { entry: "e1", locale: "en", path: "image" } });
    click(plain);
    expect(of("aronia:region").at(-1)).toMatchObject({ path: "image", ended: "away" });
    key(figure, { key: "Escape" });
    expect(of("aronia:region").at(-1)).toMatchObject({ path: "image", ended: "escape" });
  });

  it("on a phone selects a field of the page's entry inside a link on the first tap, and follows the link on the next", async () => {
    const { own, menu, none } = page();
    fields("tap");
    expect(click(own).defaultPrevented).toBe(true);
    expect(of("aronia:focus")).toMatchObject([{ path: "cta" }]);
    expect(document.querySelector(".aronia-link-hint[data-on]")?.textContent).toBe("Trykk igjen");
    await vi.waitFor(() => expect(document.querySelector("#aronia-live")?.textContent).toBe("Trykk igjen"));
    // The second click of a double tap is the same tap.
    expect(click(own, { detail: 2 }).defaultPrevented).toBe(true);
    expect(click(own).defaultPrevented).toBe(false);
    // Links of other entries (a menu, a card) and links that hold no field are followed at once.
    expect(click(menu).defaultPrevented).toBe(false);
    expect(click(none).defaultPrevented).toBe(false);
    expect(of("aronia:focus")).toHaveLength(1);
  });

  it("selects a tapped link's field again once another region was tapped", () => {
    const { own, heading } = page();
    fields("tap");
    click(own);
    click(heading);
    expect(click(own).defaultPrevented).toBe(true);
    expect(of("aronia:focus").map((f) => f.path)).toEqual(["cta", "heading", "cta"]);
  });

  it("marks the page while the admin takes taps, so what was touched last isn't outlined beside the field offered", () => {
    page();
    const taps = () => document.documentElement.hasAttribute("data-aronia-taps");
    fields("tap");
    expect(taps()).toBe(true);
    fields("double");
    expect(taps()).toBe(false);
    fields("tap");
    unmount?.();
    unmount = null;
    expect(taps()).toBe(false);
  });

  it("finds marked text's regions too", () => {
    const p = document.createElement("p");
    p.append(stegaEncode("Marked", "e1:en:summary"));
    document.body.append(p);
    unmount = mountPreviewOverlay({ session });
    fields("double");
    doubleClick(p);
    expect(of("aronia:focus").at(-1)).toMatchObject({ path: "summary", open: true });
  });

  it("outlines a highlighted data-aronia region: the resting rule's transparent outline loses to it", () => {
    const { heading: h1 } = page();
    const css = [...document.querySelectorAll("style")].map((s) => s.textContent).join("");
    const rules = [...css.matchAll(/^((?:html)?[^{}@\n]*\[data-aronia\][^{}\n]*)\{([^}]*)\}/gm)].map((m) => ({ selector: m[1]!, body: m[2]! }));
    send({ type: "aronia:highlight", entry: "e1", path: "heading" });
    // What applies at rest, the most specific last (each selector counts its attributes, classes and the html element).
    const weight = (s: string) => (s.match(/\[|\.(?=aronia)/g)?.length ?? 0) * 10 + (s.startsWith("html") ? 1 : 0);
    const at = rules.filter((r) => !/:hover|:is|transition/.test(r.selector + r.body) && h1.matches(r.selector)).sort((a, b) => weight(a.selector) - weight(b.selector));
    expect(at.length).toBeGreaterThan(1);
    expect(at.at(-1)!.body).toMatch(/outline:.*solid var\(--aronia-region-color/);
    // Hovered rules that fade or hide an outline leave the highlighted one alone.
    for (const r of rules.filter((x) => x.selector.includes(":hover") && /transparent\)?$/.test(x.body))) expect(r.selector).toContain(":not(.aronia-highlight)");
  });

  it("reads only well-formed messages of its version", () => {
    expect(readOpened({ type: "aronia:opened", version: 2, ref: null })).toEqual({ type: "aronia:opened", version: 2, ref: null });
    expect(readOpened({ type: "aronia:opened", version: 1, ref: null })).toBeNull();
    expect(readOpened({ type: "aronia:opened", version: 2, ref: { entry: "", locale: "en", path: "x" } })).toBeNull();
    expect(readOpened({ type: "aronia:opened", version: 2 })).toBeNull();
    const sent = { type: "aronia:fields", version: 2, entry: "e1", locale: null, editable: [] };
    expect(readFields({ ...sent, open: "tap" }, 2)).toMatchObject({ open: "tap" });
    expect(readFields({ ...sent, open: "always" }, 2)).not.toHaveProperty("open");
  });
});
