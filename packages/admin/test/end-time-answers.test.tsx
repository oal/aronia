// What the admin says of an end time, or of an update of what is scheduled, when it is refused, waits for approval or failed, and
// while somebody else is writing (docs/spec/13-admin.md#publishing).
import { cleanup, fireEvent, screen, waitFor, within } from "@testing-library/react";
import { afterEach, beforeEach, describe, expect, it } from "vitest";
import { AroniaError, toProblem } from "@aronia-cms/client";
import { allFailed, endRefusal } from "../src/model/endTime.js";
import { formatHere } from "../src/pages/changeset/zones.js";
import { BASE, below, CHILD, CS, day, details, EARLY, enabled, HERE, host, isDry, iso, LATE, ola, open, pathOf, press, sent, tickEnd, urlOf, type Fake } from "./endTimeHost.js";
import { axeViolations, fakeHost, problem, renderAt, sizeWindow, type Answer, type Call, type Json } from "./harness.js";
import { ids, libraryHost } from "../testing/fixtures.js";

beforeEach(() => sizeWindow());
afterEach(() => {
  cleanup();
  localStorage.clear();
  sessionStorage.clear();
});

const OTHER = "0195f3b0-1a2b-7c3d-8e4f-5a6b7c8d9e52";
const layerOf = (id: string, title: string, state: string): Json => ({ id, title, kind: "named", state, owner: ola });
const draftIn = (changeset: Json, locale: string | null, changedFields: string[]): Json => ({ changeset, locale, revision: 2, changedFields, conflicts: 0, updatedBy: ola, updatedAt: "2026-11-29T09:00:00Z" });
const edit = `/admin/entries/${HERE}?locale=en&mode=edit`;
const asks = problem(403, "refused", "approvalRequired", "It needs an approval.", "Ask for one.");
const approvalAnd = (error: Json, extensions: { [key: string]: Json } = {}) =>
  problem(403, "refused", "approvalRequired", "It needs an approval.", "Ask for one.", { errors: [{ pointer: "/entry", code: "approvalRequired", message: "", entry: HERE }, error], ...extensions });
const childError: Json = { pointer: "/children/0", code: "liveChildren", message: "It is live.", entry: HERE, target: CHILD, locale: "en" };

/** An entry in another language than the one that is open, as the host reads it. */
const inNorwegian = (sys: { [key: string]: Json }) => (call: Call): Answer | undefined =>
  pathOf(call) === `/entries/${HERE}` && call.method === "GET" && urlOf(call).searchParams.get("locale") === "nb" && urlOf(call).searchParams.get("changeset") === null
    ? { status: 200, body: { id: HERE, type: "article", locale: "nb", sys: { site: "main", status: "published", title: "Vårsalg", revision: 3, locales: ["en", "nb"], leases: [], ...sys }, fields: {} } }
    : undefined;

