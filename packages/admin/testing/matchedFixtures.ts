// The small matched list the admin tests and stories use: a localized checklist whose items are the same in every
// language, each with its own text and an invariant short name. Its host answers the Authoring API as the core does
// for the parts the admin reads: reads per language, writes that carry item changes to the other languages,
// per-language publish dry runs and validation. Never imported by the app.
import type { JsonValue } from "@aronia-cms/client";
import { applyAsPatch, type Change, type ListOp } from "../src/model/patch.js";
import { isObject, type JsonObject } from "../src/model/diff.js";
import { leaseAnswer, liveOperations } from "./live.js";
import { accessOf, type Answer, type Call, type Handler, type Json } from "./fakeHost.js";

const BASE = "/api/authoring/v1";

export const matchedIds = {
  checklist: "0195f3b0-0000-7000-8000-0000000f0001",
} as const;

export const matchedManifest: Json = {
  types: [
    {
      key: "checklist",
      kind: "entry",
      name: "Checklist",
      label: "Checklist",
      localized: true,
      titleField: "title",
      fields: [
        { key: "title", kind: "text", label: "Title", required: true, localized: true, nullable: false },
        { key: "items", kind: "components", label: "Items", localized: true, matched: true, default: [], components: ["checklistItem"] },
      ],
    },
    {
      key: "checklistItem",
      kind: "component",
      name: "Checklist item",
      label: "Item",
      fields: [
        { key: "text", kind: "text", label: "Text", required: true, nullable: true },
        { key: "shortName", kind: "text", label: "Short name", matchedInvariant: true, nullable: true },
      ],
    },
  ],
  objects: [],
  enums: [],
  labels: {
    nb: {
      checklist: "Sjekkliste",
      "checklist.title": "Tittel",
      "checklist.items": "Punkter",
      checklistItem: "Punkt",
      "checklistItem.text": "Tekst",
      "checklistItem.shortName": "Kortnavn",
    },
  },
};

/** The checklist as an ordinary type with languages: its list is each language's own, and one field is shared by them all. */
export const ordinaryManifest = (): Json => {
  const copy = clone(matchedManifest as JsonValue) as unknown as { types: { key: string; fields: { [key: string]: JsonValue }[] }[] };
  for (const type of copy.types) for (const field of type.fields) for (const mark of ["matched", "matchedInvariant"]) delete field[mark];
  copy.types[0]!.fields.push({ key: "contact", kind: "text", label: "Contact", nullable: true });
  return copy as unknown as Json;
};

const TEXTS: { [locale: string]: [string, string] } = {
  en: ["Passport", "Tickets"],
  nb: ["Pass", "Billetter"],
  sv: ["Pass", "Biljetter"],
};
const TITLES: { [locale: string]: string } = { en: "Packing list", nb: "Pakkeliste", sv: "Packlista" };

const clone = <T extends JsonValue>(value: T): T => JSON.parse(JSON.stringify(value)) as T;

function matchedFields(locale: string, missing = false): JsonObject {
  const [first, second] = TEXTS[locale] ?? [`Text ${locale}`, `More ${locale}`];
  return {
    title: TITLES[locale] ?? `Checklist ${locale}`,
    items: [
      { key: "a1", type: "checklistItem", sys: { ref: null }, fields: { text: first, shortName: "first" } },
      { key: "a2", type: "checklistItem", sys: { ref: null }, fields: { text: missing ? null : (second ?? ""), shortName: "second" } },
    ],
  };
}

/** The world a matched checklist lives in: its drafts by language, and its host's answers. */
export interface MatchedWorld {
  locales: string[];
  fields: { [locale: string]: JsonObject };
  revision: number;
  /** sys.rights as the core gives it to a grant limited to some languages (undefined: unlimited). */
  rights?: { variant: string[]; invariant: string[]; matchedItems?: boolean };
  /** The checklist is a page with a route of its own, so the editor shows its preview. */
  page?: boolean;
  /** Other entries the publish dialog lists as the person's edits. */
  others?: readonly { id: string; title: string }[];
  /** Warnings the addEntry move answers with (languagesEntered, textsLost). */
  addEntryWarnings?: Json[];
  /** Warnings entries.update answers with. */
  writeWarnings?: Json[];
  /** Warnings the undo write answers with, and no restored texts when it has them. */
  undoWarnings?: Json[];
  /** Its languages have lists of their own, as most types do. */
  ordinary?: boolean;
  /** The fields all languages share have changes. */
  shared?: boolean;
  /** The languages with changes (left out: all of them), those that were never on the site, and those with a choice to make. */
  drafted?: string[];
  neverLive?: string[];
  conflicts?: string[];
  /** The languages Kari has open. */
  leased?: string[];
  /** Each language's draft revision, where it isn't the world's. */
  revisions?: { [locale: string]: number };
}

