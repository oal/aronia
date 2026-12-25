// @vitest-environment happy-dom
// Field hints in preview (docs/spec/07-frontend.md#field-hints): a hint is an editable region of its field (a click
// focuses the field, a plain-text hint edits in place from ""); a patch hides it for a value and restores it when
// cleared; and comparison and static frames hide hints with their own sheet.
import { afterEach, describe, expect, it } from "vitest";
import {
  PREVIEW_PROTOCOL_VERSION,
  bootstrapScript,
  mountPreviewOverlay,
  readSlotState,
  type PreviewSession,
} from "../src/index.js";

const ADMIN = "https://cms.example.com";
const session = (adminOrigin: string | null): PreviewSession => ({ kind: "preview", site: "main", changesets: [], shared: true, expiresAt: null, adminOrigin });
let unmount: (() => void) | null = null;
afterEach(() => {
  unmount?.();
  unmount = null;
  document.body.innerHTML = "";
  sessionStorage.clear();
  Object.defineProperty(window, "parent", { configurable: true, get: () => window });
});

function frame() {
  const posted: { data: unknown; origin: string }[] = [];
  const parent = { postMessage: (data: unknown, origin: string) => posted.push({ data, origin }) };
  Object.defineProperty(window, "parent", { configurable: true, get: () => parent });
  return { parent, posted };
}

const send = (data: unknown, source: unknown, origin = ADMIN) => window.dispatchEvent(new MessageEvent("message", { data, origin, source: source as Window }));
const fields = (editable = [{ path: "heading", label: "Heading", multiLine: false }]) => ({
  type: "aronia:fields",
  version: PREVIEW_PROTOCOL_VERSION,
  entry: "e1",
  locale: "en",
  editable,
  messages: { start: "Editing {label}", startMultiLine: "Editing {label}", commit: "{label} changed", cancel: "Cancelled" },
});
const edits = (posted: { data: unknown }[]) =>
  posted.map((p) => p.data as { type: string; phase?: string; value?: string; path?: string }).filter((d) => d.type === "aronia:edit").map((d) => `${d.phase}:${d.path}:${d.value}`);
const key = (element: Element, init: KeyboardEventInit) => element.dispatchEvent(new KeyboardEvent("keydown", { bubbles: true, cancelable: true, ...init }));
const dbl = (element: Element) => element.dispatchEvent(new MouseEvent("dblclick", { bubbles: true, cancelable: true, clientX: 10, clientY: 10 }));
const click = (element: Element) => element.dispatchEvent(new MouseEvent("click", { bubbles: true, cancelable: true, detail: 1 }));
const type = (element: Element, text: string) => {
  (element.firstChild as Text).data = text;
  element.dispatchEvent(new Event("input", { bubbles: true }));
};

function addHint(path = "heading", text = "Give it a heading", address = `e1:en:${path}`, kind = "text") {
  document.body.innerHTML = "";
  const hint = document.createElement("span");
  hint.className = "aronia-hint";
  hint.setAttribute("data-aronia", address);
  hint.setAttribute("data-aronia-hint", "");
  hint.setAttribute("data-kind", kind);
  hint.setAttribute("role", "note");
  hint.setAttribute("aria-label", `Heading: ${text}`);
  hint.textContent = text;
  document.body.appendChild(hint);
  return hint;
}

function isHint(element: Element) {
  return ["class", "data-aronia", "data-aronia-hint", "data-kind", "role", "aria-label"].map((name) => element.getAttribute(name));
}

