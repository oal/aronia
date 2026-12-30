// Someone else takes over while a person types (docs/spec/13-admin.md#edit-leases), with two sessions on one simulated host:
// Ingrid in the admin or in a session of her own, and Anna. No word goes: what Ingrid types from then on is held, put in
// the history and shown as not saved, wherever she types it.
import { PREVIEW_PROTOCOL_VERSION } from "@aronia-cms/preview/protocol";
import { act, cleanup, fireEvent, render, screen, waitFor, within } from "@testing-library/react";
import { RouterProvider } from "@tanstack/react-router";
import type { Editor } from "@tiptap/core";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import type { AuthoringClient } from "@aronia-cms/client/authoring";
import { ADMIN_CLIENT, accessOf, axeViolations, fakeHost, problem, servicesFor, type Answer, type Call, type FakeHost, type Json } from "./harness.js";
import { FakeAdmin, testQueryClient } from "../testing/fakeHost.js";
import { memoryRouter } from "../src/router.js";
import { EditorSession, type Entry } from "../src/editor/session.js";
import { SECOND_PRESS_MS } from "../src/editor/surface/secondPress.js";

const BASE = "/api/authoring/v1";
const PAGE = "0195f3b0-1a2b-7c3d-8e4f-5a6b7c8d9e77";
const PICTURE = "0195f3b0-1a2b-7c3d-8e4f-5a6b7c8d9e78";
const ORIGIN = "https://www.example.com";
const pathOf = (call: Call) => new URL(call.path, "https://cms.example.com").pathname;
type Fields = { [key: string]: Json };

const manifest: Json = {
  types: [
    {
      key: "article",
      name: "Article",
      label: "Article",
      kind: "page",
      localized: false,
      titleField: "heading",
      route: { pattern: "/news/{slug}" },
      fields: [
        { key: "slug", kind: "slug", builtIn: true, required: true, nullable: false },
        { key: "heading", kind: "text", label: "Heading", required: true },
        { key: "summary", kind: "text", label: "Summary", multiLine: true, nullable: true },
        { key: "hero", kind: "asset", label: "Hero", targets: ["image"], nullable: true },
        { key: "body", kind: "richText", label: "Text" },
      ],
    },
    { key: "image", kind: "asset", name: "Image", label: "Image", assetKind: "image", titleField: "alt", fields: [{ key: "alt", kind: "text", label: "Alt text", nullable: true }, { key: "blob", kind: "blob", label: "File" }] },
  ],
  objects: [],
  enums: [],
  labels: {},
};
const doc = (text: string): Json => ({ type: "doc", attrs: { schemaVersion: 1 }, content: [{ type: "paragraph", content: [{ type: "text", text }] }] });
const blob: Json = { sha256: "aa".repeat(32), name: "lake.jpg", mediaType: "image/jpeg", size: 1000, width: 1600, height: 1067, focalPoint: null };

interface Person {
  id: string;
  name: string;
}
const ingrid: Person = { id: "ingrid@example.com", name: "Ingrid Berg" };
const anna: Person = { id: "anna@example.com", name: "Anna Dahl" };
const operations = ["access.mine", "entries.find", "entries.get", "entries.update", "drafts.lease", "drafts.checkpoint", "drafts.list", "entries.versions", "preview.createToken", "schema.get", "sites.list"];

/** One host for both: its drafts, leases and history. Leases are advisory unless `blocking`, as the core's are. */
class Shared {
  blocking = false;
  readonly entries: { [id: string]: { type: string; fields: Fields; revision: number; changed: { [field: string]: number }; updatedAt?: string; /** Who wrote the draft last, and when. */ drafted?: { by: Person; at: string } } } = {
    [PAGE]: { type: "article", fields: { slug: "hello", heading: "Hello", summary: "One.", hero: { id: PICTURE, type: "image" }, body: doc("Body text.") }, revision: 2, changed: {} },
    [PICTURE]: { type: "image", fields: { alt: "A lake", blob }, revision: 2, changed: {} },
  };
  readonly leases: { [id: string]: { by: Person; from: Person | null; since: string } | undefined } = {};
  readonly history: { entry: string; by: string; set: Fields; note?: string; keepalive: boolean }[] = [];
  readonly writes: { entry: string; by: string; set: Fields }[] = [];
  /** Holds back what a read of the page answered. */
  slow: Promise<void> | null = null;
  /** What the core refuses in a version of the draft, by field. */
  readonly refuses = new Set<string>();
  /** Kept under the name of who wrote the draft last, as the next writer's first write keeps it (`asWritten`). */
  readonly versions: { entry: string; by: Person; at: string }[] = [];
  /** A write moves the entry's own time. One in a changeset doesn't. */
  movesEntry = true;
  /** Anna has the entry open in Norwegian: another part, so Ingrid's lease stays hers. */
  inNorwegian = false;
  /** How long Ingrid's requests are on their way, in milliseconds. */
  lag = 0;
  /** How soon a form asks about its lease again, in seconds. */
  renewAfter = 30;

  private leaseOf(id: string): Json {
    const { by, since } = this.leases[id]!;
    return { locale: null, layer: null, actor: { kind: "user", id: by.id, client: ADMIN_CLIENT }, name: by.name, since, expiresAt: "2099-12-01T10:00:00Z" };
  }

  private read(id: string): Json {
    const { type, fields, revision, updatedAt = "2026-11-29T09:00:00Z" } = this.entries[id]!;
    const sys = { site: type === "image" ? null : "main", version: null, revision, status: "changed", title: String(fields["heading"] ?? fields["alt"]), url: type === "image" ? null : "/news/hello", locales: [], createdAt: "2026-11-01T08:00:00Z", updatedAt, publishedAt: "2026-11-02T08:00:00Z", firstPublishedAt: "2026-11-02T08:00:00Z", parent: null, leases: [...(this.leases[id] ? [this.leaseOf(id)] : []), ...(this.inNorwegian ? [{ locale: "nb", layer: null, actor: { kind: "user", id: anna.id, client: ADMIN_CLIENT }, name: anna.name, since: "2026-11-29T09:00:00Z", expiresAt: "2099-12-01T10:00:00Z" }] : [])] };
    return { id, type, locale: null, sys, fields: { ...fields } };
  }