describe("updating what is scheduled", () => {
  const dialog = async (answer: (call: Call, fake: Fake) => Answer, drafts: Json[] = [], also: (call: Call) => Answer | undefined = () => undefined) => {
    const fake: Fake = host({
      made: { title: "Spring campaign", state: "scheduled", publishAt: LATE }, drafts: [draftIn(layerOf(CS, "Spring campaign", "scheduled"), "en", ["summary"]), draftIn(null, "en", ["summary"]), ...drafts],
      first: (call) => (pathOf(call) === `/changesets/${CS}/update-scheduled` ? answer(call, fake) : also(call)),
    });
    renderAt(edit, fake);
    // Each request that is behind the draft offers it: the first is the one this is about.
    fireEvent.click((await screen.findAllByTestId("sent-update"))[0]!);
    return { fake, at: await screen.findByTestId("update-scheduled-dialog") };
  };
  const takes = (more: { [key: string]: Json } = {}): Answer => ({
    status: 200, headers: { "aronia-confirm-token": "ct" },
    body: { changeset: { id: CS, title: "Spring campaign", state: "scheduled", publishAt: LATE }, publishAt: LATE, updated: true, approvalRequired: false, taken: [{ entry: HERE, locale: "en", fields: ["summary"], replaced: [] }], warnings: [], ...more },
  });

  it("says who is still writing, and takes their text in only when the person says so again", async () => {
    const { fake, at } = await dialog(() => takes({ warnings: [{ code: "leasedBy", path: null, message: "Kari Hansen is editing the shared draft." }] }), [], (call) =>
      pathOf(call) === `/entries/${HERE}` && urlOf(call).searchParams.get("changeset") === CS
        ? { status: 200, body: { id: HERE, type: "article", locale: "en", sys: { site: "main", status: "published", title: "Spring sale", revision: 3, locales: ["en"], leases: [{ locale: null, layer: null, actor: { kind: "user", id: "kari@example.com" }, name: "Kari Hansen", since: "2026-11-29T09:00:00Z", expiresAt: "2026-11-29T09:02:00Z" }] }, fields: {} } }
        : undefined,
    );
    await press("update-confirm");
    await waitFor(() => expect(screen.getByTestId("update-leased").textContent).toMatch(/Kari Hansen is editing .+ now\./));
    expect(sent(fake, `/changesets/${CS}/update-scheduled`)).toEqual([]);
    expect(await axeViolations()).toEqual([]);
    fireEvent.click(within(at).getByRole("button", { name: "Back" }));
    expect(screen.queryByTestId("update-leased")).toBeNull();
    await press("update-confirm");
    fireEvent.click(within(at).getByRole("button", { name: "Take it in anyway" }));
    await waitFor(() => expect(sent(fake, `/changesets/${CS}/update-scheduled`)).toHaveLength(1));
  });

  it("names the request that goes live first and changes the same field, with a link that closes the dialog", async () => {
    const earlier = { id: OTHER, title: "Opening week", state: "scheduled", publishAt: EARLY };
    const { at } = await dialog(
      () => problem(409, "conflict", "fieldConflict", `'summary' (en) of '${HERE}' changed`, "Resolve each conflict (drafts.resolveConflicts).", { errors: [{ pointer: "/fields/summary", code: "fieldConflict", message: "Changed on both sides", entry: HERE, locale: "en" }] }),
      [draftIn(layerOf(OTHER, "Opening week", "scheduled"), "en", ["summary"])],
      (call) => (pathOf(call) === `/changesets/${OTHER}` ? { status: 200, body: { ...earlier, kind: "named", owner: ola, version: 1, contentHash: "h", entries: [], authors: [], warnings: [], review: null } } : undefined),
    );
    const clash = await screen.findByTestId("update-clash");
    await waitFor(() => expect(clash.textContent).toContain("Opening week goes live first and changes the same: Summary. Update that one first."));
    expect(at.textContent).not.toContain("drafts.resolveConflicts");
    expect(at.textContent).not.toContain(HERE);
    fireEvent.click(within(clash).getByRole("link", { name: "Opening week" }));
    await waitFor(() => expect(screen.queryByTestId("update-scheduled-dialog")).toBeNull());
  });

  it("says that it went live meanwhile, with nothing to try again", async () => {
    const { at } = await dialog((_, fake) => {
      fake.changeset.state = "published";
      return problem(409, "conflict", "changesetNotOpen", "The changeset is published.", "", { changeset: CS });
    });
    expect((await screen.findByTestId("update-over")).textContent).toBe("It is already live. Publish the newer changes instead.");
    expect(within(at).getAllByRole("button").map((b) => b.textContent)).toEqual(["Close"]);
  });

  it("doesn't promise a time where somebody has to approve it first", async () => {
    const { at } = await dialog(() => takes({ approvalRequired: true }));
    await screen.findByTestId("update-approval");
    expect(at.textContent).toContain("someone has to approve it again");
    expect(at.textContent).not.toContain("as before");
  });
});

