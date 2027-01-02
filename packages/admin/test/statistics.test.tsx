// The Statistics section (docs/spec/13-admin.md#statistics) against the fake host: when
// it is there at all, its tabs and states, what a limited grant sees, dismissing with Undo, what a finding is answered
// with, the charts by keyboard and as a table, and what the numbers say elsewhere without ever holding anything up.
import { readFileSync } from "node:fs";
import { dirname, join } from "node:path";
import { fileURLToPath } from "node:url";
import { act, cleanup, fireEvent, screen, waitFor, within } from "@testing-library/react";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { axisTop } from "../src/components/Charts.js";
import { writtenPath } from "../src/model/redirects.js";
import { changeOf, countedBefore, groupFindings, readMissingSearch, readPagesSearch, readPeriod, readSearchesSearch, type Finding } from "../src/model/statistics.js";
import { ids, libraryHost } from "../testing/fixtures.js";
import { statisticsHost, type StatisticsOptions } from "../testing/statisticsFixtures.js";
import { axeViolations, fakeHost, renderAt, sizeWindow, type Answer, type Call, type FakeHost, type Handler, type Json } from "./harness.js";

const BASE = "/api/authoring/v1";

/** How wide everything is laid out (happy-dom lays nothing out). */
let width = 0;
beforeEach(() => {
  width = 0;
  vi.spyOn(HTMLElement.prototype, "clientWidth", "get").mockImplementation(() => width);
});
// The panel stands open beside the page.
beforeEach(() => sizeWindow());
afterEach(() => {
  cleanup();
  vi.restoreAllMocks();
  sessionStorage.clear();
  localStorage.clear();
});

const calls = (host: FakeHost, part: string) => host.calls.filter((c) => c.path.startsWith(`${BASE}${part}`));
function open(path: string, options: StatisticsOptions = {}, around: (inner: Handler) => Handler = (h) => h) {
  const host = fakeHost(around(statisticsHost(options)));
  return { host, ...renderAt(path, host) };
}
const tabs = async () => within(await screen.findByRole("navigation", { name: "Statistics sections" })).getAllByRole("link").map((a) => a.textContent);

describe("the model", () => {
  it("reads an address, and leaves out what it can't mean", () => {
    expect(readPeriod({ days: "7" })).toEqual({ days: 7 });
    expect(readPeriod({ days: "28" })).toEqual({});
    expect(readPeriod({ days: "31" })).toEqual({});
    expect(readPagesSearch({ days: 90, filter: "readLess", sort: "fetches" })).toEqual({ days: 90, sort: "fetches" });
    expect(readPagesSearch({ filter: "rising", sort: "title", locale: "en" })).toEqual({ filter: "rising" });
    expect(readSearchesSearch({ filter: "nonsense", term: 1984 })).toEqual({ term: "1984" });
    expect(readMissingSearch({ by: "people" })).toEqual({});
  });

  it("says a change in the plan's words", () => {
    expect(changeOf(0.019, 10, true)).toEqual({ kind: "none" });
    expect(changeOf(-0.4, 10, true)).toEqual({ kind: "down", by: 0.4 });
    expect(changeOf(5.01, 10, true)).toEqual({ kind: "new" });
    expect(changeOf(null, 10, true)).toEqual({ kind: "new" });
    // Nothing is new because the counting is, and until it is known when that began nothing is said.
    expect(changeOf(null, 10, false)).toEqual({ kind: "early" });
    expect(changeOf(null, 10, null)).toBeNull();
    // Neither read now nor before.
    expect(changeOf(null, 0, true)).toBeNull();
    expect(changeOf(null, 0, false)).toBeNull();
    expect(countedBefore("2026-11-01", "2026-11-29", 28)).toBe(true);
    expect(countedBefore("2026-11-02", "2026-11-29", 28)).toBe(false);
    expect(countedBefore(null, "2026-11-29", 28)).toBe(false);
  });

  it("keeps a kind it doesn't know, last", () => {
    const finding = (kind: string): Finding => ({ id: kind, kind, count: 1, unit: "views", locale: null });
    expect(groupFindings([finding("tomorrow"), finding("notUpdated"), finding("missingPage")]).map((g) => g.id)).toEqual(["find", "old", "other"]);
  });

  it.each([
    [0, 4],
    [4, 4],
    [5, 6],
    [100, 100],
    [101, 200],
    [2412, 4000],
  ])("tops the axis for %d at %d", (highest, top) => {
    expect(axisTop(highest)).toBe(top);
  });
});

