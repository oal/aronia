// When an entry is taken off the site (docs/spec/13-admin.md#publishing): chosen beside Publish, changed and cancelled once it is
// live, asked for where it needs approval, refused by name, failed, and the draft's newer changes taken into what is scheduled.
import { cleanup, fireEvent, screen, waitFor, within } from "@testing-library/react";
import { afterEach, beforeEach, describe, expect, it } from "vitest";
import { AroniaError, toProblem } from "@aronia-cms/client";
import { createI18n } from "../src/i18n/i18n.js";
import { endRefusal, failedTakedown, refusesEnd } from "../src/model/endTime.js";
import { ADMIN_CLIENT, accessOf, axeViolations, fakeHost, problem, renderAt, sizeWindow, type Answer, type Call, type Json } from "./harness.js";

beforeEach(() => sizeWindow());
afterEach(() => {
  cleanup();
  localStorage.clear();
  sessionStorage.clear();
});

const BASE = "/api/authoring/v1";
const CS = "0195f3b0-1a2b-7c3d-8e4f-5a6b7c8d9e51";
const HERE = "0195f3b0-1a2b-7c3d-8e4f-000000000e01";
const CHILD = "0195f3b0-1a2b-7c3d-8e4f-000000000e02";
const LATE = "2031-05-01T16:00:00Z";
const EARLY = "2031-04-25T16:00:00Z";
const en = createI18n("en");
const urlOf = (call: Call) => new URL(call.path, "https://cms.example.com");
const pathOf = (call: Call) => urlOf(call).pathname.slice(BASE.length);
const isDry = (call: Call) => urlOf(call).searchParams.get("dryRun") === "true";
const text = (key: string, label: string): Json => ({ key, kind: "text", label, localized: true, nullable: true });
const manifest: Json = { types: [{ key: "article", name: "Article", label: "Article", kind: "page", localized: true, titleField: "heading", fields: [text("heading", "Heading"), text("summary", "Summary")] }] };
const operations = [
  "access.mine", "entries.find", "entries.get", "entries.update", "entries.publish", "entries.setPublishUntil", "entries.unpublish", "drafts.list", "schema.get", "changesets.get", "changesets.list", "changesets.create",
  "changesets.addEntry", "changesets.requestReview", "changesets.schedule", "changesets.publish", "changesets.updateScheduled", "changesets.abandon",
];
const ola = { kind: "user", id: "ola@example.com", client: null, name: "Ola Nordmann" };

interface Options {
  status?: "published" | "changed" | "unpublished";
  locales?: string[];
  sys?: { [key: string]: Json };
  /** Answers before the host does. */
  first?: (call: Call) => Answer | undefined;
  operations?: string[];
  /** A changeset that is there from the start, with the entry's changes. */
  made?: { title: string; state: string; publishAt?: string };
  drafts?: Json[];
}

