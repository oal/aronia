// Taking back a request for approval with more than one entry in it, against a host that refuses what the core refuses: what
// goes along, in which order, and what the dialog and the page say when a step fails or something changed meanwhile.
import { cleanup, fireEvent, screen, waitFor, within } from "@testing-library/react";
import { afterEach, beforeEach, describe, expect, it } from "vitest";
import { ADMIN_CLIENT, accessOf, axeViolations, fakeHost, renderAt, type Answer, type Call, type Json } from "./harness.js";

const BASE = "/api/authoring/v1";
const CS = "0195f3b0-1a2b-7c3d-8e4f-5a6b7c8d9e10";
const ARTICLE = "0195f3b0-1a2b-7c3d-8e4f-5a6b7c8d9e01";
const OTHER = "0195f3b0-1a2b-7c3d-8e4f-5a6b7c8d9e02";
const PICTURE = "0195f3b0-1a2b-7c3d-8e4f-5a6b7c8d9e03";
const LATE = "0195f3b0-1a2b-7c3d-8e4f-5a6b7c8d9e04";
const TITLES: { [id: string]: string } = { [ARTICLE]: "Five knots", [OTHER]: "Bread at sea", [PICTURE]: "knot.png", [LATE]: "Added late" };
const may = ["access.mine", "entries.find", "entries.get", "entries.update", "entries.whereUsed", "drafts.lease", "drafts.list", "schema.get", "sites.list", "changesets.get", "changesets.list", "changesets.requestReview", "changesets.removeEntry", "changesets.abandon"];
const manifest: Json = {
  types: [
    { key: "note", name: "Note", label: "Note", kind: "entry", titleField: "heading", fields: [{ key: "heading", kind: "text", label: "Heading" }, { key: "hero", kind: "asset", label: "Lead image", targets: ["image"] }] },
    { key: "image", name: "Image", label: "Image", kind: "asset", assetKind: "image", titleField: "heading", fields: [{ key: "heading", kind: "text", label: "Heading" }] },
  ],
  objects: [], enums: [], labels: {},
};

interface World {
  state: string;
  entries: string[];
  /** Made in the request: nothing else has them. */
  created: string[];
  uses: { [id: string]: string[] };
  revision: number;
  /** The fields the shared draft has a text of its own for. */
  shared: string[];
  warned: boolean;
  /** On a site the person doesn't read: the core says no more than that. */
  hidden: string[];
  /** A real move or the abandoning of the request that fails once: with a refusal, or its answer lost after it went through. */
  breaks: { at: string; how: "refused" | "lost" } | null;
  /** Runs before a call is answered. */
  before: ((call: Call, dry: boolean) => void) | null;
}

