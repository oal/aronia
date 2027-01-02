// Scheduling a page that was never on the site leaves the editor for the scheduled changeset (docs/spec/13-admin.md#publishing):
// the editor stays drawn while the review page's script loads, and must not carry the form into the changeset and take the
// address back to the entry when it hears of the move first.
import { act, cleanup, fireEvent, screen, waitFor, within } from "@testing-library/react";
import { afterEach, describe, expect, it, vi } from "vitest";
import { ADMIN_CLIENT, accessOf, fakeHost, renderAt, sizeWindow, type Answer, type Call, type Json } from "./harness.js";

const review = vi.hoisted(() => {
  let release!: () => void;
  const gate = new Promise<void>((resolve) => {
    release = resolve;
  });
  return { gate, release: () => release(), imports: 0 };
});

vi.mock("../src/pages/ChangesetReview.js", async () => {
  review.imports++;
  await review.gate;
  const { createElement } = await import("react");
  return { ChangesetReview: () => createElement("h1", null, "Scheduled changeset review") };
});

// The old page stays up while the next page loads, however long that takes here.
vi.mock("../src/lazyPage.js", async (importOriginal) => {
  const actual = await importOriginal<typeof import("../src/lazyPage.js")>();
  return { ...actual, PAGE_PENDING_MS: 60_000 };
});

const BASE = "/api/authoring/v1";
const CS = "0195f3b0-1a2b-7c3d-8e4f-5a6b7c8d9e51";
const HERE = "0195f3b0-1a2b-7c3d-8e4f-5a6b7c8d9e01";
const urlOf = (call: Call) => new URL(call.path, "https://cms.example.com");
const pathOf = (call: Call) => urlOf(call).pathname.slice(BASE.length);
const isDry = (call: Call) => urlOf(call).searchParams.get("dryRun") === "true";

const ola = { kind: "user", id: "ola@example.com", client: ADMIN_CLIENT, name: "Ola Nordmann" };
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
        { key: "heading", kind: "text", label: "Heading", localized: true, nullable: true },
        { key: "summary", kind: "text", label: "Summary", localized: true, nullable: true },
      ],
    },
  ],
};
const operations = [
  "access.mine",
  "entries.find",
  "entries.get",
  "entries.events",
  "entries.update",
  "entries.publish",
  "drafts.list",
  "drafts.lease",
  "schema.get",
  "sites.list",
  "changesets.get",
  "changesets.list",
  "changesets.create",
  "changesets.addEntry",
  "changesets.requestReview",
  "entries.approvers",
  "changesets.schedule",
  "changesets.abandon",
  "live.stream",
  "presence.list",
  "presence.report",
  "presence.leave",
];

