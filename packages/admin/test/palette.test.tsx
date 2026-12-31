// M14-B, global search against the fake host: Ctrl/Cmd-K goes to the box in the panel from anywhere; typing searches the tab's
// layer (entries.search) and lists each entry with its type, status and address; a pasted path or URL opens the page the
// core resolves (entries.get takes it where it takes an entry); quick actions (new entry, go to a section) and recent
// entries; combobox and listbox semantics with the keyboard; English and Norwegian.
import { act, cleanup, fireEvent, screen, waitFor, within } from "@testing-library/react";
import { afterEach, beforeEach, describe, expect, it } from "vitest";
import { anyOfTheWords, isPaletteKey } from "../src/components/CommandPalette.js";
import { readRecent, rememberRecent } from "../src/model/recent.js";
import { libraryHost } from "../testing/fixtures.js";
import { accessOf, axeViolations, fakeHost, problem, renderAt, sizeWindow, type Call, type Handler, type Json } from "./harness.js";

// The panel stands open beside the page.
beforeEach(() => sizeWindow());
afterEach(() => {
  cleanup();
  sessionStorage.clear();
  localStorage.clear();
});

const BASE = "/api/authoring/v1";
const CS = "0195f3b0-0000-7000-8000-00000000c503";
const ABOUT = "0195f3b0-1a2b-7c3d-8e4f-5a6b7c8d9e20";
const STORY = "0195f3b0-1a2b-7c3d-8e4f-5a6b7c8d9e21";
const url = (call: Call) => new URL(call.path, "https://cms.example.com");
const pathOf = (call: Call) => url(call).pathname;

const manifest: Json = {
  types: [
    {
      key: "page",
      kind: "page",
      name: "Page",
      label: "Page",
      localized: true,
      titleField: "title",
      route: { pattern: "{parent}/{slug}", tree: true },
      fields: [
        { key: "slug", kind: "slug", builtIn: true, required: true, nullable: false, localized: true },
        { key: "title", kind: "text", label: "Title", required: true, localized: true },
      ],
    },
    { key: "author", kind: "entry", name: "Author", label: "Author", titleField: "name", fields: [{ key: "name", kind: "text", label: "Name", required: true }] },
    { key: "settings", kind: "entry", name: "Site settings", label: "Site settings", singleton: true, fields: [{ key: "name", kind: "text", label: "Name" }] },
  ],
  objects: [],
  enums: [],
  labels: { nb: { page: "Side", author: "Forfatter" } },
};

const operations = ["access.mine", "schema.get", "sites.list", "sites.tree", "entries.find", "entries.search", "entries.get", "entries.create", "drafts.lease"];

const summary = (id: string, title: string, type: string, status: string, path: string | null): Json => ({
  id,
  type,
  locale: "en",
  title,
  status,
  site: "main",
  url: path,
  locales: ["en"],
  parent: null,
  updatedAt: "2026-11-29T09:00:00Z",
});

const entry = (id: string, title: string): Json => ({
  id,
  type: "page",
  locale: "en",
  sys: { site: "main", version: 1, revision: 2, status: "published", title, url: "/about", locales: ["en"], createdAt: "2026-11-01T08:00:00Z", updatedAt: "2026-11-29T09:00:00Z", publishedAt: null, firstPublishedAt: null, parent: null, leases: [] },
  fields: { slug: "about", title },
});

function host(extra: Handler = () => undefined) {
  return fakeHost(async (call) => {
    const answer = await extra(call);
    if (answer) return answer;
    const path = pathOf(call);
    if (path === `${BASE}/access`) return { status: 200, body: accessOf({ operations }) };
    if (path === `${BASE}/schema`) return { status: 200, body: { hash: "h", applied: true, appliedHash: "h", manifest } };
    if (path === `${BASE}/entries/search`) {
      return {
        status: 200,
        body: {
          items: [
            { entry: summary(ABOUT, "About us", "page", "published", "/about"), matchedLocale: "en", inTitle: true, score: 2 },
            { entry: summary(STORY, "About the team", "page", "changed", "/about/team"), matchedLocale: "en", inTitle: true, score: 1 },
          ],
          next: null,
        },
      };
    }
    if (path === `${BASE}/entries/${ABOUT}` || path === `${BASE}/entries/main:/about` || path === `${BASE}/entries/main%3A%2Fabout`) return { status: 200, body: entry(ABOUT, "About us") };
    if (path.startsWith(`${BASE}/entries/${ABOUT}/`)) return { status: 200, body: { items: [], next: null } };
    return undefined;
  });
}

/** The frame, with what the person may do and the site known. */
async function frame(site = "Site") {
  await screen.findByRole("tab", { name: site });
  await screen.findByTestId("welcome");
}

async function openPalette() {
  fireEvent.keyDown(document.body, { key: "k", ctrlKey: true });
  const palette = await screen.findByTestId("palette");
  return { palette, input: screen.getByTestId("palette-input") };
}

const options = (palette: HTMLElement) => within(palette).queryAllByRole("option");

