// @vitest-environment happy-dom
// PreviewBridge keeps one stream and one overlay across refreshes: each refresh's loaders give an equal session object
// anew, and closing the stream for it would miss a change made while it reconnects.
import { act } from "react";
import { createRoot } from "react-dom/client";
import { afterEach, describe, expect, it } from "vitest";
import type { PreviewSession } from "@aronia-cms/preview";
import { PreviewBridge, PreviewProvider } from "../src/index.js";

class FakeSource {
  static opened = 0;
  static closed = 0;
  constructor() {
    FakeSource.opened++;
  }
  addEventListener() {}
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
});