function host() {
  const changeset = { title: "", state: "open", entries: [] as string[], publishAt: null as string | null };
  const view = (): Json => ({
    id: CS,
    title: changeset.title,
    description: null,
    kind: "named",
    state: changeset.state,
    owner: ola,
    publishAt: changeset.publishAt,
    version: 1 + changeset.entries.length,
    contentHash: `sha256:${changeset.entries.length}`,
    createdAt: "2026-11-29T09:00:00Z",
    updatedAt: "2026-11-29T09:00:00Z",
    publishedAt: null,
    reviewRequestedAt: null,
    failure: null,
    conflicts: 0,
    authors: [],
    warnings: [],
    entries: changeset.entries.map((e) => ({ id: e, type: "article", title: "Planning a spring garden", created: false, parts: [{ locale: "en", revision: 3, changedFields: ["summary"], conflicts: [] }], changes: [] })),
    review: { requested: null, approvals: [], rejected: null, approved: false, approvalStale: false, approvalPath: "", history: [], authors: [] },
  });
  const summary = (): Json => ({
    id: HERE,
    type: "article",
    locale: "en",
    title: "Planning a spring garden",
    status: "unpublished",
    site: "main",
    hasDraftChanges: changeset.entries.length === 0,
    url: null,
    locales: ["en"],
    parent: null,
    updatedAt: "2026-11-29T10:00:00Z",
    lastEdit: { at: "2026-11-29T10:00:00Z", by: ola },
    leases: [],
  });
  const liveEntry = (): Json => ({
    id: HERE,
    type: "article",
    locale: "en",
    sys: { site: "main", version: null, revision: 3, status: "changed", title: "Planning a spring garden", url: null, locales: ["en"], createdAt: "2026-11-01T08:00:00Z", updatedAt: "2026-11-29T09:00:00Z", publishedAt: null, firstPublishedAt: null, parent: null, leases: [] },
    fields: { slug: "a", heading: "Planning a spring garden", summary: "New" },
  });
  // What the shared draft answers once the page was moved into the changeset and scheduled: the empty stand-in.
  const emptyShared = (): Json => ({
    id: HERE,
    type: "article",
    locale: "en",
    sys: { site: "main", version: null, revision: 4, status: "unpublished", title: null, url: null, locales: ["en"], createdAt: "2026-11-01T08:00:00Z", updatedAt: "2026-11-29T10:00:00Z", publishedAt: null, firstPublishedAt: null, parent: null, leases: [] },
    fields: { slug: null, heading: null, summary: null },
  });
  const token = (call: Call, value: string) => (isDry(call) ? { headers: { "aronia-confirm-token": value } } : {});
  let releaseHint!: () => void;
  const hint = new Promise<void>((resolve) => {
    releaseHint = resolve;
  });
  const fake = fakeHost((call: Call): Answer | Promise<Answer> => {
    const path = pathOf(call);
    if (path === "/live") {
      return {
        status: 200,
        events: [
          { event: "ready", id: "1", data: { changed: false } },
          { wait: hint },
          { event: "change", id: "2", data: { type: "entry.draftSaved", entry: HERE, locale: "en", changeset: null, fields: [] } },
          { wait: new Promise<void>(() => {}) },
        ],
      };
    }
    if (path === "/access") return { status: 200, body: accessOf({ operations }) };
    if (path === "/schema") return { status: 200, body: { hash: "h", applied: true, appliedHash: "h", manifest } };
    if (path === "/entries/approvers") return { status: 200, body: { approvers: { names: [], count: 0, you: false } } };
    if (path === "/entries" && call.method === "GET") return { status: 200, body: { items: changeset.entries.length === 0 ? [summary()] : [], next: null } };
    if (path === "/changesets" && call.method === "POST") {
      changeset.title = String((call.body as { title: string }).title);
      return { status: 201, body: view() };
    }
    if (path === `/changesets/${CS}/entries`) {
      const { entry } = call.body as { entry: string };
      if (!isDry(call) && !changeset.entries.includes(entry)) changeset.entries.push(entry);
      return { status: 200, body: view(), ...token(call, `move-${entry}`) };
    }
    if (path === `/changesets/${CS}/schedule`) {
      if (!isDry(call)) Object.assign(changeset, { state: "scheduled", publishAt: (call.body as { publishAt: string }).publishAt });
      return { status: 200, body: view(), ...token(call, "schedule") };
    }
    if (path === `/changesets/${CS}/abandon`) return { status: 200, body: { ...(view() as object), state: "abandoned" } as Json, ...token(call, "abandon") };
    if (path === `/changesets/${CS}`) return { status: 200, body: view() };
    if (path === "/changesets") return { status: 200, body: { items: [], next: null } };
    if (path === `/entries/${HERE}`) {
      const layer = urlOf(call).searchParams.get("changeset");
      if (layer === CS) return { status: 200, body: liveEntry() };
      return { status: 200, body: changeset.entries.includes(HERE) ? emptyShared() : liveEntry() };
    }
    if (path === `/entries/${HERE}/publish`) {
      return {
        status: 200,
        body: {
          entry: changeset.entries.includes(HERE) ? emptyShared() : liveEntry(),
          draft: null,
          unchanged: false,
          dryRun: isDry(call),
          undo: null,
          links: { preview: null, admin: null, live: null },
          changes: [{ path: "summary", before: "Old", after: "New" }],
          warnings: [],
          published: { version: "v2", number: 2, routes: [], parts: [{ locale: "en", version: "v2", number: 2 }], locales: ["en"] },
        },
        ...token(call, "publish"),
      };
    }
    if (path === `/entries/${HERE}/drafts`) {
      if (changeset.entries.includes(HERE)) return { status: 200, body: { entry: HERE, items: [{ changeset: { id: CS, title: changeset.title, kind: "named", state: changeset.state, owner: ola }, locale: "en", revision: 4, changedFields: ["summary"], conflicts: 0, updatedBy: ola, updatedAt: "2026-11-29T10:00:00Z" }], changes: [] } };
      return { status: 200, body: { entry: HERE, items: [{ changeset: null, locale: "en", revision: 3, changedFields: ["summary"], conflicts: 0, updatedBy: ola, updatedAt: "2026-11-29T10:00:00Z" }], changes: [] } };
    }
    if (path === `/entries/${HERE}/events`) return { status: 200, body: { items: [], next: null } };
    if (path === `/entries/${HERE}/leases`) return { status: 200, body: { entry: HERE, locale: "en", changeset: null, held: true, lease: null, takenOver: false, renewAfter: 30 } };
    if (path === `/entries/${HERE}/leases/release`) return { status: 200, body: { entry: HERE, locale: "en", changeset: null, field: null, released: true } };
    if (path === `/entries/${HERE}/presence` || path === `/entries/${HERE}/presence/leave`) return { status: 200, body: { entry: HERE, locale: "en", changeset: null, expiresAt: "2026-11-29T10:01:00Z", reportAfter: 15 } };
    return undefined;
  });
  return { fake, hint: () => releaseHint() };
}