describe("a hint in the overlay", () => {
  it("focuses its field when clicked and edits a plain text field in place from empty", () => {
    const { parent, posted } = frame();
    const hint = addHint();
    unmount = mountPreviewOverlay({ session: session(ADMIN) });
    send(fields(), parent);
    click(hint);
    expect(posted.at(-1)?.data).toMatchObject({ type: "aronia:focus", entry: "e1", locale: "en", path: "heading" });

    const before = isHint(hint);
    dbl(hint);
    expect(hint.getAttribute("contenteditable")).toMatch(/plaintext-only|true/);
    expect(hint.hasAttribute("data-aronia-editing")).toBe(true);
    expect(hint.textContent).toBe("");
    type(hint, "Hello");
    key(hint, { key: "Enter" });
    // The placeholder text is never the edit's value: start and input carry the typed value only.
    expect(edits(posted)).toEqual(["start:heading:", "input:heading:Hello", "commit:heading:Hello"]);
    expect(hint.textContent).toBe("Hello");
    expect(hint.getAttribute("data-aronia")).toBe("e1:en:heading");
    // The hint's presentation is gone once a value is there; its address remains for editing the value.
    expect(hint.hasAttribute("data-aronia-hint")).toBe(false);
    expect(hint.hasAttribute("data-kind")).toBe(false);
    expect(hint.hasAttribute("class")).toBe(false);
    expect(hint.hasAttribute("role")).toBe(false);
    expect(hint.hasAttribute("aria-label")).toBe(false);
    expect(hint.hasAttribute("data-aronia-editing")).toBe(false);
    expect(before[0]).toBe("aronia-hint");
  });

  it("cancels or commits empty back to the hint, and never sends its text as a value", () => {
    const { parent, posted } = frame();
    const hint = addHint();
    unmount = mountPreviewOverlay({ session: session(ADMIN) });
    send(fields(), parent);
    const before = isHint(hint);
    dbl(hint);
    type(hint, "Oops");
    key(hint, { key: "Escape" });
    expect(edits(posted)).toEqual(["start:heading:", "input:heading:Oops", "cancel:heading:"]);
    expect(hint.textContent).toBe("Give it a heading");
    expect(isHint(hint)).toEqual(before);
    expect(hint.hasAttribute("contenteditable")).toBe(false);
    expect(document.activeElement).not.toBe(hint);

    // Enter without typing also leaves the hint as it was.
    posted.length = 0;
    dbl(hint);
    key(hint, { key: "Enter" });
    expect(edits(posted)).toEqual(["start:heading:", "commit:heading:"]);
    expect(hint.textContent).toBe("Give it a heading");
    expect(isHint(hint)).toEqual(before);
  });

  it("hides for a typed value and restores when the form clears it again", () => {
    const { parent } = frame();
    const hint = addHint();
    const before = isHint(hint);
    unmount = mountPreviewOverlay({ session: session(ADMIN) });
    send(fields(), parent);
    send({ type: "aronia:patch", version: PREVIEW_PROTOCOL_VERSION, entry: "e1", locale: "en", path: "heading", previous: "", value: "Hi" }, parent);
    expect(hint.textContent).toBe("Hi");
    expect(hint.hasAttribute("data-aronia-hint")).toBe(false);
    expect(hint.hasAttribute("class")).toBe(false);
    send({ type: "aronia:patch", version: PREVIEW_PROTOCOL_VERSION, entry: "e1", locale: "en", path: "heading", previous: "Hi", value: "Hi there" }, parent);
    expect(hint.textContent).toBe("Hi there");
    send({ type: "aronia:patch", version: PREVIEW_PROTOCOL_VERSION, entry: "e1", locale: "en", path: "heading", previous: "Hi there", value: "" }, parent);
    expect(hint.textContent).toBe("Give it a heading");
    expect(isHint(hint)).toEqual(before);
    // Typing again hides it again from "". An empty patch on the hint itself isn't a value.
    send({ type: "aronia:patch", version: PREVIEW_PROTOCOL_VERSION, entry: "e1", locale: "en", path: "heading", previous: "Hi there", value: "Old" }, parent);
    expect(isHint(hint)).toEqual(before);
    send({ type: "aronia:patch", version: PREVIEW_PROTOCOL_VERSION, entry: "e1", locale: "en", path: "heading", previous: "", value: "Again" }, parent);
    expect(hint.textContent).toBe("Again");
    expect(hint.hasAttribute("data-aronia-hint")).toBe(false);
  });

  it("keeps a hint when a patch types nothing, and never patches rich-text, asset or component hints as text", () => {
    const { parent } = frame();
    unmount = mountPreviewOverlay({ session: session(ADMIN) });
    send(fields([
      { path: "heading", label: "Heading", multiLine: false },
      { path: "body", label: "Body", multiLine: false },
      { path: "hero", label: "Hero", multiLine: false },
      { path: "sections", label: "Sections", multiLine: false },
    ]), parent);
    for (const [path, text, kind] of [
      ["body", "Write the story", "richText"],
      ["hero", "Add a picture", "asset"],
      ["sections", "Add a section", "components"],
    ]) {
      const hint = addHint(path, text, `e1:en:${path}`, kind);
      const before = isHint(hint);
      send({ type: "aronia:patch", version: PREVIEW_PROTOCOL_VERSION, entry: "e1", locale: "en", path, previous: "", value: "Typed" }, parent);
      expect(hint.textContent).toBe(text);
      expect(isHint(hint)).toEqual(before);
    }
    const textHint = addHint("heading", "Give it a heading");
    const before = isHint(textHint);
    send({ type: "aronia:patch", version: PREVIEW_PROTOCOL_VERSION, entry: "e1", locale: "en", path: "heading", previous: "", value: "" }, parent);
    expect(textHint.textContent).toBe("Give it a heading");
    expect(isHint(textHint)).toEqual(before);
  });

  it("keeps the hint through an in-place edit then a patch clear", () => {
    const { parent } = frame();
    const hint = addHint();
    unmount = mountPreviewOverlay({ session: session(ADMIN) });
    send(fields(), parent);
    const before = isHint(hint);
    dbl(hint);
    type(hint, "Saved");
    key(hint, { key: "Enter" });
    expect(hint.textContent).toBe("Saved");
    expect(hint.hasAttribute("data-aronia-hint")).toBe(false);
    send({ type: "aronia:patch", version: PREVIEW_PROTOCOL_VERSION, entry: "e1", locale: "en", path: "heading", previous: "Saved", value: "" }, parent);
    expect(hint.textContent).toBe("Give it a heading");
    expect(isHint(hint)).toEqual(before);
  });
});

