import { act, cleanup, fireEvent, render, screen, waitFor, within } from "@testing-library/react";
import { useState } from "react";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { Frame } from "../src/components/Shell.js";
import { BarSlot, PanelSlot } from "../src/components/frame.js";
import { FakeAdmin, testQueryClient } from "../testing/fakeHost.js";
import { libraryHost } from "../testing/fixtures.js";
import { StoryRouter } from "../testing/StoryRouter.js";
import { accessOf, axeViolations, fakeHost, renderAt, servicesFor, sizeWindow, type Answer, type Call, type Json } from "./harness.js";

// The panel stands open beside the page.
beforeEach(() => sizeWindow());
afterEach(() => {
  cleanup();
  sessionStorage.clear();
  document.documentElement.lang = "en";
});

const BASE = "/api/authoring/v1";
const pathOf = (call: Call) => new URL(call.path, "https://cms.example.com").pathname;
const queryOf = (call: Call) => Object.fromEntries(new URL(call.path, "https://cms.example.com").searchParams);

const changeset = (n: number, extra: { [key: string]: Json } = {}): Json => ({
  id: `0195f3b0-1a2b-7c3d-8e4f-5a6b7c8d9e${String(n).padStart(2, "0")}`,
  title: `Changeset ${n}`,
  kind: "named",
  state: "open",
  owner: { kind: "user", id: "kari@example.com", client: null },
  publishAt: null,
  version: 1,
  createdAt: "2026-11-29T08:00:00Z",
  updatedAt: "2026-11-29T09:00:00Z",
  publishedAt: null,
  ...extra,
});

const schema: Answer = {
  status: 200,
  body: {
    hash: "h",
    applied: true,
    appliedHash: "h",
    manifest: {
      types: [{ key: "article", name: "Article", label: "Article", fields: [] }],
      labels: { nb: { article: "Artikkel" } },
    },
  },
};

