// @vitest-environment happy-dom
// Pointing (M22-A, docs/spec/07-frontend.md#editing-on-the-page): `aronia:point` from the admin turns it on; regions are
// outlined under the pointer (links' too), and the next region clicked or chosen with Enter goes to the admin as
// `aronia:focus` without following a link or starting an edit; a click outside any region waits for the next; Escape
// ends it and tells the admin; `on: false` ends it quietly. Only the admin's origin and window are heard.
import { afterEach, describe, expect, it } from "vitest";
import { PREVIEW_FEATURES, PREVIEW_PROTOCOL_VERSION, mountPreviewOverlay, readPoint, stegaEncode, type PreviewSession } from "../src/index.js";

const ADMIN = "https://cms.example.com";
const session: PreviewSession = { kind: "preview", site: "main", changesets: [], shared: true, expiresAt: null, adminOrigin: ADMIN };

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
  Object.defineProperty(window, "parent", { configurable: true, get: () => window });
});

const send = (data: unknown, source: unknown, origin = ADMIN) => window.dispatchEvent(new MessageEvent("message", { data, origin, source: source as Window }));
const point = (on: boolean) => ({ type: "aronia:point", version: PREVIEW_PROTOCOL_VERSION, on });
const of = (posted: { data: unknown }[], type: string) => posted.map((p) => p.data as { type: string; path?: string; on?: boolean }).filter((d) => d.type === type);
const click = (element: Element) => element.dispatchEvent(new MouseEvent("click", { bubbles: true, cancelable: true, detail: 1 }));
const key = (element: Element, init: KeyboardEventInit) => element.dispatchEvent(new KeyboardEvent("keydown", { bubbles: true, cancelable: true, ...init }));

function page() {
  const h1 = document.createElement("h1");
  h1.append(stegaEncode("Hello world", "e1:en:heading"));
  const link = document.createElement("a");
  link.href = "/en/other";
  link.setAttribute("data-aronia", "e2:en:title");
  link.textContent = "Other";
  const plain = document.createElement("p");
  plain.textContent = "Nothing here";
  document.body.append(h1, link, plain);
  return { h1, link, plain };
}

describe("pointing (M22-A)", () => {
  it("names point among the overlay's features", () => {
    expect(PREVIEW_FEATURES).toContain("point");
    const { posted } = frame();
    unmount = mountPreviewOverlay({ session });
    expect((posted[0]!.data as { features: string[] }).features).toContain("point");
  });

  it("sends the next region clicked as aronia:focus, a link's too without following it, then stops", () => {
    const { parent, posted } = frame();
    const { link, plain, h1 } = page();
    unmount = mountPreviewOverlay({ session });
    send(point(true), parent);
    expect(document.documentElement.hasAttribute("data-aronia-pointing")).toBe(true);
    // Outside any region: swallowed, and pointing goes on.
    const nothing = new MouseEvent("click", { bubbles: true, cancelable: true, detail: 1 });
    plain.dispatchEvent(nothing);
    expect(nothing.defaultPrevented).toBe(true);
    expect(of(posted, "aronia:focus")).toEqual([]);
    // A link: not followed (the click's default is prevented), its region pointed at.
    const onLink = new MouseEvent("click", { bubbles: true, cancelable: true, detail: 1 });
    link.dispatchEvent(onLink);
    expect(onLink.defaultPrevented).toBe(true);
    expect(of(posted, "aronia:focus")).toEqual([{ type: "aronia:focus", version: 2, entry: "e2", locale: "en", path: "title" }]);
    expect(posted.every((p) => p.origin === ADMIN)).toBe(true);
    expect(document.documentElement.hasAttribute("data-aronia-pointing")).toBe(false);
    // Pointing ended: a link is followed again (its click isn't taken).
    const after = new MouseEvent("click", { bubbles: true, cancelable: true, detail: 1 });
    link.dispatchEvent(after);
    expect(after.defaultPrevented).toBe(false);
    // A region found from a stega mark points too.
    send(point(true), parent);
    click(h1);
    expect(of(posted, "aronia:focus").at(-1)).toMatchObject({ entry: "e1", path: "heading" });
  });

  it("takes Enter on the region with keyboard focus, starting no edit and following no link", () => {
    const { parent, posted } = frame();
    const { link } = page();
    unmount = mountPreviewOverlay({ session });
    send({ type: "aronia:fields", version: 2, entry: "e2", locale: "en", editable: [{ path: "title", label: "Title", multiLine: false }], messages: {} }, parent);
    send(point(true), parent);
    link.focus();
    const enter = new KeyboardEvent("keydown", { key: "Enter", bubbles: true, cancelable: true });
    link.dispatchEvent(enter);
    expect(enter.defaultPrevented).toBe(true);
    expect(of(posted, "aronia:focus")).toEqual([{ type: "aronia:focus", version: 2, entry: "e2", locale: "en", path: "title" }]);
    expect(of(posted, "aronia:edit")).toEqual([]);
    expect(link.hasAttribute("contenteditable")).toBe(false);
  });

  it("ends on Escape and tells the admin, or quietly on aronia:point off", () => {
    const { parent, posted } = frame();
    const { h1 } = page();
    unmount = mountPreviewOverlay({ session });
    send(point(true), parent);
    key(h1, { key: "Escape" });
    expect(document.documentElement.hasAttribute("data-aronia-pointing")).toBe(false);
    expect(of(posted, "aronia:point")).toEqual([{ type: "aronia:point", version: 2, on: false }]);
    send(point(true), parent);
    send(point(false), parent);
    expect(document.documentElement.hasAttribute("data-aronia-pointing")).toBe(false);
    expect(of(posted, "aronia:point")).toHaveLength(1);
  });

  it("hears aronia:point only from the admin's origin and window, at the protocol's version", () => {
    const { parent } = frame();
    page();
    unmount = mountPreviewOverlay({ session });
    send(point(true), parent, "https://evil.example.net");
    send(point(true), window);
    send({ ...point(true), version: 1 }, parent);
    expect(document.documentElement.hasAttribute("data-aronia-pointing")).toBe(false);
    expect(readPoint({ type: "aronia:point", version: 2, on: "yes" })).toBeNull();
    expect(readPoint(point(true))).toEqual(point(true));
  });

  it("keeps the page's own press and release listeners from hearing them while pointing, and gives them back after", () => {
    const { parent } = frame();
    const { link } = page();
    const heard: string[] = [];
    const types = ["pointerdown", "mousedown", "pointerup", "mouseup"];
    for (const type of types) link.addEventListener(type, () => heard.push(type));
    document.addEventListener("mousedown", () => heard.push("document mousedown"), true);
    unmount = mountPreviewOverlay({ session });
    send(point(true), parent);
    // Whether each was prevented.
    const fire = () =>
      types.map((type) => {
        const event = type.startsWith("pointer") ? new PointerEvent(type, { bubbles: true, cancelable: true }) : new MouseEvent(type, { bubbles: true, cancelable: true });
        link.dispatchEvent(event);
        return event.defaultPrevented;
      });
    expect(fire()).toEqual([true, true, true, true]);
    expect(heard).toEqual([]);
    send(point(false), parent);
    expect(fire()).toEqual([false, false, false, false]);
    expect(heard).toEqual(["pointerdown", "document mousedown", "mousedown", "pointerup", "mouseup"]);
  });
});