describe("global search", () => {
  it("opens with Ctrl-K (off a Mac) and with a press in the box, focused on the combobox, and closes with its button", async () => {
    renderAt("/admin/", host());
    await frame();
    const { input } = await openPalette();
    await waitFor(() => expect(document.activeElement).toBe(input));
    expect(input.getAttribute("aria-expanded")).toBe("true");
    fireEvent.keyDown(input, { key: "Escape" });
    await waitFor(() => expect(screen.queryByTestId("palette")).toBeNull());
    // Cmd-K is a Mac's: elsewhere it is left alone.
    fireEvent.keyDown(document.body, { key: "k", metaKey: true });
    await new Promise((resolve) => setTimeout(resolve, 20));
    expect(screen.queryByTestId("palette")).toBeNull();
    fireEvent.click(screen.getByRole("tab", { name: "Site" }));
    fireEvent.click(screen.getByTestId("palette-input"));
    await screen.findByTestId("palette");
    // A visible close control (a phone has no Escape key).
    fireEvent.click(screen.getByRole("button", { name: "Close search" }));
    await waitFor(() => expect(screen.queryByTestId("palette")).toBeNull());
  });

  it("takes Cmd-K on a Mac and Ctrl-K elsewhere, never both", () => {
    const key = (mods: { ctrlKey?: boolean; metaKey?: boolean; altKey?: boolean; shiftKey?: boolean }, k = "k") => ({ key: k, ctrlKey: false, metaKey: false, altKey: false, shiftKey: false, ...mods });
    expect(isPaletteKey(key({ metaKey: true }), true)).toBe(true);
    expect(isPaletteKey(key({ ctrlKey: true }), true)).toBe(false);
    expect(isPaletteKey(key({ ctrlKey: true, metaKey: true }), true)).toBe(false);
    expect(isPaletteKey(key({ ctrlKey: true }), false)).toBe(true);
    expect(isPaletteKey(key({ metaKey: true }), false)).toBe(false);
    expect(isPaletteKey(key({ ctrlKey: true }, "K"), false)).toBe(true);
    expect(isPaletteKey(key({ ctrlKey: true, shiftKey: true }), false)).toBe(false);
    expect(isPaletteKey(key({ metaKey: true, altKey: true }), true)).toBe(false);
  });

  it("leaves Ctrl-K to a shortcut handled below it (the rich-text editor's link picker)", async () => {
    renderAt("/admin/", host());
    await frame();
    const taken = (event: KeyboardEvent) => event.preventDefault();
    document.body.addEventListener("keydown", taken);
    try {
      fireEvent.keyDown(document.body, { key: "k", ctrlKey: true });
      await new Promise((resolve) => setTimeout(resolve, 20));
      expect(screen.queryByTestId("palette")).toBeNull();
    } finally {
      document.body.removeEventListener("keydown", taken);
    }
  });

  it("searches the tab's layer and lists each entry with its type, status and address, then opens one with the keyboard", async () => {
    const h = host();
    renderAt("/admin/", h);
    await frame();
    const { palette, input } = await openPalette();
    fireEvent.change(input, { target: { value: "about" } });
    const results = await within(palette).findByRole("group", { name: "In the title" });
    const found = within(results).getAllByRole("option");
    expect(found.map((o) => o.querySelector(".palette-option-label")?.textContent)).toEqual(["About us", "About the team"]);
    expect(within(found[0]!).getByText("Page")).toBeTruthy();
    expect(within(found[0]!).getByText("Published")).toBeTruthy();
    expect(within(found[1]!).getByText("/about/team")).toBeTruthy();
    expect(within(found[1]!).getByText("Changed")).toBeTruthy();
    const search = h.calls.find((c) => pathOf(c) === `${BASE}/entries/search`)!;
    expect(url(search).searchParams.get("q")).toBe("about");
    expect(url(search).searchParams.get("changeset")).toBeNull();
    expect(screen.getByTestId("palette-status").textContent).toBe("2 entries found.");
    // The first option is active; the arrows move it (aria-activedescendant), Enter opens it.
    expect(input.getAttribute("aria-activedescendant")).toBe(found[0]!.id);
    expect(found[0]!.getAttribute("aria-selected")).toBe("true");
    fireEvent.keyDown(input, { key: "ArrowDown" });
    expect(input.getAttribute("aria-activedescendant")).toBe(found[1]!.id);
    fireEvent.keyDown(input, { key: "ArrowUp" });
    fireEvent.keyDown(input, { key: "ArrowUp" });
    expect(input.getAttribute("aria-activedescendant")).toBe(options(palette).at(-1)!.id);
    fireEvent.keyDown(input, { key: "ArrowDown" });
    expect(input.getAttribute("aria-activedescendant")).toBe(found[0]!.id);
    expect(await axeViolations()).toEqual([]);
    fireEvent.keyDown(input, { key: "Enter" });
    await waitFor(() => expect(screen.queryByTestId("palette")).toBeNull());
    await waitFor(() => expect(h.calls.some((c) => pathOf(c) === `${BASE}/entries/${ABOUT}`)).toBe(true));
  });

  it("puts a page found by a stop-word search in the titles group beside a redirect", async () => {
    const hit = (id: string, title: string, type: string) => ({ entry: summary(id, title, type, "published", null), matchedLocale: "en", inTitle: true, score: 1 });
    const h = host((call) =>
      pathOf(call) === `${BASE}/entries/search`
        ? { status: 200, body: { items: [hit(ABOUT, "About us", "page"), hit(STORY, "About", "redirect")], next: null } }
        : undefined,
    );
    renderAt("/admin/", h);
    await frame();
    const { palette, input } = await openPalette();
    fireEvent.change(input, { target: { value: "about" } });
    const titles = await within(palette).findByRole("group", { name: "In the title" });
    const found = within(titles).getAllByRole("option");
    expect(found.map((o) => o.querySelector(".palette-option-label")?.textContent)).toEqual(["About us", "About"]);
    expect(within(found[0]!).getByText("Page")).toBeTruthy();
    expect(within(found[1]!).getByText("Redirect")).toBeTruthy();
    expect(within(palette).queryByRole("group", { name: "In the text" })).toBeNull();
    expect(await axeViolations()).toEqual([]);
  });

  it("lists the entries with the words in their title first, whatever their type, and Enter opens the best of them", async () => {
    const hit = (id: string, title: string, type: string, inTitle: boolean) => ({ entry: summary(id, title, type, "published", null), matchedLocale: "en", inTitle, score: 1 });
    const h = host((call) =>
      pathOf(call) === `${BASE}/entries/search`
        ? { status: 200, body: { items: [hit(STORY, "Rain Jacket", "author", true), hit(ABOUT, "Our workshop", "page", false)], next: null } }
        : undefined,
    );
    const { router } = renderAt("/admin/", h);
    await frame();
    const { palette, input } = await openPalette();
    fireEvent.change(input, { target: { value: "rain jacket" } });
    const titles = await within(palette).findByRole("group", { name: "In the title" });
    expect(within(titles).getByRole("option").textContent).toContain("Rain Jacket");
    expect(within(within(palette).getByRole("group", { name: "In the text" })).getByRole("option").textContent).toContain("Our workshop");
    expect(input.getAttribute("aria-activedescendant")).toBe(options(palette)[0]!.id);
    expect(await axeViolations()).toEqual([]);
    fireEvent.keyDown(input, { key: "Enter" });
    await waitFor(() => expect(router.state.location.pathname).toContain(`/entries/${STORY}`));
  });

  it("searches the changeset the tab works in", async () => {
    sessionStorage.setItem("aronia:working-in", CS);
    const h = host((call) => (pathOf(call) === `${BASE}/changesets/${CS}` ? { status: 200, body: { id: CS, title: "Spring", state: "open", kind: "named" } } : undefined));
    renderAt("/admin/", h);
    await frame();
    const { palette, input } = await openPalette();
    fireEvent.change(input, { target: { value: "team" } });
    await within(palette).findByRole("group", { name: "In the title" });
    expect(url(h.calls.find((c) => pathOf(c) === `${BASE}/entries/search`)!).searchParams.get("changeset")).toBe(CS);
  });

  it("opens the page at a pasted path or URL, as the core resolves it", async () => {
    const h = host((call) => {
      const path = decodeURIComponent(pathOf(call));
      if (path === `${BASE}/entries/https://www.example.com/missing`) return problem(404, "not_found", "entry", "No page is published at https://www.example.com/missing.", "Check the address.");
      return undefined;
    });
    renderAt("/admin/", h);
    await frame();
    let { palette, input } = await openPalette();
    fireEvent.change(input, { target: { value: "/about" } });
    const address = await within(palette).findByRole("group", { name: "Address" });
    expect(within(address).getByRole("option").textContent).toContain("Open the page at /about");
    // Only the address is offered: no search, no actions.
    expect(options(palette)).toHaveLength(1);
    expect(screen.getByTestId("palette-status").textContent).toBe("Press Enter to open the page at this address.");
    expect(await axeViolations()).toEqual([]);
    fireEvent.keyDown(input, { key: "Enter" });
    await waitFor(() => expect(screen.queryByTestId("palette")).toBeNull());
    const get = h.calls.find((c) => decodeURIComponent(pathOf(c)) === `${BASE}/entries/main:/about`);
    expect(get).toBeTruthy();
    expect(h.calls.some((c) => pathOf(c) === `${BASE}/entries/search`)).toBe(false);
    await waitFor(() => expect(h.calls.some((c) => pathOf(c) === `${BASE}/entries/${ABOUT}`)).toBe(true));

    // A URL goes as it is; the core's refusal shows in the palette, which stays open.
    ({ palette, input } = await openPalette());
    fireEvent.change(input, { target: { value: "https://www.example.com/missing" } });
    fireEvent.keyDown(input, { key: "Enter" });
    expect((await within(palette).findByTestId("palette-failure")).textContent).toBe("No page is published at https://www.example.com/missing.");
    expect(screen.getByTestId("palette")).toBeTruthy();
  });

  it("opens a page of the tab's layer that was never published, by the address its preview has", async () => {
    const h = host((call) => {
      const path = decodeURIComponent(pathOf(call));
      if (path === `${BASE}/access`) return { status: 200, body: accessOf({ operations: [...operations, "preview.createToken"] }) };
      if (path === `${BASE}/entries/main:/news/first` || path === `${BASE}/entries/main:/nothing`) return problem(404, "not_found", "entry", "No page is published there.", "Check the address.");
      if (path === `${BASE}/preview-tokens`) return { status: 201, body: { token: { id: "t1", expiresAt: "2099-12-01T10:15:00Z" }, secret: "arp_abcdefghijklmnop" } };
      if (path === "/api/query/v1/sites/main/resolve" && url(call).searchParams.get("path") === "/news/first") return { status: 200, body: { kind: "entry", entry: { id: STORY, locale: "en" }, route: { locale: "en" } } };
      return undefined;
    });
    const { router } = renderAt("/admin/", h);
    await frame();
    const { palette, input } = await openPalette();
    fireEvent.change(input, { target: { value: "/nothing" } });
    fireEvent.keyDown(input, { key: "Enter" });
    expect((await within(palette).findByTestId("palette-failure")).textContent).toBe("No page is published there.");
    fireEvent.change(input, { target: { value: "/news/first" } });
    fireEvent.keyDown(input, { key: "Enter" });
    await waitFor(() => expect(router.state.location.pathname).toContain(`/entries/${STORY}`));
    expect(h.calls.find((c) => pathOf(c) === `${BASE}/preview-tokens`)!.body).toMatchObject({ site: "main", shared: true });
  });

  it("keeps recent entries per user, each with the layer it was opened in", () => {
    rememberRecent("ola@example.com", { id: ABOUT, title: "About us", type: "page", locale: "en", changeset: null });
    rememberRecent("ola@example.com", { id: STORY, title: "A story", type: "page", locale: null, changeset: CS });
    rememberRecent("ola@example.com", { id: ABOUT, title: "About us", type: "page", locale: "en", changeset: null });
    rememberRecent("kari@example.com", { id: STORY, title: "Kari's", type: "page", locale: null, changeset: null });
    rememberRecent(null, { id: STORY, title: "Nobody's", type: "page", locale: null, changeset: null });
    expect(readRecent("ola@example.com").map((r) => [r.id, r.changeset])).toEqual([
      [ABOUT, null],
      [STORY, CS],
    ]);
    expect(readRecent("kari@example.com").map((r) => r.title)).toEqual(["Kari's"]);
    expect(readRecent(null)).toEqual([]);
    expect(localStorage.getItem("aronia:recent")).toBeNull();
  });

  it("opens a recent entry in the changeset it was opened in, and never shows another user's or the old shared list", async () => {
    localStorage.setItem("aronia:recent", JSON.stringify([{ id: ABOUT, title: "Someone else's", type: "page", locale: "en" }]));
    localStorage.setItem("aronia:recent:kari@example.com", JSON.stringify([{ id: ABOUT, title: "Kari's", type: "page", locale: "en", changeset: null }]));
    localStorage.setItem("aronia:recent:ola@example.com", JSON.stringify([{ id: STORY, title: "Made in Spring", type: "page", locale: null, changeset: CS }]));
    const h = host((call) => {
      if (pathOf(call) === `${BASE}/changesets/${CS}`) return { status: 200, body: { id: CS, title: "Spring", state: "open", kind: "named" } };
      if (pathOf(call) === `${BASE}/entries/${STORY}`) return url(call).searchParams.get("changeset") === CS ? { status: 200, body: entry(STORY, "Made in Spring") } : problem(404, "not_found", "entry", "No entry.", "Check the id.");
      return undefined;
    });
    renderAt("/admin/", h);
    await frame();
    const { palette } = await openPalette();
    const recent = await within(palette).findByRole("group", { name: "Recent" });
    const shown = within(recent).getAllByRole("option");
    expect(shown.map((o) => o.querySelector(".palette-option-label")?.textContent)).toEqual(["Made in Spring"]);
    expect(within(shown[0]!).getByText("in a request")).toBeTruthy();
    fireEvent.click(shown[0]!);
    await waitFor(() => expect(screen.queryByTestId("palette")).toBeNull());
    await waitFor(() => expect(h.calls.some((c) => pathOf(c) === `${BASE}/entries/${STORY}` && url(c).searchParams.get("changeset") === CS)).toBe(true));
    expect(h.calls.some((c) => pathOf(c) === `${BASE}/entries/${STORY}` && url(c).searchParams.get("changeset") === null)).toBe(false);
  });

  it("offers recent entries, new entries of a type and the sections, filtered by what is typed", async () => {
    localStorage.setItem("aronia:recent:ola@example.com", JSON.stringify([{ id: ABOUT, title: "About us", type: "page", locale: "en", changeset: null }]));
    const h = host();
    renderAt("/admin/", h);
    await frame();
    const { palette, input } = await openPalette();
    await waitFor(() => expect(within(palette).getByRole("group", { name: "Create" })).toBeTruthy());
    expect(within(within(palette).getByRole("group", { name: "Recent" })).getByRole("option").textContent).toContain("About us");
    // Singletons are opened, not made (a page type without parent types may go at the root).
    expect(within(within(palette).getByRole("group", { name: "Create" })).getAllByRole("option").map((o) => o.textContent)).toEqual(["New page", "New author"]);
    expect(within(within(palette).getByRole("group", { name: "Go to" })).getAllByRole("option").map((o) => o.textContent)).toEqual([
      "Go to Today",
      "Go to Content",
      "Go to Media",
      "Go to Requests",
      "Go to People",
      "Go to Settings",
    ]);
    expect(await axeViolations()).toEqual([]);
    fireEvent.change(input, { target: { value: "media" } });
    await waitFor(() => expect(within(palette).queryByRole("group", { name: "Recent" })).toBeNull());
    const go = within(within(palette).getByRole("group", { name: "Go to" })).getAllByRole("option");
    expect(go.map((o) => o.textContent)).toEqual(["Go to Media"]);
    fireEvent.click(go[0]!);
    await waitFor(() => expect(screen.queryByTestId("palette")).toBeNull());
    await screen.findByRole("heading", { level: 1, name: "Media" });
  });

  it("starts a new entry from its quick action", async () => {
    renderAt("/admin/", host());
    await frame();
    const { palette, input } = await openPalette();
    fireEvent.change(input, { target: { value: "new auth" } });
    fireEvent.click(await within(palette).findByRole("option", { name: "New author" }));
    expect(await screen.findByRole("heading", { name: "New author" })).toBeTruthy();
  });

  const siteItems: Json[] = [
    { id: "main", locales: ["en"], defaultLocale: "en", urlStrategy: "localePrefixExceptDefault", origin: null, aliases: [], indexable: false, label: "Main", labels: { en: "Main", nb: "Hoved" } },
    { id: "docs", locales: ["en"], defaultLocale: "en", urlStrategy: "localePrefixExceptDefault", origin: null, aliases: [], indexable: false, label: "Docs", labels: { en: "Docs", nb: "Dokumentasjon" } },
  ];
  const createdId = "0195f3b0-1a2b-7c3d-8e4f-5a6b7c8d9e30";

  function siteHost(options: { served?: Json[]; extraTypes?: Json[]; refuseFirst?: boolean } = {}) {
    const served = options.served ?? siteItems;
    const base = manifest as { [key: string]: Json };
    const siteManifest: Json = {
      ...base,
      types: [
        ...(base["types"] as Json[]),
        { key: "quote", kind: "entry", name: "Quote", label: "Quote", titleField: "text", allowedSites: ["main", "docs"], fields: [{ key: "text", kind: "text", label: "Text", required: true }] },
        { key: "guide", kind: "entry", name: "Guide", label: "Guide", titleField: "text", allowedSites: ["docs"], fields: [{ key: "text", kind: "text", label: "Text", required: true }] },
        ...(options.extraTypes ?? []),
      ],
    };
    let made: { type: string; site: string | null; text: string } | null = null;
    let posts = 0;
    const entryOf = (type: string, site: string | null, text: string): Json => ({
      id: createdId,
      type,
      locale: null,
      sys: { site, version: null, revision: 1, status: "unpublished", title: text, url: null, locales: [], createdAt: "2026-11-29T10:00:00Z", updatedAt: "2026-11-29T10:00:00Z", publishedAt: null, firstPublishedAt: null, parent: null, leases: [] },
      fields: { text },
    });
    return fakeHost((call) => {
      const path = pathOf(call);
      if (path === `${BASE}/access`)
        return {
          status: 200,
          body: accessOf({ operations, sites: served.map((s) => ({ site: (s as { id: string }).id, types: [] })) }),
        };
      if (path === `${BASE}/schema`) return { status: 200, body: { hash: "h", applied: true, appliedHash: "h", manifest: siteManifest } };
      if (path === `${BASE}/sites`) return { status: 200, body: { items: served } };
      if (path === `${BASE}/entries` && call.method === "POST") {
        posts++;
        if (options.refuseFirst && posts === 1) return problem(400, "validation", "badInput", "The request is invalid.", "Choose another site.");
        const body = call.body as { type: string; site?: string; fields: { text: string } };
        made = { type: body.type, site: body.site ?? null, text: body.fields.text };
        return { status: 201, body: { entry: entryOf(made.type, made.site, made.text) } };
      }
      if (path === `${BASE}/entries/${createdId}` && call.method === "GET" && made) return { status: 200, body: entryOf(made.type, made.site, made.text) };
      return undefined;
    });
  }

  const createFromPalette = async (query: string) => {
    const input = await screen.findByTestId("palette-input");
    fireEvent.change(input, { target: { value: query } });
    fireEvent.click(await within(screen.getByTestId("palette")).findByRole("option", { name: "New " + query.replace(/^new /, "") }));
    return screen.findByTestId("new-entry-dialog");
  };

  it("creates a type allowed in one site under All sites, using that site", async () => {
    const h = siteHost();
    renderAt("/admin/", h);
    await frame();
    await openPalette();
    const dialog = await createFromPalette("new guide");
    expect(within(dialog).queryByRole("button", { name: /Site/ })).toBeNull();
    fireEvent.change(within(dialog).getByRole("textbox", { name: "Text" }), { target: { value: "A guide" } });
    fireEvent.click(within(dialog).getByRole("button", { name: "Create" }));
    await waitFor(() =>
      expect(h.calls.find((c) => pathOf(c) === `${BASE}/entries` && c.method === "POST")?.body).toEqual({ type: "guide", site: "docs", target: "shared", fields: { text: "A guide" } }),
    );
  });

  const localizedSites: Json[] = [
    { id: "main", locales: ["en", "nb"], defaultLocale: "en", urlStrategy: "localePrefixExceptDefault", origin: null, aliases: [], indexable: false, label: "Main", labels: { en: "Main", nb: "Hoved" } },
    { id: "docs", locales: ["en", "nb"], defaultLocale: "nb", urlStrategy: "localePrefixExceptDefault", origin: null, aliases: [], indexable: false, label: "Docs", labels: { en: "Docs", nb: "Dokumentasjon" } },
  ];

  it("uses the chosen site's default locale for a page from the palette under All sites", async () => {
    const h = siteHost({ served: localizedSites });
    renderAt("/admin/", h);
    await frame();
    await openPalette();
    const dialog = await createFromPalette("new page");
    fireEvent.click(within(dialog).getByRole("button", { name: /Site/ }));
    fireEvent.click(await screen.findByRole("option", { name: "Docs" }));
    fireEvent.change(within(dialog).getByRole("textbox", { name: "Title" }), { target: { value: "Docs page" } });
    fireEvent.click(within(dialog).getByRole("radio", { name: "No parent (the site's root)" }));
    fireEvent.click(within(dialog).getByRole("button", { name: "Create" }));
    await waitFor(() =>
      expect(h.calls.find((c) => pathOf(c) === `${BASE}/entries` && c.method === "POST")?.body).toEqual({
        type: "page",
        site: "docs",
        locale: "nb",
        target: "shared",
        fields: { title: "Docs page", slug: "docs-page" },
      }),
    );
  });

  it("uses the only allowed site's default locale for a localized type from the palette under All sites, without asking", async () => {
    const localizedGuide: Json = {
      key: "localGuide",
      kind: "entry",
      name: "Local guide",
      label: "Local guide",
      localized: true,
      titleField: "title",
      allowedSites: ["docs"],
      fields: [{ key: "title", kind: "text", label: "Title", required: true, localized: true }],
    };
    const h = siteHost({ served: localizedSites, extraTypes: [localizedGuide] });
    renderAt("/admin/", h);
    await frame();
    await openPalette();
    const dialog = await createFromPalette("new local guide");
    expect(within(dialog).queryByRole("button", { name: /Site/ })).toBeNull();
    fireEvent.change(within(dialog).getByRole("textbox", { name: "Title" }), { target: { value: "Hei" } });
    fireEvent.click(within(dialog).getByRole("button", { name: "Create" }));
    await waitFor(() =>
      expect(h.calls.find((c) => pathOf(c) === `${BASE}/entries` && c.method === "POST")?.body).toEqual({
        type: "localGuide",
        site: "docs",
        locale: "nb",
        target: "shared",
        fields: { title: "Hei" },
      }),
    );
  });

  it("asks for the site under All sites when the type is allowed in several", async () => {
    const h = siteHost();
    renderAt("/admin/", h);
    await frame();
    await openPalette();
    const dialog = await createFromPalette("new quote");
    fireEvent.click(within(dialog).getByRole("button", { name: /Site/ }));
    fireEvent.click(await screen.findByRole("option", { name: "Docs" }));
    fireEvent.change(within(dialog).getByRole("textbox", { name: "Text" }), { target: { value: "A quote" } });
    fireEvent.click(within(dialog).getByRole("button", { name: "Create" }));
    await waitFor(() =>
      expect(h.calls.find((c) => pathOf(c) === `${BASE}/entries` && c.method === "POST")?.body).toEqual({ type: "quote", site: "docs", target: "shared", fields: { text: "A quote" } }),
    );
  });

  it("uses the site chosen in the switcher for the palette's New …, without asking", async () => {
    sessionStorage.setItem("aronia:site", "main");
    const h = siteHost();
    renderAt("/admin/", h);
    await frame();
    const { palette, input } = await openPalette();
    fireEvent.change(input, { target: { value: "new " } });
    await waitFor(() => expect(options(palette).map((o) => o.textContent)).toEqual(expect.arrayContaining(["New quote", "New author"])));
    expect(options(palette).map((o) => o.textContent)).not.toContain("New guide");
    fireEvent.change(input, { target: { value: "new quote" } });
    fireEvent.click(await within(palette).findByRole("option", { name: "New quote" }));
    const dialog = await screen.findByTestId("new-entry-dialog");
    expect(within(dialog).queryByRole("button", { name: /Site/ })).toBeNull();
    fireEvent.change(within(dialog).getByRole("textbox", { name: "Text" }), { target: { value: "In main" } });
    fireEvent.click(within(dialog).getByRole("button", { name: "Create" }));
    await waitFor(() =>
      expect(h.calls.find((c) => pathOf(c) === `${BASE}/entries` && c.method === "POST")?.body).toEqual({ type: "quote", site: "main", target: "shared", fields: { text: "In main" } }),
    );
  });

  it("uses the one visible site when another allowed site is not served", async () => {
    const h = siteHost({ served: [siteItems[0]!] });
    renderAt("/admin/", h);
    await frame();
    await openPalette();
    const dialog = await createFromPalette("new quote");
    expect(within(dialog).queryByRole("button", { name: /Site/ })).toBeNull();
    fireEvent.change(within(dialog).getByRole("textbox", { name: "Text" }), { target: { value: "Only main" } });
    fireEvent.click(within(dialog).getByRole("button", { name: "Create" }));
    await waitFor(() =>
      expect(h.calls.find((c) => pathOf(c) === `${BASE}/entries` && c.method === "POST")?.body).toEqual({ type: "quote", site: "main", target: "shared", fields: { text: "Only main" } }),
    );
  });

  it("doesn't offer a type with no visible allowed site", async () => {
    const h = siteHost({ served: [siteItems[0]!] });
    renderAt("/admin/", h);
    await frame();
    const { palette, input } = await openPalette();
    fireEvent.change(input, { target: { value: "new guide" } });
    await new Promise((resolve) => setTimeout(resolve, 50));
    expect(options(palette).map((o) => o.textContent)).not.toContain("New guide");
  });

  it("doesn't offer a type allowed only in a site the person can't see under All sites", async () => {
    const third: Json = { key: "third", kind: "entry", name: "Third", label: "Third", titleField: "text", allowedSites: ["third"], fields: [{ key: "text", kind: "text", label: "Text", required: true }] };
    const h = siteHost({ served: siteItems, extraTypes: [third] });
    renderAt("/admin/", h);
    await frame();
    const { palette, input } = await openPalette();
    fireEvent.change(input, { target: { value: "new third" } });
    await new Promise((resolve) => setTimeout(resolve, 50));
    expect(options(palette).map((o) => o.textContent)).not.toContain("New third");
  });

  it("clears a refusal when another site is chosen in the create dialog", async () => {
    const h = siteHost({ refuseFirst: true });
    renderAt("/admin/", h);
    await frame();
    await openPalette();
    const dialog = await createFromPalette("new quote");
    fireEvent.change(within(dialog).getByRole("textbox", { name: "Text" }), { target: { value: "Try again" } });
    fireEvent.click(within(dialog).getByRole("button", { name: "Create" }));
    expect(await within(dialog).findByText("The request is invalid.")).toBeTruthy();
    fireEvent.click(within(dialog).getByRole("button", { name: /Site/ }));
    fireEvent.click(await screen.findByRole("option", { name: "Docs" }));
    expect(within(dialog).queryByText("The request is invalid.")).toBeNull();
    expect(within(dialog).getByRole("button", { name: /Site/ }).textContent).toContain("Docs");
    fireEvent.click(within(dialog).getByRole("button", { name: "Create" }));
    await waitFor(() => {
      const posts = h.calls.filter((c) => pathOf(c) === `${BASE}/entries` && c.method === "POST");
      expect(posts).toHaveLength(2);
      expect(posts[1]!.body).toEqual({ type: "quote", site: "docs", target: "shared", fields: { text: "Try again" } });
    });
  });

  const panel = () => screen.getByTestId("panel");
  const chosen = () => screen.getAllByRole("tab", { hidden: true }).find((t) => t.getAttribute("aria-selected") === "true")?.textContent;

  it("opens a closed panel and another tab, clears with Escape, then puts the panel, the tab and the focus back", async () => {
    renderAt("/admin/changesets", host());
    fireEvent.click(await screen.findByRole("tab", { name: "Today" }));
    fireEvent.click(screen.getByTestId("panel-close"));
    expect(panel().hidden).toBe(true);
    const main = screen.getByRole("main");
    main.focus();
    const { input } = await openPalette();
    expect(panel().hidden).toBe(false);
    expect(chosen()).toBe("Site");
    expect(document.activeElement).toBe(input);
    // The site's tree gives its place to the results.
    expect(document.querySelector<HTMLElement>(".site-tab")!.hidden).toBe(true);
    fireEvent.change(input, { target: { value: "about" } });
    // Pressed again: where the person came from is still the page.
    await openPalette();
    fireEvent.keyDown(input, { key: "Escape" });
    expect((input as HTMLInputElement).value).toBe("");
    expect(screen.getByTestId("palette")).toBeTruthy();
    fireEvent.keyDown(input, { key: "Escape" });
    expect(screen.queryByTestId("palette")).toBeNull();
    expect(panel().hidden).toBe(true);
    expect(chosen()).toBe("Today");
    expect(document.activeElement).toBe(main);
  });

  it("over the page: opens the panel, and closes it again with Escape and with a pick", async () => {
    sizeWindow(390);
    renderAt("/admin/changesets", host());
    await screen.findByRole("heading", { level: 1, name: "Requests" });
    const { input } = await openPalette();
    expect(document.activeElement).toBe(input);
    fireEvent.keyDown(input, { key: "Escape" });
    expect(panel().hidden).toBe(true);
    const again = await openPalette();
    fireEvent.change(again.input, { target: { value: "people" } });
    fireEvent.click(await within(again.palette).findByRole("option", { name: "Go to People" }));
    await screen.findByRole("heading", { level: 1, name: "People" });
    expect(panel().hidden).toBe(true);
  });

  it("isn't opened by moving through the panel with Tab, opens with ArrowDown, and closes when an empty box is left", async () => {
    renderAt("/admin/changesets", host());
    const input = await screen.findByTestId("palette-input");
    act(() => input.focus());
    expect(screen.queryByTestId("palette")).toBeNull();
    expect(input.getAttribute("aria-expanded")).toBe("false");
    fireEvent.keyDown(input, { key: "ArrowDown" });
    await screen.findByTestId("palette");
    act(() => screen.getByRole("main").focus());
    await waitFor(() => expect(screen.queryByTestId("palette")).toBeNull());
    // With words in it the results stay.
    fireEvent.change(input, { target: { value: "about" } });
    act(() => input.focus());
    act(() => screen.getByRole("main").focus());
    expect(screen.getByTestId("palette")).toBeTruthy();
  });

  it("leaves a dialog its focus", async () => {
    renderAt("/admin/", host());
    await frame();
    const { input } = await openPalette();
    fireEvent.change(input, { target: { value: "new author" } });
    fireEvent.click(await screen.findByRole("option", { name: "New author" }));
    const dialog = await screen.findByTestId("new-entry-dialog");
    await waitFor(() => expect(dialog.contains(document.activeElement)).toBe(true));
    fireEvent.keyDown(document.activeElement!, { key: "k", ctrlKey: true });
    expect(dialog.contains(document.activeElement)).toBe(true);
  });

  it("finds changesets by name and, for those who manage them, people", async () => {
    const h = host((call) => {
      if (pathOf(call) === `${BASE}/access`) return { status: 200, body: accessOf({ operations: [...operations, "changesets.list", "users.list"] }) };
      if (pathOf(call) === `${BASE}/changesets`) return { status: 200, body: { items: [{ id: CS, title: "About spring", kind: "named", state: "open", owner: { kind: "user", id: "ola@example.com", client: null }, version: 1, publishAt: null, createdAt: "2026-11-29T09:00:00Z", updatedAt: "2026-11-29T09:00:00Z", publishedAt: null }], next: null } };
      if (pathOf(call) === `${BASE}/users`) return { status: 200, body: { items: [{ id: "u1", name: "Nora Berg", email: "about@example.com", state: "active", roles: [], signIn: { passkeys: 0, password: false, providers: [] }, createdAt: "2026-11-29T09:00:00Z", lastSignInAt: null }], next: null } };
      return undefined;
    });
    renderAt("/admin/", h);
    await frame();
    const { palette, input } = await openPalette();
    fireEvent.change(input, { target: { value: "about" } });
    expect(within(await within(palette).findByRole("group", { name: "Requests" })).getByRole("option").textContent).toContain("About spring");
    expect(within(await within(palette).findByRole("group", { name: "People" })).getByRole("option").textContent).toContain("Nora Berg");
    fireEvent.change(input, { target: { value: "nothing like it" } });
    await waitFor(() => expect(within(palette).queryByRole("group", { name: "Requests" })).toBeNull());
  });

  it("says when nothing is found, and offers a new page with those words as its title", async () => {
    const h = host((call) => (pathOf(call) === `${BASE}/entries/search` ? { status: 200, body: { items: [], next: null } } : undefined));
    renderAt("/admin/", h);
    await frame();
    const { palette, input } = await openPalette();
    fireEvent.change(input, { target: { value: "Poetry evening" } });
    const option = await within(palette).findByRole("option", { name: "New page “Poetry evening”" });
    expect(screen.getByTestId("palette-status").textContent).toBe("No page or entry matches “Poetry evening”.");
    expect(await axeViolations()).toEqual([]);
    fireEvent.click(option);
    const dialog = await screen.findByTestId("new-entry-dialog");
    expect(within(dialog).getByRole<HTMLInputElement>("textbox", { name: "Title" }).value).toBe("Poetry evening");
    // Given up: the words are still there.
    fireEvent.click(within(dialog).getByRole("button", { name: /Cancel|Back/ }));
    await waitFor(() => expect(screen.queryByTestId("new-entry-dialog")).toBeNull());
    expect((input as HTMLInputElement).value).toBe("Poetry evening");
  });

  const hold = () => {
    let release = () => {};
    const held = new Promise<void>((r) => (release = r));
    return { held, release: () => act(async () => (release(), await new Promise((r) => setTimeout(r, 30)))) };
  };

  it("forgets an address's answer once other words are typed", async () => {
    const slow = hold();
    const h = host(async (call) => {
      if (decodeURIComponent(pathOf(call)) !== `${BASE}/entries/main:/slow`) return undefined;
      await slow.held;
      return { status: 200, body: entry(ABOUT, "About us") };
    });
    const { router } = renderAt("/admin/changesets", h);
    await screen.findByRole("heading", { level: 1, name: "Requests" });
    const { palette, input } = await openPalette();
    fireEvent.change(input, { target: { value: "/slow" } });
    fireEvent.keyDown(input, { key: "Enter" });
    await waitFor(() => expect(h.calls.some((c) => decodeURIComponent(pathOf(c)).endsWith("/slow"))).toBe(true));
    fireEvent.change(input, { target: { value: "garden" } });
    await slow.release();
    expect((input as HTMLInputElement).value).toBe("garden");
    expect(palette.isConnected).toBe(true);
    expect(router.state.location.pathname).toContain("/changesets");
  });

  it("goes back only to where the person was before this visit to the box", async () => {
    renderAt("/admin/changesets", host());
    fireEvent.click(await screen.findByRole("tab", { name: "Today" }));
    const { input } = await openPalette();
    expect(chosen()).toBe("Site");
    act(() => screen.getByRole("tab", { name: "Site" }).focus());
    await waitFor(() => expect(screen.queryByTestId("palette")).toBeNull());
    act(() => input.focus());
    fireEvent.click(input);
    await screen.findByTestId("palette");
    fireEvent.keyDown(input, { key: "Escape" });
    expect(screen.queryByTestId("palette")).toBeNull();
    expect(chosen()).toBe("Site");
  });

  it("offers New page itself on a host with one site, with every page type", async () => {
    const fake = fakeHost(libraryHost());
    renderAt("/admin/changesets", fake);
    await screen.findByRole("heading", { level: 1, name: "Requests" });
    const { palette, input } = await openPalette();
    fireEvent.change(input, { target: { value: "Zebra" } });
    const found = await within(palette).findAllByRole("option", { name: /Zebra/ });
    expect(found.map((o) => o.querySelector(".palette-option-label")?.textContent)).toEqual(["New page “Zebra”"]);
    fireEvent.click(found[0]!);
    const dialog = await screen.findByTestId("new-entry-dialog");
    expect(within(dialog).getAllByRole("radio")).toHaveLength(4);
  });

  it("lets a press in the New page dialog reach its fields", async () => {
    renderAt("/admin/changesets", fakeHost(libraryHost()));
    await screen.findByRole("heading", { level: 1, name: "Requests" });
    const { palette, input } = await openPalette();
    fireEvent.change(input, { target: { value: "Zebra" } });
    fireEvent.click(await within(palette).findByRole("option", { name: "New page “Zebra”" }));
    const dialog = await screen.findByTestId("new-entry-dialog");
    // A cancelled press doesn't move the focus.
    fireEvent.click(within(dialog).getByRole("radio", { name: /^Event/ }));
    fireEvent.click(within(dialog).getByRole("button", { name: "Next" }));
    const fields = await within(dialog).findAllByRole("textbox");
    expect(fields.length).toBeGreaterThan(1);
    for (const field of fields) expect(fireEvent.mouseDown(field)).toBe(true);
    expect(fireEvent.mouseDown(within(palette).getAllByRole("option", { hidden: true })[0]!)).toBe(false);
  });

  it("keeps the active option when a slower answer puts others above it", async () => {
    const slow = hold();
    const base = libraryHost();
    const fake = fakeHost(async (call) => {
      if (pathOf(call) === `${BASE}/entries/search`) {
        await slow.held;
        return { status: 200, body: { items: [{ entry: summary(ABOUT, "Zebra page", "page", "published", null), matchedLocale: "en", score: 1 }], next: null } };
      }
      if (pathOf(call) !== `${BASE}/changesets` || url(call).searchParams.get("limit") !== "200") return base(call);
      return { status: 200, body: { items: [{ id: CS, title: "Zebra week", kind: "named", state: "open", owner: { kind: "user", id: "ola@example.com", client: null }, version: 1, publishAt: null, createdAt: "2026-11-29T09:00:00Z", updatedAt: "2026-11-29T09:00:00Z", publishedAt: null, sites: ["main"] }], next: null } };
    });
    renderAt("/admin/changesets", fake);
    await screen.findByRole("heading", { level: 1, name: "Requests" });
    const { palette, input } = await openPalette();
    fireEvent.change(input, { target: { value: "Zebra" } });
    await within(palette).findByRole("option", { name: /Zebra week/ });
    fireEvent.keyDown(input, { key: "ArrowDown" });
    await slow.release();
    await within(palette).findByRole("option", { name: /Zebra page/ });
    expect(options(palette)[0]!.textContent).toContain("Zebra page");
    const active = document.getElementById(input.getAttribute("aria-activedescendant")!);
    expect(active?.textContent).toContain("Zebra week");
    expect(active?.getAttribute("aria-selected")).toBe("true");
  });

  it("offers what has some of the words when nothing has all, and a new page after everything found", async () => {
    const hit = (id: string, title: string) => ({ entry: summary(id, title, "page", "published", null), matchedLocale: "en", score: 1 });
    const h = host((call) => (pathOf(call) === `${BASE}/entries/search` ? { status: 200, body: { items: url(call).searchParams.get("q") === "opening or hours" ? [hit(ABOUT, "About us")] : [], next: null } } : undefined));
    renderAt("/admin/changesets", h);
    await screen.findByRole("heading", { level: 1, name: "Requests" });
    const { palette, input } = await openPalette();
    fireEvent.change(input, { target: { value: "opening hours" } });
    const close = await within(palette).findByRole("option", { name: /About us/ });
    const offer = await within(palette).findByRole("option", { name: "New page “opening hours”" });
    expect(options(palette)[0]).toBe(close);
    expect(options(palette).at(-1)).toBe(offer);
    expect(within(palette).getByText("With some of the words")).toBeTruthy();
    expect(screen.getByTestId("palette-status").textContent).not.toContain("No page or entry");
    expect(await axeViolations()).toEqual([]);
  });

  it("asks for any of the words only for plain words", () => {
    expect(anyOfTheWords("opening hours")).toBe("opening or hours");
    expect(anyOfTheWords("åpningstider i påsken")).toBe("åpningstider or påsken");
    expect(anyOfTheWords("hours")).toBeNull();
    expect(anyOfTheWords('"opening hours" library')).toBeNull();
    expect(anyOfTheWords("hours -summer")).toBeNull();
    expect(anyOfTheWords("tea or coffee")).toBeNull();
  });

  it("opens the first hit of the words typed, never of the older ones, however soon Enter comes", async () => {
    const hit = (id: string, title: string) => ({ status: 200, body: { items: [{ entry: summary(id, title, "page", "published", null), matchedLocale: "en", score: 1 }], next: null } });
    const h = host((call) => {
      if (pathOf(call) !== `${BASE}/entries/search`) return undefined;
      return url(call).searchParams.get("q") === "about" ? hit(ABOUT, "About us") : url(call).searchParams.get("q") === "about team" ? hit(STORY, "The team") : { status: 200, body: { items: [], next: null } };
    });
    const { router } = renderAt("/admin/changesets", h);
    await screen.findByRole("heading", { level: 1, name: "Requests" });
    const { palette, input } = await openPalette();
    fireEvent.change(input, { target: { value: "about" } });
    await within(palette).findByRole("option", { name: /About us/ });
    fireEvent.change(input, { target: { value: "about zebra" } });
    fireEvent.keyDown(input, { key: "Enter" });
    // Nothing has these words: the Enter that came before it was known does nothing.
    await within(palette).findByRole("option", { name: "New page “about zebra”" });
    expect(screen.queryByTestId("new-entry-dialog")).toBeNull();
    expect(router.state.location.pathname).toContain("/changesets");
    fireEvent.change(input, { target: { value: "about team" } });
    fireEvent.keyDown(input, { key: "Enter" });
    await waitFor(() => expect(router.state.location.pathname).toContain(STORY));
    expect(h.calls.some((c) => pathOf(c) === `${BASE}/entries/${ABOUT}`)).toBe(false);
  });

  it("opens a recent entry of the shared draft there, from a request", async () => {
    sessionStorage.setItem("aronia:working-in", CS);
    localStorage.setItem("aronia:recent:ola@example.com", JSON.stringify([{ id: ABOUT, title: "About us", type: "page", locale: "en", changeset: null }]));
    const h = host((call) => (pathOf(call) === `${BASE}/changesets/${CS}` ? { status: 200, body: { id: CS, title: "Spring", state: "open", kind: "named" } } : undefined));
    const { router } = renderAt("/admin/changesets", h);
    await screen.findByRole("heading", { level: 1, name: "Requests" });
    const { palette } = await openPalette();
    const recent = await within(palette).findByRole("option", { name: /About us/ });
    expect(recent.textContent).toContain("in the draft");
    fireEvent.click(recent);
    await waitFor(() => expect(h.calls.some((c) => pathOf(c) === `${BASE}/entries/${ABOUT}`)).toBe(true));
    expect(h.calls.some((c) => pathOf(c) === `${BASE}/entries/${ABOUT}` && url(c).searchParams.has("changeset"))).toBe(false);
    expect(router.state.location.search).not.toHaveProperty("changeset");
    expect(sessionStorage.getItem("aronia:working-in")).toBeNull();
  });

  it("speaks Norwegian", async () => {
    renderAt("/admin/", host(), { browserLanguages: ["nb-NO"] });
    await frame("Nettsted");
    const { palette, input } = await openPalette();
    expect(input.getAttribute("aria-label")).toBe("Finn hva som helst: søk, lim inn en adresse eller velg en handling");
    await waitFor(() => expect(within(palette).getByRole("group", { name: "Gå til" })).toBeTruthy());
    expect(await axeViolations()).toEqual([]);
  });
});
