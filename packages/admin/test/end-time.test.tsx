// When an entry is taken off the site (docs/spec/13-admin.md#publishing): chosen beside Publish, changed and cancelled once it is
// live, asked for where it needs approval, refused by name, failed, and the draft's newer changes taken into what is scheduled.
import { cleanup, fireEvent, screen, waitFor, within } from "@testing-library/react";
import { afterEach, beforeEach, describe, expect, it } from "vitest";
import { AroniaError, toProblem } from "@aronia-cms/client";
import { endRefusal, failedTakedown, refusesEnd } from "../src/model/endTime.js";
import { formatHere } from "../src/pages/changeset/zones.js";
import { CS, HERE, CHILD, LATE, EARLY, urlOf, pathOf, isDry, operations, ola, host, sent, enabled, press, day, iso, open, tickEnd, details, below, manifest, type Fake } from "./endTimeHost.js";
import { axeViolations, problem, renderAt, sizeWindow, type Json } from "./harness.js";

beforeEach(() => sizeWindow());
afterEach(() => {
  cleanup();
  localStorage.clear();
  sessionStorage.clear();
});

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
    // Asked before anything moved, and only what is ticked moves.
    expect(sent(fake, `/entries/${HERE}/publish`, true)).toContainEqual({ with: [], locales: ["en"], publishUntil: iso("2031-05-01"), publishUntilLocales: ["nb"] });
    expect(sent(fake, `/changesets/${CS}/entries`)).toEqual([{ entry: HERE, parts: ["en"], move: true, baseRevision: 3 }]);
    expect((await screen.findByTestId("toast")).textContent).toContain("published");
  });

  it("for some languages of a matched list, names the unticked one that goes along before anything moves", async () => {
    const matched = JSON.parse(JSON.stringify(manifest)) as { types: { fields: Json[] }[] };
    matched.types[0]!.fields.push({ key: "items", kind: "components", label: "Items", localized: true, matched: true, components: [] });
    const draft = (locale: string, revision: number): Json => ({ changeset: null, locale, revision, changedFields: ["summary"], conflicts: 0, updatedBy: ola, updatedAt: "2026-11-29T09:00:00Z" });
    const fake = host({
      locales: ["en", "nb"],
      drafts: [draft("en", 3), draft("nb", 5)],
      first: (call) => (pathOf(call) === "/schema" ? { status: 200, body: { hash: "h", applied: true, appliedHash: "h", manifest: matched as unknown as Json } } : undefined),
    });
    await open(fake);
    tickEnd();
    day("end", "2031-05-01");
    fireEvent.click(within(screen.getByTestId("end-languages")).getByRole("checkbox", { name: "English" }));
    await press("publish-confirm");
    expect((await screen.findByTestId("publish-request-languages")).textContent).toContain("Norwegian Bokmål");
    expect(sent(fake, `/changesets/${CS}/entries`)).toEqual([]);
    await press("publish-request-anyway");
    await waitFor(() => expect(sent(fake, `/changesets/${CS}/entries`)).toEqual([{ entry: HERE, parts: ["en", "nb"], move: true, baseRevision: 5 }]));
  });

  it("for the whole entry says so beside the languages that are published", async () => {
    const fake = host({ locales: ["en", "nb"] });
    await open(fake);
    tickEnd();
    day("end", "2031-05-01");
    const input = { with: [], locales: ["en"], publishUntil: iso("2031-05-01"), publishUntilLocales: [] };
    await waitFor(() => expect(sent(fake, `/entries/${HERE}/publish`, true).at(-1)).toEqual(input));
    await press("publish-confirm");
    await waitFor(() => expect(sent(fake, `/entries/${HERE}/publish`)).toEqual([input]));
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
    expect(said.textContent).toContain(formatHere(iso("2031-05-01"), "en"));
    expect(await axeViolations()).toEqual([]);

    await press("end-change");
    // The time it has is nothing to save.
    expect(screen.getByTestId<HTMLButtonElement>("end-confirm").disabled).toBe(true);
    day("end", "2031-06-01", "10:30");
    await press("end-confirm");
    await waitFor(() => expect(screen.getByTestId("publish-until").textContent).toContain(formatHere(iso("2031-06-01", "10:30"), "en")));

    await press("end-cancel");
    expect((await screen.findByTestId("end-dialog")).textContent).toContain("Without an end time it stays");
    await press("end-confirm");
    await screen.findByTestId("end-set");
    expect(sent(fake, `/entries/${HERE}/publish-until`)).toEqual([iso("2031-05-01"), iso("2031-06-01", "10:30"), null].map((publishUntil) => ({ publishUntil, target: "shared" })));
  });

  it("names each language that goes sooner, wherever the form is", async () => {
    const fake = host({ status: "published", locales: ["en", "nb"], sys: { publishUntilEntry: LATE }, first: (call) => (pathOf(call) === `/entries/${HERE}` && urlOf(call).searchParams.get("locale") === "nb" ? { status: 200, body: { id: HERE, type: "article", locale: "nb", sys: { site: "main", status: "published", title: "Vårsalg", revision: 3, locales: ["en", "nb"], leases: [], publishUntilEntry: LATE, publishUntilLocale: EARLY }, fields: {} } } : undefined) });
    await details(fake);
    await waitFor(() => expect([...screen.getByTestId("publish-until").querySelectorAll("p")].map((p) => p.textContent)).toEqual([`${formatHere(EARLY, "en")} (Norwegian Bokmål)`, formatHere(LATE, "en")]));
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

describe("what a date field can't read", () => {
  it("says so in the publish dialog's Schedule step, for both dates and times", async () => {
    await open(host());
    await press("publish-schedule");
    tickEnd();
    const cases: readonly (readonly [string, string, string])[] = [
      ["schedule-date", "schedule-date-unreadable", "Enter a date that exists, with day, month and year."],
      ["schedule-time", "schedule-time-unreadable", "Enter a time with hours and minutes."],
      ["end-date", "end-date-unreadable", "Enter a date that exists, with day, month and year."],
      ["end-time", "end-time-unreadable", "Enter a time with hours and minutes."],
    ];
    for (const [testId, messageId, message] of cases) {
      const input = screen.getByTestId<HTMLInputElement>(testId);
      fireEvent.change(input, { target: { value: "" } });
      Object.defineProperty(input, "validity", { configurable: true, value: { badInput: true } });
      fireEvent.input(input);
      fireEvent.keyUp(input);
      expect(screen.queryByTestId(messageId)).toBeNull();
      fireEvent.blur(input);
      const said = screen.getByTestId(messageId);
      expect(said.textContent).toBe(message);
      expect(input.getAttribute("aria-invalid")).toBe("true");
      expect(input.getAttribute("aria-describedby")!.split(" ")).toContain(said.id);
    }
    expect(await axeViolations()).toEqual([]);
  });
});

describe("an end time in an approved request", () => {
  const openDetails = async () => {
    const drawer = await screen.findByTestId("editor-drawer-toggle").catch(() => null);
    if (screen.queryByRole("tab", { name: "Details" }) === null && drawer) fireEvent.click(drawer);
    fireEvent.click(await screen.findByRole("tab", { name: "Details" }));
  };
  const inChangeset = (state: string, sys: { [key: string]: Json } = {}) => host({ status: "published", sys, made: { title: "Spring campaign", state } });

  it.each([
    ["set", {}, "end-set"],
    ["change", { publishUntilEntry: LATE }, "end-change"],
    ["cancel", { publishUntilEntry: LATE }, "end-cancel"],
  ] as const)("says in the %s dialog that an approved request needs approval again", async (_action, sys, button) => {
    const fake = inChangeset("approved", sys);
    renderAt(`/admin/entries/${HERE}?locale=en&mode=edit&changeset=${CS}`, fake);
    await openDetails();
    await waitFor(() => expect(screen.getByTestId("working-in").textContent).toContain("Spring campaign"));
    await press(button);
    const notice = await screen.findByTestId("end-drops-approval");
    expect(notice.textContent).toBe("The request is approved. With this change it has to be approved again.");
    expect(notice.getAttribute("role")).toBe("status");
    expect(screen.getByTestId("end-dialog").textContent).toContain("The change goes into the request you work in, and counts when that is published.");
    expect(await axeViolations()).toEqual([]);
  });

  it.each(["open", "in_review"])("says nothing about approval in a %s request", async (state) => {
    const fake = inChangeset(state);
    renderAt(`/admin/entries/${HERE}?locale=en&mode=edit&changeset=${CS}`, fake);
    await openDetails();
    await waitFor(() => expect(screen.getByTestId("working-in").textContent).toContain("Spring campaign"));
    await press("end-set");
    await screen.findByText("The change goes into the request you work in, and counts when that is published.");
    expect(screen.queryByTestId("end-drops-approval")).toBeNull();
    expect(await axeViolations()).toEqual([]);
  });

  it("says nothing about approval in the shared draft", async () => {
    const fake = host({ status: "published" });
    renderAt(`/admin/entries/${HERE}?locale=en&mode=edit`, fake);
    await openDetails();
    await press("end-set");
    await screen.findByTestId("end-dialog");
    expect(screen.queryByTestId("end-drops-approval")).toBeNull();
    expect(await axeViolations()).toEqual([]);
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
