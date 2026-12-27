// The entry's publish dialog (docs/spec/13-admin.md#publishing): what it lists and ticks, what each ticked entry's dry
// run says, one entry and several, asking for approval and scheduling, each step that can fail, and who sees what.
import { cleanup, fireEvent, screen, waitFor, within } from "@testing-library/react";
import { afterEach, describe, expect, it } from "vitest";
import { accessOf, axeViolations, fakeHost, problem, renderAt, type Answer, type Call, type Json } from "./harness.js";

afterEach(() => {
  cleanup();
  sessionStorage.clear();
});

const BASE = "/api/authoring/v1";
const CS = "0195f3b0-1a2b-7c3d-8e4f-5a6b7c8d9e51";
const id = (n: number) => `0195f3b0-1a2b-7c3d-8e4f-${(0xe00 + n).toString(16).padStart(12, "0")}`;
const HERE = id(1);
const MINE = id(2);
const AUTHOR = id(3);
const THEIRS = id(4);
const urlOf = (call: Call) => new URL(call.path, "https://cms.example.com");
const pathOf = (call: Call) => urlOf(call).pathname.slice(BASE.length);
const isDry = (call: Call) => urlOf(call).searchParams.get("dryRun") === "true";

const text = (key: string, label: string): Json => ({ key, kind: "text", label, localized: true, nullable: true });
const manifest: Json = {
  types: [
    { key: "article", name: "Article", label: "Article", kind: "page", localized: true, titleField: "heading", fields: [{ key: "slug", kind: "slug", builtIn: true, required: true, localized: true, nullable: false }, text("heading", "Heading"), text("summary", "Summary")] },
    { key: "author", name: "Author", label: "Author", kind: "entry", localized: false, titleField: "name", fields: [{ key: "name", kind: "text", label: "Name", required: true }] },
  ],
};
const operations = ["access.mine", "entries.find", "entries.get", "entries.update", "entries.publish", "schema.get", "changesets.get", "changesets.list", "changesets.create", "changesets.addEntry", "changesets.requestReview", "changesets.schedule", "changesets.publish", "changesets.abandon"];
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
  leased?: string[];
  /** The draft's revision, by entry. */
  revision?: (entry: string) => number;
  /** What publishing the changeset puts live (all that moved into it). */
  live?: string[];
}