export function matchedWorld(
  options: Partial<Pick<MatchedWorld, "ordinary" | "shared" | "drafted" | "neverLive" | "conflicts" | "leased" | "revisions">> & {
    locales?: string[];
    missing?: string[];
    rights?: { variant: string[]; invariant: string[]; matchedItems?: boolean };
    page?: boolean;
    others?: readonly { id: string; title: string }[];
    addEntryWarnings?: Json[];
    writeWarnings?: Json[];
    undoWarnings?: Json[];
  } = {},
): MatchedWorld {
  const locales = options.locales ?? ["en", "nb"];
  const fields: { [locale: string]: JsonObject } = {};
  for (const locale of locales) {
    fields[locale] = matchedFields(locale, (options.missing ?? []).includes(locale));
  }
  const { ordinary, shared, drafted, neverLive, conflicts, leased, revisions } = options;
  return {
    locales,
    fields,
    revision: 3,
    ...Object.fromEntries(Object.entries({ ordinary, shared, drafted, neverLive, conflicts, leased, revisions }).filter(([, value]) => value !== undefined)),
    ...(options.rights ? { rights: options.rights } : {}),
    ...(options.page ? { page: true } : {}),
    ...(options.others ? { others: options.others } : {}),
    ...(options.addEntryWarnings ? { addEntryWarnings: options.addEntryWarnings } : {}),
    ...(options.writeWarnings ? { writeWarnings: options.writeWarnings } : {}),
    ...(options.undoWarnings ? { undoWarnings: options.undoWarnings } : {}),
  };
}

/** The manifest with the checklist as a page, for tests of the preview beside the form. */
function matchedManifestFor(world: MatchedWorld): Json {
  const manifest = world.ordinary ? ordinaryManifest() : matchedManifest;
  if (!world.page) return manifest;
  const copy = JSON.parse(JSON.stringify(manifest)) as { types: { key: string; [key: string]: JsonValue }[] };
  for (const type of copy.types) if (type.key === "checklist") type["route"] = { pattern: "/checklists/{slug}" };
  return copy as unknown as Json;
}

const operations = [
  "access.mine",
  "schema.get",
  "sites.list",
  "entries.find",
  "entries.get",
  "entries.update",
  "entries.addLocale",
  "entries.publish",
  "entries.approvers",
  "entries.validate",
  "entries.diff",
  "entries.events",
  "entries.versions",
  "entries.getVersion",
  "entries.whereUsed",
  "entries.create",
  "drafts.lease",
  "drafts.releaseLease",
  ...liveOperations,
  "drafts.list",
  "drafts.checkpoint",
  "drafts.discard",
  "drafts.resolveConflicts",
  "changesets.create",
  "changesets.get",
  "changesets.list",
  "changesets.addEntry",
  "changesets.requestReview",
  "changesets.schedule",
  "changesets.validate",
  "changesets.removeEntry",
  "changesets.publish",
  "changesets.diff",
  "preview.createToken",
  "uploads.create",
];

const ago = (minutes: number) => new Date(Date.parse("2026-11-29T10:00:00Z") - minutes * 60_000).toISOString();
const kari = { kind: "user", id: "kari@example.com", client: "aronia-admin", name: "Kari Nordmann" };
const ola = { kind: "user", id: "ola@example.com", client: "aronia-admin", name: "Ola Nordmann" };

const missingErrors = (world: MatchedWorld, locale: string): Json[] => {
  const fields = world.fields[locale] ?? {};
  const items = Array.isArray(fields["items"]) ? fields["items"] : [];
  const errors: Json[] = [];
  items.forEach((item, index) => {
    if (!isObject(item)) return;
    const inner = isObject(item["fields"]) ? item["fields"] : {};
    if (typeof inner["text"] !== "string" || inner["text"].trim().length === 0) {
      errors.push({
        pointer: `/fields/items/${index}/fields/text`,
        code: "requiredMissing",
        message: `'text' is required to publish in '${locale}'`,
        entry: matchedIds.checklist,
        locale,
      });
    }
  });
  return errors;
};

