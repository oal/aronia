// Several sites in one install (docs/spec/13-admin.md#the-admin-follows-the-chosen-site): the
// switcher names sites by their labels and offers All sites (the default for someone who reads several); Home, the
// Changesets list and the palette's search follow the choice; lists and the review name the sites a changeset touches;
// preview goes by each site's own address and says when a site has none; a shared entry the person's grants don't cover
// opens read-only from sys.rights; one preview channel serves frames on different origins.
import { RouterProvider } from "@tanstack/react-router";
import { cleanup, fireEvent, render, screen, waitFor, within } from "@testing-library/react";
import { afterEach, beforeEach, describe, expect, it } from "vitest";
import { PreviewChannel } from "../src/editor/preview/link.js";
import { previewTemplateOf, siteLabel } from "../src/model/site.js";
import { SitesOverview } from "../src/pages/content/SitesOverview.js";
import { memoryRouter } from "../src/router.js";
import { accessOf, FakeAdmin, testQueryClient, type Handler } from "../testing/fakeHost.js";
import { changesetHost, changesets, editorHost, ids, libraryHost, sharedAuthorHost, sharedAuthorId } from "../testing/fixtures.js";
import { StoryRouter } from "../testing/StoryRouter.js";
import { axeViolations, fakeHost, renderAt, servicesFor, sizeWindow, type Call } from "./harness.js";

// The panel stands open beside the page.
beforeEach(() => sizeWindow());
afterEach(() => {
  cleanup();
  sessionStorage.clear();
  localStorage.clear();
});

const PREVIEW = "https://library.example.com/__aronia/preview?path=/#token={token}";
const url = (call: Call) => new URL(call.path, "https://cms.example.com");
const listCalls = (calls: readonly Call[]) => calls.filter((c) => url(c).pathname === "/api/authoring/v1/changesets" && c.method === "GET");

describe("naming sites and their preview addresses", () => {
  it("names a site by its label in the UI language, then its label, its origin's host and its id", () => {
    const site = { id: "events", origin: "https://events.example.org", label: "Events", labels: { nb: "Arrangementer" } };
    expect(siteLabel(site, "nb")).toBe("Arrangementer");
    expect(siteLabel(site, "en")).toBe("Events");
    expect(siteLabel({ id: "events", origin: "https://events.example.org" }, "en")).toBe("events.example.org");
    expect(siteLabel({ id: "events", origin: null })).toBe("events");
  });

  it("reads a locale's own preview with a host per locale, and none for a locale left out", () => {
    const site = { urlStrategy: "hostPerLocale", preview: "https://a.example.com/p#token={token}", previews: { en: "https://a.example.com/p#token={token}" } };
    expect(previewTemplateOf(site, "en")).toBe("https://a.example.com/p#token={token}");
    expect(previewTemplateOf(site, "nb")).toBeNull();
    expect(previewTemplateOf({ urlStrategy: "localePrefix", preview: "/__aronia/preview?path=/#token={token}", previews: {} }, "nb", "https://cms.example.com")).toBe(
      "https://cms.example.com/__aronia/preview?path=/#token={token}",
    );
    expect(previewTemplateOf({ preview: null, previews: {} }, null)).toBeNull();
  });
});

