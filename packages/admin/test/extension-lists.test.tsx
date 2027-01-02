// An extension's list page (docs/spec/13-admin.md#extensions): DocumentPage with its filters in the panel, its own
// search, the count, Clear filters, and one list at a time.
import { act, cleanup, fireEvent, render, screen, waitFor, within } from "@testing-library/react";
import { useEffect, useState, type ReactNode } from "react";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import type { AdminExtension, EditorProps, SectionProps } from "@aronia-cms/admin-extensions";
import type { AdminExtensionConfig } from "../src/config.js";
import { FormSections } from "../src/editor/Form.js";
import { resetExtensionEditorsForTests, resetExtensionReportsForTests } from "../src/extensions/ExtensionFieldEditor.js";
import { extensionLoader, resetExtensionsForTests } from "../src/extensions/loader.js";
import { DocumentPage, DocumentPart, FilterChoice, ListPage, NothingMatches, SectionLink, useSectionNavigate } from "../src/extensions/runtime.js";
import { FakeAdmin, testQueryClient } from "../testing/fakeHost.js";
import { formHost, ScratchForm, type Scratch } from "../testing/editorStory.js";
import { libraryHost } from "../testing/fixtures.js";
import { StoryRouter } from "../testing/StoryRouter.js";
import { fakeHost, renderAt, servicesFor, sizeWindow } from "./harness.js";

const BRANCHES: AdminExtensionConfig = {
  name: "branches",
  api: 1,
  base: "/admin/static/ext/branches/",
  script: "index-branches.js",
  styles: [],
  editors: ["branchList"],
  section: { titles: { en: "Branches", nb: "Avdelinger" }, icon: "clock", operations: ["entries.find"] },
};

const originalImportScript = extensionLoader.importScript;

beforeEach(() => {
  sizeWindow();
  resetExtensionsForTests();
  resetExtensionEditorsForTests();
  resetExtensionReportsForTests();
  extensionLoader.importScript = originalImportScript;
});

afterEach(() => {
  cleanup();
  resetExtensionsForTests();
  resetExtensionEditorsForTests();
  resetExtensionReportsForTests();
  extensionLoader.importScript = originalImportScript;
  vi.useRealTimers();
  vi.restoreAllMocks();
  sessionStorage.clear();
  localStorage.clear();
});

function serve(module: AdminExtension): void {
  extensionLoader.importScript = async () => ({ default: module });
}

function Throws(): never {
  throw new Error("filters broke");
}

function BranchListPage({ path, search }: { path: readonly string[]; search: Readonly<Record<string, string>> }) {
  const go = useSectionNavigate();
  const second = path[0] === "second";
  const q = second ? "" : (search["q"] ?? "");
  const show = second ? "all" : (search["show"] ?? "all");
  const all = [
    { id: "central", name: "Central", open: true },
    { id: "north", name: "North", open: false },
  ];
  if (!second && q === "boom") throw new Error("filters broke");
  const rows = second ? [] : all.filter((row) => (show === "all" || (show === "open") === row.open) && row.name.toLowerCase().includes(q.toLowerCase()));
  const write = (nextQ: string, nextShow: string) =>
    go([], { ...(nextQ ? { q: nextQ } : {}), ...(nextShow === "all" ? {} : { show: nextShow }) }, { replace: true });
  return (
    <ListPage
      title={second ? "People" : "Branches"}
      filters={{
        active: second || show === "all" ? 0 : 1,
        onClear: second ? () => undefined : () => write("", "all"),
        count: second ? { shown: 3, more: true } : { shown: rows.length },
        search: second ? undefined : { label: "Search", value: q, onChange: (next) => write(next, show), testId: "branch-search" },
        children: second ? (
          <FilterChoice
            label="Who"
            value="all"
            onChange={() => undefined}
            options={[
              { id: "all", label: "Everyone" },
              { id: "active", label: "Active" },
            ]}
          />
        ) : (
          <FilterChoice
            label="Show"
            value={show}
            onChange={(next) => write(q, next)}
            options={[
              { id: "all", label: "All", count: all.length },
              { id: "open", label: "Open", count: all.filter((row) => row.open).length },
              { id: "closed", label: "Closed", count: all.filter((row) => !row.open).length },
            ]}
          />
        ),
      }}
    >
      {second ? (
        <p>People rows</p>
      ) : (
        <>
          <p data-testid="rows">{rows.map((row) => row.name).join(", ") || "none"}</p>
          {rows.length === 0 ? <NothingMatches icon="search" title="No branches match" /> : null}
          <SectionLink path={["second"]}>Second list</SectionLink>
          <SectionLink path={["about"]}>About branches</SectionLink>
        </>
      )}
    </ListPage>
  );
}