afterEach(() => {
  cleanup();
  localStorage.clear();
  sessionStorage.clear();
});

describe("scheduling a page that was never live", () => {
  it("leaves the editor for the scheduled changeset when the editor hears of the move while the review page loads", async () => {
    sizeWindow(390, 844);
    const { fake, hint } = host();
    const { router, queries } = renderAt(`/admin/entries/${HERE}?locale=en`, fake);
    await screen.findByTestId("editor-publish");
    // Let the live stream's opening hint be answered before anything else.
    await act(async () => {
      await new Promise((resolve) => setTimeout(resolve, 400));
    });
    fireEvent.click(screen.getByTestId("editor-publish"));
    const dialog = await screen.findByTestId("publish-entry");
    const row = within(dialog).getAllByTestId("publish-row").find((r) => r.dataset["entry"] === HERE)!;
    await waitFor(() => expect(row.dataset["state"]).toBe("ready"));
    fireEvent.click(within(dialog).getByTestId("publish-schedule"));
    fireEvent.change(within(dialog).getByTestId("schedule-date"), { target: { value: "2027-03-01" } });
    fireEvent.change(within(dialog).getByTestId("schedule-time"), { target: { value: "09:30" } });
    const confirm = within(dialog).getByTestId<HTMLButtonElement>("publish-schedule-confirm");
    await waitFor(() => expect(confirm.disabled).toBe(false));
    fireEvent.click(confirm);
    // The editor goes to the changeset; its page script is still on its way, so the editor is still drawn.
    await waitFor(() => expect(router.state.location.pathname).toBe(`/changesets/${CS}`));
    expect(review.imports).toBe(1);
    const draftsBefore = fake.calls.filter((call) => pathOf(call) === `/entries/${HERE}/drafts`).length;
    // The live stream tells the editor that its entry changed, as the move into the changeset does. The form finds the
    // entry in the changeset and must leave it there: the address stays on the changeset and the tab doesn't follow the
    // scheduled changeset.
    await act(async () => {
      hint();
      await new Promise((resolve) => setTimeout(resolve, 800));
    });
    expect(router.state.location.pathname).toBe(`/changesets/${CS}`);
    expect(sessionStorage.getItem("aronia:working-in")).toBeNull();
    expect(fake.calls.filter((call) => pathOf(call) === `/entries/${HERE}/drafts`).length).toBeGreaterThan(draftsBefore);
    // The editor reading its entry again also finds it gone from the shared draft.
    await act(async () => {
      await queries.invalidateQueries({ queryKey: ["editor", HERE] });
      await new Promise((resolve) => setTimeout(resolve, 200));
    });
    expect(router.state.location.pathname).toBe(`/changesets/${CS}`);
    expect(sessionStorage.getItem("aronia:working-in")).toBeNull();
    // When the page arrives, the review is what is shown.
    review.release();
    expect(await screen.findByRole("heading", { level: 1, name: "Scheduled changeset review" })).toBeTruthy();
    expect(router.state.location.pathname).toBe(`/changesets/${CS}`);
  });
});
