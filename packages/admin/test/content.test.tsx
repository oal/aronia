// M14-A, the Content section against the fake host: the page tree (levels read lazily with sites.tree, Show more, each
// locale's status and leases), moves from the keyboard and the menu (entries.move in the tab's layer, only where the
// manifest's tree rules allow, focus and an announcement after), New child page with the allowed types, the actions'
// dry runs and confirm tokens, deleted pages, changeset mode, the type lists' sorts, filters and paging, and the
// singletons opened directly. The admin holds no rules: these check what it sends and how it shows what comes back.
import { act, cleanup, fireEvent, render, screen, waitFor, within } from "@testing-library/react";
import { afterEach, beforeEach, describe, expect, it } from "vitest";
import { readForm } from "../src/model/form.js";
import { ContentTree } from "../src/pages/content/ContentTree.js";
import { canPlace, childTypesFor, contentGroups, mayPlace, moveInput, type Placed } from "../src/pages/content/rules.js";
import { StoryRouter } from "../testing/StoryRouter.js";
import { FakeAdmin, testQueryClient } from "../testing/fakeHost.js";
import { accessOf, axeViolations, fakeHost, renderAt, servicesFor, sizeWindow, type Answer, type Call, type Json } from "./harness.js";

// The panel stands open beside the page.
beforeEach(() => sizeWindow());
afterEach(() => {
  cleanup();
  sessionStorage.clear();
});

const BASE = "/api/authoring/v1";
const CS = "0195f3b0-0000-7000-8000-00000000c501";
const url = (call: Call) => new URL(call.path, "https://cms.example.com");
const pathOf = (call: Call) => url(call).pathname;

const ids = {
  home: "00000000-0000-7000-8000-000000000001",
  news: "00000000-0000-7000-8000-000000000002",
  about: "00000000-0000-7000-8000-000000000003",
  contact: "00000000-0000-7000-8000-000000000004",
  story: "00000000-0000-7000-8000-000000000005",
  team: "00000000-0000-7000-8000-000000000006",
};

const page = (key: string, label: string, extra: { [key: string]: Json } = {}): Json => ({
  key,
  kind: "page",
  name: label,
  label,
  localized: true,
  titleField: "title",
  route: { pattern: "{parent}/{slug}", tree: true },
  fields: [
    { key: "slug", kind: "slug", builtIn: true, required: true, nullable: false, localized: true },
    { key: "title", kind: "text", label: "Title", required: true, localized: true },
  ],
  ...extra,
});

const manifest: Json = {
  types: [
    page("section", "Section", { description: "A page with pages under it" }),
    page("news", "News page", { childTypes: ["story"] }),
    page("story", "Story", { parentTypes: ["news"], leaf: true }),
    { key: "author", kind: "entry", name: "Author", label: "Author", titleField: "name", fields: [{ key: "name", kind: "text", label: "Name", required: true }] },
    { key: "settings", kind: "entry", name: "Site settings", label: "Site settings", singleton: true, fields: [{ key: "name", kind: "text", label: "Name" }] },
    { key: "menu", kind: "entry", name: "Menu", label: "Menu", singleton: true, singletonKey: "key", localized: true, titleField: "key", fields: [{ key: "key", kind: "text", label: "Key", required: true, localized: true }] },
    { key: "image", kind: "asset", name: "Image", label: "Image", assetKind: "image", titleField: "alt", fields: [{ key: "alt", kind: "text", label: "Alt" }] },
    { key: "hero", kind: "component", name: "Hero", label: "Hero", fields: [] },
  ],
  objects: [],
  enums: [],
  labels: { nb: { section: "Seksjon", "news": "Nyhetsside", story: "Sak", author: "Forfatter", settings: "Nettstedsinnstillinger", menu: "Meny", image: "Bilde" } },
};

const operations = [
  "access.mine",
  "schema.get",
  "sites.list",
  "sites.tree",
  "entries.find",
  "entries.search",
  "entries.get",
  "entries.create",
  "entries.move",
  "entries.unpublish",
  "entries.delete",
  "entries.restore",
  "entries.duplicate",
  "entries.singleton",
];

type Node = { [key: string]: Json };

const node = (id: string, type: string, title: string, depth: number, parent: string | null, extra: Node = {}): Node => ({
  id,
  type,
  locale: "en",
  title,
  status: "published",
  statuses: [
    { locale: "en", status: "published" },
    { locale: "nb", status: "changed" },
  ],
  locales: ["en", "nb"],
  parent,
  url: null,
  updatedAt: "2026-11-28T10:00:00Z",
  depth,
  hasChildren: false,
  moved: false,
  leases: [],
  ...extra,
});

const lease = { locale: "en", layer: null, actor: { kind: "user", id: "kari@example.com", client: null }, name: "Kari Nordmann", since: "2026-11-29T09:58:00Z", expiresAt: "2026-11-29T10:03:00Z" };

/** The site's tree as the fake host has it: Home (About, Contact, Team), News (a story). */
function treeAnswer(call: Call, order: string[] = ["about", "contact", "team"]): Answer {
  const q = url(call).searchParams;
  const root = q.get("root");
  if (!root) {
    return {
      status: 200,
      body: {
        site: "main",
        changeset: q.get("changeset"),
        items: [node(ids.home, "section", "Home", 0, null, { hasChildren: true, leases: [lease] }), node(ids.news, "news", "News", 0, null, { hasChildren: true })],
        next: null,
      },
    };
  }
  if (root === ids.home) {
    const children = order.map((k) => node(ids[k as keyof typeof ids], "section", k[0]!.toUpperCase() + k.slice(1), 1, ids.home));
    const cursor = q.get("cursor");
    const limit = Number(q.get("limit"));
    // Pages of two when the tree asks for a page (50): enough to show "Show more".
    if (limit === 50 && !cursor) return { status: 200, body: { site: "main", changeset: null, items: [node(ids.home, "section", "Home", 0, null, { hasChildren: true }), ...children.slice(0, 2)], next: "c2" } };
    if (cursor === "c2") return { status: 200, body: { site: "main", changeset: null, items: children.slice(2), next: null } };
    return { status: 200, body: { site: "main", changeset: null, items: [node(ids.home, "section", "Home", 0, null, { hasChildren: true }), ...children], next: null } };
  }
  if (root === ids.news) return { status: 200, body: { site: "main", changeset: null, items: [node(ids.news, "news", "News", 0, null, { hasChildren: true }), node(ids.story, "story", "A story", 1, ids.news)], next: null } };
  return { status: 200, body: { site: "main", changeset: null, items: [], next: null } };
}

const writeResult = (id: string, type = "section"): Json => ({
  entry: { id, type, locale: "en", sys: { site: "main", version: null, revision: 1, status: "unpublished", title: "Copy", url: null, createdAt: "2026-11-29T10:00:00Z", updatedAt: "2026-11-29T10:00:00Z", publishedAt: null, firstPublishedAt: null, parent: null }, fields: {} },
  target: { kind: "shared" },
  draft: null,
  changes: [],
  sideEffects: [{ path: "children", before: null, after: null }],
  warnings: [],
  links: { preview: null, admin: null, live: null },
  undo: null,
  unchanged: false,
  dryRun: false,
});

function host(extra: (call: Call) => Answer | undefined = () => undefined) {
  return fakeHost((call) => {
    const answer = extra(call);
    if (answer) return answer;
    const path = pathOf(call);
    if (path === `${BASE}/access`) return { status: 200, body: accessOf({ operations }) };
    if (path === `${BASE}/schema`) return { status: 200, body: { hash: "h", applied: true, appliedHash: "h", manifest } };
    if (path === `${BASE}/sites/main/tree`) return treeAnswer(call);
    if (path.startsWith(`${BASE}/entries/`) && call.method === "POST") {
      const id = path.split("/")[4]!;
      return { status: id === "new" ? 201 : 200, body: writeResult(id) };
    }
    return undefined;
  });
}

const treeCalls = (h: ReturnType<typeof fakeHost>) => h.calls.filter((c) => pathOf(c) === `${BASE}/sites/main/tree`);
const row = (name: string) => screen.getByRole("row", { name: new RegExp(`^${name}`) });

async function openTree(h: ReturnType<typeof fakeHost>, path = "/admin/content") {
  renderAt(path, h);
  await screen.findByRole("treegrid", { name: "Page tree" });
  await screen.findByRole("row", { name: /^Home/ });
}

async function expand(name: string) {
  fireEvent.click(within(row(name)).getByRole("button", { name: new RegExp(`^Expand child pages ${name}`) }));
}

async function menuOf(name: string): Promise<HTMLElement> {
  fireEvent.click(within(row(name)).getByRole("button", { name: `Actions for ${name}` }));
  return await screen.findByRole("menu", { name: `Actions for ${name}` });
}