/** What the other languages held before an undo, put beside what they hold now: current items and values win, missing ones come back. */
function withRestore(current: JsonValue | undefined, saved: JsonValue): JsonValue {
  if (current === null || current === undefined) return clone(saved);
  if (Array.isArray(current) && Array.isArray(saved)) {
    const out = current.map((item) => clone(item));
    for (const item of saved) {
      if (isObject(item) && typeof item["key"] === "string") {
        const at = out.findIndex((one) => isObject(one) && one["key"] === item["key"]);
        if (at >= 0) out[at] = withRestore(out[at], item);
        else out.push(clone(item));
      }
    }
    return out;
  }
  if (isObject(current) && isObject(saved)) {
    const out: JsonObject = clone(current);
    for (const [key, value] of Object.entries(saved)) out[key] = key in out ? withRestore(out[key], value) : clone(value);
    return out;
  }
  return clone(current);
}

function carry(world: MatchedWorld, writer: string, before: JsonObject, after: JsonObject): string[] {
  const shape = (fields: JsonObject) =>
    JSON.stringify(
      (Array.isArray(fields["items"]) ? fields["items"] : []).map((item) =>
        isObject(item) ? [item["key"], item["type"], isObject(item["fields"]) ? item["fields"]["shortName"] ?? null : null] : null,
      ),
    );
  if (shape(before) === shape(after)) return [];
  const items = Array.isArray(after["items"]) ? after["items"] : [];
  const changed: string[] = [];
  for (const locale of world.locales) {
    if (locale === writer) continue;
    const other = world.fields[locale] ?? {};
    const previous = Array.isArray(other["items"]) ? other["items"] : [];
    const nextItems = items.map((item) => {
      if (!isObject(item)) return item;
      const key = item["key"] ?? null;
      const found = previous.find((old) => isObject(old) && old["key"] === key);
      const inner = isObject(item["fields"]) ? item["fields"] : {};
      if (found !== undefined && isObject(found)) {
        const oldFields = isObject(found["fields"]) ? found["fields"] : {};
        return { ...clone(found), key, type: item["type"] ?? null, fields: { ...oldFields, ...(inner["shortName"] !== undefined ? { shortName: clone(inner["shortName"]!) } : {}) } };
      }
      return {
        key,
        type: item["type"] ?? null,
        fields: {
          text: null,
          ...(inner["shortName"] !== undefined ? { shortName: clone(inner["shortName"]!) } : {}),
        },
      };
    });
    world.fields[locale] = { ...other, items: nextItems as Json[] };
    changed.push(locale);
  }
  return changed;
}

/** Whether another language lost a text between two states of its matched list. */
function losesText(before: JsonObject, after: JsonObject): boolean {
  const items = (fields: JsonObject) => (Array.isArray(fields["items"]) ? fields["items"] : []).filter(isObject);
  return items(before).some((item) => {
    const text = isObject(item["fields"]) ? item["fields"]["text"] : null;
    if (text === null || text === undefined) return false;
    const now = items(after).find((one) => one["key"] === item["key"] && one["type"] === item["type"]);
    return now === undefined || !isObject(now["fields"]) || now["fields"]["text"] !== text;
  });
}

