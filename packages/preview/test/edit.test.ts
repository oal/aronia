// @vitest-environment happy-dom
// Editing on the page (M17-C, docs/spec/07-frontend.md#editing-on-the-page): with the admin's `aronia:fields`, a
// double-click (or Enter on a focused region) turns a region holding exactly a plain text field's value into an editor
// in place; typing posts `aronia:edit` inputs, Enter (Ctrl+Enter in a multi-line field) or a blur commits, Escape
// cancels and puts the start value back; a paste is plain text; refreshes wait while the region is edited; the page's
// DOM comes back as the framework rendered it (the same nodes, the mark, the whitespace, the attributes).
import { afterEach, describe, expect, it, vi } from "vitest";
import { PREVIEW_PROTOCOL_VERSION, holdRefreshes, mountPreviewOverlay, startPreviewBridge, stegaClean, stegaDecode, stegaEncode, type PreviewSession } from "../src/index.js";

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
  vi.useRealTimers();
  Object.defineProperty(window, "parent", { configurable: true, get: () => window });
});

const send = (data: unknown, source: unknown, origin = ADMIN) => window.dispatchEvent(new MessageEvent("message", { data, origin, source: source as Window }));
const fields = (editable = [{ path: "heading", label: "Heading", multiLine: false }, { path: "summary", label: "Summary", multiLine: true }], extra: object = {}) => ({
  type: "aronia:fields",
  version: PREVIEW_PROTOCOL_VERSION,
  entry: "e1",
  locale: "en",
  editable,
  messages: { start: "Redigerer {label}", startMultiLine: "Redigerer {label} (flere linjer)", commit: "{label} endret", cancel: "Avbrutt" },
  ...extra,
});
const edits = (posted: { data: unknown }[]) => posted.map((p) => p.data as { type: string; phase?: string; value?: string; path?: string }).filter((d) => d.type === "aronia:edit").map((d) => `${d.phase}:${d.path}:${d.value}`);
const dbl = (element: Element) => element.dispatchEvent(new MouseEvent("dblclick", { bubbles: true, cancelable: true }));
const key = (element: Element, init: KeyboardEventInit) => element.dispatchEvent(new KeyboardEvent("keydown", { bubbles: true, cancelable: true, ...init }));
/** Types into the region being edited: its text as a person leaves it, then the input event. */
const type = (element: Element, text: string) => {
  (element.firstChild as Text).data = text;
  element.dispatchEvent(new Event("input", { bubbles: true }));
};

function page() {
  document.body.innerHTML = "";
  const h1 = document.createElement("h1");
  h1.className = "title";
  h1.append(`\n  ${m("Hello world", "e1:en:heading")}\n`);
  const summary = document.createElement("p");
  summary.className = "summary";
  summary.append(m("A first article.", "e1:en:summary"));
  const crumb = document.createElement("li");
  crumb.className = "crumb";
  crumb.append(m("Hello world", "e1:en:heading"));
  const byline = document.createElement("p");
  byline.className = "byline";
  byline.append(`By ${m("Kari", "a1:en:name")}`);
  const author = document.createElement("span");
  author.className = "author";
  author.append(m("Kari", "a1:en:name"));
  const badged = document.createElement("h2");
  badged.className = "badged";
  const badge = document.createElement("span");
  badge.textContent = "New";
  badged.append(m("Hello world", "e1:en:heading"), badge);
  const intro = document.createElement("p");
  intro.className = "intro";
  intro.setAttribute("data-aronia", "e1:en:intro");
  intro.append("Plain intro");
  const link = document.createElement("a");
  link.className = "link";
  link.href = "/en/hello";
  link.append(m("Hello world", "e1:en:heading"));
  document.body.append(h1, summary, crumb, byline, author, badged, intro, link);
  return { h1, summary, crumb, byline, author, badged, intro, link };
}

