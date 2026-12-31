// The entry's publish dialog (docs/spec/13-admin.md#publishing): what it lists and ticks, what the one dry run says of each
// ticked entry, one entry and several, asking for approval and scheduling, each step that can fail, and who sees what.
import { cleanup, fireEvent, screen, waitFor, within } from "@testing-library/react";
import { afterEach, describe, expect, it } from "vitest";
import { readRecent } from "../src/model/recent.js";
import { formatHere } from "../src/pages/changeset/zones.js";
import { ADMIN_CLIENT, accessOf, axeViolations, fakeHost, problem, renderAt, type Answer, type Call, type Json } from "./harness.js";

afterEach(() => {
  cleanup();
  localStorage.clear();
  sessionStorage.clear();
});

const BASE = "/api/authoring/v1";
const CS = "0195f3b0-1a2b-7c3d-8e4f-5a6b7c8d9e51";
const id = (n: number) => `0195f3b0-1a2b-7c3d-8e4f-${(0xe00 + n).toString(16).padStart(12, "0")}`;
const HERE = id(1);
const MINE = id(2);
const AUTHOR = id(3);
const THEIRS = id(4);
const PICTURE = id(5);
const SECOND = id(6);
const urlOf = (call: Call) => new URL(call.path, "https://cms.example.com");
const pathOf = (call: Call) => urlOf(call).pathname.slice(BASE.length);
const isDry = (call: Call) => urlOf(call).searchParams.get("dryRun") === "true";

const text = (key: string, label: string): Json => ({ key, kind: "text", label, localized: true, nullable: true });
const manifest: Json = {
  types: [
    { key: "article", name: "Article", label: "Article", kind: "page", localized: true, titleField: "heading", fields: [{ key: "slug", kind: "slug", builtIn: true, required: true, localized: true, nullable: false }, text("heading", "Heading"), text("summary", "Summary"), { key: "hero", kind: "asset", label: "Picture", nullable: true, targets: ["image"] }] },
    { key: "image", name: "Image", label: "Image", kind: "asset", assetKind: "image", localized: false, titleField: "alt", fields: [{ key: "alt", kind: "text", label: "Alternative text" }] },
    { key: "author", name: "Author", label: "Author", kind: "entry", localized: false, titleField: "name", fields: [{ key: "name", kind: "text", label: "Name", required: true }] },
  ],
};
const operations = ["access.mine", "entries.find", "entries.get", "entries.update", "entries.publish", "drafts.list", "schema.get", "changesets.get", "changesets.list", "changesets.create", "changesets.addEntry", "changesets.requestReview", "entries.approvers", "changesets.schedule", "changesets.abandon"];
const without = (...left: string[]) => operations.filter((o) => !left.includes(o));

const ola = { kind: "user", id: "ola@example.com", client: null, name: "Ola Nordmann" };
const kari = { kind: "user", id: "kari@example.com", client: null, name: "Kari Nordmann" };
interface Row {
  id: string;
  type: string;
  title: string;
  status: "changed" | "unpublished";
  by: typeof ola;
  minutes: number;
  /** Null: an entry of no site. */
  site?: string | null;
  /** Its shared draft moved into someone's changeset. */
  movedAway?: boolean;
}
const rows: Row[] = [
  { id: HERE, type: "article", title: "Planning a spring garden", status: "changed", by: ola, minutes: 1 },
  { id: MINE, type: "article", title: "Pruning roses", status: "unpublished", by: ola, minutes: 5 },
  { id: AUTHOR, type: "author", title: "Ingrid Berg", status: "changed", by: ola, minutes: 9 },
  { id: THEIRS, type: "article", title: "Seeds to sow in March", status: "changed", by: kari, minutes: 3 },
];
const summary = (row: Row): Json => {
  const at = new Date(Date.parse("2026-11-29T10:00:00Z") - row.minutes * 60_000).toISOString();
  return { id: row.id, type: row.type, locale: row.type === "article" ? "en" : null, title: row.title, status: row.status, site: row.site === undefined ? "main" : row.site, hasDraftChanges: !row.movedAway, url: null, locales: [], parent: null, updatedAt: at, lastEdit: { at, by: row.by }, leases: [] };
};

interface Options {
  rows?: Row[];
  access?: { [key: string]: Json };
  /** Answers before the host does. */
  first?: (call: Call) => Answer | undefined;
  /** Holds an answer back. */
  held?: (call: Call) => Promise<void> | undefined;
  /** The dry run's problems, by entry. */
  refused?: { [entry: string]: Answer };
  same?: string[];
  /** What entries refer to in `hero` that isn't live. */
  absent?: { [entry: string]: string[] };
  /** Pictures an entry shows that have no description. */
  bare?: { [entry: string]: string[] };
  leased?: string[];
  /** Where an entry goes live, if that is told. */
  address?: (entry: string) => string | undefined;
  /** The draft's revision, by entry. */
  revision?: (entry: string) => number;
  /** An entry's end times. */
  until?: { [entry: string]: { [key: string]: Json } };
  /** Drafts beside the shared one, as drafts.list lists them. */
  drafts?: { [entry: string]: Json[] };
  /** Who can approve the entries asked about; left out, the host doesn't say. */
  approvers?: (entries: string[]) => Json;
}

/** An editor on one article, among its site's unpublished edits, that keeps the changeset the dialog makes. */
function host({ rows: listed = rows, access = {}, first, held, refused = {}, same = [], absent = {}, bare = {}, leased = [], revision = () => 3, address = () => undefined, until = {}, drafts = {}, approvers }: Options = {}) {
  const changeset = { made: false, title: "", state: "open", entries: [] as string[], publishAt: null as string | null, comment: null as string | null };
  const view = (): Json => ({
    id: CS, title: changeset.title, description: null, kind: "named", state: changeset.state, owner: ola, publishAt: changeset.publishAt, version: 1 + changeset.entries.length, contentHash: `sha256:${changeset.entries.length}`,
    createdAt: "2026-11-29T09:00:00Z", updatedAt: "2026-11-29T09:00:00Z", publishedAt: null, reviewRequestedAt: null, failure: null, conflicts: 0, authors: [], warnings: [],
    entries: changeset.entries.map((e) => ({ id: e, type: "article", title: listed.find((r) => r.id === e)?.title ?? null, created: false, parts: [{ locale: "en", revision: revision(e), changedFields: ["summary"], conflicts: [] }], changes: [] })),
    review: { requested: changeset.state === "in_review" ? { by: { ...ola, client: ADMIN_CLIENT }, at: "2026-11-29T09:05:00Z", contentHash: "sha256:1", comment: changeset.comment } : null, approvals: [], rejected: null, approved: false, approvalStale: false, approvalPath: "", history: [], authors: [], ...(approvers ? { approvers: approvers(changeset.entries) } : {}) },
  });
  const entryBody = (entry: string): Json => {
    const row = listed.find((r) => r.id === entry)!;
    return {
      id: entry, type: row.type, locale: row.type === "article" ? "en" : null,
      sys: { site: "main", version: null, revision: revision(entry), status: row.status, title: row.title, url: null, locales: ["en"], createdAt: "2026-11-01T08:00:00Z", updatedAt: "2026-11-29T09:00:00Z", publishedAt: null, firstPublishedAt: null, parent: null, leases: leased.includes(entry) ? [{ locale: "nb", layer: null, actor: { kind: "user", id: "kari@example.com" }, name: "Kari Nordmann", since: "2026-11-29T09:00:00Z", expiresAt: "2026-11-29T09:02:00Z" }] : [], ...until[entry] },
      fields: row.type === "article" ? { slug: "a", heading: row.title, summary: "New" } : { name: row.title },
    };
  };
  const token = (call: Call, value: string) => (isDry(call) ? { headers: { "aronia-confirm-token": value } } : {});
  const answer = (call: Call): Answer => {
    const own = first?.(call);
    if (own) return own;
    const path = pathOf(call);
    if (path === "/access") return { status: 200, body: accessOf({ operations, ...access }) };
    if (path === "/entries/approvers") return approvers ? { status: 200, body: { approvers: approvers((call.body as { entries: string[] }).entries) } } : problem(403, "forbidden", "missingPermission", "No.", "Ask.");
    if (path === "/schema") return { status: 200, body: { hash: "h", applied: true, appliedHash: "h", manifest } };
    if (path === "/entries" && call.method === "GET") {
      const q = urlOf(call).searchParams;
      const status = q.get("status") === "draft" ? "unpublished" : q.get("status");
      const types = q.getAll("type");
      const found = listed.filter((r) => r.status === status && (types.length === 0 || types.includes(r.type)) && (!q.has("site") || q.get("site") === (r.site === undefined ? "main" : r.site)) && (q.get("editedBy") !== "me" || r.by === ola)).sort((a, b) => a.minutes - b.minutes);
      const from = Number(q.get("cursor") ?? 0);
      const limit = Number(q.get("limit") ?? 20);
      return { status: 200, body: { items: found.slice(from, from + limit).map((r): Json => ({ ...(summary(r) as { [key: string]: Json }), ...until[r.id] })), next: from + limit < found.length ? String(from + limit) : null } };
    }
    if (path === "/changesets" && call.method === "POST") {
      changeset.made = true;
      changeset.title = String((call.body as { title: string }).title);
      return { status: 201, body: view() };
    }
    if (path === `/changesets/${CS}/entries`) {
      const { entry, baseRevision } = call.body as { entry: string; baseRevision?: number };
      if (!changeset.entries.includes(entry) && baseRevision !== undefined && baseRevision < revision(entry)) return problem(409, "conflict", "revisionMismatch", "The shared draft was written since.", "Read it again.");
      if (!isDry(call)) changeset.entries.push(entry);
      const warnings: Json = isDry(call) && leased.includes(entry) ? [{ code: "leasedBy", path: null, message: "Kari Nordmann is editing the shared draft (English).", count: null, entries: null }] : [];
      return { status: 200, body: { ...(view() as object), warnings } as Json, ...token(call, `move-${entry}`) };
    }
    if (path === `/changesets/${CS}/request-review`) {
      changeset.state = "in_review";
      changeset.comment = (call.body as { comment?: string }).comment ?? null;
      return { status: 200, body: view() };
    }
    if (path === `/changesets/${CS}/schedule`) {
      if (!isDry(call)) Object.assign(changeset, { state: "scheduled", publishAt: (call.body as { publishAt: string }).publishAt });
      return { status: 200, body: view(), ...token(call, "schedule") };
    }
    if (path === `/changesets/${CS}/abandon`) return { status: 200, body: { ...(view() as object), state: "abandoned" } as Json, ...token(call, "abandon") };
    if (path === `/changesets/${CS}`) return { status: 200, body: view() };
    const [, entry = "", rest = ""] = /^\/entries\/([^/]+)(?:\/(.*))?$/.exec(path) ?? [];
    if (!listed.some((r) => r.id === entry)) return undefined;
    if (rest === "drafts") {
      const row = listed.find((r) => r.id === entry)!;
      if (changeset.entries.includes(entry)) return { status: 200, body: { entry, items: [{ changeset: { id: CS, title: changeset.title, kind: "named", state: changeset.state, owner: ola }, locale: "en", revision: revision(entry), changedFields: ["summary"], conflicts: 0, updatedBy: row.by, updatedAt: "2026-11-29T09:00:00Z" }], changes: [] } };
      const shared: Json[] = row.movedAway || same.includes(entry) ? [] : [{ changeset: null, locale: "en", revision: revision(entry), changedFields: ["summary"], conflicts: 0, updatedBy: row.by, updatedAt: "2026-11-29T09:00:00Z" }];
      return { status: 200, body: { entry, items: [...shared, ...(drafts[entry] ?? [])], changes: [] } };
    }
    if (rest === "") return { status: 200, body: entryBody(entry) };
    if (rest === "events") return { status: 200, body: { items: [], next: null } };
    if (rest === "leases") return { status: 200, body: { entry, locale: "en", changeset: null, held: true, lease: null, takenOver: false, renewAfter: 30 } };
    if (rest === "publish") {
      const lost = (absent[entry] ?? []).map((target): Json => ({ code: "refNotLive", path: "/fields/hero", message: "It won't be live.", entry, target, locales: ["en"], count: null, entries: null }));
      lost.push(...(bare[entry] ?? []).map((target): Json => ({ code: "pictureWithoutText", path: "/fields/hero", message: "It has no alt.", entry, target, locales: ["en"], count: null, entries: null })));
      if (refused[entry]) return lost.length === 0 ? refused[entry] : ({ ...refused[entry], body: { ...((refused[entry] as { body: object }).body), warnings: lost } } as Answer);
      const nothing = same.includes(entry);
      const path = address(entry);
      const asked = (call.body as { locales?: string[] } | null)?.locales ?? [];
      const locales = asked.length > 0 ? asked : ["en"];
      return {
        status: 200,
        body: {
          entry: entryBody(entry), draft: null, unchanged: nothing, dryRun: isDry(call), undo: null, links: { preview: null, admin: null, live: null },
          changes: nothing ? [] : [{ path: "summary", before: "Old", after: "New" }],
          warnings: nothing ? [{ code: "nothingToPublish", path: null, message: "Nothing to publish.", count: null, entries: null }] : lost,
          published: nothing ? null : { version: "v2", number: 2, routes: path === undefined ? [] : [{ site: "main", locale: "en", path }], parts: locales.map((locale) => ({ locale, version: "v2", number: 2 })), locales },
        },
        ...token(call, `publish-${entry}`),
      };
    }
    return undefined;
  };
  const fake = fakeHost(async (call) => {
    await held?.(call);
    return answer(call);
  });
  return { ...fake, changeset };
}

