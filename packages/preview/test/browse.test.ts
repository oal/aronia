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
  return { h1, send, click, focuses: () => posted.filter((m) => m.type === "aronia:focus").length };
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