function start(extra: Partial<World> = {}) {
  const w: World = { state: "in_review", entries: [ARTICLE], created: [], uses: {}, revision: 2, shared: [], hidden: [], warned: false, breaks: null, before: null, ...extra };
  const me: Json = { kind: "user", id: "ola@example.com", client: ADMIN_CLIENT, name: "Ola Nordmann" };
  const kari: Json = { kind: "user", id: "kari@example.com", client: ADMIN_CLIENT, name: "Kari Nordmann" };
  const at = "2026-12-01T09:00:00Z";
  const view = (without: string | null = null): { [key: string]: Json } => {
    const entries = w.entries.filter((e) => e !== without);
    return {
      id: CS, title: "Five knots", description: null, kind: "standard", state: w.state, owner: me, publishAt: null, version: 1, contentHash: `h:${w.revision}:${entries.join()}`,
      createdAt: at, updatedAt: at, publishedAt: null, reviewRequestedAt: at, failure: null, conflicts: 0,
      entries: entries.map((id) => w.hidden.includes(id) ? { id, type: "note", title: null, created: false, parts: [], changes: [], unreadable: true } : ({ id, type: id === PICTURE ? "image" : "note", title: TITLES[id]!, created: w.created.includes(id), parts: [{ locale: null, revision: id === ARTICLE ? w.revision : 2, changedFields: ["heading"], conflicts: [] }], changes: w.created.includes(id) ? [{ kind: "create", locale: null }] : [] })),
      review: { requested: { by: me, at, contentHash: "h", comment: null }, approvals: w.state === "approved" ? [{ by: kari, at, current: true, contentHash: "h" }] : [], rejected: null, approved: w.state === "approved", approvalStale: false, approvalPath: "", history: [], authors: [] },
      warnings: [],
    };
  };
  const refusal = (reason: string, title: string): Answer => ({ status: 422, body: { type: "about:blank", status: 422, code: "validation", reason, title, detail: title, hint: null } });
  const done: string[] = [];
  const fake = fakeHost((call: Call) => {
    const url = new URL(call.path, "https://cms.example.com");
    const path = url.pathname.slice(BASE.length);
    const dry = url.searchParams.get("dryRun") === "true";
    w.before?.(call, dry);
    if (path === "/access") return { status: 200, body: accessOf({ operations: may, approve: false, publishDirectly: false }) };
    if (path === "/schema") return { status: 200, body: { hash: "h", applied: true, appliedHash: "h", manifest } };
    if (path === "/changesets") return { status: 200, body: { items: [], next: null } };
    if (path === `/changesets/${CS}`) return { status: 200, body: view() };
    const removed = new RegExp(`^/changesets/${CS}/entries/([^/]+)/remove$`).exec(path)?.[1];
    if (removed !== undefined || path === `/changesets/${CS}/abandon`) {
      const what = removed ?? "abandon";
      if (!["open", "in_review", "approved"].includes(w.state)) return { status: 409, body: { type: "about:blank", status: 409, code: "conflict", reason: "changesetNotOpen", title: "It is closed.", detail: "It is closed.", hint: null } };
      const read = (call.body as { baseRevision?: number } | null)?.baseRevision;
      if (removed === ARTICLE && read !== w.revision) return { status: 409, body: { type: "about:blank", status: 409, code: "conflict", reason: "revisionMismatch", title: "It was edited.", detail: "It was edited.", hint: null } };
      if (removed !== undefined && (w.uses[removed] ?? []).some((id) => w.created.includes(id) && w.entries.includes(id))) return refusal("createdInChangeset", "The entry needs others that only the changeset has");
      const warnings: Json = removed === ARTICLE ? w.shared.map((f) => ({ code: "fieldConflict", path: `/fields/${f}`, message: "Both changed it." })) : [];
      const answer: Answer = { status: 200, headers: { "aronia-confirm-token": "ct" }, body: { ...view(removed ?? null), warnings, state: removed === undefined ? "abandoned" : w.state === "approved" ? "in_review" : w.state } };
      if (dry) return answer;
      const breaks = w.breaks?.at === what ? w.breaks.how : null;
      if (breaks !== null) w.breaks = null;
      if (breaks === "refused") return refusal("draftLeased", "Someone is editing it");
      done.push(what);
      if (removed !== undefined) {
        w.entries = w.entries.filter((e) => e !== removed);
        if (w.state === "approved") w.state = "in_review";
      } else w.state = "abandoned";
      if (breaks === "lost") throw new TypeError("Failed to fetch");
      return answer;
    }
    const [, id = "", rest = ""] = /^\/entries\/([^/]+)(?:\/(.*))?$/.exec(path) ?? [];
    if (TITLES[id] === undefined) return undefined;
    if (w.hidden.includes(id)) return { status: 404, body: { type: "about:blank", status: 404, code: "not_found", reason: "entry", title: "Not found", detail: "Not found", hint: null } };
    if (rest === "references") {
      const out = url.searchParams.get("direction") === "out";
      const ids = out ? (w.uses[id] ?? []) : Object.keys(w.uses).filter((from) => w.uses[from]!.includes(id));
      const stub = (e: string): Json => ({ id: e, type: "note", sys: { title: TITLES[e]!, url: null } });
      return { status: 200, body: { items: ids.map((e) => ({ from: stub(out ? id : e), to: stub(out ? e : id), locale: null, path: "hero", kind: "asset", required: false, published: false, draft: true })), next: null } };
    }
    if (rest === "drafts") return { status: 200, body: { entry: id, items: [...(id === ARTICLE && w.shared.length > 0 ? [{ changeset: null, locale: null, revision: 3, changedFields: w.shared, conflicts: 0, updatedBy: kari, updatedAt: at }] : []), ...(w.entries.includes(id) ? [{ changeset: { id: CS, title: "Five knots", kind: "standard", state: w.state, owner: me }, locale: null, revision: w.revision, changedFields: ["heading"], conflicts: 0, updatedBy: me, updatedAt: at }] : [])], changes: [] } };
    if (rest === "leases") return { status: 200, body: { entry: id, locale: null, changeset: null, held: true, lease: null, takenOver: false, renewAfter: 30 } };
    if (rest !== "") return undefined;
    return { status: 200, body: { id, type: id === PICTURE ? "image" : "note", locale: null, sys: { site: "main", version: 1, revision: w.revision, status: "changed", title: TITLES[id]!, url: null, locales: [], createdAt: at, updatedAt: at, publishedAt: at, firstPublishedAt: at, parent: null, leases: [] }, fields: { heading: TITLES[id]! } } };
  });
  const { router } = renderAt(`/admin/entries/${ARTICLE}?changeset=${CS}&mode=browse`, fake);
  return { w, done, fake, layer: () => (router.state.location.search as { changeset?: string }).changeset };
}

