// The panel's Site tab against the fake host (docs/spec/13-admin.md#content): the page tree to pick from, what else the
// site has, and the page on the stage marked in either. The large site is testing/bigSite.ts; the stage's own tree, with
// moves and actions, is in content.test.tsx.
import { act, cleanup, fireEvent, render, screen, waitFor, within } from "@testing-library/react";
import { Link, useRouterState } from "@tanstack/react-router";
import { afterEach, beforeEach, describe, expect, it } from "vitest";
import { Frame } from "../src/components/Shell.js";
import { useOnStage, type Staged } from "../src/components/frame.js";
import { bigSite, bigSiteHost } from "../testing/bigSite.js";
import { FakeAdmin, testQueryClient } from "../testing/fakeHost.js";
import { changesets, ids, libraryHost } from "../testing/fixtures.js";
import { StoryRouter } from "../testing/StoryRouter.js";
import { accessOf, axeViolations, fakeHost, servicesFor, sizeWindow, type Call, type Handler } from "./harness.js";

beforeEach(() => sizeWindow());
afterEach(() => {
  cleanup();
  sessionStorage.clear();
});

const url = (call: Call) => new URL(call.path, "https://cms.example.com");
const treeCalls = (h: ReturnType<typeof fakeHost>) => h.calls.filter((c) => url(c).pathname.endsWith("/sites/main/tree"));
const big = (title: string) => bigSite.ids[title]!;

function OnStage({ staged, title }: { staged: Staged; title: string }) {
  useOnStage(staged, title);
  return null;
}

/** A page that says where it is, may tell the frame what it shows, and links to another entry (as the palette does). */
function Page({ staged, title, other }: { staged: Staged | null; title: string; other: string | null }) {
  const at = useRouterState({ select: (s) => s.location.href });
  return (
    <>
      <h1>A page</h1>
      <p data-testid="at">{at}</p>
      {other ? <Link to="/entries/$id" params={{ id: other }}>Elsewhere</Link> : null}
      {staged ? <OnStage staged={staged} title={title} /> : null}
    </>
  );
}

function show(handler: Handler, path: string, options: { staged?: Staged; title?: string; other?: string; language?: string } = {}) {
  const h = fakeHost(handler);
  const queries = testQueryClient();
  const services = servicesFor(h, options.language ? { browserLanguages: [options.language] } : {});
  const at = (staged: Staged | null, title: string) => (
    <FakeAdmin services={services} queries={queries}>
      <StoryRouter path={path}>
        <Frame>
          <Page staged={staged} title={title} other={options.other ?? null} />
        </Frame>
      </StoryRouter>
    </FakeAdmin>
  );
  const view = render(at(options.staged ?? null, options.title ?? ""));
  return { h, queries, stage: (staged: Staged, title: string) => view.rerender(at(staged, title)) };
}

const tree = () => screen.findByTestId("panel-tree");
const row = (name: string) => within(screen.getByTestId("panel-tree")).getByRole("row", { name: new RegExp(`^${name}(,|$)`) });
const findRow = async (name: string) => within(await tree()).findByRole("row", { name: new RegExp(`^${name}(,|$)`) });
const titles = () => within(screen.getByTestId("panel-tree")).getAllByRole("row").map((r) => r.querySelector(".tree-title, .tree-status-text")?.textContent);
const settle = () => act(() => new Promise((resolve) => setTimeout(resolve, 60)));