  answer(call: Call, who: Person): Answer {
    const path = pathOf(call);
    if (path === `${BASE}/access`) return { status: 200, body: accessOf({ actor: { kind: "user", id: who.id, name: who.name, client: ADMIN_CLIENT, agent: false }, operations }) };
    if (path === `${BASE}/schema`) return { status: 200, body: { hash: "h", applied: true, appliedHash: "h", manifest } };
    if (path === "/api/query/v1/sites/main/resolve") return { status: 200, body: { kind: "entry", entry: { id: PAGE, type: "article", locale: null, sys: {}, fields: {} }, route: { site: "main", locale: "en", path: "/news/hello" }, breadcrumbs: [], meta: { cacheTags: [] } } };
    if (path === `${BASE}/preview-tokens`)
      return { status: 201, body: { token: { id: "t1", kind: "preview", name: "Preview", display: "arp_abc…", user: null, client: null, agent: false, scopes: [], roles: [], site: "main", createdAt: "2026-12-01T10:00:00Z", expiresAt: "2099-12-01T10:15:00Z", lastUsedAt: null, revokedAt: null }, secret: "arp_abcdefghijklmnop" } };
    const [, id, rest = ""] = new RegExp(`^${BASE}/entries/([^/]+)/?(.*)$`).exec(path) ?? [];
    const entry = id === undefined ? undefined : this.entries[id];
    if (id === undefined || entry === undefined) return undefined;
    const lease = this.leases[id];
    const body = (call.body ?? {}) as { set?: Fields; note?: string; baseRevision?: number; takeOver?: boolean; asWritten?: boolean };
    const actorOf = (by: Person) => ({ kind: "user", id: by.id, client: ADMIN_CLIENT, name: by.name });
    if (rest === "drafts") return { status: 200, body: { entry: id, items: entry.drafted ? [{ changeset: null, locale: null, revision: entry.revision, changedFields: Object.keys(entry.changed), conflicts: 0, updatedBy: actorOf(entry.drafted.by), updatedAt: entry.drafted.at }] : [], changes: [] } };
    if (rest === "versions")
      return { status: 200, body: { items: this.versions.filter((v) => v.entry === id).map((v, n) => ({ id: `v${n}`, number: n + 1, locale: null, kind: "checkpoint", reason: "autosave", note: null, changeset: null, actor: actorOf(v.by), createdAt: v.at, parents: [], current: false })).reverse(), next: null } };
    if (rest === "file") return { status: 200, body: { entry: { id, type: entry.type, locale: null, sys: { title: "A lake" } }, blob, focalPoint: null } };
    if (rest === "events" || rest === "references") return { status: 200, body: { items: [], next: null } };
    if (rest === "leases") {
      if (lease === undefined || lease.by === who || body.takeOver) this.leases[id] = lease?.by === who ? lease : { by: who, from: lease?.by ?? null, since: new Date().toISOString() };
      const now = this.leases[id]!;
      return { status: 200, body: { entry: id, locale: null, changeset: null, held: now.by === who, lease: this.leaseOf(id), takenOver: now.by !== who && now.from === who, renewAfter: this.renewAfter } };
    }
    if (rest === "leases/release") {
      if (lease?.by === who) this.leases[id] = undefined;
      return { status: 200, body: { released: true } };
    }
    if (rest === "checkpoints" && body.asWritten) {
      if (!entry.drafted) return problem(404, "not_found", "draft", "There is no draft.", "");
      this.versions.push({ entry: id, by: entry.drafted.by, at: new Date().toISOString() });
      return { status: 201, body: { versions: [] } };
    }
    if (rest === "checkpoints") {
      if (Object.keys(body.set ?? {}).some((field) => this.refuses.has(field))) return problem(422, "refused", "invalid", "Not this value.", "");
      this.history.push({ entry: id, by: who.name, set: body.set ?? {}, ...(body.note ? { note: body.note } : {}), keepalive: call.keepalive === true });
      return { status: 201, body: { versions: [] } };
    }
    if (call.method !== "PATCH") return { status: 200, body: this.read(id) };
    const set = body.set ?? {};
    if (Object.keys(set).some((field) => (entry.changed[field] ?? 0) > (body.baseRevision ?? 0))) return problem(409, "conflict", "fieldConflict", "Changed since.", "");
    const theirs = lease !== undefined && lease.by !== who;
    if (theirs && this.blocking) return problem(422, "refused", "draftLeased", `${lease.by.name} holds the lease.`, "");
    entry.revision++;
    entry.drafted = { by: who, at: new Date().toISOString() };
    if (this.movesEntry) entry.updatedAt = entry.drafted.at;
    for (const [field, value] of Object.entries(set)) {
      entry.fields[field] = value;
      entry.changed[field] = entry.revision;
    }
    this.writes.push({ entry: id, by: who.name, set });
    // (Only a read names the leases: a write's answer doesn't. It warns of one in another language too, for a shared field.)
    const { sys, ...written } = this.read(id) as { sys: Fields };
    return { status: 200, body: { entry: { ...written, sys: { ...sys, leases: null } }, draft: null, warnings: theirs || this.inNorwegian ? [{ code: "leasedBy", path: null, message: `${anna.name} is editing this.` }] : [] } };
  }

  /** A person's own connection to the host. */
  host(who: Person, gone: (call: Call) => boolean = () => false): FakeHost {
    return fakeHost(async (call) => {
      if (gone(call)) throw new TypeError("Failed to fetch");
      const lag = who === ingrid ? this.lag : 0;
      if (lag > 0) await new Promise((r) => setTimeout(r, lag));
      const answer = this.answer(call, who);
      if (call.method === "GET" && pathOf(call) === `${BASE}/entries/${PAGE}`) await this.slow;
      return answer;
    }, { user: { ...who, email: who.id } });
  }

  api(who: Person, gone?: (call: Call) => boolean): AuthoringClient {
    return servicesFor(this.host(who, gone)).api;
  }

  /** The holder closes the form. */
  async leaves(id = PAGE): Promise<void> {
    await this.api(anna).call("drafts.releaseLease", { entry: id, locale: null, target: "shared" });
  }

