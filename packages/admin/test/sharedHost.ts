// One simulated host for two people at one entry: its drafts, leases, claims, history and live stream. For the tests of what happens
// when they meet (taken-over.test.tsx, claims.test.tsx).
import type { AuthoringClient } from "@aronia-cms/client/authoring";
import { ADMIN_CLIENT, accessOf, fakeHost, problem, servicesFor, type Answer, type Call, type FakeHost, type Json } from "./harness.js";
import type { TurnStep } from "../testing/fakeHost.js";
import { EditorSession, type Entry } from "../src/editor/session.js";

export const BASE = "/api/authoring/v1";
export const PAGE = "0195f3b0-1a2b-7c3d-8e4f-5a6b7c8d9e77";
export const PICTURE = "0195f3b0-1a2b-7c3d-8e4f-5a6b7c8d9e78";
export const pathOf = (call: Call) => new URL(call.path, "https://cms.example.com").pathname;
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
        { key: "thumb", kind: "asset", label: "Thumbnail", targets: ["image"], nullable: true },
        { key: "body", kind: "richText", label: "Text" },
      ],
    },
    { key: "image", kind: "asset", name: "Image", label: "Image", assetKind: "image", titleField: "alt", fields: [{ key: "alt", kind: "text", label: "Alt text", nullable: true }, { key: "blob", kind: "blob", label: "File" }] },
  ],
  objects: [],
  enums: [],
  labels: {},
};
export const doc = (text: string): Json => ({ type: "doc", attrs: { schemaVersion: 1 }, content: [{ type: "paragraph", content: [{ type: "text", text }] }] });
const blob: Json = { sha256: "aa".repeat(32), name: "lake.jpg", mediaType: "image/jpeg", size: 1000, width: 1600, height: 1067, focalPoint: null };

export interface Person {
  id: string;
  name: string;
}
export const ingrid: Person = { id: "ingrid@example.com", name: "Ingrid Berg" };
export const anna: Person = { id: "anna@example.com", name: "Anna Dahl" };
export const operations = ["access.mine", "entries.find", "entries.get", "entries.update", "drafts.lease", "drafts.checkpoint", "drafts.list", "entries.versions", "preview.createToken", "schema.get", "sites.list", "live.stream", "presence.list", "presence.report"];

/** One host for both: its drafts, leases and history. Leases are advisory unless `blocking`, as the core's are. */
export class Shared {
  blocking = false;
  /** Whether the forms have the live stream. */
  live = true;
  /** Whether the person may publish entries directly. */
  publish = false;
  readonly entries: { [id: string]: { type: string; fields: Fields; revision: number; changed: { [field: string]: number }; updatedAt?: string; /** What a read says of its status, "changed" unless named. */ status?: string; /** Who wrote the draft last, and when. */ drafted?: { by: Person; at: string } } } = {
    [PAGE]: { type: "article", fields: { slug: "hello", heading: "Hello", summary: "One.", hero: { id: PICTURE, type: "image" }, body: doc("Body text.") }, revision: 2, changed: {} },
    [PICTURE]: { type: "image", fields: { alt: "A lake", blob }, revision: 2, changed: {} },
  };
  readonly leases: { [id: string]: { by: Person; from: Person | null; since: string } | undefined } = {};
  /** The fields claimed one by one, beside the leases on all of it. */
  readonly claims: { [id: string]: { [field: string]: { by: Person; from: Person | null; since: string } } } = {};
  /** The open streams, and what says that something came. */
  private readonly streams = new Set<{ who: Person; steps: TurnStep[]; next: () => void }>();
  /** Who has the page open, as the forms report it. */
  readonly present = new Map<string, Person>();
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

  private stream(who: Person): readonly TurnStep[] {
    const steps: TurnStep[] = [];
    const stream = { who, steps, next: () => {} };
    this.streams.add(stream);
    this.say(stream, "ready", { changed: false });
    return steps;
  }

  private say(stream: { steps: TurnStep[]; next: () => void }, event: string, data: Json): void {
    stream.steps.push({ event, data }, { wait: new Promise<void>((resolve) => (stream.next = resolve)) });
  }

  /** Tells every open stream. */
  tell(event: string, data: Json): void {
    for (const stream of this.streams) {
      const { next } = stream;
      this.say(stream, event, data);
      next();
    }
  }

  private held(id: string, field: string | null, by: Person, since: string): Json {
    return { locale: null, layer: null, field, actor: { kind: "user", id: by.id, client: ADMIN_CLIENT }, name: by.name, since, expiresAt: "2099-12-01T10:00:00Z" };
  }

