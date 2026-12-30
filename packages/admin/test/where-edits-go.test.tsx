// Where edits go once approval is asked for (docs/spec/13-admin.md#where-edits-go): the person is back in the shared draft, a
// page that wasn't sent never joins what was by being opened and typed in, and a page whose changes wait or are scheduled says so.
import { cleanup, fireEvent, screen, waitFor, within } from "@testing-library/react";
import { afterEach, beforeEach, describe, expect, it } from "vitest";
import { ADMIN_CLIENT, accessOf, axeViolations, fakeHost, renderAt, type Call, type Json } from "./harness.js";

const BASE = "/api/authoring/v1";
const SENT = "0195f3b0-1a2b-7c3d-8e4f-5a6b7c8d9e10";
const INSIDE = "0195f3b0-1a2b-7c3d-8e4f-5a6b7c8d9e01";
const OUTSIDE = "0195f3b0-1a2b-7c3d-8e4f-5a6b7c8d9e02";
const NAMES: { [id: string]: string } = { [INSIDE]: "Opening hours", [OUTSIDE]: "Careers" };
const KEY = "aronia:working-in";
const operations = ["access.mine", "entries.find", "entries.get", "entries.update", "entries.create", "drafts.lease", "drafts.list", "schema.get", "sites.list", "changesets.get", "changesets.list", "changesets.create", "changesets.addEntry", "changesets.requestReview"];
const manifest: Json = { types: [{ key: "note", name: "Note", label: "Note", kind: "entry", titleField: "heading", fields: [{ key: "heading", kind: "text", label: "Heading" }] }], objects: [], enums: [], labels: {} };

type State = "open" | "in_review" | "approved" | "scheduled" | "published";
interface Options {
  state?: State;
  returned?: boolean;
  live?: boolean;
  may?: string[];
}

function host({ state = "in_review", returned = false, live = true, may = operations}: Options = {}) {
  const now = { state, returned, entries: [INSIDE], asked: state !== "open" || returned };
  const me: Json = { kind: "user", id: "ola@example.com", client: ADMIN_CLIENT, name: "Ola Nordmann" };
  const kari: Json = { kind: "user", id: "kari@example.com", client: ADMIN_CLIENT, name: "Kari Nordmann" };
  const view = (): Json => ({
    id: SENT, title: "Summer news", description: null, kind: "standard", state: now.state, owner: me, publishAt: now.state === "scheduled" ? "2030-12-02T08:00:00Z" : null, version: 1, contentHash: "h",
    createdAt: "2026-11-01T08:00:00Z", updatedAt: "2026-12-01T09:00:00Z", publishedAt: null, reviewRequestedAt: now.asked ? "2026-12-01T09:00:00Z" : null, failure: null, conflicts: 0,
    entries: now.entries.map((id) => ({ id, type: "note", title: NAMES[id]!, created: false, parts: [{ locale: null, revision: 2, changedFields: ["heading"], conflicts: [] }], changes: [] })),
    review: { requested: now.asked ? { by: me, at: "2026-12-01T09:00:00Z", contentHash: "h", comment: null } : null, approvals: [], rejected: now.returned ? { by: kari, at: "2026-12-02T09:00:00Z", contentHash: "h", comment: "Shorter." } : null, approved: false, approvalStale: false, approvalPath: "", history: [], authors: [] },
  });
  const saved: { entry: string; layer: string | null }[] = [];
  const entry = (id: string, layer: string | null): Json => ({
    id, type: "note", locale: null,
    sys: { site: "main", version: null, revision: 2, status: layer === null && live ? "published" : "changed", title: NAMES[id] ?? "New", url: null, locales: [], createdAt: "2026-11-01T08:00:00Z", updatedAt: "2026-11-29T09:00:00Z", publishedAt: live ? "2026-11-01T08:00:00Z" : null, firstPublishedAt: null, parent: null, leases: [] },
    fields: { heading: NAMES[id] ?? "New" },
  });
  const fake = fakeHost((call: Call) => {
    const url = new URL(call.path, "https://cms.example.com");
    const path = url.pathname.slice(BASE.length);
    if (path === "/access") return { status: 200, body: accessOf({ operations: may, approve: false, publishDirectly: false }) };
    if (path === "/schema") return { status: 200, body: { hash: "h", applied: true, appliedHash: "h", manifest } };
    if (path === `/changesets/${SENT}/request-review`) {
      Object.assign(now, { state: "in_review", returned: false, asked: true });
      return { status: 200, body: view() };
    }
    if (path === `/changesets/${SENT}`) return { status: 200, body: view() };
    const [, id = "", rest = ""] = /^\/entries\/([^/]+)(?:\/(.*))?$/.exec(path) ?? [];
    if (id === "" || NAMES[id] === undefined) return undefined;
    if (rest === "drafts") {
      const open = now.entries.includes(id) && now.state !== "published";
      return { status: 200, body: { entry: id, items: open ? [{ changeset: { id: SENT, title: "Summer news", kind: "standard", state: now.state, owner: me }, locale: null, revision: 2, changedFields: ["heading"], conflicts: 0, updatedBy: me, updatedAt: "2026-12-01T09:00:00Z" }] : [] } };
    }
    if (rest === "leases") return { status: 200, body: { entry: id, locale: null, changeset: null, held: true, lease: null, takenOver: false, renewAfter: 30 } };
    if (rest !== "") return undefined;
    if (call.method === "PATCH") {
      const layer = (call.body as { changeset?: string }).changeset ?? null;
      saved.push({ entry: id, layer });
      if (layer !== null && !now.entries.includes(id)) now.entries.push(id);
      return { status: 200, body: { entry: entry(id, layer), warnings: [] } };
    }
    return { status: 200, body: entry(id, url.searchParams.get("changeset")) };
  });
  return { fake, now, saved };
}