describe("the shell", () => {
  it("lands on Home, with the site's sections in the panel, Home under Today, and the other sections and the person at its foot", async () => {
    renderAt("/admin/", fakeHost(() => undefined));
    const nav = await screen.findByRole("navigation", { name: "Sections" });
    expect(within(nav).getAllByRole("link").map((a) => a.textContent)).toEqual(["Content", "Assets", "Changesets"]);
    const more = await screen.findByRole("navigation", { name: "More sections" });
    expect(within(more).getAllByRole("link").map((a) => a.textContent)).toEqual(["People"]);
    fireEvent.click(await screen.findByRole("button", { name: /Ola Nordmann/ }));
    expect((await screen.findAllByRole("menuitem")).map((item) => item.textContent)).toEqual(["Settings", "Sign out"]);
    fireEvent.keyDown(document.activeElement!, { key: "Escape" });
    await waitFor(() => expect(screen.queryByRole("menuitem", { name: "Settings" })).toBeNull());
    fireEvent.click(screen.getByRole("tab", { name: "Today" }));
    expect(screen.getByRole("link", { name: "Home" }).getAttribute("aria-current")).toBe("page");
    expect(screen.getByRole("link", { name: "Skip to content" }).getAttribute("href")).toBe("#main");
    expect(screen.getByRole("main")).toBeTruthy();
    expect(await screen.findByRole("heading", { level: 1, name: "Hello, Ola" })).toBeTruthy();
    expect(document.title).toBe("Home · Aronia");
  });

  it("signs out from the person's menu, forgetting the changeset the tab works in", async () => {
    sessionStorage.setItem("aronia:working-in", "0195f3b0-0000-7000-8000-00000000c501");
    const fake = fakeHost(() => undefined);
    renderAt("/admin/", fake);
    fireEvent.click(await screen.findByRole("button", { name: /Ola Nordmann/ }));
    fireEvent.click(await screen.findByRole("menuitem", { name: "Sign out" }));
    await waitFor(() => expect(fake.calls.some((c) => c.path === "/auth/signout")).toBe(true));
    await waitFor(() => expect(fake.navigated).toEqual(["/auth/signin?return=%2Fadmin%2F"]));
    // The next sign-in starts in the shared draft.
    expect(sessionStorage.getItem("aronia:working-in")).toBeNull();
  });

  it("hides the site switcher with one site, and remembers the choice per tab with two", async () => {
    renderAt("/admin/", fakeHost(() => undefined));
    await screen.findByRole("heading", { level: 1 });
    expect(screen.queryByTestId("site-switcher")).toBeNull();
    cleanup();

    const two = fakeHost((call) =>
      pathOf(call) === `${BASE}/sites`
        ? {
            status: 200,
            body: {
              items: [
                { id: "main", locales: ["en"], defaultLocale: "en", urlStrategy: "singleLocale", origin: "https://www.example.com", aliases: [], indexable: true },
                { id: "docs", locales: ["en"], defaultLocale: "en", urlStrategy: "singleLocale", origin: "https://docs.example.org", aliases: [], indexable: true },
              ],
            },
          }
        : undefined,
    );
    renderAt("/admin/", two);
    const switcher = await screen.findByRole("button", { name: /www\.example\.com/ });
    fireEvent.click(switcher);
    fireEvent.click(await screen.findByRole("option", { name: "docs.example.org" }));
    await waitFor(() => expect(sessionStorage.getItem("aronia:site")).toBe("docs"));
    expect(screen.getByRole("button", { name: /docs\.example\.org/ })).toBeTruthy();
  });

  it("frames the page: the panel, the bar's steps, and where edits go on the switch", async () => {
    const writer = accessOf({ operations: [...(accessOf()["operations"] as string[]), "entries.update"] });
    renderAt("/admin/changesets", fakeHost((call) => (pathOf(call) === `${BASE}/access` ? { status: 200, body: writer } : undefined)));
    await screen.findByRole("heading", { level: 1, name: "Changesets" });
    expect(screen.getByRole("complementary", { name: "Panel" })).toBeTruthy();
    expect(within(screen.getByRole("region", { name: "Place and actions" })).getByTestId("panel-toggle")).toBeTruthy();
    const crumbs = screen.getByRole("navigation", { name: "Breadcrumb" });
    expect(within(crumbs).getByText("Changesets").getAttribute("aria-current")).toBe("page");
    // The shared draft is neutral; the switch says where edits go, and its description says what that means.
    const working = await screen.findByTestId("working-in");
    expect(working.dataset["layer"]).toBe("shared");
    expect(working.textContent).toContain("Edits go to");
    expect(document.getElementById(working.getAttribute("aria-describedby")!)?.textContent).not.toBe("");
    expect(document.querySelector(".app")?.getAttribute("data-layer")).toBe("shared");
  });

  it("shows a page for an unknown path", async () => {
    renderAt("/admin/nowhere", fakeHost(() => undefined));
    expect(await screen.findByRole("heading", { name: "Page not found" })).toBeTruthy();
  });
});