/** An editor on one article, among its site's unpublished edits, that keeps the changeset the dialog makes. */
function host({ rows: listed = rows, access = {}, first, held, refused = {}, same = [], leased = [], revision = () => 3, live }: Options = {}) {
  const changeset = { made: false, title: "", state: "open", entries: [] as string[], publishAt: null as string | null };
  const view = (): Json => ({
    id: CS, title: changeset.title, description: null, kind: "named", state: changeset.state, owner: ola, publishAt: changeset.publishAt, version: 1 + changeset.entries.length, contentHash: `sha256:${changeset.entries.length}`,
    createdAt: "2026-11-29T09:00:00Z", updatedAt: "2026-11-29T09:00:00Z", publishedAt: null, reviewRequestedAt: null, failure: null, conflicts: 0, authors: [], entries: [], warnings: [],
    review: { requested: null, approvals: [], rejected: null, approved: false, approvalStale: false, approvalPath: "", history: [], authors: [] },
  });
  const entryBody = (entry: string): Json => {
    const row = listed.find((r) => r.id === entry)!;
    return {
      id: entry, type: row.type, locale: row.type === "article" ? "en" : null,
      sys: { site: "main", version: null, revision: revision(entry), status: row.status, title: row.title, url: null, locales: ["en"], createdAt: "2026-11-01T08:00:00Z", updatedAt: "2026-11-29T09:00:00Z", publishedAt: null, firstPublishedAt: null, parent: null, leases: [] },
      fields: row.type === "article" ? { slug: "a", heading: row.title, summary: "New" } : { name: row.title },
    };
  };
  const token = (call: Call, value: string) => (isDry(call) ? { headers: { "aronia-confirm-token": value } } : {});
  const answer = (call: Call): Answer => {
    const own = first?.(call);
    if (own) return own;
    const path = pathOf(call);
    if (path === "/access") return { status: 200, body: accessOf({ operations, ...access }) };
    if (path === "/schema") return { status: 200, body: { hash: "h", applied: true, appliedHash: "h", manifest } };
    if (path === "/entries" && call.method === "GET") {
      const q = urlOf(call).searchParams;
      const status = q.get("status") === "draft" ? "unpublished" : q.get("status");
      const types = q.getAll("type");
      const found = listed.filter((r) => r.status === status && (types.length === 0 || types.includes(r.type)) && (!q.has("site") || q.get("site") === (r.site === undefined ? "main" : r.site)) && (q.get("editedBy") !== "me" || r.by === ola)).sort((a, b) => a.minutes - b.minutes);
      const from = Number(q.get("cursor") ?? 0);
      const limit = Number(q.get("limit") ?? 20);
      return { status: 200, body: { items: found.slice(from, from + limit).map(summary), next: from + limit < found.length ? String(from + limit) : null } };
    }
    if (path === "/changesets" && call.method === "POST") {
      changeset.made = true;
      changeset.title = String((call.body as { title: string }).title);
      return { status: 201, body: view() };
    }
    if (path === `/changesets/${CS}/entries`) {
      const { entry } = call.body as { entry: string };
      if (!isDry(call)) changeset.entries.push(entry);
      const warnings: Json = isDry(call) && leased.includes(entry) ? [{ code: "leasedBy", path: null, message: "Kari Nordmann is editing the shared draft (English).", count: null, entries: null }] : [];
      return { status: 200, body: { ...(view() as object), warnings } as Json, ...token(call, `move-${entry}`) };
    }
    if (path === `/changesets/${CS}/request-review`) {
      changeset.state = "in_review";
      return { status: 200, body: view() };
    }
    if (path === `/changesets/${CS}/schedule`) {
      if (!isDry(call)) Object.assign(changeset, { state: "scheduled", publishAt: (call.body as { publishAt: string }).publishAt });
      return { status: 200, body: view(), ...token(call, "schedule") };
    }
    if (path === `/changesets/${CS}/publish`) {
      if (!isDry(call)) changeset.state = "published";
      return { status: 200, body: { changeset: view(), entries: (live ?? changeset.entries).map((entry) => ({ entry, type: "article", published: [{ locale: "en", version: "v2", number: 2 }], unpublished: [], lifecycle: "update", routes: [] })), dryRun: isDry(call), warnings: [] }, ...token(call, "together") };
    }
    if (path === `/changesets/${CS}/abandon`) return { status: 200, body: { ...(view() as object), state: "abandoned" } as Json, ...token(call, "abandon") };
    if (path === `/changesets/${CS}`) return { status: 200, body: view() };
    const [, entry = "", rest = ""] = /^\/entries\/([^/]+)(?:\/(.*))?$/.exec(path) ?? [];
    if (!listed.some((r) => r.id === entry)) return undefined;
    if (rest === "") return { status: 200, body: entryBody(entry) };
    if (rest === "events") return { status: 200, body: { items: [], next: null } };
    if (rest === "leases") return { status: 200, body: { entry, locale: "en", changeset: null, held: true, lease: null, takenOver: false, renewAfter: 30 } };
    if (rest === "publish") {
      if (refused[entry]) return refused[entry];
      const nothing = same.includes(entry);
      return {
        status: 200,
        body: {
          entry: entryBody(entry), draft: null, unchanged: nothing, dryRun: isDry(call), undo: null, links: { preview: null, admin: null, live: null },
          changes: nothing ? [] : [{ path: "summary", before: "Old", after: "New" }],
          warnings: nothing ? [{ code: "nothingToPublish", path: null, message: "Nothing to publish.", count: null, entries: null }] : [],
          published: { version: "v2", number: 2, routes: [], parts: [{ locale: "en", version: "v2", number: 2 }], locales: ["en"] },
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
const writes = (fake: Fake) => fake.calls.filter((c) => c.method === "POST" && !isDry(c) && /^\/(changesets|entries\/[^/]+\/publish)/.test(pathOf(c)));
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
/** Ticks the person's other article beside the opened one. */
async function tickTwo(dialog: HTMLElement) {
  fireEvent.click(await box(dialog, "Pruning roses"));
  await ready(dialog, HERE);
  await ready(dialog, MINE);
}
const refusal = (entry: string): Answer => problem(422, "validation", "validationFailed", "The entry has problems.", "Fix them.", { errors: [{ pointer: "/fields/heading", code: "required", message: "The heading is required.", entry, locale: "en" }] });

describe("what the publish dialog lists", () => {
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
    for (const entry of [MINE, AUTHOR, THEIRS]) expect(published(fake, entry, true)).toHaveLength(0);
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

  it("without the right to make changesets, is about the opened entry alone", async () => {
    const fake = host({ access: { operations: without("changesets.create", "changesets.addEntry") } });
    const dialog = await open(fake);
    await ready(dialog, HERE);
    expect(within(dialog).getAllByTestId("publish-row")).toHaveLength(1);
    expect(within(dialog).queryByTestId("publish-schedule")).toBeNull();
    expect(within(dialog).queryByTestId("publish-ask")).toBeNull();
    expect(fake.calls.some((c) => pathOf(c) === "/entries" && urlOf(c).searchParams.has("status"))).toBe(false);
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

  it("several go out together through a changeset, each step with its dry run's token and a key of its own", async () => {
    const fake = host();
    const dialog = await open(fake);
    await tickTwo(dialog);
    await press(dialog, "Publish 2 pages");
    expect((await screen.findByTestId("toast")).textContent).toContain("2 pages are published.");
    expect(writes(fake).map((c) => [pathOf(c), c.confirmToken])).toEqual([
      ["/changesets", null],
      [`/changesets/${CS}/entries`, `move-${HERE}`],
      [`/changesets/${CS}/entries`, `move-${MINE}`],
      [`/changesets/${CS}/publish`, "together"],
    ]);
    expect(writes(fake)[0]!.body).toEqual({ title: "Publish Planning a spring garden and 1 more" });
    expect(writes(fake).slice(1, 3).map((c) => c.body)).toEqual([{ entry: HERE, move: true }, { entry: MINE, move: true }]);
    const keys = writes(fake).map((c) => c.idempotencyKey);
    expect(keys).not.toContain(null);
    expect(new Set(keys).size).toBe(4);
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
    const here = await box(dialog, "Planning a spring garden");
    expect([here.checked, here.disabled]).toEqual([false, true]);
    fireEvent.click(await box(dialog, "Pruning roses"));
    await press(dialog, "Publish 1 page");
    await screen.findByTestId("toast");
    expect(published(fake, MINE, false)).toHaveLength(1);
  });

  it("with nothing to publish anywhere, only closes", async () => {
    const dialog = await open(host({ rows: [rows[0]!], same: [HERE] }));
    await within(dialog).findByTestId("publish-nothing");
    await waitFor(() => expect(within(dialog).queryByTestId("publish-confirm")).toBeNull());
    fireEvent.click(await button(dialog, "Close"));
    await waitFor(() => expect(screen.queryByTestId("publish-entry")).toBeNull());
  });

  it("an entry with a problem comes unticked with a link to its field, and doesn't hold the others back", async () => {
    const fake = host({ refused: { [MINE]: refusal(MINE) } });
    const dialog = await open(fake);
    fireEvent.click(await box(dialog, "Pruning roses"));
    const problems = await within(row(dialog, MINE)).findByTestId("publish-problems");
    expect(within(problems).getAllByRole("link").some((a) => a.getAttribute("href")!.startsWith(`/admin/entries/${MINE}`) && a.getAttribute("href")!.includes("field=heading"))).toBe(true);
    const at = await box(dialog, "Pruning roses");
    expect([at.checked, at.disabled]).toEqual([false, true]);
    expect(await axeViolations()).toEqual([]);
    await press(dialog, "Publish this page");
    await screen.findByTestId("toast");
    expect(published(fake, HERE, false)).toHaveLength(1);
  });

  it("runs a few dry runs at a time", async () => {
    let running = 0;
    let most = 0;
    const release: (() => void)[] = [];
    const many = [rows[0]!, ...Array.from({ length: 5 }, (_, i): Row => ({ id: id(200 + i), type: "article", title: `Bed ${i + 1}`, status: "changed", by: ola, minutes: 10 + i }))];
    const held = async (call: Call) => {
      if (!isDry(call) || !pathOf(call).endsWith("/publish")) return;
      most = Math.max(most, ++running);
      await new Promise<void>((resolve) => release.push(resolve));
      running--;
    };
    const fake = host({ rows: many, held });
    const dialog = await open(fake);
    for (let i = 1; i <= 5; i++) fireEvent.click(await box(dialog, `Bed ${i}`));
    await waitFor(() => expect(release).toHaveLength(3));
    for (let i = 0; i < 6; i++) {
      await waitFor(() => expect(release.length).toBeGreaterThan(i));
      release[i]!();
    }
    for (const r of many) await ready(dialog, r.id);
    expect(most).toBe(3);
  });
});

describe("a step that fails", () => {
  const failing = (at: (call: Call) => boolean) => {
    let left = 1;
    return (call: Call): Answer | undefined => (!isDry(call) && at(call) && left-- > 0 ? problem(503, "unavailable", "entriesBusy", "The entries are busy.", "Try again.") : undefined);
  };

  it("making the changeset: nothing was made, and trying again makes one with the same key", async () => {
    const fake = host({ first: failing((c) => c.method === "POST" && pathOf(c) === "/changesets") });
    const dialog = await open(fake);
    await tickTwo(dialog);
    await press(dialog, "Publish 2 pages");
    expect(await within(dialog).findByText(/The entries are busy/)).toBeTruthy();
    expect(within(dialog).queryByTestId("publish-request-made")).toBeNull();
    await press(dialog, "Publish 2 pages");
    await screen.findByTestId("toast");
    const made = writes(fake).filter((c) => pathOf(c) === "/changesets");
    expect(made).toHaveLength(2);
    expect(made[0]!.idempotencyKey).toBe(made[1]!.idempotencyKey);
  });

  it("moving the second entry: names it, links the changeset, and goes on from there", async () => {
    const fake = host({ first: failing((c) => pathOf(c) === `/changesets/${CS}/entries` && (c.body as { entry: string }).entry === MINE) });
    const dialog = await open(fake);
    await tickTwo(dialog);
    await press(dialog, "Publish 2 pages");
    const made = await within(dialog).findByTestId("publish-request-made");
    expect(made.textContent).toContain("Some of what you ticked is in the changeset Publish Planning a spring garden and 1 more");
    expect(within(made).getByRole("link").getAttribute("href")).toBe(`/admin/changesets/${CS}`);
    expect(within(dialog).getByText("It stopped at Pruning roses.")).toBeTruthy();
    // What has moved stays ticked.
    expect((await box(dialog, "Planning a spring garden")).disabled).toBe(true);
    expect(await axeViolations()).toEqual([]);
    await press(dialog, "Try again");
    await screen.findByTestId("toast");
    expect(writes(fake).map((c) => (c.body as { entry?: string }).entry ?? pathOf(c))).toEqual(["/changesets", HERE, MINE, MINE, `/changesets/${CS}/publish`]);
  });

  it("publishing the changeset: says it isn't published, and closing says where the work is", async () => {
    const fake = host({ first: (call) => (pathOf(call) === `/changesets/${CS}/publish` ? problem(503, "unavailable", "entriesBusy", "The entries are busy.", "Try again.") : undefined) });
    const dialog = await open(fake);
    await tickTwo(dialog);
    await press(dialog, "Publish 2 pages");
    expect((await within(dialog).findByTestId("publish-request-made")).textContent).toContain("but it isn't published yet");
    fireEvent.click(await button(dialog, "Cancel"));
    expect((await screen.findByTestId("toast")).textContent).toContain("Your work is in the changeset “Publish Planning a spring garden and 1 more” now.");
    expect(sessionStorage.getItem("aronia:working-in")).toBe(CS);
  });

  it("a changeset that needs an approval the entries didn't: asks for it there, with what was made", async () => {
    const fake = host({ first: (call) => (pathOf(call) === `/changesets/${CS}/publish` ? problem(403, "refused", "approvalRequired", "It needs an approval.", "Ask for one.") : undefined) });
    const dialog = await open(fake);
    await tickTwo(dialog);
    await press(dialog, "Publish 2 pages");
    expect((await within(dialog).findByTestId("publish-request-made")).textContent).toContain("nobody is asked to approve it yet");
    await press(dialog, "Ask for approval");
    expect((await screen.findByTestId("toast")).textContent).toContain("is waiting for approval");
    expect(writes(fake).filter((c) => pathOf(c) === "/changesets")).toHaveLength(1);
  });
});

describe("asking for approval", () => {
  const needs = problem(403, "refused", "approvalRequired", "Publishing this needs an approval.", "Ask for one.");

  it("is the main action where one is needed, with a title and a message, and keeps the person on the entry in the changeset", async () => {
    const fake = host({ refused: { [HERE]: needs, [MINE]: needs } });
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
    expect((await screen.findByTestId("toast")).textContent).toContain("“Spring gardening” is waiting for approval. You find it under Changesets.");
    expect(writes(fake).at(-1)!.body).toEqual({ comment: "For Monday." });
    await waitFor(() => expect(fake.calls.some((c) => pathOf(c) === `/entries/${HERE}` && urlOf(c).searchParams.get("changeset") === CS)).toBe(true));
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
    await screen.findByTestId("toast");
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
    await press(dialog, "Publish 2 pages");
    const leased = await within(dialog).findByTestId("publish-request-leased");
    expect(leased.textContent).toContain("Planning a spring garden: Kari Nordmann is editing the shared draft");
    expect(await axeViolations()).toEqual([]);
    fireEvent.click(await button(dialog, "Back"));
    fireEvent.click(await button(dialog, "Cancel"));
    await waitFor(() => expect(writes(fake).map(pathOf)).toEqual(["/changesets", `/changesets/${CS}/abandon`]));
  });
});

describe("scheduling", () => {
  it("names the weekday, moves what is ticked into a changeset and schedules it", async () => {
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

  it("isn't offered without the right", async () => {
    const dialog = await open(host({ access: { operations: without("changesets.schedule") } }));
    await ready(dialog, HERE);
    expect(within(dialog).queryByTestId("publish-schedule")).toBeNull();
  });
});

describe("what goes out is what was shown", () => {
  const changedDry = (): Answer => ({ status: 200, headers: { "aronia-confirm-token": "new" }, body: { entry: null, changes: [{ path: "summary", before: "Old", after: "Newer" }], warnings: [], published: { version: "v2", number: 2, routes: [], parts: [{ locale: "en", version: "v2", number: 2 }], locales: ["en"] } } });
  const nothing = (): Answer => ({ status: 200, body: { entry: null, changes: [], warnings: [{ code: "nothingToPublish", path: null, message: "Nothing.", count: null, entries: null }], published: null } });
  /** From its second dry run on, an entry answers otherwise. */
  const later = (entry: string, answer: () => Answer) => {
    let runs = 0;
    return (call: Call) => (pathOf(call) === `/entries/${entry}/publish` && isDry(call) && ++runs > 1 ? answer() : undefined);
  };

  it("stops before anything moves when a draft went away after its tick, and says which", async () => {
    const fake = host({ first: later(MINE, nothing) });
    const dialog = await open(fake);
    await tickTwo(dialog);
    await press(dialog, "Publish 2 pages");
    expect((await within(dialog).findByTestId("publish-changed")).textContent).toContain("Pruning roses changed after you ticked it, so nothing has gone out.");
    expect(writes(fake)).toEqual([]);
    expect((await box(dialog, "Pruning roses")).checked).toBe(false);
    expect(await axeViolations()).toEqual([]);
    await press(dialog, "Publish this page");
    expect((await screen.findByTestId("toast")).textContent).toContain("The page is published.");
  });

  it.each([1, 2])("stops when an edit was saved after the tick, and goes on with what is shown then (%i ticked)", async (count) => {
    const fake = host({ first: later(HERE, changedDry) });
    const dialog = await open(fake);
    if (count === 2) await tickTwo(dialog);
    const label = count === 2 ? "Publish 2 pages" : "Publish this page";
    await press(dialog, label);
    await within(dialog).findByTestId("publish-changed");
    expect(writes(fake)).toEqual([]);
    await press(dialog, label);
    await screen.findByTestId("toast");
  });

  it("where an approval is needed, sees by the draft's revision that it changed", async () => {
    let revision = 3;
    const needs = problem(403, "refused", "approvalRequired", "Publishing this needs an approval.", "Ask for one.");
    const fake = host({ refused: { [HERE]: needs }, revision: () => revision });
    const dialog = await open(fake);
    await waitFor(() => expect(row(dialog, HERE).dataset["state"]).toBe("approval"));
    revision = 4;
    await press(dialog, "Ask for approval");
    await within(dialog).findByTestId("publish-changed");
    expect(writes(fake)).toEqual([]);
  });

  it("counts what went live, as the core answers", async () => {
    const dialog = await open(host({ live: [MINE] }));
    await tickTwo(dialog);
    await press(dialog, "Publish 2 pages");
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
    await ready(dialog, MINE);
    fireEvent.click(await box(dialog, "Typed"));
    expect(within(dialog).getByTestId<HTMLButtonElement>("publish-confirm").disabled).toBe(true);
    expect(writes(fake)).toEqual([]);
    expect(heading.value).toBe("Typed");
    broken = false;
    fireEvent.click(await box(dialog, "Pruning roses"));
    fireEvent.click(within(dialog).getByTestId("publish-again"));
    await ready(dialog, HERE);
    fireEvent.click(await box(dialog, "Typed"));
    await press(dialog, "Publish this page");
    await screen.findByTestId("toast");
  });
});

describe("what isn't in the shared draft, and what belongs to no site", () => {
  it("leaves out an entry whose draft moved into a changeset", async () => {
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
  const needsAuthor = problem(422, "validation", "requiredRefNotLive", "The entry can't be published.", "Publish the author first.", { errors: [{ pointer: "/fields/author", code: "requiredRefNotLive", message: "The author isn't live.", target: AUTHOR }] });
  const needsParent = problem(422, "validation", "parentNotLive", "The entry can't be published.", "Publish the parent first.", { errors: [{ pointer: "/sys/parent", code: "parentNotLive", message: "The parent isn't live." }], fix: { operation: "entries.publish", input: { entry: AUTHOR } } });

  it.each([["a reference", needsAuthor], ["its parent", needsParent]])("names it (%s), ticks both, and they go out through one changeset", async (_, refused) => {
    const fake = host({ refused: { [HERE]: refused } });
    const dialog = await open(fake);
    const notice = await within(dialog).findByTestId("publish-needs");
    await waitFor(() => expect(notice.textContent).toContain("Needs the author Ingrid Berg on the site first, or together with this."));
    const here = await box(dialog, "Planning a spring garden");
    expect([here.checked, here.disabled]).toEqual([false, true]);
    expect(await axeViolations()).toEqual([]);
    fireEvent.click(within(notice).getByRole("button", { name: "Tick both" }));
    await ready(dialog, AUTHOR);
    expect([here.checked, here.disabled]).toEqual([true, false]);
    await press(dialog, "Publish 2 entries");
    expect((await screen.findByTestId("toast")).textContent).toContain("2 ");
    expect(fake.changeset.entries.toSorted()).toEqual([HERE, AUTHOR].toSorted());
  });

  it("schedules and asks for approval of both too, and goes unticked with what it needs", async () => {
    const fake = host({ refused: { [HERE]: needsAuthor } });
    const dialog = await open(fake);
    fireEvent.click(await within(dialog).findByTestId("publish-tick-with"));
    await ready(dialog, AUTHOR);
    fireEvent.click(await box(dialog, "Ingrid Berg"));
    expect((await box(dialog, "Planning a spring garden")).checked).toBe(false);
    fireEvent.click(within(dialog).getByTestId("publish-tick-with"));
    await waitFor(() => expect(within(dialog).getByTestId<HTMLButtonElement>("publish-ask").disabled).toBe(false));
    fireEvent.click(within(dialog).getByTestId("publish-ask"));
    fireEvent.click(await button(dialog, "Back"));
    fireEvent.click(within(dialog).getByTestId("publish-schedule"));
    fireEvent.click(within(dialog).getByTestId("publish-schedule-confirm"));
    await screen.findByTestId("toast");
    expect([fake.changeset.state, fake.changeset.entries.length]).toEqual(["scheduled", 2]);
  });

  it("brings one that no list shows, and lets go of both when it has nothing to publish", async () => {
    const fake = host({ rows: rows.map((r) => (r.id === AUTHOR ? { ...r, movedAway: true } : r)), refused: { [HERE]: needsAuthor }, same: [AUTHOR] });
    const dialog = await open(fake);
    fireEvent.click(await within(dialog).findByTestId("publish-tick-with"));
    await waitFor(() => expect(row(dialog, AUTHOR).dataset["state"]).toBe("nothing"));
    expect((await box(dialog, "Planning a spring garden")).checked).toBe(false);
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
    const here = await box(dialog, "Planning a spring garden");
    expect([here.checked, here.disabled]).toEqual([true, false]);
    fireEvent.click(within(failed).getByRole("button", { name: "Try again" }));
    await press(dialog, "Publish this page");
    await screen.findByTestId("toast");
  });

  it("reads the changeset when the answer to its publish is lost, and says it is published", async () => {
    const fake = host({
      first: (call) => {
        if (pathOf(call) !== `/changesets/${CS}/publish` || isDry(call)) return undefined;
        fake.changeset.state = "published";
        return problem(502, "unavailable", "badGateway", "No answer.", "Try again.");
      },
    });
    const dialog = await open(fake);
    await tickTwo(dialog);
    await press(dialog, "Publish 2 pages");
    expect((await screen.findByTestId("toast")).textContent).toContain("2 pages are published.");
  });

  it("doesn't say it isn't published while the changeset can't be read, and reads it again on closing", async () => {
    let down = false;
    const fake = host({
      first: (call) => {
        const lost = problem(502, "unavailable", "badGateway", "No answer.", "Try again.");
        if (pathOf(call) === `/changesets/${CS}/publish` && !isDry(call)) {
          fake.changeset.state = "published";
          down = true;
          return lost;
        }
        return down && pathOf(call) === `/changesets/${CS}` ? lost : undefined;
      },
    });
    const dialog = await open(fake);
    await tickTwo(dialog);
    await press(dialog, "Publish 2 pages");
    expect((await within(dialog).findByTestId("publish-request-made")).textContent).toContain("so it may have gone through");
    down = false;
    fireEvent.click(await button(dialog, "Cancel"));
    expect((await screen.findByTestId("toast")).textContent).toContain("2 pages are published.");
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
