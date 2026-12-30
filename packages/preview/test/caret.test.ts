// @vitest-environment happy-dom
// Where in a region's text a person clicked (`caret.ts`): what `aronia:focus` says of it, the word a double-click takes when
// a field is edited in place, and typing that starts before the admin has opened a plain field.
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { placeAt, wordAt } from "../src/caret.js";
import { mountPreviewOverlay, stegaEncode, type PreviewSession } from "../src/index.js";

const ADMIN = "https://cms.example.com";
const session: PreviewSession = { kind: "preview", site: "main", changesets: [], shared: true, expiresAt: null, adminOrigin: ADMIN };

type Posted = { type: string; caret?: unknown; phase?: string; value?: string };
let posted: Posted[] = [];
let unmount: (() => void) | null = null;
const doc = document as unknown as { caretPositionFromPoint?: unknown };
/** The browser's answer for a point: the given text, `offset` letters in. */
const pointAt = (node: Node, offset: number) => (doc.caretPositionFromPoint = () => ({ offsetNode: node, offset }));

beforeEach(() => {
  posted = [];
  const parent = { postMessage: (data: unknown) => void posted.push(data as Posted) };
  Object.defineProperty(window, "parent", { configurable: true, get: () => parent });
});
afterEach(() => {
  unmount?.();
  unmount = null;
  document.body.innerHTML = "";
  delete doc.caretPositionFromPoint;
  vi.restoreAllMocks();
  Object.defineProperty(window, "parent", { configurable: true, get: () => window });
});

const mount = (html: string, editable: object[] = []) => {
  document.body.innerHTML = html;
  unmount = mountPreviewOverlay({ session });
  window.dispatchEvent(new MessageEvent("message", { data: { type: "aronia:fields", version: 2, entry: "e1", locale: "en", editable, open: "double" }, origin: ADMIN, source: window.parent }));
};
const mouse = (type: string, target: Element, detail: number) => target.dispatchEvent(new MouseEvent(type, { bubbles: true, cancelable: true, detail, clientX: 5, clientY: 5 }));
const press = (target: Element, key: string, more: KeyboardEventInit = {}) => target.dispatchEvent(new KeyboardEvent("keydown", { bubbles: true, cancelable: true, key, ...more }));
const text = (selector: string) => document.querySelector(selector)!.firstChild as Text;

describe("the word at a place", () => {
  it.each([
    ["good bread and", 7, "bread"],
    ["good bread", 5, "bread"],
    ["good bread", 10, "bread"],
    ["Blåbær på fjellet", 3, "Blåbær"],
    ["Don't stop", 2, "Don't"],
    ["a, b", 2, ""],
    ["", 0, ""],
  ])("%j at %i is %j", (whole, at, word) => {
    const { from, to } = wordAt(whole, at);
    expect(whole.slice(from, to)).toBe(word);
  });
});

describe("the place clicked", () => {
  it("names the block, which of several with that text, and the word, without marks", () => {
    document.body.innerHTML = `<div id="r"><p>Same</p><ul><li>One<ul><li>Two</li></ul></li></ul><p>A <strong style="display: inline">bold</strong> word</p><p> ${stegaEncode("Same", "e1:en:body")} </p></div>`;
    const region = document.getElementById("r")!;
    pointAt(text("strong"), 2);
    expect(placeAt(region, 0, 0, true)).toEqual({ text: "A bold word", nth: 0, at: 4, from: 2, to: 6, select: true });
    pointAt(text("li"), 3);
    expect(placeAt(region, 0, 0, false)).toMatchObject({ text: "One", at: 3 });
    pointAt(text("p:last-child"), 3);
    expect(placeAt(region, 0, 0, false)).toMatchObject({ nth: 1, at: 3, from: 1, to: 5 });
  });

  it("is null outside the text, and in a browser that can't tell", () => {
    document.body.innerHTML = `<div id="r"><p>Text</p></div><p id="other">Other</p>`;
    const region = document.getElementById("r")!;
    expect(placeAt(region, 0, 0, false)).toBeNull();
    pointAt(text("#other"), 1);
    expect(placeAt(region, 0, 0, false)).toBeNull();
    pointAt(region, 0);
    expect(placeAt(region, 0, 0, false)).toBeNull();
  });
});

describe("clicking text in the admin's pane", () => {
  it("sends the place with a click, and the word with a double-click", () => {
    mount(`<div data-aronia="e1:en:body"><p>Serve it with good bread.</p></div>`);
    const p = document.querySelector("p")!;
    pointAt(text("p"), 21);
    mouse("click", p, 1);
    mouse("click", p, 2);
    mouse("dblclick", p, 2);
    const said = posted.filter((m) => m.type === "aronia:focus");
    expect(said).toHaveLength(2);
    expect(said[0]).toMatchObject({ caret: { text: "Serve it with good bread.", at: 21, from: 19, to: 24 } });
    expect(said[0]!.caret).not.toHaveProperty("select");
    expect(said[1]).toMatchObject({ open: true, caret: { from: 19, to: 24, select: true } });
  });

  const heading = [{ path: "heading", label: "Heading", multiLine: false }];
  const chosen = () => getSelection()!.toString();

  it("selects the word a double-click edits in place", () => {
    mount(`<h1 data-aronia="e1:en:heading">Warm winter food</h1>`, heading);
    pointAt(text("h1"), 7);
    mouse("dblclick", document.querySelector("h1")!, 2);
    expect(chosen()).toBe("winter");
  });

  it("edits a plain field in place when typing starts right after one click, where the click was", () => {
    mount(`<h1 data-aronia="e1:en:heading">Warm winter food</h1>`, heading);
    pointAt(text("h1"), 7);
    const h1 = document.querySelector("h1")!;
    mouse("click", h1, 1);
    expect(document.querySelector("[data-aronia-editing]")).toBeNull();
    press(document.body, "x");
    expect(document.querySelector("[data-aronia-editing]")).toBe(h1);
    expect(getSelection()!.anchorOffset).toBe(7);
    expect(chosen()).toBe("");
  });

  it("starts no edit from a shortcut, another key, or a key pressed later", () => {
    mount(`<h1 data-aronia="e1:en:heading">Warm winter food</h1>`, heading);
    const h1 = document.querySelector("h1")!;
    const none = () => expect(document.querySelector("[data-aronia-editing]")).toBeNull();
    mouse("click", h1, 1);
    press(document.body, "c", { ctrlKey: true });
    none();
    press(document.body, "x");
    none();
    mouse("click", h1, 1);
    const late = new KeyboardEvent("keydown", { bubbles: true, key: "x" });
    Object.defineProperty(late, "timeStamp", { value: performance.now() + 2000 });
    document.body.dispatchEvent(late);
    none();
  });
});