describe("a takedown that failed", () => {
  const PASSED = "2026-11-20T08:00:00Z";
  const failure: Json = { title: "Object reference not set to an instance", detail: "Internal: x.y", reason: "internal" };

  it("is found in every language, once each", () => {
    const whole = { publishUntilEntry: PASSED, publishUntilFailed: { reason: "referenced" } };
    expect(allFailed([{ locale: "en", ...whole }, { locale: "nb", ...whole }])).toMatchObject([{ locale: null, at: PASSED }]);
    expect(allFailed([{ locale: "en" }, { locale: "nb", publishUntilEntry: LATE, publishUntilLocale: PASSED, publishUntilFailed: { reason: "referenced" } }])).toMatchObject([{ locale: "nb", at: PASSED }]);
  });

  it("says which language, and what to do in the admin's own words where the reason isn't known", async () => {
    const fake = host({ status: "published", locales: ["en", "nb"], first: inNorwegian({ publishUntilLocale: PASSED, publishUntilFailed: failure }) });
    renderAt(edit, fake);
    const note = await screen.findByTestId("end-failed");
    expect(note.textContent).toContain("Spring sale in Norwegian Bokmål was to be taken off the site");
    expect(note.textContent).toContain("Try to unpublish it yourself, or pick another time.");
    for (const raw of ["Object reference", "Internal"]) expect(note.textContent).not.toContain(raw);
    fireEvent.click(within(note).getByTestId("end-failed-cancel"));
    await press("end-confirm");
    await waitFor(() => expect(sent(fake, `/entries/${HERE}/publish-until`)).toEqual([{ publishUntil: null, locales: ["nb"], target: "shared" }]));
  });

  it("is opened from Today in the language that failed, and promises no reason where there is none", async () => {
    const base = libraryHost();
    const row = { id: ids.oldExhibition, type: "landingPage", locale: "en", title: "Winter exhibition", status: "published", site: "main", url: "/winter-exhibition", locales: ["en", "nb"], updatedAt: PASSED };
    const fake = fakeHost((call) => {
      const at = urlOf(call);
      if (at.pathname === `${BASE}/entries` && at.searchParams.get("publishUntilFailed") === "true") return { status: 200, body: { items: [row], next: null } };
      if (at.pathname === `${BASE}/entries/${ids.oldExhibition}` && at.searchParams.get("locale") === "nb")
        return { status: 200, body: { id: ids.oldExhibition, type: "landingPage", locale: "nb", sys: { site: "main", status: "published", title: "Vinterutstilling", locales: ["en", "nb"], leases: [], publishUntilLocale: PASSED, publishUntilFailed: failure }, fields: {} } };
      return base(call);
    });
    renderAt("/admin/changesets", fake);
    fireEvent.click(await screen.findByRole("tab", { name: /^Today/ }));
    const link = await screen.findByTestId("today-takedown");
    await waitFor(() => expect(link.getAttribute("href")).toBe(`/admin/entries/${ids.oldExhibition}?locale=nb`));
    expect(link.textContent).toContain("Winter exhibition in Norwegian Bokmål");
    expect(link.textContent).toContain(formatHere(PASSED, "en"));
    expect(link.textContent).not.toMatch(/why|Object reference/);
  });
});