describe("the UI language", () => {
  it("is the person's preference, set on <html lang>, whatever the browser asks for", async () => {
    renderAt("/admin/", fakeHost((call) => (pathOf(call) === `${BASE}/access` ? { status: 200, body: accessOf({ preferences: { language: "nb" } }) } : undefined)));
    expect(await screen.findByRole("heading", { level: 1, name: "Hei, Ola" })).toBeTruthy();
    expect(screen.getByRole("navigation", { name: "Seksjoner" })).toBeTruthy();
    expect(document.documentElement.lang).toBe("nb");
  });

  it("follows the browser's languages without a preference", async () => {
    renderAt("/admin/", fakeHost(() => undefined), { browserLanguages: ["nb-NO", "en"] });
    expect(await screen.findByRole("link", { name: "Endringssett" })).toBeTruthy();
    await waitFor(() => expect(document.documentElement.lang).toBe("nb"));
  });

  it("is English when the host ships only English", async () => {
    renderAt("/admin/", fakeHost((call) => (pathOf(call) === `${BASE}/access` ? { status: 200, body: accessOf({ preferences: { language: "nb" } }) } : undefined)), { languages: ["en"] });
    expect(await screen.findByRole("heading", { level: 1, name: "Hello, Ola" })).toBeTruthy();
  });

  it("switches at once when the person picks one in Settings, saved with users.setPreferences", async () => {
    let language: string | null = null;
    const fake = fakeHost((call) => {
      if (pathOf(call) === `${BASE}/access`) return { status: 200, body: accessOf({ preferences: { language } }) };
      if (pathOf(call) === `${BASE}/users/me/preferences`) {
        language = (call.body as { language: string | null }).language;
        return { status: 200, body: { language } };
      }
      return undefined;
    });
    renderAt("/admin/settings", fake);
    const group = await screen.findByRole("radiogroup", { name: "Language" });
    await waitFor(() => expect((within(group).getByRole("radio", { name: /Browser default/ }) as HTMLInputElement).checked).toBe(true));
    fireEvent.click(within(group).getByRole("radio", { name: /Norsk bokmål/ }));
    expect(await screen.findByRole("heading", { level: 1, name: "Innstillinger" })).toBeTruthy();
    expect(fake.calls.find((c) => pathOf(c) === `${BASE}/users/me/preferences`)).toMatchObject({ method: "PUT", body: { language: "nb" } });
    expect(await screen.findByText("Lagret")).toBeTruthy();
    expect(document.documentElement.lang).toBe("nb");

    fireEvent.click(within(screen.getByRole("radiogroup", { name: "Språk" })).getByRole("radio", { name: /Nettleserens språk/ }));
    expect(await screen.findByRole("heading", { level: 1, name: "Settings" })).toBeTruthy();
    expect(fake.calls.filter((c) => pathOf(c) === `${BASE}/users/me/preferences`).at(-1)?.body).toEqual({ language: null });
  });

  it("can't be saved for an actor without a user, and says why", async () => {
    renderAt("/admin/settings", fakeHost((call) => (pathOf(call) === `${BASE}/access` ? { status: 200, body: accessOf({ preferences: null }) } : undefined)));
    expect(await screen.findByText(/signed in without a personal user account/)).toBeTruthy();
    const radios = within(screen.getByRole("radiogroup", { name: "Language" })).getAllByRole("radio") as HTMLInputElement[];
    expect(radios.every((r) => r.disabled)).toBe(true);
  });
});

describe("Home", () => {
  function host(options: { approve?: boolean } = {}) {
    return fakeHost((call) => {
      const path = pathOf(call);
      const q = queryOf(call);
      if (path === `${BASE}/access`) return { status: 200, body: accessOf({ approve: options.approve ?? true }) };
      if (path === `${BASE}/schema`) return schema;
      if (path === `${BASE}/changesets`) {
        if (q["awaitingMyReview"] === "true") return { status: 200, body: { items: [changeset(1, { state: "in_review", title: "Autumn newsletter", reviewRequestedAt: "2026-11-29T09:30:00Z" })], next: null } };
        if (q["owner"] === "me" && q["state"] === "open") return { status: 200, body: { items: [changeset(2, { title: "Holiday hours", owner: { kind: "user", id: "ola@example.com", client: null } })], next: null } };
        if (q["state"] === "scheduled") return { status: 200, body: { items: [changeset(3, { state: "scheduled", title: "Winter campaign", publishAt: "2026-12-08T09:00:00Z" })], next: null } };
        if (q["kind"] === "agent")
          return { status: 200, body: { items: [changeset(4, { kind: "agent", title: "Writing assistant", authors: [{ kind: "service", id: "assistant", agent: true, firstAt: "2026-11-29T09:00:00Z" }] })], next: null } };
        return { status: 200, body: { items: [], next: null } };
      }
      if (path === `${BASE}/entries`)
        return {
          status: 200,
          body: {
            items: [{ id: "e1", type: "article", locale: "en", title: "Planning a spring garden", status: "changed", site: "main", url: "/garden", locales: ["en"], parent: null, updatedAt: "2026-11-29T09:58:00Z" }],
            next: null,
          },
        };
      return undefined;
    });
  }

  it("shows what waits for the person: review, their changesets, scheduled, recent entries and agents' changesets", async () => {
    const fake = host();
    renderAt("/admin/", fake);
    const review = await screen.findByRole("region", { name: "Waiting for your review" });
    expect(await within(review).findByRole("link", { name: "Autumn newsletter" })).toBeTruthy();
    expect(await screen.findByRole("link", { name: "Holiday hours" })).toBeTruthy();
    expect(await screen.findByRole("link", { name: "Winter campaign" })).toBeTruthy();
    expect(await screen.findByText("Planning a spring garden")).toBeTruthy();
    expect(screen.getByText("Changed")).toBeTruthy();
    expect(await screen.findByRole("link", { name: "Writing assistant" })).toBeTruthy();
    const calls = fake.calls.filter((c) => pathOf(c) === `${BASE}/entries`).map(queryOf);
    expect(calls).toEqual([{ editedBy: "me", sort: "-updatedAt", limit: "6" }]);
    expect(fake.calls.some((c) => pathOf(c) === `${BASE}/changesets` && queryOf(c)["awaitingMyReview"] === "true")).toBe(true);
    expect(within(review).getByRole("link", { name: /View all/ }).getAttribute("href")).toBe("/admin/changesets?show=review");
  });

  it("labels entry types from the manifest in the UI language", async () => {
    renderAt("/admin/", host(), { browserLanguages: ["nb"] });
    expect(await screen.findByText("Artikkel")).toBeTruthy();
  });

  it("leaves out the review panel for someone who can't approve", async () => {
    const fake = host({ approve: false });
    renderAt("/admin/", fake);
    expect(await screen.findByRole("region", { name: "Your changesets" })).toBeTruthy();
    expect(screen.queryByRole("region", { name: "Waiting for your review" })).toBeNull();
    expect(fake.calls.some((c) => queryOf(c)["awaitingMyReview"] === "true")).toBe(false);
  });

  it("says so when there is nothing", async () => {
    renderAt("/admin/", fakeHost(() => undefined));
    expect(await screen.findByText("Nothing is waiting for your review.")).toBeTruthy();
    expect(await screen.findByText("You have no open changesets.")).toBeTruthy();
    expect(await screen.findByText("Nothing is scheduled.")).toBeTruthy();
    expect(await screen.findByText("Entries you edit show up here.")).toBeTruthy();
    expect(await screen.findByText("No agent has an open changeset.")).toBeTruthy();
  });
});

