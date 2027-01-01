// One long section of the page tree as a list (docs/spec/13-admin.md#content): what it asks the core for, its address, and
// the way to the pages' order and back.
import { act, cleanup, fireEvent, screen, waitFor, within } from "@testing-library/react";
import { afterEach, beforeEach, describe, expect, it } from "vitest";
import { readContentSearch } from "../src/pages/content/ContentTree.js";
import { bigSite, bigSiteHost } from "../testing/bigSite.js";
import { changesets } from "../testing/fixtures.js";
import { axeViolations, fakeHost, renderAt, sizeWindow, type Call } from "./harness.js";

// Wide enough for the panel beside the page.
beforeEach(() => sizeWindow(1440, 900));
afterEach(() => {
  cleanup();
  sessionStorage.clear();
});

const under = bigSite.ids["Reading lists"]!;
const finds = (calls: readonly Call[]) =>
  calls
    .map((c) => new URL(c.path, "https://cms.example.com"))
    .filter((u) => u.pathname.endsWith("/entries") && u.searchParams.has("parent"))
    .map((u) => Object.fromEntries(u.searchParams));

describe("a long section", () => {
  it("lists the pages right under the page, to search and filter, in the address", async () => {
    const h = fakeHost(bigSiteHost());
    const { router } = renderAt(`/admin/content?under=${under}&status=changed`, h);
    expect(await screen.findByRole("heading", { level: 1, name: "Pages under Reading lists" })).toBeTruthy();
    const table = await screen.findByTestId("section-list");
    expect(within(table).getAllByRole("row")).toHaveLength(2);
    expect(within(table).getByRole("link", { name: "Reading list 45" })).toBeTruthy();
    expect(finds(h.calls)[0]).toEqual({ parent: under, sort: "-updatedAt", status: "changed", limit: "50" });
    // Deleted pages have no place in a section.
    expect(screen.queryByRole("radio", { name: "Deleted" })).toBeNull();
    expect(await axeViolations()).toEqual([]);

    fireEvent.click(screen.getByRole("radio", { name: "All" }));
    await waitFor(() => expect(within(screen.getByTestId("section-list")).getAllByRole("row")).toHaveLength(51));
    expect(screen.getByTestId("list-count").textContent).toBe("First 50 items");
    fireEvent.change(screen.getByTestId("list-search"), { target: { value: "list 120" } });
    await waitFor(() => expect(router.state.location.search).toEqual({ under, q: "list 120" }));
    await waitFor(() => expect(screen.getByTestId("list-count").textContent).toBe("11 items"));
    // Reading the tree's level of 2,140 pages is not what the list costs.
    expect(finds(h.calls).every((f) => f["limit"] === "50")).toBe(true);
  });

  it("says in words when a page is taken off the site, or should have been", async () => {
    const base = bigSiteHost();
    const h = fakeHost(async (call) => {
      const answer = (await base(call)) as { body: { items: { title: string }[] } } | undefined;
      if (!new URL(call.path, "https://cms.example.com").searchParams.has("sort") || !answer?.body.items) return answer as never;
      const [first, second, ...rest] = answer.body.items;
      const at = "2031-05-01T16:00:00Z";
      return { ...answer, body: { ...answer.body, items: [{ ...first, publishUntil: at }, { ...second, publishUntil: at, publishUntilFailed: { title: "No" } }, ...rest] } } as never;
    });
    renderAt(`/admin/content?under=${under}`, h);
    const [, first, second, third] = within(await screen.findByTestId("section-list")).getAllByRole("row");
    expect(first!.textContent).toMatch(/Unpublishes .*2031/);
    expect(second!.textContent).toMatch(/Still live after .*2031/);
    expect(third!.textContent).not.toMatch(/Unpublishes|Still live after/);
  });

  it("asks in the changeset the tab works in", async () => {
    sessionStorage.setItem("aronia:working-in", changesets.april);
    const h = fakeHost(bigSiteHost());
    renderAt(`/admin/content?under=${under}&changeset=${changesets.april}`, h);
    await screen.findByTestId("section-list");
    expect(finds(h.calls).length).toBeGreaterThan(0);
  });

  it("goes to the pages' order and back, with the focus on each one's heading", async () => {
    const { router } = renderAt(`/admin/content?under=${under}&q=list&sort=title`, fakeHost(bigSiteHost()));
    fireEvent.click(await screen.findByRole("link", { name: "Reorder" }));
    await waitFor(() => expect(router.state.location.search).toEqual({ under, order: true, q: "list", sort: "title" }));
    await waitFor(() => expect(screen.queryByTestId("list-panel")).toBeNull());
    expect(document.activeElement?.textContent).toBe("Pages under Reading lists");
    fireEvent.click(screen.getByRole("link", { name: "Back to list" }));
    await screen.findByTestId("section-list");
    expect(router.state.location.search).toEqual({ under, q: "list", sort: "title" });
    expect(document.activeElement?.textContent).toBe("Pages under Reading lists");
    await act(() => router.history.back());
    await waitFor(() => expect(screen.queryByTestId("section-list")).toBeNull());
  });

  it("has no order to change where there is no such page", async () => {
    renderAt("/admin/content?under=0195f3b0-0000-7000-8000-00000000dead", fakeHost(bigSiteHost()));
    await screen.findByRole("heading", { level: 1 });
    await waitFor(() => expect(screen.queryByText("Loading…")).toBeNull());
    expect(screen.queryByRole("link", { name: "Reorder" })).toBeNull();
    expect(screen.queryByRole("button", { name: "New page" })).toBeNull();
  });

  it("gives the focus back to the row that was opened", async () => {
    const { router } = renderAt(`/admin/content?under=${under}&sort=title`, fakeHost(bigSiteHost()));
    fireEvent.click(within(await screen.findByTestId("section-list")).getAllByRole("link")[3]!);
    await waitFor(() => expect(router.state.location.pathname).toContain("/entries/"));
    const id = router.state.location.pathname.split("/").at(-1)!;
    // The editor's script is loaded before the page changes (13, Pages that load when opened): wait for the list to go.
    await waitFor(() => expect(screen.queryByTestId("section-list")).toBeNull());
    await act(() => router.history.back());
    await screen.findByTestId("section-list");
    await waitFor(() => expect(document.activeElement?.getAttribute("href")).toContain(id));
  });

  it("makes a new page under it from the bar", async () => {
    renderAt(`/admin/content?under=${under}`, fakeHost(bigSiteHost()));
    fireEvent.click(await screen.findByRole("button", { name: "New page" }));
    expect(await screen.findByRole("dialog", { name: "New under Reading lists" })).toBeTruthy();
  });

  it("reads its filters from the address, and only with a page", () => {
    expect(readContentSearch({ under: "a", status: "draft", q: 12, type: "article", origin: "moved", mine: "1" })).toEqual({ under: "a", status: "draft", q: "12", type: "article", mine: true });
    // The order keeps the list's filters for the way back.
    expect(readContentSearch({ under: "a", order: "1", status: "draft" })).toEqual({ under: "a", order: true, status: "draft" });
    expect(readContentSearch({ status: "draft" })).toEqual({});
    expect(readContentSearch({ under: "a", deleted: "1" })).toEqual({ deleted: true });
  });
});
