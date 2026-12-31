// One entry out of a scheduled changeset: what the dialog says beforehand, the three calls it makes, and what it says and
// offers when one of them fails. The host keeps the changeset's state, as the core would.
import { act, cleanup, fireEvent, screen, waitFor, within } from "@testing-library/react";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { accessOf, axeViolations, fakeHost, problem, renderAt, type Answer, type Call, type Json } from "./harness.js";

beforeEach(() => (window as unknown as { happyDOM: { setViewport(v: { width: number; height: number }): void } }).happyDOM.setViewport({ width: 1440, height: 900 }));
afterEach(() => {
  cleanup();
  sessionStorage.clear();
  vi.useRealTimers();
});

const BASE = "/api/authoring/v1";
const CS = "0195f3b0-1a2b-7c3d-8e4f-5a6b7c8d9e51";
const E1 = "0195f3b0-1a2b-7c3d-8e4f-5a6b7c8d9e61";
const E2 = "0195f3b0-1a2b-7c3d-8e4f-5a6b7c8d9e62";
const E3 = "0195f3b0-1a2b-7c3d-8e4f-5a6b7c8d9e63";
const IN_A_DAY = new Date(Date.now() + 24 * 3_600_000).toISOString();

const manifest: Json = {
  types: [{ key: "article", name: "Article", label: "Article", kind: "page", localized: true, titleField: "heading", fields: [{ key: "heading", kind: "text", label: "Heading", required: true, localized: true }] }],
};
const operations = ["access.mine", "changesets.get", "changesets.diff", "changesets.validate", "changesets.requestReview", "changesets.schedule", "changesets.unschedule", "changesets.removeEntry", "entries.get", "entries.whereUsed", "schema.get", "sites.list"];
const ola = { kind: "user", id: "ola@example.com", client: null, name: "Ola Nordmann" };

interface World {
  state: string;
  publishAt: string | null;
  version: number;
  approved: boolean;
  entries: { id: string; title: string; created: boolean; revision: number }[];
  /** The entries whose drafts refer to the one asked about. */
  usedBy: string[];
  /** The parent of each entry. */
  parents: { [id: string]: string };
  leased: boolean;
  /** What an entry refers to, of what the changeset created. */
  refersTo: { [id: string]: string };
  /** The fields the shared draft changes too. */
  shared: string[];
  /** A structural change of the first entry. */
  change: string | null;
}

const world = (extra: Partial<World> = {}): World => ({
  state: "scheduled",
  publishAt: IN_A_DAY,
  version: 4,
  approved: false,
  entries: [
    { id: E1, title: "Planning a spring garden", created: false, revision: 3 },
    { id: E2, title: "Bulbs for autumn", created: true, revision: 1 },
    { id: E3, title: "Opening hours", created: false, revision: 2 },
  ],
  usedBy: [],
  parents: {},
  leased: false,
  refersTo: {},
  shared: [],
  change: null,
  ...extra,
});

function viewOf(w: World): { [key: string]: Json } {
  const review: Json = { requested: null, approvals: [], rejected: null, approved: w.approved, approvalStale: false, approvalPath: `/admin/changesets/${CS}`, history: [], authors: [] };
  return {
    id: CS, title: "Spring campaign", description: null, kind: "named", state: w.state, owner: ola, publishAt: w.publishAt, version: w.version,
    contentHash: `sha256:${w.entries.map((e) => `${e.id.slice(-2)}@${e.revision}`).join("+")}`,
    createdAt: "2026-11-29T08:00:00Z", updatedAt: "2026-11-29T09:00:00Z", publishedAt: null, failure: null,
    entries: w.entries.map((e) => ({ id: e.id, type: "article", title: e.title, created: e.created, parts: [{ locale: "en", revision: e.revision, changedFields: ["heading"], conflicts: [] }], changes: [...(e.created ? [{ kind: "create", locale: null }] : []), ...(w.change !== null && e.id === E1 ? [{ kind: w.change, locale: null }] : [])] })),
    conflicts: 0, sites: [], warnings: [], review,
  };
}

const refused = (status: number, reason: string, detail: string): Answer => ({ status, body: { type: "about:blank", title: "Refused", status, code: "refused", reason, detail, hint: null } });

/** One write goes wrong, once: whether it went through or not, and whether the changeset can be read after it (until `down` is false). */
interface Broken {
  at: string | null;
  how: "no answer" | "an error";
  through: boolean;
  unread: boolean;
  down: boolean;
}

