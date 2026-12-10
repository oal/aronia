// @vitest-environment happy-dom
// The page following the form (M17-B, docs/spec/07-frontend.md#editing-on-the-page): `aronia:patch` from the admin's
// origin writes a plain text field's value into the text nodes that hold exactly its previous value (marked with its
// address, or the only text of a `data-aronia` element naming it), keeping their whitespace and mark; anything else
// waits for the server's render, and a node patched once keeps following.
import { afterEach, describe, expect, it } from "vitest";
import { PREVIEW_PROTOCOL_VERSION, mountPreviewOverlay, readPatch, stegaClean, stegaDecode, stegaEncode, type PreviewSession } from "../src/index.js";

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
  Object.defineProperty(window, "parent", { configurable: true, get: () => window });
});

const send = (data: unknown, origin: string, source: unknown) => window.dispatchEvent(new MessageEvent("message", { data, origin, source: source as Window }));
const patch = (path: string, previous: string, value: string, entry = "e1") => ({ type: "aronia:patch", version: PREVIEW_PROTOCOL_VERSION, entry, locale: "en", path, previous, value });
const text = (selector: string) => stegaClean(document.querySelector(selector)!.textContent ?? "").trim();

function page() {
  document.body.innerHTML = "";
  const h1 = document.createElement("h1");
  h1.append(`\n  ${m("Hello world", "e1:en:heading")}\n`);
  const crumb = document.createElement("li");
  crumb.className = "crumb";
  crumb.append(m("Hello world", "e1:en:heading"));
  // The same field cut to a length, and inside a longer text: left for the server's render.
  const cut = document.createElement("p");
  cut.className = "cut";
  cut.append(m("Hello w…", "e1:en:heading"));
  const longer = document.createElement("p");
  longer.className = "longer";
  longer.append(`Read ${m("Hello world", "e1:en:heading")}`);
  // Another entry's field with the same path.
  const other = document.createElement("h2");
  other.append(m("Hello world", "e2:en:heading"));
  const attributed = document.createElement("p");
  attributed.className = "attributed";
  attributed.setAttribute("data-aronia", "e1:en:summary");
  attributed.append("A first article.");
  const title = document.createElement("img");
  title.setAttribute("alt", m("Hello world", "e1:en:heading"));
  document.body.append(h1, crumb, cut, longer, other, attributed, title);
}

