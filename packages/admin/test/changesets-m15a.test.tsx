// M15-A: a changeset under review is managed there (entries added and removed, review requested, scheduled in a named time zone,
// published after a dry run with its confirm token, abandoned), the editor publishes the shared draft (or requests a
// review where publishing needs approval), and entries that exist only as a shared draft are marked in a changeset's
// view with Add to changeset. The admin holds no rules: these check what it sends and what it shows of the answers.
import { cleanup, fireEvent, render, screen, waitFor, within } from "@testing-library/react";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { browserZone, formatInZone, formatShortInZone, zonedInstant, zoneLabel } from "../src/pages/changeset/zones.js";
import { sourcesFor } from "../src/pages/changeset/ChangesetEntries.js";
import { publishesDirectly, topField } from "../src/editor/PublishEntry.js";
import { changesetOffers } from "../src/model/review.js";
import { accessOf, axeViolations, fakeHost, problem, renderAt, type Answer, type Call, type Json } from "./harness.js";

// Wide enough for the panel beside the page.
beforeEach(() => (window as unknown as { happyDOM: { setViewport(v: { width: number; height: number }): void } }).happyDOM.setViewport({ width: 1440, height: 900 }));
afterEach(() => {
  cleanup();
  sessionStorage.clear();
});

const BASE = "/api/authoring/v1";
const CS = "0195f3b0-1a2b-7c3d-8e4f-5a6b7c8d9e51";
const NEW = "0195f3b0-1a2b-7c3d-8e4f-5a6b7c8d9e52";
const E1 = "0195f3b0-1a2b-7c3d-8e4f-5a6b7c8d9e61";
const E2 = "0195f3b0-1a2b-7c3d-8e4f-5a6b7c8d9e62";
const E3 = "0195f3b0-1a2b-7c3d-8e4f-5a6b7c8d9e63";
const pathOf = (call: Call) => new URL(call.path, "https://cms.example.com").pathname;
const isDry = (call: Call) => new URL(call.path, "https://cms.example.com").searchParams.get("dryRun") === "true";

const manifest: Json = {
  types: [
    {
      key: "article",
      name: "Article",
      label: "Article",
      kind: "page",
      localized: true,
      titleField: "heading",
      fields: [
        { key: "slug", kind: "slug", builtIn: true, required: true, localized: true, nullable: false },
        { key: "heading", kind: "text", label: "Heading", required: true, localized: true },
        { key: "summary", kind: "text", label: "Summary", localized: true, nullable: true },
      ],
    },
  ],
};

const operations = [
  "access.mine",
  "changesets.get",
  "changesets.list",
  "changesets.create",
  "changesets.update",
  "changesets.addEntry",
  "changesets.removeEntry",
  "changesets.requestReview",
  "changesets.schedule",
  "changesets.unschedule",
  "changesets.publish",
  "changesets.abandon",
  "changesets.approve",
  "changesets.reject",
  "entries.find",
  "entries.search",
  "entries.get",
  "entries.update",
  "entries.publish",
  "drafts.lease",
  "schema.get",
  "sites.list",
];

const review = (): Json => ({ requested: null, approvals: [], rejected: null, approved: false, approvalStale: false, approvalPath: `/admin/changesets/${CS}`, history: [], authors: [] });

function view(state: string, extra: { [key: string]: Json } = {}): Json {
  return {
    id: CS,
    title: "Spring campaign",
    description: "New pages for spring.",
    kind: "named",
    state,
    owner: { kind: "user", id: "ola@example.com", client: null, name: "Ola Nordmann" },
    publishAt: null,
    version: 4,
    contentHash: "sha256:one",
    createdAt: "2026-11-29T08:00:00Z",
    updatedAt: "2026-11-29T09:00:00Z",
    publishedAt: null,
    failure: null,
    entries: [
      { id: E1, type: "article", title: "Planning a spring garden", created: false, parts: [{ locale: "en", revision: 3, changedFields: ["heading", "summary"], conflicts: [{ field: "heading" }] }], changes: [] },
      { id: E2, type: "article", title: "Bulbs for autumn", created: true, parts: [{ locale: "en", revision: 1, changedFields: ["heading"], conflicts: [] }], changes: [{ kind: "create", locale: null }] },
    ],
    conflicts: 1,
    review: review(),
    ...extra,
  };
}

/** What a changeset's diff says of the entries changesets.get lists: each changed field, from nothing to a word. */
function diffOf(changeset: Json): Json {
  type Listed = { id: string; type: string; title: string; created: boolean; parts: { locale: string; changedFields: string[]; conflicts: Json[] }[]; changes: { kind: string; locale: null }[] };
  const { state, contentHash, entries: listed } = changeset as unknown as { state: string; contentHash: string; entries: Listed[] };
  const entries = listed.map((e) => ({
    entry: e.id, type: e.type, title: e.title, created: e.created, visibility: null,
    parts: e.parts.map((p) => ({ locale: p.locale, changes: p.changedFields.map((path) => ({ path, before: null, after: "New", component: null })), conflicts: p.conflicts })),
    changes: e.changes.filter((c) => c.kind !== "create"),
  }));
  return { changeset: CS, contentHash, state, review: review(), total: entries.length, next: null, entries } as unknown as Json;
}

/** A host with one changeset in `state`; `more` answers first. */
function host(state = "open", more?: (call: Call) => Answer | undefined | Promise<Answer>, access: { [key: string]: Json } = {}) {
  return fakeHost(async (call) => {
    const answer = await more?.(call);
    if (answer) return answer;
    const path = pathOf(call);
    if (path === `${BASE}/access`) return { status: 200, body: accessOf({ operations, ...access }) };
    if (path === `${BASE}/schema`) return { status: 200, body: { hash: "h", applied: true, appliedHash: "h", manifest } };
    if (path === `${BASE}/changesets/${CS}` && call.method === "GET") return { status: 200, body: view(state) };
    if (path === `${BASE}/changesets/${CS}/diff`) return { status: 200, body: diffOf((await more?.({ ...call, path: `${BASE}/changesets/${CS}` }))?.body ?? view(state)) };
    if (path === `${BASE}/changesets/${CS}/validate`) return { status: 200, body: { valid: true, problem: null, contentHash: "sha256:one" } };
    if (path === `${BASE}/changesets/${CS}/compare`) return { status: 200, body: { changeset: CS, state, publishedAt: "2026-11-30T09:00:00Z", publishedBy: { kind: "user", id: "ola@example.com", client: null, name: "Ola Nordmann" }, total: 0, next: null, entries: [] } };
    return undefined;
  });
}