  private claimsOf(id: string): Json[] {
    return Object.entries(this.claims[id] ?? {}).map(([field, c]) => this.held(id, field, c.by, c.since));
  }

  /** drafts.lease on one field or, without one, on the whole. */
  private take(id: string, field: string | null, who: Person, takeOver: boolean): Json {
    const claims = (this.claims[id] ??= {});
    const whole = this.leases[id];
    const now = new Date().toISOString();
    const theirs = Object.entries(claims).filter(([at, c]) => c.by !== who && (field === null || at === field));
    const conflicts = [...(whole !== undefined && whole.by !== who ? [{ field: null, ...whole }] : []), ...theirs.map(([at, c]) => ({ field: at, ...c }))];
    const said = { entry: id, locale: null, changeset: null, field, renewAfter: this.renewAfter };
    if (conflicts.length > 0 && !takeOver) {
      const views = conflicts.map((c) => this.held(id, c.field, c.by, c.since));
      return { ...said, held: false, lease: views[0]!, others: views, takenOver: conflicts.some((c) => c.from === who) };
    }
    if (conflicts.length > 0) {
      if (whole?.by !== who) this.leases[id] = undefined;
      for (const [at] of theirs) delete claims[at];
    }
    const own = field === null ? this.leases[id] : claims[field];
    const fresh = own ?? { by: who, from: conflicts[0]?.by ?? null, since: now };
    // (A lease replaces the holder's own that it overlaps.)
    if (own === undefined && field !== null && whole?.by === who) this.leases[id] = undefined;
    if (own === undefined && field === null) for (const [at, c] of Object.entries(claims)) if (c.by === who) delete claims[at];
    if (field === null) this.leases[id] = fresh;
    else claims[field] = fresh;
    if (own === undefined) this.tell("claim", { entry: id, locale: null, changeset: null, field });
    return { ...said, held: true, lease: this.held(id, field, who, fresh.since), others: [], takenOver: false };
  }

  private leaseOf(id: string): Json {
    const { by, since } = this.leases[id]!;
    return { locale: null, layer: null, field: null, actor: { kind: "user", id: by.id, client: ADMIN_CLIENT }, name: by.name, since, expiresAt: "2099-12-01T10:00:00Z" };
  }

  private read(id: string): Json {
    const { type, fields, revision, updatedAt = "2026-11-29T09:00:00Z", status = "changed" } = this.entries[id]!;
    const sys = { site: type === "image" ? null : "main", version: null, revision, status, title: String(fields["heading"] ?? fields["alt"]), url: type === "image" ? null : "/news/hello", locales: [], createdAt: "2026-11-01T08:00:00Z", updatedAt, publishedAt: "2026-11-02T08:00:00Z", firstPublishedAt: "2026-11-02T08:00:00Z", parent: null, leases: [...(this.leases[id] ? [this.leaseOf(id)] : []), ...this.claimsOf(id), ...(this.inNorwegian ? [{ locale: "nb", layer: null, field: null, actor: { kind: "user", id: anna.id, client: ADMIN_CLIENT }, name: anna.name, since: "2026-11-29T09:00:00Z", expiresAt: "2099-12-01T10:00:00Z" }] : [])] };
    return { id, type, locale: null, sys, fields: { ...fields } };
  }