describe("the changeset list", () => {
  it("lists every changeset by default, and filters by whose, state and kind through changesets.list", async () => {
    const fake = fakeHost((call) => {
      if (pathOf(call) !== `${BASE}/changesets`) return undefined;
      const q = queryOf(call);
      if (q["awaitingMyReview"] === "true") return { status: 200, body: { items: [changeset(1, { state: "in_review", title: "Needs me" })], next: null } };
      return { status: 200, body: { items: [changeset(2, { title: "Any one" }), changeset(3, { kind: "agent", title: "An agent's" })], next: null } };
    });
    renderAt("/admin/changesets", fake);
    expect(await screen.findByRole("link", { name: "Any one" })).toBeTruthy();
    expect(document.querySelector("table.list .chip")?.textContent).toBe("Agent");
    expect(queryOf(fake.calls.filter((c) => pathOf(c) === `${BASE}/changesets`).at(-1)!)).toEqual({ limit: "50" });

    fireEvent.click(screen.getByRole("button", { name: /Show/ }));
    fireEvent.click(await screen.findByRole("option", { name: "Waiting for my review" }));
    expect(await screen.findByRole("link", { name: "Needs me" })).toBeTruthy();
    expect(queryOf(fake.calls.filter((c) => pathOf(c) === `${BASE}/changesets`).at(-1)!)).toEqual({ awaitingMyReview: "true", limit: "50" });
  });

  it("reads its filters from the URL", async () => {
    const fake = fakeHost(() => undefined);
    renderAt("/admin/changesets?show=mine&state=open&kind=agent", fake);
    expect(await screen.findByText("No changesets match these filters.")).toBeTruthy();
    expect(queryOf(fake.calls.filter((c) => pathOf(c) === `${BASE}/changesets`).at(-1)!)).toEqual({ owner: "me", state: "open", kind: "agent", limit: "50" });
  });
});