function host({ status = "changed", locales = ["en"], sys = {}, first, operations: may = operations, made, drafts }: Options = {}) {
  const changeset = { title: made?.title ?? "", state: made?.state ?? "open", publishAt: made?.publishAt ?? null, entries: made ? [HERE] : ([] as string[]) };
  const ends: { [part: string]: string | null } = {};
  const view = (): Json => ({
    id: CS, title: changeset.title, description: null, kind: "named", state: changeset.state, owner: ola, publishAt: changeset.publishAt, version: 1, contentHash: "sha256:1", createdAt: "2026-11-29T09:00:00Z", updatedAt: "2026-11-29T09:00:00Z",
    publishedAt: null, reviewRequestedAt: null, failure: null, conflicts: 0, authors: [], warnings: [],
    entries: changeset.entries.map((e) => ({ id: e, type: "article", title: "Spring sale", created: false, parts: [{ locale: "en", revision: 3, changedFields: ["summary"], conflicts: [] }], changes: [] })),
    review: { requested: changeset.state === "in_review" ? { by: { ...ola, client: ADMIN_CLIENT }, at: "2026-11-29T09:05:00Z", contentHash: "sha256:1", comment: null } : null, approvals: [], rejected: null, approved: false, approvalStale: false, approvalPath: "", history: [], authors: [] },
  });
  const body = (locale: string | null): Json => ({
    id: HERE, type: "article", locale: locale ?? "en",
    sys: {
      site: "main", version: null, revision: 3, status, title: "Spring sale", url: "/spring-sale", locales, createdAt: "2026-11-01T08:00:00Z", updatedAt: "2026-11-29T09:00:00Z", publishedAt: status === "unpublished" ? null : "2026-11-02T08:00:00Z",
      firstPublishedAt: null, parent: null, leases: [], publishUntilEntry: ends["whole"] ?? null, publishUntilLocale: ends[locale ?? "en"] ?? null, ...sys,
    },
    fields: { heading: "Spring sale", summary: "Seeds" },
  });
  const token = (call: Call, value: string) => (isDry(call) ? { headers: { "aronia-confirm-token": value } } : {});
  const fake = fakeHost((call): Answer => {
    const own = first?.(call);
    if (own) return own;
    const path = pathOf(call);
    if (path === "/access") return { status: 200, body: accessOf({ operations: may }) };
    if (path === "/schema") return { status: 200, body: { hash: "h", applied: true, appliedHash: "h", manifest } };
    if (path === "/entries" && call.method === "GET") return { status: 200, body: { items: [], next: null } };
    if (path === "/changesets" && call.method === "POST") {
      changeset.title = String((call.body as { title: string }).title);
      return { status: 201, body: view() };
    }
    if (path === "/changesets") return { status: 200, body: { items: [], next: null } };
    if (path === `/changesets/${CS}/entries`) {
      if (!isDry(call)) changeset.entries.push(HERE);
      return { status: 200, body: view(), ...token(call, "move") };
    }
    for (const [step, state] of [["request-review", "in_review"], ["schedule", "scheduled"], ["publish", "published"]] as const)
      if (path === `/changesets/${CS}/${step}`) {
        if (!isDry(call)) Object.assign(changeset, { state, publishAt: (call.body as { publishAt?: string } | null)?.publishAt ?? null });
        return { status: 200, body: view(), ...token(call, step) };
      }
    if (path === `/changesets/${CS}`) return { status: 200, body: view() };
    if (path === `/entries/${CHILD}`) return { status: 200, body: { id: CHILD, type: "article", locale: "en", sys: { site: "main", status: "published", title: "Seeds for spring", revision: 1, locales: ["en"], leases: [] }, fields: {} } };
    if (path === `/entries/${HERE}/drafts`) return { status: 200, body: { entry: HERE, items: drafts ?? [{ changeset: null, locale: "en", revision: 3, changedFields: ["summary"], conflicts: 0, updatedBy: ola, updatedAt: "2026-11-29T09:00:00Z" }] } };
    if (path === `/entries/${HERE}/events`) return { status: 200, body: { items: [], next: null } };
    if (path === `/entries/${HERE}/leases`) return { status: 200, body: { entry: HERE, locale: "en", changeset: null, held: true, lease: null, takenOver: false, renewAfter: 30 } };
    if (path === `/entries/${HERE}/publish-until`) {
      const { publishUntil, locales: some, changeset: into } = call.body as { publishUntil: string | null; locales?: string[]; changeset?: string };
      if (!isDry(call) && !into) for (const part of some ?? ["whole"]) ends[part] = publishUntil;
      return { status: 200, body: { entry: body("en"), draft: null, changes: [], warnings: [], unchanged: false }, ...token(call, "until") };
    }
    if (path === `/entries/${HERE}/publish`) {
      const until = (call.body as { publishUntil?: string }).publishUntil;
      const entry = body("en") as { sys: { [key: string]: Json } };
      return {
        status: 200,
        body: {
          entry: { ...entry, sys: { ...entry.sys, ...(until ? { publishUntilEntry: until } : {}) } } as Json, draft: null, unchanged: false, warnings: [], changes: [{ path: "summary", before: "Old", after: "New" }],
          published: { version: "v2", number: 2, routes: [{ site: "main", locale: "en", path: "/spring-sale" }], parts: [{ locale: "en", version: "v2", number: 2 }], locales: ["en"] },
        },
        ...token(call, "publish"),
      };
    }
    if (path === `/entries/${HERE}`) return { status: 200, body: body(urlOf(call).searchParams.get("locale")) };
    return undefined as unknown as Answer;
  });
  return { ...fake, changeset };
}
type Fake = ReturnType<typeof host>;
const sent = (fake: Fake, path: string, dry = false) => fake.calls.filter((c) => c.method === "POST" && pathOf(c) === path && isDry(c) === dry).map((c) => c.body);
const enabled = async (testId: string) => {
  const at = await screen.findByTestId<HTMLButtonElement>(testId);
  await waitFor(() => expect(at.disabled).toBe(false));
  return at;
};
const press = async (testId: string) => fireEvent.click(await enabled(testId));
const day = (testId: string, date: string, time = "09:00") => {
  fireEvent.change(screen.getByTestId(`${testId}-date`), { target: { value: date } });
  fireEvent.change(screen.getByTestId(`${testId}-time`), { target: { value: time } });
};
const iso = (date: string, time = "09:00") => new Date(`${date}T${time}:00`).toISOString();
async function open(fake: Fake) {
  renderAt(`/admin/entries/${HERE}?locale=en&mode=edit`, fake);
  await press("editor-publish");
  await enabled("publish-confirm");
  return screen.getByTestId("publish-entry");
}
const tickEnd = () => fireEvent.click(within(screen.getByTestId("end-fields")).getAllByRole("checkbox")[0]!);
async function details(fake: Fake) {
  renderAt(`/admin/entries/${HERE}?locale=en&mode=edit`, fake);
  const drawer = await screen.findByTestId("editor-drawer-toggle").catch(() => null);
  if (screen.queryByRole("tab", { name: "Details" }) === null && drawer) fireEvent.click(drawer);
  fireEvent.click(await screen.findByRole("tab", { name: "Details" }));
}
const below = problem(422, "validation", "liveChildren", "The page still has live children", "Unpublish them first.", { errors: [{ pointer: "/children/0", code: "liveChildren", message: "It is live.", target: CHILD, locale: "en" }] });