describe("a refusal, by what the person did", () => {
  const conflict = (pointer = "/entry") => ({ errors: [{ pointer, code: "publishUntilConflict", message: "", entry: HERE, target: CHILD, locale: "en" }], entry: HERE, other: CHILD });
  const refuses = (path: string, extra: { [key: string]: Json }, child?: Answer) => (call: Call): Answer | undefined =>
    pathOf(call) === `/entries/${HERE}/${path}` && !(call.body as { publishUntil?: string }).publishUntil ? problem(422, "validation", "publishUntilConflict", "No", "", extra) : pathOf(call) === `/entries/${CHILD}` ? child : undefined;

  it("publishing without an end time points to the tick, and doesn't speak of taking it off", async () => {
    const fake = host({ first: refuses("publish", conflict()) });
    renderAt(edit, fake);
    await press("editor-publish");
    const refused = await screen.findByTestId("end-refused");
    await waitFor(() => expect(refused.textContent).toContain("Seeds for spring"));
    expect(refused.textContent).toContain("It can't be published without an end time");
    expect(refused.textContent).toContain("Tick that it is taken off the site at a set time");
    expect(refused.textContent).not.toContain("can't be taken off");
  });

  it("cancelling an end time says what it can't outlast", async () => {
    const fake = host({ status: "published", sys: { publishUntilEntry: LATE }, first: refuses("publish-until", conflict()) });
    await details(fake);
    await press("end-cancel");
    const refused = await screen.findByTestId("end-refused");
    await waitFor(() => expect(refused.textContent).toContain("It can't stay longer than Seeds for spring"));
    expect(refused.textContent).toContain("Keep the end time");
    expect(screen.getByTestId<HTMLButtonElement>("end-confirm").disabled).toBe(true);
  });

  const refusedBy = async (child: Answer) => {
    await open(host({ first: (call) => (pathOf(call) === `/entries/${HERE}/publish` && (call.body as { publishUntil?: string }).publishUntil ? below : pathOf(call) === `/entries/${CHILD}` ? child : undefined) }));
    tickEnd();
    return screen.findByTestId("end-refused");
  };

  it("calls what has no title by its type", async () => {
    const refused = await refusedBy({ status: 200, body: { id: CHILD, type: "article", locale: "en", sys: { site: "main", status: "published", title: null, revision: 1, locales: ["en"], leases: [] }, fields: {} } });
    expect(await within(refused).findByRole("link", { name: "Article" })).toBeTruthy();
    expect(refused.textContent).not.toContain("Untitled");
  });

  it("names nothing the person can't read, and links nowhere", async () => {
    const refused = await refusedBy(problem(404, "notFound", "entry", "There is no entry.", ""));
    await waitFor(() => expect(refused.textContent).toContain("Pages under Spring sale stay on the site: content you don't have access to."));
    expect(within(refused).queryByRole("link")).toBeNull();
  });
});

