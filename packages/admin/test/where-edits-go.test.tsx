// Where edits go once approval is asked for (docs/spec/13-admin.md#where-edits-go): the person is back in the shared draft, a
// page that wasn't sent never joins what was by being opened and typed in, and a page whose changes wait or are scheduled says so.
import { cleanup, fireEvent, render, screen, waitFor, within } from "@testing-library/react";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { WorkingInSwitch } from "../src/components/WorkingIn.js";
import { REFRESH_MS } from "../src/editor/session.js";
import { readForm } from "../src/model/form.js";
import { readText } from "../src/model/keptText.js";
import { layerWith } from "../src/model/onlyIn.js";
import { readRecent, rememberRecent } from "../src/model/recent.js";
import { NewEntryDialog } from "../src/pages/content/NewEntry.js";
import { StoryRouter } from "../testing/StoryRouter.js";
import { FakeAdmin, servicesFor, testQueryClient } from "../testing/fakeHost.js";
import { ADMIN_CLIENT, accessOf, axeViolations, fakeHost, openDrawer, renderAt, type Call, type Json } from "./harness.js";

const BASE = "/api/authoring/v1";
const SENT = "0195f3b0-1a2b-7c3d-8e4f-5a6b7c8d9e10";
const OTHER = "0195f3b0-1a2b-7c3d-8e4f-5a6b7c8d9e11";
const INSIDE = "0195f3b0-1a2b-7c3d-8e4f-5a6b7c8d9e01";
const OUTSIDE = "0195f3b0-1a2b-7c3d-8e4f-5a6b7c8d9e02";
const COPY = "0195f3b0-1a2b-7c3d-8e4f-5a6b7c8d9e03";
/** A changeset this person can't read. */
const GONE = "0195f3b0-1a2b-7c3d-8e4f-5a6b7c8d9e12";
const NAMES: { [id: string]: string } = { [INSIDE]: "Opening hours", [OUTSIDE]: "Careers", [COPY]: "A copy" };
const KEY = "aronia:working-in";
const operations = ["access.mine", "entries.find", "entries.get", "entries.update", "entries.create", "entries.duplicate", "drafts.lease", "drafts.list", "schema.get", "sites.list", "changesets.get", "changesets.list", "changesets.create", "changesets.addEntry", "changesets.requestReview"];
const manifest: Json = { types: [{ key: "note", name: "Note", label: "Note", kind: "entry", titleField: "heading", fields: [{ key: "heading", kind: "text", label: "Heading" }] }], objects: [], enums: [], labels: {} };

type State = "open" | "in_review" | "approved" | "scheduled" | "published";
interface Options {
  state?: State;
  returned?: boolean;
  live?: boolean;
  may?: string[];
  /** The page in the request was made there: the shared draft has nothing of it. */
  created?: boolean;
  /** It was moved there as approval was asked for: not marked as made there, with an empty shared draft left behind. */
  moved?: boolean;
  /** Only the shared draft has it, never published. */
  onlyShared?: boolean;
  /** The person may not read the request. */
  closed?: boolean;
  /** What the request records about the page without a draft of it. */
  change?: string;
  /** The language that change is in; null for the whole entry. */
  changeLocale?: string | null;
  /** Somebody else asked for it. */
  someoneElse?: boolean;
  /** Something in it stops the request. */
  problems?: boolean;
  /** The entry shows a picture that has no description. */
  bare?: boolean;
  /** The languages the page has drafts in there. */
  drafts?: (string | null)[];
  /** Who can approve the request, where the core says. */
  approvers?: { names: string[]; count: number; you: boolean };
  /** The person may approve, somewhere. */
  reviews?: boolean;
}

