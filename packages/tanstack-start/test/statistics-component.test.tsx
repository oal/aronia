// @vitest-environment happy-dom
// <AroniaStatistics> in a real router: what is counted, and when, as the visitor navigates in the browser.
import { StrictMode, act } from "react";
import { createRoot, type Root } from "react-dom/client";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { createMemoryHistory, createRootRoute, createRoute, createRouter, notFound, Outlet, RouterProvider } from "@tanstack/react-router";
import { AroniaPreview, AroniaStatistics, type PreviewSession } from "../src/index.js";

const counted: unknown[] = [];
vi.mock("@aronia-cms/client/statistics", () => ({
  countView: (page: { entry: string; locale: string }) => counted.push(`${page.entry} ${page.locale}`),
  countMissing: () => counted.push("missing"),
}));
vi.mock("@aronia-cms/react", async (actual) => ({ ...(await actual<object>()), PreviewBridge: () => null }));

const session = { kind: "preview", site: "main", changesets: [], shared: true, expiresAt: null } as unknown as PreviewSession;
let root: Root;

async function start(path: string, options: { preview?: boolean; loads?: string[] } = {}) {
  const rootRoute = createRootRoute({ component: Outlet });
  const page = createRoute({
    getParentRoute: () => rootRoute,
    path: "/$",
    loader: async ({ location }) => {
      options.loads?.push(location.pathname);
      await new Promise((resolve) => setTimeout(resolve, 5));
      if (location.pathname.startsWith("/retired")) throw notFound({ data: { gone: true } });
      if (location.pathname.startsWith("/gone")) throw notFound();
      return { page: { entry: { id: location.pathname.startsWith("/same") ? "same" : location.pathname, locale: "en" } } };
    },
    component: function Page() {
      const { page: loaded } = page.useLoaderData();
      return (
        <AroniaPreview session={options.preview ? session : null}>
          <AroniaStatistics page={loaded} />
        </AroniaPreview>
      );
    },
  });
  const own = createRoute({ getParentRoute: () => rootRoute, path: "/own", component: () => <p>The app's own</p> });
  const router = createRouter({
    routeTree: rootRoute.addChildren([page, own]),
    history: createMemoryHistory({ initialEntries: [path] }),
    defaultNotFoundComponent: () => <AroniaStatistics missing />,
  });
  const settle = () => act(() => new Promise((resolve) => setTimeout(resolve, 30)));
  await act(async () => root.render(<StrictMode><RouterProvider router={router as never} /></StrictMode>));
  await settle();
  const go = async (to: string) => {
    await act(() => router.navigate({ to } as never));
    await settle();
  };
  return { router, go, settle };
}

beforeEach(() => {
  (globalThis as { IS_REACT_ACT_ENVIRONMENT?: boolean }).IS_REACT_ACT_ENVIRONMENT = true;
  vi.stubGlobal("scrollTo", () => {});
  counted.length = 0;
  root = createRoot(document.body.appendChild(document.createElement("div")));
});
afterEach(async () => {
  await act(async () => root.unmount());
  document.body.innerHTML = "";
});

describe("AroniaStatistics", () => {
  it("counts each page once as the visitor goes from one to the next and back, with the page's own entry", async () => {
    const { go } = await start("/a");
    expect(counted).toEqual(["/a en"]);
    await go("/b");
    await go("/a");
    expect(counted).toEqual(["/a en", "/b en", "/a en"]);
    await go("/own");
    await go("/a");
    expect(counted.slice(3)).toEqual(["/a en"]);
  });

  it("counts another address of the same entry, and not another query, a refresh or a preload", async () => {
    const loads: string[] = [];
    const { go, router, settle } = await start("/same/1", { loads });
    await go("/same/1?page=2");
    await act(() => router.invalidate());
    await settle();
    await act(async () => void (await router.preloadRoute({ to: "/other" } as never)));
    expect(loads).toContain("/other");
    expect(counted).toEqual(["same en"]);
    await go("/same/2");
    expect(counted).toEqual(["same en", "same en"]);
  });

  it("counts an address that leads nowhere as missing", async () => {
    const { go } = await start("/gone");
    expect(counted).toEqual(["missing"]);
    await go("/a");
    await go("/gone/2");
    await go("/gone/3");
    expect(counted).toEqual(["missing", "/a en", "missing", "missing"]);
  });

  it("does not count a path gone for good (410) as missing", async () => {
    const { go } = await start("/retired");
    expect(counted).toEqual([]);
    await go("/gone");
    expect(counted).toEqual(["missing"]);
    await go("/retired/2");
    expect(counted).toEqual(["missing"]);
  });

  it("counts nothing in a preview", async () => {
    await start("/a", { preview: true });
    expect(counted).toEqual([]);
  });
});
