// @vitest-environment happy-dom
// A refresh whose loader fails, as when the CMS restarts in the middle of it (docs/spec/07-frontend.md#a-stream-that-ended):
// the route's error page takes the bridge away, so the adapter runs the loaders again until they succeed.
import { act } from "react";
import { createRoot, type Root } from "react-dom/client";
import { createMemoryHistory, createRootRoute, createRoute, createRouter, Outlet, RouterProvider } from "@tanstack/react-router";
import { afterEach, beforeEach, expect, it, vi } from "vitest";
import { AroniaPreview, type PreviewSession } from "../src/index.js";

class FakeSource {
  static opened: FakeSource[] = [];
  readyState = 1;
  listeners = new Map<string, (event: unknown) => void>();
  constructor(readonly url: string) {
    FakeSource.opened.push(this);
  }
  addEventListener(name: string, listener: (event: unknown) => void) {
    this.listeners.set(name, listener);
  }
  close() {}
  change(cursor: number) {
    this.listeners.get("change")!({ data: "{}", lastEventId: String(cursor) });
  }
}

let cursor = 10;
let load: () => Promise<void> | void = () => {};
let loads = 0;
let root: Root;

async function show() {
  const rootRoute = createRootRoute({ component: Outlet });
  const page = createRoute({
    getParentRoute: () => rootRoute,
    path: "/",
    pendingMs: 0,
    pendingComponent: () => <p>Pending</p>,
    errorComponent: () => <p>Failed</p>,
    loader: async () => {
      loads++;
      await load();
      const preview: PreviewSession = { kind: "preview", site: "main", changesets: [], shared: true, cursor: String(cursor), expiresAt: null, adminOrigin: null };
      return { preview, text: `Page ${cursor}` };
    },
    component: function Page() {
      const { preview, text } = page.useLoaderData();
      return (
        <AroniaPreview session={preview}>
          <p>{text}</p>
        </AroniaPreview>
      );
    },
  });
  const other = createRoute({ getParentRoute: () => rootRoute, path: "/other", component: () => <p>Other</p> });
  const router = createRouter({ routeTree: rootRoute.addChildren([page, other]), history: createMemoryHistory({ initialEntries: ["/"] }) });
  root = createRoot(document.body.appendChild(document.createElement("div")));
  await router.load();
  await act(async () => root.render(<RouterProvider router={router} />));
  await pass(1000);
  return router;
}
const text = () => document.querySelector("body p")?.textContent;
/** Lets time pass in steps, so React renders in between. */
async function pass(ms: number) {
  for (let left = ms; left > 0; left -= 250) await act(() => vi.advanceTimersByTimeAsync(250));
}

beforeEach(() => {
  vi.useFakeTimers();
  vi.stubGlobal("IS_REACT_ACT_ENVIRONMENT", true);
  vi.stubGlobal("EventSource", FakeSource);
  vi.stubGlobal("scrollTo", () => {});
  vi.spyOn(console, "error").mockImplementation(() => {});
  sessionStorage.clear();
  FakeSource.opened = [];
  cursor = 10;
  load = () => {};
  loads = 0;
});

afterEach(async () => {
  await act(async () => root.unmount());
  document.body.replaceChildren();
  vi.restoreAllMocks();
  vi.unstubAllGlobals();
  vi.useRealTimers();
});

const away = () => {
  throw new Error("The CMS is away");
};

it("shows the change once the CMS answers again, and follows from there", async () => {
  await show();
  expect(text()).toBe("Page 10");
  load = away;
  FakeSource.opened[0]!.change(11);
  await pass(1000);
  expect(text()).toBe("Failed");
  await pass(5000);
  load = () => {};
  cursor = 11;
  await pass(10_000);
  expect(text()).toBe("Page 11");
  expect(FakeSource.opened.map((s) => s.url)).toEqual(["/__aronia/preview/stream?since=10", "/__aronia/preview/stream?since=11"]);
  const before = loads;
  await pass(120_000);
  expect(loads).toBe(before);
});

it("stops trying when the person goes elsewhere", async () => {
  const router = await show();
  load = away;
  FakeSource.opened[0]!.change(11);
  await pass(1000);
  await act(async () => void router.navigate({ to: "/other" }));
  await pass(1000);
  const before = loads;
  await pass(120_000);
  expect([text(), loads]).toEqual(["Other", before]);
});

it("keeps the page while a slow refresh runs", async () => {
  await show();
  load = () => new Promise((resolve) => setTimeout(resolve, 5000));
  cursor = 11;
  FakeSource.opened[0]!.change(11);
  await pass(3000);
  expect(text()).toBe("Page 10");
  await pass(5000);
  expect(text()).toBe("Page 11");
  expect(FakeSource.opened).toHaveLength(1);
});
