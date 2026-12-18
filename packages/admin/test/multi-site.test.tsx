// Several sites in one install (docs/plans/multi-site.md, docs/spec/13-admin.md#the-admin-follows-the-chosen-site): the
// switcher names sites by their labels and offers All sites (the default for someone who reads several); Home, the
// Changesets list and the palette's search follow the choice; lists and the review name the sites a changeset touches;
// preview goes by each site's own address and says when a site has none; a shared entry the person's grants don't cover
// opens read-only from sys.rights; one preview channel serves frames on different origins.
import { cleanup, fireEvent, screen, waitFor, within } from "@testing-library/react";
import { afterEach, describe, expect, it } from "vitest";
import { PreviewChannel } from "../src/editor/preview/link.js";
import { previewTemplateOf, siteLabel } from "../src/model/site.js";
import { changesetHost, changesets, editorHost, ids, libraryHost, sharedAuthorHost, sharedAuthorId } from "../testing/fixtures.js";
import { axeViolations, fakeHost, renderAt, type Call } from "./harness.js";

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
    expect(screen.getByText(/Changesets that touch Events/)).toBeTruthy();
    expect(sessionStorage.getItem("aronia:site")).toBe("events");
  });

  it("starts on the one site a person reads, with labels in Norwegian", async () => {
    const fake = fakeHost(libraryHost({ twoSites: true, oneSiteAccess: true }));
    renderAt("/admin/changesets", fake, { browserLanguages: ["nb-NO"] });
    await screen.findByText("Endringssett som berører Biblioteket, sist endret først. Velg Alle nettsteder i velgeren for å se alle.");
    expect(((await screen.findAllByTestId("site-switcher"))[0])?.textContent).toContain("Biblioteket");
    await waitFor(() => expect(listCalls(fake.calls).some((c) => url(c).searchParams.get("site") === "main")).toBe(true));
  });

  it("keeps All sites chosen in the tab", async () => {
    sessionStorage.setItem("aronia:site", "*");
    const fake = fakeHost(libraryHost({ twoSites: true, oneSiteAccess: true }));
    renderAt("/admin/changesets", fake);
    expect(((await screen.findAllByTestId("site-switcher"))[0])?.textContent).toContain("All sites");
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
    await screen.findByText("What needs you today in Library, and what you worked on last.");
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
    expect(await screen.findByTestId("changeset-preview")).toBeTruthy();
    expect((screen.getAllByTestId("changeset-sites")[0])?.textContent).toContain("Touches Events and Library");
  });

  it("says in full screen that a site has no preview address", async () => {
    renderAt("/admin/preview?site=events&layer=shared&path=/garden-party&locale=en", fakeHost(editorHost({ site: "events" })), { previewUrl: PREVIEW });
    expect((await screen.findByTestId("fs-no-preview"))?.textContent).toContain("Events has no preview address in this environment");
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