describe("the manifest's tree rules", () => {
  const model = readForm(manifest, "en");
  const placed: { [id: string]: Placed } = {
    home: { id: "home", type: "section", parent: null },
    about: { id: "about", type: "section", parent: "home" },
    deep: { id: "deep", type: "section", parent: "about" },
    news: { id: "news", type: "news", parent: null },
    story: { id: "story", type: "story", parent: "news" },
  };
  const find = (id: string) => placed[id];

  it("allow a page only under the parents both sides name, and at the top only without parent types", () => {
    expect(canPlace(model, "section", null)).toBe(true);
    expect(canPlace(model, "story", null)).toBe(false);
    expect(canPlace(model, "story", "news")).toBe(true);
    expect(canPlace(model, "section", "news")).toBe(false);
    expect(canPlace(model, "section", "story")).toBe(false);
    expect(childTypesFor(model, "section").map((t) => t.key)).toEqual(["section", "news"]);
    expect(childTypesFor(model, "news").map((t) => t.key)).toEqual(["story"]);
    expect(childTypesFor(model, null).map((t) => t.key)).toEqual(["section", "news"]);
  });

  it("never drop a page on itself or under its own descendant", () => {
    expect(mayPlace(model, placed["home"]!, { kind: "on", target: "about" }, find)).toBe(false);
    expect(mayPlace(model, placed["home"]!, { kind: "after", target: "deep" }, find)).toBe(false);
    expect(mayPlace(model, placed["about"]!, { kind: "on", target: "about" }, find)).toBe(false);
    expect(mayPlace(model, placed["deep"]!, { kind: "after", target: "home" }, find)).toBe(true);
    expect(mayPlace(model, placed["story"]!, { kind: "after", target: "news" }, find)).toBe(false);
    expect(mayPlace(model, placed["about"]!, { kind: "on", target: "news" }, find)).toBe(false);
  });

  it("turn a drop into entries.move's input in the tab's layer", () => {
    expect(moveInput({ kind: "on", target: "news" }, find, null)).toEqual({ parent: "news", target: "shared" });
    expect(moveInput({ kind: "before", target: "about" }, find, CS)).toEqual({ parent: "home", before: "about", changeset: CS });
    expect(moveInput({ kind: "after", target: "news" }, find, null)).toEqual({ root: true, after: "news", target: "shared" });
  });

  it("group the types for the Content index, components left out", () => {
    const groups = contentGroups(model, (k) => k);
    expect(groups.pages.map((t) => t.key)).toEqual(["news", "section", "story"]);
    expect(groups.entries.map((t) => t.key)).toEqual(["author"]);
    expect(groups.assets.map((t) => t.key)).toEqual(["image"]);
    expect(groups.singletons.map((t) => t.key)).toEqual(["settings"]);
    expect(groups.keyed.map((t) => t.key)).toEqual(["menu"]);
  });

  it("offer a type only in the sites its entries may be in ([AllowedIn])", () => {
    const limited = readForm(
      { ...manifest, types: (manifest["types"] as Json[]).map((t) => ((t as { key: string }).key === "news" ? { ...(t as object), allowedSites: ["main"] } : t)) },
      "en",
    );
    expect(childTypesFor(limited, null, "main").map((t) => t.key)).toEqual(["section", "news"]);
    expect(childTypesFor(limited, null, "docs").map((t) => t.key)).toEqual(["section"]);
    expect(childTypesFor(limited, "section", "docs").map((t) => t.key)).toEqual(["section"]);
    expect(contentGroups(limited, (k) => k, "docs").pages.map((t) => t.key)).toEqual(["section", "story"]);
    expect(contentGroups(limited, (k) => k, "main").pages.map((t) => t.key)).toEqual(["news", "section", "story"]);
    // With no site chosen, everything (the core decides).
    expect(childTypesFor(limited, null).map((t) => t.key)).toEqual(["section", "news"]);
  });
});