describe("what stands in the way of an end time", () => {
  const error = (reason: string, errors: Json[] = [], extensions: { [key: string]: Json } = {}) => new AroniaError(toProblem(422, { title: "No", code: "validation", reason, detail: "No.", errors, ...extensions }));

  it("names each entry once, with how it is in the way", () => {
    expect(endRefusal(error("referenced", [{ pointer: "/referrers/0", code: "referenced", message: "", target: "a", locale: "en" }, { pointer: "/referrers/1", code: "referenced", message: "", target: "a", locale: "nb" }, { pointer: "/referrers/2", code: "referenced", message: "", target: "b" }]))).toEqual({
      kind: "entries", own: null, blockers: [{ entry: "a", locale: "en", how: "needs" }, { entry: "b", locale: null, how: "needs" }],
    });
    expect(endRefusal(error("mountInUse", [{ pointer: "/mounted/0", code: "mountInUse", message: "", entry: "m", locale: "en" }]))).toMatchObject({ blockers: [{ entry: "m", how: "mounted" }] });
    const conflict = { entry: "me", other: "it" };
    expect(endRefusal(error("publishUntilConflict", [{ pointer: "/entry", code: "publishUntilConflict", message: "", entry: "me", target: "it" }], conflict))).toMatchObject({ own: "me", blockers: [{ entry: "it", how: "endsSooner" }] });
    expect(endRefusal(error("publishUntilConflict", [{ pointer: "/children/0", code: "publishUntilConflict", message: "", entry: "it" }], conflict))).toMatchObject({ blockers: [{ entry: "it", how: "staysLonger" }] });
    expect(endRefusal(error("publishUntilConflict", [{ pointer: "/referrers/0", code: "publishUntilConflict", message: "", entry: "it", target: "me" }], conflict))).toMatchObject({ blockers: [{ entry: "it", how: "staysLonger" }] });
  });

  it("leaves what it doesn't know, or can't name, to the core's words", () => {
    expect(endRefusal(error("requiredMissing"))).toBeNull();
    expect(endRefusal(error("referenced"))).toBeNull();
    expect(endRefusal(new Error("No answer"))).toBeNull();
    expect(failedTakedown(null)).toBeNull();
    expect(failedTakedown({ reason: "publishUntilConflict", errors: [], extensions: { entry: "me", other: "it" } })).toMatchObject({ blockers: [{ entry: "it" }] });
    expect(failedTakedown({ reason: "referenced", errors: [{ pointer: "/referrers/0", target: "a" }] })).toMatchObject({ blockers: [{ entry: "a" }] });
    // Something a publish without an end time may be refused for too.
    expect(refusesEnd(error("breaksScheduled", [], { changeset: { id: "c", title: "C" } }), false)).toBe(false);
    expect(refusesEnd(error("breaksScheduled", [], { changeset: { id: "c", title: "C" } }), true)).toBe(true);
    expect(refusesEnd(error("publishUntilConflict"), false)).toBe(true);
  });
});

