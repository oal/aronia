// @vitest-environment happy-dom
// Browsing (docs/spec/07-frontend.md#editing-on-the-page): `aronia:browse` from the admin turns the regions off, so a click
// on one is the page's and says nothing to the admin; what the admin highlights stays outlined, pointing still works, and
// `on: false` gives the regions back. Only the admin's origin and window are heard.
import { afterEach, describe, expect, it } from "vitest";
import { PREVIEW_FEATURES, PREVIEW_PROTOCOL_VERSION, mountPreviewOverlay, readBrowse, type PreviewSession } from "../src/index.js";

const ADMIN = "https://cms.example.com";
const session: PreviewSession = { kind: "preview", site: "main", changesets: [], shared: true, expiresAt: null, adminOrigin: ADMIN };

let unmount: (() => void) | null = null;
afterEach(() => {
  unmount?.();
  unmount = null;
  document.body.innerHTML = "";
  Object.defineProperty(window, "parent", { configurable: true, get: () => window });
});

function page() {
  const posted: { type: string }[] = [];
  const parent = { postMessage: (data: { type: string }) => posted.push(data) };
  Object.defineProperty(window, "parent", { configurable: true, get: () => parent });
  const h1 = document.createElement("h1");
  h1.setAttribute("data-aronia", "e1:en:heading");
  h1.textContent = "Hello";
  document.body.append(h1);
  unmount = mountPreviewOverlay({ session });
  const send = (data: unknown, origin = ADMIN) => window.dispatchEvent(new MessageEvent("message", { data, origin, source: parent as unknown as Window }));
  const click = () => {
    const event = new MouseEvent("click", { bubbles: true, cancelable: true, detail: 1 });
    h1.dispatchEvent(event);
    return event.defaultPrevented;
  };
  return { h1, posted, send, click, focuses: () => posted.filter((m) => m.type === "aronia:focus").length };
}
const browse = (on: boolean) => ({ type: "aronia:browse", version: PREVIEW_PROTOCOL_VERSION, on });
const isOn = () => document.documentElement.hasAttribute("data-aronia-browse");

describe("browsing", () => {
  it("is named among the overlay's features and read strictly", () => {
    expect(PREVIEW_FEATURES).toContain("browse");
    expect(readBrowse(browse(true))).toEqual(browse(true));
    expect(readBrowse({ ...browse(true), version: 1 })).toBeNull();
    expect(readBrowse({ ...browse(true), on: "yes" })).toBeNull();
    expect(readBrowse(null)).toBeNull();
  });

  it("leaves a click on a region to the page until it ends", () => {
    const { send, click, focuses } = page();
    expect(click()).toBe(true);
    expect(focuses()).toBe(1);
    send(browse(true));
    expect(isOn()).toBe(true);
    expect(click()).toBe(false);
    expect(focuses()).toBe(1);
    send(browse(false));
    expect(isOn()).toBe(false);
    expect(click()).toBe(true);
    expect(focuses()).toBe(2);
  });

  it("keeps the highlight, and points while browsing", () => {
    const { h1, send, click, focuses } = page();
    send(browse(true));
    send({ type: "aronia:highlight", version: 2, entry: "e1", path: "heading" });
    expect(h1.classList.contains("aronia-highlight")).toBe(true);
    send({ type: "aronia:point", version: 2, on: true });
    expect(isOn()).toBe(false);
    expect(click()).toBe(true);
    expect(focuses()).toBe(1);
    // Pointing ended with the click: browsing goes on.
    expect(isOn()).toBe(true);
    expect(click()).toBe(false);
  });

  describe("a double-click", () => {
    const doc = document as unknown as { caretPositionFromPoint?: unknown };
    afterEach(() => void delete doc.caretPositionFromPoint);
    const double = (element: Element) => {
      const event = new MouseEvent("dblclick", { bubbles: true, cancelable: true, detail: 2, clientX: 5, clientY: 6 });
      element.dispatchEvent(event);
      return event.defaultPrevented;
    };
    const on = { ...browse(true), offer: true };
    const last = (posted: { type: string }[]) => posted.filter((m) => m.type === "aronia:offer").at(-1) as { offer: unknown } | undefined;

    it("on a field's text is offered, stays the page's, and is taken back on a scroll, another press and Escape", () => {
      const { h1, send, focuses, posted } = page();
      doc.caretPositionFromPoint = () => ({ offsetNode: h1.firstChild, offset: 2 });
      send(on);
      for (const end of [() => window.dispatchEvent(new Event("scroll")), () => h1.dispatchEvent(new Event("pointerdown", { bubbles: true })), () => document.dispatchEvent(new KeyboardEvent("keydown", { key: "Escape" }))]) {
        expect(double(h1)).toBe(false);
        expect(last(posted)?.offer).toMatchObject({ entry: "e1", locale: "en", path: "heading", word: { x: 5, y: 6 }, caret: { text: "Hello", at: 2, from: 0, to: 5 } });
        end();
        expect(last(posted)?.offer).toBeNull();
      }
      const said = posted.length;
      window.dispatchEvent(new Event("scroll"));
      expect(posted).toHaveLength(said);
      expect(focuses()).toBe(0);
    });

    it("is taken back when a refresh moves the region, and stands when it doesn't", async () => {
      const { h1, send, posted } = page();
      let top = 300;
      h1.getBoundingClientRect = () => new DOMRect(10, top, 400, 40);
      doc.caretPositionFromPoint = () => ({ offsetNode: h1.firstChild, offset: 2 });
      send(on);
      double(h1);
      const settled = () => new Promise((resolve) => setTimeout(resolve, 60));
      const before = document.createElement("p");
      document.body.prepend(before);
      await settled();
      expect(last(posted)?.offer).toMatchObject({ path: "heading" });
      top = 389;
      before.textContent = "A longer summary";
      await settled();
      expect(last(posted)?.offer).toBeNull();
    });

    it("says nothing to an admin that didn't ask, in Edit, on a link or a button, or where there is no text", () => {
      const { h1, send, posted } = page();
      doc.caretPositionFromPoint = () => ({ offsetNode: h1.firstChild, offset: 2 });
      send(browse(true));
      double(h1);
      send(browse(false));
      double(h1);
      send(on);
      h1.innerHTML = '<a href="/x">Hello</a><button>Go</button><img alt="">';
      double(h1.querySelector("a")!);
      double(h1.querySelector("button")!);
      doc.caretPositionFromPoint = () => null;
      double(h1);
      expect(last(posted)).toBeUndefined();
    });
  });

  it("hears the admin alone, and leaves nothing behind", () => {
    const { send } = page();
    send(browse(true), "https://evil.example.org");
    expect(isOn()).toBe(false);
    send(browse(true));
    unmount?.();
    unmount = null;
    expect(isOn()).toBe(false);
  });
});