  async takeOver(id = PAGE): Promise<void> {
    await this.api(anna).call("drafts.lease", { entry: id, locale: null, target: "shared", takeOver: true });
  }

  async session(who: Person, options: { delay?: number; gone?: (call: Call) => boolean } = {}): Promise<EditorSession> {
    const api = this.api(who, options.gone);
    const entry = (await api.call("entries.get", { entry: PAGE })) as Entry;
    return new EditorSession(api, { entry: PAGE, locale: null, changeset: null }, entry, { delay: options.delay ?? 1e9, me: who.id, takenNote: "Typed after" });
  }
}

/** As `useLeased` says it: someone else has the lease on the form's own part. */
const ownPart = (sys: Entry["sys"]) => (sys.leases ?? []).some((l) => l.locale === null && l.actor.id !== ingrid.id);

describe("a session whose lease someone else took", () => {
  it("holds what is typed in the field it goes on in, puts it in the history once, and sends none of it", async () => {
    const site = new Shared();
    const session = await site.session(ingrid);
    session.set("summary", "One. Two");
    await site.takeOver();
    session.setReadOnly(true, { at: "summary" });
    session.set("summary", "One. Two. Three.");
    session.set("heading", "Not here");
    session.leaveField();
    await vi.waitFor(() => expect(session.inHistory).toBe(true));
    session.set("summary", "Not after leaving it");
    await session.flush();
    await session.keep();
    expect([session.valueAt("summary"), session.valueAt("heading"), session.state]).toEqual(["One. Two. Three.", "Hello", "attention"]);
    expect(site.writes).toEqual([]);
    expect(site.history.at(-1)).toMatchObject({ by: "Ingrid Berg", set: { summary: "One. Two. Three." }, note: "Typed after" });
    expect(site.history.filter((h) => h.set["summary"] === "One. Two. Three.")).toHaveLength(1);
    session.dispose();
  });

  it("keeps the words in their field while the other person saves there, and asks which to keep once it is taken back", async () => {
    const site = new Shared();
    const session = await site.session(ingrid);
    const other = await site.session(anna);
    await site.takeOver();
    session.setReadOnly(true, { at: "summary" });
    session.set("summary", "Ingrid's.");
    await session.flush();
    other.set("summary", "Anna's.");
    await other.flush();
    await session.reread();
    expect([session.valueAt("summary"), session.conflictList()]).toEqual(["Ingrid's.", []]);
    session.setReadOnly(false);
    await session.reread();
    session.retryHeld();
    expect(session.conflictList()).toMatchObject([{ path: "summary", mine: "Ingrid's.", theirs: "Anna's." }]);
    expect(site.entries[PAGE]!.fields["summary"]).toBe("Anna's.");
    session.dispose();
    other.dispose();
  });

  it("says that the words are in the history only when they are", async () => {
    const site = new Shared();
    let gone = false;
    const session = await site.session(ingrid, { gone: () => gone });
    session.setReadOnly(true, { at: "summary" });
    gone = true;
    session.set("summary", "Offline.");
    session.leaveField();
    await session.flush();
    await session.keep();
    expect([session.inHistory, session.valueAt("summary")]).toEqual([false, "Offline."]);
    gone = false;
    // The next read tries again, once the first try has failed.
    await vi.waitFor(async () => {
      await session.reread();
      expect(session.inHistory).toBe(true);
    }, { timeout: 10_000 });
    session.dispose();
  });

  it("writes at the latest a while after the first key, however long the person goes on typing", async () => {
    const site = new Shared();
    const session = await site.session(ingrid, { delay: 60 });
    let text = "One.";
    const typing = setInterval(() => session.set("summary", (text += " more")), 20);
    await vi.waitFor(() => expect(site.writes.length).toBeGreaterThan(0), { timeout: 3000 });
    clearInterval(typing);
    session.dispose();
  });

  it("puts the words in the history as the tab closes, whether or not it knows that someone took over", async () => {
    const site = new Shared();
    site.blocking = true;
    const unaware = await site.session(ingrid);
    await site.takeOver();
    unaware.set("summary", "Just typed.");
    unaware.lastWords();
    void unaware.flushLeaving();
    await vi.waitFor(() => expect(site.history).toMatchObject([{ set: { summary: "Just typed." }, keepalive: true }]));
    unaware.dispose();
    const told = await site.session(ingrid);
    told.setReadOnly(true, { at: "summary" });
    told.set("summary", "Typed on.");
    told.lastWords();
    await told.flushLeaving();
    expect(site.history.slice(1)).toMatchObject([{ set: { summary: "Typed on." }, keepalive: true }]);
    told.dispose();
  });

  it("holds a batch no answer came for, unless a read shows that it landed", async () => {
    for (const lands of [false, true]) {
      const site = new Shared();
      let gone = true;
      const session = await site.session(ingrid);
      const { api } = session as unknown as { api: AuthoringClient };
      const call = api.call.bind(api) as (...args: unknown[]) => Promise<unknown>;
      vi.spyOn(api, "call").mockImplementation((async (...args: unknown[]) => {
        if (args[0] !== "entries.update" || !gone) return call(...args);
        if (lands) await call(...args);
        throw new TypeError("Failed to fetch");
      }) as never);
      session.othersHold = (sys) => (sys.leases ?? []).some((l) => l.actor.id !== ingrid.id);
      session.set("summary", "Typed offline.");
      await session.flush();
      gone = false;
      await site.takeOver();
      session.setReadOnly(true, { at: null });
      await session.flush();
      await vi.waitFor(() => expect(session.unsaved).toBe(!lands));
      await session.retry();
      expect(site.writes).toHaveLength(lands ? 1 : 0);
      expect(session.valueAt("summary")).toBe("Typed offline.");
      if (!lands) await vi.waitFor(() => expect(site.history).toMatchObject([{ set: { summary: "Typed offline." } }]));
      else expect(site.history).toEqual([]);
      session.dispose();
    }
  });

  it("goes on from what landed without an answer, so the person never chooses against their own words", async () => {
    const site = new Shared();
    const session = await site.session(ingrid);
    session.othersHold = (sys) => (sys.leases ?? []).some((l) => l.actor.id !== ingrid.id);
    const { api } = session as unknown as { api: AuthoringClient };
    const call = api.call.bind(api) as (...args: unknown[]) => Promise<unknown>;
    let silent = true;
    vi.spyOn(api, "call").mockImplementation((async (...args: unknown[]) => {
      const answer = await call(...args);
      if (args[0] === "entries.update" && silent) throw new TypeError("Failed to fetch");
      return answer;
    }) as never);
    session.set("summary", "Half.");
    await session.flush();
    silent = false;
    session.set("summary", "Half. And more.");
    await site.takeOver();
    session.setReadOnly(true, { at: "summary" });
    await session.flush();
    expect([session.valueAt("summary"), session.heldAt().length, site.writes.length]).toEqual(["Half. And more.", 1, 1]);
    await site.api(ingrid).call("drafts.lease", { entry: PAGE, locale: null, target: "shared", takeOver: true });
    session.setReadOnly(false);
    await session.reread();
    session.retryHeld();
    await session.flush();
    expect(session.conflictList()).toEqual([]);
    expect(site.entries[PAGE]!.fields["summary"]).toBe("Half. And more.");
    session.dispose();
  });

  it("puts both texts in the history where the person typed on over a conflict", async () => {
    const site = new Shared();
    const session = await site.session(ingrid);
    const other = await site.session(anna);
    other.set("summary", "Anna's.");
    await other.flush();
    session.set("summary", "first");
    await session.flush();
    expect(session.conflictList()).toHaveLength(1);
    session.set("summary", "second");
    await site.takeOver();
    site.refuses.add("summary");
    session.setReadOnly(true, { at: null });
    await session.keep();
    expect(session.inHistory).toBe(false);
    site.refuses.clear();
    session.setReadOnly(false);
    session.setReadOnly(true, { at: null });
    await vi.waitFor(() => expect(session.inHistory).toBe(true));
    expect(site.history.map((h) => h.set["summary"])).toEqual(["first", "second"]);
    session.dispose();
    other.dispose();
  });

  it("keeps every other text when the history refuses one, and says which", async () => {
    const site = new Shared();
    site.refuses.add("heading");
    const session = await site.session(ingrid);
    session.set("summary", "Kept.");
    session.set("heading", "Refused");
    await site.takeOver();
    session.setReadOnly(true, { at: null });
    await vi.waitFor(() => expect(session.notInHistory).toEqual(["heading"]));
    expect(session.inHistory).toBe(false);
    expect(site.history.map((h) => h.set)).toEqual([{ summary: "Kept." }]);
    session.dispose();
  });

  it("sends the words again as the tab closes while they are on their way to the history", async () => {
    const site = new Shared();
    const session = await site.session(ingrid);
    const { api } = session as unknown as { api: AuthoringClient };
    const sent: boolean[] = [];
    vi.spyOn(api, "call").mockImplementation(((operation: string, _input: unknown, options?: { keepalive?: boolean }) => {
      if (operation === "drafts.checkpoint") sent.push(options?.keepalive === true);
      return new Promise(() => undefined);
    }) as never);
    session.setReadOnly(true, { at: "summary" });
    session.set("summary", "On its way.");
    session.leaveField();
    await vi.waitFor(() => expect(sent).toEqual([false]));
    session.lastWords();
    session.lastWords();
    expect(sent).toEqual([false, true]);
    session.dispose();
  });
});