describe("the site switcher and what follows it", () => {
  it("starts on All sites for someone who reads both, and the Changesets list names the sites each one touches", async () => {
    const fake = fakeHost(libraryHost({ twoSites: true }));
    renderAt("/admin/changesets", fake);
    const switcher = await screen.findAllByTestId("site-switcher");
    expect((switcher[0])?.textContent).toContain("All sites");
    await screen.findByText("April programme");
    expect(listCalls(fake.calls).every((c) => url(c).searchParams.get("site") === null)).toBe(true);
    const row = screen.getByText("April programme").closest("tr")!;
    expect((within(row).getByTestId("changeset-sites"))?.textContent).toContain("Touches Events and Library");
    expect(await axeViolations()).toEqual([]);
  });

  it("lists what touches the chosen site, and says so", async () => {
    const fake = fakeHost(libraryHost({ twoSites: true }));
    renderAt("/admin/changesets", fake);
    await screen.findByText("April programme");
    fireEvent.click(within((await screen.findAllByTestId("site-switcher"))[0]!).getByRole("button"));
    fireEvent.click(await screen.findByRole("option", { name: "Events" }));
    await waitFor(() => expect(screen.queryByText("Autumn newsletter")).toBeNull());
    expect(await screen.findByText("Summer reading")).toBeTruthy();
    expect(listCalls(fake.calls).at(-1) && url(listCalls(fake.calls).at(-1)!).searchParams.get("site")).toBe("events");
    expect(screen.getByText(/Changesets affecting Events/)).toBeTruthy();
    expect(sessionStorage.getItem("aronia:site")).toBe("events");
  });

  it("starts on the one site a person reads, with labels in Norwegian", async () => {
    const fake = fakeHost(libraryHost({ twoSites: true, oneSiteAccess: true }));
    renderAt("/admin/changesets", fake, { browserLanguages: ["nb-NO"] });
    await screen.findByText("Endringssett som berører Biblioteket, sortert etter sist oppdatert. Bytt til Alle nettsteder for å se alle.");
    expect(((await screen.findAllByTestId("site-switcher"))[0])?.textContent).toContain("Biblioteket");
    await waitFor(() => expect(listCalls(fake.calls).some((c) => url(c).searchParams.get("site") === "main")).toBe(true));
  });

  it("keeps All sites chosen in the tab", async () => {
    sessionStorage.setItem("aronia:site", "*");
    const fake = fakeHost(libraryHost({ twoSites: true }));
    renderAt("/admin/changesets", fake);
    expect(((await screen.findAllByTestId("site-switcher"))[0])?.textContent).toContain("All sites");
  });

  it("offers All sites only to someone who reads more than one site, even with it kept in the tab", async () => {
    sessionStorage.setItem("aronia:site", "*");
    const fake = fakeHost(libraryHost({ twoSites: true, oneSiteAccess: true }));
    renderAt("/admin/changesets", fake);
    await screen.findByText(/Changesets affecting Library/);
    const switcher = (await screen.findAllByTestId("site-switcher"))[0]!;
    expect(switcher.textContent).toContain("Library");
    fireEvent.click(within(switcher).getByRole("button"));
    expect(await screen.findByRole("option", { name: "Events" })).toBeTruthy();
    expect(screen.queryByRole("option", { name: "All sites" })).toBeNull();
    expect(listCalls(fake.calls).every((c) => url(c).searchParams.get("site") === "main")).toBe(true);
  });

  it("follows the one site the host lists for someone whose grants reach no other", async () => {
    const base = libraryHost({ twoSites: true, oneSiteAccess: true });
    const fake = fakeHost((call) => {
      const answer = base(call);
      if (url(call).pathname !== "/api/authoring/v1/sites") return answer;
      const body = (answer as { body: { items: { id: string }[] } }).body;
      return { status: 200, body: { items: body.items.filter((s) => s.id === "main"), limited: true } };
    });
    renderAt("/admin/changesets", fake);
    await waitFor(() => expect(listCalls(fake.calls).some((c) => url(c).searchParams.get("site") === "main")).toBe(true));
    expect(document.body.textContent).not.toContain("Events");
  });

  it("offers All sites to someone who reads both", async () => {
    sessionStorage.setItem("aronia:site", "events");
    renderAt("/admin/changesets", fakeHost(libraryHost({ twoSites: true })));
    fireEvent.click(within((await screen.findAllByTestId("site-switcher"))[0]!).getByRole("button"));
    expect(await screen.findByRole("option", { name: "All sites" })).toBeTruthy();
  });

  it("searches the chosen site's entries and the shared ones from the palette, marking the shared", async () => {
    sessionStorage.setItem("aronia:site", "events");
    const fake = fakeHost(libraryHost({ twoSites: true }));
    renderAt("/admin/", fake);
    fireEvent.click(await screen.findByTestId("search-button"));
    fireEvent.change(await screen.findByTestId("palette-input"), { target: { value: "garden" } });
    await screen.findByText("Garden party in June");
    const search = fake.calls.find((c) => url(c).pathname.endsWith("/entries/search"))!;
    expect(url(search).searchParams.get("site")).toBe("events");
    expect(screen.queryByText("Garden talk in April")).toBeNull();
    const shared = screen.getByText("Garden club").closest("li")!;
    expect((within(shared).getByTestId("palette-site"))?.textContent).toContain("Shared");
  });

  it("names each result's site under All sites", async () => {
    const fake = fakeHost(libraryHost({ twoSites: true }));
    renderAt("/admin/", fake);
    fireEvent.click(await screen.findByTestId("search-button"));
    fireEvent.change(await screen.findByTestId("palette-input"), { target: { value: "garden" } });
    const party = (await within(await screen.findByTestId("palette")).findByText("Garden party in June")).closest("li")!;
    expect((within(party).getByTestId("palette-site"))?.textContent).toContain("Events");
    expect(within(within(screen.getByTestId("palette")).getByText("Garden talk in April").closest("li")!).getByTestId("palette-site").textContent).toContain("Library");
    const search = fake.calls.find((c) => url(c).pathname.endsWith("/entries/search"))!;
    expect(url(search).searchParams.get("site")).toBeNull();
  });

  it("follows the chosen site on Home, keeping shared entries in Recently edited", async () => {
    sessionStorage.setItem("aronia:site", "main");
    const fake = fakeHost(libraryHost({ twoSites: true }));
    renderAt("/admin/", fake);
    await screen.findByText("Pending reviews, active changesets, and recent edits in Library.");
    const author = (await screen.findByText("Ingrid Berg")).closest("li")!;
    expect((author)?.textContent).toContain("Shared");
    expect(listCalls(fake.calls).length).toBeGreaterThan(0);
    expect(listCalls(fake.calls).every((c) => url(c).searchParams.get("site") === "main")).toBe(true);
  });
});