function host({ state = "in_review", returned = false, live = true, may = operations, created = false, moved = false, onlyShared = false, closed = false, problems = false, bare = false, change, changeLocale = null, someoneElse = false, drafts = change ? [] : [null], approvers, reviews = false }: Options = {}) {
  const now = { fails: false, hangs: false, state, returned, entries: onlyShared ? [] : [INSIDE], asked: state !== "open" || returned, moved, onlyShared, live };
  const me: Json = { kind: "user", id: "ola@example.com", client: ADMIN_CLIENT, name: "Ola Nordmann" };
  const kari: Json = { kind: "user", id: "kari@example.com", client: ADMIN_CLIENT, name: "Kari Nordmann" };
  const requester = someoneElse ? kari : me;
  const layer = (): Json => ({ id: SENT, title: "Summer news", kind: "standard", state: now.state, owner: requester });
  const view = (): Json => ({
    id: SENT, title: "Summer news", description: null, kind: "standard", state: now.state, owner: requester, publishAt: now.state === "scheduled" ? "2030-12-02T08:00:00Z" : null, version: 1, contentHash: "h",
    createdAt: "2026-11-01T08:00:00Z", updatedAt: "2026-12-01T09:00:00Z", publishedAt: null, reviewRequestedAt: now.asked ? "2026-12-01T09:00:00Z" : null, failure: null, conflicts: 0,
    entries: now.entries.map((id) => ({ id, type: "note", title: NAMES[id]!, created, parts: drafts.map((locale) => ({ locale, revision: 2, changedFields: ["heading"], conflicts: [] })), changes: change ? [{ kind: change, locale: changeLocale }] : [] })),
    review: { requested: now.asked ? { by: requester, at: "2026-12-01T09:00:00Z", contentHash: "h", comment: null } : null, approvals: [], rejected: now.returned ? { by: kari, at: "2026-12-02T09:00:00Z", contentHash: "h", comment: "Shorter." } : null, approved: false, approvalStale: false, approvalPath: "", history: [], authors: [], ...(approvers ? { approvers } : {}) },
  });
  const saved: { entry: string; layer: string | null }[] = [];
  const texts = new Map<string, string>();
  /** Whether only another layer has the entry: this one answers with an empty stand-in, or not at all. */
  const nothingIn = (id: string, layer: string | null) => id === INSIDE && (created || now.moved ? layer !== SENT : now.onlyShared && layer !== null);
  /** Somebody asks for approval of a page that was never on the site, which moves its text into the request. */
  const moveIn = () => {
    texts.set(`${INSIDE}|${SENT}`, texts.get(`${INSIDE}|null`) ?? NAMES[INSIDE]!);
    texts.delete(`${INSIDE}|null`);
    Object.assign(now, { moved: true, onlyShared: false, entries: [INSIDE], state: "in_review", asked: true });
  };
  const other = (): Json => ({ ...(view() as { [key: string]: Json }), id: OTHER, title: "Winter news", state: "open", publishAt: null, reviewRequestedAt: null, entries: [], review: null });
  const missing = (reason: string) => ({ status: 404, body: { status: 404, code: "not_found", reason, title: "Not found.", detail: "There is nothing there." } });
  const entry = (id: string, layer: string | null): Json => {
    const nothing = nothingIn(id, layer);
    return {
    id, type: "note", locale: null,
    sys: { site: "main", version: null, revision: now.moved && layer === null ? 3 : 2, status: layer === null && live ? "published" : "changed", title: nothing ? null : (NAMES[id] ?? "New"), url: null, locales: [], createdAt: "2026-11-01T08:00:00Z", updatedAt: "2026-11-29T09:00:00Z", publishedAt: live ? "2026-11-01T08:00:00Z" : null, firstPublishedAt: null, parent: null, leases: [] },
    fields: nothing ? { heading: null } : { heading: texts.get(`${id}|${layer}`) ?? NAMES[id] ?? "New" },
    };
  };
  const made: { path: string; changeset: string | null; parent: string | null }[] = [];
  const fake = fakeHost((call: Call) => {
    const url = new URL(call.path, "https://cms.example.com");
    const path = url.pathname.slice(BASE.length);
    // Nothing that is only asked comes back any more: the tab is closing.
    if (now.hangs && call.method === "GET") return new Promise<never>(() => {});
    if (path === "/access") return { status: 200, body: accessOf({ operations: may, approve: reviews, publishDirectly: false }) };
    if (path === "/schema") return { status: 200, body: { hash: "h", applied: true, appliedHash: "h", manifest } };
    if (path === `/changesets/${OTHER}`) return { status: 200, body: other() };
    if (path === `/changesets/${GONE}`) return missing("changeset");
    if (path.startsWith(`/changesets/${SENT}`) && closed) return missing("changeset");
    if (path === `/changesets/${SENT}/request-review`) {
      Object.assign(now, { state: "in_review", returned: false, asked: true });
      return { status: 200, body: view() };
    }
    if (path === `/changesets/${SENT}/validate`) return { status: 200, body: { valid: !problems, conflicts: 0, problem: null, entries: [], problems: problems ? [{ entry: INSIDE, title: "Opening hours", locale: null, problem: { status: 422, code: "validation", reason: "validationFailed", title: "It has problems.", detail: "Fix them.", errors: [{ pointer: "/fields/heading", code: "required", message: "The heading is required.", entry: INSIDE, locale: null }] } }] : [], warnings: bare ? [{ code: "pictureWithoutText", path: "/fields/hero", message: "It has no alt.", entry: INSIDE, target: OUTSIDE, locales: ["en"], count: null, entries: null }] : [] } };
    const removed = new RegExp(`^/changesets/${SENT}/entries/([^/]+)/remove$`).exec(path)?.[1];
    if (removed !== undefined) {
      if (call.path.includes("dryRun=true")) return { status: 200, body: view(), headers: { "aronia-confirm-token": "remove" } };
      now.entries = now.entries.filter((e) => e !== removed);
      texts.set(`${removed}|null`, texts.get(`${removed}|${SENT}`) ?? NAMES[removed]!);
      Object.assign(now, { moved: false, onlyShared: true });
      return { status: 200, body: view() };
    }
    if (path === `/changesets/${SENT}/abandon`) return { status: 200, body: view(), headers: { "aronia-confirm-token": "abandon" } };
    if (path === `/changesets/${SENT}` && now.fails) return { status: 503, body: { status: 503, code: "unavailable", title: "The host is busy.", detail: "Try again." } };
    if (path === "/changesets") {
      const asked = url.searchParams.get("state");
      return { status: 200, body: { items: asked === null || asked === now.state ? [view()] : [], next: null } };
    }
    if (path === `/changesets/${SENT}`) return { status: 200, body: view() };
    if ((path === "/entries" && call.method === "POST") || path.endsWith("/duplicate")) {
      const { changeset = null, parent = null } = call.body as { changeset?: string | null; parent?: string | null };
      const real = !call.path.includes("dryRun");
      if (real) made.push({ path, changeset, parent });
      return { status: 200, body: { entry: entry(COPY, changeset), changes: [], sideEffects: [], warnings: [] } };
    }
    const [, id = "", rest = ""] = /^\/entries\/([^/]+)(?:\/(.*))?$/.exec(path) ?? [];
    if (id === "" || NAMES[id] === undefined) return undefined;
    if (rest === "events") return { status: 200, body: { items: created && id === INSIDE && !closed ? [{ id: "e1", type: "entry.created", changeset: SENT, actor: me, at: "2026-11-01T08:00:00Z", payload: {} }] : [], next: null } };
    if (created && id === INSIDE && (rest === "drafts" || (rest === "" && call.method === "GET" && nothingIn(id, url.searchParams.get("changeset"))))) return missing("entry");
    if (rest === "drafts") {
      const open = now.entries.includes(id) && now.state !== "published";
      return { status: 200, body: { entry: id, items: [...(id === INSIDE && (now.moved || now.onlyShared) ? [{ changeset: null, locale: null, revision: 3, changedFields: now.moved ? [] : ["heading"], conflicts: 0, updatedBy: me, updatedAt: "2026-12-01T09:00:00Z" }] : []), ...(open ? drafts.map((locale) => ({ changeset: layer(), locale, revision: 2, changedFields: ["heading"], conflicts: 0, updatedBy: me, updatedAt: "2026-12-01T09:00:00Z" })) : [])], changes: open && change ? [{ changeset: layer(), locale: changeLocale, kind: change }] : [] } };
    }
    if (rest === "versions") {
      const version = (n: number, note: string | null, changeset: string | null): Json => ({ id: `v${n}`, number: null, kind: "checkpoint", reason: "discard", locale: null, createdAt: "2026-12-01T09:00:00Z", actor: me, note, changeset, changedFields: ["heading"], parent: null, schemaHash: "h", status: null, live: false });
      return { status: 200, body: { items: [version(1, `Moved into the changeset ${SENT}`, null), version(2, `Moved out of the changeset ${GONE}`, null), version(3, "Before the summer", SENT)], next: null } };
    }
    if (rest === "references") return { status: 200, body: { items: [], next: null } };
    if (rest === "leases") return { status: 200, body: { entry: id, locale: null, changeset: null, held: true, lease: null, takenOver: false, renewAfter: 30 } };
    if (rest !== "") return undefined;
    if (call.method === "PATCH") {
      const layer = (call.body as { changeset?: string }).changeset ?? null;
      if (nothingIn(id, layer) && (call.body as { baseRevision: number }).baseRevision < 3) return { status: 409, body: { status: 409, code: "conflict", reason: "fieldConflict", title: "Changed since.", detail: "Someone changed it.", errors: [] } };
      saved.push({ entry: id, layer });
      texts.set(`${id}|${layer}`, (call.body as { set: { heading: string } }).set.heading);
      if (layer !== null && !now.entries.includes(id)) now.entries.push(id);
      return { status: 200, body: { entry: entry(id, layer), warnings: [] } };
    }
    return { status: 200, body: entry(id, url.searchParams.get("changeset")) };
  });
  return { fake, now, saved, made, moveIn };
}