type Fake = ReturnType<typeof host>;
/** The writes that weren't dry runs, as `operation path`. */
const writes = (fake: Fake) => fake.calls.filter((c) => c.method === "POST" && !isDry(c) && /^\/(changesets|entries\/[^/]+\/publish)/.test(pathOf(c)) && !pathOf(c).endsWith("/validate"));
const published = (fake: Fake, entry: string, dry: boolean) => fake.calls.filter((c) => pathOf(c) === `/entries/${entry}/publish` && isDry(c) === dry);

async function open(fake: Fake) {
  renderAt(`/admin/entries/${HERE}?locale=en`, fake);
  fireEvent.click(await screen.findByTestId("editor-publish"));
  return screen.findByTestId("publish-entry");
}
const box = (dialog: HTMLElement, name: string) => within(dialog).findByRole<HTMLInputElement>("checkbox", { name });
const row = (dialog: HTMLElement, entry: string) => within(dialog).getAllByTestId("publish-row").find((r) => r.dataset["entry"] === entry)!;
const ready = (dialog: HTMLElement, entry: string) => waitFor(() => expect(row(dialog, entry).dataset["state"]).toBe("ready"));
const button = (dialog: HTMLElement, name: string) => within(dialog).findByRole<HTMLButtonElement>("button", { name });
async function press(dialog: HTMLElement, name: string) {
  const at = await button(dialog, name);
  await waitFor(() => expect(at.disabled).toBe(false));
  fireEvent.click(at);
}
/** A row that can't go out: ticked still, with its reason and what to do, and the main button off. */
async function stoppedRow(dialog: HTMLElement, entry: string, name: string) {
  await waitFor(() => expect(row(dialog, entry).dataset["state"]).toBe("stopped"));
  expect((await box(dialog, name)).checked).toBe(true);
  expect(within(dialog).getByTestId<HTMLButtonElement>("publish-confirm").disabled).toBe(true);
}
/** Ticks the person's other article beside the opened one. */
async function tickTwo(dialog: HTMLElement) {
  fireEvent.click(await box(dialog, "Pruning roses"));
  await ready(dialog, HERE);
  await ready(dialog, MINE);
}
const refusal = (entry: string): Answer => problem(422, "validation", "validationFailed", "The entry has problems.", "Fix them.", { errors: [{ pointer: "/fields/heading", code: "required", message: "The heading is required.", entry, locale: "en" }] });

describe("what the publish dialog lists", () => {
  it("says when a ticked entry comes off the site again, and which language does sooner", async () => {
    const soon = "2027-04-25T16:00:00Z";
    const late = "2027-05-01T16:00:00Z";
    const dialog = await open(host({ until: { [HERE]: { publishUntilEntry: late, publishUntilLocale: soon } } }));
    await ready(dialog, HERE);
    expect([...within(row(dialog, HERE)).getByTestId("publish-until").querySelectorAll("p")].map((p) => p.textContent)).toEqual([`${formatHere(soon, "en")} (English)`, formatHere(late, "en")]);
  });

  it("ticks the opened entry alone, with the person's other edits and then others' under it", async () => {
    const fake = host();
    const dialog = await open(fake);
    expect((await box(dialog, "Planning a spring garden")).checked).toBe(true);
    const mine = await within(dialog).findByTestId("publish-mine");
    const others = await within(dialog).findByTestId("publish-others");
    expect(within(mine).getAllByTestId("publish-row").map((r) => r.dataset["entry"])).toEqual([MINE, AUTHOR]);
    expect(within(others).getAllByTestId("publish-row").map((r) => r.dataset["entry"])).toEqual([THEIRS]);
    expect(row(dialog, THEIRS).textContent).toContain("Kari Nordmann");
    expect(row(dialog, MINE).textContent).toContain("Not on the site");
    for (const name of ["Pruning roses", "Ingrid Berg", "Seeds to sow in March"]) expect((await box(dialog, name)).checked).toBe(false);
    await ready(dialog, HERE);
    // Only what is ticked is checked.
    expect(fake.calls.filter((c) => isDry(c)).map((c) => [pathOf(c), c.body])).toEqual([[`/entries/${HERE}/publish`, { with: [] }]]);
    expect(await axeViolations()).toEqual([]);
  });

  it("shows a few at a time, and more on request without repeating any", async () => {
    const many = [rows[0]!, ...Array.from({ length: 27 }, (_, i): Row => ({ id: id(100 + i), type: "article", title: `Bed ${i + 1}`, status: i % 2 ? "changed" : "unpublished", by: ola, minutes: 10 + i }))];
    const fake = host({ rows: many });
    const dialog = await open(fake);
    const mine = await within(dialog).findByTestId("publish-mine");
    const titles = () => within(mine).getAllByRole("checkbox").map((b) => b.closest("label")!.textContent);
    await waitFor(() => expect(titles()).toEqual(["Bed 1", "Bed 2", "Bed 3", "Bed 4", "Bed 5"]));
    for (const count of [10, 15, 20, 25, 27]) {
      fireEvent.click(await within(mine).findByTestId("publish-mine-more"));
      await waitFor(() => expect(titles()).toHaveLength(count));
    }
    expect(titles()).toEqual(Array.from({ length: 27 }, (_, i) => `Bed ${i + 1}`));
  });

  it("without the right to make changesets, publishes several, and neither schedules nor asks", async () => {
    const fake = host({ access: { operations: without("changesets.create", "changesets.addEntry") } });
    const dialog = await open(fake);
    await tickTwo(dialog);
    expect(within(dialog).queryByTestId("publish-schedule")).toBeNull();
    expect(within(dialog).queryByTestId("publish-ask")).toBeNull();
    await press(dialog, "Publish 2 pages");
    expect((await screen.findByTestId("toast")).textContent).toContain("2 pages are published.");
  });
});