describe("an end time that needs approval", () => {
  const publishUntilIn = (state: string): Json[] => [{ changeset: layerOf(CS, "End time for Spring sale", state), locale: null, kind: "publishUntil" }];
  const inRequest = (call: Call): Answer | undefined =>
    pathOf(call) === `/entries/${HERE}` && urlOf(call).searchParams.get("changeset") === CS ? { status: 200, body: { id: HERE, type: "article", locale: "en", sys: { site: "main", status: "published", title: "Spring sale", revision: 3, locales: ["en"], leases: [], publishUntilEntry: LATE, publishUntilChanged: true }, fields: {} } } : undefined;

  it.each([["in_review", "is waiting for approval", "is approved and published"], ["approved", "is approved, and doesn't count yet", "It is approved."]])("is on the page while it is %s, with its time and the request", async (state, over, inDetails) => {
    const fake = host({ status: "published", drafts: [], changes: publishUntilIn(state), made: { title: "End time for Spring sale", state }, first: inRequest });
    await details(fake);
    const when = formatHere(LATE, "en");
    const waits = await screen.findByTestId("end-waits");
    expect(waits.textContent).toContain(`Taken off ${when}, once End time for Spring sale`);
    expect(waits.textContent).toContain(inDetails);
    expect(within(waits).getByRole("link").getAttribute("href")).toContain(CS);
    const note = screen.getByTestId("sent-note");
    expect(note.textContent).toContain(`Taking Spring sale off the site ${when} ${over}`);
    expect(note.textContent).not.toContain("Changes to");
    expect(await axeViolations()).toEqual([]);
  });

  it("isn't asked for when the core refuses the time, which it says beside the approval", async () => {
    expect(endRefusal(new AroniaError(toProblem(403, { title: "", code: "refused", reason: "approvalRequired", errors: [{ pointer: "/entry", code: "approvalRequired", message: "" }, childError] })))).toMatchObject({ blockers: [{ entry: CHILD, how: "below" }] });
    const fake = host({ status: "published", first: (call) => (pathOf(call) === `/entries/${HERE}/publish-until` ? asks : pathOf(call) === `/entries/${HERE}/publish` ? approvalAnd(childError) : undefined) });
    await details(fake);
    await press("end-set");
    day("end", "2031-05-01");
    await waitFor(() => expect(screen.getByTestId("end-refused").textContent).toContain("Seeds for spring"));
    expect(screen.getByTestId<HTMLButtonElement>("end-confirm").disabled).toBe(true);
    expect(sent(fake, `/entries/${HERE}/publish`, true).at(-1)).toEqual({ with: [], locales: [], invariant: false, publishUntil: iso("2031-05-01") });
    expect(fake.changeset.title).toBe("");
  });

  it("isn't asked for beside Publish either, where the approval stays the way", async () => {
    const fake = host({ first: (call) => (pathOf(call) === `/entries/${HERE}/publish` ? ((call.body as { publishUntil?: string }).publishUntil ? approvalAnd(childError) : asks) : undefined) });
    renderAt(edit, fake);
    await press("editor-publish");
    await enabled("publish-request-confirm");
    tickEnd();
    await waitFor(() => expect(screen.getByTestId("end-refused").textContent).toContain("Seeds for spring"));
    expect(screen.getByTestId<HTMLButtonElement>("publish-request-confirm").disabled).toBe(true);
    expect(screen.getByTestId("publish-needs-approval")).toBeTruthy();
  });

  it("leaves no request behind when asking is refused", async () => {
    let abandoned = 0;
    const fake: Fake = host({
      status: "published", sys: { publishUntilEntry: LATE },
      first: (call) => {
        if (pathOf(call) === `/entries/${HERE}/publish-until` && !(call.body as { changeset?: string }).changeset) return asks;
        if (pathOf(call) === `/changesets/${CS}/request-review`) return problem(422, "validation", "publishUntilConflict", "No", "", { errors: [{ pointer: "/entry", code: "publishUntilConflict", message: "", entry: HERE, target: CHILD }], entry: HERE, other: CHILD });
        if (pathOf(call) === `/changesets/${CS}/abandon`) return isDry(call) ? { status: 200, headers: { "aronia-confirm-token": "ab" }, body: {} } : (abandoned++, { status: 200, body: {} });
        return undefined;
      },
    });
    await details(fake);
    await press("end-cancel");
    await press("end-confirm");
    await waitFor(() => expect(screen.getByTestId("end-refused").textContent).toContain("It can't stay longer than Seeds for spring"));
    await waitFor(() => expect(abandoned).toBe(1));
    expect(screen.queryByText(/nobody is asked to approve it yet/)).toBeNull();
    fireEvent.click(screen.getByRole("button", { name: "Keep the end time" }));
    await waitFor(() => expect(screen.queryByTestId("end-dialog")).toBeNull());
    expect(abandoned).toBe(1);
  });

  // Nobody answers the asking: the request is there, and the dialog offers it until it is closed.
  const row = (id: string, parts: Json[], kind: string | null): Json => ({ id, type: "article", title: "Seeds", created: false, parts, changes: kind === null ? [] : [{ kind, locale: null }] });
  const part: Json = { locale: "en", revision: 1, changedFields: ["summary"], conflicts: [] };
  it.each([
    ["drops a request that has only the end time", [row(HERE, [], "publishUntil")], 1],
    ["keeps a request somebody wrote another entry in", [row(HERE, [], "publishUntil"), row(CHILD, [part], null)], 0],
    ["keeps a request somebody wrote in the same entry in", [row(HERE, [part], "publishUntil")], 0],
    ["keeps a request that has another change of the entry", [row(HERE, [], "publishUntil"), row(HERE, [], "unpublish")], 0],
  ])("%s, when asking got no answer and the dialog is closed", async (_, entries, dropped) => {
    let abandoned = 0;
    let read = 0;
    const fake: Fake = host({
      status: "published", sys: { publishUntilEntry: LATE },
      first: (call) => {
        if (pathOf(call) === `/entries/${HERE}/publish-until` && !(call.body as { changeset?: string }).changeset) return asks;
        if (pathOf(call) === `/changesets/${CS}/request-review`) throw new TypeError("Failed to fetch");
        if (pathOf(call) === `/changesets/${CS}/abandon`) return isDry(call) ? { status: 200, headers: { "aronia-confirm-token": "ab" }, body: {} } : (abandoned++, { status: 200, body: {} });
        if (pathOf(call) === `/changesets/${CS}` && call.method === "GET") return (read++, { status: 200, body: { id: CS, title: "End", state: "open", version: 7, publishAt: null, contentHash: "h", entries } });
        return undefined;
      },
    });
    await details(fake);
    await press("end-cancel");
    await press("end-confirm");
    await waitFor(() => expect(read).toBeGreaterThan(0));
    const before = read;
    fireEvent.click(await waitFor(() => {
      const keep = screen.getByRole<HTMLButtonElement>("button", { name: "Keep the end time" });
      expect(keep.disabled).toBe(false);
      return keep;
    }));
    await waitFor(() => expect(read).toBeGreaterThan(before));
    await waitFor(() => expect(screen.queryByTestId("end-dialog")).toBeNull());
    await new Promise((done) => setTimeout(done, 50));
    expect(abandoned).toBe(dropped);
  });
});