describe("an end time beside Publish", () => {
  it("is off until it is ticked, and then goes with the publish that was checked", async () => {
    const fake = host();
    await open(fake);
    expect(screen.queryByTestId("end-date")).toBeNull();
    expect(sent(fake, `/entries/${HERE}/publish`, true)).toEqual([{ with: [] }]);
    tickEnd();
    day("end", "2031-05-01");
    expect(screen.queryByTestId("end-languages")).toBeNull();
    await waitFor(() => expect(sent(fake, `/entries/${HERE}/publish`, true).at(-1)).toEqual({ with: [], publishUntil: iso("2031-05-01") }));
    await enabled("publish-confirm");
    expect(await axeViolations()).toEqual([]);
    await press("publish-confirm");
    await waitFor(() => expect(sent(fake, `/entries/${HERE}/publish`)).toEqual([{ with: [], publishUntil: iso("2031-05-01") }]));
  });

  it("sets both times in one scheduled request, and says when the second isn't after the first", async () => {
    const fake = host({ status: "unpublished" });
    await open(fake);
    await press("publish-schedule");
    day("schedule", "2031-04-01");
    tickEnd();
    day("end", "2031-03-01");
    expect((await screen.findByTestId("end-problem")).textContent).toContain("before it goes live");
    expect(screen.getByTestId<HTMLButtonElement>("publish-schedule-confirm").disabled).toBe(true);
    // One time zone for both.
    expect(screen.queryByTestId("end-zone")).toBeNull();
    day("end", "2031-05-01");
    await press("publish-schedule-confirm");
    await waitFor(() => expect(fake.changeset.state).toBe("scheduled"));
    expect(sent(fake, `/entries/${HERE}/publish-until`)).toEqual([{ publishUntil: iso("2031-05-01"), changeset: CS }]);
    expect(sent(fake, `/changesets/${CS}/schedule`)).toMatchObject([{ publishAt: iso("2031-04-01") }]);
    const order = fake.calls.filter((c) => c.method === "POST" && !isDry(c)).map(pathOf);
    expect(order.indexOf(`/entries/${HERE}/publish-until`)).toBeGreaterThan(order.indexOf(`/changesets/${CS}/entries`));
  });

  it("for some languages publishes through a request of its own, so both happen or neither", async () => {
    const fake = host({ locales: ["en", "nb"] });
    await open(fake);
    tickEnd();
    day("end", "2031-05-01");
    fireEvent.click(within(screen.getByTestId("end-languages")).getByRole("checkbox", { name: "English" }));
    await press("publish-confirm");
    await waitFor(() => expect(fake.changeset.state).toBe("published"));
    expect(sent(fake, `/entries/${HERE}/publish-until`)).toEqual([{ publishUntil: iso("2031-05-01"), locales: ["nb"], changeset: CS }]);
    expect(sent(fake, `/entries/${HERE}/publish`)).toEqual([]);
    expect((await screen.findByTestId("toast")).textContent).toContain("published");
  });

  it("needs a language where there are several", async () => {
    await open(host({ locales: ["en", "nb"] }));
    tickEnd();
    for (const name of ["English", "Norwegian Bokmål"]) fireEvent.click(within(screen.getByTestId("end-languages")).getByRole("checkbox", { name }));
    expect((await screen.findByTestId("end-problem")).textContent).toContain("Tick at least one language");
    expect(screen.getByTestId<HTMLButtonElement>("publish-confirm").disabled).toBe(true);
  });

  it("says what is in the way by name with a link, before anything is made, and lets go once it is unticked", async () => {
    const fake = host({ first: (call) => (pathOf(call) === `/entries/${HERE}/publish` && (call.body as { publishUntil?: string }).publishUntil ? below : undefined) });
    await open(fake);
    tickEnd();
    const refused = await screen.findByTestId("end-refused");
    await waitFor(() => expect(refused.textContent).toContain("Pages under Spring sale stay on the site: Seeds for spring."));
    expect(within(refused).getByRole("link", { name: "Seeds for spring" }).getAttribute("href")).toContain(CHILD);
    expect(refused.textContent).toContain("Move them, or give them an end time");
    for (const id of ["publish-confirm", "publish-schedule"]) expect(screen.getByTestId<HTMLButtonElement>(id).disabled).toBe(true);
    tickEnd();
    await enabled("publish-confirm");
    expect(screen.queryByTestId("end-refused")).toBeNull();
    expect(fake.changeset.title).toBe("");
  });

  it("isn't offered to somebody who may not set one", async () => {
    await open(host({ operations: operations.filter((o) => o !== "entries.setPublishUntil") }));
    expect(screen.queryByTestId("end-fields")).toBeNull();
  });
});