describe("editing a region in place", () => {
  it("starts on a double-click, posts inputs, commits on Enter and puts the page's DOM back with the new value", async () => {
    const { parent, posted } = frame();
    const { h1 } = page();
    const node = h1.firstChild as Text;
    unmount = mountPreviewOverlay({ session: session(ADMIN) });
    send(fields(), parent);
    dbl(h1);
    expect(h1.getAttribute("contenteditable")).toMatch(/plaintext-only|true/);
    expect(h1.getAttribute("role")).toBe("textbox");
    expect(h1.getAttribute("aria-label")).toBe("Heading");
    // The value alone while it is edited: no mark for the caret to land in, no template whitespace.
    expect(node.data).toBe("Hello world");
    expect(document.activeElement).toBe(h1);
    type(h1, "Hello there");
    type(h1, "Hello there");
    key(h1, { key: "Enter" });
    expect(edits(posted)).toEqual(["start:heading:Hello world", "input:heading:Hello there", "commit:heading:Hello there"]);
    expect(posted.every((p) => p.origin === ADMIN)).toBe(true);
    // The same node, its whitespace and mark, and the element's attributes as they were.
    expect(h1.firstChild).toBe(node);
    expect(h1.childNodes.length).toBe(1);
    expect(stegaClean(node.data)).toBe("\n  Hello there\n");
    expect(stegaDecode(node.data)).toBe("e1:en:heading");
    expect(h1.hasAttribute("contenteditable")).toBe(false);
    expect(h1.hasAttribute("role")).toBe(false);
    expect(h1.hasAttribute("aria-label")).toBe(false);
    // Said in the admin's language.
    await vi.waitFor(() => expect(document.getElementById("aronia-live")!.textContent).toBe("Heading endret"));
  });

  it("keeps the typed text and the caret when a refresh that was under way renders the old text", async () => {
    const { parent, posted } = frame();
    const { h1 } = page();
    const node = h1.firstChild as Text;
    const before = node.data;
    unmount = mountPreviewOverlay({ session: session(ADMIN) });
    send(fields(), parent);
    dbl(h1);
    const caret = () => [document.getSelection()!.anchorNode === node, document.getSelection()!.anchorOffset, document.getSelection()!.focusOffset];
    document.getSelection()!.collapse(node, 11);
    document.dispatchEvent(new Event("selectionchange"));
    node.data = before;
    document.getSelection()!.collapse(node, 0);
    await Promise.resolve();
    expect(node.data).toBe("Hello world");
    expect(caret()).toEqual([true, 11, 11]);
    node.data = "Hello world!";
    document.getSelection()!.collapse(node, 12);
    h1.dispatchEvent(new Event("input", { bubbles: true }));
    node.data = before;
    document.getSelection()!.collapse(node, 0);
    await Promise.resolve();
    expect(node.data).toBe("Hello world!");
    expect(caret()).toEqual([true, 12, 12]);
    // A listener of the page's own lets the observer run before the overlay hears of the typing.
    h1.dispatchEvent(new InputEvent("beforeinput", { bubbles: true, cancelable: true, inputType: "insertText" }));
    node.data = "Hello world!!";
    await Promise.resolve();
    expect(node.data).toBe("Hello world!!");
    h1.dispatchEvent(new Event("input", { bubbles: true }));
    key(h1, { key: "Enter" });
    expect(edits(posted)).toEqual(["start:heading:Hello world", "input:heading:Hello world!", "input:heading:Hello world!!", "commit:heading:Hello world!!"]);
    expect(stegaDecode(node.data)).toBe("e1:en:heading");
  });

  it("keeps the text typed after clearing, when a render arrives", async () => {
    const { parent, posted } = frame();
    const { h1 } = page();
    unmount = mountPreviewOverlay({ session: session(ADMIN) });
    send(fields(), parent);
    dbl(h1);
    // Cleared: the browser replaces the text node with a <br>.
    h1.replaceChildren(document.createElement("br"));
    h1.dispatchEvent(new Event("input", { bubbles: true }));
    expect(edits(posted).at(-1)).toBe("input:heading:");
    // Typed again: a new text node.
    const again = document.createTextNode("New");
    h1.replaceChildren(again);
    h1.dispatchEvent(new Event("input", { bubbles: true }));
    document.getSelection()!.collapse(again, 3);
    document.dispatchEvent(new Event("selectionchange"));
    // A render that was under way writes the old marked text.
    h1.textContent = m("Hello world", "e1:en:heading");
    await Promise.resolve();
    expect(h1.childNodes.length).toBe(1);
    expect((h1.firstChild as Text).data).toBe("New");
    expect([document.getSelection()!.anchorNode, document.getSelection()!.anchorOffset]).toEqual([again, 3]);
    again.data = "New title";
    h1.dispatchEvent(new Event("input", { bubbles: true }));
    key(h1, { key: "Enter" });
    expect(edits(posted).at(-1)).toBe("commit:heading:New title");
  });

  it("keeps cleared text cleared, when a render arrives before the next words", async () => {
    const { parent, posted } = frame();
    const { h1 } = page();
    unmount = mountPreviewOverlay({ session: session(ADMIN) });
    send(fields(), parent);
    dbl(h1);
    const br = document.createElement("br");
    h1.replaceChildren(br);
    h1.dispatchEvent(new Event("input", { bubbles: true }));
    h1.textContent = m("Hello world", "e1:en:heading");
    await Promise.resolve();
    expect(h1.firstChild).toBe(br);
    expect(h1.textContent).toBe("");
    const typed = document.createTextNode("New title");
    h1.replaceChildren(typed);
    h1.dispatchEvent(new Event("input", { bubbles: true }));
    key(h1, { key: "Enter" });
    expect(edits(posted).at(-1)).toBe("commit:heading:New title");
  });

  it("keeps a new line's several text nodes and the caret in them when a render arrives", async () => {
    const { parent, posted } = frame();
    const { summary } = page();
    unmount = mountPreviewOverlay({ session: session(ADMIN) });
    send(fields(), parent);
    dbl(summary);
    const first = summary.firstChild as Text;
    const br = document.createElement("br");
    const second = document.createTextNode("two");
    summary.replaceChildren(first, br, second);
    summary.dispatchEvent(new Event("input", { bubbles: true }));
    document.getSelection()!.collapse(second, 3);
    document.dispatchEvent(new Event("selectionchange"));
    // A render writes the old marked text over all of them.
    summary.textContent = m("A first article.", "e1:en:summary");
    await Promise.resolve();
    expect([...summary.childNodes]).toEqual([first, br, second]);
    expect([first.data, second.data]).toEqual(["A first article.", "two"]);
    expect([document.getSelection()!.anchorNode, document.getSelection()!.anchorOffset]).toEqual([second, 3]);
    second.data = "two lines";
    summary.dispatchEvent(new Event("input", { bubbles: true }));
    key(summary, { key: "Enter", ctrlKey: true });
    expect(edits(posted).at(-1)).toBe("commit:summary:A first article.\ntwo lines");
  });

  it("keeps the typed text in an unmarked data-aronia region when a render arrives", async () => {
    const { parent, posted } = frame();
    const { intro } = page();
    unmount = mountPreviewOverlay({ session: session(ADMIN) });
    send(fields([{ path: "intro", label: "Intro", multiLine: false }]), parent);
    dbl(intro);
    type(intro, "New intro");
    document.getSelection()!.collapse(intro.firstChild!, 9);
    document.dispatchEvent(new Event("selectionchange"));
    intro.textContent = "Old intro";
    await Promise.resolve();
    expect(intro.textContent).toBe("New intro");
    expect([document.getSelection()!.anchorNode, document.getSelection()!.anchorOffset]).toEqual([intro.firstChild, 9]);
    key(intro, { key: "Enter" });
    expect(edits(posted).at(-1)).toBe("commit:intro:New intro");
  });

  it("keeps the composed words when a render arrives while an input method is composing", async () => {
    const { parent, posted } = frame();
    const { h1 } = page();
    const node = h1.firstChild as Text;
    unmount = mountPreviewOverlay({ session: session(ADMIN) });
    send(fields(), parent);
    dbl(h1);
    h1.dispatchEvent(new Event("compositionstart"));
    node.data = "Hello world ni";
    h1.dispatchEvent(new Event("input", { bubbles: true }));
    h1.textContent = m("Hello world", "e1:en:heading");
    await Promise.resolve();
    expect((h1.firstChild as Text).data).toBe("Hello world");
    (h1.firstChild as Text).data = "Hello world ni";
    h1.dispatchEvent(new Event("compositionend"));
    h1.dispatchEvent(new Event("input", { bubbles: true }));
    key(h1, { key: "Enter" });
    expect(edits(posted).at(-1)).toBe("commit:heading:Hello world ni");
  });

  it("keeps a different render shown when Escape cancels, and remembers that text for patches", async () => {
    const { parent, posted } = frame();
    const { h1 } = page();
    unmount = mountPreviewOverlay({ session: session(ADMIN) });
    send(fields(), parent);
    dbl(h1);
    type(h1, "Hello there");
    h1.textContent = m("Changed elsewhere", "e1:en:heading");
    await Promise.resolve();
    expect(h1.textContent).toBe("Hello there");
    key(h1, { key: "Escape" });
    expect(edits(posted).at(-1)).toBe("cancel:heading:Hello world");
    expect(stegaClean(h1.textContent ?? "")).toBe("Changed elsewhere");
    expect(stegaDecode(h1.textContent ?? "")).toBe("e1:en:heading");
    send({ type: "aronia:patch", version: PREVIEW_PROTOCOL_VERSION, entry: "e1", locale: "en", path: "heading", previous: "Changed elsewhere", value: "Patched" }, parent);
    expect(stegaClean(h1.textContent ?? "")).toBe("Patched");
  });

  it("keeps a different render shown when Enter commits without a change", async () => {
    const { parent, posted } = frame();
    const { h1 } = page();
    unmount = mountPreviewOverlay({ session: session(ADMIN) });
    send(fields(), parent);
    dbl(h1);
    h1.textContent = m("Changed elsewhere", "e1:en:heading");
    await Promise.resolve();
    expect(h1.textContent).toBe("Hello world");
    key(h1, { key: "Enter" });
    expect(edits(posted).at(-1)).toBe("commit:heading:Hello world");
    expect(stegaClean(h1.textContent ?? "")).toBe("Changed elsewhere");
    expect(stegaDecode(h1.textContent ?? "")).toBe("e1:en:heading");
  });

  it("cancels on Escape, putting the start value back", async () => {
    const { parent, posted } = frame();
    const { h1 } = page();
    unmount = mountPreviewOverlay({ session: session(ADMIN) });
    send(fields(), parent);
    dbl(h1);
    await vi.waitFor(() => expect(document.getElementById("aronia-live")!.textContent).toBe("Redigerer Heading"));
    type(h1, "Oops");
    key(h1, { key: "Escape" });
    expect(edits(posted)).toEqual(["start:heading:Hello world", "input:heading:Oops", "cancel:heading:Hello world"]);
    expect(stegaClean(h1.textContent ?? "")).toBe("\n  Hello world\n");
    expect(stegaDecode(h1.textContent ?? "")).toBe("e1:en:heading");
  });

  it("takes Enter as a new line in a multi-line field and commits on Ctrl+Enter, or on a blur", () => {
    const { parent, posted } = frame();
    const { summary, h1 } = page();
    unmount = mountPreviewOverlay({ session: session(ADMIN) });
    send(fields(), parent);
    dbl(summary);
    expect(summary.getAttribute("aria-multiline")).toBe("true");
    type(summary, "A first\nline.");
    expect(key(summary, { key: "Enter" })).toBe(true);
    expect(summary.hasAttribute("contenteditable")).toBe(true);
    key(summary, { key: "Enter", ctrlKey: true });
    expect(edits(posted)).toEqual(["start:summary:A first article.", "input:summary:A first\nline.", "commit:summary:A first\nline."]);
    // A blur commits too.
    dbl(h1);
    type(h1, "Blurred");
    h1.dispatchEvent(new FocusEvent("focusout", { bubbles: true }));
    expect(edits(posted).slice(-2)).toEqual(["input:heading:Blurred", "commit:heading:Blurred"]);
    expect(h1.hasAttribute("contenteditable")).toBe(false);
  });

  it("carries the final value in the commit itself, without an input first (M17-C2: after a blur the admin takes no input)", () => {
    const { parent, posted } = frame();
    const { h1 } = page();
    unmount = mountPreviewOverlay({ session: session(ADMIN) });
    send(fields(), parent);
    dbl(h1);
    type(h1, "Typed");
    // A change the overlay didn't hear as an input (the last keystroke's event still on its way) when the focus leaves.
    (h1.firstChild as Text).data = "Typed last";
    h1.dispatchEvent(new FocusEvent("focusout", { bubbles: true }));
    expect(edits(posted)).toEqual(["start:heading:Hello world", "input:heading:Typed", "commit:heading:Typed last"]);
  });

  it("pastes plain text without marks, on one line in a single-line field", () => {
    const { parent, posted } = frame();
    const { h1 } = page();
    unmount = mountPreviewOverlay({ session: session(ADMIN) });
    send(fields(), parent);
    dbl(h1);
    const range = document.createRange();
    range.selectNodeContents(h1.firstChild!);
    document.getSelection()!.removeAllRanges();
    document.getSelection()!.addRange(range);
    const paste = new Event("paste", { bubbles: true, cancelable: true }) as ClipboardEvent;
    Object.defineProperty(paste, "clipboardData", { value: { getData: (t: string) => (t === "text/plain" ? `Two\nlines ${m("marked", "x1:en:title")}` : "<b>rich</b>") } });
    h1.dispatchEvent(paste);
    expect(paste.defaultPrevented).toBe(true);
    expect(edits(posted).at(-1)).toBe("input:heading:Two lines marked");
  });

  it("follows a link on Enter and doesn't edit its text in place; Alt+Enter focuses its field (M17-C3)", () => {
    const { parent, posted } = frame();
    const { link } = page();
    unmount = mountPreviewOverlay({ session: session(ADMIN) });
    send(fields(), parent);
    link.focus();
    expect(key(link, { key: "Enter" })).toBe(true);
    expect(dbl(link)).toBe(true);
    expect(link.getAttribute("contenteditable")).toBeNull();
    expect(edits(posted)).toEqual([]);
    expect(key(link, { key: "Enter", altKey: true })).toBe(false);
    expect(posted.at(-1)?.data).toMatchObject({ type: "aronia:focus", entry: "e1", path: "heading" });
    expect(link.getAttribute("contenteditable")).toBeNull();
  });

  it("edits a data-aronia element whose only content is its text", () => {
    const { parent, posted } = frame();
    const { intro } = page();
    unmount = mountPreviewOverlay({ session: session(ADMIN) });
    send(fields([{ path: "intro", label: "Intro", multiLine: false }]), parent);
    dbl(intro);
    type(intro, "New intro");
    key(intro, { key: "Enter" });
    expect(edits(posted)).toEqual(["start:intro:Plain intro", "input:intro:New intro", "commit:intro:New intro"]);
    expect(intro.textContent).toBe("New intro");
    expect(intro.getAttribute("data-aronia")).toBe("e1:en:intro");
  });

  it("edits a data-aronia element whose text carries its own mark too (editable() and stega both on)", () => {
    const { parent, posted } = frame();
    document.body.innerHTML = "";
    const h1 = document.createElement("h1");
    h1.setAttribute("data-aronia", "e1:en:heading");
    h1.append(m("Hello world", "e1:en:heading"));
    const other = document.createElement("h2");
    other.setAttribute("data-aronia", "e1:en:heading");
    other.append(m("Hello world", "e1:en:summary"));
    document.body.append(h1, other);
    unmount = mountPreviewOverlay({ session: session(ADMIN) });
    send(fields(), parent);
    dbl(other); // marked with another address than its attribute's
    expect(other.hasAttribute("contenteditable")).toBe(false);
    dbl(h1);
    expect((h1.firstChild as Text).data).toBe("Hello world");
    type(h1, "Hi");
    key(h1, { key: "Enter" });
    expect(edits(posted)).toEqual(["start:heading:Hello world", "input:heading:Hi", "commit:heading:Hi"]);
    expect(stegaDecode(h1.textContent ?? "")).toBe("e1:en:heading");
    expect(stegaClean(h1.textContent ?? "")).toBe("Hi");
  });

  it("leaves regions alone that don't hold exactly the field's text, aren't in the fields, or are another entry's or locale's", () => {
    const { parent, posted } = frame();
    const { h1, byline, author, badged } = page();
    unmount = mountPreviewOverlay({ session: session(ADMIN) });
    // No fields yet: nothing is editable.
    dbl(h1);
    expect(h1.hasAttribute("contenteditable")).toBe(false);
    send(fields([{ path: "summary", label: "Summary", multiLine: true }]), parent);
    dbl(h1); // not in the fields
    send(fields(), parent);
    dbl(byline); // the name inside a longer text
    dbl(badged); // the element holds more than the value
    dbl(author); // another entry's field
    for (const element of [h1, byline, author, badged]) expect(element.hasAttribute("contenteditable")).toBe(false);
    send(fields(undefined, { locale: "nb" }), parent);
    dbl(h1); // another locale
    expect(h1.hasAttribute("contenteditable")).toBe(false);
    // An entry without variants: any locale the page reads.
    send(fields(undefined, { locale: null }), parent);
    dbl(h1);
    expect(h1.hasAttribute("contenteditable")).toBe(true);
    key(h1, { key: "Escape" });
    expect(edits(posted)).toEqual(["start:heading:Hello world", "cancel:heading:Hello world"]);
  });

  it("takes fields only from the admin, and edits nothing standing alone", () => {
    const { parent, posted } = frame();
    const { h1 } = page();
    unmount = mountPreviewOverlay({ session: session(ADMIN) });
    send(fields(), parent, "https://evil.example.net");
    send(fields(), window);
    send({ ...fields(), version: 1 }, parent);
    dbl(h1);
    expect(h1.hasAttribute("contenteditable")).toBe(false);
    unmount();
    unmount = mountPreviewOverlay({ session: session(null) });
    send(fields(), parent);
    dbl(h1);
    expect(h1.hasAttribute("contenteditable")).toBe(false);
    expect(edits(posted)).toEqual([]);
  });

  it("posts a region's focus at once (the admin waits out a double-click for a field the page edits), none for a double-click's second click (M17-C3)", () => {
    const { parent, posted } = frame();
    const { h1, author } = page();
    unmount = mountPreviewOverlay({ session: session(ADMIN) });
    send(fields(), parent);
    const click = (element: Element, detail: number) => element.dispatchEvent(new MouseEvent("click", { bubbles: true, cancelable: true, detail }));
    const focus = () => posted.map((p) => p.data as { type: string; path?: string }).filter((d) => d.type === "aronia:focus").map((d) => d.path);
    click(author, 1);
    click(h1, 1);
    expect(focus()).toEqual(["name", "heading"]);
    // A double-click: its first click's focus (the admin drops it when the edit starts), nothing for the second, an edit.
    click(h1, 1);
    click(h1, 2);
    dbl(h1);
    expect(focus()).toEqual(["name", "heading", "heading"]);
    expect(h1.hasAttribute("contenteditable")).toBe(true);
    expect(edits(posted)).toEqual(["start:heading:Hello world"]);
    key(h1, { key: "Escape" });
  });

  it("keeps patches out of the region being edited, while other places showing the field follow", () => {
    const { parent } = frame();
    const { h1, crumb } = page();
    unmount = mountPreviewOverlay({ session: session(ADMIN) });
    send(fields(), parent);
    dbl(h1);
    type(h1, "Hello there");
    send({ type: "aronia:patch", version: PREVIEW_PROTOCOL_VERSION, entry: "e1", locale: "en", path: "heading", previous: "Hello world", value: "Hello there" }, parent);
    expect(stegaClean(crumb.textContent ?? "")).toBe("Hello there");
    expect(h1.textContent).toBe("Hello there");
    key(h1, { key: "Enter" });
    // The edited node follows the form's patches from here.
    send({ type: "aronia:patch", version: PREVIEW_PROTOCOL_VERSION, entry: "e1", locale: "en", path: "heading", previous: "Hello there", value: "Hello again" }, parent);
    expect(stegaClean(h1.textContent ?? "").trim()).toBe("Hello again");
  });
});

