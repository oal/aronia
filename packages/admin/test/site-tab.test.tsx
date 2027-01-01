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

/** The frame at an address; one that is none of an entry's is Content's (the Site tab is chosen there). */
function show(handler: Handler, path: string, options: { staged?: Staged; title?: string; other?: string; language?: string } = {}) {
  const h = fakeHost(handler);
  const queries = testQueryClient();
  const services = servicesFor(h, options.language ? { browserLanguages: [options.language] } : {});
  const at = (staged: Staged | null, title: string) => (
    <FakeAdmin services={services} queries={queries}>
      <StoryRouter path={path === "/" ? "/content" : path}>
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
/** What the stage says of a page of the large site. */
const onStage = (title: string): { staged: Staged; title: string } => ({ staged: { id: big(title), type: "landingPage", site: "main", locale: "en", status: "published", title }, title });
const row = (name: string) => within(screen.getByTestId("panel-tree")).getByRole("row", { name: new RegExp(`^${name}(,|$)`) });
const findRow = async (name: string) => within(await tree()).findByRole("row", { name: new RegExp(`^${name}(,|$)`) });
const titles = () => within(screen.getByTestId("panel-tree")).getAllByRole("row").map((r) => r.querySelector(".tree-title, .tree-status-text")?.textContent);
const settle = () => act(() => new Promise((resolve) => setTimeout(resolve, 60)));

describe("the panel's page tree", () => {
  it("shows a shortened title in full beside its row", async () => {
    show(libraryHost(), "/");
    const at = await findRow("Volunteer with us");
    // Nothing has a width here, so the title is given one that doesn't fit.
    const text = at.querySelector(".tree-title")!;
    Object.defineProperty(text, "scrollWidth", { configurable: true, value: 300 });
    Object.defineProperty(text, "clientWidth", { configurable: true, value: 100 });
    fireEvent.pointerOver(at, { pointerType: "mouse" });
    expect((await screen.findByRole("tooltip")).textContent).toBe("Volunteer with us");
    expect(screen.getByTestId("panel-tree")).toBeTruthy();
    fireEvent.keyDown(document.body, { key: "Escape" });
    await waitFor(() => expect(screen.queryByRole("tooltip")).toBeNull());
    // Again, and away with the pointer.
    fireEvent.pointerOut(at, { pointerType: "mouse" });
    fireEvent.pointerOver(at, { pointerType: "mouse" });
    await screen.findByRole("tooltip");
    fireEvent.pointerOut(at, { pointerType: "mouse" });
    await waitFor(() => expect(screen.queryByRole("tooltip")).toBeNull());
    // Onto the tooltip and back to the row: no closing left over from the first takes the next one away.
    fireEvent.pointerOver(at, { pointerType: "mouse" });
    const first = await screen.findByRole("tooltip");
    fireEvent.pointerOut(at, { pointerType: "mouse", relatedTarget: first });
    fireEvent.pointerOver(first, { pointerType: "mouse", relatedTarget: at });
    await act(() => new Promise((resolve) => setTimeout(resolve, 200)));
    expect(screen.getByRole("tooltip")).toBe(first);
    fireEvent.pointerOut(first, { pointerType: "mouse", relatedTarget: at });
    fireEvent.pointerOver(at, { pointerType: "mouse", relatedTarget: first });
    await screen.findByRole("tooltip");
    await act(() => new Promise((resolve) => setTimeout(resolve, 600)));
    expect(screen.getByRole("tooltip").textContent).toBe("Volunteer with us");
  });

  it("opens the front page, and says in words what each mark says", async () => {
    show(libraryHost(), "/");
    await findRow("Volunteer with us");
    expect(row("Home").getAttribute("aria-expanded")).toBe("true");
    expect(row("Volunteer with us").getAttribute("aria-label")).toBe("Volunteer with us, Has unpublished changes");
    expect(row("Board members").getAttribute("aria-label")).toBe("Board members, Not published");
    expect(within(row("Board members")).getByTestId("tree-restricted")).toBeTruthy();
    expect(within(row("Opening hours")).getByTestId("presence-avatars").textContent).toContain("Nora Berg");
    // No line of help until there is something to help with.
    expect(screen.queryByTestId("tree-help")).toBeNull();
    expect(await axeViolations()).toEqual([]);
  });

  it("marks the changeset's own edits apart from the shared draft's", async () => {
    sessionStorage.setItem("aronia:working-in", changesets.april);
    show(libraryHost(), "/");
    await findRow("Garden talk in April");
    expect(row("Garden talk in April").getAttribute("aria-label")).toBe("Garden talk in April, Changed in this request");
    expect(row("Board members").getAttribute("aria-label")).toContain("Moved in this request, Visibility changed");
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
    const { h } = show(bigSiteHost(), `/entries/${big("Harbor branch")}`, onStage("Harbor branch"));
    const open = await findRow("Harbor branch");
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
    const { stage } = show(bigSiteHost(), `/entries/${big("Harbor branch")}`, { ...onStage("Harbor branch"), other: big("Photographs") });
    await findRow("Harbor branch");
    fireEvent.click(within(row("Branches")).getByRole("button", { name: /^Expand child pages/ }));
    await waitFor(() => expect(row("Branches").getAttribute("aria-expanded")).toBe("false"));
    // Another tab of the panel and back: still folded.
    fireEvent.click(screen.getByRole("tab", { name: /^Today/ }));
    fireEvent.click(screen.getByRole("tab", { name: "Site" }));
    await settle();
    expect(row("Branches").getAttribute("aria-expanded")).toBe("false");
    fireEvent.click(screen.getByRole("link", { name: "Elsewhere" }));
    const next = onStage("Photographs");
    stage(next.staged, next.title);
    const photographs = await findRow("Photographs");
    await waitFor(() => expect(photographs.getAttribute("aria-current")).toBe("page"));
    expect(row("Branches").getAttribute("aria-expanded")).toBe("false");
    expect(row("Visit us").getAttribute("aria-expanded")).toBe("true");
  });

  it("shows the start of a long section, its edits, the open page and the way to the rest", async () => {
    const { h } = show(bigSiteHost(), `/entries/${big("Reading list 1200")}`, onStage("Reading list 1200"));
    await findRow("Reading list 1200");
    const shown = titles().filter((t) => t?.startsWith("Reading list "));
    expect(shown).toHaveLength(42);
    expect(shown.slice(0, 40)).toEqual(Array.from({ length: 40 }, (_, i) => `Reading list ${i + 1}`));
    expect(shown.slice(40)).toEqual(["Reading list 45", "Reading list 1200"]);
    await settle();
    expect(treeCalls(h).filter((c) => url(c).searchParams.get("root") === big("Reading lists") && url(c).searchParams.get("depth") === "1")).toHaveLength(1);
    expect(row("All \\(2,140\\)").textContent).toContain("Nested pages may have unpublished edits not shown here.");
    fireEvent.click(row("All \\(2,140\\)"));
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
    fireEvent.click(within(await findRow("News")).getByRole("button", { name: /^Expand child pages/ }));
    await findRow("Story 39");
    expect(within(screen.getByTestId("panel-tree")).queryByRole("row", { name: "Story 40" })).toBeNull();
    expect(row("All \\(48\\)")).toBeTruthy();
  });

  it("says what to do with a cut page while it is cut, and lets go of it", async () => {
    show(libraryHost(), "/");
    const about = await findRow("About us");
    act(() => about.focus());
    fireEvent.keyDown(about, { key: "x", ctrlKey: true });
    const help = await screen.findByTestId("tree-help");
    expect(help.textContent).toContain("Cut About us.");
    expect(await axeViolations()).toEqual([]);
    fireEvent.click(within(help).getByRole("button", { name: "Cancel" }));
    expect(screen.queryByTestId("tree-help")).toBeNull();
    await waitFor(() => expect(document.activeElement).toBe(row("About us")));
  });

  it("reads nothing while another tab of the panel shows, and catches up when it is back", async () => {
    const { h, queries } = show(libraryHost(), "/");
    await findRow("About us");
    await settle();
    fireEvent.click(screen.getByRole("tab", { name: /^Today/ }));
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
    expect(await screen.findByText("No pages yet.")).toBeTruthy();
    expect(screen.getByRole("button", { name: "New content" })).toBeTruthy();
    cleanup();
    show((call) => (url(call).pathname === "/api/authoring/v1/access" ? { status: 200, body: accessOf({ operations: ["access.mine", "schema.get", "sites.list", "entries.find"] }) } : library(call)), "/");
    expect(await screen.findByTestId("tree-no-rights")).toBeTruthy();
    expect(screen.queryByRole("button", { name: "New content" })).toBeNull();
  });

  it("begins a new page under the page on the stage", async () => {
    show(libraryHost(), `/entries/${ids.about}`);
    await waitFor(async () => expect((await findRow("About us")).getAttribute("aria-current")).toBe("page"));
    fireEvent.click(screen.getByRole("button", { name: "New content" }));
    const dialog = await screen.findByTestId("new-entry-dialog");
    fireEvent.click(await within(dialog).findByRole("radio", { name: /^Landing page/ }));
    fireEvent.click(within(dialog).getByRole("button", { name: "Next" }));
    const parent = await within(dialog).findByTestId("create-parent");
    expect(((await within(parent).findByRole("radio", { name: "About us · Landing page" })) as HTMLInputElement).checked).toBe(true);
  });
});

/** A library whose tree can change under the panel: pages added, moved and deleted between reads. */
function changingSite() {
  type Row = { id: string; title: string; parent: string | null; status?: string };
  const pageId = (n: number) => `0195f3b0-0000-7000-8000-00000000e${String(n).padStart(3, "0")}`;
  const rows: Row[] = [{ id: pageId(0), title: "Home", parent: null }];
  const add = (title: string, parent: string, status = "published") => {
    const id = pageId(rows.length);
    rows.push({ id, title, parent, status });
    return id;
  };
  const at = (title: string) => rows.find((r) => r.title === title)!;
  const library = libraryHost();
  const answer = (r: Row, depth: number) => ({
    ...(library({ method: "GET", path: `/api/authoring/v1/sites/main/tree?root=${ids.about}&depth=0&limit=1` } as Call) as unknown as { body: { items: { [key: string]: unknown }[] } }).body.items[0]!,
    id: r.id, title: r.title, parent: r.parent, depth, status: r.status ?? "published", statuses: [{ locale: "en", status: r.status ?? "published" }], hasChildren: rows.some((c) => c.parent === r.id),
  });
  const handler = (extra: Handler = () => undefined): Handler => (call) => {
    const own = extra(call);
    if (own) return own;
    if (!url(call).pathname.endsWith("/sites/main/tree")) return library(call);
    const q = url(call).searchParams;
    const root = q.get("root");
    const itself = rows.find((r) => r.id === root);
    if (root && !itself) return { status: 404, body: { type: "about:blank", title: "Not found", status: 404, code: "not_found", reason: "entry" } };
    if (itself && q.get("depth") === "0") return { status: 200, body: { site: "main", changeset: q.get("changeset"), items: [answer(itself, 0)], next: null } } as never;
    const children = rows.filter((r) => r.parent === root);
    const from = Number(q.get("cursor") ?? "0");
    const to = from + Number(q.get("limit"));
    return { status: 200, body: { site: "main", changeset: q.get("changeset"), items: children.slice(from, to).map((r) => answer(r, root ? 1 : 0)), next: to < children.length ? String(to) : null, ...(q.get("count") === "true" ? { childCount: { count: children.length, more: false } } : {}) } } as never;
  };
  return { rows, add, at, home: pageId(0), handler };
}

const fold = (name: string) => fireEvent.click(within(row(name)).getByRole("button", { name: /^Expand child pages/ }));
const said = () => screen.getByTestId("panel-tree-announcer").textContent;
const refused = { status: 422, body: { type: "about:blank", title: "The address is taken", status: 422, code: "validation", reason: "routeTaken", detail: "Another page has /about/story-30.", hint: "Give one of them another slug." } };

describe("what the panel's tree says after a change", () => {
  it("shows a refused move at the visible edge, says why in the live region, and puts it away", async () => {
    show((call) => (url(call).pathname.endsWith("/move") ? refused : libraryHost()(call)), "/");
    const about = await findRow("About us");
    act(() => about.focus());
    fireEvent.keyDown(about, { key: "ArrowDown", altKey: true });
    const notice = await screen.findByTestId("tree-notice");
    expect(notice.closest(".tree-foot")).toBeTruthy();
    expect(screen.getByTestId("panel-tree").compareDocumentPosition(notice) & Node.DOCUMENT_POSITION_FOLLOWING).toBeTruthy();
    expect(notice.textContent).toContain("Another page has /about/story-30.");
    expect(said()).toContain("Couldn't move About us");
    expect(said()).toContain("Another page has /about/story-30.");
    expect(said()).toContain("Give one of them another slug.");
    expect(within(notice).queryByRole("alert")).toBeNull();
    expect(await axeViolations()).toEqual([]);
    fireEvent.click(within(notice).getByRole("button", { name: "Close" }));
    expect(screen.queryByTestId("tree-notice")).toBeNull();
    await waitFor(() => expect(document.activeElement).toBe(row("About us")));
  });

  it("shows a failed Add to the request in the same place, with the reason said", async () => {
    sessionStorage.setItem("aronia:working-in", changesets.april);
    const site = changingSite();
    site.add("Fresh", site.home, "unpublished");
    const base = site.handler((call) => (/\/changesets\/[^/]+\/entries/.test(url(call).pathname) && call.method === "POST" ? { status: 409, body: { type: "about:blank", title: "Not open", status: 409, code: "conflict", reason: "notOpen", detail: "The request is published." } } : undefined));
    show((call) => {
      const answer = base(call) as { body?: { items?: { [key: string]: unknown }[] } };
      if (url(call).pathname.endsWith("/sites/main/tree")) answer.body?.items?.forEach((n) => (n["title"] === "Fresh" ? (n["layer"] = "shared") : undefined));
      return answer as never;
    }, "/");
    fireEvent.click(within(await findRow("Fresh")).getByRole("button", { name: "Actions for Fresh" }));
    fireEvent.click(await screen.findByRole("menuitem", { name: "Add to request" }));
    expect((await screen.findByTestId("tree-notice")).textContent).toContain("The request is published.");
    expect(said()).toContain("The request is published.");
  });

  it("keeps a page never published and a new copy in a long section", async () => {
    const site = changingSite();
    const news = site.add("News", site.home);
    site.add("About", site.home);
    for (let i = 1; i <= 60; i++) site.add(`Story ${i}`, news, i === 45 ? "unpublished" : "published");
    let copy = "";
    show(site.handler((call) => {
      if (!url(call).pathname.endsWith("/duplicate")) return undefined;
      const dry = url(call).searchParams.get("dryRun") === "true" || call.path.includes("dryRun");
      if (!dry) copy = site.add("Copy of Story 40", news, "unpublished");
      return { status: 200, body: { entry: { id: copy || news, type: "landingPage", locale: "en", sys: {}, fields: {} }, target: { kind: "shared" }, draft: null, changes: [], sideEffects: [], warnings: [], links: {}, undo: null, unchanged: false, dryRun: dry } } as never;
    }), "/");
    await findRow("News");
    fold("News");
    await findRow("Story 40");
    expect(row("Story 45")).toBeTruthy();
    fireEvent.click(within(row("Story 40")).getByRole("button", { name: "Actions for Story 40" }));
    fireEvent.click(await screen.findByRole("menuitem", { name: "Duplicate" }));
    fireEvent.click(await screen.findByRole("button", { name: "Duplicate" }));
    const made = await findRow("Copy of Story 40");
    await waitFor(() => expect(document.activeElement).toBe(made));
    // Another page opened: the copy stays.
    fireEvent.click(row("About"));
    await settle();
    expect(row("Copy of Story 40")).toBeTruthy();
  });

  const deletes = (site: ReturnType<typeof changingSite>) =>
    site.handler((call) => {
      if (call.method !== "DELETE" && !url(call).pathname.endsWith("/delete")) return undefined;
      const id = url(call).pathname.split("/")[5]!;
      const dry = call.path.includes("dryRun");
      if (!dry) site.rows.splice(site.rows.findIndex((r) => r.id === id), 1);
      return { status: 200, body: { entry: { id, type: "landingPage", locale: "en", sys: {}, fields: {} }, target: { kind: "shared" }, draft: null, changes: [], sideEffects: [], warnings: [], links: {}, undo: null, unchanged: false, dryRun: dry } } as never;
    });
  const remove = async (name: string) => {
    fireEvent.click(within(row(name)).getByRole("button", { name: `Actions for ${name}` }));
    fireEvent.click(await screen.findByRole("menuitem", { name: "Delete" }));
    fireEvent.click(await screen.findByRole("button", { name: "Delete" }));
    await waitFor(() => expect(within(screen.getByTestId("panel-tree")).queryByRole("row", { name: new RegExp(`^${name}(,|$)`) })).toBeNull());
  };

  it("moves the focus to the next page after a delete, else the one before, else the parent", async () => {
    const site = changingSite();
    for (const title of ["One", "Two", "Three"]) site.add(title, site.home);
    show(deletes(site), "/");
    await findRow("Two");
    await remove("Two");
    await waitFor(() => expect(document.activeElement).toBe(row("Three")));
    await remove("Three");
    await waitFor(() => expect(document.activeElement).toBe(row("One")));
    await remove("One");
    await waitFor(() => expect(document.activeElement).toBe(row("Home")));
  });

  it("leaves the focus to a person who did something else meanwhile", async () => {
    const site = changingSite();
    for (const title of ["One", "Two", "Three"]) site.add(title, site.home);
    show(deletes(site), "/");
    await findRow("Two");
    fireEvent.click(within(row("Two")).getByRole("button", { name: "Actions for Two" }));
    fireEvent.click(await screen.findByRole("menuitem", { name: "Delete" }));
    fireEvent.click(await screen.findByRole("button", { name: "Delete" }));
    await waitFor(() => expect(site.rows.some((r) => r.title === "Two")).toBe(false));
    await waitFor(() => expect(screen.queryByRole("dialog")).toBeNull());
    const elsewhere = screen.getByRole("tab", { name: "Site" });
    fireEvent.pointerDown(elsewhere);
    act(() => elsewhere.focus());
    await settle();
    expect(document.activeElement).toBe(elsewhere);
  });

  it("opens the pages above the open page again when someone else moved it, unless the person folded them", async () => {
    const site = changingSite();
    const news = site.add("News", site.home);
    const about = site.add("About", site.home);
    site.add("Staff", about);
    const story = site.add("Story", news);
    const { queries } = show(site.handler(), `/entries/${story}`, { staged: { id: story, type: "landingPage", site: "main", locale: "en", status: "published", title: "Story" }, title: "Story" });
    await waitFor(async () => expect((await findRow("Story")).getAttribute("aria-current")).toBe("page"));
    expect(row("About").getAttribute("aria-expanded")).toBe("false");
    site.at("Story").parent = about;
    await act(() => queries.invalidateQueries({ queryKey: ["content"] }));
    await waitFor(() => expect(row("About").getAttribute("aria-expanded")).toBe("true"));
    expect((await findRow("Story")).getAttribute("aria-current")).toBe("page");

    // Folded by the person: it stays so, and says that the open page is inside.
    fold("About");
    await waitFor(() => expect(row("About").getAttribute("aria-expanded")).toBe("false"));
    await act(() => queries.invalidateQueries({ queryKey: ["content"] }));
    await settle();
    expect(row("About").getAttribute("aria-expanded")).toBe("false");
    expect(row("About").getAttribute("aria-label")).toBe("About, Contains the currently open page");
    expect(row("About").classList.contains("tree-item-inside")).toBe(true);
    expect(await axeViolations()).toEqual([]);
  });
});

describe("Also on the site", () => {
  it("lists what the tree doesn't hold, and marks an entry of it by its type", async () => {
    show(libraryHost(), "/entries/a2", { staged: { id: "a2", type: "author", site: null, locale: null, status: "published", title: "Ingrid Berg" }, title: "Ingrid Berg" });
    await tree();
    const also = screen.getByRole("navigation", { name: "Also on this site" });
    await waitFor(() => expect(within(also).getByRole("link", { name: "Author" }).getAttribute("aria-current")).toBe("true"));
    expect(within(also).queryByRole("link", { name: "Landing page" })).toBeNull();
    expect(within(also).getByRole("link", { name: "Media" }).getAttribute("href")).toBe("/admin/assets");
    expect(within(also).getByRole("button", { name: "Site settings" })).toBeTruthy();
    expect(within(also).queryAllByRole("link").filter((l) => l.hasAttribute("aria-current"))).toHaveLength(1);
    // All changesets are in Today.
    expect(screen.queryByRole("link", { name: "Requests" })).toBeNull();
  });

  it("doesn't look among the pages for an article that is open, before or after it is read", async () => {
    const id = "0195f3b0-0000-7000-8000-0000000000a1";
    const { h, stage } = show(libraryHost(), `/entries/${id}`);
    await findRow("Volunteer with us");
    await settle();
    stage({ id, type: "article", site: null, locale: "en", status: "published", title: "Five books for a rainy weekend" }, "Five books for a rainy weekend");
    await settle();
    expect(treeCalls(h).filter((c) => url(c).searchParams.get("root") === id)).toEqual([]);
  });

  it("unfolds the menus for one that is open", async () => {
    show(libraryHost(), `/entries/${ids.mainMenu}`, { staged: { id: ids.mainMenu, type: "menu", site: "main", locale: "en", status: "published", title: "main" }, title: "main" });
    const menus = await screen.findByTestId("keyed-menu");
    expect((await within(menus).findByRole("link", { name: "main" })).getAttribute("aria-current")).toBe("page");
    expect(await axeViolations()).toEqual([]);
  });

  it("lists every type of a site the person reads, whatever they may change", async () => {
    show(libraryHost({ limitedTo: { type: "article" } }), "/content/types/article");
    await tree();
    expect(screen.queryByTestId("tree-no-rights")).toBeNull();
    const also = screen.getByRole("navigation", { name: "Also on this site" });
    expect(within(also).getByRole("link", { name: "Author" })).toBeTruthy();
    expect(within(also).getByRole("link", { name: "Media" })).toBeTruthy();
  });

  it("leaves out what a person who reads nothing here can't see", async () => {
    const library = libraryHost();
    show((call) => (url(call).pathname === "/api/authoring/v1/access" ? { status: 200, body: accessOf({ operations: ["access.mine", "schema.get", "sites.list", "sites.tree", "entries.find"], permissions: ["people.manage"], sites: [] }) } : library(call)), "/settings");
    expect((await screen.findByTestId("tree-no-rights")).textContent).toContain("You don't have access to this site's pages.");
    expect(screen.queryByRole("link", { name: "Author" })).toBeNull();
    expect(screen.queryByRole("link", { name: "Media" })).toBeNull();
  });
});
