// A page that is being left stays mounted while the next page's script loads (docs/spec/13-admin.md#pages-that-load-when-opened).
// It must not change the address by itself in the meantime: scheduling a page that was never published goes to its
// changeset, not back into the entry, and leaves the tab in the shared draft.
import { cleanup, fireEvent, render, screen, waitFor, within } from "@testing-library/react";
import { createMemoryHistory, createRootRoute, createRoute, createRouter, Outlet, RouterProvider, useNavigate, useParams } from "@tanstack/react-router";
import { useEffect, useLayoutEffect } from "react";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { REFRESH_MS } from "../src/editor/session.js";
import { lazyPage } from "../src/lazyPage.js";
import { useAutoNavigate } from "../src/navigation.js";
import { accessOf, fakeHost, renderAt, sizeWindow, type Answer, type Call, type Json } from "./harness.js";

const slowReview = vi.hoisted(() => {
  let release!: () => void;
  const gate = new Promise<void>((resolve) => {
    release = resolve;
  });
  return { gate, release: () => release() };
});

vi.mock("../src/pages/ChangesetReview.js", async () => {
  await slowReview.gate;
  const { createElement } = await import("react");
  return { ChangesetReview: () => createElement("div", { "data-testid": "review-says" }, "Scheduled changeset") };
});

// The page before stays while the next page's script loads, long enough to be checked while it does.
vi.mock("../src/lazyPage.js", async (importOriginal) => {
  const actual = await importOriginal<typeof import("../src/lazyPage.js")>();
  return { ...actual, PAGE_PENDING_MS: 5000 };
});

const BASE = "/api/authoring/v1";
const CS = "0195f3b0-1a2b-7c3d-8e4f-5a6b7c8d9e51";
const HERE = "0195f3b0-1a2b-7c3d-8e4f-5a6b7c8d9e01";
const KEY = "aronia:working-in";
const urlOf = (call: Call) => new URL(call.path, "https://cms.example.com");
const pathOf = (call: Call) => urlOf(call).pathname.slice(BASE.length);
const isDry = (call: Call) => urlOf(call).searchParams.get("dryRun") === "true";

const manifest: Json = {
  types: [
    {
      key: "article",
      name: "Article",
      label: "Article",
      kind: "page",
      localized: true,
      titleField: "heading",
      fields: [
        { key: "slug", kind: "slug", builtIn: true, required: true, localized: true, nullable: false },
        { key: "heading", kind: "text", label: "Heading", localized: true, nullable: true },
        { key: "summary", kind: "text", label: "Summary", localized: true, nullable: true },
      ],
    },
  ],
};
const operations = ["access.mine", "entries.find", "entries.get", "entries.update", "entries.publish", "drafts.list", "schema.get", "changesets.get", "changesets.list", "changesets.create", "changesets.addEntry", "changesets.requestReview", "entries.approvers", "changesets.schedule", "changesets.abandon"];
const ola = { kind: "user", id: "ola@example.com", client: null, name: "Ola Nordmann" };