describe("preview per site", () => {
  it("says a site has no preview address in the editor of its page, and offers no preview", async () => {
    const fake = fakeHost(editorHost({ site: "events" }));
    renderAt(`/admin/entries/${ids.gardenTalk}?locale=en`, fake, { previewUrl: PREVIEW });
    const notice = await screen.findByTestId("editor-no-preview");
    expect((notice)?.textContent).toContain("No preview for Events");
    expect((notice)?.textContent).toContain("Aronia:Sites:events:PreviewUrl");
    expect(fake.calls.some((c) => url(c).pathname.endsWith("/preview-tokens"))).toBe(false);
  });

  it("previews a changeset on the site it touches that has a preview address, and says when none has", async () => {
    const fake = fakeHost(changesetHost(changesets.summer, { twoSites: true }));
    renderAt(`/admin/changesets/${changesets.summer}`, fake, { previewUrl: PREVIEW });
    expect((await screen.findByTestId("changeset-no-preview"))?.textContent).toContain("none of the sites this changeset touches (Events) has a preview address");
    expect(screen.queryByTestId("changeset-preview")).toBeNull();
    cleanup();
    renderAt(`/admin/changesets/${changesets.april}`, fakeHost(changesetHost(changesets.april, { twoSites: true })), { previewUrl: PREVIEW });
    fireEvent.click(await screen.findByTestId("review-more"));
    expect(await screen.findByTestId("changeset-preview")).toBeTruthy();
    expect((screen.getAllByTestId("changeset-sites")[0])?.textContent).toContain("Touches Events and Library");
  });

  it("says at a page's address that its site has no preview address", async () => {
    renderAt("/admin/preview?site=events&layer=shared&path=/garden-party&locale=en", fakeHost(editorHost({ site: "events" })), { previewUrl: PREVIEW });
    expect((await screen.findByTestId("address-no-preview"))?.textContent).toContain("Events doesn't have a preview URL or origin configured in this environment");
  });

  it("shows each site's preview address, or why there is none, in Settings → Sites", async () => {
    renderAt("/admin/settings/sites", fakeHost(libraryHost({ twoSites: true })), { previewUrl: PREVIEW });
    const events = (await screen.findByRole("heading", { name: "Events" })).closest("section")!;
    expect((events)?.textContent).toContain("None: neither a preview URL nor an origin here");
    expect((events)?.textContent).toContain("Aronia:Sites:events:PreviewUrl");
    const library = screen.getByRole("heading", { name: "Library" }).closest("section")!;
    expect((library)?.textContent).toContain(PREVIEW);
  });

  it("talks to each frame at its own site's origin through one channel", () => {
    const sent: { message: unknown; origin: string }[] = [];
    const frameOf = () => ({ contentWindow: { postMessage: (message: unknown, origin: string) => sent.push({ message, origin }) } }) as unknown as HTMLIFrameElement;
    const channel = new PreviewChannel(null, (run) => run());
    const first = frameOf();
    channel.attach(first, "https://library.example.com");
    channel.highlight({ entry: "e1" });
    const second = frameOf();
    channel.attach(second, "https://events.example.org");
    channel.highlight({ entry: "e2" });
    expect(sent.map((s) => s.origin)).toEqual(["https://library.example.com", "https://events.example.org"]);
    const from = (origin: string) => ({ source: second.contentWindow, origin }) as unknown as MessageEvent;
    expect(channel.owns(from("https://events.example.org"))).toBe(true);
    expect(channel.owns(from("https://library.example.com"))).toBe(false);
  });
});

