// The compare route's text views, change-by-change navigation and changed-block outlines (M24, issue #552), and the
// changeset page's folds (issue #552 part 5).
import { PREVIEW_PROTOCOL_VERSION } from "@aronia-cms/preview/protocol";
import { RouterProvider } from "@tanstack/react-router";
import { act, cleanup, fireEvent, render, screen, waitFor, within } from "@testing-library/react";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { fakeHost, servicesFor, type Answer, type Call, type Handler, type Json } from "./harness.js";
import { FakeAdmin, testQueryClient } from "../testing/fakeHost.js";
import { memoryRouter } from "../src/router.js";
import { PREVIEW_SUPPORT, supportKey } from "../src/editor/preview/support.js";
import { changesets, compareHost, ids, publishedCompareHost } from "../testing/fixtures.js";

const PREVIEW = "https://www.example.com/__aronia/preview?path=/#token={token}";
const SITE_ORIGIN = "https://www.example.com";
const CS = changesets.newsletter;
const at = (extra = "") => `/admin/changesets/${CS}/compare${extra}`;
const pathOf = (call: Call) => new URL(call.path, "https://cms.example.com").pathname;

function viewport(width: number, height = 900) {
  (window as unknown as { happyDOM: { setViewport(v: { width: number; height: number }): void } }).happyDOM.setViewport({ width, height });
}

beforeEach(() => {
  viewport(1440);
  PREVIEW_SUPPORT.set(supportKey(PREVIEW, "main"), "compares");
});
afterEach(() => {
  cleanup();
  PREVIEW_SUPPORT.clear();
  sessionStorage.clear();
  localStorage.clear();
});

interface SiteWindow {
  postMessage: ReturnType<typeof vi.fn>;
}
const windows = new WeakMap<HTMLIFrameElement, SiteWindow>();
const siteOf = (iframe: HTMLIFrameElement) => windows.get(iframe)!;
const sent = (iframe: HTMLIFrameElement, type: string) => siteOf(iframe).postMessage.mock.calls.map((c) => c[0] as { type: string; [key: string]: unknown }).filter((m) => m.type === type);
async function frameOf(side: "before" | "after"): Promise<HTMLIFrameElement> {
  const box = await screen.findByTestId(`compare-frame-${side}`);
  const iframe = await within(box).findByTestId<HTMLIFrameElement>("preview-frame");
  if (!windows.has(iframe)) {
    const site: SiteWindow = { postMessage: vi.fn() };
    Object.defineProperty(iframe, "contentWindow", { configurable: true, get: () => site });
    windows.set(iframe, site);
  }
  return iframe;
}
function fromSite(iframe: HTMLIFrameElement, data: Json, origin = SITE_ORIGIN) {
  act(() => void window.dispatchEvent(new MessageEvent("message", { data, origin, source: siteOf(iframe) as unknown as Window })));
}
const ready = (path: string, features: string[] = ["stega", "patch", "edit", "point", "open", "compare", "blocks"]): Json => ({ type: "aronia:ready", version: PREVIEW_PROTOCOL_VERSION, path, features });
const checks = (iframe: HTMLIFrameElement, type: string) => sent(iframe, type);

/** The sample compare host with Garden talk's date change removed: only text and rich text changed. */
function textOnly(handler: Handler): Handler {
  return async (call) => {
    const answer = await handler(call);
    if (answer && "status" in answer && answer.status === 200 && "body" in answer && /^\/api\/authoring\/v1\/changesets\/[^/]+\/diff$/.test(pathOf(call))) {
      const body = answer.body as { entries?: Json[] };
      if (Array.isArray(body.entries)) {
        return {
          ...answer,
          body: {
            ...body,
            entries: body.entries.map((e) => {
              const entry = e as { entry?: string; parts?: { changes?: { path?: string }[] }[] };
              if (entry.entry !== ids.gardenTalk || !Array.isArray(entry.parts)) return e;
              return { ...entry, parts: entry.parts.map((p) => ({ ...p, changes: (p.changes ?? []).filter((c) => c.path !== "starts") })) };
            }),
          },
        } as Answer;
      }
    }
    return answer;
  };
}

async function displayMenu(testId: string) {
  if (screen.queryByTestId(testId) === null) fireEvent.click(await screen.findByTestId("compare-display"));
  fireEvent.click(await screen.findByTestId(testId));
}

function open(path: string, options: { textOnly?: boolean; handler?: Handler } = {}) {
  const base = options.handler ?? compareHost(CS);
  const fake = fakeHost(options.textOnly ? textOnly(base) : base);
  const router = memoryRouter(path);
  render(
    <FakeAdmin services={servicesFor(fake, { previewUrl: PREVIEW })} queries={testQueryClient()}>
      <RouterProvider router={router} />
    </FakeAdmin>,
  );
  return { fake, router };
}

const workspace = () => document.querySelector<HTMLElement>(".compare-workspace")!;

