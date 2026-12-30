// @vitest-environment happy-dom
// PreviewBridge keeps one stream and one overlay across refreshes: each refresh's loaders give an equal session object
// anew, and closing the stream for it would miss a change made while it reconnects.
import { act } from "react";
import { createRoot } from "react-dom/client";
import { afterEach, describe, expect, it } from "vitest";
import { PREVIEW_PROTOCOL_VERSION, type PreviewSession } from "@aronia-cms/preview";
import { PreviewBridge, PreviewProvider } from "../src/index.js";

class FakeSource {
  static opened = 0;
  static closed = 0;
  static last: FakeSource;
  listeners = new Map<string, (event: unknown) => void>();
  at: number;
  constructor(url: string) {
    this.at = Number(new URL(url, "https://www.example.com").searchParams.get("since") ?? Infinity);
    FakeSource.opened++;
    FakeSource.last = this;
  }
  addEventListener(name: string, listener: (event: unknown) => void) {
    this.listeners.set(name, listener);
  }
  send(name: string, cursor: number) {
    const changed = cursor > this.at;
    this.at = cursor;
    this.listeners.get(name)!({ data: JSON.stringify({ position: cursor, changed }), lastEventId: String(cursor) });
  }
  close() {
    FakeSource.closed++;
  }
}

afterEach(() => {
  document.body.innerHTML = "";
  document.head.innerHTML = "";
});