describe("dates and times in a named time zone", () => {
  it("names the instant a wall-clock time means in a zone, across clock changes", () => {
    expect(zonedInstant("2026-12-08", "09:00", "Europe/Oslo")?.toISOString()).toBe("2026-12-08T08:00:00.000Z");
    expect(zonedInstant("2026-12-08", "09:00", "America/New_York")?.toISOString()).toBe("2026-12-08T14:00:00.000Z");
    expect(zonedInstant("2026-07-01", "09:00", "Europe/Oslo")?.toISOString()).toBe("2026-07-01T07:00:00.000Z");
    // The hour skipped in spring moves forward by the gap; the hour repeated in autumn names the first.
    expect(zonedInstant("2026-03-29", "02:30", "Europe/Oslo")?.toISOString()).toBe("2026-03-29T01:30:00.000Z");
    expect(zonedInstant("2026-10-25", "02:30", "Europe/Oslo")?.toISOString()).toBe("2026-10-25T00:30:00.000Z");
    expect(zonedInstant("2026-12-08", "9:00", "Europe/Oslo")).toBeNull();
    expect(zonedInstant("2026-12-08", "09:00", "Not/AZone")).toBeNull();
    expect(formatInZone("2026-12-08T08:00:00Z", "Europe/Oslo", "en")).toContain("09:00");
    expect(browserZone().length).toBeGreaterThan(0);
  });

  it("says a moment shortly for a phone's bar, with the year where it isn't this one", () => {
    vi.useFakeTimers({ now: new Date("2026-12-01T12:00:00Z"), toFake: ["Date"] });
    try {
      expect(formatShortInZone("2026-12-30T02:05:00Z", "Europe/Oslo", "en")).toBe("30\u00a0Dec,\u00a003:05");
      expect(formatShortInZone("2026-12-31T23:30:00Z", "Europe/Oslo", "en")).toContain("2027");
    } finally {
      vi.useRealTimers();
    }
  });

  it("names a zone by its place and its offset on the day, keeping the IANA name as the value", () => {
    expect(zoneLabel("Europe/Oslo", "en", Date.parse("2026-12-08T12:00:00Z"))).toBe("Oslo (GMT+1)");
    expect(zoneLabel("Europe/Oslo", "nb", Date.parse("2026-07-01T12:00:00Z"))).toBe("Oslo (GMT+2)");
    expect(zoneLabel("America/Argentina/Buenos_Aires", "en", Date.parse("2026-12-08T12:00:00Z"))).toBe("Buenos Aires (GMT-3)");
    expect(zoneLabel("UTC", "en")).toBe("UTC");
  });

  it("offers what the state and access allow, and the ways an entry can come in", () => {
    const all = () => true;
    expect(changesetOffers("open", all)).toMatchObject({ requestReview: true, schedule: true, publish: true, unschedule: false, abandon: true, addEntry: true });
    expect(changesetOffers("in_review", all)).toMatchObject({ requestReview: false, publish: true });
    expect(changesetOffers("scheduled", all)).toMatchObject({ unschedule: true, publish: false, schedule: false, edit: false, abandon: false });
    expect(changesetOffers("published", all)).toMatchObject({ unschedule: false, publish: false, workIn: false });
    expect(changesetOffers("open", (op) => op !== "changesets.publish").publish).toBe(false);
    // A limited grant's answer for changesets.update comes from the core (mayRename); without it access.mine decides.
    expect(changesetOffers("open", all, false).edit).toBe(false);
    expect(changesetOffers("open", () => false, true).edit).toBe(true);
    expect(changesetOffers("open", all, null).edit).toBe(true);
    expect(sourcesFor("unpublished")).toEqual(["shared", "move"]);
    expect(sourcesFor("changed")).toEqual(["shared", "move", "published"]);
    expect(sourcesFor("published")).toEqual(["published"]);
    expect(topField("sections[k:7Hq2].headline")).toBe("sections");
    expect(topField("sections#order")).toBe("sections");
    expect(topField("heading")).toBe("heading");
    const access = accessOf({ publishDirectly: true, sites: [{ site: "main", types: [{ type: "article", permissions: [], publishDirectly: false, publishApproval: "required", readOnlyFields: [] }] }] });
    expect(publishesDirectly(access as never, "main", "article")).toBe(false);
    expect(publishesDirectly(access as never, "main", "author")).toBe(true);
    // An entry outside any site: its own row in access.mine's unsited list, not the sites'.
    expect(publishesDirectly(access as never, null, "article")).toBe(true);
    const unsited = accessOf({ publishDirectly: true, sites: [], unsited: [{ type: "author", permissions: [], publishDirectly: false, publishApproval: "required", readOnlyFields: [] }] });
    expect(publishesDirectly(unsited as never, null, "author")).toBe(false);
    expect(publishesDirectly(unsited as never, null, "tag")).toBe(true);
    expect(publishesDirectly(undefined, "main", "article")).toBe(true);
  });
});

/** Does something of the bar's: its button, or the item in the "…" menu. */
async function act(testId: string) {
  await screen.findByTestId("review-panel");
  const button = screen.queryByTestId(testId);
  if (button === null) fireEvent.click(await screen.findByTestId("review-more"));
  const item = await screen.findByTestId(testId);
  await waitFor(() => expect(item.hasAttribute("disabled")).toBe(false));
  fireEvent.click(item);
}
/** Selects an entry in the panel; its row, with its body open. */
async function select(title: string) {
  const rail = await screen.findByTestId("compare-rail");
  const pick = within(rail).getAllByTestId("compare-entry-pick").find((b) => b.textContent!.includes(title))!;
  fireEvent.click(pick);
  await waitFor(() => expect(pick.getAttribute("aria-current")).toBe("true"));
  return pick.closest<HTMLElement>("li")!;
}