describe("focus", () => {
  it("moves focus to the new page's main heading after a route change, not on the first page", async () => {
    renderAt("/admin/", fakeHost(() => undefined));
    await screen.findByRole("heading", { level: 1, name: "Hello, Ola" });
    expect(document.activeElement).toBe(document.body);
    fireEvent.click(within(screen.getByRole("navigation", { name: "Sections" })).getByRole("link", { name: "Changesets" }));
    const heading = await screen.findByRole("heading", { level: 1, name: "Changesets" });
    await waitFor(() => expect(document.activeElement).toBe(heading));
    expect(heading.getAttribute("tabindex")).toBe("-1");
  });

  it("goes between the panel, the page and the bar with F6, and back with Shift+F6, past a closed panel", async () => {
    renderAt("/admin/", fakeHost(() => undefined));
    await screen.findByRole("heading", { level: 1 });
    const part = () => ["panel", "bar"].find((id) => screen.queryByTestId(id)?.contains(document.activeElement)) ?? (screen.getByRole("main").contains(document.activeElement) ? "page" : "none");
    const f6 = (shiftKey = false) => {
      fireEvent.keyDown(document.activeElement ?? document.body, { key: "F6", shiftKey });
      return part();
    };
    expect([f6(), f6(), f6(), f6()]).toEqual(["panel", "page", "bar", "panel"]);
    expect([f6(true), f6(true), f6(true)]).toEqual(["bar", "page", "panel"]);
    // A part takes the focus where it last had it.
    const people = await screen.findByRole("link", { name: "People" });
    act(() => people.focus());
    f6();
    f6(true);
    expect(document.activeElement).toBe(people);
    fireEvent.click(screen.getByTestId("panel-close"));
    expect(part()).toBe("bar");
    expect([f6(), f6()]).toEqual(["page", "bar"]);
  });
});

describe("the panel", () => {
  const open = () => !screen.getByTestId("panel").hidden;

  it("moves along its tabs with the arrow keys, and passes axe", async () => {
    renderAt("/admin/", fakeHost(() => undefined));
    const site = await screen.findByRole("tab", { name: "Site" });
    // No assistant on this host: no tab for it.
    expect(screen.getAllByRole("tab").map((t) => t.textContent)).toEqual(["Site", "Today"]);
    expect(await axeViolations()).toEqual([]);
    act(() => site.focus());
    fireEvent.keyDown(site, { key: "ArrowRight" });
    const today = screen.getByRole("tab", { name: "Today" });
    expect(today.getAttribute("aria-selected")).toBe("true");
    expect(document.activeElement).toBe(today);
    expect(document.getElementById(today.getAttribute("aria-controls")!)?.hidden).toBe(false);
    expect(await axeViolations()).toEqual([]);
  });

  it("is remembered per person beside the page: closed or open, and its tab", async () => {
    renderAt("/admin/", fakeHost(() => undefined));
    fireEvent.click(await screen.findByRole("tab", { name: "Today" }));
    const toggle = screen.getByTestId("panel-toggle");
    expect(toggle.getAttribute("aria-expanded")).toBe("true");
    fireEvent.click(toggle);
    expect(open()).toBe(false);
    expect(toggle.getAttribute("aria-expanded")).toBe("false");
    expect(document.activeElement).toBe(toggle);
    cleanup();

    renderAt("/admin/", fakeHost(() => undefined));
    await screen.findByRole("heading", { level: 1 });
    expect(open()).toBe(false);
    fireEvent.click(screen.getByTestId("panel-toggle"));
    expect(screen.getByRole("tab", { name: "Today" }).getAttribute("aria-selected")).toBe("true");
    cleanup();

    // Someone else in the same browser has their own.
    renderAt("/admin/", fakeHost(() => undefined, { user: { id: "kari@example.com", name: "Kari Nordmann", email: "kari@example.com" } }));
    expect((await screen.findByRole("tab", { name: "Site" })).getAttribute("aria-selected")).toBe("true");
  });

  it("works without storage", async () => {
    const get = vi.spyOn(Storage.prototype, "getItem").mockImplementation((key) => {
      if (key.startsWith("aronia:panel")) throw new Error("denied");
      return null;
    });
    const set = vi.spyOn(Storage.prototype, "setItem").mockImplementation(() => {
      throw new Error("denied");
    });
    try {
      renderAt("/admin/", fakeHost(() => undefined));
      fireEvent.click(await screen.findByRole("tab", { name: "Today" }));
      fireEvent.click(screen.getByTestId("panel-close"));
      expect(open()).toBe(false);
    } finally {
      get.mockRestore();
      set.mockRestore();
    }
  });

  it.each([1024, 390])("lies over the page at %s px: closed at first, the page out of reach while it is open, and closed by Escape, the page beside it or a pick", async (width) => {
    sizeWindow(width);
    renderAt("/admin/", fakeHost(() => undefined));
    await screen.findByRole("heading", { level: 1 });
    expect(open()).toBe(false);
    const toggle = screen.getByTestId("panel-toggle");
    const stage = document.querySelector(".stage")!;
    fireEvent.click(toggle);
    await waitFor(() => expect(document.activeElement).toBe(screen.getByRole("tab", { name: "Site" })));
    expect(stage.hasAttribute("inert")).toBe(true);
    expect(await axeViolations()).toEqual([]);
    fireEvent.keyDown(document.activeElement!, { key: "Escape" });
    expect(open()).toBe(false);
    expect(document.activeElement).toBe(toggle);
    expect(stage.hasAttribute("inert")).toBe(false);

    fireEvent.click(toggle);
    fireEvent.click(screen.getByTestId("panel-scrim"));
    expect(open()).toBe(false);

    fireEvent.click(toggle);
    fireEvent.click(screen.getByRole("link", { name: "Changesets" }));
    const heading = await screen.findByRole("heading", { level: 1, name: "Changesets" });
    expect(open()).toBe(false);
    await waitFor(() => expect(document.activeElement).toBe(heading));

    // The page already there: nothing to go to, so the focus goes to the page.
    fireEvent.click(toggle);
    fireEvent.click(screen.getByRole("link", { name: "Changesets" }));
    await waitFor(() => expect(open()).toBe(false));
    expect(stage.contains(document.activeElement) || document.activeElement === toggle).toBe(true);
    // Open over the page isn't remembered.
    expect(localStorage.length).toBe(0);
  });
});