describe("a shared entry under a site limit", () => {
  it("opens read-only as shared across sites when sys.rights gives nothing", async () => {
    renderAt(`/admin/entries/${sharedAuthorId}`, fakeHost(sharedAuthorHost()));
    const notice = await screen.findByTestId("editor-shared-read-only");
    expect((notice)?.textContent).toContain("Shared across sites");
    expect(screen.queryByTestId("editor-outside-limits")).toBeNull();
    expect((await screen.findByRole("textbox", { name: /Name/ })).hasAttribute("readonly")).toBe(true);
  });
});

describe("Content under All sites", () => {
  const treeCalls = (calls: readonly Call[], site: string) => calls.filter((c) => url(c).pathname === `/api/authoring/v1/sites/${site}/tree`);

  it("shows a card per site instead of a page tree: name, host, languages, root page and what waits for review", async () => {
    const fake = fakeHost(libraryHost({ twoSites: true }));
    renderAt("/admin/content", fake);
    expect(await screen.findByRole("heading", { level: 1, name: "Choose a site" })).toBeTruthy();
    const library = await screen.findByTestId("site-card-main");
    const events = screen.getByTestId("site-card-events");
    expect(within(library).getByRole("heading", { level: 2 }).textContent).toBe("Library");
    expect(library.textContent).toContain("library.example.com");
    expect(library.textContent).toContain("Languages: English and Norwegian Bokmål");
    expect(await within(library).findByText("Home")).toBeTruthy();
    expect(within(library).getByText("Root page")).toBeTruthy();
    expect((await within(library).findByText("1 changeset waiting for review"))).toBeTruthy();
    expect(within(events).getByRole("heading", { level: 2 }).textContent).toBe("Events");
    expect(await within(events).findByText("What's on")).toBeTruthy();
    expect(await within(events).findByText("Nothing waiting for review")).toBeTruthy();
    // Cards in sites.list's order, the root read cheaply, the reviews by site and state.
    expect(screen.getAllByTestId(/^site-card-(main|events)$/).map((c) => c.dataset["testid"])).toEqual(["site-card-main", "site-card-events"]);
    const root = treeCalls(fake.calls, "main")[0]!;
    expect(url(root).searchParams.get("limit")).toBe("1");
    expect(url(root).searchParams.get("depth")).toBe("0");
    const reviews = listCalls(fake.calls).filter((c) => url(c).searchParams.get("state") === "in_review").map((c) => url(c).searchParams.get("site"));
    expect(reviews).toEqual(expect.arrayContaining(["main", "events"]));
    expect(screen.queryByTestId("content-tree")).toBeNull();
    expect(screen.getByText(/Open sets the site switcher to that site, for the whole admin/)).toBeTruthy();
    expect(await axeViolations()).toEqual([]);
  });

  it("says when a site has no root page yet, in Norwegian too", async () => {
    renderAt("/admin/content", fakeHost(libraryHost({ twoSites: true, eventsWithoutRoot: true })), { browserLanguages: ["nb-NO"] });
    expect(await screen.findByRole("heading", { level: 1, name: "Velg et nettsted" })).toBeTruthy();
    const events = await screen.findByTestId("site-card-events");
    expect(within(events).getByRole("heading", { level: 2 }).textContent).toBe("Arrangementer");
    expect(await within(events).findByText("Ingen rotside ennå")).toBeTruthy();
    expect(within(events).getByRole("button", { name: "Åpne Arrangementer" })).toBeTruthy();
  });

  it("opens a site for the whole admin: the switcher follows, the site's page tree shows and its heading takes focus", async () => {
    const fake = fakeHost(libraryHost({ twoSites: true }));
    renderAt("/admin/content", fake);
    fireEvent.click(await screen.findByRole("button", { name: "Open Events" }));
    const heading = await screen.findByRole("heading", { level: 1, name: "Page tree" });
    expect(document.activeElement).toBe(heading);
    expect(sessionStorage.getItem("aronia:site")).toBe("events");
    expect((await screen.findAllByTestId("site-switcher"))[0]?.textContent).toContain("Events");
    await waitFor(() => expect(treeCalls(fake.calls, "events").some((c) => url(c).searchParams.get("limit") !== "1")).toBe(true));
    expect(screen.queryByTestId("sites-overview")).toBeNull();
  });

  it("keeps only what belongs to no site in the panel, and says where the rest went", async () => {
    renderAt("/admin/content", fakeHost(libraryHost({ twoSites: true })));
    const index = await screen.findByRole("navigation", { name: "For all sites" });
    await within(index).findByRole("link", { name: "Author" });
    const links = within(index).getAllByRole("link").map((l) => l.textContent);
    expect(links).toEqual(["Sites", "Article", "Author", "Tag", "Media"]);
    expect(within(index).queryByRole("link", { name: "Page tree" })).toBeNull();
    expect(within(index).queryByText("Landing page")).toBeNull();
    expect(within(index).queryByText("Site settings")).toBeNull();
    expect(within(index).queryByText("Menu")).toBeNull();
    expect(within(index).getByTestId("panel-sites-hint").textContent).toBe("Pages, menus and site settings show once you open a site.");
    expect(within(index).getByRole("link", { name: "Sites" }).getAttribute("aria-current")).toBe("page");
  });

  it("lists the types the core says may be shared (access.mine's unsited), and sends a link to another to the overview", async () => {
    const library = libraryHost({ twoSites: true });
    const onlyAuthors: Handler = (call) =>
      url(call).pathname === "/api/authoring/v1/access"
        ? { status: 200, body: accessOf({ sites: [{ site: "main", types: [] }, { site: "events", types: [] }], unsited: [{ type: "author", permissions: ["content.read"], publishDirectly: true, publishApproval: null, readOnlyFields: [] }] }) }
        : library(call);
    sessionStorage.setItem("aronia:site", "*");
    const router = memoryRouter("/admin/content/types/tag");
    render(
      <FakeAdmin services={servicesFor(fakeHost(onlyAuthors))} queries={testQueryClient()}>
        <RouterProvider router={router} />
      </FakeAdmin>,
    );
    const index = await screen.findByRole("navigation", { name: "For all sites" });
    await within(index).findByRole("link", { name: "Author" });
    expect(within(index).getAllByRole("link").map((l) => l.textContent)).toEqual(["Sites", "Author"]);
    expect(await screen.findByRole("heading", { level: 1, name: "Choose a site" })).toBeTruthy();
    await waitFor(() => expect(router.state.location.pathname).toBe("/content"));
  });

  it("sends a link to a site's own type to the sites to choose from, and lists a shared type with every site's entries", async () => {
    sessionStorage.setItem("aronia:site", "*");
    const fake = fakeHost(libraryHost({ twoSites: true }));
    const router = memoryRouter("/admin/content/types/landingPage");
    render(
      <FakeAdmin services={servicesFor(fake)} queries={testQueryClient()}>
        <RouterProvider router={router} />
      </FakeAdmin>,
    );
    expect(await screen.findByRole("heading", { level: 1, name: "Choose a site" })).toBeTruthy();
    await waitFor(() => expect(router.state.location.pathname).toBe("/content"));
    await router.navigate({ to: "/content/types/$type", params: { type: "author" }, search: {} });
    expect(await screen.findByRole("heading", { level: 1, name: "Author" })).toBeTruthy();
    const find = fake.calls.filter((c) => url(c).pathname === "/api/authoring/v1/entries" && url(c).searchParams.getAll("type").includes("author"));
    expect(find.length).toBeGreaterThan(0);
    expect(find.every((c) => url(c).searchParams.get("site") === null)).toBe(true);
  });

  it("opens an entry's editor under All sites: the entry knows its site", async () => {
    sessionStorage.setItem("aronia:site", "*");
    renderAt(`/admin/entries/${ids.gardenTalk}?locale=en`, fakeHost(editorHost({ site: "events" })), { previewUrl: PREVIEW });
    expect(await screen.findByTestId("editor-no-preview")).toBeTruthy();
    expect(screen.queryByTestId("sites-overview")).toBeNull();
    expect(((await screen.findAllByTestId("site-switcher"))[0])?.textContent).toContain("All sites");
  });

  it("changes nothing with a site chosen: the tree, the site's types, settings and menus", async () => {
    sessionStorage.setItem("aronia:site", "main");
    renderAt("/admin/content", fakeHost(libraryHost({ twoSites: true })));
    expect(await screen.findByRole("heading", { level: 1, name: "Page tree" })).toBeTruthy();
    expect(screen.getByRole("link", { name: "Organise" }).getAttribute("aria-current")).toBe("page");
    expect(await screen.findByRole("link", { name: "Landing page" })).toBeTruthy();
    const index = screen.getByRole("navigation", { name: "Also on the site" });
    expect(within(index).getByText("Site settings")).toBeTruthy();
    expect(within(index).getByRole("button", { name: "Menu" })).toBeTruthy();
    expect(screen.queryByTestId("sites-overview")).toBeNull();
    expect(screen.queryByTestId("panel-sites-hint")).toBeNull();
  });

  it("changes nothing for someone with one site: no overview", async () => {
    renderAt("/admin/content", fakeHost(libraryHost()));
    expect(await screen.findByRole("heading", { level: 1, name: "Page tree" })).toBeTruthy();
    expect(screen.queryByTestId("sites-overview")).toBeNull();
  });

  /** The library's host with `count` changesets in review touching the library, paged as the core pages them. */
  const inReview = (count: number): Handler => {
    const library = libraryHost({ twoSites: true, nothingInReview: true });
    return (call) => {
      const u = url(call);
      if (u.pathname !== "/api/authoring/v1/changesets" || u.searchParams.get("state") !== "in_review" || u.searchParams.get("site") !== "main") return library(call);
      const limit = Number(u.searchParams.get("limit") ?? "50");
      const items = Array.from({ length: Math.min(count, limit) }, (_, i) => ({ ...(changesetRecord(i) as object) }));
      // changesets.list gives a cursor whenever a page is full.
      return { status: 200, body: { items, next: items.length === limit ? "cursor" : null } };
    };
  };
  const changesetRecord = (i: number) => ({ id: `0195f3b0-0000-7000-8000-${String(i).padStart(12, "0")}`, title: `Changeset ${i}`, state: "in_review", sites: ["main"] });

  it("counts exactly 20 changesets in review as 20", async () => {
    renderAt("/admin/content", fakeHost(inReview(20)));
    const library = await screen.findByTestId("site-card-main");
    expect(await within(library).findByText("20 changesets waiting for review")).toBeTruthy();
  });

  it("counts 21 changesets in review as 20+", async () => {
    const fake = fakeHost(inReview(21));
    renderAt("/admin/content", fake);
    const library = await screen.findByTestId("site-card-main");
    expect(await within(library).findByText("20+ changesets waiting for review")).toBeTruthy();
    const asked = listCalls(fake.calls).find((c) => url(c).searchParams.get("state") === "in_review" && url(c).searchParams.get("site") === "main")!;
    expect(url(asked).searchParams.get("limit")).toBe("21");
  });

  /** The library's host (two sites, Ola reads both) holding access.mine back until `release` is called. */
  const heldAccess = () => {
    let release = () => {};
    const held = new Promise<void>((resolve) => (release = resolve));
    const library = libraryHost({ twoSites: true });
    const handler: Handler = async (call) => {
      if (url(call).pathname === "/api/authoring/v1/access") await held;
      return library(call);
    };
    return { handler, release: () => release() };
  };
  const siteReads = (calls: readonly Call[]) => calls.filter((c) => /\/sites\/[^/]+\/tree$/.test(url(c).pathname) || url(c).pathname === "/api/authoring/v1/entries");

  it("in a fresh tab, waits for access.mine before showing a site's tree: nothing is read before the overview", async () => {
    const { handler, release } = heldAccess();
    const fake = fakeHost(handler);
    renderAt("/admin/content", fake);
    await waitFor(() => expect(fake.calls.some((c) => url(c).pathname === "/api/authoring/v1/sites")).toBe(true));
    await new Promise((resolve) => setTimeout(resolve, 30));
    expect(screen.queryByRole("heading", { level: 1, name: "Page tree" })).toBeNull();
    expect(siteReads(fake.calls)).toEqual([]);
    release();
    expect(await screen.findByRole("heading", { level: 1, name: "Choose a site" })).toBeTruthy();
    // Only the cards' root reads: no site's tree, no list.
    await waitFor(() => expect(treeCalls(fake.calls, "events").length).toBeGreaterThan(0));
    expect(siteReads(fake.calls).every((c) => url(c).searchParams.get("limit") === "1" && url(c).searchParams.get("depth") === "0")).toBe(true);
  });

  it("in a fresh tab, waits for access.mine before listing a site's own type from a deep link", async () => {
    const { handler, release } = heldAccess();
    const fake = fakeHost(handler);
    const router = memoryRouter("/admin/content/types/landingPage");
    render(
      <FakeAdmin services={servicesFor(fake)} queries={testQueryClient()}>
        <RouterProvider router={router} />
      </FakeAdmin>,
    );
    await waitFor(() => expect(fake.calls.some((c) => url(c).pathname === "/api/authoring/v1/sites")).toBe(true));
    await new Promise((resolve) => setTimeout(resolve, 30));
    expect(siteReads(fake.calls)).toEqual([]);
    release();
    expect(await screen.findByRole("heading", { level: 1, name: "Choose a site" })).toBeTruthy();
    await waitFor(() => expect(router.state.location.pathname).toBe("/content"));
    expect(fake.calls.some((c) => url(c).pathname === "/api/authoring/v1/entries")).toBe(false);
  });

  it("shows cards only for the sites a person's grants reach", async () => {
    // Three sites served; Ola reads the library and the events site, not the journal.
    renderAt("/admin/content", fakeHost(libraryHost({ twoSites: true, hostPerLocale: true })));
    expect(await screen.findByRole("heading", { level: 1, name: "Choose a site" })).toBeTruthy();
    expect(screen.getAllByTestId(/^site-card-(main|events|journal)$/).map((c) => c.dataset["testid"])).toEqual(["site-card-main", "site-card-events"]);
    expect(screen.queryByTestId("site-card-journal")).toBeNull();
  });

  it("shows no cards, and says why, when access.mine lists no site the person reads", async () => {
    const library = libraryHost({ twoSites: true });
    const none: Handler = (call) => (url(call).pathname === "/api/authoring/v1/access" ? { status: 200, body: accessOf({ sites: [] }) } : library(call));
    render(
      <FakeAdmin services={servicesFor(fakeHost(none))} queries={testQueryClient()}>
        <StoryRouter path="/content">
          <SitesOverview />
        </StoryRouter>
      </FakeAdmin>,
    );
    expect(await screen.findByText("You don't have access to any sites here. Ask an administrator for access.")).toBeTruthy();
    expect(screen.queryByTestId(/^site-card-/)).toBeNull();
  });
});