describe("what an entry refers to that isn't on the site", () => {
  const picture: Row = { id: PICTURE, type: "image", title: "ridge.jpg", status: "unpublished", by: ola, minutes: 2, site: null };
  const with_ = (...more: Row[]) => [...rows, ...more];
  const checked = async (dialog: HTMLElement, name: string) => (await box(dialog, name)).checked;

  it("its new picture is ticked with it from the start, stands under it, and goes out with it", async () => {
    const fake = host({ rows: with_(picture), absent: { [HERE]: [PICTURE] } });
    const dialog = await open(fake);
    await ready(dialog, PICTURE);
    expect(await checked(dialog, "ridge.jpg")).toBe(true);
    expect(row(dialog, HERE).contains(row(dialog, PICTURE))).toBe(true);
    expect(row(dialog, PICTURE).textContent).toContain("Picture in Planning a spring garden");
    expect(within(await within(dialog).findByTestId("publish-mine")).queryByRole("checkbox", { name: "ridge.jpg" })).toBeNull();
    expect(within(dialog).queryByTestId("not-live")).toBeNull();
    // The dry run that asked whether the picture would do is the one that is shown.
    expect(fake.calls.filter((c) => isDry(c)).map((c) => c.body)).toEqual([{ with: [] }, { with: [PICTURE] }]);
    expect(await axeViolations()).toEqual([]);
    await press(dialog, "Publish 2 entries");
    await screen.findByTestId("toast");
    expect(published(fake, HERE, false)[0]!.body).toEqual({ with: [PICTURE] });
  });

  it("the picture follows when the entry is unticked and ticked, and stays for another that needs it", async () => {
    const dialog = await open(host({ rows: with_(picture), absent: { [HERE]: [PICTURE], [MINE]: [PICTURE] } }));
    await ready(dialog, PICTURE);
    fireEvent.click(await box(dialog, "Pruning roses"));
    await ready(dialog, MINE);
    fireEvent.click(await box(dialog, "Planning a spring garden"));
    await waitFor(() => expect(row(dialog, MINE).contains(row(dialog, PICTURE))).toBe(true));
    expect(await checked(dialog, "ridge.jpg")).toBe(true);
    fireEvent.click(await box(dialog, "Pruning roses"));
    await waitFor(async () => expect(await checked(dialog, "ridge.jpg")).toBe(false));
    fireEvent.click(await box(dialog, "Planning a spring garden"));
    await ready(dialog, PICTURE);
    expect(await checked(dialog, "ridge.jpg")).toBe(true);
  });

  it("the picture is ticked when it is known who the person is, however late that comes", async () => {
    let known: () => void = () => undefined;
    const late = new Promise<void>((done) => (known = done));
    const dialog = await open(host({ rows: with_(picture), absent: { [HERE]: [PICTURE] }, held: (call) => (pathOf(call) === "/access" ? late : undefined) }));
    await ready(dialog, HERE);
    await within(dialog).findByRole("checkbox", { name: "ridge.jpg" });
    expect(dialog.textContent).not.toContain("Ask them before you tick it");
    known();
    await waitFor(async () => expect(await checked(dialog, "ridge.jpg")).toBe(true));
    expect(dialog.textContent).not.toContain("Ask them before you tick it");
  });

  it.each([1, 3])("the picture isn't ticked again by an answer that comes after the person unticked it (pressed %i times)", async (times) => {
    let known: () => void = () => undefined;
    const late = new Promise<void>((done) => (known = done));
    const dialog = await open(host({ rows: with_(picture), absent: { [HERE]: [PICTURE], [MINE]: [PICTURE] }, held: (call) => (pathOf(call) === "/access" ? late : undefined) }));
    await ready(dialog, HERE);
    // Ticked and unticked again: the last word is the person's.
    for (let i = 0; i < times + 1; i++) fireEvent.click(await box(dialog, "ridge.jpg"));
    expect(await checked(dialog, "ridge.jpg")).toBe(false);
    known();
    await new Promise((done) => setTimeout(done, 300));
    await ready(dialog, HERE);
    expect(await checked(dialog, "ridge.jpg")).toBe(false);
    // Nor by another entry that needs it.
    fireEvent.click(await box(dialog, "Pruning roses"));
    await ready(dialog, MINE);
    expect(await checked(dialog, "ridge.jpg")).toBe(false);
  });

  it("without the picture, says what will be missing before the button, when it is scheduled too", async () => {
    const fake = host({ rows: with_(picture), absent: { [HERE]: [PICTURE] } });
    const dialog = await open(fake);
    await ready(dialog, PICTURE);
    fireEvent.click(await box(dialog, "ridge.jpg"));
    const missing = await within(dialog).findByTestId("not-live");
    expect(missing.textContent).toContain("This won't show on the site");
    expect(missing.textContent).toContain("ridge.jpg in Planning a spring garden, under Picture");
    expect(missing.compareDocumentPosition(within(dialog).getByTestId("publish-confirm")) & Node.DOCUMENT_POSITION_FOLLOWING).toBeTruthy();
    expect(row(dialog, HERE).contains(row(dialog, PICTURE))).toBe(true);
    await ready(dialog, HERE);
    expect(await axeViolations()).toEqual([]);
    await press(dialog, "Schedule…");
    expect(within(dialog).getByTestId("not-live")).toBeTruthy();
    fireEvent.click(within(dialog).getByTestId("publish-back"));
    await press(dialog, "Publish this page");
    await screen.findByTestId("toast");
    expect(published(fake, HERE, false)[0]!.body).toEqual({ with: [] });
  });

  it("names someone else's picture and another entry with what to do, and ticks neither", async () => {
    const theirs = { ...picture, by: kari };
    const dialog = await open(host({ rows: with_(theirs), absent: { [HERE]: [PICTURE, MINE] } }));
    const lacks = await within(row(dialog, HERE)).findByTestId("publish-lacks");
    await waitFor(() => expect(lacks.textContent).toContain("ridge.jpg"));
    expect(lacks.textContent).toContain("Kari Nordmann edited it last. Ask them before you tick it.");
    expect(lacks.textContent).toContain("Pruning roses");
    expect(within(dialog).getByTestId("not-live").textContent).toContain("Pruning roses");
    expect(await checked(dialog, "Pruning roses")).toBe(false);
    expect(await axeViolations()).toEqual([]);
    fireEvent.click(within(lacks).getByTestId("publish-tick-lacks"));
    await ready(dialog, PICTURE);
    await ready(dialog, MINE);
    expect(within(dialog).queryByTestId("not-live")).toBeNull();
  });

  it("a picture that itself refers to one brings that too", async () => {
    const second: Row = { ...picture, id: SECOND, title: "poster.jpg" };
    const dialog = await open(host({ rows: with_(picture, second), absent: { [HERE]: [PICTURE], [PICTURE]: [SECOND] } }));
    await ready(dialog, SECOND);
    expect(row(dialog, PICTURE).contains(row(dialog, SECOND))).toBe(true);
  });

  it("where an approval is needed, the picture is asked for with the entry", async () => {
    const approval = problem(403, "refused", "approvalRequired", "Someone has to approve it.", "Ask.", {});
    const fake = host({ rows: with_(picture), absent: { [HERE]: [PICTURE] }, refused: { [HERE]: approval } });
    const dialog = await open(fake);
    await waitFor(async () => expect(await checked(dialog, "ridge.jpg")).toBe(true));
    await press(dialog, "Ask for approval");
    await askedNote();
    expect(fake.changeset.entries).toEqual([HERE, PICTURE]);
  });

  it("a picture that needs an approval the entry doesn't is named, not ticked", async () => {
    const approval = problem(403, "refused", "approvalRequired", "Someone has to approve it.", "Ask.", {});
    const dialog = await open(host({ rows: with_(picture), absent: { [HERE]: [PICTURE] }, refused: { [PICTURE]: approval } }));
    expect((await within(row(dialog, HERE)).findByTestId("publish-lacks")).textContent).toContain("Someone has to approve it first.");
    expect(await checked(dialog, "ridge.jpg")).toBe(false);
  });
});

describe("publishing", () => {
  it("one page goes out with its own dry run's token and an idempotency key", async () => {
    const fake = host();
    const dialog = await open(fake);
    await press(dialog, "Publish this page");
    expect((await screen.findByTestId("toast")).textContent).toContain("The page is published.");
    const [call] = published(fake, HERE, false);
    expect(call!.confirmToken).toBe(`publish-${HERE}`);
    expect(call!.idempotencyKey).not.toBeNull();
    expect(fake.changeset.made).toBe(false);
  });

  it("several go out in one call, with the token of the dry run that showed them", async () => {
    const fake = host();
    const dialog = await open(fake);
    await tickTwo(dialog);
    await press(dialog, "Publish 2 pages");
    expect((await screen.findByTestId("toast")).textContent).toContain("2 pages are published.");
    const [call, ...more] = writes(fake);
    expect(more).toEqual([]);
    expect([pathOf(call!), call!.body, call!.confirmToken]).toEqual([`/entries/${HERE}/publish`, { with: [MINE] }, "ct_2"]);
    expect(call!.idempotencyKey).not.toBeNull();
  });

  it("counts entries where one of them isn't a page, and names one that isn't the opened page", async () => {
    const dialog = await open(host());
    fireEvent.click(await box(dialog, "Ingrid Berg"));
    expect(await button(dialog, "Publish 2 entries")).toBeTruthy();
    fireEvent.click(await box(dialog, "Planning a spring garden"));
    expect(await button(dialog, "Publish 1 entry")).toBeTruthy();
    expect(within(dialog).getByRole("heading", { level: 2 }).textContent).toBe("Publish Ingrid Berg");
  });

  it("Ctrl+Enter does what the main button does, once", async () => {
    const fake = host();
    const dialog = await open(fake);
    await ready(dialog, HERE);
    const at = await box(dialog, "Planning a spring garden");
    fireEvent.keyDown(at, { key: "Enter", ctrlKey: true });
    fireEvent.keyDown(at, { key: "Enter", ctrlKey: true, repeat: true });
    await screen.findByTestId("toast");
    expect(published(fake, HERE, false)).toHaveLength(1);
  });

  it("says plainly that the page is the same as on the site, and still publishes the others", async () => {
    const fake = host({ same: [HERE] });
    const dialog = await open(fake);
    expect((await within(dialog).findByTestId("publish-nothing")).textContent).toContain("“Planning a spring garden” is the same as on the site, so there is nothing to publish.");
    expect(within(dialog).getByTestId<HTMLButtonElement>("publish-confirm").disabled).toBe(true);
    fireEvent.click(await box(dialog, "Pruning roses"));
    await press(dialog, "Publish 1 page");
    // What went live is counted as the core answers, not by the ticks.
    expect((await screen.findByTestId("toast")).textContent).toContain("The page is published.");
  });

  it("with nothing to publish anywhere, only closes", async () => {
    const dialog = await open(host({ rows: [rows[0]!], same: [HERE] }));
    await within(dialog).findByTestId("publish-nothing");
    await waitFor(() => expect(within(dialog).queryByTestId("publish-confirm")).toBeNull());
    fireEvent.click(await button(dialog, "Close"));
    await waitFor(() => expect(screen.queryByTestId("publish-entry")).toBeNull());
  });

  it("an entry with a problem stays ticked, says why with a link to its field, and stops the rest until it is unticked", async () => {
    const fake = host({ refused: { [MINE]: refusal(MINE) } });
    const dialog = await open(fake);
    fireEvent.click(await box(dialog, "Pruning roses"));
    const problems = await within(row(dialog, MINE)).findByTestId("publish-problems");
    expect(within(problems).getAllByRole("link").some((a) => a.getAttribute("href")!.startsWith(`/admin/entries/${MINE}`) && a.getAttribute("href")!.includes("field=heading"))).toBe(true);
    await stoppedRow(dialog, MINE, "Pruning roses");
    expect(within(row(dialog, MINE)).getByText("Untick it to publish the rest.")).toBeTruthy();
    // Nothing is said of what the others would do: the dry run didn't say.
    expect(within(dialog).queryByTestId("publish-facts")).toBeNull();
    expect(await axeViolations()).toEqual([]);
    fireEvent.click(await box(dialog, "Pruning roses"));
    await press(dialog, "Publish this page");
    expect((await screen.findByTestId("toast")).textContent).toContain("The page is published.");
    expect(published(fake, HERE, false)[0]!.body).toEqual({ with: [] });
  });

  it("asks once about what is ticked in the end, however fast it is ticked", async () => {
    const many = [rows[0]!, ...Array.from({ length: 5 }, (_, i): Row => ({ id: id(200 + i), type: "article", title: `Bed ${i + 1}`, status: "changed", by: ola, minutes: 10 + i }))];
    let letGo = () => {};
    const waiting = new Promise<void>((resolve) => (letGo = resolve));
    const fake = host({ rows: many, held: (call) => (isDry(call) ? waiting : undefined) });
    const dialog = await open(fake);
    for (let i = 1; i <= 5; i++) fireEvent.click(await box(dialog, `Bed ${i}`));
    letGo();
    for (const r of many) await ready(dialog, r.id);
    expect(fake.calls.filter((c) => isDry(c)).map((c) => (c.body as { with: string[] }).with.length)).toEqual([0, 5]);
  });
});

/** The person is on the article, in the changeset that waits. */
const askedNote = () => screen.findByTestId("approval-note", {}, { timeout: 4000 });

/** Opens Ask for approval of what is ticked and sends it. */
async function askFor(dialog: HTMLElement) {
  await waitFor(() => expect(within(dialog).getByTestId<HTMLButtonElement>("publish-ask").disabled).toBe(false));
  fireEvent.click(within(dialog).getByTestId("publish-ask"));
  await press(dialog, "Ask for approval");
}