/** A host whose changeset the calls change. `more` answers first, with the step that is asked for. */
function hostOf(w: World, more?: (step: string, dry: boolean, call: Call) => Answer | undefined, access: { [key: string]: Json } = {}, broken?: Broken) {
  // A call that went through is answered the same when it comes again.
  const answered = new Map<string, Answer>();
  const handle = (call: Call): Answer | undefined => {
    const url = new URL(call.path, "https://cms.example.com");
    const path = url.pathname;
    const dry = url.searchParams.get("dryRun") === "true";
    const cs = `${BASE}/changesets/${CS}`;
    const step = path === `${cs}/unschedule` ? "unschedule" : path === `${cs}/schedule` ? "schedule" : path === cs ? "get" : /\/entries\/[^/]+\/remove$/.test(path) ? "remove" : "";
    const answer = more?.(step, dry, call);
    if (answer) return answer;
    if (path === `${BASE}/access`) return { status: 200, body: accessOf({ operations, ...access }) };
    if (path === `${BASE}/schema`) return { status: 200, body: { hash: "h", applied: true, appliedHash: "h", manifest } };
    if (step === "get") return { status: 200, body: viewOf(w) };
    if (path === `${cs}/diff`) {
      const view = viewOf(w);
      return { status: 200, body: { changeset: CS, contentHash: view["contentHash"]!, state: w.state, review: view["review"]!, total: w.entries.length, next: null, entries: w.entries.map((e) => ({ entry: e.id, type: "article", title: e.title, created: e.created, visibility: null, parts: [{ locale: "en", changes: [{ path: "heading", before: null, after: "New", component: null }], conflicts: [] }], changes: [] })) } };
    }
    if (path === `${cs}/validate`) return { status: 200, body: { valid: true, problem: null, contentHash: "h" } };
    if (path.endsWith("/drafts")) return { status: 200, body: { entry: E1, items: w.shared.length > 0 ? [{ changeset: null, locale: "en", revision: 9, changedFields: w.shared, conflicts: 0, updatedBy: ola, updatedAt: "2026-11-29T09:00:00Z" }] : [], changes: [] } };
    const target = /\/entries\/([^/]+)\/references$/.exec(path)?.[1];
    // Bulbs for autumn is what the others may refer to.
    if (target) return { status: 200, body: { items: (target === E2 ? [...w.usedBy, ...Object.keys(w.refersTo).filter((id) => w.refersTo[id] === target)] : []).map((id) => ({ from: { id, type: "article", sys: { title: null, url: null } }, locale: "en", path: "body", published: false })), next: null } };
    const entry = /\/entries\/([^/]+)$/.exec(path)?.[1];
    if (entry && call.method === "GET") return { status: 200, body: { id: entry, type: "article", locale: "en", sys: { title: null, url: null, status: "published", parent: w.parents[entry] ?? null, leases: w.leased ? [{ locale: "en", layer: null, actor: { kind: "user", id: "nora@example.com" }, name: "Nora", since: "2026-11-29T09:00:00Z", expiresAt: "2026-11-29T09:02:00Z" }] : [] }, fields: {} } };
    if (step === "unschedule") {
      if (w.state !== "scheduled") return refused(409, "changesetNotOpen", "Only a scheduled or failed changeset can be unscheduled.");
      if (!dry) Object.assign(w, { state: w.approved ? "approved" : "open", publishAt: null, version: w.version + 1 });
      return { status: 200, body: viewOf(w) };
    }
    if (step === "remove") {
      if (w.state === "scheduled") return refused(409, "changesetNotOpen", "It is scheduled.");
      const id = /entries\/([^/]+)\/remove/.exec(path)![1];
      const left = { ...w, entries: w.entries.filter((e) => e.id !== id) };
      // The approval goes as the call ends, after its answer was made: one version more than that says.
      if (!dry) Object.assign(w, { entries: left.entries, approved: false, ...(w.state === "approved" ? { state: "in_review", version: w.version + 1 } : {}) });
      return { status: 200, body: { ...viewOf(left), warnings: [...(w.leased ? [{ code: "leasedBy", path: null, message: "Nora is editing it." }] : []), ...((call.body as { move?: boolean }).move ? w.shared.map((f) => ({ code: "fieldConflict", path: `/fields/${f}`, message: "Both changed it." })) : [])] } };
    }
    if (step === "schedule") {
      const body = call.body as { publishAt: string; contentHash: string };
      if (body.contentHash !== viewOf(w)["contentHash"]) return refused(409, "contentChanged", "The content changed.");
      if (!dry) Object.assign(w, { state: "scheduled", publishAt: body.publishAt, version: w.version + 1 });
      return { status: 200, headers: { "aronia-confirm-token": "ct" }, body: { changeset: viewOf(w), warnings: [] } };
    }
    return undefined;
  };
  return fakeHost((call) => {
    const key = call.idempotencyKey && !call.path.includes("dryRun=true") ? `${call.path} ${call.idempotencyKey}` : null;
    const before = key === null ? undefined : answered.get(key);
    if (before) return before;
    if (broken?.down && call.method === "GET" && call.path.endsWith(`/changesets/${CS}`)) return problem(503, "unavailable", "unavailable", "Not now.", "Try again.");
    if (broken?.at != null && key !== null && call.path.endsWith(`/${broken.at}`)) {
      Object.assign(broken, { at: null, down: broken.unread });
      if (broken.through) answered.set(key, handle(call)!);
      if (broken.how === "no answer") throw new TypeError("Failed to fetch");
      return problem(500, "internal", "internal", "Something failed.", "Try again.");
    }
    const answer = handle(call);
    if (key !== null && answer && answer.status < 300) answered.set(key, answer);
    return answer;
  });
}