const heading = () => screen.findByRole<HTMLInputElement>("textbox", { name: /Heading/ });
const layerOf = (router: ReturnType<typeof renderAt>["router"]) => (router.state.location.search as { changeset?: string }).changeset;

beforeEach(() => {
  sessionStorage.clear();
  localStorage.clear();
});
afterEach(cleanup);

describe("a request that was sent for approval", () => {
  for (const [name, options] of [["waits", { state: "in_review" }], ["is approved", { state: "approved" }], ["is scheduled", { state: "scheduled" }], ["was sent back", { state: "open", returned: true }]] as const) {
    it(`never gets a page the person opens and types in while it ${name}`, async () => {
      sessionStorage.setItem(KEY, SENT);
      const { fake, saved, now } = host(options);
      const { router } = renderAt(`/admin/entries/${OUTSIDE}?mode=edit`, fake);
      const left = await screen.findByTestId("working-left");
      expect(within(left).getByRole("link").getAttribute("href")).toContain(`/changesets/${SENT}`);
      expect(left.textContent).toContain("What you write next goes to the draft");
      await waitFor(() => expect(layerOf(router)).toBeUndefined());
      expect((router.state.location.search as { mode?: string }).mode).toBe("edit");
      expect(sessionStorage.getItem(KEY)).toBeNull();
      fireEvent.change(await heading(), { target: { value: "Careers with us" } });
      await waitFor(() => expect(saved).toEqual([{ entry: OUTSIDE, layer: null }]), { timeout: 5000 });
      expect(now.entries).toEqual([INSIDE]);
      expect(await axeViolations()).toEqual([]);
    });
  }

  it("isn't joined by a page whose address names it either", async () => {
    const { fake } = host();
    const { router } = renderAt(`/admin/entries/${OUTSIDE}?changeset=${SENT}&mode=edit`, fake);
    await screen.findByTestId("working-left");
    await waitFor(() => expect(layerOf(router)).toBeUndefined());
  });

  it("takes corrections of a page that is in it", async () => {
    const { fake, saved } = host();
    const { router } = renderAt(`/admin/entries/${INSIDE}?changeset=${SENT}&mode=edit`, fake);
    fireEvent.change(await heading(), { target: { value: "Opening hours in May" } });
    await waitFor(() => expect(saved).toEqual([{ entry: INSIDE, layer: SENT }]), { timeout: 5000 });
    expect(layerOf(router)).toBe(SENT);
    expect(screen.queryByTestId("working-left")).toBeNull();
  });

  it("gets another page as before while nobody was asked", async () => {
    sessionStorage.setItem(KEY, SENT);
    const { fake, saved } = host({ state: "open" });
    renderAt(`/admin/entries/${OUTSIDE}?mode=edit`, fake);
    fireEvent.change(await heading(), { target: { value: "Careers with us" } });
    await waitFor(() => expect(saved).toEqual([{ entry: OUTSIDE, layer: SENT }]), { timeout: 5000 });
  });
});

describe("asking for approval of the changeset one works in", () => {
  const ask = async () => {
    fireEvent.click(await screen.findByRole("button", { name: /^Ask for approval/ }));
    fireEvent.click(await screen.findByTestId("request-review-confirm"));
  };

  it.each([true, false])("stays on the page, which says that it waits (on the site: %s)", async (live) => {
    const { fake } = host({ state: "open", live });
    const { router } = renderAt(`/admin/entries/${INSIDE}?changeset=${SENT}&mode=edit`, fake);
    await heading();
    await ask();
    const note = await screen.findByTestId("approval-note");
    expect(note.textContent).toContain("An editor decides whether it goes on the site.");
    expect(within(note).getByRole("link", { name: "See what was sent" }).getAttribute("href")).toContain(`/changesets/${SENT}`);
    expect(router.state.location.pathname).toContain(INSIDE);
    expect(layerOf(router)).toBe(SENT);
    expect(await axeViolations()).toEqual([]);
  });

  it("names who can approve it, in the dialog and in the note, each time it is read", async () => {
    const { fake } = host({ state: "open", approvers: { names: ["Kari Nord", "Ola Berg"], count: 3, you: false } });
    renderAt(`/admin/entries/${INSIDE}?changeset=${SENT}&mode=edit`, fake);
    await heading();
    fireEvent.click(await screen.findByRole("button", { name: /^Ask for approval/ }));
    expect((await screen.findByTestId("approvers")).textContent).toBe("Kari Nord, Ola Berg, or 1 other can approve this.");
    expect(await axeViolations()).toEqual([]);
    fireEvent.click(await screen.findByTestId("request-review-confirm"));
    const note = await screen.findByTestId("approval-note");
    expect(note.textContent).toContain("Kari Nord, Ola Berg, or 1 other can approve this. You can go on editing meanwhile.");
    expect(note.textContent).not.toContain("An editor decides");
  });

  it.each([true, false])("asks for a review only of who can approve this one (%s)", async (you) => {
    const { fake } = host({ someoneElse: true, reviews: true, approvers: { names: ["Kari Nord"], count: 1, you } });
    renderAt(`/admin/entries/${INSIDE}?changeset=${SENT}&mode=browse`, fake);
    await waitFor(() => expect(screen.getByTestId("approval-review").textContent).toBe(you ? "Review it" : "See the review"));
    cleanup();
    sessionStorage.clear();
    renderAt(`/admin/entries/${INSIDE}?mode=browse`, fake);
    const sent = await screen.findByTestId("sent-note");
    await waitFor(() => expect(within(sent).queryByRole("link", { name: "Review it" }) !== null).toBe(you));
  });

  it("says in the shared draft too who can approve what was sent", async () => {
    const { fake } = host({ approvers: { names: ["Kari Nord"], count: 1, you: false } });
    renderAt(`/admin/entries/${INSIDE}?mode=edit`, fake);
    await waitFor(() => expect(screen.getByTestId("sent-note").textContent).toContain("Kari Nord can approve this."));
  });

  it("names nobody to someone who can approve it themselves", async () => {
    const { fake } = host({ approvers: { names: ["Kari Nord"], count: 1, you: true } });
    renderAt(`/admin/entries/${INSIDE}?changeset=${SENT}&mode=edit`, fake);
    expect((await screen.findByTestId("approval-note")).textContent).not.toContain("Kari Nord");
  });

  it("reminds of a picture without a description, and asks all the same", async () => {
    const { fake } = host({ state: "open", may: [...operations, "changesets.validate"], bare: true });
    renderAt(`/admin/entries/${INSIDE}?changeset=${SENT}&mode=edit`, fake);
    await heading();
    fireEvent.click(await screen.findByRole("button", { name: /^Ask for approval/ }));
    expect((await screen.findByTestId("without-text")).textContent).toContain("Pictures without a description");
    expect(await axeViolations()).toEqual([]);
    await waitFor(() => expect((screen.getByTestId("request-review-confirm") as HTMLButtonElement).disabled).toBe(false));
    fireEvent.click(screen.getByTestId("request-review-confirm"));
    expect(await screen.findByTestId("approval-note")).toBeTruthy();
  });

  it("says why nobody is named where no name is known", async () => {
    const { fake } = host({ state: "open", approvers: { names: [], count: 1, you: false } });
    renderAt(`/admin/entries/${INSIDE}?changeset=${SENT}&mode=edit`, fake);
    await heading();
    fireEvent.click(await screen.findByRole("button", { name: /^Ask for approval/ }));
    expect((await screen.findByTestId("approvers")).textContent).toBe("1 person can approve this.No name is known yet. It shows here once they have signed in and given one.");
  });

  it("shows what stops it before anybody is asked, with a link to the field", async () => {
    const { fake } = host({ state: "open", may: [...operations, "changesets.validate"], problems: true });
    renderAt(`/admin/entries/${INSIDE}?changeset=${SENT}&mode=edit`, fake);
    await heading();
    fireEvent.click(await screen.findByRole("button", { name: /^Ask for approval/ }));
    const stopped = await screen.findByTestId("request-review-stopped");
    expect((screen.getByTestId("request-review-confirm") as HTMLButtonElement).disabled).toBe(true);
    fireEvent.click(within(stopped).getAllByRole("link")[0]!);
    await waitFor(() => expect(screen.queryByTestId("request-review-stopped")).toBeNull());
    expect(fake.calls.some((c) => c.path.endsWith("/request-review"))).toBe(false);
  });
});