describe("a step that fails", () => {
  const failing = (at: (call: Call) => boolean) => {
    let left = 1;
    return (call: Call): Answer | undefined => (!isDry(call) && at(call) && left-- > 0 ? problem(503, "unavailable", "entriesBusy", "The entries are busy.", "Try again.") : undefined);
  };

  it("making the changeset: nothing was made, and trying again makes one with the same key", async () => {
    const fake = host({ first: failing((c) => c.method === "POST" && pathOf(c) === "/changesets") });
    const dialog = await open(fake);
    await tickTwo(dialog);
    await askFor(dialog);
    expect(await within(dialog).findByText(/The entries are busy/)).toBeTruthy();
    expect(within(dialog).queryByTestId("publish-request-made")).toBeNull();
    await press(dialog, "Ask for approval");
    await askedNote();
    const made = writes(fake).filter((c) => pathOf(c) === "/changesets");
    expect(made).toHaveLength(2);
    expect(made[0]!.body).toEqual({ title: "Planning a spring garden and 1 more" });
    expect(made[0]!.idempotencyKey).toBe(made[1]!.idempotencyKey);
  });

  it("moving the second entry: names it, links the changeset, and only goes on from there or closes", async () => {
    const fake = host({ first: failing((c) => pathOf(c) === `/changesets/${CS}/entries` && (c.body as { entry: string }).entry === MINE) });
    const dialog = await open(fake);
    await tickTwo(dialog);
    await askFor(dialog);
    const made = await within(dialog).findByTestId("publish-request-made");
    expect(made.textContent).toContain("Some of what you ticked is in the request Planning a spring garden and 1 more");
    expect(within(made).getByRole("link").getAttribute("href")).toBe(`/admin/changesets/${CS}`);
    expect(within(dialog).getByText("It stopped at Pruning roses.")).toBeTruthy();
    expect(within(dialog).queryByTestId("publish-back")).toBeNull();
    expect(await button(dialog, "Close")).toBeTruthy();
    expect(await axeViolations()).toEqual([]);
    await press(dialog, "Try again");
    await askedNote();
    expect(writes(fake).map((c) => (c.body as { entry?: string }).entry ?? pathOf(c))).toEqual(["/changesets", HERE, MINE, MINE, `/changesets/${CS}/request-review`]);
    const keys = writes(fake).map((c) => c.idempotencyKey);
    expect(keys[2]).toBe(keys[3]);
    expect(new Set(keys).size).toBe(4);
  });

  it("scheduling: says it isn't scheduled, and closing says where the work is", async () => {
    const fake = host({ first: (call) => (pathOf(call) === `/changesets/${CS}/schedule` ? problem(503, "unavailable", "entriesBusy", "The entries are busy.", "Try again.") : undefined) });
    const dialog = await open(fake);
    await tickTwo(dialog);
    fireEvent.click(within(dialog).getByTestId("publish-schedule"));
    fireEvent.click(within(dialog).getByTestId("publish-schedule-confirm"));
    expect((await within(dialog).findByTestId("publish-request-made")).textContent).toContain("but it isn't scheduled yet");
    fireEvent.click(await button(dialog, "Close"));
    expect((await screen.findByTestId("toast")).textContent).toContain("Your work is in the request “Planning a spring garden and 1 more” now.");
    expect(sessionStorage.getItem("aronia:working-in")).toBe(CS);
  });

  it("a request that needs an approval the entries didn't: asks for it there, with what was made", async () => {
    const fake = host({ first: (call) => (pathOf(call) === `/changesets/${CS}/schedule` ? problem(403, "refused", "approvalRequired", "It needs an approval.", "Ask for one.") : undefined) });
    const dialog = await open(fake);
    await tickTwo(dialog);
    fireEvent.click(within(dialog).getByTestId("publish-schedule"));
    fireEvent.click(within(dialog).getByTestId("publish-schedule-confirm"));
    expect((await within(dialog).findByTestId("publish-request-made")).textContent).toContain("nobody is asked to approve it yet");
    await press(dialog, "Ask for approval");
    expect((await askedNote()).textContent).toContain("Sent for approval");
    expect(writes(fake).filter((c) => pathOf(c) === "/changesets")).toHaveLength(1);
  });
});

describe("asking for approval", () => {
  const needs = problem(403, "refused", "approvalRequired", "Publishing this needs an approval.", "Ask for one.");

  it("names who can approve what is ticked, before it is asked and while it waits", async () => {
    const fake = host({
      access: { approve: false },
      refused: { [HERE]: needs, [MINE]: needs },
      approvers: (entries) => ({ names: entries.length > 1 ? ["Kari Nord"] : ["Kari Nord", "Ola Berg"], count: entries.length > 1 ? 1 : 2, you: false }),
    });
    const dialog = await open(fake);
    const line = () => within(dialog).getByTestId("approvers").textContent;
    await waitFor(() => expect(line()).toBe("Kari Nord or Ola Berg can approve this."));
    fireEvent.click(await box(dialog, "Pruning roses"));
    await waitFor(() => expect(line()).toBe("Kari Nord can approve this."));
    fireEvent.change(within(dialog).getByRole("textbox", { name: "Title" }), { target: { value: "Spring gardening" } });
    await press(dialog, "Ask for approval");
    const note = await askedNote();
    expect(note.textContent).toContain("Kari Nord can approve this.");
    expect(note.textContent).not.toContain("An editor decides");
    expect(await axeViolations()).toEqual([]);
  });

  it("shows no names of another selection while the new one is asked about, and none where there is nothing to approve", async () => {
    let release = () => {};
    const waits = new Promise<void>((r) => (release = r));
    const fake = host({
      access: { approve: false },
      refused: { [HERE]: needs, [MINE]: needs },
      approvers: (entries) => (entries.length > 1 ? null : { names: ["Kari Nord"], count: 1, you: false }),
      held: (call) => (pathOf(call) === "/entries/approvers" && (call.body as { entries: string[] }).entries.length > 1 ? waits : undefined),
    });
    const dialog = await open(fake);
    const line = () => within(dialog).getByTestId("approvers").textContent;
    await waitFor(() => expect(line()).toBe("Kari Nord can approve this."));
    fireEvent.click(await box(dialog, "Pruning roses"));
    await waitFor(() => expect(fake.calls.filter((c) => pathOf(c) === "/entries/approvers")).toHaveLength(2));
    expect(line()).toBe("");
    release();
    await waitFor(() => expect(row(dialog, MINE).dataset["state"]).toBe("approval"));
    expect(line()).toBe("");
    expect(within(dialog).queryByTestId("approvers-none")).toBeNull();
  });

  it("says before one asks that nobody can approve it", async () => {
    const dialog = await open(host({ access: { approve: false }, refused: { [HERE]: needs }, approvers: () => ({ names: [], count: 0, you: false }) }));
    expect((await within(dialog).findByTestId("approvers-none")).textContent).toContain("Nobody can approve this yet.");
    // It can still be sent: the right may come later.
    expect(within(dialog).getByRole("button", { name: /^Ask for approval/ })).toBeTruthy();
    expect(await axeViolations()).toEqual([]);
  });

  it("is the main action where one is needed, with a title and a message, and leaves the person on the article, which says that it waits", async () => {
    const fake = host({ access: { approve: false }, refused: { [HERE]: needs, [MINE]: needs } });
    const dialog = await open(fake);
    await within(dialog).findByTestId("publish-needs-approval");
    expect(within(dialog).queryByTestId("publish-confirm")).toBeNull();
    expect(within(dialog).queryByTestId("publish-schedule")).toBeNull();
    fireEvent.click(await box(dialog, "Pruning roses"));
    await waitFor(() => expect(row(dialog, MINE).dataset["state"]).toBe("approval"));
    fireEvent.change(within(dialog).getByRole("textbox", { name: "Title" }), { target: { value: "Spring gardening" } });
    fireEvent.change(within(dialog).getByRole("textbox", { name: "Message (optional)" }), { target: { value: "For Monday." } });
    expect(await axeViolations()).toEqual([]);
    await press(dialog, "Ask for approval");
    const note = await askedNote();
    expect(note.textContent).toMatch(/Sent for approval .*An editor decides whether it goes on the site/);
    expect(within(note).getByTestId("approval-comment").textContent).toBe("For Monday.");
    expect(within(note).getByRole("link", { name: "See what was sent" }).getAttribute("href")).toBe(`/admin/changesets/${CS}`);
    expect(writes(fake).at(-1)!.body).toEqual({ comment: "For Monday." });
    await waitFor(() => expect(screen.getByTestId("bar").textContent).toContain("Waiting for approval"));
    expect(screen.queryByTestId("working-left")).toBeNull();
    // Among the recent entries it is where it is now, once.
    expect(readRecent("ola@example.com").filter((r) => r.id === HERE).map((r) => r.changeset)).toEqual([CS]);
    expect(screen.queryByTestId("editor-publish")).toBeNull();
  });

  describe("by someone who may not publish", () => {
    const denied = problem(403, "forbidden", "missingPermission", "You may not publish this.", "Ask for the right.");
    const checks = (errors: Json[]) => (call: Call): Answer | undefined =>
      pathOf(call) === `/entries/${HERE}/validate` ? { status: 200, body: { entry: HERE, valid: errors.length === 0, problem: errors.length === 0 ? null : { status: 422, code: "validation", reason: "validationFailed", title: "The entry has problems.", detail: "Fix them.", errors }, warnings: [] } } : undefined;
    const access = { operations: [...without("entries.publish"), "entries.publish", "entries.validate"] };

    it("shows what would stop the request before anything is written, with a link to the field", async () => {
      const fake = host({ access, refused: { [HERE]: denied }, first: checks([{ pointer: "/fields/summary", code: "required", message: "The summary is required.", entry: HERE, locale: "en" }]) });
      const dialog = await open(fake);
      const problems = await within(dialog).findByTestId("publish-problems");
      expect(within(problems).getAllByRole("link").some((a) => a.getAttribute("href")!.includes("field=summary"))).toBe(true);
      expect((await button(dialog, "Ask for approval")).disabled).toBe(true);
      expect(writes(fake)).toEqual([]);
      expect(await axeViolations()).toEqual([]);
    });

    it("asks where nothing is wrong", async () => {
      const fake = host({ access, refused: { [HERE]: denied }, first: checks([]) });
      const dialog = await open(fake);
      await press(dialog, "Ask for approval");
      await askedNote();
      expect(fake.changeset.state).toBe("in_review");
    });
  });

  it("can be asked for by someone who could publish", async () => {
    const fake = host();
    const dialog = await open(fake);
    await ready(dialog, HERE);
    fireEvent.click(within(dialog).getByTestId("publish-ask"));
    expect(within(dialog).getByRole("heading", { level: 2 }).textContent).toBe("Ask for approval of Planning a spring garden");
    fireEvent.click(await button(dialog, "Back"));
    expect(await button(dialog, "Publish this page")).toBeTruthy();
    fireEvent.click(within(dialog).getByTestId("publish-ask"));
    await press(dialog, "Ask for approval");
    await askedNote();
    expect(fake.changeset.state).toBe("in_review");
  });

  it("for an entry a limited grant lets the person write but not publish, is what is offered", async () => {
    const denied = problem(403, "forbidden", "missingPermission", "You may not publish this.", "Ask for the right.");
    const dialog = await open(host({ refused: { [MINE]: denied } }));
    fireEvent.click(await box(dialog, "Pruning roses"));
    await waitFor(() => expect(row(dialog, MINE).dataset["state"]).toBe("approval"));
    expect(await button(dialog, "Ask for approval")).toBeTruthy();
    expect(within(dialog).queryByTestId("publish-confirm")).toBeNull();
  });

  it("shows whose edit lease a move goes past, and leaves nothing behind when it is stopped there", async () => {
    const fake = host({ leased: [HERE] });
    const dialog = await open(fake);
    await tickTwo(dialog);
    await askFor(dialog);
    const leased = await within(dialog).findByTestId("publish-request-leased");
    await waitFor(() => expect(leased.textContent).toContain("Kari Nordmann is editing Planning a spring garden now, in Norwegian Bokmål."));
    expect(leased.textContent).not.toContain("the shared draft (English)");
    expect(await axeViolations()).toEqual([]);
    fireEvent.click(await button(dialog, "Back"));
    fireEvent.click(await button(dialog, "Cancel"));
    await waitFor(() => expect(writes(fake).map(pathOf)).toEqual(["/changesets", `/changesets/${CS}/abandon`]));
  });
});