function host() {
  const changeset = { made: false, title: "", state: "open", entries: [] as string[], publishAt: null as string | null };
  const view = (): Json => ({
    id: CS, title: changeset.title || "Winter hours", description: null, kind: "named", state: changeset.state, owner: ola, publishAt: changeset.publishAt, version: 1 + changeset.entries.length, contentHash: `sha256:${changeset.entries.length}`,
    createdAt: "2026-11-29T09:00:00Z", updatedAt: "2026-11-29T09:00:00Z", publishedAt: null, reviewRequestedAt: null, failure: null, conflicts: 0, authors: [], warnings: [],
    entries: changeset.entries.map((e) => ({ id: e, type: "article", title: "Winter hours", created: false, parts: [{ locale: "en", revision: 3, changedFields: ["summary"], conflicts: [] }], changes: [] })),
    review: { requested: null, approvals: [], rejected: null, approved: false, approvalStale: false, approvalPath: "", history: [], authors: [] },
  });
  const entryBody = (): Json => ({
    id: HERE, type: "article", locale: "en",
    sys: { site: "main", version: null, revision: 3, status: "unpublished", title: "Winter hours", url: null, locales: ["en"], createdAt: "2026-11-01T08:00:00Z", updatedAt: "2026-11-29T09:00:00Z", publishedAt: null, firstPublishedAt: null, parent: null, leases: [] },
    fields: { slug: "winter-hours", heading: "Winter hours", summary: "Open ten to three." },
  });
  const token = (call: Call, value: string) => (isDry(call) ? { headers: { "aronia-confirm-token": value } } : {});
  const answer = (call: Call): Answer => {
    const path = pathOf(call);
    if (path === "/access") return { status: 200, body: accessOf({ operations }) };
    if (path === "/schema") return { status: 200, body: { hash: "h", applied: true, appliedHash: "h", manifest } };
    if (path === "/entries" && call.method === "GET") return { status: 200, body: { items: [{ id: HERE, type: "article", locale: "en", title: "Winter hours", status: "unpublished", site: "main", hasDraftChanges: true, url: null, locales: [], parent: null, updatedAt: "2026-11-29T09:59:00Z", lastEdit: { at: "2026-11-29T09:59:00Z", by: ola }, leases: [] }], next: null } };
    if (path === "/changesets" && call.method === "POST") {
      changeset.made = true;
      changeset.title = String((call.body as { title: string }).title);
      return { status: 201, body: view() };
    }
    if (path === `/changesets/${CS}/entries`) {
      const { entry } = call.body as { entry: string };
      if (!isDry(call) && !changeset.entries.includes(entry)) changeset.entries.push(entry);
      return { status: 200, body: view(), ...token(call, `move-${entry}`) };
    }
    if (path === `/changesets/${CS}/schedule`) {
      if (!isDry(call)) Object.assign(changeset, { state: "scheduled", publishAt: (call.body as { publishAt: string }).publishAt });
      return { status: 200, body: view(), ...token(call, "schedule") };
    }
    if (path === `/changesets/${CS}/abandon`) return { status: 200, body: { ...(view() as object), state: "abandoned" } as Json, ...token(call, "abandon") };
    if (path === `/changesets/${CS}`) return { status: 200, body: view() };
    const [, entry = "", rest = ""] = /^\/entries\/([^/]+)(?:\/(.*))?$/.exec(path) ?? [];
    if (entry !== HERE) return undefined;
    if (rest === "drafts") {
      const at = changeset.entries.includes(entry)
        ? { changeset: { id: CS, title: changeset.title, kind: "named", state: changeset.state, owner: ola }, locale: "en", revision: 3, changedFields: ["summary"], conflicts: 0, updatedBy: ola, updatedAt: "2026-11-29T09:00:00Z" }
        : { changeset: null, locale: "en", revision: 3, changedFields: ["summary"], conflicts: 0, updatedBy: ola, updatedAt: "2026-11-29T09:00:00Z" };
      return { status: 200, body: { entry, items: [at], changes: [] } };
    }
    if (rest === "") return { status: 200, body: entryBody() };
    if (rest === "events") return { status: 200, body: { items: [], next: null } };
    if (rest === "leases") return { status: 200, body: { entry, locale: "en", changeset: null, held: true, lease: null, takenOver: false, renewAfter: 30 } };
    if (rest === "publish") {
      return {
        status: 200,
        body: {
          entry: entryBody(), draft: null, unchanged: false, dryRun: isDry(call), undo: null, links: { preview: null, admin: null, live: null },
          changes: [{ path: "summary", before: "Open nine to five.", after: "Open ten to three." }],
          warnings: [],
          published: { version: "v2", number: 2, routes: [], parts: [{ locale: "en", version: "v2", number: 2 }], locales: ["en"] },
        },
        ...token(call, `publish-${entry}`),
      };
    }
    return undefined;
  };
  return { fake: fakeHost(answer), changeset };
}

beforeEach(() => {
  sizeWindow();
  sessionStorage.clear();
  localStorage.clear();
});
afterEach(cleanup);