describe("taking back what was asked", () => {
  const may = [...operations, "entries.whereUsed", "changesets.removeEntry", "changesets.abandon"];

  it("puts the page back in the draft and abandons the empty request", async () => {
    const { fake, now } = host({ may, moved: true, live: false });
    const { router } = renderAt(`/admin/entries/${INSIDE}?changeset=${SENT}&mode=browse`, fake);
    fireEvent.click(await screen.findByTestId("approval-take-back"));
    const dialog = await screen.findByTestId("take-back");
    const confirm = within(dialog).getByTestId<HTMLButtonElement>("take-back-confirm");
    await waitFor(() => expect(confirm.disabled).toBe(false));
    expect(await axeViolations()).toEqual([]);
    fireEvent.click(confirm);
    await waitFor(() => expect(layerOf(router)).toBeUndefined());
    expect((await screen.findByTestId("toast")).textContent).toContain("Opening hours is back in the draft.");
    expect((await heading()).value).toBe("Opening hours");
    const done = fake.calls.filter((c) => c.method === "POST" && !c.path.includes("dryRun") && c.path.includes(SENT));
    expect(done.map((c) => [c.path.split(SENT)[1], c.confirmToken])).toEqual([[`/entries/${INSIDE}/remove`, "remove"], ["/abandon", "abandon"]]);
    expect(done[0]!.body).toEqual({ move: true, baseRevision: 2 });
    expect(now.entries).toEqual([]);
    await waitFor(() => expect(screen.queryByTestId("approval-note")).toBeNull());
    expect(readRecent("ola@example.com").map((r) => r.changeset)).toEqual([null]);
  });

  it("leaves the others in the request unless they are ticked", async () => {
    const { fake, now } = host({ may, moved: true, live: false });
    now.entries.push(OUTSIDE);
    renderAt(`/admin/entries/${INSIDE}?changeset=${SENT}&mode=browse`, fake);
    fireEvent.click(await screen.findByTestId("approval-take-back"));
    const dialog = await screen.findByTestId("take-back");
    expect((await within(dialog).findByRole<HTMLInputElement>("checkbox", { name: "Careers" })).checked).toBe(false);
    const confirm = within(dialog).getByTestId<HTMLButtonElement>("take-back-confirm");
    await waitFor(() => expect(confirm.disabled).toBe(false));
    fireEvent.click(confirm);
    await waitFor(() => expect(now.entries).toEqual([OUTSIDE]));
    expect(fake.calls.some((c) => c.path.endsWith("/abandon"))).toBe(false);
  });

  it("isn't offered to who may not, or once it is approved", async () => {
    renderAt(`/admin/entries/${INSIDE}?changeset=${SENT}&mode=browse`, host().fake);
    await screen.findByTestId("approval-note");
    expect(screen.queryByTestId("approval-take-back")).toBeNull();
  });
});

describe("the history of a page that was in a request", () => {
  it("names the changesets by their titles, linked where the person may read them", async () => {
    renderAt(`/admin/entries/${OUTSIDE}?mode=edit`, host({ may: [...operations, "entries.versions", "entries.events"] }).fake);
    await heading();
    await openDrawer("history");
    const list = await screen.findByTestId("history-versions");
    await waitFor(() => expect(within(list).getAllByRole("link", { name: "Summer news" })).toHaveLength(2));
    const rows = within(list).getAllByRole("listitem").map((li) => li.textContent);
    expect(rows[0]).toContain("Moved into Summer news");
    expect(rows[1]).toContain("Moved out of a request");
    expect(rows[2]).toContain("in Summer news");
    expect(rows[2]).toContain("Before the summer");
    expect(list.textContent).not.toMatch(/[0-9a-f]{8}-/);
  });
});

describe("a page whose changes are in a request", () => {
  it("says when they go live, with the way to see them, and not that there is nothing", async () => {
    const { fake } = host({ state: "scheduled" });
    renderAt(`/admin/entries/${INSIDE}?mode=edit`, fake);
    const note = await screen.findByTestId("sent-note");
    await waitFor(() => expect(note.textContent).toMatch(/Changes to Opening hours go live .*2030/));
    expect(within(note).getByTestId("sent-see").getAttribute("href")).toContain(`/changesets/${SENT}`);
    expect(within(note).queryByTestId("sent-go-on")).toBeNull();
    expect(await axeViolations()).toEqual([]);
  });

  it("says nothing on a page that isn't in one", async () => {
    const { fake } = host();
    renderAt(`/admin/entries/${OUTSIDE}?mode=edit`, fake);
    await heading();
    await waitFor(() => expect(fake.calls.some((c) => c.path.includes(`/entries/${OUTSIDE}/drafts`))).toBe(true));
    expect(screen.queryByTestId("sent-note")).toBeNull();
  });
});