describe("scheduling", () => {
  it("names the weekday, moves what is ticked into a request and schedules it", async () => {
    const fake = host();
    const dialog = await open(fake);
    await tickTwo(dialog);
    fireEvent.click(within(dialog).getByTestId("publish-schedule"));
    expect(within(within(dialog).getByTestId("publish-names")).getAllByRole("listitem").map((li) => li.textContent)).toEqual(["Planning a spring garden", "Pruning roses"]);
    fireEvent.change(within(dialog).getByTestId("schedule-date"), { target: { value: "2027-03-01" } });
    fireEvent.change(within(dialog).getByTestId("schedule-time"), { target: { value: "09:30" } });
    expect(within(dialog).getByTestId("schedule-weekday").textContent).toBe("Monday");
    expect(await axeViolations()).toEqual([]);
    fireEvent.click(within(dialog).getByTestId("publish-schedule-confirm"));
    expect((await screen.findByTestId("toast")).textContent).toContain("goes live");
    const sent = writes(fake).at(-1)!;
    expect(sent.confirmToken).toBe("schedule");
    expect(new Date((sent.body as { publishAt: string }).publishAt).getTime()).toBe(new Date(2027, 2, 1, 9, 30).getTime());
  });

  // The entry is live, and its shared draft goes into the changeset. The host keeps what is written after that.
  it.each([
    { delay: 0, fails: false },
    { delay: 250, fails: false },
    { delay: 2000, fails: false },
    { delay: 0, fails: true },
    { delay: 250, fails: true },
  ])("loses nothing typed on the way back to the shared draft ($delay ms, a read that fails: $fails)", { timeout: 20_000 }, async ({ delay, fails }) => {
    const stored = { summary: "New", revision: 3 };
    let after = false;
    let failing = fails;
    const entry = (): Json => ({
      id: HERE, type: "article", locale: "en",
      sys: { site: "main", version: "v1", revision: stored.revision, status: after && stored.summary === "Live" ? "published" : "changed", title: "Planning a spring garden", url: null, locales: ["en"], createdAt: "2026-11-01T08:00:00Z", updatedAt: "2026-11-29T09:00:00Z", publishedAt: "2026-11-02T08:00:00Z", firstPublishedAt: "2026-11-02T08:00:00Z", parent: null, leases: [] },
      fields: { slug: "a", heading: "Planning a spring garden", summary: stored.summary },
    });
    const own = (call: Call) => pathOf(call) === `/entries/${HERE}` && (call.method === "GET" || call.method === "PATCH");
    const fake: Fake = host({
      held: (call) => (after && own(call) ? new Promise((resolve) => setTimeout(resolve, delay)) : undefined),
      first: (call) => {
        if (pathOf(call) === `/changesets/${CS}/schedule` && !isDry(call)) {
          after = true;
          Object.assign(stored, { summary: "Live", revision: 5 });
          return undefined;
        }
        if (!own(call)) return undefined;
        if (call.method === "GET") {
          if (after && failing) {
            failing = false;
            return problem(503, "unavailable", "deadline", "The host is busy.", "Try again.");
          }
          return { status: 200, body: entry() };
        }
        const { set, baseRevision } = call.body as { set: { summary: string }; baseRevision: number };
        if (baseRevision !== stored.revision) return problem(409, "conflict", "revisionMismatch", "The draft was written since.", "Read it again.");
        Object.assign(stored, { summary: set.summary, revision: stored.revision + 1 });
        return { status: 200, body: { entry: entry(), draft: null, warnings: [] } };
      },
    });
    const dialog = await open(fake);
    await ready(dialog, HERE);
    fireEvent.click(within(dialog).getByTestId("publish-schedule"));
    fireEvent.change(within(dialog).getByTestId("schedule-date"), { target: { value: "2027-03-01" } });
    fireEvent.click(within(dialog).getByTestId("publish-schedule-confirm"));
    const summary = () => document.querySelector<HTMLInputElement>('form.editor-form [data-path="summary"] :is(input, textarea)');
    // Typed at the first moment there is, and then on: what the field took must be in the form and on the host at the end.
    await waitFor(() => expect(screen.queryByTestId("publish-entry")).toBeNull(), { interval: 1 });
    let taken = "Live";
    for (let n = 0; n < 8; n++) {
      const field = summary();
      if (field !== null) {
        const words = `Typed ${n}`;
        fireEvent.change(field, { target: { value: words } });
        if (summary()?.value === words) taken = words;
      }
      await new Promise((resolve) => setTimeout(resolve, 60));
    }
    await waitFor(() => expect(screen.getByTestId("editor-stage").getAttribute("aria-busy")).toBeNull(), { timeout: 8000 });
    await waitFor(() => expect(summary()!.value).toBe(taken));
    await waitFor(() => expect(stored.summary).toBe(taken), { timeout: 8000 });
    fireEvent.change(summary()!, { target: { value: `${taken} and more` } });
    fireEvent.blur(summary()!);
    await waitFor(() => expect(stored.summary).toBe(`${taken} and more`), { timeout: 8000 });
    await waitFor(() => expect(screen.getByTestId("save-state").dataset["state"]).toBe("saved"), { timeout: 5000 });
    expect(summary()!.value).toBe(`${taken} and more`);
  });

  it("isn't offered without the right", async () => {
    const dialog = await open(host({ access: { operations: without("changesets.schedule") } }));
    await ready(dialog, HERE);
    expect(within(dialog).queryByTestId("publish-schedule")).toBeNull();
  });
});

describe("what goes out is what was shown", () => {
  /** An editor whose draft of `entry` is saved again after `press`: the token no longer fits, and the revision is newer. */
  function edited(entry: string, options: Options = {}) {
    let revision = 3;
    const fake: Fake = host({
      ...options,
      revision: (e) => (e === entry ? revision : 3),
      first: (call) => {
        if (!pathOf(call).endsWith("/publish") || call.confirmToken === null) return undefined;
        return revision > 3 && published(fake, HERE, true).length < 3 ? problem(409, "conflict", "badConfirmToken", "It changed since the dry run.", "Run the dry run again.") : undefined;
      },
    });
    return { fake, edit: () => void revision++ };
  }

  it("an edit saved right before the press is refused by the token, shown, and goes out on the next press", async () => {
    const { fake, edit } = edited(MINE);
    const dialog = await open(fake);
    await tickTwo(dialog);
    edit();
    await press(dialog, "Publish 2 pages");
    expect((await within(dialog).findByTestId("publish-changed")).textContent).toContain("Pruning roses changed after you ticked it, so nothing has gone out.");
    expect(screen.queryByTestId("toast")).toBeNull();
    expect((await box(dialog, "Pruning roses")).checked).toBe(true);
    expect(await axeViolations()).toEqual([]);
    await press(dialog, "Publish 2 pages");
    expect((await screen.findByTestId("toast")).textContent).toContain("2 pages are published.");
    const keys = published(fake, HERE, false).map((c) => c.idempotencyKey);
    expect(new Set(keys).size).toBe(2);
  });

  it.each([false, true])("an edit saved right before it is scheduled or sent for approval moves nothing (approval needed: %s)", async (needed) => {
    const needs = problem(403, "refused", "approvalRequired", "Publishing this needs an approval.", "Ask for one.");
    const { fake, edit } = edited(HERE, needed ? { refused: { [HERE]: needs } } : {});
    const dialog = await open(fake);
    if (needed) await within(dialog).findByTestId("publish-needs-approval");
    else await ready(dialog, HERE);
    edit();
    if (needed) await press(dialog, "Ask for approval");
    else await askFor(dialog);
    expect((await within(dialog).findByTestId("publish-changed")).textContent).toContain("Planning a spring garden changed after you ticked it");
    expect(fake.changeset.entries).toEqual([]);
    if (needed) await press(dialog, "Ask for approval");
    else await askFor(dialog);
    await askedNote();
    // The changeset made the first time takes it.
    expect(writes(fake).map(pathOf)).toEqual(["/changesets", `/changesets/${CS}/entries`, `/changesets/${CS}/request-review`]);
    expect(writes(fake)[1]!.body).toEqual({ entry: HERE, move: true, baseRevision: 4 });
  });

  it("an edit saved once the others have moved stops there, and goes when the person says so again", async () => {
    let revision = 3;
    const fake: Fake = host({
      revision: (e) => (e === MINE ? revision : 3),
      first: (call) => {
        if (pathOf(call) === `/changesets/${CS}/entries` && !isDry(call) && (call.body as { entry: string }).entry === HERE) revision = 4;
        return undefined;
      },
    });
    const dialog = await open(fake);
    await tickTwo(dialog);
    await askFor(dialog);
    expect((await within(dialog).findByTestId("publish-changed")).textContent).toContain("Pruning roses was edited after you ticked it, so it hasn't moved.");
    expect(fake.changeset.entries).toEqual([HERE]);
    await press(dialog, "Try again");
    await askedNote();
    expect(fake.changeset.entries).toEqual([HERE, MINE]);
  });

  /** Two pages, one of which is moved without its draft being written: the token of a dry run before that is refused. */
  function movable(options: Options = {}) {
    let section = "alpha";
    const fake: Fake = host({
      ...options,
      address: (e) => (e === MINE ? `/${section}/roses` : e === HERE ? "/garden" : undefined),
      first: (call) => (pathOf(call).endsWith("/publish") && call.confirmToken !== null && section === "beta" && published(fake, HERE, true).length < 3 ? problem(409, "conflict", "approvalStale", "It changed since the dry run.", "Run the dry run again.") : undefined),
    });
    return { fake, moveIt: () => void (section = "beta") };
  }

  it("a page moved right before the press is shown with its new address, and goes out on the next press", async () => {
    const { fake, moveIt } = movable();
    const dialog = await open(fake);
    await tickTwo(dialog);
    expect(row(dialog, MINE).textContent).toContain("/alpha/roses");
    moveIt();
    await press(dialog, "Publish 2 pages");
    const said = (await within(dialog).findByTestId("publish-changed")).textContent;
    expect(said).toBe("Pruning roses gets another address than when you ticked it: /beta/roses. It was moved, or a page above it was moved or renamed.Nothing has gone out. Go on when it is right.");
    expect(row(dialog, MINE).textContent).toContain("/beta/roses");
    expect(screen.queryByTestId("toast")).toBeNull();
    expect(await axeViolations()).toEqual([]);
    await press(dialog, "Publish 2 pages");
    expect((await screen.findByTestId("toast")).textContent).toContain("2 pages are published.");
  });

  it.each(["ask", "schedule"])("a page moved right before it goes into a request stops that, with nothing made (%s)", async (how) => {
    const { fake, moveIt } = movable();
    const dialog = await open(fake);
    await tickTwo(dialog);
    moveIt();
    if (how === "ask") await askFor(dialog);
    else {
      fireEvent.click(await within(dialog).findByTestId("publish-schedule"));
      fireEvent.click(await within(dialog).findByTestId("publish-schedule-confirm"));
    }
    expect((await within(dialog).findByTestId("publish-changed")).textContent).toContain("Pruning roses gets another address than when you ticked it: /beta/roses.");
    expect(writes(fake)).toEqual([]);
    await askFor(dialog);
    await askedNote();
    expect(fake.changeset.entries).toEqual([HERE, MINE]);
  });

  it("goes into no changeset when it can't be checked again, and says so", async () => {
    let down = false;
    const fake: Fake = host({ first: (call) => (down && pathOf(call).endsWith("/publish") ? problem(503, "unavailable", "databaseUnavailable", "It is down.", "Try later.") : undefined) });
    const dialog = await open(fake);
    await ready(dialog, HERE);
    down = true;
    await askFor(dialog);
    await within(dialog).findByTestId("publish-check-failed");
    expect(within(dialog).queryByTestId("publish-changed")).toBeNull();
    expect(writes(fake)).toEqual([]);
  });

  it("says that a page deleted meanwhile isn't there, by its title", async () => {
    const refused: { [entry: string]: Answer } = {};
    const { fake, edit } = edited(MINE, { refused });
    const dialog = await open(fake);
    await tickTwo(dialog);
    edit();
    refused[MINE] = problem(404, "not_found", "entry", `There is no entry '${MINE}'.`, "Check the id.");
    await press(dialog, "Publish 2 pages");
    expect((await within(dialog).findByTestId("publish-changed")).textContent).toContain("Pruning roses changed after you ticked it");
    expect(within(row(dialog, MINE)).getByTestId("publish-gone").textContent).toBe("It isn't there any more. Someone may have deleted it.Untick it to publish the rest.");
    expect(dialog.textContent).not.toContain(MINE);
    expect(dialog.textContent).not.toContain("Untitled");
  });

  it("says so when a draft went away after its tick, and counts what is left", async () => {
    const same: string[] = [];
    const { fake, edit } = edited(MINE, { same });
    const dialog = await open(fake);
    await tickTwo(dialog);
    edit();
    same.push(MINE);
    await press(dialog, "Publish 2 pages");
    await within(dialog).findByTestId("publish-changed");
    expect(within(row(dialog, MINE)).getByTestId("publish-nothing")).toBeTruthy();
    await press(dialog, "Publish this page");
    expect((await screen.findByTestId("toast")).textContent).toContain("The page is published.");
  });

  it("names only the new page whose draft went into a request, and links that", async () => {
    const same: string[] = [];
    const refused: { [entry: string]: Answer } = {};
    const drafts: { [entry: string]: Json[] } = {};
    const { fake, edit } = edited(MINE, { same, refused, drafts });
    const dialog = await open(fake);
    await tickTwo(dialog);
    edit();
    same.push(MINE);
    // What the core reads of a page that was never live and has no draft: empty fields.
    refused[MINE] = problem(422, "validation", "requiredMissing", "'heading' is required to publish in 'en'.", "Set the fields.", { errors: [{ pointer: "/fields/heading", code: "requiredMissing", message: "'heading' is required to publish in 'en'", entry: MINE, locale: "en" }] });
    drafts[MINE] = [{ changeset: null, locale: "en", revision: 4, changedFields: [], conflicts: 0, updatedBy: ola, updatedAt: "2026-11-29T09:00:00Z" }, { changeset: { id: CS, title: "Frost", state: "open" }, locale: "en", revision: 5, changedFields: ["heading"], conflicts: 0, updatedBy: ola, updatedAt: "2026-11-29T09:00:00Z" }];
    await press(dialog, "Publish 2 pages");
    expect((await within(dialog).findByTestId("publish-changed")).textContent).toMatch(/^Pruning roses changed after you ticked it/);
    const away = within(row(dialog, MINE)).getByTestId("publish-away");
    expect(away.textContent).toContain("Its edits aren't in the draft any more. They are in Frost.");
    expect(within(away).getByRole("link", { name: "Frost" }).getAttribute("href")).toContain(`/changesets/${CS}`);
    expect(within(dialog).queryByTestId("publish-problems")).toBeNull();
    fireEvent.click(await box(dialog, "Pruning roses"));
    await press(dialog, "Publish this page");
    expect((await screen.findByTestId("toast")).textContent).toContain("The page is published.");
  });
});

