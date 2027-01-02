// @vitest-environment happy-dom
// The visual-editing overlay inside the admin's preview pane (docs/spec/07-frontend.md#visual-editing): it posts
// `aronia:focus` (with the protocol's version) to the admin's origin the session names, never to a referrer, and takes
// `aronia:highlight` from that origin and the framing window only.
import { afterEach, describe, expect, it, vi } from "vitest";
import { PREVIEW_PROTOCOL_VERSION, claimPreviewSlot, mountPreviewOverlay, pathWithin, readHighlight, startPreviewBridge, type PreviewSession } from "../src/index.js";
import { stegaEncode } from "../src/stega.js";

const ADMIN = "https://cms.example.com";
const session = (adminOrigin: string | null): PreviewSession => ({ kind: "preview", site: "main", changesets: [], shared: true, expiresAt: null, adminOrigin });

/** A parent window: the page is framed in it, and what it is sent is recorded. */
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

function page() {
  document.body.innerHTML = `
    <h1 data-aronia="e1:en:heading">Hello</h1>
    <p data-aronia="e1:en:summary">Summary</p>
    <section data-aronia="e1:en:sections[k:a]"><h2 data-aronia="e1:en:sections[k:a].headline">One</h2></section>
    <p data-aronia="e2:en:bio">Other entry</p>`;
}

const click = (selector: string) => document.querySelector(selector)!.dispatchEvent(new MouseEvent("click", { bubbles: true, cancelable: true }));
const send = (data: unknown, origin: string, source: unknown) => window.dispatchEvent(new MessageEvent("message", { data, origin, source: source as Window }));
const highlighted = () => [...document.querySelectorAll(".aronia-highlight")].map((e) => e.getAttribute("data-aronia"));