describe("whether it is there", () => {
  it("isn't on a host without the module, and nothing is asked", async () => {
    const host = fakeHost(libraryHost());
    renderAt("/", host);
    await screen.findByRole("link", { name: /April program/ });
    expect(screen.queryByRole("link", { name: "Statistics" })).toBeNull();
    expect(calls(host, "/statistics")).toEqual([]);
    cleanup();
    renderAt("/statistics", host);
    await screen.findByRole("heading", { name: "Page not found" });
    expect(calls(host, "/statistics")).toEqual([]);
  });

  it("doesn't show while what the person may do loads", async () => {
    let answer: (value: Answer) => void = () => {};
    const inner = statisticsHost();
    const host = fakeHost((call) => (call.path === `${BASE}/access` ? new Promise<Answer>((resolve) => (answer = resolve)) : inner(call)));
    renderAt("/statistics", host);
    await screen.findByRole("tab", { name: "Today" });
    expect(screen.queryByRole("link", { name: "Statistics" })).toBeNull();
    expect(screen.queryByRole("heading", { name: "Page not found" })).toBeNull();
    answer((await inner({ method: "GET", path: `${BASE}/access`, body: null, authorization: null, idempotencyKey: null, file: null, confirmToken: null })) as Answer);
    await screen.findAllByTestId("finding");
    expect(screen.getAllByRole("link", { name: "Statistics" }).length).toBeGreaterThan(0);
  });
});

describe("To do", () => {
  it("lists the findings in groups, with the site's numbers beside them", async () => {
    open("/statistics");
    expect(await screen.findAllByTestId("finding")).toHaveLength(6);
    expect(screen.getByTestId("stats-count").textContent).toBe("6 findings from the last 28 days.");
    expect(screen.getAllByRole("heading", { level: 2 }).map((h) => h.textContent)).toEqual(expect.arrayContaining(["Missing or hard to find", "AI may be out of date", "Popular, not updated in a year", "Views", "AI fetches"]));
    expect(await tabs()).toEqual(["To do", "Pages", "Searches", "Missing pages", "Sources"]);
    // It is always about 28 days.
    expect(screen.queryByRole("button", { name: /Period/ })).toBeNull();
    expect(await screen.findByRole("heading", { name: "Most viewed" })).toBeTruthy();
    expect(screen.getByRole("link", { name: /How counting works/ }).getAttribute("href")).toBe("https://getaronia.com/docs/topics/statistics");
    expect(await axeViolations()).toEqual([]);
  });

  it("dismisses a finding for everyone, and Undo brings it back", async () => {
    const { host } = open("/statistics");
    fireEvent.click(await screen.findByRole("button", { name: "Dismiss: interlibrary loan" }));
    const toast = await screen.findByTestId("toast");
    expect(toast.textContent).toContain("Dismissed for everyone.");
    expect(screen.getAllByTestId("finding")).toHaveLength(5);
    fireEvent.click(within(toast).getByRole("button", { name: "Undo" }));
    await waitFor(() => expect(screen.getAllByTestId("finding")).toHaveLength(6));
    expect(calls(host, "/statistics/findings/dismiss").map((c) => c.body)).toEqual([
      { site: "main", finding: "f1" },
      { site: "main", finding: "f1", undo: true },
    ]);
    await waitFor(() => expect(screen.getByTestId("toast").textContent).toContain("Restored to the list."));
  });

  it("keeps the finding, and says why, when dismissing is refused", async () => {
    open("/statistics", {}, (inner) => (call) => (call.path.includes("/dismiss") ? { status: 403, body: { code: "refused", reason: "missingPermission", title: "Refused", status: 403, detail: "Not yours to dismiss.", hint: null } } : inner(call)));
    fireEvent.click(await screen.findByRole("button", { name: "Dismiss: interlibrary loan" }));
    await screen.findByText(/Not yours to dismiss/);
    expect(screen.getAllByTestId("finding")).toHaveLength(6);
  });

  it("says so when nothing needs anybody", async () => {
    open("/statistics", { empty: true });
    await screen.findByText("Nothing to review right now.");
  });

  it("offers nothing to somebody who only reads", async () => {
    open("/statistics", { readsOnly: true });
    await screen.findAllByTestId("finding");
    expect(screen.queryByRole("button", { name: /^(Dismiss|Create)/ })).toBeNull();
    expect(screen.getAllByRole("link", { name: /^Open page/ })).toHaveLength(2);
  });

  it("creates a page through Content's own step, titled with the search", async () => {
    open("/statistics");
    fireEvent.click(await screen.findByRole("button", { name: "Create page: interlibrary loan" }));
    const dialog = await screen.findByRole("dialog", { name: "New page for “interlibrary loan”" });
    fireEvent.click(await within(dialog).findByText("Landing page"));
    fireEvent.click(within(dialog).getByRole("button", { name: "Next" }));
    await waitFor(() => expect(within(screen.getByRole("dialog")).getByRole<HTMLInputElement>("textbox", { name: /Title/ }).value).toBe("interlibrary loan"));
  });

  it("keeps a finding's locale when creating its page, when the site has that locale", async () => {
    const madeId = "0195f3b0-0000-7000-8000-00000000ee11";
    const entry: Json = {
      id: madeId,
      type: "landingPage",
      locale: "nb",
      sys: {
        site: "main",
        version: null,
        revision: 1,
        status: "unpublished",
        title: "interlibrary loan",
        url: null,
        locales: ["en", "nb"],
        createdAt: "2026-11-29T10:00:00Z",
        updatedAt: "2026-11-29T10:00:00Z",
        publishedAt: null,
        firstPublishedAt: null,
        parent: null,
        leases: [],
      },
      fields: { title: "interlibrary loan", slug: "interlibrary-loan" },
    };
    const { host } = open("/statistics", {}, (inner) => (call) => {
      const path = new URL(call.path, "https://cms.example.com").pathname;
      if (path === `${BASE}/statistics/findings`) {
        const answer = inner(call) as { status: number; body: { items: Json[] } };
        return {
          status: answer.status,
          body: {
            ...(answer.body as { [key: string]: Json }),
            items: answer.body.items.map((finding) => (finding !== null && typeof finding === "object" && !Array.isArray(finding) && finding["id"] === "f1" ? { ...finding, locale: "nb" } : finding)),
          },
        };
      }
      if (path === `${BASE}/entries` && call.method === "POST") return { status: 201, body: { entry } };
      if (path === `${BASE}/entries/${madeId}` && call.method === "GET") return { status: 200, body: entry };
      return inner(call);
    });
    fireEvent.click(await screen.findByRole("button", { name: "Create page: interlibrary loan" }));
    const dialog = await screen.findByRole("dialog", { name: "New page for “interlibrary loan”" });
    fireEvent.click(await within(dialog).findByText("Landing page"));
    fireEvent.click(within(dialog).getByRole("button", { name: "Next" }));
    const step = await screen.findByTestId("create-step");
    fireEvent.click(await within(step).findByRole("radio", { name: "No parent (site root)" }));
    fireEvent.click(within(step).getByRole("button", { name: "Create" }));
    await waitFor(() =>
      expect(host.calls.find((c) => c.method === "POST" && c.path === `${BASE}/entries`)?.body).toMatchObject({
        type: "landingPage",
        site: "main",
        locale: "nb",
        target: "shared",
      }),
    );
  });

  it("shows what strangers typed as text", async () => {
    open("/statistics", { long: true });
    await screen.findAllByTestId("finding");
    expect(document.querySelector("main b, main img, main script")).toBeNull();
    expect(screen.getAllByText(/<b>interlibrary loan<\/b>/).length).toBeGreaterThan(0);
  });
});