function StageClearList({ path, search }: { path: readonly string[]; search: Readonly<Record<string, string>> }) {
  const go = useSectionNavigate();
  const q = search["q"] ?? "";
  const show = search["show"] === "open" ? "open" : "all";
  const write = (nextQ: string, nextShow: string) =>
    go(path, { ...(nextQ ? { q: nextQ } : {}), ...(nextShow === "all" ? {} : { show: nextShow }) }, { replace: true });
  return (
    <ListPage
      title="Branches"
      filters={{
        active: show === "all" ? 0 : 1,
        onClear: () => write("", "all"),
        count: { shown: 0 },
        search: { label: "Search", value: q, onChange: (next) => write(next, show), testId: "branch-search" },
        children: (
          <FilterChoice
            label="Show"
            value={show}
            onChange={(next) => write(q, next)}
            options={[
              { id: "all", label: "All" },
              { id: "open", label: "Open" },
            ]}
          />
        ),
      }}
    >
      <NothingMatches icon="search" title="No branches match" />
    </ListPage>
  );
}

function PartList() {
  return (
    <ListPage title="Branches" filters={{ active: 1, onClear: () => undefined, count: { shown: 0 } }}>
      <DocumentPart id="matches" title="Matches">
        <NothingMatches icon="search" title="No branches match" />
      </DocumentPart>
    </ListPage>
  );
}

function RedrawingList({ search }: { search: Readonly<Record<string, string>> }) {
  const go = useSectionNavigate();
  const [, setTick] = useState(0);
  useEffect(() => {
    const timer = setInterval(() => setTick((n) => n + 1), 100);
    return () => clearInterval(timer);
  }, []);
  const q = search["q"] ?? "";
  return (
    <ListPage
      title="Branches"
      filters={{
        active: q === "" ? 0 : 1,
        onClear: () => go([], {}, { replace: true }),
        count: { shown: 1 },
        search: { label: "Search", value: q, onChange: (next) => go([], next === "" ? {} : { q: next }, { replace: true }), testId: "branch-search" },
      }}
    >
      <p>Rows</p>
    </ListPage>
  );
}

function BrokenList() {
  return (
    <ListPage
      title="Broken list"
      filters={{
        active: 0,
        onClear: () => undefined,
        search: { label: "Search", value: "", onChange: () => undefined },
        children: <Throws />,
      }}
    >
      <p>Never shown</p>
    </ListPage>
  );
}

function TwoLists() {
  return (
    <>
      <ListPage title="First list" filters={{ active: 0, onClear: () => undefined }}>
        <p>First rows</p>
      </ListPage>
      <ListPage title="Second list" filters={{ active: 0, onClear: () => undefined }}>
        <p>Second rows</p>
      </ListPage>
    </>
  );
}

function branchesModule(): AdminExtension {
  return {
    section: {
      component: function BranchesSection({ path, search }: SectionProps) {
        if (path[0] === "about") {
          return (
            <DocumentPage title="About branches">
              <p>Where the branches are.</p>
              <SectionLink path={[]}>All branches</SectionLink>
            </DocumentPage>
          );
        }
        if (path[0] === "broken") return <BrokenList />;
        if (path[0] === "redraw") return <RedrawingList search={search} />;
        if (path[0] === "stage") return <StageClearList path={path} search={search} />;
        if (path[0] === "part") return <PartList />;
        if (path[0] === "two") return <TwoLists />;
        return <BranchListPage path={path} search={search} />;
      },
    },
  };
}