describe("the overlay in the admin's pane", () => {
  it("says it is ready and posts aronia:focus with the protocol's version to the session's admin origin only", () => {
    const { posted } = frame();
    page();
    unmount = mountPreviewOverlay({ session: session(ADMIN) });
    expect(posted).toEqual([{ data: { type: "aronia:ready", version: PREVIEW_PROTOCOL_VERSION, path: "/", features: ["stega", "patch", "edit", "point", "open", "compare", "blocks", "browse", "offer", "comments"] }, origin: ADMIN }]);
    click('[data-aronia="e1:en:sections[k:a].headline"]');
    expect(posted[1]).toEqual({ data: { type: "aronia:focus", version: 2, entry: "e1", locale: "en", path: "sections[k:a].headline" }, origin: ADMIN });
  });

  it("lets a disclosure in a region open and close, and still focuses its field", () => {
    const { posted } = frame();
    document.body.innerHTML = `<details data-aronia="e1:en:items[k:a]"><summary data-aronia="e1:en:items[k:a].question">Q</summary><p>A</p></details>`;
    unmount = mountPreviewOverlay({ session: session(ADMIN) });
    const summary = document.querySelector("summary")!;
    const opened = summary.dispatchEvent(new MouseEvent("click", { bubbles: true, cancelable: true }));
    expect(opened).toBe(true);
    expect(posted.at(-1)?.data).toMatchObject({ type: "aronia:focus", path: "items[k:a].question" });
  });

  it("follows a link in a region on a plain click, and Alt-click focuses its field instead (M17-C3)", () => {
    const { posted } = frame();
    document.body.innerHTML = `<div data-aronia="e1:en:body"><p>Read the <a href="/news">news</a>, or <b>more</b>.</p></div><nav><a href="/about">${stegaEncode("About", "m1:en:items[k:x].label")}</a></nav><button data-aronia="e1:en:cta">Buy</button>`;
    unmount = mountPreviewOverlay({ session: session(ADMIN) });
    // The page's own handler sees whether the overlay let the click through, then stops the test's navigation.
    const seen: boolean[] = [];
    const record = (event: Event) => {
      seen.push(event.defaultPrevented);
      event.preventDefault();
    };
    document.addEventListener("click", record);
    const plain = (selector: string, init: MouseEventInit = {}) => document.querySelector(selector)!.dispatchEvent(new MouseEvent("click", { bubbles: true, cancelable: true, ...init }));
    const before = posted.length;
    plain('a[href="/news"]');
    plain('a[href="/about"]');
    expect(seen).toEqual([false, false]);
    expect(posted.length).toBe(before);
    // Text beside the link still focuses the region's field; a button in a region still doesn't act.
    // (The overlay takes those clicks itself: the page's handler never sees them.)
    plain("b");
    expect(posted.at(-1)?.data).toMatchObject({ type: "aronia:focus", path: "body" });
    expect(plain("button")).toBe(false);
    // Alt-click: the field, not the link (attributed and found from a mark alike).
    expect(plain('a[href="/news"]', { altKey: true })).toBe(false);
    expect(posted.at(-1)?.data).toMatchObject({ type: "aronia:focus", path: "body" });
    expect(plain('a[href="/about"]', { altKey: true })).toBe(false);
    expect(posted.at(-1)?.data).toMatchObject({ type: "aronia:focus", entry: "m1", path: "items[k:x].label" });
    expect(seen).toEqual([false, false]);
    document.removeEventListener("click", record);
  });

  it("shows a hint beside a link that holds a field, in the admin's words, and the region's outline only with Alt (M17-C3)", () => {
    const { parent } = frame();
    document.body.innerHTML = `<div data-aronia="e1:en:body"><p>Read the <a href="/news">news</a>.</p></div><a href="/plain">plain</a>`;
    unmount = mountPreviewOverlay({ session: session(ADMIN) });
    send({ type: "aronia:fields", version: 2, entry: "e1", locale: "en", editable: [], messages: { linkHint: "Option-click to open its field" } }, ADMIN, parent);
    const hint = document.querySelector<HTMLElement>("#aronia-regions > .aronia-link-hint")!;
    const move = (selector: string, init: MouseEventInit = {}) => document.querySelector(selector)!.dispatchEvent(new MouseEvent("mousemove", { bubbles: true, ...init }));
    move('a[href="/news"]');
    expect(hint.hasAttribute("data-on")).toBe(true);
    expect(hint.textContent).toBe("Option-click to open its field");
    expect(document.documentElement.hasAttribute("data-aronia-link-hover")).toBe(true);
    // Alt held: the region shows (as for a click on it), the hint goes.
    document.dispatchEvent(new KeyboardEvent("keydown", { key: "Alt", altKey: true, bubbles: true }));
    expect(hint.hasAttribute("data-on")).toBe(false);
    expect(document.documentElement.hasAttribute("data-aronia-link-hover")).toBe(false);
    document.dispatchEvent(new KeyboardEvent("keyup", { key: "Alt", bubbles: true }));
    expect(hint.hasAttribute("data-on")).toBe(true);
    // A link that holds no field gets no hint, and Alt-click there is taken (no download of the linked page).
    move('a[href="/plain"]');
    expect(hint.hasAttribute("data-on")).toBe(false);
    expect(document.querySelector('a[href="/plain"]')!.dispatchEvent(new MouseEvent("click", { bubbles: true, cancelable: true, altKey: true }))).toBe(false);
  });

  it("drops the link's hint when a re-render takes the link away under a resting pointer (M17-C3)", async () => {
    vi.useFakeTimers();
    const { parent } = frame();
    document.body.innerHTML = `<main><div data-aronia="e1:en:body"><p>Read the <a href="/news">news</a>.</p></div></main>`;
    unmount = mountPreviewOverlay({ session: session(ADMIN) });
    send({ type: "aronia:fields", version: 2, entry: "e1", locale: "en", editable: [] }, ADMIN, parent);
    const hint = document.querySelector<HTMLElement>("#aronia-regions > .aronia-link-hint")!;
    document.querySelector('a[href="/news"]')!.dispatchEvent(new MouseEvent("mousemove", { bubbles: true }));
    expect(hint.hasAttribute("data-on")).toBe(true);
    // The page renders anew (a refresh, a client-side navigation): the link is gone.
    document.querySelector("main")!.innerHTML = "<p>Another page.</p>";
    await vi.advanceTimersByTimeAsync(50);
    expect(hint.hasAttribute("data-on")).toBe(false);
    expect(document.documentElement.hasAttribute("data-aronia-link-hover")).toBe(false);
    vi.useRealTimers();
  });

  it("posts nothing without an admin origin the session confirmed, whatever the referrer says", () => {
    const { posted } = frame();
    Object.defineProperty(document, "referrer", { configurable: true, get: () => "https://evil.example.net/" });
    page();
    unmount = mountPreviewOverlay({ session: session(null) });
    click('[data-aronia="e1:en:heading"]');
    expect(posted).toEqual([]);
    Object.defineProperty(document, "referrer", { configurable: true, get: () => "" });
  });

  it("outlines a field's regions on aronia:highlight from the admin, and ignores other origins, windows and versions", () => {
    const { parent } = frame();
    page();
    unmount = mountPreviewOverlay({ session: session(ADMIN) });
    send({ type: "aronia:highlight", version: 2, entry: "e1", path: "heading" }, "https://evil.example.net", parent);
    send({ type: "aronia:highlight", version: 2, entry: "e1", path: "heading" }, ADMIN, window);
    send({ type: "aronia:highlight", version: 1, entry: "e1", path: "heading" }, ADMIN, parent);
    expect(highlighted()).toEqual([]);
    send({ type: "aronia:highlight", version: 2, entry: "e1", path: "heading" }, ADMIN, parent);
    expect(highlighted()).toEqual(["e1:en:heading"]);
    // A list's regions, its items' included.
    send({ type: "aronia:highlight", version: 2, entry: "e1", path: "sections" }, ADMIN, parent);
    expect(highlighted()).toEqual(["e1:en:sections[k:a]", "e1:en:sections[k:a].headline"]);
    // A field without a region of its own: the closest region it is inside.
    send({ type: "aronia:highlight", version: 2, entry: "e1", path: "sections[k:a].text" }, ADMIN, parent);
    expect(highlighted()).toEqual(["e1:en:sections[k:a]"]);
    // The whole entry, then nothing.
    send({ type: "aronia:highlight", version: 2, entry: "e2" }, ADMIN, parent);
    expect(highlighted()).toEqual(["e2:en:bio"]);
    send({ type: "aronia:highlight", version: 2, entry: null }, ADMIN, parent);
    expect(highlighted()).toEqual([]);
  });

  it("keeps the outline when the page renders anew", async () => {
    const { parent } = frame();
    page();
    unmount = mountPreviewOverlay({ session: session(ADMIN) });
    send({ type: "aronia:highlight", version: 2, entry: "e1", path: "summary" }, ADMIN, parent);
    document.querySelector('[data-aronia="e1:en:summary"]')!.replaceWith(Object.assign(document.createElement("p"), { textContent: "New" }));
    const fresh = document.createElement("p");
    fresh.setAttribute("data-aronia", "e1:en:summary");
    document.body.append(fresh);
    await vi.waitFor(() => expect(highlighted()).toEqual(["e1:en:summary"]));
  });

  it("reads paths and messages strictly", () => {
    expect(pathWithin("sections[k:a].headline", "sections")).toBe(true);
    expect(pathWithin("sections[k:a].headline", "sections[k:a]")).toBe(true);
    expect(pathWithin("sectionsExtra", "sections")).toBe(false);
    expect(readHighlight({ type: "aronia:highlight", version: 2, entry: 3 })).toBeNull();
    expect(readHighlight({ type: "aronia:highlight", entry: "e1" })).toBeNull();
    expect(readHighlight({ type: "aronia:highlight", version: 2, entry: "e1", path: "a" })).toEqual({ type: "aronia:highlight", version: 2, entry: "e1", path: "a" });
  });
});