describe("a request under review", () => {
  it("lists its entries with the fields they change, links conflicts to the editor, and passes axe", async () => {
    renderAt(`/admin/changesets/${CS}`, host());
    const list = await screen.findByTestId("compare-rail");
    const rows = within(list).getAllByTestId("compare-entry");
    expect(rows.map((r) => r.dataset["entry"])).toEqual([E1, E2]);
    expect(within(rows[1]!).getByText("New entry")).toBeTruthy();
    // The entry that isn't selected says what it changes in a line.
    expect(within(rows[1]!).getByText(/Heading in English/)).toBeTruthy();
    expect(within(rows[0]!).getByTestId("entry-conflict").getAttribute("href")).toBe(`/admin/entries/${E1}?changeset=${CS}&locale=en&mode=edit&field=heading`);
    // By name among what stops it, where the bar's main action leads.
    const conflicts = screen.getByTestId("changeset-conflicts");
    expect(conflicts.textContent).toContain("1 field has a conflict");
    expect(within(conflicts).getByRole("link", { name: "Planning a spring garden" }).getAttribute("href")).toBe(`/admin/entries/${E1}?changeset=${CS}&locale=en&mode=edit&field=heading`);
    fireEvent.click(screen.getByTestId("review-fix"));
    await waitFor(() => expect(document.activeElement?.id).toBe("review-problems"));
    expect(await axeViolations()).toEqual([]);
  });

  it("shows an entry's changes in full on the stage where it has no page, under their language", async () => {
    const changed: Json = { entry: E1, type: "article", title: "Planning a spring garden", created: false, parts: [{ locale: "en", changes: [{ path: "heading", before: "Planning a garden", after: "Planning a spring garden", component: null }], conflicts: [{ field: "heading" }] }], changes: [], visibility: null };
    renderAt(
      `/admin/changesets/${CS}`,
      host("open", (call) =>
        pathOf(call) === `${BASE}/changesets/${CS}/diff` ? { status: 200, body: { changeset: CS, contentHash: "sha256:one", state: "open", review: review(), total: 2, next: null, entries: [changed, { entry: E2, type: "article", title: "Bulbs for autumn", created: true, parts: [], changes: [], visibility: null }] } } : undefined,
      ),
    );
    const text = await screen.findByTestId("compare-diff");
    expect(within(text).getByRole("heading", { level: 2 }).textContent).toBe("Planning a spring garden");
    expect(await within(text).findByText("Planning a garden")).toBeTruthy();
    expect(within(text).getAllByRole("heading", { level: 3 }).map((h) => h.textContent)).toContain("English");
    const tick = within(screen.getByTestId("compare-rail")).getByRole("checkbox", { name: "Reviewed: Planning a spring garden" }) as HTMLInputElement;
    expect(tick.checked).toBe(false);
    fireEvent.click(tick);
    await waitFor(() => expect(tick.checked).toBe(true));
    // The second changes no field.
    await select("Bulbs for autumn");
    expect(within(await screen.findByTestId("compare-diff")).getByText("No field changes.")).toBeTruthy();
    expect(await axeViolations()).toEqual([]);
  });

  it("publishes after a dry run, with the dry run's confirm token and the content hash it showed", async () => {
    const fake = host("open", (call) => {
      if (pathOf(call) !== `${BASE}/changesets/${CS}/publish`) return undefined;
      const body = { changeset: view("published") as { [key: string]: Json }, dryRun: isDry(call), warnings: [], entries: [{ entry: E1, type: "article", published: [{ locale: "en", version: "v", number: 2 }], unpublished: [], lifecycle: "live", routes: [{ site: "main", locale: "en", path: "/garden" }] }] };
      return { status: 200, body, ...(isDry(call) ? { headers: { "aronia-confirm-token": "tok-publish" } } : {}) };
    });
    renderAt(`/admin/changesets/${CS}`, fake);
    await act("manage-publish");
    const dialog = await screen.findByTestId("publish-changeset");
    await within(dialog).findByText("/garden");
    expect(within(dialog).getByText("Planning a spring garden")).toBeTruthy();
    const dry = fake.calls.find((c) => pathOf(c) === `${BASE}/changesets/${CS}/publish` && isDry(c))!;
    expect(dry.body).toEqual({ contentHash: "sha256:one" });
    fireEvent.click(within(dialog).getByTestId("publish-confirm"));
    await waitFor(() => expect(fake.calls.some((c) => pathOf(c) === `${BASE}/changesets/${CS}/publish` && !isDry(c))).toBe(true));
    const real = fake.calls.find((c) => pathOf(c) === `${BASE}/changesets/${CS}/publish` && !isDry(c))!;
    expect(real.confirmToken).toBe("tok-publish");
    expect(real.body).toEqual({ contentHash: "sha256:one" });
    expect(await screen.findByText("Published.")).toBeTruthy();
  });

  it("rechecks after adding a missing language to a target and keeps the notice", async () => {
    let added = false;
    const missing = problem(422, "validation", "targetLanguageMissing", "The entry can't be published", "Add the language to the referenced entry with entries.addLocale.", {
      fix: { operation: "entries.addLocale", input: { entry: E2, locale: "nb" } },
      errors: [{ pointer: "/fields/form", code: "targetLanguageMissing", message: "no nb", entry: E1, locale: "nb", target: E2 }],
    });
    const fake = host("open", (call) => {
      const path = pathOf(call);
      if (path === `${BASE}/access`) return { status: 200, body: accessOf({ operations: [...operations, "entries.addLocale"] }) };
      if (path === `${BASE}/entries/${E1}`) return { status: 200, body: { id: E1, type: "article", locale: "en", sys: { site: "main", title: "Planning a spring garden", locales: ["en", "nb"] }, fields: {} } };
      if (path === `${BASE}/entries/${E2}`) return { status: 200, body: { id: E2, type: "article", locale: "en", sys: { site: "main", title: "Bulbs for autumn", locales: ["en"] }, fields: {} } };
      if (path === `${BASE}/entries/${E2}/locales` && call.method === "POST") {
        added = true;
        return { status: 201, body: { entry: { id: E2, type: "article", locale: "en", sys: { site: "main", title: "Bulbs for autumn", locales: ["en", "nb"] }, fields: {} } } };
      }
      if (path === `${BASE}/changesets/${CS}/publish`) {
        if (!added) return missing;
        return { status: 200, headers: isDry(call) ? { "aronia-confirm-token": "tok-publish" } : {}, body: { changeset: view("open", { conflicts: 0 }), dryRun: isDry(call), warnings: [], entries: [] } };
      }
      return undefined;
    });
    renderAt(`/admin/changesets/${CS}`, fake);
    await act("manage-publish");
    const dialog = await screen.findByTestId("publish-changeset");
    fireEvent.click(await within(dialog).findByRole("button", { name: "Add Norwegian Bokmål to Bulbs for autumn" }));
    const notice = await within(dialog).findByTestId(`language-added-${E2}-nb`);
    await waitFor(() => expect(fake.calls.filter((c) => pathOf(c) === `${BASE}/changesets/${CS}/publish` && isDry(c)).length).toBeGreaterThanOrEqual(2));
    await waitFor(() => expect(within(dialog).queryByText("Bulbs for autumn has no text in Norwegian Bokmål yet.")).toBeNull());
    expect(within(dialog).getByTestId(`language-added-${E2}-nb`)).toBe(notice);
  });

  it("says it is published, with the way to the page, however long the published changeset takes to read", async () => {
    let published = false;
    const fake = host("open", async (call) => {
      const path = pathOf(call);
      const after = { ...(view("published") as { [key: string]: Json }), contentHash: "sha256:published" };
      if (path === `${BASE}/changesets/${CS}/publish`) {
        published ||= !isDry(call);
        const body = { changeset: after, dryRun: isDry(call), warnings: [], entries: [{ entry: E1, type: "article", published: [{ locale: "en", version: "v", number: 2 }], unpublished: [], lifecycle: "live", routes: [{ site: "main", locale: "en", path: "/garden" }] }] };
        return { status: 200, body, ...(isDry(call) ? { headers: { "aronia-confirm-token": "tok-publish" } } : {}) };
      }
      if (path === "/api/authoring/v1/sites") return { status: 200, body: { items: [{ id: "main", locales: ["en", "nb"], defaultLocale: "en", urlStrategy: "localePrefixExceptDefault", origin: "https://www.example.com", aliases: [], indexable: false }] } };
      if (published && path === `${BASE}/changesets/${CS}`) return { status: 200, body: after };
      if (published && path.endsWith("/diff")) await new Promise((r) => setTimeout(r, 100));
      if (published && path.endsWith("/compare")) await new Promise((r) => setTimeout(r, 300));
      return undefined;
    });
    renderAt(`/admin/changesets/${CS}`, fake);
    await act("manage-publish");
    fireEvent.click(await within(await screen.findByTestId("publish-changeset")).findByTestId("publish-confirm"));
    await screen.findByText("Published.", {}, { timeout: 4000 });
    await new Promise((r) => setTimeout(r, 500));
    expect(screen.getByText("Published.")).toBeTruthy();
    expect(screen.getByTestId("review-on-site").getAttribute("href")).toBe("https://www.example.com/garden");
  });

  it("offers asking for an approval beside Publish, and in the publish dialog when the core wants one", async () => {
    const fake = host("open", (call) => {
      if (pathOf(call) === `${BASE}/changesets/${CS}` && call.method === "GET") return { status: 200, body: view("open", { conflicts: 0 }) };
      if (pathOf(call) === `${BASE}/changesets/${CS}/publish`) return problem(403, "refused", "approvalRequired", "This changeset needs an approval before it publishes.", "Request a review.");
      if (pathOf(call) === `${BASE}/changesets/${CS}/request-review`) return { status: 200, body: view("in_review") };
      return undefined;
    });
    renderAt(`/admin/changesets/${CS}`, fake);
    await act("manage-publish");
    const publish = await screen.findByTestId("publish-changeset");
    expect((await within(publish).findByTestId("publish-approval")).getAttribute("data-reason")).toBe("approvalRequired");
    expect(within(publish).getByTestId("publish-approval").textContent).not.toContain("This changeset needs");
    expect(within(publish).getByTestId("publish-request-review")).toBeTruthy();
    fireEvent.click(within(publish).getByRole("button", { name: "Close" }));
    await waitFor(() => expect(screen.queryByRole("dialog")).toBeNull());
    fireEvent.click(screen.getByTestId("manage-request-review"));
    fireEvent.click(within(await screen.findByRole("dialog")).getByRole("button", { name: "Ask for approval" }));
    expect((await screen.findByTestId("compare-done")).textContent).toBe("Approval asked for.");
    expect(fake.calls.find((c) => pathOf(c) === `${BASE}/changesets/${CS}/request-review`)!.body).toEqual({ version: 4 });
  });

  it("schedules a date and time in a named zone after a dry run, shows it in the browser's zone too, and shows a refusal", async () => {
    let refuse = true;
    const fake = host("open", (call) => {
      if (pathOf(call) !== `${BASE}/changesets/${CS}/schedule`) return undefined;
      if (refuse) return problem(409, "validation", "breaksScheduled", "Another scheduled changeset publishes first and this one would break it.", "Schedule it after that one.");
      return { status: 200, body: view("scheduled", { publishAt: "2026-12-08T14:00:00Z" }), ...(isDry(call) ? { headers: { "aronia-confirm-token": "tok-schedule" } } : {}) };
    });
    renderAt(`/admin/changesets/${CS}`, fake);
    await act("manage-schedule");
    const dialog = await screen.findByTestId("schedule-dialog");
    const zoneSelect = within(dialog).getByTestId("schedule-zone") as HTMLSelectElement;
    expect([...zoneSelect.options].find((o) => o.value === "America/New_York")?.textContent).toMatch(/^New York \(GMT-[45]\)$/);
    fireEvent.change(zoneSelect, { target: { value: "America/New_York" } });
    fireEvent.change(within(dialog).getByTestId("schedule-date"), { target: { value: "2026-12-08" } });
    fireEvent.change(within(dialog).getByTestId("schedule-time"), { target: { value: "09:00" } });
    expect(await within(dialog).findByText(/couldn't be published after this change/)).toBeTruthy();
    expect(within(dialog).getByTestId("schedule-when").textContent).toContain("09:00");
    if (browserZone() !== "America/New_York") expect(within(dialog).getByTestId("schedule-when-own")).toBeTruthy();
    expect((within(dialog).getByTestId("schedule-confirm") as HTMLButtonElement).disabled).toBe(true);
    refuse = false;
    fireEvent.change(within(dialog).getByTestId("schedule-time"), { target: { value: "09:01" } });
    fireEvent.change(within(dialog).getByTestId("schedule-time"), { target: { value: "09:00" } });
    await waitFor(() => expect((within(dialog).getByTestId("schedule-confirm") as HTMLButtonElement).disabled).toBe(false));
    fireEvent.click(within(dialog).getByTestId("schedule-confirm"));
    await waitFor(() => expect(fake.calls.some((c) => pathOf(c) === `${BASE}/changesets/${CS}/schedule` && !isDry(c))).toBe(true));
    const real = fake.calls.find((c) => pathOf(c) === `${BASE}/changesets/${CS}/schedule` && !isDry(c))!;
    expect(real.body).toEqual({ publishAt: "2026-12-08T14:00:00.000Z", contentHash: "sha256:one" });
    expect(real.confirmToken).toBe("tok-schedule");
  });

  it("says when a date can't be read, and keeps Schedule off", async () => {
    const fake = host("open");
    renderAt(`/admin/changesets/${CS}`, fake);
    await act("manage-schedule");
    const dialog = await screen.findByTestId("schedule-dialog");
    const date = within(dialog).getByTestId<HTMLInputElement>("schedule-date");
    // 31 April: the browser keeps the text and gives the page an empty value.
    fireEvent.change(date, { target: { value: "" } });
    Object.defineProperty(date, "validity", { configurable: true, value: { badInput: true } });
    fireEvent.input(date);
    fireEvent.keyUp(date);
    expect(within(dialog).queryByTestId("schedule-date-unreadable")).toBeNull();
    fireEvent.blur(date);
    expect(within(dialog).getByTestId("schedule-date-unreadable").textContent).toBe("Enter a date that exists, with day, month and year.");
    expect(date.getAttribute("aria-invalid")).toBe("true");
    expect((within(dialog).getByTestId("schedule-confirm") as HTMLButtonElement).disabled).toBe(true);
    expect(await axeViolations()).toEqual([]);
  });

  it("says when a date can't be read in Norwegian too", async () => {
    const fake = host("open");
    renderAt(`/admin/changesets/${CS}`, fake, { browserLanguages: ["nb-NO"] });
    await act("manage-schedule");
    const dialog = await screen.findByTestId("schedule-dialog");
    const date = within(dialog).getByTestId<HTMLInputElement>("schedule-date");
    fireEvent.change(date, { target: { value: "" } });
    Object.defineProperty(date, "validity", { configurable: true, value: { badInput: true } });
    fireEvent.input(date);
    fireEvent.keyUp(date);
    fireEvent.blur(date);
    expect(within(dialog).getByTestId("schedule-date-unreadable").textContent).toBe("Skriv en dato som finnes, med dag, måned og år.");
    expect((within(dialog).getByTestId("schedule-confirm") as HTMLButtonElement).disabled).toBe(true);
    expect(await axeViolations()).toEqual([]);
  });

  it("warns when the scheduler's right to publish won't count by then, and says so when it failed for that", async () => {
    let lapses = true;
    let removed = false;
    const fake = host("open", (call) => {
      if (pathOf(call) !== `${BASE}/changesets/${CS}/schedule`) return undefined;
      const warnings: Json = lapses ? [{ code: removed ? "providerRemoved" : "providerRolesLapse", path: null, message: "Your right to publish comes from Example SSO." }] : [];
      return { status: 200, body: { ...(view("scheduled", { publishAt: "2026-12-08T14:00:00Z" }) as { [key: string]: Json }), warnings }, headers: { "aronia-confirm-token": "tok-schedule" } };
    });
    const { unmount } = renderAt(`/admin/changesets/${CS}`, fake);
    await act("manage-schedule");
    const dialog = await screen.findByTestId("schedule-dialog");
    fireEvent.change(within(dialog).getByTestId("schedule-date"), { target: { value: "2026-12-08" } });
    expect((await within(dialog).findByTestId("schedule-roles-lapse")).textContent).toContain("won't be published");
    // It may still be scheduled.
    expect((within(dialog).getByTestId("schedule-confirm") as HTMLButtonElement).disabled).toBe(false);
    lapses = false;
    fireEvent.change(within(dialog).getByTestId("schedule-date"), { target: { value: "2026-12-07" } });
    await waitFor(() => expect(within(dialog).queryByTestId("schedule-roles-lapse")).toBeNull());
    lapses = removed = true;
    fireEvent.change(within(dialog).getByTestId("schedule-date"), { target: { value: "2026-12-09" } });
    expect((await within(dialog).findByTestId("schedule-roles-lapse")).textContent).toContain("doesn't give that role here any more");
    unmount();

    const failure = { code: "refused", reason: "providerSignInRequired", title: "The operation was refused", status: 403 };
    renderAt(`/admin/changesets/${CS}`, host("failed", (call) => (pathOf(call) === `${BASE}/changesets/${CS}` && call.method === "GET" ? { status: 200, body: view("failed", { failure }) } : undefined)));
    expect(await screen.findByText(/hadn't signed in through their identity provider lately/)).toBeTruthy();
  });

  it("says that an edit dropped the approval, and why publishing is refused when the person goes for it", async () => {
    const fake = host("in_review", (call) => {
      if (pathOf(call) === `${BASE}/changesets/${CS}` && call.method === "GET") return { status: 200, body: view("in_review", { review: { ...(review() as { [key: string]: Json }), approvalStale: true } }) };
      if (pathOf(call) === `${BASE}/changesets/${CS}/publish`) return problem(409, "conflict", "approvalStale", "It was approved, but it changed since.", "Request a review again.");
      return undefined;
    });
    renderAt(`/admin/changesets/${CS}`, fake);
    await waitFor(() => expect(document.querySelector(".badge-stale")).toBeTruthy());
    expect(fake.calls.some((c) => pathOf(c) === `${BASE}/changesets/${CS}/publish`)).toBe(false);
    await act("manage-publish");
    expect((await screen.findByTestId("publish-approval")).textContent).toBe("Approval is outdatedIt was approved, but that approval no longer counts.It is waiting for approval.");
    // Only a dry run asked.
    expect(fake.calls.filter((c) => pathOf(c) === `${BASE}/changesets/${CS}/publish`).every(isDry)).toBe(true);
    expect(await axeViolations()).toEqual([]);
  });

  it("checks again when a publish's or an abandon's dry run is out of date", async () => {
    let publishDry = 0;
    let stale: string | null = null;
    let abandonDry = 0;
    const fake = host("open", (call) => {
      const path = pathOf(call);
      if (path === `${BASE}/changesets/${CS}/publish`) {
        if (isDry(call)) {
          publishDry++;
          return { status: 200, body: { changeset: view("open") as { [key: string]: Json }, dryRun: true, warnings: [], entries: [] }, headers: { "aronia-confirm-token": `tok-p${publishDry}` } };
        }
        // The first token used is out of date.
        stale ??= call.confirmToken ?? null;
        if (call.confirmToken === stale) return problem(409, "conflict", "approvalStale", "What the dry run showed has changed since it issued the confirm token.", "Run the dry run again.");
        return { status: 200, body: { changeset: view("published") as { [key: string]: Json }, dryRun: false, warnings: [], entries: [] } };
      }
      if (path === `${BASE}/changesets/${CS}/abandon`) {
        if (isDry(call)) {
          abandonDry++;
          return { status: 200, body: view("abandoned"), headers: { "aronia-confirm-token": `tok-a${abandonDry}` } };
        }
        if (call.confirmToken === "tok-a1") return problem(400, "usage", "badConfirmToken", "The confirm token has expired.", "Run the dry run again.");
        return { status: 200, body: view("abandoned") };
      }
      return undefined;
    });
    renderAt(`/admin/changesets/${CS}`, fake);
    await act("manage-publish");
    let dialog = await screen.findByTestId("publish-changeset");
    fireEvent.click(await within(dialog).findByTestId("publish-confirm"));
    expect(await within(dialog).findByTestId("publish-rechecked")).toBeTruthy();
    fireEvent.click(within(dialog).getByTestId("publish-confirm"));
    await waitFor(() => expect(fake.calls.filter((c) => pathOf(c) === `${BASE}/changesets/${CS}/publish` && !isDry(c)).map((c) => c.confirmToken)).toEqual([`tok-p${publishDry - 1}`, `tok-p${publishDry}`]));
    await waitFor(() => expect(screen.queryByTestId("publish-changeset")).toBeNull());

    await act("manage-abandon");
    dialog = await screen.findByTestId("abandon-dialog");
    await waitFor(() => expect((within(dialog).getByTestId("abandon-confirm") as HTMLButtonElement).disabled).toBe(false));
    fireEvent.click(within(dialog).getByTestId("abandon-confirm"));
    await waitFor(() => expect(abandonDry).toBe(2));
    await waitFor(() => expect((within(dialog).getByTestId("abandon-confirm") as HTMLButtonElement).disabled).toBe(false));
    fireEvent.click(within(dialog).getByTestId("abandon-confirm"));
    await waitFor(() => expect(fake.calls.filter((c) => pathOf(c) === `${BASE}/changesets/${CS}/abandon` && !isDry(c)).map((c) => c.confirmToken)).toEqual(["tok-a1", "tok-a2"]));
  });

  it("unschedules a scheduled changeset and shows when it was to publish", async () => {
    const fake = host("scheduled", (call) => {
      if (pathOf(call) === `${BASE}/changesets/${CS}` && call.method === "GET") return { status: 200, body: view("scheduled", { publishAt: "2026-12-08T14:00:00Z" }) };
      if (pathOf(call) === `${BASE}/changesets/${CS}/unschedule`) return { status: 200, body: view("open") };
      return undefined;
    });
    renderAt(`/admin/changesets/${CS}`, fake);
    expect((await screen.findByTestId("publish-at")).textContent).toContain("2026");
    expect(screen.queryByTestId("manage-publish")).toBeNull();
    await act("manage-unschedule");
    await waitFor(() => expect(fake.calls.find((c) => pathOf(c) === `${BASE}/changesets/${CS}/unschedule`)?.body).toEqual({ version: 4 }));
  });

  it("adds an entry from the shared view: moving its shared draft in", async () => {
    const fake = host("open", (call) => {
      if (pathOf(call) === `${BASE}/entries` && call.method === "GET") {
        return { status: 200, body: { items: [{ id: E3, type: "article", locale: "en", title: "A fresh page", status: "unpublished", site: "main", url: null, locales: ["en"], parent: null, updatedAt: "2026-11-29T09:00:00Z" }, { id: E1, type: "article", locale: "en", title: "Planning a spring garden", status: "changed", site: "main", url: "/garden", locales: ["en"], parent: null, updatedAt: "2026-11-29T09:00:00Z" }], next: null } };
      }
      if (pathOf(call) === `${BASE}/changesets/${CS}/entries`) return { status: 200, body: view("open") };
      return undefined;
    });
    renderAt(`/admin/changesets/${CS}`, fake);
    await act("add-entry");
    const dialog = await screen.findByTestId("add-entry-dialog");
    const fresh = await within(dialog).findByText("A fresh page");
    // Already in it: not offered again.
    expect((within(dialog).getByText("Planning a spring garden").closest("button") as HTMLButtonElement).disabled).toBe(true);
    fireEvent.click(fresh);
    fireEvent.click(await within(dialog).findByText("Move the draft here"));
    fireEvent.click(within(dialog).getByTestId("add-entry-confirm"));
    await waitFor(() => expect(fake.calls.find((c) => pathOf(c) === `${BASE}/changesets/${CS}/entries`)?.body).toEqual({ entry: E3, move: true }));
    // The find read the shared view (no changeset).
    expect(new URL(fake.calls.find((c) => pathOf(c) === `${BASE}/entries`)!.path, "https://x").searchParams.has("changeset")).toBe(false);
  });

  it("shows which languages came along and where texts are kept when a draft moves into the request", async () => {
    const fake = host("open", (call) => {
      if (pathOf(call) === `${BASE}/entries` && call.method === "GET") {
        return { status: 200, body: { items: [{ id: E3, type: "article", locale: "en", title: "A fresh page", status: "unpublished", site: "main", url: null, locales: ["en"], parent: null, updatedAt: "2026-11-29T09:00:00Z" }], next: null } };
      }
      if (pathOf(call) === `${BASE}/changesets/${CS}/entries`) {
        return {
          status: 200,
          body: {
            ...(view("open") as { [key: string]: Json }),
            warnings: [
              { code: "languagesEntered", path: null, message: "The shared drafts of 'nb' entered the changeset", locales: ["nb"] },
              { code: "textsLost", path: "/fields/items", message: "Carrying the changeset's matched list replaced the shared value", locales: ["sv"] },
            ],
          },
        };
      }
      return undefined;
    });
    renderAt(`/admin/changesets/${CS}`, fake);
    await act("add-entry");
    const dialog = await screen.findByTestId("add-entry-dialog");
    fireEvent.click(await within(dialog).findByText("A fresh page"));
    fireEvent.click(await within(dialog).findByText("Move the draft here"));
    fireEvent.click(within(dialog).getByTestId("add-entry-confirm"));
    const warnings = await within(dialog).findByTestId("add-entry-warnings");
    expect(warnings.textContent).toContain("The request also gets the drafts in Norwegian Bokmål.");
    expect(warnings.textContent).toContain("Some of the content in Swedish is replaced or removed");
    fireEvent.click(within(dialog).getByTestId("add-entry-warnings-close"));
    await waitFor(() => expect(screen.queryByTestId("add-entry-dialog")).toBeNull());
  });

  it("removes an entry after a dry run", async () => {
    const fake = host("open", (call) => (pathOf(call) === `${BASE}/changesets/${CS}/entries/${E2}/remove` ? { status: 200, body: view("open") } : undefined));
    renderAt(`/admin/changesets/${CS}`, fake);
    fireEvent.click(within(await select("Bulbs for autumn")).getByTestId("review-remove"));
    const dialog = await screen.findByTestId("remove-entry");
    expect(within(dialog).getByTestId("edits-discard").textContent).toContain("created in this request");
    expect(within(dialog).getByTestId("edits-keep").querySelector("input")!.checked).toBe(true);
    await waitFor(() => expect((within(dialog).getByTestId("remove-entry-confirm") as HTMLButtonElement).disabled).toBe(false));
    fireEvent.click(within(dialog).getByTestId("remove-entry-confirm"));
    await waitFor(() => expect(fake.calls.filter((c) => pathOf(c) === `${BASE}/changesets/${CS}/entries/${E2}/remove`).map(isDry)).toEqual([true, false]));
    expect(fake.calls.filter((c) => pathOf(c) === `${BASE}/changesets/${CS}/entries/${E2}/remove`).map((c) => c.body)).toMatchObject([{ move: true }, { move: true }]);
  });

  it("says that more people may read it, and sends the word given to that", async () => {
    const at = `${BASE}/changesets/${CS}/entries/${E2}/remove`;
    const fake = host("open", (call) => (pathOf(call) === at ? { status: 200, headers: { "aronia-confirm-token": "wider" }, body: view("open", { warnings: [{ code: "widerReaders", path: null, message: "More may read it.", readers: { in: "changeset", before: [["signedIn"]], after: [], restrictedBy: [] } }] }) } : undefined));
    renderAt(`/admin/changesets/${CS}`, fake);
    fireEvent.click(within(await select("Bulbs for autumn")).getByTestId("review-remove"));
    const dialog = await screen.findByTestId("remove-entry");
    expect((await within(dialog).findByTestId("remove-entry-widens")).textContent).toBe("In the request only signed-in visitors can read this. In the draft anyone can, once it is published.");
    fireEvent.click(within(dialog).getByTestId("remove-entry-confirm"));
    await waitFor(() => expect(fake.calls.filter((c) => pathOf(c) === at).map((c) => c.confirmToken)).toEqual([null, "wider"]));
  });

  it("throws an entry's edits away when that is chosen, and says what the shared draft doesn't get", async () => {
    const at = `${BASE}/changesets/${CS}/entries/${E2}/remove`;
    const warnings = [{ code: "changeLeftOut", path: "/changes/visibility", message: "Left out." }, { code: "fieldConflict", path: "/fields/heading", message: "Both." }, { code: "leasedBy", path: null, message: "Nora is editing it." }];
    const fake = host("open", (call) => (pathOf(call) === at ? { status: 200, body: view("open", (call.body as { move?: boolean }).move ? { warnings } : {}) } : undefined));
    renderAt(`/admin/changesets/${CS}`, fake);
    fireEvent.click(within(await select("Bulbs for autumn")).getByTestId("review-remove"));
    const dialog = await screen.findByTestId("remove-entry");
    const notice = await within(dialog).findByTestId("edits-not-as-is");
    expect(notice.textContent).toContain("Its new visibility isn't kept");
    expect(notice.textContent).toContain("changes of its own to Heading");
    expect(within(dialog).getByTestId("remove-entry-leased")).toBeTruthy();
    expect(await axeViolations()).toEqual([]);
    fireEvent.click(within(dialog).getByTestId("edits-discard").querySelector("input")!);
    const confirm = () => within(dialog).getByTestId("remove-entry-confirm") as HTMLButtonElement;
    expect(confirm().textContent).toBe("Remove and throw away");
    await waitFor(() => expect(confirm().disabled).toBe(false));
    expect(within(dialog).queryByTestId("edits-not-as-is")).toBeNull();
    fireEvent.click(confirm());
    await waitFor(() => expect(fake.calls.filter((c) => pathOf(c) === at).map((c) => [isDry(c), (c.body as { move?: boolean }).move ?? false])).toEqual([[true, true], [true, false], [false, false]]));
  });

  it("names the pages created under an entry it can't remove, and removes one of them first", async () => {
    const child = { id: E3, type: "article", title: "Tulips", created: true, parts: [{ locale: "en", revision: 1, changedFields: ["heading"], conflicts: [] }], changes: [{ kind: "create", locale: null }] };
    const withChild = view("open", { entries: [...((view("open") as { entries: Json[] }).entries), child] });
    const fake = host("open", (call) => {
      if (pathOf(call) === `${BASE}/changesets/${CS}` && call.method === "GET") return { status: 200, body: withChild };
      if (pathOf(call) === `${BASE}/changesets/${CS}/entries/${E2}/remove`) {
        return problem(422, "validation", "draftedChildren", `1 page(s) sit under '${E2}' in the changeset (${E3}).`, "Remove those pages from the request first.", { children: [E3] });
      }
      if (pathOf(call) === `${BASE}/changesets/${CS}/entries/${E3}/remove`) return { status: 200, body: view("open") };
      return undefined;
    });
    renderAt(`/admin/changesets/${CS}`, fake);
    fireEvent.click(within(await select("Bulbs for autumn")).getByTestId("review-remove"));
    const dialog = await screen.findByTestId("remove-entry");
    // The page's own words for the refusal, and the page under it by its title.
    expect(await within(dialog).findByText("This page has child pages")).toBeTruthy();
    const children = await within(dialog).findByTestId("remove-entry-children");
    expect(within(children).getByRole("link", { name: "Tulips" })).toBeTruthy();
    expect((within(dialog).getByTestId("remove-entry-confirm") as HTMLButtonElement).disabled).toBe(true);
    expect(await axeViolations()).toEqual([]);

    fireEvent.click(within(children).getByRole("button", { name: "Remove Tulips first" }));
    await waitFor(() => expect(within(screen.getByTestId("remove-entry")).getByRole("heading").textContent).toContain("Tulips"));
    // The button pressed went with the old content: focus is on the dialog's new title.
    expect(document.activeElement).toBe(within(screen.getByTestId("remove-entry")).getByRole("heading"));
    await waitFor(() => expect((within(screen.getByTestId("remove-entry")).getByTestId("remove-entry-confirm") as HTMLButtonElement).disabled).toBe(false));
    fireEvent.click(within(screen.getByTestId("remove-entry")).getByTestId("remove-entry-confirm"));
    await waitFor(() => expect(fake.calls.filter((c) => pathOf(c) === `${BASE}/changesets/${CS}/entries/${E3}/remove`).map(isDry)).toEqual([true, false]));
    expect(fake.calls.filter((c) => pathOf(c) === `${BASE}/changesets/${CS}/entries/${E2}/remove`).map(isDry)).toEqual([true]);
  });

  it("draws the refused Remove in its story (the stories test only runs axe on it)", async () => {
    const { composeStories, setProjectAnnotations } = await import("@storybook/react-vite");
    const preview = await import("../.storybook/preview.js");
    setProjectAnnotations([preview]);
    const { RemoveRefused } = composeStories(await import("../src/pages/changeset/ChangesetEntries.stories.js"));
    render(<RemoveRefused />);
    const children = await screen.findByTestId("remove-entry-children");
    expect(within(children).getByRole("link", { name: "Spring opening hours" })).toBeTruthy();
    expect(within(children).getByRole("button", { name: "Remove Spring opening hours first" })).toBeTruthy();
  });

  it("abandons after a dry run and a confirmation, and edits the title", async () => {
    const fake = host("open", (call) => {
      if (pathOf(call) === `${BASE}/changesets/${CS}/abandon`) return { status: 200, body: view("abandoned") };
      if (pathOf(call) === `${BASE}/changesets/${CS}` && call.method === "PATCH") return { status: 200, body: view("open", { title: "Spring pages" }) };
      return undefined;
    });
    renderAt(`/admin/changesets/${CS}`, fake);
    await act("manage-edit");
    const edit = await screen.findByTestId("edit-changeset");
    fireEvent.change(within(edit).getByRole("textbox", { name: "Title" }), { target: { value: "Spring pages" } });
    fireEvent.click(within(edit).getByRole("button", { name: "Save" }));
    await waitFor(() => expect(fake.calls.find((c) => c.method === "PATCH")?.body).toEqual({ title: "Spring pages", description: "New pages for spring.", version: 4 }));

    await act("manage-abandon");
    const dialog = await screen.findByTestId("abandon-dialog");
    expect(within(dialog).getByText(/Discards the edits to 2 entries/)).toBeTruthy();
    await waitFor(() => expect((within(dialog).getByTestId("abandon-confirm") as HTMLButtonElement).disabled).toBe(false));
    fireEvent.click(within(dialog).getByTestId("abandon-confirm"));
    await waitFor(() => expect(fake.calls.filter((c) => pathOf(c) === `${BASE}/changesets/${CS}/abandon`).map(isDry)).toEqual([true, false]));
  });

  it("offers nothing to change once it is published", async () => {
    renderAt(`/admin/changesets/${CS}`, host("published"));
    expect((await screen.findByTestId("review-says")).textContent).toBe("Published");
    for (const id of ["review-more", "add-entry", "review-add-entry", "review-remove"]) expect(screen.queryByTestId(id), id).toBeNull();
  });
});

describe("Preview on a request's page", () => {
  const PREVIEW = "https://www.example.com/__aronia/preview?path=/#token={token}";
  const part = (id: string, title: string, kind?: string): Json => ({ id, type: "article", title, created: false, parts: [], changes: kind ? [{ kind, locale: null }] : [] });
  const entry = (id: string, url: string): Json => ({
    id,
    type: "article",
    locale: "en",
    sys: { site: "main", version: null, revision: 1, status: "published", title: id, url, locales: ["en"], createdAt: "2026-11-01T08:00:00Z", updatedAt: "2026-11-29T09:00:00Z", publishedAt: null, firstPublishedAt: null, parent: null, leases: [] },
    fields: { slug: "x", heading: id, summary: null },
  });
  const deleted = (id: string): Json => ({ entry: id, type: "article", title: "Gone", parts: [], changes: [{ kind: "delete", locale: null }] });
  const changed = (id: string): Json => ({ entry: id, type: "article", title: "Changed", parts: [], changes: [] });

  /** A changeset of three: deleted in it, not this person's to read, and an article with an address. */
  function previewHost(entries: string[]) {
    return host(
      "open",
      (call) => {
        const path = pathOf(call);
        if (path === `${BASE}/changesets/${CS}` && call.method === "GET") return { status: 200, body: view("open", { entries: entries.map((id) => part(id, id, id === E1 ? "delete" : undefined)) }) };
        if (path === `${BASE}/changesets/${CS}/diff`) return { status: 200, body: { changeset: CS, contentHash: "sha256:one", state: "open", review: review(), total: entries.length, next: null, entries: entries.map((id) => (id === E1 ? deleted(id) : changed(id))) } };
        if (path === `${BASE}/entries/${E1}`) return { status: 200, body: entry(E1, "/deleted") };
        if (path === `${BASE}/entries/${E2}`) return problem(404, "not_found", "entryNotFound", "Not found", "");
        if (path === `${BASE}/entries/${E3}`) return { status: 200, body: entry(E3, "/news/bulbs") };
        return undefined;
      },
      { operations: [...operations, "preview.createToken"] },
    );
  }

  it("steps over an entry it deletes and one that can't be read, to the first with a page", async () => {
    const fake = previewHost([E1, E2, E3]);
    const { router } = renderAt(`/admin/changesets/${CS}`, fake, { previewUrl: PREVIEW });
    await act("changeset-preview");
    await waitFor(() => expect(router.state.location.pathname).toBe("/preview"));
    expect(router.state.location.search).toEqual({ site: "main", layer: CS, path: "/news/bulbs", locale: "en" });
    expect(fake.calls.some((c) => pathOf(c) === `${BASE}/entries/${E2}`)).toBe(true);
  });

  it("says there is nothing to preview when all it does is delete", async () => {
    renderAt(`/admin/changesets/${CS}`, previewHost([E1]), { previewUrl: PREVIEW });
    await act("changeset-preview");
    expect(await screen.findByText("There is nothing to preview.")).toBeTruthy();
    expect(screen.queryByTestId("address-stage")).toBeNull();
  });
});

describe("creating a request from the list", () => {
  it("creates it, works in it and opens its page", async () => {
    const fake = host("open", (call) => {
      if (pathOf(call) === `${BASE}/changesets` && call.method === "POST") return { status: 201, body: { ...(view("open") as { [key: string]: Json }), id: NEW, title: "Winter", entries: [], conflicts: 0 } };
      if (pathOf(call) === `${BASE}/changesets/${NEW}` && call.method === "GET") return { status: 200, body: { ...(view("open") as { [key: string]: Json }), id: NEW, title: "Winter", entries: [], conflicts: 0 } };
      if (pathOf(call) === `${BASE}/changesets/${NEW}/diff`) return { status: 200, body: { changeset: NEW, contentHash: "sha256:one", state: "open", review: review(), total: 0, next: null, entries: [] } };
      if (pathOf(call) === `${BASE}/changesets/${NEW}/validate`) return { status: 200, body: { valid: true, problem: null, contentHash: "sha256:one" } };
      return undefined;
    });
    renderAt("/admin/changesets", fake);
    fireEvent.click(await screen.findByTestId("new-changeset-button"));
    const dialog = await screen.findByTestId("new-changeset");
    fireEvent.change(within(dialog).getByRole("textbox", { name: "Title" }), { target: { value: "Winter" } });
    fireEvent.click(within(dialog).getByRole("button", { name: "Create and work in it" }));
    expect(await screen.findByRole("heading", { level: 1, name: "Winter" })).toBeTruthy();
    expect(sessionStorage.getItem("aronia:working-in")).toBe(NEW);
    expect((await screen.findAllByText("No entries yet")).length).toBeGreaterThan(0);
    // The one thing to do.
    expect(screen.getByTestId("add-entry").className).toContain("button-primary");
  });
});

const entryFields = { slug: "garden", heading: "Planning a spring garden", summary: "Old" };
function entryBody(): Json {
  return {
    id: E1,
    type: "article",
    locale: "en",
    sys: {
      site: "main",
      version: null,
      revision: 3,
      status: "changed",
      title: "Planning a spring garden",
      url: "/garden",
      locales: ["en"],
      createdAt: "2026-11-01T08:00:00Z",
      updatedAt: "2026-11-29T09:00:00Z",
      publishedAt: "2026-11-02T08:00:00Z",
      firstPublishedAt: "2026-11-02T08:00:00Z",
      parent: null,
      leases: [],
    },
    fields: entryFields,
  };
}

/** The editor's host: one article, its lease, and `more` for the publishing calls. */
function editorHost(more: (call: Call) => Answer | undefined, access: { [key: string]: Json } = {}) {
  return fakeHost((call) => {
    const answer = more(call);
    if (answer) return answer;
    const path = pathOf(call);
    if (path === `${BASE}/access`) return { status: 200, body: accessOf({ operations, ...access }) };
    if (path === `${BASE}/schema`) return { status: 200, body: { hash: "h", applied: true, appliedHash: "h", manifest } };
    if (path === `${BASE}/entries/${E1}` && call.method === "GET") return { status: 200, body: entryBody() };
    if (path === `${BASE}/entries/${E1}/leases`) {
      return { status: 200, body: { entry: E1, locale: "en", changeset: null, held: true, lease: { locale: "en", layer: null, actor: { kind: "user", id: "ola@example.com", client: null }, name: "Ola", since: "2026-11-29T09:00:00Z", expiresAt: "2026-11-29T09:02:00Z" }, takenOver: false, renewAfter: 30 } };
    }
    if (path === `${BASE}/entries/${E1}/events`) return { status: 200, body: { items: [], next: null } };
    if (path === `${BASE}/changesets/${CS}` && call.method === "GET") return { status: 200, body: view("in_review") };
    if (path === `${BASE}/changesets/${CS}/diff`) return { status: 200, body: { changeset: CS, contentHash: "sha256:one", state: "in_review", review: review(), total: 0, next: null, entries: [] } };
    if (path === `${BASE}/changesets/${CS}/validate`) return { status: 200, body: { valid: true, problem: null, contentHash: "sha256:one" } };
    return undefined;
  });
}

describe("publishing from the editor", () => {
  it("publishes the shared draft after a dry run that shows its locales, fields and address, with the confirm token", async () => {
    const fake = editorHost((call) => {
      if (pathOf(call) !== `${BASE}/entries/${E1}/publish`) return undefined;
      const body = {
        entry: entryBody(),
        draft: null,
        changes: [{ path: "summary", before: "Old", after: "New" }],
        warnings: [],
        links: { preview: null, admin: null, live: "/garden" },
        undo: null,
        published: { version: "v2", number: 2, routes: [{ site: "main", locale: "en", path: "/garden" }], parts: [{ locale: "en", version: "v2", number: 2 }], locales: ["en"] },
        unchanged: false,
        dryRun: isDry(call),
      };
      return { status: 200, body, ...(isDry(call) ? { headers: { "aronia-confirm-token": "tok-entry" } } : {}) };
    });
    renderAt(`/admin/entries/${E1}?locale=en`, fake);
    fireEvent.click(await screen.findByTestId("editor-publish"));
    const dialog = await screen.findByTestId("publish-entry");
    expect((await within(dialog).findByTestId("publish-fields")).textContent).toBe("Summary");
    expect(within(dialog).getByText("English")).toBeTruthy();
    expect(within(dialog).getByText("/garden")).toBeTruthy();
    fireEvent.click(within(dialog).getByTestId("publish-confirm"));
    await waitFor(() => expect(fake.calls.some((c) => pathOf(c) === `${BASE}/entries/${E1}/publish` && !isDry(c))).toBe(true));
    expect(fake.calls.find((c) => pathOf(c) === `${BASE}/entries/${E1}/publish` && !isDry(c))!.confirmToken).toBe("tok-entry");
  });

  it("shows the problems that stop it, and an entry that must publish first, linked", async () => {
    const fake = editorHost((call) => {
      if (pathOf(call) === `${BASE}/entries/${E1}/publish`) {
        return problem(422, "validation", "requiredRefNotLive", "It refers to entries that aren't published.", "Publish them first.", {
          errors: [{ pointer: "/fields/author", code: "requiredRefNotLive", message: "The reference isn't published.", entry: E1, target: E3 }],
        });
      }
      if (pathOf(call) === `${BASE}/entries/${E3}`) return { status: 200, body: { id: E3, type: "article", locale: "en", sys: { title: "Ada Lovelace" }, fields: {} } };
      return undefined;
    });
    renderAt(`/admin/entries/${E1}?locale=en`, fake);
    fireEvent.click(await screen.findByTestId("editor-publish"));
    const needs = await screen.findByTestId("publish-needs");
    const link = await within(needs).findByRole("link", { name: "Ada Lovelace" });
    expect(link.getAttribute("href")).toBe(`/admin/entries/${E3}`);
    expect(needs.textContent).toContain("which isn't on the site yet");
  });

  it("says in the page's words that an address belongs to the CMS", async () => {
    const fake = editorHost((call) =>
      pathOf(call) === `${BASE}/entries/${E1}/publish`
        ? problem(422, "validation", "addressReserved", "'x' would be at '/admin' in 'main' (en), which belongs to the CMS.", "Choose another address.", {
            path: "/admin",
            reserved: "/admin",
            sharedHostName: "www.example.com",
            errors: [{ pointer: "/fields/slug", code: "addressReserved", message: "'/admin' is reserved", entry: E1, locale: "en" }],
          })
        : undefined,
    );
    renderAt(`/admin/entries/${E1}?locale=en`, fake);
    fireEvent.click(await screen.findByTestId("editor-publish"));
    const dialog = await screen.findByTestId("publish-entry");
    expect((await within(dialog).findByTestId("publish-problems")).textContent).toContain("This address belongs to the CMS or to the site itself.");
    expect(within(dialog).getByText("This address can't be used")).toBeTruthy();
    expect(within(dialog).getByText(/one of the CMS's own addresses on www\.example\.com/)).toBeTruthy();
  });

  it("where publishing needs approval, moves the shared draft into a new changeset that waits for approval, and leaves the person there", async () => {
    const fake = editorHost(
      (call) => {
        const path = pathOf(call);
        // The dry run decides, whatever access.mine said.
        if (path === `${BASE}/entries/${E1}/publish`) return problem(403, "refused", "approvalRequired", "Publishing this needs an approval.", "Request a review.");
        if (path === `${BASE}/changesets` && call.method === "POST") return { status: 201, body: { ...(view("open") as { [key: string]: Json }), entries: [] } };
        if (path === `${BASE}/changesets/${CS}/entries`) return { status: 200, body: view("open"), ...(isDry(call) ? { headers: { "aronia-confirm-token": "tok-move" } } : {}) };
        if (path === `${BASE}/changesets/${CS}/request-review`) return { status: 200, body: view("in_review") };
        return undefined;
      },
      { sites: [{ site: "main", types: [{ type: "article", permissions: [], publishDirectly: false, publishApproval: "required", readOnlyFields: [] }] }] },
    );
    renderAt(`/admin/entries/${E1}?locale=en`, fake);
    const button = await screen.findByTestId("editor-publish");
    expect(button.textContent).toContain("Ask for approval");
    fireEvent.click(button);
    const dialog = await screen.findByTestId("publish-entry");
    expect(((await within(dialog).findByRole("textbox", { name: "Title" })) as HTMLInputElement).value).toBe("Planning a spring garden");
    fireEvent.click(within(dialog).getByTestId("publish-request-confirm"));
    // Still the entry, where its edits are now.
    await waitFor(() => expect(fake.calls.some((c) => c.method === "GET" && pathOf(c) === `${BASE}/entries/${E1}` && c.path.includes(`changeset=${CS}`))).toBe(true));
    expect(await screen.findByTestId("editor-mode")).toBeTruthy();
    expect(await axeViolations()).toEqual([]);
    const posts = fake.calls.filter((c) => c.method === "POST").map((c) => [pathOf(c), c.body]);
    expect(posts).toContainEqual([`${BASE}/changesets`, { title: "Planning a spring garden" }]);
    expect(posts).toContainEqual([`${BASE}/changesets/${CS}/entries`, { entry: E1, move: true }]);
    expect(posts).toContainEqual([`${BASE}/changesets/${CS}/request-review`, {}]);
    // Dry runs come first: one for others' leases, and one right before the move, which carries its token. Every write has its own idempotency key.
    const moves = fake.calls.filter((c) => pathOf(c) === `${BASE}/changesets/${CS}/entries`);
    expect(moves.map(isDry)).toEqual([true, true, false]);
    expect(moves[2]!.confirmToken).toBe("tok-move");
    const writes = fake.calls.filter((c) => c.method === "POST" && !isDry(c) && [`${BASE}/changesets`, `${BASE}/changesets/${CS}/entries`, `${BASE}/changesets/${CS}/request-review`].includes(pathOf(c)));
    expect(writes.every((c) => c.idempotencyKey !== null)).toBe(true);
    expect(new Set(writes.map((c) => c.idempotencyKey)).size).toBe(3);
  });

  it("goes on from the step that failed, with the changeset it made linked, and shows another editor's lease before moving", async () => {
    let failReview = true;
    const fake = editorHost((call) => {
      const path = pathOf(call);
      if (path === `${BASE}/entries/${E1}/publish`) return problem(403, "refused", "approvalRequired", "Publishing this needs an approval.", "Request a review.");
      if (path === `${BASE}/changesets` && call.method === "POST") return { status: 201, body: { ...(view("open") as { [key: string]: Json }), entries: [] } };
      if (path === `${BASE}/changesets/${CS}/entries`) {
        const warnings: Json = isDry(call) ? [{ code: "leasedBy", path: null, message: "Kari Nordmann is editing the shared draft (English).", count: null, entries: null }] : [];
        return { status: 200, body: { ...(view("open") as { [key: string]: Json }), warnings } };
      }
      if (path === `${BASE}/changesets/${CS}/request-review`) {
        if (failReview) {
          failReview = false;
          return problem(409, "conflict", "changesetEmpty", "There is nothing to review.", "Try again.");
        }
        return { status: 200, body: view("in_review") };
      }
      return undefined;
    });
    renderAt(`/admin/entries/${E1}?locale=en`, fake);
    fireEvent.click(await screen.findByTestId("editor-publish"));
    const dialog = await screen.findByTestId("publish-entry");
    fireEvent.click(await within(dialog).findByTestId("publish-request-confirm"));
    const leased = await within(dialog).findByTestId("publish-request-leased");
    // Nobody holds a lease by the time it is read.
    await waitFor(() => expect(leased.textContent).toContain("Someone is editing"));
    expect(leased.textContent).not.toContain("the shared draft (English)");
    expect(fake.calls.some((c) => pathOf(c) === `${BASE}/changesets/${CS}/entries` && !isDry(c))).toBe(false);
    fireEvent.click(within(dialog).getByTestId("publish-request-anyway"));
    const made = await within(dialog).findByTestId("publish-request-made");
    expect(made.textContent).toContain("nobody is asked to approve it yet");
    expect(within(made).getByRole("link", { name: "Planning a spring garden" }).getAttribute("href")).toBe(`/admin/changesets/${CS}`);
    expect(within(dialog).getByTestId("publish-request-confirm").textContent).toBe("Try again");
    fireEvent.click(within(dialog).getByTestId("publish-request-confirm"));
    await waitFor(() => expect(screen.queryByTestId("publish-entry")).toBeNull());
    // Made once, moved once; only the review request ran again, with the same idempotency key.
    expect(fake.calls.filter((c) => c.method === "POST" && pathOf(c) === `${BASE}/changesets`)).toHaveLength(1);
    expect(fake.calls.filter((c) => pathOf(c) === `${BASE}/changesets/${CS}/entries` && !isDry(c))).toHaveLength(1);
    const reviews = fake.calls.filter((c) => pathOf(c) === `${BASE}/changesets/${CS}/request-review`);
    expect(reviews).toHaveLength(2);
    expect(reviews[0]!.idempotencyKey).toBe(reviews[1]!.idempotencyKey);
  });

  it("closed after the move but before the review went out, says in the editor where the work is now", async () => {
    const fake = editorHost((call) => {
      const path = pathOf(call);
      if (path === `${BASE}/entries/${E1}/publish`) return problem(403, "refused", "approvalRequired", "Publishing this needs an approval.", "Request a review.");
      if (path === `${BASE}/changesets` && call.method === "POST") return { status: 201, body: { ...(view("open") as { [key: string]: Json }), entries: [] } };
      if (path === `${BASE}/changesets/${CS}/entries`) return { status: 200, body: view("open") };
      if (path === `${BASE}/changesets/${CS}/request-review`) return problem(409, "conflict", "changesetEmpty", "There is nothing to review.", "Try again.");
      // Read when the dialog closes: the request didn't go through.
      if (path === `${BASE}/changesets/${CS}` && call.method === "GET") return { status: 200, body: view("open") };
      return undefined;
    });
    renderAt(`/admin/entries/${E1}?locale=en`, fake);
    fireEvent.click(await screen.findByTestId("editor-publish"));
    const dialog = await screen.findByTestId("publish-entry");
    fireEvent.click(await within(dialog).findByTestId("publish-request-confirm"));
    await within(dialog).findByTestId("publish-request-made");
    fireEvent.click(within(dialog).getByRole("button", { name: "Close" }));
    const toast = await screen.findByTestId("toast");
    expect(toast.textContent).toContain("Your work is in the request “Planning a spring garden” now. It isn't published or waiting for approval yet.");
    expect(sessionStorage.getItem("aronia:working-in")).toBe(CS);
    expect(await axeViolations()).toEqual([]);
    fireEvent.click(within(toast).getByRole("button", { name: "Close" }));
    await waitFor(() => expect(screen.queryByTestId("toast")).toBeNull());
  });

  it("checks again when what the dry run showed changed before publishing", async () => {
    let dryRuns = 0;
    const fake = editorHost((call) => {
      if (pathOf(call) !== `${BASE}/entries/${E1}/publish`) return undefined;
      if (isDry(call)) {
        dryRuns++;
        return { status: 200, body: { entry: E1, published: { parts: [{ locale: "en" }], routes: [] }, changes: [], warnings: [] }, headers: { "aronia-confirm-token": `tok-${dryRuns}` } };
      }
      // Changed between the dry run and the publish.
      if (call.confirmToken === "tok-1") return problem(409, "conflict", "badConfirmToken", "It changed since the dry run.", "Run the dry run again.");
      return { status: 200, body: { entry: E1, published: { parts: [{ locale: "en" }], routes: [] }, changes: [], warnings: [] } };
    });
    renderAt(`/admin/entries/${E1}?locale=en`, fake);
    fireEvent.click(await screen.findByTestId("editor-publish"));
    const dialog = await screen.findByTestId("publish-entry");
    fireEvent.click(await within(dialog).findByTestId("publish-confirm"));
    await waitFor(() => expect(dryRuns).toBe(2));
    await within(dialog).findByTestId("publish-changed");
    await waitFor(() => expect(within(dialog).getByTestId<HTMLButtonElement>("publish-confirm").disabled).toBe(false));
    fireEvent.click(within(dialog).getByTestId("publish-confirm"));
    await waitFor(() => expect(fake.calls.filter((c) => pathOf(c) === `${BASE}/entries/${E1}/publish` && !isDry(c)).map((c) => c.confirmToken)).toEqual(["tok-1", "tok-2"]));
  });

  it("in a request, publishes the changeset", async () => {
    sessionStorage.setItem("aronia:working-in", CS);
    const fake = editorHost((call) => {
      if (pathOf(call) === `${BASE}/changesets/${CS}/publish`) return problem(403, "refused", "approvalRequired", "It needs an approval.", "Request a review.");
      return undefined;
    });
    renderAt(`/admin/entries/${E1}?locale=en&changeset=${CS}`, fake);
    const button = await screen.findByTestId("editor-publish");
    expect(button.textContent).toContain("Publish request");
    fireEvent.click(button);
    expect(await screen.findByTestId("publish-approval")).toBeTruthy();
    // In review already: it says it waits, and offers no second request.
    expect(screen.getByText("It is waiting for approval.")).toBeTruthy();
    expect(screen.queryByTestId("publish-request-review")).toBeNull();
  });
});

describe("entries that exist only as a shared draft, in a request's view", () => {
  const sharedOnly = { id: E3, type: "article", locale: "en", title: "A fresh page", status: "unpublished", site: "main", url: null, locales: ["en"], parent: null, updatedAt: "2026-11-29T09:00:00Z", layer: "shared" };

  it("are marked in a list, with Add to the request", async () => {
    sessionStorage.setItem("aronia:working-in", CS);
    const fake = host("open", (call) => {
      if (pathOf(call) === `${BASE}/entries` && call.method === "GET") return { status: 200, body: { items: [sharedOnly], next: null } };
      if (pathOf(call) === `${BASE}/changesets/${CS}/entries`) return { status: 200, body: view("open") };
      return undefined;
    });
    renderAt("/admin/content/types/article", fake);
    const table = await screen.findByTestId("type-list");
    expect(await within(table).findByText("Only in the draft")).toBeTruthy();
    fireEvent.click(within(table).getByRole("button", { name: "Add to the request: A fresh page" }));
    await waitFor(() => expect(fake.calls.find((c) => pathOf(c) === `${BASE}/changesets/${CS}/entries`)?.body).toEqual({ entry: E3, from: "shared" }));
    expect(await axeViolations()).toEqual([]);
  });
});
