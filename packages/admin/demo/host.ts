// The demonstration's host: the fake host's Handler (testing/fakeHost.tsx) over content kept in memory, so the real
// admin runs on it with nothing behind it. This file answers the article "A weekend in Bergen" and its changesets
// (editing with autosave and activity, history, diffs, checkpoints, restore, the preview token, review requests,
// approval, rejection and publishing). The other sections answer from their own in-memory hosts beside this one:
// assets and the author in extra-entries.ts, People in people.ts, Settings in settings.ts and System in system.ts.
// Approving needs no step-up here (the host simply accepts it): this is a demonstration, not a place to learn the
// rules from. Everything resets when the page loads again. Never imported by the app.
import type { JsonValue } from "@aronia-cms/client";
import { canonical, type JsonObject } from "../src/model/diff.js";
import { applyAsPatch, type Change, type ListOp } from "../src/model/patch.js";
import { commentOf, commentOperations, commentsHost, replyOf, type FakeComment } from "../testing/commentsHost.js";
import { leaseAnswer, leaseOf, presentAt, withOthers } from "../testing/live.js";
import { accessOf, hasWords, type Answer, type Call, type Handler, type Json } from "../testing/fakeHost.js";
import { claude, claudeNb, ids, ingrid, manifest, nora, publishedEn, SITE, springIssueEn, urlOf, type Actor, type Fields } from "./content.js";
import { createExtraEntries } from "./extra-entries.js";
import { createPeopleHost, demoRoles } from "./people.js";
import { createSettingsHost, type SettingsState } from "./settings.js";
import { createDemoStatistics, statisticsOperations } from "./statistics.js";
import { createSystemHost } from "./system.js";

/** The layer a published-only preview token names (M24): what is published now, no drafts. */
const PUBLISHED_ONLY = "published";

const BASE = "/api/authoring/v1";
const SHARED = "shared";
const LOCALES = ["en", "nb"] as const;

/** A layer: "shared" (the shared drafts) or a changeset's id. */
export type Layer = string;

interface Version {
  id: string;
  number: number;
  locale: string;
  kind: "published" | "checkpoint";
  reason: string | null;
  note: string | null;
  changeset: string | null;
  actor: Actor;
  createdAt: string;
  current: boolean;
  fields: Fields;
}

interface Step {
  kind: "requested" | "approved" | "rejected";
  by: Actor;
  at: string;
  comment: string | null;
}

interface ChangesetState {
  id: string;
  title: string;
  description: string | null;
  kind: "named" | "agent";
  state: string;
  owner: Actor;
  createdAt: string;
  updatedAt: string;
  publishedAt: string | null;
  publishAt?: string | null;
  version: number;
  steps: Step[];
}

interface Event {
  id: string;
  type: string;
  changeset: string | null;
  actor: Actor;
  at: string;
  payload: { [key: string]: Json };
}

/** What the preview page shows: the article's fields in a layer and locale, or null where it has no variant. */
export interface DemoStore {
  preview(layer: Layer, locale: string): Fields | null;
  /** Calls `listener` after every write; returns the unsubscribe. */
  subscribe(listener: () => void): () => void;
}

const ago = (minutes: number): string => new Date(Date.now() - minutes * 60_000).toISOString();
const inHours = (hours: number): string => new Date(Date.now() + hours * 3_600_000).toISOString();
const now = (): string => new Date().toISOString();

const assetIds = {
  bergen: "0195f3b0-0000-7000-8000-00000000a1a1",
  bryggen: "0195f3b0-0000-7000-8000-00000000a1a2",
  floyen: "0195f3b0-0000-7000-8000-00000000a1a3",
  guide: "0195f3b0-0000-7000-8000-00000000a1a4",
} as const;

const blob = (sha: string, name: string, mediaType: string, size = mediaType === "application/pdf" ? 1_024_000 : 81_711): Json => ({
  sha256: sha,
  name,
  mediaType,
  size,
  width: mediaType === "application/pdf" ? null : 1400,
  height: mediaType === "application/pdf" ? null : 934,
  focalPoint: null,
});

const journalPeople = (): Json[] => [
  {
    id: "ingrid@example.com",
    email: "ingrid@example.com",
    name: "Ingrid Berg",
    state: "active",
    roles: [{ role: "admin", source: "configuration" }],
    signIn: { passkeys: 2, password: false, providers: [] },
    createdAt: ago(60 * 24 * 120),
    lastSignInAt: ago(5),
    invitedAt: ago(60 * 24 * 120),
    disabledAt: null,
  },
  {
    id: "nora@example.com",
    email: "nora@example.com",
    name: "Nora Berg",
    state: "active",
    roles: [{ role: "editor", source: "assigned" }],
    signIn: { passkeys: 1, password: false, providers: ["https://login.example.com"], providerNames: ["login.example.com"] },
    createdAt: ago(60 * 24 * 80),
    lastSignInAt: ago(60 * 3),
    invitedAt: ago(60 * 24 * 80),
    disabledAt: null,
  },
  {
    id: "kari@example.com",
    email: "kari@example.com",
    name: "Kari Nilsen",
    state: "active",
    roles: [{ role: "author", source: "assigned" }],
    signIn: { passkeys: 0, password: false, providers: ["https://login.example.com"], providerNames: ["login.example.com"] },
    createdAt: ago(60 * 24 * 60),
    lastSignInAt: ago(60 * 26),
    invitedAt: ago(60 * 24 * 60),
    disabledAt: null,
  },
  {
    id: "per.hansen@example.com",
    email: "per.hansen@example.com",
    name: "Per Hansen",
    state: "invited",
    roles: [{ role: "author", source: "assigned" }],
    signIn: { passkeys: 0, password: false, providers: [] },
    createdAt: ago(60 * 30),
    lastSignInAt: null,
    invitedAt: ago(60 * 2),
    disabledAt: null,
    invitationExpiresAt: inHours(24 * 6),
  },
];

const journalPasskeys = (): Json[] => [
  { id: "q83vEjRWeJA", name: "Work laptop", createdAt: ago(60 * 24 * 60), lastUsedAt: ago(5), backedUp: true, transports: ["internal", "hybrid"] },
  { id: "Zm9vYmFyMTI", name: "Phone", createdAt: ago(60 * 24 * 20), lastUsedAt: ago(60 * 24 * 3), backedUp: true, transports: ["hybrid"] },
];