describe("where regions show on hover", () => {
  const mark = () => document.documentElement.getAttribute("data-aronia-overlay");
  const key = (type: "keydown" | "keyup", altKey: boolean) => document.dispatchEvent(new KeyboardEvent(type, { key: "Alt", altKey, bubbles: true }));

  it("shows them in the admin's pane", () => {
    frame();
    page();
    unmount = mountPreviewOverlay({ session: session(ADMIN) });
    expect(mark()).toBe("linked");
    key("keyup", false);
    expect(mark()).toBe("linked");
    unmount();
    unmount = null;
    expect(mark()).toBeNull();
  });

  it("styles them in a cascade layer from custom properties a site sets, the innermost region only", () => {
    page();
    unmount = mountPreviewOverlay({ session: session(ADMIN) });
    const css = [...document.head.querySelectorAll("style")].map((s) => s.textContent ?? "").join("");
    expect(css.startsWith("@layer aronia{")).toBe(true);
    for (const name of ["--aronia-region-color", "--aronia-region-width", "--aronia-region-style", "--aronia-region-offset", "--aronia-region-fade-in", "--aronia-region-fade-out", "--aronia-region-delay", "--aronia-region-group-strength", "--aronia-highlight-fill"]) expect(css).toContain(name);
    expect(css).toContain(":hover:not(:has([data-aronia]:hover))");
    expect(css).toContain("prefers-reduced-motion:reduce");
    // A site's `a { color }` is for its own background: the badge's link keeps its colour.
    expect(css).toContain("#aronia-preview-badge a{color:#8ab4f8!important}");
    // Transitions wait for the page to settle, so nothing fades out on load.
    expect(css).toContain("[data-aronia-settled] [data-aronia]{transition:");
  });

  it("marks the page settled a moment after mounting, and unmarks it on unmount", async () => {
    frame();
    page();
    unmount = mountPreviewOverlay({ session: session(ADMIN) });
    expect(document.documentElement.hasAttribute("data-aronia-settled")).toBe(false);
    await vi.waitFor(() => expect(document.documentElement.hasAttribute("data-aronia-settled")).toBe(true));
    unmount();
    unmount = null;
    expect(document.documentElement.hasAttribute("data-aronia-settled")).toBe(false);
  });

  it("standing alone, shows them only while Alt is held", () => {
    page();
    unmount = mountPreviewOverlay({ session: session(ADMIN) });
    expect(mark()).toBeNull();
    key("keydown", true);
    expect(mark()).toBe("alt");
    key("keyup", false);
    expect(mark()).toBeNull();
    key("keydown", true);
    window.dispatchEvent(new Event("blur"));
    expect(mark()).toBeNull();
  });

  it("shows the badge with its Exit standing alone, and none in the admin's frame", () => {
    page();
    unmount = mountPreviewOverlay({ session: session(ADMIN) });
    expect(document.querySelector<HTMLAnchorElement>("#aronia-preview-badge a")!.getAttribute("href")).toBe("/__aronia/preview/exit?path=%2F");
    unmount();
    expect(document.querySelector("#aronia-preview-badge")).toBeNull();
    frame();
    unmount = mountPreviewOverlay({ session: session(ADMIN) });
    expect(document.querySelector("#aronia-preview-badge")).toBeNull();
  });
});