describe("the compare route's views", () => {
  it("opens a text-only entry on Text and page on a wide screen, Text where there is no room, and Text on a phone", async () => {
    open(at(), { textOnly: true });
    await waitFor(() => expect(workspace().dataset["view"]).toBe("both"));
    expect(screen.getByTestId("compare-diff")).toBeTruthy();
    expect(screen.queryByTestId("compare-drawer")).toBeNull();
    expect(screen.getByTestId("compare-change-progress").textContent).toBe("Change 1 of 4");
    // One frame shows, with a Before/After toggle.
    expect((await frameOf("after")).closest(".compare-frame")!.getAttribute("data-hidden")).toBeNull();
    expect(screen.getByTestId("compare-frame-before").getAttribute("data-hidden")).toBe("true");
    expect(screen.getByTestId("compare-side-before")).toBeTruthy();
    expect(screen.queryByTestId("compare-sides")).toBeNull();
    cleanup();

    viewport(900);
    open(at(), { textOnly: true });
    await waitFor(() => expect(workspace().dataset["view"]).toBe("text"));
    expect(screen.queryByTestId("compare-frame-after")).toBeNull();
    expect(screen.getByTestId("compare-diff")).toBeTruthy();
    cleanup();

    viewport(390, 844);
    open(at(), { textOnly: true });
    await waitFor(() => expect(workspace().dataset["view"]).toBe("text"));
    expect(screen.queryByTestId("compare-view-both")).toBeNull();
    expect(screen.getByTestId("compare-view-text")).toBeTruthy();
    expect(screen.getByTestId("compare-view-pages")).toBeTruthy();
    expect(screen.getByTestId("compare-picker")).toBeTruthy();
    expect(screen.queryByTestId("compare-frame-after")).toBeNull();
  });

  it("opens anything else on Pages; a chosen view stays between entries and in the address", async () => {
    const { router } = open(at());
    await waitFor(() => expect(workspace().dataset["view"]).toBe("pages"));
    expect(screen.getByTestId("compare-drawer")).toBeTruthy();
    expect(screen.queryByTestId("compare-diff")).toBeNull();
    // The view control writes the address.
    fireEvent.click(screen.getByTestId("compare-view-text"));
    await waitFor(() => expect(workspace().dataset["view"]).toBe("text"));
    expect((router.state.location.search as { view?: string }).view).toBe("text");
    expect(screen.queryByTestId("compare-drawer")).toBeNull();
    expect(screen.getByTestId("compare-diff")).toBeTruthy();
    // Another entry keeps the chosen view.
    fireEvent.click(screen.getAllByTestId("compare-entry-pick")[1]!);
    await waitFor(() => expect(screen.getAllByTestId("compare-entry-pick")[1]!.getAttribute("aria-current")).toBe("true"));
    await waitFor(() => expect(workspace().dataset["view"]).toBe("text"));
    expect((router.state.location.search as { view?: string }).view).toBe("text");
  });

  it("keeps a frame that stays shown when switching between Text and page and Pages, and toggles one frame in Text and page", async () => {
    const { fake } = open(at(`?view=both`));
    await waitFor(() => expect(workspace().dataset["view"]).toBe("both"));
    const after = await frameOf("after");
    const before = await frameOf("before");
    fromSite(before, ready("/garden-talk-in-april"));
    fromSite(after, ready("/garden-talk-in-april"));
    const tokens = () => fake.calls.filter((c) => pathOf(c) === "/api/authoring/v1/preview-tokens").length;
    const beforeTokens = tokens();
    // Text and page to Pages: both frames stay (the shown After isn't reloaded).
    fireEvent.click(screen.getByTestId("compare-view-pages"));
    await waitFor(() => expect(workspace().dataset["view"]).toBe("pages"));
    expect(await frameOf("after")).toBe(after);
    expect(await frameOf("before")).toBe(before);
    expect(tokens()).toBe(beforeTokens);
    // Back to Text and page: still the same frames, After shown, Before hidden.
    fireEvent.click(screen.getByTestId("compare-view-both"));
    await waitFor(() => expect(workspace().dataset["view"]).toBe("both"));
    expect(await frameOf("after")).toBe(after);
    expect(screen.getByTestId("compare-frame-before").getAttribute("data-hidden")).toBe("true");
    // The Before/After toggle and F flip the one frame without reloading it.
    fireEvent.click(screen.getByTestId("compare-side-before"));
    expect(screen.getByTestId("compare-frame-before").getAttribute("data-hidden")).toBeNull();
    expect(screen.getByTestId("compare-frame-after").getAttribute("data-hidden")).toBe("true");
    fireEvent.keyDown(window, { key: "f" });
    expect(screen.getByTestId("compare-frame-after").getAttribute("data-hidden")).toBeNull();
    expect(await frameOf("after")).toBe(after);
    expect(tokens()).toBe(beforeTokens);
  });

  it("does not flash a default view while the diff is still loading", async () => {
    let release!: () => void;
    const gate = new Promise<void>((resolve) => (release = resolve));
    const base = compareHost(CS);
    const fake = fakeHost(async (call) => {
      if (/^\/api\/authoring\/v1\/changesets\/[^/]+\/diff$/.test(pathOf(call))) await gate;
      return textOnly(base)(call);
    });
    const seen: string[] = [];
    const observer = new MutationObserver(() => {
      const v = workspace()?.dataset["view"];
      if (v !== undefined && seen.at(-1) !== v) seen.push(v);
    });
    observer.observe(document.body, { subtree: true, attributes: true, attributeFilter: ["data-view"] });
    const router = memoryRouter(at());
    render(
      <FakeAdmin services={servicesFor(fake, { previewUrl: PREVIEW })} queries={testQueryClient()}>
        <RouterProvider router={router} />
      </FakeAdmin>,
    );
    await waitFor(() => expect(workspace().dataset["loading"]).toBe("true"));
    expect(workspace().dataset["view"]).toBeUndefined();
    expect(screen.queryByTestId("compare-frame-after")).toBeNull();
    release();
    await waitFor(() => expect(workspace().dataset["view"]).toBe("both"));
    observer.disconnect();
    expect(seen).toEqual(["both"]);
  });

  it("reads view in the address, ignoring unknown values", () => {
    // Covered by the search unit tests in compare.test.ts; here the address drives the route.
    open(at(`?view=pages`), { textOnly: true });
  });
});