  answer(call: Call, who: Person): Answer {
    const path = pathOf(call);
    if (path === `${BASE}/access`) {
      const ops = [...operations, ...(this.publish ? ["entries.publish"] : [])];
      return { status: 200, body: accessOf({ actor: { kind: "user", id: who.id, name: who.name, client: ADMIN_CLIENT, agent: false }, operations: this.live ? ops : ops.filter((o) => o !== "live.stream") }) };
    }
    if (path === `${BASE}/live`) return { status: 200, events: this.stream(who) };
    if (path === `${BASE}/presence`) return { status: 200, body: { items: [...this.present.values()].map((p) => ({ entry: PAGE, locale: null, changeset: null, actor: { kind: "user", id: p.id, client: ADMIN_CLIENT }, agent: false, name: p.name, since: "2026-11-29T09:00:00Z", expiresAt: "2099-12-01T10:00:00Z" })), more: false } };
    if (path === `${BASE}/schema`) return { status: 200, body: { hash: "h", applied: true, appliedHash: "h", manifest } };
    if (path === "/api/query/v1/sites/main/resolve") return { status: 200, body: { kind: "entry", entry: { id: PAGE, type: "article", locale: null, sys: {}, fields: {} }, route: { site: "main", locale: "en", path: "/news/hello" }, breadcrumbs: [], meta: { cacheTags: [] } } };
    if (path === `${BASE}/preview-tokens`)
      return { status: 201, body: { token: { id: "t1", kind: "preview", name: "Preview", display: "arp_abc…", user: null, client: null, agent: false, scopes: [], roles: [], site: "main", createdAt: "2026-12-01T10:00:00Z", expiresAt: "2099-12-01T10:15:00Z", lastUsedAt: null, revokedAt: null }, secret: "arp_abcdefghijklmnop" } };
    const [, id, rest = ""] = new RegExp(`^${BASE}/entries/([^/]+)/?(.*)$`).exec(path) ?? [];
    const entry = id === undefined ? undefined : this.entries[id];
    if (id === undefined || entry === undefined) return undefined;
    const lease = this.leases[id];
    const body = (call.body ?? {}) as { set?: Fields; note?: string; baseRevision?: number; takeOver?: boolean; field?: string; asWritten?: boolean };
    const actorOf = (by: Person) => ({ kind: "user", id: by.id, client: ADMIN_CLIENT, name: by.name });
    if (rest === "drafts") return { status: 200, body: { entry: id, items: entry.drafted ? [{ changeset: null, locale: null, revision: entry.revision, changedFields: Object.keys(entry.changed), conflicts: 0, updatedBy: actorOf(entry.drafted.by), updatedAt: entry.drafted.at }] : [], changes: [] } };
    if (rest === "versions")
      return { status: 200, body: { items: this.versions.filter((v) => v.entry === id).map((v, n) => ({ id: `v${n}`, number: n + 1, locale: null, kind: "checkpoint", reason: "autosave", note: null, changeset: null, actor: actorOf(v.by), createdAt: v.at, parents: [], current: false })).reverse(), next: null } };
    if (rest === "file") return { status: 200, body: { entry: { id, type: entry.type, locale: null, sys: { title: "A lake" } }, blob, focalPoint: null } };
    if (rest === "events" || rest === "references") return { status: 200, body: { items: [], next: null } };
    if (rest === "leases") return { status: 200, body: this.take(id, body.field ?? null, who, body.takeOver === true) };
    if (rest === "leases/release") {
      const claims = this.claims[id] ?? {};
      const field = body.field ?? null;
      const released = field === null ? lease?.by === who : claims[field]?.by === who;
      if (released && field === null) this.leases[id] = undefined;
      if (released && field !== null) delete claims[field];
      if (released) this.tell("claim", { entry: id, locale: null, changeset: null, field });
      return { status: 200, body: { entry: id, locale: null, changeset: null, field, released } };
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
    const claimed = Object.keys(set).map((field) => this.claims[id]?.[field]).find((c) => c !== undefined && c.by !== who);
    const holder = lease !== undefined && lease.by !== who ? lease : claimed;
    const theirs = holder !== undefined;
    if (theirs && this.blocking) return problem(422, "refused", "draftLeased", `${holder.by.name} holds the lease.`, "");
    entry.revision++;
    entry.drafted = { by: who, at: new Date().toISOString() };
    if (this.movesEntry) entry.updatedAt = entry.drafted.at;
    for (const [field, value] of Object.entries(set)) {
      entry.fields[field] = value;
      entry.changed[field] = entry.revision;
    }
    this.writes.push({ entry: id, by: who.name, set });
    this.tell("change", { id: entry.revision, type: "entry.draftSaved", entry: id, locale: null, fields: Object.keys(set), actor: actorOf(who), changeset: null, at: entry.drafted.at });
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

  /** Anna takes one field over. */
  async takesField(field: string, id = PAGE): Promise<void> {
    await this.api(anna).call("drafts.lease", { entry: id, locale: null, target: "shared", field, takeOver: true });
  }

  /** Anna takes all of it over, as an API client does. */
  async takeOver(id = PAGE): Promise<void> {
    await this.api(anna).call("drafts.lease", { entry: id, locale: null, target: "shared", takeOver: true });
  }

  async session(who: Person, options: { delay?: number; gone?: (call: Call) => boolean } = {}): Promise<EditorSession> {
    const api = this.api(who, options.gone);
    const entry = (await api.call("entries.get", { entry: PAGE })) as Entry;
    return new EditorSession(api, { entry: PAGE, locale: null, changeset: null }, entry, { delay: options.delay ?? 1e9, me: who.id, takenNote: "Typed after" });
  }
}