describe("the redirect dialog", () => {
  const made: Handler = (call: Call) => (call.method === "POST" && call.path === `${BASE}/entries` ? { status: 201, body: { entry: { id: ids.board, type: "redirect", locale: null, sys: {}, fields: {} }, draft: null, changes: [], sideEffects: [], warnings: [] } } : undefined);

  it("makes an ordinary redirect to the suggested page, in the row's locale, and opens it", async () => {
    const { host } = open("/statistics", {}, (inner) => (call) => made(call) ?? inner(call));
    fireEvent.click(await screen.findByRole("button", { name: "Create redirect: /hours" }));
    const dialog = await screen.findByTestId("redirect-dialog");
    expect(within(dialog).getByTestId("redirect-from").textContent).toBe("/hours");
    expect(within(dialog).getByTestId("redirect-to").textContent).toContain("Opening hours");
    expect(await axeViolations()).toEqual([]);
    fireEvent.click(within(dialog).getByRole("button", { name: "Create redirect" }));
    await waitFor(() => expect(host.calls.some((c) => c.path.startsWith(`${BASE}/entries/${ids.board}`))).toBe(true));
    const create = host.calls.find((c) => c.method === "POST" && c.path === `${BASE}/entries`);
    expect(create?.body).toEqual({
      type: "redirect",
      site: "main",
      target: "shared",
      fields: { from: "/hours", to: { kind: "internal", ref: { id: ids.hours, type: "landingPage" }, anchor: null, query: null }, fromLocale: "en" },
    });
    expect(create?.idempotencyKey).toBeTruthy();
  });

  it("writes a counted address as a URL has it, so the redirect is from that one", () => {
    const { written } = JSON.parse(readFileSync(join(dirname(fileURLToPath(import.meta.url)), "../../../tests/fixtures/statistics/text.json"), "utf8")) as { written: { counted: string; written: string }[] };
    expect(written.map((c) => writtenPath(c.counted))).toEqual(written.map((c) => c.written));
  });

  it("encodes %, ?, # and * through the dialog, so the redirect is from the address counted", async () => {
    const counted = "/a?b#c*%41";
    const { host } = open("/statistics/missing", {}, (inner) => (call) => {
      const url = new URL(call.path, "https://cms.example.com");
      if (url.pathname === `${BASE}/entries` && call.method === "POST") {
        return { status: 201, body: { entry: { id: ids.board, type: "redirect", locale: null, sys: {}, fields: {} }, draft: null, changes: [], sideEffects: [], warnings: [] } };
      }
      if (url.pathname === `${BASE}/statistics/missing`) {
        return {
          status: 200,
          body: {
            site: "main",
            from: "2026-11-02",
            to: "2026-11-29",
            items: [{ path: counted, locale: "en", requests: 3, bots: [], resolves: false }],
            other: { requests: 0 },
            cursor: null,
          },
        };
      }
      return inner(call);
    });
    fireEvent.click(await screen.findByRole("button", { name: `Create redirect: ${counted}` }));
    const dialog = await screen.findByTestId("redirect-dialog");
    expect(within(dialog).getByTestId("redirect-from").textContent).toBe(counted);
    fireEvent.click(within(dialog).getByTestId("redirect-choose"));
    fireEvent.click(await within(await screen.findByTestId("entry-picker")).findByText("Garden talk in April"));
    await waitFor(() => expect(within(dialog).getByTestId("redirect-to").textContent).toContain("Garden talk in April"));
    fireEvent.click(within(dialog).getByRole("button", { name: "Create redirect" }));
    await waitFor(() => expect(host.calls.some((c) => c.method === "POST" && c.path === `${BASE}/entries`)).toBe(true));
    const create = host.calls.find((c) => c.method === "POST" && c.path === `${BASE}/entries`);
    expect((create?.body as { fields: { from: string } }).fields.from).toBe("/a%3Fb%23c%2A%2541");
  });

  it("asks for a page when the core suggests none, and shows its refusal", async () => {
    open("/statistics/missing", {}, (inner) => (call) =>
      call.method === "POST" && call.path === `${BASE}/entries` ? { status: 409, body: { code: "conflict", reason: "redirectExists", title: "Refused", status: 409, detail: "A redirect from /jobs exists already.", hint: null } } : inner(call),
    );
    fireEvent.click(await screen.findByRole("button", { name: "Create redirect: /jobs" }));
    const dialog = await screen.findByTestId("redirect-dialog");
    expect(within(dialog).queryByTestId("redirect-to")).toBeNull();
    expect(within(dialog).getByRole<HTMLButtonElement>("button", { name: "Create redirect" }).disabled).toBe(true);
    fireEvent.click(within(dialog).getByTestId("redirect-choose"));
    fireEvent.click(await within(await screen.findByTestId("entry-picker")).findByText("Garden talk in April"));
    await waitFor(() => expect(within(dialog).getByTestId("redirect-to").textContent).toContain("Garden talk in April"));
    fireEvent.click(within(dialog).getByRole("button", { name: "Create redirect" }));
    await within(dialog).findByText(/A redirect from \/jobs exists already/);
  });
});