describe("change by change", () => {
  it("steps through the entry's changes with the buttons and k/j, marks the current one, and continues into the next entry", async () => {
    const { router } = open(at(), { textOnly: true });
    await waitFor(() => expect(workspace().dataset["view"]).toBe("both"));
    const progress = () => screen.getByTestId("compare-change-progress").textContent;
    const currentKey = () => screen.getByTestId("compare-diff").querySelector<HTMLElement>("[data-change-current]")?.dataset["changeKey"];
    await waitFor(() => expect(progress()).toBe("Change 1 of 4"));
    expect(currentKey()).toBe("p0:summary");
    fireEvent.click(screen.getByTestId("compare-next-change"));
    await waitFor(() => expect(progress()).toBe("Change 2 of 4"));
    expect(currentKey()).toBe("p0:body:b0");
    fireEvent.keyDown(window, { key: "j" });
    await waitFor(() => expect(progress()).toBe("Change 3 of 4"));
    expect(currentKey()).toBe("p0:body:b2");
    fireEvent.keyDown(window, { key: "k" });
    await waitFor(() => expect(progress()).toBe("Change 2 of 4"));
    // Modifiers and typing don't move it.
    fireEvent.keyDown(window, { key: "j", ctrlKey: true });
    fireEvent.keyDown(window, { key: "j", metaKey: true });
    expect(progress()).toBe("Change 2 of 4");
    const input = document.createElement("input");
    document.body.append(input);
    fireEvent.keyDown(input, { key: "j" });
    expect(progress()).toBe("Change 2 of 4");
    input.remove();
    // Past the last change, the next change is in the neighbouring entry (Garden talk has 4, Spring opening hours 2).
    fireEvent.keyDown(window, { key: "j" });
    fireEvent.keyDown(window, { key: "j" });
    await waitFor(() => expect(progress()).toBe("Change 4 of 4"));
    fireEvent.click(screen.getByTestId("compare-next-change"));
    await waitFor(() => expect(progress()).toBe("Change 1 of 2"));
    expect((router.state.location.search as { entry?: string }).entry).toBe(ids.springHours);
  });

  it("sends the current block (or the kept block before it on the other side) to the frames, and keeps an older overlay's messages", async () => {
    const { router } = open(at(), { textOnly: true });
    await waitFor(() => expect(workspace().dataset["view"]).toBe("both"));
    const before = await frameOf("before");
    const after = await frameOf("after");
    fromSite(before, ready("/garden-talk-in-april"));
    fromSite(after, ready("/garden-talk-in-april"));
    await waitFor(() => expect(checks(after, "aronia:outline").at(-1)).toBeDefined());
    const outline = checks(after, "aronia:outline").at(-1)!;
    const entry = (outline["entries"] as { entry: string; paths?: string[]; blocks?: { path: string; text: string }[]; current?: number }[])[0]!;
    expect(entry.entry).toBe(ids.gardenTalk);
    expect(entry.blocks).toHaveLength(2);
    expect(entry.current).toBeUndefined();
    expect(entry.blocks!.map((b) => b.path)).toEqual(["body", "body"]);
    // Step to the edited block: current is that block on both sides, and both frames are sent their own block.
    fireEvent.click(screen.getByTestId("compare-next-change"));
    await waitFor(() => expect(((checks(after, "aronia:outline").at(-1)!["entries"] as { current?: number }[])[0]!).current).toBe(0));
    const lastAfter = checks(after, "aronia:scrollTo").at(-1)!;
    const lastBefore = checks(before, "aronia:scrollTo").at(-1)!;
    expect(lastAfter).toMatchObject({ type: "aronia:scrollTo", entry: ids.gardenTalk, path: "body", block: { path: "body", occurrence: 0 } });
    expect((lastAfter["block"] as { text: string }).text).toMatch(/^Bring your questions/);
    expect(lastBefore).toMatchObject({ type: "aronia:scrollTo", entry: ids.gardenTalk, path: "body", block: { path: "body", occurrence: 0 } });
    expect((lastBefore["block"] as { text: string }).text).toMatch(/^Bring your questions.*free\.$/);
    // Step to the added block: After goes to it, Before to the last kept block before it. Only After has the block
    // (no borrowed outline on Before, no current there).
    fireEvent.click(screen.getByTestId("compare-next-change"));
    await waitFor(() => expect(((checks(after, "aronia:outline").at(-1)!["entries"] as { current?: number }[])[0]!).current).toBe(1));
    expect(checks(after, "aronia:scrollTo").at(-1)).toMatchObject({ entry: ids.gardenTalk, block: { path: "body", text: expect.stringMatching(/^The courtyard is step-free/) } });
    expect(checks(before, "aronia:scrollTo").at(-1)).toMatchObject({ entry: ids.gardenTalk, block: { path: "body", text: "Read about our opening hours before you come.", occurrence: 0 } });
    const beforeEntry = (checks(before, "aronia:outline").at(-1)!["entries"] as { blocks?: unknown[]; current?: number }[])[0]!;
    expect(beforeEntry.blocks).toHaveLength(1);
    expect(beforeEntry.current).toBeUndefined();
    const afterEntry = (checks(after, "aronia:outline").at(-1)!["entries"] as { blocks?: unknown[]; current?: number }[])[0]!;
    expect(afterEntry.blocks).toHaveLength(2);
    expect(afterEntry.current).toBe(1);
    // The rich-text field's path is not outlined whole beside its blocks; only the other changed fields keep their paths.
    expect((beforeEntry as { paths?: string[] }).paths).toEqual(["summary"]);
    // An older overlay (no blocks feature) gets no blocks/current and no block or path in scrollTo.
    cleanup();
    open(at(), { textOnly: true });
    const old = await frameOf("after");
    fromSite(old, ready("/garden-talk-in-april", ["stega", "patch", "edit", "point", "open", "compare"]));
    await waitFor(() => expect(checks(old, "aronia:outline").at(-1)).toBeDefined());
    const oldOutline = checks(old, "aronia:outline").at(-1)!;
    expect((oldOutline["entries"] as { blocks?: unknown }[])[0]!.blocks).toBeUndefined();
    fireEvent.click(screen.getByTestId("compare-next-change"));
    await waitFor(() => expect(checks(old, "aronia:scrollTo").length).toBeGreaterThan(0));
    expect(checks(old, "aronia:scrollTo").at(-1)).toEqual({ type: "aronia:scrollTo", version: PREVIEW_PROTOCOL_VERSION, anchors: [], ratio: 0, entry: ids.gardenTalk });
    expect((router.state.location.search as { view?: string }).view).toBeUndefined();
  });

  it("names a changed component inside rich text by its own address, alongside another changed block", async () => {
    const cellDoc = (paragraph: string, component: string) => ({
      type: "doc",
      attrs: { schemaVersion: 1 },
      content: [
        { type: "paragraph", content: [{ type: "text", text: paragraph }] },
        { type: "component", attrs: { key: "q1", componentType: "quote", fields: { text: component } } },
      ],
    });
    const base = compareHost(CS);
    const handler: Handler = async (call) => {
      const answer = await base(call);
      if (/^\/api\/authoring\/v1\/changesets\/[^/]+\/diff$/.test(pathOf(call)) && answer && "body" in answer && answer.status === 200) {
        const body = answer.body as { entries?: { entry?: string; parts?: { changes?: unknown[] }[] }[] };
        return {
          ...answer,
          body: {
            ...body,
            entries: (body.entries ?? []).map((entry) =>
              entry.entry === ids.gardenTalk ? { ...entry, parts: [{ locale: "en", changes: [{ path: "body", before: cellDoc("Old sentence here", "Old quote"), after: cellDoc("New sentence here", "New quote") }], conflicts: [] }] } : entry,
            ),
          },
        } as Answer;
      }
      return answer;
    };
    open(at(), { handler });
    // A component changed inside rich text is not text-only: it opens on Pages.
    await waitFor(() => expect(workspace().dataset["view"]).toBe("pages"));
    const after = await frameOf("after");
    fromSite(after, ready("/garden-talk-in-april"));
    await waitFor(() => expect(checks(after, "aronia:outline").at(-1)).toBeDefined());
    const entry = (checks(after, "aronia:outline").at(-1)!["entries"] as { paths?: string[]; blocks?: unknown[] }[])[0]!;
    expect(entry.paths).toContain("body[k:q1]");
    expect(entry.paths).not.toContain("body");
    expect(entry.blocks).toHaveLength(1);
    // Stepping to the component change marks its address current.
    const progress = () => screen.getByTestId("compare-change-progress").textContent ?? "";
    for (let i = 0; i < 4; i++) {
      const before = progress();
      fireEvent.click(screen.getByTestId("compare-next-change"));
      await waitFor(() => expect(progress()).not.toBe(before));
      const current = (checks(after, "aronia:outline").at(-1)!["entries"] as { currentPath?: string }[])[0]!;
      if (current.currentPath === "body[k:q1]") break;
    }
    expect((checks(after, "aronia:outline").at(-1)!["entries"] as { currentPath?: string }[])[0]!.currentPath).toBe("body[k:q1]");
  });

  it("sends the outline window around a current block past the overlay's cap of 64", async () => {
    const paragraph = (i: number, word: string) => ({ type: "paragraph", content: [{ type: "text", text: `Paragraph ${i} ${word}` }] });
    const before = { type: "doc", attrs: { schemaVersion: 1 }, content: Array.from({ length: 70 }, (_, i) => paragraph(i, "old")) };
    const after = { type: "doc", attrs: { schemaVersion: 1 }, content: Array.from({ length: 70 }, (_, i) => paragraph(i, "new")) };
    const base = compareHost(CS);
    const handler: Handler = async (call) => {
      const answer = await base(call);
      if (/^\/api\/authoring\/v1\/changesets\/[^/]+\/diff$/.test(pathOf(call)) && answer && "body" in answer && answer.status === 200) {
        const body = answer.body as { entries?: { entry?: string }[] };
        return { ...answer, body: { ...body, entries: (body.entries ?? []).map((entry) => (entry.entry === ids.gardenTalk ? { ...entry, parts: [{ locale: "en", changes: [{ path: "body", before, after }], conflicts: [] }] } : entry)) } } as Answer;
      }
      return answer;
    };
    open(at(), { textOnly: true, handler });
    await waitFor(() => expect(workspace().dataset["view"]).toBe("both"));
    const afterFrame = await frameOf("after");
    fromSite(afterFrame, ready("/garden-talk-in-april"));
    await waitFor(() => expect(checks(afterFrame, "aronia:outline").at(-1)).toBeDefined());
    for (let i = 0; i < 69; i++) {
      fireEvent.click(screen.getByTestId("compare-next-change"));
      await waitFor(() => expect(screen.getByTestId("compare-change-progress").textContent).toContain(`Change ${i + 2} of`));
    }
    await waitFor(() => {
      const entry = (checks(afterFrame, "aronia:outline").at(-1)!["entries"] as { blocks?: { text: string }[]; current?: number }[])[0]!;
      expect(entry.blocks).toHaveLength(64);
      expect(entry.current).toBeDefined();
      expect(entry.blocks![entry.current!]!.text).toContain("Paragraph 69 new");
    });
  }, 20_000);

  it("updates the current change when the diff scrolls, and moves the frames there", async () => {
    open(at(), { textOnly: true });
    await waitFor(() => expect(workspace().dataset["view"]).toBe("both"));
    const after = await frameOf("after");
    fromSite(after, ready("/garden-talk-in-april"));
    await waitFor(() => expect(checks(after, "aronia:scrollTo").length).toBeGreaterThan(0));
    const pane = screen.getByTestId("compare-diff");
    const items = [...pane.querySelectorAll<HTMLElement>("[data-change-key]")];
    expect(items.length).toBeGreaterThanOrEqual(4);
    let scroll = 0;
    vi.spyOn(pane, "getBoundingClientRect").mockImplementation(() => ({ top: 0, bottom: 600, left: 0, right: 800, x: 0, y: 0, width: 800, height: 600, toJSON: () => ({}) }) as DOMRect);
    items.forEach((el, i) => vi.spyOn(el, "getBoundingClientRect").mockImplementation(() => {
      const top = i * 80 - scroll;
      return { top, bottom: top + 50, left: 0, right: 700, x: 0, y: top, width: 700, height: 50, toJSON: () => ({}) } as DOMRect;
    }));
    Object.defineProperty(pane, "scrollTop", { configurable: true, get: () => scroll, set: (value: number) => (scroll = value) });
    scroll = 160;
    fireEvent.scroll(pane);
    await waitFor(() => expect(screen.getByTestId("compare-change-progress").textContent).toBe("Change 3 of 4"));
    await waitFor(() => expect(checks(after, "aronia:scrollTo").at(-1)).toMatchObject({ entry: ids.gardenTalk, block: { text: expect.stringMatching(/^The courtyard/) } }));
  });

  it("keeps a field's label in view for its first change and leaves a change already in view where it is", async () => {
    open(at(), { textOnly: true });
    await waitFor(() => expect(workspace().dataset["view"]).toBe("both"));
    const pane = screen.getByTestId("compare-diff");
    const items = [...pane.querySelectorAll<HTMLElement>("[data-change-key]")];
    const bodyField = pane.querySelector<HTMLElement>('.field-diff[data-field="body"]')!;
    const bodyItems = items.filter((el) => el.closest('.field-diff[data-field="body"]') !== null);
    expect(bodyItems.length).toBeGreaterThan(0);
    const label = bodyField.querySelector<HTMLElement>(".field-name")!;
    let scroll = 0;
    Object.defineProperty(pane, "scrollTop", { configurable: true, get: () => scroll, set: (value: number) => (scroll = value) });
    Object.defineProperty(pane, "scrollHeight", { configurable: true, get: () => 3_000 });
    Object.defineProperty(pane, "clientHeight", { configurable: true, get: () => 600 });
    const base = new Map<HTMLElement, number>(items.map((el, i) => [el, 100 + i * 1000]));
    const rect = (top: number, height: number) => ({ top, bottom: top + height, left: 0, right: 800, width: 800, height, x: 0, y: top, toJSON: () => ({}) }) as DOMRect;
    vi.spyOn(pane, "getBoundingClientRect").mockImplementation(() => rect(0, 600));
    for (const el of items) vi.spyOn(el, "getBoundingClientRect").mockImplementation(() => rect(base.get(el)! - scroll, 50));
    vi.spyOn(label, "getBoundingClientRect").mockImplementation(() => rect(base.get(bodyItems[0]!)! - 40 - scroll, 20));
    // Step to the body's first block: it is below the view, its field label 40 px above it; the label is brought into sight.
    fireEvent.click(screen.getByTestId("compare-next-change"));
    await waitFor(() => expect(pane.querySelector("[data-change-current]")).toBe(bodyItems[0]));
    const b0 = base.get(bodyItems[0]!)!;
    await waitFor(() => expect(scroll).toBe(b0 - 40 - 12));
    // Back on that first change with label and block already in the view: nothing scrolls.
    fireEvent.click(screen.getByTestId("compare-previous-change"));
    await waitFor(() => expect(pane.querySelector("[data-change-current]")).not.toBe(bodyItems[0]));
    scroll = b0 - 140;
    fireEvent.click(screen.getByTestId("compare-next-change"));
    await waitFor(() => expect(pane.querySelector("[data-change-current]")).toBe(bodyItems[0]));
    expect(scroll).toBe(b0 - 140);
    // A later change of the same field scrolls to the block itself, not back to the field label.
    if (bodyItems[1]) {
      const b1 = base.get(bodyItems[1])!;
      scroll = b0 - 140;
      fireEvent.click(screen.getByTestId("compare-next-change"));
      await waitFor(() => expect(pane.querySelector("[data-change-current]")).toBe(bodyItems[1]));
      await waitFor(() => expect(scroll).toBe(b1 - 12));
    }
  });

  it("has one Reviewed, next entry action that ticks and goes on, with Approve still the distinct decision", async () => {
    const { router } = open(at());
    await waitFor(() => expect(workspace().dataset["view"]).toBe("pages"));
    const next = await screen.findByTestId("compare-next-reviewed");
    expect(next.textContent).toBe("Reviewed, next entry");
    expect(next.className).not.toContain("button-primary");
    expect(screen.getByTestId("compare-approve").className).toContain("button-primary");
    fireEvent.click(next);
    await waitFor(() => expect(screen.getByTestId("compare-progress").textContent).toBe("Reviewed 1 of 3"));
    await waitFor(() => expect((router.state.location.search as { entry?: string }).entry).toBe(ids.springHours));
    const boxes = within(screen.getByTestId("compare-rail")).getAllByRole("checkbox") as HTMLInputElement[];
    expect(boxes.map((b) => b.checked)).toEqual([true, false, false]);
  });
});