describe("aronia:patch", () => {
  it("writes the value into the text that holds exactly the previous value, keeping whitespace and the mark", () => {
    const { parent } = frame();
    page();
    unmount = mountPreviewOverlay({ session: session(ADMIN) });
    send(patch("heading", "Hello world", "Hello there"), ADMIN, parent);
    const h1 = document.querySelector("h1")!.firstChild as Text;
    expect(stegaClean(h1.data)).toBe("\n  Hello there\n");
    expect(stegaDecode(h1.data)).toBe("e1:en:heading");
    expect(text(".crumb")).toBe("Hello there");
    // Not: the value cut, inside a longer text, another entry's field, an attribute.
    expect(text(".cut")).toBe("Hello w…");
    expect(text(".longer")).toBe("Read Hello world");
    expect(text("h2")).toBe("Hello world");
    expect(stegaClean(document.querySelector("img")!.getAttribute("alt"))).toBe("Hello world");
  });

  it("keeps following a node it patched, even after a render put a saved value in it", () => {
    const { parent } = frame();
    page();
    unmount = mountPreviewOverlay({ session: session(ADMIN) });
    send(patch("heading", "Hello world", "Hello t"), ADMIN, parent);
    send(patch("heading", "Hello t", "Hello th"), ADMIN, parent);
    // A refresh renders the autosaved value into the same node (as React does), while the form is further on.
    const h1 = document.querySelector("h1")!.firstChild as Text;
    h1.data = m("Hello t", "e1:en:heading");
    send(patch("heading", "Hello th", "Hello ther"), ADMIN, parent);
    expect(text("h1")).toBe("Hello ther");
    // A node it never took (cut) still waits.
    expect(text(".cut")).toBe("Hello w…");
  });

  it("leaves a node it patched alone once a render filled it with something the field never had", () => {
    const { parent } = frame();
    page();
    unmount = mountPreviewOverlay({ session: session(ADMIN) });
    send(patch("heading", "Hello world", "Hello t"), ADMIN, parent);
    // The front end reformats the saved value (upper case) into the same node: not the field's text any more.
    const h1 = document.querySelector("h1")!.firstChild as Text;
    h1.data = `\n  ${m("HELLO T", "e1:en:heading")}\n`;
    send(patch("heading", "Hello t", "Hello th"), ADMIN, parent);
    expect(text("h1")).toBe("HELLO T");
  });

  it("patches a data-aronia element whose only content is the previous value, and an empty value", () => {
    const { parent } = frame();
    page();
    unmount = mountPreviewOverlay({ session: session(ADMIN) });
    send(patch("summary", "A first article.", "A second article."), ADMIN, parent);
    expect(text(".attributed")).toBe("A second article.");
    send(patch("summary", "A second article.", ""), ADMIN, parent);
    expect(text(".attributed")).toBe("");
    send(patch("summary", "", "Back"), ADMIN, parent);
    expect(text(".attributed")).toBe("Back");
  });

  it("is accepted only from the admin's origin and window, in this version, and never standing alone", () => {
    const { parent } = frame();
    page();
    unmount = mountPreviewOverlay({ session: session(ADMIN) });
    send(patch("heading", "Hello world", "Evil"), "https://evil.example.net", parent);
    send(patch("heading", "Hello world", "Evil"), ADMIN, window);
    send({ ...patch("heading", "Hello world", "Old"), version: 1 }, ADMIN, parent);
    expect(text("h1")).toBe("Hello world");
    unmount();
    unmount = mountPreviewOverlay({ session: session(null) });
    send(patch("heading", "Hello world", "Alone"), ADMIN, parent);
    expect(text("h1")).toBe("Hello world");
  });

  it("reads only well-formed patches", () => {
    expect(readPatch(patch("heading", "a", "b"))).toEqual(patch("heading", "a", "b"));
    expect(readPatch({ ...patch("heading", "a", "b"), value: 3 })).toBeNull();
    expect(readPatch({ ...patch("heading", "a", "b"), previous: undefined })).toBeNull();
    expect(readPatch({ ...patch("", "a", "b") })).toBeNull();
    expect(readPatch("aronia:patch")).toBeNull();
  });
});

describe("aronia:patch for an entry without variants", () => {
  it("names no locale, and patches the field in whichever locale the page reads it", () => {
    const { parent } = frame();
    document.body.innerHTML = "";
    const name = document.createElement("span");
    name.append(m("Kari", "a1:nb:name"));
    document.body.append(name);
    unmount = mountPreviewOverlay({ session: session(ADMIN) });
    send({ ...patch("name", "Kari", "Kari N.", "a1"), locale: null }, ADMIN, parent);
    expect(text("span")).toBe("Kari N.");
  });
});

describe("aronia:patch and whitespace", () => {
  it("keeps a space the editor typed at the end as the value's, and the template's whitespace as the page's", () => {
    const { parent } = frame();
    page();
    unmount = mountPreviewOverlay({ session: session(ADMIN) });
    send(patch("heading", "Hello world", "Hello world "), ADMIN, parent);
    send(patch("heading", "Hello world ", "Hello world -"), ADMIN, parent);
    send(patch("heading", "Hello world -", "Hello world - "), ADMIN, parent);
    send(patch("heading", "Hello world - ", "Hello world - x"), ADMIN, parent);
    expect(stegaClean((document.querySelector("h1")!.firstChild as Text).data)).toBe("\n  Hello world - x\n");
    expect(stegaClean(document.querySelector(".crumb")!.textContent ?? "")).toBe("Hello world - x");
  });
});