const journalConnections = (): Json[] => [
  {
    id: "c1",
    user: "ingrid@example.com",
    clientId: "https://claude.example.com/oauth/client.json",
    client: "Claude",
    kind: "metadata",
    scopes: ["content:read", "content:write"],
    audience: "mcp",
    createdAt: ago(60 * 24 * 14),
    expiresAt: inHours(24 * 16),
    revokedAt: null,
    lastUsedAt: ago(12),
  },
  {
    id: "c2",
    user: "ingrid@example.com",
    clientId: "aronia-cli",
    client: "Aronia CLI",
    kind: "cli",
    scopes: ["content:read", "content:write", "content:publish", "admin"],
    audience: null,
    createdAt: ago(60 * 24 * 21),
    expiresAt: inHours(24 * 16),
    revokedAt: null,
    lastUsedAt: ago(60 * 24),
  },
  {
    id: "c3",
    user: "nora@example.com",
    clientId: "dcr_7f3a",
    client: "Newsletter importer",
    kind: "dynamic",
    scopes: ["content:read"],
    audience: null,
    createdAt: ago(60 * 24 * 9),
    expiresAt: inHours(24 * 16),
    revokedAt: null,
    lastUsedAt: null,
  },
];
/** A field's words, without markup. */
const wordsIn = (value: Json | undefined): string => {
  if (typeof value === "string") return value;
  if (Array.isArray(value)) return value.map(wordsIn).join("");
  return value !== null && typeof value === "object" ? wordsIn(value["text"]) + wordsIn(value["content"]) : "";
};
const copy = (fields: Fields): Fields => JSON.parse(JSON.stringify(fields)) as Fields;
const ok = (body: unknown, headers?: { [name: string]: string }): Answer => ({ status: 200, body: body as Json, ...(headers ? { headers } : {}) });
const created = (body: unknown): Answer => ({ status: 201, body: body as Json });
const refused = (status: number, code: string, reason: string, detail: string): Answer => ({ status, body: { type: "about:blank", title: "Refused", status, code, reason, detail, hint: "This is a demonstration: everything lives in memory for this page." } });

function hashOf(text: string): string {
  let h = 2166136261;
  for (let i = 0; i < text.length; i++) h = Math.imul(h ^ text.charCodeAt(i), 16777619);
  return (h >>> 0).toString(16).padStart(8, "0");
}

/** The fields whose values differ between two states, top field by top field. */
function changesBetween(before: Fields | null, after: Fields | null): { path: string; before: Json; after: Json }[] {
  const keys = [...new Set([...Object.keys(before ?? {}), ...Object.keys(after ?? {})])];
  return keys
    .filter((key) => canonical((before?.[key] ?? null) as JsonValue) !== canonical((after?.[key] ?? null) as JsonValue))
    .map((key) => ({ path: key, before: before?.[key] ?? null, after: after?.[key] ?? null }));
}

/** Nora writes the summary in the changeset the article is open in, and Claude writes for Ingrid in its own. */
const atWork = {
  present: [presentAt(ids.article, nora, { locale: "en", changeset: ids.springIssue }), presentAt(ids.article, claude, { locale: "nb", changeset: ids.claude })],
  leases: { [ids.article]: [leaseOf(nora, "summary", { locale: "en", changeset: ids.springIssue })] },
};