/** The tab comes back into view, which reads the changeset again. */
const lookAgain = () => window.dispatchEvent(new Event("visibilitychange"));

describe("a request sent while a page that isn't in it is open there", () => {
  const openOutside = async (options: Options = { state: "open" }) => {
    sessionStorage.setItem(KEY, SENT);
    const all = host(options);
    const { router } = renderAt(`/admin/entries/${OUTSIDE}?changeset=${SENT}&mode=edit`, all.fake);
    return { ...all, router, field: await heading() };
  };

  it("takes nothing typed there, by the cached answer or not: it goes to the shared draft, in the same field", async () => {
    const { now, saved, router, field } = await openOutside();
    Object.assign(now, { state: "in_review", asked: true });
    field.focus();
    fireEvent.change(field, { target: { value: "Careers with us" } });
    const note = await screen.findByTestId("editor-carried", {}, { timeout: 5000 });
    expect(note.textContent).toContain("“Summer news” was sent for approval before your last words were saved");
    await waitFor(() => expect(saved).toEqual([{ entry: OUTSIDE, layer: null }]), { timeout: 5000 });
    expect(note.textContent).toContain("in a new draft here");
    expect(now.entries).toEqual([INSIDE]);
    expect(field.isConnected).toBe(true);
    expect(document.activeElement).toBe(field);
    expect(field.value).toBe("Careers with us");
    await waitFor(() => expect(layerOf(router)).toBeUndefined());
    expect((router.state.location.search as { mode?: string }).mode).toBe("edit");
    expect(sessionStorage.getItem(KEY)).toBeNull();
    expect(await axeViolations()).toEqual([]);
  });

  it("lets the page go on in the draft once it is read again, with nothing typed", async () => {
    const { now, saved, router, field } = await openOutside();
    Object.assign(now, { state: "in_review", asked: true });
    lookAgain();
    expect((await screen.findByTestId("working-left")).textContent).toContain("Summer news is waiting for approval.");
    await waitFor(() => expect(layerOf(router)).toBeUndefined());
    expect(field.isConnected).toBe(true);
    fireEvent.change(field, { target: { value: "Careers with us" } });
    await waitFor(() => expect(saved).toEqual([{ entry: OUTSIDE, layer: null }]), { timeout: 5000 });
    expect(screen.queryByTestId("leave-dialog")).toBeNull();
  });

  it("asks nothing when the person leaves at once: what they typed is in the draft", async () => {
    const { now, saved, router, field } = await openOutside();
    Object.assign(now, { state: "in_review", asked: true });
    fireEvent.change(field, { target: { value: "Careers with us" } });
    void router.navigate({ to: "/changesets" });
    await waitFor(() => expect(router.state.location.pathname).toContain("/changesets"), { timeout: 5000 });
    expect(saved).toEqual([{ entry: OUTSIDE, layer: null }]);
    expect(screen.queryByTestId("leave-dialog")).toBeNull();
  });

  it("keeps a page that joined it before", async () => {
    const { now, saved, router, field } = await openOutside();
    fireEvent.change(field, { target: { value: "Careers with us" } });
    await waitFor(() => expect(saved).toHaveLength(1), { timeout: 5000 });
    Object.assign(now, { state: "in_review", asked: true });
    lookAgain();
    await screen.findByTestId("approval-note");
    fireEvent.change(field, { target: { value: "Careers with us, too" } });
    await waitFor(() => expect(saved).toEqual([{ entry: OUTSIDE, layer: SENT }, { entry: OUTSIDE, layer: SENT }]), { timeout: 5000 });
    expect(layerOf(router)).toBe(SENT);
  });

  it("gets nothing while it can't be read: the text stays, on the screen and in the browser, and is tried again", async () => {
    const { now, saved, field } = await openOutside();
    now.fails = true;
    Object.assign(now, { state: "in_review", asked: true });
    fireEvent.change(field, { target: { value: "Careers with us" } });
    await waitFor(() => expect(readText("ola@example.com", OUTSIDE, null)?.from.by).toBe("unread"), { timeout: 5000 });
    expect(saved).toEqual([]);
    expect(field.value).toBe("Careers with us");
    now.fails = false;
    window.dispatchEvent(new Event("online"));
    await waitFor(() => expect(saved).toEqual([{ entry: OUTSIDE, layer: null }]), { timeout: 5000 });
    expect(screen.getByTestId("editor-carried").textContent).toContain("was sent for approval");
    await waitFor(() => expect(readText("ola@example.com", OUTSIDE, null)).toBeNull());
  });

  it("brings the text back after a reload in the changeset, once that can be read", async () => {
    const first = await openOutside();
    first.now.fails = true;
    fireEvent.change(first.field, { target: { value: "Careers with us" } });
    await waitFor(() => expect(readText("ola@example.com", OUTSIDE, null)).not.toBeNull(), { timeout: 5000 });
    const kept = { ...localStorage };
    cleanup();
    for (const [key, value] of Object.entries(kept)) localStorage.setItem(key, value as string);
    const { saved, field } = await openOutside();
    expect(field.value).toBe("Careers with us");
    await waitFor(() => expect(saved).toEqual([{ entry: OUTSIDE, layer: SENT }]), { timeout: 5000 });
  });

  it("opens no page to write in while it can't be read", async () => {
    sessionStorage.setItem(KEY, SENT);
    const { fake, now, saved } = host();
    now.fails = true;
    const { router } = renderAt(`/admin/entries/${OUTSIDE}?changeset=${SENT}&mode=edit`, fake);
    const unread = await screen.findByTestId("layer-unread", {}, { timeout: 5000 });
    expect(screen.queryByRole("textbox", { name: /Heading/ })).toBeNull();
    expect(await axeViolations()).toEqual([]);
    now.fails = false;
    fireEvent.click(within(unread).getByRole("button", { name: "Try again" }));
    await heading();
    await waitFor(() => expect(layerOf(router)).toBeUndefined());
    expect(saved).toEqual([]);
  });

  it("takes a page the person chose it for after it was sent back", async () => {
    const { fake, saved } = host({ state: "open", returned: true });
    const { router } = renderAt(`/admin/entries/${OUTSIDE}?mode=edit`, fake);
    await heading();
    fireEvent.click(screen.getByTestId("working-in"));
    fireEvent.click(await screen.findByRole("menuitemradio", { name: /Summer news/ }));
    await waitFor(() => expect(layerOf(router)).toBe(SENT));
    fireEvent.change(await heading(), { target: { value: "Careers with us" } });
    await waitFor(() => expect(saved).toEqual([{ entry: OUTSIDE, layer: SENT }]), { timeout: 5000 });
  });
});