describe("the publish dialog", () => {
  it("lists every language's end time", async () => {
    const fake = host({ locales: ["en", "nb"], sys: { publishUntilEntry: LATE }, first: inNorwegian({ publishUntilEntry: LATE, publishUntilLocale: EARLY }) });
    await open(fake);
    await waitFor(() => expect([...screen.getByTestId("publish-facts").querySelectorAll('[data-testid="publish-until"] p')].map((p) => p.textContent)).toEqual([`${formatHere(EARLY, "en")} (Norwegian Bokmål)`, formatHere(LATE, "en")]));
  });

  it("says that a live page goes down before the day it is scheduled for, and comes back without an end", async () => {
    await open(host({ sys: { publishUntilEntry: EARLY } }));
    await press("publish-schedule");
    day("schedule", "2031-04-01");
    expect(screen.queryByTestId("publish-ends-first")).toBeNull();
    day("schedule", "2031-06-01");
    const said = (await screen.findByTestId("publish-ends-first")).textContent;
    expect(said).toContain(formatHere(EARLY, "en"));
    expect(said).toContain("It has no end time then.");
  });

  it("says the end time with what was published", async () => {
    await open(host());
    tickEnd();
    day("end", "2031-05-01");
    await waitFor(() => expect(screen.getByTestId("publish-until").textContent).toBe(formatHere(iso("2031-05-01"), "en")));
    await press("publish-confirm");
    expect((await screen.findByTestId("toast")).textContent).toContain(`Spring sale is taken off the site ${formatHere(iso("2031-05-01"), "en")}.`);
  });
});

it("gives the focus to Change… once an end time is saved", async () => {
  await details(host({ status: "published" }));
  const button = await enabled("end-set");
  button.focus();
  fireEvent.click(button);
  day("end", "2031-05-01");
  await press("end-confirm");
  await waitFor(() => expect(document.activeElement).toBe(screen.getByTestId("end-change")));
});

