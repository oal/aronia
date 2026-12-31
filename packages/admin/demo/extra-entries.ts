// The journal world's other entries: its author, its images and documents (with uploads), and entries the visitor
// creates. Article edits remain in host.ts; this is the in-memory store for everything else the entry editor opens,
// with the same answers the Authoring API gives where the editor reads them. Demonstration content only.
import type { JsonValue } from "@aronia-cms/client";
import { canonical } from "../src/model/diff.js";
import { applyAsPatch, type Change, type ListOp } from "../src/model/patch.js";
import { leaseAnswer } from "../testing/live.js";
import { fixtureMediaDataUrl, fixturePlayableType, fixtureWav, fixtureWebm, mediaAnswer } from "../testing/fixtures.js";
import type { Answer, Call, Json } from "../testing/fakeHost.js";
import type { Actor, Fields } from "./content.js";
import { photos } from "./photos.js";

const BASE = "/api/authoring/v1";
type Row = { [key: string]: Json };

const ok = (body: Json, headers?: { [name: string]: string }): Answer => ({ status: 200, body, ...(headers === undefined ? {} : { headers }) });
const copy = <T extends Json>(v: T): T => JSON.parse(JSON.stringify(v)) as T;
const now = (): string => new Date().toISOString();
const ago = (minutes: number): string => new Date(Date.now() - minutes * 60_000).toISOString();
const refused = (status: number, code: string, reason: string, detail: string): Answer => ({
  status,
  body: { type: "about:blank", title: "Refused", status, code, reason, detail, hint: "This is a demonstration: entries live in memory for this page." },
});

export interface ExtraEntrySeed {
  id: string;
  type: string;
  localized: boolean;
  fields: Fields;
  createdAt?: string;
  updatedAt?: string;
  publishedAt?: string | null;
  /** Unpublished changes in the shared draft, and who made them (the visitor when left out). */
  draft?: Fields;
  by?: Actor;
}

interface ExtraEntry {
  id: string;
  type: string;
  localized: boolean;
  fields: Map<string, Fields>;
  published: Map<string, Fields>;
  revision: Map<string, number>;
  versions: Row[];
  createdAt: string;
  updatedAt: string;
  publishedAt: string | null;
  deleted: boolean;
  /** Who edited it last. */
  by: Json;
}

export interface BlobInfo {
  sha256: string;
  name: string;
  mediaType: string;
  size: number;
  width: number | null;
  height: number | null;
  duration?: number | null;
  focalPoint?: { x: number; y: number } | null;
  createdAt?: string;
}

/** The journal's own pictures. */
const journalPictures: { [sha: string]: string } = {
  ["b1".repeat(32)]: photos.lake,
  ["b2".repeat(32)]: photos.clouds,
  ["b3".repeat(32)]: photos.tent,
};

function mediaTypeOf(name: string): string {
  const lower = name.toLowerCase();
  if (lower.endsWith(".pdf")) return "application/pdf";
  if (lower.endsWith(".png")) return "image/png";
  if (lower.endsWith(".webp")) return "image/webp";
  if (lower.endsWith(".svg")) return "image/svg+xml";
  if (lower.endsWith(".webm")) return "video/webm";
  if (lower.endsWith(".mp4")) return "video/mp4";
  if (lower.endsWith(".wav")) return "audio/wav";
  if (lower.endsWith(".mp3")) return "audio/mpeg";
  if (lower.endsWith(".avi")) return "video/x-msvideo";
  return "image/jpeg";
}

function hashHex(text: string): string {
  let out = "";
  for (let i = 0; i < 4; i++) {
    let h = 2166136261;
    for (let j = 0; j < text.length; j++) h = Math.imul(h ^ text.charCodeAt(j) ^ (i * 31), 16777619);
    out += (h >>> 0).toString(16).padStart(8, "0");
  }
  return out;
}

const fieldChanges = (before: Fields | null, after: Fields | null): { path: string; before: JsonValue; after: JsonValue }[] => {
  const keys = [...new Set([...Object.keys(before ?? {}), ...Object.keys(after ?? {})])];
  return keys
    .filter((key) => canonical((before?.[key] ?? null) as JsonValue) !== canonical((after?.[key] ?? null) as JsonValue))
    .map((key) => ({ path: key, before: (before?.[key] ?? null) as JsonValue, after: (after?.[key] ?? null) as JsonValue }));
};