describe("an end time once it is live", () => {
  it("is set, changed and cancelled from the details, each after its dry run", async () => {
    const fake = host({ status: "published" });
    await details(fake);
    await press("end-set");
    day("end", "2031-05-01");
    await press("end-confirm");
    const said = await screen.findByTestId("publish-until");
    expect(said.textContent).toContain(en.dateTimeLong(iso("2031-05-01")));
    expect(await axeViolations()).toEqual([]);

    await press("end-change");
    // The time it has is nothing to save.
    expect(screen.getByTestId<HTMLButtonElement>("end-confirm").disabled).toBe(true);
    day("end", "2031-06-01", "10:30");
    await press("end-confirm");
    await waitFor(() => expect(screen.getByTestId("publish-until").textContent).toContain(en.dateTimeLong(iso("2031-06-01", "10:30"))));

    await press("end-cancel");
    expect((await screen.findByTestId("end-dialog")).textContent).toContain("Without an end time it stays");
    await press("end-confirm");
    await screen.findByTestId("end-set");
    expect(sent(fake, `/entries/${HERE}/publish-until`)).toEqual([iso("2031-05-01"), iso("2031-06-01", "10:30"), null].map((publishUntil) => ({ publishUntil, target: "shared" })));
  });

  it("names each language that goes sooner, wherever the form is", async () => {
    const fake = host({ status: "published", locales: ["en", "nb"], sys: { publishUntilEntry: LATE }, first: (call) => (pathOf(call) === `/entries/${HERE}` && urlOf(call).searchParams.get("locale") === "nb" ? { status: 200, body: { id: HERE, type: "article", locale: "nb", sys: { site: "main", status: "published", title: "Vårsalg", revision: 3, locales: ["en", "nb"], leases: [], publishUntilEntry: LATE, publishUntilLocale: EARLY }, fields: {} } } : undefined) });
    await details(fake);
    await waitFor(() => expect([...screen.getByTestId("publish-until").querySelectorAll("p")].map((p) => p.textContent)).toEqual([`${en.dateTimeLong(EARLY)} (Norwegian Bokmål)`, en.dateTimeLong(LATE)]));
    fireEvent.click(screen.getAllByTestId("end-cancel")[0]!);
    await press("end-confirm");
    await waitFor(() => expect(sent(fake, `/entries/${HERE}/publish-until`)).toEqual([{ publishUntil: null, locales: ["nb"], target: "shared" }]));
  });

  it("asks for approval where the change needs it, in a request with the end time and nothing else", async () => {
    const fake = host({ status: "published", first: (call) => (pathOf(call) === `/entries/${HERE}/publish-until` && !(call.body as { changeset?: string }).changeset ? problem(403, "refused", "approvalRequired", "It needs an approval.", "Ask for one.") : undefined) });
    await details(fake);
    await press("end-set");
    day("end", "2031-05-01");
    await screen.findByTestId("end-needs-approval");
    await press("end-confirm");
    await waitFor(() => expect(fake.changeset.state).toBe("in_review"));
    expect(fake.changeset.title).toBe("End time for Spring sale");
    expect(sent(fake, `/entries/${HERE}/publish-until`)).toEqual([{ publishUntil: iso("2031-05-01"), changeset: CS }]);
    expect(sent(fake, `/changesets/${CS}/entries`)).toEqual([]);
    await waitFor(() => expect(screen.queryByTestId("end-dialog")).toBeNull());
  });

  it("says over the bar that it couldn't be taken down, why, and that it is tried again", async () => {
    const fake = host({ status: "published", sys: { publishUntilEntry: "2026-11-20T08:00:00Z", publishUntilFailed: { title: "No", reason: "liveChildren", errors: [{ pointer: "/children/0", code: "liveChildren", message: "", target: CHILD, locale: "en" }] } } });
    renderAt(`/admin/entries/${HERE}?locale=en&mode=edit`, fake);
    const note = await screen.findByTestId("end-failed");
    await waitFor(() => expect(within(note).getByRole("link", { name: "Seeds for spring" })).toBeTruthy());
    expect(note.textContent).toContain("Aronia tries again by itself");
    expect(await axeViolations()).toEqual([]);
    fireEvent.click(within(note).getByTestId("end-failed-change"));
    // The time that has passed isn't offered again.
    await enabled("end-confirm");
  });
});