type Host = ReturnType<typeof hostOf>;
const removals = (host: Host) => host.calls.filter((c) => /\/remove(\?|$)/.test(c.path)).map((c) => c.body);
const writes = (host: Host) => host.calls.filter((c) => /\/(unschedule|schedule|remove)(\?|$)/.test(c.path) && !c.path.includes("dryRun=true")).map((c) => /\/(unschedule|schedule|remove)(\?|$)/.exec(c.path)![1]);

async function open(host: Host, title = "Planning a spring garden") {
  renderAt(`/changesets/${CS}`, host);
  const rail = await screen.findByTestId("compare-rail");
  fireEvent.click(within(rail).getAllByTestId("compare-entry-pick").find((b) => b.textContent!.includes(title))!);
  fireEvent.click(await screen.findByRole("button", { name: `Remove ${title} from schedule` }));
  return screen.findByTestId("take-out-dialog");
}
async function start(host: Host, title?: string) {
  const dialog = await open(host, title);
  fireEvent.click(await within(dialog).findByTestId("take-out-confirm"));
  return dialog;
}

describe("taking an entry out of a scheduled changeset", () => {
  it("says what will happen, then unschedules, removes and schedules the rest for the same time", async () => {
    const w = world();
    const host = hostOf(w);
    const dialog = await open(host);
    expect((await within(dialog).findByTestId("take-out-rest")).textContent).toContain("Remaining entries will be rescheduled for");
    expect(within(dialog).getByRole("radiogroup", { name: "Edits: Heading in English" })).toBeTruthy();
    // The steps are told as they are taken.
    expect(within(dialog).queryByTestId("take-out-steps")).toBeNull();
    expect(within(dialog).getByTestId("take-out-approval").textContent).toContain("won't publish until approved and rescheduled");
    expect(writes(host)).toEqual([]);
    expect(await axeViolations()).toEqual([]);
    fireEvent.click(within(dialog).getByTestId("take-out-confirm"));
    await waitFor(() => expect(screen.queryByTestId("take-out-dialog")).toBeNull());
    expect(writes(host)).toEqual(["unschedule", "remove", "schedule"]);
    expect(removals(host)).toEqual([{ move: true, baseRevision: 3 }, { move: true, baseRevision: 3 }]);
    expect(w).toMatchObject({ state: "scheduled", publishAt: IN_A_DAY });
    expect(w.entries.map((e) => e.id)).toEqual([E2, E3]);
    expect((await screen.findByTestId("compare-done")).textContent).toContain("Removed Planning a spring garden and moved its edits to the draft.");
  });

  it("throws the edits away only when that is chosen, by a button that says so", async () => {
    const host = hostOf(world());
    const dialog = await open(host);
    const keep = (await within(dialog).findByTestId("edits-keep")).querySelector("input")!;
    expect(keep.checked).toBe(true);
    expect(within(dialog).getByTestId("edits-keep").textContent).toContain("under Continue writing");
    expect(within(dialog).getByTestId("take-out-confirm").textContent).toBe("Remove from schedule");
    fireEvent.click(within(dialog).getByTestId("edits-discard").querySelector("input")!);
    expect(within(dialog).getByTestId("edits-discard").textContent).toContain("Permanently discards these edits.");
    const confirm = within(dialog).getByTestId("take-out-confirm");
    expect(confirm.textContent).toBe("Remove and discard");
    expect(await axeViolations()).toEqual([]);
    fireEvent.click(confirm);
    await waitFor(() => expect(screen.queryByTestId("take-out-dialog")).toBeNull());
    expect(removals(host)).toEqual([{}, {}]);
    expect((await screen.findByTestId("compare-done")).textContent).not.toContain("moved its edits to the draft");
  });

  it("says beforehand what isn't kept as it is, and afterwards what is to be decided", async () => {
    const host = hostOf(world({ shared: ["heading"], change: "move" }));
    const dialog = await open(host);
    const notice = await within(dialog).findByTestId("edits-not-as-is");
    expect(notice.textContent).toContain("Tree move isn't kept");
    expect(notice.textContent).toContain("The draft also has changes to Heading");
    fireEvent.click(within(dialog).getByTestId("edits-discard").querySelector("input")!);
    expect(within(dialog).queryByTestId("edits-not-as-is")).toBeNull();
    fireEvent.click(within(dialog).getByTestId("edits-keep").querySelector("input")!);
    fireEvent.click(within(dialog).getByTestId("take-out-confirm"));
    await waitFor(() => expect(screen.queryByTestId("take-out-dialog")).toBeNull());
    expect((await screen.findByTestId("compare-done")).textContent).toContain("The draft also has changes to Heading");
  });

  it.each([false, true])("says that an end time isn't kept (made in the changeset: %s)", async (created) => {
    const w = world({ change: "publishUntil" });
    const host = hostOf({ ...w, entries: w.entries.map((e, i) => (i === 0 ? { ...e, created } : e)) });
    const notice = await within(await open(host)).findByTestId("edits-not-as-is");
    expect(notice.textContent).toContain("End time isn't kept. Set it again when publishing.");
  });

  it("doesn't offer to keep them where a choice between two versions waits already", async () => {
    const marker: Json = { field: "heading", base: null, published: null, theirs: "Theirs", mine: null, at: null, locale: "en", changeset: CS };
    const host = hostOf(world({ shared: ["heading"] }), (_, __, call) => {
      const path = new URL(call.path, "https://cms.example.com").pathname;
      if (path.endsWith("/drafts")) return { status: 200, body: { entry: E1, items: [{ changeset: null, locale: "en", revision: 9, changedFields: ["heading"], conflicts: 1, updatedBy: ola, updatedAt: "2026-11-29T09:00:00Z" }], changes: [] } };
      if (path.endsWith(`/entries/${E1}`)) return { status: 200, body: { id: E1, type: "article", locale: "en", sys: { title: null, url: null, status: "changed", parent: null, conflicts: [marker] }, fields: {} } };
      return undefined;
    });
    const dialog = await open(host);
    expect((await within(dialog).findByTestId("edits-keep")).textContent).toContain("Heading already has unresolved conflicts");
    expect((within(dialog).getByTestId("take-out-confirm") as HTMLButtonElement).disabled).toBe(true);
    expect(writes(host)).toEqual([]);
  });

  it("asks before more people may read the entry, also after it asked about someone's editing", async () => {
    const w = world({ leased: true });
    const host = hostOf(w, (step, dry, call) => {
      if (step !== "remove") return undefined;
      if (!dry) return call.confirmToken === "wider" ? undefined : problem(409, "needs_confirmation", "confirmTokenRequired", "Needs confirming.", "Confirm it.");
      return { status: 200, headers: { "aronia-confirm-token": "wider" }, body: { ...viewOf({ ...w, entries: w.entries.slice(1) }), warnings: [{ code: "leasedBy", path: null, message: "Nora is editing it." }, { code: "widerReaders", path: null, message: "More may read it.", readers: { in: "changeset", before: [["signedIn"]], after: [], restrictedBy: [{ entry: E3, title: "Opening hours" }] } }] } };
    });
    const dialog = await start(host);
    fireEvent.click(await within(dialog).findByTestId("take-out-go-on"));
    expect((await within(dialog).findByTestId("wider-readers")).textContent).toBe("In this request, only signed-in visitors can read this. In the draft, anyone can read this once published. Inherited from Opening hours.");
    expect(writes(host)).toEqual(["unschedule"]);
    fireEvent.click(within(dialog).getByTestId("take-out-go-on"));
    await waitFor(() => expect(screen.queryByTestId("take-out-dialog")).toBeNull());
    expect(writes(host)).toEqual(["unschedule", "remove", "schedule"]);
  });

  it("asks again when the readers aren't the ones it showed", async () => {
    const w = world();
    let after: string[][] = [["signedIn"]];
    const host = hostOf(w, (step, dry, call) => {
      if (step !== "remove") return undefined;
      const token = `readers ${JSON.stringify(after)}`;
      if (!dry) return call.confirmToken === token ? undefined : problem(409, "needs_confirmation", "confirmTokenRequired", "Needs confirming.", "Confirm it.");
      return { status: 200, headers: { "aronia-confirm-token": token }, body: { ...viewOf({ ...w, entries: w.entries.slice(1) }), warnings: [{ code: "widerReaders", path: null, message: "More may read it.", readers: { in: "changeset", before: [["members"]], after, restrictedBy: [] } }] } };
    });
    const dialog = await start(host);
    expect((await within(dialog).findByTestId("wider-readers")).textContent).toContain("In the draft, signed-in visitors can");
    // Someone makes the page above public while the question stands.
    after = [];
    fireEvent.click(within(dialog).getByTestId("take-out-go-on"));
    await waitFor(() => expect(within(dialog).queryByTestId("wider-readers")?.textContent).toContain("In the draft, anyone can"));
    expect(writes(host)).toEqual(["unschedule"]);
    fireEvent.click(within(dialog).getByTestId("take-out-go-on"));
    await waitFor(() => expect(screen.queryByTestId("take-out-dialog")).toBeNull());
    expect(writes(host)).toEqual(["unschedule", "remove", "schedule"]);
  });

  it("doesn't offer to keep what needs something only the changeset has, nor to throw away what others need", async () => {
    let dialog = await open(hostOf(world({ refersTo: { [E1]: E2 } })));
    const keep = await within(dialog).findByTestId("edits-keep");
    expect(keep.textContent).toContain("depends on Bulbs for autumn");
    expect((within(dialog).getByTestId("take-out-confirm") as HTMLButtonElement).disabled).toBe(true);
    cleanup();
    const w = world({ usedBy: [E3] });
    const host = hostOf(w);
    dialog = await open(host, "Bulbs for autumn");
    expect((await within(dialog).findByTestId("edits-discard")).textContent).toContain("referenced by Opening hours in this request");
    expect(within(dialog).getByTestId("edits-discard").querySelector("input")!.disabled).toBe(true);
    fireEvent.click(within(dialog).getByTestId("take-out-confirm"));
    await waitFor(() => expect(screen.queryByTestId("take-out-dialog")).toBeNull());
    expect(w.entries.map((e) => e.id)).toEqual([E1, E3]);
  });

  it("offers it only for a scheduled changeset, to a person who may do all three", async () => {
    for (const host of [hostOf(world({ state: "open", publishAt: null })), hostOf(world(), undefined, { operations: operations.filter((o) => o !== "changesets.removeEntry") })]) {
      renderAt(`/changesets/${CS}`, host);
      await screen.findByTestId("review-edit");
      expect(screen.queryByTestId("review-take-out")).toBeNull();
      cleanup();
    }
  });

  it.each([
    ["the only entry", world({ entries: world().entries.slice(0, 1) }), undefined, "only entry"],
    ["one about to be published", world({ publishAt: new Date(Date.now() + 60_000).toISOString() }), undefined, "too little time"],
    ["a created entry with a page under it", world({ entries: [...world().entries.slice(0, 2), { id: E3, title: "Tulips", created: true, revision: 1 }], parents: { [E3]: E2 } }), "Bulbs for autumn", "with child pages (Tulips)"],
  ])("says beforehand that it can't take out %s", async (_, w, title, words) => {
    const host = hostOf(w);
    const dialog = await open(host, title);
    expect((await within(dialog).findByTestId("take-out-blocked")).textContent).toContain(words);
    expect(within(dialog).queryByTestId("take-out-confirm")).toBeNull();
    expect(writes(host)).toEqual([]);
  });

  it("says beforehand that someone else unscheduled it, or that the core refuses", async () => {
    const w = world();
    const host = hostOf(w);
    renderAt(`/changesets/${CS}`, host);
    const button = await screen.findByTestId("review-take-out");
    Object.assign(w, { state: "open", publishAt: null, version: 5 });
    fireEvent.click(button);
    expect((await screen.findByTestId("take-out-blocked")).textContent).toContain("is no longer scheduled");
    cleanup();
    const refusing = hostOf(world(), (step, dry) => (step === "unschedule" && dry ? refused(422, "breaksScheduled", "Summer relies on it.") : undefined));
    const dialog = await open(refusing);
    expect((await within(dialog).findByTestId("take-out-blocked")).textContent).toContain("Couldn't unschedule this request");
    expect(dialog.textContent).toContain("No changes made.");
  });

  it("says that the changeset is off its schedule when approval is needed, and leads to asking for it", async () => {
    const w = world({ approved: true });
    const host = hostOf(w, (step) => (step === "schedule" ? refused(403, "approvalRequired", "It needs an approval.") : undefined));
    const dialog = await open(host);
    expect((await within(dialog).findByTestId("take-out-approval")).textContent).toContain("Current approval will be cleared");
    fireEvent.click(within(dialog).getByTestId("take-out-confirm"));
    const stopped = await within(dialog).findByTestId("take-out-stopped");
    expect(stopped.textContent).toContain("Entry removed; remaining entries unscheduled");
    expect(stopped.textContent).toContain("won't publish. Planning a spring garden has been removed.");
    expect(within(dialog).getByRole("heading", { name: "Spring campaign is no longer scheduled" })).toBeTruthy();
    expect(within(dialog).queryByTestId("take-out-back")).toBeNull();
    expect(await axeViolations()).toEqual([]);
    // Escape doesn't close it: the changeset is loose.
    fireEvent.keyDown(dialog, { key: "Escape" });
    expect(screen.getByTestId("take-out-dialog")).toBeTruthy();
    fireEvent.click(within(dialog).getByTestId("take-out-ask"));
    expect(await screen.findByTestId("request-review")).toBeTruthy();
    // The review behind shows it open.
    expect(w.state).toBe("in_review");
    expect(screen.queryByTestId("review-says")?.textContent ?? "").not.toContain("Publishes");
  });

  it("goes on from the removal that failed, or schedules it again as it was", async () => {
    let fails = true;
    const w = world();
    const host = hostOf(w, (step, dry) => (step === "remove" && !dry && fails ? problem(500, "internal", "internal", "Not now.", "Try again.") : undefined));
    let dialog = await start(host);
    expect((await within(dialog).findByTestId("take-out-stopped")).textContent).toContain("is still included");
    fails = false;
    fireEvent.click(within(dialog).getByTestId("take-out-go-on"));
    await waitFor(() => expect(screen.queryByTestId("take-out-dialog")).toBeNull());
    expect(w).toMatchObject({ state: "scheduled", publishAt: IN_A_DAY });
    expect(w.entries).toHaveLength(2);
    expect(writes(host)).toEqual(["unschedule", "remove", "remove", "schedule"]);
    cleanup();

    fails = true;
    const w2 = world();
    const again = hostOf(w2, (step, dry) => (step === "remove" && !dry ? problem(500, "internal", "internal", "Not now.", "Try again.") : undefined));
    dialog = await start(again);
    fireEvent.click(await within(dialog).findByTestId("take-out-back"));
    await waitFor(() => expect(screen.queryByTestId("take-out-dialog")).toBeNull());
    expect(w2).toMatchObject({ state: "scheduled", publishAt: IN_A_DAY });
    expect(w2.entries).toHaveLength(3);
    expect((await screen.findByTestId("compare-done")).textContent).toContain("with the same entries");
  });

  it("removes and schedules nothing that someone changed meanwhile", async () => {
    const w = world();
    const host = hostOf(w, (step, dry) => {
      if (step === "unschedule" && !dry) w.entries[0]!.revision++;
      return undefined;
    });
    const dialog = await start(host);
    expect((await within(dialog).findByTestId("take-out-stopped")).textContent).toContain("still included");
    expect(dialog.textContent).toContain("Someone updated this request in the meantime");
    expect(writes(host)).toEqual(["unschedule"]);
    expect(within(dialog).queryByTestId("take-out-back")).toBeNull();
    expect(within(dialog).queryByTestId("take-out-go-on")).toBeNull();
    fireEvent.click(within(dialog).getByTestId("take-out-leave"));
    expect(await screen.findByText("Request is unscheduled")).toBeTruthy();
  });

  it("asks before it takes along what someone is writing in the entry", async () => {
    const w = world({ leased: true });
    const host = hostOf(w);
    const dialog = await start(host);
    await within(dialog).findByText("Nora is currently editing Planning a spring garden (English).");
    expect(dialog.textContent).toContain("moves their saved edits to the draft");
    expect(writes(host)).toEqual(["unschedule"]);
    fireEvent.click(within(dialog).getByTestId("take-out-go-on"));
    await waitFor(() => expect(screen.queryByTestId("take-out-dialog")).toBeNull());
    expect(w.entries).toHaveLength(2);
  });

  it("takes a lost answer for done when the changeset says so", async () => {
    const w = world();
    const host = hostOf(w, (step, dry, call) => {
      if (step !== "schedule" || dry) return undefined;
      Object.assign(w, { state: "scheduled", publishAt: (call.body as { publishAt: string }).publishAt, version: 9 });
      return problem(503, "internal", "internal", "No answer.", "Try again.");
    });
    await start(host);
    await waitFor(() => expect(screen.queryByTestId("take-out-dialog")).toBeNull());
    expect((await screen.findByTestId("compare-done")).textContent).toContain("Removed Planning a spring garden and moved");
  });

  it("leads to another time when the time passed meanwhile", async () => {
    const w = world({ publishAt: new Date(Date.now() + 10 * 60_000).toISOString() });
    const now = Date.now();
    const spy = vi.spyOn(Date, "now");
    const host = hostOf(w, (step) => {
      if (step !== "schedule") return undefined;
      spy.mockReturnValue(now + 11 * 60_000);
      return refused(400, "badInput", "'publishAt' must be in the future.");
    });
    const dialog = await start(host);
    fireEvent.click(await within(dialog).findByTestId("take-out-time"));
    spy.mockRestore();
    expect(await screen.findByTestId("schedule-dialog")).toBeTruthy();
  });

  type Step = "unschedule" | "remove" | "schedule";
  const STEPS: readonly Step[] = ["unschedule", "remove", "schedule"];

  /** What a colleague may do meanwhile, as the core would write it. */
  const colleague = {
    "unschedules it": (w: World) => Object.assign(w, { state: "open", publishAt: null, version: w.version + 1 }),
    "schedules it for another time": (w: World) => Object.assign(w, { state: "scheduled", publishAt: new Date(Date.now() + 72 * 3_600_000).toISOString(), version: w.version + 1 }),
    "changes another entry": (w: World) => void w.entries.at(-1)!.revision++,
    "abandons it": (w: World) => Object.assign(w, { state: "abandoned", publishAt: null, version: w.version + 1 }),
  } as const;

  /** The dialog says what the changeset is, and nothing else about it. */
  function saysWhatIs(dialog: HTMLElement, w: World) {
    const words = dialog.textContent!;
    const off = ["open", "in_review", "approved"].includes(w.state);
    expect(words.includes("is no longer scheduled")).toBe(off);
    expect(words.includes("The request is unscheduled and won't publish")).toBe(off);
    expect(words.includes("Request is scheduled")).toBe(w.state === "scheduled");
    if (!off && w.state !== "scheduled") return;
    const still = w.entries.some((e) => e.id === E1);
    expect(words.includes("has been removed")).toBe(!still);
    if (off) expect(words).toContain(still ? "Entry is still in the request" : "Entry removed; remaining entries unscheduled");
    expect(words.includes("is still included")).toBe(still);
  }

  const wrong = STEPS.flatMap((at) => (["no answer", "an error"] as const).flatMap((how) => [true, false].flatMap((through) => [false, true].map((unread) => ({ at, how, through, unread })))));
  it.each(wrong)("tells what the changeset is after $how to $at (went through: $through, unread after it: $unread), and goes on from there", async ({ at, how, through, unread }) => {
    const w = world({ approved: true });
    const broken: Broken = { at, how, through, unread, down: false };
    const host = hostOf(w, undefined, {}, broken);
    const dialog = await start(host);
    if (unread) {
      const unknown = await within(dialog).findByTestId("take-out-unknown");
      expect(unknown.textContent).toContain("result is unknown");
      for (const state of ["is no longer scheduled", "won't publish", "has been removed", "is still included", "Request is scheduled"]) expect(dialog.textContent).not.toContain(state);
      expect(within(dialog).queryByTestId("take-out-go-on")).toBeNull();
      broken.down = false;
      fireEvent.click(within(dialog).getByTestId("take-out-read"));
    }
    if (!(at === "schedule" && through)) {
      await within(dialog).findByTestId("take-out-stopped");
      saysWhatIs(dialog, w);
      fireEvent.click(within(dialog).getByTestId("take-out-go-on"));
    }
    await waitFor(() => expect(screen.queryByTestId("take-out-dialog")).toBeNull());
    expect(w).toMatchObject({ state: "scheduled", publishAt: IN_A_DAY });
    expect(w.entries.map((e) => e.id)).toEqual([E2, E3]);
    expect((await screen.findByTestId("compare-done")).textContent).toContain("Removed Planning a spring garden and");
  });

  const between = ([null, ...STEPS] as const).flatMap((after) =>
    (Object.keys(colleague) as (keyof typeof colleague)[])
      // What the core lets them do then.
      .filter((act) => (after === null || after === "schedule" ? act === "unschedules it" || act === "schedules it for another time" : act !== "unschedules it"))
      .map((act) => ({ after: after ?? "the check", act })),
  );
  it.each(between)("does nothing more when a colleague $act after $after, and says what the changeset is", async ({ after, act }) => {
    const w = world();
    let acted = false;
    const meanwhile = () => {
      colleague[act](w);
      acted = true;
    };
    const host = hostOf(w, (step) => {
      // The first read after the step: the colleague was faster.
      if (step === "get" && !acted && writes(host).at(-1) === after) meanwhile();
      return undefined;
    });
    const dialog = await open(host);
    const confirm = await within(dialog).findByTestId("take-out-confirm");
    if (after === "the check") meanwhile();
    fireEvent.click(confirm);
    await within(dialog).findByTestId("take-out-stopped");
    expect(writes(host)).toEqual(after === "the check" ? [] : STEPS.slice(0, STEPS.indexOf(after as Step) + 1));
    saysWhatIs(dialog, w);
    expect(dialog.textContent).toMatch(/Someone (updated this request|changed the request's state) in the meantime/);
    for (const id of ["take-out-go-on", "take-out-back", "take-out-ask", "take-out-time"]) expect(within(dialog).queryByTestId(id)).toBeNull();
  });

  it("doesn't take a colleague's unscheduling for its own when the answer to that was lost", async () => {
    const w = world();
    const host = hostOf(w, (step, dry) => {
      if (step !== "unschedule" || dry || w.state !== "scheduled") return undefined;
      colleague["unschedules it"](w);
      return problem(503, "unavailable", "unavailable", "Not now.", "Try again.");
    });
    const dialog = await start(host);
    await within(dialog).findByTestId("take-out-stopped");
    saysWhatIs(dialog, w);
    expect(dialog.textContent).toContain("Someone updated this request in the meantime");
    expect(w.entries).toHaveLength(3);
    expect(within(dialog).queryByTestId("take-out-go-on")).toBeNull();
  });

  it("names no state of a request it can't read before the first step, and leaves none on the review", async () => {
    const w = world();
    let off = false;
    const host = hostOf(w, (step) => (off && step === "get" ? problem(503, "unavailable", "unavailable", "Not now.", "Try again.") : undefined));
    const dialog = await open(host);
    const confirm = await within(dialog).findByTestId("take-out-confirm");
    off = true;
    fireEvent.click(confirm);
    expect((await within(dialog).findByTestId("take-out-unknown")).textContent).toContain("No changes were made.");
    expect(dialog.textContent).not.toContain("no longer scheduled");
    expect(await axeViolations()).toEqual([]);
    fireEvent.click(within(dialog).getByTestId("take-out-leave"));
    await waitFor(() => expect(screen.queryByTestId("take-out-dialog")).toBeNull());
    expect(screen.queryByText("Request is unscheduled")).toBeNull();
    expect(writes(host)).toEqual([]);
  });

  it("follows a link in a refusal to the field that stops it", async () => {
    const w = world();
    const host = hostOf(w, (step) =>
      step === "schedule" ? { status: 422, body: { type: "about:blank", title: "Refused", status: 422, code: "validation", reason: "invalid", detail: "It can't be published.", hint: null, errors: [{ pointer: "/fields/heading", code: "required", message: "Required", entry: E3, locale: "en" }] } } : undefined,
    );
    const router = renderAt(`/changesets/${CS}`, host);
    fireEvent.click(await screen.findByTestId("review-take-out"));
    const dialog = await screen.findByTestId("take-out-dialog");
    fireEvent.click(await within(dialog).findByTestId("take-out-confirm"));
    const problems = await within(dialog).findByTestId("publish-problems");
    // Back would leave it without a word.
    act(() => router.router.history.push("/admin/changesets"));
    expect(screen.getByTestId("take-out-dialog")).toBeTruthy();
    fireEvent.click(within(problems).getAllByRole("link")[0]!);
    await waitFor(() => expect(router.router.state.location.pathname).toContain(`/entries/${E3}`));
  });

  it("says on the review that it isn't scheduled only as long as that is so", async () => {
    const w = world();
    const host = hostOf(w, (step) => (step === "schedule" ? refused(422, "blocked", "No.") : undefined));
    const dialog = await start(host);
    fireEvent.click(await within(dialog).findByTestId("take-out-leave"));
    expect(await screen.findByText("Request is unscheduled")).toBeTruthy();
    colleague["schedules it for another time"](w);
    act(() => void window.dispatchEvent(new Event("visibilitychange")));
    await waitFor(() => expect(screen.queryByText("Request is unscheduled")).toBeNull());
    expect((await screen.findByTestId("review-says")).textContent).toContain("Publishes");
  });

  it("says that scheduling again will be refused where the person's publishing needs an approval", async () => {
    const dialog = await open(hostOf(world(), undefined, { publishApproval: "this environment needs a person's approval for every publish" }));
    expect((await within(dialog).findByTestId("take-out-approval")).textContent).toContain("must be approved again before they can be scheduled");
  });
});