function viewport(width: number, height = 900) {
  (window as unknown as { happyDOM: { setViewport(v: { width: number; height: number }): void } }).happyDOM.setViewport({ width, height });
}
beforeEach(() => viewport(1440));
afterEach(() => {
  cleanup();
  vi.restoreAllMocks();
  sessionStorage.clear();
  localStorage.clear();
});

/** Ingrid (or `who`) has the page open in Edit, with a field open over it. */
async function open(site: Shared, path: string, gone?: (call: Call) => boolean, who = ingrid) {
  const fake = site.host(who, gone);
  render(
    <FakeAdmin services={servicesFor(fake, { previewUrl: `${ORIGIN}/__aronia/preview?path=/#token={token}` })} queries={testQueryClient()}>
      <RouterProvider router={memoryRouter(`/admin/entries/${PAGE}?mode=edit`)} />
    </FakeAdmin>,
  );
  const iframe = await screen.findByTestId<HTMLIFrameElement>("preview-frame");
  const win = { postMessage: vi.fn() };
  Object.defineProperty(iframe, "contentWindow", { configurable: true, get: () => win });
  const say = (data: { type: string; [key: string]: unknown }) =>
    act(() => {
      if (data.type === "aronia:focus") iframe.focus();
      window.dispatchEvent(new MessageEvent("message", { data: { version: PREVIEW_PROTOCOL_VERSION, entry: PAGE, locale: "en", ...data }, origin: ORIGIN, source: win as unknown as Window }));
    });
  await screen.findByTestId("editor-drawer-toggle");
  say({ type: "aronia:ready", path: "/news/hello", features: ["stega", "patch", "edit", "point", "open"] });
  await waitFor(() => expect(win.postMessage.mock.calls.some(([m]) => m.type === "aronia:fields")).toBe(true));
  // The region fills the page, so its field opens in a dialog.
  say({ type: "aronia:focus", path, rect: { x: 0, y: 0, width: 4000, height: 4000 }, open: true });
  const surface = await screen.findByTestId("field-surface");
  await waitFor(() => expect(site.leases[path === "hero" ? PICTURE : PAGE]?.by ?? ingrid).toBe(ingrid));
  return { fake, surface };
}

/** The person goes from the field to the notice's button. */
const leave = (notice: HTMLElement) => act(() => within(notice).getByRole("button", { name: /Take (back|over)/ }).focus());