const heading = () => screen.findByRole<HTMLInputElement>("textbox", { name: /Heading/ });
const layerOf = (router: ReturnType<typeof renderAt>["router"]) => (router.state.location.search as { changeset?: string }).changeset;

beforeEach(() => sessionStorage.clear());
afterEach(cleanup);

describe("a changeset that was sent for approval", () => {
  for (const [name, options] of [["waits", { state: "in_review" }], ["is approved", { state: "approved" }], ["is scheduled", { state: "scheduled" }], ["was sent back", { state: "open", returned: true }]] as const) {
    it(`never gets a page the person opens and types in while it ${name}`, async () => {
      sessionStorage.setItem(KEY, SENT);
      const { fake, saved, now } = host(options);
      const { router } = renderAt(`/admin/entries/${OUTSIDE}?mode=edit`, fake);
      const left = await screen.findByTestId("working-left");
      expect(within(left).getByRole("link").getAttribute("href")).toContain(`/changesets/${SENT}`);
      expect(left.textContent).toContain("What you write next goes to the shared draft");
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

  it("goes back to the shared draft, where the page says that its changes wait, with the way in", async () => {
    const { fake } = host({ state: "open" });
    const { router } = renderAt(`/admin/entries/${INSIDE}?changeset=${SENT}&mode=edit`, fake);
    await heading();
    await ask();
    const note = await screen.findByTestId("sent-note");
    expect(note.textContent).toContain("Your changes to Opening hours are waiting for approval.");
    expect(layerOf(router)).toBeUndefined();
    expect(sessionStorage.getItem(KEY)).toBeNull();
    await waitFor(() => expect(screen.queryByTestId("working-left")).toBeNull());
    expect(within(note).getByRole("link", { name: "Summer news" }).getAttribute("href")).toContain(`/changesets/${SENT}`);
    fireEvent.click(within(note).getByTestId("sent-go-on"));
    await screen.findByTestId("approval-note");
    expect(layerOf(router)).toBe(SENT);
  });

  it("shows the changeset for a page that was never on the site", async () => {
    const { fake } = host({ state: "open", live: false });
    const { router } = renderAt(`/admin/entries/${INSIDE}?changeset=${SENT}&mode=edit`, fake);
    await heading();
    await ask();
    await waitFor(() => expect(router.state.location.pathname).toContain(`/changesets/${SENT}`));
    expect((await screen.findByTestId("working-left")).textContent).toContain("Summer news is waiting for approval.");
    expect(sessionStorage.getItem(KEY)).toBeNull();
  });
});

describe("a page whose changes are in a changeset", () => {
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