describe("what the panel keeps", () => {
  it("draws a tab when it is first shown and keeps it from then on, hidden, also while the panel is closed", async () => {
    renderAt("/admin/", fakeHost(() => undefined));
    const search = await screen.findByTestId("search-button");
    const body = (id: string) => document.getElementById(`panel-panel-${id}`)!;
    expect(body("today").childElementCount).toBe(1);
    expect(within(body("today")).queryByRole("navigation", { hidden: true })).toBeNull();
    fireEvent.click(screen.getByRole("tab", { name: "Today" }));
    expect(within(body("today")).getByRole("navigation", { name: "Today" })).toBeTruthy();
    expect(body("site").hidden).toBe(true);
    expect(body("site").contains(search)).toBe(true);
    fireEvent.click(screen.getByTestId("panel-toggle"));
    expect(screen.getByTestId("panel").hidden).toBe(true);
    expect(body("site").contains(search)).toBe(true);
    expect(await axeViolations()).toEqual([]);
  });

  it("gives each tab its scroll position back, after another tab and after the panel was closed", async () => {
    renderAt("/admin/", fakeHost(() => undefined));
    await screen.findByTestId("search-button");
    const site = document.getElementById("panel-panel-site")!;
    site.scrollTop = 120;
    fireEvent.scroll(site);
    fireEvent.click(screen.getByRole("tab", { name: "Today" }));
    // A browser may forget where an element that isn't drawn was scrolled to.
    site.scrollTop = 0;
    fireEvent.click(screen.getByRole("tab", { name: "Site" }));
    expect(site.scrollTop).toBe(120);
    fireEvent.click(screen.getByTestId("panel-toggle"));
    site.scrollTop = 0;
    fireEvent.click(screen.getByTestId("panel-toggle"));
    expect(site.scrollTop).toBe(120);
  });

  it("gives the focus to the bar's button when a narrower window closes the panel around it", async () => {
    renderAt("/admin/", fakeHost(() => undefined));
    const link = await screen.findByRole("link", { name: "Content" });
    act(() => link.focus());
    // happy-dom tells a media query's listeners of a change only after a resize it matched at.
    act(() => void window.dispatchEvent(new Event("resize")));
    act(() => (window as unknown as { happyDOM: { setViewport(v: { width: number; height: number }): void } }).happyDOM.setViewport({ width: 1024, height: 768 }));
    await waitFor(() => expect(screen.getByTestId("panel").hidden).toBe(true));
    expect(document.activeElement?.getAttribute("data-testid")).toBe("panel-toggle");
  });
});