describe("text that isn't saved", () => {
  it("stops everything, stays in the form, and goes out once it is saved", async () => {
    let broken = true;
    const fake = host({ first: (call) => (call.method === "PATCH" ? (broken ? problem(500, "internal", "internal", "It broke.", "Try again.") : { status: 200, body: { entry: { id: HERE, type: "article", locale: "en", sys: { site: "main", version: null, revision: 4, status: "changed", title: "Typed", url: null, locales: ["en"], createdAt: "2026-11-01T08:00:00Z", updatedAt: "2026-11-29T09:00:00Z", publishedAt: null, firstPublishedAt: null, parent: null, leases: [] }, fields: { slug: "a", heading: "Typed", summary: "New" } }, draft: { revision: 4, changedFields: ["heading"], conflicts: [] }, warnings: [] } }) : undefined) });
    renderAt(`/admin/entries/${HERE}?locale=en`, fake);
    const heading = await screen.findByRole<HTMLInputElement>("textbox", { name: /Heading/ });
    fireEvent.change(heading, { target: { value: "Typed" } });
    fireEvent.click(await screen.findByTestId("editor-publish"));
    const dialog = await screen.findByTestId("publish-entry");
    expect((await within(dialog).findByTestId("publish-unsaved")).textContent).toContain("Something you typed here isn't saved");
    expect(within(dialog).getByTestId<HTMLButtonElement>("publish-confirm").disabled).toBe(true);
    expect(published(fake, HERE, true)).toHaveLength(0);
    expect(await axeViolations()).toEqual([]);
    // Nor past it with another entry.
    fireEvent.click(await box(dialog, "Pruning roses"));
    fireEvent.click(await box(dialog, "Typed"));
    await within(dialog).findByTestId("publish-unsaved");
    expect(within(dialog).getByTestId<HTMLButtonElement>("publish-confirm").disabled).toBe(true);
    expect(fake.calls.filter((c) => pathOf(c).endsWith("/publish"))).toEqual([]);
    expect(heading.value).toBe("Typed");
    broken = false;
    fireEvent.click(await box(dialog, "Pruning roses"));
    fireEvent.click(await box(dialog, "Typed"));
    await press(dialog, "Publish this page");
    await screen.findByTestId("toast");
  });
});

describe("what isn't in the draft, and what belongs to no site", () => {
  it("leaves out an entry whose draft moved into a request", async () => {
    const dialog = await open(host({ rows: rows.map((r) => (r.id === MINE ? { ...r, movedAway: true } : r)) }));
    await within(dialog).findByText("Ingrid Berg");
    expect(within(dialog).queryByText("Pruning roses")).toBeNull();
  });

  it("with several sites, lists the site's entries and those of no site", async () => {
    const listed: Row[] = [...rows.map((r) => (r.id === AUTHOR ? { ...r, site: null } : r)), { id: id(9), type: "article", title: "In the help centre", status: "changed", by: ola, minutes: 2, site: "docs" }];
    const sites = ["main", "docs"].map((site) => ({ id: site, locales: ["en"], defaultLocale: "en", urlStrategy: "localePrefixExceptDefault", origin: null, aliases: [], indexable: false }));
    const fake = host({
      rows: listed,
      access: { sites: [{ site: "main", types: [] }, { site: "docs", types: [] }], unsited: [{ type: "author", permissions: ["content.read", "content.write", "content.publish"], publishDirectly: true }] },
      first: (call) => (pathOf(call) === "/sites" ? { status: 200, body: { items: sites } } : undefined),
    });
    const dialog = await open(fake);
    await within(dialog).findByText("Ingrid Berg");
    await within(dialog).findByText("Pruning roses");
    expect(within(dialog).queryByText("In the help centre")).toBeNull();
  });

  it("shows others' edits past hundreds of the person's own", async () => {
    const many = [rows[0]!, ...Array.from({ length: 400 }, (_, i): Row => ({ id: id(300 + i), type: "article", title: `Bed ${i + 1}`, status: "changed", by: ola, minutes: 10 + i })), { ...rows[3]!, minutes: 9000 }];
    const dialog = await open(host({ rows: many }));
    expect(within(await within(dialog).findByTestId("publish-others")).getByText("Edited by others")).toBeTruthy();
    expect(await within(dialog).findByText("Seeds to sow in March")).toBeTruthy();
  });
});