const open = async () => {
  fireEvent.click(await screen.findByTestId("approval-take-back"));
  return screen.findByTestId("take-back");
};
const confirm = () => within(screen.getByTestId("take-back")).getByTestId<HTMLButtonElement>("take-back-confirm");
const ready = () => waitFor(() => expect(confirm().disabled).toBe(false));
const box = (name: string) => within(screen.getByTestId("take-back")).findByRole<HTMLInputElement>("checkbox", { name });
const toast = async () => (await screen.findByTestId("toast")).textContent;

beforeEach(() => {
  sessionStorage.clear();
  localStorage.clear();
});
afterEach(cleanup);

describe("what goes along", () => {
  it("moves a picture made in the request before the article that needs it", async () => {
    const { done, layer } = start({ entries: [ARTICLE, PICTURE], created: [PICTURE], uses: { [ARTICLE]: [PICTURE] } });
    await open();
    expect((await box("knot.png")).checked).toBe(true);
    await ready();
    fireEvent.click(confirm());
    await waitFor(() => expect(done).toEqual([PICTURE, ARTICLE, "abandon"]));
    await waitFor(() => expect(layer()).toBeUndefined());
    expect(await toast()).toContain("Five knots is back in the draft.");
  });

  it("offers no tick for what the person can't see, and names it so where it uses what goes", async () => {
    const { fake } = start({ entries: [ARTICLE, OTHER, LATE], created: [ARTICLE], uses: { [LATE]: [ARTICLE] }, hidden: [LATE] });
    const dialog = await open();
    await box("Bread at sea");
    await ready();
    expect(within(dialog).getAllByRole("checkbox")).toHaveLength(1);
    expect((await within(dialog).findByTestId("take-back-still-use")).textContent).toContain("Something you can't see");
    expect(dialog.textContent).not.toContain("Untitled");
    expect(fake.calls.some((c) => c.path.includes(`/entries/${LATE}`))).toBe(false);
  });

  it("says what it needs when that isn't ticked", async () => {
    start({ entries: [ARTICLE, PICTURE], created: [PICTURE], uses: { [ARTICLE]: [PICTURE] } });
    const dialog = await open();
    await box("knot.png");
    await ready();
    fireEvent.click(await box("knot.png"));
    expect((await within(dialog).findByTestId("take-back-needs")).textContent).toContain("knot.png");
    expect(confirm().disabled).toBe(true);
    expect(await axeViolations()).toEqual([]);
    fireEvent.click(await box("knot.png"));
    await ready();
  });

  it("leaves a picture that only another article uses", async () => {
    const { done, w } = start({ entries: [ARTICLE, OTHER, PICTURE], uses: { [OTHER]: [PICTURE] } });
    await open();
    expect((await box("knot.png")).checked).toBe(false);
    await ready();
    fireEvent.click(confirm());
    await waitFor(() => expect(done).toEqual([ARTICLE]));
    expect(w.entries).toEqual([OTHER, PICTURE]);
  });

  it("leaves a picture that both use, unless it is ticked", async () => {
    start({ entries: [ARTICLE, OTHER, PICTURE], uses: { [ARTICLE]: [PICTURE], [OTHER]: [PICTURE] } });
    await open();
    expect((await box("knot.png")).checked).toBe(false);
    await ready();
  });
});