describe("the page tree on the stage", () => {
  // The panel lies over the page here, closed: one tree at a time (the panel's own is in site-tab.test.tsx).
  beforeEach(() => sizeWindow(1100));

  it("shows each page's type, statuses and leases", async () => {
    const h = host();
    await openTree(h);
    const home = row("Home");
    expect(within(home).getByText("Section")).toBeTruthy();
    expect(within(home).getByText("English: Published")).toBeTruthy();
    expect(within(home).getByText("Norwegian Bokmål: Changed")).toBeTruthy();
    expect(within(home).getByText("Being edited by Kari Nordmann")).toBeTruthy();
    expect(home.getAttribute("aria-expanded")).toBe("false");
    // The top level is a walk of depth 0 in the shared drafts, titles in the site's default locale.
    const first = url(treeCalls(h)[0]!).searchParams;
    expect(first.get("depth")).toBe("0");
    expect(first.get("locale")).toBe("en");
    expect(first.has("changeset")).toBe(false);
    // The tree's own types have their lists a link away.
    expect(within(screen.getByRole("navigation", { name: "By type" })).getAllByRole("link").map((l) => l.textContent)).toEqual(["Section", "News page", "Story"]);
    expect(await axeViolations()).toEqual([]);
  });

  it("shows pages outside the actor's grant limits read-only, with the reason, from the core's per-page rights (M21-B)", async () => {
    // An author limited to News: the core says, per page, what the actor may change there (sites.tree's rights).
    const all = ["content.write", "content.publish", "content.delete"];
    const rights = (id: string) => ({ rights: id === ids.news || id === ids.story ? { variant: all, invariant: all, duplicate: id === ids.story } : { variant: [], invariant: [], duplicate: false } });
    const limited = accessOf({
      operations,
      permissions: ["content.read", "content.write", "content.publish", "content.delete"],
      sites: [
        {
          site: "main",
          types: ["section", "news", "story"].map((type) => ({
            type,
            permissions: ["content.read"],
            publishDirectly: true,
            publishApproval: null,
            readOnlyFields: [],
            limited: [{ permissions: all, subtree: ids.news, locales: null, ownOnly: false }],
            create: { anywhere: false, under: [ids.news] },
          })),
        },
      ],
    });
    const h = host((call) => {
      if (pathOf(call) === `${BASE}/access`) return { status: 200, body: limited };
      if (pathOf(call) !== `${BASE}/sites/main/tree`) return undefined;
      const answer = treeAnswer(call) as { status: number; body: { items: Node[] } };
      return { status: 200, body: { ...answer.body, items: answer.body.items.map((n) => ({ ...n, ...rights(String(n["id"])) })) } };
    });
    await openTree(h);
    // Why some pages are read-only, once.
    expect((await screen.findByTestId("tree-limited")).textContent).toContain("Your permissions only cover part of this site.");
    expect(within(row("Home")).getByTestId("tree-readonly").textContent).toBe("Read-only");
    expect(within(row("Home")).queryByRole("button", { name: /Drag/ })).toBeNull();
    expect(within(row("News")).queryByTestId("tree-readonly")).toBeNull();
    // A read-only page's menu opens it, and offers no move, new child, copy, unpublish or delete.
    const home = await menuOf("Home");
    expect(within(home).getAllByRole("menuitem").map((m) => m.textContent)).toEqual(["Open"]);
    fireEvent.keyDown(home, { key: "Escape" });
    const news = await menuOf("News");
    expect(within(news).getByRole("menuitem", { name: "Move to…" })).toBeTruthy();
    expect(within(news).getByRole("menuitem", { name: "Delete" })).toBeTruthy();
    expect(within(news).getByRole("menuitem", { name: "New child page…" })).toBeTruthy();
    // Its copy would hang beside it, outside their section.
    expect(within(news).queryByRole("menuitem", { name: "Duplicate" })).toBeNull();
    fireEvent.keyDown(news, { key: "Escape" });
    // Moving a read-only page from the keyboard does nothing.
    const homeRow = row("Home");
    act(() => homeRow.focus());
    fireEvent.keyDown(homeRow, { key: "ArrowDown", altKey: true });
    expect(h.calls.some((c) => pathOf(c).endsWith("/move"))).toBe(false);
    expect(await axeViolations()).toEqual([]);
  });

  it("reads a page's children when it opens, a page at a time with Show more", async () => {
    const h = host();
    await openTree(h);
    await expand("Home");
    await screen.findByText("About");
    const asked = url(treeCalls(h).at(-1)!).searchParams;
    expect(asked.get("root")).toBe(ids.home);
    expect(asked.get("depth")).toBe("1");
    // The walk's root (depth 0) isn't listed again under itself.
    expect(within(screen.getByRole("treegrid")).getAllByText("Home")).toHaveLength(1);
    expect(screen.queryByText("Team")).toBeNull();
    fireEvent.click(screen.getByRole("row", { name: "Show more pages" }));
    await screen.findByText("Team");
    expect(url(treeCalls(h).at(-1)!).searchParams.get("cursor")).toBe("c2");
    expect(screen.queryByRole("row", { name: "Show more pages" })).toBeNull();
    expect(await axeViolations()).toEqual([]);
  });

  it("moves a page among its siblings from the keyboard, then focuses it and says where it went", async () => {
    let order = ["about", "contact", "team"];
    const h = host((call) => {
      if (pathOf(call) === `${BASE}/sites/main/tree`) return treeAnswer(call, order);
      if (pathOf(call) === `${BASE}/entries/${ids.about}/move`) {
        order = ["contact", "about", "team"];
        return { status: 200, body: writeResult(ids.about) };
      }
      return undefined;
    });
    await openTree(h);
    await expand("Home");
    const about = await screen.findByRole("row", { name: /^About/ });
    act(() => about.focus());
    fireEvent.keyDown(about, { key: "ArrowDown", altKey: true });
    await waitFor(() => expect(h.calls.some((c) => pathOf(c) === `${BASE}/entries/${ids.about}/move`)).toBe(true));
    const move = h.calls.find((c) => pathOf(c) === `${BASE}/entries/${ids.about}/move`)!;
    expect(move.body).toEqual({ parent: ids.home, after: ids.contact, target: "shared" });
    await waitFor(() => expect(screen.getByTestId("tree-announcer").textContent).toBe("About: moved after Contact"));
    await waitFor(() => expect(document.activeElement).toBe(screen.getByRole("row", { name: /^About/ })));
    // The level was read again: About is second now.
    const rows = screen.getAllByRole("row").map((r) => r.getAttribute("data-key"));
    expect(rows.indexOf(ids.about)).toBeGreaterThan(rows.indexOf(ids.contact));
  });

  it("cuts and pastes only where the tree rules allow, and says so where they don't", async () => {
    const h = host();
    await openTree(h);
    await expand("News");
    const story = await screen.findByRole("row", { name: /^A story/ });
    act(() => story.focus());
    fireEvent.keyDown(story, { key: "x", ctrlKey: true });
    await waitFor(() => expect(screen.getByTestId("tree-announcer").textContent).toMatch(/^Cut A story/));
    expect(row("A story").getAttribute("aria-label")).toMatch(/, Cut$/);
    // What to do next shows only now, and goes with the cut.
    expect(screen.getByTestId("tree-help").textContent).toContain("Cut A story.");
    // A story goes under a news page only: not under Home, nor beside it at the top.
    const home = row("Home");
    act(() => home.focus());
    fireEvent.keyDown(home, { key: "v", ctrlKey: true });
    await waitFor(() => expect(screen.getByTestId("tree-announcer").textContent).toBe("A story can't be placed here"));
    expect(h.calls.some((c) => pathOf(c).endsWith("/move"))).toBe(false);
    // Home itself may sit after News at the top (not under it: News takes stories only).
    fireEvent.keyDown(home, { key: "Escape" });
    fireEvent.keyDown(home, { key: "x", ctrlKey: true });
    const news = row("News");
    act(() => news.focus());
    fireEvent.keyDown(news, { key: "v", ctrlKey: true });
    await waitFor(() => expect(h.calls.find((c) => pathOf(c) === `${BASE}/entries/${ids.home}/move`)?.body).toEqual({ root: true, after: ids.news, target: "shared" }));
  });

  it("shows the core's refusal of a move and moves nothing", async () => {
    const h = host((call) =>
      pathOf(call).endsWith("/move")
        ? { status: 409, body: { type: "about:blank", title: "Refused", status: 409, code: "conflict", reason: "treeRule", detail: "A section can't go there.", hint: "Pick another parent." } }
        : undefined,
    );
    await openTree(h);
    await expand("Home");
    const contact = await screen.findByRole("row", { name: /^Contact/ });
    act(() => contact.focus());
    fireEvent.keyDown(contact, { key: "ArrowUp", altKey: true });
    expect(await screen.findByText("A section can't go there.")).toBeTruthy();
    expect(screen.getByTestId("tree-announcer").textContent).toBe("Couldn't move Contact. A section can't go there. Pick another parent.");
    expect(screen.getByTestId("tree-notice").closest(".tree-foot")).toBeTruthy();
  });

  it("reads the levels again once for the panel's tree and the stage's together", async () => {
    const h = host();
    const { queries } = renderAt("/admin/content", h);
    await screen.findByRole("treegrid", { name: "Page tree" });
    await screen.findByRole("row", { name: /^Home/ });
    await act(() => new Promise((resolve) => setTimeout(resolve, 60)));
    const before = treeCalls(h).length;
    await act(() => queries.invalidateQueries({ queryKey: ["content"] }));
    await act(() => new Promise((resolve) => setTimeout(resolve, 60)));
    // The top level alone is loaded.
    expect(treeCalls(h).length - before).toBe(1);
  });

  it.each([
    { language: "en-US", treeLabel: "Page tree", actions: "Actions for News", moveTo: "Move to…", top: "Site root", confirm: "Move", cancel: "Cancel" },
    { language: "nb-NO", treeLabel: "Sidetre", actions: "Handlinger for News", moveTo: "Flytt til …", top: "Nettstedets rot", confirm: "Flytt", cancel: "Avbryt" },
  ])("shows a move refusal's reason and hint in the tree and Move to… ($language)", async ({ language, treeLabel, actions, moveTo, top, confirm, cancel }) => {
    const detail = "The new parent '0195f3b0-0000-7000-8000-00000000c501' was created in this changeset and isn't published yet, so pages can't be moved under it.";
    const hint = "Publish it first, or create the page under it in this changeset.";
    const title = "The parent can't hold this page";
    const refusal: Answer = {
      status: 422,
      body: { type: "about:blank", title, status: 422, code: "validation", reason: "notAllowedChild", detail, hint, errors: [{ pointer: "/parent", code: "notAllowedChild", message: "The parent was created in this changeset and isn't published yet" }] },
    };
    const h = host((call) => (pathOf(call).endsWith("/move") ? refusal : undefined));
    renderAt("/admin/content", h, { browserLanguages: [language] });
    await screen.findByRole("treegrid", { name: treeLabel });
    await screen.findByRole("row", { name: /^News/ });

    // Move to…: the dialog shows the core's title, reason and way forward.
    fireEvent.click(screen.getByRole("button", { name: actions }));
    const menu = await screen.findByRole("menu", { name: actions });
    fireEvent.click(within(menu).getByRole("menuitem", { name: moveTo }));
    const dialog = await screen.findByTestId("move-dialog");
    fireEvent.click(await within(dialog).findByRole("radio", { name: top }));
    await waitFor(() => expect((within(dialog).getByRole("button", { name: confirm }) as HTMLButtonElement).disabled).toBe(false));
    fireEvent.click(within(dialog).getByRole("button", { name: confirm }));
    expect(await within(dialog).findByText(title)).toBeTruthy();
    expect(within(dialog).getByText(detail)).toBeTruthy();
    expect(within(dialog).getByText(hint)).toBeTruthy();
    expect(await axeViolations()).toEqual([]);

    // The tree's own move shows the same refusal in its notice.
    fireEvent.click(within(dialog).getByRole("button", { name: cancel }));
    await waitFor(() => expect(screen.queryByTestId("move-dialog")).toBeNull());
    const news = screen.getByRole("row", { name: /^News/ });
    act(() => news.focus());
    fireEvent.keyDown(news, { key: "ArrowUp", altKey: true });
    expect(await screen.findByText(detail)).toBeTruthy();
    expect(screen.getByText(hint)).toBeTruthy();
    expect(await axeViolations()).toEqual([]);
  });

  it("asks before moving a published page in the draft, with the addresses that change, and moves with the dry run's token (M14-A2)", async () => {
    const moved = { routes: [{ entry: ids.about, site: "main", locale: "en", from: "/about", to: "/about-us" }], total: 3 };
    const h = host((call) => {
      if (pathOf(call) === `${BASE}/entries/${ids.about}/move`) {
        const dry = url(call).searchParams.get("dryRun") === "true";
        return { status: 200, body: { ...(writeResult(ids.about) as { [key: string]: Json }), moved, dryRun: dry }, ...(dry ? { headers: { "aronia-confirm-token": "ct-move" } } : {}) };
      }
      return undefined;
    });
    const moves = () => h.calls.filter((c) => pathOf(c) === `${BASE}/entries/${ids.about}/move`);
    await openTree(h);
    await expand("Home");
    const about = await screen.findByRole("row", { name: /^About/ });
    act(() => about.focus());
    fireEvent.keyDown(about, { key: "ArrowDown", altKey: true });
    const dialog = await screen.findByTestId("move-confirm-dialog");
    expect(within(dialog).getByRole("heading", { name: "Move About on the live site?" })).toBeTruthy();
    expect(within(dialog).getByRole("listitem", { name: "/about → /about-us" })).toBeTruthy();
    expect(within(dialog).getByText("And 2 more URLs.")).toBeTruthy();
    expect(moves()).toHaveLength(1);
    expect(await axeViolations()).toEqual([]);
    // Cancel moves nothing and focus goes back to the page.
    fireEvent.click(within(dialog).getByRole("button", { name: "Cancel" }));
    await waitFor(() => expect(screen.queryByTestId("move-confirm-dialog")).toBeNull());
    expect(moves()).toHaveLength(1);
    await waitFor(() => expect(document.activeElement).toBe(screen.getByRole("row", { name: /^About/ })));
    // Again, confirmed: the real call carries the token.
    fireEvent.keyDown(screen.getByRole("row", { name: /^About/ }), { key: "ArrowDown", altKey: true });
    fireEvent.click(within(await screen.findByTestId("move-confirm-dialog")).getByTestId("move-confirm-routes"));
    await waitFor(() => expect(moves()).toHaveLength(3));
    const real = moves()[2]!;
    expect(url(real).searchParams.get("dryRun")).toBeNull();
    expect(real.confirmToken).toBe("ct-move");
    expect(real.body).toEqual({ parent: ids.home, after: ids.contact, target: "shared" });
    await waitFor(() => expect(screen.getByTestId("tree-announcer").textContent).toBe("About: moved after Contact"));
  });

  it("moves an unpublished page (no token from the dry run) without asking, and a request's move without a dry run", async () => {
    const h = host();
    await openTree(h);
    await expand("Home");
    const contact = await screen.findByRole("row", { name: /^Contact/ });
    act(() => contact.focus());
    fireEvent.keyDown(contact, { key: "ArrowUp", altKey: true });
    await waitFor(() => expect(h.calls.filter((c) => pathOf(c) === `${BASE}/entries/${ids.contact}/move`)).toHaveLength(2));
    expect(screen.queryByTestId("move-confirm-dialog")).toBeNull();
    const [dry, real] = h.calls.filter((c) => pathOf(c) === `${BASE}/entries/${ids.contact}/move`);
    expect(url(dry!).searchParams.get("dryRun")).toBe("true");
    expect(real!.confirmToken).toBeNull();
  });

  it("offers to move in a new changeset when direct changes need an approval (M14-A2)", async () => {
    const created = "0195f3b0-0000-7000-8000-00000000c502";
    const h = host((call) => {
      if (pathOf(call) === `${BASE}/entries/${ids.about}/move` && !url(call).searchParams.has("changeset") && (call.body as { changeset?: string } | null)?.changeset === undefined) {
        return { status: 403, body: { type: "about:blank", title: "Refused", status: 403, code: "refused", reason: "approvalRequired", detail: "This change to published content needs a person's approval: the site needs one.", hint: "Make it in a request." } };
      }
      if (pathOf(call) === `${BASE}/changesets` && call.method === "POST") {
        return { status: 201, body: { id: created, title: (call.body as { title: string }).title, state: "open" } };
      }
      return undefined;
    });
    await openTree(h);
    await expand("Home");
    const about = await screen.findByRole("row", { name: /^About/ });
    act(() => about.focus());
    fireEvent.keyDown(about, { key: "ArrowDown", altKey: true });
    const dialog = await screen.findByTestId("move-confirm-dialog");
    expect(within(dialog).getByRole("heading", { name: "Approval required" })).toBeTruthy();
    expect(within(dialog).getByText(/needs a person's approval: the site needs one/)).toBeTruthy();
    expect(await axeViolations()).toEqual([]);
    fireEvent.click(within(dialog).getByTestId("move-in-changeset"));
    await waitFor(() => expect(h.calls.find((c) => pathOf(c) === `${BASE}/changesets` && c.method === "POST")?.body).toEqual({ title: "Move About" }));
    await waitFor(() => expect(h.calls.filter((c) => pathOf(c) === `${BASE}/entries/${ids.about}/move`).at(-1)?.body).toEqual({ parent: ids.home, after: ids.contact, changeset: created }));
    const notice = await screen.findByTestId("move-recorded");
    expect(notice.textContent).toContain("“Move About”");
    expect(within(notice).getByRole("link", { name: "Open request" }).getAttribute("href")).toBe(`/admin/changesets/${created}`);
  });

  it("focuses the new parent and says so when the moved page lands beyond the pages shown (M14-A2)", async () => {
    let movedAway = false;
    const h = host((call) => {
      if (pathOf(call) === `${BASE}/sites/main/tree` && movedAway && !url(call).searchParams.get("root")) {
        return { status: 200, body: { site: "main", changeset: null, items: [node(ids.home, "section", "Home", 0, null, { hasChildren: true })], next: null } };
      }
      if (pathOf(call) === `${BASE}/entries/${ids.news}/move`) {
        movedAway = url(call).searchParams.get("dryRun") !== "true";
        return { status: 200, body: writeResult(ids.news) };
      }
      if (pathOf(call) === `${BASE}/entries`) {
        return { status: 200, body: { items: [{ id: ids.home, type: "section", locale: "en", title: "Home", status: "published", site: "main", url: "/", locales: ["en"], parent: null, updatedAt: "2026-11-28T10:00:00Z" }], next: null } };
      }
      return undefined;
    });
    await openTree(h);
    fireEvent.click(within(await menuOf("News")).getByRole("menuitem", { name: "Move to…" }));
    const dialog = await screen.findByTestId("move-dialog");
    fireEvent.click(await within(dialog).findByRole("radio", { name: "Home · Section" }));
    await waitFor(() => expect(within(dialog).getByRole("button", { name: /At the end/ })).toBeTruthy());
    fireEvent.click(within(dialog).getByTestId("move-confirm"));
    await waitFor(() => expect(screen.getByTestId("tree-announcer").textContent).toBe("Moved News under Home (below the loaded pages). Click Show more pages to see it."));
    await waitFor(() => expect(document.activeElement).toBe(screen.getByRole("row", { name: /^Home/ })));
  });

  it("never offers the page itself or its descendants as Move to…'s parent (M14-A2)", async () => {
    const h = host((call) => {
      if (pathOf(call) === `${BASE}/entries`) {
        const item = (id: string, title: string) => ({ id, type: "section", locale: "en", title, status: "published", site: "main", url: null, locales: ["en"], parent: null, updatedAt: "2026-11-28T10:00:00Z" });
        return { status: 200, body: { items: [item(ids.home, "Home"), item(ids.about, "About"), item(ids.team, "Team"), item(ids.news, "Elsewhere")], next: null } };
      }
      return undefined;
    });
    await openTree(h);
    fireEvent.click(within(await menuOf("Home")).getByRole("menuitem", { name: "Move to…" }));
    const dialog = await screen.findByTestId("move-dialog");
    await within(dialog).findByRole("radio", { name: "Elsewhere · Section" });
    await waitFor(() => expect(within(dialog).queryByRole("radio", { name: "About · Section" })).toBeNull());
    expect(within(dialog).queryByRole("radio", { name: "Team · Section" })).toBeNull();
    expect(within(dialog).queryByRole("radio", { name: "Home · Section" })).toBeNull();
    const subtree = treeCalls(h).find((c) => url(c).searchParams.get("root") === ids.home && url(c).searchParams.get("limit") === "200");
    expect(subtree && url(subtree).searchParams.get("depth")).toBeNull();
  });

  it("moves a page with Move to…: a parent the rules allow, then a place among its children", async () => {
    const h = host((call) => {
      if (pathOf(call) === `${BASE}/entries`) {
        return { status: 200, body: { items: [{ id: ids.home, type: "section", locale: "en", title: "Home", status: "published", site: "main", url: "/", locales: ["en"], parent: null, updatedAt: "2026-11-28T10:00:00Z" }], next: null } };
      }
      return undefined;
    });
    await openTree(h);
    const menu = await menuOf("News");
    fireEvent.click(within(menu).getByRole("menuitem", { name: "Move to…" }));
    const dialog = await screen.findByTestId("move-dialog");
    // A news page may go at the top, or under a section (the search asks for those types only).
    await within(dialog).findByRole("radio", { name: "Home · Section" });
    const find = h.calls.find((c) => pathOf(c) === `${BASE}/entries` && url(c).searchParams.get("type") !== "menu")!;
    expect(url(find).searchParams.getAll("type")).toEqual(["section"]);
    fireEvent.click(within(dialog).getByRole("radio", { name: "Home · Section" }));
    await waitFor(() => expect(within(dialog).getByRole("button", { name: /At the end/ })).toBeTruthy());
    fireEvent.click(within(dialog).getByTestId("move-confirm"));
    await waitFor(() => expect(h.calls.find((c) => pathOf(c) === `${BASE}/entries/${ids.news}/move`)?.body).toEqual({ parent: ids.home, target: "shared" }));
    expect(await axeViolations()).toEqual([]);
  });

  it("offers New child page with the types allowed under the page, and opens the new page", async () => {
    const h = host((call) => {
      if (pathOf(call) === `${BASE}/entries` && call.method === "POST") return { status: 201, body: writeResult("0195f3b0-0000-7000-8000-0000000000aa", "story") };
      if (pathOf(call) === `${BASE}/entries/0195f3b0-0000-7000-8000-0000000000aa`) {
        return { status: 200, body: { id: "0195f3b0-0000-7000-8000-0000000000aa", type: "story", locale: "en", sys: { site: "main", version: null, revision: 1, status: "unpublished", title: "Big news", url: null, createdAt: "2026-11-29T10:00:00Z", updatedAt: "2026-11-29T10:00:00Z", publishedAt: null, firstPublishedAt: null, parent: ids.news }, fields: {} } };
      }
      return undefined;
    });
    await openTree(h);
    // Under Home: a section or a news page (stories go under news pages only), chosen first.
    fireEvent.click(within(await menuOf("Home")).getByRole("menuitem", { name: "New child page…" }));
    const choice = await screen.findByTestId("new-entry-types");
    expect(within(choice).getAllByRole("radio").map((r) => r.closest("label")?.textContent)).toEqual(["SectionA page with pages under it", "News page"]);
    expect(choice.textContent).toContain("Created as an unpublished draft.");
    expect(await axeViolations()).toEqual([]);
    fireEvent.click(within(screen.getByTestId("new-entry-dialog")).getByRole("button", { name: "Cancel" }));
    await waitFor(() => expect(screen.queryByTestId("new-entry-dialog")).toBeNull());
    // Under News: stories only, so straight to the create step, the parent fixed.
    fireEvent.click(within(await menuOf("News")).getByRole("menuitem", { name: "New child page…" }));
    const step = await screen.findByTestId("create-step");
    expect(within(step).getByTestId("create-fixed-parent").textContent).toBe("Will be placed under News.");
    fireEvent.change(within(step).getByRole("textbox", { name: "Title" }), { target: { value: "Big news" } });
    fireEvent.click(within(step).getByRole("button", { name: "Create" }));
    await waitFor(() => expect(h.calls.find((c) => pathOf(c) === `${BASE}/entries` && c.method === "POST")?.body).toEqual({ type: "story", site: "main", parent: ids.news, locale: "en", target: "shared", fields: { title: "Big news", slug: "big-news" } }));
    await screen.findByRole("heading", { level: 1, name: /Big news|Untitled/ });
  });

  it("keeps a chosen locale that isn't the site's default when creating a page from the tree", async () => {
    const madeId = "0195f3b0-0000-7000-8000-0000000000af";
    const made: Json = {
      id: madeId,
      type: "section",
      locale: "nb",
      sys: {
        site: "main",
        version: null,
        revision: 1,
        status: "unpublished",
        title: "Norsk side",
        url: null,
        locales: ["en", "nb"],
        createdAt: "2026-11-29T10:00:00Z",
        updatedAt: "2026-11-29T10:00:00Z",
        publishedAt: null,
        firstPublishedAt: null,
        parent: null,
        leases: [],
      },
      fields: { title: "Norsk side", slug: "norsk-side" },
    };
    const h = host((call) => {
      const path = pathOf(call);
      if (path === `${BASE}/entries` && call.method === "POST") return { status: 201, body: { entry: made } };
      if (path === `${BASE}/entries/${madeId}` && call.method === "GET") return { status: 200, body: made };
      return undefined;
    });
    render(
      <FakeAdmin services={servicesFor(h)} queries={testQueryClient()}>
        <StoryRouter path="/content">
          <ContentTree model={readForm(manifest, "en")} site="main" locale="nb" search={{}} />
        </StoryRouter>
      </FakeAdmin>,
    );
    await screen.findByRole("row", { name: /^Home/ });
    fireEvent.click(within(await menuOf("Home")).getByRole("menuitem", { name: "New child page…" }));
    const dialog = await screen.findByTestId("new-entry-dialog");
    const section = await within(dialog).findByRole("radio", { name: /Section/ });
    fireEvent.click(section);
    fireEvent.click(within(dialog).getByRole("button", { name: "Next" }));
    const step = await screen.findByTestId("create-step");
    fireEvent.change(within(step).getByRole("textbox", { name: "Title" }), { target: { value: "Norsk side" } });
    fireEvent.click(within(step).getByRole("button", { name: "Create" }));
    await waitFor(() =>
      expect(h.calls.find((c) => pathOf(c) === `${BASE}/entries` && c.method === "POST")?.body).toMatchObject({
        type: "section",
        site: "main",
        locale: "nb",
        target: "shared",
        fields: { title: "Norsk side", slug: "norsk-side" },
      }),
    );
  });

  it("deletes after a dry run, with the confirm token it gave", async () => {
    const h = host((call) => {
      if (pathOf(call) === `${BASE}/entries/${ids.news}/delete`) {
        const dry = url(call).searchParams.get("dryRun") === "true";
        return { status: 200, body: { ...(writeResult(ids.news) as { [key: string]: Json }), dryRun: dry }, ...(dry ? { headers: { "aronia-confirm-token": "ct-1" } } : {}) };
      }
      return undefined;
    });
    await openTree(h);
    fireEvent.click(within(await menuOf("News")).getByRole("menuitem", { name: "Delete" }));
    const dialog = await screen.findByTestId("entry-action-dialog");
    expect(within(dialog).getByText("Delete this page?")).toBeTruthy();
    await within(dialog).findByText("Also affects 1 other item.");
    expect(await axeViolations()).toEqual([]);
    fireEvent.click(within(dialog).getByTestId("entry-action-confirm"));
    await waitFor(() => expect(h.calls.filter((c) => pathOf(c) === `${BASE}/entries/${ids.news}/delete`)).toHaveLength(2));
    const [dry, real] = h.calls.filter((c) => pathOf(c) === `${BASE}/entries/${ids.news}/delete`);
    expect(url(dry!).searchParams.get("dryRun")).toBe("true");
    expect(url(real!).searchParams.get("dryRun")).toBeNull();
    expect(real!.confirmToken).toBe("ct-1");
    expect(real!.body).toEqual({ target: "shared" });
    await waitFor(() => expect(screen.getByTestId("tree-announcer").textContent).toBe("Done: News"));
  });

  it("says how many pages under it a delete hides, from the dry run's unplacedChildren warning (M14-B)", async () => {
    const warning: Json = { code: "unplacedChildren", path: null, message: "2 pages under it aren't published.", count: 2, entries: [ids.about, ids.contact] };
    const h = host((call) => {
      if (pathOf(call) === `${BASE}/entries/${ids.news}/delete`) {
        const dry = url(call).searchParams.get("dryRun") === "true";
        return { status: 200, body: { ...(writeResult(ids.news) as { [key: string]: Json }), sideEffects: [], warnings: [warning], dryRun: dry }, ...(dry ? { headers: { "aronia-confirm-token": "ct-2" } } : {}) };
      }
      return undefined;
    });
    await openTree(h);
    fireEvent.click(within(await menuOf("News")).getByRole("menuitem", { name: "Delete" }));
    const dialog = await screen.findByTestId("entry-action-dialog");
    const notice = await within(dialog).findByTestId("unplaced-children");
    expect(notice.textContent).toContain("2 unpublished child pages");
    // The warning is the UI language's, not the host's English message, and isn't listed twice.
    expect(within(dialog).queryByTestId("entry-action-warnings")).toBeNull();
    expect(await axeViolations()).toEqual([]);
    fireEvent.click(within(dialog).getByTestId("entry-action-confirm"));
    await waitFor(() => expect(h.calls.filter((c) => pathOf(c) === `${BASE}/entries/${ids.news}/delete`)).toHaveLength(2));
    expect(h.calls.filter((c) => pathOf(c) === `${BASE}/entries/${ids.news}/delete`)[1]!.confirmToken).toBe("ct-2");
  });

  it("says how many pages a deleted page hides in the deleted list (M14-B)", async () => {
    const h = host((call) => {
      if (pathOf(call) === `${BASE}/entries` && url(call).searchParams.get("deleted") === "true") {
        return {
          status: 200,
          body: { items: [{ id: ids.team, type: "section", locale: "en", title: "Old team", status: "unpublished", site: "main", url: null, locales: ["en"], parent: null, updatedAt: "2026-11-20T10:00:00Z", deleted: true, unplacedChildren: 3 }], next: null },
        };
      }
      return undefined;
    });
    renderAt("/admin/content", h, { browserLanguages: ["nb-NO"] });
    await screen.findByRole("row", { name: /^Home/ });
    fireEvent.click(screen.getByRole("checkbox", { name: /slettede/i }));
    expect((await screen.findByTestId("deleted-children")).textContent).toBe("3 undersider");
  });

  it("lists deleted pages under the filter, each with Restore", async () => {
    const h = host((call) => {
      if (pathOf(call) === `${BASE}/entries` && url(call).searchParams.get("deleted") === "true") {
        return { status: 200, body: { items: [{ id: ids.team, type: "section", locale: "en", title: "Old team", status: "unpublished", site: "main", url: null, locales: ["en"], parent: null, updatedAt: "2026-11-20T10:00:00Z", deleted: true }], next: null } };
      }
      return undefined;
    });
    await openTree(h);
    fireEvent.click(screen.getByRole("checkbox", { name: "Show deleted pages" }));
    const table = await screen.findByTestId("deleted-pages");
    const find = h.calls.find((c) => pathOf(c) === `${BASE}/entries` && url(c).searchParams.get("deleted") === "true")!;
    expect(url(find).searchParams.getAll("type")).toEqual(["section", "news", "story"]);
    expect(url(find).searchParams.get("site")).toBe("main");
    fireEvent.click(within(table).getByRole("button", { name: "Restore" }));
    const dialog = await screen.findByTestId("entry-action-dialog");
    await waitFor(() => expect(within(dialog).getByTestId("entry-action-confirm").hasAttribute("disabled")).toBe(false));
    fireEvent.click(within(dialog).getByTestId("entry-action-confirm"));
    await waitFor(() => expect(h.calls.filter((c) => pathOf(c) === `${BASE}/entries/${ids.team}/restore`)).toHaveLength(2));
    expect(await axeViolations()).toEqual([]);
  });

  it("reads and writes the working changeset in changeset mode", async () => {
    sessionStorage.setItem("aronia:working-in", CS);
    const h = host((call) => (pathOf(call) === `${BASE}/changesets/${CS}` ? { status: 200, body: { id: CS, title: "Spring", state: "open", kind: "named" } } : undefined));
    await openTree(h);
    expect(url(treeCalls(h)[0]!).searchParams.get("changeset")).toBe(CS);
    expect(screen.getByText(/Pages in the active request/)).toBeTruthy();
    const news = row("News");
    act(() => news.focus());
    fireEvent.keyDown(news, { key: "ArrowUp", altKey: true });
    await waitFor(() => expect(h.calls.find((c) => pathOf(c) === `${BASE}/entries/${ids.news}/move`)?.body).toEqual({ root: true, before: ids.home, changeset: CS }));
  });

  it("speaks Norwegian", async () => {
    const h = host();
    renderAt("/admin/content", h, { browserLanguages: ["nb-NO"] });
    await screen.findByRole("treegrid", { name: "Sidetre" });
    await screen.findByRole("row", { name: /^Home/ });
    expect(within(row("Home")).getByText("Seksjon")).toBeTruthy();
    expect(await axeViolations()).toEqual([]);
  });
});

describe("a type's list", () => {
  const authors = (n: number, from = 0) =>
    Array.from({ length: n }, (_, i) => ({
      id: `00000000-0000-7000-8000-0000000001${String(from + i).padStart(2, "0")}`,
      type: "author",
      locale: null,
      title: `Author ${from + i}`,
      status: "published",
      site: null,
      url: null,
      locales: [],
      parent: null,
      updatedAt: "2026-11-28T10:00:00Z",
      statuses: [{ locale: null, status: i % 2 ? "changed" : "published" }],
      lastEdit: { at: "2026-11-28T10:00:00Z", by: { kind: "user", id: "kari@example.com", client: null, name: "Kari Nordmann" } },
      leases: i === 0 ? [lease] : [],
    }));

  it("sorts, filters and pages with the cursor, the filters in the address", async () => {
    const h = host((call) => {
      if (pathOf(call) !== `${BASE}/entries` || call.method !== "GET") return undefined;
      const cursor = url(call).searchParams.get("cursor");
      return { status: 200, body: cursor ? { items: authors(1, 2), next: null } : { items: authors(2), next: "n1" } };
    });
    const { router } = renderAt("/admin/content/types/author", h);
    const table = await screen.findByTestId("type-list");
    const lastFind = () => url(h.calls.filter((c) => pathOf(c) === `${BASE}/entries`).at(-1)!).searchParams;
    expect(lastFind().getAll("type")).toEqual(["author"]);
    expect(lastFind().get("sort")).toBe("-updatedAt");
    // Not a site's type: no site.
    expect(lastFind().has("site")).toBe(false);
    expect(within(table).getByText("Being edited by Kari Nordmann")).toBeTruthy();
    expect(within(table).getAllByText("Kari Nordmann").length).toBeGreaterThan(0);
    expect(screen.getByRole("columnheader", { name: /Last edited/ }).getAttribute("aria-sort")).toBe("descending");
    expect(await axeViolations()).toEqual([]);

    fireEvent.click(screen.getByRole("button", { name: "Show more" }));
    await screen.findByText("Author 2");
    expect(lastFind().get("cursor")).toBe("n1");

    fireEvent.click(within(table).getByRole("button", { name: /^Title/ }));
    await waitFor(() => expect(lastFind().get("sort")).toBe("title"));
    expect((await screen.findByRole("columnheader", { name: /Title/ })).getAttribute("aria-sort")).toBe("ascending");

    fireEvent.click(screen.getByRole("checkbox", { name: "Edited by me" }));
    await waitFor(() => expect(lastFind().get("editedBy")).toBe("me"));
    fireEvent.click(screen.getByRole("radio", { name: "Changed" }));
    await waitFor(() => expect(lastFind().get("status")).toBe("changed"));
    // Deleted takes the status' place, and the search is one more.
    fireEvent.click(screen.getByRole("radio", { name: "Deleted" }));
    await waitFor(() => expect(lastFind().get("deleted")).toBe("true"));
    expect(lastFind().has("status")).toBe(false);
    fireEvent.change(screen.getByRole("searchbox", { name: "Search list" }), { target: { value: "kari" } });
    await waitFor(() => expect(lastFind().get("q")).toBe("kari"));
    expect(lastFind().get("sort")).toBe("title");
    expect(router.state.location.search).toEqual({ sort: "title", mine: true, deleted: true, q: "kari" });
    // Cleared, the sort stays and the box is empty.
    fireEvent.click(screen.getByRole("button", { name: "Clear filters" }));
    await waitFor(() => expect(router.state.location.search).toEqual({ sort: "title" }));
    await waitFor(() => expect(screen.getByRole<HTMLInputElement>("searchbox", { name: "Search list" }).value).toBe(""));
  });

  const listHost = () => host((call) => (pathOf(call) === `${BASE}/entries` && call.method === "GET" ? { status: 200, body: { items: authors(2), next: null } } : undefined));

  it("drops a pending search when Clear filters is pressed at once, and empties the box", async () => {
    const { router } = renderAt("/admin/content/types/author?status=changed", listHost());
    await screen.findByTestId("type-list");
    const searchbox = screen.getByRole<HTMLInputElement>("searchbox", { name: "Search list" });
    fireEvent.change(searchbox, { target: { value: "cen" } });
    const panel = within(screen.getByTestId("list-panel"));
    fireEvent.click(panel.getByRole("button", { name: "Clear filters" }));
    await waitFor(() => expect(router.state.location.search).toEqual({}));
    await act(async () => {
      await new Promise((resolve) => setTimeout(resolve, 350));
    });
    expect(router.state.location.search).toEqual({});
    expect(screen.getByRole<HTMLInputElement>("searchbox", { name: "Search list" }).value).toBe("");
  });

  it("drops a pending search when Clear filters on the empty list is pressed at once, and empties the box", async () => {
    const emptyHost = () =>
      host((call) => {
        if (pathOf(call) !== `${BASE}/entries` || call.method !== "GET") return undefined;
        const status = url(call).searchParams.get("status");
        return { status: 200, body: { items: status === "changed" ? [] : authors(2), next: null } };
      });
    const { router } = renderAt("/admin/content/types/author?status=changed", emptyHost());
    const main = within(await screen.findByRole("main"));
    await main.findByText("No matches for these filters.");
    const searchbox = screen.getByRole<HTMLInputElement>("searchbox", { name: "Search list" });
    fireEvent.change(searchbox, { target: { value: "cen" } });
    fireEvent.click(main.getByRole("button", { name: "Clear filters" }));
    await waitFor(() => expect(router.state.location.search).toEqual({}));
    await act(async () => {
      await new Promise((resolve) => setTimeout(resolve, 350));
    });
    expect(router.state.location.search).toEqual({});
    expect(screen.getByRole<HTMLInputElement>("searchbox", { name: "Search list" }).value).toBe("");
  });

  it("keeps a filter pressed while the search is pending", async () => {
    const { router } = renderAt("/admin/content/types/author", listHost());
    await screen.findByTestId("type-list");
    fireEvent.change(screen.getByRole("searchbox", { name: "Search list" }), { target: { value: "cen" } });
    fireEvent.click(screen.getByRole("radio", { name: "Changed" }));
    await waitFor(() => expect(router.state.location.search).toEqual({ status: "changed", q: "cen" }));
  });

  it("gives no stray write when another page is opened while the search is pending", async () => {
    const { router } = renderAt("/admin/content/types/author", listHost());
    await screen.findByTestId("type-list");
    fireEvent.change(screen.getByRole("searchbox", { name: "Search list" }), { target: { value: "cen" } });
    await act(async () => {
      await router.navigate({ to: "/settings" });
    });
    await screen.findByRole("heading", { level: 1, name: "General" });
    await act(async () => {
      await new Promise((resolve) => setTimeout(resolve, 350));
    });
    expect(router.state.location.pathname).toBe("/settings");
    expect(router.state.location.search).toEqual({});
  });

  it("has its filters in the panel, with the site's pages one press away and back", async () => {
    renderAt("/admin/content/types/author?status=changed&mine=1", host(() => undefined));
    const filters = await screen.findByTestId("list-panel");
    expect(filters.closest("#panel")).toBeTruthy();
    expect(within(filters).getByRole("heading", { name: "Author" })).toBeTruthy();
    // The panel shows them, so the page has no button for them.
    expect(screen.queryByTestId("list-filters")).toBeNull();
    expect(document.querySelector<HTMLElement>(".site-tab")?.hidden).toBe(true);
    fireEvent.click(within(filters).getByRole("button", { name: "Site pages" }));
    await waitFor(() => expect(document.querySelector<HTMLElement>(".site-tab")?.hidden).toBe(false));
    expect(document.activeElement).toBe(screen.getByRole("button", { name: /^Filters for Author/ }));
    // The page's own button counts what is set and brings them back.
    const button = screen.getByTestId("list-filters");
    expect(button.textContent).toContain("2 active");
    fireEvent.click(button);
    await waitFor(() => expect(document.activeElement).toBe(screen.getByRole("searchbox", { name: "Search list" })));
    expect(screen.queryByTestId("list-filters")).toBeNull();
  });

  it("says at the top of the panel how many filters are set, and clears them there and where nothing matches", async () => {
    const { router } = renderAt("/admin/content/types/author?mine=1&q=kari+n", host((call) => (pathOf(call) === `${BASE}/entries` && url(call).searchParams.has("q") ? { status: 200, body: { items: [], next: null } } : undefined)));
    const filters = await screen.findByTestId("list-panel");
    // Right under the list's name, before every filter.
    const set = within(filters).getByText("2 active filters");
    expect(set.compareDocumentPosition(within(filters).getByRole("searchbox")) & Node.DOCUMENT_POSITION_FOLLOWING).toBeTruthy();
    expect(within(filters).getByRole("button", { name: "Clear filters" })).toBeTruthy();
    const main = screen.getByRole("main");
    await within(main).findByText("No matches for these filters.");
    expect(await axeViolations()).toEqual([]);

    // The same words, everywhere.
    fireEvent.click(within(main).getByRole("button", { name: "Search “kari n” everywhere" }));
    const find = screen.getByTestId<HTMLInputElement>("palette-input");
    await waitFor(() => expect(document.activeElement).toBe(find));
    expect(find.value).toBe("kari n");
    expect(find.getAttribute("aria-expanded")).not.toBeNull();

    fireEvent.click(within(main).getByRole("button", { name: "Clear filters" }));
    await waitFor(() => expect(router.state.location.search).toEqual({}));
    expect(document.activeElement?.textContent).toBe("Author");
    await waitFor(() => expect(within(main).queryByText("No matches for these filters.")).toBeNull());
    expect(within(filters).queryByText(/active filters?/)).toBeNull();
  });

  it("begins with the search in a panel over the page", async () => {
    sizeWindow(390, 830);
    renderAt("/admin/content/types/author", host(() => undefined));
    fireEvent.click(await screen.findByRole("button", { name: "Search and filter" }));
    const filters = await screen.findByTestId("list-panel");
    await waitFor(() => expect(document.activeElement).toBe(within(filters).getByRole("searchbox")));
    expect(filters.querySelector("button, input")).toBe(document.activeElement);
    expect(within(filters).getByRole("button", { name: "Site pages" })).toBeTruthy();
  });

  it("creates a new one with New and opens it", async () => {
    const h = host((call) => {
      if (pathOf(call) === `${BASE}/entries` && call.method === "POST") return { status: 201, body: writeResult("0195f3b0-0000-7000-8000-0000000000bb", "author") };
      return undefined;
    });
    renderAt("/admin/content/types/author", h);
    await screen.findByRole("heading", { level: 1, name: "Author" });
    fireEvent.click(screen.getByRole("button", { name: "New author" }));
    const step = await screen.findByTestId("create-step");
    fireEvent.change(within(step).getByRole("textbox", { name: "Name" }), { target: { value: "Kari" } });
    fireEvent.click(within(step).getByRole("button", { name: "Create" }));
    await waitFor(() => expect(h.calls.find((c) => pathOf(c) === `${BASE}/entries` && c.method === "POST")?.body).toEqual({ type: "author", target: "shared", fields: { name: "Kari" } }));
  });

  const siteItems: Json = [
    { id: "main", locales: ["en"], defaultLocale: "en", urlStrategy: "localePrefixExceptDefault", origin: null, aliases: [], indexable: false, label: "Main", labels: { en: "Main", nb: "Hoved" } },
    { id: "docs", locales: ["en"], defaultLocale: "en", urlStrategy: "localePrefixExceptDefault", origin: null, aliases: [], indexable: false, label: "Docs", labels: { en: "Docs", nb: "Dokumentasjon" } },
  ];
  const quoting = (allowedSites: string[]) => {
    const withQuote: Json = {
      ...manifest,
      types: [
        ...(manifest["types"] as Json[]),
        {
          key: "quote",
          kind: "entry",
          name: "Quote",
          label: "Quote",
          titleField: "text",
          allowedSites,
          fields: [{ key: "text", kind: "text", label: "Text", required: true }],
        },
      ],
    };
    return host((call) => {
      const path = pathOf(call);
      if (path === `${BASE}/access`) return { status: 200, body: accessOf({ operations, sites: [{ site: "main", types: [] }, { site: "docs", types: [] }] }) };
      if (path === `${BASE}/schema`) return { status: 200, body: { hash: "h", applied: true, appliedHash: "h", manifest: withQuote } };
      if (path === `${BASE}/sites`) return { status: 200, body: { items: siteItems } };
      if (path === `${BASE}/entries` && call.method === "POST") return { status: 201, body: writeResult("0195f3b0-0000-7000-8000-0000000000ee", "quote") };
      return undefined;
    });
  };

  it("creates a type with [AllowedIn] in its only allowed site, whatever site is chosen", async () => {
    sessionStorage.setItem("aronia:site", "docs");
    const h = quoting(["main"]);
    renderAt("/admin/content/types/quote", h);
    await screen.findByRole("heading", { level: 1, name: "Quote" });
    fireEvent.click(screen.getByRole("button", { name: "New quote" }));
    const step = await screen.findByTestId("create-step");
    expect(within(step).queryByRole("button", { name: /Site/ })).toBeNull();
    fireEvent.change(within(step).getByRole("textbox", { name: "Text" }), { target: { value: "Made in admin" } });
    fireEvent.click(within(step).getByRole("button", { name: "Create" }));
    await waitFor(() =>
      expect(h.calls.find((c) => pathOf(c) === `${BASE}/entries` && c.method === "POST")?.body).toEqual({ type: "quote", site: "main", target: "shared", fields: { text: "Made in admin" } }),
    );
  });

  it("creates a type allowed in several sites in the site chosen in the switcher, without asking", async () => {
    sessionStorage.setItem("aronia:site", "docs");
    const h = quoting(["main", "docs"]);
    renderAt("/admin/content/types/quote", h);
    await screen.findByRole("heading", { level: 1, name: "Quote" });
    fireEvent.click(screen.getByRole("button", { name: "New quote" }));
    const step = await screen.findByTestId("create-step");
    expect(within(step).queryByRole("button", { name: /Site/ })).toBeNull();
    fireEvent.change(within(step).getByRole("textbox", { name: "Text" }), { target: { value: "In docs" } });
    fireEvent.click(within(step).getByRole("button", { name: "Create" }));
    await waitFor(() =>
      expect(h.calls.find((c) => pathOf(c) === `${BASE}/entries` && c.method === "POST")?.body).toEqual({ type: "quote", site: "docs", target: "shared", fields: { text: "In docs" } }),
    );
  });

  it("creates a shared localized type in the chosen site's default locale", async () => {
    sessionStorage.setItem("aronia:site", "docs");
    const withNote: Json = {
      ...manifest,
      types: [
        ...(manifest["types"] as Json[]),
        {
          key: "note",
          kind: "entry",
          name: "Note",
          label: "Note",
          localized: true,
          titleField: "title",
          fields: [{ key: "title", kind: "text", label: "Title", required: true, localized: true }],
        },
      ],
    };
    const sites: Json = [
      { id: "main", locales: ["en"], defaultLocale: "en", urlStrategy: "localePrefixExceptDefault", origin: null, aliases: [], indexable: false, label: "Main", labels: { en: "Main" } },
      { id: "docs", locales: ["en", "nb"], defaultLocale: "nb", urlStrategy: "localePrefixExceptDefault", origin: null, aliases: [], indexable: false, label: "Docs", labels: { en: "Docs" } },
    ];
    const h = host((call) => {
      const path = pathOf(call);
      if (path === `${BASE}/access`) return { status: 200, body: accessOf({ operations, sites: [{ site: "main", types: [] }, { site: "docs", types: [] }] }) };
      if (path === `${BASE}/schema`) return { status: 200, body: { hash: "h", applied: true, appliedHash: "h", manifest: withNote } };
      if (path === `${BASE}/sites`) return { status: 200, body: { items: sites } };
      if (path === `${BASE}/entries` && call.method === "POST") return { status: 201, body: writeResult("0195f3b0-0000-7000-8000-0000000000ef", "note") };
      return undefined;
    });
    renderAt("/admin/content/types/note", h);
    await screen.findByRole("heading", { level: 1, name: "Note" });
    fireEvent.click(screen.getByRole("button", { name: "New note" }));
    const step = await screen.findByTestId("create-step");
    fireEvent.change(within(step).getByRole("textbox", { name: "Title" }), { target: { value: "Hei" } });
    fireEvent.click(within(step).getByRole("button", { name: "Create" }));
    await waitFor(() =>
      expect(h.calls.find((c) => pathOf(c) === `${BASE}/entries` && c.method === "POST")?.body).toEqual({ type: "note", locale: "nb", target: "shared", fields: { title: "Hei" } }),
    );
  });

  it("creates a type where only some fields are localized in the list's language", async () => {
    sessionStorage.setItem("aronia:site", "docs");
    const withNote: Json = {
      ...manifest,
      types: [
        ...(manifest["types"] as Json[]),
        {
          key: "note",
          kind: "entry",
          name: "Note",
          label: "Note",
          titleField: "title",
          fields: [
            { key: "title", kind: "text", label: "Title", required: true },
            { key: "bio", kind: "text", label: "Bio", nullable: true, localized: true },
          ],
        },
      ],
    };
    const sites: Json = [
      { id: "main", locales: ["en"], defaultLocale: "en", urlStrategy: "localePrefixExceptDefault", origin: null, aliases: [], indexable: false, label: "Main", labels: { en: "Main" } },
      { id: "docs", locales: ["en", "nb"], defaultLocale: "en", urlStrategy: "localePrefixExceptDefault", origin: null, aliases: [], indexable: false, label: "Docs", labels: { en: "Docs" } },
    ];
    const h = host((call) => {
      const path = pathOf(call);
      if (path === `${BASE}/access`) return { status: 200, body: accessOf({ operations, sites: [{ site: "main", types: [] }, { site: "docs", types: [] }] }) };
      if (path === `${BASE}/schema`) return { status: 200, body: { hash: "h", applied: true, appliedHash: "h", manifest: withNote } };
      if (path === `${BASE}/sites`) return { status: 200, body: { items: sites } };
      if (path === `${BASE}/entries` && call.method === "POST") return { status: 201, body: writeResult("0195f3b0-0000-7000-8000-0000000000ef", "note") };
      return undefined;
    });
    renderAt("/admin/content/types/note?locale=nb", h);
    await screen.findByRole("heading", { level: 1, name: "Note" });
    fireEvent.click(screen.getByRole("button", { name: "New note" }));
    const step = await screen.findByTestId("create-step");
    fireEvent.change(within(step).getByRole("textbox", { name: "Title" }), { target: { value: "Hei" } });
    fireEvent.click(within(step).getByRole("button", { name: "Create" }));
    await waitFor(() =>
      expect(h.calls.find((c) => pathOf(c) === `${BASE}/entries` && c.method === "POST")?.body).toEqual({ type: "note", locale: "nb", target: "shared", fields: { title: "Hei" } }),
    );
  });
});

describe("singletons and menus", () => {
  it("open their entry directly from the Site tab", async () => {
    const settings = "0195f3b0-0000-7000-8000-0000000000cc";
    const h = host((call) => {
      if (pathOf(call) === `${BASE}/singletons/settings`) {
        return { status: 200, body: { id: settings, type: "settings", locale: null, sys: { site: "main", version: null, revision: 1, status: "published", title: null, url: null, createdAt: "2026-11-29T10:00:00Z", updatedAt: "2026-11-29T10:00:00Z", publishedAt: null, firstPublishedAt: null, parent: null }, fields: {} } };
      }
      if (pathOf(call) === `${BASE}/entries` && url(call).searchParams.get("type") === "menu") {
        return { status: 200, body: { items: [{ id: "0195f3b0-0000-7000-8000-0000000000dd", type: "menu", locale: "en", title: "main", status: "published", site: "main", url: null, locales: ["en"], parent: null, updatedAt: "2026-11-28T10:00:00Z" }], next: null } };
      }
      return undefined;
    });
    const view = renderAt("/admin/content", h);
    await within(await screen.findByTestId("panel-tree")).findByRole("row", { name: /^Home/ });
    const index = screen.getByRole("navigation", { name: "Also on this site" });
    // The menus are read once they are asked for.
    expect(h.calls.some((c) => url(c).searchParams.get("type") === "menu")).toBe(false);
    fireEvent.click(within(index).getByRole("button", { name: "Menu" }));
    const menuLink = await within(index).findByRole("link", { name: "main" });
    expect(menuLink.getAttribute("href")).toBe("/admin/entries/0195f3b0-0000-7000-8000-0000000000dd?locale=en");
    expect(within(index).getByRole("button", { name: "New menu" })).toBeTruthy();
    fireEvent.click(within(index).getByRole("button", { name: "Site settings" }));
    await waitFor(() => expect(h.calls.some((c) => pathOf(c) === `${BASE}/singletons/settings`)).toBe(true));
    expect(url(h.calls.find((c) => pathOf(c) === `${BASE}/singletons/settings`)!).searchParams.get("site")).toBe("main");
    await waitFor(() => expect(view.container.querySelector(".content-tree-page")).toBeNull());
  });

  it("open the singleton someone else made meanwhile when creating it races (M14-A2)", async () => {
    const settings = "0195f3b0-0000-7000-8000-0000000000cc";
    let asked = 0;
    const h = host((call) => {
      if (pathOf(call) === `${BASE}/singletons/settings`) {
        asked += 1;
        if (asked === 1) return { status: 404, body: { type: "about:blank", code: "not_found", reason: "entryNotFound", title: "Not found", status: 404 } };
        return { status: 200, body: { id: settings, type: "settings", locale: null, sys: { site: "main", version: null, revision: 1, status: "unpublished", title: null, url: null, createdAt: "2026-11-29T10:00:00Z", updatedAt: "2026-11-29T10:00:00Z", publishedAt: null, firstPublishedAt: null, parent: null }, fields: {} } };
      }
      if (pathOf(call) === `${BASE}/entries` && call.method === "POST") {
        return { status: 409, body: { type: "about:blank", code: "conflict", reason: "singletonExists", title: "Conflict", detail: "The site already has the singleton.", status: 409 } };
      }
      return undefined;
    });
    const view = renderAt("/admin/content", h);
    await within(await screen.findByTestId("panel-tree")).findByRole("row", { name: /^Home/ });
    fireEvent.click(within(screen.getByRole("navigation", { name: "Also on this site" })).getByRole("button", { name: "Site settings" }));
    await waitFor(() => expect(asked).toBe(2));
    expect(h.calls.some((c) => pathOf(c) === `${BASE}/entries` && c.method === "POST")).toBe(true);
    await waitFor(() => expect(view.container.querySelector(".content-tree-page")).toBeNull());
    expect(screen.queryByText("The site already has the singleton.")).toBeNull();
  });
});