describe("an entry that needs another", () => {
  const needing = (code: string, target: string, locale = "en") =>
    problem(422, "validation", code, "The entry can't be published.", "Publish the other first.", { errors: [{ pointer: code === "parentNotLive" ? "/sys/parent" : "/fields/author", code, message: "It isn't live.", target, locale }] });
  const inChangeset = (locale: string | null): Json => ({ changeset: { id: CS, title: "Spring launch", kind: "named", state: "open", owner: ola }, locale, revision: 7, changedFields: ["heading"], conflicts: 0, updatedBy: ola, updatedAt: "2026-11-29T09:00:00Z" });

  it.each([["a setting that requires it", "requiredRefNotLive"], ["its new parent", "parentNotLive"]])("names it (%s), ticks both, and they go out in one call", async (_, code) => {
    const fake = host({ refused: { [HERE]: needing(code, AUTHOR) } });
    const dialog = await open(fake);
    const notice = await within(dialog).findByTestId("publish-needs");
    await waitFor(() => expect(notice.textContent).toContain("Needs the author Ingrid Berg, which isn't on the site in English yet. It has unpublished edits that can go out with this."));
    await stoppedRow(dialog, HERE, "Planning a spring garden");
    expect(await axeViolations()).toEqual([]);
    fireEvent.click(within(notice).getByRole("button", { name: "Tick both" }));
    await ready(dialog, AUTHOR);
    await ready(dialog, HERE);
    await press(dialog, "Publish 2 entries");
    expect((await screen.findByTestId("toast")).textContent).toContain("2 entries are published.");
    expect(writes(fake).map((c) => c.body)).toEqual([{ with: [AUTHOR] }]);
  });

  it("follows a new page under a new section under a new section, a step at a time", async () => {
    const fake = host({ refused: { [HERE]: needing("parentNotLive", MINE), [MINE]: needing("parentNotLive", THEIRS) } });
    const dialog = await open(fake);
    fireEvent.click(await within(row(dialog, HERE)).findByTestId("publish-tick-with"));
    const next = await within(await waitFor(() => row(dialog, MINE))).findByTestId("publish-needs");
    await waitFor(() => expect(next.textContent).toContain("Needs the article Seeds to sow in March"));
    // The first is met now, and says no more.
    expect(within(row(dialog, HERE)).queryByTestId("publish-needs")).toBeNull();
    fireEvent.click(within(next).getByTestId("publish-tick-with"));
    await press(dialog, "Publish 3 pages");
    expect((await screen.findByTestId("toast")).textContent).toContain("3 pages are published.");
  });

  it("says in the language what a parent without it lacks, and offers nothing that can't work", async () => {
    const fake = host({ refused: { [HERE]: needing("parentNotLive", MINE, "nb") }, same: [MINE] });
    const dialog = await open(fake);
    const notice = await within(dialog).findByTestId("publish-needs");
    await waitFor(() => expect(notice.textContent).toContain("Needs the article Pruning roses, which isn't on the site in Norwegian Bokmål yet. It has no unpublished edits that would put it there."));
    expect(within(notice).queryByRole("button")).toBeNull();
    // Ticking it by hand says the same.
    fireEvent.click(await box(dialog, "Pruning roses"));
    await waitFor(() => expect(row(dialog, MINE).dataset["state"]).toBe("nothing"));
    await stoppedRow(dialog, HERE, "Planning a spring garden");
    expect(within(row(dialog, HERE)).queryByTestId("publish-tick-with")).toBeNull();
  });

  it("links the changeset that has the section", async () => {
    const fake = host({ rows: rows.map((r) => (r.id === MINE ? { ...r, movedAway: true } : r)), refused: { [HERE]: needing("parentNotLive", MINE) }, same: [MINE], drafts: { [MINE]: [inChangeset("en")] } });
    const dialog = await open(fake);
    const notice = await within(dialog).findByTestId("publish-needs");
    await waitFor(() => expect(notice.textContent).toContain("What would put it there is in the request Spring launch, so publish that first."));
    expect(within(notice).getByRole("link", { name: "Spring launch" }).getAttribute("href")).toBe(`/admin/changesets/${CS}`);
    expect(within(notice).queryByRole("button")).toBeNull();
  });

  it("names the section by its title in the changeset, where the shared draft has nothing left of it", async () => {
    const missing = problem(422, "validation", "requiredMissing", "'heading' is required to publish in 'en'.", "Set the fields.", { errors: [{ pointer: "/fields/heading", code: "requiredMissing", message: "'heading' is required to publish in 'en'", entry: MINE, locale: "en" }] });
    const emptied: Json = { changeset: null, locale: "en", revision: 4, changedFields: [], conflicts: 0, updatedBy: ola, updatedAt: "2026-11-29T09:00:00Z" };
    const untitled = rows.map((r) => (r.id === MINE ? { ...r, movedAway: true, title: "Untitled" } : r));
    const fake = host({
      rows: untitled,
      refused: { [HERE]: needing("parentNotLive", MINE), [MINE]: missing },
      drafts: { [MINE]: [emptied, inChangeset("en")] },
      first: (call) => (pathOf(call) === `/entries/${MINE}` && urlOf(call).searchParams.get("changeset") === CS ? { status: 200, body: { id: MINE, type: "article", locale: "en", sys: { site: "main", title: "Pruning roses", status: "unpublished" }, fields: {} } } : undefined),
    });
    const dialog = await open(fake);
    const notice = await within(dialog).findByTestId("publish-needs");
    await waitFor(() => expect(notice.textContent).toContain("Pruning roses, which isn't on the site in English yet. What would put it there is in the request Spring launch, so publish that first."));
    expect(within(notice).getByRole("link", { name: "Pruning roses" }).getAttribute("href")).toContain(`changeset=${CS}`);
    expect(within(notice).queryByRole("button")).toBeNull();
  });

  it("says why the other can't go out either", async () => {
    const dialog = await open(host({ refused: { [HERE]: needing("parentNotLive", MINE), [MINE]: refusal(MINE) } }));
    const notice = await within(row(dialog, HERE)).findByTestId("publish-needs");
    await waitFor(() => expect(notice.textContent).toContain("It has unpublished edits, but they can't go out: The heading is required."));
    expect(within(notice).queryByRole("button")).toBeNull();
  });

  it("schedules both too, and says so again when the other is unticked", async () => {
    const fake = host({ refused: { [HERE]: needing("requiredRefNotLive", AUTHOR) } });
    const dialog = await open(fake);
    fireEvent.click(await within(dialog).findByTestId("publish-tick-with"));
    await ready(dialog, AUTHOR);
    fireEvent.click(await box(dialog, "Ingrid Berg"));
    await stoppedRow(dialog, HERE, "Planning a spring garden");
    fireEvent.click(await within(dialog).findByTestId("publish-tick-with"));
    await ready(dialog, HERE);
    fireEvent.click(within(dialog).getByTestId("publish-schedule"));
    fireEvent.click(within(dialog).getByTestId("publish-schedule-confirm"));
    await screen.findByTestId("toast");
    expect([fake.changeset.state, fake.changeset.entries.length]).toEqual(["scheduled", 2]);
  });
});

describe("a missing language on a target", () => {
  const missing = (target: string) =>
    problem(422, "validation", "targetLanguageMissing", "The entry can't be published", "Add the language to the referenced entry with entries.addLocale.", {
      fix: { operation: "entries.addLocale", input: { entry: target, locale: "nb" } },
      errors: [{ pointer: "/fields/form", code: "targetLanguageMissing", message: `'/fields/form' points to '${target}', which has no 'nb' variant`, entry: HERE, locale: "nb", target }],
    });
  const withLocale = { operations: [...operations, "entries.addLocale"] };

  it("repeats the dry run after the language is added, keeps the notice, and focuses its open button", async () => {
    let added = false;
    const fake = host({
      access: withLocale,
      first: (call) => {
        const path = pathOf(call);
        if (path === `/entries/${AUTHOR}/locales` && call.method === "POST") {
          added = true;
          return { status: 201, body: { entry: { id: AUTHOR, type: "author", locale: null, sys: { title: "Ingrid Berg", locales: [] }, fields: {} } } };
        }
        if (path === `/entries/${HERE}/publish` && isDry(call) && !added) return missing(AUTHOR);
        return undefined;
      },
    });
    const dialog = await open(fake);
    const add = await within(dialog).findByRole("button", { name: "Add Norwegian Bokmål to Ingrid Berg" });
    expect(within(dialog).getByText("Ingrid Berg has no text in Norwegian Bokmål yet.")).toBeTruthy();
    expect(within(dialog).getByText("Add the language, then publish.")).toBeTruthy();
    fireEvent.click(add);
    const notice = await within(dialog).findByTestId(`language-added-${AUTHOR}-nb`);
    await waitFor(() => expect(row(dialog, HERE).dataset["state"]).toBe("ready"));
    await waitFor(() => expect(within(dialog).queryByText("Ingrid Berg has no text in Norwegian Bokmål yet.")).toBeNull());
    expect(within(dialog).getByTestId(`language-added-${AUTHOR}-nb`)).toBe(notice);
    const openButton = within(notice).getByRole("button", { name: "Open Ingrid Berg in Norwegian Bokmål" });
    await waitFor(() => expect(document.activeElement).toBe(openButton));
    expect(within(dialog).getByTestId<HTMLButtonElement>("publish-confirm").disabled).toBe(false);
    expect(fake.calls.filter((c) => pathOf(c) === `/entries/${HERE}/publish` && isDry(c)).length).toBeGreaterThanOrEqual(2);
  });

  it("shows the next refusal after the language is added, such as an empty required text in the new language", async () => {
    let added = false;
    const emptyNb = problem(422, "validation", "requiredMissing", "'heading' is required to publish in 'nb'.", "Set the fields listed in 'errors' on the draft, then publish again.", {
      errors: [{ pointer: "/fields/heading", code: "requiredMissing", message: "'heading' is required to publish in 'nb'", entry: HERE, locale: "nb" }],
    });
    const fake = host({
      access: withLocale,
      first: (call) => {
        const path = pathOf(call);
        if (path === `/entries/${AUTHOR}/locales` && call.method === "POST") {
          added = true;
          return { status: 201, body: { entry: { id: AUTHOR, type: "author", locale: null, sys: { title: "Ingrid Berg", locales: [] }, fields: {} } } };
        }
        if (path === `/entries/${HERE}/publish` && isDry(call)) return added ? emptyNb : missing(AUTHOR);
        return undefined;
      },
    });
    const dialog = await open(fake);
    fireEvent.click(await within(dialog).findByRole("button", { name: "Add Norwegian Bokmål to Ingrid Berg" }));
    await within(dialog).findByTestId(`language-added-${AUTHOR}-nb`);
    expect(await within(dialog).findByText("“Heading” must be filled in before this can be published.")).toBeTruthy();
    expect(within(dialog).queryByRole("button", { name: "Add Norwegian Bokmål to Ingrid Berg" })).toBeNull();
    expect(within(dialog).getByTestId(`language-added-${AUTHOR}-nb`)).toBeTruthy();
  });
});

