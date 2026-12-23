import { cleanup, fireEvent, screen, waitFor, within } from "@testing-library/react";
import { afterEach, describe, expect, it } from "vitest";
import { accessOf, fakeHost, renderAt, type Answer, type Call, type Json } from "./harness.js";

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
  it("lands on Home with the sections, the current one marked, and the person's menu", async () => {
    renderAt("/admin/", fakeHost(() => undefined));
    const nav = await screen.findByRole("navigation", { name: "Sections" });
    expect(within(nav).getAllByRole("link").map((a) => a.textContent)).toEqual(["Home", "Content", "Assets", "Changesets", "People", "Settings"]);
    expect(within(nav).getByRole("link", { name: "Home" }).getAttribute("aria-current")).toBe("page");
    expect(within(nav).getByRole("link", { name: "Changesets" }).getAttribute("aria-current")).toBeNull();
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
    expect(screen.queryByText("Site")).toBeNull();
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

  it("frames the page: the sidebar, the top line's breadcrumbs, and where edits go on the switch", async () => {
    const writer = accessOf({ operations: [...(accessOf()["operations"] as string[]), "entries.update"] });
    renderAt("/admin/changesets", fakeHost((call) => (pathOf(call) === `${BASE}/access` ? { status: 200, body: writer } : undefined)));
    await screen.findByRole("heading", { level: 1, name: "Changesets" });
    expect(screen.getByRole("complementary", { name: "Sidebar" })).toBeTruthy();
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

describe("focus and the phone menu", () => {
  it("moves focus to the new page's main heading after a route change, not on the first page", async () => {
    renderAt("/admin/", fakeHost(() => undefined));
    await screen.findByRole("heading", { level: 1, name: "Hello, Ola" });
    expect(document.activeElement).toBe(document.body);
    fireEvent.click(within(screen.getByRole("navigation", { name: "Sections" })).getByRole("link", { name: "Changesets" }));
    const heading = await screen.findByRole("heading", { level: 1, name: "Changesets" });
    await waitFor(() => expect(document.activeElement).toBe(heading));
    expect(heading.getAttribute("tabindex")).toBe("-1");
  });

  it("opens with focus on its first link, and closes on Escape with focus back on its button", async () => {
    renderAt("/admin/", fakeHost(() => undefined));
    await screen.findByRole("heading", { level: 1 });
    // On a phone the tab bar's last tab, More, opens a sheet with what the bar leaves out (People, Settings, the person).
    const toggle = screen.getByRole("button", { name: "More" });
    expect(toggle.getAttribute("aria-expanded")).toBe("false");
    fireEvent.click(toggle);
    const sheet = await screen.findByRole("navigation", { name: "More" });
    expect(toggle.getAttribute("aria-expanded")).toBe("true");
    expect(toggle.getAttribute("aria-controls")).toBe(sheet.id);
    await waitFor(() => expect(document.activeElement).toBe(within(sheet).getByRole("link", { name: "People" })));
    expect(within(sheet).getByRole("button", { name: "Sign out" })).toBeTruthy();
    fireEvent.keyDown(document.activeElement!, { key: "Escape" });
    await waitFor(() => expect(screen.queryByRole("navigation", { name: "More" })).toBeNull());
    expect(document.activeElement).toBe(toggle);
  });

  it("keeps Tab between More and the sheet: past the last control back to More, and Shift+Tab from More to the last", async () => {
    renderAt("/admin/", fakeHost(() => undefined));
    await screen.findByRole("heading", { level: 1 });
    const toggle = screen.getByRole("button", { name: "More" });
    fireEvent.click(toggle);
    const sheet = await screen.findByRole("navigation", { name: "More" });
    const controls = [...sheet.querySelectorAll<HTMLElement>("a[href], button:not([disabled])")];
    const first = controls[0]!;
    const last = controls[controls.length - 1]!;
    await waitFor(() => expect(document.activeElement).toBe(first));
    fireEvent.keyDown(first, { key: "Tab", shiftKey: true });
    expect(document.activeElement).toBe(toggle);
    fireEvent.keyDown(toggle, { key: "Tab", shiftKey: true });
    expect(document.activeElement).toBe(last);
    fireEvent.keyDown(last, { key: "Tab" });
    expect(document.activeElement).toBe(toggle);
    fireEvent.keyDown(toggle, { key: "Tab" });
    expect(document.activeElement).toBe(first);
  });

  it("marks More as the current page for the sections it holds (People, Settings)", async () => {
    renderAt("/admin/", fakeHost(() => undefined));
    await screen.findByRole("heading", { level: 1 });
    expect(screen.getByRole("button", { name: "More" }).getAttribute("aria-current")).toBeNull();
    cleanup();
    for (const path of ["/admin/people", "/admin/settings"]) {
      renderAt(path, fakeHost(() => undefined));
      await screen.findByRole("heading", { level: 1 });
      expect(screen.getByRole("button", { name: "More" }).getAttribute("aria-current")).toBe("page");
      cleanup();
    }
  });

  it("closes on a press outside it, with focus back on its button when it landed nowhere", async () => {
    renderAt("/admin/", fakeHost(() => undefined));
    await screen.findByRole("heading", { level: 1 });
    const toggle = screen.getByRole("button", { name: "More" });
    fireEvent.click(toggle);
    const sheet = await screen.findByRole("navigation", { name: "More" });
    // A press inside the sheet keeps it open.
    fireEvent.pointerDown(within(sheet).getByRole("link", { name: "Settings" }));
    expect(screen.getByRole("navigation", { name: "More" })).toBe(sheet);
    (document.activeElement as HTMLElement | null)?.blur();
    fireEvent.pointerDown(screen.getByRole("main"));
    await waitFor(() => expect(screen.queryByRole("navigation", { name: "More" })).toBeNull());
    await waitFor(() => expect(document.activeElement).toBe(toggle));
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