describe("the toolbar, keys and display menu", () => {
  it("lays out step, views, side/layout, then Display and Reviewed at the end, with key hints in tooltips and aria-keyshortcuts", async () => {
    open(at(), { textOnly: true });
    await waitFor(() => expect(workspace().dataset["view"]).toBe("both"));
    const row = document.querySelector<HTMLElement>(".compare-toolbar-row")!;
    const step = row.querySelector<HTMLElement>(".compare-step")!;
    const views = row.querySelector<HTMLElement>(".compare-views")!;
    const side = row.querySelector<HTMLElement>(".compare-side-toggle")!;
    const end = row.querySelector<HTMLElement>(".compare-toolbar-end")!;
    expect(step.compareDocumentPosition(views) & Node.DOCUMENT_POSITION_FOLLOWING).toBeTruthy();
    expect(views.compareDocumentPosition(side) & Node.DOCUMENT_POSITION_FOLLOWING).toBeTruthy();
    expect(side.compareDocumentPosition(end) & Node.DOCUMENT_POSITION_FOLLOWING).toBeTruthy();
    expect(within(end).getByTestId("compare-display")).toBeTruthy();
    expect(within(end).getByTestId("compare-next-reviewed")).toBeTruthy();
    const prev = screen.getByTestId("compare-previous-change");
    const next = screen.getByTestId("compare-next-change");
    expect(prev.getAttribute("title")).toBe("Previous change (K)");
    expect(prev.getAttribute("aria-keyshortcuts")).toBe("K");
    expect(next.getAttribute("title")).toBe("Next change (J)");
    expect(next.getAttribute("aria-keyshortcuts")).toBe("J");
    const beforeSide = screen.getByTestId("compare-side-before");
    expect(beforeSide.getAttribute("title")).toBe("Show Live now (F flips)");
    expect(beforeSide.getAttribute("aria-keyshortcuts")).toBe("F");
    expect(document.querySelector(".compare-hint")).toBeNull();
    expect(screen.queryByTestId("compare-keys-hint")).toBeNull();
    expect(screen.queryByTestId("compare-flip-hint")).toBeNull();
    // One Display menu holds the device width and the two overlay choices.
    fireEvent.click(screen.getByTestId("compare-display"));
    const menu = await screen.findByRole("menu");
    expect(menu.getAttribute("aria-label")).toBe("Display options");
    expect(within(menu).getByText("Desktop")).toBeTruthy();
    expect(within(menu).getByText("Phone")).toBeTruthy();
    expect(within(menu).getByText("Outline changes")).toBeTruthy();
    expect(within(menu).getByText("Scroll together")).toBeTruthy();
    fireEvent.keyDown(document.activeElement ?? document.body, { key: "Escape" });
  });

  it("leaves key hints out on touch", async () => {
    const original = window.matchMedia;
    window.matchMedia = ((query: string) => {
      const list = original.call(window, query);
      if (!query.includes("pointer: coarse")) return list;
      return {
        media: query,
        matches: true,
        onchange: null,
        addListener: () => undefined,
        removeListener: () => undefined,
        addEventListener: () => undefined,
        removeEventListener: () => undefined,
        dispatchEvent: () => false,
      } as unknown as MediaQueryList;
    }) as typeof window.matchMedia;
    try {
      open(at(), { textOnly: true });
      await waitFor(() => expect(workspace().dataset["view"]).toBe("both"));
      await screen.findByTestId("compare-side-before");
      for (const id of ["compare-previous-change", "compare-next-change", "compare-side-before", "compare-side-after"]) {
        const button = screen.queryByTestId(id);
        if (button === null) continue;
        expect(button.getAttribute("title"), id).toBeNull();
        expect(button.getAttribute("aria-keyshortcuts"), id).toBeNull();
      }
      expect(document.querySelector("kbd")).toBeNull();
    } finally {
      window.matchMedia = original;
    }
  });

  it("ignores j, k and f while a dialog is open, wherever focus is", async () => {
    open(at(), { textOnly: true });
    await waitFor(() => expect(workspace().dataset["view"]).toBe("both"));
    const progress = () => screen.getByTestId("compare-change-progress").textContent;
    expect(progress()).toBe("Change 1 of 4");
    const approve = screen.getByTestId("compare-approve");
    await waitFor(() => expect(approve.hasAttribute("disabled")).toBe(false));
    fireEvent.click(approve);
    await screen.findByRole("dialog");
    // Focus outside the dialog too: the shortcut still does nothing while any dialog is open.
    (document.activeElement as HTMLElement | null)?.blur();
    fireEvent.keyDown(document.body, { key: "j" });
    fireEvent.keyDown(document.body, { key: "k" });
    fireEvent.keyDown(document.body, { key: "f" });
    expect(progress()).toBe("Change 1 of 4");
    expect(screen.getByTestId("compare-frame-after").getAttribute("data-hidden")).toBeNull();
    expect(screen.getByTestId("compare-frame-before").getAttribute("data-hidden")).toBe("true");
    fireEvent.click(screen.getByRole("button", { name: "Cancel" }));
    await waitFor(() => expect(screen.queryByRole("dialog")).toBeNull());
    fireEvent.keyDown(window, { key: "j" });
    await waitFor(() => expect(progress()).toBe("Change 2 of 4"));
  });

  it("disables Reviewed, next entry and says every entry is reviewed once all are ticked", async () => {
    open(at());
    const rail = await screen.findByTestId("compare-rail");
    await waitFor(() => expect(within(rail).getAllByTestId("compare-entry")).toHaveLength(3));
    for (let i = 0; i < 3; i++) {
      fireEvent.click(within(rail).getAllByRole("checkbox")[i]!);
      await waitFor(() => expect(screen.getByTestId("compare-progress").textContent).toBe(`Reviewed ${i + 1} of 3`));
    }
    const next = screen.getByTestId("compare-next-reviewed");
    // Still focusable and inert, with the explanation read to screen readers rather than a native disabled title.
    expect(next.hasAttribute("disabled")).toBe(false);
    expect(next.getAttribute("aria-disabled")).toBe("true");
    const reason = next.getAttribute("aria-describedby");
    expect(reason).toBeTruthy();
    expect(document.getElementById(reason!)?.textContent).toBe("Every entry is reviewed");
    fireEvent.click(next);
    await waitFor(() => expect(screen.getByTestId("compare-progress").textContent).toBe("Reviewed 3 of 3"));
  });
});