describe("a page's places in the frame", () => {
  it("draws a page's modes, save state and main action in the bar, and its own content at the top of a tab, while the page shows", async () => {
    const pressed = vi.fn();
    const Page = () => (
      <>
        <h1>Page</h1>
        <BarSlot place="modes">
          <span>Modes</span>
        </BarSlot>
        <BarSlot place="state">
          <span>Saved</span>
        </BarSlot>
        <BarSlot place="action">
          <button type="button" onClick={pressed}>
            Publish
          </button>
        </BarSlot>
        <PanelSlot place="site">
          <span>Filters</span>
        </PanelSlot>
        <PanelSlot place="today">
          <span>Entries</span>
        </PanelSlot>
      </>
    );
    function Framed() {
      const [shows, setShows] = useState(true);
      return (
        <Frame>
          {shows ? <Page /> : <h1>Other</h1>}
          <button type="button" onClick={() => setShows(false)}>
            Leave
          </button>
        </Frame>
      );
    }
    render(
      <FakeAdmin services={servicesFor(fakeHost(libraryHost()))} queries={testQueryClient()}>
        <StoryRouter>
          <Framed />
        </StoryRouter>
      </FakeAdmin>,
    );
    const bar = await screen.findByTestId("bar");
    expect(await within(bar).findByText("Modes")).toBeTruthy();
    // The save state is beside the switch that says where edits go.
    expect(within(bar).getByText("Saved").closest(".bar-layer")?.contains(await within(bar).findByTestId("working-in"))).toBe(true);
    const tab = (id: string) => document.getElementById(`panel-panel-${id}`)!;
    expect(tab("site").firstElementChild?.textContent).toBe("Filters");
    // Today hasn't been opened: what the page put there waits, unseen.
    expect(tab("today").hidden).toBe(true);
    expect(tab("today").firstElementChild?.textContent).toBe("Entries");
    fireEvent.click(within(bar).getByRole("button", { name: "Publish" }));
    expect(pressed).toHaveBeenCalledTimes(1);
    fireEvent.click(screen.getByRole("button", { name: "Leave" }));
    expect(within(bar).queryByText("Modes")).toBeNull();
    expect(within(bar).queryByRole("button", { name: "Publish" })).toBeNull();
    expect(within(bar).queryByText("Saved")).toBeNull();
    expect(tab("site").firstElementChild?.childElementCount).toBe(0);
  });
});

describe("names and agents' changesets", () => {
  const agentChangeset = (n: number, owner: Json): Json => changeset(n, { kind: "agent", title: "", owner, authors: [] });

  it("names an agent's changeset from its client and owner in the UI language, and people by their display names", async () => {
    const items = [
      agentChangeset(5, { kind: "user", id: "kari@example.com", name: "Kari Nordmann", client: "Claude" }),
      agentChangeset(6, { kind: "service", id: "service:importer", name: null, client: "Importer" }),
      changeset(7, { title: "Spring", owner: { kind: "user", id: "0195f3b0-1a2b-7c3d-8e4f-000000000001", name: "Per Hansen", client: null } }),
    ];
    const host = () => fakeHost((call) => (pathOf(call) === `${BASE}/changesets` ? { status: 200, body: { items, next: null } } : undefined));
    renderAt("/admin/changesets", host());
    expect(await screen.findByRole("link", { name: "Claude's changes for Kari Nordmann" })).toBeTruthy();
    expect(screen.getByRole("link", { name: "Importer's changes" })).toBeTruthy();
    expect(screen.getByText("Per Hansen")).toBeTruthy();
    expect(screen.queryByText(/0195f3b0-1a2b-7c3d-8e4f-000000000001/)).toBeNull();
    cleanup();

    renderAt("/admin/changesets", host(), { browserLanguages: ["nb"] });
    expect(await screen.findByRole("link", { name: "Endringer fra Claude for Kari Nordmann" })).toBeTruthy();
    expect(screen.getByRole("link", { name: "Endringer fra Importer" })).toBeTruthy();
  });

  it("lists scheduled changesets on Home in the order changesets.list sort=publishAt gives", async () => {
    const fake = fakeHost((call) => {
      const q = queryOf(call);
      if (pathOf(call) !== `${BASE}/changesets` || q["state"] !== "scheduled") return undefined;
      return {
        status: 200,
        body: {
          items: [
            changeset(8, { state: "scheduled", title: "Sooner", publishAt: "2026-12-06T09:00:00Z", updatedAt: "2026-11-20T09:00:00Z" }),
            changeset(9, { state: "scheduled", title: "Later", publishAt: "2026-12-09T09:00:00Z", updatedAt: "2026-11-29T09:00:00Z" }),
          ],
          next: null,
        },
      };
    });
    renderAt("/admin/", fake);
    const panel = await screen.findByRole("region", { name: "Scheduled publishes" });
    await within(panel).findByRole("link", { name: "Sooner" });
    expect(within(panel).getAllByRole("link").filter((a) => a.textContent === "Sooner" || a.textContent === "Later").map((a) => a.textContent)).toEqual(["Sooner", "Later"]);
    const scheduled = fake.calls.filter((c) => pathOf(c) === `${BASE}/changesets` && queryOf(c)["state"] === "scheduled").map(queryOf);
    expect(scheduled[0]).toMatchObject({ state: "scheduled", sort: "publishAt" });
  });
});