describe("someone takes over while a field is open over the page", () => {
  it("goes on taking the words, says so in the dialog, and saves them once the person takes it back", { timeout: 15_000 }, async () => {
    const site = new Shared();
    const { surface } = await open(site, "summary");
    const field = within(surface).getByRole<HTMLTextAreaElement>("textbox", { name: /Summary/ });
    act(() => field.focus());
    await waitFor(() => expect(site.leases[PAGE]?.by).toBe(ingrid));
    fireEvent.change(field, { target: { value: "One. Two." } });
    await site.takeOver();
    // Her own write's answer says who has it: she needn't wait for the next renewal.
    const notice = await screen.findByTestId("field-surface-lease", {}, { timeout: 4000 });
    expect(surface.contains(notice)).toBe(true);
    expect(within(notice).getByText("Anna Dahl took over editing")).toBeTruthy();
    expect(field.readOnly).toBe(false);
    fireEvent.change(field, { target: { value: "One. Two. Three." } });
    expect(field.value).toBe("One. Two. Three.");
    expect(within(notice).getByText(/Your last words aren't saved/)).toBeTruthy();
    const copied = vi.fn((_text: string) => Promise.resolve());
    vi.spyOn(navigator.clipboard, "writeText").mockImplementation(copied);
    const copy = within(notice).getByRole("button", { name: "Copy what isn't saved" });
    act(() => copy.focus());
    fireEvent.click(copy);
    expect(copied).toHaveBeenCalledWith("Summary: One. Two. Three.");
    await within(notice).findByText(/They are in History/);
    expect([field.readOnly, field.value]).toEqual([true, "One. Two. Three."]);
    expect(site.history).toMatchObject([{ by: "Ingrid Berg", set: { summary: "One. Two. Three." } }]);
    expect(site.entries[PAGE]!.fields["summary"]).toBe("One. Two.");
    expect(await axeViolations()).toEqual([]);
    fireEvent.click(within(notice).getByRole("button", { name: "Take back" }));
    await waitFor(() => expect(site.entries[PAGE]!.fields["summary"]).toBe("One. Two. Three."));
    await waitFor(() => expect(screen.queryByTestId("field-surface-lease")).toBeNull());
  });

  it("doesn't change under a press on the notice, and discards what was typed last too", async () => {
    const site = new Shared();
    site.renewAfter = 0.1;
    const { surface } = await open(site, "summary");
    const field = within(surface).getByRole<HTMLTextAreaElement>("textbox", { name: /Summary/ });
    act(() => field.focus());
    await waitFor(() => expect(site.leases[PAGE]?.by).toBe(ingrid));
    await site.takeOver();
    const notice = await screen.findByTestId("field-surface-lease");
    fireEvent.change(field, { target: { value: "Not wanted." } });
    const discard = within(notice).getByRole("button", { name: "Discard these changes" });
    // A press this soon after the dialog opened may be a double press's second, which reaches nothing (secondPress.ts).
    await act(() => new Promise((r) => setTimeout(r, SECOND_PRESS_MS)));
    fireEvent.pointerDown(discard);
    act(() => discard.focus());
    await act(() => new Promise((r) => setTimeout(r, 50)));
    expect(field.readOnly).toBe(false);
    fireEvent.pointerUp(discard);
    fireEvent.click(discard);
    await waitFor(() => expect([field.readOnly, field.value]).toEqual([true, site.entries[PAGE]!.fields["summary"]]));
    expect(within(notice).queryByRole("button", { name: "Discard these changes" })).toBeNull();
    expect(site.writes).toEqual([]);
  });

  it("keeps formatted text the same way", async () => {
    const site = new Shared();
    site.renewAfter = 0.1;
    const { surface } = await open(site, "body");
    const dom = await waitFor(() => {
      const found = surface.querySelector<HTMLElement & { editor: Editor }>(".ProseMirror");
      expect(found).not.toBeNull();
      return found!;
    });
    await waitFor(() => expect(site.leases[PAGE]?.by).toBe(ingrid));
    act(() => dom.focus());
    await site.takeOver();
    await screen.findByTestId("field-surface-lease");
    expect(dom.getAttribute("contenteditable")).toBe("true");
    act(() => void dom.editor.commands.insertContentAt(1, "New words. "));
    leave(await screen.findByTestId("field-surface-lease"));
    await waitFor(() => expect(site.history.at(-1)?.set["body"]).toMatchObject({ content: [{ content: [{ text: "New words. Body text." }] }] }));
    await waitFor(() => expect(dom.getAttribute("contenteditable")).toBe("false"));
    expect(dom.textContent).toContain("New words. Body text.");
    expect(site.writes).toEqual([]);
  });

  it("keeps what was typed while there was no connection, when someone took over meanwhile", async () => {
    const site = new Shared();
    site.blocking = true;
    let gone = false;
    const { surface } = await open(site, "summary", () => gone);
    const field = within(surface).getByRole<HTMLTextAreaElement>("textbox", { name: /Summary/ });
    act(() => field.focus());
    await waitFor(() => expect(site.leases[PAGE]?.by).toBe(ingrid));
    gone = true;
    fireEvent.change(field, { target: { value: "Typed offline." } });
    await screen.findByTestId("editor-offline", {}, { timeout: 4000 });
    await site.takeOver();
    const other = await site.session(anna);
    other.set("heading", "Anna's heading");
    await other.flush();
    other.dispose();
    gone = false;
    act(() => void window.dispatchEvent(new Event("online")));
    leave(await screen.findByTestId("field-surface-lease"));
    await waitFor(() => expect(site.history.at(-1)?.set).toEqual({ summary: "Typed offline." }));
    expect(field.value).toBe("Typed offline.");
    expect(site.entries[PAGE]!.fields).toMatchObject({ summary: "One.", heading: "Anna's heading" });
  });

  it("sends offline words to nobody's draft unasked, and Discard drops them for good", { timeout: 15_000 }, async () => {
    for (const discards of [false, true]) {
      const site = new Shared();
      let gone = false;
      const { surface } = await open(site, "summary", () => gone);
      const field = within(surface).getByRole<HTMLTextAreaElement>("textbox", { name: /Summary/ });
      act(() => field.focus());
      await waitFor(() => expect(site.leases[PAGE]?.by).toBe(ingrid));
      gone = true;
      fireEvent.change(field, { target: { value: "Typed offline." } });
      await screen.findByTestId("editor-offline", {}, { timeout: 4000 });
      await site.takeOver();
      gone = false;
      act(() => void window.dispatchEvent(new Event("online")));
      const notice = await screen.findByTestId("field-surface-lease");
      if (discards) {
        fireEvent.click(within(notice).getByRole("button", { name: "Discard these changes" }));
        await waitFor(() => expect(field.value).toBe("One."));
        act(() => void window.dispatchEvent(new Event("online")));
      } else {
        leave(notice);
        await waitFor(() => expect(site.history.at(-1)?.set).toEqual({ summary: "Typed offline." }));
        expect(field.value).toBe("Typed offline.");
      }
      await act(() => new Promise((r) => setTimeout(r, 200)));
      expect(site.writes).toEqual([]);
      expect(site.entries[PAGE]!.fields["summary"]).toBe("One.");
      cleanup();
    }
  });

  it("drops a batch whose write failed on Discard, also when the lease went by a renewal", async () => {
    const site = new Shared();
    site.renewAfter = 0.1;
    let failing = false;
    const { surface } = await open(site, "summary", (call) => failing && call.method === "PATCH");
    const field = within(surface).getByRole<HTMLTextAreaElement>("textbox", { name: /Summary/ });
    act(() => field.focus());
    await waitFor(() => expect(site.leases[PAGE]?.by).toBe(ingrid));
    failing = true;
    fireEvent.change(field, { target: { value: "Not wanted." } });
    await screen.findByTestId("editor-offline", {}, { timeout: 4000 });
    await site.takeOver();
    const notice = await screen.findByTestId("field-surface-lease");
    fireEvent.click(within(notice).getByRole("button", { name: "Discard these changes" }));
    await waitFor(() => expect(field.value).toBe("One."));
    failing = false;
    act(() => void window.dispatchEvent(new Event("online")));
    await act(() => new Promise((r) => setTimeout(r, 300)));
    expect([site.writes, field.value]).toEqual([[], "One."]);
  });

  it("saves the words when the person takes it back while an earlier read is still out", async () => {
    const site = new Shared();
    let failing = false;
    const { fake, surface } = await open(site, "summary", (call) => failing && call.method === "PATCH");
    const field = within(surface).getByRole<HTMLTextAreaElement>("textbox", { name: /Summary/ });
    act(() => field.focus());
    await waitFor(() => expect(site.leases[PAGE]?.by).toBe(ingrid));
    failing = true;
    fireEvent.change(field, { target: { value: "Mine." } });
    await screen.findByTestId("editor-offline", {}, { timeout: 4000 });
    await site.takeOver();
    failing = false;
    let answer = () => {};
    site.slow = new Promise((resolve) => (answer = resolve));
    const reads = () => fake.calls.filter((c) => c.method === "GET" && pathOf(c) === `${BASE}/entries/${PAGE}`).length;
    const before = reads();
    act(() => void window.dispatchEvent(new Event("online")));
    const notice = await screen.findByTestId("field-surface-lease");
    await waitFor(() => expect(reads()).toBeGreaterThan(before));
    fireEvent.click(within(notice).getByRole("button", { name: "Take back" }));
    await waitFor(() => expect(screen.queryByTestId("field-surface-lease")).toBeNull());
    site.slow = null;
    await act(async () => answer());
    await waitFor(() => expect(site.entries[PAGE]!.fields["summary"]).toBe("Mine."));
    await waitFor(() => expect(screen.queryByText(/Someone else is editing this/)).toBeNull());
    expect(field.value).toBe("Mine.");
  });

  it("sends nothing when the other person leaves, until the person takes it back, and is said aloud once", async () => {
    const site = new Shared();
    site.renewAfter = 0.1;
    const { surface } = await open(site, "summary");
    const field = within(surface).getByRole<HTMLTextAreaElement>("textbox", { name: /Summary/ });
    act(() => field.focus());
    await waitFor(() => expect(site.leases[PAGE]?.by).toBe(ingrid));
    await site.takeOver();
    const notice = await screen.findByTestId("field-surface-lease");
    const aloud = within(notice).getByRole("alert").textContent;
    expect(aloud).toContain("Anna Dahl took over editing");
    fireEvent.change(field, { target: { value: "Mine." } });
    leave(notice);
    await within(notice).findByText(/They are in History/);
    expect(within(notice).getByRole("alert").textContent).toBe(aloud);
    await site.leaves();
    await within(notice).findByText("Anna Dahl is no longer editing");
    await act(() => new Promise((r) => setTimeout(r, 400)));
    expect([site.writes, field.value, field.readOnly]).toEqual([[], "Mine.", true]);
    for (const name of ["Copy what isn't saved", "Discard these changes"]) expect(within(notice).getByRole("button", { name })).toBeTruthy();
    fireEvent.click(within(notice).getByRole("button", { name: "Take back" }));
    await waitFor(() => expect(site.entries[PAGE]!.fields["summary"]).toBe("Mine."));
    await waitFor(() => expect(field.readOnly).toBe(false));
  });

  it("names the field the history can't take", async () => {
    const site = new Shared();
    site.renewAfter = 0.1;
    site.refuses.add("heading");
    site.blocking = true;
    const { surface } = await open(site, "summary");
    const field = within(surface).getByRole<HTMLTextAreaElement>("textbox", { name: /Summary/ });
    act(() => field.focus());
    await waitFor(() => expect(site.leases[PAGE]?.by).toBe(ingrid));
    fireEvent.click(screen.getByTestId("editor-drawer-toggle"));
    const heading = await waitFor(() => {
      const found = document.querySelector<HTMLInputElement>('#editor-drawer [data-path="heading"] input');
      expect(found).not.toBeNull();
      return found!;
    });
    await waitFor(() => expect(site.leases[PAGE]?.by).toBe(ingrid));
    fireEvent.change(heading, { target: { value: "Refused" } });
    const summary = document.querySelector<HTMLTextAreaElement>('#editor-drawer [data-path="summary"] textarea')!;
    fireEvent.change(summary, { target: { value: "Kept." } });
    await site.takeOver();
    leave(await screen.findByTestId("lease-taken"));
    await screen.findByText(/not what is in Heading/);
  });

  it("keeps a picture's text, with the notice beside it", async () => {
    const site = new Shared();
    site.renewAfter = 0.1;
    const { surface } = await open(site, "hero");
    const alt = await within(surface).findByRole<HTMLTextAreaElement>("textbox", { name: /picture|see/i });
    act(() => alt.focus());
    await waitFor(() => expect(site.leases[PICTURE]?.by).toBe(ingrid));
    await site.takeOver(PICTURE);
    const notice = await screen.findByTestId("picture-lease");
    expect(alt.readOnly).toBe(false);
    fireEvent.change(alt, { target: { value: "A lake at dawn" } });
    leave(notice);
    await within(notice).findByText(/They are in History/);
    expect([alt.readOnly, alt.value]).toEqual([true, "A lake at dawn"]);
    expect(site.history).toMatchObject([{ entry: PICTURE, set: { alt: "A lake at dawn" } }]);
    expect(site.entries[PICTURE]!.fields["alt"]).toBe("A lake");
  });
});

describe("taking over while the other person's last words are on their way", () => {
  /** Ingrid has the lease and has saved something, and Anna has the same field open. */
  async function both(options: { gone?: () => boolean } = {}) {
    const site = new Shared();
    await site.api(ingrid).call("drafts.lease", { entry: PAGE, locale: null, target: "shared" });
    const writer = await site.session(ingrid, { delay: 1000, ...options });
    writer.othersHold = ownPart;
    writer.set("summary", "First.");
    await writer.flush();
    const { surface } = await open(site, "summary", undefined, anna);
    const field = within(surface).getByRole<HTMLTextAreaElement>("textbox", { name: /Summary/ });
    const take = async () => {
      const notice = await screen.findByTestId("field-surface-lease");
      // A press this soon after the dialog opened may be a double press's second (secondPress.ts).
      await act(() => new Promise((r) => setTimeout(r, SECOND_PRESS_MS)));
      fireEvent.click(within(notice).getByRole("button", { name: "Take over" }));
      return Date.now();
    };
    const mayWrite = () => waitFor(() => expect(field.readOnly).toBe(false), { timeout: 9000 });
    const adds = (words: string) => fireEvent.change(field, { target: { value: `${field.value} ${words}` } });
    return { site, writer, surface, field, take, mayWrite, adds };
  }
  const inDraft = (site: Shared) => site.entries[PAGE]!.fields["summary"];

  it("waits for the words of someone who types as it happens, and has them before the person can write", { timeout: 25_000 }, async () => {
    const { site, writer, field, take, mayWrite, adds } = await both();
    let text = "First.";
    const typing = setInterval(() => writer.set("summary", (text += " more")), 50);
    await take();
    const note = await screen.findByTestId("field-surface-lease-arriving");
    expect(note.textContent).toContain("Ingrid Berg");
    expect(note.getAttribute("role")).toBe("status");
    expect(field.readOnly).toBe(true);
    await waitFor(() => expect(site.leases[PAGE]?.by).toBe(anna));
    await act(() => new Promise((r) => setTimeout(r, 200)));
    clearInterval(typing);
    expect(await axeViolations()).toEqual([]);
    await mayWrite();
    expect(field.value).toBe(text);
    expect(screen.queryByTestId("field-surface-lease-arriving")).toBeNull();
    adds("Anna adds this.");
    await waitFor(() => expect(inDraft(site)).toBe(`${text} Anna adds this.`), { timeout: 4000 });
    expect(screen.queryByTestId("field-conflict")).toBeNull();
    writer.dispose();
  });

  it.each([
    ["in a changeset, whose writes don't move the entry's time", { movesEntry: false, lag: 0 }],
    ["on a slow network, with writes back to back", { movesEntry: true, lag: 700 }],
  ])("waits until the other person's form says that it wrote its last: %s", { timeout: 25_000 }, async (_, { movesEntry, lag }) => {
    const { site, writer, field, take, mayWrite, adds } = await both();
    site.movesEntry = movesEntry;
    site.lag = lag;
    let text = "First.";
    // They go on typing, whoever has the lease: their own form hears of that later still.
    const typing = setInterval(() => writer.set("summary", (text += " more")), 50);
    await take();
    await screen.findByTestId("field-surface-lease-arriving");
    await mayWrite();
    clearInterval(typing);
    expect(site.versions.map((v) => v.by)).toEqual([ingrid]);
    // All that reached the draft is in the field, and no more comes while the person writes.
    const had = site.writes.length;
    expect(field.value).toBe(inDraft(site));
    expect(field.value).toContain("more");
    adds("Anna adds this.");
    await waitFor(() => expect(site.writes.at(-1)).toMatchObject({ by: "Anna Dahl" }), { timeout: 4000 });
    expect(site.writes).toHaveLength(had + 1);
    expect(screen.queryByTestId("field-conflict")).toBeNull();
    writer.dispose();
  });

  it("doesn't wait where the host refuses writes for the lease: nothing of theirs can come", { timeout: 25_000 }, async () => {
    const site = new Shared();
    site.blocking = true;
    const { surface } = await open(site, "summary");
    const field = within(surface).getByRole<HTMLTextAreaElement>("textbox", { name: /Summary/ });
    await waitFor(() => expect(site.leases[PAGE]?.by).toBe(ingrid));
    await site.takeOver();
    // Her write is refused, which says how this host takes leases.
    act(() => field.focus());
    fireEvent.change(field, { target: { value: "One. Two." } });
    const notice = await screen.findByTestId("field-surface-lease", {}, { timeout: 4000 });
    let waited = false;
    const watch = new MutationObserver(() => (waited ||= screen.queryByTestId("field-surface-lease-arriving") !== null));
    watch.observe(document.body, { childList: true, subtree: true });
    await act(() => new Promise((r) => setTimeout(r, SECOND_PRESS_MS)));
    fireEvent.click(within(notice).getByRole("button", { name: "Take back" }));
    await waitFor(() => expect(site.entries[PAGE]!.fields["summary"]).toBe("One. Two."), { timeout: 4000 });
    watch.disconnect();
    expect(waited).toBe(false);
  });

  it("[timing] waits a moment only when the other person has paused", { timeout: 25_000 }, async () => {
    const { site, writer, take, mayWrite, adds } = await both();
    const entry = site.entries[PAGE]!;
    entry.updatedAt = entry.drafted!.at = new Date(Date.now() - 60_000).toISOString();
    const at = await take();
    await mayWrite();
    expect(Date.now() - at).toBeLessThan(3000);
    adds("Anna adds this.");
    await waitFor(() => expect(inDraft(site)).toBe("First. Anna adds this."), { timeout: 4000 });
    writer.dispose();
  });

  it("ends the wait when nothing answers the takeover, and offers it again", { timeout: 25_000 }, async () => {
    const site = new Shared();
    await site.api(ingrid).call("drafts.lease", { entry: PAGE, locale: null, target: "shared" });
    const answer = site.answer.bind(site);
    vi.spyOn(site, "answer").mockImplementation((call, who) =>
      (call.body as { takeOver?: boolean } | undefined)?.takeOver ? (new Promise(() => undefined) as never) : answer(call, who),
    );
    const { surface } = await open(site, "summary", undefined, anna);
    const notice = await screen.findByTestId("field-surface-lease");
    await act(() => new Promise((r) => setTimeout(r, SECOND_PRESS_MS)));
    fireEvent.click(within(notice).getByRole("button", { name: "Take over" }));
    await screen.findByTestId("field-surface-lease-arriving");
    await within(surface).findByRole("button", { name: "Take over" }, { timeout: 10_000 });
    expect(within(surface).getByRole<HTMLTextAreaElement>("textbox", { name: /Summary/ }).readOnly).toBe(true);
  });

  it("lets the person write after a bounded time when the other one is offline, and loses nothing once they are back", { timeout: 25_000 }, async () => {
    let gone = false;
    const { site, writer, field, take, mayWrite, adds } = await both({ gone: () => gone });
    gone = true;
    writer.set("summary", "First. Ingrid offline.");
    await take();
    await screen.findByTestId("field-surface-lease-arriving");
    await mayWrite();
    adds("Anna adds this.");
    await waitFor(() => expect(inDraft(site)).toBe("First. Anna adds this."), { timeout: 4000 });
    gone = false;
    await writer.retry();
    await writer.flush();
    expect(inDraft(site)).toBe("First. Anna adds this.");
    expect(field.value).toBe("First. Anna adds this.");
    // Hers are still in her form, for her to choose.
    expect([writer.unsaved, writer.valueAt("summary")]).toEqual([true, "First. Ingrid offline."]);
    writer.dispose();
  });

  it("leaves what the person types in its field when words come later still, with the choice beside it", { timeout: 25_000 }, async () => {
    const { site, writer, surface, field, take, mayWrite, adds } = await both();
    await take();
    await mayWrite();
    act(() => field.focus());
    adds("Anna adds this.");
    writer.set("summary", "First. Ingrid was late.");
    await writer.flush();
    const conflict = await within(surface).findByTestId("field-conflict", {}, { timeout: 4000 });
    expect(conflict.dataset["beside"]).toBeDefined();
    expect(conflict.textContent).toContain("Ingrid was late.");
    expect(field.value).toBe("First. Anna adds this.");
    // What they go on typing is in their side of the choice.
    adds("And this.");
    expect(field.value).toBe("First. Anna adds this. And this.");
    await waitFor(() => expect(conflict.textContent).toContain("And this."));
    fireEvent.click(within(conflict).getByRole("button", { name: "Keep mine" }));
    await waitFor(() => expect(inDraft(site)).toBe("First. Anna adds this. And this."), { timeout: 4000 });
    writer.dispose();
  });
});

describe("when the form writes", () => {
  it("goes on saving beside a colleague in another language, and adds nothing to the history for them", async () => {
    const site = new Shared();
    site.inNorwegian = true;
    const session = await site.session(ingrid, { delay: 1000 });
    session.othersHold = ownPart;
    session.set("heading", "Shared");
    await session.flush();
    await new Promise((r) => setTimeout(r, 50));
    session.set("summary", "Typed after.");
    expect(await session.saved()).toBe(true);
    expect(site.writes.map((w) => w.set)).toEqual([{ heading: "Shared" }, { summary: "Typed after." }]);
    await new Promise((r) => setTimeout(r, 50));
    // Autosave isn't held back either.
    session.set("summary", "Typed later.");
    await vi.waitFor(() => expect(site.writes).toHaveLength(3), { timeout: 3000 });
    expect(site.versions).toEqual([]);
    session.dispose();
  });

  it.each([
    ["leaving a field", (s: EditorSession) => s.flush()],
    ["leaving the page", (s: EditorSession) => s.saved()],
    ["hiding the tab", (s: EditorSession) => s.flushLeaving()],
  ])("sends at once on %s, also while it leaves the draft to whoever took over", async (_, leave) => {
    const site = new Shared();
    await site.api(ingrid).call("drafts.lease", { entry: PAGE, locale: null, target: "shared" });
    const session = await site.session(ingrid, { delay: 1000 });
    session.othersHold = ownPart;
    await site.takeOver();
    session.set("heading", "Mine");
    await session.flush();
    await vi.waitFor(() => expect(site.versions).toHaveLength(1));
    session.set("summary", "Last.");
    await leave(session);
    expect(site.writes.at(-1)?.set).toEqual({ summary: "Last." });
    expect(session.unsaved).toBe(false);
    session.dispose();
  });

  it("[timing] sends the first words after a pause soon, and then no write for each key", async () => {
    const site = new Shared();
    const session = await site.session(ingrid, { delay: 200 });
    const start = Date.now();
    let first = 0;
    let text = "One.";
    while (Date.now() - start < 900) {
      session.set("summary", (text += " more"));
      await new Promise((r) => setTimeout(r, 20));
      if (first === 0 && site.writes.length > 0) first = Date.now() - start;
    }
    expect(first).toBeLessThan(200);
    // One at once, and one each 5 × 200 ms while the typing goes on.
    expect(site.writes).toHaveLength(1);
    await vi.waitFor(() => expect(site.entries[PAGE]!.fields["summary"]).toBe(text), { timeout: 3000 });
    session.dispose();
  });
});