describe("a new page made while the tab works in a request that was sent", () => {
  const model = readForm(manifest as Parameters<typeof readForm>[0], "en");
  const newUnder = async (parent: string, options: Options = {}) => {
    sessionStorage.setItem(KEY, SENT);
    const all = host(options);
    render(
      <FakeAdmin services={servicesFor(all.fake)} queries={testQueryClient()}>
        <StoryRouter>
          <WorkingInSwitch />
          <NewEntryDialog isOpen onClose={() => undefined} types={[...model.types.values()]} scope={{ model, site: "main", changeset: SENT, locale: null }} parent={{ id: parent, label: NAMES[parent]! }} heading="New" />
        </StoryRouter>
      </FakeAdmin>,
    );
    const step = await screen.findByTestId("create-step");
    return { ...all, step, create: () => fireEvent.submit(step) };
  };

  it("goes to the shared draft under a live page of the request", async () => {
    const { made, step, create } = await newUnder(INSIDE);
    await waitFor(() => expect(step.textContent).toContain("It starts as a draft."));
    create();
    await waitFor(() => expect(made.map((m) => m.changeset)).toEqual([null]));
  });

  it.each([{ created: true }, { moved: true, live: false }])("goes into the request under a page that is only there, which the person is told first (%o)", async (options) => {
    const { made, create } = await newUnder(INSIDE, options);
    expect((await screen.findByTestId("joins-sent")).textContent).toContain("“Summer news” has been sent for approval. What you create here will be part of it.");
    expect(await axeViolations()).toEqual([]);
    create();
    await waitFor(() => expect(made.map((m) => m.changeset)).toEqual([SENT]));
  });

  it("isn't made before the person knows, when the request was sent with the dialog open", async () => {
    const { made, now, step, create } = await newUnder(INSIDE, { created: true, state: "open" });
    await waitFor(() => expect(step.textContent).toContain("in the request you work in"));
    Object.assign(now, { state: "in_review", asked: true });
    create();
    await screen.findByTestId("joins-sent");
    expect(made).toEqual([]);
    create();
    await waitFor(() => expect(made.map((m) => m.changeset)).toEqual([SENT]));
  });

  it("isn't made while the request can't be read", async () => {
    const { made, now, step, create } = await newUnder(INSIDE);
    now.fails = true;
    create();
    await waitFor(() => expect(step.querySelector('[role="alert"], .notice')).not.toBeNull(), { timeout: 5000 });
    expect(made).toEqual([]);
  });

  for (const [name, created, layer] of [["a live page goes to the shared draft", {}, null], ["a page made there goes into it, which the dialog says", { created: true }, SENT], ["a page moved there goes into it too", { moved: true, live: false }, SENT]] as const) {
    it(`as a copy of ${name}`, async () => {
      const { fake, made } = host(created);
      const { router } = renderAt(`/admin/entries/${INSIDE}?changeset=${SENT}&mode=edit`, fake);
      await heading();
      fireEvent.click(screen.getByTestId("editor-more"));
      fireEvent.click(await screen.findByTestId("editor-menu-duplicate"));
      const confirm = await screen.findByTestId("entry-action-confirm");
      await waitFor(() => expect(confirm.hasAttribute("disabled")).toBe(false));
      expect(screen.queryByTestId("joins-sent") !== null).toBe(layer !== null);
      fireEvent.click(confirm);
      await waitFor(() => expect(made.map((m) => m.changeset)).toEqual([layer]));
      await waitFor(() => expect(router.state.location.pathname).toContain(COPY));
      expect(layerOf(router) ?? null).toBe(layer);
    });
  }
});

describe("a page that only the request has", () => {
  it.each([{ created: true }, { moved: true }])("opens there from an address without it, never as an empty one (%o)", async (how) => {
    const { fake, saved } = host({ ...how, live: false });
    rememberRecent("ola@example.com", { id: INSIDE, title: "Opening hours", type: "note", locale: null, changeset: null });
    const { router } = renderAt(`/admin/entries/${INSIDE}?mode=edit`, fake);
    await screen.findByTestId("approval-note");
    expect(layerOf(router)).toBe(SENT);
    expect((await heading()).value).toBe("Opening hours");
    expect(readRecent("ola@example.com").map((r) => [r.title, r.changeset])).toEqual([["Opening hours", SENT]]);
    fireEvent.change(await heading(), { target: { value: "Opening hours in May" } });
    await waitFor(() => expect(saved).toEqual([{ entry: INSIDE, layer: SENT }]), { timeout: 5000 });
  });

  it("is there again by Back after asking for approval", async () => {
    const { fake } = host({ moved: true, live: false, state: "open" });
    const { router } = renderAt(`/admin/entries/${INSIDE}?changeset=${SENT}&mode=edit`, fake);
    await heading();
    fireEvent.click(await screen.findByRole("button", { name: /^Ask for approval/ }));
    fireEvent.click(await screen.findByTestId("request-review-confirm"));
    fireEvent.click(within(await screen.findByTestId("approval-note")).getByRole("link", { name: "See what was sent" }));
    await waitFor(() => expect(router.state.location.pathname).toContain(`/changesets/${SENT}`));
    router.history.back();
    await screen.findByTestId("approval-note");
    expect((await heading()).value).toBe("Opening hours");
    expect(layerOf(router)).toBe(SENT);
    expect(readRecent("ola@example.com").map((r) => r.title)).toEqual(["Opening hours"]);
  });
});