describe("Home's Recently published (M24-C)", () => {
  const host = (operations: string[]) =>
    fakeHost((call) => {
      if (pathOf(call) === `${BASE}/access`) return { status: 200, body: accessOf({ operations: [...(accessOf()["operations"] as string[]), ...operations] }) };
      if (pathOf(call) !== `${BASE}/changesets` || queryOf(call)["state"] !== "published") return undefined;
      return {
        status: 200,
        body: {
          items: [
            changeset(3, { state: "published", title: "Older", publishedAt: "2026-11-20T09:00:00Z", updatedAt: "2026-11-29T09:00:00Z" }),
            changeset(4, { state: "published", title: "Plan: spring seed", publishedAt: "2026-11-28T09:00:00Z", updatedAt: "2026-11-28T09:00:00Z" }),
          ],
          next: null,
        },
      };
    });

  it("lists the changesets published last, newest first, each with Compare, and links to the published ones", async () => {
    renderAt("/admin/", host(["preview.createToken"]), { previewUrl: "https://www.example.com/__aronia/preview?path=/#token={token}" });
    const panel = await screen.findByRole("region", { name: "Recently published" });
    await within(panel).findByRole("link", { name: "Plan: spring seed" });
    expect(within(panel).getAllByRole("link").filter((a) => a.textContent === "Older" || a.textContent === "Plan: spring seed").map((a) => a.textContent)).toEqual(["Plan: spring seed", "Older"]);
    const compare = within(panel).getByRole("link", { name: "Compare Plan: spring seed on its pages" });
    expect(compare.getAttribute("href")).toMatch(/\/admin\/changesets\/[0-9a-f-]+\/compare$/);
    expect(within(panel).getByRole("link", { name: /View all/ }).getAttribute("href")).toBe("/admin/changesets?state=published");
  });

  it("is hidden without a preview site or the right to make preview tokens", async () => {
    renderAt("/admin/", host([]), { previewUrl: "https://www.example.com/__aronia/preview?path=/#token={token}" });
    await screen.findByRole("region", { name: "Scheduled publishes" });
    expect(screen.queryByRole("region", { name: "Recently published" })).toBeNull();
    cleanup();
    renderAt("/admin/", host(["preview.createToken"]));
    await screen.findByRole("region", { name: "Scheduled publishes" });
    expect(screen.queryByRole("region", { name: "Recently published" })).toBeNull();
  });
});

describe("the changeset list's filters at phone width", () => {
  it("fold behind a Filters button that counts the active ones and opens them", async () => {
    renderAt("/admin/changesets?show=mine&kind=agent", fakeHost(() => undefined));
    const toggle = await screen.findByRole("button", { name: /Filters/ });
    expect(toggle.getAttribute("aria-expanded")).toBe("false");
    expect(toggle.textContent).toContain("2 active");
    const group = document.getElementById(toggle.getAttribute("aria-controls")!)!;
    expect(group.getAttribute("role")).toBe("group");
    expect(group.hasAttribute("data-open")).toBe(false);
    fireEvent.click(toggle);
    await waitFor(() => expect(toggle.getAttribute("aria-expanded")).toBe("true"));
    expect(group.hasAttribute("data-open")).toBe(true);
    cleanup();

    renderAt("/admin/changesets", fakeHost(() => undefined), { browserLanguages: ["nb"] });
    const plain = await screen.findByRole("button", { name: /Filtre/ });
    expect(plain.querySelector(".filters-count")).toBeNull();
  });
});