export interface ExtraEntriesOptions {
  site: string;
  actor: Actor;
  seed: ExtraEntrySeed[];
  /** Called after a write so the demonstration's preview and other listeners can follow. */
  notify: () => void;
}

export type SyncHandler = (call: Call) => Answer | undefined;

export interface ExtraEntries {
  handler: SyncHandler;
  /** entries.find rows for everything this store owns, in a layer. */
  rows: (layer?: string) => Row[];
  /** Entry ids the store owns (so the journal host can route them here). */
  has: (id: string) => boolean;
  /** Its entries in a changeset. */
  heldIn: (changeset: string) => HeldEntry[];
  /** Moves an entry's shared draft into a changeset (changesets.addEntry with move). */
  moveInto: (id: string, changeset: string, parts?: readonly string[]) => void;
  publishIn: (changeset: string) => void;
  /** Takes what a changeset has of an entry out of it, into the shared draft when `keep` (changesets.removeEntry). */
  removeFrom: (id: string, changeset: string, keep: boolean) => void;
}

/** One of the store's entries as a changeset holds it. */
export interface HeldEntry {
  id: string;
  type: string;
  title: string;
  created: boolean;
  parts: { locale: string | null; revision: number; changes: { path: string; before: JsonValue; after: JsonValue }[]; url: string | null; fields: Fields }[];
}