/** The demonstration's host, and the store the preview page reads. `others`: a colleague writes in the article too, and an agent in another changeset. */
export function demoHost({ others = false }: { others?: boolean } = {}): { handler: Handler; store: DemoStore } {
  const listeners = new Set<() => void>();
  const notify = () => listeners.forEach((l) => l());

  const published: { [locale: string]: Fields | null } = { en: copy(publishedEn), nb: null };
  const publishedAt: { [locale: string]: string | null } = { en: ago(60 * 24 * 3), nb: null };
  const drafts = new Map<string, Fields>([
    [`${ids.springIssue}|en`, copy(springIssueEn)],
    [`${ids.claude}|nb`, copy(claudeNb)],
  ]);
  const revisions = new Map<string, number>([
    [`${ids.springIssue}|en`, 6],
    [`${ids.claude}|nb`, 3],
  ]);
  /** The parts the visitor wrote this page load (the first write keeps the draft as it stood as an autosave). */
  const written = new Set<string>();

  let versionCount = 0;
  const versions: Version[] = [];
  const addVersion = (v: Omit<Version, "id" | "number">): Version => {
    const number = versions.filter((x) => x.locale === v.locale).length + 1;
    const version: Version = { ...v, id: `0195f3b0-0000-7000-8000-${(0xe000 + ++versionCount).toString(16).padStart(12, "0")}`, number };
    if (version.kind === "published") for (const other of versions) if (other.locale === version.locale) other.current = false;
    versions.push(version);
    return version;
  };
  addVersion({ locale: "en", kind: "published", reason: null, note: null, changeset: null, actor: ingrid, createdAt: ago(60 * 24 * 9), current: false, fields: { ...copy(publishedEn), summary: "A weekend in Bergen: what to see." } });
  addVersion({ locale: "en", kind: "published", reason: null, note: null, changeset: null, actor: ingrid, createdAt: ago(60 * 24 * 3), current: true, fields: copy(publishedEn) });
  addVersion({ locale: "en", kind: "checkpoint", reason: "manual", note: "Before the spring edits", changeset: ids.springIssue, actor: ingrid, createdAt: ago(60 * 2), current: false, fields: copy(publishedEn) });

  let eventCount = 0;
  const events: Event[] = [];
  const addEvent = (e: Omit<Event, "id">) => events.push({ ...e, id: `ev${++eventCount}` });
  addEvent({ type: "entry.published", changeset: null, actor: ingrid, at: ago(60 * 24 * 3), payload: { locale: "en" } });
  addEvent({ type: "changeset.entryAdded", changeset: ids.springIssue, actor: ingrid, at: ago(60 * 2), payload: {} });
  addEvent({ type: "entry.draftSaved", changeset: ids.springIssue, actor: ingrid, at: ago(40), payload: { locale: "en", fields: ["summary", "body"] } });
  addEvent({ type: "entry.variantCreated", changeset: ids.claude, actor: claude, at: ago(9), payload: { locale: "nb" } });
  addEvent({ type: "entry.draftSaved", changeset: ids.claude, actor: claude, at: ago(8), payload: { locale: "nb", fields: ["slug", "heading", "summary", "body"] } });

  const changesets = new Map<string, ChangesetState>([
    [
      ids.springIssue,
      { id: ids.springIssue, title: "Spring issue", description: "The journal's spring issue: travel pieces for the season.", kind: "named", state: "open", owner: ingrid, createdAt: ago(60 * 24 * 2), updatedAt: ago(40), publishedAt: null, version: 4, steps: [] },
    ],
    [
      ids.claude,
      {
        id: ids.claude,
        title: "",
        description: null,
        kind: "agent",
        state: "in_review",
        owner: claude,
        createdAt: ago(10),
        updatedAt: ago(8),
        publishedAt: null,
        version: 2,
        steps: [{ kind: "requested", by: claude, at: ago(7), comment: "The Norwegian version of “A weekend in Bergen”, ready for a look." }],
      },
    ],
  ]);

  // ---- The article in a layer ----

  const fieldsIn = (layer: Layer, locale: string): Fields | null => drafts.get(`${layer}|${locale}`) ?? (layer !== SHARED ? drafts.get(`${SHARED}|${locale}`) : undefined) ?? published[locale] ?? null;
  const localesIn = (layer: Layer): string[] => LOCALES.filter((l) => fieldsIn(layer, l) !== null);
  const revisionOf = (layer: Layer, locale: string): number => revisions.get(`${layer}|${locale}`) ?? 1;

  const statusOf = (layer: Layer, locale: string): "unpublished" | "published" | "changed" => {
    const live = published[locale] ?? null;
    if (live === null) return "unpublished";
    return changesBetween(live, fieldsIn(layer, locale)).length > 0 ? "changed" : "published";
  };

  const entryView = (layer: Layer, locale: string) => {
    const fields = fieldsIn(layer, locale);
    if (fields === null) return null;
    return {
      id: ids.article,
      type: "article",
      locale,
      sys: {
        site: SITE,
        version: null,
        revision: revisionOf(layer, locale),
        status: statusOf(layer, locale),
        title: typeof fields["heading"] === "string" ? fields["heading"] : "A weekend in Bergen",
        url: urlOf(locale, typeof fields["slug"] === "string" ? fields["slug"] : "a-weekend-in-bergen"),
        locales: localesIn(layer),
        createdAt: ago(60 * 24 * 10),
        updatedAt: [...events].reverse().find((e) => e.payload["locale"] === locale)?.at ?? ago(60),
        publishedAt: publishedAt[locale] ?? null,
        firstPublishedAt: locale === "en" ? ago(60 * 24 * 9) : publishedAt[locale] ?? null,
        parent: null,
        leases: [],
      },
      fields,
    };
  };

  const summaryOf = (layer: Layer, locale: string) => {
    const view = entryView(layer, locale)!;
    return {
      id: ids.article,
      type: "article",
      locale,
      title: view.sys.title,
      status: view.sys.status,
      site: SITE,
      url: view.sys.url,
      locales: view.sys.locales,
      parent: null,
      updatedAt: view.sys.updatedAt,
      statuses: view.sys.locales.map((l) => ({ locale: l, status: statusOf(layer, l) })),
      lastEdit: { at: view.sys.updatedAt, by: ingrid },
      leases: [],
      hasDraftChanges: view.sys.status !== "published",
    };
  };

  const layerOf = (changeset: unknown): Layer => (typeof changeset === "string" && changeset.length > 0 ? changeset : SHARED);

  const write = (layer: Layer, locale: string, next: Fields, fields: string[], actor: Actor = ingrid) => {
    const key = `${layer}|${locale}`;
    const before = fieldsIn(layer, locale);
    if (!written.has(key) && before !== null && drafts.has(key)) {
      addVersion({ locale, kind: "checkpoint", reason: "autosave", note: null, changeset: layer === SHARED ? null : layer, actor: ingrid, createdAt: now(), current: false, fields: copy(before) });
    }
    written.add(key);
    drafts.set(key, next);
    revisions.set(key, revisionOf(layer, locale) + 1);
    // One activity row for a burst of typing: the last one, if it is the visitor's in the same part, grows.
    const last = events[events.length - 1];
    const changeset = layer === SHARED ? null : layer;
    if (last && last.type === "entry.draftSaved" && last.actor === actor && last.changeset === changeset && last.payload["locale"] === locale && Date.now() - Date.parse(last.at) < 5 * 60_000) {
      const had = Array.isArray(last.payload["fields"]) ? (last.payload["fields"] as string[]) : [];
      last.payload = { locale, fields: [...new Set([...had, ...fields])] };
      last.at = now();
    } else {
      addEvent({ type: "entry.draftSaved", changeset, actor, at: now(), payload: { locale, fields } });
    }
    const cs = changeset ? changesets.get(changeset) : undefined;
    if (cs) {
      cs.updatedAt = now();
      cs.version++;
    }
    notify();
  };

  // ---- Changesets ----

  const partsIn = (id: string) => LOCALES.filter((l) => drafts.has(`${id}|${l}`));
  // The other entries it holds (the publish dialog moves them in): from the store beside the article.
  const heldIn = (id: string) => extra.heldIn(id);
  const contentHash = (id: string) =>
    hashOf([...partsIn(id).map((l) => `${l}:${canonical(drafts.get(`${id}|${l}`) as JsonValue)}`), ...heldIn(id).flatMap((e) => e.parts.map((p) => `${e.id}|${p.locale}:${canonical(p.fields as JsonValue)}`))].join("|"));

  const reviewOf = (cs: ChangesetState) => {
    const hash = contentHash(cs.id);
    const lastRequest = [...cs.steps].reverse().find((s) => s.kind === "requested") ?? null;
    const approvals = cs.steps.filter((s) => s.kind === "approved");
    const rejected = [...cs.steps].reverse().find((s) => s.kind === "rejected") ?? null;
    const by = (a: Actor) => ({ kind: a.kind, id: a.id, client: a.client, name: a.name });
    return {
      requested: lastRequest ? { by: by(lastRequest.by), at: lastRequest.at, contentHash: hash, comment: lastRequest.comment } : null,
      approvals: approvals.map((s) => ({ by: by(s.by), at: s.at, method: "passkey", contentHash: hash, current: true, comment: s.comment })),
      rejected: rejected && cs.state === "open" ? { by: by(rejected.by), at: rejected.at, contentHash: hash, comment: rejected.comment } : null,
      approved: approvals.length > 0 && cs.state !== "open",
      approvalStale: false,
      approvalPath: `/admin/changesets/${cs.id}`,
      history: cs.steps.map((s) => ({ kind: s.kind, by: by(s.by), at: s.at, contentHash: hash, method: s.kind === "approved" ? "passkey" : null, comment: s.comment })),
      authors: [{ ...by(cs.owner), agent: cs.owner.client !== null, firstAt: cs.createdAt }],
    };
  };

  // Nora is the journal's other person who may approve; Ingrid may too.
  const approvers = { names: ["Nora Berg"], count: 1, you: true };

  const changesetView = (cs: ChangesetState) => {
    const parts = partsIn(cs.id);
    return {
      id: cs.id,
      title: cs.title,
      description: cs.description,
      kind: cs.kind,
      state: cs.state,
      owner: cs.owner,
      publishAt: cs.publishAt ?? null,
      version: cs.version,
      contentHash: contentHash(cs.id),
      createdAt: cs.createdAt,
      updatedAt: cs.updatedAt,
      publishedAt: cs.publishedAt,
      reviewRequestedAt: [...cs.steps].reverse().find((s) => s.kind === "requested")?.at ?? null,
      failure: null,
      conflicts: 0,
      authors: [{ ...cs.owner, agent: cs.owner.client !== null, firstAt: cs.createdAt }],
      entries: [
        ...(parts.length === 0
          ? []
          : [
              {
                id: ids.article,
                type: "article",
                title: entryView(cs.id, parts[0]!)?.sys.title ?? "A weekend in Bergen",
                created: false,
                parts: parts.map((l) => ({ locale: l, revision: revisionOf(cs.id, l), changedFields: changesBetween(published[l] ?? null, drafts.get(`${cs.id}|${l}`) ?? null).map((c) => c.path), conflicts: [] })),
                changes: [],
              },
            ]),
        ...heldIn(cs.id).map((e) => ({ id: e.id, type: e.type, title: e.title, created: e.created, parts: e.parts.map((p) => ({ locale: p.locale, revision: p.revision, changedFields: p.changes.map((c) => c.path), conflicts: [] })), changes: [] })),
      ],
      review: reviewOf(cs),
    };
  };

  const changesetDiff = (cs: ChangesetState) => {
    const parts = partsIn(cs.id);
    const article =
      parts.length === 0
        ? []
        : [
            {
              entry: ids.article,
              type: "article",
              title: entryView(cs.id, parts[0]!)?.sys.title ?? "A weekend in Bergen",
              created: false,
              parts: parts.map((l) => ({ locale: l, changes: changesBetween(published[l] ?? null, drafts.get(`${cs.id}|${l}`) ?? null), conflicts: [] })),
              changes: [],
            },
          ];
    const entries = [...article, ...heldIn(cs.id).map((e) => ({ entry: e.id, type: e.type, title: e.title, created: e.created, parts: e.parts.map((p) => ({ locale: p.locale, changes: p.changes, conflicts: [] })), changes: [] }))];
    return { changeset: cs.id, contentHash: contentHash(cs.id), state: cs.state, review: reviewOf(cs), total: entries.length, next: null, entries };
  };

  const publishPlan = (cs: ChangesetState, dryRun: boolean) => ({
    changeset: changesetView(cs),
    entries: [...(partsIn(cs.id).length === 0 ? [] : [{ entry: ids.article, type: "article", published: partsIn(cs.id).map((l) => ({ locale: l, version: `v-${l}`, number: versions.filter((v) => v.locale === l).length + 1 })), unpublished: [], lifecycle: "update", routes: partsIn(cs.id).map((l) => ({ site: SITE, locale: l, path: entryView(cs.id, l)!.sys.url })) }]), ...heldIn(cs.id).map((e) => ({ entry: e.id, type: e.type, published: e.parts.map((p) => ({ locale: p.locale, version: `v-${e.id}`, number: 2 })), unpublished: [], lifecycle: e.created ? "create" : "update", routes: e.parts.flatMap((p) => (p.url ? [{ site: SITE, locale: p.locale, path: p.url }] : [])) }))],
    dryRun,
    warnings: [],
  });

  /** What a published changeset replaced and published, per locale (version ids): its compare's sides (M24-B2). */
  const comparedParts = new Map<string, { locale: string; before: string | null; after: string }[]>();
  const publishLayer = (layer: Layer, locales: readonly string[]) => {
    for (const l of locales) {
      const fields = drafts.get(`${layer}|${l}`);
      if (!fields) continue;
      const replaced = versions.find((v) => v.locale === l && v.kind === "published" && v.current)?.id ?? null;
      published[l] = copy(fields);
      publishedAt[l] = now();
      drafts.delete(`${layer}|${l}`);
      const version = addVersion({ locale: l, kind: "published", reason: null, note: null, changeset: layer === SHARED ? null : layer, actor: ingrid, createdAt: now(), current: true, fields: copy(fields) });
      if (layer !== SHARED) comparedParts.set(layer, [...(comparedParts.get(layer) ?? []), { locale: l, before: replaced, after: version.id }]);
      addEvent({ type: "entry.published", changeset: layer === SHARED ? null : layer, actor: ingrid, at: now(), payload: { locale: l } });
    }
    notify();
  };

  /** Moves an entry's shared draft into a changeset (changesets.addEntry with move). */
  const moveInto = (entry: string, changeset: string, parts?: readonly string[]) => {
    if (entry !== ids.article) return extra.moveInto(entry, changeset, parts);
    for (const l of LOCALES) {
      if (parts !== undefined && !parts.includes(l)) continue;
      const draft = drafts.get(`${SHARED}|${l}`);
      if (!draft) continue;
      drafts.set(`${changeset}|${l}`, draft);
      revisions.set(`${changeset}|${l}`, revisionOf(SHARED, l));
      drafts.delete(`${SHARED}|${l}`);
    }
    notify();
  };

  /** Moves the article's drafts from a changeset into the shared draft (changesets.removeEntry with move). */
  const moveOut = (changeset: string) => {
    for (const l of LOCALES) {
      const draft = drafts.get(`${changeset}|${l}`);
      if (!draft) continue;
      drafts.set(`${SHARED}|${l}`, draft);
      revisions.set(`${SHARED}|${l}`, revisionOf(changeset, l));
      drafts.delete(`${changeset}|${l}`);
    }
  };

  // ---- Answers ----

  const operations = [
    "access.mine",
    "schema.get",
    "sites.list",
    "sites.tree",
    "entries.find",
    "entries.search",
    "entries.get",
    "entries.create",
    "entries.update",
    "entries.publish",
    "entries.diff",
    "entries.versions",
    "entries.getVersion",
    "entries.events",
    "entries.whereUsed",
    "entries.restoreVersion",
    "drafts.list",
    "drafts.lease",
    "drafts.releaseLease",
    "drafts.discard",
    "drafts.checkpoint",
    "preview.createToken",
    "changesets.list",
    "changesets.get",
    "changesets.create",
    "changesets.addEntry",
    "changesets.removeEntry",
    "changesets.schedule",
    "changesets.unschedule",
    "changesets.abandon",
    "changesets.diff",
    "changesets.validate",
    "entries.validate",
    "changesets.requestReview",
    "entries.approvers",
    "changesets.approve",
    "changesets.reject",
    "changesets.publish",
    "users.list",
    "users.get",
    "users.invite",
    "users.recover",
    "users.setRoles",
    "users.disable",
    "users.enable",
    "users.delete",
    "users.revokeInvitation",
    "users.setPreferences",
    "roles.list",
    "passkeys.list",
    "passkeys.delete",
    "passkeys.beginRegistration",
    "passkeys.register",
    "connections.list",
    "connections.revoke",
    "uploads.create",
    "uploads.file",
    "uploads.link",
    "webhooks.list",
    "webhooks.get",
    "webhooks.create",
    "webhooks.update",
    "webhooks.delete",
    "webhooks.test",
    "webhooks.deliveries",
    "webhooks.redeliver",
    "events.types",
    "events.list",
    "jobs.list",
    "jobs.get",
    "jobs.getRun",
    "jobs.run",
    "handlers.list",
    "handlers.failures",
    "handlers.replay",
    "handlers.skip",
    "handlers.forget",
    ...statisticsOperations,
    ...commentOperations,
  ];

  const settingsState: SettingsState = { language: null };
  const people = createPeopleHost({ site: SITE, origin: "https://journal.example.com", rows: journalPeople(), roles: demoRoles });
  const settings = createSettingsHost({
    actorId: ingrid.id,
    passkeys: journalPasskeys(),
    connections: journalConnections(),
    state: settingsState,
  });
  const system = createSystemHost({
    actor: { kind: "user", id: ingrid.id, client: null },
    fields: ["slug", "heading", "summary", "body", "name", "alt", "title"],
  });
  const statistics = createDemoStatistics("journal");
  const extra = createExtraEntries({
    site: SITE,
    actor: ingrid,
    notify,
    seed: [
      { id: ids.ingrid, type: "author", localized: false, fields: { name: "Ingrid Berg" }, createdAt: ago(60 * 24 * 120), updatedAt: ago(60 * 24 * 30), publishedAt: ago(60 * 24 * 30) },
      {
        id: assetIds.bergen,
        type: "image",
        localized: false,
        fields: { alt: "Snow on a mountain ridge under moving clouds", decorative: false, blob: blob("b1".repeat(32), "lake.jpg", "image/jpeg", 81_711) },
        createdAt: ago(60 * 24 * 30),
        updatedAt: ago(60 * 12),
        publishedAt: ago(60 * 24 * 2),
      },
      {
        id: assetIds.bryggen,
        type: "image",
        localized: false,
        fields: { alt: "Forested hills fading into haze", decorative: false, blob: blob("b2".repeat(32), "clouds.jpg", "image/jpeg", 36_494) },
        createdAt: ago(60 * 24 * 26),
        updatedAt: ago(60 * 24),
        publishedAt: ago(60 * 24 * 2),
      },
      {
        id: assetIds.floyen,
        type: "image",
        localized: false,
        fields: { alt: "A tent lit from outside at dusk, below dark hills", decorative: false, blob: blob("b3".repeat(32), "tent.jpg", "image/jpeg", 97_180) },
        createdAt: ago(60 * 24 * 18),
        updatedAt: ago(60 * 30),
        publishedAt: ago(60 * 24 * 2),
        draft: { alt: "A tent lit from outside at dusk, below dark hills on Fløyen" },
      },
      {
        id: assetIds.guide,
        type: "document",
        localized: false,
        fields: { title: "A weekend in Bergen: printable guide", blob: blob("b4".repeat(32), "weekend-guide.pdf", "application/pdf") },
        createdAt: ago(60 * 24 * 10),
        updatedAt: ago(60 * 15),
        publishedAt: ago(60 * 24),
        draft: { title: "A weekend in Bergen: the printable guide" },
        by: nora,
      },
    ],
  });
  const journalPermissions = [
    "content.read",
    "content.write",
    "content.publish",
    "content.visibility",
    "changesets.approve",
    "audit.read",
    "tokens.manage",
    "users.manage",
    "roles.manage",
    "webhooks.manage",
    "jobs.run",
    "handlers.manage",
  ];

  const articleAt: FakeComment["entry"] = { id: ids.article, type: "article", site: SITE, title: "A weekend in Bergen", address: "/journal/a-weekend-in-bergen", changeset: null };
  const comments = commentsHost(
    [
      commentOf(1, articleAt, "A bit flat. Can it mention the mountains?", nora, ago(60 * 24 * 5), { anchor: { locale: "en", path: "summary", quote: "Three days in Bergen, in any weather." } }),
      commentOf(2, articleAt, "The summer schedule is out, and the first ships dock at nine. Say that instead.", ingrid, ago(60 * 24 * 2), {
        anchor: { locale: "en", path: "body", quote: "before the cruise ships", before: "Start at Bryggen early, ", after: ", and follow the wharf" },
      }),
      commentOf(3, articleAt, "The café is closed until June. Can we suggest the restaurant instead?", nora, ago(60 * 26), {
        anchor: { locale: "en", path: "body", quote: "the café at the top is warm", before: "on a wet one, ", after: "." },
        replies: [replyOf(1, "Yes, the restaurant is open all year.", ingrid, ago(60 * 3))],
      }),
      commentOf(4, articleAt, "People ask what to pack. Say it here.", ingrid, ago(60 * 20), {
        anchor: { locale: "en", path: "body", quote: "Pack a rain jacket", before: "", after: " whatever the forecast" },
        fixedIn: { changeset: ids.springIssue, title: "Spring issue", state: "open", owner: ingrid, by: claude, agent: true, at: ago(42) },
        replies: [replyOf(2, "Added a paragraph about the weather and what to bring.", claude, ago(42), true)],
      }),
      commentOf(5, { id: ids.ingrid, type: "author", site: null, title: "Ingrid Berg", address: null, changeset: null }, "Mention the walking guides she wrote.", nora, ago(60 * 24 * 4), {
        replies: [replyOf(3, "None of the guides are on the site yet. Which ones do you mean?", claude, ago(40), true)],
      }),
    ],
    {
      me: ingrid,
      manages: true,
      entryOf: (id) => (id === ids.article ? articleAt : { id, type: "image", site: null, title: String(extra.rows(SHARED).find((row) => row["id"] === id)?.["title"] ?? ""), address: null, changeset: null }),
      changed: ({ anchor }, changeset) => anchor.quote !== null && !wordsIn(fieldsIn(layerOf(changeset), anchor.locale ?? "en")?.[anchor.path ?? ""]).includes(anchor.quote),
    },
  );

  const stateOf = (name: string, layer: Layer, locale: string): Fields | null => {
    if (name === "published") return published[locale] ?? null;
    if (name === "draft") return fieldsIn(layer, locale);
    return versions.find((v) => v.id === name)?.fields ?? null;
  };

  const versionItem = (v: Version) => ({ id: v.id, number: v.number, locale: v.locale, kind: v.kind, reason: v.reason, note: v.note, changeset: v.changeset, actor: v.actor, createdAt: v.createdAt, parents: [], current: v.current });

  const handler = (call: Call): Answer => {
    const url = new URL(call.path, "https://journal.example.com");
    // The Query API resolving a page's address (`/admin/preview`, a link followed on the page): the journal's one article, in its locale.
    if (url.pathname === `/api/query/v1/sites/${SITE}/resolve`) {
      const at = url.searchParams.get("path") ?? "/";
      const locale = at.startsWith("/nb/") ? "nb" : "en";
      if (!at.includes("/journal/")) return { status: 404, body: { type: "about:blank", title: "Not found", status: 404, code: "not_found", reason: "route" } };
      return ok({ kind: "entry", entry: { id: ids.article, type: "article", locale, sys: {}, fields: {} }, route: { site: SITE, locale, path: at }, breadcrumbs: [], meta: { cacheTags: [] } });
    }
    const path = url.pathname.slice(BASE.length);
    const q = url.searchParams;
    const body = (call.body ?? {}) as { [key: string]: Json };
    const dryRun = q.get("dryRun") === "true";
    const get = call.method === "GET";
    const segments = path.split("/").filter((s) => s.length > 0);

    if (path === "/access") {
      return ok(
        accessOf({
          actor: { ...ingrid, agent: false },
          operations,
          permissions: journalPermissions,
          preferences: { language: settingsState.language },
          approve: true,
          sites: [{ site: SITE, types: [] }],
        }),
      );
    }
    if (path === "/sites") return ok({ items: [{ id: SITE, locales: ["en", "nb"], defaultLocale: "en", urlStrategy: "localePrefixExceptDefault", origin: "https://journal.example.com", aliases: ["journal.example.org"], indexable: true, origins: { en: "https://journal.example.com", nb: "https://journal.example.com" }, localeAliases: {}, label: "The Journal", labels: { en: "The Journal", nb: "Tidsskriftet" } }] });
    if (path === "/schema") return ok({ hash: "demo", applied: true, appliedHash: "demo", manifest });
    if (path === `/sites/${SITE}/tree`) return ok({ site: SITE, changeset: q.get("changeset"), items: [], next: null });
    if (path === "/preview-tokens") {
      // A published-only token (the compare route's Before, M24) reads what is published: its secret names `published`. A
      // published changeset's side (M24-B2) names the side and the changeset: `before:<id>`, `after:<id>`.
      const versionsOf = body["versions"] as { changeset?: Json; side?: Json } | null | undefined;
      const layer =
        versionsOf && typeof versionsOf.changeset === "string" && (versionsOf.side === "before" || versionsOf.side === "after")
          ? `${versionsOf.side}:${versionsOf.changeset}`
          : body["published"] === true
            ? PUBLISHED_ONLY
            : Array.isArray(body["changesets"]) && typeof body["changesets"][0] === "string"
              ? body["changesets"][0]
              : SHARED;
      return created({
        token: { id: `pt-${layer}`, kind: "preview", name: "Preview", display: "arp_demo…", user: null, client: null, agent: false, scopes: [], roles: [], site: SITE, createdAt: now(), expiresAt: new Date(Date.now() + 3_600_000).toISOString(), lastUsedAt: null, revokedAt: null },
        secret: `demo-${layer}`,
      });
    }

    // The other admin sections, each its own in-memory host.
    const section = comments.handler(call) ?? people(call) ?? settings(call) ?? system(call) ?? statistics(call);
    if (section !== undefined) return section;

    // Entries (entries.find and entries.search: the types asked for, the site's entries and the shared ones, in the layer)
    const inType = (row: { [key: string]: Json }, types: readonly string[]) => types.length === 0 || types.includes(String(row["type"] ?? ""));
    const inSite = (row: { [key: string]: Json }, site: string | null) => site === null || row["site"] === null || row["site"] === site;
    const matchesText = (row: { [key: string]: Json }, text: string) => hasWords(`${String(row["title"] ?? "")} ${String(row["url"] ?? "")}`, text);
    if (path === "/entries" && get) {
      const layer = layerOf(q.get("changeset"));
      const types = q.getAll("type");
      const site = q.get("site");
      const text = (q.get("q") ?? "").trim();
      if (q.get("deleted")) return ok({ items: [], next: null });
      const status = q.get("status");
      const mine = q.get("editedBy") === "me";
      const listed = (row: { [key: string]: Json }) =>
        (status === null || (status === "draft" ? row["status"] === "unpublished" : status === "published" ? row["status"] !== "unpublished" : row["status"] === status)) &&
        (!mine || ((row["lastEdit"] as { by: { id: string } } | null)?.by.id ?? null) === ingrid.id);
      const extras = extra.rows(layer).filter((row) => inType(row, types) && inSite(row, site) && matchesText(row, text));
      const article = inType({ type: "article", site: SITE }, types) && inSite({ site: SITE }, site) ? [summaryOf(layer, "en")] : [];
      const limit = Number(q.get("limit") ?? 20);
      const items = [...(article as unknown as { [key: string]: Json }[]), ...extras]
        .filter(listed)
        .sort((a, b) => String((b as { updatedAt?: Json })["updatedAt"] ?? "").localeCompare(String((a as { updatedAt?: Json })["updatedAt"] ?? "")))
        .slice(0, Number.isFinite(limit) && limit > 0 ? limit : 20);
      return ok({ items, next: null });
    }
    if (path === "/entries/search") {
      const layer = layerOf(q.get("changeset"));
      const types = q.getAll("type");
      const site = q.get("site");
      const text = (q.get("q") ?? "").trim();
      const rows = [...(inType({ type: "article", site: SITE }, types) && inSite({ site: SITE }, site) ? [{ ...summaryOf(layer, "en") }] : []), ...extra.rows(layer).filter((row) => inType(row, types) && inSite(row, site))];
      const hits = rows
        .filter((row) => matchesText(row, text))
        .map((entry) => ({ entry, inTitle: hasWords(String((entry as { title?: Json }).title ?? ""), text) }))
        .sort((a, b) => Number(b.inTitle) - Number(a.inTitle))
        .map((hit) => ({ ...hit, score: 1, highlights: [] }));
      return ok({ items: hits, next: null });
    }
    if (path === "/entries/approvers") return ok({ approvers });
    const extraAnswer = extra.handler(call);
    if (extraAnswer !== undefined) return extraAnswer;
    if (segments[0] !== "entries" || segments[1] !== ids.article) return undefined;

    const rest = segments.slice(2).join("/");
    const layer = layerOf(get ? q.get("changeset") : body["changeset"]);
    const localeParam = get ? q.get("locale") : body["locale"];
    const locale = typeof localeParam === "string" && localeParam.length > 0 ? localeParam : "en";

    if (rest === "" && get) {
      const view = entryView(layer, locale);
      return view ? ok(view) : refused(404, "not_found", "variantNotFound", "The article has no variant in that language here.");
    }
    if (rest === "" && call.method === "PATCH") {
      const patch = body as { set?: { [path: string]: JsonValue }; unset?: string[]; ops?: ListOp[] };
      const changes: Change[] = [
        ...Object.entries(patch.set ?? {}).map(([at, value]): Change => ({ kind: "set", path: at, value, base: undefined })),
        ...(patch.unset ?? []).map((at): Change => ({ kind: "unset", path: at, value: null, base: undefined })),
        ...(patch.ops ?? []).map((op): Change => ({ kind: "op", op })),
      ];
      const before = fieldsIn(layer, locale);
      if (before === null) return refused(404, "not_found", "variantNotFound", "The article has no variant in that language here.");
      const next = applyAsPatch(before as JsonObject, changes) as Fields;
      const touched = [...new Set(changes.map((c) => (c.kind === "op" ? c.op.path : c.path).split(/[.[]/)[0] ?? ""))].filter((f) => f.length > 0);
      if (!dryRun) write(layer, locale, next, touched);
      const view = entryView(layer, locale)!;
      return ok({ entry: dryRun ? { ...view, fields: next } : view, draft: { revision: view.sys.revision, changedFields: changesBetween(published[locale] ?? null, next).map((c) => c.path), conflicts: [] }, warnings: [] });
    }
    if (rest === "drafts") {
      const items = LOCALES.filter((l) => drafts.has(`${SHARED}|${l}`)).map((l) => ({ changeset: null, locale: l, revision: revisionOf(SHARED, l), changedFields: changesBetween(published[l] ?? null, drafts.get(`${SHARED}|${l}`)!).map((c) => c.path), conflicts: 0, updatedBy: ingrid, updatedAt: now() }));
      return ok({ entry: ids.article, items, changes: [] } as unknown as Json);
    }
    if (rest === "leases") return ok(leaseAnswer(ids.article, call, [], { locale, changeset: layer === SHARED ? null : layer }));
    if (rest === "leases/release") return ok(leaseAnswer(ids.article, call));
    if (rest === "references") return ok({ items: [], next: null });
    if (rest === "events") return ok({ items: [...events].reverse(), next: null });
    if (rest === "versions") return ok({ items: [...versions].reverse().map(versionItem), next: null });
    if (segments[2] === "versions" && segments.length === 4 && get) {
      const v = versions.find((x) => x.id === segments[3]);
      return v ? ok({ entry: ids.article, type: "article", version: versionItem(v), parent: null, fields: v.fields }) : refused(404, "not_found", "versionNotFound", "No version has that id.");
    }
    if (segments[2] === "versions" && segments[4] === "restore") {
      const v = versions.find((x) => x.id === segments[3]);
      if (!v) return refused(404, "not_found", "versionNotFound", "No version has that id.");
      const only = Array.isArray(body["fields"]) ? body["fields"].filter((f): f is string => typeof f === "string") : null;
      const held = (fieldsIn(layer, v.locale) ?? {}) as Fields;
      const next = only === null ? copy(v.fields) : ({ ...held, ...Object.fromEntries(only.map((f) => [f, copy(v.fields)[f] ?? null])) } as Fields);
      const changes = changesBetween(held, next);
      if (!dryRun && changes.length > 0) write(layer, v.locale, next, changes.map((c) => c.path));
      const view = entryView(layer, v.locale)!;
      return ok({ entry: view, target: { kind: layer === SHARED ? "shared" : "changeset" }, draft: { revision: view.sys.revision, changedFields: changes.map((c) => c.path), conflicts: [] }, changes, sideEffects: [], unchanged: changes.length === 0, warnings: [] }, dryRun ? { "aronia-confirm-token": "ct_restore" } : undefined);
    }
    if (rest === "checkpoints") {
      const fields = fieldsIn(layer, locale);
      if (fields === null) return refused(404, "not_found", "variantNotFound", "The article has no variant in that language here.");
      const v = addVersion({ locale, kind: "checkpoint", reason: "manual", note: typeof body["note"] === "string" && body["note"].length > 0 ? body["note"] : null, changeset: layer === SHARED ? null : layer, actor: ingrid, createdAt: now(), current: false, fields: copy(fields) });
      addEvent({ type: "entry.checkpointSaved", changeset: v.changeset, actor: ingrid, at: now(), payload: { locale } });
      notify();
      return created({ entry: ids.article, target: { kind: layer === SHARED ? "shared" : "changeset" }, versions: [versionItem(v)] });
    }
    if (rest === "diff") {
      const from = q.get("from") ?? "published";
      const to = q.get("to") ?? "draft";
      const locales = q.get("locale") ? [q.get("locale")!] : localesIn(layer);
      return ok({
        entry: ids.article,
        type: "article",
        from,
        to,
        parts: locales.map((l) => {
          const a = stateOf(from, layer, l);
          const b = stateOf(to, layer, l);
          return { locale: l, before: a !== null, after: b !== null, changes: changesBetween(a, b) };
        }),
      });
    }
    if (rest === "drafts/discard") {
      const key = `${layer}|${locale}`;
      const changes = changesBetween(fieldsIn(layer, locale), published[locale] ?? null);
      if (dryRun) return ok({ entry: ids.article, target: { kind: layer === SHARED ? "shared" : "changeset" }, discarded: [{ locale }], changes }, { "aronia-confirm-token": "ct_discard" });
      drafts.delete(key);
      revisions.set(key, revisionOf(layer, locale) + 1);
      addEvent({ type: "entry.draftDiscarded", changeset: layer === SHARED ? null : layer, actor: ingrid, at: now(), payload: { locale } });
      notify();
      return ok({ entry: ids.article, target: { kind: layer === SHARED ? "shared" : "changeset" }, discarded: [{ locale }], changes });
    }
    if (rest === "publish") {
      // The languages named, else every one with changes.
      const named = Array.isArray(body["locales"]) ? LOCALES.filter((l) => (body["locales"] as string[]).includes(l)) : LOCALES;
      const going = named.filter((l) => drafts.has(`${SHARED}|${l}`) && changesBetween(published[l] ?? null, fieldsIn(SHARED, l)).length > 0);
      const changes = going.flatMap((l) => changesBetween(published[l] ?? null, fieldsIn(SHARED, l)));
      if (!dryRun) publishLayer(SHARED, going);
      const at = going[0] ?? named[0] ?? locale;
      const view = entryView(SHARED, at)!;
      const parts = going.map((l) => ({ locale: l, version: `v-${l}`, number: versions.filter((v) => v.locale === l).length + (dryRun ? 1 : 0) }));
      const out = going.length === 0 ? null : { version: parts[0]!.version, number: parts[0]!.number, routes: going.map((l) => ({ site: SITE, locale: l, path: entryView(SHARED, l)!.sys.url })), parts, locales: [...going] };
      const warnings = changes.length === 0 ? [{ code: "nothingToPublish", path: null, message: "The entry is published as it is.", count: null, entries: null }] : [];
      return ok({ entry: view, draft: null, changes, sideEffects: [], warnings, published: out, unchanged: out === null, links: { preview: null, admin: null, live: null }, undo: null } as unknown as Json, dryRun ? { "aronia-confirm-token": "ct_publish" } : undefined);
    }
    return undefined;
  };

  const changesetHandler = (call: Call): Answer => {
    const url = new URL(call.path, "https://journal.example.com");
    const path = url.pathname.slice(BASE.length);
    const q = url.searchParams;
    const body = (call.body ?? {}) as { [key: string]: Json };
    const dryRun = q.get("dryRun") === "true";
    const segments = path.split("/").filter((s) => s.length > 0);
    if (segments[0] !== "changesets") return undefined;
    if (segments.length === 1 && call.method === "GET") {
      const all = [...changesets.values()].filter((c) => q.get("finished") !== "false" || (c.state !== "published" && c.state !== "abandoned"));
      const pick = (keep: (c: ChangesetState) => boolean) => ok({ items: all.filter(keep).map(changesetView), next: null });
      if (q.get("awaitingMyReview")) return pick((c) => c.state === "in_review");
      if (q.get("kind")) return pick((c) => c.kind === q.get("kind") && (q.get("state") === null || c.state === q.get("state")));
      // The visitor's own are the ones they wrote.
      if (q.get("owner") === "me" || q.get("author") === "me") return pick((c) => c.owner.id === ingrid.id && (q.get("state") === null || c.state === q.get("state")));
      if (q.get("state")) return pick((c) => c.state === q.get("state"));
      return pick(() => true);
    }
    if (segments.length === 1 && call.method === "POST") {
      const id = `0195f3b0-0000-7000-8000-${(0xd000 + changesets.size).toString(16).padStart(12, "0")}`;
      const made: ChangesetState = { id, title: typeof body["title"] === "string" ? body["title"] : "", description: null, kind: "named", state: "open", owner: ingrid, createdAt: now(), updatedAt: now(), publishedAt: null, version: 1, steps: [] };
      changesets.set(id, made);
      return created(changesetView(made));
    }
    const cs = changesets.get(segments[1] ?? "");
    if (!cs) return refused(404, "not_found", "changesetNotFound", "No changeset has that id.");
    const action = segments[2] ?? "";
    const comment = typeof body["comment"] === "string" && body["comment"].length > 0 ? body["comment"] : null;
    const confirmed = (token: string) => (dryRun ? { "aronia-confirm-token": token } : undefined);
    if (action === "" && call.method === "GET") {
      const view = changesetView(cs);
      return ok(cs.state === "open" || cs.state === "in_review" ? { ...view, review: { ...view.review, approvers } } : view);
    }
    if (action === "diff") return ok(changesetDiff(cs));
    if (action === "compare" && cs.state === "published") {
      // The demonstration's own changeset, once published (M24-B2): the article at the versions it replaced and published.
      const parts = comparedParts.get(cs.id) ?? [];
      const current = (l: string) => versions.find((v) => v.locale === l && v.kind === "published" && v.current)?.id ?? null;
      const entries = parts.length === 0 ? [] : [
        {
          entry: ids.article,
          type: "article",
          title: (published["en"]?.["title"] as string | undefined) ?? "A weekend in Bergen",
          kind: "changed",
          parts: parts.map((p) => ({ locale: p.locale, before: p.before, after: p.after, current: current(p.locale) })),
          pages: parts.map((p) => ({ site: SITE, locale: p.locale, path: entryView(SHARED, p.locale)?.sys.url ?? null, key: null, previousPath: null })),
          changedAgain: null,
          beforeMissing: false,
        },
      ];
      return ok({ changeset: cs.id, state: cs.state, entries, total: entries.length, next: null, publishedAt: cs.publishedAt, publishedBy: { kind: ingrid.kind, id: ingrid.id, client: null, name: ingrid.name }, visibility: "current" });
    }
    if (action === "compare") {
      // An open changeset (its page reads it for the pages that show its entries without a page of their own): every
      // entry of the demonstration has a page, so none names one.
      const entries = changesetView(cs).entries.map((e) => ({ entry: e.id, type: e.type, title: e.title, kind: e.created ? "created" : "changed", parts: [], pages: [], changedAgain: null, beforeMissing: false, shownOn: null }));
      return ok({ changeset: cs.id, state: cs.state, entries, total: entries.length, next: null, publishedAt: null, publishedBy: null, visibility: "current" });
    }
    if (action === "validate") return ok({ valid: true, problem: null, contentHash: contentHash(cs.id), problems: [], problemCount: 0 });
    if (action === "entries" && segments[4] === "remove") {
      const entry = segments[3] ?? "";
      const entries = changesetView(cs).entries.filter((e) => e.id !== entry);
      if (!dryRun) {
        if (entry === ids.article && body["move"] === true) moveOut(cs.id);
        else if (entry === ids.article) for (const l of LOCALES) drafts.delete(`${cs.id}|${l}`);
        else extra.removeFrom(entry, cs.id, body["move"] === true);
        cs.version++;
        cs.updatedAt = now();
        notify();
      }
      return ok({ ...changesetView(cs), entries, warnings: [] });
    }
    if (action === "entries" && call.method === "POST") {
      const entry = String(body["entry"] ?? "");
      if (!dryRun) {
        if (body["move"] === true) moveInto(entry, cs.id, Array.isArray(body["parts"]) ? (body["parts"] as string[]) : undefined);
        cs.version++;
        cs.updatedAt = now();
      }
      return ok({ ...changesetView(cs), warnings: [] }, confirmed("ct_add"));
    }
    if (action === "schedule" || action === "unschedule") {
      const publishAt = action === "schedule" && typeof body["publishAt"] === "string" ? body["publishAt"] : null;
      const state = action === "schedule" ? "scheduled" : cs.steps.some((s) => s.kind === "approved") ? "approved" : "open";
      if (!dryRun) Object.assign(cs, { state, publishAt });
      const view = { ...changesetView(cs), state, publishAt, warnings: [] };
      return ok(action === "schedule" ? { changeset: view, warnings: [] } : view, confirmed("ct_schedule"));
    }
    if (action === "abandon") {
      if (!dryRun) {
        cs.state = "abandoned";
        comments.settle(cs.id, false);
      }
      return ok({ ...changesetView(cs), state: "abandoned" }, confirmed("ct_abandon"));
    }
    if (action === "request-review") {
      if (!dryRun) {
        cs.state = "in_review";
        cs.steps.push({ kind: "requested", by: ingrid, at: now(), comment });
      }
      return ok({ ...changesetView(cs), state: "in_review" }, confirmed("ct_review"));
    }
    if (action === "approve") {
      if (!dryRun) {
        cs.state = "approved";
        cs.steps.push({ kind: "approved", by: ingrid, at: now(), comment });
      }
      return ok(changesetView(cs), confirmed("ct_approve"));
    }
    if (action === "reject") {
      if (!dryRun) {
        cs.state = "open";
        cs.steps.push({ kind: "rejected", by: ingrid, at: now(), comment });
      }
      return ok(changesetView(cs), confirmed("ct_reject"));
    }
    if (action === "publish") {
      if (dryRun) return ok(publishPlan(cs, true), confirmed("ct_publish"));
      const plan = publishPlan(cs, false);
      publishLayer(cs.id, partsIn(cs.id));
      extra.publishIn(cs.id);
      comments.settle(cs.id, true);
      cs.state = "published";
      cs.publishedAt = now();
      return ok({ ...plan, changeset: changesetView(cs) });
    }
    return undefined;
  };

  return {
    handler: withOthers((call) => changesetHandler(call) ?? handler(call), others ? atWork : {}),
    store: {
      preview: (layer, locale) => {
        if (layer === PUBLISHED_ONLY) return published[locale] ?? null;
        // A published changeset's side (M24-B2): the version it replaced or published.
        const side = /^(before|after):(.+)$/.exec(layer);
        if (side) {
          const part = comparedParts.get(side[2]!)?.find((p) => p.locale === locale);
          const id = side[1] === "before" ? part?.before : part?.after;
          return id ? (versions.find((v) => v.id === id)?.fields ?? null) : (published[locale] ?? null);
        }
        return fieldsIn(layer, locale);
      },
      subscribe: (listener) => {
        listeners.add(listener);
        return () => void listeners.delete(listener);
      },
    },
  };
}