describe("the draft's newer changes", () => {
  const taken = (locale: string, fields: string[], replaced: string[] = []): Json => ({ entry: HERE, locale, fields, replaced });
  const layer = (state: string): Json => ({ changeset: { id: CS, title: "Spring campaign", kind: "named", state, owner: ola }, locale: "en", revision: 2, changedFields: ["summary"], conflicts: 0, updatedBy: ola, updatedAt: "2026-11-29T09:00:00Z" });
  const newer: Json = { changeset: null, locale: "en", revision: 3, changedFields: ["heading"], conflicts: 0, updatedBy: ola, updatedAt: "2026-11-29T10:00:00Z" };
  const behind = (approvalRequired: boolean) => {
    const fake: Fake = host({
      made: { title: "Spring campaign", state: "scheduled", publishAt: LATE }, locales: ["en", "nb"], drafts: [layer("scheduled"), newer],
      first: (call) => {
        if (pathOf(call) !== `/changesets/${CS}/update-scheduled`) return undefined;
        const asked = (call.body as { locales?: string[] }).locales;
        if (!isDry(call) && approvalRequired) fake.changeset.state = "in_review";
        return {
          status: 200, headers: { "aronia-confirm-token": "ct_up" },
          body: { changeset: { id: CS, title: "Spring campaign", state: approvalRequired ? "in_review" : "scheduled", publishAt: LATE }, publishAt: LATE, updated: true, approvalRequired, taken: [taken("en", ["heading"], ["heading"]), ...(asked?.includes("nb") ? [taken("nb", ["summary"])] : [])], warnings: asked ? [] : [{ code: "localeLeftOut", path: null, message: "nb was left out." }] },
        };
      },
    });
    return fake;
  };

  it("are said over the bar, and taken into what is scheduled with the languages that are ticked", async () => {
    const fake = behind(false);
    renderAt(`/admin/entries/${HERE}?locale=en&mode=edit`, fake);
    await waitFor(() => expect(screen.getByTestId("sent-note").textContent).toContain("newer changes"));
    await press("sent-update");
    await waitFor(() => expect(screen.getByTestId("update-taken").textContent).toContain("Heading"));
    expect(screen.getByTestId("update-replaced").textContent).toContain("Heading");
    expect(await axeViolations()).toEqual([]);
    fireEvent.click(within(screen.getByTestId("update-left")).getByRole("checkbox", { name: "Norwegian Bokmål" }));
    await waitFor(() => expect(screen.getByTestId("update-taken").textContent).toContain("Summary"));
    await press("update-confirm");
    await waitFor(() => expect(sent(fake, `/changesets/${CS}/update-scheduled`)).toEqual([{ entries: [HERE], locales: ["en", "nb"] }]));
    expect((await screen.findByTestId("toast")).textContent).toContain("Spring campaign");
  });

  it("say that somebody has to approve them again, before they are taken in", async () => {
    const fake = behind(true);
    renderAt(`/admin/entries/${HERE}?locale=en&mode=edit`, fake);
    await press("sent-update");
    expect((await screen.findByTestId("update-approval")).textContent).toContain("isn't scheduled until");
    fireEvent.click(screen.getByRole("button", { name: "Update and ask for approval" }));
    await waitFor(() => expect(screen.getByTestId("approval-note").textContent).toContain("Sent for approval"));
  });
});