describe("links and answers", () => {
  it("a problem's link closes the dialog and focuses the field, a second time too", async () => {
    const fake = host({ refused: { [HERE]: refusal(HERE) } });
    let dialog = await open(fake);
    for (let i = 0; i < 2; i++) {
      const problems = await within(dialog).findByTestId("publish-problems");
      fireEvent.click(await within(problems).findByRole("link"));
      await waitFor(() => expect(screen.queryByTestId("publish-entry")).toBeNull());
      await waitFor(() => expect(document.activeElement?.closest("[data-path]")?.getAttribute("data-path")).toBe("heading"), { timeout: 3000 });
      fireEvent.click(screen.getByTestId("editor-publish"));
      dialog = await screen.findByTestId("publish-entry");
    }
  });

  it("a dry run that gets no answer is tried again, with the entry still ticked", async () => {
    let left = 1;
    const fake = host({ first: (call) => (pathOf(call) === `/entries/${HERE}/publish` && left-- > 0 ? problem(503, "unavailable", "entriesBusy", "Busy.", "Try again.") : undefined) });
    const dialog = await open(fake);
    const failed = await within(dialog).findByTestId("publish-check-failed");
    expect((await box(dialog, "Planning a spring garden")).checked).toBe(true);
    fireEvent.click(within(failed).getByRole("button", { name: "Try again" }));
    await press(dialog, "Publish this page");
    await screen.findByTestId("toast");
  });

  it("a publish that got no answer is sent again as it was, with its token and key", async () => {
    let left = 1;
    const fake = host({ first: (call) => (call.confirmToken !== null && pathOf(call).endsWith("/publish") && left-- > 0 ? problem(502, "unavailable", "badGateway", "No answer.", "Try again.") : undefined) });
    const dialog = await open(fake);
    await tickTwo(dialog);
    await press(dialog, "Publish 2 pages");
    await within(dialog).findAllByText(/No answer/);
    await press(dialog, "Publish 2 pages");
    await screen.findByTestId("toast");
    const [one, two] = published(fake, HERE, false);
    expect([two!.body, two!.confirmToken, two!.idempotencyKey]).toEqual([one!.body, one!.confirmToken, one!.idempotencyKey]);
  });

  it.each([false, true])("reminds of a picture without a description, and lets the person go on (needs approval: %s)", async (asks) => {
    const denied = problem(403, "refused", "approvalRequired", "It needs an approval.", "Ask for one.");
    const dialog = await open(host({ bare: { [HERE]: [MINE] }, ...(asks ? { refused: { [HERE]: denied } } : {}) }));
    const note = await within(dialog).findByTestId("without-text");
    await waitFor(() => expect(note.textContent).toContain("Pruning roses in Planning a spring garden"));
    expect(note.textContent).toContain("This doesn't stop you.");
    expect((await button(dialog, asks ? "Ask for approval" : "Publish this page")).hasAttribute("disabled")).toBe(false);
    expect(await axeViolations()).toEqual([]);
  });

  // The dry run of someone who may not publish is refused before the core looks at the writing, and says nothing of the pictures.
  it("reminds somebody who may not publish of a new picture, which goes along", async () => {
    const denied = problem(403, "forbidden", "missingPermission", "You may not publish this.", "Ask for the right.");
    const warning = (code: string): Json => ({ code, path: "/fields/hero", message: "The core's words.", entry: HERE, target: PICTURE, locales: ["en"], count: null, entries: null });
    const fake = host({
      access: { operations: [...operations, "entries.validate"] },
      rows: [...rows, { id: PICTURE, type: "image", title: "ridge.jpg", status: "unpublished", by: ola, minutes: 2, site: null }],
      first: (call) => {
        if (/^\/entries\/[^/]+\/publish$/.test(pathOf(call))) return denied;
        if (!/^\/entries\/[^/]+\/validate$/.test(pathOf(call))) return undefined;
        const along = ((call.body as { with?: string[] } | null)?.with ?? []).includes(PICTURE);
        const warnings = !pathOf(call).includes(HERE) ? [] : [warning(along ? "pictureWithoutText" : "refNotLive")];
        return { status: 200, body: { valid: true, problem: null, problems: [], problemCount: 0, warnings } };
      },
    });
    const dialog = await open(fake);
    const note = await within(dialog).findByTestId("without-text");
    await waitFor(() => expect(note.textContent).toContain("ridge.jpg in Planning a spring garden"));
    expect(row(dialog, PICTURE)).toBeTruthy();
    expect((await button(dialog, "Ask for approval")).hasAttribute("disabled")).toBe(false);
  });

  it("a refusal about none of the entries stands above them", async () => {
    const fake = host({ first: (call) => (isDry(call) && pathOf(call) === `/entries/${HERE}/publish` ? problem(422, "validation", "breaksScheduled", "The changeset 'Launch' (0195f3b0-0000-7000-8000-0000000000c9), scheduled for 2026-12-08 08:00 UTC, would fail.", "Unschedule it first.", { changeset: { id: "0195f3b0-0000-7000-8000-0000000000c9", title: "Launch", publishAt: "2026-12-08T08:00:00Z" }, cause: { code: "validation", reason: "requiredMissing" }, errors: [{ pointer: "/scheduled/0195f3b0-0000-7000-8000-0000000000c9", code: "requiredMissing", message: "'heading' is required to publish" }, { pointer: "/fields/heading", code: "requiredMissing", message: "'heading' is required to publish.", entry: MINE }] }) : undefined) });
    const dialog = await open(fake);
    expect(await within(dialog).findByText(/^Launch is scheduled for .*2026.*After this change it couldn't be published\.$/)).toBeTruthy();
    expect(within(dialog).getByTestId("broken-request").getAttribute("href")).toContain("/changesets/0195f3b0-0000-7000-8000-0000000000c9");
    // What is wrong in it, by title and field, without the core's sentence with its ids and UTC time. The dialog names the reader's own time zone, which may be UTC.
    await waitFor(() => expect(within(dialog).getByTestId("publish-problems").textContent).toBe("Pruning roses · Heading“Heading” must be filled in before this can be published."));
    expect(dialog.textContent).not.toMatch(/08:00 UTC, would fail|0195f3b0/);
    expect(within(dialog).getByTestId<HTMLButtonElement>("publish-confirm").disabled).toBe(true);
  });

  it("reads the changeset when the answer to its schedule is lost, and says so on closing while it can't be read", async () => {
    let down = false;
    const fake: Fake = host({
      first: (call) => {
        const lost = problem(502, "unavailable", "badGateway", "No answer.", "Try again.");
        if (pathOf(call) === `/changesets/${CS}/schedule` && !isDry(call)) {
          Object.assign(fake.changeset, { state: "scheduled", publishAt: (call.body as { publishAt: string }).publishAt });
          down = true;
          return lost;
        }
        return down && pathOf(call) === `/changesets/${CS}` ? lost : undefined;
      },
    });
    const dialog = await open(fake);
    await ready(dialog, HERE);
    fireEvent.click(within(dialog).getByTestId("publish-schedule"));
    fireEvent.click(within(dialog).getByTestId("publish-schedule-confirm"));
    expect((await within(dialog).findByTestId("publish-request-made")).textContent).toContain("so it may have gone through");
    down = false;
    fireEvent.click(await button(dialog, "Close"));
    expect((await screen.findByTestId("toast")).textContent).toContain("goes live");
  });

  it("refuses a time that has passed before anything moves", async () => {
    const fake = host();
    const dialog = await open(fake);
    await ready(dialog, HERE);
    fireEvent.click(within(dialog).getByTestId("publish-schedule"));
    fireEvent.change(within(dialog).getByTestId("schedule-date"), { target: { value: "2020-03-02" } });
    expect((await within(dialog).findByTestId("publish-schedule-passed")).textContent).toContain("That time has passed. Pick a later one.");
    expect(within(dialog).getByTestId<HTMLButtonElement>("publish-schedule-confirm").disabled).toBe(true);
    expect(writes(fake)).toEqual([]);
  });
});

describe("languages missing in several places", () => {
  const err = (target: string, locale: string) => ({ pointer: "/fields/form", code: "targetLanguageMissing", message: "x", entry: HERE, locale, target });
  const refuse = (errors: Json[]) => problem(422, "validation", "targetLanguageMissing", "The entry can't be published", "Add.", { errors });
  const withLocale = { operations: [...operations, "entries.addLocale"] };
  it("keeps the button of the second target after the first got its language", async () => {
    const added = new Set<string>();
    const fake = host({ access: withLocale, first: (call) => {
      const path = pathOf(call);
      const m = /^\/entries\/([^/]+)\/locales$/.exec(path);
      if (m && call.method === "POST") { added.add(m[1]!); return { status: 201, body: { entry: { id: m[1]!, type: "author", locale: null, sys: { title: "x", locales: [] }, fields: {} } } }; }
      if (path === `/entries/${HERE}/publish` && isDry(call)) { const left = [AUTHOR, MINE].filter((t) => !added.has(t)); if (left.length) return refuse(left.map((t) => err(t, "nb"))); }
      return undefined;
    } });
    const dialog = await open(fake);
    await within(dialog).findByRole("button", { name: "Add Norwegian Bokmål to Pruning roses" });
    fireEvent.click(await within(dialog).findByRole("button", { name: "Add Norwegian Bokmål to Ingrid Berg" }));
    await within(dialog).findByTestId(`language-added-${AUTHOR}-nb`);
    await waitFor(() => expect(within(dialog).queryByText(/Ingrid Berg has no text/)).toBeNull());
    await new Promise((r) => setTimeout(r, 100));
    expect(within(dialog).getByText(/Pruning roses has no text/)).toBeTruthy();
    expect(within(dialog).queryByRole("button", { name: "Add Norwegian Bokmål to Pruning roses" })).not.toBeNull();
  });
  it("keeps the button of the second language after the first was added", async () => {
    const added = new Set<string>();
    const fake = host({ access: withLocale, first: (call) => {
      const path = pathOf(call);
      if (path === "/sites") return { status: 200, body: { items: [{ id: "main", locales: ["en", "nb", "sv"], defaultLocale: "en", urlStrategy: "localePrefixExceptDefault", origin: null, aliases: [], indexable: false }] } };
      if (path === `/entries/${AUTHOR}/locales` && call.method === "POST") { added.add((call.body as { locale: string }).locale); return { status: 201, body: { entry: { id: AUTHOR, type: "author", locale: null, sys: { title: "x", locales: [] }, fields: {} } } }; }
      if (path === `/entries/${HERE}/publish` && isDry(call)) { const left = ["nb", "sv"].filter((t) => !added.has(t)); if (left.length) return refuse(left.map((l) => err(AUTHOR, l))); }
      return undefined;
    } });
    const dialog = await open(fake);
    fireEvent.click(await within(dialog).findByRole("button", { name: "Add Norwegian Bokmål to Ingrid Berg" }));
    await waitFor(() => expect(within(dialog).queryByText(/Norwegian Bokmål yet/)).toBeNull());
    await new Promise((r) => setTimeout(r, 100));
    expect(within(dialog).queryByRole("button", { name: "Add Swedish to Ingrid Berg" })).not.toBeNull();
  });
  it("offers the button at a matched list's language that is left out, and finds it ready afterwards", async () => {
    const m2 = JSON.parse(JSON.stringify(manifest)) as { types: { fields: Json[] }[] };
    m2.types[0]!.fields.push({ key: "items", kind: "components", label: "Items", localized: true, matched: true, components: [] });
    let added = false;
    const nb = { changeset: null, locale: "nb", revision: 3, changedFields: ["items"], conflicts: 0, updatedBy: ola, updatedAt: "2026-11-29T09:00:00Z" };
    const fake = host({ access: withLocale, drafts: { [HERE]: [nb] }, first: (call) => {
      const path = pathOf(call);
      if (path === "/schema") return { status: 200, body: { hash: "h", applied: true, appliedHash: "h", manifest: m2 as unknown as Json } };
      if (path === `/entries/${HERE}` && call.method === "GET") return { status: 200, body: { id: HERE, type: "article", locale: "en", sys: { site: "main", version: null, revision: 3, status: "changed", title: "Planning a spring garden", url: null, locales: ["en", "nb"], createdAt: "2026-11-01T08:00:00Z", updatedAt: "2026-11-29T09:00:00Z", publishedAt: null, firstPublishedAt: null, parent: null, leases: [] }, fields: { slug: "a", heading: "Planning a spring garden", summary: "New" } } };
      if (path === `/entries/${AUTHOR}/locales` && call.method === "POST") { added = true; return { status: 201, body: { entry: { id: AUTHOR, type: "author", locale: null, sys: { title: "x", locales: [] }, fields: {} } } }; }
      if (path === `/entries/${HERE}/publish` && isDry(call) && !added && ((call.body as { locales?: string[] }).locales ?? ["nb"]).includes("nb")) return refuse([err(AUTHOR, "nb")]);
      return undefined;
    } });
    const dialog = await open(fake);
    const left = await within(dialog).findByTestId("publish-language-left-out-nb");
    expect(left.textContent).toBe("It uses an entry that has no text in this language yet.");
    fireEvent.click(await within(dialog).findByRole("button", { name: "Add Norwegian Bokmål to Ingrid Berg" }));
    await waitFor(() => expect(within(dialog).queryByTestId("publish-language-left-out-nb")).toBeNull());
    expect(within(within(dialog).getByTestId("publish-language-nb")).getByRole<HTMLInputElement>("checkbox").disabled).toBe(false);
  });
});