describe("PreviewBridge", () => {
  it("keeps its stream while the session stays the same, and starts anew when it changes", async () => {
    (globalThis as { IS_REACT_ACT_ENVIRONMENT?: boolean }).IS_REACT_ACT_ENVIRONMENT = true;
    (globalThis as { EventSource?: unknown }).EventSource = FakeSource;
    const session = (): PreviewSession => ({ kind: "preview", site: "main", changesets: [], shared: true, expiresAt: null, adminOrigin: null });
    const host = document.createElement("div");
    document.body.append(host);
    const root = createRoot(host);
    const render = (s: PreviewSession, refresh: () => void) =>
      act(() =>
        root.render(
          <PreviewProvider session={s}>
            <PreviewBridge refresh={refresh} />
          </PreviewProvider>,
        ),
      );
    await render(session(), () => {});
    await render(session(), () => {});
    await render(session(), () => {});
    expect([FakeSource.opened, FakeSource.closed]).toEqual([1, 0]);
    expect(document.querySelectorAll("#aronia-preview-badge")).toHaveLength(1);
    await render({ ...session(), changesets: ["cs"] }, () => {});
    expect([FakeSource.opened, FakeSource.closed]).toEqual([2, 1]);
    await act(() => root.unmount());
    expect(FakeSource.closed).toBe(2);
    expect(document.querySelectorAll("#aronia-preview-badge")).toHaveLength(0);
  });

  it("gives the bridge the page's cursor, and keeps the stream as refreshes move it along", async () => {
    (globalThis as { IS_REACT_ACT_ENVIRONMENT?: boolean }).IS_REACT_ACT_ENVIRONMENT = true;
    (globalThis as { EventSource?: unknown }).EventSource = FakeSource;
    sessionStorage.clear();
    let latest = 10;
    let refreshes = 0;
    const root = createRoot(document.body.appendChild(document.createElement("div")));
    const render = (key: string) =>
      act(() =>
        root.render(
          <PreviewProvider session={{ kind: "preview", site: "main", changesets: [], shared: true, expiresAt: null, adminOrigin: null, cursor: String(latest) }}>
            <PreviewBridge key={key} refresh={refresh} />
          </PreviewProvider>,
        ),
      );
    const refresh = async () => {
      refreshes++;
      await render("a");
    };
    const settled = () => new Promise((r) => setTimeout(r, 250));
    await render("a");
    const source = FakeSource.last;
    const opened = FakeSource.opened;
    latest = 11;
    // Written while the page rendered: one refresh, in place, on the same stream.
    source.send("ready", 11);
    await settled();
    expect(refreshes).toBe(1);
    latest = 12;
    source.send("change", 12);
    await settled();
    expect(refreshes).toBe(2);
    // The stream drops and opens again: nothing was missed, then something was.
    source.send("ready", 12);
    await settled();
    expect(refreshes).toBe(2);
    latest = 13;
    source.send("ready", 13);
    await settled();
    expect(refreshes).toBe(3);
    expect(FakeSource.opened).toBe(opened);
    // Another route's bridge starts from what the page shows then, not from the first render's cursor.
    await render("b");
    expect(FakeSource.opened).toBe(opened + 1);
    FakeSource.last.send("ready", 13);
    await settled();
    expect(refreshes).toBe(3);
    await act(() => root.unmount());
  });

  it("keeps what is typed when a React render of the page lands during an edit", async () => {
    (globalThis as { IS_REACT_ACT_ENVIRONMENT?: boolean }).IS_REACT_ACT_ENVIRONMENT = true;
    (globalThis as { EventSource?: unknown }).EventSource = FakeSource;
    sessionStorage.clear();
    const ADMIN = "https://cms.example.com";
    const posted: { data: unknown; origin: string }[] = [];
    const parent = { postMessage: (data: unknown, origin: string) => posted.push({ data, origin }) };
    const originalParent = Object.getOwnPropertyDescriptor(window, "parent");
    Object.defineProperty(window, "parent", { configurable: true, get: () => parent });
    const host = document.createElement("div");
    document.body.append(host);
    const root = createRoot(host);
    const session: PreviewSession = { kind: "preview", site: "main", changesets: [], shared: true, expiresAt: null, adminOrigin: ADMIN };
    const render = (text: string) =>
      act(() =>
        root.render(
          <PreviewProvider session={session}>
            <PreviewBridge refresh={() => {}} />
            <h1 data-aronia="e1:en:heading">{text}</h1>
          </PreviewProvider>,
        ),
      );
    await render("A guide");
    const h1 = document.querySelector("h1")!;
    window.dispatchEvent(
      new MessageEvent("message", {
        data: {
          type: "aronia:fields",
          version: PREVIEW_PROTOCOL_VERSION,
          entry: "e1",
          locale: "en",
          editable: [{ path: "heading", label: "Heading", multiLine: false }],
          messages: {},
        },
        origin: ADMIN,
        source: parent as unknown as Window,
      }),
    );
    h1.dispatchEvent(new MouseEvent("dblclick", { bubbles: true, cancelable: true }));
    expect(h1.getAttribute("contenteditable")).toMatch(/plaintext-only|true/);
    const node = h1.firstChild as Text;
    // Typed while the refresh from an earlier save is still on its way.
    node.data = "A guide, then refused";
    document.getSelection()!.collapse(node, node.data.length);
    document.dispatchEvent(new Event("selectionchange"));
    h1.dispatchEvent(new Event("input", { bubbles: true }));
    // The refresh lands: React renders the server's newer text into the page being edited.
    await render("A guide, then here");
    await Promise.resolve();
    expect(h1.textContent).toBe("A guide, then refused");
    expect([document.getSelection()!.anchorNode, document.getSelection()!.anchorOffset]).toEqual([node, node.data.length]);
    // Enter commits what was typed.
    h1.dispatchEvent(new KeyboardEvent("keydown", { key: "Enter", bubbles: true, cancelable: true }));
    const edit = posted
      .map((p) => p.data as { type?: string; phase?: string; value?: string })
      .filter((d) => d.type === "aronia:edit")
      .map((d) => `${d.phase}:${d.value}`);
    expect(edit.at(-1)).toBe("commit:A guide, then refused");
    await act(() => root.unmount());
    document.body.innerHTML = "";
    Object.defineProperty(window, "parent", originalParent ?? { configurable: true, get: () => window });
    sessionStorage.clear();
  });
});