describe("Pages", () => {
  it("filters and sorts by what is in the address, and keeps the period between tabs", async () => {
    const { host } = open("/statistics/pages?days=7");
    await screen.findByRole("table", { name: "Pages by views" });
    fireEvent.click(screen.getByRole("radio", { name: /Not updated in a year/ }));
    await waitFor(() => expect(within(screen.getByRole("table")).getAllByRole("row")).toHaveLength(3));
    fireEvent.click(within(screen.getByRole("table")).getByRole("button", { name: "AI fetches" }));
    await waitFor(() => expect(calls(host, "/statistics/pages").some((c) => /days=7/.test(c.path) && /filter=notUpdated/.test(c.path) && /sort=fetches/.test(c.path))).toBe(true));
    await waitFor(() => expect(screen.getByRole("columnheader", { name: "AI fetches" }).getAttribute("aria-sort")).toBe("descending"));
    expect(screen.getByRole("link", { name: "Searches" }).getAttribute("href")).toContain("days=7");
    expect(await axeViolations()).toEqual([]);
  });

  it("keeps its filters in the panel, with how many are set, and clears them all but the sort", async () => {
    const { router } = open("/statistics/pages?days=7&filter=notUpdated&sort=fetches");
    const panel = within(await screen.findByTestId("list-panel"));
    expect(panel.getByRole("heading", { name: "Pages" })).toBeTruthy();
    await waitFor(() => expect(panel.getByTestId("list-count").textContent).toBe("2 items"));
    expect(within(screen.getByRole("main")).queryByRole("radio")).toBeNull();
    expect(screen.getByTestId("stats-about").textContent).toMatch(/^.+, last 7 days$/);
    fireEvent.click(panel.getByRole("button", { name: "Clear filters" }));
    await waitFor(() => expect(router.state.location.search).toEqual({ sort: "fetches" }));
    expect(screen.getByTestId("stats-about").textContent).toMatch(/, last 28 days$/);
  });

  it("is a step under Statistics, which leads back to To do", async () => {
    open("/statistics/pages");
    expect(await screen.findByRole("heading", { level: 1, name: "Pages" })).toBeTruthy();
    const bar = within(screen.getByRole("navigation", { name: "Breadcrumb" }));
    expect(bar.getByRole("link", { name: "Statistics" }).getAttribute("href")).toBe("/admin/statistics");
    cleanup();
    open("/statistics");
    expect(await screen.findByRole("heading", { level: 1, name: "To do" })).toBeTruthy();
    expect(within(screen.getByRole("navigation", { name: "Breadcrumb" })).queryByRole("link")).toBeNull();
  });

  it("doesn't offer over 90 days what the core can't tell then", async () => {
    open("/statistics/pages?days=90");
    await screen.findByRole("table", { name: "Pages by views" });
    expect(screen.queryByRole("radio", { name: /Fewer views/ })).toBeNull();
  });

  it("opens a page's numbers in a sheet where there is no room beside the list", async () => {
    width = 600;
    open("/statistics/pages");
    fireEvent.click(await screen.findByRole("link", { name: "Contact" }));
    const sheet = await screen.findByRole("dialog", { name: "Contact" });
    await within(sheet).findByText("OAI-SearchBot");
    expect(await axeViolations()).toEqual([]);
    fireEvent.click(within(sheet).getByRole("button", { name: "Close page statistics" }));
    await waitFor(() => expect(screen.queryByRole("dialog")).toBeNull());
  });

  it("shows the first page's numbers beside the list where there is", async () => {
    width = 1000;
    open("/statistics/pages");
    const panel = await screen.findByTestId("stats-page-panel");
    await within(panel).findByText("Before update");
    expect(within(panel).getByText("After update")).toBeTruthy();
    expect(within(panel).getByText("Never fetched")).toBeTruthy();
    expect(within(panel).getByText("Requests served from a CDN cache aren't counted.")).toBeTruthy();
    expect(within(panel).getByText("141 clicks")).toBeTruthy();
    expect(screen.queryByRole("dialog")).toBeNull();
  });
});