describe("a step that fails", () => {
  it("asks again for what the entries use when an answer never came", async () => {
    let fails = 1;
    const { done } = start({ entries: [ARTICLE, PICTURE], uses: { [ARTICLE]: [PICTURE] }, before: (call) => {
      if (call.path.includes("/references") && fails-- > 0) throw new TypeError("Failed to fetch");
    } });
    const dialog = await open();
    fireEvent.click(await within(dialog).findByRole("button", { name: "Try again" }));
    await ready();
    fireEvent.click(confirm());
    await waitFor(() => expect(done).toEqual([ARTICLE, PICTURE, "abandon"]));
  });

  it("follows the article, says what is left and takes the rest", async () => {
    const { done, layer } = start({ entries: [ARTICLE, PICTURE], uses: { [ARTICLE]: [PICTURE] }, breaks: { at: PICTURE, how: "refused" } });
    await open();
    await ready();
    fireEvent.click(confirm());
    const stopped = await screen.findByTestId("take-back-stopped");
    expect(stopped.textContent).toContain("Back in the draft: Five knots.");
    expect(stopped.textContent).toContain("Still in the request: knot.png.");
    expect(layer()).toBeUndefined();
    expect(screen.queryByTestId("approval-note")).toBeNull();
    expect(await axeViolations()).toEqual([]);
    fireEvent.click(confirm());
    await waitFor(() => expect(done).toEqual([ARTICLE, PICTURE, "abandon"]));
    expect(await toast()).toContain("Five knots is back in the draft.");
  });

  it("leaves the page saying what is where, when the person closes it", async () => {
    const { layer } = start({ entries: [ARTICLE, PICTURE], uses: { [ARTICLE]: [PICTURE] }, breaks: { at: PICTURE, how: "refused" } });
    const dialog = await open();
    await ready();
    fireEvent.click(confirm());
    await screen.findByTestId("take-back-stopped");
    fireEvent.click(within(dialog).getByRole("button", { name: "Close" }));
    expect(await toast()).toBe("Back in the draft: Five knots. Still in the request: knot.png.");
    expect(layer()).toBeUndefined();
  });

  it("knows that a move went through when its answer is lost", async () => {
    const { layer, done } = start({ breaks: { at: ARTICLE, how: "lost" } });
    await open();
    await ready();
    fireEvent.click(confirm());
    expect((await screen.findByTestId("take-back-stopped")).textContent).toContain("Back in the draft: Five knots.");
    expect(layer()).toBeUndefined();
    fireEvent.click(confirm());
    await waitFor(() => expect(done).toEqual([ARTICLE, "abandon"]));
    await waitFor(() => expect(screen.queryByTestId("take-back")).toBeNull());
  });

  it("says that the empty request is still there when it can't be abandoned", async () => {
    const { done } = start({ breaks: { at: "abandon", how: "refused" } });
    await open();
    await ready();
    fireEvent.click(confirm());
    expect((await screen.findByTestId("take-back-stopped")).textContent).toContain("The request is empty");
    fireEvent.click(confirm());
    await waitFor(() => expect(done).toEqual([ARTICLE, "abandon"]));
  });
});

describe("what changes while the dialog is open", () => {
  const press = async (extra: Partial<World>, change: (w: World) => void) => {
    const started = start(extra);
    await open();
    await ready();
    change(started.w);
    fireEvent.click(confirm());
    return started;
  };

  it.each<[string, (w: World) => void, string]>([
    ["it is approved", (w) => (w.state = "approved"), "The request was approved."],
    ["a colleague edits it", (w) => (w.revision = 5), "Edited in the request: Five knots."],
    ["an entry is added", (w) => w.entries.push(LATE), "Added to the request: Added late."],
    ["the shared draft gets a text of its own", (w) => w.shared.push("heading"), "What happens in the draft has changed for Five knots."],
  ])("moves nothing and says so when %s", async (_, change, says) => {
    const { done } = await press({}, change);
    const changed = await screen.findByTestId("take-back-changed");
    expect(changed.textContent).toContain(says);
    expect(changed.textContent).toContain("Nothing was moved.");
    expect(done).toEqual([]);
    await ready();
    fireEvent.click(confirm());
    await waitFor(() => expect(done[0]).toBe(ARTICLE));
    await waitFor(() => expect(screen.queryByTestId("take-back")).toBeNull());
  });

  it.each(["scheduled", "published"])("can't go on once it is %s", async (state) => {
    const { done } = await press({}, (w) => (w.state = state));
    expect((await screen.findByTestId("take-back-closed")).textContent).toContain("takes no more changes");
    expect(screen.queryByTestId("take-back-confirm")).toBeNull();
    expect(done).toEqual([]);
  });

  it("stops between two moves, with the picture out and the article still in", async () => {
    const { done, w } = await press({ entries: [ARTICLE, PICTURE], created: [PICTURE], uses: { [ARTICLE]: [PICTURE] } }, () => undefined);
    w.before = (call, dry) => {
      if (!dry && call.path.includes(`${PICTURE}/remove`)) w.revision = 7;
    };
    const changed = await screen.findByTestId("take-back-changed");
    expect(changed.textContent).toContain("Edited in the request: Five knots.");
    expect(changed.textContent).toContain("Back in the draft: knot.png.");
    expect(done).toEqual([PICTURE]);
  });
});

it("never throws away an entry added as the empty request goes", async () => {
  const { done, w } = start();
  await open();
  await ready();
  w.before = (call, dry) => {
    if (dry && call.path.includes("/abandon")) w.entries.push(LATE);
  };
  fireEvent.click(confirm());
  expect(await toast()).toContain("Five knots is back in the draft.");
  expect(done).toEqual([ARTICLE]);
  expect(w.state).toBe("in_review");
});

it("tells a screen reader that it waits, without the time that is written anew", async () => {
  start();
  const note = await screen.findByTestId("approval-note");
  await waitFor(() => expect(screen.getByTestId("approval-says").textContent).toBe("Sent for approval."));
  expect(note.querySelector("time")!.closest('[role="status"]')).toBeNull();
});