describe("scheduling a page that was never published", () => {
  it("goes to its changeset, shows its review and leaves the tab in the shared draft, though the page script is slow", async () => {
    const intervals = vi.spyOn(globalThis, "setInterval");
    const { fake } = host();
    const { router } = renderAt(`/admin/entries/${HERE}?locale=en&mode=edit`, fake);
    fireEvent.click(await screen.findByTestId("editor-publish"));
    const dialog = await screen.findByTestId("publish-entry");
    await waitFor(() => expect(within(dialog).getByTestId<HTMLButtonElement>("publish-schedule").disabled).toBe(false));
    fireEvent.click(within(dialog).getByTestId("publish-schedule"));
    fireEvent.change(within(dialog).getByTestId("schedule-date"), { target: { value: "2030-12-02" } });
    fireEvent.change(within(dialog).getByTestId("schedule-time"), { target: { value: "09:00" } });
    fireEvent.click(within(dialog).getByTestId("publish-schedule-confirm"));
    // The review's script is slow: the editor stays mounted while the router is on its way to the changeset.
    await waitFor(() => expect(router.state.status).toBe("pending"));
    expect(router.state.location.pathname).toBe(`/changesets/${CS}`);
    // The form reads its draft again meanwhile and finds the entry moved into the scheduled changeset.
    const draftsBefore = fake.calls.filter((call) => pathOf(call) === `/entries/${HERE}/drafts`).length;
    for (const [read, ms] of intervals.mock.calls) if (ms === REFRESH_MS && typeof read === "function") read();
    intervals.mockRestore();
    await waitFor(() => expect(fake.calls.filter((call) => pathOf(call) === `/entries/${HERE}/drafts`).length).toBeGreaterThan(draftsBefore));
    await new Promise((resolve) => setTimeout(resolve, 100));
    // It does not follow it there: the review is still where the person is going.
    expect(router.state.location.pathname).toBe(`/changesets/${CS}`);
    expect(sessionStorage.getItem(KEY)).toBeNull();
    slowReview.release();
    const says = await screen.findByTestId("review-says");
    expect(says.isConnected).toBe(true);
    expect(router.state.location.pathname).toBe(`/changesets/${CS}`);
    expect(sessionStorage.getItem(KEY)).toBeNull();
  });
});