describe("hints in static and comparison frames", () => {
  const state = (extra: object) => JSON.stringify({ slot: "SlotA1234", secure: false, locale: null, ...extra });

  it("a static frame hides hints in its own sheet until unmounted", () => {
    sessionStorage.setItem("aronia:preview", state({ static: true }));
    const hint = addHint();
    unmount = mountPreviewOverlay({ session: session(ADMIN) });
    expect(document.documentElement.hasAttribute("data-aronia-static")).toBe(false);
    const sheet = [...document.head.querySelectorAll("style")].map((s) => s.textContent ?? "").join("\n");
    expect(sheet).toBe(".aronia-hint{display:none!important}");
    expect(document.getElementById("aronia-preview-badge")).toBeNull();
    expect(document.getElementById("aronia-regions")).toBeNull();
    expect(hint.isConnected).toBe(true);
    unmount();
    unmount = null;
    expect([...document.head.querySelectorAll("style")]).toHaveLength(0);
  });

  it("a comparison frame marks the document and hides hints in the overlay's sheet, and still opens no stream", () => {
    sessionStorage.setItem("aronia:preview", state({ compare: true }));
    expect(readSlotState(window)?.compare).toBe(true);
    addHint();
    let opened = 0;
    class NotOpening {
      constructor() {
        opened++;
      }
      addEventListener() {}
      close() {}
    }
    unmount = mountPreviewOverlay({ session: session(ADMIN) });
    expect(document.documentElement.hasAttribute("data-aronia-compare")).toBe(true);
    const sheet = [...document.head.querySelectorAll("style")].map((s) => s.textContent ?? "").join("\n");
    expect(sheet).toContain("html[data-aronia-compare] .aronia-hint{display:none!important}");
    expect(sheet).toContain(".aronia-hint{display:inline-block;max-width:100%}");
    expect(sheet).toContain(".aronia-hint[data-kind=asset],.aronia-hint[data-kind=components]{display:flex");
    expect(sheet).toContain(".aronia-hint:not([data-aronia-editing])");
    expect(sheet).toContain("color:var(--aronia-hint-color,currentColor)");
    expect(sheet).toContain("text-decoration:underline dashed");
    expect(sheet).toContain("-webkit-user-select:none;user-select:none");
    expect(sheet).not.toContain(":not([data-aronia-editing]){display:inline-block");
    expect(sheet).not.toContain("data-aronia-static");
    expect(sheet).not.toContain("70%");
    expect(opened).toBe(0);
    unmount();
    unmount = null;
    expect(document.documentElement.hasAttribute("data-aronia-compare")).toBe(false);
  });

  it("the bootstrap keeps compare=1 in the slot state beside static=1", () => {
    const stored: string[] = [];
    const run = (hash: string) => {
      const doc = {
        body: { textContent: "", appendChild: () => {} },
        createElement: (tag: string) =>
          tag === "form" ? { appendChild: () => {}, submit: () => {} } : {},
      };
      const frame = { name: "" };
      const script = bootstrapScript();
      new Function("location", "history", "sessionStorage", "document", "crypto", "URLSearchParams", "window", script)(
        { hash, pathname: "/__aronia/preview", search: "?path=/" },
        { replaceState: () => {} },
        { setItem: (_: string, v: string) => stored.push(v) },
        doc,
        globalThis.crypto,
        URLSearchParams,
        frame,
      );
      return JSON.parse(stored.at(-1)!) as { slot?: string; static?: boolean; compare?: boolean };
    };
    const own = run("#token=arp_abcdefghijklmnop");
    expect(own.slot).toMatch(/^[A-Za-z0-9]{16}$/);
    expect(own.compare).toBeUndefined();
    expect(own.static).toBeUndefined();
    expect(run("#token=arp_abcdefghijklmnop&compare=1").compare).toBe(true);
    expect(run("#token=arp_abcdefghijklmnop&slot=SlotA1234&compare=1").compare).toBe(true);
    expect(run("#token=arp_abcdefghijklmnop&slot=SlotA1234&compare=1").static).toBeUndefined();
    expect(run("#token=arp_abcdefghijklmnop&slot=SlotA1234&static=1").static).toBe(true);
    expect(run("#token=arp_abcdefghijklmnop&slot=SlotA1234&static=1&compare=1").static).toBe(true);
    expect(run("#token=arp_abcdefghijklmnop&slot=SlotA1234").compare).toBeUndefined();
  });
});