describe("an edit in place the page or the admin moves on from", () => {
  it("ends, cancelled, when aronia:fields no longer offers its field, and goes on while it does", () => {
    const { parent, posted } = frame();
    const { h1 } = page();
    unmount = mountPreviewOverlay({ session: session(ADMIN) });
    send(fields(), parent);
    dbl(h1);
    type(h1, "Hello there");
    // The same field still offered (another field's lease, say): the edit goes on.
    send(fields([{ path: "heading", label: "Heading", multiLine: false }]), parent);
    expect(h1.hasAttribute("contenteditable")).toBe(true);
    // The heading leased by someone else (or read-only, or another entry or locale): cancelled, the start value back.
    send(fields([{ path: "summary", label: "Summary", multiLine: true }]), parent);
    expect(edits(posted)).toEqual(["start:heading:Hello world", "input:heading:Hello there", "cancel:heading:Hello world"]);
    expect(h1.hasAttribute("contenteditable")).toBe(false);
    expect(stegaClean(h1.textContent ?? "")).toBe("\n  Hello world\n");
    // Another locale's fields end it too.
    send(fields(), parent);
    dbl(h1);
    send(fields(undefined, { locale: "nb" }), parent);
    expect(edits(posted).at(-1)).toBe("cancel:heading:Hello world");
  });

  it("ends, cancelled, on a client-side navigation, and a double-click edits again", async () => {
    vi.useFakeTimers();
    const { parent, posted } = frame();
    const { h1 } = page();
    unmount = mountPreviewOverlay({ session: session(ADMIN) });
    send(fields(), parent);
    dbl(h1);
    window.history.pushState(null, "", "/en/elsewhere");
    await vi.advanceTimersByTimeAsync(10);
    expect(edits(posted).at(-1)).toBe("cancel:heading:Hello world");
    expect(h1.hasAttribute("contenteditable")).toBe(false);
    window.history.replaceState(null, "", "/");
    await vi.advanceTimersByTimeAsync(10);
    send(fields(), parent);
    dbl(h1);
    expect(h1.hasAttribute("contenteditable")).toBe(true);
  });

  it("ends, cancelled, when a re-render takes its element off the page, releasing refreshes", async () => {
    vi.useFakeTimers();
    const { parent, posted } = frame();
    const { h1, summary } = page();
    const listeners = new Map<string, () => void>();
    class FakeSource {
      constructor(readonly url: string) {}
      addEventListener(name: string, listener: () => void) {
        listeners.set(name, listener);
      }
      close() {}
    }
    let refreshes = 0;
    const stop = startPreviewBridge({ refresh: () => void refreshes++, debounceMs: 10, EventSource: FakeSource as unknown as typeof EventSource });
    unmount = mountPreviewOverlay({ session: session(ADMIN) });
    send(fields(), parent);
    dbl(h1);
    const fresh = document.createElement("h1");
    fresh.append(m("Hello world", "e1:en:heading"));
    h1.replaceWith(fresh);
    await vi.advanceTimersByTimeAsync(10);
    expect(edits(posted).at(-1)).toBe("cancel:heading:Hello world");
    listeners.get("change")!();
    await vi.advanceTimersByTimeAsync(1000);
    expect(refreshes).toBe(1);
    // Nothing is held: another region edits.
    dbl(summary);
    expect(summary.hasAttribute("contenteditable")).toBe(true);
    stop();
  });
});