/** The entry store behind the journal world's non-article entries and uploads. */
export function createExtraEntries(options: ExtraEntriesOptions): ExtraEntries {
  const entries = new Map<string, ExtraEntry>();
  const blobs = new Map<string, BlobInfo>();
  const uploads = new Map<string, BlobInfo>();
  let seq = 0;
  let versionSeq = 0;
  const actorJson: Json = { kind: options.actor.kind, id: options.actor.id, client: options.actor.client, name: options.actor.name };

  const localeKey = (locale: string | null): string => (locale === null ? "" : locale);
  const layerOf = (changeset: unknown): string => (typeof changeset === "string" && changeset.length > 0 ? changeset : "shared");
  const keyOf = (layer: string, locale: string | null): string => `${layer}|${localeKey(locale)}`;
  const titleOf = (entry: Pick<ExtraEntry, "type">, fields: Fields): string => {
    if (entry.type === "author") return typeof fields["name"] === "string" ? fields["name"] : "Author";
    if (entry.type === "image") return typeof fields["alt"] === "string" ? fields["alt"] : "Untitled image";
    if (entry.type === "document") return typeof fields["title"] === "string" ? fields["title"] : "Untitled document";
    if (typeof fields["heading"] === "string") return fields["heading"];
    if (typeof fields["title"] === "string") return fields["title"];
    return "Untitled";
  };
  const blobOf = (fields: Fields | null | undefined): BlobInfo | null => {
    const blob = fields?.["blob"];
    if (typeof blob !== "object" || blob === null || Array.isArray(blob)) return null;
    const b = blob as Row;
    if (typeof b["sha256"] !== "string") return null;
    const known = blobs.get(b["sha256"]) ?? uploads.get(b["sha256"]);
    return {
      sha256: b["sha256"],
      name: typeof b["name"] === "string" ? b["name"] : (known?.name ?? "file"),
      mediaType: typeof b["mediaType"] === "string" ? b["mediaType"] : (known?.mediaType ?? "image/jpeg"),
      size: typeof b["size"] === "number" ? b["size"] : (known?.size ?? 2048),
      width: b["width"] === null ? null : typeof b["width"] === "number" ? b["width"] : (known?.width ?? 1400),
      height: b["height"] === null ? null : typeof b["height"] === "number" ? b["height"] : (known?.height ?? 934),
      focalPoint: (typeof b["focalPoint"] === "object" && b["focalPoint"] !== null && !Array.isArray(b["focalPoint"]) ? (b["focalPoint"] as { x: number; y: number }) : (known?.focalPoint ?? null)),
    };
  };
  const blobField = (info: BlobInfo): Row => ({
    sha256: info.sha256,
    name: info.name,
    mediaType: info.mediaType,
    size: info.size,
    width: info.width,
    height: info.height,
    focalPoint: info.focalPoint ?? null,
  });

  const addVersion = (entry: ExtraEntry, locale: string | null, kind: "published" | "checkpoint", fields: Fields, reason: string | null, note: string | null, changeset: string | null): Row => {
    const id = `0195f3b0-ca00-7000-8000-${(++versionSeq).toString(16).padStart(12, "0")}`;
    const number = entry.versions.filter((v) => v["locale"] === locale).length + 1;
    const version: Row = { id, number, locale, kind, reason, note, changeset, actor: actorJson, createdAt: now(), parents: [], current: kind === "published", fields: copy(fields) };
    for (const other of entry.versions) if (other["locale"] === locale && other["kind"] === "published") other["current"] = false;
    entry.versions.unshift(version);
    return version;
  };
  const versionItem = (v: Row): Row => ({
    id: v["id"] ?? null,
    number: v["number"] ?? 1,
    locale: v["locale"] ?? null,
    kind: v["kind"] ?? null,
    reason: v["reason"] ?? null,
    note: v["note"] ?? null,
    changeset: v["changeset"] ?? null,
    actor: v["actor"] ?? null,
    createdAt: v["createdAt"] ?? null,
    parents: v["parents"] ?? [],
    current: v["current"] === true,
  });

  // The seeded pictures can be fetched by their blob URL.
  for (const [sha, name, size] of [
    ["b1".repeat(32), "lake.jpg", 81_711],
    ["b2".repeat(32), "clouds.jpg", 36_494],
    ["b3".repeat(32), "tent.jpg", 97_180],
    ["b4".repeat(32), "weekend-guide.pdf", 1_024_000],
  ] as const) {
    const pdf = name.endsWith(".pdf");
    blobs.set(sha, { sha256: sha, name, mediaType: pdf ? "application/pdf" : "image/jpeg", size, width: pdf ? null : 1400, height: pdf ? null : 934, focalPoint: null });
  }
  for (const seed of options.seed) {
    const fields = copy(seed.fields);
    const blob = blobOf(fields);
    if (blob && fields["blob"]) fields["blob"] = blobField(blob);
    const entry: ExtraEntry = {
      id: seed.id,
      type: seed.type,
      localized: seed.localized,
      fields: new Map(),
      published: new Map(),
      revision: new Map(),
      versions: [],
      createdAt: seed.createdAt ?? ago(60 * 24 * 20),
      updatedAt: seed.updatedAt ?? ago(60 * 6),
      publishedAt: seed.publishedAt === undefined ? ago(60 * 24 * 2) : seed.publishedAt,
      deleted: false,
      by: seed.by ? { kind: seed.by.kind, id: seed.by.id, client: seed.by.client, name: seed.by.name } : actorJson,
    };
    const k = keyOf("shared", seed.localized ? "en" : null);
    entry.fields.set(k, copy(fields));
    entry.published.set(k, copy(fields));
    entry.revision.set(k, 2);
    if (entry.publishedAt !== null) addVersion(entry, seed.localized ? "en" : null, "published", fields, null, null, null);
    if (seed.draft) entry.fields.set(k, { ...copy(fields), ...copy(seed.draft) });
    entries.set(seed.id, entry);
  }

  const fieldsOf = (entry: ExtraEntry, layer: string, locale: string | null): Fields | null => {
    const k = keyOf(layer, locale);
    return entry.fields.get(k) ?? (layer !== "shared" ? entry.fields.get(keyOf("shared", locale)) : undefined) ?? entry.published.get(keyOf("shared", locale)) ?? entry.published.get(k) ?? null;
  };
  const publishedOf = (entry: ExtraEntry, locale: string | null): Fields | null => entry.published.get(keyOf("shared", locale)) ?? null;
  const statusOf = (entry: ExtraEntry, layer: string, locale: string | null): "published" | "unpublished" | "changed" => {
    if (entry.deleted) return "unpublished";
    const live = publishedOf(entry, locale);
    const draft = fieldsOf(entry, layer, locale);
    if (draft === null) return "unpublished";
    if (live === null) return "unpublished";
    return fieldChanges(live, draft).length > 0 ? "changed" : "published";
  };
  const localesOf = (entry: ExtraEntry): (string | null)[] => (entry.localized ? ["en", "nb"] : [null]);
  const urlOf = (entry: ExtraEntry, fields: Fields): string | null => {
    if (entry.type !== "article") return null;
    const slug = typeof fields["slug"] === "string" ? fields["slug"] : "untitled";
    return `/journal/${slug}`;
  };
  const viewOf = (entry: ExtraEntry, layer: string, locale: string | null): Row | null => {
    const fields = fieldsOf(entry, layer, locale);
    if (fields === null) return null;
    const live = publishedOf(entry, locale);
    const locales = entry.localized ? ["en", "nb"].filter((l) => fieldsOf(entry, layer, l) !== null || l === "en") : [];
    return {
      id: entry.id,
      type: entry.type,
      locale: entry.localized ? (locale ?? "en") : null,
      sys: {
        site: entry.localized ? options.site : null,
        version: null,
        revision: entry.revision.get(keyOf(layer, locale)) ?? 2,
        status: statusOf(entry, layer, locale),
        title: titleOf(entry, fields),
        url: urlOf(entry, fields),
        locales,
        createdAt: entry.createdAt,
        updatedAt: entry.updatedAt,
        publishedAt: entry.publishedAt,
        firstPublishedAt: entry.publishedAt,
        parent: null,
        leases: [],
      },
      fields: copy(fields),
    };
  };
  const findRow = (entry: ExtraEntry, layer: string, locale: string | null): Row => {
    const fields = fieldsOf(entry, layer, locale) ?? {};
    const blob = blobOf(fields);
    return {
      id: entry.id,
      type: entry.type,
      locale: entry.localized ? (locale ?? "en") : null,
      title: titleOf(entry, fields),
      status: statusOf(entry, layer, locale),
      site: entry.type === "author" ? null : entry.type === "article" ? options.site : null,
      url: urlOf(entry, fields),
      locales: entry.localized ? ["en", "nb"] : [],
      parent: null,
      updatedAt: entry.updatedAt,
      lastEdit: { at: entry.updatedAt, by: entry.by },
      leases: [],
      hasDraftChanges: statusOf(entry, layer, locale) !== "published",
      ...(blob ? { asset: blobField(blob) } : {}),
      ...(entry.deleted ? { deleted: true } : {}),
    };
  };
  const entryLocale = (entry: ExtraEntry, requested: string | null): string | null => (entry.localized ? (requested === "nb" ? "nb" : "en") : null);

  const publish = (entry: ExtraEntry, layer: string, locale: string | null, dryRun: boolean): Answer => {
    const before = publishedOf(entry, locale);
    const draft = fieldsOf(entry, layer, locale);
    if (draft === null) return refused(404, "not_found", "variantNotFound", "The entry has nothing to publish in that language here.");
    const changes = fieldChanges(before, draft);
    const warnings: Json = changes.length === 0 ? [{ code: "nothingToPublish", path: null, message: "The entry is published as it is.", count: null, entries: null }] : [];
    if (dryRun) return ok({ entry: viewOf(entry, layer, locale), draft: null, changes, sideEffects: [], warnings, links: { preview: null, admin: null, live: null }, undo: null }, { "aronia-confirm-token": "ct_publish" });
    entry.published.set(keyOf("shared", locale), copy(draft));
    entry.fields.set(keyOf("shared", locale), copy(draft));
    if (layer !== "shared") entry.fields.delete(keyOf(layer, locale));
    const revision = (entry.revision.get(keyOf(layer, locale)) ?? 2) + 1;
    entry.revision.set(keyOf("shared", locale), revision);
    entry.updatedAt = now();
    entry.publishedAt = now();
    addVersion(entry, locale, "published", draft, null, null, layer === "shared" ? null : layer);
    options.notify();
    return ok({ entry: viewOf(entry, "shared", locale), draft: null, changes, sideEffects: [], warnings: [], links: { preview: null, admin: null, live: null }, undo: null });
  };

  const handler: SyncHandler = (call: Call): Answer | undefined => {
    const url = new URL(call.path, "https://journal.example.com");
    const path = url.pathname;
    const q = url.searchParams;
    const body = (call.body ?? {}) as Row;
    const dry = q.get("dryRun") === "true";

    // ---- Uploads ----
    if (path === `${BASE}/uploads` && call.method === "POST") {
      const name = call.file ?? "upload.jpg";
      const mediaType = mediaTypeOf(name);
      const sha = hashHex(`${name}|${++seq}|${Date.now()}`);
      const info: BlobInfo = { sha256: sha, name, mediaType, size: 184_320, width: mediaType.startsWith("image/") ? 1400 : null, height: mediaType.startsWith("image/") ? 934 : null, duration: null, createdAt: now() };
      uploads.set(sha, info);
      return { status: 201, body: { blob: info as unknown as Json, created: true } };
    }
    const uploadFile = new RegExp(`^${BASE}/uploads/([^/]+)/file$`).exec(path);
    if (uploadFile && call.method === "GET") {
      const sha = decodeURIComponent(uploadFile[1] ?? "");
      const info = blobs.get(sha) ?? uploads.get(sha);
      if (!info) return refused(404, "not_found", "blob", "No file has that fingerprint.");
      if (info.mediaType === "application/pdf") return ok("<html><body>Demonstration PDF</body></html>" as Json, { "content-type": "text/html" });
      return { status: 200, file: journalPictures[sha] ?? photos.lake };
    }
    const uploadLink = new RegExp(`^${BASE}/uploads/([^/]+)/link$`).exec(path);
    if (uploadLink && call.method === "GET") {
      const sha = decodeURIComponent(uploadLink[1] ?? "");
      const info = blobs.get(sha) ?? uploads.get(sha);
      if (!info) return refused(404, "not_found", "blob", "No file has that fingerprint.");
      const playable = fixturePlayableType(info.mediaType);
      const media = playable === null ? null : fixtureMediaDataUrl(playable);
      return ok({ url: media ?? `${BASE}/uploads/${sha}/content?access=4102444800~demo`, expiresAt: "2100-01-01T00:00:00Z" });
    }
    const uploadContent = new RegExp(`^${BASE}/uploads/([^/]+)/content$`).exec(path);
    if (uploadContent && call.method === "GET") {
      const sha = decodeURIComponent(uploadContent[1] ?? "");
      const info = blobs.get(sha) ?? uploads.get(sha);
      if (!info) return refused(404, "not_found", "blob", "No file has that fingerprint.");
      if (info.mediaType.startsWith("audio/")) return mediaAnswer(fixtureWav(), "audio/wav", call.range, info.name);
      if (info.mediaType.startsWith("video/")) return mediaAnswer(fixtureWebm(), "video/webm", call.range, info.name);
      return refused(404, "not_found", "blob", "No media file has that fingerprint.");
    }
    const uploadGet = new RegExp(`^${BASE}/uploads/([^/]+)$`).exec(path);
    if (uploadGet && call.method === "GET") {
      const sha = decodeURIComponent(uploadGet[1] ?? "");
      const info = blobs.get(sha) ?? uploads.get(sha);
      return info ? ok(info as unknown as Json) : refused(404, "not_found", "blob", "No file has that fingerprint.");
    }

    // ---- Entry creation ----
    if (path === `${BASE}/entries` && call.method === "POST") {
      const type = typeof body["type"] === "string" ? body["type"] : "";
      const localized = type === "article";
      const locale = localized ? (typeof body["locale"] === "string" && body["locale"].length > 0 ? body["locale"] : "en") : null;
      const id = `0195f3b0-0000-7000-8000-${(0xc000 + ++seq).toString(16).padStart(12, "0")}`;
      const fields: Fields = copy(((body["fields"] as Row | undefined) ?? {}) as Fields);
      const blob = blobOf(fields);
      if (blob) {
        const info = uploads.get(blob.sha256) ?? blobs.get(blob.sha256) ?? blob;
        blobs.set(info.sha256, info);
        fields["blob"] = blobField(info);
      }
      if (type === "image" && typeof fields["alt"] !== "string") fields["alt"] = "";
      if (type === "document" && typeof fields["title"] !== "string") fields["title"] = "";
      const entry: ExtraEntry = {
        id,
        type,
        localized,
        fields: new Map(),
        published: new Map(),
        revision: new Map(),
        versions: [],
        createdAt: now(),
        updatedAt: now(),
        publishedAt: null,
        deleted: false,
        by: actorJson,
      };
      const layer = layerOf(body["changeset"] ?? (body["target"] === "shared" ? null : body["changeset"]));
      const k = keyOf(layer, locale);
      entry.fields.set(k, fields);
      entry.revision.set(k, 1);
      entries.set(id, entry);
      options.notify();
      return {
        status: 201,
        body: {
          entry: viewOf(entry, layer, locale),
          target: { kind: layer === "shared" ? "shared" : "changeset" },
          draft: { revision: 1, changedFields: Object.keys(fields), conflicts: [] },
          changes: [],
          sideEffects: [],
          warnings: [],
        },
      };
    }

    // ---- Entries ----
    const match = new RegExp(`^${BASE}/entries/([^/]+)(/.*)?$`).exec(path);
    if (!match) return undefined;
    const id = decodeURIComponent(match[1] ?? "");
    const entry = entries.get(id);
    if (!entry) return undefined;
    const rest = match[2] ?? "";
    const layer = layerOf(call.method === "GET" ? q.get("changeset") : body["changeset"]);
    const locale = entryLocale(entry, typeof (call.method === "GET" ? q.get("locale") : body["locale"]) === "string" ? String(call.method === "GET" ? q.get("locale") : body["locale"]) : null);

    if (rest === "" && call.method === "GET") {
      const view = viewOf(entry, layer, locale);
      return view ? ok(view) : refused(404, "not_found", "variantNotFound", "The entry has no variant in that language here.");
    }
    if (rest === "" && call.method === "PATCH") {
      const before = fieldsOf(entry, layer, locale);
      if (before === null) return refused(404, "not_found", "variantNotFound", "The entry has no variant in that language here.");
      const patch = body as { set?: { [path: string]: JsonValue }; unset?: string[]; ops?: ListOp[] };
      const changes: Change[] = [
        ...Object.entries(patch.set ?? {}).map(([path, value]): Change => ({ kind: "set", path, value, base: undefined })),
        ...(patch.unset ?? []).map((path): Change => ({ kind: "unset", path, value: null, base: undefined })),
        ...(patch.ops ?? []).map((op): Change => ({ kind: "op", op })),
      ];
      const next = applyAsPatch(before as { [key: string]: JsonValue }, changes) as Fields;
      const touched = [...new Set(changes.map((c) => (c.kind === "op" ? c.op.path : c.path).split(/[.[]/)[0] ?? ""))].filter((f) => f.length > 0);
      if (!dry) {
        entry.fields.set(keyOf(layer, locale), next);
        entry.revision.set(keyOf(layer, locale), (entry.revision.get(keyOf(layer, locale)) ?? 2) + 1);
        entry.updatedAt = now();
        entry.by = actorJson;
        options.notify();
      }
      const view = viewOf(entry, layer, locale)!;
      return ok({ entry: dry ? { ...view, fields: copy(next) } : view, draft: { revision: entry.revision.get(keyOf(layer, locale)) ?? 2, changedFields: fieldChanges(publishedOf(entry, locale), next).map((c) => c.path), conflicts: [] }, warnings: [] });
    }
    if (rest === "/validate") return { status: 200, body: { valid: true, problem: null, problems: [], problemCount: 0 } };
    if (rest === "/publish" && call.method === "POST") {
      const named = Array.isArray(body["locales"]) && entry.localized ? (body["locales"] as string[]) : [locale];
      const going = named.filter((at) => fieldChanges(publishedOf(entry, at), fieldsOf(entry, layer, at) ?? {}).length > 0);
      const answers = (going.length > 0 ? going : [named[0] ?? locale]).map((at) => publish(entry, layer, at, dry));
      const first = answers[0]!;
      if (first.status !== 200 || !("body" in first)) return first;
      const parts = going.map((at) => ({ locale: at, version: `v-${entry.id}`, number: 2 }));
      const changes = answers.flatMap((one) => (one && "body" in one ? ((one.body as Row)["changes"] as Json[]) : []));
      return { ...first, body: { ...(first.body as Row), changes, unchanged: going.length === 0, published: going.length === 0 ? null : { version: `v-${entry.id}`, number: 2, routes: [], parts, locales: going } } as unknown as Json };
    }
    if (rest === "/discard" || rest === "/drafts/discard") {
      const changes = fieldChanges(fieldsOf(entry, layer, locale), publishedOf(entry, locale));
      if (dry) return ok({ entry: viewOf(entry, layer, locale), target: { kind: layer === "shared" ? "shared" : "changeset" }, discarded: [{ locale }], changes }, { "aronia-confirm-token": "ct_discard" });
      entry.fields.delete(keyOf(layer, locale));
      const view = viewOf(entry, layer, locale)!;
      options.notify();
      return ok({ entry: view, target: { kind: layer === "shared" ? "shared" : "changeset" }, discarded: [{ locale }], changes });
    }
    if (rest === "/leases") {
      return ok(leaseAnswer(id, call, [], { locale, changeset: layer === "shared" ? null : layer }));
    }
    if (rest === "/leases/release") return ok(leaseAnswer(id, call));
    if (rest === "/references") return ok({ items: [], next: null });
    if (rest === "/drafts") {
      const items = localesOf(entry).flatMap((locale) => {
        const draft = entry.fields.get(keyOf("shared", locale));
        return draft === undefined ? [] : [{ changeset: null, locale, revision: entry.revision.get(keyOf("shared", locale)) ?? 2, changedFields: fieldChanges(publishedOf(entry, locale), draft).map((c) => c.path), conflicts: 0, updatedBy: entry.by, updatedAt: entry.updatedAt }];
      });
      return ok({ entry: entry.id, items, changes: [] } as unknown as Json);
    }
    if (rest === "/events") return ok({ items: [], next: null });
    if (rest === "/versions" && call.method === "GET") {
      const versions = entry.versions.filter((v) => entry.localized ? v["locale"] === locale : true);
      // A version here holds the whole entry, so each is one part. The ones before it are after it in the list.
      const whole = (v: Row, at: number): Json => {
        const before = versions.slice(at + 1).find((o) => o["kind"] === "published" || o["changeset"] === v["changeset"]);
        return [{ id: v["id"] ?? null, number: v["number"] ?? 1, locale: v["locale"] ?? null, current: v["current"] === true, made: true, first: before === undefined, changedFields: before === undefined ? [] : fieldChanges(before["fields"] as Fields, v["fields"] as Fields).map((c) => c.path) }];
      };
      return ok({ items: versions.map((v, at) => ({ ...versionItem(v), whole: whole(v, at) })), next: null });
    }
    const versionRestore = new RegExp(`^/versions/([^/]+)/restore$`).exec(rest);
    if (versionRestore) {
      const v = entry.versions.find((x) => x["id"] === versionRestore[1]);
      if (!v) return refused(404, "not_found", "versionNotFound", "No version has that id.");
      const whole = copy(v["fields"] as Fields);
      const only = Array.isArray(body["fields"]) ? body["fields"].filter((f): f is string => typeof f === "string") : null;
      const fields = only === null ? whole : ({ ...fieldsOf(entry, layer, locale), ...Object.fromEntries(only.map((f) => [f, whole[f] ?? null])) } as Fields);
      const changes = fieldChanges(fieldsOf(entry, layer, locale), fields);
      if (dry) return ok({ entry: viewOf(entry, layer, locale), target: { kind: layer === "shared" ? "shared" : "changeset" }, draft: { revision: 1, changedFields: changes.map((c) => c.path), conflicts: [] }, changes, sideEffects: [], unchanged: changes.length === 0, warnings: [] }, { "aronia-confirm-token": "ct_restore" });
      entry.fields.set(keyOf(layer, locale), fields);
      entry.revision.set(keyOf(layer, locale), (entry.revision.get(keyOf(layer, locale)) ?? 2) + 1);
      entry.updatedAt = now();
      options.notify();
      return ok({ entry: viewOf(entry, layer, locale), target: { kind: layer === "shared" ? "shared" : "changeset" }, draft: { revision: entry.revision.get(keyOf(layer, locale)) ?? 2, changedFields: changes.map((c) => c.path), conflicts: [] }, changes, sideEffects: [], unchanged: changes.length === 0, warnings: [] });
    }
    const versionGet = new RegExp(`^/versions/([^/]+)$`).exec(rest);
    if (versionGet && call.method === "GET") {
      const v = entry.versions.find((x) => x["id"] === versionGet[1]);
      return v ? ok({ entry: id, type: entry.type, version: versionItem(v), parent: null, fields: copy(v["fields"] as Fields) }) : refused(404, "not_found", "versionNotFound", "No version has that id.");
    }
    if (rest === "/checkpoints" && call.method === "POST") {
      const fields = fieldsOf(entry, layer, locale);
      if (fields === null) return refused(404, "not_found", "variantNotFound", "The entry has no variant in that language here.");
      const v = addVersion(entry, locale, "checkpoint", fields, "manual", typeof body["note"] === "string" && body["note"].length > 0 ? body["note"] : null, layer === "shared" ? null : layer);
      return { status: 201, body: { entry: id, target: { kind: layer === "shared" ? "shared" : "changeset" }, versions: [versionItem(v)] } };
    }
    if (rest === "/diff" && call.method === "GET") {
      const from = q.get("from") ?? "published";
      const to = q.get("to") ?? "draft";
      const before = from === "published" ? publishedOf(entry, locale) : fieldsOf(entry, layer, locale);
      const after = to === "published" ? publishedOf(entry, locale) : fieldsOf(entry, layer, locale);
      return ok({ entry: id, type: entry.type, from, to, parts: [{ locale, before: before !== null, after: after !== null, changes: fieldChanges(before, after) }] });
    }
    return undefined;
  };

  return {
    handler,
    has: (id) => entries.has(id),
    // One only a changeset has isn't in another layer.
    rows: (layer = "shared") => [...entries.values()].filter((e) => !e.deleted && localesOf(e).some((l) => fieldsOf(e, layer, l) !== null)).map((e) => {
      const locale = e.localized ? "en" : null;
      return findRow(e, layer, locale);
    }),
    heldIn: (changeset) =>
      [...entries.values()].flatMap((entry): HeldEntry[] => {
        const parts = localesOf(entry).flatMap((locale) => {
          const fields = entry.fields.get(keyOf(changeset, locale));
          if (fields === undefined) return [];
          return [{ locale, revision: entry.revision.get(keyOf(changeset, locale)) ?? 1, changes: fieldChanges(publishedOf(entry, locale), fields), url: urlOf(entry, fields), fields }];
        });
        return parts.length === 0 ? [] : [{ id: entry.id, type: entry.type, title: titleOf(entry, parts[0]!.fields), created: entry.published.size === 0, parts }];
      }),
    moveInto: (id, changeset, parts) => {
      const entry = entries.get(id);
      if (!entry) return;
      for (const locale of localesOf(entry)) {
        if (parts !== undefined && !parts.includes(locale ?? "invariant")) continue;
        const from = keyOf("shared", locale);
        const draft = entry.fields.get(from);
        if (draft === undefined || fieldChanges(publishedOf(entry, locale), draft).length === 0) continue;
        entry.fields.set(keyOf(changeset, locale), draft);
        entry.revision.set(keyOf(changeset, locale), entry.revision.get(from) ?? 2);
        entry.fields.delete(from);
      }
      options.notify();
    },
    removeFrom: (id, changeset, keep) => {
      const entry = entries.get(id);
      if (!entry) return;
      for (const locale of localesOf(entry)) {
        const from = keyOf(changeset, locale);
        const draft = entry.fields.get(from);
        if (keep && draft !== undefined) {
          entry.fields.set(keyOf("shared", locale), draft);
          entry.revision.set(keyOf("shared", locale), entry.revision.get(from) ?? 2);
        }
        entry.fields.delete(from);
      }
      if (entry.fields.size === 0 && entry.published.size === 0) entry.deleted = true;
    },
    publishIn: (changeset) => {
      for (const entry of entries.values()) for (const locale of localesOf(entry)) if (entry.fields.has(keyOf(changeset, locale))) publish(entry, changeset, locale, false);
    },
  };
}