describe("Searches, Missing pages and Sources", () => {
  it("opens a search to the pages people chose, the named one at once", async () => {
    open("/statistics/searches?filter=fewClicks&term=meeting%20room");
    const opened = await screen.findByTestId("stats-opened");
    expect(within(opened).getByRole("link", { name: "Home" })).toBeTruthy();
    const row = screen.getByRole("button", { name: "meeting room" });
    expect(row.getAttribute("aria-expanded")).toBe("true");
    fireEvent.click(row);
    await waitFor(() => expect(screen.queryByTestId("stats-opened")).toBeNull());
  });

  it("says how many searches it leaves out, and no result as None", async () => {
    open("/statistics/searches");
    await screen.findByText(/143 low-frequency searches aren't shown/);
    expect(screen.getAllByText("None")).toHaveLength(2);
    expect(await axeViolations()).toEqual([]);
  });

  it("doesn't say nothing was counted, when what was isn't listed", async () => {
    open("/statistics/searches", { unlisted: true });
    await screen.findByText("No searches met the minimum threshold to display");
    await screen.findByText(/143 low-frequency searches/);
    expect(screen.queryByText(/No data for this period|No traffic was recorded/)).toBeNull();
    cleanup();
    open("/statistics/missing", { unlisted: true });
    await screen.findByText("No URLs met the threshold to display");
    await screen.findByText(/312 additional requests/);
    expect(screen.queryByText(/No missing pages/)).toBeNull();
    cleanup();
    open("/statistics/searches", { empty: true });
    await screen.findByText("No data for this period");
  });

  it("keeps people and bots in lists of their own", async () => {
    const { host } = open("/statistics/missing");
    await screen.findByText("/summer-reading-2025");
    fireEvent.click(screen.getByRole("radio", { name: "AI and bots" }));
    await screen.findByText("GPTBot and OAI-SearchBot");
    expect(screen.queryByText("/summer-reading-2025")).toBeNull();
    expect(calls(host, "/statistics/missing").map((c) => /by=(\w+)/.exec(c.path)?.[1])).toEqual(["people", "bots"]);
    expect(await axeViolations()).toEqual([]);
  });

  it("says bots are counted by what they say they are", async () => {
    open("/statistics/sources");
    await screen.findByText("Grouped by self-reported user agent.");
    expect(screen.getByText("Minimum estimate — AI apps often omit referrers")).toBeTruthy();
    fireEvent.click(await screen.findByRole("button", { name: "Show 2 more" }));
    expect(screen.getByText("Other sites (grouped)")).toBeTruthy();
    expect(await axeViolations()).toEqual([]);
  });
});

/** Every statistics call after the first tab is drawn waits, until it is let go. */
function slowly(slow: (call: Call) => boolean): { around: (inner: Handler) => Handler; go: () => void } {
  let go = () => {};
  const waits = new Promise<void>((resolve) => (go = resolve));
  return {
    around: (inner) => async (call) => {
      if (slow(call)) await waits;
      return inner(call);
    },
    go,
  };
}

describe("another site or period, while its numbers are read", () => {
  const chooseSite = async (name: string) => {
    // On a list its filters have the panel's tab: the site is among the site's pages, one press away.
    const pages = document.querySelector<HTMLElement>(".list-panel-back");
    if (pages) fireEvent.click(pages);
    fireEvent.click(within(screen.getByTestId("site-switcher")).getByRole("button"));
    fireEvent.click(await screen.findByRole("option", { name: new RegExp(name) }));
  };
  const choosePeriod = async (name: string) => {
    fireEvent.click(screen.getByRole("button", { name: /Period/ }));
    fireEvent.click(await screen.findByRole("option", { name }));
  };

  /** What each tab shows of the first site. */
  const shows = [
    ["", "Most viewed"],
    ["/pages", "Contact"],
    ["/searches", "opening hours"],
    ["/missing", "/summer-reading-2025"],
    ["/sources", "Google"],
  ] as const;

  it.each(shows)("shows nothing of the site before at /statistics%s", async (tab, text) => {
    sessionStorage.setItem("aronia:site", "main");
    const { around, go } = slowly((call) => call.path.includes("/statistics/") && call.path.includes("site=events"));
    open(`/statistics${tab}`, { twoSites: true }, around);
    const onStage = within(await screen.findByRole("main"));
    await onStage.findByText(text);
    await chooseSite("Events");
    await waitFor(() => expect(onStage.queryByText(text)).toBeNull());
    go();
    await onStage.findByText(text);
  });

  it.each(shows.slice(1))("shows nothing of the period before at /statistics%s", async (tab, text) => {
    const { around, go } = slowly((call) => call.path.includes("/statistics/") && call.path.includes("days=7"));
    open(`/statistics${tab}`, {}, around);
    const onStage = within(await screen.findByRole("main"));
    await onStage.findByText(text);
    await choosePeriod("Last 7 days");
    await waitFor(() => expect(onStage.queryByText(text)).toBeNull());
    go();
    await onStage.findByText(text);
  });

  it("closes the rows that were open, and keeps them for another filter", async () => {
    open("/statistics/searches");
    fireEvent.click(await screen.findByRole("button", { name: "meeting room" }));
    await screen.findByTestId("stats-opened");
    fireEvent.click(screen.getByRole("radio", { name: "Low clicks" }));
    await waitFor(() => expect(screen.queryByRole("button", { name: "open sunday" })).toBeNull());
    expect(screen.getByTestId("stats-opened")).toBeTruthy();
    await choosePeriod("Last 7 days");
    await screen.findByRole("button", { name: "meeting room" });
    expect(screen.queryByTestId("stats-opened")).toBeNull();
  });

  it("leaves the page that was open on the other site", async () => {
    width = 1000;
    sessionStorage.setItem("aronia:site", "main");
    const { host } = open("/statistics/pages", { twoSites: true });
    fireEvent.click(await screen.findByRole("link", { name: "Contact" }));
    await waitFor(() => expect(within(screen.getByTestId("stats-page-panel")).getByRole("heading", { name: "Contact" })).toBeTruthy());
    await chooseSite("Events");
    await waitFor(() => expect(location.search).not.toContain("entry="));
    await waitFor(() => expect(within(screen.getByTestId("stats-page-panel")).getByRole("heading", { name: "Opening hours" })).toBeTruthy());
    expect(calls(host, `/statistics/entries/${ids.contact}`).filter((c) => c.path.includes("site=events"))).toEqual([]);
  });

  it.each([
    ["entry", `/statistics/pages?days=7&entry=${ids.contact}&locale=en`],
    ["term", "/statistics/searches?days=7&term=meeting%20room"],
  ] as const)("drops the site's %s after going through All sites to another site", async (key, path) => {
    sessionStorage.setItem("aronia:site", "main");
    const { router } = open(path, { twoSites: true });
    await screen.findByTestId("site-switcher");
    await chooseSite("All sites");
    await screen.findByTestId("stats-sites");
    await chooseSite("Events");
    await waitFor(() => expect(router.state.location.search).not.toHaveProperty(key));
    expect(router.state.location.search).toMatchObject({ days: 7 });
  });

  it.each([
    ["entry", `/statistics/pages?days=7&entry=${ids.contact}&locale=en`],
    ["term", "/statistics/searches?days=7&term=meeting%20room"],
  ] as const)("keeps the site's %s when All sites leads back to the same site", async (key, path) => {
    sessionStorage.setItem("aronia:site", "main");
    const { router } = open(path, { twoSites: true });
    await screen.findByTestId("site-switcher");
    await chooseSite("All sites");
    await screen.findByTestId("stats-sites");
    await chooseSite("Library");
    await waitFor(() => expect(router.state.location.search).toHaveProperty(key));
    expect(router.state.location.search).toMatchObject({ days: 7 });
  });
});

describe("a grant that doesn't reach the whole site", () => {
  it("has To do without the site's numbers, and Pages", async () => {
    const { host } = open("/statistics", { limited: true });
    expect(await screen.findAllByTestId("finding")).toHaveLength(2);
    expect(await tabs()).toEqual(["To do", "Pages"]);
    expect(screen.queryByRole("heading", { name: "Views" })).toBeNull();
    expect(calls(host, "/statistics/site")).toEqual([]);
  });

  it("offers more when a part of the list held nothing to see", async () => {
    open("/statistics/pages", { limited: true, reach: true });
    await screen.findByText(/Click Show more to load more/);
    expect(screen.getByRole("radio", { name: "All pages" })).toBeTruthy();
    fireEvent.click(screen.getByRole("button", { name: "Show more" }));
    await screen.findByRole("link", { name: "Opening hours" });
  });

  it.each(["searches", "missing", "sources"])("shows the core's refusal at %s, once", async (tab) => {
    open(`/statistics/${tab}`, { limited: true });
    await waitFor(() => expect(screen.getAllByText(/needs 'statistics.read' on all of the site/)).toHaveLength(1));
  });
});

describe("the states", () => {
  it("says what is left to do where nothing was ever counted", async () => {
    open("/statistics", { neverCounted: true });
    const steps = await screen.findByTestId("stats-setup");
    expect(steps.textContent).toContain("ARONIA_STATISTICS_TOKEN");
    expect(within(steps).getByRole("link").getAttribute("href")).toBe("https://getaronia.com/docs/how-to/statistics");
    expect(screen.queryByRole("navigation", { name: "Statistics sections" })).toBeNull();
  });

  it.each([
    ["disabled", "Statistics collection is disabled"],
    ["restored", "Statistics paused (restored mode)"],
  ] as const)("says a host is %s, over what is stored", async (off, title) => {
    open("/statistics", { off });
    expect((await screen.findByTestId("stats-off")).textContent).toContain(title);
    expect(screen.getAllByTestId("finding").length).toBeGreaterThan(0);
  });

  it("says a part is switched off, in its own tab", async () => {
    open("/statistics/searches", { partsOff: ["search"] });
    await screen.findByTestId("stats-off-search");
  });

  it("says since when, and that it is too early to compare, where counting began within the period", async () => {
    open("/statistics", { since: 9 });
    expect((await screen.findAllByText(/^Tracking since/)).length).toBe(2);
    expect(screen.getAllByText("Too early to compare")).toHaveLength(2);
    expect(screen.queryByText("New")).toBeNull();
  });

  // The library's news story has views, and had none in the days before.
  it.each([
    ["New", "all the days before were counted", {}],
    ["Too early to compare", "counting began within the period", { since: 9 }],
    ["Too early to compare", "counting began within the days before", { since: 40 }],
  ] as const)("says %s in Pages where %s", async (said, _, options) => {
    open("/statistics/pages", options);
    const row = (await screen.findByRole("link", { name: "New reading room opens" })).closest("tr")!;
    expect(await within(row).findByText(said)).toBeTruthy();
    expect(within(row).queryAllByText(/^New$|^Too early/)).toHaveLength(1);
  });

  it("doesn't call a page new before it knows when counting began", async () => {
    let answer = () => {};
    const waits = new Promise<void>((resolve) => (answer = resolve));
    open("/statistics/pages", {}, (inner) => async (call) => {
      if (call.path.includes("/statistics/findings")) await waits;
      return inner(call);
    });
    const row = (await screen.findByRole("link", { name: "New reading room opens" })).closest("tr")!;
    expect(within(row).queryByText(/^New$|^Too early/)).toBeNull();
    answer();
    await within(row).findByText("New");
  });

  it("names no front end's component in what is left to do", async () => {
    open("/statistics", { neverCounted: true });
    const steps = await screen.findByTestId("stats-setup");
    expect(steps.textContent).toContain("Add the statistics component to your site's pages");
    expect(steps.textContent).not.toMatch(/<\w+/);
  });

  it("asks for a site under All sites, and goes on with the one chosen", async () => {
    const { host } = open("/statistics", { twoSites: true });
    const list = await screen.findByTestId("stats-sites");
    expect(calls(host, "/statistics")).toEqual([]);
    fireEvent.click(within(list).getByRole("button", { name: /Library/ }));
    await screen.findAllByTestId("finding");
    expect(calls(host, "/statistics/findings")[0]?.path).toContain("site=main");
  });

  it("speaks Norwegian", async () => {
    renderAt("/statistics", fakeHost(statisticsHost()), { browserLanguages: ["nb"] });
    expect((await screen.findByTestId("stats-count")).textContent).toBe("6 funn fra de siste 28 dagene.");
  });
});

describe("a chart", () => {
  it("is read a day at a time with the arrow keys, and as a table", async () => {
    open("/statistics");
    const chart = await screen.findByRole("application", { name: /^Daily views/ });
    const box = chart.closest<HTMLElement>("[data-testid=chart]")!;
    const said = () => within(box).getByRole("status").textContent ?? "";
    expect(said()).toBe("");
    fireEvent.keyDown(chart, { key: "ArrowRight" });
    const last = said();
    expect(last).toMatch(/: \d+ views/);
    fireEvent.keyDown(chart, { key: "ArrowLeft" });
    expect(said()).not.toBe(last);
    fireEvent.keyDown(chart, { key: "Home" });
    const first = said();
    fireEvent.keyDown(chart, { key: "ArrowLeft" });
    expect(said()).toBe(first);
    fireEvent.keyDown(chart, { key: "End" });
    expect(said()).toBe(last);
    // The browser's own, with a modifier: back, a word, a workspace.
    for (const held of ["altKey", "ctrlKey", "metaKey", "shiftKey"]) {
      expect(fireEvent.keyDown(chart, { key: "ArrowLeft", [held]: true })).toBe(true);
      expect(said()).toBe(last);
    }
    expect(fireEvent.keyDown(chart, { key: "ArrowRight" })).toBe(false);
    fireEvent.click(within(box).getByRole("button", { name: /Show as table/ }));
    expect(within(within(box).getByRole("table")).getAllByRole("row")).toHaveLength(29);
    expect(box.querySelector("svg")).toBeNull();
  });

  it("names the days the page was published", async () => {
    width = 1000;
    open("/statistics/pages");
    const panel = await screen.findByTestId("stats-page-panel");
    fireEvent.click(await within(panel).findByRole("button", { name: /Show as table/ }));
    expect(within(within(panel).getByRole("table")).getAllByText("Published")).toHaveLength(2);
  });
});

describe("elsewhere in the admin", () => {
  it("shows the first four findings in Today, and nothing when the host doesn't count", async () => {
    open("/");
    const list = await screen.findByTestId("today-findings");
    expect(within(list).getAllByRole("listitem")).toHaveLength(4);
    // Each leads to where it is answered: a search to Searches, an address to Missing pages, a page to itself.
    for (const link of within(list).getAllByRole("link")) expect(link.getAttribute("href")).toMatch(/\/admin\/(statistics\/(searches|missing)|entries\/)/);
    cleanup();
    const { host } = open("/", { off: "disabled" });
    await screen.findByRole("link", { name: /April program/ });
    await waitFor(() => expect(calls(host, "/statistics/findings")).toHaveLength(1));
    expect(screen.queryByTestId("today-findings")).toBeNull();
  });

  it("asks each site the person reads for Today under All sites, and says whose a finding is", async () => {
    const { host } = open("/", { twoSites: true });
    const list = await screen.findByTestId("today-findings");
    await waitFor(() => expect(calls(host, "/statistics/findings").map((c) => /site=(\w+)/.exec(c.path)?.[1])).toEqual(["main", "events"]));
    await waitFor(() => expect(within(list).getAllByText("Events").length).toBeGreaterThan(0));
    expect(within(list).getAllByRole("listitem")).toHaveLength(4);
  });

  const deleting = async (options: StatisticsOptions) => {
    const result = open("/content", options, (inner) => (call) =>
      call.path.includes("/delete") ? { status: 200, headers: { "aronia-confirm-token": "ct" }, body: { entry: { id: ids.home, type: "landingPage", locale: "en", sys: { title: "Home" }, fields: {} }, draft: null, changes: [], sideEffects: [], warnings: [], links: { preview: null, admin: null, live: null }, undo: null } } : inner(call),
    );
    fireEvent.click(await within(await screen.findByTestId("content-tree")).findByRole("button", { name: "Actions for Home" }));
    fireEvent.click(await screen.findByRole("menuitem", { name: /Delete/ }));
    return { ...result, dialog: await screen.findByRole("alertdialog") };
  };

  it("says how much a page was used before it is deleted", async () => {
    const { dialog } = await deleting({});
    expect((await within(dialog).findByTestId("entry-action-use")).textContent).toBe("1,960 views and 204 fetches by AI in the last 28 days.");
  });

  it.each(["fails", "hangs"] as const)("never holds a delete up when reading that %s", async (entry) => {
    const { dialog, host } = await deleting({ entry });
    const button = within(dialog).getByRole<HTMLButtonElement>("button", { name: /Delete/ });
    await waitFor(() => expect(button.disabled).toBe(false));
    expect(within(dialog).queryByTestId("entry-action-use")).toBeNull();
    fireEvent.click(button);
    await waitFor(() => expect(host.calls.some((c) => c.method === "POST" && c.path.includes("/delete") && !c.path.includes("dryRun"))).toBe(true));
    await act(async () => {});
  });
});