describe("what a page says of a request's other changes", () => {
  it("says when a scheduled one takes it off the site", async () => {
    const { fake } = host({ state: "scheduled", change: "unpublish" });
    renderAt(`/admin/entries/${INSIDE}?mode=edit`, fake);
    const note = await screen.findByTestId("sent-note");
    await waitFor(() => expect(note.textContent).toMatch(/Opening hours will be taken down .*2030/));
    expect(note.textContent).toContain("It stays on the site until then.");
    expect(note.textContent).not.toContain("without them");
    expect(within(note).queryByTestId("sent-go-on")).toBeNull();
  });

  it("says that a takedown of its own waits for approval, without a way to edit the request", async () => {
    const { fake } = host({ state: "in_review", change: "unpublish" });
    renderAt(`/admin/entries/${INSIDE}?mode=edit`, fake);
    const note = await screen.findByTestId("sent-note");
    await waitFor(() => expect(note.textContent).toContain("Your request to take down Opening hours is waiting for approval."));
    expect(note.textContent).toContain("You asked for approval");
    expect(within(note).queryByTestId("sent-go-on")).toBeNull();
    expect(within(note).getByTestId("sent-see").getAttribute("href")).toContain(`/changesets/${SENT}`);
    expect(fake.calls.some((c) => c.method === "GET" && c.path.includes("/changesets?") && c.path.includes("state=scheduled"))).toBe(false);
    expect(await axeViolations()).toEqual([]);
  });

  it("says that someone else's takedown waits for approval", async () => {
    const { fake } = host({ state: "in_review", change: "delete", someoneElse: true });
    renderAt(`/admin/entries/${INSIDE}?mode=edit`, fake);
    const note = await screen.findByTestId("sent-note");
    await waitFor(() => expect(note.textContent).toContain("A request to take down Opening hours is waiting for approval."));
    expect(note.textContent).toContain("Kari Nordmann asked for approval");
    expect(within(note).queryByTestId("sent-go-on")).toBeNull();
    expect(within(note).getByTestId("sent-see").getAttribute("href")).toContain(`/changesets/${SENT}`);
  });

  it("says that a takedown is approved and still on the site", async () => {
    const { fake } = host({ state: "approved", change: "unpublish" });
    renderAt(`/admin/entries/${INSIDE}?mode=edit`, fake);
    const note = await screen.findByTestId("sent-note");
    await waitFor(() => expect(note.textContent).toContain("Taking down Opening hours is approved. It is still on the site."));
    expect(note.textContent).toContain("That is in Summer news.");
    expect(within(note).queryByTestId("sent-go-on")).toBeNull();
    expect(within(note).getByTestId("sent-see").getAttribute("href")).toContain(`/changesets/${SENT}`);
  });

  it("says when a takedown of another language waits", async () => {
    const { fake } = host({ state: "in_review", change: "unpublish", changeLocale: "nb" });
    renderAt(`/admin/entries/${INSIDE}?mode=edit`, fake);
    const note = await screen.findByTestId("sent-note");
    await waitFor(() => expect(note.textContent).toMatch(/Your request to take down Opening hours in Norwegian.* is waiting for approval\./));
    expect(within(note).queryByTestId("sent-go-on")).toBeNull();
  });

  it("says that another language's changes wait", async () => {
    const { fake } = host({ drafts: ["nb"] });
    renderAt(`/admin/entries/${INSIDE}?mode=edit`, fake);
    const note = await screen.findByTestId("sent-note");
    await waitFor(() => expect(note.textContent).toMatch(/Your changes to Opening hours in Norwegian.* are waiting for approval\. You asked for approval/));
    expect(within(note).getByTestId("sent-go-on")).not.toBeNull();
  });

  it("ignores a recorded restore, which does nothing for an entry that isn't deleted", async () => {
    const { fake } = host({ state: "in_review", change: "restore" });
    renderAt(`/admin/entries/${INSIDE}?mode=edit`, fake);
    await waitFor(() => expect(fake.calls.some((c) => c.path.includes(`/entries/${INSIDE}/drafts`))).toBe(true));
    await waitFor(() => expect(screen.queryByTestId("sent-note")).toBeNull());
  });

  it("says only a language's change waits when another of its languages isn't taken down", async () => {
    const { fake } = host({ state: "in_review", change: "unpublish", changeLocale: "nb", drafts: ["en"] });
    renderAt(`/admin/entries/${INSIDE}?mode=edit`, fake);
    const note = await screen.findByTestId("sent-note");
    await waitFor(() => expect(note.textContent).toMatch(/Your changes to Opening hours in .* are waiting for approval\./));
    expect(note.textContent).not.toContain("take down");
    expect(note.textContent).not.toContain("taken down");
  });
});

describe("where a never published entry is", () => {
  it("stays in its layer when only changes are recorded there", () => {
    expect(layerWith([], "en", SENT)).toBe(SENT);
    expect(layerWith([], "en", null)).toBeNull();
  });
});

describe("a page whose text moves into a request while it is open in the draft", () => {
  const openShared = async () => {
    const all = host({ onlyShared: true, live: false, state: "open" });
    const { router } = renderAt(`/admin/entries/${INSIDE}?mode=edit`, all.fake);
    return { ...all, router, field: await heading() };
  };
  it("follows it there as the form reads it again, and says so", async () => {
    const every = vi.spyOn(globalThis, "setInterval");
    const { router, moveIn, saved, field } = await openShared();
    moveIn();
    // The form reads the draft again, as it does every 30 seconds.
    for (const [read, ms] of every.mock.calls) if (ms === REFRESH_MS && typeof read === "function") read();
    every.mockRestore();
    const note = await screen.findByTestId("editor-carried", {}, { timeout: 5000 });
    expect(note.textContent).toContain("This page was moved to “Summer news”");
    await waitFor(() => expect(layerOf(router)).toBe(SENT));
    expect(sessionStorage.getItem(KEY)).toBe(SENT);
    expect(saved).toEqual([]);
    expect(field.isConnected).toBe(true);
    expect(field.value).toBe("Opening hours");
    expect(await axeViolations()).toEqual([]);
  });

  it("takes what is typed meanwhile along, in the same field, with nothing to choose", async () => {
    const { router, moveIn, saved, field } = await openShared();
    moveIn();
    field.focus();
    fireEvent.change(field, { target: { value: "Opening hours in May" } });
    await waitFor(() => expect(saved).toEqual([{ entry: INSIDE, layer: SENT }]), { timeout: 5000 });
    expect(screen.getByTestId("editor-carried").textContent).toContain("This page was moved to “Summer news”");
    expect(field.isConnected).toBe(true);
    expect(document.activeElement).toBe(field);
    expect(field.value).toBe("Opening hours in May");
    expect(screen.queryByText("Empty")).toBeNull();
    await waitFor(() => expect(layerOf(router)).toBe(SENT));
    expect((router.state.location.search as { mode?: string }).mode).toBe("edit");
    expect(screen.queryByTestId("leave-dialog")).toBeNull();
  });

  it("writes nothing into what is left behind, also after an earlier save there", async () => {
    const { moveIn, saved, field } = await openShared();
    fireEvent.change(field, { target: { value: "Opening hours in May" } });
    await waitFor(() => expect(saved).toEqual([{ entry: INSIDE, layer: null }]), { timeout: 5000 });
    moveIn();
    fireEvent.change(field, { target: { value: "Opening hours in June" } });
    await waitFor(() => expect(saved).toEqual([{ entry: INSIDE, layer: null }, { entry: INSIDE, layer: SENT }]), { timeout: 5000 });
    expect(field.value).toBe("Opening hours in June");
  });

  it("keeps the words on the screen, unsaved, where the person can't open the request", async () => {
    const all = host({ onlyShared: true, live: false, state: "open", closed: true });
    renderAt(`/admin/entries/${INSIDE}?mode=edit`, all.fake);
    const field = await heading();
    all.moveIn();
    fireEvent.change(field, { target: { value: "Opening hours in May" } });
    const note = await screen.findByTestId("editor-carried", {}, { timeout: 5000 });
    expect(note.textContent).toContain("This page isn't available here any more");
    expect(note.textContent).not.toContain("Summer news");
    expect(field.value).toBe("Opening hours in May");
    expect(all.saved).toEqual([]);
  });
});