/** A host answered as the core answers for one matched checklist. */
export function matchedHost(world: MatchedWorld, extra?: Handler): Handler {
  let leases = false;
  let versionCount = 0;
  const versions = new Map<string, { locale: string; fields: JsonObject }>();
  const id = matchedIds.checklist;
  const isDrafted = (locale: string) => (world.drafted ?? world.locales).includes(locale);
  const entry = (locale: string): Json => ({
    id,
    type: "checklist",
    locale,
    sys: {
      site: "main",
      version: null,
      revision: world.revision,
      status: world.neverLive?.includes(locale) ? "unpublished" : isDrafted(locale) || world.shared ? "changed" : "published",
      title: typeof world.fields[locale]?.["title"] === "string" ? (world.fields[locale]!["title"] as string) : null,
      url: world.page ? `/checklists/checklist-${locale}` : null,
      locales: world.locales,
      createdAt: ago(9000),
      updatedAt: ago(5),
      publishedAt: world.neverLive?.includes(locale) ? null : ago(9000),
      firstPublishedAt: world.neverLive?.includes(locale) ? null : ago(9000),
      parent: null,
      leases: (world.leased ?? []).map((at) => ({ locale: at, layer: null, actor: { kind: "user", id: kari.id, client: kari.client }, name: kari.name, since: ago(3), expiresAt: ago(-2) })),
      ...(world.rights ? { rights: world.rights } : {}),
    },
    fields: clone(world.fields[locale] ?? {}),
  });
  const problem = (status: number, code: string, reason: string, detail: string, hint: string, extraBody: { [key: string]: Json } = {}): Answer => ({
    status,
    body: { type: "about:blank", title: "Refused", status, code, reason, detail, hint, ...extraBody },
  });
  const otherEntry = (other: { id: string; title: string }): Json => ({
    id: other.id,
    type: "checklist",
    locale: "en",
    sys: { site: "main", version: null, revision: 1, status: "changed", title: other.title, url: null, locales: ["en"], createdAt: ago(9000), updatedAt: ago(10), publishedAt: null, firstPublishedAt: null, parent: null, leases: [] },
    fields: { title: other.title, items: [] },
  });
  const handler: Handler = async (call: Call): Promise<Answer> => {
    const more = extra ? await extra(call) : undefined;
    if (more) return more;
    const url = new URL(call.path, "https://cms.example.com");
    const path = url.pathname.slice(BASE.length);
    const dry = url.searchParams.get("dryRun") === "true";
    const body = (call.body ?? {}) as { [key: string]: Json };
    if (path === "/access") return { status: 200, body: accessOf({ operations, sites: [{ site: "main", types: [] }] }) };
    if (path === "/schema") return { status: 200, body: { hash: "h", applied: true, appliedHash: "h", manifest: matchedManifestFor(world) } };
    if (path === "/sites")
      return {
        status: 200,
        body: { items: [{ id: "main", locales: world.locales, defaultLocale: world.locales[0] ?? "en", urlStrategy: "localePrefixExceptDefault", origin: null, aliases: [], indexable: false, label: "Library", labels: {} }] },
      };
    if (path === `/entries/${id}` && call.method === "GET") {
      const locale = url.searchParams.get("locale") ?? world.locales[0]!;
      if (!world.locales.includes(locale)) return problem(404, "not_found", "entryNotFound", "No entry has that id here.", "Check the id.");
      return { status: 200, body: entry(locale) };
    }
    if (path === `/entries/${id}` && call.method === "PATCH") {
      const locale = typeof body["locale"] === "string" ? body["locale"] : world.locales[0]!;
      const before = clone(world.fields[locale] ?? {});
      const beforeAll: { [locale: string]: JsonObject } = {};
      for (const at of world.locales) beforeAll[at] = clone(world.fields[at] ?? {});
      const changes: Change[] = [
        ...Object.entries(isObject(body["set"]) ? (body["set"] as JsonObject) : {}).map(([at, value]): Change => ({ kind: "set", path: at, value, base: undefined })),
        ...((Array.isArray(body["unset"]) ? body["unset"] : []) as string[]).map((at): Change => ({ kind: "unset", path: at, value: null, base: undefined })),
        ...((Array.isArray(body["ops"]) ? body["ops"] : []) as ListOp[]).map((op): Change => ({ kind: "op", op })),
      ];
      const after = applyAsPatch(before, changes);
      world.fields[locale] = after;
      // What an undo named for the other languages, taken from their versions.
      if (isObject(body["restoreTexts"]) && world.undoWarnings === undefined) {
        for (const [otherLocale, value] of Object.entries(body["restoreTexts"])) {
          if (typeof value !== "string") continue;
          const saved = versions.get(value);
          if (saved === undefined || saved.locale !== otherLocale) continue;
          world.fields[otherLocale] = withRestore(world.fields[otherLocale] ?? {}, saved.fields) as JsonObject;
        }
      }
      const carried = carry(world, locale, before, after);
      const restoreTexts: { [locale: string]: string | null } = {};
      for (const at of carried) {
        if (losesText(beforeAll[at] ?? {}, world.fields[at] ?? {})) {
          const version = `version-${++versionCount}`;
          versions.set(version, { locale: at, fields: clone(beforeAll[at] ?? {}) });
          restoreTexts[at] = version;
        } else {
          restoreTexts[at] = null;
        }
      }
      world.revision += 1;
      const otherLocales = carried.map((at) => ({ locale: at, revision: world.revision, changedFields: ["items"] }));
      return {
        status: 200,
        body: {
          entry: entry(locale),
          draft: { revision: world.revision, changedFields: ["items"], conflicts: [] },
          changes: [{ path: "items", before: before["items"] ?? null, after: after["items"] ?? null }],
          warnings: isObject(body["restoreTexts"]) && world.undoWarnings !== undefined ? world.undoWarnings : (world.writeWarnings ?? []),
          otherLocales,
          links: { preview: null, admin: null, live: null },
          undo: {
            operation: "entries.update",
            input: {
              entry: id,
              locale,
              ...(carried.length > 0 ? { restoreTexts, undoneRevision: world.revision } : {}),
            },
          },
          unchanged: false,
          dryRun: dry,
        },
      };
    }
    if (path === `/entries/${id}/validate`) {
      const wanted = (Array.isArray(body["locales"]) ? (body["locales"] as string[]) : world.locales).filter(isDrafted);
      const all = wanted.flatMap((locale) => missingErrors(world, locale));
      if (all.length === 0) return { status: 200, body: { valid: true, problem: null, problems: [], problemCount: 0, warnings: [] } };
      const first = {
        code: "validation",
        reason: "requiredMissing",
        title: "The entry can't be published",
        detail: "A required field is empty.",
        hint: "Fill it in, then publish again.",
        fix: null,
        errors: all,
      };
      return { status: 200, body: { valid: false, problem: first, problems: [{ entry: id, problem: first }], problemCount: 1, warnings: [] } };
    }
    if (world.others?.some((other) => path === `/entries/${other.id}/publish`)) {
      const other = world.others.find((one) => path === `/entries/${one.id}/publish`)!;
      return {
        status: 200,
        headers: dry ? { "aronia-confirm-token": "ct_publish" } : {},
        body: {
          entry: otherEntry(other),
          draft: null,
          changes: [{ path: "title", before: null, after: other.title }],
          sideEffects: [],
          warnings: [],
          links: { preview: null, admin: null, live: null },
          undo: null,
          published: { version: "v2", number: 2, routes: [], parts: [{ locale: "en", version: "v2", number: 2 }], locales: ["en"] },
          unchanged: false,
          dryRun: dry,
        },
      };
    }
    if (path === `/entries/${id}/publish`) {
      const wanted = (Array.isArray(body["locales"]) ? (body["locales"] as string[]) : world.locales).filter(isDrafted);
      // As the core does when the languages and the invariant part have nothing pending.
      if (wanted.length === 0 && !world.shared) {
        return {
          status: 200,
          body: {
            entry: entry("en"),
            draft: null,
            changes: [],
            sideEffects: [],
            warnings: [{ code: "nothingToPublish", path: null, message: "The chosen parts have no draft changes; they are already published.", count: null, entries: null }],
            links: { preview: null, admin: null, live: null },
            undo: null,
            unchanged: true,
            dryRun: dry,
          },
        };
      }
      const errors = wanted.flatMap((locale) => [
        ...missingErrors(world, locale),
        ...(world.conflicts?.includes(locale) ? [{ pointer: "/fields/title", code: "fieldConflict", message: "Changed on both sides", entry: id, locale }] : []),
      ]);
      if (errors.length > 0) {
        return problem(422, "validation", String((errors[0] as { code: string }).code), "The entry can't be published", "Fill in the fields, then publish again.", { errors, fix: null });
      }
      return {
        status: 200,
        headers: dry ? { "aronia-confirm-token": "ct_publish" } : {},
        body: {
          entry: entry(wanted[0] ?? world.locales[0]!),
          draft: null,
          changes: [{ path: "items", before: null, after: null }],
          sideEffects: [],
          warnings: [],
          links: { preview: null, admin: null, live: null },
          undo: null,
          published: { version: "v2", number: 2, routes: [], parts: [...(world.shared ? [null] : []), ...wanted].map((locale) => ({ locale, version: "v2", number: 2 })), locales: wanted },
          unchanged: false,
          dryRun: dry,
        },
      };
    }
    if (path === `/entries/${id}/diff`) return { status: 200, body: { entry: id, type: "checklist", from: "published", to: "draft", parts: [] } };
    if (path === `/entries/${id}/events`) return { status: 200, body: { items: [], next: null } };
    if (path === `/entries/${id}/versions`) return { status: 200, body: { items: [], next: null } };
    if (path === `/entries/${id}/whereUsed`) return { status: 200, body: { items: [], next: null } };
    if (path === `/entries/${id}/drafts`) {
      const draft = (locale: string | null, field: string): Json => ({ changeset: null, locale, revision: world.revisions?.[locale ?? "invariant"] ?? world.revision, changedFields: [field], conflicts: locale !== null && world.conflicts?.includes(locale) ? 1 : 0, updatedBy: locale === "nb" ? kari : ola, updatedAt: ago(locale === "nb" ? 60 : 5) });
      return { status: 200, body: { entry: id, items: [...(world.shared ? [draft(null, "contact")] : []), ...world.locales.filter(isDrafted).map((locale) => draft(locale, "items"))], changes: [] } };
    }
    if (path === `/entries/${id}/leases`) {
      if (call.method === "POST") {
        leases = true;
        return { status: 200, body: leaseAnswer(id, call, [], { locale: "en" }) };
      }
      return { status: 200, body: { entry: id, locale: "en", changeset: null, field: null, held: leases, lease: null, others: [], takenOver: false, renewAfter: 30 } };
    }
    if (path.endsWith("/leases/release")) {
      leases = false;
      return { status: 200, body: leaseAnswer(id, call) };
    }
    if (path.endsWith("/checkpoints")) return { status: 201, body: { versions: [], dryRun: dry } };
    if (path === "/entries") {
      const query = url.searchParams;
      const all = (world.others ?? []).map((other) => ({
        id: other.id,
        type: "checklist",
        locale: "en",
        title: other.title,
        status: "changed",
        site: "main",
        url: null,
        locales: ["en"],
        parent: null,
        updatedAt: ago(10),
        lastEdit: { at: ago(10), by: ola },
        leases: [],
        hasDraftChanges: true,
      }));
      return { status: 200, body: { items: query.get("editedBy") === "null" ? [] : all, next: null } };
    }
    if (world.others?.some((other) => path === `/entries/${other.id}`) && call.method === "GET") {
      return { status: 200, body: otherEntry(world.others.find((other) => path === `/entries/${other.id}`)!) };
    }
    if (path === `/entries/${id}/checkpoints`) return { status: 201, body: { versions: [], dryRun: dry } };
    if (path === "/preview-tokens")
      return { status: 201, body: { token: { id: "t1", kind: "preview", name: "Preview", display: "arp_abc…", user: null, client: null, agent: false, scopes: [], roles: [], site: "main", createdAt: ago(1), expiresAt: ago(-15), lastUsedAt: null, revokedAt: null }, secret: "arp_storybook" } };
    if (path === "/entries/approvers") return { status: 200, body: { approvers: { names: ["Nora Berg"], count: 1, you: true } } };
    if (path === "/changesets" && call.method === "POST") return { status: 201, body: changesetView("cs1", "Request") };
    if (path === "/changesets" && call.method === "GET") return { status: 200, body: { items: [], next: null } };
    if (path === "/changesets/cs1" && call.method === "GET") return { status: 200, body: changesetView("cs1", "Request") };
    if (path === "/changesets/cs1/entries") return { status: 200, headers: dry ? { "aronia-confirm-token": "ct_add" } : {}, body: { ...changesetView("cs1", "Request"), warnings: world.addEntryWarnings ?? [] } };
    if (path === "/changesets/cs1/request-review") return { status: 200, body: changesetView("cs1", "Request") };
    if (path === "/changesets/cs1/schedule") return { status: 200, headers: dry ? { "aronia-confirm-token": "ct_schedule" } : {}, body: { changeset: changesetView("cs1", "Request"), warnings: [] } };
    if (path === "/changesets/cs1/abandon") return { status: 200, body: changesetView("cs1", "Request") };
    return undefined;
  };
  return handler;
}


function changesetView(id: string, title: string): { [key: string]: Json } {
  return {
    id,
    title,
    description: null,
    kind: "named",
    state: "open",
    owner: ola,
    publishAt: null,
    wantedPublishAt: null,
    version: 1,
    contentHash: "sha256:one",
    createdAt: ago(100),
    updatedAt: ago(10),
    publishedAt: null,
    failure: null,
    entries: [],
    conflicts: 0,
    sites: ["main"],
    review: { requested: null, approvals: [], rejected: null, approved: false, approvalStale: false, approvalPath: `/admin/changesets/${id}`, history: [], authors: [] },
  };
}