describe("the panel's page tree", () => {
  it("opens the front page, and says in words what each mark says", async () => {
    show(libraryHost(), "/");
    await findRow("Volunteer with us");
    expect(row("Home").getAttribute("aria-expanded")).toBe("true");
    expect(row("Volunteer with us").getAttribute("aria-label")).toBe("Volunteer with us, Edited in the shared draft");
    expect(row("Board members").getAttribute("aria-label")).toBe("Board members, Not on the site");
    expect(within(row("Board members")).getByTestId("tree-restricted")).toBeTruthy();
    expect(within(row("Opening hours")).getByTestId("lease-avatars").textContent).toContain("Nora Berg");
    // No line of help until there is something to help with.
    expect(screen.queryByTestId("tree-help")).toBeNull();
    expect(await axeViolations()).toEqual([]);
  });

  it("marks the changeset's own edits apart from the shared draft's", async () => {
    sessionStorage.setItem("aronia:working-in", changesets.april);
    show(libraryHost(), "/");
    await findRow("Garden talk in April");
    expect(row("Garden talk in April").getAttribute("aria-label")).toBe("Garden talk in April, Changed in this changeset");
    expect(row("Board members").getAttribute("aria-label")).toContain("Moved in this changeset, Visibility changed");
  });

  it("opens a page in the layer the tab works in, in the language of the one on the stage", async () => {
    sessionStorage.setItem("aronia:working-in", changesets.april);
    show(libraryHost(), `/entries/${ids.about}`, { staged: { id: ids.about, type: "landingPage", site: "main", locale: "nb", status: "published", title: "Om oss" }, title: "Om oss" });
    fireEvent.click(await findRow("Volunteer with us"));
    await waitFor(() => expect(screen.getByTestId("at").textContent).toBe(`/entries/${ids.volunteer}?locale=nb&changeset=${changesets.april}`));
  });

  it("closes the panel over the page when a page is picked, the open one too", async () => {
    sizeWindow(390, 844);
    show(libraryHost(), `/entries/${ids.about}`);
    fireEvent.click(await screen.findByTestId("panel-toggle"));
    fireEvent.click(await findRow("About us"));
    await waitFor(() => expect(screen.getByTestId("panel").hidden).toBe(true));
  });

  it("finds the page on the stage wherever it is: the pages above it open, the page marked, no whole level read", async () => {
    const { h } = show(bigSiteHost(), `/entries/${big("Harbour branch")}`);
    const open = await findRow("Harbour branch");
    await waitFor(() => expect(open.getAttribute("aria-current")).toBe("page"));
    expect(row("Visit us").getAttribute("aria-expanded")).toBe("true");
    expect(row("Branches").getAttribute("aria-expanded")).toBe("true");
    expect(row("Borrow and read").getAttribute("aria-expanded")).toBe("false");
    expect(within(screen.getByTestId("panel-tree")).getAllByRole("row").filter((r) => r.hasAttribute("aria-current"))).toHaveLength(1);
    await settle();
    expect(treeCalls(h).every((c) => Number(url(c).searchParams.get("limit")) <= 50)).toBe(true);
    // Four pages up to the front page, four levels down.
    expect(treeCalls(h).length).toBeLessThanOrEqual(8);
    expect(await axeViolations()).toEqual([]);
  });

  it("follows a page opened some other way, and leaves what the person folded folded", async () => {
    show(bigSiteHost(), `/entries/${big("Harbour branch")}`, { other: big("Photographs") });
    await findRow("Harbour branch");
    fireEvent.click(within(row("Branches")).getByRole("button", { name: /^Show the pages under/ }));
    await waitFor(() => expect(row("Branches").getAttribute("aria-expanded")).toBe("false"));
    // Another tab of the panel and back: still folded.
    fireEvent.click(screen.getByRole("tab", { name: "Today" }));
    fireEvent.click(screen.getByRole("tab", { name: "Site" }));
    await settle();
    expect(row("Branches").getAttribute("aria-expanded")).toBe("false");
    fireEvent.click(screen.getByRole("link", { name: "Elsewhere" }));
    const photographs = await findRow("Photographs");
    await waitFor(() => expect(photographs.getAttribute("aria-current")).toBe("page"));
    expect(row("Branches").getAttribute("aria-expanded")).toBe("false");
    expect(row("Visit us").getAttribute("aria-expanded")).toBe("true");
  });

  it("shows the start of a long section, its edits, the open page and the way to the rest", async () => {
    const { h } = show(bigSiteHost(), `/entries/${big("Reading list 1200")}`);
    await findRow("Reading list 1200");
    const shown = titles().filter((t) => t?.startsWith("Reading list "));
    expect(shown).toHaveLength(42);
    expect(shown.slice(0, 40)).toEqual(Array.from({ length: 40 }, (_, i) => `Reading list ${i + 1}`));
    expect(shown.slice(40)).toEqual(["Reading list 45", "Reading list 1200"]);
    await settle();
    expect(treeCalls(h).filter((c) => url(c).searchParams.get("root") === big("Reading lists") && url(c).searchParams.get("depth") === "1")).toHaveLength(1);
    fireEvent.click(row("All pages in Reading lists"));
    await waitFor(() => expect(screen.getByTestId("at").textContent).toBe(`/content?under=${big("Reading lists")}`));
  });

  it("counts a section it has read to its end", async () => {
    const items = Array.from({ length: 48 }, (_, i) => i);
    const library = libraryHost();
    show((call) => {
      const answer = library(call);
      if (!url(call).pathname.endsWith("/sites/main/tree") || url(call).searchParams.get("root") !== ids.news || url(call).searchParams.get("depth") !== "1") return answer;
      const story = ((answer as { body: { items: { [key: string]: unknown }[] } }).body.items.at(-1))!;
      return { status: 200, body: { site: "main", changeset: null, items: items.map((i) => ({ ...story, id: `0195f3b0-0000-7000-8000-00000000f${String(i).padStart(3, "0")}`, title: `Story ${i}` })), next: null } } as never;
    }, "/");
    fireEvent.click(within(await findRow("News")).getByRole("button", { name: /^Show the pages under/ }));
    await findRow("Story 39");
    expect(within(screen.getByTestId("panel-tree")).queryByRole("row", { name: "Story 40" })).toBeNull();
    expect(row("All 48")).toBeTruthy();
  });

  it("says what to do with a cut page while it is cut, and lets go of it", async () => {
    show(libraryHost(), "/");
    const about = await findRow("About us");
    act(() => about.focus());
    fireEvent.keyDown(about, { key: "x", ctrlKey: true });
    const help = await screen.findByTestId("tree-help");
    expect(help.textContent).toContain("About us is cut.");
    expect(await axeViolations()).toEqual([]);
    fireEvent.click(within(help).getByRole("button", { name: "Cancel" }));
    expect(screen.queryByTestId("tree-help")).toBeNull();
    await waitFor(() => expect(document.activeElement).toBe(row("About us")));
  });

  it("reads nothing while another tab of the panel shows, and catches up when it is back", async () => {
    const { h, queries } = show(libraryHost(), "/");
    await findRow("About us");
    await settle();
    fireEvent.click(screen.getByRole("tab", { name: "Today" }));
    const before = treeCalls(h).length;
    await act(() => queries.invalidateQueries({ queryKey: ["content"] }));
    await settle();
    expect(treeCalls(h).length).toBe(before);
    fireEvent.click(screen.getByRole("tab", { name: "Site" }));
    await waitFor(() => expect(treeCalls(h).length).toBeGreaterThan(before));
  });

  it("shows the open page's title as it is typed, and reads its row again once it is saved", async () => {
    const staged: Staged = { id: ids.about, type: "landingPage", site: "main", locale: "en", status: "published", title: "About us" };
    const { h, stage } = show(libraryHost(), `/entries/${ids.about}`, { staged, title: "About us" });
    await findRow("About us");
    await settle();
    const before = treeCalls(h).length;
    stage(staged, "About the library");
    await waitFor(() => expect(row("About us").querySelector(".tree-title")?.textContent).toBe("About the library"));
    expect(treeCalls(h).length).toBe(before);
    stage({ ...staged, title: "About the library" }, "About the library");
    await waitFor(() => expect(treeCalls(h).length).toBe(before + 1));
    expect(url(treeCalls(h).at(-1)!).searchParams.get("depth")).toBe("0");
  });

  it("offers to try a failed read again, and says when there is nothing or nothing to see", async () => {
    let down = true;
    const library = libraryHost();
    show((call) => (down && url(call).pathname.endsWith("/sites/main/tree") ? { status: 503, body: { type: "about:blank", title: "Down", status: 503, code: "unavailable" } } : library(call)), "/");
    const again = await screen.findByRole("button", { name: "Try again" });
    down = false;
    fireEvent.click(again);
    await findRow("Home");
    cleanup();
    show((call) => (url(call).pathname.endsWith("/sites/main/tree") ? { status: 200, body: { site: "main", changeset: null, items: [], next: null } } : library(call)), "/");
    expect(await screen.findByText("There are no pages yet.")).toBeTruthy();
    expect(screen.getByRole("button", { name: "New page" })).toBeTruthy();
    cleanup();
    show((call) => (url(call).pathname === "/api/authoring/v1/access" ? { status: 200, body: accessOf({ operations: ["access.mine", "schema.get", "sites.list", "entries.find"] }) } : library(call)), "/");
    expect(await screen.findByTestId("tree-no-rights")).toBeTruthy();
    expect(screen.queryByRole("button", { name: "New page" })).toBeNull();
  });

  it("begins a new page under the page on the stage", async () => {
    show(libraryHost(), `/entries/${ids.about}`);
    await waitFor(async () => expect((await findRow("About us")).getAttribute("aria-current")).toBe("page"));
    fireEvent.click(screen.getByRole("button", { name: "New page" }));
    const dialog = await screen.findByTestId("new-entry-dialog");
    fireEvent.click(await within(dialog).findByRole("radio", { name: /^Landing page/ }));
    fireEvent.click(within(dialog).getByRole("button", { name: "Next" }));
    const parent = await within(dialog).findByTestId("create-parent");
    expect(((await within(parent).findByRole("radio", { name: "About us · Landing page" })) as HTMLInputElement).checked).toBe(true);
  });
});