function open(path: string, options: { width?: number; module?: AdminExtension } = {}) {
  if (options.width !== undefined) sizeWindow(options.width, 900);
  serve(options.module ?? branchesModule());
  return renderAt(path, fakeHost(libraryHost()), { extensions: [BRANCHES] });
}

describe("an extension's list page", () => {
  it("draws its filters in the panel, with the count and the active count in all three places, search included", async () => {
    open("/admin/branches?q=central&show=open");
    const heading = await screen.findByRole("heading", { level: 1, name: "Branches" });
    expect(heading).toBeTruthy();
    expect(screen.queryByTestId("list-filters")).toBeNull();
    const panel = within(await screen.findByTestId("list-panel"));
    expect(panel.getByRole("heading", { level: 2, name: "Branches" })).toBeTruthy();
    expect(panel.getByTestId("list-count").textContent).toBe("1 item");
    expect(panel.getByText("2 active filters")).toBeTruthy();
    expect(panel.getByRole<HTMLInputElement>("searchbox", { name: "Search" }).value).toBe("central");
    expect(panel.getByRole("radio", { name: /Open.*1/ })).toBeTruthy();
    expect(panel.getByRole("radio", { name: /Closed.*1/ })).toBeTruthy();
    expect(screen.getByTestId("rows").textContent).toBe("Central");

    // Back to the site's pages: the stage's button and the way back to the filters both count them too.
    fireEvent.click(panel.getByRole("button", { name: "Site pages" }));
    await waitFor(() => expect(document.querySelector<HTMLElement>(".site-tab")?.hidden).toBe(false));
    expect(screen.getByTestId("list-filters-back").textContent).toContain("Filters for Branches");
    expect(screen.getByTestId("list-filters-back").textContent).toContain("2 active");
    expect(screen.getByTestId("list-filters").textContent).toContain("Search and filter");
    expect(screen.getByTestId("list-filters").textContent).toContain("2 active");

    // Without a search, the search counts for nothing.
    fireEvent.click(screen.getByTestId("list-filters-back"));
    const again = await screen.findByTestId("list-panel");
    expect(within(again).getByText("2 active filters")).toBeTruthy();
    cleanup();
    open("/admin/branches?show=open");
    const withoutSearch = within(await screen.findByTestId("list-panel"));
    expect(withoutSearch.getByText("1 active filter")).toBeTruthy();
    expect(withoutSearch.getByTestId("list-count").textContent).toBe("1 item");
    fireEvent.click(withoutSearch.getByRole("button", { name: "Site pages" }));
    await waitFor(() => expect(screen.getByTestId("list-filters")).toBeTruthy());
    expect(screen.getByTestId("list-filters").textContent).toContain("1 active");
    expect(screen.getByTestId("list-filters-back").textContent).toContain("1 active");
  });

  it("clears the search and the filters from the panel, and puts the focus on the list's name", async () => {
    const { router } = open("/admin/branches?q=central&show=open");
    const panel = within(await screen.findByTestId("list-panel"));
    fireEvent.click(panel.getByRole("button", { name: "Clear filters" }));
    await waitFor(() => expect(router.state.location.search).toEqual({}));
    const heading = within(screen.getByTestId("list-panel")).getByRole("heading", { level: 2, name: "Branches" });
    await waitFor(() => expect(document.activeElement).toBe(heading));
    expect(within(screen.getByTestId("list-panel")).queryByText(/active filters?/)).toBeNull();
    expect(within(screen.getByTestId("list-panel")).getByTestId("list-count").textContent).toBe("2 items");
  });

  it("drops a pending search when Clear filters on the empty list is pressed at once, and empties the box", async () => {
    const { router } = open("/admin/branches/stage?show=open");
    const main = within(await screen.findByRole("main"));
    const clear = await main.findByRole("button", { name: "Clear filters" });
    const searchbox = screen.getByTestId<HTMLInputElement>("branch-search");
    fireEvent.change(searchbox, { target: { value: "cen" } });
    fireEvent.click(clear);
    await waitFor(() => expect(router.state.location.search).toEqual({}));
    await act(async () => {
      await new Promise((resolve) => setTimeout(resolve, 350));
    });
    expect(router.state.location.search).toEqual({});
    expect(screen.getByTestId<HTMLInputElement>("branch-search").value).toBe("");
  });

  it("draws NothingMatches in a card with Clear filters when filters are set, and the heading takes the focus", async () => {
    const { router } = open("/admin/branches?q=none");
    const main = within(await screen.findByRole("main"));
    const empty = await main.findByText("No branches match");
    expect(empty.closest(".card")).not.toBeNull();
    fireEvent.click(main.getByRole("button", { name: "Clear filters" }));
    await waitFor(() => expect(router.state.location.search).toEqual({}));
    await waitFor(() => expect(document.activeElement).toBe(screen.getByRole("heading", { level: 1, name: "Branches" })));
    expect(screen.getByTestId("rows").textContent).toBe("Central, North");
  });

  it("draws EmptyDocument, without a filter button, when no filters are set and the list is empty", async () => {
    const Empty = () => (
      <ListPage title="Branches" filters={{ active: 0, onClear: () => undefined, count: null }}>
        <NothingMatches icon="search" title="No branches match" />
      </ListPage>
    );
    open("/admin/branches", { width: 1440, module: { section: { component: Empty } } });
    expect(await screen.findByText("No branches match")).toBeTruthy();
    expect(within(screen.getByRole("main")).queryByRole("button", { name: "Clear filters" })).toBeNull();
    expect(screen.getByTestId("list-count").textContent).toBe("");
  });

  it("puts the list first below 1180 px, opens the panel at its search, writes after a pause and at Enter, keeps history, and comes back with its filters", async () => {
    const shown = open("/admin/settings", { width: 800 });
    await screen.findByRole("heading", { level: 1 });
    await act(async () => {
      await shown.router.navigate({ to: "/$section/$", params: { section: "branches", _splat: "" }, search: { q: "central", show: "open" } });
    });
    await screen.findByRole("heading", { level: 1, name: "Branches" });
    expect(screen.getByTestId("panel").hidden).toBe(true);
    const steps = shown.router.history.length;
    const button = await screen.findByTestId("list-filters");
    expect(button.textContent).toContain("Search and filter");
    expect(button.textContent).toContain("2 active");
    fireEvent.click(button);
    const searchbox = await waitFor(() => screen.getByTestId<HTMLInputElement>("branch-search"));
    await waitFor(() => expect(document.activeElement).toBe(searchbox));
    expect(searchbox.value).toBe("central");
    expect(screen.queryByTestId("list-filters")).toBeNull();

    fireEvent.change(searchbox, { target: { value: " north " } });
    await waitFor(() => expect(shown.router.state.location.search).toEqual({ q: "north", show: "open" }));
    expect(shown.router.history.length).toBe(steps);
    expect(screen.getByTestId("rows").textContent).toBe("none");
    fireEvent.keyDown(searchbox, { key: "Enter" });
    await waitFor(() => expect(screen.getByTestId("panel").hidden).toBe(true));
    expect(shown.router.state.location.search).toEqual({ q: "north", show: "open" });

    act(() => shown.router.history.back());
    await waitFor(() => expect(shown.router.state.location.pathname).toBe("/settings"));
    act(() => shown.router.history.forward());
    await screen.findByRole("heading", { level: 1, name: "Branches" });
    expect(shown.router.state.location.search).toEqual({ q: "north", show: "open" });
    fireEvent.click(screen.getByTestId("list-filters"));
    const back = await waitFor(() => screen.getByTestId<HTMLInputElement>("branch-search"));
    await waitFor(() => expect(back.value).toBe("north"));
    expect((within(screen.getByTestId("list-panel")).getByRole("radio", { name: /Open/ }) as HTMLInputElement).checked).toBe(true);
  });

  it("sends the search after a pause even while the page redraws every 100 ms", async () => {
    const { router } = open("/admin/branches/redraw");
    const searchbox = await screen.findByRole<HTMLInputElement>("searchbox", { name: "Search" });
    fireEvent.change(searchbox, { target: { value: "central" } });
    await waitFor(() => expect(router.state.location.search).toEqual({ q: "central" }), { timeout: 1_000 });
  });

  it("shows the Filters button, without a search box, on a list without a search", async () => {
    open("/admin/branches/second", { width: 800 });
    const button = await screen.findByTestId("list-filters");
    expect(button.textContent).toContain("Filters");
    expect(button.textContent).not.toContain("Search and filter");
    fireEvent.click(button);
    const panel = within(await screen.findByTestId("list-panel"));
    expect(panel.queryByRole("searchbox")).toBeNull();
    expect(panel.getByRole("radio", { name: "Everyone" })).toBeTruthy();
  });

  it("goes from one list to another with the second list's filters, after the first went back to the site's pages", async () => {
    open("/admin/branches");
    const first = within(await screen.findByTestId("list-panel"));
    expect(first.getByRole("heading", { level: 2, name: "Branches" })).toBeTruthy();
    fireEvent.click(first.getByRole("button", { name: "Site pages" }));
    await waitFor(() => expect(document.querySelector<HTMLElement>(".site-tab")?.hidden).toBe(false));
    fireEvent.click(screen.getByRole("link", { name: "Second list" }));
    const second = within(await screen.findByTestId("list-panel"));
    expect(await second.findByRole("heading", { level: 2, name: "People" })).toBeTruthy();
    expect(document.querySelector<HTMLElement>(".site-tab")?.hidden).toBe(true);
    expect(second.queryByRole("searchbox")).toBeNull();
    expect(second.getByTestId("list-count").textContent).toBe("First 3 items");
    expect(second.getByRole("radio", { name: "Everyone" })).toBeTruthy();
  });

  it("gives the panel back to a DocumentPage and to the rest of the admin, and takes it again on return", async () => {
    const { router } = open("/admin/branches");
    await screen.findByTestId("list-panel");
    fireEvent.click(screen.getByRole("link", { name: "About branches" }));
    await screen.findByRole("heading", { level: 1, name: "About branches" });
    expect(screen.queryByTestId("list-panel")).toBeNull();
    await waitFor(() => expect(document.querySelector<HTMLElement>(".site-tab")?.hidden).toBe(false));
    fireEvent.click(screen.getByRole("link", { name: "All branches" }));
    await screen.findByRole("heading", { level: 1, name: "Branches" });
    expect(await screen.findByTestId("list-panel")).toBeTruthy();
    await act(async () => {
      await router.navigate({ to: "/settings" });
    });
    await waitFor(() => expect(screen.queryByTestId("list-panel")).toBeNull());
    await waitFor(() => expect(document.querySelector<HTMLElement>(".site-tab")?.hidden).toBe(false));
  });

  it("shows the failure page for a throw in the filters, and gives the panel back", async () => {
    const errors = vi.spyOn(console, "error").mockImplementation(() => undefined);
    open("/admin/branches/broken");
    const failed = await screen.findByTestId("section-failed");
    expect(failed.getAttribute("data-kind")).toBe("render");
    expect(failed.textContent).toContain("This section stopped working");
    await waitFor(() => expect(document.activeElement).toBe(within(failed).getByRole("heading", { level: 1, name: "Branches" })));
    await waitFor(() => expect(document.querySelector<HTMLElement>(".site-tab")?.hidden).toBe(false));
    expect(errors.mock.calls.flat().map((part) => String(part)).join(" ")).toContain("filters broke");
  });

  it("keeps the panel open when it is opened on a failure page below 1180 px", async () => {
    vi.spyOn(console, "error").mockImplementation(() => undefined);
    open("/admin/branches/broken", { width: 390 });
    const failed = await screen.findByTestId("section-failed");
    await waitFor(() => expect(document.activeElement).toBe(within(failed).getByRole("heading", { level: 1, name: "Branches" })));
    expect(screen.getByTestId("panel").hidden).toBe(true);
    fireEvent.click(screen.getByTestId("panel-toggle"));
    await waitFor(() => expect(screen.getByTestId("panel").hidden).toBe(false));
    await act(async () => {
      await new Promise((resolve) => setTimeout(resolve, 100));
    });
    expect(screen.getByTestId("panel").hidden).toBe(false);
  });

  it("closes a panel over the page and focuses the failure page's heading when typing makes the filters throw", async () => {
    const errors = vi.spyOn(console, "error").mockImplementation(() => undefined);
    open("/admin/branches", { width: 800 });
    await screen.findByRole("heading", { level: 1, name: "Branches" });
    expect(screen.getByTestId("panel").hidden).toBe(true);
    fireEvent.click(await screen.findByTestId("list-filters"));
    const searchbox = await waitFor(() => screen.getByTestId<HTMLInputElement>("branch-search"));
    expect(screen.getByTestId("panel").hidden).toBe(false);
    fireEvent.change(searchbox, { target: { value: "boom" } });
    const failed = await screen.findByTestId("section-failed");
    await waitFor(() => expect(screen.getByTestId("panel").hidden).toBe(true));
    await waitFor(() => expect(document.activeElement).toBe(within(failed).getByRole("heading", { level: 1, name: "Branches" })));
    expect(errors.mock.calls.flat().map((part) => String(part)).join(" ")).toContain("filters broke");
  });

  it("draws NothingMatches inside a DocumentPart without a second card", async () => {
    open("/admin/branches/part");
    const empty = await screen.findByText("No branches match");
    let cards = 0;
    for (let node: Element | null = empty; node !== null; node = node.parentElement) {
      if (node.classList.contains("card")) cards += 1;
    }
    expect(cards).toBe(1);
    expect(within(empty.closest(".card") as HTMLElement).getByRole("button", { name: "Clear filters" })).toBeTruthy();
  });

  it("logs a console error when a second ListPage is mounted, and forgets it when one unmounts", async () => {
    const errors = vi.spyOn(console, "error").mockImplementation(() => undefined);
    open("/admin/branches/two");
    expect(await screen.findByRole("heading", { level: 1, name: "First list" })).toBeTruthy();
    expect(screen.getByRole("heading", { level: 1, name: "Second list" })).toBeTruthy();
    expect(errors.mock.calls.flat().map((part) => String(part)).join(" ")).toContain("only one ListPage");
    cleanup();
    resetExtensionsForTests();
    errors.mockClear();
    open("/admin/branches");
    await screen.findByRole("heading", { level: 1, name: "Branches" });
    expect(errors.mock.calls.flat().map((part) => String(part)).join(" ")).not.toContain("only one ListPage");
  });
});