describe("a page that stays mounted while the next one loads", () => {
  function oldPageRouter() {
    let release!: () => void;
    const gate = new Promise<void>((resolve) => {
      release = resolve;
    });
    const Slow = lazyPage(async () => {
      await gate;
      return { default: () => <h1 data-testid="slow">Slow page</h1> };
    });
    function Old() {
      const autoNavigate = useAutoNavigate();
      const navigate = useNavigate();
      return (
        <>
          <h1>Old page</h1>
          <button type="button" onClick={() => void autoNavigate({ to: "/elsewhere" } as never)}>
            Automatic elsewhere
          </button>
          <button type="button" onClick={() => void navigate({ to: "/elsewhere" } as never)}>
            Person elsewhere
          </button>
        </>
      );
    }
    const rootRoute = createRootRoute({ component: () => <Outlet /> });
    const oldRoute = createRoute({ getParentRoute: () => rootRoute, path: "/old", component: Old });
    const slowRoute = createRoute({ getParentRoute: () => rootRoute, path: "/slow", component: Slow });
    const elsewhereRoute = createRoute({ getParentRoute: () => rootRoute, path: "/elsewhere", component: () => <h1 data-testid="elsewhere">Elsewhere</h1> });
    const router = createRouter({
      routeTree: rootRoute.addChildren([oldRoute, slowRoute, elsewhereRoute]),
      history: createMemoryHistory({ initialEntries: ["/old"] }),
      defaultPreload: false,
      defaultPendingMs: 0,
      defaultPendingMinMs: 0,
    });
    render(<RouterProvider router={router} />);
    return { router, release };
  }

  it("does not change the address by itself while the router is on its way to another path", async () => {
    const { router, release } = oldPageRouter();
    await screen.findByText("Old page");
    void router.navigate({ to: "/slow" } as never);
    await waitFor(() => expect(router.state.status).toBe("pending"));
    expect(router.state.location.pathname).toBe("/slow");
    fireEvent.click(screen.getByRole("button", { name: "Automatic elsewhere" }));
    await new Promise((resolve) => setTimeout(resolve, 50));
    expect(router.state.location.pathname).toBe("/slow");
    expect(screen.getByText("Old page")).toBeTruthy();
    release();
    await screen.findByTestId("slow");
    expect(router.state.location.pathname).toBe("/slow");
    expect(router.state.status).toBe("idle");
  });

  it.each(["/entries/$id", "/entries/$id/"])("lets a page at %s that stays mounted for the next one change its new address by itself", async (path) => {
    function Entry() {
      const autoNavigate = useAutoNavigate();
      const { id } = useParams({ strict: false }) as { id: string };
      useEffect(() => {
        if (id === "b") void autoNavigate({ to: path, params: { id }, search: { mode: "edit" }, replace: true } as never);
      }, [autoNavigate, id]);
      return <h1>Entry {id}</h1>;
    }
    const rootRoute = createRootRoute({ component: () => <Outlet /> });
    const layoutRoute = createRoute({ getParentRoute: () => rootRoute, path: "/entries", component: () => <Outlet /> });
    const entryRoute = createRoute({ getParentRoute: () => layoutRoute, path: path.replace("/entries", ""), component: Entry });
    const router = createRouter({ routeTree: rootRoute.addChildren([layoutRoute.addChildren([entryRoute])]), history: createMemoryHistory({ initialEntries: ["/entries/a"] }), defaultPreload: false });
    render(<RouterProvider router={router} />);
    await screen.findByText("Entry a");
    void router.navigate({ to: path, params: { id: "b" } } as never);
    await screen.findByText("Entry b");
    await waitFor(() => expect(router.state.location.search).toEqual({ mode: "edit" }));
    expect(router.state.location.pathname.replace(/\/$/, "")).toBe("/entries/b");
  });

  it("lets a navigation the person made win over the pending one", async () => {
    const { router, release } = oldPageRouter();
    await screen.findByText("Old page");
    void router.navigate({ to: "/slow" } as never);
    await waitFor(() => expect(router.state.status).toBe("pending"));
    fireEvent.click(screen.getByRole("button", { name: "Person elsewhere" }));
    await screen.findByTestId("elsewhere");
    expect(router.state.location.pathname).toBe("/elsewhere");
    release();
  });

  it("lets the page that just arrived change its address by itself", async () => {
    let release!: () => void;
    const gate = new Promise<void>((resolve) => {
      release = resolve;
    });
    function Arrived() {
      const autoNavigate = useAutoNavigate();
      useLayoutEffect(() => {
        void autoNavigate({ to: "/arrived", search: { mode: "edit" }, replace: true } as never);
      }, [autoNavigate]);
      return <h1>Arrived</h1>;
    }
    const Slow = lazyPage(async () => {
      await gate;
      return { default: Arrived };
    });
    const rootRoute = createRootRoute({ component: () => <Outlet /> });
    const oldRoute = createRoute({ getParentRoute: () => rootRoute, path: "/old", component: () => <h1>Old page</h1> });
    const slowRoute = createRoute({ getParentRoute: () => rootRoute, path: "/slow", component: Slow });
    const arrivedRoute = createRoute({ getParentRoute: () => rootRoute, path: "/arrived", component: () => <h1>Arrived at edit</h1> });
    const router = createRouter({
      routeTree: rootRoute.addChildren([oldRoute, slowRoute, arrivedRoute]),
      history: createMemoryHistory({ initialEntries: ["/old"] }),
      defaultPreload: false,
      defaultPendingMs: 0,
      defaultPendingMinMs: 0,
    });
    render(<RouterProvider router={router} />);
    await screen.findByText("Old page");
    void router.navigate({ to: "/slow" } as never);
    await waitFor(() => expect(router.state.status).toBe("pending"));
    release();
    await screen.findByText("Arrived at edit");
    expect(router.state.location.pathname).toBe("/arrived");
    expect(router.state.location.search).toEqual({ mode: "edit" });
  });
});