describe("Also on the site", () => {
  it("lists what the tree doesn't hold, and marks an entry of it by its type", async () => {
    show(libraryHost(), "/entries/a2", { staged: { id: "a2", type: "author", site: null, locale: null, status: "published", title: "Ingrid Berg" }, title: "Ingrid Berg" });
    await tree();
    const also = screen.getByRole("navigation", { name: "Also on the site" });
    await waitFor(() => expect(within(also).getByRole("link", { name: "Author" }).getAttribute("aria-current")).toBe("true"));
    expect(within(also).queryByRole("link", { name: "Landing page" })).toBeNull();
    expect(within(also).getByRole("link", { name: "Media" }).getAttribute("href")).toBe("/admin/assets");
    expect(within(also).getByRole("button", { name: "Site settings" })).toBeTruthy();
    expect(within(also).queryAllByRole("link").filter((l) => l.hasAttribute("aria-current"))).toHaveLength(1);
    expect(within(screen.getByRole("navigation", { name: "Sections" })).getAllByRole("link").map((l) => l.textContent)).toEqual(["Changesets"]);
  });

  it("unfolds the menus for one that is open", async () => {
    show(libraryHost(), `/entries/${ids.mainMenu}`, { staged: { id: ids.mainMenu, type: "menu", site: "main", locale: "en", status: "published", title: "main" }, title: "main" });
    const menus = await screen.findByTestId("keyed-menu");
    expect((await within(menus).findByRole("link", { name: "main" })).getAttribute("aria-current")).toBe("page");
    expect(await axeViolations()).toEqual([]);
  });

  it("leaves out the types a person may not see", async () => {
    const library = libraryHost();
    const none = { permissions: [], publishDirectly: false, publishApproval: null, readOnlyFields: [] };
    show((call) => (url(call).pathname === "/api/authoring/v1/access" ? { status: 200, body: accessOf({ operations: ["access.mine", "schema.get", "sites.list", "sites.tree", "entries.find", "entries.create"], sites: [{ site: "main", types: ["author", "image", "menu", "siteSettings"].map((type) => ({ type, ...none })) }] }) } : library(call)), "/");
    await tree();
    const also = screen.getByRole("navigation", { name: "Also on the site" });
    expect(within(also).queryByRole("link", { name: "Author" })).toBeNull();
    expect(within(also).queryByRole("link", { name: "Media" })).toBeNull();
    expect(within(also).queryByRole("button", { name: "Site settings" })).toBeNull();
    expect(within(also).getByRole("link", { name: "Article" })).toBeTruthy();
  });
});