describe("a page that only another changeset has, opened while the tab works in one", () => {
  it.each([{ created: true }, { moved: true }])("opens where it is, which the bar says, and never joins the one the tab was in (%o)", async (how) => {
    sessionStorage.setItem(KEY, OTHER);
    const { fake, saved } = host({ ...how, live: false });
    const { router } = renderAt(`/admin/entries/${INSIDE}?mode=edit`, fake);
    const note = await screen.findByTestId("editor-carried", {}, { timeout: 5000 });
    expect(note.textContent).toContain("This page is only in “Summer news”");
    expect(layerOf(router)).toBe(SENT);
    expect(sessionStorage.getItem(KEY)).toBe(SENT);
    expect(screen.getByTestId("working-in").textContent).toContain("Summer news");
    expect((await heading()).value).toBe("Opening hours");
    expect(readRecent("ola@example.com").map((r) => [r.title, r.changeset])).toEqual([["Opening hours", SENT]]);
    fireEvent.change(await heading(), { target: { value: "Opening hours in May" } });
    await waitFor(() => expect(saved).toEqual([{ entry: INSIDE, layer: SENT }]), { timeout: 5000 });
    expect(await axeViolations()).toEqual([]);
  });

  it("opens in the draft where only that has it", async () => {
    sessionStorage.setItem(KEY, OTHER);
    const { fake, saved } = host({ onlyShared: true, live: false });
    const { router } = renderAt(`/admin/entries/${INSIDE}?mode=edit`, fake);
    expect((await screen.findByTestId("editor-carried", {}, { timeout: 5000 })).textContent).toContain("This page is only in the draft");
    expect(layerOf(router)).toBeUndefined();
    expect(sessionStorage.getItem(KEY)).toBeNull();
    fireEvent.change(await heading(), { target: { value: "Opening hours in May" } });
    await waitFor(() => expect(saved).toEqual([{ entry: INSIDE, layer: null }]), { timeout: 5000 });
  });

  it.each([{ created: true }, { moved: true }])("isn't available where the person can't open that one (%o)", async (how) => {
    sessionStorage.setItem(KEY, OTHER);
    const { fake } = host({ ...how, live: false, closed: true });
    renderAt(`/admin/entries/${INSIDE}?mode=edit`, fake);
    expect((await screen.findByTestId("entry-unavailable", {}, { timeout: 5000 })).textContent).toContain("This page isn't available here");
    expect(screen.queryByRole("textbox", { name: /Heading/ })).toBeNull();
    expect(document.body.textContent).not.toContain("Summer news");
    expect(sessionStorage.getItem(KEY)).toBe(OTHER);
    expect(await axeViolations()).toEqual([]);
  });
});

it("says once, with its name, that a request that couldn't be read was sent meanwhile", async () => {
  sessionStorage.setItem(KEY, SENT);
  const first = host({ state: "open" });
  renderAt(`/admin/entries/${OUTSIDE}?changeset=${SENT}&mode=edit`, first.fake);
  const field = await heading();
  first.now.fails = true;
  fireEvent.change(field, { target: { value: "Careers with us" } });
  await waitFor(() => expect(readText("ola@example.com", OUTSIDE, null)).not.toBeNull(), { timeout: 5000 });
  const kept = { ...localStorage };
  cleanup();
  for (const [key, value] of Object.entries(kept)) localStorage.setItem(key, value as string);
  sessionStorage.setItem(KEY, SENT);
  const { fake, saved } = host();
  renderAt(`/admin/entries/${OUTSIDE}?changeset=${SENT}&mode=edit`, fake);
  await waitFor(() => expect(saved).toEqual([{ entry: OUTSIDE, layer: null }]), { timeout: 5000 });
  await waitFor(() => expect(screen.getByTestId("editor-carried").textContent).toContain("“Summer news” was sent for approval before your last words were saved"));
  expect(screen.queryByTestId("working-left")).toBeNull();
});

describe("closing the tab right after typing in a page that was never on the site", () => {
  const hide = () => {
    Object.defineProperty(document, "visibilityState", { value: "hidden", configurable: true });
    document.dispatchEvent(new Event("visibilitychange"));
  };
  afterEach(() => void Reflect.deleteProperty(document, "visibilityState"));
  const type = async (layer: string | null, options: Options) => {
    const all = host({ live: false, ...options });
    renderAt(`/admin/entries/${INSIDE}?mode=edit${layer === null ? "" : `&changeset=${layer}`}`, all.fake);
    const field = await heading();
    // What the form reads as it opens has come.
    await new Promise((resolve) => setTimeout(resolve, 100));
    return { ...all, change: (value: string) => fireEvent.change(field, { target: { value } }) };
  };

  it.each([
    ["the draft", null, { onlyShared: true, state: "open" }],
    ["an open changeset", SENT, { created: true, state: "open" }],
    ["a request it is in", SENT, { created: true, state: "in_review" }],
  ] as const)("writes at once in %s, before anything else answers", async (_, layer, options) => {
    const { now, saved, change, fake } = await type(layer, options);
    now.hangs = true;
    change("Opening hours in May");
    hide();
    await waitFor(() => expect(saved).toEqual([{ entry: INSIDE, layer }]), { timeout: 500 });
    // The browser cancels an ordinary request as its tab closes.
    expect(fake.calls.filter((c) => c.method === "PATCH").map((c) => c.keepalive)).toEqual([true]);
  });

  it("writes what an autosave was still asking about", async () => {
    const { now, saved, change, fake } = await type(null, { onlyShared: true, state: "open" });
    now.hangs = true;
    const asked = () => fake.calls.filter((c) => c.path.endsWith("/drafts")).length;
    const before = asked();
    change("Opening hours in May");
    await waitFor(() => expect(asked()).toBe(before + 1), { timeout: 3000 });
    expect(saved).toEqual([]);
    hide();
    await waitFor(() => expect(saved).toEqual([{ entry: INSIDE, layer: null }]), { timeout: 500 });
  });

  it("asks once for the saves that follow each other", async () => {
    const { saved, change, fake } = await type(null, { onlyShared: true, state: "open" });
    const before = fake.calls.filter((c) => c.path.endsWith("/drafts")).length;
    for (const [i, value] of ["Opening hours in May", "Opening hours in June"].entries()) {
      change(value);
      await waitFor(() => expect(saved).toHaveLength(i + 1), { timeout: 3000 });
    }
    expect(fake.calls.filter((c) => c.path.endsWith("/drafts")).length).toBe(before + 1);
  });
});