describe("ListPage in a field editor", () => {
  const scratch: Scratch = {
    fields: [{ key: "week", kind: "text", label: "Week", editor: "branches/branchList", nullable: true }],
    values: { week: "2026-W01" },
  };

  function showEditor(component: (props: EditorProps) => ReactNode) {
    const host = fakeHost(formHost(scratch));
    extensionLoader.importScript = async () => ({ default: { editors: { branchList: { component } } } });
    return render(
      <FakeAdmin services={servicesFor(host, { extensions: [BRANCHES] })} queries={testQueryClient()}>
        <StoryRouter path="/entries/sample">
          <ScratchForm scratch={scratch}>
            {(view) => (
              <form className="editor-form" aria-label="Sample" onSubmit={(event) => event.preventDefault()}>
                <FormSections fields={view.type.fields} owner={{ type: "sample" }} />
              </form>
            )}
          </ScratchForm>
        </StoryRouter>
      </FakeAdmin>,
    );
  }

  it.each([
    ["ListPage", () => <ListPage title="Branches" filters={{ active: 0, onClear: () => undefined }} />, "ListPage can only be used inside an admin section."],
    ["NothingMatches", () => <NothingMatches icon="search" title="Nothing" />, "NothingMatches can only be used inside a ListPage."],
  ])("falls back to the built-in editor and names %s outside a section", async (_name, draw, text) => {
    const errors = vi.spyOn(console, "error").mockImplementation(() => undefined);
    showEditor(() => draw());
    expect(await screen.findByTestId("extension-fallback")).toBeTruthy();
    expect(screen.getByRole("textbox", { name: "Week" })).toBeTruthy();
    expect(errors.mock.calls.flat().map((part) => (part instanceof Error ? part.message : String(part))).join(" ")).toContain(text);
  });
});