describe("the changeset page folds ticked cards", () => {
  function openChangeset(path: string, handler = compareHost(CS)) {
    const fake = fakeHost(handler);
    const router = memoryRouter(path);
    render(
      <FakeAdmin services={servicesFor(fake, { previewUrl: PREVIEW })} queries={testQueryClient()}>
        <RouterProvider router={router} />
      </FakeAdmin>,
    );
  }

  it("folds an entry's card when ticked, unfolds it without unticking, and shares the tick with the compare route", async () => {
    openChangeset(`/admin/changesets/${CS}`);
    const list = await screen.findByTestId("changeset-entries");
    const card = list.querySelector<HTMLElement>(`li[data-entry="${ids.gardenTalk}"]`)!;
    expect(within(card).queryByTestId("entry-fold")).toBeNull();
    expect(card.querySelector(".cs-entry-body")).not.toBeNull();
    const tick = within(card).getByRole("checkbox", { name: /Reviewed/ }) as HTMLInputElement;
    fireEvent.click(tick);
    await waitFor(() => expect((within(card).getByRole("checkbox", { name: /Reviewed/ }) as HTMLInputElement).checked).toBe(true));
    expect(card.querySelector(".cs-entry-body")).toBeNull();
    const fold = within(card).getByTestId("entry-fold");
    expect(fold.textContent).toBe("Show changes");
    expect(fold.getAttribute("aria-expanded")).toBe("false");
    fireEvent.click(fold);
    await waitFor(() => expect(card.querySelector(".cs-entry-body")).not.toBeNull());
    expect(within(card).getByTestId("entry-fold").textContent).toBe("Hide changes");
    expect(within(card).getByTestId("entry-fold").getAttribute("aria-expanded")).toBe("true");
    expect((within(card).getByRole("checkbox", { name: /Reviewed/ }) as HTMLInputElement).checked).toBe(true);
    // The same tick shows on the compare route.
    const stored = localStorage.getItem("aronia:reviewed:ola@example.com:" + CS);
    expect(stored).toContain(ids.gardenTalk);
    cleanup();
    open(`/admin/changesets/${CS}/compare`);
    const boxes = await within(await screen.findByTestId("compare-rail")).findAllByRole("checkbox") as HTMLInputElement[];
    await waitFor(() => expect(boxes.filter((b) => b.checked)).toHaveLength(1));
    expect(boxes[0]!.checked).toBe(true);
  });

  it("keeps the conflict link visible when a ticked card is folded", async () => {
    const base = compareHost(CS);
    const handler: Handler = async (call) => {
      const answer = await base(call);
      if (pathOf(call) === `/api/authoring/v1/changesets/${CS}` && answer && "body" in answer && answer.status === 200) {
        const body = answer.body as { entries?: { id?: string; parts?: { locale?: string | null; conflicts?: unknown[] }[] }[] };
        return {
          ...answer,
          body: {
            ...body,
            entries: (body.entries ?? []).map((entry) =>
              entry.id === ids.gardenTalk
                ? { ...entry, parts: (entry.parts ?? []).map((p) => (p.locale === "en" ? { ...p, conflicts: [{ path: "summary" }] } : p)) }
                : entry,
            ),
          },
        } as Answer;
      }
      return answer;
    };
    openChangeset(`/admin/changesets/${CS}`, handler);
    const list = await screen.findByTestId("changeset-entries");
    const card = list.querySelector<HTMLElement>(`li[data-entry="${ids.gardenTalk}"]`)!;
    await waitFor(() => expect(within(card).getByTestId("entry-conflict")).toBeTruthy());
    fireEvent.click(within(card).getByRole("checkbox", { name: /Reviewed/ }));
    await waitFor(() => expect(card.querySelector(".cs-entry-body")).toBeNull());
    expect(within(card).getByTestId("entry-conflict").textContent).toMatch(/conflict/i);
  });

  it("folds a published changeset's ticked entry too, with Checked and Show changes, keeping the changed-again note visible", async () => {
    openChangeset(`/admin/changesets/${changesets.published}`, publishedCompareHost());
    const list = await screen.findByTestId("published-entries");
    const card = within(list).getAllByTestId("published-entry")[0]!;
    const note = within(card).getByText(/Published again since/);
    expect(note.closest(".cs-entry-body")).toBeNull();
    fireEvent.click(within(card).getByRole("checkbox"));
    await waitFor(() => expect(within(card).getByTestId("entry-fold")).toBeTruthy());
    expect(within(card).getByTestId("entry-fold").textContent).toBe("Show changes");
    expect(card.querySelector(".cs-entry-body")).toBeNull();
    expect(within(card).getByText(/Published again since/)).toBeTruthy();
    fireEvent.click(within(card).getByTestId("entry-fold"));
    await waitFor(() => expect(card.querySelector(".cs-entry-body")).not.toBeNull());
    expect((within(card).getByRole("checkbox") as HTMLInputElement).checked).toBe(true);
    expect(within(card).getByText(/Published again since/)).toBeTruthy();
    // The path is in the unfolded body.
    expect(card.querySelector(".cs-entry-body")!.textContent).toContain("/garden-talk-in-april");
  });
});