describe("the frame's slot and its page (M14-A)", () => {
  afterEach(() => {
    sessionStorage.clear();
    document.cookie = "aronia_preview_slot=; Path=/; Max-Age=0";
    history.replaceState(null, "", "/");
  });

  const selector = () => /(?:^|; )aronia_preview_slot=([^;]*)/.exec(document.cookie)?.[1] ?? null;

  it("points the selector at the tab's slot on mount and on every interaction, a refresh's requests name it, and the exit link names it", async () => {
    frame();
    page();
    sessionStorage.setItem("aronia:preview", JSON.stringify({ slot: "SlotA1234", secure: false }));
    const sent: (string | null)[] = [];
    const network = window.fetch;
    window.fetch = (async (_input: RequestInfo | URL, init?: RequestInit) => {
      sent.push(new Headers(init?.headers).get("aronia-preview-slot"));
      return new Response("");
    }) as typeof fetch;
    unmount = mountPreviewOverlay({ session: session(ADMIN) });
    expect(selector()).toBe("SlotA1234");
    // Another tab (same jar) points it elsewhere; a click in this frame takes it back before its request goes.
    document.cookie = "aronia_preview_slot=SlotB5678; Path=/";
    document.querySelector("p")!.dispatchEvent(new PointerEvent("pointerdown", { bubbles: true }));
    expect(selector()).toBe("SlotA1234");
    // In the admin's frame the admin shows the layer and its own way out: no badge, so no second Exit.
    expect(document.querySelector("#aronia-preview-badge")).toBeNull();
    // The bridge names the slot in its stream, and a refresh's fetches name it in a header.
    let url = "";
    const listeners = new Map<string, () => void>();
    class FakeSource {
      constructor(u: string) {
        url = u;
      }
      addEventListener(name: string, listener: () => void) {
        listeners.set(name, listener);
      }
      close() {}
    }
    const stop = startPreviewBridge({ refresh: () => void window.fetch("/_serverFn/x"), debounceMs: 1, EventSource: FakeSource as unknown as typeof EventSource });
    expect(url).toBe("/__aronia/preview/stream?slot=SlotA1234");
    document.cookie = "aronia_preview_slot=SlotB5678; Path=/";
    listeners.get("change")!();
    await vi.waitFor(() => expect(sent).toEqual(["SlotA1234"]));
    stop();
    unmount?.();
    unmount = null;
    window.fetch = network;
  });

  it("clears the selector in a tab without a slot (a preview opened in a new tab)", () => {
    sessionStorage.setItem("aronia:preview", JSON.stringify({ slot: null, secure: false }));
    document.cookie = "aronia_preview_slot=SlotB5678; Path=/";
    expect(claimPreviewSlot(document)).toBeNull();
    // Expired (happy-dom keeps it empty; browsers drop it): it names no slot either way.
    expect(selector() ?? "").toBe("");
    // Nothing left by a bootstrap: the selector is left as it is.
    sessionStorage.clear();
    document.cookie = "aronia_preview_slot=SlotB5678; Path=/";
    expect(claimPreviewSlot(document)).toBeNull();
    expect(selector()).toBe("SlotB5678");
  });

  it("says aronia:ready again after a client-side navigation, once per page", async () => {
    const { posted } = frame();
    page();
    unmount = mountPreviewOverlay({ session: session(ADMIN) });
    history.pushState(null, "", "/en/news?page=2");
    await vi.waitFor(() => expect(posted.at(-1)).toEqual({ data: { type: "aronia:ready", version: 2, path: "/en/news?page=2", features: ["stega", "patch", "edit", "point", "open", "compare", "blocks", "browse", "offer", "comments"] }, origin: ADMIN }));
    history.replaceState(null, "", "/en/news?page=2");
    history.pushState(null, "", "/en/about");
    await vi.waitFor(() => expect(posted.filter((p) => (p.data as { type: string }).type === "aronia:ready").map((p) => (p.data as { path: string }).path)).toEqual(["/", "/en/news?page=2", "/en/about"]));
    expect(document.querySelector("#aronia-preview-badge")).toBeNull();
  });
});