describe("refreshes while a region is edited", () => {
  it("holds back the bridge's refresh until the edit ends, then refreshes once", async () => {
    vi.useFakeTimers();
    const listeners = new Map<string, () => void>();
    class FakeSource {
      constructor(readonly url: string) {}
      addEventListener(name: string, listener: () => void) {
        listeners.set(name, listener);
      }
      close() {}
    }
    let refreshes = 0;
    const stop = startPreviewBridge({ refresh: () => void refreshes++, debounceMs: 10, EventSource: FakeSource as unknown as typeof EventSource });
    const release = holdRefreshes(document);
    listeners.get("change")!();
    await vi.advanceTimersByTimeAsync(50);
    listeners.get("change")!();
    await vi.advanceTimersByTimeAsync(50);
    expect(refreshes).toBe(0);
    release();
    // The commit's own change, a moment later, is the same refresh.
    await vi.advanceTimersByTimeAsync(100);
    listeners.get("change")!();
    await vi.advanceTimersByTimeAsync(500);
    expect(refreshes).toBe(1);
    // Nothing held: a refresh as before.
    listeners.get("change")!();
    await vi.advanceTimersByTimeAsync(20);
    expect(refreshes).toBe(2);
    stop();
  });

  it("holds while the overlay edits a region", async () => {
    vi.useFakeTimers();
    const { parent } = frame();
    const { h1 } = page();
    const listeners = new Map<string, () => void>();
    class FakeSource {
      constructor(readonly url: string) {}
      addEventListener(name: string, listener: () => void) {
        listeners.set(name, listener);
      }
      close() {}
    }
    let refreshes = 0;
    const stop = startPreviewBridge({ refresh: () => void refreshes++, debounceMs: 10, EventSource: FakeSource as unknown as typeof EventSource });
    unmount = mountPreviewOverlay({ session: session(ADMIN) });
    send(fields(), parent);
    dbl(h1);
    listeners.get("change")!();
    await vi.advanceTimersByTimeAsync(100);
    expect(refreshes).toBe(0);
    key(h1, { key: "Enter" });
    await vi.advanceTimersByTimeAsync(1000);
    expect(refreshes).toBe(1);
    stop();
  });
});
